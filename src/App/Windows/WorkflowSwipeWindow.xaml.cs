using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

internal partial class WorkflowSwipeWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private Point? _start;
    private readonly WorkflowStep _original;
    internal string? Trace => _original.Trace != null && _original.Value.Replace('，', ',').Split(',').Take(4)
        .Select(s => s.Trim()).SequenceEqual(Value.Split(',').Take(4).Select(s => s.Trim())) ? _original.Trace : null;
    private bool _updating;
    internal string Value => string.Join(", ", X1.Text.Trim(), Y1.Text.Trim(), X2.Text.Trim(), Y2.Text.Trim(), TimeMs.Text.Trim());

    internal WorkflowSwipeWindow(WorkflowStep step, ImageSource? preview)
    {
        _original = step;
        InitializeComponent();
        Picture.Source = preview;
        Pad.Height = 320;
        Pad.Width = preview is { Height: > 0 } ? Pad.Height * preview.Width / preview.Height : 160;
        _updating = true;
        var fields = step.Value.Replace('，', ',').Split(',', StringSplitOptions.TrimEntries);
        X1.Text = fields.ElementAtOrDefault(0) ?? "";
        Y1.Text = fields.ElementAtOrDefault(1) ?? "";
        X2.Text = fields.ElementAtOrDefault(2) ?? "";
        Y2.Text = fields.ElementAtOrDefault(3) ?? "";
        TimeMs.Text = (step.Gesture()?.DurationMs ?? 300).ToString(CultureInfo.InvariantCulture);
        _updating = false;
        ValidateRoute();
    }

    private void SetCoordinates(Point start, Point end)
    {
        static string Percent(double n, double span) => (100 * n / span).ToString("0.####", CultureInfo.InvariantCulture);
        _updating = true;
        X1.Text = Percent(start.X, Pad.Width);
        Y1.Text = Percent(start.Y, Pad.Height);
        X2.Text = Percent(end.X, Pad.Width);
        Y2.Text = Percent(end.Y, Pad.Height);
        _updating = false;
        ValidateRoute();
    }

    private void Changed(object sender, TextChangedEventArgs e)
    {
        if (!_updating && ApplyButton != null) ValidateRoute();
    }

    private void ValidateRoute()
    {
        var validTime = int.TryParse(TimeMs.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
            && ms is >= 50 and <= 10000;
        var g = new WorkflowStep(WorkflowAction.Swipe, Value, Trace).Gesture();
        ApplyButton.IsEnabled = g != null && Value.Length <= 1024;
        Error.Text = ApplyButton.IsEnabled ? "" : LocalizationService.Get(validTime ? "FlowSwipeInvalid" : "MappingInvalidDuration");
        if (g == null) Route.Clear();
        else Route.Draw(new(g.X * Pad.Width, g.Y * Pad.Height), new(g.EndX * Pad.Width, g.EndY * Pad.Height),
            g.Path?.Select(p => new Point(p.X * Pad.Width, p.Y * Pad.Height)).ToArray());
    }

    private Point Position(MouseEventArgs e)
    {
        var p = e.GetPosition(Pad);
        return new(Math.Clamp(p.X, 0, Pad.Width), Math.Clamp(p.Y, 0, Pad.Height));
    }

    private void BeginDraw(object sender, MouseButtonEventArgs e)
    {
        if (Pad.CaptureMouse()) _start = Position(e);
    }

    private void MoveDraw(object sender, MouseEventArgs e)
    {
        if (_start is Point start) Route.Draw(start, Position(e));
    }

    private void FinishDraw(object sender, MouseButtonEventArgs e)
    {
        if (_start is not Point start) return;
        var end = Position(e);
        if ((end - start).Length >= 2) SetCoordinates(start, end);
        Pad.ReleaseMouseCapture();
    }

    private void LostDraw(object sender, MouseEventArgs e)
    {
        _start = null;
        ValidateRoute();
    }

    private void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
