namespace Any2Hevc;

/// <summary>
/// Tells "4K" that is an upscale of 1080p (or a 2K master) from real 4K the way getnative does: every picture row is
/// fitted exactly (least squares) as an upscale from a smaller width with a common scaling kernel. An upscale fits its
/// source width with its kernel almost perfectly and every other width clearly worse, so the leftover dips there; real
/// 4K fits no width better than its neighbours. Round trips can't tell them apart: real 4K films lose as little through
/// 1080p as fakes do (VMAF 99.5-100 on The Dark Knight Rises, Dune, Tenet), because film detail that fine is faint.
/// </summary>
public static class FakeUhd
{
    /// <summary>The leftover at the source width over the best other width's, at or below which it's an upscale.
    /// Clean upscales measured 0.04-0.06; real 4K films 1.02-1.37, and fakes made from them 0.76-1.14 (their
    /// compression noise hides the fit), so those are kept as 4K: never shrink what can't be proven upscaled.</summary>
    public const double MaxDip = 0.15;

    /// <summary>The best other width's leftover (10-bit units²) below which nothing near 1080p is measurable (soft or
    /// flat pictures, most film clips measured: 0.1-4): then it can't be told, and it stays 4K.</summary>
    public const double MinDetail = 1.0;

    sealed record Kernel(string Name, Func<double, double> Weight, int Support);

    static double Cubic(double x, double b, double c)
    {
        x = Math.Abs(x);
        return x < 1 ? ((12 - 9 * b - 6 * c) * x * x * x + (-18 + 12 * b + 6 * c) * x * x + (6 - 2 * b)) / 6
             : x < 2 ? ((-b - 6 * c) * x * x * x + (6 * b + 30 * c) * x * x + (-12 * b - 48 * c) * x + (8 * b + 24 * c)) / 6
             : 0;
    }

