using System.Buffers.Binary;

namespace OpenPuckWeblessSettings.Usb;

public sealed partial class OpenPuckClient(OpenPuckSession session)
{
    public OpenPuckSession Session => session;

    public async Task<PuckStatusSnapshot> RefreshPuckAsync(CancellationToken cancellationToken)
    {
        var frame = await session.ExchangeAsync([0x01], 0xA5, 12, TimeSpan.FromSeconds(2), cancellationToken);
        return OpenPuckStatusParser.ParsePuck(frame.Payload);
    }

    public async Task<PuckStatusSnapshot> SetFieldAsync(byte field, byte value, CancellationToken cancellationToken)
    {
        var frame = await session.ExchangeAsync([0x02, field, value], 0xA5, 12, TimeSpan.FromSeconds(2), cancellationToken);
        return OpenPuckStatusParser.ParsePuck(frame.Payload);
    }

    public async Task<IReadOnlyList<byte>> ApplySettingsAsync(
        OpenPuckSettingsDraft original,
        OpenPuckSettingsDraft draft,
        IProgress<(int Completed, int Total, byte Field)>? progress,
        CancellationToken cancellationToken)
    {
        var before = original.ToFieldMap();
        var dirty = draft.ToFieldMap().Where(pair => !before.TryGetValue(pair.Key, out var value) || value != pair.Value).ToArray();
        var accepted = new List<byte>();
        for (var index = 0; index < dirty.Length; index++)
        {
            await SetFieldAsync(dirty[index].Key, dirty[index].Value, cancellationToken);
            accepted.Add(dirty[index].Key);
            progress?.Report((index + 1, dirty.Length, dirty[index].Key));
        }
        return accepted;
    }

    public Task SwitchModeAsync(byte mode, CancellationToken cancellationToken) => SendImmediateAsync([0x03, mode], cancellationToken);
    public Task StartCaptureAsync(CancellationToken cancellationToken) => SendImmediateAsync([0x05, 1], cancellationToken);
    public Task StopCaptureAsync(CancellationToken cancellationToken) => SendImmediateAsync([0x05, 0], cancellationToken);
    public Task ClearHapticsAsync(CancellationToken cancellationToken) => SendImmediateAsync([0x07], cancellationToken);
    public Task PowerOffControllerAsync(CancellationToken cancellationToken) => SendImmediateAsync([0x08], cancellationToken);
    public Task RebootDebugCdcAsync(CancellationToken cancellationToken) => SendImmediateAsync([0x02, 20, 1], cancellationToken);
    public Task RebootSerialDfuAsync(CancellationToken cancellationToken) => SendImmediateAsync([0x0B], cancellationToken);
    public Task RebootUf2DfuAsync(CancellationToken cancellationToken) => SendImmediateAsync([0x0C], cancellationToken);
    public Task SetStabilityTestAsync(bool enabled, CancellationToken cancellationToken) => SendImmediateAsync([0x0F, enabled ? (byte)1 : (byte)0], cancellationToken);
    public Task FactoryEraseAsync(CancellationToken cancellationToken) => SendImmediateAsync([0x0A, (byte)'E', (byte)'R', (byte)'S'], cancellationToken);
    public Task WipeBoardAsync(CancellationToken cancellationToken) => SendImmediateAsync([0x25, (byte)'W', (byte)'I', (byte)'P', (byte)'E'], cancellationToken);
    public Task RemoveReversePuckBondAsync(byte slot, CancellationToken cancellationToken) => SendImmediateAsync([0x30, slot], cancellationToken);

    public async Task<byte[]> ExportBondsAsync(CancellationToken cancellationToken)
    {
        var frame = await session.ExchangeAsync([0x09], 0xA7, 98, TimeSpan.FromSeconds(3), cancellationToken);
        return frame.Payload;
    }

