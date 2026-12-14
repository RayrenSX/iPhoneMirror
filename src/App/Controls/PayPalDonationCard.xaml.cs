using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Controls;

public partial class PayPalDonationCard : UserControl
{
    public PayPalDonationCard() => InitializeComponent();

    internal BitmapSource? QrCode
    {
        set
        {
            if (value is null)
            {
                PaymentQrCode.Source = null;
                return;
            }

            // The verified PayPal image also has an English caption. Display only
            // the code and use the white card padding for its quiet zone.
            var code = new CroppedBitmap(value, new Int32Rect(40, 143, 420, 420));
            code.Freeze();
            PaymentQrCode.Source = code;
        }
    }

    internal void FocusPaymentButton() => OpenPaymentButton.Focus();

    private void OnOpenPayPal(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(DonationAssets.PayPalPaymentUrl) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("shell", "open_paypal_donation_failed", error);
            AppPromptWindow.Inform(LocalizationService.Get("OpenLinkFailedTitle"),
                LocalizationService.Get("GeneralOperationFailed"));
        }
    }
}
