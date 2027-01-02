using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>解析 .sup（PGS）文件：分辨率、帧率、时长、段计数。</summary>
public sealed class SupFile
{
    public string Path { get; init; } = "";
    public int Width { get; private set; }
    public int Height { get; private set; }
    public double FrameRate { get; private set; }
    public long FirstPts { get; private set; } = -1;
    public long LastPts { get; private set; } = -1;
    public int SegmentCount { get; private set; }
    public List<string> Warnings { get; } = new();
    internal bool EndsCleanly { get; private set; }
    public bool Valid { get; private set; }

    public double DurationSeconds => FirstPts < 0 ? 0 : (LastPts - FirstPts) / 90000.0;

    public string ResolutionText => Width > 0 ? $"{Width}×{Height}" : "?";
    public string FrameRateText => FrameRate > 0 ? $"{FrameRate:0.###}" : "?";

    public static SupFile Load(string path)
    {
        var s = new SupFile { Path = path };
        try { s.Parse(); }
        catch (Exception ex) { s.Warnings.Add("解析失败：" + ex.Message); }
        return s;
    }

    private void Parse()
    {
        var b = File.ReadAllBytes(Path);
        if (b.Length < 13) { Warnings.Add("文件过短"); return; }

        int p = 0;
        while (p + 13 <= b.Length)
        {
            if (b[p] != 0x50 || b[p + 1] != 0x47)
            {
                Warnings.Add($"偏移 {p} 处不是 PG 标记，已停止");
                break;
            }

            long pts = ((long)b[p + 2] << 24) | ((long)b[p + 3] << 16) | ((long)b[p + 4] << 8) | b[p + 5];
            byte type = b[p + 10];
            int size = (b[p + 11] << 8) | b[p + 12];
            int data = p + 13;

            if (data + size > b.Length) { Warnings.Add($"末段长度越界（{size}）"); break; }

            if (FirstPts < 0) FirstPts = pts;
            LastPts = pts;
            SegmentCount++;

            if (type == 0x16 && size >= 5 && Width == 0)
            {
                Width = (b[data] << 8) | b[data + 1];
                Height = (b[data + 2] << 8) | b[data + 3];
                int fr = b[data + 4] >> 4;
                FrameRate = fr switch
                {
                    1 => 23.976, 2 => 24.0, 3 => 25.0, 4 => 29.97,
                    6 => 50.0, 7 => 59.94, _ => 0
                };
            }

            p = data + size;
            EndsCleanly = p == b.Length && type == 0x80 && size == 0;
        }

        Valid = Width > 0 && SegmentCount > 0;
        if (!Valid) Warnings.Add("没有找到有效的 PCS 段（可能不是 PGS 字幕）");
    }
}
