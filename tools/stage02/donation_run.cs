#:project ../../src/ClipForge.Engine/ClipForge.Engine.csproj
#:property PublishAot=false
// DON-5 and DON-6 on the recordings of stage 1, which are read and never changed. Prints numbers only.
//   dotnet run tools/stage02/donation_run.cs same <data\stage01>                          DON-5: the words marked here and by Python
//   dotnet run tools/stage02/donation_run.cs run <data\stage01> <own data folder> <python.exe> <llama-server.exe> <model> <mmproj>
//                                                    the real steps "alerts" and "alert texts" in the real loop, then marked.json
//   dotnet run tools/stage02/donation_run.cs run ... --windows    without the model: only the windows, on the processor
//   dotnet run tools/stage02/donation_run.cs run ... --saved      without the model: the windows anew, their texts from the answers.jsonl of an
//                                                    earlier run, copied to <own data folder>\recordings\N; a missing answer is an error.
//                                                    A folder that has a base already is refused: its old windows would look like new ones
// After a change of worker\ add --no-cache after "run": dotnet does not see that these files are newer.
// Started again after a stop, it goes on. Recording N is К1-ЗN. Every reading of the video card goes to card.csv.
// Then: donation_check.py.
using System.Runtime.InteropServices;
using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Selection;

var json = new JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
JsonElement Json(string path) => JsonDocument.Parse(File.ReadAllText(path)).RootElement;
string Speech(string stage1, string n) => Path.Combine(stage1, "check06", "transcripts", $"К1-З{n}__large-v3__b8.jsonl");

if (args is ["same", var saved])
{
    foreach (var n in new[] { "1", "2", "3", "4" })
    {
        var windows = Json(Path.Combine(saved, "check15", $"alerts_К1-З{n}.json")).EnumerateArray().ToList();
        var words = Transcript.Read(Speech(saved, n));
        var python = new bool[words.Count];
        foreach (var w in windows.Select(w => w.GetProperty("words")).Where(w => w.ValueKind == JsonValueKind.Array))
            Array.Fill(python, true, w[0].GetInt32(), w[1].GetInt32() - w[0].GetInt32() + 1);
        var here = Donations.Mark(words, windows.Select(w => new ShownDonation(w.GetProperty("s").GetDouble(), w.GetProperty("e").GetDouble(), w.GetProperty("text").GetString()!)));
        Console.WriteLine($"recording {n}: windows {windows.Count}, words {words.Count}, marked by Python {python.Count(p => p)}, "
            + $"here {here.Count(w => w.Donation)}, different {here.Zip(python).Count(x => x.First.Donation != x.Second)}");
    }
    return 0;
}

if (args is not ["run", var stage1, var own, var python3, var server, var model, var projector, .. var rest])
    return 2;
if (rest.Contains("--saved") && File.Exists(Path.Combine(own, "clipforge.db")))
{
    Console.Error.WriteLine("--saved needs a folder without a base: only recordings\\N\\answers.jsonl of the earlier run");
    return 2;
}
Directory.CreateDirectory(own);
File.WriteAllText(Path.Combine(own, "settings.json"), JsonSerializer.Serialize(new Dictionary<string, string>
{
    ["python"] = python3,
    ["ffmpeg"] = "ffmpeg",
    [SelectionStep.ServerSetting] = server,
    [AlertTextsStep.ModelSetting] = model,
    [AlertTextsStep.ProjectorSetting] = projector,
}, json));
var profile = Path.Combine(own, "profile.json");
File.WriteAllText(profile, JsonSerializer.Serialize(new Dictionary<string, object>
{
    ["name"] = "k1",
    ["selection_card"] = "not used",
    ["camera"] = new[] { new[] { 0, 0, 400, 300 } }, // never looked at: no clips are made here
    ["donation_area"] = new[] { 300, 8, 1320, 260 }, // TEXT of stage01/check15_donations/run.py
    ["donation_template"] = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(stage1, "check15", "rub.png"))),
}, json));

// A second name of the same file: the recording of 26 GB is neither copied nor changed.
Task<StepResult> Video(StepJob job)
{
    var to = job.Folder.Video(job.Recording);
    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
    if (!File.Exists(to) && !Native.CreateHardLink(to, Path.Combine(stage1, "check05", $"К1-З{job.Recording}", $"К1-З{job.Recording}_full.mp4"), 0))
        throw new IOException("no link to the recording");
    return Task.FromResult<StepResult>(new StepResult.Done());
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var around = new Surroundings
{
    Steps = [.. Enum.GetValues<StepName>().Select(name => name switch
    {
        StepName.AlertWindows => new AlertWindowsStep(),
        StepName.AlertTexts when rest is [] => (IStep)new AlertTextsStep(),
        StepName.Video => new Given(name, Video),
        StepName.Speech => new Given(name, job =>
        {
            File.Copy(Speech(stage1, job.Recording), job.Folder.Transcript(job.Recording), overwrite: true);
            return Task.FromResult<StepResult>(new StepResult.Done());
        }),
        StepName.Selection => new Given(name, job => // the marks as the selection gets them; then the recording ends here
        {
            var words = AlertTextsStep.Mark(job, Transcript.Read(job.Folder.Transcript(job.Recording)));
            File.WriteAllText(Path.Combine(job.Folder.Recording(job.Recording), "marked.json"), JsonSerializer.Serialize(words, json));
            File.WriteAllText(Path.Combine(job.Folder.Recording(job.Recording), "shown.json"), JsonSerializer.Serialize(AlertTextsStep.Shown(job), json));
            return Task.FromResult<StepResult>(new StepResult.Error("the end of the run"));
        }),
        StepName.AlertTexts when rest.Contains("--saved") => new Given(name, _ => Task.FromResult<StepResult>(new StepResult.Done())),
        // Without the model the recording stops before its texts, which a later full run asks.
        StepName.AlertTexts => new Given(name, _ => Task.FromResult<StepResult>(new StepResult.Error("the end of the run"))),
        _ => new Given(name, _ => Task.FromResult<StepResult>(new StepResult.Done())),
    })],
    Card = new Recorded(Path.Combine(own, "card.csv")),
};
Console.WriteLine($"process {Environment.ProcessId}");
Task<int> Do(params string[] command) => Commands.RunAsync(command, own, new Stamped(Console.Out), stop.Token, around);
await Do("channel", "set", profile);
foreach (var recording in "32451")
{
    await Do("add", "k1", $"{recording}");
    await Do("retry", $"{recording}"); // after a run with --windows; otherwise it refuses
}
var code = await Do("run");
await Do("status");
return code;

static class Native
{
    [DllImport("kernel32", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateHardLink(string name, string existing, nint reserved);
}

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
