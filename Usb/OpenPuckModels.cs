using System.Text.Json.Serialization;

namespace OpenPuckWeblessSettings.Usb;

public enum OpenPuckTargetKind
{
    Puck,
    ReversePuck
}

public sealed record OpenPuckCapabilities(
    bool HasSettings,
    bool HasPerControllerSettings,
    bool HasMultiControllerStatus,
    bool HasDiagnostics,
    bool HasFirmwareUpdater,
    bool HasLizardMap,
    bool HasBackup)
{
    public byte ProtocolVersion { get; init; } = 17;
    public bool SupportsField(byte id) => HasSettings && (id switch
    {
        22 => ProtocolVersion < 19 || ProtocolVersion >= 21,
        23 or 24 => ProtocolVersion >= 6 && ProtocolVersion < 19,
        29 => ProtocolVersion >= 14,
        >= 34 and <= 37 => ProtocolVersion >= 18,
        38 => ProtocolVersion >= 19,
        39 => ProtocolVersion >= 21,
        >= 80 and <= 87 => ProtocolVersion >= 20,
        >= 40 and <= 75 => HasPerControllerSettings && ((id - 40) % 9 != 8 || ProtocolVersion >= 17),
        _ => id is 1 or 2 or 16 or 17 or 18 or 19
    });

    public static OpenPuckCapabilities For(OpenPuckTargetKind kind, byte protocolVersion) =>
        kind == OpenPuckTargetKind.ReversePuck
            ? new(false, false, false, false, true, false, false)
            : new OpenPuckCapabilities(
                HasSettings: true,
                HasPerControllerSettings: protocolVersion >= 10,
                HasMultiControllerStatus: protocolVersion >= 8,
                HasDiagnostics: protocolVersion >= 11,
                HasFirmwareUpdater: protocolVersion >= 15,
                HasLizardMap: protocolVersion >= 16,
                HasBackup: protocolVersion >= 10) { ProtocolVersion = protocolVersion };
}

public sealed record OpenPuckTargetProfile(
    OpenPuckTargetKind Kind,
    byte ProtocolVersion,
    string BuildId,
    bool DirtyBuild,
    OpenPuckCapabilities Capabilities);

public sealed record ControllerSlotStatus(
    int Slot,
    bool Linked,
    byte BatteryPercent,
    byte RssiMagnitude,
    ushort PollsPerSecond,
    ushort DeliveredPerSecond,
    ushort NewPerSecond,
    byte CrcFailures,
    byte NoRxFailures,
    byte RelayFailures);

public sealed record PuckStatusSnapshot(
    byte ProtocolVersion,
    byte Mode,
    byte MouseDivisor,
    byte MouseFriction,
    bool RadioPeerLinked,
    ushort DeliveredPerSecond,
    ushort NewPerSecond,
    bool PersistMode,
    byte[] Chords,
    ushort PollsPerSecond,
    ushort LoopMicroseconds,
    byte WorstStage,
    ushort WorstStageMicroseconds,
    ushort PollMicroseconds,
    byte BatteryPercent,
    byte RssiMagnitude,
    bool DirtyBuild,
    string BuildId,
    byte RumbleScale,
    byte SwitchProRate,
    byte SwitchGyroScale,
    short AccelX,
    short AccelY,
    short AccelZ,
    IReadOnlyList<ControllerSlotStatus> Slots,
    byte[][] PerTypeSettings,
    byte ResetReason,
    uint RawResetReason,
    byte HangStage,
    uint HangProgramCounter,
    uint HangLinkRegister,
    ushort UsbdFreeStackWords,
    ushort RelayFramesPerSecond,
    byte LowFrequencyClock,
    byte HighFrequencyClock,
    ushort MicrosecondsPerMillisecond,
    byte LoopStage,
    ushort LoopStallMilliseconds,
    byte CrcFailures,
    byte NoRxFailures,
    byte HealCount,
    ushort RingFaults,
    bool LandAll87,
    byte[] RawPayload)
{
    public IReadOnlyDictionary<byte,byte> RuntimeSettings => RawPayload.Length < 22 ? new Dictionary<byte,byte>() :
        new Dictionary<byte,byte> { [10]=RawPayload[17], [11]=RawPayload[18], [12]=RawPayload[19], [14]=RawPayload[20], [15]=RawPayload[21] };
    public byte BondedSlotCount { get; init; }
    public byte[]? DpadChords { get; init; }
    public byte? SwitchGyroLegacy { get; init; }
    public byte[][]? PadStick { get; init; }
    public byte? RumbleStyle { get; init; }
    public bool EmulateSteamMachine => RawPayload.Length > 179 && RawPayload[179] == 0xEE;
    public bool HasRfRecovery => RawPayload.Length > 194 && RawPayload[194] == 0x52 || RawPayload.Length > 179 && RawPayload[179] == 0x52;
}

