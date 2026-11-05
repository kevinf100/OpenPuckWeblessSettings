using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using OpenPuckWeblessSettings.Services;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Tests;

public sealed class ProfileUiTestApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }
}
public static class ProfileUiTestBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<ProfileUiTestApp>().UseSkia().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

[CollectionDefinition("Profile UI", DisableParallelization = true)]
public sealed class ProfileUiCollection : ICollectionFixture<ProfileUiFixture> { }

public sealed class ProfileUiFixture : IDisposable
{
    public HeadlessUnitTestSession Session { get; } = HeadlessUnitTestSession.StartNew(typeof(ProfileUiTestBuilder), AvaloniaTestIsolationLevel.PerTest);
    public void Dispose() => Session.Dispose();
}

[Collection("Profile UI")]
public sealed class ProfileUiTests(ProfileUiFixture fixture)
{
    [Fact]
    public async Task EditorsSaveSelectedOverridesAndRulesWithoutWritingToHardware()
    {
        var session = fixture.Session;
        await session.Dispatch(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "openpuck-profile-ui-" + Guid.NewGuid().ToString("N"));
            var store = new ProfileStore(Path.Combine(folder, "profiles.json"));
            var document = ProfileTestData.Document(); document.AutomationEnabled = false;
            await store.SaveAsync(document);
            var transport = new EmptyTransport();
            var window = CreateWindow(transport, store);
            try
            {
                window.Show();
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "Profiles"));
                await UntilAsync(() => window.GetVisualDescendants().OfType<ComboBox>().Any(combo => combo.SelectedItem is ConfigurationProfile));
                Click(window, "Create");
                await UntilAsync(() => window.OwnedWindows.Any());
                var editor = window.OwnedWindows.Single();
                editor.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Profile name").Text = "My game";
                var include = editor.GetVisualDescendants().OfType<CheckBox>().Single(box => Equals(box.Content, "Sensitivity divisor"));
                include.IsChecked = true;
                ((Grid)include.Parent!).Children.OfType<NumericUpDown>().Single().Value = 7;
                Click(editor, "Save profile / rule");
                await UntilAsync(() => !editor.IsVisible);
                var saved = await store.LoadAsync();
                var game = saved.Profiles.Single(profile => profile.Name == "My game");
                Assert.Equal(new Dictionary<byte, byte> { [1] = 7 }, game.Fields);
                Assert.Null(game.DesktopMap); Assert.Equal(0, transport.Writes);

