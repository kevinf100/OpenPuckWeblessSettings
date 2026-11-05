using System.Text.Json.Serialization;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Services;

public enum ProcessRuleTrigger { Running, Focused }
public enum ExecutableMatchType { ExactPath, ExactFilename, NameContains, FilenameWildcard }

public sealed record ProfileChoice(string Label, byte Value);
public sealed record ProfileField(byte Id, string Group, string Label, byte Minimum = 0, byte Maximum = 255,
    IReadOnlyList<ProfileChoice>? Choices = null, bool AllowUnlistedValues = false);

public static class ProfileFields
{
    public static readonly IReadOnlyList<ProfileField> All = Build();
    private static readonly IReadOnlyDictionary<byte, ProfileField> ById = All.ToDictionary(field => field.Id);

    private static IReadOnlyList<ProfileField> Build()
    {
        var modes = new[] { "Steam (puck)", "Xbox 360", "Switch (HORIPAD)", "Lizard (always)", "Switch Pro + gyro",
            "PS5 DualSense", "HID gyro (DS4)", "PS5 game/clean", "DS4 game/clean", "PS3", "Original Xbox", "DirectInput (sims)", "SInput (SDL native)" }
            .Select((name, index) => new ProfileChoice(name, (byte)index)).ToArray();
        var toggle = new[] { new ProfileChoice("Off", 0), new ProfileChoice("On", 1) };
        var fields = new List<ProfileField>
        {
            new(1, "Trackpad mouse (Lizard)", "Sensitivity divisor", 1),
            new(2, "Trackpad mouse (Lizard)", "Glide / friction"),
            new(16, "Controller", "Persist last mode", 0, 1, toggle),
            new(17, "Back4 + face button chords", "B + Back4 →", 0, 12, modes),
            new(18, "Back4 + face button chords", "X + Back4 →", 0, 12, modes),
            new(19, "Back4 + face button chords", "Y + Back4 →", 0, 12, modes),
            new(22, "Rumble strength", "Strength (%)"),
            new(23, "Switch Pro motion", "Report rate", 0, 255,
                [new("66 Hz (compatibility)", 0), new("120 Hz", 1), new("Full rate (~250 Hz)", 2)], AllowUnlistedValues: true),
            new(24, "Switch Pro motion", "Gyro scale", 0, 255,
                new byte[] { 5, 10, 15, 20, 25, 30 }.Select(value => new ProfileChoice($"{value / 10.0:F1}×", value)).ToArray(), AllowUnlistedValues: true)
        };
        fields.Add(new(29, "Controller", "Emulate Steam Machine", 0, 1, toggle));
        foreach (var (name, i) in new[] { "Left", "Up", "Right", "Down" }.Select((name, i) => (name, i)))
            fields.Add(new((byte)(34 + i), "Back4 + D-pad chords", name + " + Back4 →", 0, 12, modes));
        fields.Add(new(38, "Switch Pro motion", "Gyro mapping", 0, 1, [new("Corrected (default)", 0), new("Legacy", 1)]));
        fields.Add(new(39, "Rumble", "Style", 0, 6, new[] { "Normal", "Mono", "Heavy", "Light", "Swapped motors", "Punchy", "Soft" }
            .Select((name, i) => new ProfileChoice(name, (byte)i)).ToArray()));
        for (var t = 0; t < 4; t++)
            for (var pad = 0; pad < 2; pad++) fields.Add(new((byte)(80 + t * 2 + pad), new[] { "Xbox", "Switch", "DS4", "DS5" }[t] + " mapping",
                (pad == 0 ? "Left" : "Right") + " trackpad → stick", 0, 2, [new("Off (touchpad)", 0), new("Left stick", 1), new("Right stick", 2)]));
        var names = new[] { "Back L4", "Back R4", "Back L5", "Back R5", "QAM", "A/B + X/Y swap", "Trackpad haptics", "LED brightness", "Rumble" };
        var types = new[] { "Xbox", "Switch", "DS4", "DS5" };
        for (var type = 0; type < 4; type++)
            for (var index = 0; index < 9; index++)
                fields.Add(new((byte)(40 + type * 9 + index), types[type] + " mapping", names[index], 0,
                    index == 7 ? (byte)100 : (byte)255, MappingChoices.For(type, index), AllowUnlistedValues: true));
        return fields;
    }

