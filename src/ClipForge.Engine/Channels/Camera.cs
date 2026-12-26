using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipForge.Engine.Channels;

public enum CameraKind { Places, NoWindow, None }

/// <summary>
/// CH-3: a list of places, "no_window" (no camera window, but the streamer can fill the frame) or "no_camera" (none at
/// all). An unanswered question is the absence of the field, null here.
/// </summary>
[JsonConverter(typeof(Converter))]
public sealed record Camera(CameraKind Kind, IReadOnlyList<Rect> Places)
{
    private const string NoWindow = "no_window", NoCamera = "no_camera";

    private sealed class Converter : JsonConverter<Camera>
    {
        public override Camera Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
                return new Camera(CameraKind.Places, JsonSerializer.Deserialize<Rect[]>(ref reader, options) ?? []);
            return reader.GetString() switch
            {
                NoWindow => new Camera(CameraKind.NoWindow, []),
                NoCamera => new Camera(CameraKind.None, []),
                _ => throw new JsonException(),
            };
        }

        public override void Write(Utf8JsonWriter writer, Camera value, JsonSerializerOptions options)
        {
            if (value.Kind == CameraKind.Places)
                JsonSerializer.Serialize(writer, value.Places, options);
            else
                writer.WriteStringValue(value.Kind == CameraKind.NoWindow ? NoWindow : NoCamera);
        }
    }
}
