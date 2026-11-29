using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Any2Hevc.Subs;

/// <summary>
/// Reads DVD picture subtitles (VobSub, ffmpeg's "dvd_subtitle"): each packet's control sequences for its timing, place,
/// colours and transparency, and its two interlaced fields of 2-bit run-length-coded pixels, as ffmpeg's decoder reads
/// them. The colours come from the track's .idx header ("palette:"); without one they are guessed as ffmpeg does.
/// </summary>
public static class VobSub
{
    /// <summary>One track's pictures, read with ffprobe (its header and every packet in one pass); null if it can't be read.</summary>
    public static async Task<List<PictureSub>?> ReadAsync(string video, int index, CancellationToken ct)
    {
        var r = await Tools.RunAsync(Tools.FFprobe!, new[] { "-v", "error", "-select_streams", index.ToString(CultureInfo.InvariantCulture),
            "-show_streams", "-show_packets", "-show_data", "-of", "json", video }, ct);
        Workshop.ThrowIfCutOff(r);
        if (r.ExitCode != 0) return null;
        using var j = JsonDocument.Parse(r.StdOut);
        var root = j.RootElement;
        var header = root.TryGetProperty("streams", out var ss) && ss.GetArrayLength() > 0 && ss[0].TryGetProperty("extradata", out var x)
            ? Encoding.ASCII.GetString(Hex(x.GetString())) : "";
        var packets = new List<(double, double, byte[])>();
        if (root.TryGetProperty("packets", out var ps))
            foreach (var p in ps.EnumerateArray())
                if (p.TryGetProperty("pts_time", out var t) && p.TryGetProperty("data", out var d))
                    packets.Add((Seconds(t), p.TryGetProperty("duration_time", out var u) ? Seconds(u) : 0, Hex(d.GetString())));
        return Read(header, packets);
    }

    static double Seconds(JsonElement e) =>
        double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0;

