using System.Buffers.Binary;

namespace OpenPuckWeblessSettings.Usb;

public sealed record RfChannelStatus(byte Channel, byte AmbientRssi, byte Designation, byte WorstPercent, byte MeanPercent,
    byte Confidence, byte Trials, byte Penalty, byte RecentOrder);

public sealed record RfRecoveryStatus(byte Flags, byte CurrentChannel, byte TargetChannel, byte StartupChannel,
    byte JournalWrites, ushort AmbientGeneration, uint JournalSequence, IReadOnlyList<RfChannelStatus> Channels)
{
    public byte HandoffPhase { get; init; }
    public ulong HandoffElapsedMs { get; init; }
    public byte HandoffOldChannel { get; init; }
    public byte BuilderPhase { get; init; }
    public byte BuilderIndex { get; init; }
    public byte BuilderChannel { get; init; }
    public byte BuilderProgress { get; init; }
    public byte BuilderParticipantMask { get; init; }
    public byte BuilderBestChannel { get; init; }
    public byte BuilderFailure { get; init; }
    public byte SurveyChannel { get; init; }
    public byte WaitReason { get; init; }
    public ushort NeutralMs { get; init; }
    public byte CooldownSeconds { get; init; }
    public byte FailedTarget { get; init; }
    public byte SurveyRetry { get; init; }
    public byte SurveyFailure { get; init; }
    public byte SurveyFailureChannel { get; init; }
    public bool SurveyActive => (Flags & 3) != 0;
    public bool HandoffActive => (Flags & 16) != 0;
    public bool BuilderActive => BuilderPhase is >= 1 and <= 9;
    public bool Busy => SurveyActive || HandoffActive || BuilderActive;

    public static RfRecoveryStatus Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 13 || payload[0] != 1) throw new InvalidDataException("Unsupported or truncated RF status header.");
        var count = payload[5];
        var tail = 13 + count * 9;
        if (tail > payload.Length) throw new InvalidDataException("Truncated RF channel table.");
        var channels = new List<RfChannelStatus>();
        for (var i = 0; i < count; i++)
        {
            var row = payload.Slice(13 + i * 9, 9);
            channels.Add(new(row[0], row[1], row[2], row[3], row[4], row[5], row[6], row[7], row[8]));
        }
        if (channels.Select(channel => channel.Channel).Distinct().Count() != channels.Count) throw new InvalidDataException("Duplicate RF channels.");
        var data = payload[tail..].ToArray();
        byte At(int i) => i < data.Length ? data[i] : (byte)0;
        ushort U16(int i) => i + 2 <= data.Length ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i)) : (ushort)0;
        return new(payload[1], payload[2], payload[3], payload[4], payload[6],
            BinaryPrimitives.ReadUInt16LittleEndian(payload[7..]), BinaryPrimitives.ReadUInt32LittleEndian(payload[9..]), channels)
        {
            HandoffPhase = At(0), HandoffElapsedMs = data.Length >= 28 ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(20)) : U16(1), HandoffOldChannel = At(3),
            BuilderPhase = At(4), BuilderIndex = At(5), BuilderChannel = At(6), BuilderProgress = At(7), BuilderParticipantMask = At(8),
            BuilderBestChannel = At(9), BuilderFailure = At(10), SurveyChannel = At(11), WaitReason = At(12), NeutralMs = U16(13),
            CooldownSeconds = At(15), FailedTarget = At(16), SurveyRetry = At(17), SurveyFailure = At(18), SurveyFailureChannel = At(19)
        };
    }
}
