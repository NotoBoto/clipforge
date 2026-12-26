using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Sources;

/// <summary>
/// Our copy of TwitchDownloader, one process for one request (SRC-2…SRC-4). What it prints has the title, the channel,
/// addresses and ids in it, so none of it goes to the log: only our own words and numbers do (LOG-2).
/// </summary>
internal sealed partial class TwitchDownloader(DataFolder folder, TechLog? log) : IRecordingSource
{
    private const string AllLevels = "Status,Info,Warning,Error,Verbose";

    /// <summary>Nothing else is ever started: its command `update`, for one, puts the original in the place of our copy.</summary>
    internal static readonly IReadOnlyList<string> Commands = ["info", "videodownload", "chatdownload"];

    public async Task<RecordingInfo> AskAsync(string recording, CancellationToken cancel)
    {
        var answer = new List<string>();
        var refusal = 0;
        try
        {
            await RunAsync(InfoArguments(recording), [], answer.Add, code => refusal = code, cancel);
        }
        catch (RefusedException) when (refusal is 403 or 404)
        {
            throw new RecordingGoneException($"Twitch не отдаёт запись: код {refusal}");
        }

        return Parse(answer);
    }

    public async Task<int> VideoAsync(string recording, Quality quality, string file, CancellationToken cancel)
    {
        var ffmpeg = folder.Setting("ffmpeg");
        if (!File.Exists(ffmpeg))
            throw new RefusedException("ffmpeg нет там, куда ведёт путь в settings.json");
        var notes = new DownloadNotes();
        await RunAsync(VideoArguments(recording, quality, file, ffmpeg), [folder.Temp, file], notes.Take, null, cancel);
        log?.Write($"videodownload: {notes}");
        return notes.Lost == 0 ? notes.SoundRefused
            : throw new RefusedException("часть кусков записи не скачалась"); // SRC-7: although the code is 0
    }

    public Task ChatAsync(string recording, string file, CancellationToken cancel) =>
        RunAsync(ChatArguments(recording, file), [folder.Temp, file], null, null, cancel);

    internal static string[] InfoArguments(string recording) =>
        ["info", "-u", recording, "-f", "Raw", "--banner", "false", "--log-level", "None"];

    internal string[] VideoArguments(string recording, Quality quality, string file, string ffmpeg) =>
    [
        "videodownload", "-u", recording, "-o", file, "-q", quality.Name, "-t", "1", "--collision", "Overwrite",
        "--temp-path", folder.Temp, "--ffmpeg-path", ffmpeg, "--banner", "false", "--log-level", AllLevels,
    ];

    internal string[] ChatArguments(string recording, string file) =>
    [
        "chatdownload", "-u", recording, "-o", file, "-t", "1", "--timestamp-format", "Relative", "--collision", "Overwrite",
        "--temp-path", folder.Temp, "--banner", "false", "--log-level", AllLevels,
    ];

    /// <param name="onRefusal">Told the code of an HTTP answer from the text of an exception.</param>
    internal async Task RunAsync(IReadOnlyList<string> arguments, IReadOnlyList<string> growing, Action<string>? onOutput,
        Action<int>? onRefusal, CancellationToken cancel)
    {
        var command = arguments[0];
        if (!Commands.Contains(command))
            throw new InvalidOperationException("this command of TwitchDownloader is not allowed");
        Directory.CreateDirectory(folder.Temp);
        var start = new ProgramStart(Program(), arguments)
        {
            WorkingFolder = folder.Temp, // cleaned before every step
            Hang = HangLimit.TwitchDownloader,
            Growing = growing,
            OnOutput = onOutput,
            OnError = line =>
            {
                foreach (var code in HttpCode().Matches(line).Select(m => int.Parse(m.Groups[1].ValueSpan)))
                {
                    log?.Write($"{command}: HTTP answer {code}");
                    onRefusal?.Invoke(code);
                }
            },
        };
        log?.Write($"{command}: started");
        var result = await RunningProgram.RunAsync(start, log: null, cancel);
        log?.Write($"{command}: {result.Reason}");
        if (StepResult.Of(result) is StepResult.Failed { Reason: var reason })
            throw new RefusedException($"TwitchDownloader ({command}): {reason}");
    }

