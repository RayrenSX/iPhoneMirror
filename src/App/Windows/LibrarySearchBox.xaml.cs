using System.Windows;
using System.Windows.Controls;

namespace IPhoneMirror.App.Windows;

internal partial class LibrarySearchBox : UserControl
{
    public static readonly DependencyProperty PromptProperty =
        DependencyProperty.Register(nameof(Prompt), typeof(string), typeof(LibrarySearchBox));
    public string Prompt { get => (string)GetValue(PromptProperty); set => SetValue(PromptProperty, value); }

    public LibrarySearchBox()
    {
        InitializeComponent();
        Input.TextChanged += (_, _) =>
        {
            Placeholder.Visibility = Input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ClearButton.Visibility = Input.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        };
    }

    private void Clear(object sender, RoutedEventArgs e)
    {
        Input.Clear();
        Input.Focus();
    }
}
