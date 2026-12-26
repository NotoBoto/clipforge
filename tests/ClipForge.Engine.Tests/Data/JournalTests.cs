using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Tests.Data;

[TestClass]
public class JournalTests
{
    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    [TestMethod]
    [DataRow("UPDATE journal SET reason = 'other'")]
    [DataRow("DELETE FROM journal")]
    [DataRow("INSERT OR REPLACE INTO journal (id, at, actor, event, reason) VALUES (1, 'x', 'User', 'x', 'other')")]
    [DataRow("INSERT INTO journal (id, at, actor, event, reason) VALUES (1, 'x', 'User', 'x', 'other') ON CONFLICT (id) DO UPDATE SET reason = 'other'")]
    public void Db6_RowsAreNeverChanged(string sql)
    {
        using var database = folder.OpenFilled();
        var before = Rows(database);
        Assert.IsNotEmpty(before);
        StringAssert.Contains(Assert.ThrowsExactly<SqliteException>(() => database.Connection.Execute(sql)).Message, "never");
        CollectionAssert.AreEqual(before, Rows(database));
    }

    [TestMethod]
    public void Db6_ARowOfEveryEventIsSavedWithItsChangeOrNotAtAll()
    {
        using var database = folder.OpenFilled();
        foreach (var what in Enum.GetValues<JournalEvent>())
        {
            var before = TestFolder.Count(database, "journal");
            Assert.ThrowsExactly<Crash>(() => database.Write(t =>
            {
                Journal.Write(t, folder.Clock, new JournalEntry(Actor.Program, what, "причина"));
                throw new Crash();
            }));
            Assert.AreEqual(before, TestFolder.Count(database, "journal"));
            database.Write(t => Journal.Write(t, folder.Clock, new JournalEntry(Actor.Program, what, "причина")));
            Assert.AreEqual(before + 1, TestFolder.Count(database, "journal"));
        }
    }

    private static List<string> Rows(Database database) => database.Connection.Query(
        "SELECT id || at || actor || event || reason || ifnull(details, '') FROM journal ORDER BY id", r => r.GetString(0));
}
