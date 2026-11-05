using HidSharp;

namespace OpenPuckWeblessSettings.Services;

public sealed record PuckHidInterface(string Path, string Serial, string Name);
public sealed record PuckHidSource(string Serial, IReadOnlyList<PuckHidInterface> Interfaces)
{
    public bool RequiresIsolation => string.IsNullOrWhiteSpace(Serial);
    public override string ToString() => RequiresIsolation ? "Unidentified receiver — unplug other matching receivers" : $"{Interfaces[0].Name} · {Serial} · {Interfaces.Count} interfaces";
}
public interface IPuckHidTransport
{
    Task<IReadOnlyList<PuckHidInterface>> EnumerateAsync(CancellationToken token);
    Task<byte[]> ReadBondAsync(PuckHidInterface device, CancellationToken token);
}
public sealed class HidSharpPuckTransport : IPuckHidTransport
{
    public Task<IReadOnlyList<PuckHidInterface>> EnumerateAsync(CancellationToken token) => Task.Run<IReadOnlyList<PuckHidInterface>>(() =>
    {
        var result = new List<PuckHidInterface>();
        foreach (var device in DeviceList.Local.GetHidDevices(0x28DE, 0x1304))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!device.GetReportDescriptor().DeviceItems.Any(item => item.Usages.GetAllValues().Any(usage => usage >> 16 == 0xFF00))) continue;
                string serial = "", name = "Valve-compatible receiver";
                try { serial = device.GetSerialNumber(); } catch (IOException) { }
                try { name = device.GetProductName(); } catch (IOException) { }
                result.Add(new(device.DevicePath, serial, name));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }, token);

    public Task<byte[]> ReadBondAsync(PuckHidInterface device, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        var hid = DeviceList.Local.GetHidDevices(0x28DE, 0x1304).SingleOrDefault(item => item.DevicePath == device.Path)
            ?? throw new IOException("The selected receiver was disconnected.");
        using var stream = hid.Open();
        stream.ReadTimeout = 2000; stream.WriteTimeout = 2000;
        using var cancel = token.Register(() => stream.Dispose());
        var request = new byte[Math.Max(64, hid.GetMaxFeatureReportLength())]; request[0] = 2; request[1] = 0xA3;
        try
        {
            stream.SetFeature(request);
            var reply = new byte[request.Length]; reply[0] = 2; stream.GetFeature(reply);
            token.ThrowIfCancellationRequested(); return reply;
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }, token);
}

public sealed record OfficialPuckReadResult(IReadOnlyList<string> Records, int FailedInterfaces);
public sealed class OfficialPuckReader(IPuckHidTransport transport)
{
    public async Task<IReadOnlyList<PuckHidSource>> SourcesAsync(CancellationToken token) =>
        (await transport.EnumerateAsync(token)).GroupBy(device => device.Serial).Select(group => new PuckHidSource(group.Key, group.ToArray())).ToArray();

    public static string? ParseBond(ReadOnlySpan<byte> reply)
    {
        var offset = reply.Length > 0 && reply[0] == 0xA3 ? 0 : reply.Length > 1 && reply[0] == 2 && reply[1] == 0xA3 ? 1 : -1;
        if (offset < 0 || reply.Length < offset + 26 || reply[offset + 1] != 24) return null;
        var record = reply.Slice(offset + 2, 24);
        if (record[..8].IndexOfAnyExcept((byte)0) < 0) return null;
        return Convert.ToHexString(record);
    }
    public async Task<OfficialPuckReadResult> ReadAsync(PuckHidSource source, CancellationToken token)
    {
        var records = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); var failed = 0;
        foreach (var device in source.Interfaces)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var record = ParseBond(await transport.ReadBondAsync(device, token));
                if (record is not null) records.TryAdd(record[..16], record);
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is IOException or UnauthorizedAccessException or TimeoutException) { failed++; }
        }
        token.ThrowIfCancellationRequested();
        if (records.Count > 4) throw new InvalidDataException("More than four pairings were read. Unplug other matching receivers and try again.");
        return new(records.Values.ToArray(), failed);
    }
}
