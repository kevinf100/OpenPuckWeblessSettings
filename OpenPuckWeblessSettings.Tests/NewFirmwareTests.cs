using System.Buffers.Binary;
using System.Text.Json;
using OpenPuckWeblessSettings.Services;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Tests;

public sealed class NewFirmwareTests
{
    internal static byte[] Payload(byte version = 22)
    {
        var p = new byte[195]; p[0] = version; p[2] = 16; p[23] = 3; p[24] = 1; p[25] = 4;
        p[51] = 150; p[52] = 2; p[53] = 10; p[179] = 0xEE;
        p[180] = 9; p[181] = 10; p[182] = 11; p[183] = 12; p[184] = 1;
        for (var i = 0; i < 8; i++) p[185 + i] = (byte)(i % 3);
        p[193] = 6; p[194] = 0x52; return p;
    }

    internal static byte[] RfPayload()
    {
        var p = new byte[13 + 14 * 9 + 28]; p[0] = 1; p[1] = 8; p[2] = 18; p[4] = 18; p[5] = 14;
        p[6] = 2; p[7] = 3; p[9] = 42;
        for (var i = 0; i < 14; i++)
        {
            var q = 13 + i * 9; p[q] = (byte)(18 + i * 4); p[q+1] = (byte)(65 + i); p[q+2] = 1;
            p[q+3] = 98; p[q+4] = 99; p[q+5] = 80; p[q+6] = 4;
        }
        return p;
    }

    [Theory]
    [InlineData(17, false, false, false, false)]
    [InlineData(18, true, false, false, false)]
    [InlineData(19, true, true, false, false)]
    [InlineData(20, true, true, true, false)]
    [InlineData(21, true, true, true, true)]
    [InlineData(22, true, true, true, true)]
    public void ParsesVersionedSettingsWithoutTreatingReservedBytesAsSettings(byte version, bool dpad, bool gyro, bool pads, bool rumble)
    {
        var status = OpenPuckStatusParser.ParsePuck(Payload(version));
        var fields = OpenPuckSettingsDraft.FromStatus(status).ToFieldMap();
        Assert.Equal(dpad, fields.ContainsKey(34)); Assert.Equal(gyro, fields.ContainsKey(38));
        Assert.Equal(pads, fields.ContainsKey(80)); Assert.Equal(rumble, fields.ContainsKey(39));
        Assert.Equal(version < 19, fields.ContainsKey(23)); Assert.Equal(version < 19 || version >= 21, fields.ContainsKey(22));
        if (dpad) Assert.Equal((byte)12, fields[37]);
        if (pads) Assert.Equal((byte)1, fields[87]);
        if (rumble) { Assert.Equal((byte)6, fields[39]); Assert.Equal((byte)150, fields[22]); Assert.True(status.EmulateSteamMachine); }
    }

    [Fact]
    public void ShortPayloadDoesNotInventNewSettingsAndRfMarkerIsNotSteamMachine()
    {
        var p = Payload();
        var shortStatus = OpenPuckStatusParser.ParsePuck(p[..180]);
        Assert.Null(shortStatus.DpadChords); Assert.Null(shortStatus.PadStick); Assert.Null(shortStatus.RumbleStyle);
        p[179] = 0x52; p[194] = 0;
        var status = OpenPuckStatusParser.ParsePuck(p);
        Assert.True(status.HasRfRecovery); Assert.False(status.EmulateSteamMachine); Assert.False(status.LandAll87);
    }

    [Theory]
    [InlineData(17)] [InlineData(20)] [InlineData(21)] [InlineData(22)]
    public async Task MapLoadSaveResetUsesCorrectCommandsAndAccumulatesFragments(byte version)
    {
        var transport = new FirmwareTransport(version) { FragmentSize = 31 };
        await using var session = new OpenPuckSession(transport);
        await session.ConnectAsync(ProfileTestData.Puck, default);
        var client = new OpenPuckClient(session);
        var mask = version >= 20 ? (1UL << 39) | (1UL << 35) | 1 : (1UL << 35) | 1;
        var map = Enumerable.Range(0, 32).Select(_ => ProfileTestData.Binding() with { TriggerMask = mask }).ToArray();
        var saved = await client.SaveLizardMapAsync(map, default);
        Assert.Equal(32, saved.Count); Assert.All(saved, binding => Assert.Equal(mask, binding.TriggerMask));
        var loaded = await client.LoadLizardMapAsync(default);
        Assert.True(ProfileConfiguration.MapsEqual(saved, loaded));
        var ops = LizardMapCodec.Operations(version);
        Assert.Contains(transport.Writes, command => command[0] == ops.Set && command.Length == (version >= 20 ? 26 : 18));
        Assert.Contains(transport.Writes, command => command.SequenceEqual(new[] { ops.Dump }));
        Assert.Single(await client.ResetLizardMapAsync(default));
        Assert.Contains(transport.Writes, command => command.SequenceEqual(new[] { ops.Reset }));
    }

