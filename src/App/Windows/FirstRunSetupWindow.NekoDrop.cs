using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.Windows;

public partial class FirstRunSetupWindow
{
    private CheckBox? _useNekoDrop;

    private void NekoDropSetup()
    {
        var instructions = new StackPanel();
        instructions.Children.Add(Text("SetupNekoDropInstall"));

        var buttons = new WrapPanel();
        var download = Action("SetupNekoDropDownload", OpenNekoDropReleaseAsync, buttons);
        download.Margin = new(0, 0, 8, 8);
        var enable = Action("SetupNekoDropEnable", DetectNekoDropAsync, buttons);
        enable.Margin = new(0, 0, 0, 8);
        instructions.Children.Add(buttons);

        var selected = (Application.Current as App)?.UpdateSettings.UseNekoDropForFileDrops == true;
        _useNekoDrop = new CheckBox
        {
            Content = Text("SetupNekoDropDefault"), IsChecked = selected, IsEnabled = selected,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new(0, 6, 0, 0),
        };
        _useNekoDrop.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, "SetupNekoDropDefault");
        instructions.Children.Add(_useNekoDrop);

        var usage = Text("SetupNekoDropUsage", 13);
        usage.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
        instructions.Children.Add(usage);

        var card = new Border { Child = instructions, Padding = new(18), CornerRadius = new(14), BorderThickness = new(1) };
        card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderSoftBrush");
        Body.Children.Add(card);
    }

    private Task OpenNekoDropReleaseAsync()
    {
        using var browser = Process.Start(new ProcessStartInfo(NekoDropClient.ReleasePage) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private Task DetectNekoDropAsync()
    {
        if (Application.Current is not App app || _useNekoDrop is null) return Task.CompletedTask;
        Details.Text = "";
        var found = NekoDropClient.FindExecutable(app.UpdateSettings.NekoDropExecutablePath) is not null;
        _useNekoDrop.IsEnabled = found || app.UpdateSettings.UseNekoDropForFileDrops;
        if (!found) _useNekoDrop.IsChecked = app.UpdateSettings.UseNekoDropForFileDrops;
        Status.Text = L(found ? "SetupNekoDropDetected" : "SetupNekoDropMissing");
        UpdateNavigation();
        return Task.CompletedTask;
    }

    private bool SaveNekoDropPreference()
    {
        if (_useNekoDrop is null || Application.Current is not App app) return true;
        var selected = _useNekoDrop.IsChecked == true;
        if (selected == app.UpdateSettings.UseNekoDropForFileDrops) return true;
        if (selected && NekoDropClient.FindExecutable(app.UpdateSettings.NekoDropExecutablePath) is null)
            Status.Text = L("SetupNekoDropMissing");
        else if (!app.TrySetUpdatePreference(s => s.FileTransfer, (s, value) => s.FileTransfer = value,
            selected ? FileTransferMethod.NekoDrop : FileTransferMethod.SharedDocuments))
            Status.Text = L("SetupSaveFailed");
        else return true;
        return false;
    }
}