public sealed record ReversePuckBond(
    byte Slot,
    bool Alive,
    byte[] PuckUuid,
    byte[] IdentityUuid,
    string Serial);

public sealed record ReversePuckStatusSnapshot(
    byte ProtocolVersion,
    bool ForwardingDeck,
    bool RadioLinked,
    IReadOnlyList<ReversePuckBond> Bonds,
    byte[] RawPayload);

public sealed record OpenPuckSettingsDraft
{
    public byte ProtocolVersion { get; init; } = 17;
    public byte[]? DpadChords { get; init; }
    public byte? SwitchGyroLegacy { get; init; }
    public byte[][]? PadStick { get; init; }
    public byte? RumbleStyle { get; init; }

    public byte Mode { get; init; }
    public byte MouseDivisor { get; init; }
    public byte MouseFriction { get; init; }
    public byte RumbleScale { get; init; }
    public bool PersistMode { get; init; }
    public byte[] Chords { get; init; } = [3, 1, 4];
    public byte SwitchProRate { get; init; } = 2;
    public byte SwitchGyroScale { get; init; } = 10;
    public byte[][] PerTypeSettings { get; init; } = Enumerable.Range(0, 4).Select(_ => new byte[9]).ToArray();
    public bool LandAll87 { get; init; }

    public static OpenPuckSettingsDraft FromStatus(PuckStatusSnapshot status) => new()
    {
        ProtocolVersion = status.ProtocolVersion,
        DpadChords = status.DpadChords?.ToArray(),
        SwitchGyroLegacy = status.SwitchGyroLegacy,
        PadStick = status.PadStick?.Select(row => row.ToArray()).ToArray(),
        RumbleStyle = status.RumbleStyle,
        Mode = status.Mode,
        MouseDivisor = status.MouseDivisor,
        MouseFriction = status.MouseFriction,
        RumbleScale = status.RumbleScale,
        PersistMode = status.PersistMode,
        Chords = status.Chords.ToArray(),
        SwitchProRate = status.SwitchProRate,
        SwitchGyroScale = status.SwitchGyroScale,
        PerTypeSettings = status.PerTypeSettings.Select(row => row.ToArray()).ToArray(),
        LandAll87 = status.LandAll87
    };

    public IReadOnlyDictionary<byte, byte> ToFieldMap()
    {
        var fields = new SortedDictionary<byte, byte>
        {
            [1] = MouseDivisor,
            [2] = MouseFriction,
            [16] = PersistMode ? (byte)1 : (byte)0,
            [17] = Chords.ElementAtOrDefault(0),
            [18] = Chords.ElementAtOrDefault(1),
            [19] = Chords.ElementAtOrDefault(2),
            [22] = RumbleScale,
            [23] = SwitchProRate,
            [24] = SwitchGyroScale,
            [29] = LandAll87 ? (byte)1 : (byte)0
        };
        for (var type = 0; type < Math.Min(4, PerTypeSettings.Length); type++)
        {
            for (var index = 0; index < Math.Min(9, PerTypeSettings[type].Length); index++)
            {
                fields[(byte)(40 + type * 9 + index)] = PerTypeSettings[type][index];
            }
        }
        if (DpadChords is { Length: 4 })
            for (var i = 0; i < 4; i++) fields[(byte)(34 + i)] = DpadChords[i];
        if (SwitchGyroLegacy is { } gyro) fields[38] = gyro;
        if (RumbleStyle is { } style) fields[39] = style;
        if (PadStick is not null)
            for (var t = 0; t < Math.Min(4, PadStick.Length); t++)
                for (var pad = 0; pad < Math.Min(2, PadStick[t].Length); pad++) fields[(byte)(80 + t * 2 + pad)] = PadStick[t][pad];
        var capabilities = OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, ProtocolVersion);
        return fields.Where(pair => capabilities.SupportsField(pair.Key)).ToDictionary();
    }
}

