using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunDonationIntegrityTests(string output)
    {
        Directory.CreateDirectory(output);
        var rejected = new List<string>();
        var binaryTamperChecks = new List<Action>();
        var methods = new[]
        {
            (Method: DonationPaymentMethod.WeChat, Resource: "wechat.png", Width: 640, Height: 720),
            (Method: DonationPaymentMethod.Alipay, Resource: "alipay.png", Width: 640, Height: 720),
            (Method: DonationPaymentMethod.PayPal, Resource: "paypal.png", Width: 500, Height: 603),
        };
        foreach (var (method, resource, width, height) in methods)
        {
            using var embedded = typeof(App).Assembly.GetManifestResourceStream("IPhoneMirror.App.Donation." + resource)!;
            using var copy = new MemoryStream();
            embedded.CopyTo(copy);
            var approved = copy.ToArray();
            using (var input = new MemoryStream(approved))
            {
                var loaded = DonationAssets.LoadVerified(method, input);
                InteractionAssert(loaded.IsFrozen && loaded.PixelWidth == width && loaded.PixelHeight == height,
                    "The verified donation bitmap must be loaded and immutable.");
            }
            Reject("empty", []);
            Reject("truncated", approved[..^1]);
            Reject("appended", [.. approved, 0]);
            var damaged = approved.ToArray();
            damaged[damaged.Length / 2] ^= 0x01;
            Reject("single-byte-tamper", damaged);
            Reject("different-valid-png", MakeAlternateDonationImage(approved));
            foreach (var other in methods.Where(entry => entry.Method != method))
            {
                using var otherEmbedded = typeof(App).Assembly.GetManifestResourceStream("IPhoneMirror.App.Donation." + other.Resource)!;
                using var otherCopy = new MemoryStream();
                otherEmbedded.CopyTo(otherCopy);
                Reject("swapped-payment-method/" + other.Method, otherCopy.ToArray());
            }
            binaryTamperChecks.Add(RejectPatchedResource);

            void Reject(string scenario, byte[] bytes)
            {
                var failed = false;
                try
                {
                    using var input = new MemoryStream(bytes);
                    DonationAssets.LoadVerified(method, input);
                }
                catch (Exception error) when (error is IOException or InvalidDataException) { failed = true; }
                InteractionAssert(failed, $"{method}: accepted {scenario} donation image.");
                rejected.Add(method + "/" + scenario);
            }

            void RejectPatchedResource()
            {
                var binary = File.ReadAllBytes(typeof(App).Assembly.Location);
                var resourceOffset = binary.AsSpan().IndexOf(approved);
                InteractionAssert(resourceOffset >= 0, "Embedded PNG was not found in the compiled assembly.");
                binary[resourceOffset + approved.Length / 2] ^= 0x01;
                var context = new AssemblyLoadContext("Donation-tamper-" + method, isCollectible: true);
                var failed = false;
                try
                {
                    using var patchedStream = new MemoryStream(binary);
                    var patched = context.LoadFromStream(patchedStream);
                    var service = patched.GetType(typeof(DonationAssets).FullName!, throwOnError: true)!;
                    var methodType = patched.GetType(typeof(DonationPaymentMethod).FullName!, throwOnError: true)!;
                    service.GetMethod("Load", BindingFlags.NonPublic | BindingFlags.Static)!
                        .Invoke(null, [Enum.Parse(methodType, method.ToString())]);
                }
                catch (TargetInvocationException error) when (error.InnerException is InvalidDataException)
                { failed = true; }
                finally { context.Unload(); }
                InteractionAssert(failed, $"{method}: the patched embedded resource was accepted.");
                rejected.Add(method + "/patched-assembly-resource");
            }
        }

        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        LocalizationService.SetLanguage(LocalizationService.SimplifiedChinese);
        var owner = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        var about = new AboutWindow(app, (MainViewModel)owner.DataContext) { Owner = owner };
        try
        {
            about.Show();
            ((Button)about.FindName("SupportAuthorButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(200));
            about.UpdateLayout();
            InteractionAssert(((TabControl)about.FindName("AboutTabs")).SelectedItem == about.FindName("DonationTab"),
                "The About support entry did not open the donation page.");
            var payments = (DonationPaymentPanel)about.FindName("DonationPayments");
            var scroll = (ScrollViewer)((TabItem)about.FindName("DonationTab")).Content;
            InteractionAssert(payments.Parent is StackPanel content && content.Children.IndexOf(payments) == 2,
                "Show the support introduction and anti-resale notice before the payment options.");
            var regularSize = new Size(about.ActualWidth, about.ActualHeight);
            var weChat = (Image)payments.FindName("WeChatQrCode");
            var alipay = (Image)payments.FindName("AlipayQrCode");
            InteractionAssert(((FrameworkElement)payments.FindName("IntegrityError")).Visibility == Visibility.Collapsed,
                "Approved embedded donation images triggered the failure state.");

            AssertDonationMethods(payments, DonationPaymentMethod.WeChat, DonationPaymentMethod.Alipay);
            AssertDonationButtons(payments, "ShowPayPalButton");
            AssertLocalDonationPairIsAligned();
            SaveWindowRender(about, Path.Combine(output, "chinese-default.png"));

            about.Width = 722;
            about.Height = about.MinHeight;
            ScrollToPayments();
            AssertDonationMethods(payments, DonationPaymentMethod.WeChat, DonationPaymentMethod.Alipay);
            AssertLocalDonationPairIsAligned();
            SaveWindowRender(about, Path.Combine(output, "chinese-compact.png"));

            ClickDonationButton(payments, "ShowPayPalButton");
            ScrollToPayments();
            AssertDonationMethods(payments, DonationPaymentMethod.PayPal);
            AssertDonationButtons(payments, "ShowLocalPairButton");
            SaveWindowRender(about, Path.Combine(output, "chinese-paypal.png"));
            ClickDonationButton(payments, "ShowLocalPairButton");
            ScrollToPayments();
            AssertDonationMethods(payments, DonationPaymentMethod.WeChat, DonationPaymentMethod.Alipay);

            about.Width = regularSize.Width;
            about.Height = regularSize.Height;
            LocalizationService.SetLanguage(LocalizationService.English);
            scroll.ScrollToTop();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            about.UpdateLayout();
            AssertDonationMethods(payments, DonationPaymentMethod.PayPal);
            AssertDonationButtons(payments, "ShowLocalPairButton");
            SaveWindowRender(about, Path.Combine(output, "english-default.png"));
            var starButton = (Button)about.FindName("DonationStarButton");
            var viewportWidth = scroll.ViewportWidth;
            var starX = starButton.TranslatePoint(new Point(0, 0), about).X;
            ClickDonationButton(payments, "ShowLocalPairButton");
            AssertDonationMethods(payments, DonationPaymentMethod.WeChat, DonationPaymentMethod.Alipay);
            AssertLocalDonationPairIsAligned();
            AssertDonationButtons(payments, "ShowPayPalButton");
            AssertHorizontalLayout();
            SaveWindowRender(about, Path.Combine(output, "english-wechat-alipay.png"));
            ClickDonationButton(payments, "ShowPayPalButton");
            AssertDonationMethods(payments, DonationPaymentMethod.PayPal);
            AssertDonationButtons(payments, "ShowLocalPairButton");
            AssertHorizontalLayout();

            void AssertHorizontalLayout()
            {
                var currentStarX = starButton.TranslatePoint(new Point(0, 0), about).X;
                InteractionAssert(Math.Abs(scroll.ViewportWidth - viewportWidth) <= 0.5 &&
                    Math.Abs(currentStarX - starX) <= 0.5,
                    $"Switching payment methods shifted the About layout: viewport {viewportWidth} -> {scroll.ViewportWidth}, " +
                    $"GitHub button X {starX} -> {currentStarX}.");
            }

            void ScrollToPayments()
            {
                about.UpdateLayout();
                payments.BringIntoView();
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                about.UpdateLayout();
            }

            void AssertLocalDonationPairIsAligned()
            {
                var first = weChat.TransformToAncestor(about).TransformBounds(new Rect(weChat.RenderSize));
                var second = alipay.TransformToAncestor(about).TransformBounds(new Rect(alipay.RenderSize));
                InteractionAssert(Math.Abs(first.Top - second.Top) <= 1 && first.Right < second.Left,
                    "The Chinese payment codes must remain side by side.");
            }
        }
        finally
        {
            about.Close();
            CloseWorkspaceTestWindow(owner);
            app.Shutdown();
        }
        // WPF caches assemblies by pack URI. Load alternate assemblies only
        // after closing the UI so they cannot alter its resource resolution.
        foreach (var check in binaryTamperChecks) check();
        Console.WriteLine($"PASS donation integrity: {rejected.Count} altered images rejected; frozen embedded images; language defaults; switchable payment layouts.");
        File.WriteAllText(Path.Combine(output, "integrity-results.json"), JsonSerializer.Serialize(new
        {
            rejected, verifiedImageSize = new[] { 640, 720 }, renderedImageSize = new[] { 160, 180 },
            payPalVerifiedImageSize = new[] { 500, 603 }, payPalRenderedImageSize = new[] { 144, 144 },
            embeddedImagesOnly = true, immutableBitmaps = true, responsiveLayout = true,
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static void AssertDonationMethods(DonationPaymentPanel panel, params DonationPaymentMethod[] expected)
    {
        panel.UpdateLayout();
        var codes = ComponentVisuals<Image>(panel).Where(image => image.IsVisible).ToArray();
        var actual = codes.Select(AutomationProperties.GetAutomationId).ToArray();
        InteractionAssert(actual.SequenceEqual(expected.Select(method => method + "DonationQrCode")),
            $"Expected visible donation codes {string.Join(", ", expected)}, found {string.Join(", ", actual)}.");
        foreach (var code in codes)
        {
            var payPal = AutomationProperties.GetAutomationId(code) == "PayPalDonationQrCode";
            var expectedSize = payPal ? new Size(144, 144) : new Size(160, 180);
            InteractionAssert(code.Source is { IsFrozen: true } && code.RenderSize == expectedSize,
                "Visible donation codes must be verified and maintain their intended size.");
        }

        var payPalCard = (PayPalDonationCard)panel.FindName("PayPalCard");
        var payPalButton = (Button)payPalCard.FindName("OpenPaymentButton");
        InteractionAssert(payPalButton.IsVisible == expected.Contains(DonationPaymentMethod.PayPal),
            "Open PayPal must be shown with the PayPal code.");
        if (payPalCard.IsVisible)
        {
            var code = (Image)payPalCard.FindName("PaymentQrCode");
            var codeLeft = code.TranslatePoint(new Point(0, 0), payPalCard).X;
            InteractionAssert(Math.Abs(payPalCard.ActualWidth - panel.ActualWidth) <= 1 &&
                codeLeft is >= 0 and <= 40 &&
                payPalButton.TranslatePoint(new Point(0, 0), payPalCard).X >= codeLeft + code.ActualWidth,
                "The PayPal code must sit at the left of its card, with the checkout action to its right.");
        }
        AssertDonationControlInViewport(panel);
    }

    private static void AssertDonationButtons(DonationPaymentPanel panel, params string[] expected)
    {
        var buttons = (WrapPanel)panel.FindName("MethodButtons");
        var actual = buttons.Children.OfType<Button>().Where(button => button.IsVisible && button.IsEnabled)
            .Select(button => button.Name).ToArray();
        InteractionAssert(actual.SequenceEqual(expected),
            $"Expected payment switches {string.Join(", ", expected)}, found {string.Join(", ", actual)}.");
    }

    private static void ClickDonationButton(DonationPaymentPanel panel, string name)
    {
        var button = (Button)panel.FindName(name);
        InteractionAssert(button.IsVisible && button.IsEnabled, $"Payment switch {name} is unavailable.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void AssertDonationControlInViewport(DonationPaymentPanel panel)
    {
        DependencyObject? ancestor = VisualTreeHelper.GetParent(panel);
        while (ancestor is not null && ancestor is not ScrollContentPresenter)
            ancestor = VisualTreeHelper.GetParent(ancestor);
        InteractionAssert(ancestor is ScrollContentPresenter, "Donation options must have a scroll viewport.");
        var viewport = (ScrollContentPresenter)ancestor!;
        var bounds = panel.TransformToAncestor(viewport).TransformBounds(new Rect(panel.RenderSize));
        InteractionAssert(bounds.Top >= -1 && bounds.Bottom <= viewport.ActualHeight + 1,
            $"The donation codes and switches must fit in the viewport. Panel bounds {bounds}, viewport height {viewport.ActualHeight}.");
    }

    private static byte[] MakeAlternateDonationImage(byte[] approved)
    {
        using var encoded = new MemoryStream(approved);
        var original = BitmapFrame.Create(encoded, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var bitmap = new WriteableBitmap(new FormatConvertedBitmap(original, PixelFormats.Bgra32, null, 0));
        bitmap.WritePixels(new Int32Rect(0, 0, 1, 1), new byte[] { 0, 0, 255, 255 }, 4, 0);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }
}
