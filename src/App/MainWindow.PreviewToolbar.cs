using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private readonly Dictionary<string, FrameworkElement> _previewToolbarItems = [];
    private PreviewToolbarSettings _previewToolbarSettings = new();
    private bool _openingToolbarEditor;

    internal sealed record ToolbarPreviewSnapshot(ulong Session, BitmapSource? Video,
        DeviceFrameProfile? Frame, int Rotation, BitmapSource? Artwork, Brush? ScreenMask);

    internal Rect ToolbarFocusRegion()
    {
        if (!EnvironmentPanel.IsVisible) return Rect.Empty;
        var bounds = Rect.Empty;
        var viewport = PreviewToolbarScrollViewer.TransformToAncestor(this).TransformBounds(new Rect(PreviewToolbarScrollViewer.RenderSize));
        foreach (FrameworkElement item in PreviewQuickActions.Children)
            if (item.IsVisible && item.ActualWidth > 0 && item.ActualHeight > 0)
            {
                var visible = Rect.Intersect(viewport, item.TransformToAncestor(this).TransformBounds(new Rect(item.RenderSize)));
                if (!visible.IsEmpty) bounds.Union(visible);
            }
        if (!bounds.IsEmpty) bounds.Inflate(10, 10);
        return bounds;
    }

    private async Task<ToolbarPreviewSnapshot?> PrepareToolbarPreviewAsync()
    {
        if (!MainPreviewHost.IsVisible || _viewModel.SelectedDevice is not { } device) return null;
        var session = _viewModel.CurrentSessionHandle;
        if (!_viewModel.CanCopyDeviceScreenText(device.Udid, session)) return null;
        var (frame, rotation) = GetMainPreviewDeviceFrame();
        var readFrame = _viewModel.CreateDeviceScreenshotCapture(device.Udid, 1280, 1280);
        try
        {
            return await Task.Run(() =>
            {
                var video = readFrame() is { } decoded ? ScreenshotService.CreateBitmap(decoded) : null;
                var snapshotRotation = rotation;
                if (video is not null)
                {
                    var orientation = video.PixelWidth > video.PixelHeight ? 1 : 0;
                    if ((rotation & 1) != orientation) snapshotRotation = orientation;
                }
                BitmapSource? artwork = null;
                Brush? mask = null;
                if (frame is not null)
                {
                    artwork = BitmapSource.Create(frame.FrameWidth, frame.FrameHeight, 96, 96,
                        PixelFormats.Pbgra32, null, frame.Pixels, frame.FrameWidth * 4);
                    if (snapshotRotation % 4 != 0)
                        artwork = new TransformedBitmap(artwork, new RotateTransform(snapshotRotation % 4 * 90));
                    artwork.Freeze();
                    mask = PhoneFrameGeometry.CreateScreenMask(frame, snapshotRotation);
                }
                return new ToolbarPreviewSnapshot(session, video, frame, snapshotRotation, artwork, mask);
            });
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("window", "toolbar_preview_snapshot_failed", error);
            return null;
        }
    }

    internal BitmapSource? CaptureToolbarFocusScene(ToolbarPreviewSnapshot? preview)
    {
        var currentOpacity = EnvironmentPanel.Opacity;
        try
        {
            EnvironmentPanel.SetCurrentValue(OpacityProperty, 0d);
            Drawing? overlay = null;
            if (preview is not null && preview.Session == _viewModel.CurrentSessionHandle &&
                !_viewModel.IsVideoProtected && MainPreviewHost.IsVisible)
            {
                var bounds = new Rect(MainPreviewHost.TranslatePoint(new Point(), this), MainPreviewHost.RenderSize);
                overlay = DrawToolbarPreview(preview, bounds);
            }
            return PreviewToolbarSettingsWindow.CaptureFocusVisual(this, overlay);
        }
        finally { EnvironmentPanel.SetCurrentValue(OpacityProperty, currentOpacity); }
    }

    private static Drawing? DrawToolbarPreview(ToolbarPreviewSnapshot preview, Rect bounds)
    {
        var width = (int)Math.Round(bounds.Width);
        var height = (int)Math.Round(bounds.Height);
        if (width < 1 || height < 1) return null;
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            if (preview.Frame is { } frame && preview.Artwork is { } artwork)
            {
                var outer = PhoneFrameGeometry.ArtworkBounds(frame, preview.Rotation, width, height);
                var screen = PhoneFrameGeometry.ScreenBounds(frame, preview.Rotation, width, height);
                outer.Offset(bounds.Left, bounds.Top);
                screen.Offset(bounds.Left, bounds.Top);
                context.DrawImage(artwork, outer);
                if (preview.Video is { } video && preview.ScreenMask is { } mask)
                {
                    context.PushOpacityMask(mask);
                    context.DrawImage(video, screen);
                    context.Pop();
                }
            }
            else if (preview.Video is { } video)
            {
                var picture = PreviewCoordinateMapper.ContentRect(bounds.Width, bounds.Height,
                    (uint)video.PixelWidth, (uint)video.PixelHeight);
                if (!picture.IsEmpty)
                {
                    picture.Offset(bounds.Left, bounds.Top);
                    context.PushClip(new RectangleGeometry(bounds, 15, 15));
                    context.DrawRectangle(Brushes.Black, null, bounds);
                    context.DrawImage(video, picture);
                    context.Pop();
                }
            }
        }
        return drawing;
    }

    internal BitmapSource? CaptureToolbarFocusImage(Rect bounds)
    {
        if (!EnvironmentPanel.IsVisible) return null;
        var origin = TranslatePoint(bounds.TopLeft, EnvironmentPanel);
        return PreviewToolbarSettingsWindow.CaptureFocusRegion(EnvironmentPanel, new Rect(origin, bounds.Size));
    }

    private void InitializePreviewToolbar()
    {
        if (_previewToolbarItems.Count > 0) return;
        foreach (var button in new[] { QuickScreenshotButton, SidebarQuickScreenshotButton })
        {
            var menu = new ContextMenu();
            menu.SetResourceReference(StyleProperty, "DeviceContextMenuStyle");
            Controls.ScreenshotMenu.AddActions(menu, action => _ = CaptureSelectedScreenshotAsync(action));
            if (button == QuickScreenshotButton)
            {
                menu.Items.Add(new Separator());
                var customize = new MenuItem();
                customize.SetResourceReference(HeaderedItemsControl.HeaderProperty, "ToolbarCustomize");
                customize.SetResourceReference(StyleProperty, "DeviceMenuItemStyle");
                customize.Click += OnCustomizePreviewToolbar;
                menu.Items.Add(customize);
            }
            button.ContextMenu = menu;
            button.SetResourceReference(ToolTipProperty, "ScreenshotActionsHelp");
        }
        foreach (var button in PreviewQuickActions.Children.OfType<Button>())
        {
            var id = AutomationProperties.GetAutomationId(button);
            button.DataContext = _viewModel;
            ToolTipService.SetShowOnDisabled(button, true);
            _previewToolbarItems.Add(id, button);
        }
        ApplyPreviewToolbar((Application.Current as App)?.UpdateSettings.PreviewToolbar ?? new());
    }

    internal void ApplyPreviewToolbar(PreviewToolbarSettings settings)
    {
        _previewToolbarSettings = settings.Normalize();
        var desired = _previewToolbarSettings.Items.Select(id => _previewToolbarItems[id]).ToArray();
        if (!PreviewQuickActions.Children.Cast<UIElement>().SequenceEqual(desired))
        {
            PreviewQuickActions.Children.Clear();
            foreach (var item in desired) PreviewQuickActions.Children.Add(item);
        }
        PreviewToolbarScrollViewer.IconsOnly = _previewToolbarSettings.IconsOnly;
    }

    private async void OnCustomizePreviewToolbar(object sender, RoutedEventArgs e)
    {
        if (_openingToolbarEditor) return;
        _openingToolbarEditor = true;
        try
        {
            var preview = await PrepareToolbarPreviewAsync();
            if (IsVisible && !_shutdownStarted && WindowState != WindowState.Minimized)
                ShowToolbarEditor(null, preview);
        }
        finally { _openingToolbarEditor = false; }
    }

    internal void OpenToolbarEditor(Window owner) => ShowToolbarEditor(owner, null);

    private void ShowToolbarEditor(Window? owner, ToolbarPreviewSnapshot? preview)
    {
        InitializePreviewToolbar();
        var baseline = _previewToolbarSettings.Clone();
        var catalog = _previewToolbarItems.Where(x => x.Value is Button).Select(x =>
            new ToolbarAction(x.Key, AutomationProperties.GetName(x.Value),
                ((StackPanel)((Button)x.Value).Content).Children.OfType<Controls.ThemedSymbolIcon>().FirstOrDefault()?.Symbol
                    ?? Wpf.Ui.Controls.SymbolRegular.Apps24)).ToList();
        var dialog = new PreviewToolbarSettingsWindow(baseline, catalog, ApplyPreviewToolbar, draft =>
        {
            if (Application.Current is not App app) return false;
            var previous = app.UpdateSettings.PreviewToolbar;
            app.UpdateSettings.PreviewToolbar = draft.Normalize();
            if (app.SaveUpdateSettings()) return true;
            app.UpdateSettings.PreviewToolbar = previous; return false;
        }) { Owner = owner ?? this };
        if (owner is null) dialog.ConfigureToolbarFocus(this, EnvironmentPanel, preview);
        if (dialog.ShowDialog() != true) ApplyPreviewToolbar(baseline);
    }
}
