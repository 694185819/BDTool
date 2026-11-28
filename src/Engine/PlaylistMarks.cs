using System.Globalization;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>MPLS 的 PlayListMark 段中的一项（章节跳转点 / 链接点）。</summary>
public sealed class Mark
{
    /// <summary>mark_type：1 = 章节点（chapter），0 = 链接点（link point）。</summary>
    public int Type;

    /// <summary>ref_to_PlayItem_id：引用第几个 PlayItem（0 基）。</summary>
    public int PlayItemId;

    /// <summary>
    /// mark_time_stamp：MPLS 原生单位是 45kHz，与 PlayItem 的 in_time / out_time 同域
    /// （不是 PI 内偏移；PI 内偏移 = 本值 - in_time×2）。对外统一换算成 90kHz：本字段 = 原生 45kHz × 2。
    /// </summary>
    public long TimeTicks;

    /// <summary>entry_ES_PID：0xFFFF 表示不指向某个基本流（零售盘通例）。</summary>
    public ushort EsPid = PlaylistMarks.NoPid;

    /// <summary>duration：MPLS 原生 45kHz，对外统一换算成 90kHz（原生值 × 2）。</summary>
    public long Duration;

    public Mark Clone() => new()
    {
        Type = Type,
        PlayItemId = PlayItemId,
        TimeTicks = TimeTicks,
        EsPid = EsPid,
        Duration = Duration,
    };

    public override string ToString() =>
        $"type={Type} PI#{PlayItemId + 1} ts90k={TimeTicks} pid=0x{EsPid:X4} dur90k={Duration}";
}

/// <summary>MPLS 中 PlayListMark 段的只读解析结果（段偏移、长度、条目与警告）。</summary>
public sealed class MarkSection
{
    /// <summary>解析的文件路径。</summary>
    public string Path { get; set; } = "";

    /// <summary>PlayListMark 段起始（length 字段）在文件中的偏移；0 表示该 MPLS 没有 PlayListMark 段。</summary>
    public int Offset { get; set; }

    /// <summary>段 length 字段的值（不含 length 自身 4 字节；原生有效值 = 2 + 14×Count）。</summary>
    public int Length { get; set; }

    /// <summary>number_of_PlayList_marks。</summary>
    public int Count { get; set; }

    /// <summary>解析出的全部 mark（时间 / 时长已统一为 90kHz）。</summary>
    public List<Mark> Marks { get; } = new();

    /// <summary>非致命问题（段长与条目数不符、保留字节非 0 等）。</summary>
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// MPLS 的 PlayListMark（章节标记）段读写。
/// <para>
/// 实测布局（对两套零售/DIY 盘 30 个 MPLS 全量验证，offset 均以文件头 0 起）：
/// <code>
/// MPLS 头（40 字节）:
///   0   "MPLS"(4) | 4   版本(4)
///   8   PlayList_start_address(4)        ← 现有 MplsParser 从 8 读的也是这个
///   12  PlayListMark_start_address(4)    ← 本文件的 mark 段偏移
///   16  ExtensionData_start_address(4)   ← 0 = 没有扩展段
///   20..39 保留(20)
/// 40 起 AppInfoPlayList（长度在 40）→ 8 处地址指向 PlayList → 12 处指向 PlayListMark → 16 处指向 ExtensionData
///
/// PlayListMark 段:
///   +0   length(4)                        = 2 + 14×number_of_marks
///   +4   number_of_PlayList_marks(2)
///   +6   每项 14 字节，连续排列：
///          reserved(8) | mark_type(8) | ref_to_PlayItem_id(16) |
///          mark_time_stamp(32,45kHz) | entry_ES_PID(16) | duration(32,45kHz)
/// </code>
/// 注意：任务说明里的“头偏移 8=AppInfo、12=PlayList、16=PlayListMark”与实际不符，实测见上
/// （与现有 BdmvWriter 的 listPos=BE32(8)/markPos=BE32(12)/extPos=BE32(16) 一致）。
/// </para>
/// </summary>
public static class PlaylistMarks
{
    /// <summary>每项 mark 的字节数。</summary>
    public const int MarkBytes = 14;

    /// <summary>PlayListMark 段头：length(4) + number_of_PlayList_marks(2)。</summary>
    public const int SectionHeaderBytes = 6;

    /// <summary>“不指向具体基本流”的 entry_ES_PID 取值（零售盘通例）。</summary>
    public const ushort NoPid = 0xFFFF;

