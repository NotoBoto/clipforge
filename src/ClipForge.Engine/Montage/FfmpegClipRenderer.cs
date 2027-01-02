using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Montage;

/// <summary>REN-1: a recording and an edit list -> a clip.</summary>
public interface IClipRenderer
{
    /// <summary>
    /// Writes the subtitles and the clip under the given names and checks the clip (FILE-3); throws if it is not right.
    /// The caller gives a .part name and renames the file (FILE-2).
    /// </summary>
    Task RenderAsync(string video, EditList sheet, string subtitles, string clip, CancellationToken cancel);
}

/// <summary>A program of the renderer hung or ended with an error.</summary>
public sealed class ProgramFailedException(string program, ProgramResult result) : Exception($"{Path.GetFileName(program)}: {result.Reason}")
{
    public ProgramResult Result => result;
}

/// <summary>One ffmpeg run on the processor: blurs, layout, zooms, subtitles, encoding (LAY-3, LAY-9, ZOOM-5, BAN-3, REN-2…REN-5).</summary>
public sealed class FfmpegClipRenderer(string ffmpeg, string ffprobe, TechLog? log) : IClipRenderer
{
    public const int Width = 1080;
    public const int Height = 1920;
    private const int FaceHeight = 768; // the face block of ScreenCam, the screen takes the rest
    private const string Background = "boxblur=20";
    private const int BlurSteps = 3;
    private const string ZoomEase = "p*p*(3-2*p)"; // p: the part of the way, 0…1
    private const string ZoomInterpolation = "cubic";

    // Of 60 frames a second every other one is exactly between two frames of the clip, and rounding took now the one, now
    // the other: the motion jerked. The shift is more than the error of times rounded to a millisecond and, not being a
    // multiple of 1/3 ms, does not bring other frames of a recording cut at whole milliseconds to the same point.
    private const double FrameShift = 0.0012;
    internal const double LostTail = 5; // a recording may be this much shorter than Twitch said (FILE-3)

    /// <summary>For tests: the program that is started.</summary>
    internal Action<string>? Started { get; init; }

    internal HangLimit Hang { get; init; } = HangLimit.Ffmpeg;

    public async Task RenderAsync(string video, EditList sheet, string subtitles, string clip, CancellationToken cancel)
    {
        sheet = sheet.Checked() with { End = await EndAsync(video, sheet, cancel) };
        var fontFile = Path.Combine(Style.FontFolder, sheet.Style.FontFile);
        var words = sheet.Words.Where(w => sheet.Start <= w.Start && w.End <= sheet.End)
            .Select(w => w with { Start = w.Start - sheet.Start, End = w.End - sheet.Start });
        await WriteAsync(subtitles, Subtitles.ToAss(words, sheet.Style, new FontWidth(fontFile)), cancel);
        await RunAsync(ffmpeg, Arguments(video, sheet, subtitles, clip), [clip], cancel);
        await ClipCheck.RunAsync(ProbeAsync, clip, sheet, cancel);
    }

