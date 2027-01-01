using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ClipForge.App;

/// <summary>INB-2: plays one clip and keeps the next one ready. Tests have a drawn one: a server of Windows may have no player.</summary>
internal abstract class ClipPlayer : Grid
{
    /// <summary>The picture of the clip is on the screen.</summary>
    public Action Seen { get; set; } = () => { };
    public Action Failed { get; set; } = () => { };
    public Action Ended { get; set; } = () => { };
    public bool IsPlaying { get; protected set; }

    /// <summary>Seconds.</summary>
    public abstract double At { get; }
    public abstract double Speed { set; }

    /// <summary>The former clip stays in sight, silent, until this one has a picture.</summary>
    public abstract void Open(string file, double at, bool play);
    public abstract void Prepare(string file);
    public abstract void Play();
    public abstract void Pause();
    public abstract void Seek(double at);

    /// <summary>The files are free again, in half a second at the latest.</summary>
    public abstract void Close();
}

/// <summary>Two players of Windows: under the one that plays, the other stands on the first picture of the next clip (docs/stage04/02_player.md).</summary>
internal sealed class WindowsClipPlayer : ClipPlayer
{
    private const long BlackLimit = 1500;

    private sealed class One
    {
        public required MediaElement View { get; init; }
        public string? File { get; set; }
        public bool HasPicture { get; set; }
        public long OpenedAt { get; set; }
        public double From { get; set; }
        public bool HasPlayed { get; set; }

        public void Close()
        {
            View.Close();
            View.Source = null;
            (File, HasPicture, OpenedAt, From, HasPlayed) = (null, false, 0, 0, false);
        }
    }

    private readonly DispatcherTimer look = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private One now, other;

    public WindowsClipPlayer(double volume = 1)
    {
        (now, other) = (New(), New());
        look.Tick += (_, _) => Look();

        One New()
        {
            var one = new One { View = new() { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, Volume = volume } };
            one.View.MediaOpened += (_, _) => one.OpenedAt = Environment.TickCount64;
            one.View.MediaEnded += (_, _) =>
            {
                if (one != now)
                    return;
                IsPlaying = false;
                Ended();
            };
            one.View.MediaFailed += (_, _) =>
            {
                one.Close();
                if (one != now) // it will be opened again, and then it says so
                    return;
                other!.Close();
                IsPlaying = false;
                Failed();
            };
            Children.Add(one.View);
            return one;
        }
    }

    public override double At => now.View.Position.TotalSeconds;

    public override double Speed
    {
        set
        {
            if (now.View.SpeedRatio != value) // the same value again throws a clip that stands to its beginning
                now.View.SpeedRatio = other.View.SpeedRatio = value;
        }
    }

    public override void Open(string file, double at, bool play)
    {
        now.View.Pause();
        (now, other) = (other, now);
        if (now.File != file || at > 0)
        {
            now.Close();
            (now.File, now.From) = (file, at);
            now.View.Source = new Uri(file);
            now.View.Position = TimeSpan.FromSeconds(at);
        }

        if (play)
            Play();
        else
            Pause();
        if (now.HasPicture)
            Turn();
        look.Start();
    }

    public override void Prepare(string file)
    {
        if (other.File == file || !now.HasPicture)
            return;
        other.Close();
        other.File = file;
        other.View.Source = new Uri(file);
        other.View.Pause();
        look.Start();
    }

    public override void Play()
    {
        var at = At;
        now.View.Play();
        if (!now.HasPlayed && at > 0) // the first time it would begin with the beginning
            Seek(at);
        (now.HasPlayed, IsPlaying) = (true, true);
    }

    public override void Pause()
    {
        now.View.Pause();
        IsPlaying = false;
    }

    public override void Seek(double at) => now.View.Position = TimeSpan.FromSeconds(at);

    public override void Close()
    {
        look.Stop();
        IsPlaying = false;
        now.Close();
        other.Close();
    }

    private void Turn()
    {
        SetZIndex(now.View, 1);
        SetZIndex(other.View, 0);
        other.Close();
        Seen();
    }

    private void Look()
    {
        foreach (var one in new[] { now, other })
            if (one is { File: not null, HasPicture: false } && IsSeen(one))
            {
                one.HasPicture = true;
                if (one != now)
                    continue;
                if (one.From > 0 && !IsPlaying) // one that stands forgets the place that was set before it was opened
                    Seek(one.From);
                Turn();
            }

        if (now is not { File: not null, HasPicture: false } && other is not { File: not null, HasPicture: false })
            look.Stop();
    }

    /// <summary>Before its first picture the player is black, though it already counts the time.</summary>
    private static bool IsSeen(One one)
    {
        if (one.OpenedAt == 0)
            return false;
        if (Environment.TickCount64 - one.OpenedAt > BlackLimit) // shortcut: a clip that begins with black is taken for a seen one after 1.5 s; enough while TECH-2 finds black clips
            return true;
        var drawing = new DrawingVisual();
        using (var canvas = drawing.RenderOpen())
            canvas.DrawRectangle(new VisualBrush(one.View), null, new(0, 0, 27, 48));
        var picture = new RenderTargetBitmap(27, 48, 96, 96, PixelFormats.Pbgra32);
        picture.Render(drawing);
        var bytes = new byte[27 * 48 * 4];
        picture.CopyPixels(bytes, 27 * 4, 0);
        return bytes.Where((b, n) => n % 4 != 3).Any(b => b > 20);
    }
}
