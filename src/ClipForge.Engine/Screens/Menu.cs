namespace ClipForge.Engine.Screens;

public enum Section { Overview, Clips, Channels, Settings }

/// <summary>UI-4: the sections of the menu.</summary>
public static class Menu
{
    /// <summary>A section comes here together with its screen: what is not written yet is not seen.</summary>
    public static IReadOnlyList<Section> Ready { get; } = [Section.Overview, Section.Clips, Section.Channels, Section.Settings];

    public static string Of(Section section) => section switch
    {
        Section.Overview => "Обзор",
        Section.Clips => "Клипы",
        Section.Channels => "Каналы",
        Section.Settings => "Настройки",
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };
}
