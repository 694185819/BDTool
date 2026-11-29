using System.IO;

namespace BDTool.Engine;

/// <summary>PMT 里的一条 ES 记录（stream_type + PID + ES_info）。</summary>
public sealed class PmtEntry
{
    public ushort Pid;
    public byte StreamType;
    public byte[] EsInfo = Array.Empty<byte>();
}

/// <summary>
/// 完整 PMT section 的解析 / 重建 / 重新打包（支持跨多个 188 字节 TS 包）。
/// <para>
/// 零售蓝光的 PMT 是标准 MPEG-2 PSI 长段：section_length 最大 4093，
/// 一个段可以合法地跨多个 TS 包（UHD 盘 13 音轨 + 30 字幕时 section_length=426 字节 = 3 个包）。
/// 旧实现只从单个 192 字节记录里解析 PMT，跨包时直接放弃 → 新增/删除的流不会写进 PMT，
/// 播放器看不到新轨（静默坏盘）。这里按 FFmpeg <c>mpegts_write_pmt()</c> /
/// <c>mpegts_write_section()</c> 的做法：先拼完整 section，再按 184 字节/包重新切包。
/// </para>
/// </summary>
public sealed class PmtSection
{
    /// <summary>section 原始字节（table_id 0x02 起，含 4 字节 CRC；不含 pointer_field）。</summary>
    public byte[] Bytes = Array.Empty<byte>();

    public int ProgramNumber;
    public int Version;
    public int PcrPid;
    public int SectionNumber;
    public int LastSectionNumber;
    public bool CrcOk;

    /// <summary>program_info 字节数（PMT 段内 10..11 字段）。</summary>
    public int ProgramInfoLength;

    public readonly List<PmtEntry> Entries = new();

    /// <summary>section 总字节数（含 4 字节 CRC）。</summary>
    public int Length => Bytes.Length;

    /// <summary>声明该 section 占用的 188 字节 TS 包数（1 字节 pointer_field + section）。</summary>
    public int TsPacketCount => (1 + Bytes.Length + 183) / 184;

    /// <summary>PMT stream_type 中属于“主视频/依赖视点/VC-1”的编码类型。</summary>
    public static bool IsVideoStreamType(byte type) =>
        type is 0x01 or 0x02 or 0x10 or 0x1B or 0x20 or 0x24 or 0xEA;

    /// <summary>解析完整 PMT section；失败返回 false 并给出可读原因。</summary>
    public static bool TryParse(ReadOnlySpan<byte> section, out PmtSection? pmt, out string error)
    {
        pmt = null;
        error = "";
        if (section.Length < 12) { error = $"PMT section 只有 {section.Length} 字节（至少 12）"; return false; }
        if (section[0] != 0x02) { error = $"table_id=0x{section[0]:X2}，不是 PMT（0x02）"; return false; }

        int secLen = ((section[1] & 0x0F) << 8) | section[2];
        int total = 3 + secLen;
        if (total < 12) { error = $"section_length={secLen} 过小"; return false; }
        if (total > section.Length) { error = $"section_length={secLen} 声明 {total} 字节，实际只收集到 {section.Length} 字节"; return false; }

        var p = new PmtSection
        {
            Bytes = section[..total].ToArray(),
            ProgramNumber = (section[3] << 8) | section[4],
            Version = (section[5] >> 1) & 0x1F,
            SectionNumber = section[6],
            LastSectionNumber = section[7],
            PcrPid = ((section[8] & 0x1F) << 8) | section[9],
            ProgramInfoLength = ((section[10] & 0x0F) << 8) | section[11],
        };

        int bodyEnd = total - 4;                       // CRC 之前
        if (p.LastSectionNumber != 0)
        {
            error = $"PMT 分多段（section_number={p.SectionNumber} / last_section_number={p.LastSectionNumber}）暂不支持";
            return false;
        }
        int esStart = 12 + p.ProgramInfoLength;
        if (esStart > bodyEnd) { error = $"program_info_length={p.ProgramInfoLength} 越过段尾"; return false; }

        for (int q = esStart; q < bodyEnd;)
        {
            if (q + 5 > bodyEnd) { error = $"ES 记录在段尾 {q} 处不完整"; return false; }
            int infoLen = ((section[q + 3] & 0x0F) << 8) | section[q + 4];
            if (q + 5 + infoLen > bodyEnd) { error = $"ES 记录 ES_info_length={infoLen} 越界（偏移 {q}）"; return false; }
            var e = new PmtEntry
            {
                StreamType = section[q],
                Pid = (ushort)(((section[q + 1] & 0x1F) << 8) | section[q + 2]),
                EsInfo = section.Slice(q + 5, infoLen).ToArray(),
            };
            p.Entries.Add(e);
            q += 5 + infoLen;
        }

        uint crc = Crc32Mpeg(section[..bodyEnd]);
        uint stored = ((uint)section[bodyEnd] << 24) | ((uint)section[bodyEnd + 1] << 16)
                    | ((uint)section[bodyEnd + 2] << 8) | section[bodyEnd + 3];
        p.CrcOk = crc == stored;
        pmt = p;
        return true;
    }

