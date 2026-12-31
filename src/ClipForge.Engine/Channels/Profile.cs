using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Channels;

/// <summary>CH-1: the profile of a channel; the file of `channel set` has the same fields in snake_case.</summary>
public sealed partial record Profile
{
    /// <summary>The limits of the length of a clip, seconds: of the shortest one of a channel and of the common longest one (SET-5).</summary>
    public const int LeastLength = 10, MostLength = 180;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Twitch login.</summary>
    public string Name { get; init; } = "";
    public string Language { get; init; } = "ru";
    /// <summary>The shortest clip, seconds.</summary>
    public int MinLength { get => minLength ?? 20; init => minLength = value; }
    private readonly int? minLength;
    /// <summary>Clips from one recording (В2).</summary>
    public int Clips { get; init; } = 10;
    /// <summary>Null: not answered yet (CH-4).</summary>
    public Camera? Camera { get; init; }
    /// <summary>Texts of the cards, not paths: the profile is copied into a recording whole (CH-5).</summary>
    public string SelectionCard { get; init; } = "";
    public string? CaptionCard { get; init; }
    /// <summary>For subtitles: as heard → as written (SUB-7).</summary>
    public IReadOnlyDictionary<string, string> Words { get; init; } = new Dictionary<string, string>();
    /// <summary>Smooth zooms on the face (ZOOM-6).</summary>
    public bool Zoom { get; init; } = true;
    /// <summary>Places to blur in every kind of scene: face, screen, screen_cam0… by the order of the camera places (BAN-1).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<Rect>>? Banners { get; init; }
    /// <summary>Null: donations are not marked (DON-1).</summary>
    public Rect? DonationArea { get; init; }
    /// <summary>A PNG picture, base64 in the file.</summary>
    public byte[]? DonationTemplate { get; init; }

    /// <summary>What a model may see (CH-2): notes below the "---" line are not for it.</summary>
    [JsonIgnore]
    public string SelectionCardForModel => Top(SelectionCard);
    [JsonIgnore]
    public string CaptionCardForModel => Top(CaptionCard ?? SelectionCard);

    public static Profile Parse(string json)
    {
        Profile profile;
        try
        {
            profile = JsonSerializer.Deserialize<Profile>(json, Options) ?? throw new JsonException();
        }
        catch (JsonException e)
        {
            // Only a field name of our own: e.Message and the rest of e.Path can quote the file, which is personal data.
            var field = Options.GetTypeInfo(typeof(Profile)).Properties.Select(p => p.Name)
                .FirstOrDefault(name => $"{e.Path}.".StartsWith($"$.{name}.", StringComparison.Ordinal)
                    || (e.Path ?? "").StartsWith($"$.{name}[", StringComparison.Ordinal));
            throw new RefusedException($"профиль не читается: строка {e.LineNumber + 1}, "
                + (field is null ? "неизвестное поле или ошибка в записи" : $"поле {field}"));
        }

        profile = profile with { Name = profile.Name.ToLowerInvariant() };
        if (profile.Problems().ToList() is { Count: > 0 } problems)
            throw new RefusedException("профиль не принят: " + string.Join("; ", problems));
        return profile;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>CH-1: the shortest clip is not longer than the common longest one; one that is not given fits itself to it.</summary>
    internal Profile Within(int longest) => MinLength <= longest ? this
        : minLength is null ? this with { MinLength = longest }
        : throw new RefusedException($"профиль не принят: min_length — не больше {longest}: это самый длинный клип, он задан в настройках программы");

    private IEnumerable<string> Problems()
    {
        if (!Login().IsMatch(Name))
            yield return "name — имя канала Twitch: латинские буквы, цифры и _";
        if (!LanguageCode().IsMatch(Language))
            yield return "language — код языка, например ru";
        if (MinLength is < LeastLength or > MostLength)
            yield return $"min_length — от {LeastLength} до {MostLength} секунд";
        if (Clips < 1)
            yield return "clips — не меньше 1";
        if (Camera is { Kind: CameraKind.Places } camera && (camera.Places.Count == 0 || camera.Places.Any(p => p is null || !p.IsInFrame())))
            yield return "camera — места внутри кадра 1920×1080, хотя бы одно, или no_window, или no_camera";
        var windows = Camera?.Places.Count ?? 0;
        if (Banners?.Any(b => !(b.Key is "face" or "screen" || Enumerable.Range(0, windows).Any(i => b.Key == $"screen_cam{i}"))
            || b.Value is null || b.Value.Any(p => p is null || !p.IsInFrame())) == true)
            yield return "banners — места внутри кадра 1920×1080 для сцен face, screen и screen_cam0… по номеру места в camera";
        if (SelectionCardForModel == "")
            yield return "selection_card — пустая часть до строки ---";
        if (CaptionCardForModel == "")
            yield return "caption_card — пустая часть до строки ---";
        if (Words.Any(w => string.IsNullOrWhiteSpace(w.Key) || string.IsNullOrWhiteSpace(w.Value))
            || Words.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Words.Count)
            yield return "words — пустое или повторённое слово";
        if (DonationArea is { } area && !area.IsInFrame())
            yield return "donation_area — место внутри кадра 1920×1080";
        if (DonationTemplate is not (null or [0x89, 0x50, 0x4E, 0x47, ..]))
            yield return "donation_template — картинка PNG в base64";
    }

    /// <summary>The same cut as in stage 1 (check07_moments/run.py, card_top).</summary>
    private static string Top(string card) => ("\n" + card.ReplaceLineEndings("\n")).Split("\n---")[0].Trim();

    [GeneratedRegex(@"\A[a-z0-9_]{1,25}\z")]
    internal static partial Regex Login();

    [GeneratedRegex(@"\A[a-z]{2,3}\z")]
    private static partial Regex LanguageCode();
}
