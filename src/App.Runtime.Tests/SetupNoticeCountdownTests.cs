using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private sealed class NoticeTestClock : TimeProvider
    {
        private long _ticks = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

    private static int RunSetupNoticeCountdownTests(string output)
    {
        Directory.CreateDirectory(output);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(Path.GetFullPath(output), "settings.json")));
        var main = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        var vm = (MainViewModel)main.DataContext;
        FirstRunSetupWindow? notice = null;
        try
        {
            TestWelcomeRoutes(vm, output);
            foreach (var language in IPhoneMirror.UI.Services.SupportedUiCultures.All)
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                LocalizationService.SetLanguage(language); ThemeService.Apply(theme);
                var store = new FirstRunSetupStore(Path.Combine(Path.GetFullPath(output), language + theme + ".json"));
                store.Save(new FirstRunSetupState { Step = SetupStep.FreeSoftwareNotice });
                var clock = new NoticeTestClock();
                notice = new FirstRunSetupWindow(vm, store, previewOnly: true) { Width = 880, Height = 760, NoticeTimeProvider = clock };
                notice.Show(); ToolsPump();
                var next = (Button)notice.FindName("Next");
                var skip = (Button)notice.FindName("Skip");
                InteractionAssert(!next.IsEnabled && next.Content.ToString()!.Contains('3') && !skip.IsVisible,
                    "Entry must show the three-second countdown and hide Skip.");
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                KeyboardCall(notice, "SkipClick", skip, new RoutedEventArgs());
                KeyboardCall(notice, "SkipCurrentStep");
                ToolsComplete((Task)KeyboardCall(notice, "AdvanceAsync")!);
                InteractionAssert(notice.State.Step == SetupStep.FreeSoftwareNotice,
                    "Routed clicks, skip and direct advance must all respect the reading delay.");
                if (language == "zh-CN") SaveWindowRender(notice, Path.Combine(output, theme + "-reading-3s.png"));
                clock.Advance(TimeSpan.FromMilliseconds(2999));
                KeyboardCall(notice, "UpdateNoticeCountdown");
                typeof(FirstRunSetupWindow).GetMethod("Render", KeyboardTestMembers | System.Reflection.BindingFlags.DeclaredOnly)!.Invoke(notice, null);
                InteractionAssert(!next.IsEnabled && next.Content.ToString()!.Contains('1'),
                    "The timer must not round up elapsed time or reset on rerender.");
                clock.Advance(TimeSpan.FromMilliseconds(1));
                KeyboardCall(notice, "UpdateNoticeCountdown");
                notice.UpdateLayout(); ToolsPump();
                InteractionAssert(next.IsEnabled && next.Content.ToString() == LocalizationService.Get("SetupNoticeContinue"),
                    "At exactly three seconds the explicit Continue action must become available.");
                if (language == "zh-CN") SaveWindowRender(notice, Path.Combine(output, theme + "-ready.png"));
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); ToolsPump();
                InteractionAssert(notice.State.Step == SetupStep.SupportAuthor, "Continue must open voluntary support once the delay ends.");
                var payments = ComponentVisuals<DonationPaymentPanel>(notice).Single();
                var scroller = (ScrollViewer)notice.FindName("Scroller");
                var viewportWidth = scroller.ViewportWidth;
                var footer = (Grid)notice.FindName("SetupFooter");
                var footerBounds = footer.TransformToAncestor(notice).TransformBounds(new Rect(footer.RenderSize));
                var chinese = language == "zh-CN" || language == "zh-TW" || language == "zh-HK";
                InteractionAssert(next.IsEnabled && skip.IsVisible, "Support must allow immediate Next or Skip.");
                if (chinese)
                {
                    AssertDonationMethods(payments, DonationPaymentMethod.WeChat, DonationPaymentMethod.Alipay);
                    AssertDonationButtons(payments, "ShowPayPalButton");
                    if (language == "zh-CN")
                        SaveWindowRender(notice, Path.Combine(output, theme + "-chinese-default.png"));
                    ClickDonationButton(payments, "ShowPayPalButton");
                    AssertDonationMethods(payments, DonationPaymentMethod.PayPal);
                    AssertDonationButtons(payments, "ShowLocalPairButton");
                    AssertHorizontalLayout();
                    ClickDonationButton(payments, "ShowLocalPairButton");
                    AssertDonationMethods(payments, DonationPaymentMethod.WeChat, DonationPaymentMethod.Alipay);
                }
                else
                {
                    AssertDonationMethods(payments, DonationPaymentMethod.PayPal);
                    AssertDonationButtons(payments, "ShowLocalPairButton");
                    if (language == "en-US")
                        SaveWindowRender(notice, Path.Combine(output, theme + "-english-default.png"));
                    ClickDonationButton(payments, "ShowLocalPairButton");
                    AssertDonationMethods(payments, DonationPaymentMethod.WeChat, DonationPaymentMethod.Alipay);
                    AssertDonationButtons(payments, "ShowPayPalButton");
                    AssertHorizontalLayout();
                    if (language == "en-US")
                        SaveWindowRender(notice, Path.Combine(output, theme + "-english-wechat-alipay.png"));
                    ClickDonationButton(payments, "ShowPayPalButton");
                    AssertDonationMethods(payments, DonationPaymentMethod.PayPal);
                }
                AssertHorizontalLayout();
                store.Save(notice.State);
                InteractionAssert(store.Load().Step == SetupStep.SupportAuthor, "Support checkpoint was not preserved.");
                if (language == "zh-CN" && theme == AppTheme.Light)
                {
                    notice.Width = notice.MinWidth;
                    notice.UpdateLayout();
                    AssertDonationMethods(payments, DonationPaymentMethod.WeChat, DonationPaymentMethod.Alipay);
                    LocalizationService.SetLanguage(LocalizationService.English);
                    notice.UpdateLayout();
                    AssertDonationMethods(payments, DonationPaymentMethod.PayPal);
                    AssertDonationButtons(payments, "ShowLocalPairButton");
                    LocalizationService.SetLanguage(language);
                    notice.UpdateLayout();
                    AssertDonationMethods(payments, DonationPaymentMethod.WeChat, DonationPaymentMethod.Alipay);

                    foreach (var failedMethod in Enum.GetValues<DonationPaymentMethod>())
                    {
                        notice.LoadSetupDonationImage = method => method == failedMethod
                            ? throw new InvalidDataException("Test-only image verification failure") : DonationAssets.Load(method);
                        typeof(FirstRunSetupWindow).GetMethod("Render", KeyboardTestMembers | System.Reflection.BindingFlags.DeclaredOnly)!.Invoke(notice, null);
                        notice.UpdateLayout(); ToolsPump();
                        InteractionAssert(!ComponentVisuals<Image>(notice).Any(image => image.Source is not null) &&
                            ComponentVisuals<PayPalDonationCard>(notice).All(card => !card.IsVisible) && next.IsEnabled &&
                            ComponentVisuals<TextBlock>(notice).Any(text => text.Text == LocalizationService.Get("DonationIntegrityFailure")),
                            "If any code fails verification, hide all payment options and keep setup usable.");
                    }
                    notice.LoadSetupDonationImage = DonationAssets.Load;
                }
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); ToolsPump();
                InteractionAssert(notice.State.Step == SetupStep.ApplicationMode, "Support must allow continuing without payment.");
                InteractionAssert(scroller.VerticalScrollBarVisibility == ScrollBarVisibility.Auto,
                    "Leaving support must restore the normal setup scrollbar policy.");
                ((Button)notice.FindName("Previous")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); ToolsPump();
                skip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); ToolsPump();
                InteractionAssert(notice.State.Step == SetupStep.ApplicationMode, "Support Skip must continue without payment.");
                ((Button)notice.FindName("Previous")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); ToolsPump();
                ((Button)notice.FindName("Previous")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); ToolsPump();
                InteractionAssert(notice.State.Step == SetupStep.FreeSoftwareNotice && !next.IsEnabled &&
                    next.Content.ToString()!.Contains('3'), "Reentering the page must start a fresh visible countdown.");
                var timer = (DispatcherTimer)KeyboardField(notice, "_noticeTimer");
                SetKeyboardField(notice, "_allowClose", true); notice.Close();
                InteractionAssert(!timer.IsEnabled, "Closing setup must stop the countdown timer.");
                notice = null;

                void AssertHorizontalLayout()
                {
                    var bounds = footer.TransformToAncestor(notice!).TransformBounds(new Rect(footer.RenderSize));
                    InteractionAssert(Math.Abs(scroller.ViewportWidth - viewportWidth) <= 0.5 &&
                        Math.Abs(bounds.X - footerBounds.X) <= 0.5 && Math.Abs(bounds.Width - footerBounds.Width) <= 0.5,
                        "Switching donation methods must keep the setup viewport and footer horizontally stable.");
                }
            }
            Console.WriteLine("PASS notice/support: 3-second reading gate, language defaults and payment switches, integrity-failure fallback, immediate voluntary skip/continue, saved checkpoints, back/reentry, timer cleanup and both themes in all languages.");
            return 0;
        }
        finally
        {
            if (notice is not null) { SetKeyboardField(notice, "_allowClose", true); notice.Close(); }
            CloseWorkspaceTestWindow(main); app.Shutdown();
        }
    }

    private static void TestWelcomeRoutes(MainViewModel vm, string output)
    {
        var store = new FirstRunSetupStore(Path.Combine(Path.GetFullPath(output), "quick-start.json"));
        store.Save(new FirstRunSetupState());
        var clock = new NoticeTestClock();
        var window = new FirstRunSetupWindow(vm, store, previewOnly: true) { NoticeTimeProvider = clock };
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            window.Show();
            var next = (Button)window.FindName("Next");
            var previous = (Button)window.FindName("Previous");
            foreach (var (usage, destination) in new[]
            {
                (SetupUsage.WiredOnly, SetupStep.Connection),
                (SetupUsage.WirelessOnly, SetupStep.WirelessBackend),
                (SetupUsage.MirrorAndControl, SetupStep.ControlIntroduction),
            })
            {
                window.UpdateLayout();
                var card = ComponentVisuals<Button>((StackPanel)window.FindName("Body")).Single(button =>
                    System.Windows.Automation.AutomationProperties.GetName(button) == LocalizationService.Get("SetupUsage" + usage));
                Click(card);
                InteractionAssert(window.State.Step == SetupStep.FreeSoftwareNotice && !next.IsEnabled &&
                    window.State.Usage == usage && store.Load().QuickSetup, "Quick setup must save the requested route and show the notice.");
                clock.Advance(TimeSpan.FromSeconds(3));
                KeyboardCall(window, "UpdateNoticeCountdown");
                Click(next);
                InteractionAssert(window.State.Step == destination && store.Load().Step == destination,
                    "Quick setup did not open the requested connection page.");
                Click(previous);
                Click(previous);
                InteractionAssert(window.State.Step == SetupStep.Welcome, "Quick setup could not return to the welcome page.");
            }
            Click(next);
            InteractionAssert(!window.State.QuickSetup && window.State.Step == SetupStep.Preferences,
                "Full setup must still offer language selection after going back.");
            Console.WriteLine("PASS quick setup: USB, AirPlay, control, notice, checkpoints, back and full setup.");
        }
        finally { SetKeyboardField(window, "_allowClose", true); window.Close(); }
    }
}
