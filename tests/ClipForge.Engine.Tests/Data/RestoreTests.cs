using ClipForge.Engine.Data;

namespace ClipForge.Engine.Tests.Data;

[TestClass]
public class RestoreTests
{
    private const string Later = "2000000002"; // a recording added after the copy
    private static readonly string[] Points =
    [
        "before clipforge.db", "after clipforge.db", "before clipforge.db-wal", "after clipforge.db-wal",
        "before clipforge.db-shm", "after clipforge.db-shm", "before clipforge.db.restore", "after clipforge.db.restore",
    ];

    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    public static IEnumerable<object[]> AllPoints => Points.Select(p => new object[] { p });

    /// <summary>A copy, then a later change that is only in the -wal of a killed process.</summary>
    private string CopyThenKill()
    {
        var copy = "";
        using (var database = folder.OpenFilled())
        {
            Steps.Begin(database, TestFolder.Step(database, StepName.Video), [folder.Data.Video(TestFolder.Recording)]);
            copy = Backup.Make(database, Backup.Daily);
        }

        folder.Clock.Time += TimeSpan.FromHours(1);
        folder.KillWhile(d => Engine.Channels.Channel.AddRecording(d, "channel_one", Later));
        return copy;
    }

    private void CheckRestored(string copy)
    {
        CollectionAssert.AreEqual(new[] { folder.Data.Database }, Directory.GetFiles(folder.Data.Root, "clipforge.db*"));
        var replaced = Directory.GetDirectories(folder.Data.Backups, "replaced-*").Single();
        Assert.HasCount(3, Directory.GetFiles(replaced)); // the base with its -wal and -shm
        using (var old = Database.Connect(Path.Combine(replaced, "clipforge.db")))
            Assert.AreEqual(2L, old.Scalar<long>("SELECT count(*) FROM recordings")); // the last change is there
        Assert.AreEqual(Database.CopyMark, Database.Mark(copy));
        Assert.HasCount(1, Backup.Copies(folder.Data)); // what was replaced is not one of the seven copies

        using var database = folder.Open();
        Assert.AreEqual(1L, TestFolder.Count(database, "recordings"));
        Assert.AreEqual(6L, TestFolder.Count(database, $"steps WHERE state = '{StepState.WaitsAfterRestore}' AND begun = 0"));
        CollectionAssert.AreEqual(new[] { "ProfileChanged", "Restored" }, TestFolder.Events(database));
        Assert.AreEqual(1L, TestFolder.Count(database, "journal WHERE event = 'Restored' AND actor = 'User'"));
    }

    [TestMethod]
    public void Db8_AfterAKillTheReplacedBaseKeepsItsLastChange()
    {
        var copy = CopyThenKill();
        var seen = new List<string>();
        Restore.Run(folder.Data, copy, folder.Clock, seen.Add);
        CollectionAssert.AreEqual(Points, seen); // the order itself, and that the next test covers every rename
        CheckRestored(copy);
    }

    [TestMethod]
    [DynamicData(nameof(AllPoints))]
    public void Db8_ACrashAroundAnyRenameThenARepeat(string crashAt)
    {
        var copy = CopyThenKill();
        Assert.ThrowsExactly<Crash>(() => Restore.Run(folder.Data, copy, folder.Clock, point =>
        {
            if (point == crashAt)
                throw new Crash();
        }));

        var before = Files();
        if (crashAt == Points[^1])
        {
            CheckRestored(copy); // the last rename is done: nothing is left to repeat
            return;
        }

        if (crashAt != Points[0]) // the base is still in place before the first one
        {
            StringAssert.Contains(Assert.ThrowsExactly<RefusedException>(folder.Open).Message, "повторите restore");
            CollectionAssert.AreEqual(before, Files());
        }

        folder.Clock.Time += TimeSpan.FromHours(1);
        Restore.Run(folder.Data, copy, folder.Clock);
        CheckRestored(copy);
    }

