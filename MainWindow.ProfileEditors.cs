using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using OpenPuckWeblessSettings.Services;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings;

public sealed partial class MainWindow
{
    private async Task EditProfileAsync(ConfigurationProfile profile, bool isNew = false)
    {
        var baseline = RequireDefault();
        var isDefault = profile.Id == _profiles.DefaultProfileId;
        var dialog = ProfileDialog(isNew ? "Create profile" : "Edit " + profile.Name);
        var content = new StackPanel { Spacing = 8 };
        Action changed = () => { };
        var name = new TextBox { Text = profile.Name, PlaceholderText = "Profile name" };
        content.Children.Add(ProfileText(isDefault ? "Default configuration" : "Selected overrides", 20));
        content.Children.Add(name);
        content.Children.Add(ProfileText(isDefault
            ? "These values are inherited by every game profile. Save updates this local profile; Apply now writes it to the puck."
            : "Check a setting to override the default. Unchecked settings always inherit from the default profile."));
        name.PropertyChanged += (_, args) => { if (args.Property == TextBox.TextProperty) changed(); };
        var editors = new List<(ProfileField Field, CheckBox Include, Control Value)>();
        foreach (var group in ProfileFields.All.Where(field => baseline.Fields.ContainsKey(field.Id)).GroupBy(field => field.Group))
        {
            content.Children.Add(ProfileText(group.Key, 18));
            foreach (var field in group)
            {
                var inherited = baseline.Fields[field.Id];
                var value = profile.Fields.GetValueOrDefault(field.Id, inherited);
                var include = new CheckBox { Content = field.Label, IsChecked = isDefault || profile.Fields.ContainsKey(field.Id), IsEnabled = !isDefault };
                Control editor;
                if (field.Choices is not null)
                {
                    var choices = ProfileFields.ChoicesFor(field, value, inherited);
                    var combo = new ComboBox { ItemsSource = choices, SelectedItem = choices.FirstOrDefault(choice => choice.Value == value),
                        DisplayMemberBinding = new Avalonia.Data.Binding(nameof(ProfileChoice.Label)), HorizontalAlignment = HorizontalAlignment.Stretch };
                    combo.SelectionChanged += (_, _) => changed();
                    editor = combo;
                }
                else
                {
                    var numeric = new NumericUpDown { Minimum = field.Minimum, Maximum = field.Maximum, Value = value };
                    numeric.ValueChanged += (_, _) => changed();
                    editor = numeric;
                }
                editor.IsEnabled = include.IsChecked == true;
                var inheritedLabel = ProfileFields.ChoicesFor(field, inherited).FirstOrDefault(choice => choice.Value == inherited)?.Label ?? inherited.ToString();
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("270,*,180"), Margin = new Thickness(0, 2) };
                row.Children.Add(include);
                Grid.SetColumn(editor, 1); row.Children.Add(editor);
                var note = new TextBlock { Text = "Default: " + inheritedLabel, Foreground = Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(note, 2); row.Children.Add(note);
                include.IsCheckedChanged += (_, _) => { editor.IsEnabled = include.IsChecked == true; changed(); };
                content.Children.Add(row);
                editors.Add((field, include, editor));
            }
        }
        var mapInclude = new CheckBox
        {
            Content = isDefault ? "Default Desktop map" : "Replace Desktop map (an empty list clears the map)",
            IsChecked = isDefault ? baseline.DesktopMap is not null : profile.DesktopMap is not null,
            IsEnabled = !isDefault && baseline.DesktopMap is not null
        };
        var mapEditor = new ProfileMapEditor(profile.DesktopMap ?? baseline.DesktopMap ?? []);
        mapEditor.IsEnabled = mapInclude.IsChecked == true;
        mapEditor.Changed += () => changed();
        mapInclude.IsCheckedChanged += (_, _) => { mapEditor.IsEnabled = mapInclude.IsChecked == true; changed(); };
        content.Children.Add(ProfileText("Desktop (Lizard)", 18));
        content.Children.Add(mapInclude);
        if (baseline.DesktopMap is null) content.Children.Add(ProfileText("Capture a default from a protocol v16+ puck to include a Desktop map."));
        content.Children.Add(mapEditor);
        changed = WireProfileEditor(dialog, content, async () =>
        {
            var updated = profile.Copy() with { Name = name.Text?.Trim() ?? "" };
            updated.Fields = editors.Where(entry => entry.Include.IsChecked == true).ToDictionary(entry => entry.Field.Id, entry => ReadProfileValue(entry.Value));
            updated.DesktopMap = mapInclude.IsChecked == true ? mapEditor.ReadBindings() : null;
            var candidate = CloneProfiles();
            candidate.Profiles.RemoveAll(item => item.Id == updated.Id);
            if (isDefault) candidate.Profiles.Insert(0, updated); else candidate.Profiles.Add(updated);
            ProfileStore.Validate(candidate);
            PauseAutomation("Saving a profile.");
            candidate.Paused = _profiles.Paused;
            _profiles = candidate;
            await PersistProfilesAsync();
            RefreshProfilesUi(updated.Id);
        });
        await dialog.ShowDialog(this);
    }

