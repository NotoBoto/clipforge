using System.Buffers.Binary;

namespace ClipForge.Engine.Montage;

/// <summary>SUB-2: the width of a text by the advance widths of a TrueType font file, without a library.</summary>
public sealed class FontWidth
{
    private readonly byte[] _file;
    private readonly int _hmtx;
    private readonly int _metrics;
    private readonly int _height;
    private readonly Dictionary<int, int> _glyphs = [];

    public FontWidth(string path)
    {
        _file = File.ReadAllBytes(path);
        _hmtx = Table("hmtx");
        _metrics = U16(Table("hhea") + 34);
        var os2 = Table("OS/2");
        // libass sizes a face so that usWinAscent + usWinDescent spans the font size
        _height = U16(os2 + 74) + U16(os2 + 76);
        ReadCmap(Table("cmap"));
        if (_metrics == 0 || _height == 0 || _glyphs.Count == 0)
        {
            throw new InvalidDataException("the font file has no usable metrics");
        }
    }

    /// <summary>Width of the text in pixels at the font size; an unknown character takes the width of .notdef.</summary>
    public double Measure(string text, double size)
    {
        long units = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            // glyphs past the last metric repeat its advance
            units += U16(_hmtx + 4 * Math.Min(_glyphs.GetValueOrDefault(rune.Value), _metrics - 1));
        }
        return units * size / _height;
    }

    private int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(_file.AsSpan(at));

    private int U32(int at) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(_file.AsSpan(at)));

    private int Table(string tag)
    {
        for (int i = 0, at = 12; i < U16(4); i++, at += 16)
        {
            if (System.Text.Encoding.ASCII.GetString(_file, at, 4) == tag)
            {
                return U32(at + 8);
            }
        }
        throw new InvalidDataException($"the font file has no table {tag}");
    }

    // shortcut: Unicode BMP only (Windows, format 4), enough for Cyrillic and Latin; add format 12 for a font with more
    private void ReadCmap(int cmap)
    {
        for (var i = 0; i < U16(cmap + 2); i++)
        {
            var record = cmap + 4 + 8 * i;
            var sub = cmap + U32(record + 4);
            if (U16(record) == 3 && U16(record + 2) == 1 && U16(sub) == 4)
            {
                ReadSegments(sub);
                return;
            }
        }
        throw new InvalidDataException("the font file has no Unicode table of format 4");
    }

    private void ReadSegments(int sub)
    {
        var twice = U16(sub + 6);
        for (var at = sub + 14; at < sub + 14 + twice; at += 2)
        {
            int start = U16(at + twice + 2), end = U16(at), delta = U16(at + 2 * twice + 2), offsetAt = at + 3 * twice + 2;
            var offset = U16(offsetAt);
            for (var code = start; code <= end && code != 0xFFFF; code++)
            {
                var glyph = offset == 0 ? code : U16(offsetAt + offset + 2 * (code - start));
                if (offset == 0 || glyph != 0)
                {
                    _glyphs[code] = (glyph + delta) & 0xFFFF;
                }
            }
        }
    }
}
