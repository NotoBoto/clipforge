using System.Net;
using System.Text.Json.Nodes;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Selection;

namespace ClipForge.Engine.Tests.Llm;

[TestClass]
public sealed class LlamaServerTests : IDisposable
{
    private static readonly Question Question = new("задание", "речь «ёж»", Prompts.FirstSchema, 200);

    private readonly FakeLlama fake = new();

    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Cancel => TestContext.CancellationToken;
    private LlamaStart Start => new(fake.Program, fake.Model);

    public void Dispose() => fake.Dispose();

    [TestMethod]
    public async Task Sel11_WholeRequestIsThatOfStage1()
    {
        fake.Answer("score", "{\"score\": 5}");
        await using (var server = await LlamaServer.StartAsync(Start, Cancel))
        {
            Assert.AreEqual("{\"score\": 5}", await server.AskAsync(Question, 0, 1, Cancel));
            await server.AskAsync(Question, 0.2, 3, Cancel);
            Assert.IsFalse(fake.IsClosed);
        }

        Assert.IsTrue(fake.IsClosed); // RUN-6
        var requests = fake.Requests();
        Assert.IsTrue(requests.All(r => r.GetProperty("path").GetString() == "/v1/chat/completions" && r.GetProperty("key").GetBoolean()));
        const string Expected = """
            {"messages": [{"role": "system", "content": "задание"}, {"role": "user", "content": "речь «ёж»"}], "temperature": <t>, "seed": <s>, "max_tokens": 200, "chat_template_kwargs": {"enable_thinking": false}, "response_format": {"type": "json_schema", "json_schema": {"name": "reply", "schema": <schema>}}}
            """;
        string[] expected = [.. new[] { ("0", "1"), ("0.2", "3") }.Select(x =>
            Expected.Replace("<t>", x.Item1).Replace("<s>", x.Item2).Replace("<schema>", Prompts.FirstSchema))];
        CollectionAssert.AreEqual(expected, requests.Select(r => r.GetProperty("body").GetRawText()).ToArray());

        var arguments = string.Join(' ', fake.Arguments);
        foreach (var part in new[] { $"-m {fake.Model}", "-c 24576 -np 4", "--host 127.0.0.1", "--reasoning-budget 0", "-lv 2", "--offline" })
            Assert.Contains(part, arguments);
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    [DataRow("name", "\"чужой\"", "не загрузилась", "/v1/models")] // RUN-6: a stranger answers on the port
    [DataRow("never_ready", "true", "не загрузилась", "/health")]
    [DataRow("falls", "true", "кодом 3", null)]
    public async Task Run6_OnlyTheStartedProgramIsReady(string what, string value, string reason, string? answered)
    {
        fake.Behavior[what] = JsonNode.Parse(value)!;
        fake.Save();

        // A program that falls is waited for, not timed. Elsewhere the limit is the point, so it is short; Python on a busy PC may
        // begin later than that, and then nothing was refused yet: again with a longer limit.
        ModelStoppedException stopped;
        var limit = TimeSpan.FromSeconds(3);
        do
        {
            var start = answered is null ? Start : Start with { ReadyLimit = limit };
            stopped = await Assert.ThrowsExactlyAsync<ModelStoppedException>(() => LlamaServer.StartAsync(start, Cancel));
            limit *= 3;
        }
        while (answered is not null && !fake.HasAnswered(answered));

        Assert.Contains(reason, ((StepResult.Failed)stopped.Result).Reason);
        Assert.IsTrue(fake.IsClosed);
    }

    [TestMethod]
    [DataRow(60.0, 200, "не ответила")] // RUN-3
    [DataRow(0.0, 500, "кодом 500")]
    public async Task Run3_AnswerThatDoesNotComeIsAFailure(double seconds, int code, string reason)
    {
        fake.Answer("score", "", seconds: seconds, code: code);
        var logs = Directory.CreateTempSubdirectory("clipforge-test-").FullName;
        ModelStoppedException stopped;
        using (var log = TechLog.ForStep(logs, "Selection"))
        await using (var server = await LlamaServer.StartAsync((code == 200 ? Start with { AnswerLimit = TimeSpan.FromSeconds(2) } : Start) with { Log = log }, Cancel))
            stopped = await Assert.ThrowsExactlyAsync<ModelStoppedException>(() => server.AskAsync(Question, 0, 1, Cancel));

        var written = string.Concat(Directory.GetFiles(logs).Select(File.ReadAllText));
        Directory.Delete(logs, recursive: true);
        Assert.Contains("warning: a line of the server", written); // before the first question: why a model does not load
        Assert.Contains("not written: it may quote a question", written);
        Assert.DoesNotContain("ёж", written); // LOG-2: the server has quoted the question in its output too
        var said = ((StepResult.Failed)stopped.Result).Reason;
        Assert.Contains(reason, said);
        Assert.DoesNotContain("ёж", said + stopped); // LOG-2: the server has quoted the question
    }

    /// <summary>LOG-2: the questions hold speech and never go through a proxy of the PC.</summary>
    [TestMethod]
    public async Task Log2_TheProxyOfThePcIsNotAsked()
    {
        fake.Answer("score", "{}");
        var (before, proxy) = (HttpClient.DefaultProxy, new Asked());
        HttpClient.DefaultProxy = proxy;
        try
        {
            await using var server = await LlamaServer.StartAsync(Start, Cancel);
            await server.AskAsync(Question, 0, 1, Cancel);
        }
        finally
        {
            HttpClient.DefaultProxy = before;
        }

        Assert.AreEqual(0, proxy.Times);
    }

    /// <summary>Counts the questions and takes no request: other tests go on at the same time.</summary>
    private sealed class Asked : IWebProxy
    {
        public int Times { get; private set; }
        public ICredentials? Credentials { get; set; }
        public Uri? GetProxy(Uri destination) => null;

        public bool IsBypassed(Uri host)
        {
            Times++;
            return true;
        }
    }
}
