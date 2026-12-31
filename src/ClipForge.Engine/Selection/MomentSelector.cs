namespace ClipForge.Engine.Selection;

/// <summary>A piece of the recording scored in pass 1, seconds.</summary>
public sealed record Window(int Index, int Start)
{
    public const int Length = 90;

    public int End => Start + Length;
}

/// <param name="Window">The window the clip was found in.</param>
public sealed record Clip(double Start, double End, int Score, string Reason, int Window)
{
    /// <summary>The clips a joined one was made of, in the order of time; empty for an ordinary clip.</summary>
    public IReadOnlyList<Clip> Parts { get; init; } = [];

    /// <summary>The model wanted it longer than the longest clip (SEL-6).</summary>
    public bool IsCut { get; init; }
}

/// <param name="Clips">Without overlaps, the best first.</param>
/// <param name="Unparsed">Replies that are not the expected JSON; with no clips the result proves nothing (SEL-14).</param>
/// <param name="Short">Dropped because of their length (SEL-6).</param>
/// <param name="Overlapped">Dropped because a better one covers a part of them (SEL-7).</param>
public sealed record Found(List<Clip> Clips, int Unparsed, List<Clip> Short, List<Clip> Overlapped)
{
    public int TooShort => Short.Count;
}

/// <summary>
/// Moments of one recording in two passes: the questions to the model and the clips from its replies. Nothing here
/// calls the model. The numbers and the texts are those of stage 1 (stage01/check07_moments/run.py, run "B2d").
/// </summary>
/// <param name="words">The transcript with the words of donations marked.</param>
/// <param name="chat">Bursts of the chat; null when there is no chat or it is empty.</param>
/// <param name="card">The channel card for the selection, only the part for the model; empty when there is none.</param>
/// <param name="minLength">The shortest clip of the channel, seconds.</param>
/// <param name="maxLength">The longest clip, seconds (SET-5).</param>
public sealed class MomentSelector(IEnumerable<Word> words, IReadOnlyList<ChatBurst>? chat, string card, double minLength, int maxLength)
{
    /// <summary>SEL-15: with a lower mean confidence of its words a piece does not become a clip.</summary>
    public const decimal MinConfidence = 0.85m;

    private const int WindowStep = 60;
    private const int ShortlistSize = 24;
    private const int ContextBefore = 60;
    private const int ContextAfter = 120;
    private const double JoinGap = 15;
    private const double Rounded = 0.01;  // the borders of clips are rounded to this

    private readonly List<Word> _words = [.. words];
    private readonly List<Line> _lines = Transcript.Lines(words);

    private string DonationNote => _lines.Any(l => l.Donation) ? "\n" + Prompts.DonationNote : "";

    private string Notes => DonationNote + (chat != null ? "\n" + Prompts.ChatNote : "");

    /// <summary>Windows of 90 s every 60 s; one in which no line begins is skipped.</summary>
    public List<Window> Windows()
    {
        var windows = new List<Window>();
        for (var start = 0; _lines.Count > 0 && start <= _lines[^1].Start; start += WindowStep)
        {
            var window = new Window(windows.Count, start);
            if (_lines.Any(l => window.Start <= l.Start && l.Start < window.End))
            {
                windows.Add(window);
            }
        }

        return windows;
    }

    public Question First(Window window) =>
        new(Prompts.First + Notes, Shown(window.Start, window.End, withEnd: false), Prompts.FirstSchema, 200);

    /// <summary>The best windows for pass 2; a neighbour of a chosen one is skipped: pass 2 sees it anyway.</summary>
    /// <param name="scored">The score is null when the reply was not parsed: the window counts as 0.</param>
    public static List<Window> Shortlist(IEnumerable<(Window Window, int? Score)> scored)
    {
        var chosen = new List<Window>();
        foreach (var (window, _) in scored.OrderByDescending(x => x.Score ?? 0)
            .ThenBy(x => PythonNumbers.Crc32($"{x.Window.Index}")))
        {
            if (chosen.Count < ShortlistSize && chosen.All(c => Math.Abs(c.Index - window.Index) > 1))
            {
                chosen.Add(window);
            }
        }

        return chosen;
    }

    public Question Second(Window window) => new(
        Prompts.Second(PythonNumbers.General(minLength), maxLength) + Notes,
        WithCard(Shown(window.Start - ContextBefore, window.End + ContextAfter, withEnd: true)),
        Prompts.SecondSchema,
        900);

    /// <summary>Clips from the replies of pass 2.</summary>
    public Found Clips(IEnumerable<(Window Window, string Reply)> replies)
    {
        List<Clip> clips = [], tooShort = [], overlapped = [];
        var unparsed = 0;
        foreach (var (window, reply) in replies)
        {
            if (Replies.Second(reply) is not { } proposals)
            {
                unparsed++;
                continue;
            }

            foreach (var proposal in proposals)
            {
                var (clip, fits) = Fit(proposal, window);
                (fits ? clips : tooShort).Add(clip);
            }
        }

        var kept = new List<Clip>();
        foreach (var clip in Ranked(clips))
        {
            (kept.All(k => clip.End <= k.Start || clip.Start >= k.End) ? kept : overlapped).Add(clip);
        }

        return new Found(kept, unparsed, tooShort, overlapped);
    }

