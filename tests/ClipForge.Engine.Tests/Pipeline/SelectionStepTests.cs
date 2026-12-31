using System.Text.Json;
using System.Text.Json.Nodes;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Selection;
using ClipForge.Engine.Tests.Llm;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>The real step in the real loop; only the server of the model is an imitation. Every text has a bait of LOG-2.</summary>
[TestClass]
public sealed class SelectionStepTests : IDisposable
{
    private const string Bait = Imitation.Bait, Swear = "бяка";
    private const string NoClips = """{"clips": []}""";

    private readonly Bench bench = new();
    private readonly FakeLlama fake = new();
    private readonly Surroundings around;
    private int seconds = 600;
    private string? chat;
    private Action? onStart; // the step is already at work
    private Func<int, double?> confidence = _ => null; // of the line that begins at this second; null: the transcript has none

    public SelectionStepTests()
    {
        // Marks the line of the 130th second, as session 2.13 will do.
        var step = new SelectionStep
        {
            MarkDonations = (_, words) =>
            {
                onStart?.Invoke();
                return [.. words.Select(w => w with { Donation = w.Start == 130 })];
            },
        };
        around = bench.Around with { Steps = [.. bench.Around.Steps.Select(s => s.Name == StepName.Selection ? step : s)] };
        // A line of 9 s every 10 s; windows begin every 60 s.
        bench.Behaviors[StepName.Speech] = (job, _, _) =>
        {
            File.WriteAllLines(ReadyFile.Part(job.Folder.Transcript(job.Recording)), Enumerable.Range(0, seconds / 10)
                .Select(n => $$"""{"words": [{"s": {{n * 10}}, "e": {{(n * 10) + 9}}, "w": " {{Bait}} {{n * 10}}."{{(confidence(n * 10) is { } p ? $", \"p\": {JsonSerializer.Serialize(p)}" : "")}}}]}"""));
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
        bench.Behaviors[StepName.Chat] = (job, _, _) =>
        {
            if (chat is null)
                return Task.FromResult<StepResult?>(new StepResult.Unavailable("чата нет"));
            File.WriteAllText(ReadyFile.Part(job.Folder.Chat(job.Recording)), chat);
            return Task.FromResult<StepResult?>(new StepResult.Done(_ =>
                job.Database.Connection.Execute("UPDATE recordings SET chat = 'yes' WHERE id = $id", ("$id", job.Recording))));
        };
        WriteWords($"mat\t{Swear}");
        File.WriteAllText(Path.Combine(bench.Folder.Data.Root, "settings.json"), JsonSerializer.Serialize(
            new { llama_server = fake.Program, selection_model = fake.Model, swear_words = WordsFile }));
    }

    public TestContext TestContext { get; set; } = null!;
    private string WordsFile => Path.Combine(bench.Folder.Data.Root, "words.tsv");
    private string AnswersFile => bench.Folder.Data.Answers(Bench.First);

    public void Dispose()
    {
        bench.Dispose();
        fake.Dispose();
    }

    private void Set(string name, string? path)
    {
        var file = Path.Combine(bench.Folder.Data.Root, "settings.json");
        var settings = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        settings.Remove(name);
        if (path is not null)
            settings[name] = path;
        File.WriteAllText(file, settings.ToJsonString());
    }

    private void WriteWords(string text) => File.WriteAllText(WordsFile, text);

    private static string Score(int score) => $$"""{"score": {{score}}, "reason": "{{Bait}} {{score}}"}""";

    private static string Clips(params (int Start, int End, int Score)[] clips) => JsonSerializer.Serialize(new
    {
        clips = clips.Select(c => new { start = c.Start, end = c.End, score = c.Score, caption = "подпись второго прохода", reason = $"{Bait} {c.Score}" }),
    });

    /// <summary>Pass 2 of the window that begins at this second.</summary>
    private static string Window(int start) => $@" {start + 200}\.\Z";

    /// <summary>A clip each for windows 0, 120, 240: scores 70, 90, 80; a joined pair, an overlap and a short one.</summary>
    private void GiveClips()
    {
        fake.Answer("score", Score(55), has: @"\[160\]").Answer("score", Score(50));
        fake.Answer("clips", Clips((0, 39, 70)), Window(0));
        fake.Answer("clips", Clips((120, 149, 90), (160, 189, 60)), Window(120));
        fake.Answer("clips", Clips((180, 229, 50), (300, 309, 99)), Window(240));
        fake.Answer("clips", Clips((400, 449, 80)), Window(360)).Answer("clips", NoClips);
        fake.Answer("same_topic", $$"""{"reason": "{{Bait}}", "same_topic": true}""");
        fake.Answer("caption", $$"""{"caption": "{{Swear.ToUpperInvariant()}} {{Bait}}"}""", has: @" 400\.").Answer("caption", $$"""{"caption": "«{{Bait}} своя»."}""");
    }

    private async Task<string> RunAsync(int code = 0, string command = "run")
    {
        using var output = new StringWriter();
        Assert.AreEqual(code, await Commands.RunAsync(command.Split(' '), bench.Folder.Data.Root, output, TestContext.CancellationToken, around), output.ToString());
        return output.ToString();
    }

    private List<T> Read<T>(string sql, Func<Microsoft.Data.Sqlite.SqliteDataReader, T> row) => bench.Look(d => d.Connection.Query(sql, row));

    [TestMethod]
    public async Task Sel10_BestClipsWithTheirCaptionsAndEverythingElseInTheList()
    {
        GiveClips();
        chat = string.Join('\n', Enumerable.Range(0, 600).SelectMany(t => Enumerable.Repeat($"[0:{t / 60:00}:{t % 60:00}] ник: {Bait}", t is >= 135 and < 150 ? 4 : t % 15 == 0 ? 1 : 0)));
        await bench.FillAsync($$"""
            {"name": "channel_one", "selection_card": "Карточка {{Bait}}", "caption_card": "Другая {{Bait}}", "camera": [[0, 0, 400, 300]], "clips": 2}
            """);

        var output = await RunAsync() + await RunAsync(command: "status");

        Assert.AreEqual(
            """
            1 120-189 90 first 55 parts 2 -
            2 400-449 80 first 50 parts 0 -
            3 0-39 70 first 50 parts 0 не вошёл в число лучших: 2
             120-149 90 first 55 parts 0 соединён с соседним
             160-189 60 first 55 parts 0 соединён с соседним
             180-229 50 first 50 parts 0 пересёкся с лучшим
             300-309 99 first 50 parts 0 короче минимума 20 с
            """.ReplaceLineEndings("\n"),
            string.Join('\n', Read("SELECT place, start_s, end_s, score, first_score, json_array_length(merged_from), ifnull(not_clip_reason, '-') FROM candidates ORDER BY id",
                r => $"{r[0]} {r[1]}-{r[2]} {r[3]} first {r[4]} parts {r[5]} {r[6]}")));
        Assert.AreEqual(5, Read("SELECT count(*) FROM journal WHERE event = 'CandidateDropped'", r => r.GetInt32(0)).Single()); // DB-6

        // SEL-5, CAP-1, CAP-2: the caption is of its own question, a swear word erases it and is only in the journal.
        CollectionAssert.AreEqual(new[] { $"{Bait} своя", "" }, Read("SELECT caption FROM clips ORDER BY rowid", r => r.GetString(0)));
        Assert.Contains(Swear.ToUpperInvariant(), Read("SELECT details FROM journal WHERE event = 'CaptionErased'", r => r.GetString(0)).Single());
        Assert.HasCount(2, fake.Requests("caption"));
        Assert.IsTrue(fake.Requests("caption").All(r => FakeLlama.User(r).Contains("Другая") && !FakeLlama.User(r).Contains("Карточка " + Bait)));

        // DB-5
        var (bursts, donations, model, version, length, longest, design) = Read(
            "SELECT chat_bursts, donations, model, requests_version, min_length_s, max_length_s, design FROM clips ORDER BY rowid LIMIT 1",
            r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetString(6))).Single();
        Assert.StartsWith("""[{"at":135,"times":""", bursts);
        Assert.AreEqual("""[{"start":130,"end":139}]""", donations);
        Assert.AreEqual(("model.gguf", Prompts.Version, 20, 180), (model, version, length, longest));
        Assert.Contains("font_file", design);

        // LOG-2
        Assert.IsTrue(fake.IsClosed);
        Assert.Contains(Bait, File.ReadAllText(AnswersFile));
        var said = output + string.Concat(Directory.EnumerateFiles(bench.Folder.Data.Logs).Select(File.ReadAllText));
        Assert.Contains("a line of the server", said);
        foreach (var bait in new[] { Bait, Swear, "ник", "Карточка", Swear.ToUpperInvariant() })
            Assert.DoesNotContain(bait, said);
    }

