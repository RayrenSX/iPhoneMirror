using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Windows;

public partial class ProjectionProtocolInfoWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    internal ProjectionProtocolInfoWindow(MainViewModel vm)
    {
        InitializeComponent();
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;

        int wired = vm.UsbProjectionSettingsVisibility == Visibility.Visible
            ? vm.SelectedUsbProjectionMode?.Mode switch
            {
                UsbProjectionMode.AirPlay => 1,
                UsbProjectionMode.Demo => 2,
                _ => -1
            } : -1;
        int wireless = vm.SelectedWirelessReceiverBackend.Backend == WirelessReceiverBackend.Original ? 3 : 4;

        AddRow("ProtocolConnection", "ProtocolUsb", "ProtocolNetwork");
        AddRow("ProjectionProtocolTitle", "UsbModeAirPlayLabel", "UsbModeDemoLabel", "WirelessBackendOriginal", "WirelessBackendUxPlay");
        AddRow("ProtocolWhen", "ProtocolAirPlayHelp", "ProtocolDemoHelp", "ProtocolOriginalHelp", "ProtocolUxPlayHelp");
        AddRow("ProtocolStatus", "ProtocolLive", "ProtocolFixed", "ProtocolLive", "ProtocolLive");
        AddRow("ProtocolVideo", "ProtocolExternal", "ControlInputNo", "ProtocolCast", "ControlInputNo");
        AddRow("ProtocolNote", "ProtocolCrop", "ProtocolDemoNote", "ProtocolPort", "ProtocolDownload");
        AddRow("ProtocolSwitch", "ProtocolStop", "ProtocolApply");

        // Connection and switching instructions apply to both modes of each transport.
        void AddRow(params string[] keys)
        {
            int row = Comparison.RowDefinitions.Count;
            Comparison.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int column = 0;
            foreach (var key in keys)
            {
                int span = keys.Length == 3 && column > 0 ? 2 : 1;
                bool header = row == 1;
                bool selected = span == 1 && (column == wired || column == wireless);
                bool strong = row <= 1 || column == 0;
                var text = new TextBlock
                {
                    FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = column == 0 ? TextAlignment.Left : TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                text.SetResourceReference(TextBlock.TextProperty, key);
                text.SetResourceReference(TextBlock.FontSizeProperty, "CaptionFontSize");
                text.SetResourceReference(TextBlock.ForegroundProperty,
                    header && selected ? "OnAccentBrush" : key == "ProtocolFixed" ? "WarningBrush" :
                    strong || selected ? "TextBrush" : "MutedTextBrush");
                var cell = new Border
                {
                    Child = text, Padding = new Thickness(8, 8, 8, 8), MinHeight = 38,
                    CornerRadius = header ? new CornerRadius(7) : default,
                    BorderThickness = new Thickness(column == 3 && !header ? 1 : 0, row > 1 ? 1 : 0, 0, 0)
                };
                cell.SetResourceReference(Border.BorderBrushProperty, "BorderSoftBrush");
                if (selected)
                    cell.SetResourceReference(Border.BackgroundProperty, header ? "AccentBrush" : "WorkspaceItemSelectedBrush");
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                Grid.SetColumnSpan(cell, span);
                Comparison.Children.Add(cell);
                column += span;
            }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
