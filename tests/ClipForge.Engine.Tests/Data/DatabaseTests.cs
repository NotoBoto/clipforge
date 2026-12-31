using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Tests.Data;

[TestClass]
public class DatabaseTests
{
    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    [TestMethod]
    public void Db1_SafeSettingsAreOn()
    {
        using var database = folder.Open();
        Assert.AreEqual("wal", database.Connection.Scalar<string>("PRAGMA journal_mode"));
        Assert.AreEqual(2L, database.Connection.Scalar<long>("PRAGMA synchronous")); // FULL
        Assert.ThrowsExactly<SqliteException>(() => database.Connection.Execute(
            "INSERT INTO recordings (id, channel_id, added_at) VALUES ('1', 'nobody', '')"));
    }

    [TestMethod]
    public void Db1_AFailedChangeLeavesNothing()
    {
        using var database = folder.OpenFilled();
        Assert.ThrowsExactly<Crash>(() => database.Write(_ =>
        {
            database.Connection.Execute("UPDATE recordings SET chat = 'yes'");
            throw new Crash();
        }));
        Assert.AreEqual(0L, TestFolder.Count(database, "recordings WHERE chat = 'yes'"));
    }

    [TestMethod]
    public void Db2_EmptyBaseGetsTheLastVersionAndOpensAgain()
    {
        using (var database = folder.OpenFilled())
            Assert.AreEqual(Database.Migrations.Count, Database.Version(database.Connection));
        using var again = folder.Open();
        Assert.AreEqual(1L, TestFolder.Count(again, "recordings"));
        Assert.IsEmpty(Backup.Copies(folder.Data)); // nothing was updated, so no copy
    }

    [TestMethod]
    public void Db2_AFailureInsideAFileKeepsTheFormerVersion()
    {
        folder.OpenFilled().Dispose();
        string[] broken = [.. Database.Migrations, "CREATE TABLE extra (x); INSERT INTO nowhere VALUES (1);"];
        Assert.ThrowsExactly<SqliteException>(() => Database.Open(folder.Data, folder.Clock, broken));

        using (var database = folder.Open())
        {
            Assert.AreEqual(Database.Migrations.Count, Database.Version(database.Connection));
            Assert.AreEqual(0L, TestFolder.Count(database, "sqlite_master WHERE name = 'extra'"));
        }

        Assert.HasCount(1, Backup.Copies(folder.Data)); // DB-7: a copy before the update
        string[] good = [.. Database.Migrations, "CREATE TABLE extra (x);"];
        using var updated = Database.Open(folder.Data, folder.Clock, good);
        Assert.AreEqual(good.Length, Database.Version(updated.Connection));
        Assert.AreEqual(1L, TestFolder.Count(updated, "recordings"));
    }

    [TestMethod]
    public void Db2_ABaseNewerThanTheProgramIsRefused()
    {
        using (var database = folder.Open())
            database.Connection.Execute("PRAGMA user_version=99");
        StringAssert.Contains(Assert.ThrowsExactly<RefusedException>(folder.Open).Message, "новее");
    }

    [TestMethod]
    public void Db2_AStrangeFileIsRefusedAndNotChanged()
    {
        File.WriteAllText(folder.Data.Database, new string('x', 5000));
        Assert.ThrowsExactly<RefusedException>(folder.Open);
        Assert.AreEqual(new string('x', 5000), File.ReadAllText(folder.Data.Database));

        File.Delete(folder.Data.Database);
        using (var other = Database.Connect(folder.Data.Database))
            other.Execute("CREATE TABLE foreign_table (x)");
        Assert.ThrowsExactly<RefusedException>(folder.Open);
    }

    [TestMethod]
    public void Db2_NoDataFolderNoBase()
    {
        var nowhere = new DataFolder(Path.Combine(folder.Data.Root, "nowhere"));
        Assert.ThrowsExactly<RefusedException>(() => Database.Open(nowhere));
        Assert.IsFalse(Directory.Exists(nowhere.Root));
    }

    [TestMethod]
    [DataRow("..")]
    [DataRow("1/2")]
    [DataRow("")]
    public void File1_ARecordingNumberIsOnlyDigits(string id)
    {
        Assert.ThrowsExactly<RefusedException>(() => folder.Data.Recording(id));
        using var database = folder.OpenFilled();
        Assert.ThrowsExactly<RefusedException>(() => Engine.Channels.Channel.AddRecording(database, "channel_one", id));
    }

    [TestMethod]
    public void File1_LayoutOfTheFolder()
    {
        var clip = Guid.NewGuid();
        string[] expected =
        [
            "clipforge.db", "backup", "tmp", $@"clips\{clip}.mp4", @"recordings\7\video.mp4", @"recordings\7\chat.txt",
            @"recordings\7\transcript.jsonl", @"recordings\7\alerts.json", @"recordings\7\alerts",
            @"recordings\7\answers.jsonl", $@"recordings\7\sheets\{clip}.json", $@"recordings\7\subs\{clip}.ass",
        ];
        var data = folder.Data;
        string[] real =
        [
            data.Database, data.Backups, data.Temp, data.Clip(clip), data.Video("7"), data.Chat("7"), data.Transcript("7"),
            data.Alerts("7"), data.AlertFrames("7"), data.Answers("7"), data.Sheet("7", clip), data.Subtitles("7", clip),
        ];
        CollectionAssert.AreEqual(expected, real.Select(data.Relative).ToArray());
    }

    /// <summary>Stage 3: the loop, the screen and the watching of Twitch each have a connection of their own.</summary>
    [TestMethod]
    public async Task Db1_ThreadsWithTheirOwnConnectionsLoseNothing()
    {
        folder.OpenFilled().Dispose();
        using var ended = new CancellationTokenSource();
        using var together = new Barrier(3);
        var writers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            using var database = folder.Open();
            together.SignalAndWait();
            for (var i = 0; i < 100; i++)
                database.Write(_ =>
                {
                    // Read, then write: with a late lock the other thread's change would be lost or refused.
                    var was = database.Connection.Scalar<long>("SELECT max(attempts) FROM steps");
                    database.Connection.Execute("UPDATE steps SET attempts = $n", ("$n", was + 1));
                    database.Connection.Execute("UPDATE recordings SET silent_chunks = $n", ("$n", was + 1));
                });
        })).ToArray();
        var reader = Task.Run(() =>
        {
            together.SignalAndWait();
            while (!ended.IsCancellationRequested)
            {
                using var database = Database.OpenToRead(folder.Data, folder.Clock)!;
                using var snapshot = database.Connection.BeginTransaction(deferred: true);
                var steps = database.Connection.Scalar<long>("SELECT max(attempts) FROM steps");
                Assert.AreEqual(steps, database.Connection.Scalar<long>("SELECT ifnull(max(silent_chunks), 0) FROM recordings"));
            }
        });
        await Task.WhenAll(writers);
        await ended.CancelAsync();
        await reader;
        using var after = folder.Open();
        Assert.AreEqual(200L, after.Connection.Scalar<long>("SELECT max(attempts) FROM steps"));
    }
}
