using System.Text.RegularExpressions;

namespace ClipForge.Engine.Selection;

/// <summary>A caption that may be shown, and what the model wrote if it was erased for swearing.</summary>
/// <param name="Erased">Only for the decision journal: never for the output or the technical log (CAP-2).</param>
public sealed record CheckedCaption(string Text, string? Erased)
{
    // A record prints all its values: an erased text must not get into a log this way.
    public override string ToString() => $"{nameof(CheckedCaption)} {{ Erased = {Erased != null} }}";
}

/// <summary>The list of swear words: "category, tab, regular expression" in every line. It is kept outside the repository.</summary>
public sealed partial class SwearWords
{
    private static readonly string[] Categories = ["mat", "rude", "slur"];  // "pii" is for the safety check of stage 4

    private readonly List<Regex> _rules = [];

    private SwearWords()
    {
    }

    /// <exception cref="InvalidDataException">
    /// A broken line, or not a single word of the three categories: the check must never pass by being absent.
    /// The message is for `status`.
    /// </exception>
    public static SwearWords Parse(string text)
    {
        var words = new SwearWords();
        foreach (var (number, line) in text.ReplaceLineEndings("\n").Split('\n').Index())
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split('\t', 2);
            try
            {
                // "{,3}" is "up to 3" in Python and plain text in .NET: the word would silently stop being found.
                if (parts.Length < 2 || OpenRepeat().IsMatch(parts[1]))
                {
                    throw new ArgumentException("no tab, or a repeat without the lower limit");
                }

                if (Categories.Contains(parts[0]))
                {
                    words._rules.Add(new Regex($@"\A(?:{parts[1]})\z", RegexOptions.CultureInvariant));
                }
            }
            catch (ArgumentException)
            {
                // Without the cause: its message quotes the word.
                throw new InvalidDataException($"в словаре брани ошибка, строка {number + 1}");
            }
        }

        return words._rules.Count > 0 ? words : throw new InvalidDataException("в словаре брани нет слов");
    }

    /// <summary>A caption with a swear word becomes empty; it is not asked again.</summary>
    public CheckedCaption Check(string caption)
    {
        var swears = Token().Matches(caption.ToLowerInvariant().Replace('ё', 'е'))
            .Any(token => _rules.Any(rule => rule.IsMatch(token.Value)));
        return swears ? new("", caption) : new(caption, null);
    }

    [GeneratedRegex(@"\{,[0-9]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex OpenRepeat();

    [GeneratedRegex("[a-zа-я0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
