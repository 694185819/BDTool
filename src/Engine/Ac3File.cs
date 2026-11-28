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
                f.Channels = acmod switch
                {
                    0 => 2, 1 => 1, 2 => 2, 3 => 3, 4 => 3, 5 => 4, 6 => 4, 7 => 5, _ => 2
                };
                f.BitrateKbps = (int)Math.Round(size * 8.0 / (1536.0 / f.SampleRate) / 1000);
            }

            f.Frames.Add(new Ac3Frame { Offset = p, Size = size });
            p += size;
            n++;
        }

        if (f.Frames.Count == 0) throw new InvalidDataException("没有解析到 AC-3 帧");
        return f;
    }
}
