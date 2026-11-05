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
            "PS5 DualSense", "HID gyro (DS4)", "PS5 game/clean", "DS4 game/clean", "PS3" }
            .Select((name, index) => new ProfileChoice(name, (byte)index)).ToArray();
        var toggle = new[] { new ProfileChoice("Off", 0), new ProfileChoice("On", 1) };
        var fields = new List<ProfileField>
        {
            new(1, "Trackpad mouse (Lizard + Xbox)", "Sensitivity divisor", 1),
            new(2, "Trackpad mouse (Lizard + Xbox)", "Glide / friction"),
            new(16, "Controller", "Persist last mode", 0, 1, toggle),
            new(17, "Back4 + face button chords", "B + Back4 →", 0, 9, modes),
            new(18, "Back4 + face button chords", "X + Back4 →", 0, 9, modes),
            new(19, "Back4 + face button chords", "Y + Back4 →", 0, 9, modes),
            new(22, "Rumble strength", "Strength (%)"),
            new(23, "Switch Pro motion", "Report rate", 0, 255,
                [new("66 Hz (compatibility)", 0), new("120 Hz", 1), new("Full rate (~250 Hz)", 2)], AllowUnlistedValues: true),
            new(24, "Switch Pro motion", "Gyro scale", 0, 255,
                new byte[] { 5, 10, 15, 20, 25, 30 }.Select(value => new ProfileChoice($"{value / 10.0:F1}×", value)).ToArray(), AllowUnlistedValues: true)
        };
        var names = new[] { "Back L4", "Back R4", "Back L5", "Back R5", "QAM", "A/B + X/Y swap", "Trackpad haptics", "LED brightness", "Rumble" };
        var types = new[] { "Xbox", "Switch", "DS4", "DS5" };
        for (var type = 0; type < 4; type++)
            for (var index = 0; index < 9; index++)
                fields.Add(new((byte)(40 + type * 9 + index), types[type] + " mapping", names[index], 0,
                    index == 7 ? (byte)100 : (byte)255));
        return fields;
    }

    public static bool IsSupported(byte id, OpenPuckCapabilities capabilities) =>
        capabilities.HasSettings && ById.ContainsKey(id) && (id < 40 || capabilities.HasPerControllerSettings);

    public static IReadOnlyList<ProfileChoice> ChoicesFor(ProfileField field, params byte[] observedValues)
    {
        var choices = field.Choices?.ToList() ?? [];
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
    public int Version { get; set; } = 1;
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
        return new(fields, CloneMap(profile.DesktopMap ?? baseline.DesktopMap));
    }

    public void ValidateFor(OpenPuckCapabilities capabilities)
    {
        ProfileFields.Validate(Fields);
        ProfileFields.ValidateMap(DesktopMap);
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
