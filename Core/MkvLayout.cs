using System.Buffers.Binary;
using System.Numerics;

namespace Any2Hevc;

/// <summary>
/// Where a Matroska file's subtitle blocks sit, read from its index (Cues), which ffmpeg fills with every subtitle block
/// and every video keyframe. Players read a file in order, so a block written long after its time is missed. A few small
/// reads, so it is quick over the network too.
/// </summary>
public static class MkvLayout
{
    /// <summary>A subtitle block further than this behind the picture before it in the file counts as written late.</summary>
    public const double MaxBehind = 2;

    const uint Ebml = 0x1A45DFA3, Segment = 0x18538067, SeekHead = 0x114D9B74, Seek = 0x4DBB, SeekId = 0x53AB, SeekPosition = 0x53AC,
        Info = 0x1549A966, TimestampScale = 0x2AD7B1, Tracks = 0x1654AE6B, TrackEntry = 0xAE, TrackNumber = 0xD7, TrackType = 0x83,
        Cues = 0x1C53BB6B, CuePoint = 0xBB, CueTime = 0xB3, CueTrackPositions = 0xB7, CueTrack = 0xF7, CueClusterPosition = 0xF1,
        CueRelativePosition = 0xF0, CueDuration = 0xB2, Cluster = 0x1F43B675, Void = 0xEC,
        Chapters = 0x1043A770, Attachments = 0x1941A469, Tags = 0x1254C367;

    /// <summary>The top-level elements ffmpeg writes, each with a CRC-32 first.</summary>
    static readonly HashSet<uint> CrcParts = new() { SeekHead, Info, Tracks, Chapters, Attachments, Tags, Cluster, Cues };

