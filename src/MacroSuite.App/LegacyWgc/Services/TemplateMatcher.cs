using System.IO;
using OpenCvSharp;

namespace DMO.VisualMacro.Services;

public sealed record MatchResult(bool Matched,double Score);

public static class TemplateMatcher
{
    private sealed record CachedTemplate(Mat Image, long Length, DateTime LastWriteUtc, DateTime LastAccessUtc);
    private const int MaxCachedTemplates = 9;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, CachedTemplate> Cache = new(StringComparer.OrdinalIgnoreCase);

    // OpenCV's filename-based ImRead crosses a native string-marshalling boundary.
    // Read through .NET first so Unicode paths (including Thai Windows usernames/folders) work.
    private static Mat LoadImage(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return Cv2.ImDecode(bytes, ImreadModes.Color);
    }

    public static void ValidateTemplate(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"ไม่พบไฟล์ Template {label}", path);
        using var image = LoadImage(path);
        if (image.Empty()) throw new InvalidDataException($"ไฟล์ Template {label} เปิดอ่านไม่ได้หรือไม่ใช่ภาพที่รองรับ: {path}");
        if (image.Cols < 6 || image.Rows < 6)
            throw new InvalidDataException($"Template {label} เล็กเกินไป (ขั้นต่ำ 6x6 px)");
    }

    private static Mat GetTemplate(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("ไม่พบไฟล์ Template", fullPath);
        lock (CacheLock)
        {
            if (Cache.TryGetValue(fullPath, out var cached) &&
                cached.Length == info.Length && cached.LastWriteUtc == info.LastWriteTimeUtc)
            {
                Cache[fullPath] = cached with { LastAccessUtc = DateTime.UtcNow };
                return cached.Image;
            }
            var loaded = LoadImage(fullPath);
            if (loaded.Empty()) { loaded.Dispose(); throw new InvalidDataException($"เปิดอ่าน Template ไม่ได้: {fullPath}"); }
            if (Cache.TryGetValue(fullPath, out cached)) cached.Image.Dispose();
            Cache[fullPath] = new CachedTemplate(loaded, info.Length, info.LastWriteTimeUtc, DateTime.UtcNow);
            while (Cache.Count > MaxCachedTemplates)
            {
                var victim = Cache.Where(x => !x.Key.Equals(fullPath, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x.Value.LastAccessUtc).FirstOrDefault();
                if (victim.Value is null) break;
                victim.Value.Image.Dispose();
                Cache.Remove(victim.Key);
            }
            return loaded;
        }
    }

    public static MatchResult Match(Mat frame,string path,double threshold)
    {
        if (frame.Empty() || string.IsNullOrWhiteSpace(path)) return new(false,0);
        var template = GetTemplate(path);
        if (template.Rows > frame.Rows || template.Cols > frame.Cols) return new(false,0);
        using var result = new Mat();
        Cv2.MatchTemplate(frame,template,result,TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(result,out _,out double max,out _,out _);
        if (double.IsNaN(max) || double.IsInfinity(max)) return new(false,0);
        return new(max>=threshold,max);
    }

    public static void ClearCache()
    {
        lock (CacheLock)
        {
            foreach (var item in Cache.Values) item.Image.Dispose();
            Cache.Clear();
        }
    }
}