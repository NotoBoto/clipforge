using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Tests.Data;

/// <summary>A data folder of one test, in the temporary folder of the system.</summary>
internal sealed class TestFolder(string? existing = null) : IDisposable
{
    public const string Recording = "1000000001";
    public const string Profile = """{"name": "channel_one", "selection_card": "Выдуманная карточка"}""";

    public static readonly SelectionSettings Settings = new("model.gguf", "v1", 20, 90, 10, """{"font": "x"}""");

    public DataFolder Data { get; } = new(existing ?? Directory.CreateTempSubdirectory("clipforge-test-").FullName);
    public TestClock Clock { get; } = new();

    public Database Open() => Database.Open(Data, Clock);

    /// <summary>A base with one channel and one recording in the queue.</summary>
    public Database OpenFilled()
    {
        var database = Open();
        Channel.Set(database, Engine.Channels.Profile.Parse(Profile));
        Channel.AddRecording(database, "channel_one", Recording);
        return database;
    }

    public static long Step(Database database, StepName name, string recording = Recording) => database.Connection.Scalar<long>(
        "SELECT id FROM steps WHERE recording_id = $r AND name = $n", ("$r", recording), ("$n", name.ToString()));

    public static string State(Database database, StepName name, string recording = Recording) => database.Connection.Scalar<string>(
        "SELECT state FROM steps WHERE recording_id = $r AND name = $n", ("$r", recording), ("$n", name.ToString()))!;

    public static void Complete(Database database, StepName name) =>
        database.Write(t => Steps.Complete(t, database.Clock, Step(database, name)));

    public static long Count(Database database, string from) => database.Connection.Scalar<long>($"SELECT count(*) FROM {from}");

    public static List<string> Events(Database database) =>
        database.Connection.Query("SELECT event FROM journal ORDER BY id", r => r.GetString(0));

    public static Candidate Clip(int place, double start = 100) =>
        new(place, start, start + 30, 80, "смешно", 90, "очень смешно", ChatBursts: """[{"at": 110}]""",
            Donations: """[{"at": 105}]""", Caption: "подпись");

    /// <summary>The files as a killed process leaves them: with a -wal that was never merged into the base.</summary>
    public void KillWhile(Action<Database> work, Func<Database>? open = null)
    {
        var kept = Directory.CreateTempSubdirectory("clipforge-test-").FullName;
        using (var database = (open ?? Open)())
        {
            work(database);
            foreach (var file in Directory.GetFiles(Data.Root, "clipforge.db*"))
                File.Copy(file, Path.Combine(kept, Path.GetFileName(file)));
        }

        foreach (var file in Directory.GetFiles(kept))
            File.Copy(file, Path.Combine(Data.Root, Path.GetFileName(file)), overwrite: true);
        Directory.Delete(kept, recursive: true);
        Assert.IsGreaterThan(0, new FileInfo(Data.Database + "-wal").Length);
    }

    public void Dispose()
    {
        for (var i = 0; ; i++)
            try
            {
                Directory.Delete(Data.Root, recursive: true);
                return;
            }
            catch (Exception e) when (i < 50 && e is IOException or UnauthorizedAccessException) // a closed window may still be at work in it on another thread
            {
                Thread.Sleep(20);
            }
    }
}

internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Time { get; set; } = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    /// <summary>How much passes between two looks at the clock.</summary>
    public TimeSpan Tick { get; set; }

    /// <summary>How far the clock of the PC is from the time that has really passed.</summary>
    public TimeSpan Wrong { get; set; }
    public override DateTimeOffset GetUtcNow() => (Time += Tick) + Wrong;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Time.Ticks;
    public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
    public override TimeZoneInfo LocalTimeZone => Zone;
}

/// <summary>Stands for a crash: nothing in the engine expects it.</summary>
internal sealed class Crash : Exception;
