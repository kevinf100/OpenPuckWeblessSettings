using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings;

internal sealed class LizardBindingEditor : StackPanel
{
    private readonly ComboBox _type;
    private readonly TextBox _data;
    private readonly TextBox _trigger;
    private readonly TextBox _hold;
    private readonly WrapPanel _analog = new();
    private bool _updating;
    public event Action? Changed;
    public event Action? RemoveRequested;
    private static readonly (ulong Mask, string Name)[] Inputs =
    [
        (1,"A"),(2,"B"),(4,"X"),(8,"Y"),(0x10,"QAM"),(0x40,"View"),(0x4000,"Menu"),(0x10000,"Steam"),
        (0x20,"R3"),(0x8000,"L3"),(0x80,"R4"),(0x100,"R5"),(0x20000,"L4"),(0x40000,"L5"),
        (0x200,"RB"),(0x80000,"LB"),(0x800000,"R2"),(0x8000000,"L2"),
        (0x2000,"D-pad up"),(0x400,"D-pad down"),(0x1000,"D-pad left"),(0x800,"D-pad right"),
        (0x400000,"Right pad click"),(0x4000000,"Left pad click"),(0x200000,"Right pad touch"),(0x2000000,"Left pad touch"),
        (1UL<<32,"Left stick right"),(1UL<<33,"Left stick left"),(1UL<<34,"Left stick down"),(1UL<<35,"Left stick up"),
        (1UL<<36,"Right stick right"),(1UL<<37,"Right stick left"),(1UL<<38,"Right stick down"),(1UL<<39,"Right stick up")
    ];