    public static bool IsSupported(byte id, OpenPuckCapabilities capabilities) =>
        ById.ContainsKey(id) && capabilities.SupportsField(id) && (id != 29 || capabilities.ProtocolVersion >= 21);

    public static IReadOnlyList<ProfileChoice> ChoicesFor(ProfileField field, params byte[] observedValues)
    {
        var choices = field.Choices?.Where(choice => field.Id is not (17 or 18 or 19) || choice.Value is not (7 or 8) || observedValues.Contains(choice.Value)).ToList() ?? [];
        if (field.AllowUnlistedValues)
            foreach (var value in observedValues.Distinct())
                if (choices.All(choice => choice.Value != value))
                    choices.Add(new(field.Id == 24 ? $"{value / 10.0:F1}× (device value)" : $"Device value {value}", value));
        return choices;
    }

    public static void Validate(IReadOnlyDictionary<byte, byte> fields)
    {
        foreach (var (id, value) in fields)
        {
            if (!ById.TryGetValue(id, out var field))
                throw new InvalidDataException($"Setting {id} cannot be included in a profile.");
            if (value < field.Minimum || value > field.Maximum ||
                !field.AllowUnlistedValues && field.Choices is not null && field.Choices.All(choice => choice.Value != value))
                throw new InvalidDataException($"{field.Label} is outside its supported range.");
        }
    }

    public static void ValidateMap(IReadOnlyList<LizardBinding>? map)
    {
        if (map is null) return;
        if (map.Count > 32) throw new InvalidDataException("A Desktop map supports at most 32 bindings.");
        foreach (var binding in map)
        {
            if (binding is null || binding.OutputType is < 1 or > 5 || binding.OutputData is not { Length: 7 })
                throw new InvalidDataException("Each Desktop binding needs an output type and exactly seven bytes of output data.");
            if (binding.OutputType is 1 or 2 or 5 && binding.TriggerMask == 0 && binding.HoldMask == 0)
                throw new InvalidDataException("Keyboard, mouse-button, and media bindings need a trigger or hold mask.");
        }
    }
}

public sealed record ConfigurationProfile
{
    public byte ProtocolVersion { get; set; } = 17;
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = "New profile";
    public Dictionary<byte, byte> Fields { get; set; } = [];
    // null inherits the default map; an empty list deliberately clears it.
    public List<LizardBinding>? DesktopMap { get; set; }
    public ConfigurationProfile Copy(bool newIdentity = false) => this with
    {
        Id = newIdentity ? Guid.NewGuid() : Id,
        Fields = new(Fields), DesktopMap = ProfileConfiguration.CloneMap(DesktopMap)
    };
    public override string ToString() => Name;
}

public sealed record ExecutableRule
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = "New rule";
    public bool Enabled { get; set; } = true;
    public Guid ProfileId { get; set; }
    public ProcessRuleTrigger Trigger { get; set; }
    public ExecutableMatchType MatchType { get; set; }
    public string MatchValue { get; set; } = "";
    public override string ToString() => $"{(Enabled ? "●" : "○")} {Name} · {Trigger} · {MatchValue}";
}

public sealed record SelectedPuckIdentity(string SerialNumber, string DeviceKey)
{
    public static SelectedPuckIdentity FromDevice(OpenPuckDevice device) => new(device.SerialNumber, device.DeviceKey);
    public bool Matches(OpenPuckDevice device) => !string.IsNullOrWhiteSpace(SerialNumber)
        ? string.Equals(SerialNumber, device.SerialNumber, StringComparison.Ordinal)
        : string.Equals(DeviceKey, device.DeviceKey, StringComparison.Ordinal);
}

