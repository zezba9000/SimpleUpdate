using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace SimpleUpdate.Integrations;

// Linked into the application so it uses the application's own Avalonia version.
internal sealed class UpdateButton(Window owner, Button button, string restartNotice,
    Func<CancellationToken, Task<UpdateButton.Offer?>> check)
{
    internal sealed record Offer(string Version, Func<CancellationToken, Task> InstallAsync);

    private readonly CancellationTokenSource _lifetime = new();
    private Task<Offer?>? _checking;
    private Offer? _offer;
    private bool _busy, _handedOff;

    internal static void Attach(Window owner, Button button, string restartNotice,
        Func<CancellationToken, Task<Offer?>>? check = null)
    {
        if (Design.IsDesignMode) return;
        var ui = new UpdateButton(owner, button, restartNotice, check ?? CheckReleaseAsync);
        owner.Opened += ui.OnOpened;
        owner.Closed += ui.OnClosed;
        button.Click += ui.OnClick;
    }

    private static async Task<Offer?> CheckReleaseAsync(CancellationToken token)
    {
        // The core reads the local config before its first network await.
        var update = await Task.Run(() => AppUpdater.CheckAsync(token), token);
        return update is null ? null : new Offer(update.Version, update.InstallAsync);
    }

    private async Task<Offer?> FetchAsync() => _offer = await check(_lifetime.Token);

    private Task<Offer?> CheckAsync() =>
        _checking is { IsCompleted: false } ? _checking : _checking = FetchAsync();

    private void ShowIdleLabel() =>
        button.Content = _offer is null ? "Check for updates" : "Update available…";

    private async void OnOpened(object? sender, EventArgs e)
    {
        owner.Opened -= OnOpened;
        try
        {
            if (AppUpdater.TakeInstallError() is { } error)
                await ShowDialogAsync("Update did not finish", error);
            if (_lifetime.IsCancellationRequested) return;
            await CheckAsync();
            if (!_busy && !_handedOff && !_lifetime.IsCancellationRequested) ShowIdleLabel();
        }
        catch (Exception ex) { Trace.TraceInformation("Startup update check: {0}", ex.Message); }
    }

    private async void OnClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _handedOff || _lifetime.IsCancellationRequested) return;
        _busy = true;
        button.IsEnabled = false;
        bool installing = false;
        try
        {
            button.Content = "Checking…";
            var offer = _offer ?? await CheckAsync();
            if (_lifetime.IsCancellationRequested) return;
            if (offer is null)
            {
                await ShowDialogAsync("Software update", "No newer update is available for this installation.");
                return;
            }

            if (!await ShowDialogAsync($"Install version {offer.Version}?", restartNotice, confirm: true)
                || _lifetime.IsCancellationRequested) return;
            installing = true;
            button.Content = "Preparing update…";
            await offer.InstallAsync(_lifetime.Token);
            // Only the helper stops and relaunches the process. Do not start a second handoff.
            _handedOff = true;
            button.Content = "Restarting…";
        }
        catch (Exception ex)
        {
            if (_lifetime.IsCancellationRequested) return;
            _offer = null; // Retry against the current release, not a stale download.
            var message = ex switch
            {
                HttpRequestException { StatusCode: null } =>
                    $"Could not reach GitHub. Check your internet connection and try again.\n\n{ex.Message}",
                OperationCanceledException => "The update operation timed out. Try again.",
                _ => ex.Message
            };
            await ShowDialogAsync(installing ? "Could not install update" : "Could not check for updates", message);
        }
        finally
        {
            _busy = false;
            if (!_handedOff && !_lifetime.IsCancellationRequested)
            {
                ShowIdleLabel();
                button.IsEnabled = true;
            }
        }
    }

    private Task<bool> ShowDialogAsync(string title, string message, bool confirm = false)
    {
        var dialog = new Window
        {
            Title = title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var dismiss = new Button { Content = confirm ? "Not now" : "OK", IsDefault = true, IsCancel = true };
        dismiss.Click += (_, _) => dialog.Close(false);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { dismiss }
        };
        if (confirm)
        {
            var install = new Button { Content = "Install and restart" };
            install.Click += (_, _) => dialog.Close(true);
            actions.Children.Add(install);
        }
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 16,
            Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, actions }
        };
        dialog.Opened += (_, _) => dismiss.Focus();
        return dialog.ShowDialog<bool>(owner);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