    /// <summary>The original of stage 1 takes more than a viewer gets (SRC-2, rule 2 of docs/INVARIANTS.md), and a path is easy to mix up.</summary>
    private string Program()
    {
        var program = folder.Setting("twitch_downloader");
        var core = Path.Combine(Path.GetDirectoryName(program) ?? "", "TwitchDownloaderCore.dll");
        if (!File.Exists(program) || !File.Exists(core))
            throw new RefusedException("TwitchDownloader нет там, куда ведёт путь в settings.json");
        return File.ReadAllBytes(core).AsSpan().IndexOf(Encoding.Unicode.GetBytes("include_unavailable")) < 0 ? program
            : throw new RefusedException("путь в settings.json ведёт к чужому TwitchDownloader, а нужна своя копия");
    }

    /// <summary>`info -f Raw`: a line about the recording, a line about its chapters, then the playlist as Twitch gave it.</summary>
    internal static RecordingInfo Parse(IReadOnlyList<string> answer)
    {
        try
        {
            var first = answer.TakeWhile(line => !line.StartsWith('{')).Count();
            using var json = JsonDocument.Parse(answer.ElementAtOrDefault(first) ?? "");
            var video = json.RootElement.GetProperty("data").GetProperty("video");
            if (video.ValueKind == JsonValueKind.Null)
                throw new RecordingGoneException("запись удалена");
            if (video.GetProperty("status").GetString() is var status && status != "RECORDED")
                throw status is null ? Unclear() : new RecordingGoneException("стрим ещё идёт, или запись не готова");
            var playlist = answer.Skip(first + 2).Select(line => line.Trim()).ToList();
            // For such a recording `info` does not fail, it prints the refusal in the place of the playlist.
            if (playlist.Any(line => line.Contains("vod_manifest_restricted") || line.Contains("unauthorized_entitlements")))
                throw new RecordingGoneException("запись только для подписчиков");
            var seconds = video.GetProperty("lengthSeconds").GetDouble();
            return seconds > 0 && playlist.Contains("#EXTM3U")
                ? new RecordingInfo(video.GetProperty("createdAt").GetDateTimeOffset(), seconds, Quality.Best(playlist))
                : throw Unclear();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw Unclear();
        }

        static RefusedException Unclear() => new("ответ Twitch о записи не разобрать");
    }

    // "Response status code does not indicate success: 503 (Service Unavailable)."
    [GeneratedRegex(@"\b([45][0-9]{2})(?= \()")]
    private static partial Regex HttpCode();
}

/// <summary>SRC-7: what the log of `videodownload` says about the chunks; judge_log in stage01/check05_video/frames.py.</summary>
internal sealed partial class DownloadNotes
{
    private static readonly string[] Stubs =
        ["using stubs instead", "will be missing from the finalized video", "Failed to emit part stubs"];

    private int errors, warnings, stubs, givenUp;
    private bool secondPass;

    /// <summary>Not zero: the file has a hole, whatever the exit code says.</summary>
    public int Lost => stubs + givenUp;

    /// <summary>Twitch refused to give a muted chunk with its sound; it is then taken muted, the file is good.</summary>
    public int SoundRefused { get; private set; }

    public void Take(string line)
    {
        errors += line.Contains("[ERROR]") ? 1 : 0;
        warnings += line.Contains("[WARNING]") ? 1 : 0;
        stubs += Stubs.Any(line.Contains) ? 1 : 0;
        // An error before the second pass is still repaired; after it the chunk is given up.
        givenUp += secondPass && line.Contains("Error while downloading") ? 1 : 0;
        secondPass |= line.Contains("parts were missing or corrupt and will be redownloaded");
        SoundRefused += Refused().IsMatch(line) ? 1 : 0;
    }

    public override string ToString() => $"errors {errors}, warnings {warnings}, second pass {(secondPass ? "yes" : "no")}, "
        + $"stubs {stubs}, given up {givenUp}, refused with sound {SoundRefused}";

    // The same line is written about an ordinary chunk of a fresh recording, hence "-muted" in the name.
    [GeneratedRegex(@"when trying to unmute \S*-muted")]
    private static partial Regex Refused();
}
