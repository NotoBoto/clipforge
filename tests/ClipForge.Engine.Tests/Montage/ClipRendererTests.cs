using System.Text.Json;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Tests.Processes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Montage;

/// <summary>The whole way of a clip: the renderer of the application, a real ffmpeg, a drawn recording.</summary>
[TestClass]
public class ClipRendererTests
{
    private static readonly Style Look = Style.Load();
    private static readonly Crop Left = new(0, 0, 606, 1080);
    private static readonly Crop Right = new(1314, 0, 606, 1080);

    private readonly DrawnVideo _video = new();

    [TestCleanup]
    public void Clean() => _video.Dispose();

    private static EditList Sheet(double start, double end, params Scene[] scenes) =>
        new(EditList.CurrentVersion, Guid.Parse("11111111-2222-3333-4444-555555555555"), start, end, scenes, [], Look);

    private static string Canvas(string color, double seconds = 60, int fps = 60) => $"color={color}:s=1920x1080:r={fps}:d={seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    private static string Box(Crop c, string color, string more = "") => $",drawbox={c.X}:{c.Y}:{c.Width}:{c.Height}:{color}:fill{more}";

    /// <summary>The place of ffmpeg is taken by a program that hangs with a child or only writes its file, both without a word.</summary>
    [TestMethod]
    [Timeout(120_000)]
    [DataRow("tree", true)]
    [DataRow("grow", false)]
    public async Task Run3_Run5_FfmpegIsLimitedAndTakesHalfOfTheCores(string what, bool hangs)
    {
        var video = await _video.Draw(Canvas("0x0000FF"), DrawnVideo.Silence, 1);
        using var step = new FakeStep();
        var start = step.Start(what, seconds: 15);
        var ffmpeg = Path.Combine(step.Folder, "ffmpeg.cmd");
        File.WriteAllText(ffmpeg, $"@cd /d \"{start.WorkingFolder}\"\r\n@{start.File} {string.Join(' ', start.Arguments.Select(a => $"\"{a}\""))}\r\n");
        var render = new FfmpegClipRenderer(ffmpeg, "ffprobe", null) { Hang = new(TimeSpan.FromSeconds(10)) }
            .RenderAsync(video, Sheet(0, 1, new Scene(0, 1, SceneKind.Screen)), _video.PathOf("subs.ass"), step.Out, default);
        if (hangs)
        {
            var half = RunningProgram.UpperHalf((nint)((1UL << Environment.ProcessorCount) - 1));
            foreach (var process in await step.TreeAsync())
            {
                Assert.AreEqual(half, process.ProcessorAffinity);
            }
        }

        var failed = await Assert.ThrowsAsync<Exception>(() => render); // the grown file is not closed, but it is not a clip either
        Assert.AreEqual(hangs, failed is ProgramFailedException { Result.End: ProgramEnd.Hung }, failed.Message);
    }

    [TestMethod]
    public async Task Lay3_AFaceFillsTheClip()
    {
        var crop = new Crop(656, 0, 606, 1080);
        var clip = await _video.Render(await _video.Draw(Canvas("0x0000FF") + Box(crop, "0xFF0000"), DrawnVideo.Silence, 1), Sheet(0, 1, new Scene(0, 1, SceneKind.Face, crop)));
        var frame = (await _video.Frames(clip, 108, 192))[15];
        foreach (var (x, y) in new[] { (1, 1), (106, 1), (1, 190), (106, 190), (54, 96) })
        {
            Assert.AreEqual('r', frame.Color(x, y), $"{x}, {y}");
        }
    }

    [TestMethod]
    public async Task Lay3_TheFaceIsAboveTheScreen()
    {
        Crop cam = new(0, 0, 438, 312), screen = new(894, 0, 1012, 1080);
        var video = await _video.Draw(Canvas("0x0000FF") + Box(cam, "0x00FF00") + Box(screen, "0xFF0000"), DrawnVideo.Silence, 1);
        var sheet = Sheet(0, 1, new Scene(0, 1, SceneKind.ScreenCam, CamCrop: cam, ScreenCrop: screen));

        var frame = (await _video.Frames(await _video.Render(video, sheet), 1080, 1920, 15))[0];
        foreach (var x in new[] { 3, 540, 1076 })
        {
            CollectionAssert.AreEqual("ggrr".ToCharArray(), new[] { 3, 764, 772, 1916 }.Select(y => frame.Color(x, y)).ToArray());
        }

        // EDL-2, the other way to show a wide screen: 1080x608 in the middle of the lower block
        frame = (await _video.Frames(await _video.Render(video, sheet with { Style = Look with { WideScreen = WideScreen.Whole } }), 1080, 1920, 15))[0];
        CollectionAssert.AreEqual("gbr".ToCharArray(), new[] { frame.Color(540, 760), frame.Color(300, 1344), frame.Color(700, 1344) });
        Assert.AreEqual('g', frame.Color(10, 1050), "the camera corner of the whole screen");
    }

    [TestMethod]
    public async Task Lay3_AScreenIsShownWholeOverItsBlurredCopy()
    {
        var video = await _video.Draw(Canvas("0xFF0000") + Box(new(960, 0, 960, 1080), "0x00FF00"), DrawnVideo.Silence, 1);
        var frame = (await _video.Frames(await _video.Render(video, Sheet(0, 1, new Scene(0, 1, SceneKind.Screen))), 1080, 1920, 15))[0];
        CollectionAssert.AreEqual("rgrg".ToCharArray(), new[] { frame.Color(3, 960), frame.Color(1076, 960), frame.Color(3, 100), frame.Color(1076, 100) });
        Assert.AreEqual('g', frame.Color(560, 960), "sharp inside the picture");
        Assert.AreEqual('?', frame.Color(560, 100), "blurred above it");
    }

    [TestMethod]
    public async Task Lay4_TheLayoutChangesOnTheFrameOfTheCut()
    {
        // the cut is on an odd frame of 60: between two frames of the clip
        var video = await _video.Draw(
            $"{Canvas("0xFF0000", 1.35)}{Box(Right, "0xFFFFFF")}[a];{Canvas("0x00FF00", 2)}{Box(Right, "0x0000FF")}[b];[a][b]concat", DrawnVideo.Silence, 3);
        var clip = await _video.Render(video, Sheet(0.5, 2.5, new Scene(0.5, 1.35, SceneKind.Face, Left), new Scene(1.35, 2.5, SceneKind.Face, Right)));
        var seen = string.Concat((await _video.Frames(clip, 108, 192)).Select(f => f.Color(54, 96)));
        Assert.AreEqual(new string('r', 26) + new string('b', 34), seen);
    }

    [TestMethod]
    public async Task Lay9_TheCropFollowsThePointsOfTheSheet()
    {
        // a white "face" of 240 goes 120 pixels a second; in the second scene it stands elsewhere
        var video = await _video.Draw($"{Canvas("0x000000")}[b];color=0xFFFFFF:s=240x1080:r=60[f];[b][f]overlay=x='if(lt(t,5),200+120*t,1500)'", DrawnVideo.Silence, 7);
        Scene[] scenes =
        [
            // stands 1 s, then goes with the face; the points begin before the clip
            new(1, 5, SceneKind.Face, new(0, 0, 606, 1080), [new(0, 137), new(2, 137), new(4.999, 137 + 120 * 2.999)]),
            new(5, 7, SceneKind.Face, new(1314, 0, 606, 1080), [new(5, 1314)]),
        ];
        var edges = (await _video.Frames(await _video.Render(video, Sheet(1, 7, scenes)), 1080, 4))
            .Select(f => (First: Enumerable.Range(0, 1080).First(x => f.Color(x, 2) == 'w'), Last: Enumerable.Range(0, 1080).Last(x => f.Color(x, 2) == 'w'))).ToList();

        Assert.HasCount(180, edges);
        Assert.IsTrue(edges.All(e => e.First > 5 && e.Last < 1075 && Math.Abs(e.Last - e.First - 427) < 8), "the face is whole in every frame");
        Assert.AreEqual(120 * 1.78, edges[29].First - edges[0].First, 12, "the crop stands: the face moves in it");
        Assert.IsTrue(edges[32..119].All(e => Math.Abs(e.First - edges[32].First) <= 6), "the crop moves evenly with the face");
        Assert.IsTrue(edges[120..].All(e => Math.Abs(e.First - (1500 - 1314) * 1.782) < 4), "the next scene starts at its own place");

        // switched off: the still crop of the scene, the face leaves its place
        var still = await _video.Frames(await _video.Render(video, Sheet(1, 7, scenes) with { Style = Look with { FaceTracking = false } }), 1080, 4);
        Assert.AreEqual('w', still[0].Color((int)((320 + 60) * 1.782), 2));
        Assert.AreEqual('k', still[100].Color((int)((320 + 60) * 1.782), 2));
    }

    [TestMethod]
    public async Task Lay9_APathOfHundredsOfMovesIsDrawn()
    {
        // 3 minutes with a move at every sample are 360 points; here they are closer in time. The face goes there and back.
        static double At(int i) => 100.123 + (i < 180 ? i : 360 - i) * 5.0123;
        var path = Enumerable.Range(0, 361).Select(i => new CropPoint(i / 90.0, At(i))).ToList();
        var video = await _video.Draw(
            $"{Canvas("0x000000")}[b];color=0xFFFFFF:s=240x1080:r=60[f];[b][f]overlay=x='283+90*5.0123*if(lt(t,2),t,4-t)'", DrawnVideo.Silence, 4);
        var sheet = Sheet(0, 4, new Scene(0, 4, SceneKind.Face, Left, path));

        var frames = await _video.Frames(await _video.Render(video, sheet), 1080, 4);
        Assert.HasCount(120, frames);
        foreach (var (frame, i) in frames.Select((f, i) => (f, i)))
        {
            var first = Enumerable.Range(0, 1080).First(x => frame.Color(x, 2) == 'w');
            Assert.AreEqual((283 - 100) * 1.782, first, 8, $"frame {i}: the crop goes with the face");
        }

        // the command line of Windows ends at 32767; the longest numbers a sheet may have
        var far = path.Select((p, i) => new CropPoint(34000.123 + i * 0.5, i % 2 == 0 ? 0.123456 : 1313.654321)).ToList();
        var arguments = FfmpegClipRenderer.Arguments(video, Sheet(34000.123, 34180.123, new Scene(34000.123, 34180.123, SceneKind.Face, Left, far)), "a.ass", "a.mp4");
        Assert.IsLessThan(25000, arguments.Sum(a => a.Length + 3));
    }

    [TestMethod]
    public async Task Zoom5_ThePictureGrowsUnderTheSubtitles()
    {
        // a white box of 200x400 pixels in the crop; its lower middle, the "chin", is the point that stays
        const double K = 1080 / 606.0;
        var video = await _video.Draw(Canvas("0x000000") + Box(new(203, 200, 200, 400), "0xFFFFFF"), DrawnVideo.Silence, 9);
        var zoom = new Zoom(2, 5, 5.6, 1.12, Math.Round(303 * K, 1), Math.Round(600 * K, 1));
        // the word is below the box and is said all the time
        var sheet = Sheet(1, 8, new Scene(1, 8, SceneKind.Face, Left)) with { Words = [.. Enumerable.Range(0, 6).Select(i => new Word(1.5 + i, 2.5 + i, "слово"))] };
        int[] numbers = [29, 30, 52, 75, 119, 129, 138, 180]; // the zoom is 30…120…138
        var plain = await _video.Frames(await _video.Render(video, sheet), 1080, 1920, numbers);
        var zoomed = await _video.Frames(await _video.Render(video, sheet with { Zooms = [zoom] }), 1080, 1920, numbers);

        foreach (var (at, scale) in new[] { (0, 1.0), (1, 1.0), (2, 1.016), (3, 1.06), (4, 1.12), (5, 1.06), (6, 1.0), (7, 1.0) })
        {
            // a quarter of the way: 1.016 with a soft start, an even one would be at 1.027, 7 pixels higher
            var (left, top, right, bottom) = Picture(zoomed[at]);
            // the picture inside the frame grows as 1 / (1 - part), so the middle of the way is not exactly 1.06
            Assert.AreEqual(200 * K * scale, right - left + 1, 4, $"frame {numbers[at]}: width");
            Assert.AreEqual(400 * K * scale, bottom - top + 1, 5, $"frame {numbers[at]}: height");
            Assert.AreEqual(600 * K, bottom + 1, 2.5, $"frame {numbers[at]}: the chin");
            Assert.AreEqual(303 * K, (left + right + 1) / 2.0, 2.5, $"frame {numbers[at]}: the middle");
            var (was, now) = (Letters(plain[at]), Letters(zoomed[at]));
            Assert.IsNotEmpty(was);
            Assert.IsLessThan(was.Count / 50, was.Except(now).Count() + now.Except(was).Count(), $"frame {numbers[at]}: the subtitles stay");
        }

        // the box is above, the letters are below 1100
        static (int Left, int Top, int Right, int Bottom) Picture(Frame frame) => Bounds(frame with { Bytes = frame.Bytes[..(3 * 1080 * 1100)] });
        static List<int> Letters(Frame frame) => [.. Enumerable.Range(1080 * 1100, 1080 * 820).Where(i => frame.Bytes[3 * i] > 100)];
    }

    [TestMethod]
    public async Task Ban3_APlaceIsBlurredInItsTime()
    {
        // white squares between black lines; 30, 70, 110... is in a square
        var video = await _video.Draw(Canvas("0xFFFFFF") + ",drawgrid=w=40:h=40:t=10:c=black", DrawnVideo.Silence, 3);
        Crop place = new(200, 400, 200, 200), other = new(300, 500, 200, 200);
        var sheet = Sheet(0.5, 2.5, new Scene(1, 1.5, SceneKind.Face, Left), new Scene(1.5, 2, SceneKind.Face, Left));

        async Task<string> Seen(int x, int y, params Blur[] blurs) => string.Concat(
            (await _video.Frames(await _video.Render(video, sheet with { Blurs = blurs }), 1080, 1920)).Select(f => f.Color((int)(x * 1.782), (int)(y * 1.778))));
        static string Row(params (char Color, int Count)[] parts) => string.Concat(parts.Select(p => new string(p.Color, p.Count)));

        Blur[] twice = [new(place, 1.1, 1.3, 30), new(place, 1.6, 1.8, 30), new(other, 1.2, 1.7, 30)];
        Assert.AreEqual(Row(('w', 18), ('?', 6), ('w', 9), ('?', 6), ('w', 21)), await Seen(270, 430, twice), "the frames of the times, over the change of scenes too");
        Assert.AreEqual(Row(('w', 21), ('?', 15), ('w', 24)), await Seen(470, 670, twice), "the second place has its own time");
        Assert.AreEqual(Row(('w', 18), ('?', 21), ('w', 21)), await Seen(350, 550, twice), "where they overlap");
        Assert.AreEqual(Row(('w', 60)), await Seen(190, 510, twice), "ten pixels from the place");
        // EDL-1: the borders were moved outwards; what touched them goes with them
        Assert.AreEqual(Row(('?', 24), ('w', 36)), await Seen(270, 430, new Blur(place, 1, 1.3, 30)));
        Assert.AreEqual(Row(('w', 24), ('?', 36)), await Seen(270, 430, new Blur(place, 1.3, 2, 30)));
    }

    [TestMethod]
    public void Ban3_EveryPlaceIsCutFromTheCleanFrameAndBlurredOnce()
    {
        // the frames cannot tell a stronger blur or a small shift, so the text of the graph is compared
        var sheet = Sheet(10, 30, new Scene(5, 40, SceneKind.Face, Left)) with { Blurs = [new(new(200, 400, 100, 60), 11, 12, 30), new(new(250, 420, 80, 50), 11, 13, 20)] };
        Assert.Contains(
            ",split=3[c0][p0][p1]"
            + ";[p0]crop=100:60:200:400,gblur=sigma=30:steps=3:enable='between(n,30,59)'[q0];[c0][q0]overlay=200:400:enable='between(n,30,59)'[c1]"
            + ";[p1]crop=80:50:250:420,gblur=sigma=20:steps=3:enable='between(n,30,89)'[q1];[c1][q1]overlay=250:420:enable='between(n,30,89)',split=1[i0];",
            string.Join(' ', FfmpegClipRenderer.Arguments("a.mkv", sheet, "a.ass", "a.mp4")));
    }

    [TestMethod]
    public void Ban4_WithoutBlursNothingChanges()
    {
        var sheet = Sheet(10, 30, new Scene(5, 40, SceneKind.Face, Left));
        string Graph(params Blur[]? blurs) => string.Join(' ', FfmpegClipRenderer.Arguments("a.mkv", sheet with { Blurs = blurs }, "a.ass", "a.mp4"));
        Assert.DoesNotContain("gblur", Graph(null));
        Assert.AreEqual(Graph(null), Graph([]));
        Assert.AreEqual(Graph(null), Graph(new(Left, 6, 9.9, 30), new Blur(Left, 30.1, 39, 30))); // outside the borders
        Assert.Contains("gblur", Graph(new Blur(Left, 6, 11, 30)));
    }

    [TestMethod]
    public void Zoom6_WithoutZoomsNothingChanges_AndOnlyAWholeZoomIsDrawn()
    {
        var sheet = Sheet(10, 30, new Scene(5, 40, SceneKind.Face, Left));
        string Graph(params Zoom[]? zooms) => string.Join(' ', FfmpegClipRenderer.Arguments("a.mkv", sheet with { Zooms = zooms }, "a.ass", "a.mp4"));
        Zoom before = new(9, 13, 13.6, 1.12, 540, 1200), after = new(26, 29.5, 30.1, 1.12, 540, 1200), whole = new(15, 19, 19.6, 1.12, 540, 1200);

        Assert.DoesNotContain("perspective", Graph(null));
        Assert.AreEqual(Graph(null), Graph([]));
        Assert.AreEqual(Graph(null), Graph(before, after));
        Assert.AreEqual(Graph(whole), Graph(before, whole, after));
        Assert.Contains("perspective", Graph(whole));
    }

    [TestMethod]
    public void Edl3_TheDataForRebuildingAreTheNumbersOfTheRender()
    {
        var data = FfmpegClipRenderer.Rebuild(Look);
        string Text(string part, string name) => data[part]![name]!.ToString();
        double Number(string name) => data["subtitles"]![name]!.GetValue<double>();

        Scene[] scenes = [new(5, 20, SceneKind.Face, Left), new(20, 25, SceneKind.ScreenCam, CamCrop: Left, ScreenCrop: Right), new(25, 40, SceneKind.Screen)];
        var sheet = Sheet(10, 30, scenes) with { Zooms = [new(11, 14, 14.6, 1.12, 540, 1200)], Blurs = [new(Left, 11, 12, 30)] };
        var graph = string.Join(' ', FfmpegClipRenderer.Arguments("a.mkv", sheet, "a.ass", "a.mp4"));
        Assert.Contains($",{data["background"]}[wg2]", graph);
        Assert.Contains($":steps={Text("banner_blur", "steps")}:", graph);
        Assert.Contains($":interpolation={Text("zoom", "interpolation")}:", graph);
        Assert.Contains($"*0+{Text("zoom", "ease").Replace("p", "ld(0)")})", graph);
        Assert.Contains($",scale={Text("frame", "width")}:{Text("frame", "height")},setsar=1[o0]", graph);
        Assert.Contains($",scale={Text("frame", "width")}:{Text("frame", "face_height")},setsar=1[t1]", graph);

        int Showings(double second, double end) => Subtitles.Split([new(0, 0.1, "раз"), new(second, end, "два")], _ => 1, 10, 1).Count;
        Assert.AreEqual((1, 2), (Showings(0.1 + Number("pause") - 0.01, 1), Showings(0.1 + Number("pause") + 0.01, 1)));
        Assert.AreEqual((1, 2), (Showings(0.2, Number("hold")), Showings(0.2, Number("hold") + 0.01)));
        Assert.Contains($"Dialogue: 0,0:00:00.00,0:00:00.{Number("shortest") * 100:00},", Subtitles.ToAss([new(0, 0, "раз")], Look, new(Path.Combine(Style.FontFolder, Look.FontFile))));

        Assert.AreEqual(Look.FontFile, Text("font", "file"));
        Assert.AreEqual(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(Style.FontFolder, Look.FontFile)))), Text("font", "sha256"));
        Assert.MatchesRegex(@"^\d+\.\d+\.\d+(\+[0-9a-f]{40})?$", data["program"]!.ToString());
        Assert.DoesNotContain(@"\\", data.ToJsonString()); // no paths
    }

    [TestMethod]
    public async Task Zoom5_ThreeMinutesOfZoomsAreDrawn()
    {
        // as many as fit (ZOOM-1, ZOOM-2): 3 s, 0.6 s back, 6 s apart; in those 6 s the crop never stands
        const double From = 34000.123;
        var zooms = Enumerable.Range(0, 18).Select(i => From + 1.001 + 9.601 * i).Select(t => new Zoom(t, t + 3, t + 3.6, 1.12, 567.8, 1234.5)).ToList();
        List<CropPoint> path = [new(From, 1313.654)];
        foreach (var (z, i) in zooms.Select((z, i) => (z, i)))
        {
            path.Add(new(z.Back, path[^1].X));
            path.AddRange(Enumerable.Range(1, 5).Select(k => new CropPoint(z.Back + k, k % 2 == i % 2 ? 1313.654 : 123.456)));
        }
        var sheet = Sheet(From, From + 180, new Scene(From, From + 180, SceneKind.Face, Left, path)) with { Zooms = zooms };
        Assert.IsLessThan(30000, FfmpegClipRenderer.Arguments(_video.PathOf("source.mkv"), sheet, _video.PathOf("subs.ass"), _video.PathOf("clip.mp4")).Sum(a => a.Length + 3));

        // ffmpeg takes an expression of all of them; the same places in a shorter time
        var near = zooms.Select((z, i) => new Zoom(i / 6.0, i / 6.0 + 0.1, i / 6.0 + 0.16, 1.12, 540, 1200)).ToList();
        var video = await _video.Draw(Canvas("0x808080"), DrawnVideo.Silence, 3);
        var clip = await _video.Render(video, Sheet(0, 3, new Scene(0, 3, SceneKind.Face, Left)) with { Zooms = near });
        Assert.HasCount(90, await _video.Frames(clip, 8, 8));
    }

    [TestMethod]
    public async Task Sub4_TheTextStaysInItsPlace()
    {
        var font = new FontWidth(Path.Combine(Style.FontFolder, Look.FontFile));
        string[] lines = ["ЩЁЙЦ ДЖУЩЖ ЦЩЁ", "ЮЩУЙ, ФЦЩЁ ДЩЖЮ"];
        Assert.IsTrue(lines.All(l => font.Measure(l, 100) is > 700 and < 828), "both nearly fill the line");
        List<Word> words = [];
        foreach (var (text, from) in new[] { (lines[0], 0.0), (string.Join(' ', lines), 2.0), (string.Concat(Enumerable.Repeat("ЩЦ", 15)), 4.0) })
        {
            var parts = text.Split(' ');
            words.AddRange(parts.Select((w, i) => new Word(10 + from + i * 0.2, 10 + from + (i + 1) * 0.2, w)));
        }
        var video = await _video.Draw(Canvas("0x000000"), DrawnVideo.Silence, 16);
        var frames = await _video.Frames(await _video.Render(video, Sheet(10, 15, new Scene(10, 15, SceneKind.Face, Left)) with { Words = words }), 1080, 1920, 5, 45, 65, 122);

        var (one, two, narrow) = (Bounds(frames[0]), Bounds(frames[2]), Bounds(frames[3]));
        foreach (var box in new[] { one, two, narrow })
        {
            // the outline is black here: the letters are 6 pixels inside of it
            Assert.IsTrue(box.Left - Look.Outline >= 120 && box.Right + Look.Outline < 960 && box.Bottom + Look.Outline < 1260, $"{box}");
        }
        Assert.AreEqual(font.Measure(lines[0], 100), one.Right - one.Left, 15, "drawn with the font that was measured");
        Assert.AreEqual(one.Bottom, two.Bottom, 3);
        Assert.IsTrue(two.Top < one.Top - 80, "the second line grows up");
        Assert.IsTrue(narrow.Right - narrow.Left > 750, "a long word is narrowed to the line, not more");
        Assert.AreEqual(0, frames[1].Bytes.Count(b => b > 100), "nothing is left in a pause");
    }

    private static (int Left, int Top, int Right, int Bottom) Bounds(Frame frame)
    {
        var lit = Enumerable.Range(0, frame.Bytes.Length / 3).Where(i => frame.Bytes[3 * i] > 100).Select(i => (X: i % frame.Width, Y: i / frame.Width)).ToList();
        return (lit.Min(p => p.X), lit.Min(p => p.Y), lit.Max(p => p.X), lit.Max(p => p.Y));
    }

    [TestMethod]
    public async Task Ren2_TheFormatAndNothingOfTheRecordingInTheTags()
    {
        var tags = _video.PathOf("tags.txt");
        await File.WriteAllTextAsync(tags, ";FFMETADATA1\ntitle=secret title\ncomment=secret link\n[CHAPTER]\nTIMEBASE=1/1\nSTART=0\nEND=2\ntitle=secret chapter\n");
        var video = await _video.Draw(Canvas("0x808080"), DrawnVideo.Silence, 2, tags);
        StringAssert.Contains(await Probe(video), "secret chapter");
        StringAssert.Contains(await Probe(video), "secret stream");

        var clip = await _video.Render(video, Sheet(0, 2, new Scene(0, 2, SceneKind.Screen)));
        var probe = await Probe(clip);
        Assert.DoesNotContain("secret", probe);
        using var json = JsonDocument.Parse(probe);
        Assert.AreEqual(0, json.RootElement.GetProperty("chapters").GetArrayLength());
        var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "h264", "aac" }, streams.Select(s => s.GetProperty("codec_name").GetString()).ToArray());
        Assert.AreEqual("60", streams[0].GetProperty("nb_frames").GetString());
        Assert.AreEqual("30/1", streams[0].GetProperty("r_frame_rate").GetString());
        Assert.AreEqual("yuv420p", streams[0].GetProperty("pix_fmt").GetString());
        // the file does not tell these
        Assert.AreEqual(20, Look.Crf);
        Assert.Contains(" -c:v libx264 -preset veryfast -crf 20 -c:a aac -b:a 160k ",
            string.Join(' ', FfmpegClipRenderer.Arguments(video, Sheet(0, 2, new Scene(0, 2, SceneKind.Screen)), "a.ass", "a.mp4")));

        static Task<string> Probe(string file) =>
            DrawnVideo.Run("ffprobe", ["-v", "error", "-show_streams", "-show_format", "-show_chapters", "-of", "json", file], default);
    }

    [TestMethod]
    public async Task Ren3_SoundAndPictureStayTogetherToTheEnd()
    {
        var video = await _video.Draw(Canvas("0x000000") + Box(new(0, 0, 1920, 1080), "0xFFFFFF", ":enable='between(t,1.2,1.3)+between(t,9.5,9.6)'"), Beeps(1.2, 9.5), 12);
        // two scenes: a joint must not move the picture
        await Together(video, Sheet(1.1, 9.7, new Scene(1.1, 4.017, SceneKind.Screen), new Scene(4.017, 9.7, SceneKind.Face, Left)), 0.1, 8.4);
    }

    [TestMethod]
    [DataRow(3.9, 4.0)]
    [DataRow(4.0, 3.9)]
    public async Task Ren3_TheShorterOfPictureAndSoundIsContinued(double pictureEnd, double soundEnd)
    {
        // Matroska does not tell the length of the picture alone, so the end of the clip is not moved
        var video = await _video.Draw(Canvas("0x808080", pictureEnd), string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{DrawnVideo.Silence}:d={soundEnd}"), 4);
        var clip = await _video.Render(video, Sheet(1, 4, new Scene(1, 4, SceneKind.Screen)));
        Assert.HasCount(90, await _video.Frames(clip, 8, 8));
        var sound = await DrawnVideo.Run("ffprobe", ["-v", "error", "-select_streams", "a", "-show_entries", "stream=duration", "-of", "csv=p=0", clip], default);
        Assert.AreEqual(3, double.Parse(sound, System.Globalization.CultureInfo.InvariantCulture), 0.034);
    }

    [TestMethod]
    public async Task Ren4_AVariableFrameRateDoesNotMoveTheSound()
    {
        // 60 frames a second, then 25; the sound has a hole of a second
        var video = await _video.Draw(
            $"{Canvas("0x000000", 3)}[a];{Canvas("0x000000", 6, 25)}[b];[a][b]concat,settb=1/1000{Box(new(0, 0, 1920, 1080), "0xFFFFFF", ":enable='between(t,1.2,1.3)+between(t,7,7.1)'")}",
            Beeps(1.2, 7) + ",aselect='not(between(t,4,5))'", 9);
        await Together(video, Sheet(1, 8, new Scene(1, 8, SceneKind.Screen)), 0.2, 6);
    }

    private static string Beeps(double first, double second) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"aevalsrc='if(between(t,{first},{first}+0.1)+between(t,{second},{second}+0.1),0.8*sin(2*PI*1000*t),0)':s=48000");

    private async Task Together(string video, EditList sheet, params double[] expected)
    {
        var clip = await _video.Render(video, sheet);
        var lit = (await _video.Frames(clip, 8, 8)).Select(f => f.Color(4, 4) == 'w').ToList();
        var flashes = Enumerable.Range(0, lit.Count).Where(i => lit[i] && (i == 0 || !lit[i - 1])).Select(i => i / 30.0).ToList();
        var clicks = await _video.Clicks(clip);
        Assert.HasCount(expected.Length, flashes);
        Assert.HasCount(expected.Length, clicks);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.AreEqual(expected[i], flashes[i], 0.034, "picture");
            Assert.AreEqual(flashes[i], clicks[i], 0.034, "sound against picture");
        }
    }

    [TestMethod]
    public async Task Edl1_Ren1_TheSameSheetGivesTheSameFramesAndAMovedBorderAnotherClip()
    {
        var video = await _video.Draw("testsrc2=s=1920x1080:r=60", DrawnVideo.Silence, 4);
        var sheet = Sheet(0.5, 2.5, new Scene(0.5, 1.5, SceneKind.Face, Left), new Scene(1.5, 2.5, SceneKind.Screen)) with
        {
            Words = [new(0.6, 0.9, "раз"), new(2.4, 2.8, "два")],
        };
        var first = await Hash(await _video.Render(video, sheet));
        Assert.AreEqual(1, _video.Started.Count(p => p == "ffmpeg"), "REN-1: one run of ffmpeg for a clip, here of two scenes");
        Assert.IsFalse(File.Exists(_video.PathOf("subs.part.ass")), "FILE-2");
        Assert.AreEqual(first, await Hash(await _video.Render(video, EditList.Parse(sheet.ToJson()))), "the file of the sheet is enough");

        var longer = sheet with { End = 3 };
        Assert.AreNotEqual(first, await Hash(await _video.Render(video, longer)));
        Assert.AreEqual(sheet.Clip, EditList.Parse(longer.ToJson()).Clip);
        StringAssert.Contains(await File.ReadAllTextAsync(_video.PathOf("subs.ass")), "ДВА", "a word that became whole inside the borders");

        static Task<string> Hash(string clip) => DrawnVideo.Run("ffmpeg", ["-v", "error", "-nostdin", "-i", clip, "-f", "framemd5", "-"], default);
    }

    [TestMethod]
    [DataRow("source.mp4", 3.0)] // the sound goes on for a second after the picture
    [DataRow("source.mkv", 4.0)] // Matroska has no length of the picture alone
    public async Task File3_AClipAtTheEdgeOfTheRecordingEndsWithIt(string name, double pictureEnd)
    {
        var video = await _video.Draw(Canvas("0x808080", pictureEnd), DrawnVideo.Silence, 4, name: name);
        var clip = await _video.Render(video, Sheet(1, 5.5, new Scene(1, 2, SceneKind.Face, Left), new Scene(2, 5.5, SceneKind.Screen)));
        Assert.AreEqual((pictureEnd - 1) * 30, (await _video.Frames(clip, 8, 8)).Count, 1);
    }

    [TestMethod]
    public async Task File3_ARecordingThatEndsLongBeforeTheClipIsRefused()
    {
        var video = await _video.Draw(Canvas("0x808080"), DrawnVideo.Silence, 2);
        foreach (var (start, end) in new[] { (0.0, 7.5), (2.5, 4.0) })
        {
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => _video.Render(video, Sheet(start, end, new Scene(start, end, SceneKind.Screen))));
            Assert.AreEqual("recording: ends before the clip", error.Message);
        }
        Assert.DoesNotContain("ffmpeg", _video.Started);
    }

    [TestMethod]
    public void File3_EveryPropertyIsChecked()
    {
        const string Good = """
            {"streams": [{"codec_type": "video", "width": 1080, "height": 1920, "avg_frame_rate": "30/1", "duration": "20.15"},
                         {"codec_type": "audio", "avg_frame_rate": "0/0", "duration": "19.85"}]}
            """;
        Assert.IsNull(ClipCheck.Problem(Good, 20, 30));
        foreach (var (from, to, problem) in new[]
        {
            ("\"video\"", "\"data\"", "no picture"), ("\"audio\"", "\"data\"", "no sound"), ("1920", "1080", "frame size"),
            ("30/1", "60/1", "frame rate"), ("30/1", "0/0", "frame rate"), ("20.15", "20.25", "length of the picture"), ("19.85", "19.75", "length of the sound"),
        })
        {
            Assert.AreEqual(problem, ClipCheck.Problem(Good.Replace(from, to), 20, 30));
        }
    }
}
