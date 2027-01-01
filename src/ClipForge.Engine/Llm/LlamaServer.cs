using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Selection;

namespace ClipForge.Engine.Llm;

/// <summary>The model cannot answer any more; what the step says about it.</summary>
public sealed class ModelStoppedException(StepResult result) : Exception
{
    public StepResult Result => result;
}

/// <param name="File">llama-server.exe.</param>
/// <param name="Model">The .gguf file.</param>
public sealed record LlamaStart(string File, string Model)
{
    /// <summary>SEL-1: questions at once, and tokens for each of them.</summary>
    public const int Slots = 4, SlotTokens = 6144;

    /// <summary>DON-3: the size of a picture for the model, as in stage 1.</summary>
    public const int ImageTokens = 1024;

    /// <summary>Questions at once and tokens for all of them together, when the step has measured others.</summary>
    public int Parallel { get; init; } = Slots;
    public int Context { get; init; } = Slots * SlotTokens;

    /// <summary>How the server is told not to think; two ways, and a step keeps the one it has measured.</summary>
    public IReadOnlyList<string> NoThinking { get; init; } = ["--reasoning-budget", "0"];

    /// <summary>For a model that sees pictures: its second file, mmproj.</summary>
    public string? Projector { get; init; }

    public TechLog? Log { get; init; }
    public CardGuard? Card { get; init; }

    /// <summary>RUN-3.</summary>
    public TimeSpan ReadyLimit { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan AnswerLimit { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>RUN-6: one start of llama-server, only for this PC and only for this step; dispose closes it.</summary>
public sealed class LlamaServer : IAsyncDisposable
{
    private readonly LlamaStart start;
    private readonly RunningProgram program;
    private readonly HttpClient http;
    // Known only to this start: another program on the same port has another name, and nobody else may ask our server.
    private readonly string name = Guid.NewGuid().ToString("N"), key = Guid.NewGuid().ToString("N");
    private volatile bool asked;

    private LlamaServer(LlamaStart start, CancellationToken cancel)
    {
        this.start = start;
        var port = FreePort();
        // No proxy: the questions hold speech and must not leave the PC. The limits are counted here (STEP-9).
        http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        program = RunningProgram.Start(new ProgramStart(start.File,
        [
            "-m", start.Model, "-ngl", "99", "-c", $"{start.Context}", "-np", $"{start.Parallel}",
            "--host", "127.0.0.1", "--port", $"{port}", "--alias", name, "--no-webui", "--no-slots", "--offline",
            .. start.NoThinking,
            "-lv", "2", // LOG-2: warnings and errors only, no lines about requests
            .. start.Projector is null ? Array.Empty<string>() : ["--mmproj", start.Projector, "--image-max-tokens", $"{LlamaStart.ImageTokens}"],
        ])
        {
            Environment = new Dictionary<string, string> { ["LLAMA_API_KEY"] = key },
            Card = start.Card,
            // LOG-2: "got exception: …" and other errors may quote the question, and speech looks like any other words.
            ForLog = line => asked ? $"a line of the server, {line.Length} characters, not written: it may quote a question" : line,
        }, start.Log, cancel);
    }

    /// <summary>Returns when the model is loaded.</summary>
    /// <exception cref="ModelStoppedException" />
    public static async Task<LlamaServer> StartAsync(LlamaStart start, CancellationToken cancel)
    {
        var server = new LlamaServer(start, cancel);
        try
        {
            await WithinAsync(server.ReadyAsync, start.ReadyLimit, "модель не загрузилась", cancel);
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    /// <summary>The text of the answer, readable or not.</summary>
    /// <exception cref="ModelStoppedException" />
    public Task<string> AskAsync(Question question, double temperature, long seed, CancellationToken cancel) =>
        AskAsync(question, null, temperature, seed, cancel);

    /// <param name="jpeg">A picture that goes with the question; the server needs <see cref="LlamaStart.Projector"/> for it.</param>
    /// <exception cref="ModelStoppedException" />
    public Task<string> AskAsync(Question question, byte[]? jpeg, double temperature, long seed, CancellationToken cancel)
    {
        asked = true;
        JsonNode user = jpeg is null ? question.User : new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = question.User },
            new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) },
            });
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(
            [
                .. question.System == "" ? Array.Empty<JsonNode>() : [new JsonObject { ["role"] = "system", ["content"] = question.System }],
                new JsonObject { ["role"] = "user", ["content"] = user },
            ]),
            ["temperature"] = temperature,
            ["seed"] = seed,
            ["max_tokens"] = question.MaxTokens,
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "reply", ["schema"] = JsonNode.Parse(question.Schema) },
            },
        };
        return WithinAsync(async stop =>
        {
            try
            {
                using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = await http.PostAsync("/v1/chat/completions", content, stop);
                if (!response.IsSuccessStatusCode) // the text of the error may quote the question (LOG-2)
                    throw new ModelStoppedException(new StepResult.Failed($"сервер модели ответил кодом {(int)response.StatusCode}"));
                var answer = await response.Content.ReadFromJsonAsync<JsonElement>(stop);
                return answer.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            }
            catch (Exception e) when (e is HttpRequestException or IOException)
            {
                // Most likely the server is gone, and it knows why: closed by the guard, stopped, fallen.
                await Task.WhenAny(program.Completion, Task.Delay(TimeSpan.FromSeconds(20), stop));
                throw new ModelStoppedException(program.Completion.IsCompleted ? await EndAsync() : new StepResult.Failed("сервер модели оборвал ответ"));
            }
        }, start.AnswerLimit, "модель не ответила", cancel);
    }

    public async ValueTask DisposeAsync()
    {
        await program.DisposeAsync();
        http.Dispose();
    }

    private async Task<bool> ReadyAsync(CancellationToken cancel)
    {
        while (true)
        {
            if (program.Completion.IsCompleted)
                throw new ModelStoppedException(await EndAsync());
            using var look = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            look.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var health = await http.GetAsync("/health", look.Token);
                // Whoever answers must be the program just started: a stranger may have taken the port meanwhile.
                if (health.IsSuccessStatusCode
                    && (await http.GetFromJsonAsync<JsonElement>("/v1/models", look.Token)).GetProperty("data")[0].GetProperty("id").GetString() == name)
                    return true;
            }
            catch (Exception e) when (!cancel.IsCancellationRequested)
            {
                if (e is not (HttpRequestException or IOException or OperationCanceledException)) // not our kind of answer: a stranger
                    start.Log?.Write("the port of the model", e);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancel);
        }
    }

    private async Task<StepResult> EndAsync() => StepResult.Of(await program.Completion) ?? new StepResult.Failed("сервер модели закрылся сам");

    /// <summary>RUN-3 with the clock of STEP-9: after a sleep of the PC the limit is counted anew.</summary>
    private static async Task<T> WithinAsync<T>(Func<CancellationToken, Task<T>> work, TimeSpan limit, string otherwise, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var clock = new HangClock(new HangLimit(limit), TimeProvider.System);
        var task = work(stop.Token);
        while (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None)) != task)
        {
            if (!clock.IsHung())
                continue;
            await stop.CancelAsync();
            await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new ModelStoppedException(new StepResult.Failed($"{otherwise} за {limit.TotalMinutes:0.#} мин"));
        }

        return await task;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
