using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests;

[TestClass]
public class ProductTests
{
    [TestMethod]
    public void NameIsClipForge() => Assert.AreEqual("ClipForge", Product.Name);
}
