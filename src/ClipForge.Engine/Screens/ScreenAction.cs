namespace ClipForge.Engine.Screens;

/// <summary>What the user can do about a recording (REC-1), in the order of the buttons; and the pause (WIN-2).</summary>
[Flags]
public enum ScreenAction
{
    None = 0,
    CheckAgain = 1,
    Continue = 1 << 1,
    ProcessAnyway = 1 << 2,
    Requeue = 1 << 3,
    MarkCamera = 1 << 4,
    FreeSpace = 1 << 5,
    OpenData = 1 << 6,
    Retry = 1 << 7,
    DeleteAgain = 1 << 8,
    Resume = 1 << 9,
    DoNotProcess = 1 << 10,
    Pause = 1 << 11,
    OpenDisk = 1 << 12,
    Understood = 1 << 13,
}

/// <param name="IsMain">The one that helps, among several.</param>
public sealed record ActionButton(ScreenAction Action, string Text, bool IsMain)
{
    public override string ToString() => Text;
}

public static class ScreenActions
{
    /// <summary>A button is shown once its action works.</summary>
    public const ScreenAction Working = ScreenAction.CheckAgain | ScreenAction.Continue | ScreenAction.ProcessAnyway | ScreenAction.Requeue | ScreenAction.OpenData | ScreenAction.Retry
        | ScreenAction.DeleteAgain | ScreenAction.Resume | ScreenAction.DoNotProcess | ScreenAction.MarkCamera | ScreenAction.Understood | Room;

    /// <summary>These two only lead to the place on the disk in the settings: the user deletes there.</summary>
    public const ScreenAction Room = ScreenAction.FreeSpace | ScreenAction.OpenDisk;

    /// <summary>The words on the button of one action.</summary>
    public static string Of(ScreenAction one) => one switch
    {
        ScreenAction.CheckAgain => "Проверить ещё раз",
        ScreenAction.Continue => "Продолжить обработку",
        ScreenAction.ProcessAnyway => "Всё равно обработать",
        ScreenAction.Requeue => "Вернуть в очередь",
        ScreenAction.MarkCamera => "Отметить камеру",
        ScreenAction.FreeSpace => "Освободить место",
        ScreenAction.OpenData => "Открыть папку данных",
        ScreenAction.Retry => "Повторить",
        ScreenAction.DeleteAgain => "Удалить файл ещё раз",
        ScreenAction.Resume => "Снять паузу",
        ScreenAction.DoNotProcess => "Не обрабатывать эту запись",
        ScreenAction.Pause => "Пауза",
        ScreenAction.OpenDisk => "Открыть место на диске",
        ScreenAction.Understood => "Понятно",
        _ => throw new ArgumentOutOfRangeException(nameof(one)),
    };

    public static IEnumerable<ScreenAction> Each(this ScreenAction all) => Enum.GetValues<ScreenAction>().Where(a => a != ScreenAction.None && all.HasFlag(a));
}
