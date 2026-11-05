using OpenPuckWeblessSettings.Services;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Tests;

public sealed class ConfigurationProfileTests
{
    [Fact]
    public void EachGameStartsFromTheDefaultRatherThanPreviousOverrides()
    {
        var baseline = ProfileTestData.Default();
        var a = ProfileTestData.Game();
        var b = ProfileTestData.Game("Second", 2, 20);
        Assert.Equal(5, ProfileConfiguration.Compose(baseline, a).Fields[1]);
        var second = ProfileConfiguration.Compose(baseline, b);
        Assert.Equal(1, second.Fields[1]);
        Assert.Equal(20, second.Fields[2]);
        Assert.Equal(baseline.Fields[22], second.Fields[22]);
    }

    [Fact]
    public void MapNullInheritsAndEmptyClearsWithoutMutatingTheDefault()
    {
        var baseline = ProfileTestData.Default();
        var game = ProfileTestData.Game();
        var inherited = ProfileConfiguration.Compose(baseline, game);
        Assert.True(ProfileConfiguration.MapsEqual(baseline.DesktopMap, inherited.DesktopMap));
        inherited.DesktopMap![0].OutputData[0] = 7;
        Assert.Equal(0, baseline.DesktopMap![0].OutputData[0]);
        game.DesktopMap = [];
        Assert.Empty(ProfileConfiguration.Compose(baseline, game).DesktopMap!);
    }

    [Theory]
    [InlineData(3)] [InlineData(20)] [InlineData(30)] [InlineData(33)] [InlineData(76)]
    public void RejectsModeEngineeringAndUnsupportedFieldIds(byte id) =>
        Assert.Throws<InvalidDataException>(() => ProfileFields.Validate(new Dictionary<byte, byte> { [id] = 1 }));

    [Theory]
    [InlineData(1, 0)] [InlineData(16, 2)] [InlineData(17, 13)] [InlineData(47, 101)]
    public void RejectsInvalidSettingValues(byte id, byte value) =>
        Assert.Throws<InvalidDataException>(() => ProfileFields.Validate(new Dictionary<byte, byte> { [id] = value }));

