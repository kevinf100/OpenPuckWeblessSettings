using System.Text.Json;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Services;

public sealed record StagedPairings
{
    public int Version { get; init; } = 1;
    public string[] Records { get; init; } = [];
    public SelectedPuckIdentity? PendingDestination { get; init; }
}
public sealed class PairingStageStore(string? path = null)
{
    public string FilePath { get; } = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenPuckWeblessSettings", "staged-pairings.json");
    public static void Validate(StagedPairings stage)
    {
        if (stage.Version != 1 || stage.Records is null || stage.Records.Length > 4 || stage.Records.Any(record => record is null || record.Length != 48 || !record.All(Uri.IsHexDigit) || record[..16].All(c => c == '0')))
            throw new InvalidDataException("Invalid staged pairing data. Use Forget to discard the staged file.");
    }
    public async Task<StagedPairings> LoadAsync(CancellationToken token)
    {
        if (!File.Exists(FilePath)) return new();
        var stage = JsonSerializer.Deserialize<StagedPairings>(await File.ReadAllTextAsync(FilePath, token)) ?? throw new InvalidDataException("Invalid staged pairing file.");
        Validate(stage); return stage;
    }
    public async Task SaveAsync(StagedPairings stage, CancellationToken token)
    {
        Validate(stage); Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(stage), token);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            token.ThrowIfCancellationRequested();
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null); else File.Move(temporary, FilePath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public void Forget() { if (File.Exists(FilePath)) File.Delete(FilePath); }
}
public interface IPairingCloneDevice
{
    OpenPuckDevice? Device { get; }
    Task<IReadOnlyList<OpenPuckBackupBond>> ReadAsync(CancellationToken token);
    Task WriteAsync(int slot, byte[] record, CancellationToken token);
    Task CommitAsync(CancellationToken token);
    Task<bool> ReconnectAsync(CancellationToken token);
}
public sealed class OpenPuckCloneDevice(OpenPuckClient client) : IPairingCloneDevice
{
    public OpenPuckDevice? Device => client.Session.Device;
    public async Task<IReadOnlyList<OpenPuckBackupBond>> ReadAsync(CancellationToken token)
    {
        if (client.Session.Profile?.Kind != OpenPuckTargetKind.Puck) throw new InvalidOperationException("Connect an OpenPuck, not a ReversePuck.");
        var p = await client.ExportBondsAsync(token);
        if (p.Length != 98 || p[0] != 1 || (p[1] & 0xF0) != 0) throw new InvalidDataException("Invalid bond export reply.");
        return Enumerable.Range(0,4).Select(slot => new OpenPuckBackupBond(slot, (p[1] & (1 << slot)) != 0, Convert.ToHexString(p.AsSpan(2 + slot * 24, 24)))).ToArray();
    }
    public async Task WriteAsync(int slot, byte[] record, CancellationToken token)
    {
        if (slot is < 0 or > 3 || record.Length != 24) throw new InvalidDataException("Invalid bond slot write.");
        await client.Session.ExchangeAsync([0x0D, (byte)slot, 1, .. record], 0xA5, 12, TimeSpan.FromSeconds(2), token);
    }
    public Task CommitAsync(CancellationToken token) => client.SendImmediateAsync([0x0E, 0xFF], token);
    public Task<bool> ReconnectAsync(CancellationToken token) => client.Session.ReconnectAfterRebootAsync(TimeSpan.FromSeconds(40), token);
}
public sealed record PairingClonePreview(IReadOnlyList<(int Slot, string Record)> Writes, int Existing, int Free);
public sealed class PairingCloneService(IPairingCloneDevice device, PairingStageStore store)
{
    private static string Key(string record) => record[..16].ToUpperInvariant();
    public async Task<PairingClonePreview> PreviewAsync(StagedPairings stage, CancellationToken token)
    {
        PairingStageStore.Validate(stage);
        var slots = await device.ReadAsync(token);
        if (slots.Count != 4 || slots.Select(slot => slot.Slot).Distinct().Count() != 4 || slots.Any(slot => slot.Slot is < 0 or > 3 || slot.Used && (slot.Record.Length != 48 || !slot.Record.All(Uri.IsHexDigit))))
            throw new InvalidDataException("Invalid destination slot table.");
        var keys = slots.Where(slot => slot.Used).Select(slot => Key(slot.Record)).ToHashSet();
        var todo = stage.Records.DistinctBy(Key).Where(record => !keys.Contains(Key(record))).ToArray();
        var free = slots.Where(slot => !slot.Used).OrderBy(slot => slot.Slot).Select(slot => slot.Slot).ToArray();
        if (todo.Length > free.Length) throw new InvalidOperationException($"Need {todo.Length} free slots; only {free.Length} available. Existing pairings were kept.");
        return new(todo.Select((record, i) => (free[i], record)).ToArray(), stage.Records.DistinctBy(Key).Count() - todo.Length, free.Length);
    }
    public async Task CopyAsync(StagedPairings stage, CancellationToken token)
    {
        var identity = SelectedPuckIdentity.FromDevice(device.Device ?? throw new InvalidOperationException("Connect an OpenPuck first."));
        if (stage.PendingDestination is { } pending && !pending.Matches(device.Device!)) throw new InvalidOperationException("Finish or Forget the pending clone for the previous destination first.");
        var preview = await PreviewAsync(stage, token);
        if (preview.Writes.Count == 0 && stage.PendingDestination is null) { store.Forget(); return; }
        // Record the destination before RAM writes: matching records after a failure may not be persisted yet.
        await store.SaveAsync(stage with { PendingDestination = identity }, token);
        foreach (var (slot, record) in preview.Writes) await device.WriteAsync(slot, Convert.FromHexString(record), token);
        await device.CommitAsync(token);
        if (!await device.ReconnectAsync(token)) throw new IOException("Commit sent, but the destination did not reconnect. Staged pairings were retained; reconnect and retry.");
        if (device.Device is not { } connected || !identity.Matches(connected)) throw new IOException("The reconnected receiver does not match the clone destination.");
        var after = await device.ReadAsync(token);
        if (stage.Records.Any(record => !after.Any(slot => slot.Used && Key(slot.Record) == Key(record)))) throw new IOException("Pairing verification failed. Staged pairings were retained.");
        store.Forget();
    }
}