    [Fact]
    public async Task UnrepresentableMapFailsBeforeBeginEdit()
    {
        var transport = new FirmwareTransport(17);
        await using var session = new OpenPuckSession(transport); await session.ConnectAsync(ProfileTestData.Puck, default);
        var client = new OpenPuckClient(session);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SaveLizardMapAsync([ProfileTestData.Binding() with { TriggerMask = 1UL << 39 }], default));
        Assert.DoesNotContain(transport.Writes, command => command[0] == 0x13);
        Assert.Throws<InvalidDataException>(() => LizardMapCodec.ToLegacy(1UL << 28));
    }

    [Fact]
    public void LegacyVirtualDirectionsTranslateWithoutAliasingPhysicalInputs()
    {
        Assert.Equal((1UL << 35) | 1, LizardMapCodec.FromLegacy(0x80000001));
        Assert.Equal(0x80000001u, LizardMapCodec.ToLegacy((1UL << 35) | 1));
        var binding = ProfileTestData.Binding() with { TriggerMask = (1UL << 63) | (1UL << 39), HoldMask = 1UL << 28 };
        var encoded = LizardMapCodec.Encode(0, binding, 22);
        var decoded = Assert.Single(LizardMapCodec.Decode([0xAA, 1, .. encoded[2..]], 24));
        Assert.Equal(binding.TriggerMask, decoded.TriggerMask); Assert.Equal(binding.HoldMask, decoded.HoldMask);
    }

    [Fact]
    public void ProfilesPersistNativeMasksAndMigrateLegacyMasksOnce()
    {
        var document = ProfileTestData.Document();
        document.DefaultProfile!.DesktopMap = [ProfileTestData.Binding() with { TriggerMask = 1UL << 39 }];
        var roundtrip = ProfileStore.Deserialize(ProfileStore.Serialize(document));
        Assert.Equal(1UL << 39, roundtrip.DefaultProfile!.DesktopMap![0].TriggerMask);
        document.Version = 1; document.DefaultProfile.DesktopMap = [ProfileTestData.Binding() with { TriggerMask = 0x80000001 }];
        var migrated = ProfileStore.Deserialize(ProfileStore.Serialize(document));
        Assert.Equal(2, migrated.Version); Assert.Equal((1UL << 35) | 1, migrated.DefaultProfile!.DesktopMap![0].TriggerMask);
        Assert.Equal(migrated.DefaultProfile.DesktopMap[0].TriggerMask, ProfileStore.Deserialize(ProfileStore.Serialize(migrated)).DefaultProfile!.DesktopMap![0].TriggerMask);
    }

    [Fact]
    public void LegacyDefaultsWithoutPerTypeSettingsRemainLoadable()
    {
        var document = ProfileTestData.Document();
        document.DefaultProfile!.DesktopMap = null;
        document.DefaultProfile.Fields = document.DefaultProfile.Fields.Where(pair => pair.Key < 40).ToDictionary();
        document.Version = 1;
        var loaded = ProfileStore.Deserialize(JsonSerializer.Serialize(document));
        Assert.Equal((byte)9, loaded.DefaultProfile!.ProtocolVersion);
        ProfileConfiguration.Compose(loaded.DefaultProfile, loaded.DefaultProfile).ValidateFor(OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, 9));
    }

    [Fact]
    public void NewProfilesCaptureAllSettingsAndRequireCompatibleDefault()
    {
        var fields = OpenPuckSettingsDraft.FromStatus(OpenPuckStatusParser.ParsePuck(Payload())).ToFieldMap()
            .Where(pair => ProfileFields.IsSupported(pair.Key, OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, 22))).ToDictionary();
        var baseline = new ConfigurationProfile { ProtocolVersion = 22, Fields = fields, DesktopMap = [] };
        var configuration = ProfileConfiguration.Compose(baseline, new ConfigurationProfile { Fields = new() { [39] = 2, [87] = 2, [37] = 12 } });
        configuration.ValidateFor(OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, 22));
        Assert.Equal((byte)2, configuration.Fields[39]);
        Assert.Throws<InvalidDataException>(() => configuration.ValidateFor(OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, 17)));
        var legacy = ProfileConfiguration.Compose(ProfileTestData.Default(), ProfileTestData.Game());
        Assert.Throws<InvalidDataException>(() => legacy.ValidateFor(OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, 22)));
    }

    [Fact]
    public async Task BackupV3RoundTripsNewSettingsAndClearsAnEmptyDesktopMap()
    {
        var transport = new FirmwareTransport(22);
        await using var session = new OpenPuckSession(transport); await session.ConnectAsync(ProfileTestData.Puck, default);
        var backup = new OpenPuckBackupService(new OpenPuckClient(session));
        var exported = await backup.ExportAsync([ProfileTestData.Binding() with { TriggerMask = 1UL << 39 }], default);
        var document = OpenPuckBackupService.Deserialize(OpenPuckBackupService.Serialize(exported));
        Assert.Equal(3, document.Version); Assert.Equal(2, document.Config.LizardMapFormat);
        Assert.Equal(1UL << 39, document.Config.LizardMap![0].TriggerMask);
        Assert.Equal([9, 10, 11, 12], document.Config.DpadChords!); Assert.Equal((byte)6, document.Config.RumbleStyle);
        await backup.ImportAsync(document with { Config = document.Config with { LizardMap = [] } }, null, default);
        Assert.Contains(transport.Writes, command => command.SequenceEqual(new byte[] { 0x13, 0 }));
        Assert.Contains(transport.Writes, command => command.SequenceEqual(new byte[] { 0x02, 39, 6 }));
        Assert.Contains(transport.Writes, command => command.SequenceEqual(new byte[] { 0x02, 22, 150 }));
        Assert.DoesNotContain(transport.Writes, command => command.Length == 3 && command[0] == 2 && command[1] is 23 or 24);
    }

    [Fact]
    public async Task LegacyBackupConvertsRumbleAndLeavesAbsentNewSettingsAlone()
    {
        var transport = new FirmwareTransport(22);
        await using var session = new OpenPuckSession(transport); await session.ConnectAsync(ProfileTestData.Puck, default);
        var backup = new OpenPuckBackupService(new OpenPuckClient(session));
        var legacy = new OpenPuckBackupDocument { Bonds = Enumerable.Range(0,4).Select(i => new OpenPuckBackupBond(i, false, "")).ToArray(),
            Config = new() { MouseDivisor = 16, Rumble = 180 } };
        await backup.ImportAsync(legacy, null, default);
        Assert.Contains(transport.Writes, command => command.SequenceEqual(new byte[] { 2, 22, 90 }));
        Assert.DoesNotContain(transport.Writes, command => command.Length == 3 && command[0] == 2 && command[1] is >= 34 and <= 39);
    }

    [Fact]
    public async Task AbsentOptionalSettingsAreNotReplayed()
    {
        var transport = new FirmwareTransport(22);
        await using var session = new OpenPuckSession(transport); await session.ConnectAsync(ProfileTestData.Puck, default);
        var json = """
            {"magic":"openpuck-backup","version":1,"bonds":[{"slot":0,"used":false},{"slot":1,"used":false},{"slot":2,"used":false},{"slot":3,"used":false}],
             "config":{"mode":0,"mDiv":16,"mFric":0,"persistMode":1,"chord":[3,1,4]}}
            """;
        var document = OpenPuckBackupService.Deserialize(json);
        Assert.Null(document.Config.Rumble);
        await new OpenPuckBackupService(new OpenPuckClient(session)).ImportAsync(document, null, default);
        Assert.DoesNotContain(transport.Writes, command => command.Length == 3 && command[0] == 2 && command[1] is 22 or 23 or 24 or >= 34 and <= 39);
    }

    [Fact]
    public async Task IncompatibleBackupFailsBeforeAnyRestoreWrite()
    {
        var transport = new FirmwareTransport(17);
        await using var session = new OpenPuckSession(transport); await session.ConnectAsync(ProfileTestData.Puck, default);
        var document = new OpenPuckBackupDocument { Bonds = Enumerable.Range(0,4).Select(i => new OpenPuckBackupBond(i, false, "")).ToArray(),
            Config = new() { DpadChords = [1,2,3,4] } };
        await Assert.ThrowsAsync<InvalidDataException>(() => new OpenPuckBackupService(new OpenPuckClient(session)).ImportAsync(document, null, default));
        Assert.All(transport.Writes, command => Assert.Equal((byte)1, command[0]));
    }

    [Fact]
    public async Task RfRepliesUseTheirOwnMarkerAndSupportFragmentation()
    {
        var transport = new FirmwareTransport(22) { FragmentSize = 17 };
        await using var session = new OpenPuckSession(transport); await session.ConnectAsync(ProfileTestData.Puck, default);
        var status = await new OpenPuckClient(session).RfCommandAsync(98, 1, default);
        Assert.Equal(14, status.Channels.Count); Assert.Equal((byte)18, status.CurrentChannel); Assert.Equal(42u, status.JournalSequence);
        Assert.Contains(transport.Writes, command => command.SequenceEqual(new byte[] { 2, 98, 1 }));
    }

    [Fact]
    public void RfTrailersAreOptionalAndElapsedTimeIsFullWidth()
    {
        var p = RfPayload(); var tail = 13 + 14 * 9;
        p[1] = 0x13; p[tail] = 4; p[tail+4] = 9; p[tail+10] = 7; p[tail+12] = 2; p[tail+18] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(tail + 20), 1UL << 40);
        var status = RfRecoveryStatus.Parse(p);
        Assert.Equal(1UL << 40, status.HandoffElapsedMs); Assert.True(status.Busy); Assert.True(status.BuilderActive);
        Assert.Equal((byte)7, status.BuilderFailure); Assert.Equal((byte)2, status.WaitReason); Assert.Equal((byte)1, status.SurveyFailure);
        Assert.Equal(0UL, RfRecoveryStatus.Parse(p[..tail]).HandoffElapsedMs);
        Assert.Throws<InvalidDataException>(() => RfRecoveryStatus.Parse(p[..(tail - 1)]));
        p[0] = 99; Assert.Throws<InvalidDataException>(() => RfRecoveryStatus.Parse(p));
    }
}

