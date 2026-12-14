using System.Windows.Media.Imaging;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

public partial class FirstRunSetupWindow
{
    internal Func<DonationPaymentMethod, BitmapSource> LoadSetupDonationImage { get; set; } = DonationAssets.Load;

    private void SupportAuthor()
    {
        var payments = new DonationPaymentPanel();
        payments.LoadCodes(LoadSetupDonationImage, "setup");
        Body.Children.Add(payments);
    }
}
