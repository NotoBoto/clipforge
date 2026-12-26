using System.Globalization;
using System.Text;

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

/// <summary>Runs a program to its end and returns its standard output; throws if its exit code is not 0.</summary>
public delegate Task<string> RunTool(string program, IReadOnlyList<string> arguments, CancellationToken cancel);

/// <summary>One ffmpeg run on the processor: layout, subtitles, encoding (LAY-3, LAY-9, REN-2…REN-5).</summary>
public sealed class FfmpegClipRenderer(string ffmpeg, string ffprobe, RunTool run) : IClipRenderer
{
    public const int Width = 1080;
    public const int Height = 1920;
    private const int FaceHeight = 768; // the face block of ScreenCam, the screen takes the rest

    public async Task RenderAsync(string video, EditList sheet, string subtitles, string clip, CancellationToken cancel)
    {
        sheet.Checked();
        var fontFile = Path.Combine(Style.FontFolder, sheet.Style.FontFile);
        var words = sheet.Words.Where(w => sheet.Start <= w.Start && w.End <= sheet.End)
            .Select(w => w with { Start = w.Start - sheet.Start, End = w.End - sheet.Start });
        await File.WriteAllTextAsync(subtitles, Subtitles.ToAss(words, sheet.Style, new FontWidth(fontFile)), cancel);
        await run(ffmpeg, Arguments(video, sheet, subtitles, clip), cancel);
        await ClipCheck.RunAsync(ffprobe, run, clip, sheet, cancel);
    }

    public static IReadOnlyList<string> Arguments(string video, EditList sheet, string subtitles, string clip) =>
    [
        "-v", "warning", "-nostats", "-nostdin", "-y",
        "-ss", Number(sheet.Start), "-t", Number(sheet.End - sheet.Start), "-i", Path.GetFullPath(video),
        "-filter_complex", Graph(sheet, subtitles), "-map", "[v]", "-map", "[a]",
        "-map_metadata", "-1", "-map_chapters", "-1", // the title and the link of the recording stay out of the clip
        "-c:v", "libx264", "-preset", "veryfast", "-crf", Number(sheet.Style.Crf),
        "-c:a", "aac", "-b:a", "160k", Path.GetFullPath(clip),
    ];

    private static string Graph(EditList sheet, string subtitles)
    {
        var fps = sheet.Style.Fps;
        // The first frame of the clip that shows the moment. 0.52 and not 0.5: times in the sheet are rounded to a millisecond.
        int Frame(double time) => (int)Math.Floor((time - sheet.Start) * fps + 0.52);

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
            $"[0:v:0]fps={fps}:start_time=0,tpad=stop_mode=clone:stop_duration=0.2,split={pieces.Count}{Labels("i", pieces.Count)}");
        for (var k = 0; k < pieces.Count; k++)
        {
            var (scene, from, to) = pieces[k];
            graph.Append(CultureInfo.InvariantCulture, $";[i{k}]trim=start_frame={from}:end_frame={to},setpts=PTS-STARTPTS,");
            graph.Append(Layout(scene, sheet.Style, k, sheet.Start + (double)from / fps));
        }
        graph.Append(CultureInfo.InvariantCulture,
            $";{Labels("o", pieces.Count)}concat=n={pieces.Count}:v=1:a=0,ass={Quote(subtitles)}:fontsdir={Quote(Style.FontFolder)},format=yuv420p[v]");
        // Silence instead of a hole in the sound, or everything after it would move; no change of loudness (REN-3).
        graph.Append(CultureInfo.InvariantCulture,
            $";[0:a:0]aresample=async=1:first_pts=0,apad,atrim=end={Number((double)frames / fps)}[a]");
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
        $"split[wa{k}][wb{k}];[wa{k}]scale={Width}:{height}:force_original_aspect_ratio=increase,crop={Width}:{height},boxblur=20[wg{k}];")
        + string.Create(CultureInfo.InvariantCulture, $"[wb{k}]scale={Width}:-2[wf{k}];[wg{k}][wf{k}]overlay=(W-w)/2:(H-h)/2,setsar=1[{output}{k}]");

    private static string Cut(Crop crop) => string.Create(CultureInfo.InvariantCulture, $"crop={crop.Width}:{crop.Height}:{crop.X}:{crop.Y}");

    private static string FaceCrop(Scene scene, Style style, double from)
    {
        if (!style.FaceTracking || scene.Path is not { Count: > 0 } path)
        {
            return Cut(scene.Crop!);
        }
        // A sum of ramps and not nested conditions: ffmpeg limits their depth.
        var x = new StringBuilder(Number(path[0].X));
        foreach (var (a, b) in path.Zip(path.Skip(1)).Where(p => p.First.X != p.Second.X))
        {
            x.Append(CultureInfo.InvariantCulture, $"+({Number(b.X - a.X)})*clip((t-({Number(a.Time - from)}))/{Number(b.Time - a.Time)},0,1)");
        }
        // exact=1: without it the crop moves by two pixels at a time
        return string.Create(CultureInfo.InvariantCulture, $"crop={scene.Crop!.Width}:{scene.Crop.Height}:'{x}':{scene.Crop.Y}:exact=1");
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
