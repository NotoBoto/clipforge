using ClipForge.Engine.Montage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Montage;

[TestClass]
public class SubtitlesTests
{
    private static readonly Style Look = Style.Load();
    private static readonly FontWidth Font = new(Path.Combine(Style.FontFolder, Look.FontFile));

    private static List<Word> Words(string text, double step = 0.1) =>
        [.. text.Split(' ').Select((w, i) => new Word(i * step, (i + 1) * step, w))];

    /// <summary>Ten "pixels" a letter, as in the self-check of stage 1.</summary>
    private static string[] Split(IEnumerable<Word> words, int lineWidth, int maxLines) =>
        [.. Subtitles.Split(words, t => t.Length * 10, lineWidth, maxLines)
            .Select(s => string.Join('|', s.Select(l => string.Join(' ', l.Select(w => w.Text)))))];

    private static string[] Events(string ass) => [.. ass.Split('\n').Where(l => l.StartsWith("Dialogue", StringComparison.Ordinal))];

    [TestMethod]
    public void Sub2_WidthsAreThoseOfTheFontFile()
    {
        // read with fontTools from the same file: advance widths, and usWinAscent + usWinDescent = 1562
        foreach (var (letter, units) in new[] { ("А", 824), ("Щ", 1135), ("ё", 649), ("W", 1184), ("\uE123", 587), ("😀", 587) })
        {
            Assert.AreEqual(units * 100 / 1562.0, Font.Measure(letter, 100), 1e-9, letter);
        }
        Assert.AreEqual((824 + 1135) * 50 / 1562.0, Font.Measure("АЩ", 50), 1e-9);
    }

    [TestMethod]
    public void Sub3_OneTwoAndThreeLines()
    {
        CollectionAssert.AreEqual(new[] { "раз два" }, Split(Words("раз два"), 100, 2));
        CollectionAssert.AreEqual(new[] { "раз два|три четыре" }, Split(Words("раз два три четыре"), 100, 2));
        CollectionAssert.AreEqual(new[] { "раз два|три четыре", "пять шесть" }, Split(Words("раз два три четыре пять шесть"), 100, 2));
    }

    [TestMethod]
    public void Sub3_WithOneLineTheSplitIsThatOfStage1() =>
        CollectionAssert.AreEqual(new[] { "раз два", "три четыре", "пять шесть" }, Split(Words("раз два три четыре пять шесть"), 100, 1));

    [TestMethod]
    public void Sub1_AShowingEndsAtAPauseAndAfterTwoSeconds()
    {
        CollectionAssert.AreEqual(new[] { "а б", "в" }, Split([new(0, 0.1, "а"), new(0.79, 0.9, "б"), new(1.61, 1.7, "в")], 1000, 2));
        CollectionAssert.AreEqual(new[] { "а б", "в" }, Split([new(0, 0.6, "а"), new(1, 2, "б"), new(2, 2.1, "в")], 1000, 2));
    }

    [TestMethod]
    public void Sub1_OneEventAWordWithTheSpokenWordInColor()
    {
        var events = Events(Subtitles.ToAss([new(0, 0.4, "Раз"), new(0.5, 0.5, "два.")], Look, Font));
        CollectionAssert.AreEqual(new[]
        {
            @"Dialogue: 0,0:00:00.00,0:00:00.50,W,{\c&H00E5FF&}РАЗ{\c&HFFFFFF&} ДВА.",
            @"Dialogue: 0,0:00:00.50,0:00:00.70,W,РАЗ {\c&H00E5FF&}ДВА.{\c&HFFFFFF&}",
        }, events);
    }

    [TestMethod]
    public void Sub1_TwoShowingsAreNeverOnTheScreenTogether()
    {
        // the recognizer may start a word before the end of the one before it
        var events = Events(Subtitles.ToAss([new(0, 1.95, "раз"), new(1.9, 3700, "два")], Look, Font));
        StringAssert.StartsWith(events[0], "Dialogue: 0,0:00:00.00,0:00:01.90,");
        StringAssert.StartsWith(events[1], "Dialogue: 0,0:00:01.90,0:00:03.90,");
    }

    [TestMethod]
    public void Sub1_AWordHeardForLongerThanTwoSecondsLeavesTheScreen()
    {
        var events = Events(Subtitles.ToAss([new(0, 10.5, "ну"), new(10.5, 10.7, "раз"), new(10.7, 12.6, "два")], Look, Font));
        StringAssert.StartsWith(events[0], "Dialogue: 0,0:00:00.00,0:00:02.00,");
        StringAssert.StartsWith(events[1], "Dialogue: 0,0:00:10.50,0:00:10.70,");
        StringAssert.StartsWith(events[2], "Dialogue: 0,0:00:10.70,0:00:12.60,");
    }