    /// <summary>
    /// The mean of the joined clip is 0.849, with the donation in it, and of 400-449 exactly 0.85; 0-39 has one word with a
    /// confidence. Their neighbours, which are outside the borders, would change the answer.
    /// </summary>
    [TestMethod]
    [DataRow(1, "1 400-449 - | 2 0-39 не вошёл в число лучших: 1")]
    [DataRow(2, "1 400-449 - | 2 0-39 -")]
    [DataRow(10, "1 400-449 - | 2 0-39 -")]
    public async Task Sel15_UnsureSpeechGivesItsPlaceToTheNextAndClipsMayBeFewer(int clips, string ranked)
    {
        GiveClips();
        confidence = second => second switch
        {
            130 => 0.1,
            >= 120 and < 180 => 0.974,
            180 => 0.973,
            400 => 0.8,
            410 => 0.9,
            >= 420 and < 450 => 0.85,
            20 => 0.86,
            < 40 => null,
            110 or 190 => 1,
            _ => 0,
        };
        await bench.FillAsync($$"""{"name": "channel_one", "selection_card": "Карточка", "caption_card": "Другая", "camera": [[0, 0, 400, 300]], "clips": {{clips}}}""");

        await RunAsync();

        const string Unsure = "распознавание не уверено в словах: 0.849 ниже 0.85";
        Assert.AreEqual(
            $"{ranked} |  120-189 {Unsure} |  120-149 соединён с соседним |  160-189 соединён с соседним",
            string.Join(" | ", Read("SELECT place, start_s, end_s, ifnull(not_clip_reason, '-') FROM candidates ORDER BY id LIMIT 5", r => $"{r[0]} {r[1]}-{r[2]} {r[3]}")));
        var made = Math.Min(clips, 2);
        Assert.AreEqual(made, Read("SELECT count(*) FROM clips", r => r.GetInt32(0)).Single());
        Assert.HasCount(made, fake.Requests("caption"));
        // DB-6
        Assert.AreEqual((120.0, """{"first":55,"second":90}"""), Read(
            $"SELECT c.start_s, j.scores FROM journal j JOIN candidates c ON c.id = j.candidate_id WHERE j.event = 'CandidateDropped' AND j.reason = '{Unsure}'",
            r => (r.GetDouble(0), r.GetString(1))).Single());
    }

