using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using IPhoneMirror.App;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;
using IPhoneMirror.UI.Services;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunUiAccessibilityAudit(string output)
    {
        Directory.CreateDirectory(output);
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var owner = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        var vm = (MainViewModel)owner.DataContext;
        var results = new List<object>();
        var failures = new List<string>();
        var expectedCombinations = SupportedUiCultures.All.Count * 2 * 2;
        var environment = new
        {
            os = Environment.OSVersion.VersionString,
            systemHighContrast = SystemParameters.HighContrast,
            systemClientAreaAnimation = SystemParameters.ClientAreaAnimation,
            virtualScreen = new { SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight },
            workArea = SystemParameters.WorkArea.ToString(),
            ownerDpi = VisualTreeHelper.GetDpi(owner).DpiScaleX,
        };
        try
        {
            foreach (var culture in SupportedUiCultures.All)
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            foreach (var darkContrast in new[] { false, true })
            {
                var id = $"{culture}-{theme}-{(darkContrast ? "black" : "white")}";
                FirstRunSetupWindow? window = null;
                ResourceDictionary? palette = null;
                try
                {
                    SetAuditCulture(culture); ThemeService.Apply(theme);
                    AccessibilityAppearance.Apply(app, 2, true);
                    var background = darkContrast ? Brushes.Black : Brushes.White;
                    var foreground = darkContrast ? Brushes.White : Brushes.Black;
                    var disabled = darkContrast ? Brushes.LightGray : Brushes.DimGray;
                    palette = new ResourceDictionary();
                    AccessibilityAppearance.AddContrastPalette(palette, background, foreground,
                        foreground, background, disabled);
                    app.Resources.MergedDictionaries.Add(palette);
                    InteractionAssert(ReferenceEquals(app.FindResource("CaptureStartPressedBrush"), foreground) &&
                        ReferenceEquals(app.FindResource("CaptureStopPressedBrush"), foreground) &&
                        ReferenceEquals(app.FindResource("CaptureActionTextBrush"), background) &&
                        ReferenceEquals(app.FindResource("ButtonDisabledTextBrush"), disabled) &&
                        ReferenceEquals(app.FindResource("SecondaryActionDisabledBrush"), background) &&
                        ReferenceEquals(app.FindResource("SecondaryActionDisabledBorderBrush"), disabled),
                        "Pressed and disabled buttons did not follow the contrast palette: " + id);
                    var store = new FirstRunSetupStore(Path.Combine(output, "unused-preview-checkpoint.json"));
                    window = new FirstRunSetupWindow(vm, store, previewOnly: true) { Owner = owner };
                    window.Show(); AdvanceDispatcher(TimeSpan.FromMilliseconds(100)); window.UpdateLayout();
                    var surface = (Border)window.Template.FindName("RoundedWindowSurface", window);
                    InteractionAssert(ReferenceEquals(surface.Background, background) && ReferenceEquals(window.Foreground, foreground),
                        "The actual setup shell masks the contrast surface or text: " + id);
                    var heading = (TextBlock)window.FindName("Heading");
                    InteractionAssert(heading.FontSize >= 36 && heading.FontSize <= 48,
                        "Actual welcome title must enlarge without overwhelming the page: " + id);
                    var next = (Button)window.FindName("Next");
                    next.BringIntoView(); AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
                    next.Focus(); window.UpdateLayout();
                    InteractionAssert(ReferenceEquals(next.Background, foreground) && ReferenceEquals(next.Foreground, background) &&
                        Visuals(next).OfType<TextBlock>().Any(label => label.IsVisible && ReferenceEquals(label.Foreground, background)),
                        "The setup navigation label is not using the matching highlight text: " + id);
                    InteractionAssert(next.IsKeyboardFocused, "Setup navigation is not keyboard reachable: " + id);
                    var bounds = next.TransformToAncestor(window).TransformBounds(new Rect(next.RenderSize));
                    InteractionAssert(bounds.Top >= 0 && bounds.Bottom <= window.ActualHeight + 1,
                        "Setup keyboard action remains clipped after BringIntoView: " + id);
                    var peer = UIElementAutomationPeer.CreatePeerForElement(next)!;
                    InteractionAssert(!string.IsNullOrWhiteSpace(peer.GetName()) && peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider,
                        "Setup Next is missing its UI Automation name or invoke pattern: " + id);
                    InteractionAssert(next.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)) &&
                        Keyboard.FocusedElement is not null && !next.IsKeyboardFocused,
                        "Setup keyboard traversal is trapped: " + id);
                    var close = Visuals(window).OfType<Button>().Single(button =>
                        System.Windows.Automation.AutomationProperties.GetName(button) == (string)app.FindResource("Close"));
                    var closePeer = UIElementAutomationPeer.CreatePeerForElement(close)!;
                    ((IInvokeProvider)closePeer.GetPattern(PatternInterface.Invoke)!).Invoke();
                    // Invoke queues the close. Wait for both its dispatcher
                    // turn and the focus transfer after layout.
                    var resume = (Button)window.FindName("ContinueSetupButton");
                    var wait = System.Diagnostics.Stopwatch.StartNew();
                    while (window.IsVisible && !resume.IsKeyboardFocused && wait.Elapsed < TimeSpan.FromSeconds(2))
                        AdvanceDispatcher(TimeSpan.FromMilliseconds(16));
                    InteractionAssert(window.IsVisible && ((Border)window.FindName("ExitPanel")).IsVisible,
                        "UI Automation close discarded setup progress without confirmation: " + id);
                    InteractionAssert(ReferenceEquals(resume.Background, background) && ReferenceEquals(resume.Foreground, foreground),
                        "The resume action is not using a readable foreground and background: " + id);
                    InteractionAssert(resume.IsKeyboardFocused && !next.IsEnabled && !next.IsVisible && !next.Focus(),
                        $"Closing setup must move keyboard focus to Continue and block the page underneath. " +
                        $"Resume focused={resume.IsKeyboardFocused}, enabled={resume.IsEnabled}, next enabled={next.IsEnabled}, " +
                        $"visible={next.IsVisible}, focus={(Keyboard.FocusedElement as FrameworkElement)?.Name}, active={window.IsActive}, {id}.");
                    var confirm = Visuals((Border)window.FindName("ExitPanel")).OfType<Button>()
                        .Single(button => Equals(button.Content, app.FindResource("SetupExitSave")));
                    InteractionAssert(resume.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
                        confirm.IsKeyboardFocused && confirm.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
                        resume.IsKeyboardFocused, "Tab escaped the exit confirmation: " + id);
                    if (culture == "ja-JP") SaveWindowRender(window, Path.Combine(output, id + ".png"));
                    resume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
                    InteractionAssert(next.IsVisible && next.IsEnabled && !resume.IsVisible &&
                        window.IsKeyboardFocusWithin, "Continuing setup did not restore keyboard navigation: " + id);
                    next.Focus();
                    window.Close();
                    var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window),
                        Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    resume.RaiseEvent(escape);
                    InteractionAssert(escape.Handled && window.IsVisible && next.IsKeyboardFocused && !resume.IsVisible,
                        "Esc did not return to the control focused before closing setup: " + id);
                    results.Add(new { culture, theme = theme.ToString(), contrast = darkContrast ? "black" : "white",
                        textScale = 2, actualHeadingSize = heading.FontSize, nextAutomationName = peer.GetName(),
                        keyboardTraversal = true, closeConfirmation = true });
                }
                catch (Exception error) { failures.Add(id + ": " + error.GetBaseException().Message); }
                finally
                {
                    if (window is not null)
                    {
                        typeof(FirstRunSetupWindow).GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
                        window.Close();
                    }
                    if (palette is not null) app.Resources.MergedDictionaries.Remove(palette);
                }
            }
        }
        finally
        {
            File.WriteAllText(Path.Combine(output, "results.json"), JsonSerializer.Serialize(new
            {
                environment, expectedCombinations, actualCombinations = results.Count, results, failures,
                limits = new[] { "Contrast palettes are injected without changing Windows settings.",
                    "UI Automation provider and keyboard tests do not certify audible Narrator output.",
                    "Actual multi-monitor DPI transitions require multiple monitors with different DPI." },
            }, new JsonSerializerOptions { WriteIndented = true }));
            CloseWorkspaceTestWindow(owner); app.Shutdown();
        }
        foreach (var failure in failures) Console.Error.WriteLine(failure);
        Console.WriteLine($"UI accessibility: {results.Count}/{expectedCombinations} actual setup shells, {failures.Count} failures; inverse palettes, 200% title, keyboard traversal, UIA names/invoke and safe close.");
        return failures.Count == 0 && results.Count == expectedCombinations ? 0 : 1;
    }
}
