using ClipForge.Engine.Channels;

namespace ClipForge.Engine.Cameras;

/// <summary>The sides of a frame; two of them are a corner, all four — the frame as a whole.</summary>
[Flags]
public enum Sides { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8, All = 15 }

/// <summary>CAM-7: a frame drawn by hand, in points of 1920×1080.</summary>
public static class Places
{
    public static readonly (int Width, int Height) LeastCamera = (80, 80), LeastBanner = (60, 40);
    internal static readonly Sides[] Each = [Sides.Left, Sides.Top, Sides.Right, Sides.Bottom];

    /// <summary>The frame after its sides were pulled: never outside the picture and never smaller than the least, unless it was.</summary>
    public static Rect Pull(Rect place, Sides sides, int dx, int dy, (int Width, int Height) least)
    {
        if (sides == Sides.All)
            return place with { X = Math.Clamp(place.X + dx, 0, Picture.Width - place.Width), Y = Math.Clamp(place.Y + dy, 0, Picture.Height - place.Height) };
        var (width, height) = (Math.Min(least.Width, place.Width), Math.Min(least.Height, place.Height));
        var (left, top, right, bottom) = (place.X, place.Y, place.X + place.Width, place.Y + place.Height);
        if (sides.HasFlag(Sides.Left))
            left = Math.Clamp(left + dx, 0, right - width);
        if (sides.HasFlag(Sides.Right))
            right = Math.Clamp(right + dx, left + width, Picture.Width);
        if (sides.HasFlag(Sides.Top))
            top = Math.Clamp(top + dy, 0, bottom - height);
        if (sides.HasFlag(Sides.Bottom))
            bottom = Math.Clamp(bottom + dy, top + height, Picture.Height);
        return new(left, top, right - left, bottom - top);
    }

    /// <summary>A new frame between two points, made as large as the least one.</summary>
    public static Rect Between(int x1, int y1, int x2, int y2, (int Width, int Height) least)
    {
        var (width, height) = (Math.Max(Math.Abs(x1 - x2), least.Width), Math.Max(Math.Abs(y1 - y2), least.Height));
        return new(Math.Min(Math.Min(x1, x2), Picture.Width - width), Math.Min(Math.Min(y1, y2), Picture.Height - height), width, height);
    }

    /// <summary>What of the frame is under the mouse. The place to take a side by is wider than its line, more outside than inside.</summary>
    /// <param name="reach">How far outside, in points of the picture.</param>
    public static Sides At(Rect place, double x, double y, double reach)
    {
        var (left, top) = (x - place.X, y - place.Y);
        var (right, bottom) = (place.Width - left, place.Height - top);
        if (Math.Min(Math.Min(left, right), Math.Min(top, bottom)) < -reach)
            return Sides.None;
        var side = Near(reach / 2, 0.2);
        return side == Sides.None ? Sides.All : side | Near(reach, 0.3); // near one side a corner is taken from further away

        Sides Near(double inside, double part)
        {
            var (across, down) = (Math.Min(inside, place.Width * part), Math.Min(inside, place.Height * part));
            return (left < across ? Sides.Left : right < across ? Sides.Right : Sides.None) | (top < down ? Sides.Top : bottom < down ? Sides.Bottom : Sides.None);
        }
    }

    /// <summary>
    /// CAM-7: every side that was moved goes to the clearest line not further than 12 points, or to the edge of the picture;
    /// with neither it stays. A line is a step of brightness over 10 on 30 % of the side without its outer tenths, as in LAY-2.
    /// One that goes on beyond the corners is of the page behind the window, it is taken only if there is no other.
    /// </summary>
    public static (Rect Place, Sides Missing) Snap(Picture picture, Rect mine, Sides moved)
    {
        var (place, missing) = (mine, Sides.None);
        foreach (var side in Each.Where(s => moved.HasFlag(s)))
        {
            var isAcross = side is Sides.Left or Sides.Right;
            var (from, size) = side switch
            {
                Sides.Left => (mine.X, Picture.Width),
                Sides.Right => (mine.X + mine.Width, Picture.Width),
                Sides.Top => (mine.Y, Picture.Height),
                _ => (mine.Y + mine.Height, Picture.Height),
            };
            var (start, length) = isAcross ? (mine.Y, mine.Height) : (mine.X, mine.Width);
            var lines = Enumerable.Range(from - Near, 2 * Near + 1).Where(at => at > 0 && at < size && Moved(at) is var now && (isAcross ? now.Width : now.Height) >= 80)
                .Select(at => (At: at, Seen: Seen(at))).Where(l => l.Seen >= Part).OrderBy(l => GoesOn(l.At)).ThenByDescending(l => l.Seen).ThenBy(l => Math.Abs(l.At - from)).ToList();
            if (lines.Count > 0)
                place = Moved(lines[0].At);
            else if (from <= Near || size - from <= Near)
                place = Moved(from <= Near ? 0 : size);
            else
                missing |= side;

            Rect Moved(int at) => isAcross ? Pull(place, side, at - from, 0, (1, 1)) : Pull(place, side, 0, at - from, (1, 1));

            double Seen(int at) => Share(at, Enumerable.Range(start + length / 10, length - 2 * (length / 10)));

            // Half the side beyond each corner; the corners may be as far off as the sides.
            bool GoesOn(int at) => Share(at, Enumerable.Range(start - Near - length / 2, length / 2).Concat(Enumerable.Range(start + length + Near, length / 2))
                .Where(i => i >= 0 && i < (isAcross ? Picture.Height : Picture.Width))) >= 0.8;

            double Share(int at, IEnumerable<int> along) => along.Select(i => Math.Abs(isAcross ? picture.Light(at, i) - picture.Light(at - 1, i)
                : picture.Light(i, at) - picture.Light(i, at - 1)) > Step ? 1.0 : 0).DefaultIfEmpty().Average();
        }

        return (place, missing);
    }

    private const int Near = 12, Step = 10;
    private const double Part = 0.3;
}

/// <summary>A frame of the recording, brought to 1920×1080: three bytes a point, blue first.</summary>
public sealed record Picture(byte[] Bytes)
{
    public const int Width = 1920, Height = 1080, Stride = Width * 3;

    public int Light(int x, int y)
    {
        var at = y * Stride + x * 3;
        return (29 * Bytes[at] + 150 * Bytes[at + 1] + 77 * Bytes[at + 2]) >> 8;
    }
}
