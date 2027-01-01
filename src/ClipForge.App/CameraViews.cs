using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Screens;

namespace ClipForge.App;

/// <summary>A picture of the engine for WPF, made once.</summary>
internal static class Images
{
    private static readonly ConditionalWeakTable<Picture, BitmapSource> Made = [];

    public static BitmapSource Of(Picture picture) => Made.GetValue(picture, p =>
    {
        var image = BitmapSource.Create(Picture.Width, Picture.Height, 96, 96, PixelFormats.Bgr24, null, p.Bytes, Picture.Stride);
        image.Freeze();
        return image;
    });
}

/// <summary>CAM-7: a frame of the recording and the frame drawn on it. What a movement means is decided by <see cref="CameraPage"/>.</summary>
internal sealed class FrameView : FrameworkElement
{
    private const double Reach = 12, Handle = 10;
    private static readonly Brush Yellow = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xD2, 0x3E)));
    private static readonly Brush Blue = Frozen(new SolidColorBrush(Color.FromRgb(0x7D, 0xE3, 0xFF)));
    private static readonly Pen BannerLine = Frozen(new Pen(Blue, 3)), OffLine = Frozen(new Pen(Blue, 3) { DashStyle = DashStyles.Dash });
    private static readonly Pen Outline = Frozen(new Pen(Brushes.Black, 5)), Line = Frozen(new Pen(Yellow, 3)), Thin = Frozen(new Pen(Brushes.Black, 1)),
        ChosenOutline = Frozen(new Pen(Brushes.Black, 9)), Chosen = Frozen(new Pen(Brushes.White, 6));

    private CameraPage? page;
    private ImageSource? image;

    public FrameView()
    {
        Focusable = true;
        // The focus scrolls to its element, and the picture would slip from under a hand that is drawing.
        RequestBringIntoView += (_, e) => e.Handled = Mouse.LeftButton == MouseButtonState.Pressed;
    }

    /// <summary>The frame has changed; true: and the hand has let it go.</summary>
    public Action<bool> Changed { get; set; } = _ => { };
    public Action<string> Say { get; set; } = _ => { };

    private double Scale => ActualWidth / Picture.Width;

    public void Show(CameraPage now)
    {
        page = now;
        if (now.Picture is { } picture)
            image = Images.Of(picture);
        Opacity = now.IsWaiting ? 0.5 : 1; // the former picture until the new one comes
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    /// <summary>As wide as there is room, but not higher than the limit.</summary>
    protected override Size MeasureOverride(Size room)
    {
        var width = Math.Min(room.Width, MaxHeight * Picture.Width / Picture.Height);
        return new(width, width * Picture.Height / Picture.Width);
    }

    protected override void OnRender(DrawingContext canvas)
    {
        canvas.DrawRectangle(Brushes.Black, null, new(RenderSize));
        if (image is not null)
            canvas.DrawImage(image, new(RenderSize));
        List<Rect> tags = [];
        foreach (var box in page?.Boxes.OrderBy(b => b.IsNow) ?? Enumerable.Empty<CameraBox>())
            Draw(canvas, box, tags);
    }

    private void Draw(DrawingContext canvas, CameraBox box, List<Rect> tags)
    {
        var place = box.Place;
        var at = new Rect(place.X * Scale, place.Y * Scale, place.Width * Scale, place.Height * Scale);
        canvas.DrawRectangle(null, Outline, at);
        canvas.DrawRectangle(null, !box.IsBanner ? Line : box.IsOn ? BannerLine : OffLine, at);
        (Point, Point)? side = (box.IsNow ? page!.Side : Sides.None) switch
        {
            Sides.Left => (at.TopLeft, at.BottomLeft),
            Sides.Right => (at.TopRight, at.BottomRight),
            Sides.Top => (at.TopLeft, at.TopRight),
            Sides.Bottom => (at.BottomLeft, at.BottomRight),
            _ => null,
        };
        if (side is var (from, to))
        {
            canvas.DrawLine(ChosenOutline, from, to);
            canvas.DrawLine(Chosen, from, to);
        }

        foreach (var x in new[] { 0, 0.5, 1 })
            foreach (var y in new[] { 0, 0.5, 1 })
                if (box.IsNow && (x != 0.5 || y != 0.5))
                    canvas.DrawRectangle(Brushes.White, Thin, new(at.X + x * at.Width - Handle / 2, at.Y + y * at.Height - Handle / 2, Handle, Handle));

        var text = new FormattedText(box.Tag, CultureInfo.CurrentUICulture, FlowDirection, new("Segoe UI Semibold"), (double)FindResource("F12"), Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var tag = TagOf(at, new(text.Width + 12, text.Height + 4), RenderSize, tags);
        tags.Add(tag);
        canvas.DrawRectangle(box.IsBanner ? Blue : Yellow, Thin, tag);
        canvas.DrawText(text, new(tag.X + 6, tag.Y + 2));
    }

    /// <summary>Not over the face: above the frame, under it or, if there is no room, inside. And not over the tag of another frame, if it can be helped.</summary>
    internal static Rect TagOf(Rect at, Size tag, Size room, IReadOnlyCollection<Rect> taken)
    {
        List<Rect> places = [];
        if (at.Top - tag.Height - 8 >= 0)
            places.Add(At(0, at.Top - tag.Height - 8));
        if (at.Bottom + tag.Height + 8 <= room.Height)
            places.Add(At(0, at.Bottom + 8));
        places.Add(At(10, Math.Clamp(at.Top + 8, 0, Math.Max(0, room.Height - tag.Height))));
        places.AddRange(taken.SelectMany(t => new[] { At(t.Right + 4 - at.X, places[0].Y), At(t.Left - tag.Width - 4 - at.X, places[0].Y) }).ToList()); // beside the other tag
        return places.Find(p => !taken.Any(p.IntersectsWith)) is { Width: > 0 } free ? free : places[0];

        Rect At(double right, double top) => new(new(Math.Clamp(at.X + right, 0, Math.Max(0, room.Width - tag.Width)), top), tag);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (page is null)
            return;
        e.Handled = true;
        Focus();
        if (Down(e.GetPosition(this)))
            CaptureMouse();
    }

    /// <returns>False: nothing is taken.</returns>
    internal bool Down(Point at)
    {
        var words = page!.Down(at.X / Scale, at.Y / Scale, Reach / Scale);
        if (words is not null)
            Say(words);
        Changed(false);
        return words is null;
    }

    internal void Move(Point at)
    {
        page!.Move(at.X / Scale, at.Y / Scale);
        Changed(false);
    }

    internal void Up()
    {
        page?.Up();
        Changed(true);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (page is null)
            return;
        var at = e.GetPosition(this);
        if (IsMouseCaptured)
            Move(at);
        else
            Cursor = page.Under(at.X / Scale, at.Y / Scale, Reach / Scale) switch
            {
                Sides.None => page.CanDraw ? Cursors.Cross : Cursors.Arrow,
                Sides.All => Cursors.SizeAll,
                Sides.Left or Sides.Right => Cursors.SizeWE,
                Sides.Top or Sides.Bottom => Cursors.SizeNS,
                Sides.Left | Sides.Top or Sides.Right | Sides.Bottom => Cursors.SizeNWSE,
                _ => Cursors.SizeNESW,
            };
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
    }

    /// <summary>Also when another window takes the mouse away.</summary>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        Up();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (page is null)
            return;
        var (dx, dy) = e.Key switch
        {
            Key.Left => (-1, 0),
            Key.Right => (1, 0),
            Key.Up => (0, -1),
            Key.Down => (0, 1),
            _ => (0, 0),
        };
        if (e.Key == Key.Delete && page.HasFrame)
            page.Remove();
        else if ((dx, dy) == (0, 0) || !page.Arrow(dx, dy, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))
            return;
        e.Handled = true;
        Changed(true);
    }

    private static T Frozen<T>(T what) where T : Freezable
    {
        what.Freeze();
        return what;
    }
}

