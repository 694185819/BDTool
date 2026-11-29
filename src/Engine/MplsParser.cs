using System.IO;
using System.Text;

namespace BDTool.Engine;

public sealed class StreamEntry
{
    public int Index { get; set; }
    public ushort Pid { get; set; }
    public byte StreamType { get; set; }
    public byte CodingType { get; set; }
    public string Kind { get; set; } = "";
    public string Codec { get; set; } = "";
    public string Language { get; set; } = "";
    public string Attributes { get; set; } = "";
    public int RawFormat { get; set; }
    public int RawRate { get; set; }
    public int DynamicRangeType { get; set; } = -1;
    public bool HdrPlus { get; set; }
    /// <summary>界面上勾选“删除”。</summary>
    public bool Marked { get; set; }

    public string PidText => $"0x{Pid:X4}";
    public string TypeText => $"0x{CodingType:X2}";

    public static string LanguageName(string code) => code switch
    {
        "zho" or "chi" or "zh" => "中文",
        "jpn" or "ja" => "日语",
        "eng" or "en" => "英语",
        "kor" or "ko" => "韩语",
        "fra" or "fre" or "fr" => "法语",
        "deu" or "ger" or "de" => "德语",
        "spa" or "es" => "西语",
        "ita" or "it" => "意语",
        "rus" or "ru" => "俄语",
        "por" or "pt" => "葡语",
        "tha" or "th" => "泰语",
        "und" => "未定义",
        _ => ""
    };
}

public sealed class PlayItem
{
    public string Clip { get; set; } = "";
    public string Codec { get; set; } = "";
    public int ConnectionCondition { get; set; }
    public bool MultiAngle { get; set; }
    /// <summary>角度数（is_multi_angle=0 时为 1；多角度盘的 PI 为 2..N）。</summary>
    public int AngleCount { get; set; } = 1;
    /// <summary>该 PI 是否多角度（角度 2..N 的 clip 与角度 0 不同，注入/删流会让 STN 与各角度 clip 不一致）。</summary>
    public bool IsMultiAngle => MultiAngle && AngleCount > 1;
    public long InTime { get; set; }
    public long OutTime { get; set; }
    public List<StreamEntry> Streams { get; } = new();

    public double DurationSeconds => (OutTime - InTime) / 45000.0;

    public string DurationText
    {
        get
        {
            var t = TimeSpan.FromSeconds(DurationSeconds);
            return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";
        }
    }

    public string Header =>
        $"{Clip}.m2ts   {Codec}   连接条件={ConnectionCondition}   时长 {DurationText}   轨道 {Streams.Count} 条";
}

public sealed class Playlist
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string Version { get; set; } = "";
    public int SubPathCount { get; set; }
    public List<PlayItem> PlayItems { get; } = new();
    public List<string> Warnings { get; } = new();

    public double DurationSeconds => PlayItems.Sum(p => p.DurationSeconds);

    public string DurationText
    {
        get
        {
            var t = TimeSpan.FromSeconds(DurationSeconds);
            return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";
        }
    }

    public string TreeNodeText => $"{Name}   {DurationText}   {PlayItems.Count} PI";
}

public static class MplsParser
{
    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
    private static string Asc(byte[] b, int o, int n) => Encoding.ASCII.GetString(b, o, n);

    public static Playlist Parse(string path)
    {
        var b = File.ReadAllBytes(path);
        if (b.Length < 60 || Asc(b, 0, 4) != "MPLS")
            throw new InvalidDataException("不是合法的 MPLS 文件（缺少 MPLS 标记）");

        var pl = new Playlist
        {
            Name = Path.GetFileName(path),
            FullPath = path,
            Version = Asc(b, 4, 4),
        };

        int start = BE32(b, 8);
        if (start <= 0 || start + 10 > b.Length)
            throw new InvalidDataException("MPLS 播放列表段偏移异常");

        int nPi = BE16(b, start + 6);
        pl.SubPathCount = BE16(b, start + 8);

        int p = start + 10;
        for (int i = 0; i < nPi; i++)
        {
            if (p + 34 > b.Length) { pl.Warnings.Add($"PI#{i + 1} 越界，已跳过"); break; }

            int len = BE16(b, p);
            int end = p + 2 + len;
            if (end > b.Length || len < 18) { pl.Warnings.Add($"PI#{i + 1} 长度非法 ({len})，已跳过"); break; }

            var pi = new PlayItem
            {
                Clip = Asc(b, p + 2, 5),
                Codec = Asc(b, p + 7, 4),
            };

            int flags = BE16(b, p + 11);
            pi.MultiAngle = (flags & 0x10) != 0;
            pi.ConnectionCondition = flags & 0x0F;

            pi.InTime = (uint)BE32(b, p + 14) & 0x3FFFFFFF;
            pi.OutTime = (uint)BE32(b, p + 18) & 0x3FFFFFFF;

            // p+22..p+29  UO_mask_table
            // p+30        random_access_flag(1) + reserved(7)
            // p+31        still_mode(8)
            // p+32..33    still_time(16)
            int q = p + 34;

            if (pi.MultiAngle)
            {
                if (q + 2 > end)
                    throw new InvalidDataException($"PI#{i + 1} 的 angle 块越界（偏移 {q} / PI 终点 {end}）");
                int angleCount = b[q];
                q += 1;              // angle_count
                q += 1;              // is_different_audio / is_seamless_angle / reserved
                if (angleCount < 1 || q + (angleCount - 1) * 10 > end)
                    throw new InvalidDataException(
                        $"PI#{i + 1} 的 angle 块长度非法（angle_count={angleCount}，偏移 {q} / PI 终点 {end}）");
                q += (angleCount - 1) * 10;   // 每个角度: clip(5)+codec(4)+stc_id(1)
                pi.AngleCount = angleCount;
                pl.Warnings.Add($"PI#{i + 1} 含 {angleCount} 个角度（多角度盘：注入/删流会让 STN 与各角度 clip 不一致，工具将拒绝执行）");
            }

            try { ParseStn(b, q, end, pi, pl); }
            catch (Exception ex) { pl.Warnings.Add($"PI#{i + 1} STN 解析失败：{ex.Message}"); }

            pl.PlayItems.Add(pi);
            p = end;
        }

        if (pl.PlayItems.Count == 0)
            pl.Warnings.Add("没有解析到任何 PlayItem");

        return pl;
    }

