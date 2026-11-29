using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>index.bdmv 里的一个播放对象（FirstPlayback / TopMenu / 每个 title）。</summary>
public sealed class NavObject
{
    public int ObjectType { get; init; }   // 2 位：1=HDMV，2=BD-J（libbluray index_data.h）
    public int PlaybackType { get; init; }
    public int AccessType { get; init; }
    public int IdRef { get; init; } = -1;  // HDMV：影片对象号
    public string BdjName { get; init; } = ""; // BD-J：BDJO 文件名（5 字节）

    public bool IsHdmv => ObjectType == 1;
    public bool IsBdj => ObjectType == 2;

    public string TypeText => ObjectType switch { 1 => "HDMV", 2 => "BD-J", _ => $"未知({ObjectType})" };

    public string Describe()
    {
        if (IsHdmv)
            return $"HDMV 影片对象 #{(IdRef == 0xFFFF ? "无(0xFFFF)" : IdRef.ToString())}（playback_type={PlaybackType} {PlaybackTypeText}）";
        if (IsBdj)
            return $"BD-J 对象 name='{BdjName}'（playback_type={PlaybackType}）";
        return $"未知对象类型 {ObjectType}";
    }

    private string PlaybackTypeText => PlaybackType switch
    {
        0 => "movie",
        1 => "interactive",
        2 => "movie",
        3 => "interactive",
        _ => "?",
    };
}

/// <summary>index.bdmv（libbluray index_parse.c 的布局；1=HDMV、2=BD-J）。</summary>
public sealed class IndexBdmv
{
    public string Version { get; init; } = "";
    public int IndexStart { get; init; }
    public int ExtensionStart { get; init; }
    public int AppInfoLength { get; init; }
    public NavObject FirstPlay { get; init; } = new();
    public NavObject TopMenu { get; init; } = new();
    public List<NavObject> Titles { get; } = new();

    public static IndexBdmv Parse(byte[] b)
    {
        if (b.Length < 48 || Encoding.ASCII.GetString(b, 0, 4) != "INDX")
            throw new InvalidDataException("不是合法的 index.bdmv（缺少 INDX 标记）");
        int isx = BE32(b, 8);
        if (isx < 40 || isx + 32 > b.Length)
            throw new InvalidDataException($"index.bdmv 的 Indexes_start_address 越界（{isx}）");
        var idx = new IndexBdmv
        {
            Version = Encoding.ASCII.GetString(b, 4, 4),
            IndexStart = isx,
            ExtensionStart = BE32(b, 12),
            AppInfoLength = BE32(b, 40),
            FirstPlay = ParsePlayObject(b, isx + 4),
            TopMenu = ParsePlayObject(b, isx + 16),
        };
        int n = BE16(b, isx + 28);
        if (isx + 30 + 12L * n > b.Length)
            throw new InvalidDataException($"index.bdmv 标题数 {n} 越界（文件 {b.Length} 字节）");
        for (int i = 0; i < n; i++)
        {
            int p = isx + 30 + 12 * i;
            var o = ParsePlayObject(b, p);
            idx.Titles.Add(new NavObject
            {
                ObjectType = o.ObjectType,
                PlaybackType = o.PlaybackType,
                AccessType = (b[p] >> 4) & 0x03,
                IdRef = o.IdRef,
                BdjName = o.BdjName,
            });
        }
        return idx;
    }

    /// <summary>解析一个 12 字节播放对象：object_type(2)+access/reserved(30) 后接 8 字节 HDMV/BDJ 数据。</summary>
    private static NavObject ParsePlayObject(byte[] b, int p)
    {
        if (p + 12 > b.Length) throw new InvalidDataException("index.bdmv 播放对象越界");
        int type = (b[p] >> 6) & 0x03;
        int playback = (b[p + 4] >> 6) & 0x03;
        if (type == 1)
            return new NavObject { ObjectType = type, PlaybackType = playback, IdRef = BE16(b, p + 6) };
        if (type == 2)
            return new NavObject
            {
                ObjectType = type,
                PlaybackType = playback,
                BdjName = Encoding.ASCII.GetString(b, p + 6, 5),
            };
        return new NavObject { ObjectType = type, PlaybackType = playback };
    }

    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
}

/// <summary>MovieObject.bdmv 里的一条 12 字节导航命令。</summary>
public sealed class MobjCommand
{
    public int Index { get; init; }
    public int OpCnt { get; init; }
    public int Grp { get; init; }
    public int SubGrp { get; init; }
    public bool ImmOp1 { get; init; }
    public bool ImmOp2 { get; init; }
    public int BranchOpt { get; init; }
    public int CmpOpt { get; init; }
    public int SetOpt { get; init; }
    public uint Dst { get; init; }
    public uint Src { get; init; }

    // 组/子组编号见 libbluray hdmv_insn.h
    public bool IsJump => Grp == 0 && SubGrp == 1;
    public bool IsPlay => Grp == 0 && SubGrp == 2;
    public bool IsSet => Grp == 2 && SubGrp == 0;

