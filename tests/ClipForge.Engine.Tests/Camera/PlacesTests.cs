using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;

namespace ClipForge.Engine.Tests.Cameras;

/// <summary>CAM-7 without a window: the handles and the edges, on drawn frames.</summary>
[TestClass]
public class PlacesTests
{
    private const Sides Corner = Sides.Right | Sides.Bottom;

    /// <summary>A dark frame with lighter boxes.</summary>
    internal static Picture Draw(params (Rect Box, byte Light)[] boxes)
    {
        var bytes = new byte[Picture.Stride * Picture.Height];
        Array.Fill(bytes, (byte)40);
        foreach (var (box, light) in boxes)
            for (var y = box.Y; y < box.Y + box.Height; y++)
                Array.Fill(bytes, light, y * Picture.Stride + box.X * 3, box.Width * 3);
        return new(bytes);
    }

    [TestMethod]
    [DataRow(Sides.Left, 0, 300, 500, 200)]
    [DataRow(Sides.Right, 400, 300, 1520, 200)]
    [DataRow(Sides.Top, 400, 0, 100, 500)]
    [DataRow(Sides.Bottom, 400, 300, 100, 780)]
    [DataRow(Sides.Left | Sides.Top, 0, 0, 500, 500)]
    [DataRow(Sides.Right | Sides.Top, 400, 0, 1520, 500)]
    [DataRow(Sides.Left | Sides.Bottom, 0, 300, 500, 780)]
    [DataRow(Corner, 400, 300, 1520, 780)]
    public void Cam7_EveryHandleStopsAtTheEdgeAndAtTheLeastSize(Sides sides, int x, int y, int width, int height)
    {
        var place = new Rect(400, 300, 100, 200);
        int Out(Sides least, int by) => sides.HasFlag(least) ? -by : by;
        Assert.AreEqual(new Rect(x, y, width, height), Places.Pull(place, sides, Out(Sides.Left, 5000), Out(Sides.Top, 5000), Places.LeastCamera));
        foreach (var (least, w, h) in new[] { (Places.LeastCamera, 80, 80), (Places.LeastBanner, 60, 40) })
        {
            var small = Places.Pull(place, sides, -Out(Sides.Left, 5000), -Out(Sides.Top, 5000), least);
            var (isAcross, isDown) = ((sides & (Sides.Left | Sides.Right)) != 0, (sides & (Sides.Top | Sides.Bottom)) != 0);
            Assert.AreEqual((isAcross ? w : 100, isDown ? h : 200), (small.Width, small.Height));
            Assert.AreEqual(sides.HasFlag(Sides.Left) ? 500 - w : 400, small.X); // the opposite side has not moved
            Assert.AreEqual(sides.HasFlag(Sides.Top) ? 500 - h : 300, small.Y);
        }
    }

    [TestMethod]
    public void Cam7_TheWholeFrameStaysInThePicture()
    {
        var place = new Rect(400, 300, 100, 200);
        Assert.AreEqual(new Rect(0, 0, 100, 200), Places.Pull(place, Sides.All, -5000, -5000, Places.LeastCamera));
        Assert.AreEqual(new Rect(1820, 880, 100, 200), Places.Pull(place, Sides.All, 5000, 5000, Places.LeastCamera));
        Assert.AreEqual(new Rect(1840, 1000, 80, 80), Places.Between(1920, 1080, 1919, 1079, Places.LeastCamera));
        Assert.AreEqual(new Rect(100, 200, 300, 250), Places.Between(400, 450, 100, 200, Places.LeastCamera));
        Assert.AreEqual(new Rect(0, 0, 30, 20), Places.Pull(new(5, 5, 30, 20), Sides.All, -9, -9, Places.LeastCamera)); // from `channel set`: smaller than the least one
        Assert.AreEqual(new Rect(5, 5, 30, 20), Places.Pull(new(5, 5, 30, 20), Corner, -9, -9, Places.LeastCamera));
    }

