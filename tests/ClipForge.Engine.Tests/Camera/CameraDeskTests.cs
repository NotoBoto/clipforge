using System.Text.Json;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Montage;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Cameras;

/// <summary>CAM-3, CAM-12, CAM-13 with the real base, session and ffmpeg on a drawn video.</summary>
[TestClass]
public sealed class CameraDeskTests : IDisposable
{
    private readonly Bench bench = new();
    private readonly DrawnVideo drawn = new();

    public TestContext TestContext { get; set; } = null!;
    private DataFolder Data => bench.Folder.Data;

    public void Dispose()
    {
        bench.Dispose();
        drawn.Dispose();
    }

    private CameraDesk Desk(Helpers? helpers = null) => new(Data, helpers ?? new(TimeSpan.FromSeconds(10)), bench.Folder.Clock, null);

    /// <summary>A channel nobody has marked; the first recording has a real video of 20 seconds: grey, lighter with every second.</summary>
    private async Task FillAsync(params string[] recordings)
    {
        await bench.FillAsync("""{"name": "channel_one"}""", recordings);
        await bench.DoAsync("run");
        Change("UPDATE recordings SET length_s = 20, stream_started_at = '2026-12-2' || substr(id, 10) || 'T16:05:00.000Z'");
        var video = await drawn.Draw("color=black:s=640x360:r=25,format=yuv444p,geq=lum='16+10*floor(T)':cb=128:cr=128", DrawnVideo.Silence, 20, name: "video.mp4");
        File.Copy(video, Data.Video(Bench.First), overwrite: true);
        Set("ffmpeg");
    }

    private void Set(string ffmpeg) => File.WriteAllText(Path.Combine(Data.Root, "settings.json"), JsonSerializer.Serialize(new { ffmpeg }));

    private void Change(string sql)
    {
        using var database = bench.Folder.Open();
        database.Write(_ => { database.Connection.Execute(sql); });
    }

    private Session Open() => Session.Open(Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;

    [TestMethod]
    public async Task Cam3_Cam13_TheFramesAreOfTheirSecondsAndNothingIsLeft()
    {
        await FillAsync();
        foreach (var scene in CameraDraft.New(Bench.First, 20).Scenes)
        {
            var picture = (await Desk().TakeAsync(Bench.First, scene.At, TestContext.CancellationToken))!;
            Assert.AreEqual(10 * Math.Floor(scene.At) * 255 / 219, picture.Light(960, 540), 5, $"{scene.At}");
        }

        Assert.IsNull(await Desk().TakeAsync(Bench.First, 25, TestContext.CancellationToken)); // after the end
        Set(@"C:\no\such.exe");
        Assert.IsNull(await Desk().TakeAsync(Bench.First, 1, TestContext.CancellationToken));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Temp));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Cam13_FramesAreMadeDuringAPause()
    {
        await FillAsync();
        await using var session = Open();
        await session.Actions.DoAsync(ScreenAction.Pause);
        Assert.IsNotNull(await Desk(session.Helpers).TakeAsync(Bench.First, 1, TestContext.CancellationToken));
    }