/// <summary>What a clip of this scene looks like, LAY-3.</summary>
internal sealed class ClipView : FrameworkElement
{
    private const double ClipWidth = 1080, ClipHeight = 1920;
    private IReadOnlyList<(Engine.Channels.Rect From, Engine.Channels.Rect To)> parts = [];
    private Picture? picture;

    /// <param name="parts">What of the picture goes where; empty: not known yet.</param>
    public void Show(IReadOnlyList<(Engine.Channels.Rect From, Engine.Channels.Rect To)> parts, Picture picture)
    {
        (this.parts, this.picture) = (parts, picture);
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size room) => new(Width, Width * ClipHeight / ClipWidth);

    protected override void OnRender(DrawingContext canvas)
    {
        if (picture is null || parts.Count == 0)
            return;
        var image = Images.Of(picture);
        // Made tiny and stretched again it is blurred.
        canvas.DrawRectangle(new ImageBrush(new TransformedBitmap(image, new ScaleTransform(0.03, 0.03))) { Stretch = Stretch.UniformToFill }, null, new(RenderSize));
        var scale = ActualWidth / ClipWidth;
        foreach (var (from, to) in parts)
            canvas.DrawRectangle(new ImageBrush(image) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new(from.X, from.Y, from.Width, from.Height), Stretch = Stretch.Fill }, null,
                new(to.X * scale, to.Y * scale, to.Width * scale, to.Height * scale));
    }
}
