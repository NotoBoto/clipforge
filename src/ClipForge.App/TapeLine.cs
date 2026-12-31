using System.Windows;
using System.Windows.Media;
using ClipForge.Engine.Screens;

namespace ClipForge.App;

/// <summary>OVR-5: a strip as long as the stream with the places the clips are from, without numbers.</summary>
internal sealed class TapeLine : FrameworkElement
{
    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(nameof(Row), typeof(OverviewRow), typeof(TapeLine),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    // Changes with the theme and so draws the strip again; the other brushes are taken while drawing.
    private static readonly DependencyProperty AccentProperty = DependencyProperty.Register("Accent", typeof(Brush), typeof(TapeLine),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public TapeLine()
    {
        Height = 20;
        SetResourceReference(AccentProperty, "Accent");
    }

    public OverviewRow? Row
    {
        get => (OverviewRow?)GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    protected override void OnRender(DrawingContext canvas)
    {
        if (Row is not { Length: not "" } row)
            return;
        var width = Math.Max(12, ActualWidth * Math.Max(0.06, row.Share));
        canvas.DrawRoundedRectangle((Brush)FindResource("Tape"), new Pen((Brush)FindResource("Edge"), 1), new(0.5, 3.5, width - 1, 13), 2, 2);
        if (row.Done > 0)
            canvas.DrawRectangle((Brush)FindResource("TapeDone"), null, new(1, 4, (width - 2) * row.Done, 12));
        foreach (var mark in row.Marks)
        {
            var wide = Math.Max(4, width * mark.Length);
            canvas.DrawRectangle((Brush)GetValue(AccentProperty), null, new(Math.Max(0, Math.Min(width * mark.At, width - wide)), 0, wide, 20));
        }
    }
}
