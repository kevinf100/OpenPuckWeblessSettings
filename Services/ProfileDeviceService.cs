using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Services;

// This is an application-operation gate, separate from the session's per-exchange USB lock.
// Call core methods inside an operation rather than reacquiring this non-reentrant gate.
public sealed class DeviceOperationCoordinator
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public async Task RunAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await operation(cancellationToken); }
        finally { _gate.Release(); }
    }
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default)
    {
        T result = default!;
        await RunAsync(async token => { result = await operation(token); }, cancellationToken);
        return result;
    }
}

public interface IProfileDevice
{
    bool IsConnected { get; }
    OpenPuckDevice? Device { get; }
    OpenPuckCapabilities? Capabilities { get; }
    Task<IReadOnlyList<OpenPuckDevice>> ScanAsync(CancellationToken token);
    Task ConnectAsync(OpenPuckDevice device, CancellationToken token);
    Task<ProfileConfiguration> ReadAsync(bool includeDesktopMap, CancellationToken token);
    Task SetFieldAsync(byte field, byte value, CancellationToken token);
    Task SetDesktopMapAsync(IReadOnlyList<LizardBinding> map, CancellationToken token);
}

public sealed class OpenPuckProfileDevice(OpenPuckSession session, OpenPuckClient client) : IProfileDevice
{
    private volatile bool _connectionLost;
    public bool IsConnected => !_connectionLost && session.IsConnected;
    public OpenPuckDevice? Device => session.Device;
    public OpenPuckCapabilities? Capabilities => session.Profile?.Capabilities;
    public void MarkConnectionLost() => _connectionLost = true;
    public void MarkConnected() => _connectionLost = false;
    public Task<IReadOnlyList<OpenPuckDevice>> ScanAsync(CancellationToken token) => session.ScanAsync(token);
    public async Task ConnectAsync(OpenPuckDevice device, CancellationToken token)
    {
        await session.ConnectAsync(device, token);
        _connectionLost = false;
    }
    public async Task<ProfileConfiguration> ReadAsync(bool includeDesktopMap, CancellationToken token)
    {
        if (Capabilities?.HasSettings != true) throw new InvalidOperationException("Connect an OpenPuck with controller settings.");
        var draft = OpenPuckSettingsDraft.FromStatus(await client.RefreshPuckAsync(token));
        var fields = draft.ToFieldMap().Where(pair => ProfileFields.IsSupported(pair.Key, Capabilities)).ToDictionary();
        var map = includeDesktopMap && Capabilities.HasLizardMap ? await client.LoadLizardMapAsync(token) : null;
        return new(fields, ProfileConfiguration.CloneMap(map)) { ProtocolVersion = draft.ProtocolVersion };
    }
    public async Task SetFieldAsync(byte field, byte value, CancellationToken token) => await client.SetFieldAsync(field, value, token);
    public async Task SetDesktopMapAsync(IReadOnlyList<LizardBinding> map, CancellationToken token) => await client.SaveLizardMapAsync(map, token);
}

public sealed class ProfileDeviceService(IProfileDevice device)
{
    public async Task ApplyAsync(ProfileConfiguration configuration, CancellationToken token)
    {
        configuration.ValidateFor(device.Capabilities ?? throw new InvalidOperationException("No puck is connected."));
        var before = await device.ReadAsync(configuration.DesktopMap is not null, token);
        try
        {
            foreach (var (field, value) in configuration.Fields.OrderBy(pair => pair.Key))
                if (!before.Fields.TryGetValue(field, out var current) || current != value)
                    await device.SetFieldAsync(field, value, token);
            if (configuration.DesktopMap is not null && !ProfileConfiguration.MapsEqual(configuration.DesktopMap, before.DesktopMap))
                await device.SetDesktopMapAsync(configuration.DesktopMap, token);
            var after = await device.ReadAsync(configuration.DesktopMap is not null, token);
            if (configuration.Fields.Any(pair => !after.Fields.TryGetValue(pair.Key, out var value) || value != pair.Value) ||
                configuration.DesktopMap is not null && !ProfileConfiguration.MapsEqual(configuration.DesktopMap, after.DesktopMap))
                throw new IOException("The puck's readback did not match the requested profile.");
        }
        catch
        {
            // A profile is not transactional in firmware; refresh after any partial application.
            try { await device.ReadAsync(configuration.DesktopMap is not null, token); } catch { }
            throw;
        }
    }
}
