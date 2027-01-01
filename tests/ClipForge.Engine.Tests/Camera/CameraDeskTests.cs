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
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Frames));

        File.WriteAllText(Path.Combine(Data.Frames, "left.kind"), ""); // of a program that was killed
        await using var session = Open();
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Frames));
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
        File.WriteAllText(program, $"@echo 1>\"{begun}\"\r\n:again\r\n@ffmpeg -v error -nostdin -re -stream_loop -1 -i \"{video}\" -f null -\r\n@goto again\r\n");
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
            Assert.AreEqual((null, true), (Desk().Read(bench.Channel)!.Recording, Desk().Read(bench.Channel)!.VideoGone));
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
        var start = Desk().Read(bench.Channel)!;
        Assert.AreEqual((Bench.First, 20, null, false), (start.Recording, start.Length, start.Draft, start.VideoGone));
        var draft = CameraDraft.New(Bench.First, start.Length);
        draft = draft with { LastWindow = 3, Scenes = [.. draft.Scenes.Select((s, i) => s with { Place = new(i, 2, 300, 200), Answer = CameraAnswer.Right, Window = i })] };
        Assert.IsTrue(Desk().Save(start.ChannelId, draft));

        var again = Desk().Read(bench.Channel)!.Draft!;
        Assert.AreEqual(draft.ToJson(), again.ToJson());
        await bench.DoAsync("run"); // the whole program anew
        Assert.AreEqual(StepState.WaitsForCamera, bench.Step(StepName.Selection).State);
        Assert.AreEqual((profile, 0), (Profile(), bench.Look(d => TestFolder.Count(d, "clips"))));
        Assert.AreEqual(draft.ToJson(), Desk().Read(bench.Channel)!.Draft!.ToJson());

        string Profile() => bench.Look(d => d.Connection.Scalar<string>("SELECT profile FROM channels"))!;
    }

    private static CameraDraft Marked(string recording, Rect? window = null)
    {
        Rect ad = new(10, 20, 100, 50), place = window ?? new(100, 100, 400, 300);
        var draft = CameraDraft.New(recording, 20);
        return draft with
        {
            LastWindow = 1,
            LastPlace = place,
            Windows = [new(1, place)],
            Scenes = [.. draft.Scenes.Select((s, i) => i == 0 ? s with { Answer = CameraAnswer.Right, Window = 1, Place = place } : s with { Answer = CameraAnswer.NoWindow })],
            Lists = new Dictionary<string, BannerList> { ["w1"] = new([new(ad), new(ad with { X = 500 }, IsOn: false)], [new(ad), new(ad with { X = 500 }, IsOn: false)]) },
        };
    }

    private string? Channels(string column, string name = "channel_one") => bench.Look(d => d.Connection.Scalar<string>($"SELECT {column} FROM channels WHERE name = $name", ("$name", name)));

    /// <summary>CH-4, CH-5: the loop is at work all the time; the recording of another channel waits on.</summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task Win6_Ch4_AfterSaveTheSelectionBeginsWithoutARestart()
    {
        await bench.FillAsync("""{"name": "channel_one"}""");
        await bench.SetProfileAsync("""{"name": "channel_two"}""");
        await bench.DoAsync($"add channel_two {Bench.Second}");
        await using var session = Open();
        await FakeStep.Until(() => new[] { Bench.First, Bench.Second }.All(r => bench.Step(StepName.Selection, r).State == StepState.WaitsForCamera), "the recordings do not wait for the camera");
        var draft = Marked(Bench.First);
        var id = Channels("id")!;
        Assert.IsTrue(session.Cameras.Save(id, draft));
        Assert.IsTrue(session.Cameras.Finish(id, draft));
        await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "the work does not go on");
        Assert.AreEqual(StepState.WaitsForCamera, bench.Step(StepName.Selection, Bench.Second).State);
        var copy = Profile.Parse(bench.Look(d => d.Connection.Scalar<string>("SELECT profile_selection FROM recordings WHERE id = $id", ("$id", Bench.First)))!);
        CollectionAssert.AreEqual(draft.Camera.Places.ToArray(), copy.Camera!.Places.ToArray());
        CollectionAssert.AreEqual(new[] { new Rect(10, 20, 100, 50) }, copy.Banners!["screen_cam0"].ToArray()); // the one that is off is only in the marking
        Assert.IsNull(Channels("draft"));
        var kept = CameraDraft.Parse(Channels("scenes")!);
        Assert.AreEqual((Bench.First, 2, 1), (kept.Recording, kept.Lists["w1"].Places.Count, kept.Scenes[0].Window));
        Assert.AreEqual(1, bench.Look(TestFolder.Events).Count(e => e == "CameraChanged"));
    }

    /// <summary>WIN-6: the last thing of the transaction fails, and nothing of it is left.</summary>
    [TestMethod]
    public async Task Win6_AFailureInTheMiddleLeavesTheFormerProfile()
    {
        await bench.FillAsync("""{"name": "channel_one"}""");
        await bench.SetProfileAsync("""{"name": "channel_two"}""");
        await bench.DoAsync($"add channel_two {Bench.Second}");
        await bench.DoAsync("run");
        var id = Channels("id")!;
        var desk = Desk();
        desk.Save(id, Marked(Bench.First));
        var before = (Channels("profile"), Channels("scenes"), Channels("draft"), bench.Look(d => TestFolder.Events(d).Count));
        Change("CREATE TRIGGER broken BEFORE UPDATE ON steps BEGIN SELECT RAISE(ABORT, 'broken'); END");
        Assert.IsFalse(desk.Finish(id, Marked(Bench.First)));
        Assert.AreEqual(before, (Channels("profile"), Channels("scenes"), Channels("draft"), bench.Look(d => TestFolder.Events(d).Count)));
        Change("DROP TRIGGER broken");
        Assert.IsTrue(desk.Finish(id, Marked(Bench.First)));
        Assert.AreEqual((StepState.Queued, StepState.WaitsForCamera), (bench.Step(StepName.Selection).State, bench.Step(StepName.Selection, Bench.Second).State));
    }

    /// <summary>WIN-6: "save" holds the base at the moment when the loop looks for the camera; whoever is first, the recording does not stay waiting.</summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task Win6_SavingAtTheMomentOfTheCheckIsNotLost()
    {
        await bench.FillAsync("""{"name": "channel_one"}""");
        var id = Channels("id")!;
        Task? saving = null;
        bench.Free = () => // the last thing the loop looks at before the camera
        {
            if (saving is null && bench.Step(StepName.AlertTexts).State == StepState.Done)
            {
                using var held = new ManualResetEventSlim();
                saving = Task.Run(() =>
                {
                    using var database = bench.Folder.Open();
                    database.Write(transaction =>
                    {
                        held.Set();
                        Thread.Sleep(300); // the loop comes to its check meanwhile
                        database.Connection.Execute("UPDATE channels SET profile = $profile WHERE id = $id", ("$profile", Bench.Profile), ("$id", id));
                        Queue.CameraMarked(transaction, id);
                    });
                });
                held.Wait(TestContext.CancellationToken);
            }

            return 1000 * Bench.GiB;
        };
        await bench.DoAsync("run");
        await saving!;
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);
    }

    [TestMethod]
    public async Task Chn4_OnlyTheBannersAreSaved()
    {
        await bench.FillAsync(Bench.Profile);
        await bench.DoAsync("run");
        await ShowVideoAsync();
        var desk = Desk();
        var start = desk.Read(bench.Channel, onlyBanners: true)!;
        Assert.IsTrue(start.New is { OnlyBanners: true, Windows.Count: 1, Scenes.Count: 8 });
        var ad = new Banner(new(500, 500, 100, 50));
        var draft = start.New!.With("screen", new([ad], [ad]));
        Assert.IsTrue(desk.Finish(start.ChannelId, draft));
        var profile = Profile.Parse(Channels("profile")!);
        Assert.AreEqual((new Rect(0, 0, 400, 300), ad.Place), (profile.Camera!.Places.Single(), profile.Banners!["screen"].Single()));

        await bench.SetProfileAsync(Bench.Profile.Replace("400", "500")); // the camera was changed meanwhile
        var before = Channels("profile");
        Assert.IsNull(Channels("scenes"));
        Assert.IsFalse(desk.Finish(start.ChannelId, draft));
        Assert.AreEqual(before, Channels("profile"));
    }

    private async Task ShowVideoAsync()
    {
        Change("UPDATE recordings SET length_s = 20");
        await File.WriteAllTextAsync(Data.Video(Bench.First), "", TestContext.CancellationToken);
    }

    /// <summary>CHN-4: Python is a command file here; the real program is in FrameKindTests.</summary>
    private void SetPython(string lines)
    {
        var program = Path.Combine(Data.Root, "python.cmd");
        File.WriteAllText(program, lines.ReplaceLineEndings("\r\n"));
        File.WriteAllText(Path.Combine(Data.Root, "settings.json"), JsonSerializer.Serialize(new { ffmpeg = "ffmpeg", python = program }));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Chn4_TheKindOfAFrameOneAtATime()
    {
        await FillAsync();
        var (camera, desk, going) = (new Camera(CameraKind.Places, [new(0, 0, 400, 300)]), Desk(), Path.Combine(Data.Root, "going"));
        SetPython($"""
            @if exist "{going}" exit 1
            @echo 1>"{going}"
            @ping -n 2 127.0.0.1 >nul
            @del "{going}"
            @<nul set /p=screen>"%~dpn4.kind"
            @exit 0
            """);
        var kinds = await Task.WhenAll(desk.KindAsync(Bench.First, 1, camera, TestContext.CancellationToken), desk.KindAsync(Bench.First, 2, camera, TestContext.CancellationToken));
        CollectionAssert.AreEqual(new[] { "screen", "screen" }, kinds);
        SetPython("@exit 1");
        Assert.IsNull(await desk.KindAsync(Bench.First, 1, camera, TestContext.CancellationToken));
        Assert.IsNull(await desk.KindAsync(Bench.First, 25, camera, TestContext.CancellationToken)); // no such frame
        Assert.AreEqual("screen", await desk.KindAsync(Bench.First, 1, new(CameraKind.None, []), TestContext.CancellationToken)); // LAY-7
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Frames));
    }

    /// <summary>CAM-14: the program gets all the pictures; nothing is left of them.</summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task Cam14_ThePicturesGoToTheProgram()
    {
        await FillAsync();
        Picture[] two = [new(new byte[Picture.Stride * Picture.Height]), new(new byte[Picture.Stride * Picture.Height])];
        SetPython($"""
            @for %%f in ("%~dpn4") do @if not %%~zf=={2 * Picture.Stride * Picture.Height} exit 1
            @<nul set /p=01>"%~dpn4.kind"
            @exit 0
            """);
        CollectionAssert.AreEqual(new[] { false, true }, (await Desk().SeenAsync(Bench.First, two, new(0, 0, 400, 300), TestContext.CancellationToken))?.ToList());
        SetPython("@exit 1");
        Assert.IsNull(await Desk().SeenAsync(Bench.First, two, new(0, 0, 400, 300), TestContext.CancellationToken));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Frames));
    }

    /// <summary>WIN-3, WIN-4 while the kind is being told: the program is closed, the button does not wait for it.</summary>
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Win3_Win4_TheButtonsStopTheKindOfAFrame(bool isDeleted)
    {
        await FillAsync();
        var pid = Path.Combine(Data.Root, "pid");
        SetPython($"""@python -c "import os, time; open(r'{pid}', 'w').write(str(os.getpid())); time.sleep(600)" """);
        await using var session = Open();
        var kind = session.Cameras.KindAsync(Bench.First, 1, new(CameraKind.Places, [new(0, 0, 400, 300)]), TestContext.CancellationToken);
        using var program = (await FakeStep.OpenAsync(pid)).Single();
        Assert.IsFalse(program.SafeHandle.IsInvalid); // opened now: a closing process cannot be opened
        Assert.IsNull(isDeleted ? await session.Actions.DeleteVideoAsync(DeletionQuestion.Of(session.Read().Recordings, session.Read().Recordings.Items[0])!)
            : await session.Actions.DoAsync(ScreenAction.DoNotProcess, Bench.First));
        Assert.IsNull(await kind);
        Assert.IsTrue(program.WaitForExit(0)); // no waiting: gone by now
        Assert.AreEqual(!isDeleted, File.Exists(Data.Video(Bench.First)));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Frames));
    }

    /// <summary>
    /// CAM-13: the programs are given files of this computer and nothing of the video card; the kind is told while the card is busy and
    /// during a pause. Without the video nothing is started at all, the downloader neither.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task Cam13_NothingIsDownloadedAndNothingGoesOut()
    {
        await FillAsync();
        var (root, asked) = (Data.Root, Path.Combine(Data.Root, "asked"));
        string Program(string name, string how)
        {
            File.WriteAllText(Path.Combine(root, name), $"@echo {name} %*>>\"{asked}\"\r\n{how}\r\n");
            return Path.Combine(root, name);
        }

        File.WriteAllText(Path.Combine(root, "settings.json"), JsonSerializer.Serialize(new
        {
            ffmpeg = Program("ffmpeg.cmd", "@ffmpeg %*"),
            python = Program("python.cmd", $"@type %4>>\"{asked}\"\r\n@<nul set /p=face>\"%~dpn4.kind\"\r\n@exit 0"),
            twitch_downloader = Program("downloader.cmd", "@exit 1"),
        }));
        var looks = 0;
        bench.Card = () =>
        {
            looks++;
            return null; // it does not even answer
        };
        await using var session = Open();
        await session.Actions.DoAsync(ScreenAction.Pause);
        looks = 0;
        Camera camera = new(CameraKind.Places, [new(0, 0, 400, 300)]);
        Assert.IsNotNull(await session.Cameras.TakeAsync(Bench.First, 1, TestContext.CancellationToken));
        Assert.AreEqual("face", await session.Cameras.KindAsync(Bench.First, 1, camera, TestContext.CancellationToken));
        Assert.AreEqual(0, looks);
        var said = File.ReadAllText(asked);
        Assert.HasCount(3, said.Split(".cmd ")[1..], said); // two frames and one kind
        Assert.Contains($"-i {Data.Video(Bench.First)} ", said.Replace("\"", ""));
        foreach (var word in new[] { "downloader.cmd", "://", "hwaccel", "cuda", "nvenc" })
            Assert.DoesNotContain(word, said);

        File.Delete(asked);
        File.Delete(Data.Video(Bench.First));
        var start = session.Cameras.Read(bench.Channel)!;
        Assert.AreEqual((null, null), (start.Recording, start.New)); // no video: no frames, and it is not got again
        Assert.IsFalse(File.Exists(asked));
        Assert.IsFalse(File.Exists(Data.Video(Bench.First)));
    }

    /// <summary>CAM-9, BAN-3: only the place is blurred, in the picture itself.</summary>
    [TestMethod]
    public async Task Cam9_TheExampleIsBlurredAsTheClip()
    {
        await FillAsync();
        var picture = PlacesTests.Draw((new(600, 400, 20, 300), 200), (new(1200, 400, 20, 300), 200));
        var blurred = (await Desk().BlurAsync(Bench.First, picture, [new(501, 401, 219, 299)], TestContext.CancellationToken))!;
        Assert.IsLessThan(picture.Light(610, 550) - 50, blurred.Light(610, 550));
        Assert.AreEqual(picture.Light(1210, 550), blurred.Light(1210, 550), 3);
        Assert.IsEmpty(Directory.GetFileSystemEntries(Data.Frames));
    }

    [TestMethod]
    public async Task Cam12_ADraftLeadsToItsRecording()
    {
        await FillAsync(Bench.First, Bench.Second);
        var desk = Desk();
        var start = desk.Read(bench.Channel)!;
        Assert.AreEqual(Bench.Second, start.Recording); // the newest one
        Change("UPDATE recordings SET video_deleted_at = '2026-12-26T12:00:00.000Z' WHERE id = '" + Bench.Second + "'"); // and its file is left (REC-5)
        Assert.AreEqual(Bench.First, desk.Read(bench.Channel)!.Recording);
        Change("UPDATE recordings SET video_deleted_at = NULL");
        desk.Save(start.ChannelId, CameraDraft.New(Bench.First, 20));
        Assert.AreEqual(Bench.First, desk.Read(bench.Channel)!.Recording);
        desk.Save(start.ChannelId, null); // given up
        Assert.AreEqual((Bench.Second, null), (desk.Read(bench.Channel)!.Recording, desk.Read(bench.Channel)!.Draft));

        desk.Save(start.ChannelId, CameraDraft.New(Bench.First, 20));
        File.Delete(Data.Video(Bench.First));
        Assert.AreEqual((null, true, true), (desk.Read(bench.Channel)!.Recording, desk.Read(bench.Channel)!.VideoGone, desk.Read(bench.Channel)!.Draft is not null));
        desk.Save(start.ChannelId, null);
        Assert.AreEqual(Bench.Second, desk.Read(bench.Channel)!.Recording);
        File.Delete(Data.Video(Bench.Second));
        Assert.AreEqual((null, false), (desk.Read(bench.Channel)!.Recording, desk.Read(bench.Channel)!.VideoGone));
        Assert.IsNull(desk.Read("no_such_channel"));
        Assert.IsFalse(desk.Save("no such id", null));
    }
}
