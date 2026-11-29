using System.Security.Cryptography;
using System.Text;

namespace Any2Hevc;

/// <summary>
/// A still from a video for the dashboard, grabbed with ffmpeg a little way in (past logos) and cached in %TEMP%.
/// HDR frames are tone-mapped, or they'd look grey and washed out on an SDR window.
/// </summary>
static class Thumbnails
{
    static readonly string Dir = Path.Combine(Path.GetTempPath(), Tools.AppName, "thumbs");

    public static async Task<Image?> GetAsync(string path, MediaInfo m)
    {
        try
        {
            var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{path}|{m.Size}"))).ToLowerInvariant();
            var jpg = Path.Combine(Dir, key + ".jpg");
            if (!File.Exists(jpg))
            {
                Directory.CreateDirectory(Dir);
                var at = Math.Max(0, m.Duration * 0.15);
                bool dv = m.IsDolbyVisionOnly; // read plainly it's purple and green: libplacebo maps it and tone-maps in one go
                var vf = dv ? "libplacebo=apply_dolbyvision=1:tonemapping=bt.2390:colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=tv:format=yuv420p,scale=480:-2"
                    : m.IsHdr
                    ? "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p,scale=480:-2"
                    : "scale=480:-2";
                var tmp = jpg + ".tmp.jpg";
                var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error" };
                if (dv) args.AddRange(Encoders.VulkanFilterDevice);
                args.AddRange(new[] { "-ss", Tools.Str(at), "-i", path, "-map", $"0:{m.VideoIndex}", "-frames:v", "1", "-vf", vf, "-q:v", "4", tmp });
                var r = await Tools.RunAsync(Tools.FFmpeg!, args, CancellationToken.None, lowPriority: true);
                if (r.ExitCode != 0 || !File.Exists(tmp)) return null;
                File.Move(tmp, jpg, overwrite: true);
                Prune();
            }
            // Loaded from memory so the file isn't kept locked.
            return Image.FromStream(new MemoryStream(await File.ReadAllBytesAsync(jpg)));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Keeps the cache to the newest 300 stills.</summary>
    static void Prune()
    {
        try
        {
            foreach (var f in new DirectoryInfo(Dir).GetFiles("*.jpg").OrderByDescending(f => f.LastWriteTimeUtc).Skip(300))
                f.Delete();
        }
        catch { }
    }
}