    /// <summary>
    /// Neighbours at most 15 s apart and not longer than the longest clip together become one clip if <paramref name="sameTopic"/> says so;
    /// the first argument is what is joined so far. The score and the reason are of the best part. The best first.
    /// </summary>
    public List<Clip> Join(IEnumerable<Clip> clips, Func<Clip, Clip, bool> sameTopic)
    {
        var joined = new List<Clip>();
        foreach (var next in clips.OrderBy(c => c.Start))
        {
            if (joined.Count > 0 && joined[^1] is var last
                && next.Start - last.End <= JoinGap && next.End - last.Start <= maxLength
                && sameTopic(last, next))
            {
                joined[^1] = Ranked([last, next]).First() with
                {
                    Start = last.Start,
                    End = next.End,
                    Parts = [.. PartsOf(last), next],
                };
            }
            else
            {
                joined.Add(next);
            }
        }

        return [.. Ranked(joined)];
    }

    public Question SameTopic(Clip first, Clip second)
    {
        string Part(string name, double from, double to)
        {
            var text = Shown(from - Rounded, to - Rounded, withEnd: true, withChat: false);
            return $"=== {name} ===\n{(text.Length > 0 ? text : "(речи нет)")}";
        }

        var user = string.Join(
            '\n',
            Part("ПЕРВЫЙ КЛИП", first.Start, first.End),
            Part("МЕЖДУ КЛИПАМИ", first.End, second.Start),
            Part("ВТОРОЙ КЛИП", second.Start, second.End));
        return new(Prompts.Topic + DonationNote, WithCard(user), Prompts.TopicSchema, 200);
    }

    /// <summary>
    /// The question about the caption. The note about donations is always there, unlike in the other questions: with
    /// this text the captions were measured (CAP-1, "own").
    /// </summary>
    /// <param name="captionCard">The channel card for captions: not the one for the selection.</param>
    public Question Caption(Clip clip, string captionCard)
    {
        var text = string.Join('\n', Between(clip.Start - Rounded, clip.End - Rounded).Select(l => l.Said));
        return new(
            $"{Prompts.Caption}\n{Prompts.DonationNote}",
            (captionCard.Length > 0 ? $"Карточка канала:\n{captionCard}\n\n" : "")
                + $"Расшифровка клипа:\n{text}\n\n{Prompts.CaptionReminder}",
            Prompts.CaptionSchema,
            80);
    }

    /// <summary>
    /// Borders by the lines the model has seen: the start to the nearest start of a line, the end to the nearest end.
    /// A clip that is too long is cut at a line, one that is too short does not fit.
    /// </summary>
    private (Clip Clip, bool Fits) Fit(Proposal proposal, Window window)
    {
        double from = window.Start - ContextBefore, to = window.End + ContextAfter;
        // The last line shown may end after the context.
        to = Between(from, to).Select(l => l.End).DefaultIfEmpty(to).Max();
        var inside = _lines.Where(l => from <= l.Start && l.End <= to).ToList();
        var start = inside.MinBy(l => Math.Abs(l.Start - proposal.Start))?.Start ?? window.Start;
        var ends = inside.Select(l => l.End).Where(e => e > start).ToList();
        var end = ends.OrderBy(e => Math.Abs(e - proposal.End)).FirstOrDefault(start);
        var isCut = end - start > maxLength;
        if (isCut)
        {
            // A line is 15 s at most, but a single word may be longer than a clip.
            end = ends.Where(e => e - start <= maxLength).DefaultIfEmpty(start).Max();
        }

        // Nothing at all is left of some dropped ones; the list of candidates still wants a length.
        var (first, last) = (PythonNumbers.Round(start, 2), PythonNumbers.Round(end, 2));
        return (new Clip(first, Math.Max(last, first + Rounded), proposal.Score, proposal.Reason, window.Index) { IsCut = isCut }, end - start >= minLength);
    }

    /// <summary>
    /// The best first; a joined clip stands where its best part stood. Equal scores are many, and the order of time
    /// would fill the list from the start of the recording: a checksum mixes them.
    /// </summary>
    private static IEnumerable<Clip> Ranked(IEnumerable<Clip> clips) =>
        clips.OrderBy(c => PartsOf(c).Min(p => (-p.Score, PythonNumbers.Crc32(PythonNumbers.Text(p.Start)))));

    private static IReadOnlyList<Clip> PartsOf(Clip clip) => clip.Parts.Count > 0 ? clip.Parts : [clip];

    /// <summary>SEL-15: the mean over the words inside a clip, donations too; null: no word has a confidence.</summary>
    public decimal? Confidence(Clip clip) => _words.Where(w => clip.Start <= w.Start && w.End <= clip.End).Average(w => w.Confidence);

    /// <summary>The lines of donations inside a clip.</summary>
    public IEnumerable<Line> Donations(Clip clip) => Between(clip.Start - Rounded, clip.End - Rounded).Where(l => l.Donation);

    private IEnumerable<Line> Between(double from, double to) => _lines.Where(l => from <= l.Start && l.Start < to);

    private string Shown(double from, double to, bool withEnd, bool withChat = true)
    {
        var lines = Between(from, to).Select(l => (l.Start, Text: withEnd
            ? $"[{PythonNumbers.Fixed(l.Start, 0)}–{PythonNumbers.Fixed(l.End, 0)}] {l.Said}"
            : $"[{PythonNumbers.Fixed(l.Start, 0)}] {l.Said}"));
        var marks = (withChat ? chat ?? [] : []).Where(b => from <= b.Start && b.Start < to)
            .Select(b => (Start: (double)b.Start, Text: b.Mark));
        return string.Join('\n', lines.Concat(marks).OrderBy(x => x.Start).Select(x => x.Text));
    }

    private string WithCard(string text) =>
        card.Length > 0 ? $"Карточка канала:\n{card}\n\nРасшифровка:\n{text}" : text;
}