    /// <summary>The first and best part alone has 0.8, the whole joined clip more than 0.9.</summary>
    [TestMethod]
    public async Task Sel15_JoinedClipIsJudgedAsAWholeNotByAPart()
    {
        GiveClips();
        confidence = second => second is >= 120 and < 150 ? 0.8 : 1;
        await bench.FillAsync();

        await RunAsync();

        Assert.AreEqual("120-189 -", Read("SELECT start_s, end_s, ifnull(not_clip_reason, '-') FROM candidates WHERE place = 1", r => $"{r[0]}-{r[1]} {r[2]}").Single());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Sel15_Sel14_AllUnsureIsNotAnErrorUnlessAnAnswerIsUnreadable(bool unreadable)
    {
        if (unreadable)
            fake.Answer("score", FakeLlama.Bad, has: @"\[510\]");
        GiveClips();
        confidence = _ => 0.8499;
        await bench.FillAsync();

        await RunAsync(code: unreadable ? 1 : 0);

        Assert.IsEmpty(fake.Requests("caption"));
        Assert.AreEqual(unreadable ? RecordingState.Failed : RecordingState.NoClips, bench.Row().State);
        Assert.AreEqual(unreadable ? null : "во всех клипах, оставшихся после пересечений, распознавание не уверено в словах", bench.Row().NoClipsReason);
        Assert.AreEqual(unreadable ? 0 : 3, Read(
            "SELECT count(*) FROM journal WHERE event = 'CandidateDropped' AND reason LIKE '%: 0.849 ниже 0.85'", r => r.GetInt32(0)).Single()); // rounded down
    }

    [TestMethod]
    public async Task Db4_FailureInTheMiddleOfSavingMakesNoSecondClipsAndNoNewQuestions()
    {
        GiveClips();
        await bench.FillAsync();
        using (var database = bench.Folder.Open())
            database.Write(_ => database.Connection.Execute($"""
                CREATE TRIGGER fails BEFORE INSERT ON clips
                WHEN (SELECT attempts FROM steps WHERE name = 'Selection') = 1 AND (SELECT count(*) FROM clips) = 1
                BEGIN SELECT RAISE(ABORT, '{Bait}'); END
                """));

        var output = await RunAsync();

        Assert.Contains("ошибка программы: SqliteException", output);
        Assert.AreEqual((3, 7), Read("SELECT (SELECT count(*) FROM clips), (SELECT count(*) FROM candidates)", r => (r.GetInt32(0), r.GetInt32(1))).Single());
        Assert.HasCount(10 + 5 + 1 + 3, fake.Requests());
        Assert.DoesNotContain(Bait, output + string.Concat(Directory.EnumerateFiles(bench.Folder.Data.Logs).Select(File.ReadAllText)));
    }

    [TestMethod]
    [DataRow(11)]
    [DataRow(16)]
    public async Task Step6_AfterAFallOnlyTheUnansweredIsAsked(int answers)
    {
        GiveClips();
        fake.Behavior["dies_after"] = answers;
        fake.Save();
        await bench.FillAsync();
        bench.Behaviors[StepName.Layout] = (_, _, _) =>
        {
            Assert.IsTrue(fake.IsClosed);
            return Task.FromResult<StepResult?>(null);
        };
        await RunAsync(); // every attempt begins a new server, and each falls after so many answers

        var kept = File.ReadAllLines(AnswersFile).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("key").GetString()).ToList();
        CollectionAssert.AllItemsAreUnique(kept);
        Assert.HasCount(10 + 5 + 1 + 3, kept); // windows, the shortlist, a pair, captions
        Assert.AreEqual(3, Read("SELECT count(*) FROM clips", r => r.GetInt32(0)).Single());
        // Not more than the questions that were in the air when the server fell.
        Assert.IsLessThanOrEqualTo(kept.Count + (4 * (kept.Count / answers)), fake.Requests().Count);
    }

