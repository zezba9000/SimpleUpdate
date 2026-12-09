using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace SimpleUpdate;

// The app cannot overwrite its own mapped executable/DLLs on Windows. The short-lived relay
// also breaks the parent/child chain: killing the requesting tree must not kill the installer.
internal static class UpdateHandoff
{
    internal const string WorkPrefix = "SimpleUpdate-";
    private const string Relay = "--simpleupdate-relay";
    private const string Worker = "--simpleupdate-worker";
    private const string CleanupVariable = "SIMPLEUPDATE_COMPLETED_WORK";
    private const string ErrorVariable = "SIMPLEUPDATE_INSTALL_ERROR";
    private static string? s_installError;
    internal static string? TakeInstallError() => Interlocked.Exchange(ref s_installError, null);
    private sealed record Request(int Pid, long StartTimeUtc, string Executable, string Version);

    internal static async Task StopForInstallAsync(DirectoryInfo work, InstallLayout layout, string version, CancellationToken token)
    {
        var channel = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(channel, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var relay = Launch(layout.ExecutableIn(Path.Combine(work.FullName, "runner")), Relay, work.Name, channel);
        await relay.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        if (relay.ExitCode != 0) throw new IOException("Could not start the update helper from TEMP.");
        await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
        using var self = Process.GetCurrentProcess();
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var request = new Request(self.Id, self.StartTime.ToUniversalTime().Ticks, Environment.ProcessPath!, version);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request)).ConfigureAwait(false);
        // The helper may need to copy a large release to a slow destination volume.
        // Once connected it either replies or closes the pipe. Keep cancellation available.
        var reply = await reader.ReadLineAsync(token).ConfigureAwait(false);
        if (reply != "ready") throw new IOException(reply ?? "Update helper stopped before handoff.");
        token.ThrowIfCancellationRequested();
        await writer.WriteLineAsync("install").ConfigureAwait(false);
        // A successful kill normally ends this await with the process itself. If shutdown is
        // denied, propagate the helper's error to the still-running UI and allow another try.
        var error = await reader.ReadLineAsync().ConfigureAwait(false);
        throw new IOException(error ?? "Update helper stopped before shutting down the app.");
    }

    internal static bool RunHelper(string[] args)
    {
        if (args.Length == 0 || args[0] is not (Relay or Worker))
        {
            // Windows locks the helper files until it exits. Its successor can remove them.
            var completed = Environment.GetEnvironmentVariable(CleanupVariable);
            if (completed != null)
            {
                Environment.SetEnvironmentVariable(CleanupVariable, null);
                s_installError = Environment.GetEnvironmentVariable(ErrorVariable);
                Environment.SetEnvironmentVariable(ErrorVariable, null);
                if (WorkPath(completed) is { } path)
                    _ = Task.Run(() => CleanupAsync(path));
            }
            return false;
        }

        try
        {
            if (args.Length != 3 || WorkPath(args[1]) is not { } work || !Guid.TryParseExact(args[2], "N", out _))
                throw new InvalidDataException("Invalid update handoff.");
            var runner = Path.Combine(work, "runner");
            var exe = Environment.ProcessPath!;
            var relative = Path.GetRelativePath(InstallLayout.SystemPath(runner), InstallLayout.SystemPath(exe));
            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar)[0] == "..")
                throw new InvalidOperationException("The update helper must run from its private TEMP copy.");
            if (args[0] == Relay)
                Launch(exe, Worker, args[1], args[2]).Dispose();
            else
                RunWorker(work, args[2]);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            Environment.ExitCode = 1;
        }
        return true;
    }

    private static void RunWorker(string work, string channel)
    {
        using var pipe = new NamedPipeClientStream(".", channel, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        pipe.Connect(30_000);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var request = JsonSerializer.Deserialize<Request>(reader.ReadLine() ?? "")!;
        var config = UpdateConfig.Read(AppContext.BaseDirectory);
        var layout = InstallLayout.FromExecutable(request.Executable, config);
        var stage = Path.Combine(work, "stage");
        using var target = Process.GetProcessById(request.Pid);
        bool shuttingDown = false;
        string? installError = null;
        try
        {
            PackageInstaller.Apply(stage, layout.Root, checkInstalledVersion: () =>
            {
                if (target.Id == Environment.ProcessId || target.HasExited ||
                    !InstallLayout.SamePath(target.MainModule!.FileName, request.Executable) ||
                    Math.Abs(target.StartTime.ToUniversalTime().Ticks - request.StartTimeUtc) > TimeSpan.TicksPerSecond ||
                    !InstallLayout.SamePath(Environment.ProcessPath!, layout.ExecutableIn(Path.Combine(work, "runner"))))
                    throw new InvalidOperationException("The requesting app is no longer the same running process.");
                var next = UpdateConfig.ParseVersion(request.Version);
                if (next <= config.Version || layout.ConfigIn(layout.Root) != config ||
                    layout.ConfigIn(stage) != config with { Version = next })
                    throw new InvalidOperationException("The installation or staged release changed before shutdown.");
            }, beforeSwap: () =>
            {
                writer.WriteLine("ready");
                if (reader.ReadLine() != "install") throw new OperationCanceledException("Update cancelled before shutdown.");
                shuttingDown = true;
                target.Kill(entireProcessTree: true);
                if (!target.WaitForExit(30_000)) throw new IOException("The app did not exit within 30 seconds.");
            });
        }
        catch (Exception ex)
        {
            if (!shuttingDown || !target.HasExited) { writer.WriteLine(ex.Message); return; }
            Log(config.App, work, ex);
            installError = ex.Message;
            // A rolled-back install, or a committed install with a cleanup error, can relaunch.
            var live = layout.ConfigIn(layout.Root);
            if (live != config && live != config with { Version = UpdateConfig.ParseVersion(request.Version) }) return;
            _ = PackageInstaller.ReadManifest(layout.Root);
        }
        var restart = StartInfo(request.Executable);
        restart.Environment[CleanupVariable] = Path.GetFileName(work);
        if (installError != null) restart.Environment[ErrorVariable] = installError;
        try { Process.Start(restart)!.Dispose(); }
        catch (Exception ex) { Log(config.App, work, ex); }
    }

    private static void Log(string app, string work, Exception ex)
    {
        var message = $"{DateTimeOffset.UtcNow:u} {ex}\nTEMP: {work}\n";
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), app));
            File.AppendAllText(Path.Combine(dir.FullName, "simpleupdate.log"), message);
        }
        catch (Exception) { Console.Error.WriteLine(message); }
    }

    private static string? WorkPath(string name) =>
        name.StartsWith(WorkPrefix, StringComparison.Ordinal) && name.Length <= 80 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ?
        Path.Combine(Path.GetTempPath(), name) : null;

    private static ProcessStartInfo StartInfo(string executable) => new(executable)
    {
        UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)!, CreateNoWindow = true
    };

    private static Process Launch(string exe, params string[] args)
    {
        var info = StartInfo(exe);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException($"Could not launch {exe}.");
    }

    internal static async Task CleanupAsync(string directory)
    {
        for (var i = 0; i < 30 && !TryDelete(directory); i++)
            await Task.Delay(500).ConfigureAwait(false);
    }

    internal static bool TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