    [TestMethod]
    [DataRow(400, 400, Sides.Left)]
    [DataRow(369, 400, Sides.Left)]
    [DataRow(363, 400, Sides.None)]
    [DataRow(700, 400, Sides.Right)]
    [DataRow(550, 300, Sides.Top)]
    [DataRow(550, 530, Sides.Bottom)]
    [DataRow(400, 300, Sides.Left | Sides.Top)]
    [DataRow(420, 295, Sides.Left | Sides.Top)]
    [DataRow(700, 300, Sides.Right | Sides.Top)]
    [DataRow(400, 500, Sides.Left | Sides.Bottom)]
    [DataRow(710, 510, Corner)]
    [DataRow(550, 400, Sides.All)]
    public void Cam7_WhatIsUnderTheMouse(int x, int y, Sides sides) => Assert.AreEqual(sides, Places.At(new(400, 300, 300, 200), x, y, 36));

    [TestMethod]
    public void Cam7_OfTheSmallestFrameEveryPartCanBeTaken() => Assert.AreEqual(9, Enumerable.Range(0, 81)
        .SelectMany(x => Enumerable.Range(0, 81).Select(y => Places.At(new(0, 0, 80, 80), x, y, 60))).Distinct().Count());

    [TestMethod]
    [DataRow(12, 0, 0, 0)]
    [DataRow(0, 12, 0, 0)]
    [DataRow(0, 0, 12, 12)]
    [DataRow(-12, -12, -12, -12)]
    [DataRow(5, -7, 9, -11)]
    [DataRow(-40, 40, 40, -40)]
    [DataRow(28, -35, 22, 31)]
    public void Cam7_ADrawnFrameGoesToTheLinesWithin40Points(int left, int top, int right, int bottom)
    {
        var window = new Rect(600, 400, 500, 300);
        var mine = new Rect(600 + left, 400 + top, 500 - left + right, 300 - top + bottom);
        Assert.AreEqual((window, Sides.None), Places.Snap(Draw((window, 90)), mine, Sides.All));
    }

    [TestMethod]
    [DataRow(Sides.Left)]
    [DataRow(Sides.Top)]
    [DataRow(Sides.Right)]
    [DataRow(Sides.Bottom)]
    public void Cam7_FurtherItIsNotAndTheSideIsNamed(Sides side)
    {
        var (window, picture) = (new Rect(600, 400, 500, 300), Draw((new(600, 400, 500, 300), 90)));
        foreach (var by in new[] { -1, 1 })
        {
            Rect Mine(int points) => Places.Pull(window, side, by * points, by * points, Places.LeastCamera);
            Assert.AreEqual((Mine(41), side), Places.Snap(picture, Mine(41), Sides.All));
            // One side is pulled: 12 points.
            Assert.AreEqual((window, Sides.None), Places.Snap(picture, Mine(12), side));
            Assert.AreEqual((Mine(13), side), Places.Snap(picture, Mine(13), side));
        }
    }

    [TestMethod]
    public void Cam7_TheLinesThatMakeAFrameTogetherAreTaken()
    {
        // Every side is drawn nearer to another line: a picture in the window, a page on the left and a bar below, all clearer to the eye than the edge.
        var window = new Rect(600, 400, 500, 300);
        var picture = Draw((new(0, 200, 575, 800), 200), (new(300, 725, 1200, 200), 200), (window, 90), (new(630, 430, 300, 200), 200));
        Assert.AreEqual((window, Sides.None), Places.Snap(picture, new(580, 425, 500, 292), Sides.All));
    }

    [TestMethod]
    public void Cam7_TheClearestOfTwoLinesIsTaken()
    {
        // At 604 a line on 40 % of the side, at 610 on all of it; the frame is at 603.
        var picture = Draw((new(604, 400, 6, 120), 90), (new(610, 400, 490, 300), 160));
        Assert.AreEqual((new Rect(610, 400, 490, 300), Sides.None), Places.Snap(picture, new(603, 400, 497, 300), Sides.Left));
    }

