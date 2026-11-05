using System.Text.Json;
using System.Text.Json.Serialization;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Services;

public sealed class OpenPuckBackupService(OpenPuckClient client)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new WebCompatibleByteArrayConverter() }
    };

    public async Task<OpenPuckBackupDocument> ExportAsync(
        IReadOnlyList<LizardBinding>? lizardMap,
        CancellationToken cancellationToken)
    {
        var status = await client.RefreshPuckAsync(cancellationToken);
        var bondPayload = await client.ExportBondsAsync(cancellationToken);
        if (bondPayload.Length < 98) throw new InvalidDataException("The bond export is shorter than 98 bytes.");
        var mask = bondPayload[1];
        var bonds = new OpenPuckBackupBond[4];
        for (var slot = 0; slot < 4; slot++)
        {
            bonds[slot] = new OpenPuckBackupBond(slot, ((mask >> slot) & 1) != 0,
                Convert.ToHexString(bondPayload.AsSpan(2 + slot * 24, 24)).ToLowerInvariant());
        }
        var types = status.PerTypeSettings.Select(row => new OpenPuckBackupType
        {
            Back = row[..4], Qam = row[4], AbSwap = row[5], Pad = row[6], Led = row[7], Rumble = row[8], PadStick = status.PadStick?.ElementAtOrDefault(Array.IndexOf(status.PerTypeSettings, row))
        }).ToArray();
        return new OpenPuckBackupDocument
        {
            Version = 3,
            Bonds = bonds,
            Config = new OpenPuckBackupConfig
            {
                ProtocolVersion = status.ProtocolVersion,
                LizardMapFormat = 2,
                DpadChords = status.DpadChords,
                SwitchGyroLegacy = status.SwitchGyroLegacy,
                RumbleStyle = status.RumbleStyle,
                EmulateSteamMachine = status.ProtocolVersion >= 21 ? (byte)(status.EmulateSteamMachine ? 0xEE : 0) : null,
                Mode = status.Mode,
                MouseDivisor = status.MouseDivisor,
                MouseFriction = status.MouseFriction,
                PersistMode = status.PersistMode ? (byte)1 : (byte)0,
                Chords = status.Chords,
                Rumble = status.ProtocolVersion < 19 || status.ProtocolVersion >= 21 ? status.RumbleScale : null,
                SwitchProRate = status.ProtocolVersion < 19 ? status.SwitchProRate : null,
                SwitchGyroScale = status.ProtocolVersion < 19 ? status.SwitchGyroScale : null,
                Types = types,
                LizardMap = lizardMap?.ToArray()
            }
        };
    }

    public static string Serialize(OpenPuckBackupDocument document) => JsonSerializer.Serialize(document, JsonOptions);

    public static OpenPuckBackupDocument Deserialize(string json)
    {
        var document = JsonSerializer.Deserialize<OpenPuckBackupDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("The backup JSON is empty.");
        Validate(document);
        return document;
    }

    public static void Validate(OpenPuckBackupDocument document)
    {
        if (document.Magic != "openpuck-backup") throw new InvalidDataException("This is not an OpenPuck backup.");
        if (document.Version is < 1 or > 3) throw new InvalidDataException($"Unsupported backup version {document.Version}.");
        if (document.Config is null || document.Config.Types is null || document.Config.Types.Any(type => type is null) || document.Bonds is null || document.Bonds.Any(bond => bond is null)) throw new InvalidDataException("The backup is incomplete.");
        if (document.Version == 3 && (document.Config.ProtocolVersion is null || document.Config.LizardMapFormat != 2))
            throw new InvalidDataException("Native v3 backups require firmware and mapping-format metadata.");
        if (document.Bonds.Length != 4) throw new InvalidDataException("An OpenPuck backup must contain exactly four bond slots.");
        if (document.Bonds.Select(bond => bond.Slot).Distinct().Count() != 4 || document.Bonds.Any(bond => bond.Slot is < 0 or > 3))
            throw new InvalidDataException("Backup bond slot numbers must be unique and between 0 and 3.");
        foreach (var bond in document.Bonds.Where(bond => bond.Used))
        {
            if (bond.Record.Length != 48 || !bond.Record.All(Uri.IsHexDigit))
                throw new InvalidDataException($"Bond slot {bond.Slot} must contain exactly 24 bytes of hexadecimal data.");
        }
        if (document.Config.ProtocolVersion >= 21 && document.Config.Rumble is < 5 or > 250) throw new InvalidDataException("Invalid rumble strength.");
        if (document.Config.Mode > 12) throw new InvalidDataException("Unsupported USB mode.");
        if (document.Config.DpadChords is { } chords && (chords.Length != 4 || chords.Any(mode => mode > 12))) throw new InvalidDataException("Invalid D-pad chords.");
        if (document.Config.SwitchGyroLegacy > 1 || document.Config.RumbleStyle > 6 || document.Config.LizardMapFormat is not (null or 1 or 2)) throw new InvalidDataException("Invalid configuration options.");
        foreach (var type in document.Config.Types)
            if (type.Back is not { Length: 4 } || type.PadStick is { } pads && (pads.Length != 2 || pads.Any(value => value > 2))) throw new InvalidDataException("Invalid per-controller mapping.");
        if (document.Config.LizardMap is { } map)
        {
            if (map.Any(binding => binding is null)) throw new InvalidDataException("Invalid Desktop binding.");
            ProfileFields.ValidateMap(map.Where(binding => binding.OutputType != 0).ToArray());
        }
        if (document.Config.Chords is null || document.Config.Chords.Length != 3 || document.Config.Chords.Any(mode => mode > 12)) throw new InvalidDataException("The backup chord array is incomplete.");
        if (document.Config.LizardMap?.Length > 32) throw new InvalidDataException("A lizard map cannot contain more than 32 bindings.");
    }

    public async Task ImportAsync(
        OpenPuckBackupDocument document,
        IProgress<FirmwareUpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        Validate(document);
        var session = client.Session;
        var targetVersion = session.Profile?.ProtocolVersion ?? throw new InvalidOperationException("Connect a puck before restoring.");
        var capabilities = session.Profile.Capabilities;
        if (!capabilities.HasBackup) throw new InvalidOperationException("This target does not support backups.");
        var fields = BuildFields(document.Config, targetVersion).ToArray();
        if (targetVersion < 21 && document.Config.EmulateSteamMachine is not null)
            throw new InvalidDataException("Steam Machine emulation requires current firmware.");
        if (fields.Any(field => !capabilities.SupportsField(field.Key))) throw new InvalidDataException("The destination firmware does not support all settings in this backup.");
        var map = document.Config.LizardMap?.Where(binding => binding.OutputType != 0).Select(binding => document.Config.LizardMapFormat == 2 ? binding : binding with
        { TriggerMask = LizardMapCodec.FromLegacy(binding.TriggerMask), HoldMask = LizardMapCodec.FromLegacy(binding.HoldMask) }).ToArray();
        if (map is not null && !capabilities.HasLizardMap) throw new InvalidDataException("The destination does not support Desktop maps.");
        var mapCommands = map?.Select((binding, index) => LizardMapCodec.Encode(index, binding, targetVersion)).ToArray() ?? [];
        await session.ExclusiveAsync(async token =>
        {
            // Capability probe: old firmware silently ignores bond import.
            await session.WriteRawAsync([0x09], token);
            await session.ReadFrameCoreAsync(0xA7, 98, TimeSpan.FromSeconds(3), 256, token);

            var total = fields.Length + mapCommands.Length + 5;
            var completed = 0;
            void Report(string stage)
            {
                var percent = total == 0 ? 100 : Math.Min(99, completed * 100 / total);
                progress?.Report(new FirmwareUpdateProgress(stage, percent, completed, total));
            }

            foreach (var field in fields)
            {
                Report("Restoring settings");
                await session.WriteRawAsync([0x02, field.Key, field.Value], token);
                await session.ReadFrameCoreAsync(0xA5, 12, TimeSpan.FromSeconds(2), 256, token);
                completed++;
            }

            if (map is not null)
            {
                await session.WriteRawAsync([(byte)0x13, (byte)mapCommands.Length], token);
                for (var index = 0; index < mapCommands.Length; index++)
                {
                    Report("Restoring desktop map");
                    await session.WriteRawAsync(mapCommands[index], token);
                    completed++;
                }
                await session.WriteRawAsync([LizardMapCodec.Operations(targetVersion).Save], token);
                await client.ReadLizardMapAsync(token);
            }

            foreach (var slot in Enumerable.Range(0, 4))
            {
                Report("Restoring controller pairings");
                var bond = document.Bonds.Single(candidate => candidate.Slot == slot);
                var record = bond.Used ? Convert.FromHexString(bond.Record) : new byte[24];
                var command = new byte[27];
                command[0] = 0x0D;
                command[1] = (byte)slot;
                command[2] = bond.Used ? (byte)1 : (byte)0;
                record.CopyTo(command, 3);
                await session.WriteRawAsync(command, token);
                await session.ReadFrameCoreAsync(0xA5, 12, TimeSpan.FromSeconds(2), 256, token);
                completed++;
            }
            progress?.Report(new FirmwareUpdateProgress("Committing and rebooting", 99, ++completed, total));
            await session.WriteRawAsync([0x0E, document.Config.Mode], token);
        }, cancellationToken);
    }

    private static IEnumerable<KeyValuePair<byte, byte>> BuildFields(OpenPuckBackupConfig config, byte targetVersion)
    {
        yield return new(1, config.MouseDivisor);
        yield return new(2, config.MouseFriction);
        if ((targetVersion < 19 || targetVersion >= 21) && config.Rumble is { } rumble)
        {
            var sourceVersion = config.ProtocolVersion ?? (config.SwitchGyroLegacy is not null ? (byte)19 : (byte)17);
            if (sourceVersion < 19 || sourceVersion >= 21)
                yield return new(22, (sourceVersion >= 21) == (targetVersion >= 21) ? rumble : targetVersion >= 21
                    ? (byte)Math.Clamp((rumble + 1) / 2, 5, 250) : (byte)Math.Min(255, rumble * 2));
        }
        if (config.DpadChords is { } chords)
            for (var i = 0; i < 4; i++) yield return new((byte)(34 + i), chords[i]);
        if (config.SwitchGyroLegacy is { } gyro) yield return new(38, gyro);
        if (config.RumbleStyle is { } style) yield return new(39, style);
        if (config.EmulateSteamMachine is { } machine) yield return new(29, machine == 0xEE ? (byte)1 : (byte)0);
        yield return new(16, config.PersistMode == 0 ? (byte)0 : (byte)1);
        yield return new(17, config.Chords[0]);
        yield return new(18, config.Chords[1]);
        yield return new(19, config.Chords[2]);
        if (targetVersion < 19 && (config.ProtocolVersion ?? 17) < 19)
        {
            if (config.SwitchProRate is { } rate) yield return new(23, rate);
            if (config.SwitchGyroScale is { } scale) yield return new(24, scale);
        }
        for (var type = 0; type < Math.Min(4, config.Types.Length); type++)
        {
            var item = config.Types[type];
            if (item.PadStick is { } pads)
                for (var pad = 0; pad < 2; pad++) yield return new((byte)(80 + type * 2 + pad), pads[pad]);
            for (var index = 0; index < 4; index++) yield return new((byte)(40 + type * 9 + index), item.Back.ElementAtOrDefault(index));
            yield return new((byte)(44 + type * 9), item.Qam);
            yield return new((byte)(45 + type * 9), item.AbSwap == 0 ? (byte)0 : (byte)1);
            yield return new((byte)(46 + type * 9), item.Pad == 0 ? (byte)0 : (byte)1);
            yield return new((byte)(47 + type * 9), item.Led);
            yield return new((byte)(48 + type * 9), item.Rumble == 0 ? (byte)0 : (byte)1);
        }
    }

    private sealed class WebCompatibleByteArrayConverter : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
                return reader.GetBytesFromBase64();
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new JsonException("Expected a byte array or Base64 string.");

            var bytes = new List<byte>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetByte(out var value))
                    throw new JsonException("Byte arrays may only contain integers from 0 through 255.");
                bytes.Add(value);
            }
            if (reader.TokenType != JsonTokenType.EndArray)
                throw new JsonException("The byte array is incomplete.");
            return bytes.ToArray();
        }

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var item in value) writer.WriteNumberValue(item);
            writer.WriteEndArray();
        }
    }
}
