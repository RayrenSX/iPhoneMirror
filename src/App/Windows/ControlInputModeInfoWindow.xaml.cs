using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Windows;

public partial class ControlInputModeInfoWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    internal ControlInputModeInfoWindow(ControlInputModeOption option)
    {
        InitializeComponent();
        DataContext = option;
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
        int focus = option.Mode switch
        {
            ControlInputMode.Direct => 2,
            ControlInputMode.Indigo => 3,
            ControlInputMode.MediaStream => 4,
            _ => 1
        };

        AddRow("CompareFeature", "Auto", "Direct", "Indigo", "Stream");
        AddRow("CompareCamera", "CameraAvailable", "CameraAvailable", "CameraAvailable", "CameraRisk");
        AddRow("CompareLock", "SystemLock", "SystemLock", "SystemLock", "MayStayOn");
        AddRow("CompareTouch", "PreferMulti", "Multi", "Single", "Multi");
        AddRow("ComparePhysical", "Yes", "Yes", "Yes", "Yes");
        AddRow("CompareKeyboard", "IfDirect", "Yes", "No", "Yes");
        AddRow("CompareSync", "Yes", "Yes", "Yes", "Yes");
        AddRow("CompareClipboard", "IfDirect", "Yes", "No", "Yes");
        AddRow("CompareChannel", "PreferHid", "Hid", "IndigoChannel", "StreamChannel");
        AddRow("CompareFailure", "TrySingle", "Retry", "Retry", "TryDirect");

        void AddRow(params string[] cells)
        {
            int row = Comparison.RowDefinitions.Count;
            Comparison.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int col = 0; col < cells.Length; col++)
            {
                bool header = row == 0;
                var text = new TextBlock
                {
                    FontWeight = header || col == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                    TextWrapping = TextWrapping.Wrap, TextAlignment = col == 0 ? TextAlignment.Left : TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                text.SetResourceReference(TextBlock.TextProperty, "ControlInput" + cells[col]);
                text.SetResourceReference(TextBlock.FontSizeProperty, "CaptionFontSize");
                text.SetResourceReference(TextBlock.ForegroundProperty,
                    header && col == focus ? "OnAccentBrush" : cells[col] == "CameraRisk" ? "WarningBrush" :
                    header || col == 0 || col == focus ? "TextBrush" : "MutedTextBrush");
                var cell = new Border
                {
                    Child = text, Padding = new Thickness(9, 7, 9, 7), MinHeight = 35,
                    CornerRadius = header ? new CornerRadius(7) : default,
                    BorderThickness = new Thickness(0, row > 1 ? 1 : 0, 0, 0)
                };
                cell.SetResourceReference(Border.BorderBrushProperty, "BorderSoftBrush");
                if (col == focus)
                    cell.SetResourceReference(Border.BackgroundProperty, header ? "AccentBrush" : "WorkspaceItemSelectedBrush");
                Grid.SetColumn(cell, col);
                Grid.SetRow(cell, row);
                Comparison.Children.Add(cell);
            }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
