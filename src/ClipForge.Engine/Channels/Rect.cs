using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipForge.Engine.Channels;

/// <summary>A place on the frame, [x, y, width, height] in points of a 1920×1080 frame.</summary>
[JsonConverter(typeof(Converter))]
public sealed record Rect(int X, int Y, int Width, int Height)
{
    private const int FrameWidth = 1920, FrameHeight = 1080;

    /// <summary>The same place on a frame of another size (CH-3).</summary>
    public Rect On(int width, int height)
    {
        int Across(int value) => (int)Math.Round((double)value * width / FrameWidth);
        int Down(int value) => (int)Math.Round((double)value * height / FrameHeight);
        // Edges are scaled, not sizes: rounding must not push the place out of the frame.
        return new(Across(X), Down(Y), Across(X + Width) - Across(X), Down(Y + Height) - Down(Y));
    }

    internal bool IsInFrame() => X >= 0 && Y >= 0 && Width > 0 && Height > 0
        && Width <= FrameWidth - X && Height <= FrameHeight - Y;

    private sealed class Converter : JsonConverter<Rect>
    {
        public override Rect Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            JsonSerializer.Deserialize<int[]>(ref reader, options) is [var x, var y, var width, var height]
                ? new Rect(x, y, width, height)
                : throw new JsonException();

        public override void Write(Utf8JsonWriter writer, Rect value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, (int[])[value.X, value.Y, value.Width, value.Height], options);
    }
}
