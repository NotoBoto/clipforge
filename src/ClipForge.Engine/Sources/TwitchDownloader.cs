using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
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

    internal const string NotGiven = "Twitch не отдал запись: удалена, закрыта или сбой";

    public async Task<RecordingInfo> AskAsync(string recording, CancellationToken cancel)
    {
        var answer = new List<string>();
        var refusal = 0;
        var playlistAsked = false;
        try
        {
            await RunAsync(InfoArguments(recording), answer.Add, line =>
            {
                refusal = HttpCode().Match(line) is { Success: true } code ? int.Parse(code.ValueSpan) : refusal;
                playlistAsked |= line.Contains("TwitchHelper.GetVideoPlaylist("); // the stack names the request that failed
            }, cancel);
        }
        // The same code to another request may be about the program or the address of the PC, not about the recording.
        catch (RefusedException) when (playlistAsked && refusal is 403 or 404)
        {
            throw NotGivenNow();
        }

        return Parse(answer);
    }

    public async Task<int> VideoAsync(string recording, Quality quality, string file, CancellationToken cancel)
    {
        var notes = new DownloadNotes();
        try
        {
            await RunAsync(VideoArguments(recording, quality, file, SettingsPaths.FullPath(folder, "ffmpeg")), notes.Take, null, cancel);
        }
        finally
        {
            log?.Write($"videodownload: {notes}");
        }

        return notes.Lost == 0 ? notes.SoundRefused
            : throw new RefusedException("часть кусков записи не скачалась"); // SRC-7: although the code is 0
    }

    public Task ChatAsync(string recording, string file, CancellationToken cancel) =>
        RunAsync(ChatArguments(recording, file), null, null, cancel);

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

    internal ProgramStart Start(string program, IReadOnlyList<string> arguments) => new(program, arguments)
    {
        WorkingFolder = folder.Temp, // cleaned before every step
        Hang = HangLimit.TwitchDownloader,
        Growing = [folder.Temp, .. arguments.SkipWhile(a => a != "-o").Skip(1).Take(1)], // the cache and the file itself
    };

    internal async Task RunAsync(IReadOnlyList<string> arguments, Action<string>? onOutput, Action<string>? onError, CancellationToken cancel)
    {
        var command = arguments[0];
        if (!Commands.Contains(command))
            throw new InvalidOperationException("this command of TwitchDownloader is not allowed");
        Directory.CreateDirectory(folder.Temp);
        var trouble = new Trouble();
        var start = Start(Program(folder), arguments) with
        {
            OnOutput = onOutput,
            OnError = line =>
            {
                trouble.Take(line);
                onError?.Invoke(line);
            },
        };
        log?.Write($"{command}: started");
        ProgramResult result;
        try
        {
            result = await RunningProgram.RunAsync(start, log: null, cancel);
        }
        catch (Win32Exception e)
        {
            throw new SettingsException("не удалось запустить программу по пути twitch_downloader из settings.json", e);
        }

        log?.Write($"{command}: {result.Reason}");
        if (StepResult.Of(result) is StepResult.Failed { Reason: var reason })
        {
            log?.Write($"{command}: {trouble.ForLog}");
            throw new RefusedException($"TwitchDownloader ({command}): {reason}{trouble}");
        }
    }

    /// <summary>The original of stage 1 takes more than a viewer gets (SRC-2, rule 2 of docs/INVARIANTS.md), and a path is easy to mix up.</summary>
    internal static string Program(DataFolder folder)
    {
        var program = SettingsPaths.FullPath(folder, "twitch_downloader");
        var core = Path.Combine(Path.GetDirectoryName(program)!, "TwitchDownloaderCore.dll");
        if (!File.Exists(core))
            throw new SettingsException("рядом с программой twitch_downloader из settings.json нет TwitchDownloaderCore.dll");
        try
        {
            return File.ReadAllBytes(core).AsSpan().IndexOf(Encoding.Unicode.GetBytes("include_unavailable")) < 0 ? program
                : throw new SettingsException("путь twitch_downloader в settings.json ведёт к чужому TwitchDownloader, а нужна своя копия");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SettingsException("TwitchDownloaderCore.dll рядом с программой twitch_downloader из settings.json не читается", e);
        }
    }

    /// <summary>`info -f Raw`: a line about the recording, a line about its chapters, then the playlist as Twitch gave it.</summary>
    internal static RecordingInfo Parse(IReadOnlyList<string> answer)
    {
        try
        {
            var first = answer.TakeWhile(line => !line.StartsWith('{')).Count();
            using var json = JsonDocument.Parse(answer.ElementAtOrDefault(first) ?? "");
            var video = json.RootElement.GetProperty("data").GetProperty("video");
            var playlist = answer.Skip(first + 2).Select(line => line.Trim()).ToList();
            // For such a recording `info` does not fail, it prints the refusal in the place of the playlist.
            if (playlist.Any(line => line.Contains("vod_manifest_restricted") || line.Contains("unauthorized_entitlements")))
                throw new RecordingGoneException("запись только для подписчиков");
            // Nothing at all: no details, no token (then the chapters are `null` too), no playlist. With any of them it is a failure of one request.
            if (video.ValueKind == JsonValueKind.Null)
                throw playlist.All(line => line.Length == 0) && answer.ElementAtOrDefault(first + 1) is "null" ? NotGivenNow() : Unclear();
            if (video.GetProperty("status").GetString() is var status && status != "RECORDED")
                throw status is null ? Unclear() : new RecordingGoneException("стрим ещё идёт, или запись не готова", notReady: true);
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

    private static RecordingGoneException NotGivenNow() => new($"{NotGiven}; можно повторить", sure: false);

    // "Response status code does not indicate success: 503 (Service Unavailable)."
    [GeneratedRegex(@"\b[45][0-9]{2}(?= \()")]
    internal static partial Regex HttpCode();
}

/// <summary>Why the program failed, in our own words: its own lines have ids, names and paths in them (LOG-2).</summary>
internal sealed partial class Trouble
{
    private static readonly (string Said, string Ours)[] Known =
    [
        ("Failed to finalize video", "ffmpeg не собрал файл"),
        ("Too many parts are missing or corrupt", "не скачалось слишком много кусков"),
        ("Twitch kept limiting chat requests", "Twitch ограничивает частоту запросов чата"),
        ("System.Net.Sockets.SocketException", "нет связи с Twitch"),
        ("HttpClient.Timeout", "Twitch не ответил вовремя"),
        ("ERROR(S):", "программа не приняла параметры запуска"),
    ];

    private readonly HashSet<string> phrases = [], types = [];

    public string ForLog => $"trouble: {string.Join(", ", phrases.Concat(types).DefaultIfEmpty("unknown"))}";

    public void Take(string line)
    {
        phrases.UnionWith(Known.Where(k => line.Contains(k.Said)).Select(k => k.Ours));
        phrases.UnionWith(TwitchDownloader.HttpCode().Matches(line).Select(m => $"Twitch ответил кодом {m.Value}"));
        types.UnionWith(ExceptionType().Matches(line).Select(m => m.Groups[1].Value));
    }

    /// <summary>For the user; the types only when nothing better is known.</summary>
    public override string ToString() =>
        (phrases.Count > 0 ? phrases : types) is { Count: > 0 } known ? $": {string.Join(", ", known)}" : "";

    [GeneratedRegex(@"^(?:Unhandled exception\. | ---> )?(System\.[A-Za-z.]+Exception)\b")]
    private static partial Regex ExceptionType();
}

/// <summary>SRC-7: what the log of `videodownload` says about the chunks; judge_log in stage01/check05_video/frames.py.</summary>
internal sealed partial class DownloadNotes
{
    private static readonly string[] Stubs =
        ["using stubs instead", "will be missing from the finalized video", "Failed to emit part stubs"];

    private int errors, warnings, stubs, givenUp;
    private bool secondPass;
    private string ffmpeg = "";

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
        ffmpeg = FfmpegCode().Match(line) is { Success: true } code ? $", ffmpeg code {code.Groups[1].Value}" : ffmpeg;
        SoundRefused += Refused().IsMatch(line) ? 1 : 0;
    }

    public override string ToString() => $"errors {errors}, warnings {warnings}, second pass {(secondPass ? "yes" : "no")}, "
        + $"stubs {stubs}, given up {givenUp}, refused with sound {SoundRefused}{ffmpeg}";

    // The same line is written about an ordinary chunk of a fresh recording, hence "-muted" in the name.
    [GeneratedRegex(@"when trying to unmute \S*-muted")]
    private static partial Regex Refused();

    [GeneratedRegex(@"Failed to finalize video \(code (-?[0-9]+)\)")]
    private static partial Regex FfmpegCode();
}
