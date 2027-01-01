using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Tests.Cameras;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>CAM-1…CAM-8 without a window, on drawn frames.</summary>
[TestClass]
public class CameraPageTests
{
    private const double Length = 1600; // the scenes are at 100, 300, 500…
    internal static readonly Rect Window = new(600, 400, 500, 300);
    internal static readonly Picture Drawn = PlacesTests.Draw((Window, 90));

    private readonly ManualTime clock = new();
    private CameraPage page = null!;

    [TestInitialize]
    public void Begin() => page = Make(CameraDraft.New("1", Length));

    private CameraPage Make(CameraDraft draft, params double[] missing) =>
        new(draft, Length, draft.Scenes.Where(s => !missing.Contains(s.At)).Select(s => KeyValuePair.Create(s.At, Drawn)), clock);

    private string? Press(CameraButton button)
    {
        clock.Add(TimeSpan.FromSeconds(0.9));
        return page.Press(button);
    }

    private void Pull(int x1, int y1, int x2, int y2)
    {
        Assert.IsNull(page.Down(x1, y1, 36));
        page.Move((x1 + x2) / 2.0, (y1 + y2) / 2.0);
        page.Move(x2, y2);
        page.Up();
    }

    /// <summary>CHN-4: the recording is another one, the former window is here.</summary>
    private void Again(Rect former) => page = Make(CameraDraft.New("1", Length) with { Windows = [new(1, former, IsFormer: true)], LastWindow = 1 });

    /// <summary>The program has seen the former window on this frame.</summary>
    private void Seen(double at) => page.Told(new(at, page.Draft.Camera, [1]), "screen_cam0");

    private string Buttons => string.Join(", ", page.Buttons.Select(b => b.IsMain ? $"[{b.Text}]" : b.Text));

    [TestMethod]
    public void Cam3_EightFramesInTheMiddlesOfEqualParts()
    {
        CollectionAssert.AreEqual(new double[] { 100, 300, 500, 700, 900, 1100, 1300, 1500 }, page.Scenes.Select(s => s.At).ToArray());
        page = Make(CameraDraft.New("1", Length), missing: 300); // ffmpeg could not
        Assert.HasCount(7, page.Scenes);
        for (var i = 0; i < 7; i++)
        {
            Assert.IsFalse(page.IsComplete);
            Assert.AreNotEqual(300, page.Now.At);
            Press(CameraButton.NoWindow);
        }

        Assert.IsTrue(page.IsComplete);
        Assert.AreEqual(CameraStage.Sum, page.Stage);
        page.Open(100);
        Assert.AreEqual("Отвечено: 7 из 7", page.Answered);
        Assert.HasCount(8, page.Draft.Scenes); // it is not lost, only not asked about
    }

    [TestMethod]
    public void Cam4_AFrameWithoutARectangle()
    {
        Assert.AreEqual("Сцена 1 из 8. Есть ли здесь окошко с камерой?", page.Title);
        Assert.AreEqual("Здесь окошка нет, Лицо и так на весь кадр, Добавить рамку", Buttons);
        Assert.DoesNotContain("лиц", (page.Title + page.Below).ToLowerInvariant()); // CAM-1: the program does not hint
        Assert.IsEmpty(page.ClipOf(page.Now));
        Assert.AreEqual("ответьте", page.Thumbs[0].Word);
        Assert.IsFalse(page.CanRemove || page.CanReturnMine || page.CanReturnFormer);
    }

    [TestMethod]
    public void Cam4_ThreeAnswersAndTheirListsOfBanners()
    {
        Pull(610, 405, 1095, 705);
        Assert.AreEqual("Сцена 1 из 8. Рамка стоит по краю окошка, лицо целиком?", page.Title);
        Assert.AreEqual("[Верно], Поправить, Здесь окошка нет, Лицо и так на весь кадр", Buttons);
        Assert.AreEqual("проверьте", page.Thumbs[0].Word);
        Assert.IsNull(page.Draft.Banners(page.Now));
        Press(CameraButton.Right);
        Assert.AreEqual(300, page.Now.At);
        Press(CameraButton.NoWindow);
        Press(CameraButton.Face);
        CollectionAssert.AreEqual(new[] { "screen_cam0", "screen", "face", null }, page.Draft.Scenes.Take(4).Select(page.Draft.Banners).ToArray());
        CollectionAssert.AreEqual(new[] { "верно", "окошка нет", "лицо на весь кадр", "ответьте" }, page.Thumbs.Take(4).Select(t => t.Word).ToArray());
        Assert.AreEqual("Отвечено: 3 из 8", page.Answered);

        page.Open(500); // the answer is changed, and the list with it
        Assert.AreEqual("Сцена 3 из 8. Здесь ничего делать не нужно", page.Title);
        Assert.AreEqual("Лицо стримера и так на весь кадр. Программа сама вырежет его и будет следить за ним. При быстром движении лицо может ненадолго выйти за край.", page.Below);
        Assert.AreEqual("Здесь окошка нет, Лицо и так на весь кадр, Добавить рамку", Buttons);
        Press(CameraButton.NoWindow);
        Assert.AreEqual("screen", page.Draft.Banners(page.Draft.Scenes[2]));
        page.Open(100);
        Press(CameraButton.Face);
        Assert.AreEqual("face", page.Draft.Banners(page.Draft.Scenes[0]));
        Assert.AreEqual(new CameraScene(100, Answer: CameraAnswer.Face), page.Draft.Scenes[0]); // the rectangle and the number are gone
    }

