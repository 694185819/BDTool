using System.IO;

namespace BDTool.Engine;

/// <summary>
/// clip 内 PTS（90kHz）与 ATS（27MHz，30 位）的时间轴对齐量。
/// <para>
/// 多数盘的 ATS ≈ PTS×300（两者只差不到一秒的相位），<c>M2tsSplicer</c> 现有的插入排期
/// <c>Due = (PTS + delay + basePts)×300</c> 直接与源 ATS 比较就能对齐。
/// 但部分盘的 clip 内 PTS 基准很大（实测：天官赐福 上巻 DISC1 clip 00007，
/// 首视频 PES PTS = 378,000,000，首包 ATS = 631,682,280），<c>PTS×300</c> 与源 ATS
/// 之间整整差了 105 个 ATS 回绕周期（2^30 tick ≈ 39.8 s）——所有字幕的 Due 都落在源 ATS
/// 之后，于是一个字幕段也插不进去（该盘实测 7853 段全部丢弃）。
/// </para>
/// <para>
/// 这里测出「首个视频 PES 的 (ATS, PTS)」这对锚点，换算成排期位移 <see cref="DueShiftPts"/>：
/// 调用方把它传给 <c>M2tsSplicer.Splice(..., dueShiftPts)</c>，只影响“什么时候插入”，
/// 不影响写进 PGS PES 的 PTS（仍是 clip 内绝对 PTS，播放器按它显示）。
/// 同一回绕周期内（|差| ≤ 0.5 个周期）位移恒为 0，保证原本正常的盘输出逐字节不变。
/// </para>
/// </summary>
public sealed class ClipPtAlignment
{
    /// <summary>ATS 是 30 位计数器（27 MHz，回绕周期 2^30 tick ≈ 39.8 s）。</summary>
    private const long WrapTick = 1L << 30;

    /// <summary>90 kHz PTS → 27 MHz ATS。</summary>
    private const long PtcToAts = 300;

    /// <summary>与 <see cref="M2tsProbe.FirstPesPts"/> 一致的探测上限。</summary>
    private const int MaxScanPackets = 400_000;

    /// <summary>是否成功读到首个视频 PES 的 PTS/ATS。</summary>
    public bool Probed;

    /// <summary>实际命中的视频 PID。</summary>
    public ushort VideoPid;

    /// <summary>首个视频 PES 的 PTS（90 kHz）。</summary>
    public long FirstPesPts = -1;

    /// <summary>该 PES 起始包的 ATS（27 MHz，30 位原值）。</summary>
    public long FirstPesAts = -1;

    /// <summary><c>ATS - PTS×300</c>（27 MHz tick，可能跨任意个 2^30 回绕）。</summary>
    public long AtsMinusPtsAts;

    /// <summary>ATS 与 PTS×300 是否不在同一个回绕周期（|差| &gt; 0.5 个周期）。</summary>
    public bool EpochMismatch;

    /// <summary>需要加到插入排期（Due）上的 90 kHz 位移；0 = 与历史行为完全一致。</summary>
    public long DueShiftPts;

    /// <summary>给人看的实测说明（写进报告）。</summary>
    public string Text = "";

