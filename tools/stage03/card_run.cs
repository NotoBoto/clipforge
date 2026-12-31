#:project ../../src/ClipForge.Engine/ClipForge.Engine.csproj
#:property PublishAot=false
// PROBE-4: one selection on the recording that lies ready in <own data folder>, and the clips of its new moments. Called by card_probe.py.
//   dotnet run tools/stage03/card_run.cs <own data folder> card|none [selftest]
// "none": without both cards of the channel. known.json: [[start, end]] of the moments that need no clip. "selftest": the video card is not
// asked, a clip is an empty file.
using System.Text.Json;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Data;
using ClipForge.Engine.Processes;

if (args is not [var own, "card" or "none", .. [] or ["selftest"]])
    return 2;
var (bare, test) = (args[1] == "none", args.Length == 3);
Console.OutputEncoding = System.Text.Encoding.UTF8;
var known = JsonDocument.Parse(File.ReadAllText(Path.Combine(own, "known.json"))).RootElement.EnumerateArray()
    .Select(k => (Start: k[0].GetDouble(), End: k[1].GetDouble())).ToList();

bool IsKnown(StepJob job)
{
    using var command = job.Database.Connection.CreateCommand();
    command.CommandText = "SELECT start_s, end_s FROM clips WHERE id = $id";
    command.Parameters.AddWithValue("$id", job.Clip.ToString());
    using var row = command.ExecuteReader();
    row.Read();
    var (start, end) = (row.GetDouble(0), row.GetDouble(1));
    return known.Any(k => Math.Abs(k.Start - start) <= 2 && Math.Abs(k.End - end) <= 2); // NEAR of select_dozens.py
}

// The files are already here; only the base has to know that there is a chat.
Task<StepResult> Chat(StepJob job) => Task.FromResult<StepResult>(new StepResult.Done(save =>
{
    using var command = save.Connection!.CreateCommand();
    command.CommandText = "UPDATE recordings SET chat = 'yes' WHERE id = $id";
    command.Parameters.AddWithValue("$id", job.Recording);
    command.ExecuteNonQuery();
}));

Task<StepResult> Empty(StepJob job)
{
    Directory.CreateDirectory(job.Folder.Clips);
    File.WriteAllText(job.Folder.Clip(job.Clip), "");
    return Task.FromResult<StepResult>(new StepResult.Done());
}

var product = new Surroundings();
var around = product with
{
    Steps = [.. product.Steps.Select(step => step.Name switch
    {
        StepName.Selection => (IStep)new SelectionStep
        {
            MarkDonations = AlertTextsStep.Mark,
            ProfileOf = job => bare ? job.Profile with { SelectionCard = "", CaptionCard = null } : job.Profile,
        },
        StepName.Layout or StepName.Render => new OnlyNew(test ? new Given(step.Name, Empty) : step, IsKnown),
        StepName.Chat => new Given(step.Name, Chat),
        _ => new Given(step.Name, _ => Task.FromResult<StepResult>(new StepResult.Done())),
    })],
    Card = test ? new NoCard() : product.Card,
};
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
Task<int> Do(params string[] command) => Commands.RunAsync(command, own, Console.Out, stop.Token, around);
var profile = Path.Combine(own, "profile.json");
if (await Do("channel", "set", profile) is > 0 and var refused)
    return refused;
if (await Do("add", Profile.Parse(File.ReadAllText(profile)).Name, Path.GetFileName(Directory.GetDirectories(Path.Combine(own, "recordings")).Single())) is > 0 and var notAdded)
    return notAdded;
return await Do("run");

sealed class Given(StepName name, Func<StepJob, Task<StepResult>> work) : IStep
{
    public StepName Name => name;
    public IReadOnlyList<StepFile> Files(StepJob job) => [];
    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) => work(job);
}

sealed class OnlyNew(IStep step, Func<StepJob, bool> isKnown) : IStep
{
    public StepName Name => step.Name;
    public IReadOnlyList<StepFile> Files(StepJob job) => isKnown(job) ? [] : step.Files(job);
    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
        isKnown(job) ? Task.FromResult<StepResult>(new StepResult.Done()) : step.RunAsync(job, cancel);
}

sealed class NoCard : ICardMeter
{
    public Task<CardReading?> ReadAsync(CancellationToken cancel) => Task.FromResult<CardReading?>(new(0, 40));
}
