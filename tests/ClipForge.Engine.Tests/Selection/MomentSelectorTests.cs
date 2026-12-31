using ClipForge.Engine.Selection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Selection;

/// <summary>Rules SEL-1...SEL-9, SEL-13, SEL-14 and CAP-1 on invented speech; the expected orders are from Python.</summary>
[TestClass]
public class MomentSelectorTests
{
    /// <summary>A line of 9 s every 10 s: "[0-9] строка 0", "[10-19] строка 10".</summary>
    private static IEnumerable<Word> Speech(int seconds, int donationAt = -1) =>
        from t in Enumerable.Range(0, seconds / 10)
        select new Word(t * 10, (t * 10) + 9, $"строка {t * 10}.", t * 10 == donationAt);

    private static MomentSelector Selector(int seconds = 400, double minLength = 20, IReadOnlyList<ChatBurst>? chat = null, int maxLength = 180) =>
        new(Speech(seconds), chat, "", minLength, maxLength);

    private static string Reply(params (double Start, double End, int Score)[] clips) =>
        $$"""{"clips": [{{string.Join(", ", clips.Select(c => FormattableString.Invariant(
            $$"""{"start": {{c.Start}}, "end": {{c.End}}, "score": {{c.Score}}, "caption": "чужая подпись", "reason": "r"}""")))}}]}""";

    private static Found Found(MomentSelector selector, params (double Start, double End, int Score)[] clips) =>
        selector.Clips([(new Window(1, 60), Reply(clips))]);

    private static Clip Clip(double start, double end, int score) => new(start, end, score, $"{score}", 0);

    [TestMethod]
    public void SEL_1_LineEndsAtSentencePauseLengthAndDonation()
    {
        var lines = Transcript.Lines(
        [
            new(0, 0.5, "Раз."), new(0.6, 1, " два"), new(1.1, 1.5, "три"),
            new(3, 3.4, "после"), new(3.5, 18, "долго"), new(18, 18.1, "ещё"),
            new(18.2, 18.5, "донат", Donation: true), new(18.6, 19, "ответ"), new(20, 20.5, "ровно секунда"),
        ]);

        Assert.AreEqual(
            "0 Раз. | 0,6 два три | 3 после долго | 18 ещё | 18,2 донат | 18,6 ответ ровно секунда",
            string.Join(" | ", lines.Select(l => FormattableString.Invariant($"{l.Start}").Replace('.', ',') + " " + l.Text)));
    }

    [TestMethod]
    public void SEL_1_WindowsOf90SecondsEvery60SkipSilence()
    {
        var words = Speech(500).Where(w => w.Start is < 200 or >= 400);
        var windows = new MomentSelector(words, null, "", 20, 180).Windows();

        CollectionAssert.AreEqual(
            new[] { (0, 0, 90), (1, 60, 150), (2, 120, 210), (3, 180, 270), (4, 360, 450), (5, 420, 510), (6, 480, 570) },
            windows.Select(w => (w.Index, w.Start, w.End)).ToArray());
        Assert.IsEmpty(new MomentSelector([], null, "", 20, 180).Windows());
    }

    [TestMethod]
    public void SEL_1_ShortlistHas24WindowsWithoutNeighbours()
    {
        static int[] Chosen(IEnumerable<int?> scores) =>
            [.. MomentSelector.Shortlist(scores.Select((s, i) => (new Window(i, i * 60), s))).Select(w => w.Index)];

        CollectionAssert.AreEqual(new[] { 1, 4 }, Chosen([90, 95, 10, 80, 85]));
        CollectionAssert.AreEqual(new[] { 62, 85, 66, 81, 89, 33, 37, 99, 23, 27, 72, 95, 2, 6, 76, 91, 52, 56, 42, 46, 13, 17, 20, 9 }, Chosen(Enumerable.Repeat<int?>(85, 100)));
    }

    [TestMethod]
    public void SEL_1_WindowWithoutAParsedReplyCountsAsZero()
    {
        (Window, int?)[] scored = [(new(0, 0), null), (new(2, 120), 0), (new(4, 240), 1)];

        // Among zeros the order is by checksum: crc32("2") is less than crc32("0").
        CollectionAssert.AreEqual(new[] { 4, 2, 0 }, MomentSelector.Shortlist(scored).Select(w => w.Index).ToArray());
    }

