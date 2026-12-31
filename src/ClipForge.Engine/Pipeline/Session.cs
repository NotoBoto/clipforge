using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Pipeline;

/// <summary>WIN-1: the work of the open application. Holds the lock of the data folder and keeps the loop going until the exit.</summary>
public sealed class Session : IAsyncDisposable
{
    public const string AlreadyOpen = "ClipForge уже запущен, значок в трее";
    public const string NoFolder = "Не задана папка данных. Программа не знает, куда складывать записи. Нужна переменная Windows CLIPFORGE_DATA.";
    public const string UnfinishedRestore = "Возврат к копии базы не закончен. Программа не работает, пока он не завершён. Повторите возврат.";
    public const string CommandWorks = "Записи обрабатывает команда run в другом окне. Остановите её (Ctrl+C) и откройте ClipForge снова.";

    private static readonly TimeSpan BeforeRestart = TimeSpan.FromMinutes(1);

    private readonly Surroundings around;
    private readonly FolderLock only;
    private readonly Database database; // only for the loop: every thread has its own
    private readonly TechLog log;
    private readonly Loop loop;
    private readonly CancellationTokenSource stop = new();
    private readonly Task work;
    private volatile bool broken;
    private RecordingsState seen = new([]);
    private bool isRead = true;

    private Session(DataFolder folder, Surroundings around, FolderLock only, Database database)
    {
        (Folder, this.around, this.only, this.database) = (folder, around, only, database);
        log = TechLog.Daily(folder.Logs, around.Clock);
        loop = new Loop(database, around, log, _ => { }) { StaysOpen = true };
        work = Task.Run(WorkAsync);
    }

    public DataFolder Folder { get; }

    /// <summary>UI-5, UI-11: refuses with the words for the user, and then the base has not changed.</summary>
    /// <param name="data">The value of CLIPFORGE_DATA (CMD-3).</param>
    public static Session Open(string? data, Surroundings? around = null)
    {
        around ??= new Surroundings();
        var folder = DataFolder.Given(data) ?? throw new RefusedException(NoFolder);
        var only = FolderLock.Take(folder, FolderLock.Window)
            ?? throw new RefusedException(FolderLock.Holder(folder) == FolderLock.Window ? AlreadyOpen : CommandWorks);
        try
        {
            if (new FileInfo(folder.Database) is not { Exists: true, Length: > 0 } && Restore.IsUnfinished(folder))
                throw new RefusedException(UnfinishedRestore);
            return new Session(folder, around, only, Database.Open(folder, around.Clock));
        }
        catch
        {
            only.Dispose();
            throw;
        }
    }

    /// <summary>For the screens, not on the thread of the window: reads through a connection of its own. One call at a time.</summary>
    public ScreenState Read()
    {
        try
        {
            using var read = Database.OpenToRead(Folder, around.Clock) ?? throw new RefusedException("базы нет");
            seen = RecordingsState.Read(read);
            isRead = true;
            return new(seen, Broken: broken);
        }
        catch (Exception e)
        {
            if (isRead) // once, not every second
                log.Write("the screen", e);
            isRead = false;
            return new(seen, Broken: true);
        }
    }

    /// <summary>There is something new in the queue: the loop looks at once and not in a minute.</summary>
    public void Wake() => loop.Wake();

    /// <summary>The exit, as CMD-5: the step is closed with its programs and goes on after the next start; not an attempt.</summary>
    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await work;
        log.Dispose();
        database.Dispose();
        only.Dispose();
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
