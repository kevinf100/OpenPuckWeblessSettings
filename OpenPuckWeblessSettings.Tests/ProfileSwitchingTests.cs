using OpenPuckWeblessSettings.Services;

namespace OpenPuckWeblessSettings.Tests;

public sealed class ProfileSwitchingTests
{
    private static async Task StablePollAsync(ProfileSwitchingService service)
    {
        await service.PollOnceAsync(); await service.WhenIdleAsync();
        await service.PollOnceAsync(); await service.WhenIdleAsync();
    }

    [Fact]
    public async Task WaitsForStableWinnerAppliesOnceAndRestoresDefaultAfterExit()
    {
        var game = ProfileTestData.Game(); var document = ProfileTestData.Document(game);
        document.Rules.Add(ProfileTestData.Rule(game));
        var device = new FakeProfileDevice(); var processes = new FakeProcessSnapshots();
        var service = new ProfileSwitchingService(processes, device, new()); service.Configure(document);
        await service.PollOnceAsync(); await service.WhenIdleAsync(); Assert.Empty(device.Writes);
        await service.PollOnceAsync(); await service.WhenIdleAsync(); Assert.Equal(5, device.Fields[1]);
        var reads = device.Reads;
        await StablePollAsync(service); Assert.Equal(reads, device.Reads); Assert.Single(device.Writes);
        processes.Snapshot = new([], 999);
        await StablePollAsync(service); Assert.Equal(1, device.Fields[1]); Assert.Equal(2, device.Writes.Count);
    }

    [Fact]
    public async Task FocusLossUsesRunningRuleThenDefault()
    {
        var running = ProfileTestData.Game("Running", 1, 5); var focused = ProfileTestData.Game("Focused", 1, 8);
        var document = ProfileTestData.Document(running, focused);
        document.Rules = [ProfileTestData.Rule(running), ProfileTestData.Rule(focused, trigger: ProcessRuleTrigger.Focused)];
        var device = new FakeProfileDevice(); var processes = new FakeProcessSnapshots();
        var service = new ProfileSwitchingService(processes, device, new()); service.Configure(document);
        await StablePollAsync(service); Assert.Equal(8, device.Fields[1]);
        processes.Snapshot = processes.Snapshot with { ForegroundProcessId = 999 };
        await StablePollAsync(service); Assert.Equal(5, device.Fields[1]);
    }

    [Fact]
    public async Task PausePreservesDeviceAndExplicitResumeRequiresNewStableObservations()
    {
        var game = ProfileTestData.Game(); var document = ProfileTestData.Document(game); document.Rules.Add(ProfileTestData.Rule(game));
        var device = new FakeProfileDevice(); var processes = new FakeProcessSnapshots();
        var service = new ProfileSwitchingService(processes, device, new()); service.Configure(document);
        await StablePollAsync(service);
        service.Pause("Editing"); processes.Snapshot = new([], 999);
        await StablePollAsync(service); Assert.Equal(5, device.Fields[1]);
        document.Paused = false; service.Configure(document);
        await service.PollOnceAsync(); await service.WhenIdleAsync(); Assert.Equal(5, device.Fields[1]);
        await service.PollOnceAsync(); await service.WhenIdleAsync(); Assert.Equal(1, device.Fields[1]);
    }

    [Fact]
    public async Task PartialFailureRefreshesPausesAndDoesNotRetryWrites()
    {
        var game = ProfileTestData.Game(); game.Fields[2] = 42;
        var document = ProfileTestData.Document(game); document.Rules.Add(ProfileTestData.Rule(game));
        var device = new FakeProfileDevice { FailOnWrite = 2 };
        var service = new ProfileSwitchingService(new FakeProcessSnapshots(), device, new()); service.Configure(document);
        string? pause = null; service.Paused += reason => pause = reason;
        string? status = null; service.StatusChanged += value => status = value.Message;
        await StablePollAsync(service);
        Assert.Contains("Write failed", pause); Assert.Single(device.Writes); Assert.Equal(2, device.Reads);
        await StablePollAsync(service); Assert.Single(device.Writes); Assert.Contains("Write failed", status);
    }

    [Fact]
    public async Task ProviderFailureAndUnknownForegroundRetainCurrentConfiguration()
    {
        var game = ProfileTestData.Game(); var document = ProfileTestData.Document(game); document.Rules.Add(ProfileTestData.Rule(game));
        var device = new FakeProfileDevice(); var processes = new FakeProcessSnapshots();
        var service = new ProfileSwitchingService(processes, device, new()); service.Configure(document);
        await StablePollAsync(service);
        processes.Fail = true; await StablePollAsync(service); Assert.Equal(5, device.Fields[1]);
        processes.Fail = false; processes.Snapshot = new([], null, false);
        await StablePollAsync(service); Assert.Equal(5, device.Fields[1]);
        processes.Snapshot = new([], 999);
        await service.PollOnceAsync(); await service.WhenIdleAsync(); Assert.Equal(5, device.Fields[1]);
        await service.PollOnceAsync(); await service.WhenIdleAsync(); Assert.Equal(1, device.Fields[1]);
    }

