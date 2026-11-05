using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using OpenPuckWeblessSettings.Services;

namespace OpenPuckWeblessSettings;

public sealed partial class MainWindow
{
    private OfficialPuckReader _officialReader = null!;
    private PairingStageStore _pairingStore = null!;
    private StagedPairings _stagedPairings = new();
    private readonly ComboBox _cloneSources = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _cloneStatus = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly StackPanel _cloneActions = new() { Spacing = 8 };
    private bool _cloneBusy;
    private Button? _cloneCopy;

    private void InitializeClonePanel(IPuckHidTransport hid, PairingStageStore store)
    {
        _officialReader = new(hid); _pairingStore = store;
        ClonePanel.Children.Add(ProfileText("Clone pairings from an official puck", 20));
        ClonePanel.Children.Add(ProfileText("Read the official receiver first, then unplug it and connect the OpenPuck. Existing destination pairings and settings are kept. Close Steam before reading. Matching USB IDs alone cannot identify an official receiver."));
        ClonePanel.Children.Add(_cloneSources); ClonePanel.Children.Add(_cloneActions); ClonePanel.Children.Add(_cloneStatus);
        var buttons = new WrapPanel();
        Button Add(string title, Func<Task> action)
        {
            var button = new Button { Content = title };
            button.Click += async (_, _) =>
            {
                if (_cloneBusy) return;
                _cloneBusy = true; _cloneActions.IsEnabled = false;
                try { await action(); }
                catch (Exception error) { _cloneStatus.Text = error.Message; }
                finally { _cloneBusy = false; _cloneActions.IsEnabled = true; ReflectCloneControls(); }
            };
            buttons.Children.Add(button); return button;
        }
        Add("Find official receiver…", async () =>
        {
            _cloneSources.ItemsSource = await _officialReader.SourcesAsync(_lifetime.Token); _cloneSources.SelectedIndex = 0;
            _cloneStatus.Text = _cloneSources.SelectedItem is null ? "No accessible vendor HID interfaces found. Check HID permissions and unplug/replug the receiver." : "Choose the source receiver, then Read pairings.";
        });
        Add("Read pairings", ReadOfficialPairingsAsync);
        _cloneCopy = Add("Review and copy to OpenPuck…", CopyOfficialPairingsAsync);
        Add("Forget", async () =>
        {
            if (_stagedPairings.PendingDestination is not null && !await ConfirmAsync("Forget staged pairings", "A clone may be incomplete. Discard the staged records and retry information? This does not undo writes already sent to the device.")) return;
            _pairingStore.Forget(); _stagedPairings = new(); _cloneStatus.Text = "Staged pairings forgotten.";
        });
        _cloneActions.Children.Add(buttons);
        Opened += async (_, _) =>
        {
            try { _stagedPairings = await _pairingStore.LoadAsync(_lifetime.Token); _cloneStatus.Text = $"Holding {_stagedPairings.Records.Length} pairing(s). Read a source or connect the destination to continue."; }
            catch (Exception error) { _cloneStatus.Text = error.Message; }
            finally { ReflectCloneControls(); }
        };
    }

    private void ReflectCloneControls()
    {
        if (_cloneCopy is not null) _cloneCopy.IsEnabled = !_busy && !_cloneBusy && _stagedPairings.Records.Length > 0 && _session.Profile?.Capabilities.HasBackup == true;
    }

    private async Task ReadOfficialPairingsAsync()
    {
        if (_stagedPairings.PendingDestination is not null) throw new InvalidOperationException("Finish or Forget the pending clone before reading another source.");
        if (_cloneSources.SelectedItem is not PuckHidSource source) throw new InvalidOperationException("Find and select the official receiver first.");
        if (!source.RequiresIsolation && _session.Device?.SerialNumber == source.Serial) throw new InvalidOperationException("This source is the connected OpenPuck. Select the official receiver.");
        if (source.RequiresIsolation && !await ConfirmAsync("Unidentified receiver", "Unplug every other Valve-compatible receiver, including OpenPuck, so only the official puck remains. Continue reading its interfaces?")) return;
        var result = await _officialReader.ReadAsync(source, _lifetime.Token);
        if (result.Records.Count == 0) throw new InvalidOperationException($"No pairings found; {result.FailedInterfaces} interface(s) inaccessible. Check the selected receiver and HID permissions.");
        if (result.FailedInterfaces > 0 && !await ConfirmAsync("Partial receiver read", $"Read {result.Records.Count} pairing(s), but {result.FailedInterfaces} interface(s) were inaccessible. Keep the pairings that were read?")) return;
        var stage = new StagedPairings { Records = result.Records.ToArray() };
        await _pairingStore.SaveAsync(stage, _lifetime.Token); _stagedPairings = stage;
        _cloneStatus.Text = $"Holding {stage.Records.Length} pairing(s). Unplug the official puck, connect OpenPuck, then Review and copy.";
    }

    private async Task CopyOfficialPairingsAsync()
    {
        if (_stagedPairings.Records.Length == 0) throw new InvalidOperationException("Read pairings first.");
        EnsureNoProfileDrafts(); PauseAutomation("Pairing cloning requested.");
        var service = new PairingCloneService(new OpenPuckCloneDevice(_client), _pairingStore);
        var destination = _session.Device ?? throw new InvalidOperationException("Connect the destination OpenPuck first.");
        var preview = await _deviceOperations.RunAsync(token => service.PreviewAsync(_stagedPairings, token), _lifetime.Token);
        if (!await ConfirmAsync("Copy controller pairings", $"Destination: {destination.DisplayName}\n{preview.Writes.Count} new pairing(s), {preview.Existing} already present, {preview.Free} free slot(s).\nExisting pairings, settings, and USB mode are kept. The receiver reboots. Keep the official receiver unplugged while using the clone.")) return;
        await RunBusyAsync(async token =>
        {
            if (_session.Device != destination) throw new InvalidOperationException("The destination changed. Review it again.");
            try
            {
                await service.CopyAsync(_stagedPairings, token);
                _stagedPairings = new(); _cloneStatus.Text = "Pairings verified. Staged records cleared.";
                _profileDevice.MarkConnected(); ReflectReconnectedDevice();
            }
            finally { _stagedPairings = await _pairingStore.LoadAsync(CancellationToken.None); }
        });
    }
}