    [TestMethod]
    public async Task Gpu2_StoppedInTheMiddleGoesOnWithTheSavedAnswers()
    {
        GiveClips();
        await bench.FillAsync();
        var hot = 0;
        bench.Card = () =>
        {
            if (hot > 0 || !File.Exists(AnswersFile) || new FileInfo(AnswersFile).Length == 0)
                return new(900, 45);
            hot++;
            return new(CardGuard.StopMiB, 45);
        };
        fake.Forget();
        fake.Answer("score", Score(50), seconds: 1);
        fake.Answer("clips", NoClips);

        var output = await RunAsync();

        Assert.Contains("ждёт видеопамяти: остановлен: занято 11900 МиБ", output);
        Assert.AreEqual(1, hot);
        Assert.AreEqual(RecordingState.NoClips, bench.Row().State);
        var saved = File.ReadAllLines(AnswersFile).Length;
        Assert.AreEqual(10 + 5, saved);
        Assert.IsLessThanOrEqualTo(saved + 4, fake.Requests().Count);
    }

    [TestMethod]
    public async Task Step7_OnlyUnreadableAnswersAreAskedAgainAlsoAfterRetry()
    {
        // 2 of 10 windows are fewer than a half; 3 of 5 of the shortlist are not.
        fake.Answer("score", FakeLlama.Bad, has: @"\[(40|100)\]", seed: 1).Answer("score", Score(50));
        fake.Answer("clips", Clips((300, 339, 70)), seed: 5).Answer("clips", FakeLlama.Bad, has: @"\[300–").Answer("clips", NoClips);
        fake.Answer("caption", """{"caption": ""}""");
        await bench.FillAsync();

        await RunAsync(code: 1);

        Assert.AreEqual((StepState.Failed, 3L), bench.Step(StepName.Selection) is var step ? (step.State, step.Attempts) : default);
        Assert.Contains("второй проход", step.Reason!);
        Assert.HasCount(10 + 2, fake.Requests("score")); // the second round asks the two, and they are readable then
        var bad = fake.Requests("clips").Where(r => FakeLlama.User(r).Contains("[300–")).GroupBy(FakeLlama.User).ToList();
        Assert.IsTrue(bad.Count >= 3 && bad.All(g => g.Select(FakeLlama.Seed).SequenceEqual([1, 2, 3])));
        Assert.HasCount(5 + (2 * bad.Count), fake.Requests("clips"));
        Assert.Contains($"ответы модели не разобраны: второй проход — {bad.Count} из 5", await RunAsync(command: "status"));

        await RunAsync(command: $"retry {Bench.First}");
        await RunAsync(); // seed 4, and then 5, which is readable
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);
        CollectionAssert.AreEqual(new[] { "" }, Read("SELECT caption FROM clips", r => r.GetString(0))); // CAP-4
    }

    [TestMethod]
    [DataRow(600, """{"clips": []}""", "модель не предложила ни одного клипа")]
    [DataRow(600, """{"clips": [{"start": 100, "end": 109, "score": 90, "caption": "", "reason": ""}]}""", "всё предложенное моделью короче минимума 20 с")]
    [DataRow(90, FakeLlama.Bad, null)]
    [DataRow(90, """{"clips": [{"start": "100", "end": 139, "score": 90, "caption": "", "reason": ""}]}""", null)]
    public async Task Sel14_NoClipsIsNotAnErrorUnlessAnAnswerIsUnreadable(int length, string second, string? reason)
    {
        seconds = length;
        chat = ""; // SEL-4
        fake.Answer("score", Score(50)).Answer("clips", second);
        await bench.FillAsync();

        await RunAsync(code: reason is null ? 1 : 0);

        Assert.AreEqual(reason is null ? RecordingState.Failed : RecordingState.NoClips, bench.Row().State);
        Assert.AreEqual(reason, bench.Row().NoClipsReason);
        Assert.IsEmpty(fake.Requests("caption"));
        Assert.AreEqual(0, bench.Count(StepName.Layout));
        Assert.DoesNotContain(Prompts.ChatNote, fake.Requests("clips")[0].GetRawText());
    }

    /// <summary>Four neighbours: three questions about pairs, four captions.</summary>
    private void GiveNeighbours() => fake.Answer("score", Score(50))
        .Answer("clips", Clips((0, 29, 90), (40, 69, 80), (80, 109, 70), (120, 149, 60)), Window(0)).Answer("clips", NoClips);

    [TestMethod]
    [DataRow("same_topic", "соседи — 3 из 3")]
    [DataRow("caption", "подписи — 4 из 4")]
    public async Task Step7_NoReadableAnswerAboutNeighboursOrCaptionsIsAFailure(string kind, string reason)
    {
        GiveNeighbours();
        fake.Answer(kind, FakeLlama.Bad).Answer("same_topic", """{"reason": "", "same_topic": false}""");
        await bench.FillAsync();

        await RunAsync(code: 1);

        Assert.AreEqual((StepState.Failed, 3L), bench.Step(StepName.Selection) is var step ? (step.State, step.Attempts) : default);
        Assert.Contains(reason, step.Reason!);
        Assert.AreEqual(0, Read("SELECT count(*) FROM clips", r => r.GetInt32(0)).Single());
    }

    [TestMethod]
    public async Task Step7_UnreadablePairStaysTwoClipsAndUnreadableCaptionIsEmpty()
    {
        GiveNeighbours();
        fake.Answer("same_topic", FakeLlama.Bad, has: @" 80\.").Answer("same_topic", """{"reason": "", "same_topic": true}""");
        fake.Answer("caption", FakeLlama.Bad, has: @" 80\.").Answer("caption", """{"caption": "своя"}""");
        await bench.FillAsync();

        await RunAsync();

        Assert.AreEqual("0-69 своя | 80-109  | 120-149 своя", string.Join(" | ", Read(
            "SELECT start_s, end_s, caption FROM clips ORDER BY start_s", r => $"{r[0]}-{r[1]} {r[2]}")));
    }

    [TestMethod]
    public async Task Ch2_NotesBelowTheLineOfBothCardsAreNotSent()
    {
        GiveClips();
        await bench.FillAsync("""
            {"name": "channel_one", "selection_card": "Карточка\n---\nзаметка", "caption_card": "Другая\n---\nзаметка", "camera": [[0, 0, 400, 300]]}
            """);

        await RunAsync();

        Assert.IsTrue(fake.Requests("clips").All(r => FakeLlama.User(r).Contains("Карточка")) && fake.Requests("caption").All(r => FakeLlama.User(r).Contains("Другая")));
        Assert.IsTrue(fake.Requests().All(r => !r.GetProperty("body").GetProperty("messages").GetRawText().Contains("заметка")));
    }

    [TestMethod]
    [DataRow("""{"selection_card": "Отбор", "caption_card": "Подпись"}""", "Отбор", "Подпись")]
    [DataRow("""{"selection_card": "Отбор"}""", "Отбор", "Отбор")]
    [DataRow("""{"selection_card": "Отбор", "caption_card": ""}""", "Отбор", "Отбор")]
    [DataRow("""{"selection_card": "Отбор", "caption_card": "---\nзаметки"}""", "Отбор", "Отбор")]
    [DataRow("""{"caption_card": "Подпись"}""", null, "Подпись")]
    [DataRow("""{"selection_card": "---\nзаметки", "caption_card": "Подпись"}""", null, "Подпись")]
    [DataRow("{}", null, null)]
    [DataRow("""{"selection_card": "", "caption_card": ""}""", null, null)]
    [DataRow("""{"selection_card": null, "caption_card": null}""", null, null)]
    public async Task Ch2_EachCardMayBeAbsent(string cards, string? selection, string? caption)
    {
        seconds = 60; // one window, its lines are all the speech
        fake.Answer("score", Score(50)).Answer("clips", Clips((0, 29, 90))).Answer("caption", """{"caption": ""}""");
        var profile = JsonNode.Parse(cards)!.AsObject();
        (profile["name"], profile["camera"]) = ("channel_one", "no_window");
        await bench.FillAsync(profile.ToJsonString());

        await RunAsync();

        Assert.AreEqual(Card(selection) + (selection is null ? "" : "Расшифровка:\n") + Lines(6, n => $"[{n}–{n + 9}] "), FakeLlama.User(fake.Requests("clips").Single()));
        Assert.AreEqual($"{Card(caption)}Расшифровка клипа:\n{Lines(3, _ => "")}\n\n{Prompts.CaptionReminder}", FakeLlama.User(fake.Requests("caption").Single()));

        static string Card(string? card) => card is null ? "" : $"Карточка канала:\n{card}\n\n";
        static string Lines(int count, Func<int, string> time) => string.Join('\n', Enumerable.Range(0, count).Select(n => $"{time(n * 10)}{Bait} {n * 10}."));
    }

    [TestMethod]
    [DataRow(10, "100-119 -")]
    [DataRow(20, "100-119 короче минимума 20 с")]
    public async Task Sel6_TheShortestClipIsThatOfTheProfile(int length, string expected)
    {
        fake.Answer("score", Score(50)).Answer("clips", Clips((100, 119, 90)), Window(0)).Answer("clips", NoClips).Answer("caption", """{"caption": ""}""");
        await bench.FillAsync($$"""{"name": "channel_one", "selection_card": "Карточка", "camera": [[0, 0, 400, 300]], "min_length": {{length}}}""");

        await RunAsync();

        Assert.AreEqual(expected, Read("SELECT start_s, end_s, ifnull(not_clip_reason, '-') FROM candidates", r => $"{r[0]}-{r[1]} {r[2]}").Single());
    }

    /// <summary>SET-5, CH-5: the setting of the moment when the selection began, in the questions, the clips and the journal; a change on the way is for the next one.</summary>
    [TestMethod]
    [DataRow(60, 180, "120-179", "до 60 секунд:", "обрезано до 60 с: 1")]
    [DataRow(180, 60, "120-189", "до 3 минут:")]
    public async Task Ch5_TheLongestClipIsTheOneCopiedIntoTheRecording(int before, int during, string clip, string asked, params string[] cut)
    {
        fake.Answer("score", Score(50)).Answer("clips", Clips((120, 189, 90)), Window(120)).Answer("clips", NoClips).Answer("caption", """{"caption": ""}""");
        await bench.FillAsync();
        SetLongest(before);
        onStart = () => SetLongest(during);

        await RunAsync();

        Assert.AreEqual(during, bench.Look(d => CommonSettings.Read(d.Connection)).MaxLength);
        Assert.IsTrue(fake.Requests("clips").All(r => r.GetProperty("body").GetProperty("messages")[0].GetProperty("content").GetString()!.Contains(asked)));
        Assert.AreEqual((clip, before, before, before), Read(
            """
            SELECT c.start_s || '-' || c.end_s, c.max_length_s, r.max_length_s, json_extract(j.settings, '$.max_length')
            FROM clips c JOIN recordings r ON r.id = c.recording_id JOIN journal j ON j.clip_id = c.id AND j.event = 'ClipCreated'
            """, r => (r.GetString(0).Replace(".0", ""), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3))).Single());
        CollectionAssert.AreEqual(cut, Read(ReasonsOf("CandidatesCut"), r => r.GetString(0)));
    }

    /// <summary>SEL-6, SEL-14: the model proposed enough, it was the longest clip that made it too short.</summary>
    [TestMethod]
    public async Task Sel6_TooShortBecauseOfTheLongestClipIsSaidSo()
    {
        const string reason = "после обрезки до 55 с короче минимума 50 с", none = "всё предложенное моделью отброшено по длине: от 50 до 55 с";
        fake.Answer("score", Score(50)).Answer("clips", Clips((100, 189, 90)), Window(0)).Answer("clips", NoClips);
        await bench.FillAsync("""{"name": "channel_one", "selection_card": "Карточка", "camera": [[0, 0, 400, 300]], "min_length": 50}""");
        SetLongest(55);

        await RunAsync();

        Assert.AreEqual($"100-149 {reason}", Read("SELECT start_s, end_s, not_clip_reason FROM candidates", r => $"{r[0]}-{r[1]} {r[2]}").Single());
        Assert.AreEqual(reason, Read(ReasonsOf("CandidateDropped"), r => r.GetString(0)).Single());
        Assert.AreEqual("обрезано до 55 с: 1", Read(ReasonsOf("CandidatesCut"), r => r.GetString(0)).Single());
        Assert.AreEqual(none, Read(ReasonsOf("FinishedWithoutClips"), r => r.GetString(0)).Single());
        Assert.Contains($"({none})", await RunAsync(command: "status"));
    }

    /// <summary>SEL-6, SEL-14: one was too short by itself, the other became so because of the longest clip.</summary>
    [TestMethod]
    public async Task Sel6_EachShortClipHasItsOwnReason()
    {
        fake.Answer("score", Score(50)).Answer("clips", Clips((0, 19, 80), (100, 189, 90)), Window(0)).Answer("clips", NoClips);
        await bench.FillAsync("""{"name": "channel_one", "selection_card": "Карточка", "camera": [[0, 0, 400, 300]], "min_length": 50}""");
        SetLongest(55);

        await RunAsync();

        CollectionAssert.AreEqual(new[] { "0-19 короче минимума 50 с", "100-149 после обрезки до 55 с короче минимума 50 с" },
            Read("SELECT start_s, end_s, not_clip_reason FROM candidates ORDER BY start_s", r => $"{r[0]}-{r[1]} {r[2]}"));
        Assert.AreEqual("всё предложенное моделью отброшено по длине: от 50 до 55 с", bench.Row().NoClipsReason);
        Assert.AreEqual("обрезано до 55 с: 1", Read(ReasonsOf("CandidatesCut"), r => r.GetString(0)).Single());
    }

    /// <summary>SEL-6: the number has the overlapped clips too, and its line belongs to the recording.</summary>
    [TestMethod]
    public async Task Sel6_TheNumberOfCutClipsCountsTheOverlappedOnes()
    {
        fake.Answer("score", Score(50)).Answer("clips", Clips((0, 99, 90), (10, 129, 80)), Window(0)).Answer("clips", NoClips).Answer("caption", """{"caption": ""}""");
        await bench.FillAsync();
        SetLongest(60);

        await RunAsync();

        CollectionAssert.AreEqual(new[] { "-", "пересёкся с лучшим" }, Read("SELECT ifnull(not_clip_reason, '-') FROM candidates ORDER BY start_s", r => r.GetString(0)));
        Assert.AreEqual((Bench.First, "обрезано до 60 с: 2"),
            Read("SELECT ifnull(recording_id, '-'), reason FROM journal WHERE event = 'CandidatesCut'", r => (r.GetString(0), r.GetString(1))).Single());
    }

    private static string ReasonsOf(string journalEvent) => $"SELECT reason FROM journal WHERE event = '{journalEvent}'";

    private void SetLongest(int seconds)
    {
        using var database = bench.Folder.Open(); // as the window: a connection of its own
        ClipLengthBlock.Save(database, $"{seconds}");
    }

    [TestMethod]
    public async Task Sel14_UnreadableWindowMayBeWhyThereAreNoClips()
    {
        fake.Answer("score", FakeLlama.Bad, has: @"\[40\]").Answer("score", Score(50)).Answer("clips", NoClips);
        await bench.FillAsync();

        await RunAsync(code: 1);

        Assert.Contains("клипов нет, а ответы модели разобраны не все: 1", bench.Step(StepName.Selection).Reason!);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("pii\tслово")]
    [DataRow("mat\t(")]
    public async Task Cap3_WithoutTheListOfSwearWordsNothingBegins(string? words)
    {
        GiveClips();
        if (words is null)
            File.Delete(WordsFile);
        else
            WriteWords(words);
        await bench.FillAsync();

        await RunAsync(code: 3);
        Assert.AreEqual((StepState.WaitsForSwearWords, 0L), bench.Step(StepName.Selection) is var step ? (step.State, step.Attempts) : default);
        Assert.IsEmpty(fake.Requests());

        WriteWords($"rude\t{Swear}");
        await RunAsync();
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);
    }

    [TestMethod]
    public async Task Cap3_NoPathToTheListIsAWaitToo()
    {
        Set(SelectionStep.SwearWordsSetting, null);
        await bench.FillAsync();

        await RunAsync(code: 3);

        Assert.AreEqual(StepState.WaitsForSwearWords, bench.Step(StepName.Selection).State);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("{")]
    public async Task Step3_SettingsThatCannotBeReadAreAnErrorAndNotAWaitForTheList(string? settings)
    {
        var file = Path.Combine(bench.Folder.Data.Root, "settings.json");
        File.Delete(file);
        if (settings is not null)
            File.WriteAllText(file, settings);
        await bench.FillAsync();

        await RunAsync(code: 1);

        Assert.AreEqual((StepState.Failed, 1L, "settings.json нет или он не читается"),
            bench.Step(StepName.Selection) is var step ? (step.State, step.Attempts, step.Reason) : default);
    }

    [TestMethod]
    public async Task Ch5_ProfileChangedDuringTheWaitForTheListIsTaken()
    {
        GiveClips();
        File.Delete(WordsFile);
        await bench.FillAsync();
        await RunAsync(code: 3);

        await bench.SetProfileAsync("""{"name": "channel_one", "selection_card": "Новая карточка", "camera": [[8, 8, 200, 100]]}""");
        WriteWords($"rude\t{Swear}");
        await RunAsync();

        Assert.IsTrue(fake.Requests("clips").All(r => FakeLlama.User(r).Contains("Новая карточка")));
        Assert.Contains("200", Read("SELECT json_extract(profile_selection, '$.camera') FROM recordings", r => r.GetString(0)).Single());
    }

    [TestMethod]
    public async Task Cmd5_StopInTheMiddleOfAnAnswerClosesTheServerAndIsNotAnAttempt()
    {
        fake.Answer("score", Score(50), has: @"\[0\]").Answer("score", Score(50), seconds: 120);
        await bench.FillAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);

        var run = Task.Run(() => Commands.RunAsync(["run"], bench.Folder.Data.Root, TextWriter.Null, stop.Token, around));
        while (!run.IsCompleted && !(File.Exists(AnswersFile) && new FileInfo(AnswersFile).Length > 0))
            await Task.Delay(50, TestContext.CancellationToken);
        await stop.CancelAsync();

        Assert.AreEqual(4, await run);
        Assert.IsTrue(fake.IsClosed);
        Assert.AreEqual((StepState.Queued, 0L), bench.Step(StepName.Selection) is var step ? (step.State, step.Attempts) : default);
        var saved = File.ReadAllText(AnswersFile);

        fake.Forget();
        GiveClips();
        await RunAsync();
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);
        Assert.StartsWith(saved, File.ReadAllText(AnswersFile));
    }

    [TestMethod]
    [DataRow(SelectionStep.ServerSetting)]
    [DataRow(SelectionStep.ModelSetting)]
    public async Task Settings_MissingNameIsAnErrorAtOnce(string name)
    {
        Set(name, null);
        await bench.FillAsync();

        await RunAsync(code: 1);

        Assert.AreEqual((1L, $"в settings.json нет пути {name}"), bench.Step(StepName.Selection) is var step ? (step.Attempts, step.Reason) : default);
    }

    [TestMethod]
    [DataRow(SelectionStep.ServerSetting, @"C:\no\such", "путь llama_server из settings.json не найден")]
    [DataRow(SelectionStep.ServerSetting, "settings.json", "путь llama_server из settings.json не найден")]
    [DataRow(SelectionStep.ModelSetting, @"C:\no\such", "путь selection_model из settings.json не найден")]
    [DataRow(SelectionStep.ModelSetting, "ffmpeg.exe", "нужен полный путь к selection_model в settings.json")]
    public async Task Settings_WrongPathIsAnErrorAtOnce(string name, string path, string reason)
    {
        Set(name, path);
        await bench.FillAsync();

        await RunAsync(code: 1);

        Assert.AreEqual((1L, reason), bench.Step(StepName.Selection) is var step ? (step.Attempts, step.Reason) : default);
    }

    /// <summary>ffmpeg is found and started, it is only not the model: an ordinary failure, three attempts.</summary>
    [TestMethod]
    public async Task Step3_ServerMayBeANameFromPath()
    {
        Set(SelectionStep.ServerSetting, "ffmpeg");
        await bench.FillAsync();

        await RunAsync(code: 1);

        Assert.AreEqual(3L, bench.Step(StepName.Selection).Attempts, bench.Step(StepName.Selection).Reason);
    }
}