    public LizardBindingEditor(LizardBinding binding, bool advanced = false)
    {
        Spacing = 6; Margin = new Thickness(0, 6);
        _type = new ComboBox { ItemsSource = new[] { "Disabled", "Keyboard", "Mouse button", "Mouse move", "Scroll", "Media key" }, SelectedIndex = binding.OutputType };
        _data = new TextBox { Text = Convert.ToHexString(binding.OutputData), PlaceholderText = "Seven output bytes (hex)" };
        _trigger = new TextBox { Text = $"0x{binding.TriggerMask:X}", PlaceholderText = "Trigger mask" };
        _hold = new TextBox { Text = $"0x{binding.HoldMask:X}", PlaceholderText = "Hold mask" };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("160,*,Auto") };
        top.Children.Add(_type); Grid.SetColumn(_data, 1); top.Children.Add(_data);
        var remove = new Button { Content = "Delete" }; remove.Click += (_, _) => RemoveRequested?.Invoke();
        Grid.SetColumn(remove, 2); top.Children.Add(remove); Children.Add(top);
        Children.Add(MaskRow("Trigger (any selected input)", _trigger));
        Children.Add(MaskRow("Hold (all selected inputs)", _hold)); Children.Add(_analog);
        Children.Add(new TextBlock { Text = "Keyboard: modifier byte + six HID keys. Mouse buttons: bitmask. Media: 1 volume up / 2 volume down.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue });
        _type.SelectionChanged += (_, _) => { RenderAnalog(); Changed?.Invoke(); };
        foreach (var box in new[] { _data, _trigger, _hold })
            box.PropertyChanged += (_, args) => { if (args.Property == TextBox.TextProperty && !_updating) { Changed?.Invoke(); if (box == _data) RenderAnalog(); } };
        SetAdvanced(advanced);
        RenderAnalog();
    }

    private static Grid MaskRow(string label, TextBox value)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,200"), RowDefinitions = new RowDefinitions("Auto,Auto") };
        var caption = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumnSpan(caption, 2); row.Children.Add(caption); Grid.SetRow(value, 1); row.Children.Add(value);
        var picker = new ComboBox { ItemsSource = new[] { "Add input…", "Clear mask" }.Concat(Inputs.Select(input => input.Name)).ToArray(), SelectedIndex = 0 };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 1) return;
            var mask = picker.SelectedIndex == 1 ? 0 : ParseMask(value.Text) | Inputs[picker.SelectedIndex - 2].Mask;
            value.Text = $"0x{mask:X}"; picker.SelectedIndex = 0;
        };
        Grid.SetColumn(picker, 1); Grid.SetRow(picker, 1); row.Children.Add(picker); return row;
    }

    private void RenderAnalog()
    {
        _analog.Children.Clear();

        byte[] data;
        try { data = ReadData(); } catch (Exception exception) when (exception is FormatException or InvalidDataException) { return; }
        void Choice(string label, int index, string[] labels, byte[] values)
        {
            var items = labels.Zip(values).Select(pair => new SourceChoice(pair.First, pair.Second)).ToList();
            if (items.All(item => item.Value != data[index])) items.Add(new("Device value " + data[index], data[index]));
            var picker = new ComboBox { Tag = label, ItemsSource = items, SelectedItem = items.First(item => item.Value == data[index]),
                DisplayMemberBinding = new Avalonia.Data.Binding(nameof(SourceChoice.Label)) };
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not SourceChoice choice) return;
                var updated = ReadData(); updated[index] = choice.Value;
                _updating = true; _data.Text = Convert.ToHexString(updated); _updating = false;
                RenderAnalog(); Changed?.Invoke();
            };
            var group = new StackPanel { Margin = new Thickness(4), Spacing = 3 };
            group.Children.Add(new TextBlock { Text = label }); group.Children.Add(picker); _analog.Children.Add(group);
        }
        if (_type.SelectedIndex == 1)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var mask = (byte)(1 << bit);
                var toggle = new CheckBox { Margin = new Thickness(4), Content = new[] { "Left Ctrl", "Left Shift", "Left Alt", "Left Meta", "Right Ctrl", "Right Shift", "Right Alt", "Right Meta" }[bit], IsChecked = (data[0] & mask) != 0 };
                toggle.IsCheckedChanged += (_, _) =>
                {
                    var updated = ReadData(); updated[0] = toggle.IsChecked == true ? (byte)(updated[0] | mask) : (byte)(updated[0] & ~mask);
                    _updating = true; _data.Text = Convert.ToHexString(updated); _updating = false; Changed?.Invoke();
                };
                _analog.Children.Add(toggle);
            }
            var keys = new List<(string Name, byte Code)> { ("None",0) };
            keys.AddRange(Enumerable.Range(0,26).Select(i => (((char)('A'+i)).ToString(),(byte)(4+i))));
            keys.AddRange("1234567890".Select((c,i) => (c.ToString(),(byte)(30+i))));
            keys.AddRange(new (string,byte)[] { ("Enter",40),("Escape",41),("Backspace",42),("Tab",43),("Space",44),("Right",79),("Left",80),("Down",81),("Up",82),("Home",74),("End",77),("Page Up",75),("Page Down",78),("Insert",73),("Delete",76),("Print Screen",70),("Minus / underscore",45),("Equals / plus",46) });
            keys.AddRange(Enumerable.Range(0,12).Select(i => ($"F{i+1}",(byte)(58+i))));
            for (var i = 1; i < 7; i++) Choice("Key " + i, i, keys.Select(key => key.Name).ToArray(), keys.Select(key => key.Code).ToArray());
        }
        else if (_type.SelectedIndex == 2) Choice("Mouse buttons",0,["None","Left","Right","Left + Right","Middle","Left + Middle","Right + Middle","All three"],[0,1,2,3,4,5,6,7]);
        else if (_type.SelectedIndex == 5) Choice("Media",0,["None","Volume up","Volume down","Both"],[0,1,2,3]);
        else if (_type.SelectedIndex == 4) _analog.Children.Add(new TextBlock { Text = "Scroll source: left trackpad" });
        else if (_type.SelectedIndex == 3)
        {
            Choice("Mouse source", 0, ["Right trackpad", "Left stick", "Gyro", "Left trackpad", "Right stick"], [0,1,2,3,4]);
            if (data[0] == 2) Choice("Gyro activation", 1, ["Always", "Right pad touched", "Left stick deflected", "Hold mask held"], [0,1,2,3]);
        }
    }

    public void SetAdvanced(bool advanced) => _data.IsVisible = advanced;

    private sealed record SourceChoice(string Label, byte Value);
    internal static ulong ParseMask(string? text)
    {
        var value = text?.Trim() ?? "";
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : ulong.Parse(value, CultureInfo.InvariantCulture);
    }
    private byte[] ReadData()
    {
        var data = Convert.FromHexString((_data.Text ?? "").Replace(" ", ""));
        if (data.Length != 7) throw new InvalidDataException("Enter exactly seven output bytes.");
        return data;
    }
    public LizardBinding Read() => new() { OutputType = (byte)_type.SelectedIndex, OutputData = ReadData(), TriggerMask = ParseMask(_trigger.Text), HoldMask = ParseMask(_hold.Text) };
}
