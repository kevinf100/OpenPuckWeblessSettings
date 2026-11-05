using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using OpenPuckWeblessSettings.Services;

namespace OpenPuckWeblessSettings;

public sealed partial class MainWindow
{
    private TrayIcon? _profileTray;
    private NativeMenuItem? _trayProfileStatus;
    private NativeMenuItem? _trayResume;
    private string _activeProfileName = "No profile applied";
    private bool _discardProfileEditorOnQuit;
    private Task? _shutdownServices;

    private void RefreshProfileTray()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!_profiles.AutomationEnabled)
        {
            if (_profileTray is not null) _profileTray.IsVisible = false;
            return;
        }
        if (_profileTray is null)
        {
            _trayProfileStatus = new NativeMenuItem { Header = _activeProfileName, IsEnabled = false };
            var open = new NativeMenuItem { Header = "Open" };
            open.Click += (_, _) => OpenProfilesWindow();
            var pause = new NativeMenuItem { Header = "Pause" };
            pause.Click += (_, _) => PauseAutomation("Paused from the tray.");
            _trayResume = new NativeMenuItem { Header = "Resume" };
            _trayResume.Click += async (_, _) => { OpenProfilesWindow(); await ProfileActionAsync(ResumeAutomationAsync); };
            var quit = new NativeMenuItem { Header = "Quit" };
            quit.Click += async (_, _) => await QuitProfilesAsync();
            var menu = new NativeMenu();
            menu.Items.Add(open); menu.Items.Add(_trayProfileStatus); menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(pause); menu.Items.Add(_trayResume); menu.Items.Add(new NativeMenuItemSeparator()); menu.Items.Add(quit);
            _profileTray = new TrayIcon { Icon = Icon, Menu = menu, ToolTipText = "OpenPuck profiles" };
            _profileTray.Clicked += (_, _) => OpenProfilesWindow();
            if (Application.Current is { } app) TrayIcon.SetIcons(app, new TrayIcons { _profileTray });
        }
        _profileTray.IsVisible = true;
        _trayResume!.IsEnabled = _profiles.Paused;
        _trayProfileStatus!.Header = (_profiles.Paused ? "Paused · " : "") + _activeProfileName;
    }

    private void UpdateProfileTray(ProfileRuntimeStatus status)
    {
        if (status.ActiveProfileId is { } id) _activeProfileName = _profiles.Profiles.FirstOrDefault(profile => profile.Id == id)?.Name ?? "Profile applied";
        if (_profileTray is null) return;
        _profileTray.ToolTipText = "OpenPuck · " + status.Message;
        _trayProfileStatus!.Header = (_profiles.Paused ? "Paused · " : "") + _activeProfileName;
    }

    private void OpenProfilesWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal async Task QuitProfilesAsync()
    {
        if (_closeConfirmationPending) return;
        _closeConfirmationPending = true;
        try
        {
            var editor = OwnedWindows.FirstOrDefault(window => window.IsVisible);
            if (_profileEditorDirty && editor is not null)
            {
                editor.Activate();
                if (!await ConfirmProfileDiscardAsync(editor)) return;
                _discardProfileEditorOnQuit = true;
                _profileEditorDirty = false;
                editor.Close();
                _discardProfileEditorOnQuit = false;
            }
            else if (editor is not null)
            {
                editor.Activate();
                _profileStatus.Text = "Finish the open dialog before quitting.";
                return;
            }
            if (HasUnsavedChanges)
            {
                OpenProfilesWindow();
                if (!await ConfirmDiscardChangesAsync("quit the app")) return;
            }
            await _profileSwitcher.StopAsync();
            if (_profilesLoaded && !_profileStorageError)
            {
                // Complete pending preference writes before cancelling the application lifetime.
                await _profileSaves.WaitAsync();
                try { await _profileStore.SaveAsync(_profiles); }
                catch (Exception exception) { _profileStatus.Text = "Preferences could not be saved: " + exception.Message; }
                finally { _profileSaves.Release(); }
            }
            while (true)
            {
                try
                {
                    using var restoreTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await ProfileSwitchingService.RestoreOnQuitAsync(_profiles, _profileDevice, _deviceOperations, restoreTimeout.Token);
                    break;
                }
                catch (Exception exception)
                {
                    OpenProfilesWindow();
                    if (!await AskRestoreRetryAsync(exception.Message)) break;
                }
            }
            await ShutdownProfileServicesAsync();
            _allowClose = true;
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
            else Close();
        }
        finally { _closeConfirmationPending = false; }
    }

    private async Task<bool> AskRestoreRetryAsync(string message)
    {
        var dialog = ProfileDialog("Default profile could not be restored");
        dialog.MinWidth = 450; dialog.MinHeight = 200;
        dialog.Width = 600; dialog.Height = 270;
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        panel.Children.Add(ProfileText(message));
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var quit = new Button { Content = "Quit without restoring", Margin = new Thickness(0, 0, 8, 0) };
        var retry = new Button { Content = "Retry" };
        quit.Click += (_, _) => dialog.Close(false); retry.Click += (_, _) => dialog.Close(true);
        actions.Children.Add(quit); actions.Children.Add(retry); panel.Children.Add(actions);
        dialog.Content = panel;
        return await dialog.ShowDialog<bool>(this);
    }

    private Task ShutdownProfileServicesAsync() => _shutdownServices ??= ShutdownProfileServicesCoreAsync();

    private async Task ShutdownProfileServicesCoreAsync()
    {
        StopRfPanel();
        await _lifetime.CancelAsync();
        await _profileSwitcher.StopAsync();
        await _deviceOperations.RunAsync(async _ => await _session.DisposeAsync());
        _profileTray?.Dispose();
        _releases.Dispose();
        if (_appReleases is IDisposable disposable) disposable.Dispose();
        _lifetime.Dispose();
    }
}
