using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenPuckWeblessSettings.Services;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Tests;

[Collection("Profile UI")]
public sealed class NewFirmwareUiTests(ProfileUiFixture fixture)
{
    [Theory]
    [InlineData(17)] [InlineData(19)] [InlineData(22)]
    public async Task SettingsFollowFirmwareAndPreserveDeviceValues(byte version)
    {
        await fixture.Session.Dispatch<bool>(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "openpuck-new-ui-" + Guid.NewGuid().ToString("N"));
            var transport = new FirmwareTransport(version);
            var window = CreateWindow(transport, folder);
            try
            {
                window.Show();
                await ((Task<bool>)Invoke(window, "ConnectAsync", ProfileTestData.Puck)!).WaitAsync(TimeSpan.FromSeconds(8));
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "Controller"));
                await Task.Delay(100);
                Assert.Equal(version >= 21 ? 300 : 150, window.FindControl<NumericUpDown>("RumbleScale")!.Value);
                Assert.Equal(version >= 21, Setting(window, 39).Parent is Control { IsVisible: true });
                Assert.Equal(version >= 19, Setting(window, 38).Parent is Control { IsVisible: true });
                Assert.Equal(version >= 18, Setting(window, 34).Parent is Control { IsVisible: true });
                if (version == 22)
                {
                    var rumble = window.FindControl<NumericUpDown>("RumbleScale")!;
                    rumble.Value = 400;
                    await (Task)Invoke(window, "ApplyControllerSettingsAsync")!;
                    Assert.Contains(transport.Writes, bytes => bytes.SequenceEqual(new byte[] { 2,22,200 }));
                    Assert.DoesNotContain(transport.Writes, bytes => bytes.Length == 3 && bytes[0] == 2 && bytes[1] is 23 or 24);
                }
                else Assert.DoesNotContain(transport.Writes, bytes => bytes.Length == 3 && bytes[0] == 2 && bytes[1] < 97);
                window.FindControl<StackPanel>("NewSettingsPanel")!.BringIntoView();
                await Screenshot(window, "controller-v" + version);
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "Desktop"));
                Invoke(window, "ReplaceLizard", (object)new[] { ProfileTestData.Binding() with { TriggerMask = 1UL << 39, HoldMask = 1UL << 35 },
                    new LizardBinding { OutputType = 3, OutputData = [2,3,0,0,0,0,0], HoldMask = 1 } });
                await Screenshot(window, "desktop-v" + version);
                if (version == 22)
                {
                    Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(), box => box.Text == "0x8000000000");
                    window.Width = 720; await Screenshot(window, "desktop-narrow");
                }
            }
            finally { await Shutdown(window); if (Directory.Exists(folder)) Directory.Delete(folder, true); }
            return true;
        }, default);
    }

    [Fact]
    public async Task LinkStatusShowsSparseActiveSlotAndDoesNotInventOfflineControllers()
    {
        await fixture.Session.Dispatch<bool>(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "openpuck-slot-ui-" + Guid.NewGuid().ToString("N"));
            var transport = new FirmwareTransport(22);
            transport.StatusPayload[60] = 1; transport.StatusPayload[67] = 1;
            transport.StatusPayload[68] = 88; transport.StatusPayload[69] = 42;
            var window = CreateWindow(transport, folder);
            try
            {
                window.Show();
                var connected = (Task<bool>)Invoke(window, "ConnectAsync", ProfileTestData.Puck)!;
                Assert.True(await connected.WaitAsync(TimeSpan.FromSeconds(8)));
                await Task.Delay(50);
                var list = window.FindControl<StackPanel>("SlotStatusList")!;
                Assert.Contains("Controller slot 3: linked", Assert.IsType<TextBlock>(Assert.Single(list.Children)).Text);
                transport.StatusPayload.AsSpan(61,12).Clear();
                Invoke(window, "ApplyPuckStatus", OpenPuckStatusParser.ParsePuck(transport.StatusPayload));
                var message = Assert.IsType<TextBlock>(Assert.Single(list.Children)).Text;
                Assert.Contains("1 paired controller(s); none currently linked", message);
                Assert.DoesNotContain("Controller slot 1: offline", message);
            }
            finally { foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close(false); await Shutdown(window); if (Directory.Exists(folder)) Directory.Delete(folder, true); }
            return true;
        }, default);
    }

    [Fact]
    public async Task RfControlsReflectWorkflowStatesAndDisconnectStopsPolling()
    {
        await fixture.Session.Dispatch<bool>(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "openpuck-rf-ui-" + Guid.NewGuid().ToString("N"));
            var transport = new FirmwareTransport(22);
            var window = CreateWindow(transport, folder);
            try
            {
                window.Show(); await ((Task<bool>)Invoke(window, "ConnectAsync", ProfileTestData.Puck)!).WaitAsync(TimeSpan.FromSeconds(8));
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                var tab = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "RF recovery"));
                Assert.True(tab.IsEnabled); tabs.SelectedItem = tab;
                var payload = NewFirmwareTests.RfPayload(); var tail = 13 + 14 * 9;
                Invoke(window, "RenderRfStatus", RfRecoveryStatus.Parse(payload));
                await Task.Delay(20);
                Button Action(string label) => window.GetVisualDescendants().OfType<Button>().First(button => Equals(button.Content, label));
                Assert.True(Action("Survey ambient RF").IsEnabled); Assert.True(Action("Build RF journal").IsEnabled);
                await Screenshot(window, "rf-idle");
                // Stop the timer while injecting firmware workflow states deterministically.
                var timer = (Avalonia.Threading.DispatcherTimer)typeof(MainWindow).GetField("_rfTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
                timer.Stop();
                payload[tail+4] = 4; payload[tail+7] = 30;
                Invoke(window, "RenderRfStatus", RfRecoveryStatus.Parse(payload));
                Assert.False(Action("Survey ambient RF").IsEnabled); Assert.True(Action("Cancel journal build").IsEnabled);
                Assert.All(window.GetVisualDescendants().OfType<Button>().Where(button => Equals(button.Content, "Hop")), button => Assert.False(button.IsEnabled));
                await Screenshot(window, "rf-building");
                payload[tail+4] = 8; Invoke(window, "RenderRfStatus", RfRecoveryStatus.Parse(payload));
                Assert.False(Action("Cancel journal build").IsEnabled);
                payload[tail+4] = 12; payload[tail+10] = 7;
                Invoke(window, "RenderRfStatus", RfRecoveryStatus.Parse(payload));
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains("journal write incomplete") == true);
                await Screenshot(window, "rf-failed");
                Invoke(window, "SetConnectedUi", false);
                Assert.False(tab.IsEnabled); Assert.False(timer.IsEnabled);
            }
            finally { await Shutdown(window); if (Directory.Exists(folder)) Directory.Delete(folder, true); }
            return true;
        }, default);
    }

    [Fact]
    public async Task CloneFlowWorksDisconnectedAndReviewsDestinationBeforeWriting()
    {
        await fixture.Session.Dispatch<bool>(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "opk-clone-ui-" + Guid.NewGuid().ToString("N"));
            var store = new PairingStageStore(Path.Combine(folder,"stage.json"));
            var transport = new FirmwareTransport(22);
            var sourceHid = new UiHid();
            var window = new MainWindow(transport,new NoReleases(),new AssemblyApplicationVersionProvider(),new NoLauncher(),new SerialDfuService(new NoSerial()),
                new ProfileStore(Path.Combine(folder,"profiles.json")),new FakeProcessSnapshots { IsSupported=false },sourceHid,store);
            try
            {
                window.Show(); await Task.Delay(80);
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header,"Backup"));
                await Task.Delay(50);
                Button Find(string text) => window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content,text));
                void Click(string text) => Find(text).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(Find("Review and copy to OpenPuck…").IsEnabled);
                await Screenshot(window,"clone-disconnected");
                Click("Find official receiver…"); await Task.Delay(30); Click("Read pairings"); await Task.Delay(100);
                Assert.Single((await store.LoadAsync(default)).Records);
                await Screenshot(window,"clone-staged");
                await ((Task<bool>)Invoke(window,"ConnectAsync",ProfileTestData.Puck)!).WaitAsync(TimeSpan.FromSeconds(8));
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header,"Backup"));
                await Task.Delay(50);
                Assert.True(Find("Review and copy to OpenPuck…").IsEnabled);
                Click("Review and copy to OpenPuck…"); await Task.Delay(100);
                var dialog = Assert.Single(window.OwnedWindows);
                Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),text => text.Text?.Contains("1 new pairing(s)") == true);
                await Screenshot(dialog,"clone-review"); dialog.Close(false); await Task.Delay(30);
                Assert.DoesNotContain(transport.Writes,command => command[0] is 0x0D or 0x0E);
                window.Width=720; await Screenshot(window,"clone-narrow");
                Click("Forget"); await Task.Delay(30); sourceHid.Fail = true; Click("Read pairings"); await Task.Delay(60);
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),block=>block.Text?.Contains("No pairings found") == true);
                await Screenshot(window,"clone-error");
            }
            finally { foreach(var dialog in window.OwnedWindows.ToArray()) dialog.Close(false); await Shutdown(window); if(Directory.Exists(folder)) Directory.Delete(folder,true); }
            return true;
        },default);
    }

    [Fact]
    public async Task StructuredKeyboardEditingPreservesUnrelatedBytesAndAdvancedRawAccess()
    {
        await fixture.Session.Dispatch<bool>(async () =>
        {
            var folder=Path.Combine(Path.GetTempPath(),"opk-map-ui-"+Guid.NewGuid().ToString("N"));
            var window=CreateWindow(new FirmwareTransport(22),folder);
            try
            {
                window.Show(); await ((Task<bool>)Invoke(window,"ConnectAsync",ProfileTestData.Puck)!).WaitAsync(TimeSpan.FromSeconds(8));
                var tabs=window.FindControl<TabControl>("MainTabs")!; tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Header,"Desktop"));
                Invoke(window,"ReplaceLizard",(object)new[] { new LizardBinding { OutputType=1,OutputData=[128,4,5,6,7,8,200],TriggerMask=1UL<<39 } });
                var list=window.FindControl<StackPanel>("LizardList")!;
                var key=list.GetVisualDescendants().OfType<ComboBox>().Single(combo=>Equals(combo.Tag,"Key 1")); key.SelectedIndex=2;
                Invoke(window,"ReadLizardEditors");
                var bindings=(List<LizardBinding>)typeof(MainWindow).GetField("_lizardBindings",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
                Assert.Equal(new byte[]{128,5,5,6,7,8,200},bindings[0].OutputData); Assert.Equal(1UL<<39,bindings[0].TriggerMask);
                Assert.False(list.GetVisualDescendants().OfType<TextBox>().Single(box=>box.PlaceholderText=="Seven output bytes (hex)").IsVisible);
                await Screenshot(window,"structured-keyboard");
            }
            finally { await Shutdown(window); if(Directory.Exists(folder)) Directory.Delete(folder,true); }
            return true;
        },default);
    }
    [Fact]
    public async Task EngineeringControlsStayAdvancedAndUseRuntimeFieldNumbers()
    {
        await fixture.Session.Dispatch<bool>(async () =>
        {
            var folder=Path.Combine(Path.GetTempPath(),"opk-engineering-ui-"+Guid.NewGuid().ToString("N"));
            var transport=new FirmwareTransport(22); var window=CreateWindow(transport,folder);
            try
            {
                window.Show(); await ((Task<bool>)Invoke(window,"ConnectAsync",ProfileTestData.Puck)!).WaitAsync(TimeSpan.FromSeconds(8));
                var panel=window.FindControl<StackPanel>("EngineeringPanel")!; Assert.False(panel.IsVisible);
                panel.IsVisible=true;
                var tabs=window.FindControl<TabControl>("MainTabs")!; tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Header,"Diagnostics"));
                await Task.Delay(50);
                var values=(Dictionary<byte,NumericUpDown>)typeof(MainWindow).GetField("_engineering",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
                values[11].Value=227;
                var button=panel.GetVisualDescendants().OfType<Button>().Single(button=>Equals(button.Content,"Apply runtime controls"));
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Task.Delay(80);
                Assert.Contains(transport.Writes,command=>command.SequenceEqual(new byte[]{2,11,227}));
                Assert.DoesNotContain(transport.Writes,command=>command.Length>1 && command[0]==2 && command[1]==13);
                panel.BringIntoView(); await Screenshot(window,"engineering-controls");
            }
            finally { await Shutdown(window); if(Directory.Exists(folder)) Directory.Delete(folder,true); }
            return true;
        },default);
    }

    private sealed class UiHid : IPuckHidTransport
    {
        public bool Fail;
        public Task<IReadOnlyList<PuckHidInterface>> EnumerateAsync(CancellationToken token)=>Task.FromResult<IReadOnlyList<PuckHidInterface>>([new("fake","official-serial","Official source")]);
        public Task<byte[]> ReadBondAsync(PuckHidInterface device,CancellationToken token)=>Fail ? Task.FromException<byte[]>(new IOException("Unavailable")) : Task.FromResult<byte[]>([2,0xA3,24,..Enumerable.Repeat((byte)7,24)]);
    }

    private static ComboBox Setting(MainWindow window, int id) => window.FindControl<StackPanel>("NewSettingsPanel")!
        .GetVisualDescendants().OfType<ComboBox>().Single(control => control.Name == "Setting" + id);
    private static object? Invoke(MainWindow window, string name, params object[] args) =>
        typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args);
    private static MainWindow CreateWindow(FirmwareTransport transport, string folder) => new(transport, new NoReleases(),
        new AssemblyApplicationVersionProvider(), new NoLauncher(), new SerialDfuService(new NoSerial()),
        new ProfileStore(Path.Combine(folder, "profiles.json")), new FakeProcessSnapshots { IsSupported = false });
    private static async Task Shutdown(MainWindow window)
    {
        await ((Task)Invoke(window, "ShutdownProfileServicesAsync")!).WaitAsync(TimeSpan.FromSeconds(5));
        typeof(MainWindow).GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        window.Close();
    }
    private static async Task Screenshot(Window window, string name)
    {
        await Task.Delay(50);
        var folder = Environment.GetEnvironmentVariable("OPENPUCK_UI_SNAPSHOTS");
        if (folder is null) return;
        Directory.CreateDirectory(folder);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var image = window.CaptureRenderedFrame();
        Assert.NotNull(image); image.Save(Path.Combine(folder, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }
    private sealed class NoReleases : IAppReleaseService
    {
        public Task<IReadOnlyList<AppRelease>> GetReleasesAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<AppRelease>>([]);
        public Task<AppUpdateCheckResult> CheckAsync(SemanticVersion current, bool prereleases, CancellationToken token) => Task.FromResult(new AppUpdateCheckResult(current, null));
    }
    private sealed class NoLauncher : IExternalUriLauncher { public void Open(Uri uri) { } }
    private sealed class NoSerial : ISerialPortAdapter
    {
        public IReadOnlyList<string> GetPortNames() => [];
        public void Touch1200Baud(string portName) => throw new NotSupportedException();
    }
}
