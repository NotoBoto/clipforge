using System.Text;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Tests.Data;

[TestClass]
public class ReadyFileTests
{
    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    private string Video => folder.Data.Video(TestFolder.Recording);
    private string Transcript => folder.Data.Transcript(TestFolder.Recording);

    /// <summary>A stand-in for a step; breaks at one of the four points of FILE-2.</summary>
    private void Speech(Database database, string text, int crashAt = 0)
    {
        void Point(int number)
        {
            if (number == crashAt)
                throw new Crash();
        }

        var step = TestFolder.Step(database, StepName.Speech);
        Steps.Begin(database, step, [Transcript]);
        File.WriteAllText(ReadyFile.Part(Transcript), text);
        Point(1); // written, not checked
        Assert.IsNull(ReadyFile.CheckJsonLines(ReadyFile.Part(Transcript)));
        Point(2); // checked, not renamed
        ReadyFile.Commit(Transcript, ReadyFile.CheckJsonLines);
        Point(3); // renamed, no mark
        database.Write(t => Steps.Complete(t, folder.Clock, step));
        Point(4); // marked
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public void File2_ABreakAtAnyPointThenARepeatGiveOneFileAndOneMark(int crashAt)
    {
        using (var database = folder.OpenFilled())
            Assert.ThrowsExactly<Crash>(() => Speech(database, "{\"n\": 1}\n", crashAt));

        using var again = folder.Open();
        Assert.AreEqual(crashAt >= 3, File.Exists(Transcript));
        Assert.AreEqual(crashAt == 4, TestFolder.State(again, StepName.Speech) == nameof(StepState.Done));
        if (crashAt < 4)
            Speech(again, "{\"n\": 2}\n");
        Assert.AreEqual(crashAt < 4 ? "{\"n\": 2}\n" : "{\"n\": 1}\n", File.ReadAllText(Transcript));
        CollectionAssert.AreEqual(new[] { Transcript }, Directory.GetFiles(Path.GetDirectoryName(Transcript)!));
        Assert.AreEqual(1L, TestFolder.Count(again, "steps WHERE name = 'Speech' AND state = 'Done'"));
    }

    /// <summary>A base returned to a copy from before the step, with the files of the step already on the disk.</summary>
    private Database Restored(params string[] files)
    {
        string copy;
        using (var database = folder.OpenFilled())
        {
            // The copy remembers that the steps had begun; the return must forget it.
            Steps.Begin(database, TestFolder.Step(database, StepName.Video), []);
            Steps.Begin(database, TestFolder.Step(database, StepName.Speech), []);
            copy = Backup.Make(database, Backup.Daily);
        }

        Directory.CreateDirectory(folder.Data.Recording(TestFolder.Recording));
        foreach (var file in files)
            File.WriteAllText(file, "stranger");
        Restore.Run(folder.Data, copy, folder.Clock);
        return folder.Open();
    }

    [TestMethod]
    public void File2_AWholeVideoIsTakenAsItIs()
    {
        using var database = Restored(Video);
        Assert.IsFalse(Steps.Begin(database, TestFolder.Step(database, StepName.Video), [Video], _ => null));
        Assert.AreEqual("stranger", File.ReadAllText(Video));
        // Nothing began: a crash before the mark must not turn the stranger's video into the step's own.
        Assert.AreEqual(0L, TestFolder.Count(database, "steps WHERE begun = 1"));
    }

    [TestMethod]
    public void File2_ADamagedVideoAndATranscriptArePutAside()
    {
        using var database = Restored(Video, Transcript);
        Assert.IsTrue(Steps.Begin(database, TestFolder.Step(database, StepName.Video), [Video], _ => "короче записи"));
        Assert.IsTrue(Steps.Begin(database, TestFolder.Step(database, StepName.Speech), [Transcript]));
        foreach (var file in (string[])[Video, Transcript])
        {
            Assert.IsFalse(File.Exists(file));
            Assert.AreEqual("stranger", File.ReadAllText(file + ".unknown-20261226-120000"));
        }
    }

    [TestMethod]
    public void File2_ACrashBetweenPuttingAsideAndTheRecordOverwritesNothing()
    {
        using var database = Restored(Transcript);
        var step = TestFolder.Step(database, StepName.Speech);
        // The base refuses the record that the step began, after the file has been put aside.
        database.Connection.Execute("CREATE TRIGGER crash BEFORE UPDATE ON steps BEGIN SELECT RAISE(ABORT, 'crash'); END");
        Assert.ThrowsExactly<Microsoft.Data.Sqlite.SqliteException>(() => Steps.Begin(database, step, [Transcript]));
        Assert.IsFalse(File.Exists(Transcript));
        database.Connection.Execute("DROP TRIGGER crash");

        File.WriteAllText(Transcript, "second stranger"); // the same second, so the same new name
        Speech(database, "{}\n");
        Assert.AreEqual("{}\n", File.ReadAllText(Transcript));
        Assert.AreEqual("stranger", File.ReadAllText(Transcript + ".unknown-20261226-120000"));
        Assert.AreEqual("second stranger", File.ReadAllText(Transcript + ".unknown-20261226-120000-2"));
    }

    [TestMethod]
    public void File4_AStrangeFolderKeepsItsContents()
    {
        var frames = folder.Data.AlertFrames(TestFolder.Recording);
        Directory.CreateDirectory(frames);
        File.WriteAllText(Path.Combine(frames, "1.jpg"), "stranger");
        using var database = folder.OpenFilled();
        Steps.Begin(database, TestFolder.Step(database, StepName.AlertWindows), [folder.Data.Alerts(TestFolder.Recording), frames]);
        Assert.IsFalse(Directory.Exists(frames));
        Assert.AreEqual("stranger", File.ReadAllText(Path.Combine(frames + ".unknown-20261226-120000", "1.jpg")));
    }

    [TestMethod]
    public void File2_AFolderAppearsWholeAndItsStepCanBeRepeated()
    {
        var frames = folder.Data.AlertFrames(TestFolder.Recording);
        using var database = folder.OpenFilled();
        var step = TestFolder.Step(database, StepName.AlertWindows);
        foreach (var name in (string[])["old.jpg", "new.jpg"])
        {
            Steps.Begin(database, step, [frames]);
            Directory.CreateDirectory(ReadyFile.Part(frames));
            File.WriteAllText(Path.Combine(ReadyFile.Part(frames), "torn.jpg"), "x"); // a crash here
            Steps.Begin(database, step, [frames]);
            Assert.IsFalse(Path.Exists(ReadyFile.Part(frames)));

            Directory.CreateDirectory(ReadyFile.Part(frames));
            File.WriteAllText(Path.Combine(ReadyFile.Part(frames), name), "x");
            ReadyFile.Commit(frames, _ => null);
            CollectionAssert.AreEqual(new[] { Path.Combine(frames, name) }, Directory.GetFiles(frames));
        }
    }

    /// <summary>An antivirus, an indexer or a copier opens what has just been written, or what is replaced.</summary>
    [TestMethod]
    [DataRow(false, false, FileShare.ReadWrite, typeof(IOException))]
    [DataRow(false, false, FileShare.Read, typeof(IOException))] // it does not even let the file be flushed
    [DataRow(false, true, FileShare.ReadWrite, typeof(UnauthorizedAccessException))]
    [DataRow(true, false, FileShare.ReadWrite, typeof(IOException))]
    [DataRow(true, true, FileShare.ReadWrite, typeof(IOException))]
    public void File2_AFileHeldForAMomentGetsItsName(bool isFolder, bool isFormer, FileShare share, Type error)
    {
        var path = Path.Combine(folder.Data.Root, isFolder ? "frames" : "x.json");
        string In(string name) => isFolder ? Path.Combine(name, "1.jpg") : name;
        var part = In(ReadyFile.Part(path));
        foreach (var (file, text) in new[] { (part, "new"), (In(path), "former") }.Take(isFormer ? 2 : 1))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        using var other = new FileStream(isFormer ? In(path) : part, FileMode.Open, FileAccess.Read, share);
        var thrown = Assert.Throws<SystemException>(() => ReadyFile.Commit(path, _ => null)); // for good: the error as it is
        Assert.AreEqual(error, thrown.GetType());
        Assert.AreEqual((isFormer, "new"), (File.Exists(In(path)), Read(part)));

        // Let go at the first refusal and not by time.
        var (here, refusals) = (Environment.CurrentManagedThreadId, 0);
        void LetGo(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (Environment.CurrentManagedThreadId != here)
                return;
            refusals++;
            other.Dispose();
        }

        AppDomain.CurrentDomain.FirstChanceException += LetGo;
        try
        {
            ReadyFile.Commit(path, _ => null);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= LetGo;
        }

        Assert.IsGreaterThan(0, refusals);
        Assert.AreEqual(("new", false), (Read(In(path)), Path.Exists(ReadyFile.Part(path))));

        static string Read(string file)
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return reader.ReadToEnd();
        }
    }

