using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Publishing;

/// <summary>Clips that wait for the user, publishing that is on, and the service on 127.0.0.1. It is 12:00 UTC.</summary>
internal sealed class PublishBench : IDisposable
{
    private readonly string secrets = Directory.CreateTempSubdirectory("clipforge-test-").FullName;
    private readonly TechLog log;
    private readonly List<Publisher> made = [];

    public PublishBench(bool isOn = true)
    {
        log = TechLog.Daily(Folder.Data.Logs, Folder.Clock);
        ZernioKey.Save(secrets, FakeZernio.Key);
        Base = Folder.OpenFilled();
        foreach (var step in Enum.GetValues<StepName>().Where(s => s <= StepName.AlertTexts))
            TestFolder.Complete(Base, step);
        SelectionResult.Save(Base, TestFolder.Step(Base, StepName.Selection), [TestFolder.Clip(1, 100), TestFolder.Clip(2, 200)], TestFolder.Settings);
        Directory.CreateDirectory(Folder.Data.Clips);
        Base.Connection.Execute("UPDATE steps SET state = 'Done'");
        Clips = Base.Connection.Query("SELECT id FROM clips ORDER BY start_s", r => r.GetGuid(0));
        foreach (var clip in Clips)
        {
            File.WriteAllText(Folder.Data.Clip(clip), $"клип {clip}");
            Base.Connection.Execute("UPDATE clips SET state = 'Waiting', sha256 = $sha WHERE id = $id", ("$sha", ClipStates.Sha256(Folder.Data.Clip(clip))), ("$id", clip.ToString()));
        }

        if (!isOn)
            return;
        Set(s => s with { Account = "a1" });
        Set(s => s with { On = true });
    }

    public TestFolder Folder { get; } = new();
    public FakeZernio Service { get; } = new();
    public Database Base { get; private set; }

    /// <summary>100–130 s and 200–230 s of one recording, both with the caption "подпись".</summary>
    public List<Guid> Clips { get; }
    public bool Paused { get; set; }
    public string FilePath => Path.Combine(Folder.Data.Root, "releases.jsonl");
    public string[] Lines => File.ReadAllLines(FilePath);
    public string SecretFile => Path.Combine(secrets, "zernio.key");

    public StoredClip Shown(int n) => ClipStates.Find(Base.Connection, Clips[n]);
    public Release? Of(int n) => Releases.Of(Base.Connection, Clips[n]);
    public void Accept(int n) => ClipStates.Accept(Base, Shown(n));
    public void Set(Func<PublishSettings, PublishSettings> change) => PublishSettings.Change(Base, change);

    /// <summary>A new one is a new start of the program.</summary>
    public Publisher Start(Action<string>? onPoint = null)
    {
        var publisher = new Publisher(Folder.Data, new Surroundings { Secrets = secrets, Zernio = Service.At, Clock = Folder.Clock }, log, () => Paused) { OnPoint = onPoint ?? (_ => { }) };
        made.Add(publisher);
        return publisher;
    }

    public async Task<Publisher> StepAsync(TimeSpan after, Publisher? by = null)
    {
        Folder.Clock.Time += after;
        by ??= Start();
        await by.StepAsync(CancellationToken.None);
        return by;
    }

    public void Restore(string copy)
    {
        Base.Dispose();
        Engine.Data.Restore.Run(Folder.Data, copy, Folder.Clock);
        Base = Folder.Open();
    }

    public string LogText()
    {
        log.Dispose();
        return string.Concat(Directory.GetFiles(Folder.Data.Logs).Select(File.ReadAllText));
    }

    public void Dispose()
    {
        made.ForEach(p => p.Dispose());
        Service.Dispose();
        Base.Dispose();
        log.Dispose();
        Folder.Dispose();
        Directory.Delete(secrets, recursive: true);
    }
}
