using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings;

public sealed partial class MainWindow
{
    private readonly Dictionary<byte, NumericUpDown> _engineering = [];
    private readonly TextBlock _engineeringStatus = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private bool _engineeringDirty;
    private bool _reflectEngineering;
    private readonly DispatcherTimer _captureTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _captureReading;
    private bool _captureEnabled;
    private void InitializeEngineering()
    {
        EngineeringPanel.Children.Add(ProfileText("Runtime engineering controls",20));
        EngineeringPanel.Children.Add(ProfileText("These controls reset on reboot and are excluded from profiles and backups. Relay subtype is legacy; current firmware does not consume it. E7: 0 = host awake, 1 = host suspended. Toggles use 0/1."));
        foreach (var (id,label,max) in new (byte,string,int)[] { (10,"E7 announce byte",1),(11,"Relay opcode (decimal; E3 = 227)",255),(12,"Relay subtype (legacy)",255),(14,"Forward fresh reports only",1),(15,"QoS adaptive recovery",1) })
        {
            var row = new Grid { ColumnDefinitions = new("250,*") };
            row.Children.Add(ProfileText(label));
            var value = new NumericUpDown { Minimum = 0, Maximum = max };
            value.ValueChanged += (_,_) => { if (!_reflectEngineering) _engineeringDirty = true; };
            Grid.SetColumn(value,1); row.Children.Add(value);
            if (id is 10 or 14 or 15)
            {
                var picker = new ComboBox { ItemsSource = id == 10 ? new[] { "Host awake (0)","Host suspended (1)" } : new[] { "Off (0)","On (1)" }, SelectedIndex = 0 };
                picker.SelectionChanged += (_,_) => { if (!_reflectEngineering && picker.SelectedIndex >= 0) value.Value = picker.SelectedIndex; };
                value.ValueChanged += (_,_) => picker.SelectedIndex = (int)(value.Value ?? 0);
                value.IsVisible=false; Grid.SetColumn(picker,1); row.Children.Add(picker);
            }
            EngineeringPanel.Children.Add(row); _engineering.Add(id,value);
        }
        var apply = new Button { Content = "Apply runtime controls" };
        apply.Click += async (_,_) =>
        {
            try
            {
                await RunBusyAsync(async token =>
                {
                    if (_session.PuckStatus is not { } before || before.RawPayload.Length < 22) throw new InvalidOperationException("Connect a puck reporting engineering status.");
                    var desired = _engineering.ToDictionary(pair => pair.Key,pair => checked((byte)(pair.Value.Value ?? 0)));
                    foreach (var (id,value) in desired)
                        if (EngineeringValue(before,id) != value) await _client.SetFieldAsync(id,value,token);
                    _engineeringDirty = false;
                    var actual = await _client.RefreshPuckAsync(token);
                    ReflectEngineering(actual);
                    if (desired.Any(pair => EngineeringValue(actual,pair.Key) != pair.Value)) throw new IOException("Firmware readback did not match the requested runtime controls.");
                    _engineeringStatus.Text = "Runtime controls refreshed from the device.";
                });
            }
            catch (Exception error) { _engineeringStatus.Text = error.Message; }
        };
        EngineeringPanel.Children.Add(apply);
        var count = new NumericUpDown { Minimum = 0, Maximum = 255, Value = 40 };
        EngineeringPanel.Children.Add(ProfileText("Inject test haptics: count 1–255; 0 requests 40.")); EngineeringPanel.Children.Add(count);
        var inject = new Button { Content = "Inject test haptics" };
        inject.Click += async (_,_) => await RunCommandAsync("Test haptics requested.", async token => { await _client.SetFieldAsync(13, checked((byte)(count.Value ?? 40)), token); });
        EngineeringPanel.Children.Add(inject); EngineeringPanel.Children.Add(_engineeringStatus);
        var clear = new Button { Content = "Clear local diagnostic logs" };
        clear.Click += (_,_) => { CaptureOutput.Text = ""; DiagnosticOutput.Text = ""; _hangRecords.Clear(); };
        EngineeringPanel.Children.Add(clear);
        _captureTimer.Tick += async (_,_) => await ReadLiveCaptureAsync();
        Closed += (_,_) => _captureTimer.Stop();
    }
    private static byte EngineeringValue(PuckStatusSnapshot status, byte id) => status.RuntimeSettings[id];
    private void ReflectEngineering(PuckStatusSnapshot status)
    {
        if (_engineeringDirty || status.RawPayload.Length < 22) return;
        _reflectEngineering = true;
        try { foreach (var (id,editor) in _engineering) editor.Value = EngineeringValue(status,id); }
        finally { _reflectEngineering = false; }
    }
    private async Task StartLiveCaptureAsync()
    {
        PauseAutomation("Starting device capture.");
        try
        {
            await RunBusyAsync(_client.StartCaptureAsync); CaptureOutput.Text = "";
            _captureEnabled = true; _captureTimer.Start(); await ReadLiveCaptureAsync();
        }
        catch (Exception error) { CaptureOutput.Text = error.Message; }
    }
    private async Task ReadLiveCaptureAsync()
    {
        if (!_captureEnabled || _captureReading || _busy) return;
        _captureReading = true;
        try
        {
            await _deviceOperations.RunAsync(async token =>
            {
                var frames = await _client.DrainCaptureAsync(token);
                CaptureOutput.Text += FormatCapture(frames);
            }, _lifetime.Token);
        }
        catch (Exception error)
        {
            _captureEnabled = false; _captureTimer.Stop();
            CaptureOutput.Text += "\nCapture unavailable or interrupted (logging firmware may be required): " + error.Message;
        }
        finally { _captureReading = false; }
    }
}
