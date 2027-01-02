using System.Windows.Threading;
using ClipForge.App;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Montage;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Twitch;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>
/// The window to be tried by hand: <c>ClipForge.Engine.Tests.exe show</c>. Invented recordings in a new folder next to the program, gone at the exit,
/// imitations of the steps; no network, no video card, no helpers. <c>show camera &lt;folder&gt; &lt;video&gt;</c> makes
/// a folder with one frame of every 20 seconds of this video, <c>show camera &lt;folder&gt;</c> opens the screen of the camera there; the folder stays, and the draft with it.
/// <c>show sound</c>: one recording that fails in some seconds, and again after every "Повторить".
/// <c>show add</c>: an empty program and an imitation of Twitch, <see cref="InventedTwitch.Some"/>.
/// <c>show channels</c>: four channels and an invented Twitch.
/// </summary>
internal static class Demo
{
    private const double Length = 15120;

    public static async Task<Bench> FillAsync(string folder)
    {
        const string going = "1000000001", queued = "1000000002", failed = "1000000003", done = "1000000004", waiting = "1000000005";
        var bench = new Bench(folder);
        bench.Behaviors[StepName.Speech] = (job, _, _) => Task.FromResult<StepResult?>(job.Recording == failed ? new StepResult.Failed("программа закончилась с ошибкой") : null);
        await bench.FillAsync(recordings: [done, failed]);
        await bench.DoAsync("run");
        foreach (var recording in new[] { waiting, going, queued })
            await bench.DoAsync($"add channel_one {recording}");
        using (var database = bench.Folder.Open())
            database.Write(_ =>
            {
                foreach (var (recording, title) in new[] { (going, "Идёт распознавание"), (queued, "Ждёт очереди"), (failed, "Речь не распозналась"), (done, "Готовые клипы"), (waiting, "Не помещается в предел") })
                    database.Connection.Execute("UPDATE recordings SET title = $title, length_s = $length, stream_started_at = '2026-12-25T16:05:00.000Z' WHERE id = $id",
                        ("$title", title), ("$length", Length), ("$id", recording));
            });
        foreach (var recording in new[] { failed, done })
            Stretch(bench.Folder.Data.Video(recording), 900_000_000);

        bench.Free = () => 450 * Bench.GiB;
        foreach (var name in Enum.GetValues<StepName>())
            bench.Behaviors[name] = async (job, _, cancel) =>
            {
                if (job.Recording == waiting && name == StepName.Video) // fits once one of the two first videos is deleted or the limit is greater
                    job.RequireSpaceFor((200L << 30) - 1_700_000_000);
                var seconds = name == StepName.Speech ? 90 : 3;
                for (var i = 0; i < seconds; i++)
                {
                    if (name == StepName.Speech)
                        job.OnProgress?.Invoke(new((long)(Length * i / seconds), (long)Length));
                    await Task.Delay(TimeSpan.FromSeconds(1), cancel);
                }

                if (name == StepName.Chat) // the video is there already
                    Stretch(bench.Folder.Data.Video(job.Recording), 300_000_000);
                return null;
            };
        return bench;

        static void Stretch(string video, long size)
        {
            using var file = File.OpenWrite(video);
            file.SetLength(size);
        }
    }

