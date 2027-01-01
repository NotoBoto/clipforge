using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;

namespace ClipForge.Engine.Tests.Data;

/// <summary>CHK-3, MUS-2: the result of the check is a pure function of the answers.</summary>
[TestClass]
public class VerdictTests
{
    private const string Sha = "AA";
    private static readonly CheckPart[] Required = [CheckPart.File, CheckPart.Subtitles, CheckPart.Speech, CheckPart.Donations, CheckPart.Frames];
    public static readonly Dictionary<CheckPart, string> Versions = Enum.GetValues<CheckPart>().ToDictionary(p => p, _ => "v1");

    private static readonly Finding Refusal = new(CheckPart.Speech, FindingCategory.Threat, FindingKind.Refusal, 12, Phrase: "фраза");
    private static readonly Finding Doubt = new(CheckPart.Donations, FindingCategory.DonationNotRead, FindingKind.Doubt, 20);
    private static readonly Finding Note = new(CheckPart.Donations, FindingCategory.DonationsNotChecked, FindingKind.Note);

    /// <summary>A clean answer of every required part, and these findings in the answers of their parts.</summary>
    public static List<PartAnswer> Answers(string? sha, params Finding[] found) =>
        [.. Required.Union(found.Select(f => f.Part)).Select(p => new PartAnswer(p, sha, "v1", [.. found.Where(f => f.Part == p)]))];

    private static Verdict? Of(List<PartAnswer> answers, Swearing swearing = Swearing.Allowed) => Verdict.Of(answers, Sha, Versions, swearing);

    [TestMethod]
    [DataRow(false, false, ClipState.Waiting)]
    [DataRow(false, true, ClipState.Doubt)]
    [DataRow(true, false, ClipState.Refused)]
    [DataRow(true, true, ClipState.Refused)]
    public void Chk3_TheWorstFindingGivesTheStateAndANoteDoesNot(bool refusal, bool doubt, ClipState state)
    {
        foreach (var note in new[] { false, true })
        {
            Finding[] found = [.. refusal ? [Refusal] : Array.Empty<Finding>(), .. doubt ? [Doubt] : Array.Empty<Finding>(), .. note ? [Note] : Array.Empty<Finding>()];
            var verdict = Of(Answers(Sha, found))!;
            Assert.AreEqual(state, verdict.State);
            CollectionAssert.AreEqual(found.Where(f => f != Note).ToList(), verdict.Reasons.ToList()); // CHK-2: all of them
            Assert.AreEqual(note, verdict.Notes.Contains(Note));
        }
    }

    [TestMethod]
    [DataRow("no answer")]
    [DataRow("error")]
    [DataRow("another file")]
    [DataRow("another version")]
    public void Chk3_WithoutAGoodAnswerOfAnyRequiredPartThereIsNoResult(string why)
    {
        foreach (var part in Required)
            foreach (var found in new Finding[][] { [], [Refusal], [Doubt] })
            {
                var answers = Answers(Sha, found);
                var answer = answers.Single(a => a.Part == part);
                answers.Remove(answer);
                if (why != "no answer")
                    answers.Add(why switch
                    {
                        "error" => answer with { Error = "не вышло" },
                        "another file" => answer with { Sha256 = "BB" },
                        _ => answer with { Version = "v0" },
                    });
                Assert.IsNull(Of(answers), $"{part}");
            }
    }

    [TestMethod]
    [DataRow(FindingCategory.FileMissing, null)]
    [DataRow(FindingCategory.FileBroken, Sha)]
    public void Chk3_WithoutAFileNothingElseIsAsked(FindingCategory category, string? sha)
    {
        var verdict = Verdict.Of([new(CheckPart.File, sha, "v1", [new(CheckPart.File, category, FindingKind.Refusal)])], sha, Versions, Swearing.Allowed)!;
        Assert.AreEqual((ClipState.Refused, true), (verdict.State, verdict.HasNoFile));
        Assert.IsEmpty(verdict.Notes);
        Assert.IsFalse(Of(Answers(Sha, Refusal))!.HasNoFile);
    }

    [TestMethod]
    public void Chk3_AnswersAboutNoFileAreNotACheck() => Assert.IsNull(Verdict.Of(Answers(null), null, Versions, Swearing.Allowed));

