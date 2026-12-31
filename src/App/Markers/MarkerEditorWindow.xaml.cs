using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal partial class MarkerEditorWindow : Window
{
    private readonly Marker _draft;
    private readonly string _initialLabel;
    private readonly Action<Marker>? _preview;
    private int _width, _height;
    internal bool DeleteRequested { get; private set; }
    private bool _cancelled;
    internal Marker? EditedMarker => _cancelled || DeleteRequested ? null : _draft.Copy().Sanitize();
    private static readonly string[] Colors = ["#61FA7A", "#68D7FF", "#B7A1FF", "#FF6B6B", "#FFD166", "#FFFFFF", "#000000"];

    public MarkerEditorWindow(Marker marker, int width = 0, int height = 0, Action<Marker>? preview = null)
    {
        InitializeComponent();
        MaxHeight = Math.Max(260, SystemParameters.WorkArea.Height - 10);
        _draft = marker.Copy().Sanitize(); _preview = preview;
        _width = width; _height = height;
        NudgeRow.Visibility = marker.GameTarget == null && width > 1 && height > 1 ? Visibility.Visible : Visibility.Collapsed;
        LabelBox.Text = _initialLabel = _draft.Label;
        LabelBox.IsReadOnly = _draft.Linked;
        LabelRow.Visibility = DeleteButton.Visibility = _draft.Linked ? Visibility.Collapsed : Visibility.Visible;
        WidthSlider.Value = _draft.WRatio * 100d;
        HeightSlider.Value = _draft.HRatio * 100d;
        InnerSlider.Value = (_draft.InnerRatio ?? .45) * 100d;
        StrokeSlider.Value = _draft.StrokeWidthDp;
        MarkerOpacitySlider.Value = _draft.Opacity * 100d;
        Handles.IsChecked = _draft.ShowResizeHandles;
        (_draft.Type switch { MarkerType.RECT => Rectangle, MarkerType.JOYSTICK => Joystick, _ => Circle }).IsChecked = true;
        (_draft.StrokeStyle == MarkerStrokeStyle.DASHED ? Dashed : Solid).IsChecked = true;
        foreach (var hex in Colors.Append(_draft.ColorHex).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            var button = new Button
            {
                Tag = hex,
                Background = brush,
                Padding = new Thickness(0),
                Margin = new Thickness(3, 1, 3, 1),
                ToolTip = hex,
                BorderBrush = Brushes.LightSlateGray,
                FontWeight = FontWeights.Bold,
                Foreground = hex.Equals("#000000", StringComparison.OrdinalIgnoreCase) ? Brushes.White : Brushes.Black
            };
            System.Windows.Automation.AutomationProperties.SetName(button, L.Get("MarkerColor") + " " + hex);
            button.Click += (_, _) => { _draft.ColorHex = hex; Preview(); };
            Palette.Children.Add(button);
        }
        LabelBox.TextChanged += (_, _) =>
        {
            _draft.Label = LabelBox.Text;
            _draft.AutomaticLabel = marker.AutomaticLabel && _draft.Label == _initialLabel;
            Preview();
        };
        Handles.Click += (_, _) => { _draft.ShowResizeHandles = Handles.IsChecked == true; Preview(); };
        WidthSlider.ValueChanged += (_, _) =>
        {
            _draft.WRatio = (float)(WidthSlider.Value / 100);
            if (_draft.Type != MarkerType.RECT) _draft.HRatio = _draft.WRatio;
            Preview();
        };
        HeightSlider.ValueChanged += (_, _) => { _draft.HRatio = (float)(HeightSlider.Value / 100); Preview(); };
        InnerSlider.ValueChanged += (_, _) => { _draft.InnerRatio = (float)(InnerSlider.Value / 100); Preview(); };
        StrokeSlider.ValueChanged += (_, _) =>
        {
            _draft.StrokeWidthDp = (float)StrokeSlider.Value;
            float scale = Math.Clamp(_draft.StrokeWidthDp / 2.5f, .6f, 3f);
            _draft.DashStyle = new DashStyleData { DashLengthDp = 6 * scale, GapLengthDp = 4 * scale };
            Preview();
        };
        MarkerOpacitySlider.ValueChanged += (_, _) => { _draft.Opacity = (float)(MarkerOpacitySlider.Value / 100); Preview(); };
        foreach (var option in new[] { Circle, Rectangle, Joystick }) option.Checked += (_, _) =>
        {
            _draft.Type = Rectangle.IsChecked == true ? MarkerType.RECT : Joystick.IsChecked == true ? MarkerType.JOYSTICK : MarkerType.CIRCLE;
            _draft.CornerRadiusRatio = _draft.Type == MarkerType.RECT ? 0 : null;
            _draft.HRatio = _draft.Type == MarkerType.RECT ? (float)(HeightSlider.Value / 100) : _draft.WRatio;
            Preview();
        };
        foreach (var option in new[] { Dashed, Solid }) option.Checked += (_, _) =>
        {
            _draft.StrokeStyle = Dashed.IsChecked == true ? MarkerStrokeStyle.DASHED : MarkerStrokeStyle.SOLID;
            Preview();
        };
        Preview();
        StyleRoot.Loaded += (_, _) =>
        {
            if (_draft.Linked) WidthSlider.Focus();
            else { LabelBox.Focus(); LabelBox.SelectAll(); }
        };
        StyleRoot.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; _cancelled = true; Close(); } };
    }
    internal void MoveDraft(float x, float y)
    {
        _draft.XRatio = Math.Clamp(x, 0, 1);
        _draft.YRatio = Math.Clamp(y, 0, 1);
        Preview();
    }
    internal void FollowCanvas(ScreenClientRect? area)
    {
        if (area is { } r) { _width = r.Width; _height = r.Height; }
    }
    private void Preview()
    {
        WidthLabel.SetResourceReference(TextBlock.TextProperty, _draft.Type == MarkerType.RECT ? "MarkerWidth" : "MarkerDiameter");
        HeightRow.Visibility = _draft.Type == MarkerType.RECT ? Visibility.Visible : Visibility.Collapsed;
        InnerRow.Visibility = _draft.Type == MarkerType.JOYSTICK ? Visibility.Visible : Visibility.Collapsed;
        WidthText.Text = $"{WidthSlider.Value:0.#}%";
        HeightText.Text = $"{HeightSlider.Value:0.#}%";
        InnerText.Text = $"{InnerSlider.Value:0.#}%";
        StrokeText.Text = $"{StrokeSlider.Value:0.#} dp";
        OpacityText.Text = $"{MarkerOpacitySlider.Value:0}%";
        foreach (Button b in Palette.Children)
            b.Content = string.Equals((string)b.Tag, _draft.ColorHex, StringComparison.OrdinalIgnoreCase) ? "✓" : "";
        _preview?.Invoke(_draft);
    }
    private void Nudge_OnClick(object sender, RoutedEventArgs e)
    {
        if (_width <= 1 || _height <= 1) return;
        switch (((Button)sender).Tag)
        {
            case "Left": _draft.XRatio -= 1f / _width; break;
            case "Right": _draft.XRatio += 1f / _width; break;
            case "Up": _draft.YRatio -= 1f / _height; break;
            case "Down": _draft.YRatio += 1f / _height; break;
        }
        _draft.XRatio = Math.Clamp(_draft.XRatio, 0, 1); _draft.YRatio = Math.Clamp(_draft.YRatio, 0, 1);
        Preview();
    }
    private void Clear_OnClick(object sender, RoutedEventArgs e) { LabelBox.Clear(); LabelBox.Focus(); }
    private void Cancel_OnClick(object sender, RoutedEventArgs e) { _cancelled = true; Close(); }
    private void Delete_OnClick(object sender, RoutedEventArgs e) { DeleteRequested = true; Close(); }
    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        _draft.Label = LabelBox.Text.Trim();
        if (!LabelBox.IsReadOnly && _draft.Label != _initialLabel) _draft.AutomaticLabel = false;
        Close();
    }
}
