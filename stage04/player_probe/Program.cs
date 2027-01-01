using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PlayerProbe;

/// <summary>
/// Does the player of WPF (MediaElement) suit the screen of clips? Plays by itself and prints numbers; the bar is in
/// docs/stage04/02_player.md.
/// <para>dotnet run --project stage04/player_probe -- FOLDER: copies of clips, *.mp4, two or more, and "clock.mp4", 20 s that
/// fade evenly from white to black, so the brightness of a frame tells its time. The program deletes and replaces files of
/// its own folder FOLDER\work only. The window lies under the others; the volume is zero: Windows measures the sound of a
/// program before its volume, so it is seen and not heard.</para>
/// <para>FOLDER speed: the speeds only (Speed.cs); wants "moving.mp4" too, a picture that changes in every frame with a
/// tone of 440 Hz ("nothing wrong" of check_tech/tech.py).</para>
/// </summary>
internal static partial class Program
{
    private const double ClockLength = 20;
    private const double White = 235, Black = 16; // as this player shows them: the range of the file is not stretched to 0-255
    private static readonly Stopwatch Watch = Stopwatch.StartNew();
    private static int _failed;

    [STAThread]
    private static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                await (args.Length > 1 && args[1] == "speed" ? SpeedAsync(Path.GetFullPath(args[0])) : RunAsync(Path.GetFullPath(args[0])));
            }
            catch (Exception error)
            {
                _failed++;
                Console.WriteLine($"STOPPED: {error}");
            }
            app.Shutdown(_failed);
        };
        return app.Run();
    }

    private static async Task RunAsync(string folder)
    {
        var clock = Path.Combine(folder, "clock.mp4");
        var clips = Directory.GetFiles(folder, "*.mp4").Where(f => f != clock && Path.GetFileName(f) != "moving.mp4").Order().ToList();
        var work = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;
        var window = new Window { Width = 270, Height = 480, Left = 0, Top = 0, WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false };
        window.SourceInitialized += (_, _) => SetWindowPos(new WindowInteropHelper(window).Handle, 1, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // to the bottom
        var stage = new Grid();
        window.Content = stage;
        var player = New(stage);
        window.Show();

        // 20 switches: the next clip right after a decision, in the same element
        List<double> starts = [], sounds = [], memory = [];
        for (var n = 0; n < 20; n++)
        {
            var (start, error) = await PlayAsync(player, clips[n % clips.Count]);
            starts.Add(error is null ? start : double.PositiveInfinity);
            sounds.Add(await LoudestAsync(1.0));
            var before = Look(player);
            var at = player.Position;
            await Task.Delay(300);
            if (player.Position <= at || Same(before, Look(player)))
            {
                Say(false, $"switch {n + 1}: the picture stands");
            }
            memory.Add(Memory());
        }
        Say(starts.Max() <= 0.5, $"20 switches: picture after {starts.Order().ElementAt(10):0.00} s (median), {starts.Max():0.00} s at worst, {starts[0]:0.00} s the first");
        Say(sounds.Min() > 0, $"sound heard by Windows in {sounds.Count(s => s > 0)} of 20, peak {sounds.Min():0.00000}-{sounds.Max():0.00000} before the volume, which is 0");
        Say(memory[^1] - memory[4] <= 100, $"memory: {memory[4]:0} MB after 5 switches, {memory[9]:0} after 10, {memory[^1]:0} after 20");

        // the same with the next clip opened beforehand and standing on its first picture in a second element
        var spare = New(stage);
        List<double> ready = [], quick = [];
        const int many = 60; // longer: does the memory go on growing
        double early = 0;
        await PlayAsync(player, clips[0]);
        for (var n = 1; n <= many; n++)
        {
            Close(spare);
            Panel.SetZIndex(spare, 0); // under the playing one
            spare.Source = new Uri(clips[n % clips.Count]);
            spare.Pause();
            ready.Add(await UntilAsync(() => Seen(Look(spare)), 5));
            await Task.Delay(300);
            var from = Watch.Elapsed.TotalSeconds;
            var first = Look(spare);
            player.Pause();
            Panel.SetZIndex(player, 0);
            Panel.SetZIndex(spare, 1);
            spare.Play();
            await UntilAsync(() => spare.Position > TimeSpan.Zero && !Same(first, Look(spare)), 5);
            quick.Add(Watch.Elapsed.TotalSeconds - from);
            if (await LoudestAsync(0.5) == 0)
            {
                Say(false, $"prepared switch {n}: no sound");
            }
            (player, spare) = (spare, player);
            early = n == 5 ? Memory() : early;
        }
        Say(quick.Max() <= 0.5, $"{many} switches to a prepared clip: the picture moves after {quick.Order().ElementAt(many / 2):0.00} s (median), {quick.Max():0.00} s at worst; "
            + $"preparing takes {ready.Max():0.00} s at worst; memory {early:0} MB after 5, {Memory():0} after {many}");
        Close(spare);

        // pause, resume, in a hidden and in a minimized window
        foreach (var (name, hide, show) in new (string, Action, Action)[]
        {
            ("window in sight", () => { }, () => { }),
            ("window hidden", window.Hide, window.Show),
            ("window minimized", () => window.WindowState = WindowState.Minimized, () => window.WindowState = WindowState.Normal),
        })
        {
            await PlayAsync(player, clock);
            await Task.Delay(700);
            player.Pause();
            hide();
            await Task.Delay(200);
            var at = player.Position;
            await Task.Delay(1500);
            var silent = await LoudestAsync(0.3);
            var moved = (player.Position - at).TotalSeconds;
            show();
            await Task.Delay(200);
            var shown = ClockOf(player);
            player.Play();
            await Task.Delay(1000);
            var later = ClockOf(player);
            Say(Math.Abs(moved) < 0.05 && silent == 0 && later - shown is > 0.5 and < 1.5,
                $"pause, {name}: moved {moved:0.00} s in 1.5 s, sound {silent:0.00000}; after Play the picture went on by {later - shown:0.00} s in 1 s");
        }

        // does a playing clip go on by itself while the window is hidden?
        var was = player.Position;
        window.Hide();
        await Task.Delay(1000);
        Console.WriteLine($"     hidden without a pause: went on by {(player.Position - was).TotalSeconds:0.00} s in 1 s");
        window.Show();

        // seeking: is the picture of that second shown, and how soon
        foreach (var paused in new[] { false, true })
        {
            await PlayAsync(player, clock);
            if (paused)
            {
                player.Pause();
            }
            List<double> waits = [], errors = [];
            foreach (var to in new[] { 15.0, 3.0, 10.0, 18.0, 1.0, 7.5 })
            {
                player.Position = TimeSpan.FromSeconds(to);
                var from = Watch.Elapsed.TotalSeconds;
                double wait, error;
                do
                {
                    await Task.Delay(10);
                    wait = Watch.Elapsed.TotalSeconds - from;
                    error = ClockOf(player) - to - (paused ? 0 : wait);
                }
                while (Math.Abs(error) > 0.5 && wait < 2);
                waits.Add(wait);
                errors.Add(Math.Abs(error));
            }
            Say(waits.Max() <= 0.5, $"seek, {(paused ? "on pause" : "playing")}: right picture after {waits.Max():0.00} s at worst, off by {errors.Max():0.00} s at most");
        }

        // outside the bar: the colours
        await PlayAsync(player, clock);
        player.Pause();
        player.Position = TimeSpan.FromMilliseconds(40);
        await Task.Delay(500);
        var white = Middle(Look(player));
        player.Position = TimeSpan.FromSeconds(ClockLength - 0.1);
        await Task.Delay(500);
        Console.WriteLine($"     colours: white 255 is shown as {white}, black 0 as {Middle(Look(player))}");

        // the end and "once more"
        await PlayAsync(player, clock);
        var ended = false;
        player.MediaEnded += (_, _) => ended = true;
        player.Position = TimeSpan.FromSeconds(ClockLength - 1);
        await UntilAsync(() => ended, 5);
        player.Position = TimeSpan.Zero;
        player.Play();
        var again = await UntilAsync(() => player.Position.TotalSeconds is > 0 and < 5 && ClockOf(player) < 5, 5);
        Say(ended && again <= 0.5, $"end of the clip reported: {ended}; once more: picture after {again:0.00} s");

        // the file after closing: deleted, replaced by another one under the same name
        var own = Path.Combine(work, "own.mp4");
        List<double> deletes = [], replaces = [];
        List<string> playing = [];
        for (var n = 0; n < 5; n++)
        {
            File.Copy(clips[n % clips.Count], own, true);
            await PlayAsync(player, own);
            playing.Add(Try(() => File.Move(own, own)) + "/" + Try(() => File.Open(own, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose()));
            Close(player);
            deletes.Add(await UntilAsync(() => Try(() => File.Delete(own)) == "ok", 5));

            File.Copy(clips[n % clips.Count], own, true);
            await PlayAsync(player, own);
            Close(player);
            replaces.Add(await UntilAsync(() => Try(() => Replace(clock, own)) == "ok", 5));
            await PlayAsync(player, own);
            var (length, second) = (player.NaturalDuration.TimeSpan.TotalSeconds, ClockOf(player));
            Say(Math.Abs(length - ClockLength) < 0.3 && second < 3, $"replaced file {n + 1}: length {length:0.0} s of {ClockLength}, picture of second {second:0.0}");
            Close(player);
            await UntilAsync(() => Try(() => File.Delete(own)) == "ok", 5);
        }
        Say(deletes.Max() <= 0.5 && replaces.Max() <= 0.5, $"after closing: deleted after {deletes.Max():0.00} s, replaced after {replaces.Max():0.00} s at worst");

        Console.WriteLine($"     while it plays, rename/open alone: {string.Join(", ", playing)}");

        // a broken file and a missing one
        File.WriteAllBytes(own, new byte[100_000]);
        var (_, broken) = await PlayAsync(player, own);
        Close(player);
        var (_, missing) = await PlayAsync(player, Path.Combine(work, "none.mp4"));
        Say(broken is not null and not "no answer" && missing is not null and not "no answer", $"broken file: {broken}; missing file: {missing}");
        var (after, problem) = await PlayAsync(player, clips[0]);
        Say(problem is null && after <= 0.5, $"a good clip after them: picture after {after:0.00} s");
        Close(player);
        await UntilAsync(() => Try(() => File.Delete(own)) == "ok", 5);
        Console.WriteLine(_failed == 0 ? "ALL WITHIN THE BAR" : $"NOT WITHIN THE BAR: {_failed}");
    }

    private static MediaElement New(Grid stage, double volume = 0)
    {
        var player = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, Volume = volume };
        stage.Children.Add(player);
        return player;
    }

    private static void Close(MediaElement player)
    {
        player.Close();
        player.Source = null;
    }

    /// <summary>Seconds from the command to the first picture, or what went wrong.</summary>
    private static async Task<(double Seconds, string? Error)> PlayAsync(MediaElement player, string file)
    {
        string? error = null;
        void Failed(object? sender, ExceptionRoutedEventArgs e) => error = e.ErrorException.GetType().Name;
        player.MediaFailed += Failed;
        Close(player);
        player.Source = new Uri(file);
        player.Play();
        var seconds = await UntilAsync(() => error is not null || (player.Position > TimeSpan.Zero && Seen(Look(player))), 5);
        player.MediaFailed -= Failed;
        return (seconds, error ?? (double.IsInfinity(seconds) ? "no answer" : null));
    }

    private static async Task<double> UntilAsync(Func<bool> done, double limit)
    {
        var from = Watch.Elapsed.TotalSeconds;
        while (!done())
        {
            if (Watch.Elapsed.TotalSeconds - from > limit)
            {
                return double.PositiveInfinity;
            }
            await Task.Delay(10);
        }
        return Watch.Elapsed.TotalSeconds - from;
    }

    /// <summary>What the element shows now; zeros while there is no picture.</summary>
    private static byte[] Look(MediaElement player)
    {
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(new VisualBrush(player), null, new Rect(0, 0, 54, 96));
        }
        var picture = new RenderTargetBitmap(54, 96, 96, 96, PixelFormats.Pbgra32);
        picture.Render(drawing);
        var bytes = new byte[54 * 96 * 4];
        picture.CopyPixels(bytes, 54 * 4, 0);
        return bytes;
    }

    /// <summary>The element is black before the first frame, so black is not a picture yet; no clip here begins with black.</summary>
    private static bool Seen(byte[] picture) => picture.Where((b, n) => n % 4 != 3).Any(b => b > 20);

    private static bool Same(byte[] one, byte[] two) => one.AsSpan().SequenceEqual(two);

    /// <summary>The second of the clock clip that is on the picture.</summary>
    private static double ClockOf(MediaElement player)
    {
        var bytes = Look(player);
        return !Seen(bytes) ? double.NaN : ClockLength * (White - Middle(bytes)) / (White - Black);
    }

    private static int Middle(byte[] picture) => picture[(48 * 54 + 27) * 4];

    private static void Replace(string from, string to)
    {
        File.Copy(from, to + ".part", true);
        File.Move(to + ".part", to, true);
    }

    private static string Try(Action action)
    {
        try
        {
            action();
            return "ok";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return error.GetType().Name;
        }
    }

    private static double Memory()
    {
        using var me = Process.GetCurrentProcess();
        return me.PrivateMemorySize64 / 1e6;
    }

    private static void Say(bool ok, string text)
    {
        _failed += ok ? 0 : 1;
        Console.WriteLine($"{(ok ? "ok  " : "NOT ")} {text}");
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    // ── The sound of this program as Windows hears it ──
    private static async Task<double> LoudestAsync(double seconds)
    {
        double loudest = 0;
        for (var from = Watch.Elapsed.TotalSeconds; Watch.Elapsed.TotalSeconds - from < seconds; await Task.Delay(20))
        {
            loudest = Math.Max(loudest, Peak());
        }
        return loudest;
    }

    /// <summary>The level of everything the PC plays, other programs too.</summary>
    private static double DevicePeak()
    {
        ((IMMDeviceEnumerator)new MMDeviceEnumerator()).GetDefaultAudioEndpoint(0, 1, out var device);
        var id = typeof(IAudioMeterInformation).GUID;
        device.Activate(ref id, 23, 0, out var found);
        ((IAudioMeterInformation)found).GetPeakValue(out var peak);
        return peak;
    }

    private static double Peak()
    {
        var devices = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        devices.GetDefaultAudioEndpoint(0, 1, out var device);
        var id = typeof(IAudioSessionManager2).GUID;
        device.Activate(ref id, 23, 0, out var found);
        ((IAudioSessionManager2)found).GetSessionEnumerator(out var sessions);
        sessions.GetCount(out var count);
        double peak = 0;
        for (var n = 0; n < count; n++)
        {
            sessions.GetSession(n, out var session);
            session.GetProcessId(out var process);
            if (process == Environment.ProcessId)
            {
                ((IAudioMeterInformation)session).GetPeakValue(out var value);
                peak = Math.Max(peak, value);
            }
        }
        return peak;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, int state, out nint devices);

        void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid id, int context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object found);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        void GetAudioSessionControl(nint session, int flags, out nint control);

        void GetSimpleAudioVolume(nint session, int flags, out nint volume);

        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        void GetCount(out int count);

        void GetSession(int number, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        void GetState(out int state);

        void GetDisplayName(out nint name);

        void SetDisplayName(nint name, nint context);

        void GetIconPath(out nint path);

        void SetIconPath(nint path, nint context);

        void GetGroupingParam(out Guid group);

        void SetGroupingParam(ref Guid group, nint context);

        void RegisterAudioSessionNotification(nint events);

        void UnregisterAudioSessionNotification(nint events);

        void GetSessionIdentifier(out nint id);

        void GetSessionInstanceIdentifier(out nint id);

        void GetProcessId(out int process);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        void GetPeakValue(out float peak);
    }
}
