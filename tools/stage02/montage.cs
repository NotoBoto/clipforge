#:project ../../src/ClipForge.Engine/ClipForge.Engine.csproj
#:property PublishAot=false
// Checks of session 2.4 on the PC. Called by montage_check.py; the texts stay in the data folder.
//   dotnet run montage.cs widths <words.json> <out.json>     width of every word and the showings of every recording, one line
//   dotnet run montage.cs clip <video> <sheet.json> <out.mp4>    one clip by an edit list
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using ClipForge.Engine.Montage;

var json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
if (args is ["widths", var source, var target])
{
    var style = Style.Load() with { MaxLines = 1 };
    var font = new FontWidth(Path.Combine(Style.FontFolder, style.FontFile));
    var lineWidth = 1080 - 2 * style.SideMargin - 2 * style.Outline;
    var result = JsonSerializer.Deserialize<Dictionary<string, List<Word>>>(File.ReadAllText(source), json)!.ToDictionary(r => r.Key, r => new
    {
        widths = r.Value.Select(w => font.Measure(w.Text, style.FontSize)),
        showings = Subtitles.Split(r.Value, t => font.Measure(t, style.FontSize), lineWidth, 1).Select(s => s[0].Count),
    });
    File.WriteAllText(target, JsonSerializer.Serialize(result, json));
    return 0;
}
if (args is ["clip", var video, var sheet, var clip])
{
    var renderer = new FfmpegClipRenderer("ffmpeg", "ffprobe", Run);
    await renderer.RenderAsync(video, EditList.Parse(File.ReadAllText(sheet)), Path.ChangeExtension(clip, ".ass"), clip, default);
    return 0;
}
return 2;

static async Task<string> Run(string program, IReadOnlyList<string> arguments, CancellationToken cancel)
{
    using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
    process.PriorityClass = ProcessPriorityClass.BelowNormal;
    var output = await process.StandardOutput.ReadToEndAsync(cancel);
    await process.WaitForExitAsync(cancel);
    return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{program}: exit code {process.ExitCode}");
}
