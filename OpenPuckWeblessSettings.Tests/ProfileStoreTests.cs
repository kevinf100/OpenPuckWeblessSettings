using OpenPuckWeblessSettings.Services;

namespace OpenPuckWeblessSettings.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openpuck-profile-tests-" + Guid.NewGuid().ToString("N"));
    private string ProfilePath => Path.Combine(_directory, "profiles.json");

    [Fact]
    public async Task RoundTripPreservesOrderingMapsIdentityAndPreferences()
    {
        var game = ProfileTestData.Game(); game.DesktopMap = [];
        var document = ProfileTestData.Document(game);
        document.Rules = [ProfileTestData.Rule(game), ProfileTestData.Rule(game, "other")];
        document.Paused = true; document.RestoreDefaultOnQuit = false;
        var store = new ProfileStore(ProfilePath);
        await store.SaveAsync(document);
        var loaded = await store.LoadAsync();
        Assert.Equal(document.DefaultProfileId, loaded.DefaultProfileId);
        Assert.Equal(document.SelectedDevice, loaded.SelectedDevice);
        Assert.True(loaded.Paused); Assert.False(loaded.RestoreDefaultOnQuit);
        Assert.Equal(document.Rules.Select(rule => rule.Id), loaded.Rules.Select(rule => rule.Id));
        Assert.Empty(loaded.Profiles.Single(profile => profile.Id == game.Id).DesktopMap!);
        Assert.True(ProfileConfiguration.MapsEqual(document.DefaultProfile!.DesktopMap, loaded.DefaultProfile!.DesktopMap));
        Assert.Equal(document.DefaultProfile.Fields, loaded.DefaultProfile.Fields);
    }

    [Fact]
    public async Task NewInstallationIsDisabledAndRestoresDefaultOnQuit()
    {
        var document = await new ProfileStore(ProfilePath).LoadAsync();
        Assert.False(document.AutomationEnabled); Assert.False(document.Paused);
        Assert.True(document.RestoreDefaultOnQuit); Assert.Empty(document.Profiles);
    }

    [Theory]
    [InlineData("{broken json")]
    [InlineData("{\"Version\":99}")]
    [InlineData("{\"Profiles\":null}")]
    [InlineData("{\"Rules\":[null]}")]
    public async Task CorruptOrUnsupportedFilesArePreservedAndCannotBeOverwritten(string original)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(ProfilePath, original);
        var store = new ProfileStore(ProfilePath);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(new()));
        Assert.Equal(original, await File.ReadAllTextAsync(ProfilePath));
    }

    [Fact]
    public async Task FailedSaveDoesNotReplaceValidFileAndLeavesNoTemporaryFiles()
    {
        var store = new ProfileStore(ProfilePath);
        var document = ProfileTestData.Document();
        await store.SaveAsync(document);
        var original = await File.ReadAllTextAsync(ProfilePath);
        var failingStore = new ProfileStore(ProfilePath, (_, _) => throw new IOException("Atomic replace failed"));
        await Assert.ThrowsAsync<IOException>(() => failingStore.SaveAsync(document));
        Assert.Equal(original, await File.ReadAllTextAsync(ProfilePath));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task CancellationBeforeReplacePreservesExistingData()
    {
        var store = new ProfileStore(ProfilePath);
        await store.SaveAsync(ProfileTestData.Document());
        var original = await File.ReadAllTextAsync(ProfilePath);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveAsync(ProfileTestData.Document(), cancelled.Token));
        Assert.Equal(original, await File.ReadAllTextAsync(ProfilePath));
    }

    [Fact]
    public void RejectsIncompleteDefaultsBrokenReferencesAndUnsafeAutomation()
    {
        var document = ProfileTestData.Document();
        document.DefaultProfile!.Fields.Remove(1);
        Assert.Throws<InvalidDataException>(() => ProfileStore.Serialize(document));
        document = ProfileTestData.Document(); document.Rules.Add(ProfileTestData.Rule(ProfileTestData.Game()));
        Assert.Throws<InvalidDataException>(() => ProfileStore.Serialize(document));
        document = new() { AutomationEnabled = true };
        Assert.Throws<InvalidDataException>(() => ProfileStore.Serialize(document));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
