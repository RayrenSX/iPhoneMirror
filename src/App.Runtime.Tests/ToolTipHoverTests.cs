using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    // Opt-in check for the actual WPF popup service, including automatically generated tooltips.
    private static int RunToolTipHoverTests(string output)
    {
        Directory.CreateDirectory(output);
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var panel = new StackPanel { Margin = new Thickness(20) };
        var target = new Button { Content = "Hover", Height = 48 };
        var blank = new Border { Background = Brushes.Transparent, Height = 44 };
        panel.Children.Add(blank);
        panel.Children.Add(target);
        var window = new Window { Content = panel, Width = 520, Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true, ShowInTaskbar = false };
        ToolTipService.SetInitialShowDelay(target, 50);
        ToolTipService.SetBetweenShowDelay(target, 0);
        ToolTip? opened = null;
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent,
            new RoutedEventHandler((sender, _) => opened = (ToolTip)sender));
        InteractionAssert(WindowDragGetCursorPos(out var prior), "Missing desktop pointer");
        try
        {
            window.Show();
            window.Activate();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(350));
            void Hover(FrameworkElement element)
            {
                var p = element.PointToScreen(new Point(20, 20));
                var screen = new MappingInputPoint((int)p.X, (int)p.Y);
                InteractionAssert(MappingWindowFromPoint(screen) == new WindowInteropHelper(window).Handle &&
                    MappingSetCursorPos(screen.X, screen.Y), $"Hover target {element} is obscured at {p}. Expected {new WindowInteropHelper(window).Handle}, got {MappingWindowFromPoint(screen)}.");
                AdvanceDispatcher(TimeSpan.FromMilliseconds(360));
            }
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                ThemeService.Apply(theme);
                foreach (var hidden in new[] { false, true })
                {
                    app.RefreshInterfaceDescriptionVisibility(hidden);
                    foreach (var value in new object[] { "", "  \t", new ToolTip { Content = "" },
                        app.FindResource("LanguageToolTip"), new ToolTip { Content = app.FindResource("TitleBarCloseToolTip") },
                        string.Join(" ", Enumerable.Repeat(app.FindResource("PreviewRateHelp").ToString(), 6)) })
                    {
                        Hover(blank);
                        opened = null;
                        target.ToolTip = value;
                        Hover(target);
                        string expected = (string)(value is ToolTip tip ? tip.Content : value);
                        if (string.IsNullOrWhiteSpace(expected))
                        {
                            InteractionAssert(opened == null, "Empty tooltip opened.");
                            continue;
                        }
                        if (opened is not { IsOpen: true }) throw new InvalidOperationException("Missing hover text: " + expected);
                        var label = FindVisualDescendants<TextBlock>(opened).FirstOrDefault(text => text.Text == expected);
                        InteractionAssert(label is { IsVisible: true, ActualHeight: > 0, ActualWidth: > 0 } &&
                            label.Foreground == app.FindResource("TextBrush") && opened.ActualWidth <= 381,
                            $"Unreadable tooltip in {theme}: {expected}");
                        if (expected.Length > 60)
                            SavePreviewVisual(opened, Path.Combine(output, $"tip-{theme}.png"));
                    }
                }
            }
            Console.WriteLine("PASS empty, whitespace, localized, explicit and long hover text in both themes with descriptions on and off.");
            return 0;
        }
        finally
        {
            window.Close();
            MappingSetCursorPos(prior.X, prior.Y);
            app.Shutdown();
        }
    }
}
