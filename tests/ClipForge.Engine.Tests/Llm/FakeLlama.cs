using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClipForge.Engine.Tests.Llm;

/// <summary>SEL-11: a program in place of llama-server.exe, fake_llama.py, with answers written beforehand.</summary>
internal sealed class FakeLlama : IDisposable
{
    public const string Bad = "не знаю";

    private readonly string folder = Directory.CreateTempSubdirectory("clipforge-test-").FullName;
    private readonly List<JsonObject> rules = [];

    public FakeLlama()
    {
        File.WriteAllText(Program, $"@python \"{Path.Combine(Path.GetDirectoryName(Here())!, "fake_llama.py")}\" \"{folder}\" %*\r\n");
        File.WriteAllText(Model, "");
        Save();
    }

    public string Program => Path.Combine(folder, "llama-server.cmd");
    public string Model => Path.Combine(folder, "model.gguf");

    /// <summary>"dies_after", "falls", "never_ready", "name": how the server itself behaves.</summary>
    public Dictionary<string, JsonNode> Behavior { get; } = [];

    /// <summary>The first rule that fits answers. Kinds: score, clips, same_topic, caption; the two questions about the speech: profanity, findings.</summary>
    /// <param name="has">A regular expression found in the question.</param>
    public FakeLlama Answer(string kind, string reply, string has = "", int? seed = null, double seconds = 0, int code = 200)
    {
        var rule = new JsonObject { ["kind"] = kind, ["has"] = has, ["reply"] = reply, ["seconds"] = seconds, ["code"] = code };
        if (seed is not null)
            rule["seed"] = seed;
        rules.Add(rule);
        Save();
        return this;
    }

    public void Forget()
    {
        rules.Clear();
        Behavior.Clear();
        Save();
    }

    public void Save()
    {
        var all = new JsonObject { ["rules"] = new JsonArray([.. rules.Select(r => r.DeepClone())]) };
        foreach (var (name, value) in Behavior)
            all[name] = value.DeepClone();
        File.WriteAllText(Path.Combine(folder, "rules.json"), all.ToJsonString());
    }

    /// <summary>What was asked, in the order of coming.</summary>
    public List<JsonElement> Requests(string? kind = null) => File.Exists(Path.Combine(folder, "requests.jsonl"))
        ? [.. File.ReadAllLines(Path.Combine(folder, "requests.jsonl")).Select(l => JsonDocument.Parse(l).RootElement)
            .Where(r => kind is null || r.GetProperty("kind").GetString() == kind)]
        : [];

    /// <summary>Has this path been asked for and answered: "/health", "/v1/models".</summary>
    public bool HasAnswered(string path) =>
        File.Exists(Path.Combine(folder, "looks.txt")) && File.ReadAllLines(Path.Combine(folder, "looks.txt")).Contains(path);

    public static string User(JsonElement request) => request.GetProperty("body").GetProperty("messages")[1].GetProperty("content").GetString()!;
    public static int Seed(JsonElement request) => request.GetProperty("body").GetProperty("seed").GetInt32();

    public List<string> Arguments => [.. Start.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()!)];

    public bool IsClosed
    {
        get
        {
            try
            {
                using var process = Process.GetProcessById(Start.GetProperty("id").GetInt32());
                return process.HasExited || process.StartTime > File.GetLastWriteTime(Path.Combine(folder, "start.json")); // the number of another one
            }
            catch (ArgumentException)
            {
                return true;
            }
        }
    }

    private JsonElement Start => JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "start.json"))).RootElement;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static string Here([CallerFilePath] string path = "") => path;
}
