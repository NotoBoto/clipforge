using System.Text.RegularExpressions;

namespace ClipForge.Engine.Selection;

/// <summary>15 seconds in which the chat is much faster than usual around them (SEL-2).</summary>
/// <param name="Times">How many times faster, one decimal.</param>
/// <param name="Laugh">Messages with laughter, percent.</param>
public sealed partial record ChatBurst(int Start, double Times, int Laugh)
{
    private const int Bin = 15;
    private const int Around = 600 / Bin;
    private const int MinMessages = 10;
    private const int MinTimes = 2;

    // Everything Python's splitlines() takes for the end of a line: a message with U+2028 inside is cut there.
    private static readonly char[] LineEnds =
        ['\r', '\n', '\v', '\f', '\u001c', '\u001d', '\u001e', '\u0085', '\u2028', '\u2029'];

    internal string Mark => $"{Prompts.ChatLabel}всплеск ×{PythonNumbers.General(Times)}, смех {Laugh} %";

    /// <summary>
    /// Bursts of a chat saved as text, "[h:mm:ss] nickname: message". Null when there is not a single message: such a
    /// recording goes on without the chat (SEL-4). An empty list: there are messages, but no bursts.
    /// </summary>
    public static List<ChatBurst>? Find(string chat)
    {
        var count = new SortedDictionary<int, int>();
        var laugh = new Dictionary<int, int>();
        foreach (var line in chat.Split(LineEnds))
        {
            if (Message().Match(line) is not { Success: true } m)
            {
                continue;
            }

            var bin = ((int.Parse(m.Groups[1].ValueSpan) * 3600) + (int.Parse(m.Groups[2].ValueSpan) * 60)
                + int.Parse(m.Groups[3].ValueSpan)) / Bin;
            count[bin] = count.GetValueOrDefault(bin) + 1;
            laugh[bin] = laugh.GetValueOrDefault(bin) + (Laughter().IsMatch(m.Groups[4].ValueSpan) ? 1 : 0);
        }

        if (count.Count == 0)
        {
            return null;
        }

        var last = count.Keys.Max();
        var bursts = new List<ChatBurst>();
        foreach (var (bin, messages) in count)
        {
            var from = Math.Max(0, bin - Around);
            var near = Enumerable.Range(from, Math.Min(last, bin + Around) - from + 1)
                .Select(b => count.GetValueOrDefault(b)).Order().ToArray();
            var usual = Math.Max(1, (near[(near.Length - 1) / 2] + near[near.Length / 2]) / 2.0);
            if (messages >= Math.Max(MinMessages, MinTimes * usual))
            {
                bursts.Add(new ChatBurst(
                    bin * Bin,
                    PythonNumbers.Round(messages / usual, 1),
                    (int)Math.Round(100.0 * laugh[bin] / messages)));
            }
        }

        return bursts;
    }

    // Three digits of hours are over a month: a longer number is not taken for a time (a very long one would not fit into an int).
    [GeneratedRegex(@"^\[([0-9]{1,3}):([0-9]{2}):([0-9]{2})\] [^:]*:(.*)", RegexOptions.CultureInvariant)]
    private static partial Regex Message();

    // [\p{L}\p{N}_] is \w of Python; \b of .NET also counts accents and joiners as letters. The smileys are not in
    // square brackets: there .NET would match half of a pair, that is, almost any smiley.
    [GeneratedRegex(
        @"хах|азаз|(?<![\p{L}\p{N}_])(?:ору(?![\p{L}\p{N}_])|ржу|лол|кек|lol|kek|xd)|lul|\){3,}|😂|🤣",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Laughter();
}
