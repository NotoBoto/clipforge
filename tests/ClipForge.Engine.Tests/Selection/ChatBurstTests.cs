using ClipForge.Engine.Selection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Selection;

[TestClass]
public class ChatBurstTests
{
    /// <summary>A steady rate in every 15 s of 20 minutes, and another number of messages at 0:45.</summary>
    private static List<ChatBurst> Find(int usual, int messages, string text = "привет", int laughing = 0) =>
        ChatBurst.Find(string.Join('\n', from t in Enumerable.Range(0, 80)
                                         from k in Enumerable.Range(0, t == 3 ? messages : usual)
                                         select $"[0:{t * 15 / 60:00}:{t * 15 % 60:00}] хахах: {(t == 3 && k < laughing ? text : "привет")}"))!;

    [TestMethod]
    [DataRow(5, 9, false)]
    [DataRow(5, 10, true)]
    [DataRow(6, 11, false)]
    [DataRow(6, 12, true)]
    public void SEL_2_BurstIsTenMessagesAndTwiceTheUsual(int usual, int messages, bool burst) =>
        Assert.HasCount(burst ? 1 : 0, Find(usual, messages));

    /// <summary>
    /// The usual rate is the median of 10 minutes each side, silent bins included. The expected list is from Python.
    /// </summary>
    [TestMethod]
    public void SEL_2_UsualRateFollowsTheChatAndCountsSilence()
    {
        // Bins of 15 s: a slow chat, a pause of 10 minutes, a fast chat; a burst in each part.
        int Messages(int bin) => bin switch
        {
            20 => 13,
            75 => 11,
            130 => 30,
            < 60 => 3 + (bin % 3),
            < 100 => 0,
            _ => 10 + (bin % 5),
        };
        var chat = string.Join('\n', from bin in Enumerable.Range(0, 160)
                                     from _ in Enumerable.Range(0, Messages(bin))
                                     select $"[0:{bin / 4:00}:{bin % 4 * 15:00}] ник: привет");

        Assert.AreEqual(
            "20×3.2 75×3.7 130×2.5",
            string.Join(" ", ChatBurst.Find(chat)!.Select(b => FormattableString.Invariant($"{b.Start / 15}×{b.Times}"))));
    }

    [TestMethod]
    public void SEL_2_OnlyNumbersAreKept() =>
        Assert.AreEqual(new ChatBurst(45, 2.4, 25), Find(5, 12, "АХАХА", 3).Single());  // a nickname is not laughter

    [TestMethod]
    [DataRow(45, 2.2)]
    [DataRow(47, 2.4)]
    [DataRow(49, 2.5)]
    [DataRow(55, 2.8)]
    public void SEL_13_TimesAreRoundedAsInPython(int messages, double times) =>
        Assert.AreEqual(times, Find(20, messages).Single().Times);

    [TestMethod]
    [DataRow("😂", true)]
    [DataRow("🤣", true)]
    [DataRow("😀", false)]  // shares half of its code with the first one
    [DataRow("ОРУ", true)]
    [DataRow("ору́", true)]  // a stress mark is not a letter in Python
    [DataRow("оружие", false)]
    [DataRow("хору", false)]
    [DataRow("ржунимагу", true)]
    [DataRow("заржу", false)]
    [DataRow("KEKW", true)]
    [DataRow("ну )))", true)]
    [DataRow("ну ))", false)]
    [DataRow("вот\u2028хахах", false)]  // Python ends the line here
    public void SEL_13_LaughterIsFoundAsInPython(string text, bool laugh) =>
        Assert.AreEqual(laugh ? 100 : 0, Find(5, 12, text, 12).Single().Laugh);

    [TestMethod]
    public void SEL_4_NoMessagesIsNotTheSameAsNoBursts()
    {
        Assert.IsNull(ChatBurst.Find(""));
        Assert.IsNull(ChatBurst.Find("не строка чата\n"));
        Assert.IsEmpty(ChatBurst.Find("[0:00:01] ник: привет\r\n")!);
    }

    [TestMethod]
    [DataRow("99999999999999999999")]
    [DataRow("999999")] // fits into an int, its seconds do not
    [DataRow("1000")]
    public void SEL_2_LineWithATimeThatCannotBeIsSkipped(string hours)
    {
        Assert.IsNull(ChatBurst.Find($"[{hours}:00:01] ник: привет"));
        Assert.IsEmpty(ChatBurst.Find($"[{hours}:00:01] ник: привет\n[48:00:01] ник: привет")!);
    }

    [TestMethod]
    public void SEL_2_ThreeDigitsOfHoursAreATime() =>
        Assert.IsNotNull(ChatBurst.Find("[999:59:59] ник: привет"));
}
