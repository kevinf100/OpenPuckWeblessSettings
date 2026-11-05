namespace OpenPuckWeblessSettings.Services;

public sealed record ProfileRuntimeStatus(string Message, Guid? ActiveProfileId = null, RuleEvaluation? Evaluation = null);

public sealed class ProfileSwitchingService(
    IProcessSnapshotProvider processes,
    IProfileDevice device,
    DeviceOperationCoordinator operations,
    TimeProvider? timeProvider = null)
{
    private readonly object _sync = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly StableRuleSelection _stable = new();
    private ProfileDocument _document = new();
    private Guid? _desiredProfile;
    private Guid? _appliedProfile;
    private int _revision;
    private int _appliedRevision = -1;
    private long _requests;
    private bool _working;
    private bool _stopping;
    private DateTimeOffset _nextReconnect = DateTimeOffset.MinValue;
    private Task _worker = Task.CompletedTask;
    private Task _loop = Task.CompletedTask;
    private CancellationTokenSource? _stop;
    private string? _pauseReason;

    public bool IsSupported => processes.IsSupported;
    public event Action<ProfileRuntimeStatus>? StatusChanged;
    public event Action<string>? Paused;
    public event Action? DeviceConnected;
    public event Action<ProfileConfiguration>? ConfigurationApplied;

    public void Configure(ProfileDocument document)
    {
        var copy = ProfileStore.Deserialize(ProfileStore.Serialize(document));
        lock (_sync)
        {
            _document = copy;
            if (!copy.Paused) _pauseReason = null;
            _revision++;
            _desiredProfile = null;
            _stable.Reset();
            _nextReconnect = DateTimeOffset.MinValue;
        }
    }

    public void Pause(string reason)
    {
        bool changed;
        lock (_sync)
        {
            changed = _document.AutomationEnabled && !_document.Paused;
            _document.Paused = true;
            _pauseReason = reason;
            _desiredProfile = null;
            _stable.Reset();
            _revision++;
        }
        if (changed) Publish("Paused: " + reason);
    }

    public void Start(CancellationToken token)
    {
        if (_stop is not null) return;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _clock);
            do { await PollOnceAsync(token); } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // Kept separate from the timer so state transitions are deterministic in tests.
    public async Task PollOnceAsync(CancellationToken token = default)
    {
        if (!processes.IsSupported) return;
        ProcessSnapshot snapshot;
        try { snapshot = await processes.CaptureAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception exception)
        {
            lock (_sync) { _desiredProfile = null; _stable.Reset(); }
            Publish("Detection failed; current configuration retained: " + exception.Message);
            return;
        }
        RuleEvaluation evaluation;
        string? inactive = null;
        lock (_sync)
        {
            if (_stopping) return;
            evaluation = ExecutableRuleEvaluator.Evaluate(_document.Rules, snapshot);
            if (!_document.AutomationEnabled) inactive = "Automatic switching is disabled.";
            else if (_document.Paused) inactive = _pauseReason is null ? "Automatic switching is paused. Resume when your edits are finished." : "Paused: " + _pauseReason;
            else if (_document.DefaultProfileId is not { } defaultId) inactive = "Capture a default profile first.";
            else if (!snapshot.ForegroundKnown) { _desiredProfile = null; _stable.Reset(); inactive = "Waiting for a stable foreground window."; }
            else
            {
                var profileId = evaluation.Winner?.ProfileId ?? defaultId;
                _desiredProfile = _stable.Observe(evaluation.Winner?.Id, profileId) ? profileId : null;
            }
            if (inactive is null)
            {
                _requests++;
                if (!_working)
                {
                    _working = true;
                    _worker = Task.Run(() => ReconcileAsync(token), CancellationToken.None);
                }
            }
        }
        Publish(inactive ?? (evaluation.Winner is { } winner
            ? $"Matched {winner.Name} ({winner.Trigger})."
            : "No rule matches; using the default profile."), evaluation: evaluation);
    }

    private async Task ReconcileAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                long request;
                lock (_sync) request = _requests;
                await operations.RunAsync(ReconcileCoreAsync, token);
                lock (_sync)
                {
                    if (_requests == request || _stopping) { _working = false; return; }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { lock (_sync) _working = false; }
        catch (Exception exception)
        {
            var reason = "Profile application failed: " + exception.Message;
            Pause(reason);
            Paused?.Invoke(reason);
            lock (_sync) { _working = false; _appliedRevision = -1; }
        }
    }

    private async Task ReconcileCoreAsync(CancellationToken token)
    {
        ProfileDocument document;
        lock (_sync)
        {
            if (_stopping || !_document.AutomationEnabled || _document.Paused) return;
            document = _document;
        }
        if (document.SelectedDevice is not { } selected) return;
        if (!device.IsConnected)
        {
            lock (_sync)
            {
                _appliedRevision = -1;
                if (_clock.GetUtcNow() < _nextReconnect) return;
                _nextReconnect = _clock.GetUtcNow().AddSeconds(5);
            }
            try
            {
                var matches = (await device.ScanAsync(token)).Where(selected.Matches).ToArray();
                var match = matches.FirstOrDefault(candidate => candidate.DeviceKey == selected.DeviceKey) ?? (matches.Length == 1 ? matches[0] : null);
                if (match is null) { Publish("Waiting for the selected puck. Reconnect checks run every five seconds."); return; }
                // A manual edit/pause or rebinding may have happened during enumeration.
                lock (_sync) if (_stopping || _document.Paused || !_document.AutomationEnabled || _document.SelectedDevice != selected) return;
                await device.ConnectAsync(match, token);
                DeviceConnected?.Invoke();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { Publish("Could not reconnect to the selected puck: " + exception.Message); return; }
        }
        if (device.Device is not { } connected || !selected.Matches(connected))
        { Publish("The connected puck is not the puck selected for automatic switching."); return; }

        Guid profileId;
        int revision;
        ProfileConfiguration configuration;
        string name;
        lock (_sync)
        {
            if (_stopping || !_document.AutomationEnabled || _document.Paused || _document.SelectedDevice != selected || _desiredProfile is not { } desired) return;
            profileId = desired;
            revision = _revision;
            if (_appliedProfile == profileId && _appliedRevision == revision) return;
            var baseline = _document.DefaultProfile ?? throw new InvalidDataException("The default profile is missing.");
            var profile = _document.Profiles.Single(item => item.Id == profileId);
            configuration = ProfileConfiguration.Compose(baseline, profile);
            name = profile.Name;
        }
        await new ProfileDeviceService(device).ApplyAsync(configuration, token);
        ConfigurationApplied?.Invoke(configuration);
        lock (_sync) { _appliedProfile = profileId; _appliedRevision = revision; }
        Publish("Active profile: " + name, profileId);
    }

    public Task WhenIdleAsync() { lock (_sync) return _worker; }

    public async Task StopAsync()
    {
        lock (_sync) { _stopping = true; _desiredProfile = null; }
        if (_stop is not null) await _stop.CancelAsync();
        await _loop;
        await WhenIdleAsync();
        _stop?.Dispose();
        _stop = null;
    }

    public static async Task RestoreOnQuitAsync(ProfileDocument document, IProfileDevice device,
        DeviceOperationCoordinator operations, CancellationToken token = default)
    {
        if (!document.RestoreDefaultOnQuit || document.DefaultProfile is not { } baseline ||
            !device.IsConnected || device.Device is not { } connected || document.SelectedDevice?.Matches(connected) != true) return;
        var configuration = ProfileConfiguration.Compose(baseline, baseline);
        await operations.RunAsync(cancellation => new ProfileDeviceService(device).ApplyAsync(configuration, cancellation), token);
    }

    private void Publish(string message, Guid? active = null, RuleEvaluation? evaluation = null) =>
        StatusChanged?.Invoke(new(message, active, evaluation));
}