    [Fact]
    public async Task WhileManualOperationIsBusyOnlyLatestStableWinnerIsApplied()
    {
        var a = ProfileTestData.Game("A", 1, 5); var b = ProfileTestData.Game("B", 1, 8); var c = ProfileTestData.Game("C", 1, 12);
        var document = ProfileTestData.Document(a, b, c);
        document.Rules = [ProfileTestData.Rule(a, "a"), ProfileTestData.Rule(b, "b"), ProfileTestData.Rule(c, "c")];
        var operations = new DeviceOperationCoordinator();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual = operations.RunAsync(async _ => { entered.SetResult(); await release.Task; });
        await entered.Task;
        var device = new FakeProfileDevice(); var processes = new FakeProcessSnapshots { Snapshot = ProfileTestData.Snapshot("a.exe") };
        var service = new ProfileSwitchingService(processes, device, operations); service.Configure(document);
        await service.PollOnceAsync(); await service.PollOnceAsync();
        processes.Snapshot = ProfileTestData.Snapshot("b.exe"); await service.PollOnceAsync(); await service.PollOnceAsync();
        processes.Snapshot = ProfileTestData.Snapshot("c.exe"); await service.PollOnceAsync(); await service.PollOnceAsync();
        Assert.Empty(device.Writes);
        release.SetResult(); await manual; await service.WhenIdleAsync();
        Assert.Equal([(Field: (byte)1, Value: (byte)12)], device.Writes);
    }

    [Fact]
    public async Task PauseWhileQueuedPreventsQueuedProfileFromApplying()
    {
        var operations = new DeviceOperationCoordinator();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual = operations.RunAsync(async _ => await release.Task);
        var game = ProfileTestData.Game(); var document = ProfileTestData.Document(game); document.Rules.Add(ProfileTestData.Rule(game));
        var device = new FakeProfileDevice(); var service = new ProfileSwitchingService(new FakeProcessSnapshots(), device, operations); service.Configure(document);
        await service.PollOnceAsync(); await service.PollOnceAsync(); service.Pause("Editing");
        release.SetResult(); await manual; await service.WhenIdleAsync(); Assert.Empty(device.Writes);
    }

    [Fact]
    public async Task ReconnectUsesSelectedIdentityRetriesEveryFiveSecondsAndAppliesLatestWinner()
    {
        var game = ProfileTestData.Game(); var document = ProfileTestData.Document(game); document.Rules.Add(ProfileTestData.Rule(game));
        var device = new FakeProfileDevice { IsConnected = false, Device = null, Devices = [] };
        var clock = new ProfileTestClock();
        var service = new ProfileSwitchingService(new FakeProcessSnapshots(), device, new(), clock); service.Configure(document);
        await StablePollAsync(service); Assert.Equal(1, device.Scans); Assert.Empty(device.Writes);
        device.Devices = [ProfileTestData.Puck with { DeviceKey = "new-address" }];
        clock.Advance(TimeSpan.FromSeconds(4)); await StablePollAsync(service); Assert.Equal(1, device.Scans);
        clock.Advance(TimeSpan.FromSeconds(1)); await service.PollOnceAsync(); await service.WhenIdleAsync();
        Assert.Equal(2, device.Scans); Assert.Equal(1, device.Connections); Assert.Equal(5, device.Fields[1]);
    }

    [Fact]
    public async Task NeverReconnectsToDifferentPuckWithSameVidPidOrWritesToWrongConnectedPuck()
    {
        var other = ProfileTestData.Puck with { SerialNumber = "different", DeviceKey = "different-key" };
        var device = new FakeProfileDevice { IsConnected = false, Device = null, Devices = [other] };
        var document = ProfileTestData.Document();
        var service = new ProfileSwitchingService(new FakeProcessSnapshots(), device, new()); service.Configure(document);
        await StablePollAsync(service); Assert.Equal(0, device.Connections); Assert.Empty(device.Writes);
        device.IsConnected = true; device.Device = other;
        await StablePollAsync(service); Assert.Empty(device.Writes); Assert.Equal(0, device.Reads);
    }

    [Fact]
    public void SeriallessIdentityRequiresExactDeviceKey()
    {
        var puck = ProfileTestData.Puck with { SerialNumber = "" };
        var selected = SelectedPuckIdentity.FromDevice(puck);
        Assert.True(selected.Matches(puck)); Assert.False(selected.Matches(puck with { DeviceKey = "new-address" }));
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(false, true, 5)]
    [InlineData(true, false, 5)]
    public async Task QuitHonorsRestorePreferenceAndDisconnectedDevices(bool restore, bool connected, byte expected)
    {
        var document = ProfileTestData.Document(); document.RestoreDefaultOnQuit = restore;
        var device = new FakeProfileDevice { IsConnected = connected }; device.Fields[1] = 5;
        await ProfileSwitchingService.RestoreOnQuitAsync(document, device, new());
        Assert.Equal(expected, device.Fields[1]);
    }

    [Fact]
    public async Task UnsupportedPlatformsDoNotRunAutomaticDetection()
    {
        var processes = new FakeProcessSnapshots { IsSupported = false, Fail = true };
        var device = new FakeProfileDevice();
        var service = new ProfileSwitchingService(processes, device, new()); service.Configure(ProfileTestData.Document());
        await StablePollAsync(service); Assert.Equal(0, device.Reads); Assert.Equal(0, device.Scans);
    }

    [Fact]
    public async Task OperationGateAlwaysReleasesAfterFailureAndCancellation()
    {
        var operations = new DeviceOperationCoordinator();
        await Assert.ThrowsAsync<IOException>(() => operations.RunAsync(_ => Task.FromException(new IOException())));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operations.RunAsync(_ => Task.CompletedTask, cancelled.Token));
        Assert.Equal(42, await operations.RunAsync(_ => Task.FromResult(42)));
    }
}