    /// <summary>
    /// Checks the CRC-32 that ffmpeg writes first in every top-level element (each cluster of picture and sound, the index,
    /// the tracks…), reading the whole file once: how many were checked, and where the first that doesn't match starts (-1:
    /// none). Null when it isn't Matroska as ffmpeg writes it: it can't be walked to its end (a size unknown, cut off, bytes
    /// after it), or a part is one ffmpeg doesn't write or has no CRC. A CRC covers its part's data, not its ID: a cluster
    /// whose ID changed would pass as some other part, and players skip what they don't know without a word.
    /// </summary>
    public static (int Checked, long Bad)? CheckCrcs(string path, CancellationToken ct = default)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            if (Header(f, 0) is not { Id: Ebml } ebml || Header(f, ebml.Data + ebml.Size) is not { Id: Segment } seg || seg.Size < 0) return null;
            long end = seg.Data + seg.Size;
            if (end != f.Length) return null;
            var buf = new byte[8 << 20];
            int count = 0;
            for (long p = seg.Data; p < end;)
            {
                ct.ThrowIfCancellationRequested();
                PauseGate.Current?.WaitAsync(ct).GetAwaiter().GetResult(); // a paused job reads nothing
                if (Header(f, p) is not { } h || h.Size < 0 || h.Data + h.Size > end) return null;
                if (h.Id != Void)
                {
                    if (!CrcParts.Contains(h.Id) || h.Size < 6) return null;
                    if (h.Size > buf.Length) buf = new byte[h.Size <= 1 << 30 ? h.Size : throw new InvalidDataException("Matroska element of absurd size")];
                    f.Position = h.Data;
                    f.ReadExactly(buf, 0, (int)h.Size);
                    if (buf[0] != 0xBF || buf[1] != 0x84) return null; // CRC-32, 4 bytes, little-endian, of what follows it
                    if (Crc(buf.AsSpan(6, (int)h.Size - 6)) != BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(2, 4))) return (count, p);
                    count++;
                }
                p = h.Data + h.Size;
            }
            return count > 0 ? (count, -1) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    static readonly uint[] CrcTable = MakeCrcTable();

    static uint[] MakeCrcTable()
    {
        var t = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        for (int s = 1; s < 8; s++)
            for (int i = 0; i < 256; i++) t[s * 256 + i] = (t[(s - 1) * 256 + i] >> 8) ^ t[t[(s - 1) * 256 + i] & 0xFF];
        return t;
    }

    /// <summary>The CRC-32 of zlib and Matroska (IEEE 802.3, reflected), eight bytes a step.</summary>
    internal static uint Crc(ReadOnlySpan<byte> data)
    {
        var t = CrcTable;
        uint c = 0xFFFFFFFF;
        int i = 0;
        for (; i + 8 <= data.Length; i += 8)
        {
            uint a = c ^ BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4)), b = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
            c = t[7 * 256 + (a & 0xFF)] ^ t[6 * 256 + ((a >> 8) & 0xFF)] ^ t[5 * 256 + ((a >> 16) & 0xFF)] ^ t[4 * 256 + (a >> 24)] ^
                t[3 * 256 + (b & 0xFF)] ^ t[2 * 256 + ((b >> 8) & 0xFF)] ^ t[256 + ((b >> 16) & 0xFF)] ^ t[b >> 24];
        }
        for (; i < data.Length; i++) c = t[(c ^ data[i]) & 0xFF] ^ (c >> 8);
        return ~c;
    }

    /// <summary>
    /// How far, at most, a subtitle block is written after the picture that comes before it in the file, in seconds (0: all
    /// in place, or no subtitles); null when the file can't tell (not Matroska, no index, not readable).
    /// </summary>
    public static double? SubtitlesBehind(string path)
    {
        if (ReadIndex(path) is not { } x) return null;
        var (scale, tracks, pictures, blocks) = x;
        if (tracks == 0) return 0;
        if (pictures.Count == 0) return null;
        pictures.Sort();
        var furthest = new ulong[pictures.Count]; // the picture's furthest time up to each keyframe's place
        for (int i = 0; i < pictures.Count; i++) furthest[i] = Math.Max(i > 0 ? furthest[i - 1] : 0, pictures[i].Time);
        double worst = 0;
        foreach (var b in blocks)
        {
            int lo = 0, hi = pictures.Count - 1, before = -1; // the last keyframe before the block in the file
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if ((pictures[mid].Cluster, pictures[mid].At).CompareTo((b.Cluster, b.At)) < 0) { before = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (before >= 0 && furthest[before] > b.Time) worst = Math.Max(worst, (furthest[before] - b.Time) * scale / 1e9);
        }
        return worst;
    }

    /// <summary>
    /// <see cref="Overlap"/> of all the file's subtitle tracks together, from its index; null when it can't tell (not
    /// Matroska, no index, no lengths in it).
    /// </summary>
    public static double? SubtitleOverlap(string path)
    {
        if (ReadIndex(path) is not { } x) return null;
        if (x.Tracks == 0) return 0;
        // ffmpeg and mkvmerge write a block's length in the index whenever it has one (picture subtitles have none).
        if (x.Blocks.All(b => b.Length is null)) return null;
        return Overlap(x.Blocks.Select(b => (b.Time * x.Scale / 1e9, (b.Time + (b.Length ?? 0)) * x.Scale / 1e9)));
    }

    /// <summary>
    /// How far, at most, a line starts before a line ahead of it (in time) has ended, in seconds. ffmpeg reads a subtitle
    /// track on its own only up to the end of the line it last passed on, so a line under a longer one comes that late.
    /// </summary>
    public static double Overlap(IEnumerable<(double Start, double End)> lines)
    {
        double furthest = double.NegativeInfinity, over = 0;
        foreach (var g in lines.GroupBy(l => l.Start).OrderBy(g => g.Key))
        {
            double end = g.Max(l => l.End);
            // Lines that start together come in an order of ffmpeg's: one may wait for the longest.
            over = Math.Max(over, Math.Max(furthest, g.Count() > 1 ? end : double.NegativeInfinity) - g.Key);
            furthest = Math.Max(furthest, end);
        }
        return over;
    }

    /// <summary>
    /// The index's time scale, how many subtitle tracks there are, and every video keyframe and subtitle block (cluster,
    /// place in it, time, length) it lists.
    /// </summary>
    static (double Scale, int Tracks, List<(ulong Cluster, ulong At, ulong Time)> Pictures, List<(ulong Cluster, ulong At, ulong Time, ulong? Length)> Blocks)? ReadIndex(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
            if (Header(f, 0) is not { Id: Ebml } ebml || Header(f, ebml.Data + ebml.Size) is not { Id: Segment } seg) return null;
            long start = seg.Data, end = seg.Size < 0 ? f.Length : Math.Min(f.Length, start + seg.Size);

            // Where the parts are: the SeekHead says (first in the segment, as ffmpeg and mkvmerge write it); else walked to.
            var at = new Dictionary<uint, long>();
            if (Header(f, start) is { Id: SeekHead } sh)
            {
                var b = Read(f, sh);
                foreach (var (id, x, y) in Children(b, 0, b.Length))
                {
                    if (id != Seek) continue;
                    uint which = 0;
                    long? where = null;
                    foreach (var (cid, p, q) in Children(b, x, y))
                        if (cid == SeekId) which = (uint)UInt(b, p, q);
                        else if (cid == SeekPosition) where = start + (long)UInt(b, p, q);
                    if (where is long w) at.TryAdd(which, w);
                }
            }
            if (!at.ContainsKey(Tracks) || !at.ContainsKey(Cues))
                for (long p = start; p < end;)
                {
                    if (Header(f, p) is not { } h || h.Size < 0) break;
                    at.TryAdd(h.Id, p);
                    p = h.Data + h.Size;
                }
            if (!at.TryGetValue(Tracks, out var tp) || Header(f, tp) is not { Id: Tracks } te) return null;

            double scale = 1_000_000;
            if (at.TryGetValue(Info, out var ip) && Header(f, ip) is { Id: Info } ie)
            {
                var b = Read(f, ie);
                foreach (var (id, x, y) in Children(b, 0, b.Length))
                    if (id == TimestampScale) scale = UInt(b, x, y);
            }
            var video = new HashSet<ulong>();
            var subs = new HashSet<ulong>();
            var tb = Read(f, te);
            foreach (var (id, x, y) in Children(tb, 0, tb.Length))
            {
                if (id != TrackEntry) continue;
                ulong number = 0, type = 0;
                foreach (var (cid, p, q) in Children(tb, x, y))
                    if (cid == TrackNumber) number = UInt(tb, p, q);
                    else if (cid == TrackType) type = UInt(tb, p, q);
                if (type == 1) video.Add(number);
                else if (type == 0x11) subs.Add(number);
            }
            // (cluster, place in it, time) of every keyframe, and of every subtitle block with its length.
            var pictures = new List<(ulong Cluster, ulong At, ulong Time)>();
            var blocks = new List<(ulong Cluster, ulong At, ulong Time, ulong? Length)>();
            if (subs.Count == 0) return (scale, 0, pictures, blocks);
            if (!at.TryGetValue(Cues, out var cp) || Header(f, cp) is not { Id: Cues } ce) return null;
            var cb = Read(f, ce);
            foreach (var (id, x, y) in Children(cb, 0, cb.Length))
            {
                if (id != CuePoint) continue;
                ulong time = 0;
                var where = new List<(ulong Track, ulong Cluster, ulong At, ulong? Length)>();
                foreach (var (cid, p, q) in Children(cb, x, y))
                    if (cid == CueTime) time = UInt(cb, p, q);
                    else if (cid == CueTrackPositions)
                    {
                        ulong track = 0, cluster = 0, rel = 0;
                        ulong? length = null;
                        foreach (var (kid, r, s) in Children(cb, p, q))
                            if (kid == CueTrack) track = UInt(cb, r, s);
                            else if (kid == CueClusterPosition) cluster = UInt(cb, r, s);
                            else if (kid == CueRelativePosition) rel = UInt(cb, r, s);
                            else if (kid == CueDuration) length = UInt(cb, r, s);
                        where.Add((track, cluster, rel, length));
                    }
                foreach (var (track, cluster, rel, length) in where)
                    if (video.Contains(track)) pictures.Add((cluster, rel, time));
                    else if (subs.Contains(track)) blocks.Add((cluster, rel, time, length));
            }
            return (scale, subs.Count, pictures, blocks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    readonly record struct El(uint Id, long Size, long Data);

    static El? Header(FileStream f, long pos)
    {
        if (pos < 0 || pos >= f.Length) return null;
        Span<byte> b = stackalloc byte[12];
        f.Position = pos;
        int n = f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false);
        int il = n > 0 ? Len(b[0]) : 9;
        if (il > 4 || il >= n) return null;
        uint id = 0;
        for (int i = 0; i < il; i++) id = id << 8 | b[i];
        int sl = Len(b[il]);
        if (sl > 8 || il + sl > n) return null;
        long size = b[il] & (0xFF >> sl);
        bool unknown = size == 0xFF >> sl;
        for (int i = 1; i < sl; i++)
        {
            size = size << 8 | b[il + i];
            unknown &= b[il + i] == 0xFF;
        }
        return new El(id, unknown ? -1 : size, pos + il + sl);
    }

    /// <summary>How many bytes an EBML number takes, from its first byte (9: not valid).</summary>
    static int Len(byte first) => BitOperations.LeadingZeroCount((uint)first) - 23;

    static byte[] Read(FileStream f, El e)
    {
        if (e.Size < 0 || e.Size > 256 << 20) throw new InvalidDataException("Matroska element of unknown or absurd size");
        var b = new byte[e.Size];
        f.Position = e.Data;
        f.ReadExactly(b);
        return b;
    }

    /// <summary>The elements in b[start..end): id, where its data starts, where it ends.</summary>
    static List<(uint Id, int Start, int End)> Children(byte[] b, int start, int end)
    {
        var list = new List<(uint, int, int)>();
        for (int i = start; i < end;)
        {
            int il = Len(b[i]);
            if (il > 4 || i + il >= end) break;
            uint id = 0;
            for (int k = 0; k < il; k++) id = id << 8 | b[i + k];
            i += il;
            int sl = Len(b[i]);
            if (sl > 8 || i + sl > end) break;
            long size = b[i] & (0xFF >> sl);
            for (int k = 1; k < sl; k++) size = size << 8 | b[i + k];
            i += sl;
            if (size > end - i) break; // cut off: what's whole before it is all there is
            list.Add((id, i, i + (int)size));
            i += (int)size;
        }
        return list;
    }

    static ulong UInt(byte[] b, int start, int end)
    {
        ulong v = 0;
        for (int i = start; i < end && i < start + 8; i++) v = v << 8 | b[i];
        return v;
    }
}
