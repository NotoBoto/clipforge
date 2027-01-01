namespace ClipForge.Engine.Processes;

/// <summary>What to start and how to watch it (RUN-1…RUN-5, GPU-2).</summary>
public sealed record ProgramStart(string File, IReadOnlyList<string> Arguments)
{
    public string? WorkingFolder { get; init; }

    /// <summary>Added to the environment of the application.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>RUN-3. Null: the caller limits the program itself (llama-server).</summary>
    public HangLimit? Hang { get; init; }

    /// <summary>Files and folders whose growth is a sign of life; they may not exist yet.</summary>
    public IReadOnlyList<string> Growing { get; init; } = [];

    /// <summary>RUN-5: a step on the processor takes half of the logical cores.</summary>
    public bool HalfOfCores { get; init; }

    /// <summary>GPU-3: only for the question to the video card; at a low priority a busy processor makes it look silent.</summary>
    public bool OrdinaryPriority { get; init; }

    /// <summary>GPU-2: a step on the video card; the program is closed when the guard says so.</summary>
    public CardGuard? Card { get; init; }

    /// <summary>RUN-4: called for every progress line. Progress lines do not go to the log.</summary>
    public Action<StepProgress>? OnProgress { get; init; }

    /// <summary>Every other line of stdout, as it is, NOT filtered (LOG-2). Called one line at a time.</summary>
    public Action<string>? OnOutput { get; init; }

    /// <summary>Every line of stderr, as it is, NOT filtered (LOG-2). Called one line at a time.</summary>
    public Action<string>? OnError { get; init; }

    /// <summary>LOG-2: what the log gets instead of a line of either stream. Null: the line itself, through the filter of addresses.</summary>
    public Func<string, string>? ForLog { get; init; }

    /// <summary>Only for the tests: the program already works, but is not in its job yet.</summary>
    internal Action? BeforeJob { get; init; }

    /// <summary>
    /// A step of <c>clipforge_worker</c> (docs/ARCHITECTURE.md, section 4).
    /// <paramref name="workerFolder"/> is <c>worker\</c>; <paramref name="jobFile"/> is a full path.
    /// </summary>
    public static ProgramStart Python(string python, string workerFolder, string step, string jobFile, string module = "clipforge_worker") =>
        new(python, ["-m", module, step, jobFile])
        {
            WorkingFolder = workerFolder,
            Environment = new Dictionary<string, string> { ["PYTHONUTF8"] = "1" },
            Hang = HangLimit.Python,
        };
}

public enum ProgramEnd
{
    /// <summary>Ended by itself, with any exit code.</summary>
    Exited,

    /// <summary>Closed: no sign of life for too long. A failed attempt.</summary>
    Hung,

    /// <summary>Closed by the guard of the video card. Not an attempt (STEP-3, GPU-4).</summary>
    CardStopped,

    /// <summary>Closed on request.</summary>
    Cancelled,
}

/// <param name="ExitCode">Null unless the program ended by itself.</param>
/// <param name="Reason">Our own words and numbers, safe for the log and for "status".</param>
public sealed record ProgramResult(ProgramEnd End, int? ExitCode, string Reason)
{
    public bool Succeeded => End == ProgramEnd.Exited && ExitCode == 0;
}
