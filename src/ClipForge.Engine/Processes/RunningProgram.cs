using ClipForge.Engine.Logs;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Text;

namespace ClipForge.Engine.Processes;

/// <summary>
/// RUN-1: the only place that starts other programs. For a program that works and ends —
/// <see cref="RunAsync"/>; for a server — <see cref="Start"/> and dispose, which closes it.
/// </summary>
public sealed class RunningProgram : IAsyncDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    // How long a closed program may take to go away, and then how long its output is still read.
    private static readonly TimeSpan Tail = TimeSpan.FromSeconds(10);

    private static readonly Lock StartGate = new();

    private readonly Process process = new();
    private readonly ProgramStart start;
    private readonly TechLog? log;
    private readonly CancellationTokenSource stop;
    private readonly HangClock? clock;
    // Its own job inside the job of the application: also holds what outlived its direct parent.
    private SafeFileHandle? job;
    private long size;
    private volatile bool abandoned;

    private RunningProgram(ProgramStart start, TechLog? log, CancellationToken cancel)
    {
        this.start = start;
        this.log = log;
        KillOnCloseJob.Enter();

        var info = process.StartInfo;
        info.FileName = start.File;
        info.WorkingDirectory = start.WorkingFolder ?? "";
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;
        foreach (var argument in start.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in start.Environment)
        {
            info.Environment[name] = value;
        }

        StartWithPriority(process, start.OrdinaryPriority ? ProcessPriorityClass.Normal : ProcessPriorityClass.BelowNormal, start.HalfOfCores);
        start.BeforeJob?.Invoke();
        try
        {
            // shortcut: a child started before this line stays out of this job; StartedBy finds it while its parents
            // can be traced; to close the gap, start through CreateProcess with a list of jobs.
            job = KillOnCloseJob.CreateFor(process);
        }
        catch (Win32Exception e)
        {
            log?.Write("the job of the program", e); // it has already ended
        }

        process.StandardInput.Close();
        Id = process.Id;
        stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        clock = start.Hang is null ? null : new HangClock(start.Hang, TimeProvider.System);
        size = Size(start.Growing);
        log?.Write($"started {Path.GetFileName(start.File)}, process {Id}");
        Completion = Task.Run(WatchAsync);
    }

    public int Id { get; }

    /// <summary>
    /// Ends when the program has ended and its output is read. Fails only when a handler of
    /// output threw; the program is closed then too.
    /// </summary>
    public Task<ProgramResult> Completion { get; }

    /// <summary>Throws <see cref="Win32Exception"/> when the program cannot be started.</summary>
    public static RunningProgram Start(ProgramStart start, TechLog? log, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        return new RunningProgram(start, log, cancel);
    }

    /// <summary>A cancelled program is a result too, <see cref="ProgramEnd.Cancelled"/>, unless it was cancelled before the start.</summary>
    public static async Task<ProgramResult> RunAsync(ProgramStart start, TechLog? log, CancellationToken cancel = default)
    {
        await using var program = Start(start, log, cancel);
        return await program.Completion;
    }

    /// <summary>Closes the program with everything it started and waits until it is gone.</summary>
    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await ((Task)Completion).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        stop.Dispose();
        process.Dispose();
    }

    /// <summary>
    /// The priority and the cores are set on this process for a moment, and the program inherits them.
    /// Set after the start, they could miss the real Python: python.exe of an environment is a launcher.
    /// </summary>
    private static void StartWithPriority(Process process, ProcessPriorityClass wanted, bool halfOfCores)
    {
        lock (StartGate)
        {
            using var me = Process.GetCurrentProcess();
            var priority = me.PriorityClass;
            var cores = me.ProcessorAffinity;
            try
            {
                me.PriorityClass = wanted;
                if (halfOfCores)
                {
                    me.ProcessorAffinity = UpperHalf(cores);
                }

                process.Start();
            }
            finally
            {
                me.PriorityClass = priority;
                if (halfOfCores)
                {
                    me.ProcessorAffinity = cores;
                }
            }
        }
    }

    /// <summary>Not more than half, but at least one: the second half, as in the speed measurement: the first one is left to the user's programs.</summary>
    internal static nint UpperHalf(nint cores)
    {
        var left = (nuint)cores;
        var all = BitOperations.PopCount(left);
        for (var drop = Math.Min((all + 1) / 2, all - 1); drop > 0; drop--)
        {
            left &= left - 1; // drops the lowest core
        }

        return (nint)left;
    }

    private async Task<ProgramResult> WatchAsync()
    {
        var output = ReadAsync(process.StandardOutput, OnOutput);
        var errors = ReadAsync(process.StandardError, OnError);
        var exit = process.WaitForExitAsync(CancellationToken.None);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var card = start.Card?.WatchAsync(log, ended.Token);
        ProgramResult? closed = null;
        try
        {
            while (closed is null && !exit.IsCompleted)
            {
                List<Task> events = [exit, Task.Delay(Tick, stop.Token)];
                if (card is not null)
                {
                    events.Add(card);
                }

                // A reader that failed (a handler threw) must not leave the program unread and stuck.
                events.AddRange(new[] { output, errors }.Where(reader => !reader.IsCompletedSuccessfully));
                await Task.WhenAny(events);
                if (exit.IsCompleted || output.IsFaulted || errors.IsFaulted)
                {
                    break;
                }

                closed = stop.IsCancellationRequested ? new ProgramResult(ProgramEnd.Cancelled, null, "cancelled")
                    : card is { IsCompleted: true } ? new ProgramResult(ProgramEnd.CardStopped, null, await card)
                    : IsHung() ? new ProgramResult(ProgramEnd.Hung, null, "no sign of life for too long")
                    : null;
            }
        }
        finally
        {
            // Before the closing: a process that is being taken down cannot be opened.
            var tree = KillOnCloseJob.StartedBy(process);

            // Also after a normal end: the program may have left its own children behind.
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is Win32Exception or AggregateException)
            {
                log?.Write("closing the program", e); // a part of the tree was already ending
            }

            // Closing is only a request: Windows takes the processes down after it, and a child may take longer than its parent.
            if (!await GoneAsync(() => (job is not null && KillOnCloseJob.CloseRest(job)) || tree.Any(p => !p.WaitForExit(0)), exit, Task.Delay(Tail)))
            {
                log?.Write($"process {Id} was closed but does not go away, or something it started does not");
            }

            job?.Dispose();
            tree.ForEach(p => p.Dispose());

            await ended.CancelAsync();
        }

        var read = Task.WhenAll(output, errors);
        if (await Task.WhenAny(read, Task.Delay(Tail)) == read)
        {
            await read;
        }
        else
        {
            abandoned = true;
            log?.Write("the output is still open after the end; not read further");
        }

        var result = closed ?? new ProgramResult(ProgramEnd.Exited, process.ExitCode, $"exit code {process.ExitCode}");
        log?.Write($"ended {Path.GetFileName(start.File)}, process {Id}: {result.Reason}");
        return result;
    }

    /// <summary>False when something is still there at the limit; what went away at the very limit is gone.</summary>
    internal static async Task<bool> GoneAsync(Func<bool> closeRest, Task exit, Task limit)
    {
        bool left;
        while ((left = closeRest()) && !limit.IsCompleted)
        {
            await Task.Delay(10);
        }

        return await Task.WhenAny(exit, limit) == exit && !left;
    }

    private async Task ReadAsync(StreamReader reader, Action<string> take)
    {
        while (await reader.ReadLineAsync() is { } line && !abandoned)
        {
            take(line);
        }
    }

    private void OnOutput(string line)
    {
        if (StepProgress.Parse(line) is { } progress)
        {
            clock?.Alive();
            start.OnProgress?.Invoke(progress);
            return;
        }

        AnyLine(line);
        start.OnOutput?.Invoke(line);
    }

    private void OnError(string line)
    {
        AnyLine(line);
        start.OnError?.Invoke(line);
    }

    private void AnyLine(string line)
    {
        if (start.Hang is { ProgressOnly: false })
        {
            clock?.Alive();
        }

        log?.Write(start.ForLog?.Invoke(line) ?? line);
    }

    private bool IsHung()
    {
        if (clock is null)
        {
            return false;
        }

        if (start.Growing.Count > 0)
        {
            var now = Size(start.Growing);
            if (now > size)
            {
                clock.Alive();
            }

            size = now;
        }

        return clock.IsHung();
    }

    private static long Size(IReadOnlyList<string> paths)
    {
        long sum = 0;
        foreach (var path in paths)
        {
            try
            {
                // By name, one by one: the listing of a folder shows an old size of a file still being written.
                sum += Directory.Exists(path)
                    ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(SizeOfFile)
                    : SizeOfFile(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The folder is changing under our hands; the next look is in a second.
            }
        }

        return sum;
    }

    private static long SizeOfFile(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }
}