    static double Sinc(double x) => x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);

    static double Spline36(double x)
    {
        x = Math.Abs(x);
        return x < 1 ? ((13 / 11.0 * x - 453 / 209.0) * x - 3 / 209.0) * x + 1
             : x < 2 ? ((-6 / 11.0 * (x - 1) + 270 / 209.0) * (x - 1) - 156 / 209.0) * (x - 1)
             : x < 3 ? ((1 / 11.0 * (x - 2) - 45 / 209.0) * (x - 2) + 26 / 209.0) * (x - 2)
             : 0;
    }

    static readonly Kernel[] Kernels =
    {
        new("bilinear", x => Math.Max(0, 1 - Math.Abs(x)), 1),
        new("Catmull-Rom", x => Cubic(x, 0, 0.5), 2),
        new("bicubic", x => Cubic(x, 0, 0.6), 2), // ffmpeg's
        new("Mitchell", x => Cubic(x, 1 / 3.0, 1 / 3.0), 2),
        new("Lanczos", x => Math.Abs(x) < 3 ? Sinc(x) * Sinc(x / 3) : 0, 3),
        new("Spline36", Spline36, 3),
    };

    /// <param name="Dip">The leftover at the best source width over the best other width's.</param>
    /// <param name="Detail">The best other width's leftover (10-bit units²).</param>
    public sealed record Fit(double Dip, double Detail, int Width, string Kernel)
    {
        public bool IsUpscale => Detail >= MinDetail && Dip <= MaxDip;
    }

    /// <summary>How well the rows (luma, 10-bit units, all the same width) fit as an upscale from half their width
    /// (1080p) or a 2K master, against the neighbouring widths.</summary>
    public static Fit Measure(IReadOnlyList<float[]> rows)
    {
        int full = rows[0].Length;
        int Scaled(int w) => (int)Math.Round(w * full / 3840.0);
        var widths = new[] { 1760, 1840, 1920, 2000, 2048, 2100, 2200 }.Select(Scaled).ToArray();
        var combos = Kernels.SelectMany(k => widths.Select(w => (k, w))).ToArray();
        var left = new double[combos.Length];
        Parallel.For(0, combos.Length, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            i => left[i] = Leftover(rows, full, combos[i].w, combos[i].k));

        Fit? best = null;
        for (int k = 0; k < Kernels.Length; k++)
            foreach (var source in new[] { Scaled(1920), Scaled(2048) })
            {
                double at = 0, others = double.MaxValue;
                for (int i = 0; i < widths.Length; i++)
                {
                    double e = left[k * widths.Length + i];
                    if (widths[i] == source) at = e;
                    else if (Math.Abs(widths[i] - source) >= Scaled(80)) others = Math.Min(others, e);
                }
                var fit = new Fit(at / Math.Max(others, 1e-9), others, source, Kernels[k].Name);
                if (best is null || fit.Dip < best.Dip) best = fit;
            }
        return best!;
    }

    /// <summary>Mean squared leftover of the rows fitted as upscales from width <paramref name="w"/>.</summary>
    static double Leftover(IReadOnlyList<float[]> rows, int full, int w, Kernel k)
    {
        // The upscale: output pixel i is a weighted sum of `taps` source pixels (centres aligned, edges repeated).
        int taps = 2 * k.Support, band = taps - 1;
        var col = new int[full * taps];
        var wt = new double[full * taps];
        for (int i = 0; i < full; i++)
        {
            double at = (i + 0.5) * w / full - 0.5, sum = 0;
            int first = (int)Math.Floor(at) - k.Support + 1;
            for (int t = 0; t < taps; t++)
            {
                col[i * taps + t] = Math.Clamp(first + t, 0, w - 1);
                sum += wt[i * taps + t] = k.Weight(at - (first + t));
            }
            for (int t = 0; t < taps; t++) wt[i * taps + t] /= sum;
        }

        // The normal equations' matrix (upscale transposed times itself) is banded: a[j, d] = A[j, j + d].
        var a = new double[w, band + 1];
        for (int i = 0; i < full; i++)
            for (int t = 0; t < taps; t++)
                for (int u = 0; u < taps; u++)
                {
                    int j1 = col[i * taps + t], j2 = col[i * taps + u];
                    if (j2 >= j1) a[j1, j2 - j1] += wt[i * taps + t] * wt[i * taps + u];
                }
        // Its Cholesky factor, lower and banded: l[j, d] = L[j, j - d].
        var l = new double[w, band + 1];
        for (int j = 0; j < w; j++)
            for (int i = Math.Max(0, j - band); i <= j; i++)
            {
                double s = a[i, j - i];
                for (int m = Math.Max(0, j - band); m < i; m++) s -= l[j, j - m] * l[i, i - m];
                if (i == j) l[j, 0] = Math.Sqrt(Math.Max(s, 1e-12));
                else l[j, j - i] = s / l[i, 0];
            }

        double err = 0;
        var x = new double[w];
        foreach (var y in rows)
        {
            Array.Clear(x);
            for (int i = 0; i < full; i++)
                for (int t = 0; t < taps; t++) x[col[i * taps + t]] += wt[i * taps + t] * y[i];
            for (int j = 0; j < w; j++) // L z = Uᵀy
            {
                double s = x[j];
                for (int m = Math.Max(0, j - band); m < j; m++) s -= l[j, j - m] * x[m];
                x[j] = s / l[j, 0];
            }
            for (int j = w - 1; j >= 0; j--) // Lᵀ x = z
            {
                double s = x[j];
                for (int m = j + 1; m <= Math.Min(w - 1, j + band); m++) s -= l[m, m - j] * x[m];
                x[j] = s / l[j, 0];
            }
            for (int i = 0; i < full; i++)
            {
                double v = 0;
                for (int t = 0; t < taps; t++) v += wt[i * taps + t] * x[col[i * taps + t]];
                err += (y[i] - v) * (y[i] - v);
            }
        }
        return err / ((double)rows.Count * full);
    }
}
