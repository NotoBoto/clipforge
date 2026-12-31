using ClipForge.Engine.Selection;

namespace ClipForge.Engine.Tests.Selection;

/// <summary>DON-3…DON-5. The expected values are those of stage01/check15_donations/run.py and of Python's difflib.</summary>
[TestClass]
public sealed class DonationsTests
{
    private static string[] T(string text) => Donations.Tokens(text);

    [TestMethod]
    [DataRow("ва бабав б абаб вб ба", " ббаабббб", "2,0,2 4,4,2 9,6,1 12,7,1 14,8,1")]
    [DataRow("вбббб вав ббваввававвв ", "б  бавав а в а ", "4,0,2 6,5,4 13,9,1 21,11,2")]
    [DataRow("ббаб вв", "в авва абввбввавввбаб", "0,8,1 1,18,3")]
    [DataRow(" баа абвв  баа вббб аб в", "а вб б  в", "13,0,4 18,5,2 22,7,2")]
    public void Don5_BlocksAreThoseOfDifflib(string a, string b, string expected) =>
        Assert.AreEqual(expected, string.Join(' ', Donations.Blocks(a, b).Select(m => $"{m.A},{m.B},{m.Size}")));

    [TestMethod]
    public void Don5_WhereTheTextIsReadOut()
    {
        CollectionAssert.AreEqual(new[] { "еж", "кто", "то", "250", "rub" }, T("Ёж, кто-то — 250 RUB!"));
        var said = T("ну вот и всё добрый вечер расскажи пожалуста про новую игру и планы а я пошёл дальше");
        Assert.AreEqual((4, 12), Donations.Match(said, T("Добрый вечер! Расскажи пожалуйста про новую игру и планы")));
        Assert.IsNull(Donations.Match(said, T("совсем другой текст про погоду")));
        Assert.IsNull(Donations.Match(T("да я пошёл спасибо"), T("спасибо"))); // under 8 letters
        // The streamer talked over the beginning: less than a half, but one piece is long.
        Assert.AreEqual((3, 8), Donations.Match(T("ну это ладно и очень хочу увидеть новый уровень да"),
            T("жду завтра только ради одного единственного прохождения победа и очень хочу увидеть новый уровень")));
        // A stray piece far away does not stretch the mark over the streamer's words.
        Assert.AreEqual((31, 35), Donations.Match(T("игра " + string.Concat(Enumerable.Repeat("бла ", 30)) + "добрый вечер расскажи про игру"),
            T("добрый вечер расскажи про игру")));
    }

    /// <summary>Every number of DON-5 from both sides: the letters of a piece, of all pieces, of a long one, the half of the text, the gap.</summary>
    [TestMethod]
    [DataRow("абвг у ежзи", "абвг ф ежзи", true)]
    [DataRow("абв у ежзик", "абв ф ежзик", false)]
    [DataRow("у абвгдежз у", "абвгдежз", true)]
    [DataRow("у абвгдеж у", "абвгдеж", false)]
    [DataRow("у абвгдежзик у", "абвгдежзик щщщщщщщщщщщщщщщ", true)]
    [DataRow("у абвгдежзи у", "абвгдежзи щщщщщщщщщщщщщщщ", false)]
    [DataRow("у абвгдежз у", "абвгдежз щщщщщщщщ", true)]
    [DataRow("у абвгдежз у", "абвгдежз щщщщщщщщщ", false)]
    [DataRow("абвгд у у у ежзик", "абвгд ежзик", true)]
    [DataRow("абвгд у у у у ежзик", "абвгд ежзик", false)]
    public void Don5_TheLimitsOfAMatch(string said, string shown, bool isRead) =>
        Assert.AreEqual(isRead, Donations.Match(T(said), T(shown)) is not null);

    [TestMethod]
    public void Don5_WordsGetTheMarkAndStay()
    {
        var words = "я говорю. Привет друг как дела у тебя сегодня? Нормально дела".Split(' ').Select((w, i) => new Word(i, i + 0.9, w)).ToList();
        var marked = Donations.Mark(words, [new(2, 6, "Привет, друг! Как дела у тебя сегодня?")]);
        CollectionAssert.AreEqual(words, marked.Select(w => w with { Donation = false }).ToList());
        CollectionAssert.AreEqual(new[] { 2, 3, 4, 5, 6, 7, 8 }, marked.Index().Where(w => w.Item.Donation).Select(w => w.Index).ToArray());
        // From 4 s before the window to 30 s after it, by the beginning of a word.
        Assert.AreEqual(7, Donations.Mark(words, [new(6, 10, "Привет, друг! Как дела у тебя сегодня?")]).Count(w => w.Donation));
        Assert.AreEqual(6, Donations.Mark(words, [new(6.5, 10, "Привет, друг! Как дела у тебя сегодня?")]).Count(w => w.Donation));
        var late = words.Select(w => w with { Start = w.Start + 40, End = w.End + 40 }).ToList();
        Assert.AreEqual(7, Donations.Mark(late, [new(8, 18, "Привет, друг! Как дела у тебя сегодня?")]).Count(w => w.Donation));
        Assert.AreEqual(0, Donations.Mark(late, [new(2, 11, "Привет, друг! Как дела у тебя сегодня?")]).Count(w => w.Donation));
    }

    [TestMethod]
    [DataRow("ИМЯ - 250 RUB", true)]
    [DataRow("ИМЯ - 5.00 USD", true)]
    [DataRow("ИМЯ - 1 000,50 EUR", true)]
    [DataRow("ИМЯ - 0,0123 BNB", true)]
    [DataRow("ИМЯ - 1,23 USDT", true)]
    [DataRow("ИМЯ7 - 1,234567 GRAM", true)]
    [DataRow("ИМЯ - 5 ABCDE", false)]
    [DataRow("ИМЯ 7abcd", false)] // a nickname, not a sum
    [DataRow("ИМЯ-7abcd", false)]
    [DataRow("ИМЯ 7 ABCD", false)]
    [DataRow("ИМЯ - 100₽", true)]
    [DataRow("ИМЯ - $5", true)]
    [DataRow("ИМЯ - 5 €", true)]
    [DataRow("ИМЯ 42", false)]
    [DataRow("ИМЯ - RUB", false)]
    [DataRow("", false)]
    public void Don3_Don4_ASumWithACurrency(string header, bool isDonation) => Assert.AreEqual(isDonation, Donations.HasText(header, "привет"));

    [TestMethod]
    public void Don4_AVoiceMessageAndAnEmptyTextMarkNothing()
    {
        Assert.IsFalse(Donations.HasText("ИМЯ - 250 RUB", "Голосовое сообщение"));
        Assert.IsFalse(Donations.HasText("ИМЯ - 250 RUB", " ... "));
        Assert.IsTrue(Donations.HasText("ИМЯ - 250 RUB", "голосовое сообщение не работает"));
    }

    [TestMethod]
    [DataRow("""{"header": "а", "text": "б"}""", true)]
    [DataRow("""{"header": "а", "text": "б""", false)] // cut at 400 tokens
    [DataRow("""{"header": "а"}""", false)]
    [DataRow("""{"header": 1, "text": "б"}""", false)]
    [DataRow("[]", false)]
    [DataRow("""{"header": "а", "text": "б \ud83d"}""", false)] // half of a smiley: valid JSON, but not a string
    public void Don3_Reply(string reply, bool isReadable) => Assert.AreEqual(isReadable, Donations.Reply(reply) is ("а", "б"));
}