    [TestMethod]
    [DataRow("copy")]
    [DataRow("replaced")]
    [DataRow("-journal")]
    [DataRow("-wal")]
    [DataRow(".restore")]
    [DataRow("empty base")]
    public void Db8_NoEmptyBaseNextToTracesOfOne(string trace)
    {
        switch (trace)
        {
            case "copy" or "empty base":
                using (var database = folder.Open())
                    Backup.Make(database, Backup.Daily);
                File.Delete(folder.Data.Database);
                if (trace == "empty base")
                    File.WriteAllText(folder.Data.Database, "");
                break;
            case "replaced":
                Directory.CreateDirectory(Path.Combine(folder.Data.Backups, "replaced-20261226-120000"));
                break;
            default:
                File.WriteAllText(folder.Data.Database + trace, "x");
                break;
        }

        var before = Files();
        Assert.ThrowsExactly<RefusedException>(folder.Open);
        CollectionAssert.AreEqual(before, Files());
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("not a base")]
    [DataRow("not a copy")]
    [DataRow("damaged")]
    [DataRow("newer")]
    public void Db8_ABadCopyIsRefusedAndNothingChanges(string bad)
    {
        var copy = CopyThenKill();
        switch (bad)
        {
            case "missing":
                File.Delete(copy);
                break;
            case "not a base":
                File.WriteAllText(copy, "text");
                break;
            case "damaged":
                using (var file = File.OpenWrite(copy))
                {
                    file.Position = 4096;
                    file.Write(new byte[(int)file.Length - 4096]);
                }

                break;
            default:
                using (var connection = Database.Connect(copy))
                    connection.Execute(bad == "newer" ? "PRAGMA user_version=99" : $"PRAGMA application_id={Database.BaseMark}");
                break;
        }

        var before = Files();
        Assert.ThrowsExactly<RefusedException>(() => Restore.Run(folder.Data, copy, folder.Clock));
        CollectionAssert.AreEqual(before, Files());
    }

    [TestMethod]
    public void Db8_ABusyBaseIsRefusedAndNothingChanges()
    {
        using var database = folder.OpenFilled();
        var copy = Backup.Make(database, Backup.Daily);
        var before = Directory.GetFileSystemEntries(folder.Data.Root, "*", SearchOption.AllDirectories);
        StringAssert.Contains(Assert.ThrowsExactly<RefusedException>(() => Restore.Run(folder.Data, copy, folder.Clock)).Message, "занята");
        CollectionAssert.AreEqual(before, Directory.GetFileSystemEntries(folder.Data.Root, "*", SearchOption.AllDirectories));
    }

    [TestMethod]
    public void Db8_ACopyPutInPlaceByHandIsNotOpened()
    {
        var copy = CopyThenKill(); // the -wal of the former base stays next to it
        File.Copy(copy, folder.Data.Database, overwrite: true);
        var before = Files();
        StringAssert.Contains(Assert.ThrowsExactly<RefusedException>(folder.Open).Message, "restore");
        CollectionAssert.AreEqual(before, Files());

        Restore.Run(folder.Data, copy, folder.Clock);
        using var database = folder.Open();
        Assert.AreEqual(1L, TestFolder.Count(database, "recordings"));
    }

    [TestMethod]
    public void Db8_LeftoversOfABrokenPreparationAreNotPlayedIntoTheNewBase()
    {
        var copy = CopyThenKill();
        var ready = folder.Data.Database + ".restore";
        foreach (var suffix in (string[])["", "-wal", "-shm"])
            File.WriteAllText(ready + suffix, "rubbish");
        LeaveJournal(Path.Combine(folder.Data.Root, "other.db"), ready + "-journal");
        Restore.Run(folder.Data, copy, folder.Clock);
        CheckRestored(copy);
    }

    /// <summary>The place of the new file is cleared first, so a copy lying there would be lost.</summary>
    [TestMethod]
    [DataRow("")]
    [DataRow("-wal")]
    public void Db8_ACopyInThePlaceOfTheNewFileIsRefusedAndStays(string suffix)
    {
        var copy = CopyThenKill();
        var place = folder.Data.Database + ".restore" + suffix;
        File.Move(copy, place);
        var before = Files();
        foreach (var name in new[] { place, place.ToUpperInvariant() })
            StringAssert.Contains(Assert.ThrowsExactly<RefusedException>(() => Restore.Run(folder.Data, name, folder.Clock)).Message, "переименуйте");
        CollectionAssert.AreEqual(before, Files());
    }

