using System.Windows;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private TransferWindow? _transferWindow;

    private void OnTransferClick(object sender, RoutedEventArgs args) => OpenSafariTransfer(null);

    private void OpenSafariTransfer(string[]? paths)
    {
        if (_shutdownStarted || _bossKeyHidden) return;
        if (_transferWindow is null)
        {
            _transferWindow = new TransferWindow();
            _transferWindow.Closed += (_, _) => _transferWindow = null;
            _transferWindow.Show();
        }
        if (paths is { Length: > 0 }) _transferWindow.StageFiles(paths);
        if (_transferWindow.WindowState == WindowState.Minimized)
            _transferWindow.WindowState = WindowState.Normal;
        _transferWindow.Activate();
    }
}
