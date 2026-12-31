using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Screens;

[TestClass]
public class ClipLengthTests
{
    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    private static void Add(Database database, string channel, int shortest) => Channel.Set(database,
        Profile.Parse($$"""{"name": "{{channel}}", "selection_card": "x", "min_length": {{shortest}}}"""));

    /// <summary>UI-8, SET-5: no channels; the maximum was 100.</summary>
    [TestMethod]
    [DataRow("60", 60, "Сохранено")]
    [DataRow(" 60 ", 60, "Сохранено")]
    [DataRow("10", 10, "Сохранено")]
    [DataRow("180", 180, "Сохранено")]
    [DataRow("9", 10, "Можно от 10 до 180. Сохранено: 10")]
    [DataRow("-5", 10, "Можно от 10 до 180. Сохранено: 10")]
    [DataRow("181", 180, "Можно от 10 до 180. Сохранено: 180")]
    [DataRow("99999999999", 180, "Можно от 10 до 180. Сохранено: 180")]
    [DataRow("60,5", 61, "Можно от 10 до 180. Сохранено: 61")]
    [DataRow("", 100, "Можно от 10 до 180. Сохранено: 100")]
    [DataRow("минута", 100, "Можно от 10 до 180. Сохранено: 100")]
    [DataRow("100", 100, "Сохранено")]
    public void Set5_Ui8_TheNearestNumberIsSaved(string text, int value, string words)
    {
        using var database = folder.Open();
        ClipLengthBlock.Save(database, "100");
        Assert.AreEqual(new Saved(value, value == 100 ? null : 100, words), ClipLengthBlock.Save(database, text));
        Assert.AreEqual(value, CommonSettings.Read(database.Connection).MaxLength);
        Assert.HasCount(value == 100 ? 1 : 2, TestFolder.Events(database)); // DB-6: only what has changed
    }

    [TestMethod]
    public void Set5_NotLessThanTheShortestClipOfAnyChannel()
    {
        using var database = folder.Open();
        Add(database, "one", 20);
        Add(database, "two", 45);
        Add(database, "three", 45);
        foreach (var channel in WatchedChannel.Read(database.Connection)) // WATCH-6: counted all the same
            database.Write(t => WatchedChannel.Change(t, folder.Clock, channel.Id, c => c with { Watched = false }));

        Assert.AreEqual(new Saved(45, 180, "Можно от 45 до 180. Сохранено: 45. Меньше не даёт самый короткий клип. Каналы: three, two."),
            ClipLengthBlock.Save(database, "44"));
        Assert.AreEqual("Сохранено", ClipLengthBlock.Save(database, "45").Words);
        Assert.AreEqual("Можно от 45 до 180. Сохранено: 180", ClipLengthBlock.Save(database, "181").Words); // no channel is to blame
    }

    [TestMethod]
    [DataRow(39, "Каналы: one, three.")]
    [DataRow(40, "Каналы: three.")]
    [DataRow(41, "")]
    public void Set5_AWarningWhenTheLimitsAreClose(int longest, string channels)
    {
        var block = ClipLengthBlock.From(new(longest, [("one", 20), ("three", 21), ("two", 10)]));
        Assert.AreEqual(channels == "" ? "" : "Между самым коротким и самым длинным клипом меньше 20 секунд: клипов может почти не быть. " + channels, block.Warning);
        Assert.AreEqual(longest, block.Longest);
    }

    [TestMethod]
    public void Set5_TheStateHoldsEveryChannel()
    {
        using var database = folder.OpenFilled();
        Add(database, "a", 33);
        var state = ClipLengthState.Read(database);
        Assert.AreEqual(180, state.Longest);
        CollectionAssert.AreEqual(new[] { ("a", 33), ("channel_one", 20) }, state.Channels.ToArray());
    }
}