public sealed record LizardBinding
{
    [JsonPropertyName("outType")]
    public byte OutputType { get; init; }

    [JsonPropertyName("od")]
    public byte[] OutputData { get; init; } = new byte[7];

    [JsonPropertyName("trig")]
    public ulong TriggerMask { get; init; }

    [JsonPropertyName("hold")]
    public ulong HoldMask { get; init; }
}

public sealed record OpenPuckBackupBond(
    [property: JsonPropertyName("slot")] int Slot,
    [property: JsonPropertyName("used")] bool Used,
    [property: JsonPropertyName("rec")] string Record);

public sealed record OpenPuckBackupType
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("padStick")] public byte[]? PadStick { get; init; }
    [JsonPropertyName("back")] public byte[] Back { get; init; } = new byte[4];
    [JsonPropertyName("qam")] public byte Qam { get; init; }
    [JsonPropertyName("abSwap")] public byte AbSwap { get; init; }
    [JsonPropertyName("pad")] public byte Pad { get; init; }
    [JsonPropertyName("led")] public byte Led { get; init; }
    [JsonPropertyName("rumble")] public byte Rumble { get; init; } = 1;
}

public sealed record OpenPuckBackupConfig
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("protocolVersion")] public byte? ProtocolVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("lizardMapFormat")] public int? LizardMapFormat { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("chordD")] public byte[]? DpadChords { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("swGyroLegacy")] public byte? SwitchGyroLegacy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("rumbleStyle")] public byte? RumbleStyle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("emulateSteamMachine")] public byte? EmulateSteamMachine { get; init; }

    [JsonPropertyName("mode")] public byte Mode { get; init; }
    [JsonPropertyName("mDiv")] public byte MouseDivisor { get; init; }
    [JsonPropertyName("mFric")] public byte MouseFriction { get; init; }
    [JsonPropertyName("persistMode")] public byte PersistMode { get; init; }
    [JsonPropertyName("chord")] public byte[] Chords { get; init; } = [3, 1, 4];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("rumble")] public byte? Rumble { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("swProRate")] public byte? SwitchProRate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("swGyro10")] public byte? SwitchGyroScale { get; init; }
    [JsonPropertyName("types")] public OpenPuckBackupType[] Types { get; init; } = [];
    [JsonPropertyName("lizardMap")] public LizardBinding[]? LizardMap { get; init; }
}

public sealed record OpenPuckBackupDocument
{
    [JsonPropertyName("magic")] public string Magic { get; init; } = "openpuck-backup";
    [JsonPropertyName("version")] public int Version { get; init; } = 2;
    [JsonPropertyName("bonds")] public OpenPuckBackupBond[] Bonds { get; init; } = [];
    [JsonPropertyName("config")] public OpenPuckBackupConfig Config { get; init; } = new();
}

public sealed record FirmwareImage(string Name, byte[] Data, uint Crc32, bool SupportsPanelUpdates);

public sealed record FirmwareRelease(
    string Tag,
    string Name,
    bool IsPrerelease,
    DateTimeOffset PublishedAt,
    Uri? StandardAsset,
    Uri? FactoryResetAsset);

public sealed record FirmwareUpdateProgress(string Stage, int? Percent, long BytesTransferred, long TotalBytes);

public sealed record FirmwareAcknowledgement(byte Status, uint NextOffset);

