using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using OpenPuckWeblessSettings.Services;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings;

public sealed partial class MainWindow
{
    private readonly DeviceOperationCoordinator _deviceOperations = new();
    private readonly ProfileStore _profileStore = new();
    private readonly SemaphoreSlim _profileSaves = new(1, 1);
    private readonly IProcessSnapshotProvider _processes = new WindowsProcessSnapshotProvider();
    private ProfileDocument _profiles = new();
    private OpenPuckProfileDevice _profileDevice = null!;
    private ProfileSwitchingService _profileSwitcher = null!;
    private readonly ComboBox _profilePicker = new() { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ListBox _rulePicker = new() { MinHeight = 90, MaxHeight = 220 };
    private readonly TextBlock _profileStatus = new() { Text = "Loading profiles…", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _profileSetup = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _profileMatches = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue };
    private readonly CheckBox _automationEnabled = new() { Content = "Enable automatic profile switching (Windows)" };
    private readonly CheckBox _restoreDefaultOnQuit = new() { Content = "Restore default profile on Quit", IsChecked = true };
    private readonly Button _resumeProfiles = new() { Content = "Resume" };
    private bool _updatingProfiles;
    private bool _profilesLoaded;
    private bool _profileStorageError;
    private bool _profileEditorDirty;
    private int _pauseGeneration;
    private string? _profileActionError;

    private void InitializeProfiles()
    {
        _profileDevice = new(_session, _client);
        _profileSwitcher = new(_processes, _profileDevice, _deviceOperations);
        _profileSwitcher.StatusChanged += status => Dispatcher.UIThread.Post(() =>
        {
            _profileStatus.Text = _profileActionError ?? status.Message;
            if (status.Evaluation is { } evaluation)
                _profileMatches.Text = evaluation.Matches.Count == 0 ? "Current matches: none. Fallback: default profile." :
                    string.Join(Environment.NewLine, evaluation.Matches.Select(match =>
                        $"{(match.Rule.Id == evaluation.Winner?.Id ? "Winner" : "Matched")}: {match.Rule.Name} → {_profiles.Profiles.FirstOrDefault(profile => profile.Id == match.Rule.ProfileId)?.Name}\n  " +
                        string.Join("\n  ", match.Processes.Select(process => process.ToString()))));
            UpdateProfileTray(status);
        });
        _profileSwitcher.Paused += reason => Dispatcher.UIThread.Post(() => PauseAutomation(reason));
        _profileSwitcher.DeviceConnected += () => Dispatcher.UIThread.Post(ReflectReconnectedDevice);
        _profileSwitcher.ConfigurationApplied += configuration => Dispatcher.UIThread.Post(() =>
        {
            if (configuration.DesktopMap is not null && !_lizardDirty) ReplaceLizard(configuration.DesktopMap);
        });

        ProfilesPanel.Children.Add(ProfileText("Profiles", 24));
        ProfilesPanel.Children.Add(ProfileText("Game profiles inherit the default configuration and override only the settings you select. Saving a profile does not write to the puck."));
        var setup = new StackPanel { Spacing = 10 };
        setup.Children.Add(_profileSetup);
        setup.Children.Add(ProfileButton("Capture default / select connected puck", CaptureDefaultProfileAsync));
        setup.Children.Add(_automationEnabled);
        setup.Children.Add(_restoreDefaultOnQuit);
        var runtime = new WrapPanel();
        runtime.Children.Add(ProfileButton("Pause", () => { PauseAutomation("Paused from Profiles."); return Task.CompletedTask; }));
        _resumeProfiles.Click += async (_, _) => await ProfileActionAsync(ResumeAutomationAsync);
        runtime.Children.Add(_resumeProfiles);
        setup.Children.Add(runtime);
        setup.Children.Add(_profileStatus);
        setup.Children.Add(new ScrollViewer
        {
            Content = _profileMatches, MaxHeight = 180,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        });
        ProfilesPanel.Children.Add(ProfileCard(setup));

        var profiles = new StackPanel { Spacing = 10 };
        profiles.Children.Add(ProfileText("Saved configurations", 18));
        _profilePicker.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<ConfigurationProfile>((profile, _) => new TextBlock
        {
            Text = profile is null ? "" : profile.Id != _profiles.DefaultProfileId ? profile.Name :
                profile.Name == "Default" ? "Default profile" : $"{profile.Name} (Default)"
        });
        profiles.Children.Add(_profilePicker);
        var profileActions = new WrapPanel();
        profileActions.Children.Add(ProfileButton("Create", CreateProfileAsync));
        profileActions.Children.Add(ProfileButton("Duplicate", DuplicateProfileAsync));
        profileActions.Children.Add(ProfileButton("Rename", RenameProfileAsync));
        profileActions.Children.Add(ProfileButton("Edit", async () => { if (SelectedProfile is { } profile) await EditProfileAsync(profile); }));
        profileActions.Children.Add(ProfileButton("Delete", DeleteProfileAsync));
        profileActions.Children.Add(ProfileButton("Apply now", ApplySelectedProfileAsync));
        profiles.Children.Add(profileActions);
        ProfilesPanel.Children.Add(ProfileCard(profiles));

        var rules = new StackPanel { Spacing = 10 };
        rules.Children.Add(ProfileText("Executable rules", 18));
        rules.Children.Add(ProfileText("Focused rules win over running rules. Within each group, the highest matching enabled rule wins. No match returns to the default profile."));
        rules.Children.Add(_rulePicker);
        var ruleActions = new WrapPanel();
        ruleActions.Children.Add(ProfileButton("Add rule", () => EditRuleAsync(null)));
        ruleActions.Children.Add(ProfileButton("Edit rule", async () => { if (_rulePicker.SelectedItem is ExecutableRule rule) await EditRuleAsync(rule); }));
        ruleActions.Children.Add(ProfileButton("Delete rule", DeleteRuleAsync));
        ruleActions.Children.Add(ProfileButton("Move up", () => MoveRuleAsync(-1)));
        ruleActions.Children.Add(ProfileButton("Move down", () => MoveRuleAsync(1)));
        rules.Children.Add(ruleActions);
        ProfilesPanel.Children.Add(ProfileCard(rules));
        if (!_processes.IsSupported)
            ProfilesPanel.Children.Add(ProfileText("Automatic detection is available on Windows. Saved profiles can be edited and applied manually on this platform."));

        _automationEnabled.IsCheckedChanged += async (_, _) =>
        {
            if (_updatingProfiles) return;
            await ProfileActionAsync(async () =>
            {
                if (_automationEnabled.IsChecked == true)
                {
                    EnsureNoProfileDrafts();
                    if (!_processes.IsSupported || _profiles.DefaultProfile is null || _profiles.SelectedDevice is null)
                        throw new InvalidOperationException("Capture a default profile and select a puck on Windows first.");
                }
                _profiles.AutomationEnabled = _automationEnabled.IsChecked == true;
                if (_profiles.AutomationEnabled) _profiles.Paused = false;
                await PersistProfilesAsync();
            });
            RefreshProfilesUi();
        };
        _restoreDefaultOnQuit.IsCheckedChanged += async (_, _) =>
        {
            if (_updatingProfiles) return;
            await ProfileActionAsync(async () => { _profiles.RestoreDefaultOnQuit = _restoreDefaultOnQuit.IsChecked == true; await PersistProfilesAsync(); });
        };
    }

    private async Task LoadProfilesAsync()
    {
        try
        {
            _profiles = await _profileStore.LoadAsync(_lifetime.Token);
            _profileSwitcher.Configure(_profiles);
            _profilesLoaded = true;
            RefreshProfilesUi();
            _profileStatus.Text = !_processes.IsSupported ? "Manual profiles are ready. Automatic detection is available on Windows." :
                !_profiles.AutomationEnabled ? "Automatic switching is disabled." : _profiles.Paused ? "Automatic switching is paused." : "Waiting for a stable process match…";
            _profileSwitcher.Start(_lifetime.Token);
        }
        catch (Exception exception)
        {
            _profileStorageError = true;
            ConnectionState.Text = "Profiles disabled: saved profiles could not be loaded.";
            _profileStatus.Text = exception.Message;
            ProfilesPanel.IsEnabled = false;
        }
    }

    private ConfigurationProfile? SelectedProfile => _profilePicker.SelectedItem as ConfigurationProfile;

    private void RefreshProfilesUi(Guid? selectedProfile = null, Guid? selectedRule = null)
    {
        _updatingProfiles = true;
        try
        {
            selectedProfile ??= SelectedProfile?.Id;
            selectedRule ??= (_rulePicker.SelectedItem as ExecutableRule)?.Id;
            _profilePicker.ItemsSource = _profiles.Profiles.OrderByDescending(profile => profile.Id == _profiles.DefaultProfileId).ToArray();
            _profilePicker.SelectedItem = _profiles.Profiles.FirstOrDefault(profile => profile.Id == selectedProfile) ?? _profiles.DefaultProfile;
            _rulePicker.ItemsSource = _profiles.Rules.ToArray();
            _rulePicker.SelectedItem = _profiles.Rules.FirstOrDefault(rule => rule.Id == selectedRule);
            _profileSetup.Text = _profiles.DefaultProfile is { } baseline
                ? $"Default: {baseline.Name} · Selected puck: {(string.IsNullOrWhiteSpace(_profiles.SelectedDevice?.SerialNumber) ? _profiles.SelectedDevice?.DeviceKey ?? "none" : _profiles.SelectedDevice.SerialNumber)}"
                : "Connect a puck and capture its settings as the default profile to get started.";
            _automationEnabled.IsEnabled = _processes.IsSupported;
            _automationEnabled.IsChecked = _profiles.AutomationEnabled;
            _restoreDefaultOnQuit.IsChecked = _profiles.RestoreDefaultOnQuit;
            _resumeProfiles.IsEnabled = _processes.IsSupported && _profiles.AutomationEnabled && _profiles.Paused;
            RefreshProfileTray();
        }
        finally { _updatingProfiles = false; }
    }

    private async Task PersistProfilesAsync()
    {
        if (!_profilesLoaded || _profileStorageError) throw new InvalidOperationException("Profile storage is unavailable.");
        await _profileSaves.WaitAsync(_lifetime.Token);
        try
        {
            var generation = _pauseGeneration;
            await _profileStore.SaveAsync(_profiles, _lifetime.Token);
            if (generation != _pauseGeneration) await _profileStore.SaveAsync(_profiles, _lifetime.Token);
            _profileSwitcher.Configure(_profiles);
            RefreshProfilesUi();
        }
        catch
        {
            _profiles.Paused = true;
            _profileSwitcher.Pause("Profile preferences could not be saved.");
            throw;
        }
        finally { _profileSaves.Release(); }
    }

    private void PauseAutomation(string reason)
    {
        if (_profileSwitcher is null || !_profilesLoaded || !_profiles.AutomationEnabled || _profiles.Paused) return;
        _profiles.Paused = true;
        _pauseGeneration++;
        _profileSwitcher.Pause(reason);
        _profileStatus.Text = "Paused: " + reason;
        RefreshProfilesUi();
        _ = ProfileActionAsync(PersistProfilesAsync);
    }

    private async Task ResumeAutomationAsync()
    {
        EnsureNoProfileDrafts();
        _profiles.Paused = false;
        await PersistProfilesAsync();
    }

    private void EnsureNoProfileDrafts()
    {
        if (HasUnsavedChanges) throw new InvalidOperationException("Save/apply or discard unsaved edits before continuing.");
    }

    private async Task CaptureDefaultProfileAsync()
    {
        EnsureNoProfileDrafts();
        PauseAutomation("Capturing the default configuration.");
        ProfileConfiguration? configuration = null;
        OpenPuckDevice? selected = null;
        await RunBusyAsync(async token =>
        {
            if (!_profileDevice.IsConnected || _session.Device is null) throw new InvalidOperationException("Connect a puck first.");
            selected = _session.Device;
            configuration = await _profileDevice.ReadAsync(true, token);
            configuration.ValidateFor(_profileDevice.Capabilities!);
        });
        var baseline = new ConfigurationProfile
        {
            Id = _profiles.DefaultProfileId ?? Guid.NewGuid(), Name = _profiles.DefaultProfile?.Name ?? "Default",
            ProtocolVersion = configuration!.ProtocolVersion, Fields = new(configuration.Fields), DesktopMap = ProfileConfiguration.CloneMap(configuration.DesktopMap)
        };
        var candidate = CloneProfiles();
        candidate.Profiles.RemoveAll(profile => profile.Id == baseline.Id);
        candidate.Profiles.Insert(0, baseline);
        foreach (var profile in candidate.Profiles.Where(profile => profile.Id != baseline.Id))
        {
            if (profile.ProtocolVersion < 21 && baseline.ProtocolVersion >= 21 && profile.Fields.TryGetValue(22, out var strength))
                profile.Fields[22] = (byte)Math.Clamp((strength + 1) / 2, 5, 250);
            else if (profile.ProtocolVersion >= 21 && baseline.ProtocolVersion < 19 && profile.Fields.TryGetValue(22, out strength))
                profile.Fields[22] = (byte)Math.Min(255, strength * 2);
            foreach (var field in profile.Fields.Keys.Where(id => !baseline.Fields.ContainsKey(id)).ToArray()) profile.Fields.Remove(field);
            if (baseline.DesktopMap is null) profile.DesktopMap = null;
            profile.ProtocolVersion = baseline.ProtocolVersion;
        }
        candidate.DefaultProfileId = baseline.Id;
        candidate.SelectedDevice = SelectedPuckIdentity.FromDevice(selected!);
        ProfileStore.Validate(candidate);
        _profiles = candidate;
        await PersistProfilesAsync();
        _profileStatus.Text = "Default captured from the device. Enable or Resume automatic switching when ready.";
        RefreshProfilesUi(baseline.Id);
    }

    private ProfileDocument CloneProfiles() => ProfileStore.Deserialize(ProfileStore.Serialize(_profiles));
    private ConfigurationProfile RequireDefault() => _profiles.DefaultProfile ?? throw new InvalidOperationException("Capture a default profile first.");

    private async Task CreateProfileAsync()
    {
        RequireDefault();
        await EditProfileAsync(new ConfigurationProfile(), true);
    }

    private async Task DuplicateProfileAsync()
    {
        if (SelectedProfile is not { } selected) return;
        var copy = selected.Copy(true) with { Name = selected.Name + " copy" };
        await EditProfileAsync(copy, true);
    }

    private async Task RenameProfileAsync()
    {
        if (SelectedProfile is not { } selected) return;
        var name = await PromptAsync("Rename profile", "Profile name:");
        if (string.IsNullOrWhiteSpace(name)) return;
        PauseAutomation("Editing a profile.");
        selected.Name = name.Trim();
        await PersistProfilesAsync();
        RefreshProfilesUi(selected.Id);
    }

    private async Task DeleteProfileAsync()
    {
        if (SelectedProfile is not { } selected) return;
        if (selected.Id == _profiles.DefaultProfileId) throw new InvalidOperationException("The default profile is required. Edit or recapture it instead.");
        if (!await ConfirmAsync("Delete profile", $"Delete {selected.Name} and all rules referring to it?")) return;
        PauseAutomation("Deleting a profile.");
        _profiles.Rules.RemoveAll(rule => rule.ProfileId == selected.Id);
        _profiles.Profiles.Remove(selected);
        await PersistProfilesAsync();
    }

    private async Task ApplySelectedProfileAsync()
    {
        EnsureNoProfileDrafts();
        if (SelectedProfile is not { } selected) return;
        PauseAutomation("A profile was applied manually.");
        var configuration = ProfileConfiguration.Compose(RequireDefault(), selected);
        await RunBusyAsync(token => new ProfileDeviceService(_profileDevice).ApplyAsync(configuration, token));
        await RunBusyAsync(RefreshProfileDeviceUiAsync);
        _profileStatus.Text = $"Applied {selected.Name}. Automatic switching remains paused.";
    }

    private async Task RefreshProfileDeviceUiAsync(CancellationToken token)
    {
        if (_session.Profile?.Capabilities.HasSettings == true) ApplyPuckStatus(await _client.RefreshPuckAsync(token));
        if (_session.Profile?.Capabilities.HasLizardMap == true && !_lizardDirty)
        {
            ReplaceLizard(await _client.LoadLizardMapAsync(token));
        }
    }

    private async Task DeleteRuleAsync()
    {
        if (_rulePicker.SelectedItem is not ExecutableRule rule) return;
        PauseAutomation("Deleting a rule.");
        _profiles.Rules.Remove(rule);
        await PersistProfilesAsync();
    }

    private async Task MoveRuleAsync(int direction)
    {
        if (_rulePicker.SelectedItem is not ExecutableRule rule) return;
        var index = _profiles.Rules.IndexOf(rule);
        var next = index + direction;
        if (next < 0 || next >= _profiles.Rules.Count) return;
        PauseAutomation("Changing rule priority.");
        (_profiles.Rules[index], _profiles.Rules[next]) = (_profiles.Rules[next], _profiles.Rules[index]);
        await PersistProfilesAsync();
        RefreshProfilesUi(selectedRule: rule.Id);
    }

    private async Task ProfileActionAsync(Func<Task> action)
    {
        _profileActionError = null;
        try { await action(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) { _profileActionError = exception.Message; _profileStatus.Text = exception.Message; }
    }

    private Button ProfileButton(string label, Func<Task> action)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4) };
        button.Click += async (_, _) => await ProfileActionAsync(action);
        return button;
    }
    private static TextBlock ProfileText(string text, double size = 14) => new()
        { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    private static Border ProfileCard(Control content)
    {
        var border = new Border { Child = content }; border.Classes.Add("card"); return border;
    }
}
