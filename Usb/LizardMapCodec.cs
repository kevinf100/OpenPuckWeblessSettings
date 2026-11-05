using System.Buffers.Binary;

namespace OpenPuckWeblessSettings.Usb;

public static class LizardMapCodec
{
    public static int RecordSize(byte version) => version >= 20 ? 24 : 16;
    public static (byte Dump, byte Set, byte Save, byte Reset) Operations(byte version) => version >= 21
        ? ((byte)0x17, (byte)0x18, (byte)0x19, (byte)0x1A)
        : version >= 20 ? ((byte)0x16, (byte)0x17, (byte)0x18, (byte)0x19)
        : ((byte)0x11, (byte)0x12, (byte)0x14, (byte)0x15);

    public static ulong FromLegacy(ulong mask) => (mask & 0x0FFFFFFFUL) | ((mask & 0xF0000000UL) << 4);
    public static uint ToLegacy(ulong mask)
    {
        if ((mask & ~0xF0FFFFFFFUL) != 0)
            throw new InvalidDataException("This Desktop mapping requires protocol v20+ (physical high bits or right-stick directions).");
        return (uint)((mask & 0x0FFFFFFF) | ((mask >> 4) & 0xF0000000));
    }

    public static byte[] Encode(int index, LizardBinding binding, byte version)
    {
        if (binding.OutputType > 5 || binding.OutputData is not { Length: 7 })
            throw new InvalidDataException("A Desktop binding needs a valid output type and seven output bytes.");
        var bytes = new byte[RecordSize(version) + 2];
        bytes[0] = Operations(version).Set; bytes[1] = checked((byte)index);
        bytes[2] = binding.OutputType;
        binding.OutputData.CopyTo(bytes, 3);
        if (version >= 20)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(10), binding.TriggerMask);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(18), binding.HoldMask);
        }
        else
        {
            if (binding.OutputType == 3 && binding.OutputData[0] is 3 or 4)
                throw new InvalidDataException("Left-pad and right-stick mouse sources require protocol v20+.");
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(10), ToLegacy(binding.TriggerMask));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(14), ToLegacy(binding.HoldMask));
        }
        return bytes;
    }

    public static IReadOnlyList<LizardBinding> Decode(ReadOnlySpan<byte> bytes, int size, bool translateLegacy = true)
    {
        if (size is not (16 or 24)) throw new ArgumentOutOfRangeException(nameof(size));
        var marker = bytes.IndexOf((byte)0xAA);
        if (marker < 0 || marker + 2 > bytes.Length) throw new InvalidDataException("No Desktop map reply was present.");
        var count = bytes[marker + 1];
        if (count > 32 || marker + 2 + count * size > bytes.Length) throw new InvalidDataException("Invalid or truncated Desktop map reply.");
        var bindings = new List<LizardBinding>();
        for (var i = 0; i < count; i++)
        {
            var record = bytes.Slice(marker + 2 + i * size, size);
            ulong trigger = size == 24 ? BinaryPrimitives.ReadUInt64LittleEndian(record[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(record[8..]);
            ulong hold = size == 24 ? BinaryPrimitives.ReadUInt64LittleEndian(record[16..]) : BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
            bindings.Add(new LizardBinding { OutputType = record[0], OutputData = record.Slice(1, 7).ToArray(),
                TriggerMask = size == 16 && translateLegacy ? FromLegacy(trigger) : trigger,
                HoldMask = size == 16 && translateLegacy ? FromLegacy(hold) : hold });
        }
        return bindings;
    }
}
