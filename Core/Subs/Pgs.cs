using System.IO.Compression;
using System.Text;

namespace Any2Hevc.Subs;

/// <summary>One picture subtitle: when it shows, where, and its pixels (RGBA).</summary>
public sealed class PictureSub
{
    public TimeSpan Start { get; set; }
    public TimeSpan End { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>Size of the video the subtitle is placed on.</summary>
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public byte[] Rgba { get; set; } = Array.Empty<byte>();

    /// <summary>In the top part of the picture (a sign or a translation of on-screen text).</summary>
    public bool IsTop => ScreenHeight > 0 && Y + Height / 2 < ScreenHeight * 0.4;

    /// <summary>The text as white on black, cropped and padded, each pixel <paramref name="scale"/> times as big: what reads
    /// best for OCR.</summary>
    public byte[] ToPng(int pad = 12, int scale = 1)
    {
        int w = (Width + 2 * pad) * scale, h = (Height + 2 * pad) * scale;
        var gray = new byte[w * h];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * 4;
                double a = Rgba[i + 3] / 255.0;
                double lum = (0.299 * Rgba[i] + 0.587 * Rgba[i + 1] + 0.114 * Rgba[i + 2]) * a;
                for (int dy = 0; dy < scale; dy++)
                    gray.AsSpan(((y + pad) * scale + dy) * w + (x + pad) * scale, scale).Fill((byte)Math.Clamp(lum, 0, 255));
            }
        return Png.Gray(w, h, gray);
    }

    /// <summary>Standard-definition pictures (a DVD's) at twice their size, so their letters are as big as a Blu-ray's.</summary>
    public int OcrScale => ScreenHeight is > 0 and <= 576 ? 2 : 1;

    /// <summary>A sign on top and a line at the bottom in one picture (a DVD shows one at a time, a Blu-ray composition
    /// joins its objects): cut at the widest band of empty rows when it is at least an eighth of the screen and its two
    /// sides sit in different places, so the sign gets its own subtitle on top.</summary>
    public IEnumerable<PictureSub> Parts()
    {
        int at = 0, gap = 0;
        for (int y = 0, run = 0; y < Height; y++)
        {
            bool empty = true;
            for (int x = 0; x < Width && empty; x++) empty = Rgba[(y * Width + x) * 4 + 3] == 0;
            run = empty ? run + 1 : 0;
            if (run > gap) (gap, at) = (run, y + 1 - run);
        }
        if (at > 0 && at + gap < Height && gap * 8 >= ScreenHeight && Rows(0, at) is var top &&
            Rows(at + gap, Height - at - gap) is var bottom && top.IsTop != bottom.IsTop)
            return new[] { top, bottom };
        return new[] { this };
    }

    PictureSub Rows(int from, int count) => new()
    {
        Start = Start, End = End, X = X, Y = Y + from, Width = Width, Height = count, ScreenWidth = ScreenWidth, ScreenHeight = ScreenHeight,
        Rgba = Rgba.AsSpan(from * Width * 4, count * Width * 4).ToArray(),
    };
}

/// <summary>
/// Reads Blu-ray picture subtitles (PGS / .sup, as ffmpeg writes them with -c copy -f sup): presentation and window
/// segments for timing and placement, palettes, and run-length-coded objects decoded to pixels.
/// </summary>
public static class Pgs
{
    public static List<PictureSub> Read(byte[] data)
    {
        var subs = new List<PictureSub>();
        var palette = new uint[256];
        var objects = new Dictionary<int, (int W, int H, List<byte> Data)>();
        (int Id, int X, int Y)[] composition = Array.Empty<(int, int, int)>();
        int screenW = 0, screenH = 0;
        PictureSub? open = null;
        int p = 0;
        while (p + 13 <= data.Length)
        {
            if (data[p] != 'P' || data[p + 1] != 'G') { p++; continue; } // resync on damage
            long pts = (uint)(data[p + 2] << 24 | data[p + 3] << 16 | data[p + 4] << 8 | data[p + 5]);
            byte type = data[p + 10];
            int size = data[p + 11] << 8 | data[p + 12];
            int s = p + 13;
            if (s + size > data.Length) break;
            var time = TimeSpan.FromTicks(pts * TimeSpan.TicksPerMillisecond / 90);
            switch (type)
            {
                case 0x16: // presentation composition
                {
                    screenW = data[s] << 8 | data[s + 1];
                    screenH = data[s + 2] << 8 | data[s + 3];
                    int count = data[s + 10];
                    var list = new List<(int, int, int)>();
                    int q = s + 11;
                    for (int i = 0; i < count && q + 8 <= s + size; i++)
                    {
                        int id = data[q] << 8 | data[q + 1];
                        bool cropped = (data[q + 3] & 0x80) != 0;
                        int x = data[q + 4] << 8 | data[q + 5], y = data[q + 6] << 8 | data[q + 7];
                        list.Add((id, x, y));
                        q += cropped ? 16 : 8;
                    }
                    // Whatever was showing ends here.
                    if (open is not null)
                    {
                        open.End = time;
                        subs.Add(open);
                        open = null;
                    }
                    composition = list.ToArray();
                    if (count > 0) open = new PictureSub { Start = time, ScreenWidth = screenW, ScreenHeight = screenH };
                    break;
                }
                case 0x14: // palette
                    for (int q = s + 2; q + 5 <= s + size; q += 5)
                        palette[data[q]] = YcbcrToRgba(data[q + 1], data[q + 2], data[q + 3], data[q + 4]);
                    break;
                case 0x15: // object (possibly in several segments)
                {
                    int id = data[s] << 8 | data[s + 1];
                    byte seq = data[s + 3];
                    if ((seq & 0x80) != 0)
                    {
                        int w = data[s + 7] << 8 | data[s + 8], h = data[s + 9] << 8 | data[s + 10];
                        objects[id] = (w, h, new List<byte>(data.AsSpan(s + 11, Math.Max(0, size - 11)).ToArray()));
                    }
                    else if (objects.TryGetValue(id, out var o)) o.Data.AddRange(data.AsSpan(s + 4, Math.Max(0, size - 4)).ToArray());
                    break;
                }
                case 0x80: // end of display set: draw what the composition shows
                    if (open is not null && open.Rgba.Length == 0 && composition.Length > 0) Draw(open, composition, objects, palette);
                    break;
            }
            p = s + size;
        }
        if (open is not null && open.Rgba.Length > 0)
        {
            open.End = open.Start + TimeSpan.FromSeconds(4);
            subs.Add(open);
        }
        return subs.Where(x => x.Rgba.Length > 0 && x.End > x.Start).SelectMany(x => x.Parts()).ToList();
    }