    /// <summary>40 points cost 0.1 of the side, so 12 of them cost 0.03.</summary>
    [TestMethod]
    [DataRow(294, 600)] // 98 % of the side here, all of it 12 points away
    [DataRow(288, 612)] // 96 %
    public void Cam7_AFarLineMustBeClearerThanANearOne(int height, int left)
    {
        var picture = Draw((new(600, 400, 12, height), 90), (new(612, 400, 488, 300), 160));
        Assert.AreEqual((new Rect(left, 400, 1100 - left, 300), Sides.None), Places.Snap(picture, new(600, 400, 500, 300), Sides.Left));
    }

    [TestMethod]
    [DataRow(60, 1320, 400)] // of a page behind the window, clearer than its edge
    [DataRow(600, 500, 390)] // it ends at the corners: a double line of the window, the clearest is taken
    public void Cam7_ALineThatGoesOnBeyondTheCornersIsNotOfTheWindow(int left, int width, int top)
    {
        var window = new Rect(600, 400, 500, 300);
        var picture = Draw((new(left, 390, width, 310), 160), (window, 90), (new(700, 400, 100, 5), 160)); // the edge shows on 80 % of the side
        Assert.AreEqual((window with { Y = top, Height = 700 - top }, Sides.None), Places.Snap(picture, new(603, 394, 494, 303), Sides.All));
        // The only line is taken wherever it goes.
        Assert.AreEqual((window with { Y = 390, Height = 310 }, Sides.None), Places.Snap(Draw((new(60, 390, 1320, 310), 90)), new(600, 394, 500, 306), Sides.Top | Sides.Bottom));
    }

    [TestMethod]
    [DataRow(51, 120, true)] // a step of 11
    [DataRow(50, 120, false)] // of 10
    [DataRow(90, 62, false)] // 32 rows of the inner 240: 13 %
    [DataRow(90, 102, true)] // 72 rows: 30 %
    [DataRow(90, 101, false)]
    public void Cam7_ALineIsAStepOver10OnThirdOfTheSide(int light, int height, bool isLine)
    {
        var picture = Draw((new(600, 400, 500, height), (byte)light));
        var (place, missing) = Places.Snap(picture, new(605, 400, 495, 300), Sides.Left);
        Assert.AreEqual(isLine ? (600, Sides.None) : (605, Sides.Left), (place.X, missing));
    }

    [TestMethod]
    public void Cam7_WithoutALineTheEdgeOfThePictureIsTaken()
    {
        var empty = Draw();
        Assert.AreEqual((new Rect(0, 0, 400, 300), Corner), Places.Snap(empty, new(40, 40, 360, 260), Sides.All));
        Assert.AreEqual((new Rect(1500, 700, 420, 380), Sides.Left | Sides.Top), Places.Snap(empty, new(1500, 700, 380, 340), Sides.All));
        Assert.AreEqual((new Rect(41, 41, 359, 259), Sides.All), Places.Snap(empty, new(41, 41, 359, 259), Sides.All));
        Assert.AreEqual((new Rect(0, 13, 400, 287), Sides.Top), Places.Snap(empty, new(12, 13, 388, 287), Sides.Left | Sides.Top));
        Assert.AreEqual((new Rect(8, 0, 392, 300), Sides.None), Places.Snap(Draw((new(8, 0, 392, 300), 90)), new(3, 5, 395, 290), Sides.All)); // a line before the edge
    }

    [TestMethod]
    public void Cam7_OnlyTheMovedSidesGo()
    {
        var picture = Draw((new(600, 400, 500, 300), 90));
        Assert.AreEqual((new Rect(600, 405, 495, 290), Sides.None), Places.Snap(picture, new(605, 405, 490, 290), Sides.Left));
        Assert.AreEqual((new Rect(605, 405, 495, 295), Sides.None), Places.Snap(picture, new(605, 405, 490, 290), Corner));
        // Both sides go inwards, the frame stays not smaller than 80.
        var (place, missing) = Places.Snap(Draw((new(610, 400, 60, 300), 90)), new(600, 400, 80, 300), Sides.Left | Sides.Right);
        Assert.AreEqual((new Rect(600, 400, 80, 300), Sides.Left | Sides.Right), (place, missing));
    }
}