                Click(window, "Add rule");
                await UntilAsync(() => window.OwnedWindows.Any());
                editor = window.OwnedWindows.Single();
                editor.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Rule name").Text = "My executable";
                var match = editor.GetVisualDescendants().OfType<ComboBox>().Single(combo => combo.ItemsSource is string[] strings && strings.Contains("Exact path"));
                match.SelectedIndex = 1;
                editor.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText?.StartsWith("D:") == true).Text = "game.exe";
                Click(editor, "Save profile / rule");
                await UntilAsync(() => !editor.IsVisible);
                saved = await store.LoadAsync();
                var rule = Assert.Single(saved.Rules);
                Assert.Equal("My executable", rule.Name); Assert.Equal(game.Id, rule.ProfileId); Assert.Equal(ExecutableMatchType.ExactFilename, rule.MatchType);
                Assert.Equal(0, transport.Writes);

                window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(AppContext.BaseDirectory, "profiles-ui.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                await window.QuitProfilesAsync();
                Assert.False(window.IsVisible); Assert.True(transport.Disposed);
                return true;
            }
            finally
            {
                if (window.IsVisible) await window.QuitProfilesAsync();
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }, default);
    }

    [Fact]
    public async Task OpeningEditorIsCleanAndDiscardCanBeCancelled()
    {
        var session = fixture.Session;
        await session.Dispatch(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "openpuck-profile-ui-" + Guid.NewGuid().ToString("N"));
            var store = new ProfileStore(Path.Combine(folder, "profiles.json"));
            var document = ProfileTestData.Document(ProfileTestData.Game()); document.AutomationEnabled = false;
            await store.SaveAsync(document);
            var transport = new EmptyTransport(); var window = CreateWindow(transport, store);
            window.Show();
            var tabs = window.FindControl<TabControl>("MainTabs")!;
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "Profiles"));
            await UntilAsync(() => window.GetVisualDescendants().OfType<ComboBox>().Any(combo => combo.SelectedItem is ConfigurationProfile));
            Click(window, "Edit"); await UntilAsync(() => window.OwnedWindows.Any());
            var editor = window.OwnedWindows.Single();
            await Task.Yield();
            Assert.DoesNotContain("*", window.Title);
            var name = editor.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Profile name");
            name.Text = "Edited default";
            Assert.Contains("*", window.Title);
            Click(editor, "Cancel"); await UntilAsync(() => editor.OwnedWindows.Any());
            Click(editor.OwnedWindows.Single(), "Keep editing");
            await UntilAsync(() => !editor.OwnedWindows.Any());
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            Assert.True(editor.IsVisible); Assert.Equal("Edited default", name.Text);
            Click(editor, "Cancel"); await UntilAsync(() => editor.OwnedWindows.Any());
            Click(editor.OwnedWindows.Single(), "Discard");
            await UntilAsync(() => !editor.IsVisible);
            Assert.DoesNotContain("*", window.Title);
            Assert.Equal("Default", (await store.LoadAsync()).DefaultProfile!.Name);
            window.Hide(); window.Show();
            Assert.Equal(1, transport.Scans);
            await window.QuitProfilesAsync();
            Directory.Delete(folder, true);
            return true;
        }, default);
    }

    [Fact]
    public async Task WindowsTrayClosePreservesDraftsAndExplicitQuitSavesPausePreference()
    {
        if (!OperatingSystem.IsWindows()) return;
        var session = fixture.Session;
        await session.Dispatch(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "openpuck-profile-ui-" + Guid.NewGuid().ToString("N"));
            var store = new ProfileStore(Path.Combine(folder, "profiles.json"));
            await store.SaveAsync(ProfileTestData.Document());
            var transport = new EmptyTransport();
            var window = CreateWindow(transport, store, new FakeProcessSnapshots());
            window.Show();
            var tabs = window.FindControl<TabControl>("MainTabs")!;
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "Profiles"));
            await UntilAsync(() => window.GetVisualDescendants().OfType<ComboBox>().Any(combo => combo.SelectedItem is ConfigurationProfile));
            Assert.False((await store.LoadAsync()).Paused);
            Click(window, "Edit"); await UntilAsync(() => window.OwnedWindows.Any());
            var editor = window.OwnedWindows.Single();
            Assert.DoesNotContain("*", window.Title);
            editor.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Profile name").Text = "My desktop";
            await UntilAsync(() => window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Resume")).IsEnabled);
            // Resume with a draft must preserve both the pause and editor contents.
            Click(window, "Resume"); Assert.True(editor.IsVisible); Assert.Contains("*", window.Title);
            Click(editor, "Save profile / rule"); await UntilAsync(() => !editor.IsVisible);
            Assert.True((await store.LoadAsync()).Paused);
            var scansBeforeHide = transport.Scans;
            window.Close(); Assert.False(window.IsVisible); Assert.False(transport.Disposed);
            window.Show(); Assert.Equal(scansBeforeHide, transport.Scans);
            await window.QuitProfilesAsync();
            var saved = await store.LoadAsync();
            Assert.True(saved.Paused); Assert.Equal("My desktop", saved.DefaultProfile!.Name);
            Assert.True(transport.Disposed); Assert.Equal(0, transport.Writes);
            Directory.Delete(folder, true);
            return true;
        }, default);
    }

    [Fact]
    public async Task CaptureDefaultSavesFirmwareValuesOutsideUiPresetsAndSelectsSavedDefault()
    {
        var session = fixture.Session;
        await session.Dispatch(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "openpuck-capture-ui-" + Guid.NewGuid().ToString("N"));
            var store = new ProfileStore(Path.Combine(folder, "profiles.json"));
            var transport = new CapturableTransport();
            var window = CreateWindow(transport, store);
            window.Show();
            var tabs = window.FindControl<TabControl>("MainTabs")!;
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "Profiles"));
            await UntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.StartsWith("Manual profiles are ready.") == true));
            Click(window, "Connect");
            await UntilAsync(() => Equals(window.FindControl<Button>("ConnectButton")!.Content, "Disconnect"));
            Assert.Equal((byte)12, Convert.ToByte(window.FindControl<ComboBox>("SwitchGyro")!.SelectedValue));
            Assert.Equal((byte)3, Convert.ToByte(window.FindControl<ComboBox>("SwitchRate")!.SelectedValue));
            Click(window, "Capture default / select connected puck");
            await UntilAsync(() => window.GetVisualDescendants().OfType<ComboBox>().Any(combo => combo.SelectedItem is ConfigurationProfile));
            var saved = await store.LoadAsync();
            var baseline = Assert.Single(saved.Profiles);
            Assert.Equal(baseline.Id, saved.DefaultProfileId); Assert.Equal("Default", baseline.Name);
            Assert.Equal((byte)12, baseline.Fields[24]); Assert.Equal((byte)3, baseline.Fields[23]);
            Assert.Equal(SelectedPuckIdentity.FromDevice(ProfileTestData.Puck), saved.SelectedDevice);
            var picker = window.GetVisualDescendants().OfType<ComboBox>().Single(combo => combo.SelectedItem is ConfigurationProfile);
            Assert.Equal(baseline.Id, ((ConfigurationProfile)picker.SelectedItem!).Id);
            Assert.Contains(picker.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Default profile");
            // Editing/saving an unchanged captured default must preserve values outside the preset lists.
            Click(window, "Edit"); await UntilAsync(() => window.OwnedWindows.Any());
            var editor = window.OwnedWindows.Single();
            Click(editor, "Save profile / rule"); await UntilAsync(() => !editor.IsVisible);
            saved = await store.LoadAsync();
            Assert.Equal((byte)12, saved.DefaultProfile!.Fields[24]); Assert.Equal((byte)3, saved.DefaultProfile.Fields[23]);
            await window.QuitProfilesAsync();
            Assert.Equal(0, transport.SettingWrites);
            Directory.Delete(folder, true);
            return true;
        }, default);
    }

    private static MainWindow CreateWindow(IOpenPuckUsbTransport transport, ProfileStore store, IProcessSnapshotProvider? processes = null) => new(transport, new EmptyReleases(),
        new AssemblyApplicationVersionProvider(), new EmptyLauncher(), new SerialDfuService(new EmptySerial()), store,
        processes ?? new FakeProcessSnapshots { IsSupported = false });
    private static void Click(Window window, string text) => window.GetVisualDescendants().OfType<Button>()
        .Single(button => Equals(button.Content, text)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class EmptyTransport : IOpenPuckUsbTransport
    {
        public bool IsConnected => false;
        public int Writes { get; private set; }
        public int Scans { get; private set; }
        public bool Disposed { get; private set; }
        public Task<IReadOnlyList<OpenPuckDevice>> ScanAsync(CancellationToken token) { Scans++; return Task.FromResult<IReadOnlyList<OpenPuckDevice>>([]); }
        public Task ConnectAsync(OpenPuckDevice device, CancellationToken token) => throw new NotSupportedException();
        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token) { Writes++; throw new NotSupportedException(); }
        public Task<byte[]> ReadAsync(int length, TimeSpan timeout, CancellationToken token) => throw new NotSupportedException();
        public Task DisconnectAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    private sealed class CapturableTransport : IOpenPuckUsbTransport
    {
        private readonly Queue<byte[]> _replies = new();
        public bool IsConnected { get; private set; }
        public int SettingWrites { get; private set; }
        public Task<IReadOnlyList<OpenPuckDevice>> ScanAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<OpenPuckDevice>>([ProfileTestData.Puck]);
        public Task ConnectAsync(OpenPuckDevice device, CancellationToken token) { IsConnected = true; return Task.CompletedTask; }
        public Task DisconnectAsync() { IsConnected = false; return Task.CompletedTask; }
        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            if (data.Span[0] == 0x01)
            {
                var payload = new byte[180];
                payload[0] = 17; payload[2] = 16; payload[3] = 5;
                payload[23] = 3; payload[24] = 1; payload[25] = 4;
                payload[51] = 200; payload[52] = 3; payload[53] = 12;
                System.Text.Encoding.ASCII.GetBytes("test-build").CopyTo(payload, 39);
                _replies.Enqueue([(byte)0xA5, (byte)payload.Length, .. payload]);
            }
            else if (data.Span[0] == 0x11) _replies.Enqueue([0xAA, 0]);
            else { SettingWrites++; throw new InvalidOperationException("Capturing a default must not write device settings."); }
            return Task.CompletedTask;
        }
        public Task<byte[]> ReadAsync(int length, TimeSpan timeout, CancellationToken token) => Task.FromResult(_replies.Dequeue());
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }
    private sealed class EmptyReleases : IAppReleaseService
    {
        public Task<IReadOnlyList<AppRelease>> GetReleasesAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<AppRelease>>([]);
        public Task<AppUpdateCheckResult> CheckAsync(SemanticVersion current, bool prereleases, CancellationToken token) => Task.FromResult(new AppUpdateCheckResult(current, null));
    }
    private sealed class EmptyLauncher : IExternalUriLauncher { public void Open(Uri uri) { } }
    private sealed class EmptySerial : ISerialPortAdapter
    {
        public IReadOnlyList<string> GetPortNames() => [];
        public void Touch1200Baud(string portName) => throw new NotSupportedException();
    }
}
