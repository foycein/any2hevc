using Xunit;

namespace Any2Hevc.Tests;

public class FakeUhdTests
{
    static readonly Random Rng = new(7);

    /// <summary>Rows of random detail (10-bit units), smoothed a little like a camera picture.</summary>
    static float[] Detail(int width)
    {
        var raw = Enumerable.Range(0, width).Select(_ => 200 + Rng.NextDouble() * 600).ToArray();
        return Enumerable.Range(0, width).Select(i => (float)((raw[Math.Max(0, i - 1)] + 2 * raw[i] + raw[Math.Min(width - 1, i + 1)]) / 4)).ToArray();
    }

    /// <summary>Catmull-Rom upscale, centres aligned, edges repeated.</summary>
    static float[] Upscale(float[] src, int width)
    {
        static double K(double x) { x = Math.Abs(x); return x < 1 ? 1.5 * x * x * x - 2.5 * x * x + 1 : x < 2 ? -0.5 * x * x * x + 2.5 * x * x - 4 * x + 2 : 0; }
        var o = new float[width];
        for (int i = 0; i < width; i++)
        {
            double x = (i + 0.5) * src.Length / width - 0.5, v = 0, sum = 0;
            for (int j = (int)Math.Floor(x) - 1; j <= (int)Math.Floor(x) + 2; j++)
            {
                double w = K(x - j);
                v += w * src[Math.Clamp(j, 0, src.Length - 1)];
                sum += w;
            }
            o[i] = (float)(v / sum);
        }
        return o;
    }

    [Fact]
    public void UpscaledRows_FitTheirSourceWidth_RealRowsDont()
    {
        var fake = FakeUhd.Measure(Enumerable.Range(0, 24).Select(_ => Upscale(Detail(1920), 3840)).ToList());
        Assert.True(fake.IsUpscale, $"{fake}");
        Assert.Equal(1920, fake.Width);

        var twoK = FakeUhd.Measure(Enumerable.Range(0, 24).Select(_ => Upscale(Detail(2048), 3840)).ToList());
        Assert.True(twoK.IsUpscale, $"{twoK}");
        Assert.Equal(2048, twoK.Width);

        var real = FakeUhd.Measure(Enumerable.Range(0, 24).Select(_ => Detail(3840)).ToList());
        Assert.False(real.IsUpscale, $"{real}");
    }

    [Fact]
    public void ATooSoftOrNoisyUpscale_CantBeTold_AndStays4K()
    {
        // Soft: real 4K whose finest detail is far below what a wrong width could fit (like every film measured).
        var soft = FakeUhd.Measure(Enumerable.Range(0, 24).Select(_ => Upscale(Detail(960), 3840)).ToList());
        Assert.False(soft.IsUpscale, $"{soft}");
        // Flat: nothing to measure at all.
        var flat = FakeUhd.Measure(Enumerable.Range(0, 8).Select(_ => Enumerable.Repeat(512f, 3840).ToArray()).ToList());
        Assert.False(flat.IsUpscale, $"{flat}");
        // An upscale with noise added after it (grain, compression) no longer fits exactly.
        var noisy = FakeUhd.Measure(Enumerable.Range(0, 24).Select(_ => Upscale(Detail(1920), 3840).Select(v => v + (float)(Rng.NextDouble() * 60 - 30)).ToArray()).ToList());
        Assert.False(noisy.IsUpscale, $"{noisy}");
    }
}