public sealed class ProfileDocument
{
    public int Version { get; set; } = 2;
    public List<ConfigurationProfile> Profiles { get; set; } = [];
    public Guid? DefaultProfileId { get; set; }
    public List<ExecutableRule> Rules { get; set; } = [];
    public SelectedPuckIdentity? SelectedDevice { get; set; }
    public bool AutomationEnabled { get; set; }
    public bool Paused { get; set; }
    public bool RestoreDefaultOnQuit { get; set; } = true;
    [JsonIgnore] public ConfigurationProfile? DefaultProfile => Profiles.FirstOrDefault(profile => profile.Id == DefaultProfileId);
}

public sealed record ProfileConfiguration(IReadOnlyDictionary<byte, byte> Fields, IReadOnlyList<LizardBinding>? DesktopMap)
{
    public byte ProtocolVersion { get; init; } = 17;

    public static ProfileConfiguration Compose(ConfigurationProfile baseline, ConfigurationProfile profile)
    {
        var fields = new Dictionary<byte, byte>(baseline.Fields);
        foreach (var (id, value) in profile.Fields)
        {
            if (!fields.ContainsKey(id)) throw new InvalidDataException("The default profile has no inherited value for a selected setting. Recapture the default on this puck.");
            fields[id] = value;
        }
        if (profile.DesktopMap is not null && baseline.DesktopMap is null)
            throw new InvalidDataException("Capture a default Desktop map before overriding it in a game profile.");
        return new(fields, CloneMap(profile.DesktopMap ?? baseline.DesktopMap)) { ProtocolVersion = baseline.ProtocolVersion };
    }

    public void ValidateFor(OpenPuckCapabilities capabilities)
    {
        if ((ProtocolVersion >= 19) != (capabilities.ProtocolVersion >= 19) || (ProtocolVersion >= 21) != (capabilities.ProtocolVersion >= 21))
            throw new InvalidDataException("Firmware changed setting meanings. Recapture the default profile on this puck.");
        if (capabilities.ProtocolVersion >= 21 && Fields.TryGetValue(22, out var strength) && strength is < 5 or > 250)
            throw new InvalidDataException("Rumble strength must be between 10% and 500%.");
        if (capabilities.ProtocolVersion >= 21 && (Fields.TryGetValue(1,out var divisor) && divisor < 4 || Fields.TryGetValue(2,out var friction) && friction > 99))
            throw new InvalidDataException("Current firmware requires a mouse divisor of at least 4 and friction at most 99.");
        ProfileFields.Validate(Fields);
        ProfileFields.ValidateMap(DesktopMap);
        if (DesktopMap is not null)
            for (var i = 0; i < DesktopMap.Count; i++) LizardMapCodec.Encode(i, DesktopMap[i], capabilities.ProtocolVersion);
        if (!capabilities.HasSettings || Fields.Count == 0 || Fields.Keys.Any(id => !ProfileFields.IsSupported(id, capabilities)) ||
            ProfileFields.All.Any(field => ProfileFields.IsSupported(field.Id, capabilities) && !Fields.ContainsKey(field.Id)) ||
            (DesktopMap is not null) != capabilities.HasLizardMap)
            throw new InvalidDataException("This puck does not support the complete profile. Capture a compatible default profile first.");
    }

    public bool SameAs(ProfileConfiguration other) =>
        Fields.Count == other.Fields.Count && Fields.All(pair => other.Fields.TryGetValue(pair.Key, out var value) && value == pair.Value) &&
        MapsEqual(DesktopMap, other.DesktopMap);

    public static bool MapsEqual(IReadOnlyList<LizardBinding>? left, IReadOnlyList<LizardBinding>? right) =>
        left is null || right is null ? left is null && right is null : left.Count == right.Count &&
        left.Zip(right).All(pair => pair.First.OutputType == pair.Second.OutputType && pair.First.TriggerMask == pair.Second.TriggerMask &&
            pair.First.HoldMask == pair.Second.HoldMask && pair.First.OutputData.SequenceEqual(pair.Second.OutputData));

    public static List<LizardBinding>? CloneMap(IEnumerable<LizardBinding>? map) =>
        map?.Select(binding => binding with { OutputData = binding.OutputData.ToArray() }).ToList();
}
