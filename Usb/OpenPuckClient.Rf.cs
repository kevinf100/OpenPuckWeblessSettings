namespace OpenPuckWeblessSettings.Usb;

public sealed partial class OpenPuckClient
{
    public async Task<RfRecoveryStatus> RfCommandAsync(byte field, byte value, CancellationToken token)
    {
        if (session.PuckStatus?.HasRfRecovery != true) throw new InvalidOperationException("RF recovery is not supported by this target.");
        if (field is < 97 or > 101) throw new ArgumentOutOfRangeException(nameof(field));
        var frame = await session.ExchangeAsync([0x02, field, value], 0xAD, 13, TimeSpan.FromSeconds(3), token);
        return RfRecoveryStatus.Parse(frame.Payload);
    }
}