    public async Task<IReadOnlyList<LizardBinding>> LoadLizardMapAsync(CancellationToken cancellationToken)
    {
        return await session.ExclusiveAsync(async token =>
        {
            await session.WriteRawAsync([LizardMapCodec.Operations(MapVersion).Dump], token);
            return await ReadLizardMapAsync(token);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<LizardBinding>> SaveLizardMapAsync(
        IEnumerable<LizardBinding> bindings,
        CancellationToken cancellationToken)
    {
        var valid = bindings.Where(binding => binding.OutputType != 0).ToArray();
        Services.ProfileFields.ValidateMap(valid);
        if (valid.Length > 32) throw new InvalidDataException("A Desktop map supports at most 32 bindings.");
        var commands = valid.Select((binding, index) => LizardMapCodec.Encode(index, binding, MapVersion)).ToArray();
        return await session.ExclusiveAsync(async token =>
        {
            await session.WriteRawAsync([(byte)0x13, (byte)valid.Length], token);
            for (var index = 0; index < valid.Length; index++)
            {
                await session.WriteRawAsync(commands[index], token);
            }
            await session.WriteRawAsync([LizardMapCodec.Operations(MapVersion).Save], token);
            return await ReadLizardMapAsync(token);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<LizardBinding>> ResetLizardMapAsync(CancellationToken cancellationToken)
    {
        return await session.ExclusiveAsync(async token =>
        {
            await session.WriteRawAsync([LizardMapCodec.Operations(MapVersion).Reset], token);
            return await ReadLizardMapAsync(token);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<OpenPuckFrame>> LoadFlightRecorderAsync(CancellationToken cancellationToken)
    {
        return await session.ExclusiveAsync(async token =>
        {
            var frames = new List<OpenPuckFrame>();
            var restart = true;
            for (var batch = 0; batch < 128; batch++)
            {
                await session.WriteRawAsync([0x10, restart ? (byte)1 : (byte)0], token);
                restart = false;
                var bytes = await session.ReadRawAsync(256, TimeSpan.FromSeconds(2), token);
                var parsed = OpenPuckFrameCodec.Parse(bytes).Where(frame => frame.Marker == 0xA8).ToArray();
                frames.AddRange(parsed);
                if (parsed.Any(frame => frame.Payload.Length > 0 && frame.Payload[0] == 0)) break;
            }
            return frames;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<OpenPuckFrame>> DrainCaptureAsync(CancellationToken cancellationToken)
    {
        return await session.ExclusiveAsync(async token =>
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
            bounded.CancelAfter(TimeSpan.FromSeconds(8));
            var frames = new List<OpenPuckFrame>(); var pending = new List<byte>();
            for (var guard = 0; guard < 400; guard++)
            {
                if (pending.Count == 0) await session.WriteRawAsync([0x06], bounded.Token);
                pending.AddRange(await session.ReadRawAsync(256, TimeSpan.FromSeconds(1), bounded.Token));
                while (pending.Count >= 2)
                {
                    if (!OpenPuckFrameCodec.IsKnownMarker(pending[0])) { pending.RemoveAt(0); continue; }
                    var length = pending[1]; if (pending.Count < length + 2) break;
                    var frame = new OpenPuckFrame(pending[0], pending.Skip(2).Take(length).ToArray()); pending.RemoveRange(0,length+2);
                    if (frame.Marker != 0xA6) continue;
                    frames.Add(frame);
                    if (frame.Payload.Length > 0 && frame.Payload[0] == 0) return frames;
                }
            }
            throw new TimeoutException("Capture drain did not terminate.");
        }, cancellationToken);
    }

    public Task SendImmediateAsync(byte[] command, CancellationToken cancellationToken) =>
        session.ExclusiveAsync(token => session.WriteRawAsync(command, token), cancellationToken);

    private byte MapVersion => session.Profile?.ProtocolVersion ?? 17;

    internal async Task<IReadOnlyList<LizardBinding>> ReadLizardMapAsync(CancellationToken cancellationToken)
    {
        var accumulated = new List<byte>();
        for (var guard = 0; guard < 64; guard++)
        {
            accumulated.AddRange(await session.ReadRawAsync(256, TimeSpan.FromSeconds(2), cancellationToken));
            var marker = accumulated.IndexOf(0xAA);
            if (marker >= 0 && marker + 2 <= accumulated.Count)
            {
                var total = marker + 2 + accumulated[marker + 1] * LizardMapCodec.RecordSize(MapVersion);
                if (accumulated.Count >= total) return LizardMapCodec.Decode(accumulated.ToArray(), LizardMapCodec.RecordSize(MapVersion));
            }
        }
        throw new TimeoutException("Timed out waiting for the complete lizard-map reply.");
    }

}
