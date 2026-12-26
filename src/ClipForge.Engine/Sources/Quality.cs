using System.Globalization;
using System.Text.RegularExpressions;

namespace ClipForge.Engine.Sources;

/// <summary>A quality of a recording that TwitchDownloader surely finds by its name.</summary>
/// <param name="Bandwidth">Bits a second; 0: not given.</param>
public sealed partial record Quality(string Name, int Height, double Fps, long Bandwidth)
{
    private const int MaxHeight = 1080;

    private sealed record Stream(string Id, string IvsName, string[] Groups, int Height, double Fps, long Bandwidth, string Address)
    {
        public string Folder => Address.Split('/') is { Length: > 1 } parts ? parts[^2] : "";
        public bool IsAudio => Folder.Equals("audio_only", StringComparison.OrdinalIgnoreCase) || Has(Id, "audio") || Has(IvsName, "audio");
        public bool IsPortrait => !In("landscape") && (In("portrait") || PortraitFolder().IsMatch(Address));

        private bool In(string group) => Groups.Contains(group, StringComparer.OrdinalIgnoreCase);
        private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// SRC-3: the highest not above 1080p, then the most frames a second. TwitchDownloader silently replaces a name it does
    /// not know by the best quality, so only those are taken whose name it cannot mistake (SRC-4): pick_quality in
    /// stage01/check05_video/frames.py. The form "720p60" also keeps out its key words: best, source, chunked, worst, audio.
    /// </summary>
    internal static Quality? Best(IReadOnlyList<string> playlist)
    {
        var streams = Read(playlist);
        return streams
            .Where(s => ExactName().IsMatch(s.Id) && !s.IsAudio && !s.IsPortrait && s.Height is > 0 and <= MaxHeight)
            .Where(s => !streams.Any(other => !ReferenceEquals(other, s) && Clash(s, other)))
            .OrderByDescending(s => s.Height).ThenByDescending(s => s.Fps)
            .Select(s => new Quality(s.Id, s.Height, s.Fps, s.Bandwidth)).FirstOrDefault();
    }

    /// <summary>The tool makes a name of the id or, when the id is of another form, of the height and frame rate or of the address.</summary>
    private static bool Clash(Stream one, Stream other) =>
        one.Id.Equals(other.Id, StringComparison.OrdinalIgnoreCase)
        || (one.Height == other.Height && (other.Fps == 0 || Math.Abs(one.Fps - other.Fps) < 10))
        || ((other.Height == 0 || other.Fps == 0) && one.Id.Equals(other.Folder, StringComparison.OrdinalIgnoreCase));

    private static List<Stream> Read(IReadOnlyList<string> playlist)
    {
        const string head = "#EXT-X-STREAM-INF:";
        var streams = new List<Stream>();
        for (var i = 0; i < playlist.Count; i++)
        {
            if (!playlist[i].StartsWith(head, StringComparison.Ordinal))
                continue;
            var values = Attribute().Matches(playlist[i][head.Length..]).ToLookup(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim('"'));
            string Value(string name) => values[name].FirstOrDefault() ?? "";
            var id = Value("STABLE-VARIANT-ID");
            var name = ExactName().Match(id);
            streams.Add(new Stream(id, Value("IVS-NAME"), Value("IVS-GROUPS").Split(','),
                (int)Number(Value("RESOLUTION").Split('x')[^1], name.Groups[1]), Number(Value("FRAME-RATE"), name.Groups[2]),
                (long)Number(Value("BANDWIDTH")),
                playlist.Skip(i + 1).FirstOrDefault(line => line.Length > 0 && line[0] != '#') ?? $"#{i}"));
        }

        return streams;
    }

    private static double Number(string text, Group? otherwise = null) =>
        double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && number > 0 ? number
        : otherwise is { Success: true } ? double.Parse(otherwise.ValueSpan, CultureInfo.InvariantCulture) : 0;

    [GeneratedRegex(@"\A([0-9]{3,4})p([0-9]{2,3})\z")]
    private static partial Regex ExactName();

    [GeneratedRegex(@"[0-9p]-portrait/")]
    private static partial Regex PortraitFolder();

    [GeneratedRegex("""([A-Z0-9_-]+)=("[^"]*"|[^,]*)""")]
    private static partial Regex Attribute();
}
