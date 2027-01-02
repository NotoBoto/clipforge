using ClipForge.Engine.Channels;
using ClipForge.Engine.Checks;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>What an imitation does instead of its ordinary work; null: the ordinary work. Attempt is counted from 1 for every test.</summary>
internal delegate Task<StepResult?> Behavior(StepJob job, int start, CancellationToken cancel);

/// <summary>A step of the loop without programs: writes its files and is done.</summary>
internal sealed class Imitation(StepName name, Bench bench) : IStep
{
    public const string Bait = "приманка";

    public StepName Name => name;
    public int? CardStartMiB => name is StepName.Speech or StepName.AlertTexts or StepName.Selection ? 4000 : null;
    public bool TakesWholeFiles => name is StepName.Video or StepName.Chat;

    public IReadOnlyList<StepFile> Files(StepJob job)
    {
        bench.OnFiles?.Invoke();
        return Made(job);
    }

    private IReadOnlyList<StepFile> Made(StepJob job) => name switch
    {
        StepName.Video => [new(job.Folder.Video(job.Recording), async (path, cancel) =>
        {
            await (bench.OnCheck?.Invoke(cancel) ?? Task.CompletedTask);
            return File.ReadAllText(path) == "видео" ? null : "не то";
        })],
        StepName.Chat => [new(job.Folder.Chat(job.Recording), async (_, cancel) =>
        {
            await (bench.OnCheck?.Invoke(cancel) ?? Task.CompletedTask);
            return null;
        })],
        StepName.Speech => [new(job.Folder.Transcript(job.Recording), ReadyFile.CheckJsonLines)],
        StepName.AlertWindows => [new(job.Folder.Alerts(job.Recording), ReadyFile.CheckJson), new(job.Folder.AlertFrames(job.Recording), async (_, cancel) =>
        {
            await (bench.OnCheck?.Invoke(cancel) ?? Task.CompletedTask);
            return null;
        })],
        StepName.Layout => [new(job.Folder.Sheet(job.Recording, job.Clip), ReadyFile.CheckJson)],
        StepName.Render => [new(job.Folder.Clip(job.Clip), _ => null), new(job.Folder.Subtitles(job.Recording, job.Clip))],
        _ => [],
    };

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        bench.Started.Add((job.Recording, name));
        if (bench.Behaviors.TryGetValue(name, out var behavior)
            && await behavior(job, bench.Started.Count(s => s == (job.Recording, name)), cancel) is { } other)
            return other;
        foreach (var file in Files(job))
        {
            var part = file.Check is null ? file.Path : ReadyFile.Part(file.Path);
            if (Path.GetExtension(part) is "" or ".part")
            {
                Directory.CreateDirectory(part);
                File.WriteAllText(Path.Combine(part, "000001.jpg"), "кадр");
            }
            else
                File.WriteAllText(part, name switch
                {
                    StepName.Video => "видео",
                    StepName.Speech or StepName.AlertWindows => $$"""{"text": "{{Bait}}"}""",
                    StepName.Layout => "{}",
                    _ => Bait,
                });
        }

        if (name == StepName.Selection)
        {
            File.WriteAllText(job.Folder.Answers(job.Recording), $$"""{"answer": "{{Bait}}"}""");
            SelectionResult.Save(job.Database, job.StepId,
                [TestFolder.Clip(1) with { Caption = Bait, Reason = Bait }, TestFolder.Clip(2, 500) with { FirstReason = Bait }], TestFolder.Settings);
        }

        if (name == StepName.Render)
        {
            var sha256 = ClipStates.Sha256(ReadyFile.Part(job.Folder.Clip(job.Clip)))!;
            return new StepResult.Done(t => ClipStates.Rendered(t, job.Database.Clock, job.Clip, sha256));
        }

        return new StepResult.Done(name == StepName.Chat
            ? _ => job.Database.Connection.Execute("UPDATE recordings SET chat = 'yes' WHERE id = $id", ("$id", job.Recording))
            : null);
    }
}

/// <summary>A part of the check without programs: finds nothing in every clip, or what the test says.</summary>
internal sealed class ImitationCheck(CheckPart part, Bench bench) : ICheck
{
    public CheckPart Part => part;
    public string Version(DataFolder folder) => bench.CheckVersions.GetValueOrDefault(part, "v1");

    public async Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel)
    {
        bench.Launched.Add((run.Job.Recording, part));
        var name = part.Step();
        StepResult? last = null;
        if (part != CheckPart.Speech) // it goes second in its step
        {
            bench.Started.Add((run.Job.Recording, name));
            if (bench.Behaviors.TryGetValue(name, out var behavior) && await behavior(run.Job, bench.Count(name, run.Job.Recording), cancel) is { } other)
            {
                if (other is not StepResult.Done)
                    return other;
                last = other;
            }
        }

        foreach (var clip in run.Clips)
        {
            run.Begin(clip);
            if (bench.OnClip?.Invoke(run, part, clip) is { } end)
                return end;
            await run.LookAsync(clip, () => Task.FromResult(bench.Finds?.Invoke(part, clip.Id) ?? []));
            bench.Asked.Add((part, clip.Id));
        }

        return last;
    }
}

/// <summary>The commands on a temporary folder with imitations of the steps, the clock, the disk and the card.</summary>
internal sealed class Bench : IDisposable, ICardMeter
{
    public const string First = TestFolder.Recording, Second = "1000000002";
    public const string Profile = """{"name": "channel_one", "selection_card": "Выдуманная карточка", "camera": [[0, 0, 400, 300]]}""";
    public const long GiB = 1L << 30;
    public static readonly StepName[] CheckSteps = [StepName.CheckFile, StepName.CheckTranscript, StepName.CheckFrames, StepName.CheckWords];