    /// <summary>
    /// 探测 clip 的时间轴对齐量。
    /// </summary>
    /// <param name="m2tsPath">clip 的 m2ts 路径（只读）。</param>
    /// <param name="videoPids">
    /// 视频 PID（主视频 / DV 增强层）。命不中时自动退回按 PES stream_id 0xE0~0xEF 识别；
    /// 不传则直接自动识别。
    /// </param>
    /// <returns>探测失败（没有视频流 / 文件不存在 / 读失败）时回退为位移 0，并在 <see cref="Text"/> 里说明。</returns>
    public static ClipPtAlignment Compute(string m2tsPath, params ushort[] videoPids)
    {
        var a = new ClipPtAlignment();
        var pids = (videoPids ?? Array.Empty<ushort>()).Where(p => p != 0).Distinct().ToArray();

        if (string.IsNullOrWhiteSpace(m2tsPath) || !File.Exists(m2tsPath))
        {
            a.Text = "clip 文件不存在，排期位移退回 0";
            return a;
        }

        try
        {
            // 先按指定 PID 找；命不中（3D 从属视图 / 播放列表 PID 与 clip 实际 PID 不一致）再自动识别。
            if (pids.Length == 0 || !TryProbe(m2tsPath, pids, a) || !a.Probed)
                TryProbe(m2tsPath, Array.Empty<ushort>(), a);
        }
        catch (Exception ex)
        {
            a.Probed = false;
            a.Text = "探测时间轴对齐失败（" + ex.Message + "），排期位移退回 0";
            return a;
        }

        if (!a.Probed)
        {
            a.DueShiftPts = 0;
            a.Text = $"扫描 {MaxScanPackets:N0} 包未找到视频 PES PTS（clip 可能没有视频流），排期位移退回 0";
            return a;
        }

        a.AtsMinusPtsAts = a.FirstPesAts - a.FirstPesPts * PtcToAts;
        a.EpochMismatch = a.AtsMinusPtsAts > WrapTick / 2 || a.AtsMinusPtsAts < -(WrapTick / 2);
        if (a.EpochMismatch)
        {
            // 需要 Due 加上 (ATS - PTS×300)：Due 是用 PTS×300 算的，落在外一个 ATS 回绕周期里。
            a.DueShiftPts = (long)Math.Round(a.AtsMinusPtsAts / (double)PtcToAts, MidpointRounding.AwayFromZero);
            long epochs = (long)Math.Round(a.AtsMinusPtsAts / (double)WrapTick, MidpointRounding.AwayFromZero);
            a.Text = $"首视频 PES 0x{a.VideoPid:X4} PTS {a.FirstPesPts:N0} / ATS {a.FirstPesAts:N0}"
                   + $"（差 {a.AtsMinusPtsAts:N0}，跨 {epochs:+0;-0;0} 个 ATS 回绕周期 → 排期位移 {a.DueShiftPts:N0}）";
        }
        else
        {
            a.DueShiftPts = 0;
            a.Text = $"首视频 PES 0x{a.VideoPid:X4} PTS {a.FirstPesPts:N0} / ATS {a.FirstPesAts:N0}"
                   + $"（差 {a.AtsMinusPtsAts:N0}，同一回绕周期 → 排期位移 0）";
        }
        return a;
    }

    /// <summary>
    /// 从头扫 clip，找指定 PID（空 = 任意 PID，按 stream_id 认视频）的第一个带 PTS 的 PES 起始包，
    /// 把 (PTS, ATS) 写进 <paramref name="a"/> 并置 <see cref="Probed"/>。
    /// </summary>
    private static bool TryProbe(string m2tsPath, ushort[] filter, ClipPtAlignment a)
    {
        using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var rec = new byte[192];
        for (int i = 0; i < MaxScanPackets; i++)
        {
            if (fs.Read(rec, 0, 192) != 192) break;
            if (rec[4] != 0x47) continue;                       // 同步字节（192 字节记录 = 4 字节 ATS + 188 字节 TS）

            int afc = (rec[7] >> 4) & 0x03;
            if (afc == 0) continue;                             // 无负载
            if ((rec[5] & 0x40) == 0) continue;                 // 非 PES 起始包

            ushort pid = (ushort)(((rec[5] & 0x1F) << 8) | rec[6]);
            if (filter.Length > 0 && !filter.Contains(pid)) continue;

            int start = afc == 3 ? 9 + rec[8] : 8;
            if (start + 14 > 192) continue;
            if (rec[start] != 0x00 || rec[start + 1] != 0x00 || rec[start + 2] != 0x01) continue;

            byte streamId = rec[start + 3];
            // 自动识别时按 stream_id 找视频 PES（0xE0~0xEF；音频 0xBD/0xC0/0xFD、PSI 都不是）
            if (filter.Length == 0 && (streamId < 0xE0 || streamId > 0xEF)) continue;

            if ((rec[start + 7] & 0x80) == 0) continue;         // 无 PTS

            a.FirstPesPts = ((long)(rec[start + 9] & 0x0E) << 29)
                          | ((long)rec[start + 10] << 22)
                          | ((long)(rec[start + 11] & 0xFE) << 14)
                          | ((long)rec[start + 12] << 7)
                          | ((long)(rec[start + 13] & 0xFE) >> 1);
            a.FirstPesAts = ((long)(rec[0] & 0x3F) << 24) | ((long)rec[1] << 16) | ((long)rec[2] << 8) | rec[3];
            a.VideoPid = pid;
            a.Probed = true;
            return true;
        }
        return false;
    }
}
