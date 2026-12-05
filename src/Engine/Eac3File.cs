using System.IO;

namespace BDTool.Engine;

/// <summary>E-AC-3 帧解析：按同步字切帧，读 fscod / numblkscod 推算时长。</summary>
public sealed class Eac3File
{
    public List<Ac3Frame> Frames { get; } = new();
    public int SampleRate { get; private set; } = 48000;
    public int Channels { get; private set; } = 6;
    public int BitrateKbps { get; private set; }
    public int SamplesPerFrame { get; private set; } = 1536;

    public double DurationSeconds => Frames.Count * SamplesPerFrame / (double)SampleRate;

    public static Eac3File Load(string path)
    {
        var f = new Eac3File();
        var b = File.ReadAllBytes(path);
        int p = 0;
        var sizes = new List<(long Off, int Size)>();

        while (p + 8 <= b.Length)
        {
            if (b[p] != 0x0B || b[p + 1] != 0x77) { p++; continue; }

            // frmsiz 是 11 位（strmtyp 2 bit + substreamid 3 bit + frmsiz 11 bit，见 ETSI TS 102 366 / FFmpeg ac3_parser）：
            // 取 b[p+2] 的低 3 位（旧实现只取 2 位，>= 512 字节的帧会算错长度、按错误步长切帧）。
            int frmsiz = ((b[p + 2] & 0x07) << 8) | b[p + 3];
            int frameBytes = (frmsiz + 1) * 2;
            if (p + frameBytes > b.Length) break;

            int fscod = (b[p + 4] >> 6) & 0x03;
            int numblkscod = (b[p + 4] >> 4) & 0x03;
            int acmod = (b[p + 4] >> 1) & 0x07;
            int lfeon = b[p + 4] & 0x01;
            int bsid = (b[p + 5] >> 3) & 0x1F;

            if (bsid <= 10) { p += 2; continue; }   // 这是 AC-3，不是 E-AC-3

            int blocks = numblkscod switch { 0 => 1, 1 => 2, 2 => 3, _ => 6 };
            int samples = 256 * blocks;
            int sr = fscod switch { 0 => 48000, 1 => 44100, 2 => 32000, _ => 48000 };

            int ch = acmod switch
            {
                0 => 2, 1 => 1, 2 => 2, 3 => 3, 4 => 3, 5 => 4, 6 => 4, 7 => 5, _ => 2
            };
            if (lfeon != 0) ch++;

            f.SampleRate = sr;
            f.Channels = ch;
            f.SamplesPerFrame = samples;
            sizes.Add((p, frameBytes));
            p += frameBytes;
        }

        f.Frames.AddRange(sizes.Select(s => new Ac3Frame { Offset = s.Off, Size = s.Size }));
        if (f.Frames.Count > 0 && f.DurationSeconds > 0)
            f.BitrateKbps = (int)Math.Round(f.Frames.Sum(x => x.Size) * 8.0 / f.DurationSeconds / 1000);
        return f;
    }

    public static bool LooksLikeEac3(string path)
    {
        using var fs = File.OpenRead(path);
        var head = new byte[8];
        if (fs.Read(head, 0, 8) < 8) return false;
        if (head[0] != 0x0B || head[1] != 0x77) return false;
        int bsid = (head[5] >> 3) & 0x1F;
        return bsid > 10;
    }
}