internal sealed class FirmwareTransport(byte version) : IOpenPuckUsbTransport
{
    private readonly Queue<byte[]> _replies = new();
    private byte[][] _map = [];
    public byte[] StatusPayload { get; } = NewFirmwareTests.Payload(version);
    public List<byte[]> Writes { get; } = [];
    public int FragmentSize { get; set; } = 256;
    public bool IsConnected { get; private set; }
    public Task<IReadOnlyList<OpenPuckDevice>> ScanAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<OpenPuckDevice>>([ProfileTestData.Puck]);
    public Task ConnectAsync(OpenPuckDevice device, CancellationToken token) { IsConnected = true; return Task.CompletedTask; }
    public Task DisconnectAsync() { IsConnected = false; return Task.CompletedTask; }
    public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    public Task<byte[]> ReadAsync(int length, TimeSpan timeout, CancellationToken token)
    { token.ThrowIfCancellationRequested(); return _replies.Count > 0 ? Task.FromResult(_replies.Dequeue()) : Task.FromException<byte[]>(new TimeoutException()); }
    private void Reply(byte marker, byte[] payload, bool map = false)
    {
        byte[] frame = [marker, map ? (byte)_map.Length : (byte)payload.Length, .. payload];
        foreach (var chunk in frame.Chunk(FragmentSize)) _replies.Enqueue(chunk);
    }
    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var command = data.ToArray(); Writes.Add(command);
        var ops = LizardMapCodec.Operations(version);
        if (command[0] == 1 || command[0] == 0x0D || command[0] == 2 && command[1] < 97) Reply(0xA5, StatusPayload);
        else if (command[0] == 2 && command[1] >= 97) Reply(0xAD, NewFirmwareTests.RfPayload());
        else if (command[0] == 9) { var bonds = new byte[98]; bonds[0] = 1; Reply(0xA7, bonds); }
        else if (command[0] == 0x13) _map = new byte[command[1]][];
        else if (command[0] == ops.Set) _map[command[1]] = command[2..];
        else if (command[0] == ops.Dump || command[0] == ops.Save) Reply(0xAA, _map.SelectMany(row => row).ToArray(), true);
        else if (command[0] == ops.Reset)
        { _map = [LizardMapCodec.Encode(0, ProfileTestData.Binding(), version)[2..]]; Reply(0xAA, _map[0], true); }
        return Task.CompletedTask;
    }
}
