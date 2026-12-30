using System.Text.Json;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Tests.Sources;

/// <summary>What the imitation does at one start.</summary>
/// <param name="File">Copied to the place given with -o.</param>
/// <param name="Share">How much of the file is written before the end.</param>
/// <param name="Breaks">settings.json is broken meanwhile.</param>
internal sealed record Act(string Out = "", string Error = "", int Code = 0, string? File = null, double Share = 1, bool Hang = false, bool Breaks = false);

/// <summary>
/// The imitation of TwitchDownloaderCLI, a process of its own: this very program (Processes/JobHost.cs). It never asks the
/// network. The scenario and the list of starts lie in the data folder, next to tmp\ where it is started.
/// </summary>
internal static class FakeTwitchDownloader
{
    private const string Scenario = "scenario.json", Starts = "starts.jsonl";

    public static string Program { get; } = Path.ChangeExtension(typeof(FakeTwitchDownloader).Assembly.Location, ".exe");

    public static string Ffprobe { get; } = Environment.GetEnvironmentVariable("PATH")!.Split(';')
        .Select(folder => Path.Combine(folder.Trim('"'), "ffprobe.exe")).First(File.Exists);

    /// <summary>The n-th start of a command does the n-th act, or the last one.</summary>
    public static void Prepare(DataFolder folder, params (string Command, Act[] Acts)[] scenario)
    {
        File.WriteAllText(Path.Combine(folder.Root, Scenario), JsonSerializer.Serialize(scenario.ToDictionary(s => s.Command, s => s.Acts)));
        // Any file will do for ffmpeg: the imitation does not start it.
        Settings(folder);
    }

    /// <param name="wrong">The name of the path that is <paramref name="path"/> instead of the right one; null: not given at all.</param>
    public static void Settings(DataFolder folder, string wrong = "", string? path = null)
    {
        var paths = new Dictionary<string, string?> { ["twitch_downloader"] = Program, ["ffmpeg"] = Program, ["ffprobe"] = Ffprobe };
        if (wrong != "")
            paths[wrong] = path;
        File.WriteAllText(Path.Combine(folder.Root, "settings.json"), JsonSerializer.Serialize(paths));
    }

    public static List<string[]> Started(DataFolder folder) => Path.Combine(folder.Root, Starts) is var file && !File.Exists(file) ? []
        : [.. File.ReadLines(file).Select(line => JsonSerializer.Deserialize<string[]>(line)!)];

    public static int Run(string[] args)
    {
        File.AppendAllText(Path.Combine("..", Starts), JsonSerializer.Serialize(args) + "\n");
        var acts = JsonSerializer.Deserialize<Dictionary<string, Act[]>>(File.ReadAllText(Path.Combine("..", Scenario)))![args[0]];
        var number = File.ReadLines(Path.Combine("..", Starts)).Count(line => JsonSerializer.Deserialize<string[]>(line)![0] == args[0]);
        var act = acts[Math.Min(number, acts.Length) - 1];
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        Console.Write(act.Out);
        Console.Error.Write(act.Error);
        if (act.File is not null)
        {
            var bytes = File.ReadAllBytes(act.File);
            File.WriteAllBytes(args[Array.IndexOf(args, "-o") + 1], bytes[..(int)(bytes.Length * act.Share)]);
            Directory.CreateDirectory("TwitchDownloader");
            File.WriteAllText(Path.Combine("TwitchDownloader", "0.ts"), "chunk");
        }

        if (act.Breaks)
            File.WriteAllText(Path.Combine("..", "settings.json"), "{");
        if (act.Hang)
            Thread.Sleep(TimeSpan.FromMinutes(10));
        return act.Code;
    }
}