    private readonly bool keep;

    public Bench(string? existing = null)
    {
        keep = existing is not null;
        Folder = existing is null ? new TestFolder() : new TestFolder(existing);
        Around = new Surroundings
        {
            Steps = [.. Enum.GetValues<StepName>().Where(n => !n.IsCheck()).Select(name => new Imitation(name, this)), .. Checks],
            Clock = Folder.Clock,
            Card = this,
            FreeBytes = _ => Free(),
            Wait = (time, cancel) =>
            {
                cancel.ThrowIfCancellationRequested();
                if (++waits > 500)
                    throw new InvalidOperationException("the loop waits for ever");
                Assert.IsGreaterThan(TimeSpan.Zero, time);
                OnWait?.Invoke();
                Folder.Clock.Time += time;
                return Task.CompletedTask;
            },
            SpaceCheck = TimeSpan.FromMilliseconds(20),
        };
    }

    private int waits;

    public TestFolder Folder { get; }
    public IEnumerable<IStep> Checks => CheckStep.All([.. new[] { CheckPart.File, CheckPart.Subtitles, CheckPart.Frames, CheckPart.Donations, CheckPart.Speech }.Select(p => new ImitationCheck(p, this))]);
    public Surroundings Around { get; }
    public List<(string Recording, StepName Step)> Started { get; } = [];
    public Dictionary<StepName, Behavior> Behaviors { get; } = [];

    /// <summary>The parts of the check that had something to look at, in their order, and the clips they answered about.</summary>
    public List<(string Recording, CheckPart Part)> Launched { get; } = [];
    public List<(CheckPart Part, Guid Clip)> Asked { get; } = [];
    public Dictionary<CheckPart, string> CheckVersions { get; } = [];
    public Func<CheckPart, Guid, IReadOnlyList<Finding>>? Finds { get; set; }

    /// <summary>The part has begun with the clip. Not null: this ends it, as a program that died.</summary>
    public Func<CheckRun, CheckPart, CheckedClip, StepResult?>? OnClip { get; set; }
    public Action? OnFiles { get; set; }

    /// <summary>In the checks of the video, of the chat and of the frames of donations, the second file of its step.</summary>
    public Func<CancellationToken, Task>? OnCheck { get; set; }
    public Action? OnWait { get; set; }
    public Func<long> Free { get; set; } = () => 1000 * GiB;
    public Func<CardReading?> Card { get; set; } = () => new(900, 45);
    public TimeSpan Waited => Folder.Clock.Time - new TestClock().Time;

    public Task<CardReading?> ReadAsync(CancellationToken cancel) => Task.FromResult(Card());

    public async Task<(int Code, string Output)> DoAsync(string command, CancellationToken cancel = default)
    {
        using var output = new StringWriter();
        var code = await Commands.RunAsync(command.Split(' '), Folder.Data.Root, output, cancel, Around);
        return (code, output.ToString());
    }

    /// <summary>A channel with a camera and recordings in the queue.</summary>
    public async Task FillAsync(string profile = Profile, params string[] recordings)
    {
        await SetProfileAsync(profile);
        foreach (var recording in recordings.Length == 0 ? [First] : recordings)
            Assert.AreEqual(0, (await DoAsync($"add channel_one {recording}")).Code);
    }

    public async Task SetProfileAsync(string profile)
    {
        var file = Path.Combine(Folder.Data.Root, "profile.json");
        File.WriteAllText(file, profile);
        Assert.AreEqual((0, "профиль записан"), await DoAsync($"channel set {file}") is var (code, said) ? (code, said.Trim()) : default);
    }

    /// <summary>Our id of the first channel.</summary>
    public string Channel => Look(d => WatchedChannel.Read(d.Connection)[0].Id);

    public T Look<T>(Func<Database, T> look)
    {
        using var database = Database.OpenToRead(Folder.Data, Folder.Clock)!;
        return look(database);
    }

    public RecordingRow Row(string recording = First) => Look(database => Queue.Read(database, recording).Single());
    public StepRow Step(StepName name, string recording = First) => Row(recording).Steps.First(s => s.Name == name);
    public int Count(StepName name, string recording = First) => Started.Count(s => s == (recording, name));

    /// <summary>Everything that must be the same with failures and without them; names of clips differ every time.</summary>
    public string Result()
    {
        var clips = Look(d => d.Connection.Query("SELECT id FROM clips ORDER BY rowid", r => r.GetString(0)));
        var rows = Queue.Read;
        var text = string.Join('\n', Look(d => rows(d, null)).SelectMany(r => r.Steps).Select(s => $"{s.Recording} {s.Clip} {s.Name} {s.State}"))
            + "\n" + string.Join('\n', Look(TestFolder.Events))
            + "\n" + string.Join('\n', new[] { "recordings", "clips", "tmp" }.Select(f => Path.Combine(Folder.Data.Root, f)).Where(Directory.Exists)
                .SelectMany(f => Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories))
                .Select(f => (Name: Path.GetFileName(f), Line: $"{Folder.Data.Relative(f)}: {File.ReadAllText(f)}")).Select(f => f.Line));
        for (var i = 0; i < clips.Count; i++)
            text = text.Replace(clips[i], $"клип {i + 1}");
        return string.Join('\n', text.Split('\n').Order(StringComparer.Ordinal));
    }

    public void Dispose()
    {
        if (!keep)
            Folder.Dispose();
    }
}
