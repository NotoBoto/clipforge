using System.Diagnostics;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Pipeline;

/// <summary>WIN-1: the work of the open application. Holds the lock of the data folder and keeps the loop going until the exit.</summary>
public sealed class Session : IAsyncDisposable
{
    public const string AlreadyOpen = "ClipForge уже запущен, значок в трее";
    public const string NoFolder = "Не задана папка данных. Программа не знает, куда складывать записи. Нужна переменная Windows CLIPFORGE_DATA.";
    public const string UnfinishedRestore = "Возврат к копии базы не закончен. Программа не работает, пока он не завершён. Закройте это окно и повторите возврат командой: ClipForge.Cli restore <файл из папки backup>";
    public const string CommandWorks = "Записи обрабатывает команда run в другом окне. Остановите её (Ctrl+C) и откройте ClipForge снова.";

    private static readonly TimeSpan BeforeRestart = TimeSpan.FromMinutes(1), Patience = TimeSpan.FromSeconds(5), Look = TimeSpan.FromMilliseconds(100);

    private readonly Surroundings around;
    private readonly FolderLock only;
    private readonly WindowSignal signal;
    private readonly Database database; // only for the loop: every thread has its own
    private readonly TechLog log;
    private readonly Loop loop;
    private readonly CancellationTokenSource stop = new();
    private readonly Watching watching;
    private readonly Task work, watch;
    private volatile bool broken;
    private RecordingsState seen = new([]);
    private bool isRead = true;

    private Session(DataFolder folder, Surroundings around, FolderLock only, WindowSignal signal, Database database)
    {
        (Folder, this.around, this.only, this.signal, this.database) = (folder, around, only, signal, database);
        log = TechLog.Daily(folder.Logs, around.Clock);
        loop = new Loop(database, around, log, _ => { }) { StaysOpen = true, Paused = CommonSettings.Read(database.Connection).Paused };
        Cameras = new CameraDesk(folder, loop.Helpers, around.Clock, log) { OnSaved = loop.Wake };
        Cameras.Clean();
        Actions = new Actions(folder, around, loop, log);
        Twitch = new TwitchLink(around, log, stop.Token);
        work = Task.Run(WorkAsync);
        Hand = new HandDesk(new ByHand(folder, around, Twitch.GetAsync, around.Source(folder, log).AskAsync), around.Clock, log, () => Twitch.State, () => loop.Paused, loop.Wake, stop.Token);
        watching = new Watching(folder, around, log, Twitch.GetAsync, loop.Wake);
        Twitch.OnAccepted = watching.Retry;
        Publisher = new Publisher(folder, around, log, () => loop.Paused);
        Publishing = new PublishDesk(Publisher, around.Zernio, log, Hand.Run, stop.Token);
        // Without the folder of the secrets there is never a key: nothing to ask with.
        watch = Task.WhenAll(Task.Run(Twitch.RunAsync), around.Secrets is null ? Task.CompletedTask
            : Task.WhenAll(Task.Run(() => watching.RunAsync(stop.Token)), Task.Run(() => Publisher.RunAsync(stop.Token))));
    }

    public DataFolder Folder { get; }
    public TwitchLink Twitch { get; }

    /// <summary>docs/PUBLISH_SPEC.md: the key, the account and the sending.</summary>
    public Publisher Publisher { get; }

    /// <summary>SET-8: what the settings ask of it.</summary>
    public PublishDesk Publishing { get; }

    /// <summary>What the buttons do.</summary>
    public Actions Actions { get; }

    /// <summary>WATCH-4, WATCH-5: the recordings the user asks for.</summary>
    public HandDesk Hand { get; }

    /// <summary>For the screen of the camera: the only one, whatever is opened and how many times.</summary>
    public CameraDesk Cameras { get; }

    /// <summary>For the helpers outside the queue of steps (tasks 3.13a, 3.13).</summary>
    public Helpers Helpers => loop.Helpers;

    /// <summary>WIN-2.</summary>
    public bool Paused => loop.Paused;

    /// <summary>UI-5, UI-11: refuses with the words for the user, and then the base has not changed.</summary>
    /// <param name="data">The value of CLIPFORGE_DATA (CMD-3).</param>
    /// <param name="patience">For tests: how long the window that is already open may be silent.</param>
    /// <returns>Null: the window that is already open has come forward, there is nothing more to do.</returns>
    public static Session? Open(string? data, Surroundings? around = null, TimeSpan? patience = null)
    {
        around ??= new Surroundings();
        var folder = DataFolder.Given(data) ?? throw new RefusedException(NoFolder);
        var signal = WindowSignal.Create();
        FolderLock? only = null;
        try
        {
            only = TakeOrShow(folder, signal.Holder, patience ?? Patience);
            if (only is null)
            {
                signal.Dispose();
                return null;
            }

            if (new FileInfo(folder.Database) is not { Exists: true, Length: > 0 } && Restore.IsUnfinished(folder))
                throw new RefusedException(UnfinishedRestore);
            return new Session(folder, around, only, signal, Database.Open(folder, around.Clock));
        }
        catch
        {
            only?.Dispose();
            signal.Dispose();
            throw;
        }
    }

