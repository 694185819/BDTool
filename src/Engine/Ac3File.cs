using System.IO;

namespace BDTool.Engine;

public sealed class Ac3Frame
{
    public long Offset { get; init; }
    public int Size { get; init; }
}

public sealed class Ac3File
{
    public List<Ac3Frame> Frames { get; } = new();
    public int SampleRate { get; private set; } = 48000;
    public int Channels { get; private set; }
    public int BitrateKbps { get; private set; }

    public double FrameDuration => 1536.0 / SampleRate;
    public double DurationSeconds => Frames.Count * FrameDuration;

    private static readonly int[] Tab48 =
    {
        64,64,80,80,96,96,112,112,128,128,160,160,192,192,224,224,256,256,
        320,320,384,384,448,448,512,512,640,640,768,768,896,896,
        1024,1024,1152,1152,1280,1280
    };

    private static readonly int[] Tab44 =
    {
        69,70,87,88,104,105,121,122,139,140,174,175,208,209,243,244,278,279,
        348,349,417,418,487,488,557,558,696,697,835,836,975,976,
        1114,1115,1253,1254,1393,1394
    };

    private static readonly int[] Tab32 =
    {
        96,96,120,120,144,144,168,168,192,192,240,240,288,288,336,336,384,384,
        480,480,576,576,672,672,768,768,960,960,1152,1152,1344,1344,
        1536,1536,1728,1728,1920,1920
    };

    public static Ac3File Load(string path)
    {
        var data = File.ReadAllBytes(path);
        var f = new Ac3File();
        int p = 0;
        int n = 0;

        while (p + 8 <= data.Length)
        {
            if (data[p] != 0x0B || data[p + 1] != 0x77) { p++; continue; }

            int fscod = data[p + 4] >> 6;
            int frmsizecod = data[p + 4] & 0x3F;
            int bsid = data[p + 5] >> 3;

            if (bsid > 10) throw new InvalidDataException("不是 AC-3（bsid > 10，可能是 E-AC-3）");
            if (frmsizecod > 37) { p++; continue; }

            int[] tab = fscod switch { 0 => Tab48, 1 => Tab44, 2 => Tab32, _ => Tab48 };
            int size = tab[frmsizecod] * 2;
            if (size <= 0 || p + size > data.Length) break;

            if (n == 0)
            {
                f.SampleRate = fscod switch { 0 => 48000, 1 => 44100, 2 => 32000, _ => 48000 };
                int acmod = (data[p + 6] >> 5) & 0x07;
                f.Channels = ChannelsOf(acmod, data[p + 6]);
                f.BitrateKbps = (int)Math.Round(size * 8.0 / (1536.0 / f.SampleRate) / 1000);
            }

            f.Frames.Add(new Ac3Frame { Offset = p, Size = size });
            p += size;
            n++;
        }

        if (f.Frames.Count == 0) throw new InvalidDataException("没有解析到 AC-3 帧");
        return f;
    }

    /// <summary>
    /// 流式解析（不把整个文件读进内存）：几百 MB 的 AC-3 伴轨注入 / --mkac3 校验用。
    /// 语义与 <see cref="Load"/> 一致；窗口 4 MB，跨窗口的帧从帧起点重新读。
    /// </summary>
    public static Ac3File LoadStreaming(string path)
    {
        const int WindowSize = 4 << 20;
        const int MaxFrameBytes = 8192;      // 32 kHz / 640 kbps 最坏 3840 字节，留一倍余量

        var f = new Ac3File();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        long len = fs.Length;
        var buf = new byte[WindowSize];
        long bufStart = -1;
        int bufLen = 0;
        long p = 0;

        while (p + 8 <= len)
        {
            if (p < bufStart || p + 8 > bufStart + bufLen)
            {
                bufStart = p;
                bufLen = ReadAt(fs, p, buf, WindowSize);
                if (bufLen < 8) break;
            }
            // 保证一整个帧都在窗口内（帧跨窗口时从帧起点重读）
            if (p + MaxFrameBytes > bufStart + bufLen && p + MaxFrameBytes <= len)
            {
                bufStart = p;
                bufLen = ReadAt(fs, p, buf, WindowSize);
            }

            int i = (int)(p - bufStart);
            if (buf[i] != 0x0B || buf[i + 1] != 0x77) { p++; continue; }

            int fscod = buf[i + 4] >> 6;
            int frmsizecod = buf[i + 4] & 0x3F;
            int bsid = buf[i + 5] >> 3;

            if (bsid > 10) throw new InvalidDataException("不是 AC-3（bsid > 10，可能是 E-AC-3）");
            if (frmsizecod > 37) { p++; continue; }

            int[] tab = fscod switch { 0 => Tab48, 1 => Tab44, 2 => Tab32, _ => Tab48 };
            int size = tab[frmsizecod] * 2;
            if (size <= 0 || p + size > len) break;

            if (f.Frames.Count == 0)
            {
                f.SampleRate = fscod switch { 0 => 48000, 1 => 44100, 2 => 32000, _ => 48000 };
                int acmod = (buf[i + 6] >> 5) & 0x07;
                f.Channels = ChannelsOf(acmod, buf[i + 6]);
                f.BitrateKbps = (int)Math.Round(size * 8.0 / (1536.0 / f.SampleRate) / 1000);
            }

            f.Frames.Add(new Ac3Frame { Offset = p, Size = size });
            p += size;
        }

        if (f.Frames.Count == 0) throw new InvalidDataException("没有解析到 AC-3 帧");
        return f;
    }

    /// <summary>从 offset 起尽量读满 buf，返回实际读到的字节数。</summary>
    private static int ReadAt(FileStream fs, long offset, byte[] buf, int count)
    {
        fs.Position = offset;
        int total = 0;
        while (total < count)
        {
            int n = fs.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>
    /// AC-3 声道总数（含 LFE）：acmod 决定主声道数，lfeon 位于可选字段之后。
    /// 例：acmod=7（3/2）+ lfeon=1 = 6（5.1），与 ffprobe 的 channels 一致。
    /// </summary>
    private static int ChannelsOf(int acmod, byte byte6)
    {
        int main = acmod switch
        {
            0 => 2, 1 => 1, 2 => 2, 3 => 3, 4 => 3, 5 => 4, 6 => 4, 7 => 5, _ => 2
        };
        return main + (LfeOn(acmod, byte6) ? 1 : 0);
    }

    /// <summary>按 AC-3 BSI 顺序（acmod → cmixlev → surmixlev → dsurmod → lfeon）取 lfeon 位。</summary>
    private static bool LfeOn(int acmod, byte byte6)
    {
        int used = 3;                                    // acmod 占字节 6 的高 3 位
        if ((acmod & 1) != 0 && acmod != 1) used += 2;   // cmixlev
        if ((acmod & 4) != 0) used += 2;                 // surmixlev
        if (acmod == 2) used += 2;                       // dsurmod
        return used < 8 && ((byte6 >> (7 - used)) & 1) != 0;
    }
}
