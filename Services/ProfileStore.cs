using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenPuckWeblessSettings.Services;

public sealed class ProfileStore(string? path = null, Action<string, string>? commitFile = null)
{
    public string FilePath { get; } = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenPuckWeblessSettings", "profiles.json");
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private readonly SemaphoreSlim _writes = new(1, 1);
    private bool _readFailed;

    public async Task<ProfileDocument> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(FilePath)) return new();
            var document = Deserialize(await File.ReadAllTextAsync(FilePath, cancellationToken));
            _readFailed = false;
            return document;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _readFailed = true;
            throw new InvalidDataException($"Could not load profiles. The original file is preserved at {FilePath}. {exception.Message}", exception);
        }
    }

    public async Task SaveAsync(ProfileDocument document, CancellationToken cancellationToken = default)
    {
        if (_readFailed) throw new InvalidOperationException("Profile storage is locked after a load error. Repair or move the original file and restart the app.");
        var json = Serialize(document);
        await _writes.WaitAsync(cancellationToken);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            await File.WriteAllTextAsync(temporary, json, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (commitFile is not null) commitFile(temporary, FilePath);
            else if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
            else File.Move(temporary, FilePath);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            _writes.Release();
        }
    }

    public static string Serialize(ProfileDocument document) { Validate(document); return JsonSerializer.Serialize(document, Options); }
    public static ProfileDocument Deserialize(string json)
    {
        var document = JsonSerializer.Deserialize<ProfileDocument>(json, Options) ?? throw new InvalidDataException("The profile file is empty.");
        Validate(document);
        return document;
    }

    public static void Validate(ProfileDocument document)
    {
        if (document.Version != 1) throw new InvalidDataException($"Unsupported profile version {document.Version}.");
        if (document.Profiles is null || document.Rules is null || document.Profiles.Any(profile => profile is null) || document.Rules.Any(rule => rule is null))
            throw new InvalidDataException("The profile or rule list is invalid.");
        if (document.Profiles.Select(profile => profile.Id).Distinct().Count() != document.Profiles.Count ||
            document.Rules.Select(rule => rule.Id).Distinct().Count() != document.Rules.Count)
            throw new InvalidDataException("Profile and rule identities must be unique.");
        foreach (var profile in document.Profiles)
        {
            if (profile.Id == Guid.Empty || string.IsNullOrWhiteSpace(profile.Name) || profile.Fields is null)
                throw new InvalidDataException("Every profile needs an identity, name, and settings.");
            ProfileFields.Validate(profile.Fields);
            ProfileFields.ValidateMap(profile.DesktopMap);
        }
        if (document.DefaultProfileId is not null && document.DefaultProfile is null)
            throw new InvalidDataException("The default profile is missing.");
        if (document.DefaultProfile is { } baseline)
        {
            if (!ProfileFields.All.Where(field => field.Id < 40).All(field => baseline.Fields.ContainsKey(field.Id)) ||
                baseline.Fields.Keys.Any(id => id >= 40) && !ProfileFields.All.Where(field => field.Id >= 40).All(field => baseline.Fields.ContainsKey(field.Id)))
                throw new InvalidDataException("The default profile must contain a complete configuration.");
            foreach (var profile in document.Profiles) ProfileConfiguration.Compose(baseline, profile);
        }
        foreach (var rule in document.Rules)
        {
            if (rule.Id == Guid.Empty || string.IsNullOrWhiteSpace(rule.Name) || document.Profiles.All(profile => profile.Id != rule.ProfileId))
                throw new InvalidDataException("Every rule needs a name and an existing profile.");
            ExecutableRuleEvaluator.Validate(rule);
        }
        if (document.SelectedDevice is { } device && string.IsNullOrWhiteSpace(device.SerialNumber) && string.IsNullOrWhiteSpace(device.DeviceKey))
            throw new InvalidDataException("The selected puck identity is empty.");
        if (document.AutomationEnabled && (document.DefaultProfile is null || document.SelectedDevice is null))
            throw new InvalidDataException("Select a puck and capture its default profile before enabling automatic switching.");
    }
}