    /// <summary>ffprobe's hex dump back to bytes: each line is an offset, then the bytes in columns 10-50, then text.</summary>
    internal static byte[] Hex(string? dump)
    {
        var o = new List<byte>();
        foreach (var line in (dump ?? "").Split('\n'))
        {
            if (line.Length < 12 || line[8] != ':') continue;
            var hex = line.Substring(10, Math.Min(41, line.Length - 10)).Replace(" ", "");
            for (int i = 0; i + 1 < hex.Length; i += 2)
                o.Add(byte.Parse(hex.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }
        return o.ToArray();
    }

    /// <summary>
    /// The pictures of a track: its .idx header text and its packets (time and duration in seconds). A picture shows until
    /// its stop command, else for its packet's duration, else 4 s, and never past the next one (a DVD shows one at a time).
    /// </summary>
    public static List<PictureSub> Read(string header, IEnumerable<(double Start, double Duration, byte[] Data)> packets)
    {
        int screenW = 720, screenH = 480;
        uint[]? palette = null;
        foreach (var line in header.Split('\n').Select(l => l.Trim()))
            if (line.StartsWith("size:", StringComparison.OrdinalIgnoreCase) && Regex.Match(line, @"(\d+)\s*x\s*(\d+)") is { Success: true } m)
                (screenW, screenH) = (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            else if (line.StartsWith("palette:", StringComparison.OrdinalIgnoreCase))
            {
                var c = line[8..].Split(',').Select(v => uint.TryParse(v.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) ? n : (uint?)null).ToList();
                if (c.Count >= 16 && c.Take(16).All(n => n is not null)) palette = c.Take(16).Select(n => n!.Value).ToArray();
            }

        var read = new List<(PictureSub Pic, double? End)>();
        foreach (var (at, duration, data) in packets.OrderBy(p => p.Start))
        {
            if (Decode(data, palette, screenW, screenH) is not { } d) continue;
            d.Pic.Start = TimeSpan.FromSeconds(at + d.Start);
            read.Add((d.Pic, d.Stop is double s ? at + s : duration > 0 ? at + duration : null));
        }
        var subs = new List<PictureSub>();
        for (int i = 0; i < read.Count; i++)
        {
            var (pic, end) = read[i];
            var e = end is double s ? TimeSpan.FromSeconds(s) : pic.Start + TimeSpan.FromSeconds(4);
            if (i + 1 < read.Count && read[i + 1].Pic.Start < e) e = read[i + 1].Pic.Start;
            pic.End = e;
            if (pic.End > pic.Start) subs.AddRange(pic.Parts()); // after the clamp: the parts share one start
        }
        return subs;
    }

    /// <summary>One packet (an SPU): its picture cropped to what shows, and its start and stop after the packet's time (s).</summary>
    static (PictureSub Pic, double Start, double? Stop)? Decode(byte[] d, uint[]? palette, int screenW, int screenH)
    {
        if (d.Length < 4) return null;
        int len = Math.Min(d.Length, d[0] << 8 | d[1]), seq = d[2] << 8 | d[3];
        double start = 0;
        double? stop = null;
        int[] colors = new int[4], alpha = new int[4], most = new int[4];
        int x1 = 0, x2 = -1, y1 = 0, y2 = -1, top = -1, bottom = -1;
        for (int n = 0; seq >= 4 && seq + 4 <= len && n < 64; n++)
        {
            double at = (d[seq] << 8 | d[seq + 1]) * 1024 / 90000.0; // the delay counts 1024 ticks of 90 kHz
            int next = d[seq + 2] << 8 | d[seq + 3], p = seq + 4;
            for (bool end = false; p < len && !end;)
                switch (d[p++])
                {
                    case 0x00: break; // forced
                    case 0x01: start = at; break;
                    case 0x02: stop = at; break;
                    case 0x03 when p + 2 <= len: colors = new[] { d[p + 1] & 15, d[p + 1] >> 4, d[p] & 15, d[p] >> 4 }; p += 2; break;
                    case 0x04 when p + 2 <= len: alpha = new[] { d[p + 1] & 15, d[p + 1] >> 4, d[p] & 15, d[p] >> 4 }; p += 2; break;
                    case 0x05 when p + 6 <= len:
                        (x1, x2) = (d[p] << 4 | d[p + 1] >> 4, (d[p + 1] & 15) << 8 | d[p + 2]);
                        (y1, y2) = (d[p + 3] << 4 | d[p + 4] >> 4, (d[p + 4] & 15) << 8 | d[p + 5]);
                        p += 6;
                        break;
                    case 0x06 when p + 4 <= len: (top, bottom) = (d[p] << 8 | d[p + 1], d[p + 2] << 8 | d[p + 3]); p += 4; break;
                    default: end = true; break; // 0xFF ends the sequence; 0x07 (colours by area) isn't read, as in ffmpeg
                }
            for (int k = 0; k < 4; k++) most[k] = Math.Max(most[k], alpha[k]); // a fade in or out shows at its fullest
            if (next <= seq) break; // the last sequence points at itself
            seq = next;
        }
        int w = x2 - x1 + 1, h = y2 - y1 + 1;
        if (w <= 0 || h <= 0 || (long)w * h > 8_000_000 || top < 4 || bottom < 4 || top >= len || bottom >= len) return null;
        var px = new byte[w * h];
        Field(d, top, len, px, w, h, 0);
        Field(d, bottom, len, px, w, h, 1);
        var rgba = Colours(palette, colors, most);
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if ((rgba[px[y * w + x]] & 0xFF) != 0) (minX, minY, maxX, maxY) = (Math.Min(minX, x), Math.Min(minY, y), Math.Max(maxX, x), Math.Max(maxY, y));
        if (maxX < 0) return null; // nothing shows
        int cw = maxX - minX + 1, ch = maxY - minY + 1;
        var o = new byte[cw * ch * 4];
        for (int y = 0; y < ch; y++)
            for (int x = 0; x < cw; x++)
            {
                uint c = rgba[px[(minY + y) * w + minX + x]];
                int i = (y * cw + x) * 4;
                (o[i], o[i + 1], o[i + 2], o[i + 3]) = ((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c);
            }
        var pic = new PictureSub { X = x1 + minX, Y = y1 + minY, Width = cw, Height = ch, ScreenWidth = screenW, ScreenHeight = screenH, Rgba = o };
        return (pic, start, stop);
    }

    /// <summary>
    /// One field (every other line from <paramref name="row"/>): codes of 1 to 4 nibbles, each a run of 1-255 pixels of
    /// one of 4 values or, when the run is 0, the rest of the line; every line starts on a byte.
    /// </summary>
    static void Field(byte[] d, int from, int to, byte[] px, int w, int h, int row)
    {
        int nib = from * 2, end = to * 2;
        for (int y = row; y < h; y += 2)
        {
            for (int x = 0; x < w;)
            {
                int v = 0;
                for (int t = 1; v < t && t <= 0x40; t <<= 2)
                {
                    if (nib >= end) return;
                    v = v << 4 | (nib % 2 == 0 ? d[nib / 2] >> 4 : d[nib / 2] & 15);
                    nib++;
                }
                int run = v >> 2 == 0 ? w - x : Math.Min(v >> 2, w - x);
                px.AsSpan(y * w + x, run).Fill((byte)(v & 3));
                x += run;
            }
            nib += nib & 1;
        }
    }

    static readonly int[][] Levels = { new[] { 0xff }, new[] { 0x00, 0xff }, new[] { 0x00, 0x80, 0xff }, new[] { 0x00, 0x55, 0xaa, 0xff } };

    /// <summary>The four pixel values as RGBA: the palette's colours, or with none, greys from black to white in order of
    /// first use among the opaque ones (ffmpeg's guess).</summary>
    static uint[] Colours(uint[]? palette, int[] colors, int[] alpha)
    {
        var o = new uint[4];
        var used = new List<int>();
        for (int k = 0; k < 4; k++)
            if (alpha[k] != 0 && !used.Contains(colors[k])) used.Add(colors[k]);
        for (int k = 0; k < 4; k++)
        {
            uint a = (uint)(alpha[k] * 17);
            if (palette is not null) o[k] = (palette[colors[k]] & 0xFFFFFF) << 8 | a;
            else if (a != 0)
            {
                uint level = (uint)Levels[used.Count - 1][used.IndexOf(colors[k])];
                o[k] = level << 24 | level << 16 | level << 8 | a;
            }
        }
        return o;
    }
}