    private static byte ReadProfileValue(Control editor) => editor switch
    {
        NumericUpDown numeric => checked((byte)(numeric.Value ?? 0)),
        ComboBox { SelectedItem: ProfileChoice choice } => choice.Value,
        _ => throw new InvalidDataException("Choose a setting value.")
    };

    private async Task EditRuleAsync(ExecutableRule? existing)
    {
        RequireDefault();
        var rule = existing is null ? new ExecutableRule { ProfileId = SelectedProfile?.Id ?? RequireDefault().Id } : existing with { };
        var dialog = ProfileDialog(existing is null ? "Add executable rule" : "Edit executable rule");
        var content = new StackPanel { Spacing = 10 };
        Action changed = () => { };
        var name = new TextBox { Text = rule.Name, PlaceholderText = "Rule name" };
        var enabled = new CheckBox { Content = "Enabled", IsChecked = rule.Enabled };
        var profile = new ComboBox { ItemsSource = _profiles.Profiles.ToArray(), SelectedItem = _profiles.Profiles.FirstOrDefault(item => item.Id == rule.ProfileId), HorizontalAlignment = HorizontalAlignment.Stretch };
        var trigger = new ComboBox { ItemsSource = new[] { "While running", "While focused" }, SelectedIndex = (int)rule.Trigger, HorizontalAlignment = HorizontalAlignment.Stretch };
        var match = new ComboBox { ItemsSource = new[] { "Exact path", "Exact filename", "Name contains", "Filename wildcard (* and ?)" }, SelectedIndex = (int)rule.MatchType, HorizontalAlignment = HorizontalAlignment.Stretch };
        var value = new TextBox { Text = rule.MatchValue, PlaceholderText = "D:\\Games\\Example\\game.exe, game.exe, forza, or game*-win64.exe" };
        content.Children.Add(ProfileText("Executable rule", 20));
        content.Children.Add(ProfileText("Match executable filenames, not game titles. Paths and names are case-insensitive. Multiple rules can select the same profile."));
        content.Children.Add(ProfileText("Rule name")); content.Children.Add(name);
        content.Children.Add(enabled);
        content.Children.Add(ProfileText("Profile")); content.Children.Add(profile);
        content.Children.Add(ProfileText("Activate")); content.Children.Add(trigger);
        content.Children.Add(ProfileText("Match type")); content.Children.Add(match);
        content.Children.Add(value);
        var inputs = new WrapPanel();
        inputs.Children.Add(ProfileButton("Browse executable…", async () =>
        {
            var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose executable", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Windows executable") { Patterns = ["*.exe"] }]
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) { match.SelectedIndex = 0; value.Text = path; }
        }));
        var running = ProfileButton("Choose running process…", async () =>
        {
            if (await ChooseProcessAsync(dialog) is { } process)
            {
                match.SelectedIndex = process.ExecutablePath is null ? 1 : 0;
                value.Text = process.ExecutablePath ?? process.Filename;
                if (name.Text == "New rule") name.Text = process.Filename;
            }
        });
        running.IsEnabled = _processes.IsSupported;
        inputs.Children.Add(running);
        content.Children.Add(inputs);
        foreach (var box in new[] { name, value }) box.PropertyChanged += (_, args) => { if (args.Property == TextBox.TextProperty) changed(); };
        foreach (var combo in new[] { profile, trigger, match }) combo.SelectionChanged += (_, _) => changed();
        enabled.IsCheckedChanged += (_, _) => changed();
        changed = WireProfileEditor(dialog, content, async () =>
        {
            var updated = rule with
            {
                Name = name.Text?.Trim() ?? "", Enabled = enabled.IsChecked == true,
                ProfileId = (profile.SelectedItem as ConfigurationProfile)?.Id ?? Guid.Empty,
                Trigger = (ProcessRuleTrigger)trigger.SelectedIndex,
                MatchType = (ExecutableMatchType)match.SelectedIndex, MatchValue = value.Text?.Trim() ?? ""
            };
            var candidate = CloneProfiles();
            var index = candidate.Rules.FindIndex(item => item.Id == rule.Id);
            if (index < 0) candidate.Rules.Add(updated); else candidate.Rules[index] = updated;
            ProfileStore.Validate(candidate);
            PauseAutomation("Saving an executable rule.");
            candidate.Paused = _profiles.Paused;
            _profiles = candidate;
            await PersistProfilesAsync();
            RefreshProfilesUi(selectedRule: updated.Id);
        });
        await dialog.ShowDialog(this);
    }

    private async Task<DetectedProcess?> ChooseProcessAsync(Window owner)
    {
        var snapshot = await _processes.CaptureAsync(_lifetime.Token);
        var dialog = ProfileDialog("Choose running process");
        var panel = new StackPanel { Spacing = 12 };
        var search = new TextBox { PlaceholderText = "Filter by filename or executable path" };
        var list = new ListBox { ItemsSource = snapshot.Processes.OrderBy(process => process.Filename).ToArray(), Height = 360 };
        search.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBox.TextProperty) return;
            var text = search.Text ?? "";
            list.ItemsSource = snapshot.Processes.Where(process => process.ToString().Contains(text, StringComparison.OrdinalIgnoreCase)).OrderBy(process => process.Filename).ToArray();
        };
        var choose = new Button { Content = "Use selected process" };
        choose.Click += (_, _) => { if (list.SelectedItem is DetectedProcess process) dialog.Close(process); };
        panel.Children.Add(search); panel.Children.Add(list); panel.Children.Add(choose);
        dialog.Content = new ScrollViewer { Content = panel, Margin = new Thickness(20) };
        return await dialog.ShowDialog<DetectedProcess?>(owner);
    }

    private Action WireProfileEditor(Window dialog, StackPanel content, Func<Task> save)
    {
        var dirty = false;
        var allowClose = false;
        var confirming = false;
        var saving = false;
        var error = ProfileText(""); error.Foreground = Brushes.Goldenrod;
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", Margin = new Thickness(0, 0, 8, 0) };
        var saveButton = new Button { Content = "Save profile / rule", Background = new SolidColorBrush(Color.Parse("#3157A5")) };
        cancel.Click += (_, _) => dialog.Close();
        saveButton.Click += async (_, _) =>
        {
            saveButton.IsEnabled = false;
            saving = true;
            content.IsEnabled = false;
            try
            {
                await save(); allowClose = true; dirty = false; _profileEditorDirty = false;
                UpdateUnsavedChangesUi(); dialog.Close();
            }
            catch (Exception exception) { error.Text = exception.Message; }
            finally { saving = false; content.IsEnabled = true; saveButton.IsEnabled = true; }
        };
        actions.Children.Add(cancel); actions.Children.Add(saveButton);
        content.Children.Add(error); content.Children.Add(actions);
        dialog.Content = new ScrollViewer { Content = content, Margin = new Thickness(20), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        dialog.Closing += async (_, args) =>
        {
            if (allowClose || !dirty || _discardProfileEditorOnQuit) return;
            args.Cancel = true;
            if (saving) return;
            if (confirming) return;
            confirming = true;
            try
            {
                if (await ConfirmProfileDiscardAsync(dialog)) { allowClose = true; dirty = false; _profileEditorDirty = false; UpdateUnsavedChangesUi(); dialog.Close(); }
            }
            finally { confirming = false; }
        };
        dialog.Closed += (_, _) => { _profileEditorDirty = false; UpdateUnsavedChangesUi(); };
        return () =>
        {
            dirty = true; _profileEditorDirty = true;
            PauseAutomation("Editing a profile or executable rule.");
            UpdateUnsavedChangesUi();
        };
    }

    private static async Task<bool> ConfirmProfileDiscardAsync(Window owner)
    {
        var dialog = ProfileDialog("Discard unsaved edits?");
        dialog.MinWidth = 400; dialog.MinHeight = 180; dialog.Width = 480; dialog.Height = 200;
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 14 };
        panel.Children.Add(ProfileText("Discard this profile or rule's unsaved edits?"));
        var buttons = new WrapPanel();
        var keep = new Button { Content = "Keep editing", Margin = new Thickness(0, 0, 8, 0) };
        var discard = new Button { Content = "Discard" };
        keep.Click += (_, _) => dialog.Close(false); discard.Click += (_, _) => dialog.Close(true);
        buttons.Children.Add(keep); buttons.Children.Add(discard); panel.Children.Add(buttons);
        dialog.Content = panel;
        return await dialog.ShowDialog<bool>(owner);
    }

    private static Window ProfileDialog(string title) => new()
    {
        Title = title, Width = 1000, Height = 650, MinWidth = 700, MinHeight = 400,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = new SolidColorBrush(Color.Parse("#171B25"))
    };

    private sealed class ProfileMapEditor : StackPanel
    {
        private readonly StackPanel _rows = new();
        private readonly Button _add = new() { Content = "Add binding" };
        public event Action? Changed;

        public ProfileMapEditor(IEnumerable<LizardBinding> bindings)
        {
            Spacing = 6;
            Children.Add(ProfileText("Output type · seven-byte output data · trigger mask · hold mask. Up to 32 bindings; uses the same format as the Desktop editor."));
            Children.Add(_rows); Children.Add(_add);
            foreach (var binding in bindings) AddRow(binding);
            _add.Click += (_, _) => { if (_rows.Children.Count < 32) { AddRow(new LizardBinding { OutputType = 1 }); Changed?.Invoke(); } };
        }

        private void AddRow(LizardBinding binding)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*,150,150,75"), MinWidth = 750 };
            var type = new ComboBox { ItemsSource = new[] { "Disabled", "Keyboard", "Mouse button", "Mouse move", "Scroll", "Media key" }, SelectedIndex = binding.OutputType };
            var data = new TextBox { Text = Convert.ToHexString(binding.OutputData).ToLowerInvariant(), PlaceholderText = "7-byte output data" };
            var trigger = new TextBox { Text = $"0x{binding.TriggerMask:X8}", PlaceholderText = "trigger mask" };
            var hold = new TextBox { Text = $"0x{binding.HoldMask:X8}", PlaceholderText = "hold mask" };
            var remove = new Button { Content = "Delete" };
            Control[] controls = [type, data, trigger, hold, remove];
            for (var index = 0; index < controls.Length; index++) { controls[index].Margin = new Thickness(2); Grid.SetColumn(controls[index], index); row.Children.Add(controls[index]); }
            type.SelectionChanged += (_, _) => Changed?.Invoke();
            foreach (var box in new[] { data, trigger, hold }) box.PropertyChanged += (_, args) => { if (args.Property == TextBox.TextProperty) Changed?.Invoke(); };
            remove.Click += (_, _) => { _rows.Children.Remove(row); _add.IsEnabled = true; Changed?.Invoke(); };
            _rows.Children.Add(row); _add.IsEnabled = _rows.Children.Count < 32;
        }

        public List<LizardBinding> ReadBindings()
        {
            var bindings = new List<LizardBinding>();
            foreach (var row in _rows.Children.OfType<Grid>())
            {
                var type = row.Children.OfType<ComboBox>().Single();
                if (type.SelectedIndex == 0) continue; // Matches the Desktop editor's omitted disabled rows.
                var boxes = row.Children.OfType<TextBox>().ToArray();
                bindings.Add(new LizardBinding
                {
                    OutputType = (byte)type.SelectedIndex, OutputData = ParseFixedHex(boxes[0].Text, 7),
                    TriggerMask = ParseUInt(boxes[1].Text), HoldMask = ParseUInt(boxes[2].Text)
                });
            }
            ProfileFields.ValidateMap(bindings);
            return bindings;
        }
    }
}