    /// <summary>返回播放列表里所有多角度 PI（PI 序号从 0 起 + 角度数）。空 = 全部单角度。</summary>
    public static List<(int Index, int AngleCount)> MultiAnglePlayItems(Playlist pl)
    {
        var list = new List<(int, int)>();
        for (int i = 0; i < pl.PlayItems.Count; i++)
            if (pl.PlayItems[i].IsMultiAngle) list.Add((i, pl.PlayItems[i].AngleCount));
        return list;
    }

    private static void ParseStn(byte[] b, int q, int piEnd, PlayItem pi, Playlist pl)
    {
        if (q + 16 > piEnd) { pl.Warnings.Add($"PI {pi.Clip} 的 STN 位置越界"); return; }

        int stnLen = BE16(b, q);
        int stnEnd = q + 2 + stnLen;

        int p = q + 4; // length(2) + reserved(2)
        int nVideo = b[p];
        int nAudio = b[p + 1];
        int nPg = b[p + 2];
        int nIg = b[p + 3];
        int nSecAudio = b[p + 4];
        int nSecVideo = b[p + 5];
        int nPipPg = b[p + 6];
        int nDv = b[p + 7];
        p += 12; // 8 个计数 + 4 字节保留

        p = ReadStreams(b, p, nVideo, "主视频", pi);
        p = ReadStreams(b, p, nAudio, "主音轨", pi);
        p = ReadStreams(b, p, nPg + nPipPg, nPipPg > 0 ? "字幕/PIP" : "字幕", pi);
        p = ReadStreams(b, p, nIg, "菜单", pi);

        for (int i = 0; i < nSecAudio; i++) { p = ReadOne(b, p, "次音轨", pi); p = SkipSecondaryRefs(b, p); }
        for (int i = 0; i < nSecVideo; i++)
        {
            p = ReadOne(b, p, "次视频", pi);
            p = SkipSecondaryRefs(b, p);
            p = SkipSecondaryRefs(b, p);
        }

        p = ReadStreams(b, p, nDv, "DV 增强层", pi);

        if (p != stnEnd)
            pl.Warnings.Add($"PI {pi.Clip} 的 STN 终点 {p} 与声明 {stnEnd} 不一致");
    }

    private static int SkipSecondaryRefs(byte[] b, int p)
    {
        int n = b[p];
        p += 2; // count + reserved
        p += n;
        if (n % 2 == 1) p += 1;
        return p;
    }

    private static int ReadStreams(byte[] b, int p, int count, string kind, PlayItem pi)
    {
        for (int i = 0; i < count; i++) p = ReadOne(b, p, kind, pi);
        return p;
    }

    private static int ReadOne(byte[] b, int p, string kind, PlayItem pi)
    {
        int entryLen = b[p];
        int body = p + 1;

        byte streamType = b[body];
        ushort pid = 0;
        switch (streamType)
        {
            case 1: pid = (ushort)BE16(b, body + 1); break;
            case 2: pid = (ushort)BE16(b, body + 3); break;
            case 3:
            case 4: pid = (ushort)BE16(b, body + 2); break;
        }

        int attrLenPos = body + entryLen;
        int attrLen = b[attrLenPos];
        int attr = attrLenPos + 1;

        var e = new StreamEntry
        {
            Index = pi.Streams.Count + 1,
            Pid = pid,
            StreamType = streamType,
            CodingType = b[attr],
            Kind = kind,
        };

        Decode(b, attr, attrLen, e);
        pi.Streams.Add(e);

        return attr + attrLen;
    }

