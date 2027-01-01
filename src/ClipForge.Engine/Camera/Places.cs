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
    /// CAM-7: the sides that were moved go to the lines, or to the edge of the picture, that make the clearest frame together. A line is a step
    /// of brightness over 10 on 30 % of the drawn side without its outer tenths, as in LAY-2. It is worth the part of the side it is seen on,
    /// from corner to corner, less half of that beyond the corners: there it is of the page behind the window. A side with nothing better stays.
    /// </summary>
    public static (Rect Place, Sides Missing) Snap(Picture picture, Rect mine, Sides moved)
    {
        var near = moved == Sides.All ? 40 : 12; // one side is pulled to correct it: it must not jump back to a far line
        int[] own = [mine.X, mine.Y, mine.X + mine.Width, mine.Y + mine.Height];
        Line[][] lines = [.. Each.Select((side, i) => moved.HasFlag(side) ? Lines(i) : [new(own[i], null, 0)])];
        var (width, height) = (Math.Min(LeastCamera.Width, mine.Width), Math.Min(LeastCamera.Height, mine.Height));
        var (best, most) = (new[] { lines[0][^1], lines[1][^1], lines[2][^1], lines[3][^1] }, double.MinValue);
        foreach (var left in lines[0])
            foreach (var right in lines[2].Where(r => r.At - left.At >= width))
                foreach (var top in lines[1])
                    foreach (var bottom in lines[3].Where(b => b.At - top.At >= height))
                        if (left.Worth(top.At, bottom.At) + right.Worth(top.At, bottom.At) + top.Worth(left.At, right.At) + bottom.Worth(left.At, right.At) is var worth && worth > most)
                            (best, most) = ([left, top, right, bottom], worth);
        return (new(best[0].At, best[1].At, best[2].At - best[0].At, best[3].At - best[1].At),
            Each.Where((side, i) => moved.HasFlag(side) && best[i] == lines[i][^1]).Aggregate(Sides.None, (all, side) => all | side));

        // The 20 clearest lines, the edge of the picture and, the last one, the side as it is drawn.
        Line[] Lines(int i)
        {
            var (from, start, end) = (own[i], own[(i + 1) % 2], own[(i + 1) % 2 + 2]);
            var (size, tenth) = (i % 2 == 0 ? Picture.Width : Picture.Height, (end - start) / 10);
            var seen = Enumerable.Range(from - near, 2 * near + 1).Where(at => at > 0 && at < size).Select(at => new Line(at, Steps(i % 2 == 0, at), -Far(at)))
                .Select(l => (Line: l, Part: l.Share((start + tenth, end - tenth)))).Where(l => l.Part >= 0.3)
                .OrderByDescending(l => l.Part).ThenBy(l => Math.Abs(l.Line.At - from)).Take(20).Select(l => l.Line);
            var edge = from <= near ? 0 : size;
            return [.. seen, .. Math.Abs(edge - from) <= near ? [new Line(edge, null, 0.4 - Far(edge))] : Array.Empty<Line>(), new(from, null, 0.25)];

            double Far(int at) => Math.Abs(at - from) / 400.0;
        }

        // How many steps of brightness there are on the line before every point of it.
        int[] Steps(bool isAcross, int at)
        {
            var steps = new int[(isAcross ? Picture.Height : Picture.Width) + 1];
            for (var i = 0; i < steps.Length - 1; i++)
                steps[i + 1] = steps[i] + (Math.Abs(isAcross ? picture.Light(at, i) - picture.Light(at - 1, i) : picture.Light(i, at) - picture.Light(i, at - 1)) > 10 ? 1 : 0);
            return steps;
        }
    }

    /// <param name="Steps">None: the edge of the picture, or the side as it is drawn.</param>
    private sealed record Line(int At, int[]? Steps, double Base)
    {
        // Half the side beyond each corner, without the 3 points next to it.
        public double Worth(int start, int end) => Steps is null ? Base
            : Base + Share((start, end)) - Share((start - 3 - (end - start) / 2, start - 3), (end + 3, end + 3 + (end - start) / 2)) / 2;

        public double Share(params ReadOnlySpan<(int From, int To)> parts)
        {
            var (steps, length) = (0, 0);
            foreach (var (from, to) in parts)
            {
                var (a, b) = (Math.Clamp(from, 0, Steps!.Length - 1), Math.Clamp(to, 0, Steps.Length - 1));
                (steps, length) = (steps + Steps[b] - Steps[a], length + b - a);
            }

            return length == 0 ? 0 : (double)steps / length;
        }
    }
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
