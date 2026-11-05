using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using OpenPuckWeblessSettings.Services;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings;

public sealed partial class MainWindow
{
    private readonly ComboBox?[] _namedMappings = new ComboBox?[9];
    private readonly CheckBox?[] _mappingToggles = new CheckBox?[9];
    private bool _mappingRefresh;
    private readonly Dictionary<byte, ComboBox> _newSettings = [];
    private readonly ComboBox[] _padStick = [new(), new()];

    private void InitializeNewSettings()
    {
        for (var i = 0; i < 9; i++)
        {
            if (i == 7) { ToolTip.SetTip(_typeFields[i], "0 = automatic; 1–100 = fixed brightness percentage."); continue; }
            var index = i;
            var picker = new ComboBox { DisplayMemberBinding = new Avalonia.Data.Binding(nameof(ProfileChoice.Label)) };
            picker.SelectionChanged += (_, _) => { if (!_mappingRefresh && picker.SelectedItem is ProfileChoice choice) _typeFields[index].Value = choice.Value; };
            _typeFields[i].ValueChanged += (_, _) => { if (!_mappingRefresh) ReflectNamedMappings(); };
            Grid.SetColumn(picker, 1); ((Grid)_typeFields[i].Parent!).Children.Add(picker);
            _namedMappings[i] = picker; _typeFields[i].IsVisible = false;
            if (i is 5 or 6 or 8)
            {
                var toggle = new CheckBox { Content = "Enabled" };
                toggle.IsCheckedChanged += (_,_) => { if (!_mappingRefresh) _typeFields[index].Value = toggle.IsChecked == true ? 1 : 0; };
                Grid.SetColumn(toggle,1); ((Grid)_typeFields[i].Parent!).Children.Add(toggle); _mappingToggles[i] = toggle;
            }
        }
        foreach (var group in ProfileFields.All.Where(field => field.Id is 29 or >= 34 and <= 39).GroupBy(field => field.Group))
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(ProfileText(group.Key, 18));
            foreach (var field in group)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("250,*") };
                row.Children.Add(ProfileText(field.Label));
                var picker = new ComboBox { Name = "Setting" + field.Id, ItemsSource = field.Choices,
                    DisplayMemberBinding = new Avalonia.Data.Binding(nameof(ProfileChoice.Label)) };
                picker.SelectionChanged += (_, _) => { if (field.Id == 29 && !_updatingControls) LandAll87.IsChecked = NewSettingValue(29) != 0; MarkSettingsDirty(); };
                Grid.SetColumn(picker, 1); row.Children.Add(picker); panel.Children.Add(row); _newSettings[field.Id] = picker;
            }
            if (group.Any(field => field.Id == 39))
            {
                var test = new Button { Content = "Test rumble (500 ms)" };
                ToolTip.SetTip(test, "Tests the settings currently saved on the device. Apply edits first.");
                test.Click += async (_, _) => await RunCommandAsync("Rumble test sent.", token => _client.SendImmediateAsync([0x16], token));
                panel.Children.Add(test);
            }
            var card = new Border { Child = panel }; card.Classes.Add("card"); NewSettingsPanel.Children.Add(card);
        }
        for (var pad = 0; pad < 2; pad++)
        {
            var row = new StackPanel { Spacing = 4 };
            row.Children.Add(ProfileText((pad == 0 ? "Left" : "Right") + " trackpad → stick"));
            _padStick[pad].ItemsSource = new[] { "Off (touchpad)", "Left stick", "Right stick" };
            _padStick[pad].SelectionChanged += (_, _) => MarkSettingsDirty();
            row.Children.Add(_padStick[pad]); ControllerTypeFields.Children.Add(row);
        }
    }

    private byte NewSettingValue(byte id) => (_newSettings[id].SelectedItem as ProfileChoice)?.Value ?? 0;

    private void PopulateNewSettings(OpenPuckSettingsDraft draft)
    {
        var fields = draft.ToFieldMap();
        foreach (var (id, picker) in _newSettings)
        {
            var choices = ProfileFields.All.Single(field => field.Id == id).Choices!.ToList();
            var value = fields.GetValueOrDefault(id);
            if (choices.All(choice => choice.Value != value)) choices.Add(new("Device value " + value, value));
            picker.ItemsSource = choices;
            picker.SelectedItem = choices.First(choice => choice.Value == value);
        }
    }

    private void UpdateNewSettings(PuckStatusSnapshot status)
    {
        MouseDivisor.Minimum = 4; MouseFriction.Maximum = 99;
        var supported = OpenPuckSettingsDraft.FromStatus(status).ToFieldMap();
        foreach (var (id, picker) in _newSettings)
            ((Control)picker.Parent!).IsVisible = supported.ContainsKey(id) && (id != 29 || status.ProtocolVersion >= 21);
        foreach (var card in NewSettingsPanel.Children.OfType<Border>())
            card.IsVisible = ((StackPanel)card.Child!).Children.OfType<Grid>().Any(row => row.IsVisible);
        ((Control)SwitchRate.Parent!.Parent!.Parent!).IsVisible = status.ProtocolVersion < 19;
        ((Control)RumbleScale.Parent!.Parent!.Parent!).IsVisible = status.ProtocolVersion < 19 || status.ProtocolVersion >= 21 && status.RumbleStyle is not null;
        RumbleScale.Maximum = status.ProtocolVersion >= 21 ? 500 : 255;
        RumbleScale.Increment = status.ProtocolVersion >= 21 ? 2 : 5;
        LandAllPanel.IsVisible = _advanced && status.ProtocolVersion is >= 14 and < 21 && !status.HasRfRecovery;
        foreach (var picker in _padStick) ((Control)picker.Parent!).IsVisible = status.PadStick is not null;
        for (var i = 0; i < _typeFields.Length; i++)
            ((Control)_typeFields[i].Parent!).IsVisible = _session.Profile?.Capabilities.SupportsField((byte)(40 + i)) == true;
        UpdateRfCapability(status);
    }

    private void RenderPadStick(int type)
    {
        ReflectNamedMappings();
        for (var pad = 0; pad < 2; pad++) _padStick[pad].SelectedIndex = _draft?.PadStick?.ElementAtOrDefault(type)?.ElementAtOrDefault(pad) ?? 0;
    }

    private void ReflectNamedMappings()
    {
        _mappingRefresh = true;
        try
        {
            var type = Math.Max(0, ControllerTypePicker.SelectedIndex);
            for (var i = 0; i < 9; i++)
            {
                if (_namedMappings[i] is not { } picker) continue;
                var value = (byte)(_typeFields[i].Value ?? 0);
                var choices = MappingChoices.For(type, i)!.ToList();
                if (choices.All(choice => choice.Value != value)) choices.Add(new("Device value " + value, value));
                if (_mappingToggles[i] is { } toggle)
                { toggle.IsVisible = value <= 1; toggle.IsChecked = value == 1; picker.IsVisible = value > 1; }
                picker.ItemsSource = choices; picker.SelectedItem = choices.First(choice => choice.Value == value);
            }
        }
        finally { _mappingRefresh = false; }
    }

    private void SavePadStick()
    {
        if (_draft?.PadStick is not { } rows || _renderedControllerType < 0) return;
        for (var pad = 0; pad < 2; pad++) rows[_renderedControllerType][pad] = (byte)Math.Max(0, _padStick[pad].SelectedIndex);
    }
}
