using System.Windows.Threading;
using ClipForge.App;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Tests.Pipeline;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>
/// The window to be tried by hand: <c>ClipForge.Engine.Tests.exe show</c>. Invented recordings in a new folder next to the program, gone at the exit,
/// imitations of the steps; no network, no video card, no helpers.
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

    public static int Run()
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"show-{DateTime.Now:MMdd-HHmmss}")).FullName;
        var bench = FillAsync(folder).GetAwaiter().GetResult();
        var session = Session.Open(folder, bench.Around with { Clock = TimeProvider.System, Wait = Task.Delay })!;
        Console.WriteLine($"process {Environment.ProcessId}, {folder}");
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var window = new MainWindow(session.Read)
            {
                CheckKey = session.Twitch.LookAsync,
                Change = session.Change,
                Do = session.Actions.DoAsync,
                DeleteVideo = session.Actions.DeleteVideoAsync,
                Data = folder,
                Autostart = WindowTests.Invented([]), // the switch works, Windows knows nothing of it
            };
            using var tray = new Tray(window.Open, () =>
            {
                window.MayClose = true;
                window.Close();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }, () => session.Paused, action => window.Press(action));
            window.Open();
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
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