    [TestMethod]
    [DataRow("А-аааааааааааа!", "А-ААА!")]
    [DataRow("Нееееет,", "НЕЕЕТ,")]
    [DataRow("нееет", "НЕЕЕТ")]
    [DataRow("даааа", "ДААА")]
    [DataRow("длинношеее", "ДЛИННОШЕЕЕ")]
    [DataRow("www", "WWW")]
    [DataRow("10000000", "10000000")]
    [DataRow("....", "....")]
    public void Sub3_ALetterIsRepeatedThreeTimesAtMost(string heard, string shown) =>
        StringAssert.EndsWith(Events(Subtitles.ToAss([new(0, 1, heard)], Look, Font)).Single(), $@"{{\c&H00E5FF&}}{shown}{{\c&HFFFFFF&}}");

    [TestMethod]
    public void Sub3_AWordCutAtItsHyphenIsOneWord()
    {
        var events = Events(Subtitles.ToAss([new(0, 0.4, "куда"), new(0.4, 0.6, "-то"), new(0.6, 0.7, "-"), new(0.7, 1, "там")], Look, Font));
        CollectionAssert.AreEqual(new[]
        {
            @"Dialogue: 0,0:00:00.00,0:00:00.60,W,{\c&H00E5FF&}КУДА-ТО{\c&HFFFFFF&} - ТАМ",
            @"Dialogue: 0,0:00:00.60,0:00:00.70,W,КУДА-ТО {\c&H00E5FF&}-{\c&HFFFFFF&} ТАМ",
            @"Dialogue: 0,0:00:00.70,0:00:01.00,W,КУДА-ТО - {\c&H00E5FF&}ТАМ{\c&HFFFFFF&}",
        }, events);
        // no room for the whole chain in a line: it is not narrowed to a bar
        Assert.IsFalse(Events(Subtitles.ToAss(Words("бам -бам -бам -бам -бам -бам -бам"), Look, Font)).Any(e => e.Contains("fscx", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(1.0, 1)]
    [DataRow(1.01, 2)] // joined over a longer pause, the second part would not be shown when it is said
    public void Sub3_AWordIsNotJoinedOverAPause(double second, int events) =>
        Assert.HasCount(events, Events(Subtitles.ToAss([new(0, 0.3, "куда"), new(second, 1.3, "-то")], Look, Font)));

    [TestMethod]
    public void Sub3_BothLinesAreThereFromTheFirstWord()
    {
        var events = Events(Subtitles.ToAss(Words("очень длинная фраза"), Look, Font));
        Assert.HasCount(3, events);
        Assert.IsTrue(events.All(e => e.Split("\\N").Length == 2));
    }

    [TestMethod]
    public void Sub3_AWordWiderThanTheLineIsNarrowedAlone()
    {
        var events = Events(Subtitles.ToAss(Words("да " + string.Concat(Enumerable.Repeat("шщ", 15))), Look, Font));
        Assert.HasCount(2, events);
        StringAssert.Matches(events[0], new(@"ДА\{\\c&HFFFFFF&\}\\N\{\\fscx\d\d\\fscy\d\d\}(ШЩ){15}\{\\fscx100\\fscy100\}$"));
    }

    [TestMethod]
    public void Sub6_BracesAndBackslashesAreNotTags()
    {
        var text = Events(Subtitles.ToAss([new(0, 1, " {\\b1}а\\Nб\n")], Look, Font)).Single();
        StringAssert.EndsWith(text, @"{\c&H00E5FF&}(/B1)А/NБ{\c&HFFFFFF&}");
    }

    [TestMethod]
    public void Sub7_WholeWordsAreReplacedInAnyCase()
    {
        var words = Words("Ник, никто «НИК»! …");
        string[] Texts(Dictionary<string, string> table) => [.. Subtitles.Replace(words, table).Select(w => w.Text)];

        CollectionAssert.AreEqual(new[] { "Nick,", "никто", "«Nick»!", "…" }, Texts(new() { ["ник"] = "Nick" }));
        CollectionAssert.AreEqual(words.Select(w => w.Text).ToArray(), Texts([]));
        Assert.AreEqual(words[2].Start, Subtitles.Replace(words, new Dictionary<string, string> { ["ник"] = "Nick" })[2].Start);
    }
}
