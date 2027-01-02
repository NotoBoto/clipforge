using System.Globalization;

namespace ClipForge.Engine.Screens;

/// <summary>UI-8: what came of a number typed into a field.</summary>
/// <param name="Before">What "Отменить" returns; null: nothing has changed.</param>
public sealed record Saved(int Value, int? Before, string Words)
{
    /// <summary>Nothing was saved, <see cref="Words"/> say why: what was typed stays in the field.</summary>
    public bool IsRefused { get; init; }

    /// <summary>The nearest number allowed; if it is not a number at all, the former one stays.</summary>
    /// <param name="whyLeast">Said when the number was less than the least one; may be empty.</param>
    public static Saved Of(string text, int before, int least, int most, string whyLeast = "")
    {
        decimal? typed = decimal.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
        var value = typed is null ? before : (int)Math.Clamp(Math.Round(typed.Value, MidpointRounding.AwayFromZero), least, most);
        return new(value, value == before ? null : before, typed == value ? "Сохранено"
            : $"Можно от {least} до {most}. Сохранено: {value}" + (typed < least && whyLeast != "" ? $". {whyLeast}" : ""));
    }
}