    [TestMethod]
    public void Db8_AHeldNewFileIsRefusedAndNothingChanges()
    {
        var copy = CopyThenKill();
        var before = Files();
        using (new FileStream(folder.Data.Database + ".restore", FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            StringAssert.Contains(Assert.ThrowsExactly<RefusedException>(() => Restore.Run(folder.Data, copy, folder.Clock)).Message,
                "не записать clipforge.db.restore");
        File.Delete(folder.Data.Database + ".restore");
        CollectionAssert.AreEqual(before, Files());
        Restore.Run(folder.Data, copy, folder.Clock);
        CheckRestored(copy);
    }

    [TestMethod]
    public void Db8_NoFolderForTheReplacedBaseIsRefusedAndItStays()
    {
        var copy = CopyThenKill();
        var moved = Path.Combine(folder.Data.Root, "copy.db");
        File.Move(copy, moved);
        Directory.Delete(folder.Data.Backups);
        File.WriteAllText(folder.Data.Backups, "a file where the folder must be");
        StringAssert.Contains(Assert.ThrowsExactly<RefusedException>(() => Restore.Run(folder.Data, moved, folder.Clock)).Message,
            "не создать папку");
        using (var database = folder.Open())
            Assert.AreEqual(2L, TestFolder.Count(database, "recordings")); // whole, with the last change

        File.Delete(folder.Data.Backups);
        Restore.Run(folder.Data, moved, folder.Clock);
        using var restored = folder.Open();
        Assert.AreEqual(1L, TestFolder.Count(restored, "recordings"));
    }

    /// <summary>A real journal of an unfinished change: SQLite rolls it back into whatever base lies next to it.</summary>
    private static void LeaveJournal(string other, string journal)
    {
        using var connection = Database.Connect(other);
        connection.Execute("""
            CREATE TABLE t (x);
            WITH n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 500) INSERT INTO t SELECT randomblob(1000) FROM n;
            PRAGMA cache_size=1;
            """);
        using var transaction = connection.BeginTransaction();
        connection.Execute("UPDATE t SET x = randomblob(1000)");
        File.Copy(other + "-journal", journal);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("before clipforge.db-journal")]
    [DataRow("after clipforge.db-journal")]
    public void Db8_TheJournalOfTheReplacedBaseGoesWithIt(string crashAt)
    {
        string copy;
        using (var database = folder.OpenFilled())
            copy = Backup.Make(database, Backup.Daily);
        var journal = folder.Data.Database + "-journal";
        LeaveJournal(Path.Combine(folder.Data.Root, "other.db"), journal);
        var kept = File.ReadAllBytes(journal);

        if (crashAt != "")
        {
            Assert.ThrowsExactly<Crash>(() => Restore.Run(folder.Data, copy, folder.Clock, point =>
            {
                if (point == crashAt)
                    throw new Crash();
            }));
            Assert.ThrowsExactly<RefusedException>(folder.Open);
        }

        Restore.Run(folder.Data, copy, folder.Clock);
        var replaced = Directory.GetDirectories(folder.Data.Backups, "replaced-*").Single();
        CollectionAssert.AreEqual(kept, File.ReadAllBytes(Path.Combine(replaced, "clipforge.db-journal")));
        Assert.IsTrue(File.Exists(Path.Combine(replaced, "clipforge.db")));
        using var restored = folder.Open();
        Assert.AreEqual("ok", restored.Connection.Scalar<string>("PRAGMA integrity_check"));
        Assert.AreEqual(1L, TestFolder.Count(restored, "recordings"));
    }

    [TestMethod]
    public void Db8_TheWalOfAnotherBaseDoesNotOverwriteTheOneReplacedBefore()
    {
        var copy = CopyThenKill();
        Restore.Run(folder.Data, copy, folder.Clock);
        var first = Directory.GetDirectories(folder.Data.Backups, "replaced-*").Single();
        var kept = File.ReadAllBytes(Path.Combine(first, "clipforge.db-wal"));

        File.Delete(folder.Data.Database);
        File.WriteAllText(folder.Data.Database + "-wal", "another");
        Restore.Run(folder.Data, copy, folder.Clock);
        CollectionAssert.AreEqual(kept, File.ReadAllBytes(Path.Combine(first, "clipforge.db-wal")));
        Assert.HasCount(2, Directory.GetDirectories(folder.Data.Backups, "replaced-*"));
    }

    [TestMethod]
    public void Db8_FinishedAndCancelledStaysAsItWas()
    {
        string copy;
        using (var database = folder.OpenFilled())
        {
            Engine.Channels.Channel.AddRecording(database, "channel_one", Later);
            foreach (var step in Enum.GetValues<StepName>().Where(s => s <= StepName.AlertTexts))
                TestFolder.Complete(database, step);
            SelectionResult.Save(database, TestFolder.Step(database, StepName.Selection), [], TestFolder.Settings, "ничего не нашлось");
            database.Connection.Execute($"UPDATE steps SET state = 'Cancelled' WHERE recording_id = '{Later}'");
            copy = Backup.Make(database, Backup.Daily);
        }

        Restore.Run(folder.Data, copy, folder.Clock);
        using var restored = folder.Open();
        Assert.AreEqual(0L, TestFolder.Count(restored, $"steps WHERE state = '{StepState.WaitsAfterRestore}'"));
        Assert.AreEqual(6L, TestFolder.Count(restored, "steps WHERE state = 'Done'"));
    }

    /// <summary>Every file with its contents: "nothing changed" means exactly that.</summary>
    private List<string> Files() =>
    [
        .. Directory.GetFiles(folder.Data.Root, "*", SearchOption.AllDirectories).Order()
            .Select(f => f + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))),
    ];
}
