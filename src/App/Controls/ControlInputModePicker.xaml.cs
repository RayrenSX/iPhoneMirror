using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Controls;

public partial class ControlInputModePicker : UserControl
{
    public ControlInputModePicker() => InitializeComponent();

    private void OnModeInfo(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        e.Handled = true;
        new ControlInputModeInfoWindow(vm.SelectedControlInputMode) { Owner = Window.GetWindow(this) }.ShowDialog();
    }
}

// Measure the translated labels at the current font size. Prefer equal cells,
// then borrow space from shorter labels before falling back to two rows.
public sealed class ControlInputModePanel : Panel
{
    private int _columns;
    private double _naturalWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = InternalChildren.Count;
        if (count == 0) return default;
        double total = 0, widest = 0, height = 0;
        foreach (UIElement item in InternalChildren)
        {
            item.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            total += item.DesiredSize.Width;
            widest = Math.Max(widest, item.DesiredSize.Width);
            height = Math.Max(height, item.DesiredSize.Height);
        }
        double width = Math.Min(availableSize.Width, widest * count);
        _columns = total <= width ? count : 2;
        _naturalWidth = _columns == count && widest * count > width ? total : 0;
        if (_columns < count)
        {
            foreach (UIElement item in InternalChildren)
            {
                item.Measure(new Size(width / _columns, double.PositiveInfinity));
                height = Math.Max(height, item.DesiredSize.Height);
            }
        }
        return new Size(width, height * Math.Ceiling((double)count / _columns));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_columns == 0) return finalSize;
        var height = finalSize.Height / Math.Ceiling((double)InternalChildren.Count / _columns);
        var extra = (finalSize.Width - _naturalWidth) / _columns;
        double x = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var item = InternalChildren[i];
            if (i % _columns == 0) x = 0;
            var width = Math.Max(0, extra + (_naturalWidth > 0 ? item.DesiredSize.Width : 0));
            item.Arrange(new Rect(x, i / _columns * height, width, height));
            x += width;
        }
        return finalSize;
    }
}