    [TestMethod]
    public void Cam4_ARectangleChangedAfterRightIsNotAnswered()
    {
        Pull(610, 405, 1095, 705);
        Press(CameraButton.Right);
        page.Open(100);
        Assert.AreEqual((CameraAnswer.Right, 1), (page.Now.Answer, page.Now.Window));
        page.Arrow(1, 0, false);
        Assert.AreEqual((null, 1), (page.Now.Answer, page.Now.Window)); // the same window, only moved
        Press(CameraButton.Right);
        Assert.AreEqual(1, page.Draft.Scenes[0].Window);
        page.Open(100);
        page.Remove();
        Assert.AreEqual(new CameraScene(100), page.Now);
        Pull(100, 100, 400, 300);
        Press(CameraButton.Right);
        Assert.AreEqual(2, page.Draft.Scenes[0].Window); // CAM-10: numbers are not used again
    }

    [TestMethod]
    public void Cam4_AddFrameStandsWhereTheLastConfirmedOneIs()
    {
        Press(CameraButton.AddFrame);
        Assert.AreEqual(new Rect(720, 405, 480, 270), page.Now.Place);
        Assert.IsNull(page.Now.Answer);
        page.Remove();
        Pull(610, 405, 1095, 705);
        Press(CameraButton.Right);
        Press(CameraButton.AddFrame);
        Assert.AreEqual((Window, null), (page.Now.Place, page.Now.Answer));
        Assert.AreEqual("Эту рамку поставили вы.", page.Below);
    }

    /// <summary>CHN-4: the rectangle of the former recording.</summary>
    [TestMethod]
    public void Cam4_TheFormerRectangle()
    {
        var former = new Rect(100, 100, 300, 200);
        Again(former);
        Seen(100);
        Assert.AreEqual("Сцена 1 из 8. Рамка стоит по краю окошка, лицо целиком?", page.Title);
        Assert.AreEqual("Окошко стояло здесь на прежней записи. Проверьте рамку.", page.Below);
        Assert.AreEqual("[Верно], Поправить, Здесь окошка нет, Лицо и так на весь кадр", Buttons);
        Assert.IsNull(page.Now.Answer);
        Assert.IsFalse(page.CanReturnFormer);
        page.Arrow(1, 0, false);
        Assert.IsTrue(page.CanReturnFormer);
        page.ReturnFormer();
        Assert.AreEqual(former, page.Now.Place);
        Press(CameraButton.Face);
        Assert.AreEqual(new CameraScene(100, Former: former, Answer: CameraAnswer.Face), page.Draft.Scenes[0]);
        Assert.AreEqual("face", page.Draft.Banners(page.Draft.Scenes[0]));

        Seen(100); // late: the answer is given
        Assert.AreEqual(CameraAnswer.Face, page.Draft.Scenes[0].Answer);
        Assert.IsNull(page.Draft.Scenes[0].Place);
        page.Down(610, 405, 36); // late: the hand is drawing
        Seen(300);
        Assert.IsNull(page.Now.Place);
        page.Move(1095, 705);
        page.Up();
        Assert.AreEqual(Window, page.Now.Place);
    }

