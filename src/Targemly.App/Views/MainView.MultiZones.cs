// SPDX-License-Identifier: AGPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Targemly.App.Controls;
using Targemly.Core;
using Targemly.Shell;

namespace Targemly.App.Views;

public partial class MainView
{
    private bool fillingZoneEditor;
    private readonly Dictionary<int, TextBlock> liveZoneStatus = [];

    private LiveZoneSettings LiveConfig(int slot) =>
        controller.ConfiguredLiveZones.FirstOrDefault(item => item.Slot == slot)
        ?? LiveZoneSettings.Defaults().Single(item => item.Slot == slot);

    private void OnZonesShortcut(object sender, RoutedEventArgs e) => ShowSettings(TabZones);

    private void OnZoneStatus(int slot, string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnZoneStatus(slot, message));
            return;
        }
        if (liveZoneStatus.TryGetValue(slot, out var text)) text.Text = UiText.L(message);
        if (zoneCardLookup.TryGetValue(slot, out var card)) card.Status = message;
    }

    private void OnZoneTranslated(int slot, string source, string translation)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnZoneTranslated(slot, source, translation));
            return;
        }
        if (liveZoneStatus.TryGetValue(slot, out var text))
            text.Text = UiText.L("Last: ") + PublicStreamTextGuard.Sanitize(translation);
        if (zoneCardLookup.TryGetValue(slot, out var card))
        {
            card.English = source;
            card.Arabic = PublicStreamTextGuard.Sanitize(translation);
            card.Status = UiText.L("Live");
        }
    }

    private void RefreshLiveZoneEditor()
    {
        if (LiveZoneEditorHost is null) return;
        fillingZoneEditor = true;
        try
        {
            liveZoneStatus.Clear();
            LiveZoneEditorHost.Children.Clear();
            foreach (var slot in new[] { 2, 3, 4 })
                LiveZoneEditorHost.Children.Add(CreateZoneRow(slot));
        }
        finally { fillingZoneEditor = false; }
    }

    private FrameworkElement CreateZoneRow(int slot)
    {
        var config = LiveConfig(slot);
        var body = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var enabled = new CheckBox
        {
            Content = $"{UiText.L("Zone ")}{slot}  ·  {config.Name}", IsChecked = config.Enabled,
            FontSize = 16, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        enabled.Checked += (_, _) => SaveLiveZone(slot, z => z with { Enabled = true });
        enabled.Unchecked += (_, _) => SaveLiveZone(slot, z => z with { Enabled = false });
        header.Children.Add(enabled);
        body.Children.Add(header);

        var kindRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        var kindLabel = new TextBlock { Text = UiText.L("Content type"), VerticalAlignment = VerticalAlignment.Center,
            Width = 110, Foreground = Brushes.LightGray };
        kindRow.Children.Add(kindLabel);
        var kind = new ComboBox { Width = 175, MinHeight = 34, Margin = new Thickness(0, 0, 14, 0) };
        foreach (var value in Enum.GetValues<LiveZoneKind>())
            kind.Items.Add(new ComboBoxItem { Tag = value, Content = UiText.L(value.ToString()), IsSelected = value == config.Kind });
        kind.SelectionChanged += (_, _) =>
        {
            if (kind.SelectedItem is ComboBoxItem { Tag: LiveZoneKind value }) SaveLiveZone(slot, z => z with { Kind = value });
        };
        kindRow.Children.Add(kind);
        var name = new System.Windows.Controls.TextBox { Text = config.Name, Width = 170, MinHeight = 34,
            ToolTip = UiText.L("Short zone name"), VerticalContentAlignment = VerticalAlignment.Center };
        name.LostFocus += (_, _) => SaveLiveZone(slot, z => z with { Name = name.Text });
        kindRow.Children.Add(name);
        body.Children.Add(kindRow);

        var positionRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        var positionLabel = new TextBlock { Text = UiText.L("OBS position"), Width = 110,
            Foreground = Brushes.LightGray, VerticalAlignment = VerticalAlignment.Center };
        positionRow.Children.Add(positionLabel);
        var position = new ComboBox { Width = 175, MinHeight = 34,
            Margin = new Thickness(0, 0, 14, 0) };
        foreach (var value in Enum.GetValues<LiveZonePlacement>())
            position.Items.Add(new ComboBoxItem { Tag = value, Content = UiText.L(value.ToString()), IsSelected = value == config.Placement });
        position.SelectionChanged += (_, _) =>
        {
            if (position.SelectedItem is ComboBoxItem { Tag: LiveZonePlacement value })
                SaveLiveZone(slot, z => z with { Placement = value });
        };
        positionRow.Children.Add(position);
        positionRow.Children.Add(new TextBlock { Text = UiText.L("Follow = near original text; Custom = your own spot."),
            Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center });
        body.Children.Add(positionRow);
        body.Children.Add(CreateZoneAppearanceEditor(slot, config));

        var controls = new WrapPanel { Margin = new Thickness(0, 0, 0, 7) };
        var selectArea = ZoneButton("Draw OCR area");
        selectArea.Click += (_, _) => EditZoneRectangle(slot, output: false);
        controls.Children.Add(selectArea);
        var selectOutput = ZoneButton("Draw OBS position");
        selectOutput.Click += (_, _) => EditZoneRectangle(slot, output: true);
        controls.Children.Add(selectOutput);
        var test = ZoneButton("Read zone now");
        test.Click += (_, _) =>
        {
            if (!controller.IsRunning || !LiveConfig(slot).Enabled || controller.LastFrame is null)
            {
                UiText.Show("Enable this zone and start translation first, then try again.",
                    "Live zone test", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (liveZoneStatus.TryGetValue(slot, out var status)) status.Text = UiText.L("Reading…");
            controller.TestLiveZone(slot);
        };
        controls.Children.Add(test);
        body.Children.Add(controls);

        var summary = new TextBlock { Text = AreaText(config.Region), Foreground = Brushes.LightGray,
            FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
        body.Children.Add(summary);
        var result = new TextBlock { Text = config.Enabled ? UiText.L("Waiting for text change") : UiText.L("Disabled (no extra CPU / API usage)"),
            Foreground = new SolidColorBrush(Color.FromRgb(125, 219, 184)),
            TextWrapping = TextWrapping.Wrap, MaxHeight = 50 };
        liveZoneStatus[slot] = result;
        body.Children.Add(result);

        return new Border
        {
            Child = body, Padding = new Thickness(17),
            Background = new SolidColorBrush(Color.FromRgb(21, 28, 41)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(41, 51, 69)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Margin = new Thickness(0, 0, 0, 12),
        };
    }

    private FrameworkElement CreateZoneAppearanceEditor(int slot, LiveZoneSettings config)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var style = config.EffectiveAppearance;
        void Change(Func<ZoneAppearance, ZoneAppearance> change) =>
            SaveLiveZone(slot, z => z with { Appearance = change(z.EffectiveAppearance) });

        var row = new WrapPanel();
        var size = new Slider { Minimum = 12, Maximum = 96, TickFrequency = 1, IsSnapToTickEnabled = true,
            Width = 120, Value = style.FontSize, VerticalAlignment = VerticalAlignment.Center };
        var sizeLabel = new TextBlock { Text = $"{UiText.L("Font size")} {style.FontSize}px", MinWidth = 110,
            VerticalAlignment = VerticalAlignment.Center };
        size.ValueChanged += (_, e) =>
        {
            int val = (int)Math.Round(e.NewValue);
            sizeLabel.Text = $"{UiText.L("Font size")} {val}px";
            Change(s => s with { FontSize = val });
        };
        row.Children.Add(sizeLabel);
        row.Children.Add(size);
        var bg = new Slider { Minimum = 0, Maximum = 100, TickFrequency = 1, IsSnapToTickEnabled = true,
            Width = 120, Value = style.Background, VerticalAlignment = VerticalAlignment.Center };
        var bgLabel = new TextBlock { Text = $"{UiText.L("Background")} {style.Background}%", MinWidth = 125,
            Margin = new Thickness(16,0,0,0), VerticalAlignment = VerticalAlignment.Center };
        bg.ValueChanged += (_, e) =>
        {
            int val = (int)Math.Round(e.NewValue);
            bgLabel.Text = $"{UiText.L("Background")} {val}%";
            Change(s => s with { Background = val });
        };
        row.Children.Add(bgLabel);
        row.Children.Add(bg);
        panel.Children.Add(new TextBlock { Text = UiText.L("Zone appearance (OBS)"), FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0,8,0,5) });
        panel.Children.Add(row);

        var options = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var color = new ComboBox { Width = 120, MinHeight = 34, Margin = new Thickness(0,0,12,0),
            ToolTip = UiText.L("Text color") };
        foreach (var value in Enum.GetValues<SubtitleTextColor>())
            color.Items.Add(new ComboBoxItem { Tag = value, Content = UiText.L(value.ToString()), IsSelected = value == style.TextColor });
        color.SelectionChanged += (_, _) =>
        {
            if (color.SelectedItem is ComboBoxItem { Tag: SubtitleTextColor value }) Change(s => s with { TextColor = value });
        };
        options.Children.Add(color);
        var align = new ComboBox { Width = 120, MinHeight = 34, Margin = new Thickness(0,0,12,0),
            ToolTip = UiText.L("Alignment") };
        foreach (var value in Enum.GetValues<ZoneTextAlignment>())
            align.Items.Add(new ComboBoxItem { Tag = value, Content = UiText.L(value.ToString()), IsSelected = value == style.Alignment });
        align.SelectionChanged += (_, _) =>
        {
            if (align.SelectedItem is ComboBoxItem { Tag: ZoneTextAlignment value }) Change(s => s with { Alignment = value });
        };
        options.Children.Add(align);
        var bold = new CheckBox { Content = UiText.L("Bold"), IsChecked = style.Bold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,12,0) };
        bold.Checked += (_, _) => Change(s => s with { Bold = true });
        bold.Unchecked += (_, _) => Change(s => s with { Bold = false });
        options.Children.Add(bold);
        var reset = ZoneButton("Reset zone style");
        reset.Click += (_, _) =>
        {
            SaveLiveZone(slot, z => z with { Appearance = null });
            RefreshLiveZoneEditor();
        };
        options.Children.Add(reset);
        panel.Children.Add(options);
        return panel;
    }

    private static string AreaText(CropRegion region) =>
        $"{UiText.L("OCR area: ")}X {region.Left:P0}–{region.Right:P0}  ·  Y {region.Top:P0}–{region.Bottom:P0}";

    private Button ZoneButton(string title) => new()
    {
        Content = UiText.L(title), MinHeight = 36, Margin = new Thickness(0, 0, 10, 7),
        Style = (Style)FindResource("TargemlyButton"),
    };

    private void SaveLiveZone(int slot, Func<LiveZoneSettings, LiveZoneSettings> change)
    {
        if (fillingZoneEditor) return;
        controller.UpdateLiveZone(change(LiveConfig(slot)));
        // Refresh only when area/name changes; avoid rebuilding the editor while typing.
    }

    private void EditZoneRectangle(int slot, bool output)
    {
        var zone = LiveConfig(slot);
        var current = output ? zone.OutputRegion : zone.Region;
        var picker = new RegionPicker { DefaultRegion = current };
        picker.ShowRegion(current);
        picker.Frame = controller.LastFrame;
        var save = new Button { Content = UiText.L("Save area"), MinWidth = 135,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0),
            Padding = new Thickness(15, 8, 15, 8) };
        var body = new StackPanel { Margin = new Thickness(18) };
        body.Children.Add(new TextBlock { Text = UiText.F(output
            ? "Zone {0}: draw the position for this translation in OBS"
            : "Zone {0}: draw the area to read from the game", slot),
            FontSize = 17, Margin = new Thickness(0, 0, 0, 12),
            TextWrapping = TextWrapping.Wrap });
        body.Children.Add(picker);
        body.Children.Add(save);
        var popup = new Window
        {
            Title = output ? UiText.L("OBS output position") : UiText.L("OCR reading area"),
            Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 820, Height = 530, MinWidth = 540, MinHeight = 440,
            Content = new ScrollViewer { Content = body },
            Background = new SolidColorBrush(Color.FromRgb(18, 26, 39)), Foreground = Brushes.White,
        };
        save.Click += (_, _) =>
        {
            if (!LiveZoneSettings.IsValid(picker.Region))
            {
                UiText.Show("Draw a larger rectangle inside the video (minimum 3% each side).",
                    "Invalid area", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            popup.DialogResult = true;
        };
        if (popup.ShowDialog() != true) return;
        SaveLiveZone(slot, z => output
            ? z with { OutputRegion = picker.Region, Placement = LiveZonePlacement.Custom }
            : z with { Region = picker.Region });
        RefreshLiveZoneEditor();
    }
}