    /// <summary>A channel whose camera nobody has marked; the video is only read.</summary>
    private static async Task FillCameraAsync(string folder, string video)
    {
        var bench = new Bench(folder);
        await bench.FillAsync("""{"name": "channel_one"}""");
        await bench.DoAsync("run");
        await File.WriteAllTextAsync(Path.Combine(folder, "settings.json"), """{"ffmpeg": "ffmpeg", "ffprobe": "ffprobe"}""");
        var thin = bench.Folder.Data.Video(Bench.First);
        await DrawnVideo.Run("ffmpeg", ["-v", "error", "-nostdin", "-y", "-skip_frame", "nokey", "-i", video, "-map", "0:v:0", "-vf", "select='isnan(prev_selected_t)+gte(t-prev_selected_t,20)'",
            "-fps_mode", "passthrough", "-c:v", "libx264", "-preset", "veryfast", "-crf", "16", "-g", "1", "-map_metadata", "-1", thin], default);
        var length = double.Parse(await DrawnVideo.Run("ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", thin], default), System.Globalization.CultureInfo.InvariantCulture);
        using var database = bench.Folder.Open();
        database.Write(_ => database.Connection.Execute("UPDATE recordings SET title = 'Показ экрана камеры', length_s = $length, stream_started_at = '2026-12-25T16:05:00.000Z'", ("$length", length)));
    }

    public static int RunCamera(string folder, string? video)
    {
        var root = Directory.CreateDirectory(folder).FullName;
        if (video is null)
            return Run(root, new Bench(root), isCamera: true);
        FillCameraAsync(root, video).GetAwaiter().GetResult();
        return 0;
    }

    public static int Run()
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"show-{DateTime.Now:MMdd-HHmmss}")).FullName;
        return Run(folder, FillAsync(folder).GetAwaiter().GetResult(), isCamera: false);
    }

    /// <summary>NOTE-1: an affair that comes while the user looks.</summary>
    public static int RunSound()
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"show-{DateTime.Now:MMdd-HHmmss}")).FullName;
        var bench = new Bench(folder);
        bench.FillAsync().GetAwaiter().GetResult();
        bench.Behaviors[StepName.Speech] = async (_, _, cancel) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancel); // three attempts
            return new StepResult.Failed("программа закончилась с ошибкой");
        };
        return Run(folder, bench, isCamera: false, state => state with { Key = OverviewTests.Works, Channels = new([new("channel_one", true, false, false)]) });
    }

    /// <summary>CHN-1, OVR-2. One of the channels has a recording to take.</summary>
    public static int RunAdd()
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"show-{DateTime.Now:MMdd-HHmmss}")).FullName;
        return Run(folder, new Bench(folder), isCamera: false, twitch: InventedTwitch.Some());
    }

    /// <summary>Task 3.11: an ordinary channel, one from before the update, a lost one and a new one without a camera.</summary>
    public static int RunChannels()
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"show-{DateTime.Now:MMdd-HHmmss}")).FullName;
        var bench = FillAsync(folder).GetAwaiter().GetResult();
        var now = DateTimeOffset.UtcNow;
        const string drawn = "1000000004"; // its frames can be marked: a grey page with a window in the corner and a donation in the middle of every minute
        File.WriteAllText(Path.Combine(folder, "settings.json"), """{"ffmpeg": "ffmpeg", "ffprobe": "ffprobe"}""");
        DrawnVideo.Run("ffmpeg", ["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "color=0xDCE5EA:s=1920x1080:r=1:d=600", "-vf",
            "drawbox=40:700:480:340:0x4B6377:fill,drawbox=220:780:120:160:0xDEB887:fill,drawbox=700:90:1000:600:0x8899AA:fill,drawbox=1400:800:440:160:0xFFD23E:fill:enable='between(mod(t,60),20,40)'",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "1", "-f", "mp4", bench.Folder.Data.Video(drawn)], default).GetAwaiter().GetResult();
        using (var database = bench.Folder.Open())
        {
            foreach (var profile in new[] { """{"name": "severny_veter", "camera": "no_window"}""", """{"name": "propavshiy_kanal", "camera": "no_camera"}""", """{"name": "noviy_kanal"}""" })
                Channel.Set(database, Profile.Parse(profile));
            database.Write(_ =>
            {
                database.Connection.Execute("UPDATE channels SET name = 'primer_studio', profile = replace(profile, 'channel_one', 'primer_studio') WHERE name = 'channel_one'");
                database.Connection.Execute("UPDATE channels SET watched = 0, search_from = NULL WHERE name = 'severny_veter'"); // as the update leaves it
                database.Connection.Execute("UPDATE recordings SET length_s = 600, stream_started_at = '2026-12-26T16:05:00.000Z' WHERE id = $id", ("$id", drawn));
                database.Connection.Execute("UPDATE channels SET gone = 1 WHERE name = 'propavshiy_kanal'"); // it takes an hour of answers
            });
        }

        InventedTwitch twitch = new() { Users = { ["1"] = "primer_studio", ["2"] = "severny_veter", ["4"] = "noviy_kanal" }, Live = { ["1"] = now.AddHours(-1) } };
        foreach (var (id, user, days, seconds) in new[] { ("2000000001", "1", 9, 7200), ("2000000002", "2", 2, 9000), ("2000000004", "4", 1, 15000), ("2000000005", "4", 3, 300) })
            twitch.Recordings.Enqueue(new(id, user, now.AddDays(-days), seconds));
        return Run(folder, bench, isCamera: false, twitch: twitch);
    }

    /// <param name="invent">What is not asked of Twitch here.</param>
    private static int Run(string folder, Bench bench, bool isCamera, Func<ScreenState, ScreenState>? invent = null, InventedTwitch? twitch = null)
    {
        var around = bench.Around with { Clock = TimeProvider.System, Wait = Task.Delay };
        var session = Session.Open(folder, twitch is null ? around : twitch.In(around, Path.Combine(folder, "keys")))!;
        Console.WriteLine($"process {Environment.ProcessId}, {folder}");
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            Tray? icon = null;
            var window = new MainWindow(new Attention(() => invent is null ? session.Read() : invent(session.Read()), session.Change, Sound.Play, TimeProvider.System).Look)
            {
                CheckKey = session.Twitch.LookAsync,
                Change = session.Change,
                AddChannel = session.AddChannelAsync,
                Do = session.Actions.DoAsync,
                DeleteVideo = session.Actions.DeleteVideoAsync,
                AskDeleteChannel = session.Actions.AskDeleteChannelAsync,
                DeleteChannel = session.Actions.DeleteChannelAsync,
                Data = folder,
                Hand = twitch is null ? null : session.Hand,
                Cameras = session.Cameras,
                Autostart = WindowTests.Invented([]), // the switch works, Windows knows nothing of it
                Seen = state => icon?.Show(state),
                PlaySound = Sound.Play,
            };
            using var tray = icon = new Tray(window.Open, window.OpenOverview, () =>
            {
                window.MayClose = true;
                window.Close();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }, () => session.Paused, action => window.Press(action));
            window.Open();
            if (isCamera)
                window.OpenCamera(session.Cameras, bench.Channel);
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        if (isCamera)
            return 0;
        try
        {
            bench.Dispose();
        }
        catch (IOException) // a file is open in another program
        {
            Console.WriteLine($"left: {folder}");
        }

        return 0;
    }
}
