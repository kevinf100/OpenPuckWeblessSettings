using OpenPuckWeblessSettings.Services;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Tests;

internal static class ProfileTestData
{
    public static readonly OpenPuckDevice Puck = new("usb-selected", 0x28DE, 0x1304, "OpenPuck", "selected-serial", 0, 0x81, 0x01);
    public static ConfigurationProfile Default(bool desktop = true) => new()
    {
        Name = "Default", Fields = new OpenPuckSettingsDraft { MouseDivisor = 1 }.ToFieldMap()
            .Where(pair => ProfileFields.IsSupported(pair.Key, OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, 17))).ToDictionary(),
        DesktopMap = desktop ? [Binding()] : null
    };
    public static LizardBinding Binding(byte key = 4) => new() { OutputType = 1, OutputData = [0, key, 0, 0, 0, 0, 0], TriggerMask = 1 };
    public static ConfigurationProfile Game(string name = "Game", byte field = 1, byte value = 5) => new() { Name = name, Fields = new() { [field] = value } };
    public static ExecutableRule Rule(ConfigurationProfile profile, string value = "game", ExecutableMatchType match = ExecutableMatchType.ExactFilename,
        ProcessRuleTrigger trigger = ProcessRuleTrigger.Running) => new() { Name = value, ProfileId = profile.Id, MatchValue = value, MatchType = match, Trigger = trigger };
    public static ProfileDocument Document(params ConfigurationProfile[] games)
    {
        var baseline = Default();
        return new() { Profiles = [baseline, .. games], DefaultProfileId = baseline.Id, SelectedDevice = SelectedPuckIdentity.FromDevice(Puck), AutomationEnabled = true };
    }
    public static ProcessSnapshot Snapshot(string filename = "game.exe", int id = 123) => new([new(id, filename, @"D:\Games\" + filename)], id);
}

internal sealed class FakeProcessSnapshots : IProcessSnapshotProvider
{
    public bool IsSupported { get; set; } = true;
    public ProcessSnapshot Snapshot { get; set; } = ProfileTestData.Snapshot();
    public bool Fail { get; set; }
    public Task<ProcessSnapshot> CaptureAsync(CancellationToken cancellationToken) => Fail
        ? Task.FromException<ProcessSnapshot>(new IOException("Snapshot failed")) : Task.FromResult(Snapshot);
}

internal sealed class FakeProfileDevice : IProfileDevice
{
    public bool IsConnected { get; set; } = true;
    public OpenPuckDevice? Device { get; set; } = ProfileTestData.Puck;
    public OpenPuckCapabilities? Capabilities { get; set; } = OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, 17);
    public List<OpenPuckDevice> Devices { get; set; } = [ProfileTestData.Puck];
    public Dictionary<byte, byte> Fields { get; } = ProfileTestData.Default().Fields;
    public List<LizardBinding>? Map { get; set; } = [ProfileTestData.Binding()];
    public List<(byte Field, byte Value)> Writes { get; } = [];
    public int MapWrites { get; private set; }
    public int Reads { get; private set; }
    public int Scans { get; private set; }
    public int Connections { get; private set; }
    public int? FailOnWrite { get; set; }
    public bool IgnoreWrites { get; set; }
    public bool FailMapWrite { get; set; }
    public Func<CancellationToken, Task>? BeforeRead { get; set; }
    public Task<IReadOnlyList<OpenPuckDevice>> ScanAsync(CancellationToken token) { Scans++; return Task.FromResult<IReadOnlyList<OpenPuckDevice>>(Devices.ToArray()); }
    public Task ConnectAsync(OpenPuckDevice device, CancellationToken token) { Connections++; Device = device; IsConnected = true; return Task.CompletedTask; }
    public async Task<ProfileConfiguration> ReadAsync(bool includeDesktopMap, CancellationToken token)
    {
        Reads++;
        if (BeforeRead is not null) await BeforeRead(token);
        return new(new Dictionary<byte, byte>(Fields), includeDesktopMap ? ProfileConfiguration.CloneMap(Map) : null);
    }
    public Task SetFieldAsync(byte field, byte value, CancellationToken token)
    {
        if (FailOnWrite == Writes.Count + 1) throw new IOException("Write failed");
        Writes.Add((field, value)); if (!IgnoreWrites) Fields[field] = value;
        return Task.CompletedTask;
    }
    public Task SetDesktopMapAsync(IReadOnlyList<LizardBinding> map, CancellationToken token)
    {
        if (FailMapWrite) throw new IOException("Map write failed");
        MapWrites++; if (!IgnoreWrites) Map = ProfileConfiguration.CloneMap(map);
        return Task.CompletedTask;
    }
}

internal sealed class ProfileTestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-10-28T12:00:00Z");
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan time) => _now += time;
}
