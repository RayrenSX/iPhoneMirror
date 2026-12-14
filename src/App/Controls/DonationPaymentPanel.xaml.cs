using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Controls;

public partial class DonationPaymentPanel : UserControl
{
    private string? _language;

    public DonationPaymentPanel()
    {
        InitializeComponent();
        RecipientName.Text = DonationAssets.RecipientDisplayName;
    }

    internal void LoadCodes(Func<DonationPaymentMethod, BitmapSource> load, string logArea)
    {
        try
        {
            var weChat = load(DonationPaymentMethod.WeChat);
            var alipay = load(DonationPaymentMethod.Alipay);
            var payPal = load(DonationPaymentMethod.PayPal);
            WeChatQrCode.Source = weChat;
            AlipayQrCode.Source = alipay;
            PayPalCard.QrCode = payPal;
            PaymentOptions.Visibility = Visibility.Visible;
            IntegrityError.Visibility = Visibility.Collapsed;
            RefreshLanguage();
        }
        catch (Exception error)
        {
            WeChatQrCode.Source = null;
            AlipayQrCode.Source = null;
            PayPalCard.QrCode = null;
            PaymentOptions.Visibility = Visibility.Collapsed;
            IntegrityError.Visibility = Visibility.Visible;
            DiagnosticLogger.Exception(logArea, "donation_integrity_failed", error);
        }
    }

    internal void RefreshLanguage()
    {
        var culture = LocalizationService.EffectiveCulture;
        if (_language == culture.Name) return;
        _language = culture.Name;
        ShowPayPal(culture.TwoLetterISOLanguageName != "zh");
    }

    private void OnShowPayPal(object sender, RoutedEventArgs e) => ShowPayPal(true, sender);
    private void OnShowLocalPair(object sender, RoutedEventArgs e) => ShowPayPal(false, sender);

    private void ShowPayPal(bool showPayPal, object? sender = null)
    {
        var moveFocus = sender is Button { IsKeyboardFocused: true };
        LocalPaymentOptions.Visibility = ShowPayPalButton.Visibility = showPayPal ? Visibility.Collapsed : Visibility.Visible;
        PayPalCard.Visibility = ShowLocalPairButton.Visibility = showPayPal ? Visibility.Visible : Visibility.Collapsed;

        if (moveFocus)
        {
            if (showPayPal) PayPalCard.FocusPaymentButton();
            else ShowPayPalButton.Focus();
        }
    }
}
