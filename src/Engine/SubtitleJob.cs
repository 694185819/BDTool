using System.IO;

namespace BDTool.Engine;

internal static class SubtitleJob
{
    internal static (string Profile, string Brightness) Profile(StreamEntry? video)
    {
        if (video == null) return ("bluray", "235");
        bool hdr = video.DynamicRangeType is 1 or 2 || video.HdrPlus;
        return (video.RawFormat == 8 || hdr ? "uhd" : "bluray", hdr ? "140" : "235");
    }

    internal static bool Fits(int w, int h, int vw, int vh) =>
        (w == vw && h == vh) || (w == 1920 && h == 1080 && vw == 3840 && vh == 2160);

    internal static string CreateOutput(string input) =>
        Path.Combine(Directory.CreateTempSubdirectory("bdtool-sub-").FullName,
            Path.GetFileNameWithoutExtension(input) + ".sup");

    internal static bool Accept(int code, string path)
    {
        if (code != 0 || !File.Exists(path)) return false;
        var s = SupFile.Load(path);
        return s.Valid && s.EndsCleanly && s.Height > 0 && s.Warnings.Count == 0;
    }

    internal static void Clean(string path)
    {
        try { File.Delete(path); Directory.Delete(Path.GetDirectoryName(path)!); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