    [TestMethod]
    [DataRow(Swearing.Allowed, "")]
    [DataRow(Swearing.NoSwearing, "Swearing Slur")]
    [DataRow(Swearing.NoRudeness, "Swearing Slur Rudeness")]
    public void Chk3_TheSettingWeakensOnlyOrdinarySwearing(Swearing swearing, string refused)
    {
        foreach (var part in new[] { CheckPart.Speech, CheckPart.Donations })
            foreach (var category in Enum.GetValues<FindingCategory>())
            {
                var isSwearing = category is FindingCategory.Swearing or FindingCategory.Slur or FindingCategory.Rudeness;
                Assert.AreEqual(!isSwearing || refused.Split(' ').Contains($"{category}") ? ClipState.Refused : ClipState.Waiting,
                    Of(Answers(Sha, new Finding(part, category, FindingKind.Refusal, 1, 2, "слово")), swearing)!.State, $"{category}");
            }
    }

    [TestMethod]
    public void Chk2_TheDangerousComesFirst()
    {
        Finding quiet = new(CheckPart.File, FindingCategory.TooQuiet, FindingKind.Refusal), later = Refusal with { From = 30 };
        CollectionAssert.AreEqual(new[] { Refusal, later, Doubt, quiet }, Of(Answers(Sha, quiet, Doubt, later, Refusal))!.Reasons.ToList());
    }

    [TestMethod]
    public void Mus2_WithoutAnAnswerAboutTheMusicTheClipIsNoted()
    {
        Finding none = new(CheckPart.Music, FindingCategory.MusicNotChecked, FindingKind.Note), music = new(CheckPart.Music, FindingCategory.Music, FindingKind.Note, 5);
        Assert.AreEqual(none, Of(Answers(Sha))!.Notes.Single());
        Assert.AreEqual(none, Of([.. Answers(Sha), new(CheckPart.Music, Sha, "v1", [], "не сработала")])!.Notes.Single());
        Assert.AreEqual(music, Of(Answers(Sha, music))!.Notes.Single());
        Assert.IsEmpty(Of([.. Answers(Sha), new(CheckPart.Music, Sha, "v1", [])])!.Notes);
        Assert.AreEqual(ClipState.Waiting, Of(Answers(Sha))!.State);
    }

    /// <summary>A state or a category without words throws.</summary>
    [TestMethod]
    public void Clip1_EverythingHasItsWords()
    {
        foreach (var state in Enum.GetValues<ClipState>())
            Assert.IsNotEmpty(ClipWords.Of(state));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ClipWords.Of((ClipState)99));
        Assert.AreEqual("Ждёт проверки, Проверяется, Проверка не закончилась: почему",
            $"{ClipWords.Of(ClipState.Checking)}, {ClipWords.Of(ClipState.Checking, isGoing: true)}, {ClipWords.Of(ClipState.Checking, true, "почему")}");

