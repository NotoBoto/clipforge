using ClipForge.Engine.Selection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Selection;

/// <summary>The words are invented: the real list is never in the repository.</summary>
[TestClass]
public class SwearWordsTests
{
    private const string List = "# category, tab, word\r\nmat\tкряк\\w*\r\n\r\nrude\tбулькн?\r\nslur\tелкин\r\npii\tёжик\r\n";

    [TestMethod]
    [DataRow("Кот и КРЯКВА", true)]
    [DataRow("бульк!", true)]
    [DataRow("Ёлкин дом", true)]
    [DataRow("ёжик в тумане", false)]
    [DataRow("закряк", false)]
    [DataRow("бульки", false)]
    [DataRow("", false)]
    public void CAP_2_CaptionWithASwearWordIsErased(string caption, bool erased)
    {
        var got = SwearWords.Parse(List).Check(caption);

        Assert.AreEqual(erased ? new CheckedCaption("", caption) : new CheckedCaption(caption, null), got);
        if (erased)
        {
            Assert.DoesNotContain(caption, got.ToString());
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("pii\tежик")]
    [DataRow("mat кряк")]
    [DataRow("mat\tкряк(")]
    [DataRow("mat\tкря{,3}к")]
    [DataRow("mat\tкря{,}к")]
    public void CAP_2_ListWithoutWordsOrBrokenIsAnError(string list)
    {
        var error = Assert.ThrowsExactly<InvalidDataException>(() => SwearWords.Parse(list));
        Assert.DoesNotContain("кряк", error.ToString());
    }
}