    private static void Decode(byte[] b, int a, int len, StreamEntry e)
    {
        switch (e.CodingType)
        {
            case 0x01: e.Codec = "MPEG-1 Video"; break;
            case 0x02: e.Codec = "MPEG-2 Video"; DecodeVideo(b, a, len, e); break;
            case 0x1B: e.Codec = "H.264 / AVC"; DecodeVideo(b, a, len, e); break;
            case 0x20: e.Codec = "MVC"; DecodeVideo(b, a, len, e); break;
            case 0x24: e.Codec = "HEVC / H.265"; DecodeVideo(b, a, len, e); break;
            case 0xEA: e.Codec = "VC-1"; DecodeVideo(b, a, len, e); break;

            case 0x03: e.Codec = "MPEG-1 Audio"; DecodeAudio(b, a, len, e); break;
            case 0x04: e.Codec = "MPEG-2 Audio"; DecodeAudio(b, a, len, e); break;
            case 0x80: e.Codec = "LPCM"; DecodeAudio(b, a, len, e); break;
            case 0x81: e.Codec = "AC-3"; DecodeAudio(b, a, len, e); break;
            case 0x82: e.Codec = "DTS"; DecodeAudio(b, a, len, e); break;
            case 0x83: e.Codec = "TrueHD"; DecodeAudio(b, a, len, e); break;
            case 0x84: e.Codec = "E-AC-3"; DecodeAudio(b, a, len, e); break;
            case 0x85: e.Codec = "DTS-HD HRA"; DecodeAudio(b, a, len, e); break;
            case 0x86: e.Codec = "DTS-HD MA"; DecodeAudio(b, a, len, e); break;
            case 0xA1: e.Codec = "E-AC-3 (次)"; DecodeAudio(b, a, len, e); break;
            case 0xA2: e.Codec = "DTS-HD (次)"; DecodeAudio(b, a, len, e); break;

            case 0x90: e.Codec = "PGS 字幕"; DecodeLang(b, a, len, e, 0); break;
            case 0x91: e.Codec = "IG 菜单"; DecodeLang(b, a, len, e, 0); break;
            case 0x92: e.Codec = "文字字幕"; DecodeLang(b, a, len, e, 1); break;

            default:
                e.Codec = $"未知 (0x{e.CodingType:X2})";
                DecodeLang(b, a, len, e, 0);
                break;
        }
    }

    private static void DecodeVideo(byte[] b, int a, int len, StreamEntry e)
    {
        if (len < 2) return;
        int fmt = b[a + 1] >> 4;
        int rate = b[a + 1] & 0x0F;
        e.RawFormat = fmt;
        e.RawRate = rate;

        string fmtName = fmt switch
        {
            1 => "480i", 2 => "576i", 3 => "480p", 4 => "1080i",
            5 => "720p", 6 => "1080p", 8 => "2160p", _ => $"fmt{fmt}"
        };
        string rateName = rate switch
        {
            1 => "23.976", 2 => "24", 3 => "25", 4 => "29.97",
            6 => "50", 7 => "59.94", _ => $"rate{rate}"
        };
        e.Attributes = $"{fmtName} / {rateName} fps";

        if (e.CodingType == 0x24 && len >= 4)
        {
            e.DynamicRangeType = b[a + 2] >> 4;
            int colorSpace = b[a + 2] & 0x0F;
            int flags = b[a + 3];
            e.HdrPlus = (flags & 0x40) != 0;

            var dr = e.DynamicRangeType switch
            {
                0 => "SDR",
                1 => "HDR10",
                2 => "Dolby Vision",
                _ => $"DR{e.DynamicRangeType}"
            };
            var cs = colorSpace switch { 0 => "BT.709", 1 => "BT.601", 2 => "BT.2020", _ => $"CS{colorSpace}" };
            e.Attributes += $" · {dr} · {cs}" + (e.HdrPlus ? " · HDR10+" : "");
        }
    }

    private static void DecodeAudio(byte[] b, int a, int len, StreamEntry e)
    {
        if (len < 1) return;
        int fmt = b[a + 1] >> 4;
        int rate = b[a + 1] & 0x0F;
        e.RawFormat = fmt;
        e.RawRate = rate;

        string ch = fmt switch
        {
            1 => "单声道", 2 => "双声道", 3 => "立体声",
            4 => "3.0", 5 => "3.1", 6 => "多声道", 7 => "4.0",
            8 => "5.0", 9 => "5.1", _ => $"ch{fmt}"
        };
        string rateName = rate switch
        {
            1 => "48 kHz", 2 => "96 kHz", 3 => "192 kHz",
            4 => "48/96 kHz", 5 => "48/192 kHz", _ => $"rate{rate}"
        };

        if (len >= 4)
        {
            e.Language = Encoding.ASCII.GetString(b, a + 2, 3);
            var ln = StreamEntry.LanguageName(e.Language);
            e.Attributes = $"{ch} / {rateName}" + (ln.Length > 0 ? $" / {ln}" : "");
        }
        else
        {
            e.Attributes = $"{ch} / {rateName}";
        }
    }

    private static void DecodeLang(byte[] b, int a, int len, StreamEntry e, int offset)
    {
        if (len < offset + 3) return;
        e.Language = Encoding.ASCII.GetString(b, a + 1 + offset, 3);
        var n = StreamEntry.LanguageName(e.Language);
        if (n.Length > 0) e.Attributes = n;
    }
}
