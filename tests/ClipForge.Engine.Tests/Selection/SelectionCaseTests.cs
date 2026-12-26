using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ClipForge.Engine.Selection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Selection;

/// <summary>
/// SEL-12, step 1: the questions and the clips are those of the Python source. Cases are made by
/// tools/stage02/select_compare.py: the invented one is in Fixtures, the real ones stay outside the repository.
/// </summary>
[TestClass]
public class SelectionCaseTests
{
    [TestMethod]
    public void SEL_12_QuestionsAndClipsAreThoseOfPython()
    {
        // Russian settings of Windows: a comma in a number would change every question (SEL-13).
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
        try
        {
            var real = Environment.GetEnvironmentVariable("CLIPFORGE_SELECT_CASES");
            string[] files = real == null ? [Example()] : Directory.GetFiles(real, "*.json");
            var results = files.Order()
                .Select(file => Compare(JsonDocument.Parse(File.ReadAllText(file)).RootElement)).ToList();
            if (real != null)
            {
                File.WriteAllLines(
                    Path.Combine(real, "result.txt"),
                    results.Select(r => $"{r.Name}: {r.Counts}; differences: {r.Differences.Count} {string.Join(", ", r.Differences.Take(10))}"));
            }

            Assert.IsNotEmpty(results);
            Assert.AreEqual("", string.Join(", ", results.SelectMany(r => r.Differences)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    private static string Example([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "Fixtures", "select_example.json");

    /// <summary>Differences are named by their place, without the text: it is speech.</summary>
    private static (string Name, string Counts, List<string> Differences) Compare(JsonElement c)
    {
        var differences = new List<string>();
        void Same<T>(string where, T python, T own)
        {
            if (!EqualityComparer<T>.Default.Equals(python, own))
            {
                differences.Add(where);
            }
        }

        List<JsonElement> Rows(string kind) => [.. c.GetProperty("requests").EnumerateArray().Where(r => Str(r, "k") == kind)];
        void SameQuestion(string where, JsonElement row, Question own) => Same(
            where,
            new Question(
                c.GetProperty("systems")[row.GetProperty("system").GetInt32()].GetString()!,
                Str(row, "user"),
                Str(row, "schema"),
                row.GetProperty("max_tokens").GetInt32()),
            own);

        // Ask in the order of the source and take its saved replies.
        List<(Window Window, string Reply)> Pass(string kind, List<Window> windows, Func<Window, Question> question)
        {
            var rows = Rows(kind);
            Same($"{kind} count", rows.Count, windows.Count);
            var asked = windows.Zip(rows).ToList();
            asked.ForEach(x => SameQuestion($"{kind} {x.First.Index}", x.Second, question(x.First)));
            return [.. asked.Select(x => (x.First, Str(x.Second, "reply")))];
        }

        var words = c.GetProperty("words").EnumerateArray()
            .Select(w => new Word(w[0].GetDouble(), w[1].GetDouble(), w[2].GetString()!, w[3].GetBoolean()));
        var selector = new MomentSelector(
            words, ChatBurst.Find(Str(c, "chat")), Str(c, "card"), c.GetProperty("min_len").GetDouble());

        var first = Pass("p1", selector.Windows(), selector.First);
        var shortlist = MomentSelector.Shortlist(first.Select(x => (x.Window, Replies.First(x.Reply)?.Score ?? 0)));
        var found = selector.Clips(Pass("p2", shortlist, selector.Second));
        Same("unparsed", c.GetProperty("unparsed").GetInt32(), found.Unparsed);
        Same("dropped", c.GetProperty("dropped").GetInt32(), found.TooShort);

        var pairs = Rows("p3");
        var next = 0;
        var clips = MomentSelector.Join(found.Clips, (a, b) =>
        {
            if (next == pairs.Count)
            {
                differences.Add("p3: an extra pair");
                return false;
            }

            var row = pairs[next++];
            Same($"p3 {next} pair", string.Join(' ', Numbers(row.GetProperty("i"))), string.Join(' ', [a.Start, a.End, b.Start, b.End]));
            SameQuestion($"p3 {next}", row, selector.SameTopic(a, b));
            return Replies.SameTopic(Str(row, "reply")) == true;
        });
        Same("p3 count", pairs.Count, next);

        var python = c.GetProperty("clips").EnumerateArray().ToList();
        Same("clips count", python.Count, clips.Count);
        foreach (var (n, (p, own)) in python.Zip(clips).Index())
        {
            Same($"clip {n} start", p.GetProperty("s").GetDouble(), own.Start);
            Same($"clip {n} end", p.GetProperty("e").GetDouble(), own.End);
            Same($"clip {n} score", p.GetProperty("score").GetInt32(), own.Score);
            Same($"clip {n} reason", Str(p, "reason"), own.Reason);
            Same($"clip {n} window", p.GetProperty("window").GetInt32(), own.Window);
            Same(
                $"clip {n} parts",
                string.Join(' ', p.GetProperty("parts").EnumerateArray().SelectMany(Numbers)),
                string.Join(' ', own.Parts.SelectMany(x => new[] { x.Start, x.End })));
        }

        var captions = c.GetProperty("captions").EnumerateArray().ToList();
        foreach (var (n, row) in captions.Index())
        {
            var clip = new Clip(row.GetProperty("s").GetDouble(), row.GetProperty("e").GetDouble(), 0, "", 0);
            var own = selector.Caption(clip, Str(c, "caption_card"));
            Same($"caption {n}", (Str(c, "caption_system"), Str(row, "user")), (own.System, own.User));
        }

        return (
            Str(c, "name"),
            $"pass 1 {Rows("p1").Count}, pass 2 {Rows("p2").Count}, pairs {pairs.Count}, captions {captions.Count}, clips {python.Count}",
            differences);
    }

    private static string Str(JsonElement o, string name) => o.GetProperty(name).GetString()!;

    private static IEnumerable<double> Numbers(JsonElement list) => list.EnumerateArray().Select(x => x.GetDouble());
}