    [TestMethod]
    public void Cam6_ASceneThatIsNotThere()
    {
        page.LookAt(400);
        Assert.AreEqual(("Этой сцены нет среди кадров?", true), (page.Title, page.IsWaiting));
        Assert.AreEqual("[Добавить эту сцену], Вернуться к сценам", Buttons);
        Assert.IsNull(page.Picture);
        Press(CameraButton.AddScene); // the picture is not here yet
        Assert.HasCount(8, page.Scenes);
        page.Found(390, Drawn); // of a former place
        Assert.IsTrue(page.IsWaiting);
        page.Found(400, null);
        Assert.AreEqual((false, "Этот кадр не получился. Сдвиньте ползунок."), (page.IsWaiting, page.Below));
        page.LookAt(401);
        page.Found(401, Drawn);
        Assert.IsNull(Press(CameraButton.AddScene));
        Assert.AreEqual((9, 401, "Сцена 9 из 9. Есть ли здесь окошко с камерой?"), (page.Scenes.Count, page.Now.At, page.Title));
        page.LookAt(500);
        Press(CameraButton.Back);
        Assert.AreEqual((9, 401, null), (page.Scenes.Count, page.Now.At, page.Look));
    }

    [TestMethod]
    [DataRow(100.9, true)]
    [DataRow(99.1, true)]
    [DataRow(101, false)]
    [DataRow(99, false)]
    public void Cam6_ASceneCloserThanASecondIsTheSame(double at, bool isSame)
    {
        page.Open(500);
        page.LookAt(at);
        page.Found(at, Drawn);
        Assert.AreEqual(isSame ? "Такая сцена уже есть среди кадров" : null, Press(CameraButton.AddScene));
        Assert.AreEqual(isSame ? (8, 100) : (9, at), (page.Scenes.Count, page.Now.At));
    }

    [TestMethod]
    public void Cam7_ADrawnRectangleGoesToTheEdge()
    {
        Pull(610, 405, 1095, 705);
        Assert.AreEqual((Window, new Rect(610, 405, 485, 300)), (page.Now.Place, page.Mine));
        Assert.AreEqual("Рамка подтянута к краю окошка.", page.Below);
        page.ReturnMine();
        Assert.AreEqual((new Rect(610, 405, 485, 300), null, false), (page.Now.Place, page.Mine, page.CanReturnMine)); // and nothing pulls it again
        Assert.AreEqual("Эту рамку поставили вы.", page.Below);

        page.Remove();
        Pull(610, 405, 1150, 750);
        Assert.AreEqual(new Rect(600, 400, 550, 350), page.Now.Place);
        Assert.AreEqual("Рамка подтянута к краю окошка. Край окошка не найден: справа, снизу. Проверьте эти стороны.", page.Below);
        Pull(1150, 600, 1160, 600);
        Assert.AreEqual((600, 560, null), (page.Now.Place!.X, page.Now.Place.Width, page.Mine));
        Assert.AreEqual("Край окошка не найден: справа. Проверьте эту сторону.", page.Below);
    }

    [TestMethod]
    public void Cam7_ASecondRectangleIsNotDrawn()
    {
        page.Down(100, 100, 36); // a click and a tremble are not a rectangle
        page.Move(130, 120);
        page.Up();
        Assert.IsNull(page.Now.Place);
        Pull(610, 405, 1095, 705);
        Assert.AreEqual("Рамка уже есть. Потяните её за край или уберите", page.Down(100, 100, 36));
        page.Move(400, 400);
        page.Up();
        Assert.AreEqual(Window, page.Now.Place);
        Pull(850, 550, 0, 0); // as a whole, and it stays in the picture
        Assert.AreEqual(new Rect(0, 0, 500, 300), page.Now.Place);
    }

    [TestMethod]
    [DataRow(600, 550, "Левая сторона", -1, 0, 599, 400, 501, 300)]
    [DataRow(1100, 550, "Правая сторона", 1, 0, 600, 400, 501, 300)]
    [DataRow(850, 400, "Верхняя сторона", 0, 1, 600, 401, 500, 299)]
    [DataRow(850, 700, "Нижняя сторона", 0, -1, 600, 400, 500, 299)]
    public void Cam7_AChosenSideGoesByOnePoint(int x, int y, string name, int dx, int dy, int left, int top, int width, int height)
    {
        Pull(610, 405, 1095, 705);
        page.Down(x, y, 36);
        page.Move(x + 2, y + 2); // a hand trembles
        page.Up();
        Assert.AreEqual((name, Window), (page.Tag, page.Now.Place));
        page.Arrow(dy, dx, false); // along it
        page.Arrow(dy, dx, true);
        Assert.AreEqual(Window, page.Now.Place);
        page.Arrow(dx, dy, false);
        Assert.AreEqual(new Rect(left, top, width, height), page.Now.Place);
        page.Arrow(-dx, -dy, true); // Shift changes nothing
        Assert.AreEqual(Window, page.Now.Place);
        page.Down(850, 550, 36); // a click not at a side
        page.Up();
        Assert.AreEqual("Камера", page.Tag);
        page.Arrow(dx, dy, false);
        Assert.AreEqual(new Rect(600 + 4 * dx, 400 + 4 * dy, 500, 300), page.Now.Place);
    }