    [Theory]
    [InlineData(23, 3)] [InlineData(24, 0)] [InlineData(24, 6)] [InlineData(24, 12)] [InlineData(24, 255)]
    public void FirmwareReportedMotionValuesSurviveCaptureStorageAndEditing(byte id, byte value)
    {
        var document = ProfileTestData.Document();
        document.DefaultProfile!.Fields[id] = value;
        var saved = ProfileStore.Deserialize(ProfileStore.Serialize(document));
        Assert.Equal(value, saved.DefaultProfile!.Fields[id]);
        var configuration = ProfileConfiguration.Compose(saved.DefaultProfile, saved.DefaultProfile);
        configuration.ValidateFor(OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, 17));
        var choices = ProfileFields.ChoicesFor(ProfileFields.All.Single(field => field.Id == id), value);
        Assert.Contains(choices, choice => choice.Value == value);
    }

    [Fact]
    public void OverridesRequireDefaultValuesAndMaps()
    {
        var baseline = ProfileTestData.Default(false);
        var game = ProfileTestData.Game(); game.DesktopMap = [];
        Assert.Throws<InvalidDataException>(() => ProfileConfiguration.Compose(baseline, game));
        game.DesktopMap = null; baseline.Fields.Remove(1);
        Assert.Throws<InvalidDataException>(() => ProfileConfiguration.Compose(baseline, game));
    }

    [Fact]
    public async Task UnsupportedConfigurationFailsBeforeAnyDeviceReadOrWrite()
    {
        var device = new FakeProfileDevice { Capabilities = OpenPuckCapabilities.For(OpenPuckTargetKind.Puck, 9) };
        var configuration = ProfileConfiguration.Compose(ProfileTestData.Default(), ProfileTestData.Game());
        await Assert.ThrowsAsync<InvalidDataException>(() => new ProfileDeviceService(device).ApplyAsync(configuration, default));
        Assert.Equal(0, device.Reads); Assert.Empty(device.Writes);
    }

    [Fact]
    public async Task WritesOnlyDifferencesAndVerifiesWithoutDuplicateFlashWrites()
    {
        var device = new FakeProfileDevice();
        var baseline = ProfileTestData.Default();
        var game = ProfileTestData.Game(); game.DesktopMap = [];
        var configuration = ProfileConfiguration.Compose(baseline, game);
        var service = new ProfileDeviceService(device);
        await service.ApplyAsync(configuration, default);
        await service.ApplyAsync(configuration, default);
        Assert.Equal([(Field: (byte)1, Value: (byte)5)], device.Writes);
        Assert.Equal(1, device.MapWrites); Assert.Equal(4, device.Reads);
    }

    [Fact]
    public async Task ReadbackMismatchAndPartialWriteFailureRefreshDeviceState()
    {
        var device = new FakeProfileDevice { IgnoreWrites = true };
        var configuration = ProfileConfiguration.Compose(ProfileTestData.Default(), ProfileTestData.Game());
        await Assert.ThrowsAsync<IOException>(() => new ProfileDeviceService(device).ApplyAsync(configuration, default));
        Assert.Equal(3, device.Reads);
        device = new FakeProfileDevice { FailOnWrite = 2 };
        var game = ProfileTestData.Game(); game.Fields[2] = 42;
        configuration = ProfileConfiguration.Compose(ProfileTestData.Default(), game);
        await Assert.ThrowsAsync<IOException>(() => new ProfileDeviceService(device).ApplyAsync(configuration, default));
        Assert.Single(device.Writes); Assert.Equal(5, device.Fields[1]); Assert.Equal(2, device.Reads);
    }

    [Fact]
    public void InvalidMapsAreRejectedBeforeSending()
    {
        Assert.Throws<InvalidDataException>(() => ProfileFields.ValidateMap(Enumerable.Repeat(ProfileTestData.Binding(), 33).ToArray()));
        Assert.Throws<InvalidDataException>(() => ProfileFields.ValidateMap([new LizardBinding { OutputType = 1 }]));
        Assert.Throws<InvalidDataException>(() => ProfileFields.ValidateMap([ProfileTestData.Binding() with { OutputData = [1] }]));
    }

    [Fact]
    public async Task IncompleteDefaultAfterFirmwareUpgradeIsRejectedBeforeWriting()
    {
        var device = new FakeProfileDevice();
        var incomplete = ProfileTestData.Default(false);
        var configuration = ProfileConfiguration.Compose(incomplete, ProfileTestData.Game());
        await Assert.ThrowsAsync<InvalidDataException>(() => new ProfileDeviceService(device).ApplyAsync(configuration, default));
        Assert.Equal(0, device.Reads); Assert.Empty(device.Writes);
        incomplete = ProfileTestData.Default(); incomplete.Fields.Remove(40);
        configuration = ProfileConfiguration.Compose(incomplete, ProfileTestData.Game());
        await Assert.ThrowsAsync<InvalidDataException>(() => new ProfileDeviceService(device).ApplyAsync(configuration, default));
        Assert.Equal(0, device.Reads); Assert.Empty(device.Writes);
    }

    [Fact]
    public async Task MapWriteFailureRefreshesStateAfterAcceptedSettings()
    {
        var device = new FakeProfileDevice { FailMapWrite = true };
        var game = ProfileTestData.Game(); game.DesktopMap = [];
        var configuration = ProfileConfiguration.Compose(ProfileTestData.Default(), game);
        await Assert.ThrowsAsync<IOException>(() => new ProfileDeviceService(device).ApplyAsync(configuration, default));
        Assert.Equal(5, device.Fields[1]); Assert.Single(device.Writes); Assert.Equal(2, device.Reads);
        Assert.True(ProfileConfiguration.MapsEqual([ProfileTestData.Binding()], device.Map));
    }
}
