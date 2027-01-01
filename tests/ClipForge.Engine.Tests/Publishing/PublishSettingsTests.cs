using System.Globalization;
using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;

namespace ClipForge.Engine.Tests.Publishing;

/// <summary>PSET, TIME and TEXT of docs/PUBLISH_SPEC.md: without the network.</summary>
[TestClass]
public class PublishSettingsTests
{
    private static readonly PublishSettings Default = new(true, "a1", 4, 120, 10, 22, "", "", null);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(3), "test", "test");

    [TestMethod]
    public void Pset1_OffTillTheUserTurnsItOn()
    {
        using var bench = new PublishBench(isOn: false);
        Assert.AreEqual(Default with { On = false, Account = null }, PublishSettings.Read(bench.Base.Connection));
        Assert.ThrowsExactly<RefusedException>(() => bench.Set(s => s with { On = true })); // no account
        bench.Accept(0);
        Assert.IsNull(bench.Of(0));
    }

    [TestMethod]
    [DataRow(0, 120, 10, 22)]
    [DataRow(16, 120, 10, 22)]
    [DataRow(4, 0, 10, 22)]
    [DataRow(4, 1441, 10, 22)]
    [DataRow(4, 120, 22, 22)]
    [DataRow(4, 120, 10, 25)]
    [DataRow(4, 120, -1, 22)]
    public void Pset5_WrongNumbersAreNotSaved(int perDay, int gap, int from, int to)
    {
        using var bench = new PublishBench();
        var before = PublishSettings.Read(bench.Base.Connection);
        Assert.ThrowsExactly<RefusedException>(() => bench.Set(s => s with { PerDay = perDay, GapMinutes = gap, FromHour = from, ToHour = to }));
        Assert.AreEqual(before, PublishSettings.Read(bench.Base.Connection));
    }

    /// <summary>Times of day in UTC+3; "1." is the next day.</summary>
    [TestMethod]
    [DataRow("12:00", "", "12:00")]
    [DataRow("09:59", "", "10:00")]
    [DataRow("21:44", "", "21:44")]
    [DataRow("21:45", "", "1.10:00")] // TIME-3
    [DataRow("12:00", "11:00", "13:00")] // TIME-2
    [DataRow("21:00", "20:00", "1.10:00")]
    [DataRow("20:00", "10:00 12:00 14:00 16:00", "1.10:00")] // TIME-1
    [DataRow("20:00", "10:00 12:00 14:00", "20:00")]
    public void Time1_TheNextOneKeepsTheLimitTheGapAndTheHours(string now, string gone, string next) =>
        Assert.AreEqual(At(next), Next(Default, now, [.. gone.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => (At(t), At(t)))]));

    /// <summary>The PC was off for days: they go one by one, not all at once.</summary>
    [TestMethod]
    public void Time2_NoVolleyAfterTheProgramWasClosed()
    {
        List<(DateTimeOffset Sent, DateTimeOffset)> gone = [];
        var now = At("12:00");
        for (var i = 0; i < 6; i++)
            gone.Add((now = Schedule.Next(Default, gone, now, Zone), now));
        CollectionAssert.AreEqual(new[] { "12:00", "14:00", "16:00", "18:00", "1.10:00", "1.12:00" }.Select(At).ToArray(), gone.Select(g => g.Sent).ToArray());
    }

    [TestMethod]
    public void Time1_OneSeenAfterMidnightTakesAPlaceOnBothDays()
    {
        var settings = Default with { PerDay = 1, FromHour = 0, ToHour = 24, GapMinutes = 1 };
        Assert.AreEqual(At("2.00:00"), Next(settings, "1.00:10", (At("23:44"), At("1.00:01"))));
        Assert.AreEqual(At("1.00:10"), Next(settings, "1.00:10", (At("23:44"), At("23:46"))));
    }

    /// <summary>TikTok counts 24 hours, not days.</summary>
    [TestMethod]
    public void Time1_NotMoreThanFifteenInAnyTwentyFourHours()
    {
        var settings = Default with { PerDay = 15, FromHour = 0, ToHour = 24, GapMinutes = 1 };
        Assert.AreEqual(At("1.20:00"), Next(settings, "1.01:00", [.. Enumerable.Range(0, 15).Select(n => At("20:00").AddMinutes(n)).Select(t => (t, t))]));
    }

    [TestMethod]
    [DataRow("", "подпись", "", "подпись")]
    [DataRow("до", "подпись", "после", "до\nподпись\nпосле")]
    [DataRow("до", "", "после", "до\nпосле")]
    [DataRow("", "", "#один #два\r\n\r\n@кто-то", "#один #два\n\n@кто-то")]
    [DataRow("  \n", "", "", "")]
    [DataRow("до  два", "подпись", " \n", "до  два\nподпись")]
    public void Text2_TheWholeText(string before, string caption, string after, string whole) =>
        Assert.AreEqual(whole, (Default with { Before = before, After = after }).Text(caption));

    [TestMethod]
    public void Text1_ALongOwnTextIsWarnedAboutAndAnImpossibleOneIsNotSaved()
    {
        Assert.IsNull((Default with { After = new string('я', 2050) }).Warning);
        Assert.Contains("149", (Default with { After = new string('я', 2051) }).Warning!);
        using var bench = new PublishBench();
        bench.Set(s => s with { Before = new string('я', 1100), After = new string('я', 1099) });
        Assert.ThrowsExactly<RefusedException>(() => bench.Set(s => s with { After = new string('я', 1100) }));
    }

    private static DateTimeOffset Next(PublishSettings settings, string now, params (DateTimeOffset, DateTimeOffset)[] gone) => Schedule.Next(settings, gone, At(now), Zone);

    private static DateTimeOffset At(string time) => new DateTimeOffset(2027, 1, 5, 0, 0, 0, Zone.BaseUtcOffset) + TimeSpan.Parse(time, CultureInfo.InvariantCulture);
}
