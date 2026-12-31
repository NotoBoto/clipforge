using ClipForge.Engine.Data;

namespace ClipForge.Engine.Tests.Data;

[TestClass]
public class BackupTests
{
    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    [TestMethod]
    public void Db7_OneCopyADayAndTheEighthPushesOutTheFirst()
    {
        using var database = folder.OpenFilled();
        Backup.MakeDaily(database);
        folder.Clock.Time += TimeSpan.FromHours(1);
        Backup.MakeDaily(database);
        var first = Backup.Copies(folder.Data).Single();
        string[] strangers = ["mine.db", "clipforge-20200101-000000-mine.db"];
        foreach (var name in strangers)
            File.WriteAllText(Path.Combine(folder.Data.Backups, name), "x");
        var replaced = Directory.CreateDirectory(Path.Combine(folder.Data.Backups, "replaced-20200101-000000")).FullName;

        for (var day = 0; day < 7; day++)
        {
            folder.Clock.Time += TimeSpan.FromDays(1);
            Backup.MakeDaily(database);
        }

        Assert.HasCount(7, Backup.Copies(folder.Data));
        Assert.IsFalse(File.Exists(first));
        foreach (var name in strangers) // FILE-4, DB-8: not ours to delete
            Assert.IsTrue(File.Exists(Path.Combine(folder.Data.Backups, name)));
        Assert.IsTrue(Directory.Exists(replaced));
    }

    [TestMethod]
    public void Db7_AnUpdateThatAlwaysFailsKeepsTheDailyCopies()
    {
        using (var database = folder.OpenFilled())
            for (var day = 0; day < 7; day++, folder.Clock.Time += TimeSpan.FromDays(1))
                Backup.MakeDaily(database);
        string[] broken = [.. Database.Migrations, "INSERT INTO nowhere VALUES (1);"];
        for (var start = 0; start < 8; start++, folder.Clock.Time += TimeSpan.FromMinutes(1))
            Assert.ThrowsExactly<Microsoft.Data.Sqlite.SqliteException>(() => Database.Open(folder.Data, folder.Clock, broken));

        var copies = Backup.Copies(folder.Data);
        Assert.HasCount(7, copies);
        Assert.AreEqual(6, copies.Count(c => c.Contains("daily")));
        StringAssert.Contains(copies[^1], $"20270102-120700-upgrade-v{Database.Migrations.Count}"); // the freshest one
    }

    [TestMethod]
    public void Db7_ANewCopyStaysWhenTheClockWentBack()
    {
        using var database = folder.OpenFilled();
        for (var day = 0; day < 7; day++, folder.Clock.Time += TimeSpan.FromDays(1))
            Backup.MakeDaily(database);
        folder.Clock.Time = folder.Clock.Time.AddYears(-1);
        Assert.IsTrue(File.Exists(Backup.Make(database, Backup.Daily)));
        Assert.HasCount(7, Backup.Copies(folder.Data));
    }

    [TestMethod]
    public void Db7_ACopyIsMarkedAndIsOneFile()
    {
        using var database = folder.OpenFilled();
        var path = Backup.Make(database, Backup.Daily);
        Assert.AreEqual(Database.CopyMark, Database.Mark(path));
        CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(folder.Data.Backups));
        using var copy = Database.Connect(path);
        Assert.AreEqual(1L, copy.Scalar<long>("SELECT count(*) FROM recordings"));
        Assert.AreEqual("delete", copy.Scalar<string>("PRAGMA journal_mode"));
    }

    [TestMethod]
    public void Db7_ACopyMadeWhileTheBaseIsWrittenIsWhole()
    {
        using var database = folder.OpenFilled();
        using var stop = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        var writing = Task.Run(() =>
        {
            // Two tables change together: a torn copy would show different numbers.
            using var other = Database.Connect(folder.Data.Database);
            while (!stop.IsCancellationRequested)
            {
                using var transaction = other.BeginTransaction();
                other.Execute("UPDATE steps SET attempts = attempts + 1");
                other.Execute("UPDATE recordings SET silent_chunks = ifnull(silent_chunks, 0) + 1");
                transaction.Commit();
                started.Set();
            }
        });
        try
        {
            Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(30)));
            for (var i = 0; i < 5; i++)
            {
                using var copy = Database.Connect(Backup.Make(database, Backup.Daily));
                Assert.AreEqual("ok", copy.Scalar<string>("PRAGMA integrity_check"));
                Assert.AreEqual(0L, copy.Scalar<long>(
                    "SELECT count(*) FROM steps s JOIN recordings r ON r.id = s.recording_id WHERE s.attempts <> r.silent_chunks"));
            }
        }
        finally
        {
            stop.Cancel();
            writing.Wait();
        }
    }
}
