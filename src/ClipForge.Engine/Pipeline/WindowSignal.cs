using System.Runtime.InteropServices;

namespace ClipForge.Engine.Pipeline;

/// <summary>
/// UI-5: a second start asks the open window to come forward. The name of the signal is written in the lock of the data
/// folder, so it belongs to that very folder, however its path is spelled.
/// </summary>
internal sealed class WindowSignal : IDisposable
{
    private readonly EventWaitHandle asked, shown;
    private RegisteredWaitHandle? listening;

    private WindowSignal(string id)
    {
        asked = new(false, EventResetMode.AutoReset, Asked(id));
        shown = new(false, EventResetMode.ManualReset, Shown(id));
        Holder = $"{FolderLock.Window} {Environment.ProcessId} {id}";
    }

    /// <summary>What to write in the lock.</summary>
    public string Holder { get; }

    /// <summary>Before the lock is taken: who reads the lock finds the signal. A request waits until somebody listens.</summary>
    public static WindowSignal Create() => new(Guid.NewGuid().ToString("N"));

    /// <param name="show">Called on another thread; answers with <see cref="Answer"/> when the window is there.</param>
    public void Listen(Action show) =>
        listening = ThreadPool.RegisterWaitForSingleObject(asked, (_, _) => show(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Answer()
    {
        try
        {
            shown.Set();
        }
        catch (ObjectDisposedException)
        {
            // The window has closed meanwhile: nobody is waiting for the answer.
        }
    }

    /// <summary>The second start: asks and waits a little. May be repeated.</summary>
    /// <param name="holder">What the lock says.</param>
    /// <param name="again">This holder has been asked already: its answer may have come between the requests.</param>
    /// <returns>True: the window has come forward.</returns>
    /// <exception cref="UnauthorizedAccessException">The window works with other rights of Windows.</exception>
    public static bool Ask(string holder, TimeSpan wait, bool again)
    {
        if (holder.Split(' ') is not [FolderLock.Window, var process, var id] || !int.TryParse(process, out var number)
            || !EventWaitHandle.TryOpenExisting(Asked(id), out var asked))
            return false;
        using (asked)
        {
            if (!EventWaitHandle.TryOpenExisting(Shown(id), out var shown))
                return false;
            using (shown)
            {
                _ = AllowSetForegroundWindow(number); // only who was started by the user may pass the foreground on
                if (!again)
                    shown.Reset(); // an answer to somebody else
                asked.Set();
                return shown.WaitOne(wait);
            }
        }
    }

    public void Dispose()
    {
        listening?.Unregister(null);
        asked.Dispose();
        shown.Dispose();
    }

    private static string Asked(string id) => $@"Local\ClipForge-{id}-asked";

    private static string Shown(string id) => $@"Local\ClipForge-{id}-shown";

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int process);
}
