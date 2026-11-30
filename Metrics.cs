using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DmoDiag;

internal sealed class Metrics
{
    public double BlackRatio, MeanLuma, StdDev, EdgeDensity;
    public int UniqueColors;
    public List<string> Failures = new();
    public bool Valid => Failures.Count == 0;

    public static Metrics Analyze(Bitmap bmp)
    {
        var m = new Metrics();
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            byte[] buf = new byte[stride * bmp.Height];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);

            long n = 0, black = 0, edges = 0, edgeSamples = 0;
            double sum = 0, sumSq = 0;
            var uniq = new HashSet<int>();

            for (int y = 0; y < bmp.Height; y++)
            {
                int row = y * stride;
                for (int x = 0; x < bmp.Width; x++)
                {
                    int i = row + (x * 4);
                    byte b = buf[i], g = buf[i + 1], r = buf[i + 2];
                    double luma = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
                    n++; sum += luma; sumSq += luma * luma;
                    if (luma < 8) black++;
                    if ((x & 3) == 0 && (y & 3) == 0) uniq.Add((r << 16) | (g << 8) | b);
                    if (x > 0 && y > 0 && (x & 1) == 0 && (y & 1) == 0)
                    {
                        int j = i - 4, k = i - stride;
                        int gx = Math.Abs(r - buf[j + 2]) + Math.Abs(g - buf[j + 1]) + Math.Abs(b - buf[j]);
                        int gy = Math.Abs(r - buf[k + 2]) + Math.Abs(g - buf[k + 1]) + Math.Abs(b - buf[k]);
                        edgeSamples++;
                        if (gx + gy > 60) edges++;
                    }
                }
            }

            double mean = sum / n;
            double varc = (sumSq / n) - (mean * mean);
            m.MeanLuma = mean;
            m.StdDev = varc > 0 ? Math.Sqrt(varc) : 0;
            m.BlackRatio = black / (double)n;
            m.UniqueColors = uniq.Count;
            m.EdgeDensity = edgeSamples > 0 ? edges / (double)edgeSamples : 0;
        }
        finally { bmp.UnlockBits(data); }

        if (m.BlackRatio >= 0.90) m.Failures.Add("blackRatio " + m.BlackRatio.ToString("P1") + " >= 90% (black/empty frame)");
        if (m.StdDev <= 12) m.Failures.Add("stdDev " + m.StdDev.ToString("F1") + " <= 12 (no contrast)");
        if (m.UniqueColors <= 200) m.Failures.Add("uniqueColors " + m.UniqueColors + " <= 200 (suspiciously flat)");
        if (m.EdgeDensity <= 0.010) m.Failures.Add("edgeDensity " + m.EdgeDensity.ToString("P2") + " <= 1% (no detail for template matching)");
        return m;
    }
}