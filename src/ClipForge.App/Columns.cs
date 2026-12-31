using System.Windows;
using System.Windows.Controls;

namespace ClipForge.App;

/// <summary>UI-3: the main part of a screen and the right column, which goes down in a narrow window. Two children.</summary>
internal sealed class Columns : Grid
{
    /// <summary>The window sets it, everything inside inherits it.</summary>
    public static readonly DependencyProperty IsNarrowProperty = DependencyProperty.RegisterAttached("IsNarrow", typeof(bool), typeof(Columns),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits, (changed, _) => (changed as Columns)?.Arrange()));

    public Columns()
    {
        ColumnDefinitions.Add(new());
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        Loaded += (_, _) => Arrange();
    }

    public static bool GetIsNarrow(DependencyObject of) => (bool)of.GetValue(IsNarrowProperty);

    public static void SetIsNarrow(DependencyObject of, bool value) => of.SetValue(IsNarrowProperty, value);

    private void Arrange()
    {
        if (Children.Count < 2)
            return;
        var narrow = GetIsNarrow(this);
        var side = (FrameworkElement)Children[1];
        SetColumn(side, narrow ? 0 : 1);
        SetRow(side, narrow ? 1 : 0);
        side.Margin = narrow ? new(0, 24, 0, 0) : new(28, 0, 0, 0);
        if (narrow)
            side.Width = double.NaN;
        else
            side.SetResourceReference(WidthProperty, "SideWidth");
    }
}