    public string PlayOptionText => BranchOpt switch
    {
        0 => "PlayPL",
        1 => "PlayPL_PI",
        2 => "PlayPL_PM",
        3 => "TerminatePL",
        4 => "LinkPI",
        5 => "LinkMK",
        _ => $"Play#{BranchOpt}",
    };

    public string JumpOptionText => BranchOpt switch
    {
        0 => "JumpObject",
        1 => "JumpTitle",
        2 => "CallObject",
        3 => "CallTitle",
        4 => "Resume",
        _ => $"Jump#{BranchOpt}",
    };
}

public sealed class MobjObject
{
    public int Index { get; init; }
    public bool ResumeIntention { get; init; }
    public bool MenuCallMask { get; init; }
    public bool TitleSearchMask { get; init; }
    public List<MobjCommand> Commands { get; } = new();
}

/// <summary>MovieObject.bdmv（libbluray mobj_parse.c 的布局）。</summary>
public sealed class MovieObjects
{
    public string Version { get; init; } = "";
    public int ExtensionStart { get; init; }
    public int DataLength { get; init; }
    public List<MobjObject> Objects { get; } = new();

    public static MovieObjects Parse(byte[] b)
    {
        if (b.Length < 52 || Encoding.ASCII.GetString(b, 0, 4) != "MOBJ")
            throw new InvalidDataException("不是合法的 MovieObject.bdmv（缺少 MOBJ 标记）");
        var mo = new MovieObjects
        {
            Version = Encoding.ASCII.GetString(b, 4, 4),
            ExtensionStart = BE32(b, 8),
            DataLength = BE32(b, 40),
        };
        int n = BE16(b, 48);
        int p = 50;
        for (int i = 0; i < n; i++)
        {
            if (p + 4 > b.Length) throw new InvalidDataException($"MovieObject 对象表越界（第 {i} 个）");
            int nCmd = BE16(b, p + 2);
            var obj = new MobjObject
            {
                Index = i,
                ResumeIntention = (b[p] & 0x80) != 0,
                MenuCallMask = (b[p] & 0x40) != 0,
                TitleSearchMask = (b[p] & 0x20) != 0,
            };
            p += 4;
            if (p + 12L * nCmd > b.Length)
                throw new InvalidDataException($"MovieObject #{i} 的 {nCmd} 条命令越界");
            for (int c = 0; c < nCmd; c++)
            {
                int q = p + 12 * c;
                int b0 = b[q];
                int b1 = b[q + 1];
                obj.Commands.Add(new MobjCommand
                {
                    Index = c,
                    OpCnt = (b0 >> 5) & 0x07,
                    Grp = (b0 >> 3) & 0x03,
                    SubGrp = b0 & 0x07,
                    ImmOp1 = (b1 & 0x80) != 0,
                    ImmOp2 = (b1 & 0x40) != 0,
                    BranchOpt = b1 & 0x0F,
                    CmpOpt = b[q + 2] & 0x0F,
                    SetOpt = b[q + 3] & 0x1F,
                    Dst = (uint)BE32(b, q + 4),
                    Src = (uint)BE32(b, q + 8),
                });
            }
            p += 12 * nCmd;
            mo.Objects.Add(obj);
        }
        return mo;
    }

    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
}

/// <summary>BDJO 的 AccessiblePlaylists 段（libbluray bdjo_parse.c:120 的字段布局）。</summary>
public sealed class BdjoAccessiblePlaylists
{
    public bool AccessToAll { get; init; }
    public bool Autostart { get; init; }
    public List<string> Playlists { get; } = new();
}

/// <summary>BDJO（BD-J 对象表）最小解析：只取 TerminalInfo / AppCacheInfo 之后可定位的 AccessiblePlaylists。</summary>
public static class BdjoParser
{
    public static BdjoAccessiblePlaylists Parse(byte[] b)
    {
        if (b.Length < 60 || Encoding.ASCII.GetString(b, 0, 4) != "BDJO")
            throw new InvalidDataException("不是合法的 BDJO 文件（缺少 BDJO 标记）");
        int p = 48;   // 8 字节头 + 40 字节地址表（libbluray _parse_header 后 skip 40 字节）

        // TerminalInfo：length(32) + default_font(5) + havi(4)+menu_call(1)+title_search(1)+reserved(34)
        int tiLen = BE32(b, p);
        if (tiLen < 10 || p + 4 + tiLen > b.Length) throw new InvalidDataException($"BDJO TerminalInfo 长度非法（{tiLen}）");
        p += 4 + tiLen;

        // AppCacheInfo：length(32) + num_item(8) + reserved(8) + num_item × 12
        int acLen = BE32(b, p);
        int acNum = b[p + 4];
        if (p + 6 + 12L * acNum > b.Length) throw new InvalidDataException("BDJO AppCacheInfo 越界");
        p += 6 + 12 * acNum;

        // AccessiblePlaylists：length(32) + num_pl(11)+access_to_all(1)+autostart(1)+padding(19)
        int apLen = BE32(b, p);
        if (p + 8 > b.Length) throw new InvalidDataException("BDJO AccessiblePlaylists 越界");
        int v = (b[p + 4] << 3) | (b[p + 5] >> 5);          // 11 位
        bool all = (b[p + 5] & 0x10) != 0;                   // access_to_all_flag
        bool autostart = (b[p + 5] & 0x08) != 0;
        p += 8;
        var r = new BdjoAccessiblePlaylists { AccessToAll = all, Autostart = autostart };
        if (p + 6L * v > b.Length) throw new InvalidDataException($"BDJO 播放列表名 {v} 项越界");
        for (int i = 0; i < v; i++)
        {
            r.Playlists.Add(Encoding.ASCII.GetString(b, p, 5));
            p += 6;   // 5 字节名字 + 1 字节 padding
        }
        return r;
    }

    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
}

