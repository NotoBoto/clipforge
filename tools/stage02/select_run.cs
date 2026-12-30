#:project ../../src/ClipForge.Engine/ClipForge.Engine.csproj
#:property PublishAot=false
// SEL-12, step 2: the real step "selection" in the real loop on the five recordings of stage 1. Prints no speech.
//   dotnet run tools/stage02/select_run.cs <folder of data\stage01> <own data folder> <llama-server.exe> <model.gguf>
// Started again after a stop, it goes on. The other steps only hand over the files of stage 1, which are read and never
// changed; recording N is К1-ЗN. Every reading of the video card goes to card.csv. Then: select_dozens.py.
using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Selection;

if (args is not [var stage1, var own, var server, var model])
    return 2;
Directory.CreateDirectory(own);
var json = new JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
File.WriteAllText(Path.Combine(own, "settings.json"), JsonSerializer.Serialize(new Dictionary<string, string>
{
    [SelectionStep.ServerSetting] = server,
    [SelectionStep.ModelSetting] = model,
    [SelectionStep.SwearWordsSetting] = Path.Combine(stage1, "check13", "dict", "words.tsv"),
}, json));
var profile = Path.Combine(own, "profile.json");
File.WriteAllText(profile, JsonSerializer.Serialize(new Dictionary<string, object>
{
    ["name"] = "k1",
    ["selection_card"] = File.ReadAllText(Path.Combine(stage1, "check08", "channel_К1.md")),
    ["caption_card"] = File.ReadAllText(Path.Combine(stage1, "check07", "captions_varied_2512", "card.md")),
    ["camera"] = new[] { new[] { 0, 0, 400, 300 } }, // never looked at: the clips are not made here
}, json));

Task<StepResult> Speech(StepJob job)
{
    Give(Path.Combine(stage1, "check06", "transcripts", $"К1-З{job.Recording}__large-v3__b8.jsonl"), job.Folder.Transcript(job.Recording));
    return Task.FromResult<StepResult>(new StepResult.Done());
}

Task<StepResult> Chat(StepJob job)
{
    var name = $"К1-З{job.Recording}";
    Give(job.Recording == "5" ? Path.Combine(stage1, "check07", "fresh_2412", $"{name}_chat_before3h.txt")
        : Path.Combine(stage1, "check03", name, $"{name}_chat_d1.txt"), job.Folder.Chat(job.Recording));
    return Task.FromResult<StepResult>(new StepResult.Done(save =>
    {
        using var command = save.Connection!.CreateCommand();
        command.CommandText = "UPDATE recordings SET chat = 'yes' WHERE id = $id";
        command.Parameters.AddWithValue("$id", job.Recording);
        command.ExecuteNonQuery();
    }));
}

static void Give(string from, string to)
{
    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
    File.Copy(from, to, overwrite: true);
}

// As read_words of stage01/check07_moments/run.py: by time.
List<Word> Mark(StepJob job, List<Word> words)
{
    var spans = File.ReadLines(Path.Combine(stage1, "check15", "marked", $"К1-З{job.Recording}.jsonl")).Where(l => l.Trim().Length > 0)
        .Select(l => JsonDocument.Parse(l).RootElement).Where(r => r.GetProperty("speaker").GetString() == "donation")
        .Select(r => (Start: r.GetProperty("s").GetDouble(), End: r.GetProperty("e").GetDouble())).Order().ToList();
    return [.. words.Select(w => w with
    {
        Donation = spans.FindLastIndex(s => s.Start <= w.Start + 0.01) is >= 0 and var n && w.End <= spans[n].End + 0.01,
    })];
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var around = new Surroundings
{
    Steps = [.. Enum.GetValues<StepName>().Select(name => name switch
    {
        StepName.Selection => (IStep)new SelectionStep { MarkDonations = Mark },
        StepName.Speech => new Given(name, Speech),
        StepName.Chat => new Given(name, Chat),
        _ => new Given(name, _ => Task.FromResult<StepResult>(new StepResult.Done())),
    })],
    Card = new Recorded(Path.Combine(own, "card.csv")),
};
Console.WriteLine($"process {Environment.ProcessId}");
Task<int> Do(params string[] command) => Commands.RunAsync(command, own, new Stamped(Console.Out), stop.Token, around);
await Do("channel", "set", profile);
foreach (var recording in "12345")
    await Do("add", "k1", $"{recording}");
var code = await Do("run");
await Do("status");
return code;

sealed class Given(StepName name, Func<StepJob, Task<StepResult>> work) : IStep
{
    public StepName Name => name;
    public IReadOnlyList<StepFile> Files(StepJob job) => [];
    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) => work(job);
}

sealed class Recorded(string file) : ICardMeter
{
    private readonly NvidiaSmi card = new();

    public async Task<CardReading?> ReadAsync(CancellationToken cancel)
    {
        var now = await card.ReadAsync(cancel);
        File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss},{now?.UsedMiB},{now?.TemperatureC}\n");
        return now;
    }
}

sealed class Stamped(TextWriter to) : StringWriter
{
    public override void WriteLine(string? value) => to.WriteLine($"{DateTime.Now:HH:mm:ss} {value}");
}