    /// <summary>The end of the clip, or of the picture if the recording stops a little earlier: such a clip would be refused at every try.</summary>
    private async Task<double> EndAsync(string video, EditList sheet, CancellationToken cancel)
    {
        var json = await ProbeAsync(
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=start_time,duration:format=start_time,duration", "-of", "json", Path.GetFullPath(video)], cancel);
        using var answer = JsonDocument.Parse(json);
        var file = answer.RootElement.GetProperty("format");
        var picture = answer.RootElement.GetProperty("streams").EnumerateArray().FirstOrDefault();
        if (picture.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidDataException("recording: no picture");
        }
        // Matroska knows only the length of the whole file
        var end = Seconds(picture, "duration") is { } length
            ? length + (Seconds(picture, "start_time") ?? 0) - (Seconds(file, "start_time") ?? 0)
            : Seconds(file, "duration") ?? throw new InvalidDataException("recording: no length");
        if (sheet.End - end > LostTail || end <= sheet.Start)
        {
            throw new InvalidDataException("recording: ends before the clip");
        }
        return Math.Min(sheet.End, end);

        static double? Seconds(JsonElement of, string name) =>
            of.TryGetProperty(name, out var value) && double.TryParse(value.GetString(), CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
    }

    private Task<string> ProbeAsync(IReadOnlyList<string> arguments, CancellationToken cancel) => RunAsync(ffprobe, arguments, [], cancel);

    private async Task<string> RunAsync(string program, IReadOnlyList<string> arguments, IReadOnlyList<string> growing, CancellationToken cancel)
    {
        var output = new StringBuilder();
        Started?.Invoke(program);
        var result = await RunningProgram.RunAsync(
            new(program, arguments) { Hang = Hang, Growing = growing, HalfOfCores = true, OnOutput = line => output.AppendLine(line) }, log, cancel);
        cancel.ThrowIfCancellationRequested();
        return result.Succeeded ? output.ToString() : throw new ProgramFailedException(program, result);
    }

    /// <summary>FILE-2: under the ready name there is a whole file or the old one.</summary>
    private static async Task WriteAsync(string path, string text, CancellationToken cancel)
    {
        var part = Path.ChangeExtension(path, ".part" + Path.GetExtension(path));
        await using (var file = File.Create(part))
        {
            await file.WriteAsync(Encoding.UTF8.GetBytes(text), cancel);
            file.Flush(flushToDisk: true);
        }
        ReadyFile.Move(part, path, overwrite: true);
    }

    /// <summary>EDL-3: what the sheet does not say about the look of a clip this program renders by it. No paths: the sheet outlives the video.</summary>
    internal static JsonNode Rebuild(Style style) => JsonSerializer.SerializeToNode(new
    {
        Program = typeof(FfmpegClipRenderer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        Font = new { File = style.FontFile, Sha256 = ClipStates.Sha256(Path.Combine(Style.FontFolder, style.FontFile)) },
        Frame = new { Width, Height, FaceHeight },
        Background,
        BannerBlur = new { Steps = BlurSteps },
        Zoom = new { Ease = ZoomEase, Interpolation = ZoomInterpolation },
        Subtitles = new { Subtitles.Pause, Subtitles.Hold, Subtitles.Shortest },
    }, MontageJson.Options)!;

    public static IReadOnlyList<string> Arguments(string video, EditList sheet, string subtitles, string clip) =>
    [
        "-v", "error", "-nostats", "-nostdin", "-y",
        "-ss", Number(sheet.Start), "-t", Number(sheet.End - sheet.Start), "-i", Path.GetFullPath(video),
        "-filter_complex", Graph(sheet, subtitles), "-map", "[v]", "-map", "[a]",
        "-map_metadata", "-1", "-map_chapters", "-1", // the title and the link of the recording stay out of the clip
        "-c:v", "libx264", "-preset", "veryfast", "-crf", Number(sheet.Style.Crf),
        "-c:a", "aac", "-b:a", "160k", Path.GetFullPath(clip),
    ];

    private static string Graph(EditList sheet, string subtitles)
    {
        var fps = sheet.Style.Fps;
        // The first frame of the clip that shows the moment, by the rule of the fps filter below.
        int Frame(double time) => (int)Math.Floor((time - sheet.Start + FrameShift) * fps + 0.5);

        var frames = Frame(sheet.End);
        var pieces = new List<(Scene Scene, int From, int To)>();
        for (var i = 0; i < sheet.Scenes.Count; i++)
        {
            var from = i == 0 ? 0 : Math.Clamp(Frame(sheet.Scenes[i].Start), 0, frames);
            var to = i == sheet.Scenes.Count - 1 ? frames : Math.Clamp(Frame(sheet.Scenes[i].End), 0, frames);
            if (to > from)
            {
                pieces.Add((sheet.Scenes[i], from, to));
            }
        }

        // Even frames first: scenes are then cut by frame numbers, also in a recording with a variable frame rate (REN-4).
        // A few repeated frames at the end cover a recording whose picture stops just before the border.
        var graph = new StringBuilder().Append(CultureInfo.InvariantCulture,
            $"[0:v:0]settb=AVTB,setpts=PTS+{Number(FrameShift)}/TB,fps={fps}:start_time=0,tpad=stop_mode=clone:stop_duration=0.2{Blurs(sheet, Frame, frames)},split={pieces.Count}{Labels("i", pieces.Count)}");
        for (var k = 0; k < pieces.Count; k++)
        {
            var (scene, from, to) = pieces[k];
            graph.Append(CultureInfo.InvariantCulture, $";[i{k}]trim=start_frame={from}:end_frame={to},setpts=PTS-STARTPTS,");
            graph.Append(Layout(scene, sheet.Style, k, sheet.Start + (double)from / fps));
        }
        graph.Append(CultureInfo.InvariantCulture,
            $";{Labels("o", pieces.Count)}concat=n={pieces.Count}:v=1:a=0{Zooms(sheet, Frame)},ass={Quote(subtitles)}:fontsdir={Quote(Style.FontFolder)},format=yuv420p[v]");
        // Silence instead of a hole in the sound, or everything after it would move; no change of loudness (REN-3).
        graph.Append(CultureInfo.InvariantCulture,
            $";[0:a:0]aresample=async=1:first_pts=0,apad,atrim=end={Number((double)frames / fps)}[a]");
        return graph.ToString();
    }

    /// <summary>
    /// BAN-3, in the frame of the recording: whatever a layout takes from it is blurred already. Every place is cut from
    /// the clean frame, so places that overlap are not blurred twice. Like the outer scenes, a blur that touches the
    /// first or the last border of the scenes goes on to the border of the clip (EDL-1).
    /// </summary>
    private static string Blurs(EditList sheet, Func<double, int> frame, int frames)
    {
        int First(Blur b) => b.Start <= sheet.Scenes[0].Start ? 0 : Math.Max(frame(b.Start), 0);
        // to the border: with the frames repeated after the last one
        int Last(Blur b) => b.End >= sheet.Scenes[^1].End ? int.MaxValue : frame(b.End) - 1;

        var places = (sheet.Blurs ?? []).Select(b => (b.Place, b.Sigma, From: First(b), To: Last(b)))
            .Where(b => b.From <= b.To && b.From < frames)
            .GroupBy(b => (b.Place, b.Sigma), b => $"between(n,{b.From},{b.To})");
        return Blurs([.. places.Select(p => (p.Key.Place, p.Key.Sigma, Sum([.. p])))]);
    }

    /// <summary>The filter itself; the screen of the camera shows the banners with it too (CAM-9).</summary>
    /// <param name="places">When: an expression of ffmpeg.</param>
    internal static string Blurs(IReadOnlyList<(Crop Place, double Sigma, string When)> places)
    {
        if (places.Count == 0)
        {
            return "";
        }
        var graph = new StringBuilder().Append(CultureInfo.InvariantCulture, $",split={places.Count + 1}[c0]{Labels("p", places.Count)}");
        for (var k = 0; k < places.Count; k++)
        {
            var (place, sigma, when) = places[k];
            graph.Append(CultureInfo.InvariantCulture, $";[p{k}]{Cut(place)},gblur=sigma={Number(sigma)}:steps={BlurSteps}:enable='{when}'[q{k}]");
            graph.Append(CultureInfo.InvariantCulture, $";[c{k}][q{k}]overlay={place.X}:{place.Y}:enable='{when}'");
            graph.Append(k + 1 < places.Count ? $"[c{k + 1}]" : "");
        }
        return graph.ToString();
    }

    private static string Layout(Scene scene, Style style, int k, double from) => scene.Kind switch
    {
        SceneKind.Face => string.Create(CultureInfo.InvariantCulture, $"{FaceCrop(scene, style, from)},scale={Width}:{Height},setsar=1[o{k}]"),
        SceneKind.ScreenCam => string.Create(CultureInfo.InvariantCulture,
            $"split[a{k}][b{k}];[a{k}]{Cut(scene.CamCrop!)},scale={Width}:{FaceHeight},setsar=1[t{k}];[b{k}]")
            + (style.WideScreen == WideScreen.Whole
                ? Whole(Height - FaceHeight, k, "s")
                : string.Create(CultureInfo.InvariantCulture, $"{Cut(scene.ScreenCrop!)},scale={Width}:{Height - FaceHeight},setsar=1[s{k}]"))
            + string.Create(CultureInfo.InvariantCulture, $";[t{k}][s{k}]vstack[o{k}]"),
        SceneKind.Screen => Whole(Height, k, "o"),
        _ => throw new InvalidOperationException(),
    };

    /// <summary>The whole picture across the width of a block, over a blurred copy of itself.</summary>
    private static string Whole(int height, int k, string output) => string.Create(CultureInfo.InvariantCulture,
        $"split[wa{k}][wb{k}];[wa{k}]scale={Width}:{height}:force_original_aspect_ratio=increase,crop={Width}:{height},{Background}[wg{k}];")
        + string.Create(CultureInfo.InvariantCulture, $"[wb{k}]scale={Width}:-2[wf{k}];[wg{k}][wf{k}]overlay=(W-w)/2:(H-h)/2,setsar=1[{output}{k}]");

    private static string Cut(Crop crop) => string.Create(CultureInfo.InvariantCulture, $"crop={crop.Width}:{crop.Height}:{crop.X}:{crop.Y}");

    private static string FaceCrop(Scene scene, Style style, double from)
    {
        if (!style.FaceTracking || scene.Path is not { Count: > 0 } path)
        {
            return Cut(scene.Crop!);
        }
        // A sum of ramps, one for every move of the crop.
        List<string> ramps = [Number(path[0].X), .. path.Zip(path.Skip(1)).Where(p => p.First.X != p.Second.X).Select(p => string.Create(CultureInfo.InvariantCulture,
            $"({Number(p.Second.X - p.First.X)})*clip((t-({Number(p.First.Time - from)}))/{Number(p.Second.Time - p.First.Time)},0,1)"))];
        // exact=1: without it the crop moves by two pixels at a time
        return string.Create(CultureInfo.InvariantCulture, $"crop={scene.Crop!.Width}:{scene.Crop.Height}:'{Sum(ramps)}':{scene.Crop.Y}:exact=1");
    }

    /// <summary>Added in pairs: a plain a+b+c is as deep as it is long, and ffmpeg refuses an expression deeper than about a hundred.</summary>
    private static string Sum(IReadOnlyList<string> terms) => terms.Count == 1
        ? terms[0]
        : $"({Sum([.. terms.Take(terms.Count / 2)])}+{Sum([.. terms.Skip(terms.Count / 2)])})";

    /// <summary>
    /// ZOOM-5, under the subtitles. `perspective` moves the picture by parts of a pixel; scale and zoompan round to whole
    /// ones, and a slow zoom would tremble. A zoom that is not whole inside the borders is left out, like a word (EDL-1).
    /// </summary>
    private static string Zooms(EditList sheet, Func<double, int> frame)
    {
        var zooms = (sheet.Zooms ?? []).Where(z => sheet.Start <= z.Start && z.Back <= sheet.End)
            .Select(z => (z.X, z.Y, Part: 1 - 1 / z.Scale, From: frame(z.Start), To: frame(z.End), Back: frame(z.Back)))
            .Select(z => (z.X, z.Y, z.Part, Ramp: Ramp(z.From, z.To, z.Back), Time: $"between(n,{z.From},{z.Back})")).ToList();
        if (zooms.Count == 0)
        {
            return "";
        }
        var left = $"'{Side(zooms.Select(z => (z.X * z.Part, z.Ramp)))}'";
        var top = $"'{Side(zooms.Select(z => (z.Y * z.Part, z.Ramp)))}'";
        var right = $"'W-{Side(zooms.Select(z => ((Width - z.X) * z.Part, z.Ramp)))}'";
        var bottom = $"'H-{Side(zooms.Select(z => ((Height - z.Y) * z.Part, z.Ramp)))}'";
        return $",format=yuv420p,perspective={left}:{top}:{right}:{top}:{left}:{bottom}:{right}:{bottom}:interpolation={ZoomInterpolation}:sense=source:eval=frame"
            + $":enable='{Sum([.. zooms.Select(z => z.Time)])}'"; // half of the time; the other frames go through as they are

        static string Side(IEnumerable<(double Way, string Ramp)> moves) => Sum([.. moves.Select(m => $"{Number(Math.Round(m.Way, 3))}*{m.Ramp}")]);

        // 0…1…0 with soft ends; `in` counts frames from 1, `n` from 0
        static string Ramp(int from, int to, int back) => string.Create(CultureInfo.InvariantCulture,
            $"(st(0,clip((in-{from + 1})/{Math.Max(to - from, 1)},0,1)*(1-clip((in-{to + 1})/{Math.Max(back - to, 1)},0,1)))*0+{ZoomEase.Replace("p", "ld(0)")})");
    }

    private static string Labels(string name, int count) => string.Concat(Enumerable.Range(0, count).Select(k => $"[{name}{k}]"));

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>A path inside a filter graph: escaped once for the filter's options and once more for the graph.</summary>
    private static string Quote(string path)
    {
        var option = Path.GetFullPath(path).Replace('\\', '/').Replace(":", "\\:").Replace("'", "\\'");
        return $"'{option.Replace("'", "'\\''")}'";
    }
}