    [TestMethod]
    public void Cam7_ArrowsPullNothingToTheEdge()
    {
        Assert.IsFalse(page.Arrow(1, 0, false)); // nothing to move
        Pull(610, 405, 1095, 705);
        page.Arrow(1, 0, false);
        page.Arrow(0, 1, true);
        page.Arrow(1, 0, true);
        Assert.AreEqual((new Rect(604, 400, 504, 304), null), (page.Now.Place, page.Mine));
    }

    [TestMethod]
    public void Cam8_ThePressesOfTheFirstMomentDoNotCount()
    {
        Again(Window);
        clock.Add(TimeSpan.FromSeconds(0.89));
        page.Press(CameraButton.NoWindow);
        Assert.IsTrue(page.IsHeld);
        Assert.AreEqual(100, page.Now.At);
        clock.Add(TimeSpan.FromSeconds(0.01));
        page.Press(CameraButton.NoWindow);
        page.Press(CameraButton.NoWindow); // the second one of a double click
        Assert.AreEqual((300, 1), (page.Now.At, page.Scenes.Count(s => s.Answer is not null)));

        clock.Add(TimeSpan.FromSeconds(5));
        Assert.IsFalse(page.IsHeld);
        Seen(500);
        Assert.IsFalse(page.IsHeld); // not this scene
        Seen(300); // other buttons
        page.Press(CameraButton.Right);
        Assert.AreEqual(300, page.Now.At);
        foreach (var change in new Action[] { () => page.LookAt(50), () => Press(CameraButton.Back), () => page.Open(700), () => Press(CameraButton.AddFrame) })
        {
            clock.Add(TimeSpan.FromSeconds(5));
            change();
            Assert.IsTrue(page.IsHeld);
        }
    }

    [TestMethod]
    public void Cam12_TheDraftKeepsEverything()
    {
        Again(Window);
        Seen(700);
        Pull(610, 405, 1095, 705);
        Press(CameraButton.Right);
        Press(CameraButton.Face);
        page.LookAt(401);
        page.Found(401, Drawn);
        Press(CameraButton.AddScene);
        Pull(610, 405, 1095, 705); // not answered
        var again = Make(CameraDraft.Parse(page.Draft.ToJson()));
        CollectionAssert.AreEqual(page.Draft.Scenes.ToArray(), again.Draft.Scenes.ToArray());
        Assert.AreEqual((1, Window, "1"), (again.Draft.LastWindow, again.Draft.LastPlace, again.Draft.Recording));
        Assert.AreEqual(500, again.Now.At); // the first one that waits
        Assert.AreEqual(1, again.Draft.Scenes[0].Window);
    }

    [TestMethod]
    public void Lay3_WhatTheClipTakes()
    {
        Pull(610, 405, 1095, 705);
        CollectionAssert.AreEqual(new[] { (new Rect(639, 400, 421, 300), new Rect(0, 0, 1080, 768)), (new Rect(454, 0, 1012, 1080), new Rect(0, 768, 1080, 1152)) }, page.ClipOf(page.Now).ToArray());
        Press(CameraButton.Face);
        page.Open(100);
        CollectionAssert.AreEqual(new[] { (new Rect(656, 0, 607, 1080), new Rect(0, 0, 1080, 1920)) }, page.ClipOf(page.Now).ToArray());
        Press(CameraButton.NoWindow);
        page.Open(100);
        CollectionAssert.AreEqual(new[] { (new Rect(0, 0, 1920, 1080), new Rect(0, 656, 1080, 608)) }, page.ClipOf(page.Now).ToArray());
        page.LookAt(5);
        Assert.IsEmpty(page.Examples);
    }

    /// <summary>CAM-14: the program answers about the frame that stands here: it is known on the first so many scenes.</summary>
    private void Check(int known)
    {
        while (page.Checks is { } question)
            page.Checked(question, [.. question.At.Select(at => page.Scenes.Select(s => s.At).Order().Take(known).Contains(at))]);
    }

    private bool IsWarned => page.Notes.Exists(n => n.Title == CameraPage.Off);