    /// <summary>MPLS 固定头长度：3 个段地址(12) + 版本等，共 40 字节。</summary>
    private const int MplsHeaderBytes = 40;

    /// <summary>90kHz ticks / 秒（与 PlaylistTimeline 一致）。</summary>
    public const long TicksPerSecond = 90000;

    /// <summary>45kHz 原生值 → 90kHz 的换算系数。</summary>
    private const long MplsToTickScale = 2;

    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
    private static long U32(byte[] b, int o) => (long)(uint)BE32(b, o);
    private static void W16(byte[] b, int o, int v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }
    private static void W32(byte[] b, int o, long v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    // ================================================================ 读取

    /// <summary>读取 MPLS 里的全部 PlayListMark（时间 / 时长为 90kHz；mark_type 非 0/1 时抛异常）。</summary>
    public static List<Mark> Read(string mplsPath) => ReadSection(mplsPath).Marks;

    /// <summary>
    /// 读取 PlayListMark 段的完整信息：段偏移 / 长度 / 条目数 / 全部 mark / 非致命警告。
    /// MPLS 没有该段（头偏移 12 处为 0）时返回空段（Offset=0、Count=0），不抛异常。
    /// </summary>
    public static MarkSection ReadSection(string mplsPath)
    {
        if (string.IsNullOrWhiteSpace(mplsPath))
            throw new InvalidDataException("读取 PlayListMark 失败：MPLS 路径为空");
        if (!File.Exists(mplsPath))
            throw new InvalidDataException($"读取 PlayListMark 失败：MPLS 文件不存在（{mplsPath}）");

        var b = File.ReadAllBytes(mplsPath);
        var sec = new MarkSection { Path = mplsPath };
        ParseMarks(b, mplsPath, sec);
        return sec;
    }

    /// <summary>从已读入的 MPLS 字节解析 PlayListMark（供内部复用与自检）。</summary>
    private static void ParseMarks(byte[] b, string path, MarkSection sec)
    {
        if (b.Length < MplsHeaderBytes || Encoding.ASCII.GetString(b, 0, 4) != "MPLS")
            throw new InvalidDataException("不是合法的 MPLS 文件（缺少 MPLS 标记或文件过短）");

        int listPos = BE32(b, 8);
        int markPos = BE32(b, 12);
        int extPos = BE32(b, 16);

        if (listPos <= 0 || listPos + 10 > b.Length)
            throw new InvalidDataException($"MPLS 的 PlayList 段偏移异常（{listPos}，文件 {b.Length} 字节）");

        sec.Offset = markPos;
        sec.Count = 0;
        sec.Length = 0;
        if (markPos == 0)
            return;   // 规范允许省略 PlayListMark 段（地址 0）

        if (markPos < MplsHeaderBytes || markPos + SectionHeaderBytes > b.Length)
            throw new InvalidDataException($"MPLS 的 PlayListMark 段偏移异常（{markPos}，文件 {b.Length} 字节）");

        int len = BE32(b, markPos);
        int count = BE16(b, markPos + 4);
        if (len < 0 || count < 0)
            throw new InvalidDataException($"PlayListMark 段的 length/count 非法（length={len}，count={count}）");
        long endL = (long)markPos + 4 + len;
        if (endL > b.Length)
            throw new InvalidDataException($"PlayListMark 段越界（起点 {markPos} + 4 + length {len} > 文件 {b.Length} 字节）");
        if (extPos != 0 && (extPos < MplsHeaderBytes || extPos > b.Length))
            throw new InvalidDataException($"MPLS 的 ExtensionData 段偏移异常（{extPos}）");

        sec.Length = len;
        sec.Count = count;

        int expected = 2 + MarkBytes * count;
        if (len < expected)
            throw new InvalidDataException(
                $"PlayListMark 段长度不足：length={len}，但 {count} 个 mark（每个 {MarkBytes} 字节）至少需要 {expected}");
        if (len != expected)
            sec.Warnings.Add($"PlayListMark 段 length={len} 与 2+{MarkBytes}×{count}={expected} 不一致（多出的字节按保留处理）");

        int p = markPos + SectionHeaderBytes;
        for (int i = 0; i < count; i++)
        {
            int q = p + i * MarkBytes;
            if (q + MarkBytes > endL)
                throw new InvalidDataException($"第 {i + 1} 个 mark 越界（偏移 {q}）");

            int reserved = b[q];
            int type = b[q + 1];
            if (type != 0 && type != 1)
                throw new InvalidDataException(
                    $"第 {i + 1} 个 mark 的 mark_type={type} 非法（只允许 0=链接点 / 1=章节点）");
            if (reserved != 0)
                sec.Warnings.Add($"第 {i + 1} 个 mark 的保留字节非 0（0x{reserved:X2}）");

            sec.Marks.Add(new Mark
            {
                Type = type,
                PlayItemId = BE16(b, q + 2),
                TimeTicks = U32(b, q + 4) * MplsToTickScale,
                EsPid = (ushort)BE16(b, q + 8),
                Duration = U32(b, q + 10) * MplsToTickScale,
            });
        }
    }

    // ================================================================ 写入

    /// <summary>
    /// 重写 MPLS 的 PlayListMark 段：数量与内容完全按 <paramref name="marks"/>，其余字节逐字节保留。
    /// 会同步更新 MPLS 头的 PlayListMark_start_address 与 ExtensionData_start_address（后续段前移/后移）。
    /// <para>mark 的时间/时长按 90kHz 传入；写入时除以 2 转回 MPLS 原生 45kHz（奇数会向下取偶并提示）。
    /// 输入顺序不要求升序：写前按 (PlayItemId, 时间) 稳定排序，保证段内顺序合法。</para>
    /// <para>写完立即自检：重读比对条目数与字段；再逐字节核对 PlayListMark 段之外的字节（允许变化的
    /// 只有头部两个地址字段，且按新值核对）。任一项不过抛 <see cref="InvalidDataException"/>。</para>
    /// </summary>
    /// <returns>一行结果摘要（mark 数 / 文件大小 / 段位置变化）。</returns>
    public static string Write(string srcMpls, string dstMpls, List<Mark> marks, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(srcMpls))
            throw new InvalidDataException("写出 PlayListMark 失败：源 MPLS 路径为空");
        if (string.IsNullOrWhiteSpace(dstMpls))
            throw new InvalidDataException("写出 PlayListMark 失败：输出 MPLS 路径为空");
        if (marks == null)
            throw new ArgumentNullException(nameof(marks));
        if (!File.Exists(srcMpls))
            throw new InvalidDataException($"写出 PlayListMark 失败：源 MPLS 不存在（{srcMpls}）");
        if (string.Equals(Path.GetFullPath(srcMpls), Path.GetFullPath(dstMpls), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("输出 MPLS 不能与源 MPLS 是同一个文件（请另存一份再操作，避免损坏源盘）");

        var src = File.ReadAllBytes(srcMpls);
        var srcSec = new MarkSection { Path = srcMpls };
        ParseMarks(src, srcMpls, srcSec);

        // ---- 1. 校验 / 规范化 / 排序 ----
        var norm = new List<Mark>(marks.Count);
        for (int i = 0; i < marks.Count; i++)
        {
            var m = marks[i] ?? throw new InvalidDataException($"第 {i + 1} 个 mark 为 null");
            var n = m.Clone();
            if (n.Type != 0 && n.Type != 1)
                throw new InvalidDataException($"第 {i + 1} 个 mark 的 mark_type={n.Type} 非法（只允许 0=链接点 / 1=章节点）");
            if (n.PlayItemId < 0)
                throw new InvalidDataException($"第 {i + 1} 个 mark 的 PlayItem 序号为负（{n.PlayItemId}）");
            if (n.TimeTicks < 0)
                throw new InvalidDataException($"第 {i + 1} 个 mark 的时间为负（{n.TimeTicks}）");
            if (n.Duration < 0)
                throw new InvalidDataException($"第 {i + 1} 个 mark 的时长为负（{n.Duration}）");
            if ((n.TimeTicks & 1) != 0)
            {
                log?.Invoke($"⚠ 第 {i + 1} 个 mark 的时间 {n.TimeTicks} tick 不是 45kHz 的整数倍，已取偶到 {n.TimeTicks - 1}");
                n.TimeTicks -= 1;
            }
            if ((n.Duration & 1) != 0)
            {
                log?.Invoke($"⚠ 第 {i + 1} 个 mark 的时长 {n.Duration} tick 不是 45kHz 的整数倍，已取偶到 {n.Duration - 1}");
                n.Duration -= 1;
            }
            if (n.TimeTicks / MplsToTickScale > uint.MaxValue)
                throw new InvalidDataException($"第 {i + 1} 个 mark 的时间 {n.TimeTicks} tick 超出 32 位 mark_time_stamp 范围");
            if (n.Duration / MplsToTickScale > uint.MaxValue)
                throw new InvalidDataException($"第 {i + 1} 个 mark 的时长 {n.Duration} tick 超出 32 位 duration 范围");
            norm.Add(n);
        }
        if (norm.Count > ushort.MaxValue)
            throw new InvalidDataException($"mark 数量 {norm.Count} 超过 16 位计数上限 {ushort.MaxValue}");

        bool sorted = true;
        for (int i = 1; i < norm.Count; i++)
        {
            if (norm[i].PlayItemId < norm[i - 1].PlayItemId
                || (norm[i].PlayItemId == norm[i - 1].PlayItemId && norm[i].TimeTicks < norm[i - 1].TimeTicks))
            {
                sorted = false;
                break;
            }
        }
        if (!sorted)
        {
            log?.Invoke("⚠ 传入的 mark 未按 (PlayItem, 时间) 升序，已排序后写入（段内顺序须升序）");
            norm = norm.OrderBy(m => m.PlayItemId).ThenBy(m => m.TimeTicks).ToList();
        }

        // ---- 2. 组装新的 PlayListMark 段 ----
        int bodyLen = 2 + MarkBytes * norm.Count;
        var section = new byte[4 + bodyLen];
        W32(section, 0, bodyLen);
        W16(section, 4, norm.Count);
        int p = SectionHeaderBytes;
        foreach (var m in norm)
        {
            section[p] = 0;                                   // reserved(8)
            section[p + 1] = (byte)m.Type;                    // mark_type(8)
            W16(section, p + 2, m.PlayItemId);                // ref_to_PlayItem_id(16)
            W32(section, p + 4, m.TimeTicks / MplsToTickScale);   // mark_time_stamp(32, 45kHz)
            W16(section, p + 8, m.EsPid);                     // entry_ES_PID(16)
            W32(section, p + 10, m.Duration / MplsToTickScale);   // duration(32, 45kHz)
            p += MarkBytes;
        }

        // ---- 3. 重排整个文件：只替换 mark 段，同步头部地址 ----
        int srcExtPos = BE32(src, 16);
        int srcMarkPos = srcSec.Offset;                       // 0 = 源文件没有该段
        int dstMarkPos;
        int srcSecEnd;
        byte[] result;
        int delta;

        if (srcMarkPos > 0)
        {
            srcSecEnd = srcMarkPos + 4 + srcSec.Length;
            delta = section.Length - (4 + srcSec.Length);
            dstMarkPos = srcMarkPos;
            result = new byte[src.Length + delta];
            Array.Copy(src, 0, result, 0, srcMarkPos);
            Array.Copy(section, 0, result, srcMarkPos, section.Length);
            Array.Copy(src, srcSecEnd, result, srcMarkPos + section.Length, src.Length - srcSecEnd);
        }
        else if (norm.Count == 0)
        {
            // 源文件没有 PlayListMark 段、目标也是 0 个 mark：原样复制，不新增段
            log?.Invoke("源 MPLS 没有 PlayListMark 段，目标 0 个 mark：原样复制");
            srcSecEnd = 0;
            delta = 0;
            dstMarkPos = 0;
            result = (byte[])src.Clone();
        }
        else
        {
            // 源文件没有 PlayListMark 段：插到 ExtensionData 之前（没有则文件末尾），并新建地址
            srcSecEnd = 0;
            int insertAt = srcExtPos != 0 ? srcExtPos : src.Length;
            if (insertAt < MplsHeaderBytes || insertAt > src.Length)
                throw new InvalidDataException($"无法确定新 PlayListMark 段的插入位置（ExtensionData 偏移 {srcExtPos} 异常）");
            delta = section.Length;
            dstMarkPos = insertAt;
            result = new byte[src.Length + section.Length];
            Array.Copy(src, 0, result, 0, insertAt);
            Array.Copy(section, 0, result, insertAt, section.Length);
            Array.Copy(src, insertAt, result, insertAt + section.Length, src.Length - insertAt);
        }

        int dstExtPos = srcExtPos == 0 ? 0 : srcExtPos + delta;
        if (srcExtPos != 0 && srcExtPos < srcSecEnd)
            throw new InvalidDataException($"源 MPLS 的 ExtensionData 偏移 {srcExtPos} 落在 PlayListMark 段内，结构异常");
        W32(result, 12, dstMarkPos);        // PlayListMark_start_address
        W32(result, 16, dstExtPos);         // ExtensionData_start_address（0 保持 0）

        // ---- 4. 落盘 + 自检 ----
        File.WriteAllBytes(dstMpls, result);

        var backSec = ReadSection(dstMpls);
        if (backSec.Offset != dstMarkPos)
            throw new InvalidDataException($"自检失败：重读的 PlayListMark 偏移 {backSec.Offset} != 期望 {dstMarkPos}");
        if (backSec.Length != bodyLen)
            throw new InvalidDataException($"自检失败：重读的 PlayListMark 长度 {backSec.Length} != 期望 {bodyLen}");
        if (backSec.Count != norm.Count)
            throw new InvalidDataException($"自检失败：重读的 mark 数 {backSec.Count} != 写入的 {norm.Count}");
        for (int i = 0; i < norm.Count; i++)
        {
            var a = norm[i];
            var b2 = backSec.Marks[i];
            if (a.Type != b2.Type || a.PlayItemId != b2.PlayItemId || a.TimeTicks != b2.TimeTicks
                || a.EsPid != b2.EsPid || a.Duration != b2.Duration)
                throw new InvalidDataException(
                    $"自检失败：第 {i + 1} 个 mark 重读不一致（写入 {a}，重读 {b2}）");
        }
        foreach (var w in backSec.Warnings)
            log?.Invoke("⚠ 重读警告：" + w);

        string outside = VerifyOutsideMarks(src, result, srcSec.Offset, srcSecEnd, dstMarkPos,
            dstMarkPos + section.Length, srcExtPos, dstExtPos, srcSec.Offset == 0 && norm.Count == 0);
        log?.Invoke($"自检：重读 {norm.Count} 条 mark，数量与字段一致 ✓");
        log?.Invoke($"自检：除 PlayListMark 段外字节未变 ✓（{outside}）");

        int oldCount = srcSec.Offset == 0 ? 0 : srcSec.Count;
        string sign = delta >= 0 ? "+" + delta : delta.ToString();
        return $"MPLS: mark {oldCount} → {norm.Count} 个，文件 {src.Length} → {result.Length} 字节（{sign}），"
               + $"PlayListMark 段 {(srcSec.Offset == 0 ? "（无）" : srcSec.Offset.ToString())}+4+{(srcSec.Offset == 0 ? 0 : srcSec.Length)}"
               + $" → {dstMarkPos}+4+{bodyLen}";
    }

    /// <summary>
    /// 逐字节核对 mark 段之外的内容：段前 / 段后与源文件相同；允许变化的只有 MPLS 头的
    /// PlayListMark_start_address(12) 与 ExtensionData_start_address(16)，且必须等于新值。
    /// 不一致时抛 <see cref="InvalidDataException"/>，成功返回人类可读的核对说明。
    /// </summary>
    private static string VerifyOutsideMarks(byte[] src, byte[] dst, int srcMarkPos, int srcSecEnd,
        int dstMarkPos, int dstSecEnd, int srcExtPos, int dstExtPos, bool noopCopy)
    {
        int prefixLen = srcMarkPos > 0 ? srcMarkPos : dstMarkPos;
        int tailStart = srcMarkPos > 0 ? srcSecEnd : prefixLen;
        int tailLen = src.Length - tailStart;
        if (dst.Length - dstSecEnd != tailLen)
            throw new InvalidDataException($"自检失败：段后字节数 {dst.Length - dstSecEnd} != 源 {tailLen}");

        // 头部三个地址字段：PlayList 地址不变；mark / extension 地址按新值核对
        if (BE32(dst, 8) != BE32(src, 8))
            throw new InvalidDataException($"自检失败：头部 PlayList 地址被改动（{BE32(src, 8)} → {BE32(dst, 8)}）");
        if (BE32(dst, 12) != dstMarkPos)
            throw new InvalidDataException($"自检失败：头部 PlayListMark 地址 {BE32(dst, 12)} != 期望 {dstMarkPos}");
        if (BE32(dst, 16) != dstExtPos)
            throw new InvalidDataException($"自检失败：头部 ExtensionData 地址 {BE32(dst, 16)} != 期望 {dstExtPos}");

        // 段前：0..12 与 20..prefixLen 必须与源文件完全相同（12..20 是上面核对过的两个地址字段）
        Compare(src, 0, dst, 0, 12, "头部");
        Compare(src, 20, dst, 20, prefixLen - 20, "PlayListMark 段前");

        // 段后：原样平移，必须逐字节相同
        Compare(src, tailStart, dst, dstSecEnd, tailLen, "PlayListMark 段后");

        string note = noopCopy ? "原样复制" :
            $"段前 {prefixLen} 字节（除头部 12/16 两个地址字段，已按新值核对）+ 段后 {tailLen} 字节逐字节相同";
        return note;
    }

    private static void Compare(byte[] src, int srcOff, byte[] dst, int dstOff, int len, string what)
    {
        if (len < 0) len = 0;
        if (srcOff + len > src.Length || dstOff + len > dst.Length)
            throw new InvalidDataException($"自检失败：{what} 区间越界");
        for (int i = 0; i < len; i++)
        {
            if (src[srcOff + i] != dst[dstOff + i])
                throw new InvalidDataException(
                    $"自检失败：{what} 第 {i} 字节被改动（源 0x{src[srcOff + i]:X2} → 输出 0x{dst[dstOff + i]:X2}）");
        }
    }

    // ================================================================ 时间轴换算 / 格式化

    /// <summary>
    /// mark（90kHz，与 PI in/out 同域）→ 播放列表时间轴上的 90kHz 时间。
    /// 该 mark 的 PI 不在时间轴里（PI 非法 / 无有效时长）或时间戳不在 [in, out] 内时返回 null。
    /// </summary>
    public static long? ToPlaylistTicks(PlaylistTimeline timeline, int playItemId, long timeTicks)
    {
        TimelineSegment? seg = null;
        foreach (var s in timeline.Segments)
        {
            if (s.Index == playItemId) { seg = s; break; }
        }
        if (seg == null) return null;

        long delta = timeTicks - seg.ClipInTicks;   // PI 内偏移（90kHz）
        if (delta < 0 || delta > seg.DurationTicks) return null;
        return seg.StartTicks + delta;
    }

    /// <summary>
    /// 播放列表时间轴上的 90kHz 时间 → (PlayItem 序号（0 基）, mark_time_stamp 90kHz)。
    /// 时间落在时间轴之外（含 == 总长）返回 null；返回值可直接用于 <see cref="Mark"/> 的 PlayItemId / TimeTicks。
    /// </summary>
    public static (int PlayItemId, long TimeTicks)? FromPlaylistTicks(PlaylistTimeline timeline, long playlistTicks)
    {
        if (playlistTicks < 0) return null;
        var seg = timeline.Locate(playlistTicks);
        if (seg == null) return null;
        long ts = seg.ClipInTicks + (playlistTicks - seg.StartTicks);
        return (seg.Index, ts);
    }

    /// <summary>90kHz ticks → HH:MM:SS.mmm（四舍五入到毫秒；负数返回 --:--:--.---）。</summary>
    public static string FormatTime(long ticks)
    {
        if (ticks < 0) return "--:--:--.---";
        long ms = (ticks + 45) / 90;          // 90kHz → 毫秒（90000/1000 = 90）
        long totalSeconds = ms / 1000;
        return $"{totalSeconds / 3600:00}:{totalSeconds / 60 % 60:00}:{totalSeconds % 60:00}.{ms % 1000:000}";
    }

    /// <summary>
    /// 解析作业文件里的时间：HH:MM:SS.mmm（毫秒可省略）或直接的 90kHz ticks 整数。
    /// 返回的 ticks 是播放列表时间轴单位（90kHz）。
    /// </summary>
    public static bool TryParseTime(string? text, out long ticks)
    {
        ticks = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();

        int colon = s.IndexOf(':');
        if (colon < 0)
            return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ticks) && ticks >= 0;

        var parts = s.Split(':');
        if (parts.Length != 3) return false;

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int hours)) return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)) return false;
        if (minutes > 59) return false;

        var secPart = parts[2];
        int dot = secPart.IndexOf('.');
        string secText = dot >= 0 ? secPart[..dot] : secPart;
        string fracText = dot >= 0 ? secPart[(dot + 1)..] : "";
        if (fracText.Length > 9) return false;
        foreach (var c in fracText)
            if (c < '0' || c > '9') return false;

        if (!int.TryParse(secText, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)) return false;
        if (seconds > 59) return false;

        long fracTicks = 0;
        if (fracText.Length > 0)
        {
            long frac = long.Parse(fracText, CultureInfo.InvariantCulture);
            long pow = 1;
            for (int i = 0; i < fracText.Length; i++) pow *= 10;
            fracTicks = (frac * TicksPerSecond + pow / 2) / pow;   // 毫秒级输入 → 90kHz，四舍五入
        }
        ticks = ((long)hours * 3600 + minutes * 60 + seconds) * TicksPerSecond + fracTicks;
        return ticks >= 0;
    }
}
