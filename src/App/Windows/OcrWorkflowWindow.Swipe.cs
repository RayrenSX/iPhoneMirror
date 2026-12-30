using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

using static IPhoneMirror.App.Windows.ProfileLibraryActions;

namespace IPhoneMirror.App.Windows;

internal partial class OcrWorkflowWindow
{
    private sealed record SwipePreset(string Direction, string Arrow, string Coordinates)
    {
        internal string Label => $"{Arrow}  {L("MappingActionSwipe" + Direction)}";
        private readonly TouchGesture _path = new WorkflowStep(WorkflowAction.Swipe, Coordinates).Gesture()!;
        internal bool Matches(TouchGesture g) =>
            g.Path == null && (g.X, g.Y, g.EndX, g.EndY) == (_path.X, _path.Y, _path.EndX, _path.EndY);
    }

    private static readonly SwipePreset[] SwipePresets =
    [
        new("Up", "↑", "50, 80, 50, 20"),
        new("Down", "↓", "50, 20, 50, 80"),
        new("Left", "←", "80, 50, 20, 50"),
        new("Right", "→", "20, 50, 80, 50"),
    ];

    private static string SwipeSummary(WorkflowStep step)
    {
        if (step.Action != WorkflowAction.Swipe) return "";
        if (step.Gesture() is not { } gesture) return L("MappingSwipeDirection") + " ▾";
        var label = SwipePresets.FirstOrDefault(p => p.Matches(gesture))?.Label;
        if (label == null)
        {
            var angle = Math.Atan2(gesture.EndY - gesture.Y, gesture.EndX - gesture.X);
            var arrow = "→↘↓↙←↖↑↗"[(8 + (int)Math.Round(angle * 4 / Math.PI)) % 8];
            label = (gesture.X, gesture.Y) == (gesture.EndX, gesture.EndY) ?
                L("IndependentWindowLayoutCustom") : $"{arrow}  {L("IndependentWindowLayoutCustom")}";
        }
        return $"{label}  ·  {gesture.DurationMs} ms  ▾";
    }

    private Point ClampToSurface(Point p) => new(Math.Clamp(p.X, 0, _width), Math.Clamp(p.Y, 0, _height));

    private void PreviewSwipe(Step step)
    {
        if (_cancel != null || _picking != null) return;
        Hit.Width = 0;
        if (_width > 0 && step.Value.Gesture() is { } g)
            SwipeLine.Draw(new(g.X * _width, g.Y * _height), new(g.EndX * _width, g.EndY * _height),
                g.Path?.Select(p => new Point(p.X * _width, p.Y * _height)).ToArray());
    }

    private void SwipeFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not Button { DataContext: Step step } || _cancel != null) return;
        if (_picking == step.Number - 1) return;
        if (_picking != null) CancelPick();
        StepHelp.Text = L("FlowSwipeHint");
        PreviewSwipe(step);
    }

    private void SwipeBlurred(object sender, KeyboardFocusChangedEventArgs e) => ResetStepHelp();

    private void ShowSwipeOptions(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Step step } button || _cancel != null) return;
        if (_picking != null) CancelPick();
        PreviewSwipe(step);
        SwipeMenu(button).IsOpen = true;
    }

    private ContextMenu SwipeMenu(Button button)
    {
        var step = (Step)button.DataContext;
        var index = step.Number - 1;
        var gesture = step.Value.Gesture();
        var menu = MakeMenu(button);
        void Apply(string value, string? trace = null)
        {
            if (_closed || _cancel != null || !Steps.Items.Contains(step)) return;
            var items = Entries;
            items[index] = new(WorkflowAction.Swipe, value, trace);
            SetSteps(items, index);
        }
        foreach (var preset in SwipePresets)
        {
            var item = MenuEntry(preset.Label, () => Apply($"{preset.Coordinates}, {gesture?.DurationMs ?? 300}"));
            item.IsChecked = gesture != null && preset.Matches(gesture);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var draw = MenuEntry(L("FlowDrawSwipe"), () => StartPick(index));
        draw.IsEnabled = CanTest;
        draw.ToolTip = L(CanTest ? "FlowPickSwipe" : "FlowReady");
        ToolTipService.SetShowOnDisabled(draw, true);
        menu.Items.Add(draw);
        menu.Items.Add(MenuEntry(L("FlowEditSwipe"), () =>
        {
            var dialog = new WorkflowSwipeWindow(step.Value, Preview.Source) { Owner = this };
            if (dialog.ShowDialog() == true) Apply(dialog.Value, dialog.Trace);
        }));
        return menu;
    }
}

// Draw in the same coordinates as the underlying preview, even when the Viewbox scales it.
internal sealed class SwipePath : FrameworkElement
{
    private Point _start, _end;
    private Point[]? _points;

    public SwipePath() { }

    internal void Clear() => Draw(default, default);

    internal void Draw(Point start, Point end, Point[]? points = null)
    {
        _points = points;
        (_start, _end) = (start, end);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var color = TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue;
        if (_points is { Length: > 2 } points)
        {
            var line = new StreamGeometry();
            using (var path = line.Open())
            {
                path.BeginFigure(_start, false, false);
                path.PolyLineTo(points, true, true);
            }
            var size = Math.Max(2, Math.Max(ActualWidth, ActualHeight) / 105);
            dc.DrawGeometry(null, new Pen(Brushes.White, size * 1.6), line);
            dc.DrawGeometry(null, new Pen(color, size), line);
            dc.DrawEllipse(color, new Pen(Brushes.White, size * 0.4), _start, size * 1.5, size * 1.5);
            return;
        }
        var direction = _end - _start;
        var length = direction.Length;
        if (length < 1) return;
        direction.Normalize();
        var unit = Math.Min(length / 7, Math.Max(2, Math.Max(ActualWidth, ActualHeight) / 105));
        var side = new Vector(-direction.Y, direction.X) * unit * 1.6;
        var head = _end - direction * (unit * 3.2);
        var arrow = new StreamGeometry();
        using (var ctx = arrow.Open())
        {
            ctx.BeginFigure(_end, true, true);
            ctx.LineTo(head + side, true, false);
            ctx.LineTo(head - side, true, false);
        }
        var outline = new Pen(Brushes.White, unit * 0.55) { LineJoin = PenLineJoin.Round };
        dc.DrawLine(new Pen(Brushes.White, unit * 1.95), _start, head);
        dc.DrawGeometry(color, outline, arrow);
        dc.DrawLine(new Pen(color, unit), _start, head + direction * unit);
        dc.DrawEllipse(color, outline, _start, unit * 1.45, unit * 1.45);
    }
}