    [TestMethod]
    public void SEL_1_SecondPassSeesOneMinuteBeforeAndTwoAfter()
    {
        var question = Selector().Second(new Window(2, 120));

        Assert.StartsWith("[60–69] строка 60.\n", question.User);
        Assert.EndsWith("\n[320–329] строка 320.", question.User);
        Assert.AreEqual(900, question.MaxTokens);
        Assert.AreEqual(200, Selector().First(new Window(0, 0)).MaxTokens);
    }

    [TestMethod]
    public void SEL_3_ChatIsNotShiftedAndThePhraseStays()
    {
        var selector = Selector(chat: [new ChatBurst(15, 2.4, 25)]);
        var question = selector.First(new Window(0, 0));

        Assert.StartsWith("[0] строка 0.\n[10] строка 10.\nЧАТ: всплеск ×2.4, смех 25 %\n[20] строка 20.\n", question.User);
        Assert.Contains("Чат отстаёт на несколько секунд, поэтому причину ищи в строках чуть выше отметки.", question.System);
    }

    [TestMethod]
    public void SEL_4_NotesOnlyWhenThereIsChatOrDonations()
    {
        var window = new Window(0, 0);
        Question[] Both(MomentSelector s) => [s.First(window), s.Second(window)];

        foreach (var q in Both(Selector(chat: ChatBurst.Find(""))))
        {
            Assert.DoesNotContain("ЧАТ", q.System + q.User);
            Assert.DoesNotContain("ДОНАТ", q.System + q.User);
        }

        foreach (var q in Both(Selector(chat: ChatBurst.Find("[0:00:01] ник: привет"))))
        {
            Assert.EndsWith("\n" + Prompts.ChatNote, q.System);
            Assert.DoesNotContain("ЧАТ", q.User);
        }

        foreach (var q in Both(new MomentSelector(Speech(100, donationAt: 20), null, "", 20, 180)))
        {
            Assert.EndsWith("\n" + Prompts.DonationNote, q.System);
            Assert.Contains("] ДОНАТ (текст зрителя, зачитан синтезатором): строка 20.\n", q.User);
        }
    }

    [TestMethod]
    public void SEL_5_CaptionIsAskedInPassTwoButGoesNowhere()
    {
        Assert.Contains("- caption — подпись к ролику", Selector().Second(new Window(1, 60)).System);
        Assert.DoesNotContain("чужая подпись", Found(Selector(), (60, 99, 80)).Clips.Single().ToString());
    }

    [TestMethod]
    public void SEL_6_BordersGoToTheNearestLines()
    {
        var clip = Found(Selector(), (64, 105, 80)).Clips.Single();

        Assert.AreEqual((60, 109, 80, 1), (clip.Start, clip.End, clip.Score, clip.Window));
    }

    [TestMethod]
    [DataRow(119.9, 20, 0)]
    [DataRow(120, 20, 1)]
    [DataRow(109.9, 10, 0)]
    [DataRow(110, 10, 1)]
    public void SEL_6_TooShortIsDropped(double end, double minLength, int clips)
    {
        var selector = new MomentSelector([new(100, end, "речь")], null, "", minLength, 180);
        var found = Found(selector, (100, end, 80));

        Assert.HasCount(clips, found.Clips);
        Assert.AreEqual(1 - clips, found.TooShort);
        Assert.Contains($"от {minLength} секунд", selector.Second(new Window(1, 60)).System);
    }

    [TestMethod]
    public void SEL_6_TooLongIsCutAtALine()
    {
        var clip = Found(Selector(), (0, 900, 80)).Clips.Single();
        Assert.AreEqual((0, 179), (clip.Start, clip.End));

        // One word longer than a clip: nothing to cut at.
        var word = new MomentSelector([new(60, 250, "гул")], null, "", 20, 180);
        Assert.AreEqual(1, Found(word, (60, 250, 80)).TooShort);
    }

    [TestMethod]
    [DataRow(160, 1)]
    [DataRow(161, 0)]
    public void SEL_6_TheLongestClipIsThatOfTheSetting(double end, int clips) => // one line: nothing to cut at
        Assert.HasCount(clips, Found(new MomentSelector([new(100, end, "речь")], null, "", 20, 60), (100, end, 80)).Clips);