    /// <summary>
    /// 在原 PMT 基础上删除/追加 ES 记录，返回新的完整 section 字节（含重算 CRC）。
    /// 新 section 可以比原 section 长或短；调用方负责重新切包并处理包数变化。
    /// </summary>
    /// <param name="adds">要追加的 (PID, stream_type, ES_info)。已在原表里的 PID 跳过。</param>
    /// <param name="remove">要删除的 PID 集合。</param>
    /// <param name="removedEntries">实际删除的条目数。</param>
    /// <param name="addedEntries">实际追加的条目数。</param>
    public byte[] Build(IReadOnlyList<(ushort Pid, byte Type, byte[]? EsInfo)> adds,
                        IReadOnlySet<ushort> remove,
                        out int removedEntries, out int addedEntries)
    {
        removedEntries = 0;
        addedEntries = 0;

        if (remove.Contains((ushort)PcrPid))
            throw new InvalidDataException($"拒绝删除 PCR PID 0x{PcrPid:X4}（PMT 的 PCR_PID 指向它）");

        // program_number..program_info 原样保留（program_number / version / section_number /
        // last_section_number / PCR_PID / program_info_length / program_info）
        var body = new List<byte>(Bytes.Length);
        int esStart = 12 + ProgramInfoLength;
        for (int i = 3; i < esStart; i++) body.Add(Bytes[i]);

        var kept = new HashSet<ushort>();
        foreach (var e in Entries)
        {
            if (remove.Contains(e.Pid)) { removedEntries++; continue; }
            body.Add(e.StreamType);
            body.Add((byte)(0xE0 | ((e.Pid >> 8) & 0x1F)));
            body.Add((byte)(e.Pid & 0xFF));
            body.Add((byte)(0xF0 | ((e.EsInfo.Length >> 8) & 0x0F)));
            body.Add((byte)(e.EsInfo.Length & 0xFF));
            body.AddRange(e.EsInfo);
            kept.Add(e.Pid);
        }

        foreach (var a in adds)
        {
            if (a.Pid == 0 || kept.Contains(a.Pid)) continue;
            var info = a.EsInfo ?? Array.Empty<byte>();
            body.Add(a.Type);
            body.Add((byte)(0xE0 | ((a.Pid >> 8) & 0x1F)));
            body.Add((byte)(a.Pid & 0xFF));
            body.Add((byte)(0xF0 | ((info.Length >> 8) & 0x0F)));
            body.Add((byte)(info.Length & 0xFF));
            body.AddRange(info);
            kept.Add(a.Pid);
            addedEntries++;
        }

        int newSecLen = body.Count + 4;
        if (newSecLen > 0x0FFD)
            throw new InvalidDataException(
                $"PMT 改写后 section_length={newSecLen} 超过 PSI 长段上限 4093（section 共 {newSecLen + 3} 字节）——"
                + "流数量过多，无法安全写入 PMT");

        var section = new byte[3 + newSecLen];
        section[0] = 0x02;
        section[1] = (byte)(0xB0 | ((newSecLen >> 8) & 0x0F));
        section[2] = (byte)(newSecLen & 0xFF);
        body.CopyTo(section, 3);
        uint crc = Crc32Mpeg(section.AsSpan(0, section.Length - 4));
        section[^4] = (byte)(crc >> 24);
        section[^3] = (byte)(crc >> 16);
        section[^2] = (byte)(crc >> 8);
        section[^1] = (byte)crc;
        return section;
    }

    /// <summary>
    /// 把一个完整 section 按 184 字节/包重新切成 188 字节 TS 包：
    /// 首包 pointer_field=0，其余为续包；不足部分补 0xFF（PSI 合法 stuffing）。
    /// 返回包列表与下一个连续性计数器值。
    /// </summary>
    public static List<byte[]> Packetize(byte[] section, ushort pid, byte firstCc, out byte nextCc)
    {
        int total = 1 + section.Length;
        int n = (total + 183) / 184;
        var list = new List<byte[]>(n);
        byte cc = (byte)(firstCc & 0x0F);
        int off = 0;
        for (int i = 0; i < n; i++)
        {
            var pkt = new byte[188];
            pkt[0] = 0x47;
            pkt[1] = (byte)((i == 0 ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
            pkt[2] = (byte)(pid & 0xFF);
            pkt[3] = (byte)(0x10 | cc);
            for (int k = 4; k < 188; k++) pkt[k] = 0xFF;
            int w = 4;
            if (i == 0) pkt[w++] = 0x00;              // pointer_field：段从下一个字节开始
            int take = Math.Min(section.Length - off, 188 - w);
            Array.Copy(section, off, pkt, w, take);
            off += take;
            cc = (byte)((cc + 1) & 0x0F);
            list.Add(pkt);
        }
        nextCc = cc;
        return list;
    }

    public static uint Crc32Mpeg(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= (uint)b << 24;
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }

    public IEnumerable<ushort> Pids => Entries.Select(e => e.Pid);

    public string PidList => string.Join(",", Entries.Select(e => $"0x{e.Pid:X4}"));

    public override string ToString() =>
        $"PMT({ProgramNumber}, v{Version}, PCR=0x{PcrPid:X4}, {Length}B/{TsPacketCount}包, {Entries.Count} 流)";
}

/// <summary>m2ts 里一次完整的 PMT section 出现（记录号 + 占用的 192 字节记录数）。</summary>
public sealed class PmtOccurrence
{
    public PmtSection Section = new();
    public long FirstRecord;
    public int RecordCount;
}