    /// <summary>UI-5: a second start calls <paramref name="show"/>, on another thread. It answers with <see cref="Shown"/>.</summary>
    public void Listen(Action show) => signal.Listen(show);

    /// <summary>The window is in front of the user: the second start may end.</summary>
    public void Shown() => signal.Answer();

    /// <summary>For the screens, not on the thread of the window: reads through a connection of its own. One call at a time.</summary>
    public ScreenState Read()
    {
        try
        {
            using var read = Database.OpenToRead(Folder, around.Clock) ?? throw new RefusedException("базы нет");
            var settings = CommonSettings.Read(read.Connection);
            DiskState disk = new(around.FreeBytes(Folder.Root), new DriveInfo(Folder.Root).TotalSize, RecordingsLimit.Used(read), (long)settings.LimitGb << 30);
            seen = RecordingsState.Read(read).With(disk) with { Going = loop.Going };
            var length = ClipLengthState.Read(read);
            var (key, channels) = (Twitch.State, ChannelsState.Read(read.Connection, watching.Last));
            // The last request may be about one channel only: the check of all the channels knows.
            if (key is not null && TwitchBlock.From(key).Heading is null && channels?.Items.Any(c => c.Watched) == true)
                key = key with { Check = channels.Check };
            isRead = true;
            return new(seen, key, channels, Paused: Paused, Disk: disk, Broken: broken, ClipLength: length, Sound: settings.Sound) { Profiles = ChannelProfile.Read(read.Connection), ClipSpeed = settings.ClipSpeed, Publish = PublishState.Read(read, Publisher, Publishing.Accounts), Accounts = Publishing.Accounts };
        }
        catch (Exception e)
        {
            if (isRead) // once, not every second
                log.Write("the screen", e);
            isRead = false;
            return new(seen, Twitch.State, Paused: Paused, Broken: true);
        }
    }

    /// <summary>A change made in the window, not on its thread.</summary>
    /// <returns>Null: nothing was saved; why is in the technical log.</returns>
    public T? Change<T>(Func<Database, T> change) where T : class
    {
        try
        {
            using var database = Database.Open(Folder, around.Clock);
            return change(database);
        }
        catch (Exception e)
        {
            log.Write("a change in the window", e);
            return null;
        }
    }

    /// <summary>CHN-1, not on the thread of the window.</summary>
    /// <returns>The name of the new channel, null: nothing changed; and what to say.</returns>
    public Task<(string? Name, string Words)> AddChannelAsync(string typed) => Hand.Run(async () => // the exit waits for it
    {
        try
        {
            return await NewChannel.AddAsync(typed, Folder, around.Clock, Twitch.GetAsync, () => Twitch.State, stop.Token);
        }
        catch (Exception e)
        {
            if (!stop.IsCancellationRequested)
                log.Write("a new channel", e);
            return (null, "Канал не добавлен: ошибка программы. Подробности — в техническом журнале, папка logs.");
        }
    });

    /// <summary>There is something new in the queue: the loop looks at once and not in a minute.</summary>
    public void Wake() => loop.Wake();

    /// <summary>The exit, as CMD-5: the step is closed with its programs and goes on after the next start; not an attempt.</summary>
    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await work;
        await watch;
        await Actions.FinishAsync();
        await Hand.FinishAsync();
        Twitch.Dispose();
        Publisher.Dispose();
        log.Dispose();
        database.Dispose();
        only.Dispose();
        signal.Dispose();
    }

    /// <summary>
    /// UI-5: the lock, or null when its holder has shown its window. The holder may be only starting or already closing:
    /// it is asked again and again, and the lock is tried again too.
    /// </summary>
    private static FolderLock? TakeOrShow(DataFolder folder, string me, TimeSpan patience)
    {
        string? asked = null;
        for (var began = Stopwatch.GetTimestamp(); ;)
        {
            if (FolderLock.Take(folder, me) is { } only)
                return only;
            var holder = FolderLock.Holder(folder);
            if (holder == FolderLock.Command)
                throw new RefusedException(CommandWorks);
            var words = FolderLock.IsWindow(holder) ? AlreadyOpen : CommandWorks;
            try
            {
                if (WindowSignal.Ask(holder, Look, again: holder == asked))
                    return null;
                asked = holder;
            }
            catch (UnauthorizedAccessException)
            {
                throw new RefusedException(words); // it was started with other rights of Windows
            }

            if (Stopwatch.GetElapsedTime(began) >= patience)
                throw new RefusedException(words);
            Thread.Sleep(Look);
        }
    }

    private async Task WorkAsync()
    {
        try
        {
            while (true)
            {
                try
                {
                    await loop.RunAsync(stop.Token);
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    // Nobody restarts the window by hand for weeks. A new start of the loop is as good as a new start of `run`.
                    broken = true;
                    log.Write("the loop", e);
                }

                await around.Wait(BeforeRestart, stop.Token);
                broken = false;
            }
        }
        catch (Exception e) when (stop.IsCancellationRequested)
        {
            if (e is not OperationCanceledException)
                log.Write("the exit", e);
        }
    }
}