        foreach (var part in new[] { CheckPart.Speech, CheckPart.Donations })
            foreach (var kind in Enum.GetValues<FindingKind>())
            {
                foreach (var category in Enum.GetValues<FindingCategory>())
                    Assert.IsNotEmpty(ClipWords.Of(new Finding(part, category, kind, 1, 2, "слово")));
                Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ClipWords.Of(new Finding(part, (FindingCategory)99, kind, 1, 2, "слово")));
            }
    }

    /// <summary>SAFE-5: what is found in the speech; a category that is not here fails.</summary>
    [TestMethod]
    public void Safe5_EveryCategoryOfTheSpeechHasItsWords()
    {
        foreach (var category in Enum.GetValues<FindingCategory>().Where(c => c is >= FindingCategory.Swearing and < FindingCategory.Nudity))
        {
            var (refusal, doubt) = category switch
            {
                FindingCategory.Swearing => ("мат", null),
                FindingCategory.Slur => ("грубое название группы людей", null),
                FindingCategory.Rudeness => ("грубое слово", null),
                FindingCategory.Hate => ("травлю по признаку", "травля по признаку"),
                FindingCategory.PersonalData => ("личные данные", "личные данные"),
                FindingCategory.Threat => ("угрозу", "угроза"),
                FindingCategory.SelfHarm => ("призыв навредить себе", "призыв навредить себе"),
                FindingCategory.Drugs => ("призыв употреблять или купить наркотики", "призыв употреблять или купить наркотики"),
                FindingCategory.Betting => ("рекламу ставок", "реклама ставок"),
                FindingCategory.Sexual => ("сексуальное содержание", "сексуальное содержание"),
                FindingCategory.Extremism => ("экстремизм", "экстремизм"),
                FindingCategory.OtherTopic => ("другую запрещённую тему", (string?)"другая запрещённая тема"),
                _ => throw new ArgumentOutOfRangeException(nameof(category), category, null),
            };
            var found = new Finding(CheckPart.Speech, category, FindingKind.Refusal, 12, Phrase: "…");
            Assert.AreEqual(doubt is null ? $"Брань в речи, 0:12: «…» — {refusal}" : $"Опасная фраза в речи, 0:12: «…». Похоже на {refusal}", ClipWords.Of(found));
            if (doubt is not null) // swearing is found by the dictionary only, and that is never a doubt
                Assert.AreEqual($"Сомнение: программе показалось, что в речи есть {doubt}, но точной фразы в речи не нашлось. Послушайте сами",
                    ClipWords.Of(found with { Kind = FindingKind.Doubt, Phrase = null }));
        }
    }

    [TestMethod]
    [DataRow(CheckPart.File, FindingCategory.BlackFrame, FindingKind.Refusal, "Чёрный кадр, 0:12–1:15")]
    [DataRow(CheckPart.Speech, FindingCategory.Hate, FindingKind.Refusal, "Опасная фраза в речи, 0:12: «…». Похоже на травлю по признаку")]
    [DataRow(CheckPart.Speech, FindingCategory.OtherTopic, FindingKind.Refusal, "Опасная фраза в речи, 0:12: «…». Похоже на другую запрещённую тему")]
    [DataRow(CheckPart.Speech, FindingCategory.Hate, FindingKind.Doubt,
        "Сомнение: программе показалось, что в речи есть травля по признаку, но точной фразы в речи не нашлось. Послушайте сами")]
    [DataRow(CheckPart.Donations, FindingCategory.Swearing, FindingKind.Refusal, "Брань в донате на экране, 0:12: «…» — мат")]
    [DataRow(CheckPart.Speech, FindingCategory.Unreadable, FindingKind.Doubt, "Проверить не получилось: речь")]
    [DataRow(CheckPart.Frames, FindingCategory.Unreadable, FindingKind.Doubt, "Проверить не получилось: кадр 0:12")]
    [DataRow(CheckPart.Frames, FindingCategory.PersonalData, FindingKind.Refusal, "На кадре видны личные данные, 0:12")]
    [DataRow(CheckPart.Donations, FindingCategory.Threat, FindingKind.Refusal, "В донате на экране, 0:12: «…». Похоже на угрозу")]
    [DataRow(CheckPart.Donations, FindingCategory.DonationNotRead, FindingKind.Doubt, "Сомнение: донат на экране не прочитан, 0:12")]
    [DataRow(CheckPart.Music, FindingCategory.Music, FindingKind.Note, "В клипе есть музыка, с 0:12")]
    public void Chk3_TheWordsOfTheSpecification(CheckPart part, FindingCategory category, FindingKind kind, string words) =>
        Assert.AreEqual(words, ClipWords.Of(new Finding(part, category, kind, 12.9, 75, "…")));

    /// <summary>What the build does not have is said after everything that was found (CHK-2).</summary>
    [TestMethod]
    public void Chk3_WhatIsNotCheckedIsTheLast()
    {
        var found = new Dictionary<CheckPart, Finding>
        {
            [CheckPart.File] = new(CheckPart.File, FindingCategory.TooQuiet, FindingKind.Refusal),
            [CheckPart.Speech] = new(CheckPart.Speech, FindingCategory.NotChecked, FindingKind.Doubt),
            [CheckPart.Frames] = new(CheckPart.Frames, FindingCategory.NotChecked, FindingKind.Doubt),
        };
        var answers = Answers("A").Select(a => found.TryGetValue(a.Part, out var finding) ? a with { Findings = [finding] } : a);
        var verdict = Verdict.Of(answers, "A", Versions, Swearing.NoSwearing)!;
        CollectionAssert.AreEqual(new[] { FindingCategory.TooQuiet, FindingCategory.NotChecked }, verdict.Reasons.Select(r => r.Category).ToList());
        Assert.AreEqual("Не проверено: личные данные в речи, кадры. Посмотрите и послушайте сами", Engine.Screens.ClipWords.Of(verdict.Reasons[1]));
    }
}