    /// <summary>WIN-3, WIN-4: the real ffmpeg reads the real file and does not end by itself.</summary>
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("cancel")]
    [DataRow("delete")]
    [DataRow("leave")]
    public async Task Cam13_TheButtonsStopAFrame(string what)
    {
        await FillAsync();
        var (video, program, begun) = (Data.Video(Bench.First), Path.Combine(Data.Root, "slow.cmd"), Path.Combine(Data.Root, "begun"));
        File.WriteAllText(program, $"@echo 1>\"{begun}\"\r\n@ffmpeg -v error -nostdin -re -stream_loop -1 -i \"{video}\" -f null -\r\n");
        Set(program);
        await using var session = Open();
        using var left = new CancellationTokenSource();
        var frame = Desk(session.Helpers).TakeAsync(Bench.First, 1, left.Token);
        await FakeStep.Until(() => File.Exists(begun) && IsHeld(video), "ffmpeg has not begun");
        Assert.IsFalse(frame.IsCompleted);
        if (what == "leave")
            await left.CancelAsync();
        else if (what == "cancel")
            Assert.IsNull(await session.Actions.DoAsync(ScreenAction.DoNotProcess, Bench.First));
        else
            Assert.IsNull(await session.Actions.DeleteVideoAsync(DeletionQuestion.Of(session.Read().Recordings, session.Read().Recordings.Items[0])!));
        Assert.IsNull(await frame);
        Assert.AreEqual(what != "delete", File.Exists(video));
        if (what == "delete")
            Assert.AreEqual((null, true), (Desk().Read("channel_one")!.Recording, Desk().Read("channel_one")!.VideoGone));
        else
            Assert.IsFalse(IsHeld(video));

        static bool IsHeld(string file)
        {
            try
            {
                File.Move(file, file + "x");
                File.Move(file + "x", file);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }
    }

    /// <summary>CAM-1: answers without "save" change neither the profile nor what waits for it.</summary>
    [TestMethod]
    public async Task Cam1_Cam12_TheDraftOutlivesTheProgramAndIsNotAMarking()
    {
        await FillAsync();
        var profile = Profile();
        var start = Desk().Read("channel_one")!;
        Assert.AreEqual((Bench.First, 20, null, false), (start.Recording, start.Length, start.Draft, start.VideoGone));
        var draft = CameraDraft.New(Bench.First, start.Length);
        draft = draft with { LastWindow = 3, Scenes = [.. draft.Scenes.Select((s, i) => s with { Place = new(i, 2, 300, 200), Answer = CameraAnswer.Right, Window = i })] };
        Assert.IsTrue(Desk().Save(start.ChannelId, draft));

        var again = Desk().Read("channel_one")!.Draft!;
        Assert.AreEqual(draft.ToJson(), again.ToJson());
        await bench.DoAsync("run"); // the whole program anew
        Assert.AreEqual(StepState.WaitsForCamera, bench.Step(StepName.Selection).State);
        Assert.AreEqual((profile, 0), (Profile(), bench.Look(d => TestFolder.Count(d, "clips"))));
        Assert.AreEqual(draft.ToJson(), Desk().Read("channel_one")!.Draft!.ToJson());

        string Profile() => bench.Look(d => d.Connection.Scalar<string>("SELECT profile FROM channels"))!;
    }

    [TestMethod]
    public async Task Cam12_ADraftLeadsToItsRecording()
    {
        await FillAsync(Bench.First, Bench.Second);
        var desk = Desk();
        var start = desk.Read("channel_one")!;
        Assert.AreEqual(Bench.Second, start.Recording); // the newest one
        Change("UPDATE recordings SET video_deleted_at = '2026-12-26T12:00:00.000Z' WHERE id = '" + Bench.Second + "'"); // and its file is left (REC-5)
        Assert.AreEqual(Bench.First, desk.Read("channel_one")!.Recording);
        Change("UPDATE recordings SET video_deleted_at = NULL");
        desk.Save(start.ChannelId, CameraDraft.New(Bench.First, 20));
        Assert.AreEqual(Bench.First, desk.Read("channel_one")!.Recording);
        desk.Save(start.ChannelId, null); // given up
        Assert.AreEqual((Bench.Second, null), (desk.Read("channel_one")!.Recording, desk.Read("channel_one")!.Draft));

        desk.Save(start.ChannelId, CameraDraft.New(Bench.First, 20));
        File.Delete(Data.Video(Bench.First));
        Assert.AreEqual((null, true, true), (desk.Read("channel_one")!.Recording, desk.Read("channel_one")!.VideoGone, desk.Read("channel_one")!.Draft is not null));
        desk.Save(start.ChannelId, null);
        Assert.AreEqual(Bench.Second, desk.Read("channel_one")!.Recording);
        File.Delete(Data.Video(Bench.Second));
        Assert.AreEqual((null, false), (desk.Read("channel_one")!.Recording, desk.Read("channel_one")!.VideoGone));
        Assert.IsNull(desk.Read("no_such_channel"));
        Assert.IsFalse(desk.Save("no such id", null));
    }
}