/// <summary>MovieObject 命令的静态引用分析：GPR 立即数数据流 + PlayPL/LinkPI/JumpObject/JumpTitle。</summary>
public static class MobjAnalyzer
{
    private const uint PsrFlag = 0x80000000;

    public sealed class ObjectAnalysis
    {
        public int ObjectIndex;
        public List<(int Cmd, int Playlist, string Op)> Playlists = new();
        public List<(int Cmd, string Op, uint Register)> DynamicPlays = new();
        public List<int> JumpObjects = new();
        public List<int> JumpTitles = new();
        public bool HasDynamicControlFlow;
    }

    public static List<ObjectAnalysis> Analyze(MovieObjects mo, int? maxObjects = null)
    {
        var result = new List<ObjectAnalysis>();
        int count = maxObjects.HasValue ? Math.Min(maxObjects.Value, mo.Objects.Count) : mo.Objects.Count;
        for (int i = 0; i < count; i++)
            result.Add(AnalyzeObject(mo.Objects[i]));
        return result;
    }

    /// <summary>逐条执行（线性扫描）静态可确定的 GPR 值；无法确定的分支只记录、不求值。</summary>
    public static ObjectAnalysis AnalyzeObject(MobjObject obj)
    {
        var a = new ObjectAnalysis { ObjectIndex = obj.Index };
        var gpr = new uint?[4096];
        foreach (var c in obj.Commands)
        {
            if (c.IsSet)
            {
                if (!TryRegIndex(c.Dst, out int dst)) continue;
                switch (c.SetOpt)
                {
                    case 1:   // MOVE
                    {
                        uint? v = OperandValue(c.Src, c.ImmOp2, gpr);
                        gpr[dst] = v;
                        break;
                    }
                    case 3: case 4: case 5: case 6: case 7: case 14: case 15:
                    case 9: case 10: case 11:
                    {
                        uint? rhs = OperandValue(c.Src, c.ImmOp2, gpr);
                        if (gpr[dst] is uint cur && rhs is uint rv)
                        {
                            long val = c.SetOpt switch
                            {
                                3 => (long)cur + rv,
                                4 => (long)cur - rv,
                                5 => (long)cur * rv,
                                6 => rv == 0 ? long.MinValue : (long)cur / rv,
                                7 => rv == 0 ? long.MinValue : (long)cur % rv,
                                9 => cur & rv,
                                10 => cur | rv,
                                11 => cur ^ rv,
                                14 => rv > 31 ? long.MinValue : (long)cur << (int)rv,
                                15 => rv > 31 ? long.MinValue : (long)cur >> (int)rv,
                                _ => long.MinValue,
                            };
                            gpr[dst] = val == long.MinValue ? null : (uint)Math.Clamp(val, 0, uint.MaxValue);
                        }
                        else gpr[dst] = null;
                        break;
                    }
                    default:
                        gpr[dst] = null;
                        break;
                }
            }
            else if (c.IsJump)
            {
                if (c.BranchOpt == 4) continue;   // Resume
                uint? v = OperandValue(c.Dst, c.ImmOp1, gpr);
                if (v is uint val)
                {
                    if (c.BranchOpt is 0 or 2) a.JumpObjects.Add((int)val);
                    else if (c.BranchOpt is 1 or 3) a.JumpTitles.Add((int)val);
                }
                else a.HasDynamicControlFlow = true;
            }
            else if (c.IsPlay)
            {
                string op = c.PlayOptionText;
                if (c.BranchOpt is 0 or 1 or 2 or 4)
                {
                    uint? v = OperandValue(c.Dst, c.ImmOp1, gpr);
                    if (v is uint pl) a.Playlists.Add((c.Index, (int)pl, op));
                    else a.DynamicPlays.Add((c.Index, op, c.Dst));
                }
            }
        }
        return a;
    }

    private static uint? OperandValue(uint raw, bool immediate, uint?[] gpr)
    {
        if (immediate) return raw;
        if ((raw & PsrFlag) != 0) return null;     // PSR：运行时才知道
        if (raw > 4095) return null;
        return gpr[raw];
    }

    private static bool TryRegIndex(uint raw, out int index)
    {
        index = -1;
        if ((raw & PsrFlag) != 0) return false;    // PSR 不能作为 GPR 目标
        if (raw > 4095) return false;
        index = (int)raw;
        return true;
    }
}
