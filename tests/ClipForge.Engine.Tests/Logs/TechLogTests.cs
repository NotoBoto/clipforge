using ClipForge.Engine.Logs;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Logs;

[TestClass]
public sealed class TechLogTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("clipforge-test-").FullName;
    private readonly ManualTime time = new();

    private string Logs => Path.Combine(root, "logs");

    public void Dispose() => Directory.Delete(root, recursive: true);

    [TestMethod]
    public void Log1_OneFileADayAndOneForEveryStartOfAStep()
    {
        using (var log = TechLog.Daily(Logs, time))
        {
            log.Write("one");
            time.Add(TimeSpan.FromDays(1));
            log.Write("two");
        }

        using (var step = TechLog.ForStep(Logs, "speech", time))
        {
            step.Write("three");
            time.Add(TimeSpan.FromDays(1));
            step.Write("four");
        }

        CollectionAssert.AreEqual(
            new[] { "2026-12-26.log", "2026-12-27-120000-000-speech.log", "2026-12-27.log" },
            Directory.GetFiles(Logs).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        Assert.HasCount(2, File.ReadAllLines(Path.Combine(Logs, "2026-12-27-120000-000-speech.log")));
    }

    [TestMethod]
    public void Log1_OnlyOldLogsInTheFolderItselfAreDeleted()
    {
        var old = Touch("logs/old.log", days: 15);
        string[] kept =
        [
            Touch("logs/new.log", days: 13),
            Touch("logs/other.txt", days: 15),
            Touch("logs/inner/old.log", days: 15),
            Touch("old.log", days: 15),
            Touch("recordings/video.mp4", days: 400),
        ];
        TechLog.DeleteOld(Logs, time);
        Assert.IsFalse(File.Exists(old));
        foreach (var file in kept)
        {
            Assert.IsTrue(File.Exists(file), file);
        }
    }

    [TestMethod]
    public void Log1_NoFolderAndABusyFileAreNotErrors()
    {
        TechLog.DeleteOld(Logs, time);
        var busy = Touch("logs/busy.log", days: 15);
        var old = Touch("logs/old.log", days: 15);
        using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            TechLog.DeleteOld(Logs, time);
        }

        Assert.IsTrue(File.Exists(busy));
        Assert.IsFalse(File.Exists(old));
    }

    [TestMethod]
    public void Log1_LogThatCannotBeWrittenDoesNotStopTheWork()
    {
        File.WriteAllText(Logs, "a file where the folder should be");
        using var log = TechLog.Daily(Logs, time);
        log.Write("one");
    }

    [TestMethod]
    public void Log2_ExceptionIsWrittenWithoutItsText()
    {
        using (var log = TechLog.Daily(Logs, time))
        {
            try
            {
                Fail();
            }
            catch (InvalidOperationException e)
            {
                log.Write("step", e);
            }
        }

        var text = File.ReadAllText(Directory.GetFiles(Logs).Single());
        Assert.Contains("InvalidOperationException in TechLogTests.Fail, line ", text);
        Assert.Contains("FormatException", text);
        Assert.DoesNotContain("bait", text);
    }

    [TestMethod]
    [DataRow("GET https://usher.example/vod/v2/123.m3u8?sig=bait&token=%7Bbait%7D done", "GET <address> done")]
    [DataRow("open 'https://example.com/bait' failed", "open '<address>' failed")]
    [DataRow("""{"url":"https://example.com/bait","n":1}""", """{"url":"<address>","n":1}""")]
    [DataRow("next=https%3A%2F%2Fexample.com%2Fbait end", "next=<address> end")]
    [DataRow("/vod/123.m3u8?sig=bait&token=bait end", "/vod/123.m3u8?sig=<hidden> end")]
    [DataRow("""{"value":1,"signature":"bait \" bait","n":2}""", """{"value":1,"signature":<hidden>,"n":2}""")]
    [DataRow("""{"n":1,"videoPlaybackAccessToken": {"value": "bait", "signature": "bait"}}""", """{"n":1,"videoPlaybackAccessToken": <hidden>""")]
    [DataRow("""tokens: 5, "token": ["bait", "bait"]""", """tokens: 5, "token": <hidden>""")]
    [DataRow("access_token: bait end", "access_token: <hidden> end")]
    [DataRow("nauthsig%3Dbait end", "nauthsig%3D<hidden> end")]
    [DataRow("Authorization: Bearer bait bait", "Authorization: <hidden>")]
    [DataRow(@"C:\data\design\a.mp4: 12 of 340, 1:02:03", @"C:\data\design\a.mp4: 12 of 340, 1:02:03")]
    public void Log2_AddressesAreTakenOut(string line, string clean)
    {
        using (var log = TechLog.Daily(Logs, time))
        {
            log.Write(line);
        }

        Assert.AreEqual($"12:00:00.000 {clean}", File.ReadAllLines(Directory.GetFiles(Logs).Single()).Single());
    }

    private static void Fail() => throw new InvalidOperationException("bait", new FormatException("bait"));

    private string Touch(string name, int days)
    {
        var file = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");
        File.SetLastWriteTimeUtc(file, time.GetUtcNow().UtcDateTime.AddDays(-days));
        return file;
    }
}