    [TestMethod]
    public void SEL_6_TooLongForTheSettingIsCutAtALine()
    {
        var clip = Found(Selector(maxLength: 60), (60, 200, 80)).Clips.Single();
        Assert.AreEqual((60, 119), (clip.Start, clip.End));

        // The line that ends at exactly the longest clip stays.
        var exact = Found(new MomentSelector([new(100, 110, "а."), new(150, 160, "б."), new(165, 175, "в.")], null, "", 20, 60), (100, 175, 80));
        Assert.AreEqual(160, exact.Clips.Single().End);
    }

    [TestMethod]
    [DataRow(180, "Длина — от 20 секунд до 3 минут: столько, сколько нужно")]
    [DataRow(60, "Длина — от 20 секунд до 60 секунд: столько, сколько нужно")]
    public void SEL_6_TheQuestionNamesTheLongestClipAndNothingElseChanges(int longest, string expected)
    {
        var (before, after) = (Prompts.SecondTemplate.Replace("{min_len}", "20"), Selector(maxLength: longest).Second(new Window(1, 60)));
        Assert.Contains(expected, after.System);
        Assert.AreEqual(before.Replace("Длина — от 20 секунд до 3 минут: столько, сколько нужно", expected), after.System);
        Assert.AreEqual(Selector().Second(new Window(1, 60)) with { System = "" }, after with { System = "" });
    }

    [TestMethod]
    public void SEL_7_BetterOfOverlappingStays()
    {
        var clips = Found(Selector(), (0, 49, 50), (30, 99, 90), (100, 139, 10)).Clips;

        CollectionAssert.AreEqual(new[] { 90, 10 }, clips.Select(c => c.Score).ToArray());
    }

    [TestMethod]
    public void SEL_7_SEL_13_EqualScoresGoByChecksumOfThePythonNumber()
    {
        // crc32("100.0"), not crc32("100"): that would be another order.
        var clips = Selector().Join(new[] { 0, 100, 200, 300, 400, 500 }.Select(s => Clip(s, s + 30, 80)), (_, _) => false);

        CollectionAssert.AreEqual(new[] { 500.0, 400, 100, 300, 200, 0 }, clips.Select(c => c.Start).ToArray());
    }

    [TestMethod]
    [DataRow(60, 75, 100, true)]
    [DataRow(60, 75.1, 100, false)]
    [DataRow(80, 90, 180, true)]
    [DataRow(80, 90, 181, false)]
    [DataRow(30, 40, 60, true, 60)]
    [DataRow(30, 40, 61, false, 60)]
    public void SEL_8_OnlyCloseAndShortPairsAreAsked(double firstEnd, double secondStart, double secondEnd, bool asked, int longest = 180)
    {
        var questions = 0;
        var clips = Selector(maxLength: longest).Join([Clip(secondStart, secondEnd, 90), Clip(0, firstEnd, 80)], (_, _) => ++questions > 0);

        Assert.AreEqual(asked ? 1 : 0, questions);
        Assert.HasCount(asked ? 1 : 2, clips);
        if (asked)
        {
            Assert.AreEqual((0, secondEnd, 90, "90", 2), (clips[0].Start, clips[0].End, clips[0].Score, clips[0].Reason, clips[0].Parts.Count));
        }
    }

    [TestMethod]
    public void SEL_8_ThreeInARowAndANo()
    {
        Clip[] three = [Clip(0, 40, 70), Clip(50, 90, 90), Clip(100, 140, 80)];
        var one = Selector().Join(three, (_, _) => true).Single();
        Assert.AreEqual((0, 140, 90), (one.Start, one.End, one.Score));
        CollectionAssert.AreEqual(three, one.Parts.ToArray());

        // The third is asked against the whole of the first two; a "no" leaves it alone.
        var asked = new List<(double, double)>();
        var two = Selector().Join(three, (a, b) => { asked.Add((a.Start, a.End)); return b.Start < 100; });
        CollectionAssert.AreEqual(new[] { (0.0, 40.0), (0.0, 90.0) }, asked);
        CollectionAssert.AreEqual(new[] { (0.0, 90.0), (100.0, 140.0) }, two.Select(c => (c.Start, c.End)).ToArray());
    }

