using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Selection;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Llm;

[TestClass]
public sealed class AnswersTests : IDisposable
{
    private static readonly Question One = new("s", "u", "{}", 200);

    private readonly TestFolder folder = new();
    private readonly Database database;
    private readonly List<(string User, double Temperature, long Seed)> asked = [];
    private string reply = "хорошо";

    public AnswersTests() => database = folder.OpenFilled();

    public TestContext TestContext { get; set; } = null!;
    private string File => folder.Data.Answers(TestFolder.Recording);

    public void Dispose()
    {
        database.Dispose();
        folder.Dispose();
    }

    private StepJob Job() => new(database, Queue.Read(database).Single().Steps.Single(s => s.Name == StepName.Selection));

    /// <summary>A new start of the step asks these questions; an answer with "хорошо" is readable.</summary>
    private async Task<string?[]> AskAsync(params Question[] questions) => await AskAsync("model.gguf", questions);

    private async Task<string?[]> AskAsync(string model, params Question[] questions)
    {
        using var answers = new Answers(Job(), StepName.Selection, model, (q, temperature, seed, _) =>
        {
            lock (asked)
                asked.Add((q.User, temperature, seed));
            return Task.FromResult(reply);
        });
        return await answers.AskAllAsync("вид", questions, r => r.Contains("хорошо"), TestContext.CancellationToken);
    }

    private void NewRound() => database.Write(_ => database.Connection.Execute("UPDATE steps SET round = 0"));

    [TestMethod]
    public async Task Step6_AnyLetterOfTheQuestionIsANewQuestion()
    {
        await AskAsync(One);
        await AskAsync(One);
        Assert.HasCount(1, asked);

        await AskAsync(One with { System = "S" }, One with { User = "U" }, One with { Schema = "{ }" }, One with { MaxTokens = 201 });
        await AskAsync("other.gguf", One);
        Assert.HasCount(6, asked);

        using var ofAnotherStep = new Answers(Job(), StepName.AlertTexts, "model.gguf", (_, _, _, _) => Task.FromResult("хорошо, другой шаг"));
        Assert.AreEqual("хорошо, другой шаг", await ofAnotherStep.AskAsync("вид", One, _ => true, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Step6_TornLastLineIsAskedAgainAndHurtsNobody()
    {
        await AskAsync(One, One with { User = "второй" });
        var text = System.IO.File.ReadAllBytes(File);
        System.IO.File.WriteAllBytes(File, text[..^12]); // in the middle of a letter or of a word

        await AskAsync(One, One with { User = "второй" });
        await AskAsync(One, One with { User = "второй" });

        Assert.HasCount(3, asked);
    }

    [TestMethod]
    public async Task Step7_UnreadableIsAskedOncePerRoundWithANewSeed()
    {
        reply = "плохо";
        Assert.IsNull((await AskAsync(One))[0]);
        Assert.IsNull((await AskAsync(One))[0]); // a stop, the same round
        CollectionAssert.AreEqual(new[] { ("u", 0.0, 1L) }, asked);

        NewRound();
        await AskAsync(One);
        NewRound();
        reply = "хорошо";
        Assert.AreEqual("хорошо", (await AskAsync(One))[0]);
        NewRound();
        await AskAsync(One);

        CollectionAssert.AreEqual(new[] { ("u", 0.0, 1L), ("u", 0.2, 2L), ("u", 0.2, 3L) }, asked);
        Assert.AreEqual(4, Job().Round);
    }

    [TestMethod]
    public async Task Step7_StatusCountsOnlyTheLastModelAndQuestions()
    {
        reply = "плохо";
        await AskAsync("former.gguf", One, One with { User = "второй" });
        Assert.AreEqual("вид — 2 из 2", Answers.Unreadable(File));

        await AskAsync(One);
        Assert.AreEqual("вид — 1 из 1", Answers.Unreadable(File));

        System.IO.File.WriteAllText(File, System.IO.File.ReadAllText(File).Replace(Prompts.Version, "former"));
        reply = "хорошо";
        await AskAsync(One with { User = "новый" });
        Assert.IsNull(Answers.Unreadable(File));
    }

    /// <summary>The answers of the real run of 26.12.2026 have no step and no model in their lines.</summary>
    [TestMethod]
    public async Task Step6_LinesWithoutTheModelAreStillAnswers()
    {
        await AskAsync(One);
        var row = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(File))!.AsObject();
        Assert.IsTrue(row.Remove("step") && row.Remove("by"));
        System.IO.File.WriteAllText(File, row.ToJsonString() + "\n");

        Assert.AreEqual("хорошо", (await AskAsync(One))[0]);
        Assert.HasCount(1, asked);
    }

    [TestMethod]
    public async Task Gpu4_OnlyAFirstOrAFirstReadableAnswerIsAnAdvance()
    {
        async Task<long> StopsAfter(string answer, Question question)
        {
            database.Write(_ => database.Connection.Execute("UPDATE steps SET gpu_stops = 2"));
            reply = answer;
            await AskAsync(question);
            return database.Connection.Scalar<long>("SELECT gpu_stops FROM steps WHERE name = 'Selection'");
        }

        Assert.AreEqual(0, await StopsAfter("плохо", One));
        NewRound();
        Assert.AreEqual(2, await StopsAfter("плохо", One));
        NewRound();
        Assert.AreEqual(0, await StopsAfter("хорошо", One));
        Assert.AreEqual(2, await StopsAfter("хорошо", One));
    }

    [TestMethod]
    [DataRow(1, 1, true, true)]
    [DataRow(2, 1, true, true)]
    [DataRow(3, 1, true, false)]
    [DataRow(1, 1, false, false)]
    [DataRow(3, 3, false, true)]
    [DataRow(3, 2, false, false)]
    [DataRow(20, 2, true, false)]
    [DataRow(20, 3, true, true)]
    [DataRow(20, 2, false, false)]
    [DataRow(20, 3, false, true)]
    [DataRow(0, 0, true, false)]
    public void Step7_HowManyUnreadableAreTooMany(int all, int bad, bool isPass, bool tooMany) =>
        Assert.AreEqual(tooMany, Answers.AreTooMany(all, bad, isPass));
}
