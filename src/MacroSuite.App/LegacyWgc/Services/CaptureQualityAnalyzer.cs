using OpenCvSharp;

namespace DMO.VisualMacro.Services;

/// <summary>Fast CPU-side frame sanity checks. Scores are diagnostic, not proof of semantic correctness.</summary>
public sealed record CaptureQualityReport(
    bool IsUsable, double Score, double MeanLuma, double StdDevLuma,
    double BlackPixelRatio, double EdgeDensity, double Sharpness,
    string Status, string Detail);

public static class CaptureQualityAnalyzer
{
    public static CaptureQualityReport Analyze(Mat frame)
    {
        if (frame is null || frame.Empty() || frame.Width < 32 || frame.Height < 32)
            return new(false, 0, 0, 0, 1, 0, 0, "INVALID", "เฟรมว่างหรือมีขนาดเล็กเกินไป");

        using var gray = new Mat();
        if (frame.Channels() == 1) frame.CopyTo(gray);
        else if (frame.Channels() == 4) Cv2.CvtColor(frame, gray, ColorConversionCodes.BGRA2GRAY);
        else Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);

        // Downsample for bounded CPU cost on high-resolution game windows.
        using var sample = new Mat();
        double scale = Math.Min(1.0, 640.0 / Math.Max(gray.Width, gray.Height));
        if (scale < 1.0) Cv2.Resize(gray, sample, new Size(Math.Max(1, (int)(gray.Width * scale)), Math.Max(1, (int)(gray.Height * scale))), 0, 0, InterpolationFlags.Area);
        else gray.CopyTo(sample);

        Cv2.MeanStdDev(sample, out var mean, out var std);
        double meanLuma = mean.Val0, stdDev = std.Val0;
        using var blackMask = new Mat();
        Cv2.Threshold(sample, blackMask, 5, 255, ThresholdTypes.BinaryInv);
        double blackRatio = Cv2.CountNonZero(blackMask) / (double)(sample.Rows * sample.Cols);
        using var edges = new Mat();
        Cv2.Canny(sample, edges, 60, 140);
        double edgeDensity = Cv2.CountNonZero(edges) / (double)(sample.Rows * sample.Cols);
        using var laplacian = new Mat();
        Cv2.Laplacian(sample, laplacian, MatType.CV_64F);
        Cv2.MeanStdDev(laplacian, out _, out var lapStd);
        double sharpness = lapStd.Val0;

        bool nearlyBlack = meanLuma < 3.0 || blackRatio > 0.985;
        bool nearlyUniform = stdDev < 1.15 && edgeDensity < 0.0008;
        bool usable = !nearlyBlack && !nearlyUniform;

        // A transparent weighted score: texture/contrast + edges + focus, penalized for black frames.
        double contrastScore = Math.Clamp(stdDev / 42.0, 0, 1) * 45;
        double edgeScore = Math.Clamp(edgeDensity / 0.08, 0, 1) * 20;
        double focusScore = Math.Clamp(sharpness / 18.0, 0, 1) * 20;
        double blackPenalty = Math.Clamp(blackRatio / 0.98, 0, 1) * 45;
        double score = Math.Clamp(contrastScore + edgeScore + focusScore + 15 - blackPenalty, 0, 100);
        string status = nearlyBlack ? "BLACK FRAME" : nearlyUniform ? "LOW INFORMATION" : score < 18 ? "LOW QUALITY" : "USABLE";
        string detail = $"Quality {score:F1}/100 · Luma μ={meanLuma:F1} σ={stdDev:F1} · Black={blackRatio:P1} · Edges={edgeDensity:P2} · Sharpness={sharpness:F1}";
        return new(usable, score, meanLuma, stdDev, blackRatio, edgeDensity, sharpness, status, detail);
    }
}

/// <summary>Tracks repeated frames for diagnostics without rejecting legitimate static scenes.</summary>
public sealed class CaptureFrameHistory
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (ulong Hash, int Repeats)> _history = new(StringComparer.OrdinalIgnoreCase);

    public (bool Repeated, int Consecutive) Observe(string providerId, Mat frame)
    {
        ulong hash = ComputeHash(frame);
        lock (_gate)
        {
            int repeats = _history.TryGetValue(providerId, out var old) && old.Hash == hash ? old.Repeats + 1 : 0;
            _history[providerId] = (hash, repeats);
            return (repeats > 0, repeats);
        }
    }

    private static ulong ComputeHash(Mat frame)
    {
        using var gray = new Mat();
        if (frame.Channels() == 1) frame.CopyTo(gray);
        else Cv2.CvtColor(frame, gray, frame.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        using var tiny = new Mat();
        Cv2.Resize(gray, tiny, new Size(16, 16), 0, 0, InterpolationFlags.Area);
        ulong hash = 1469598103934665603UL;
        for (int y = 0; y < tiny.Rows; y++)
            for (int x = 0; x < tiny.Cols; x++)
                hash = (hash ^ tiny.At<byte>(y, x)) * 1099511628211UL;
        return hash;
    }
}