    [TestMethod]
    public void Cam14_AFrameThatIsNotAtTheEdgeOfTheWindow()
    {
        Assert.IsNull(page.Checks); // no frame
        Pull(600, 400, 1100, 700);
        Assert.IsFalse(page.IsNowOff); // not looked at yet
        Assert.HasCount(8, page.Checks!.At); // with one answer one dark frame would tell nothing
        Check(0);
        Assert.IsTrue(page.IsNowOff);
        page.Arrow(0, -1, false);
        Assert.IsFalse(page.IsNowOff); // it is another frame now
        var late = page.Checks!;
        page.Arrow(0, -1, false);
        page.Checked(late, new bool[8]);
        Assert.IsFalse(page.IsNowOff); // an answer about the former one
        Check(1);
        Assert.IsFalse(page.IsNowOff);
        Press(CameraButton.Right); // nothing is forbidden
        Assert.AreEqual(300, page.Now.At);
    }

    [TestMethod]
    [DataRow(1, 1, false)]
    [DataRow(2, 1, false)] // one dark frame of two
    [DataRow(3, 1, true)]
    [DataRow(8, 3, true)]
    [DataRow(8, 4, false)]
    public void Cam14_TheSumLooksAtAllTheScenesOfTheWindow(int marked, int known, bool isWarned)
    {
        var all = CameraDraft.New("1", Length);
        // As it was saved before: the screen is opened at the sum.
        page = Make(all with { LastWindow = 1, Windows = [new(1, Window)], Scenes = [.. all.Scenes.Select((s, i) => i < marked ? s with { Answer = CameraAnswer.Right, Window = 1, Place = Window } : s with { Answer = CameraAnswer.NoWindow })] });
        Assert.AreEqual(CameraStage.Sum, page.Stage);
        Check(known);
        Assert.AreEqual(isWarned, IsWarned);
        if (marked == 3)
            Assert.AreEqual("Сцены 1, 2 и 3: нажмите «Изменить». Растяните или сожмите рамку точно до краёв окошка, иначе стример может пропасть из клипов. Уже стоит точно? Оставьте как есть.", page.Notes[0].Text);
        clock.Add(TimeSpan.FromSeconds(0.9));
        Assert.IsTrue(page.Save());
        if (!isWarned)
            return;
        page.Open(100);
        Assert.IsTrue(page.IsNowOff);
        page.Arrow(0, -1, false);
        Press(CameraButton.Right); // not further than 4 points: the window moves everywhere
        Check(8);
        Press(CameraButton.Sum);
        Assert.IsFalse(IsWarned);
    }

    [TestMethod]
    public void Cam14_TwoWindowsAndTwoWarnings()
    {
        var (all, second) = (CameraDraft.New("1", Length), new Rect(100, 100, 400, 300));
        page = Make(all with { LastWindow = 2, Windows = [new(1, Window), new(2, second)], Scenes = [.. all.Scenes.Select((s, i) => s with { Answer = CameraAnswer.Right, Window = i % 2 + 1, Place = i % 2 == 0 ? Window : second })] });
        Check(0);
        CollectionAssert.AreEqual(new[] { "Сцены 1, 3, 5 и 7", "Сцены 2, 4, 6 и 8" }, page.Notes.Where(n => n.Title == CameraPage.Off).Select(n => n.Text.Split(':')[0]).ToArray());
    }

    /// <summary>CAM-7, CAM-14: the screen does not say that the frame is at the edge and that it is not.</summary>
    [TestMethod]
    public void Cam14_TheWordsOverThePictureAgree()
    {
        Pull(610, 410, 1090, 690);
        Assert.AreEqual("Рамка подтянута к краю окошка.", page.Below);
        Check(0);
        Assert.IsTrue(page.IsNowOff);
        Assert.AreEqual("Рамка подтянута к линии рядом.", page.Below);
    }

    [TestMethod]
    public void Cam14_WhereThereIsNothingToWarnAbout()
    {
        Pull(0, 0, 1920, 1080);
        Assert.AreEqual(new Rect(0, 0, 1920, 1080), page.Now.Place);
        Assert.IsNull(page.Checks); // LAY-2: it has no border to see
        page.Remove();
        Pull(600, 400, 1100, 700);
        page.Checked(page.Checks!, null); // the program failed
        Assert.IsNull(page.Checks); // and is not asked again and again
        Assert.IsFalse(page.IsNowOff);
        page.LookAt(50);
        Assert.IsNull(page.Checks);
        for (var i = 0; i < 8; i++)
            Press(CameraButton.NoWindow);
        Assert.IsNull(page.Checks);

        var all = CameraDraft.New("1", Length);
        page = Make(all with { OnlyBanners = true, LastWindow = 1, Windows = [new(1, Window)], Scenes = [.. all.Scenes.Select(s => s with { Answer = CameraAnswer.Right, Window = 1, Place = Window })] });
        Assert.IsNull(page.Checks); // the frame cannot be changed there
    }
}