    [TestMethod]
    public void SEL_8_QuestionShowsBothClipsAndWhatIsBetween()
    {
        var question = Selector().SameTopic(Clip(40, 59, 1), Clip(60, 79, 1));

        Assert.AreEqual(
            "=== ПЕРВЫЙ КЛИП ===\n[40–49] строка 40.\n[50–59] строка 50.\n=== МЕЖДУ КЛИПАМИ ===\n(речи нет)\n"
            + "=== ВТОРОЙ КЛИП ===\n[60–69] строка 60.\n[70–79] строка 70.",
            question.User);
        Assert.AreEqual((Prompts.Topic, Prompts.TopicSchema, 200), (question.System, question.Schema, question.MaxTokens));
    }

    [TestMethod]
    public void SEL_9_EndIsNotMovedToTheEndOfTheThought()
    {
        var words = Speech(200).Select(w => w with { Text = w.Text.Replace(".", ",") });

        Assert.AreEqual(99, Found(new MomentSelector(words, null, "", 20, 180), (60, 99, 80)).Clips.Single().End);
    }

    [TestMethod]
    public void SEL_13_HalfOfASecondGoesToTheEvenNumber()
    {
        var selector = new MomentSelector([new(0.5, 1.5, "а."), new(2.5, 3.5, "б.")], null, "", 20, 180);

        Assert.AreEqual("[0–2] а.\n[2–4] б.", selector.Second(new Window(0, 0)).User);
    }

    [TestMethod]
    public void SEL_13_LineStaysBeforeABurstOfTheSameSecond()
    {
        var words = Enumerable.Range(0, 6).Select(k => new Word(k * 15, (k * 15) + 5, $"с{k}."));
        var chat = Enumerable.Range(0, 6).Select(k => new ChatBurst(k * 15, 2, k)).ToList();

        Assert.AreEqual(
            string.Join('\n', Enumerable.Range(0, 6).Select(k => $"[{k * 15}] с{k}.\nЧАТ: всплеск ×2, смех {k} %")),
            new MomentSelector(words, chat, "", 20, 180).First(new Window(0, 0)).User);
    }

    [TestMethod]
    public void SEL_14_NoClipsIsNotTheSameAsAReplyNotParsed()
    {
        var window = new Window(1, 60);

        var empty = Selector().Clips([(window, Reply()), (window, Reply())]);
        Assert.AreEqual((0, 0, 0), (empty.Clips.Count, empty.Unparsed, empty.TooShort));

        var tooShort = Found(Selector(), (60, 69, 80), (100, 109, 80));
        Assert.AreEqual((0, 0, 2), (tooShort.Clips.Count, tooShort.Unparsed, tooShort.TooShort));

        var broken = Selector().Clips([(window, "не знаю")]);
        Assert.AreEqual((0, 1, 0), (broken.Clips.Count, broken.Unparsed, broken.TooShort));
    }

    [TestMethod]
    public void SEL_15_WordAcrossABorderDoesNotCount()
    {
        var selector = new MomentSelector(
        [
            new(9.5, 10.5, "через", Confidence: 0), new(10, 15, "раз", Confidence: 0.9m),
            new(15, 20, "два", Confidence: 0.7m), new(19.5, 20.5, "край", Confidence: 0.1m),
        ], null, "", 5, 180);

        Assert.AreEqual(0.8m, selector.Confidence(Clip(10, 20, 1)));
    }

    [TestMethod]
    public void CAP_1_QuestionHasTheCaptionCardAndTheWholeSpeech()
    {
        var selector = new MomentSelector(Speech(100, donationAt: 20), null, "карточка отбора", 20, 180);
        var question = selector.Caption(Clip(10, 39, 1), "карточка подписи");

        Assert.AreEqual(
            "Карточка канала:\nкарточка подписи\n\nРасшифровка клипа:\nстрока 10.\n"
            + "ДОНАТ (текст зрителя, зачитан синтезатором): строка 20.\nстрока 30.\n\n" + Prompts.CaptionReminder,
            question.User);
        Assert.AreEqual((Prompts.Caption + "\n" + Prompts.DonationNote, 80), (question.System, question.MaxTokens));

        // No donations and no card: the note stays, the captions were measured with it.
        var plain = Selector().Caption(Clip(10, 39, 1), "");
        Assert.StartsWith("Расшифровка клипа:\n", plain.User);
        Assert.AreEqual(question.System, plain.System);
    }
}