    static uint YcbcrToRgba(byte y, byte cr, byte cb, byte a)
    {
        double Y = y, Cr = cr - 128, Cb = cb - 128;
        int r = (int)Math.Clamp(Y + 1.402 * Cr, 0, 255), g = (int)Math.Clamp(Y - 0.344136 * Cb - 0.714136 * Cr, 0, 255),
            b = (int)Math.Clamp(Y + 1.772 * Cb, 0, 255);
        return (uint)(r << 24 | g << 16 | b << 8 | a);
    }

    /// <summary>All objects of a composition into one picture, cropped to their bounds.</summary>
    static void Draw(PictureSub sub, (int Id, int X, int Y)[] comp, Dictionary<int, (int W, int H, List<byte> Data)> objects, uint[] palette)
    {
        var parts = comp.Where(c => objects.ContainsKey(c.Id)).Select(c => (c.X, c.Y, Obj: objects[c.Id])).ToList();
        if (parts.Count == 0) return;
        int x0 = parts.Min(q => q.X), y0 = parts.Min(q => q.Y);
        int x1 = parts.Max(q => q.X + q.Obj.W), y1 = parts.Max(q => q.Y + q.Obj.H);
        int w = x1 - x0, h = y1 - y0;
        if (w <= 0 || h <= 0 || w * h > 8_000_000) return;
        var rgba = new byte[w * h * 4];
        foreach (var (ox, oy, obj) in parts)
        {
            var idx = Rle(obj.Data, obj.W, obj.H);
            for (int y = 0; y < obj.H; y++)
                for (int x = 0; x < obj.W; x++)
                {
                    uint c = palette[idx[y * obj.W + x]];
                    int o = ((oy - y0 + y) * w + (ox - x0 + x)) * 4;
                    rgba[o] = (byte)(c >> 24);
                    rgba[o + 1] = (byte)(c >> 16);
                    rgba[o + 2] = (byte)(c >> 8);
                    rgba[o + 3] = (byte)c;
                }
        }
        (sub.X, sub.Y, sub.Width, sub.Height, sub.Rgba) = (x0, y0, w, h, rgba);
    }

    /// <summary>PGS run-length coding to one palette index per pixel.</summary>
    public static byte[] Rle(IReadOnlyList<byte> d, int w, int h)
    {
        var px = new byte[w * h];
        int x = 0, y = 0, i = 0;
        while (i < d.Count && y < h)
        {
            byte b = d[i++];
            int len;
            byte color;
            if (b != 0) { len = 1; color = b; }
            else
            {
                if (i >= d.Count) break;
                byte f = d[i++];
                if (f == 0) { x = 0; y++; continue; } // end of line
                int top = f >> 6;
                len = f & 0x3F;
                if ((top & 1) != 0 && i < d.Count) len = (len << 8) | d[i++];
                color = 0;
                if ((top & 2) != 0 && i < d.Count) color = d[i++];
            }
            for (int k = 0; k < len && x < w; k++) px[y * w + x++] = color;
        }
        return px;
    }
}

/// <summary>A minimal PNG writer (8-bit grey), so the engine needs no imaging library.</summary>
public static class Png
{
    static readonly uint[] Crc = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFF;
        foreach (var b in data) c = Crc[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFF;
    }

    static void Chunk(Stream s, string type, byte[] body)
    {
        var len = BitConverter.GetBytes(body.Length);
        if (BitConverter.IsLittleEndian) Array.Reverse(len);
        s.Write(len);
        var t = Encoding.ASCII.GetBytes(type);
        var all = t.Concat(body).ToArray();
        s.Write(all);
        var crc = BitConverter.GetBytes(Checksum(all));
        if (BitConverter.IsLittleEndian) Array.Reverse(crc);
        s.Write(crc);
    }

    public static byte[] Gray(int w, int h, byte[] pixels)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        ihdr[0] = (byte)(w >> 24); ihdr[1] = (byte)(w >> 16); ihdr[2] = (byte)(w >> 8); ihdr[3] = (byte)w;
        ihdr[4] = (byte)(h >> 24); ihdr[5] = (byte)(h >> 16); ihdr[6] = (byte)(h >> 8); ihdr[7] = (byte)h;
        ihdr[8] = 8; ihdr[9] = 0; // 8-bit greyscale
        Chunk(ms, "IHDR", ihdr);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            for (int y = 0; y < h; y++)
            {
                z.WriteByte(0); // no filter
                z.Write(pixels, y * w, w);
            }
        Chunk(ms, "IDAT", raw.ToArray());
        Chunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }
}
