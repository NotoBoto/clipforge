using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Selection;

namespace ClipForge.Engine.Checks;

/// <summary>TECH-1, TECH-2, TECH-3, TECH-5: the file as it is, without models. The numbers are those of QP-5 (docs/stage04/01_tech.md).</summary>
public sealed class FileCheck : ICheck
{
    private const double Black = 2, Frozen = 10, Silent = 5, Quiet = -40, CutWord = 0.15;
    private const double Rounding = 0.02; // less than a frame: ffmpeg rounds the times it writes
    private const double Joined = 0.1; // the codec draws a still picture a little differently now and then

    public CheckPart Part => CheckPart.File;

    public string Version(DataFolder folder) => "1"; // greater when a number or a rule here changes

    public async Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel)
    {
        if (SettingsPaths.Missing(run.Job.Folder, "ffmpeg", "ffprobe") is { } wrong)
            return wrong;
        foreach (var clip in run.Clips)
            await run.LookAsync(clip, () => LookAsync(run.Job, clip, cancel));
        return null;
    }

    private static async Task<IReadOnlyList<Finding>> LookAsync(StepJob job, CheckedClip clip, CancellationToken cancel)
    {
        var (folder, file) = (job.Folder, job.Folder.Clip(clip.Id));
        if (clip.Sha256 is null || !File.Exists(file))
            return [Refusal(FindingCategory.FileMissing)];
        var sheet = EditList.Parse(await File.ReadAllTextAsync(folder.Sheet(job.Recording, clip.Id), cancel));
        var length = sheet.End - sheet.Start;

        var probed = new StringBuilder();
        var probe = await RunningProgram.RunAsync(new(folder.Setting("ffprobe"), ClipCheck.Arguments(file)) { Hang = HangLimit.Ffmpeg, OnOutput = line => probed.AppendLine(line) }, job.Log, cancel);
        if (probe is { End: ProgramEnd.Exited, ExitCode: 1 }) // it says so of a file it cannot read
        {
            Free(file);
            return [Refusal(FindingCategory.FileBroken)];
        }

        if (!probe.Succeeded)
            throw new ProgramFailedException("ffprobe", probe);
        if (ClipCheck.Problem(probed.ToString(), length, sheet.Style.Fps, FfmpegClipRenderer.LostTail) is { } problem)
        {
            job.Log?.Write($"clip {clip.Id}: {problem}");
            return [Refusal(FindingCategory.FileBroken)];
        }

        var said = new StringBuilder();
        // Not to the log: every line of the filters would be there.
        var program = await RunningProgram.RunAsync(new(folder.Setting("ffmpeg"), Arguments(file)) { Hang = HangLimit.Ffmpeg, HalfOfCores = true, OnError = line => said.AppendLine(line) }, null, cancel);
        if (!program.Succeeded)
            throw new ProgramFailedException("ffmpeg", program);
        return [.. Findings(said.ToString(), ClipCheck.PictureLength(probed.ToString())), .. CutWords(Transcript.Read(folder.Transcript(job.Recording)), sheet.Start, sheet.End)];
    }

    /// <summary>CHK-6: ffprobe says the same of a file another program holds, and that one is not broken.</summary>
    private static void Free(string file)
    {
        try
        {
            using var _ = File.OpenRead(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RefusedException("файл клипа занят другой программой");
        }
    }

    /// <summary>The place of the subtitles is covered: they change on a still picture too (TECH-2).</summary>
    private static string[] Arguments(string clip) =>
    [
        "-hide_banner", "-nostats", "-nostdin", "-loglevel", "level+info", "-i", clip,
        "-vf", "drawbox=x=0:y=1000:w=iw:h=280:color=black:t=fill,blackdetect=d=0.1,freezedetect=n=-50dB:d=0.5",
        "-af", "silencedetect=n=-70dB:d=0.5,volumedetect", "-f", "null", "-",
    ];

    /// <param name="said">What ffmpeg and its filters have written.</param>
    /// <param name="length">Of the picture of the file, not of the list: the clip may be shorter.</param>
    internal static IEnumerable<Finding> Findings(string said, double length)
    {
        // TECH-1: a spoiled middle. ffmpeg goes on and ends with 0.
        if (said.Contains("[error]", StringComparison.Ordinal) || said.Contains("[fatal]", StringComparison.Ordinal))
        {
            yield return Refusal(FindingCategory.FileBroken);
            yield break;
        }

        foreach (var (from, to) in Spans("black", Black))
            yield return Refusal(FindingCategory.BlackFrame, from, to);
        foreach (var (from, to) in Spans("freeze", Frozen, Joined))
            yield return new(CheckPart.File, FindingCategory.FrozenPicture, FindingKind.Note, from, to);
        foreach (var (from, to) in Spans("silence", Silent))
            yield return Refusal(FindingCategory.NoSound, from, to);
        var volume = Regex.Match(said, @"mean_volume: (-?[\d.]+|-inf) dB");
        if (!volume.Success)
            throw new InvalidDataException("ffmpeg has not said the volume");
        if (volume.Groups[1].Value == "-inf" || Number(volume.Groups[1].Value) < Quiet)
            yield return Refusal(FindingCategory.TooQuiet);

        // One that goes on to the end of the clip has a beginning only.
        List<(double From, double To)> Spans(string name, double least, double joined = 0)
        {
            var found = new List<(double From, double To)>();
            foreach (Match match in Regex.Matches(said, $@"{name}_(start|end): ?(-?[\d.]+(?:e-?\d+)?)"))
            {
                var at = Math.Max(0, Number(match.Groups[2].Value));
                if (match.Groups[1].Value == "end")
                    found[^1] = found[^1] with { To = at };
                else if (found.Count > 0 && at - found[^1].To <= joined)
                    found[^1] = found[^1] with { To = length };
                else
                    found.Add((at, length));
            }

            return found.FindAll(s => s.To - s.From >= least - Rounding);
        }
    }

    /// <summary>TECH-5, TECH-6: a border is inside a word when more than a little of the word is on both sides.</summary>
    internal static IEnumerable<Finding> CutWords(IReadOnlyList<Selection.Word> words, double start, double end)
    {
        if (IsCut(start))
            yield return Refusal(FindingCategory.WordCutAtStart);
        if (IsCut(end))
            yield return Refusal(FindingCategory.WordCutAtEnd);

        bool IsCut(double border) => words.Any(w => border - w.Start > CutWord && w.End - border > CutWord);
    }

    private static Finding Refusal(FindingCategory what, double? from = null, double? to = null) => new(CheckPart.File, what, FindingKind.Refusal, from, to);

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}