    [TestMethod]
    public void File4_AFinishedStepLeavesUnknownNeighboursAlone()
    {
        using var database = folder.OpenFilled();
        Directory.CreateDirectory(Path.GetDirectoryName(Transcript)!);
        var stranger = Path.Combine(Path.GetDirectoryName(Transcript)!, "notes.txt");
        File.WriteAllText(stranger, "stranger");
        Speech(database, "{}\n");
        Assert.AreEqual("stranger", File.ReadAllText(stranger));
    }

    [TestMethod]
    public void File2_TheUnfinishedNameKeepsItsExtension() =>
        Assert.AreEqual(@"a.b\video.part.mp4", ReadyFile.Part(@"a.b\video.mp4"));

    [TestMethod]
    [DataRow("{\"a\": 1}", true)]
    [DataRow("{\"a\": 1", false)]
    [DataRow("{\"a\": 1}{", false)]
    [DataRow("", false)]
    public void File3_JsonIsReadToTheEnd(string text, bool good) => Check(text, good, ReadyFile.CheckJson);

    [TestMethod]
    [DataRow("{\"a\": 1}\n{\"b\": 2}\n", true)]
    [DataRow("", true)]
    [DataRow("{\"a\": 1}\n{\"b\": ", false)]
    [DataRow("{\"a\": 1}\n\n{\"b\": 2}\n", false)]
    public void File3_JsonLinesAreReadToTheEnd(string text, bool good) => Check(text, good, ReadyFile.CheckJsonLines);

    [TestMethod]
    public void File3_BrokenLettersAreNotJsonLines()
    {
        var path = Path.Combine(folder.Data.Root, "x.jsonl");
        File.WriteAllBytes(path, [.. "{\"a\": \""u8, 0xFF, .. "\"}"u8]);
        Assert.IsNotNull(ReadyFile.CheckJsonLines(path));
    }

    /// <summary>A file that fails its check never gets the ready name, and the message does not quote it (LOG-2).</summary>
    private void Check(string text, bool good, Func<string, string?> check)
    {
        var path = Path.Combine(folder.Data.Root, "x.json");
        File.WriteAllText(ReadyFile.Part(path), text, new UTF8Encoding(false));
        if (good)
            ReadyFile.Commit(path, check);
        else
            Assert.DoesNotContain("\"a\"", Assert.ThrowsExactly<InvalidDataException>(() => ReadyFile.Commit(path, check)).Message);
        Assert.AreEqual(good, File.Exists(path));
    }
}
