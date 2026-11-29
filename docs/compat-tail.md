# 兼容性收尾报告（第四轮 · 最后三项）

> 编写时间：2026-11-29
> 代码基线：`C:\BDTool\src`（本轮修改了 `App.xaml.cs` 的 `--epscan`、`Engine/M2tsSplicer.cs` 的 PGS PES、
> `Engine/PgsReader.cs` 的 SUP 读取，并新增 `Engine/SelfTest.Compat3.cs`）
> 三项来源：`docs/compat-survey.md` §A4（`--epscan` 固定 0x1011）、§A5 相关（PGS PES 的 DTS）、§2.1（LPCM 20bit / >2ch 未实测）

样本与环境（真实盘只读，所有产物写在 `I:\BDTest\_tail_tmp\` 并已删除）：

| 类型 | 样本 |
|---|---|
| 挂载零售 ISO | K: 魔女宅急便 MGVC（FHD），L: 龙之谷 3D（内含 6 条 PGS） |
| 目录零售盘 | I: 20 个 BDMV（天官赐福 S2 4 张、柯南剧场版 2 张、转校先 2 张、武装司书 10 卷、UHD 魔女宅急便、意大利版犬夜叉 DIY 等） |
| 云盘 | J:\115open 下 43+ 个 BDMV（枚举见 §3） |
| SUP | 鬼灭之刃 剧场版 无限列车篇 01（5,494 段；截取 170 s 用于注入回归） |
| 工具 | ffmpeg/ffprobe（`pcm_bluray` 解码器）、Python 3.12（只读分析脚本） |

---

## 1. `--epscan` 的硬编码 PID 0x1011

### 1.1 现状（读代码）

`App.xaml.cs` 的 `--epscan` 分支固定调用 `EpScan.Scan(m2ts, 0x1011)`，CLPI 只用来读 EP_map 条目
（`EpScan.ReadClpiEntries`），视频 PID 完全没用 CLPI 的 ProgramInfo。遇到主视频 PID 不是 0x1011 的盘
（0x1012 / 0x1100 / 0x1200 等）会扫一条不存在的流 → 报告“入口点 0 条”，且与 EP_map 对拍必然 0/N。

样本普查：I: 的 20 个 BDMV（4,680 条 MPLS 流记录）+ K:/L: 挂载 ISO（201 条）共 1,057 条视频流记录（I: 997 条主视频 + 2 条 UHD DV 增强层 0x1015，K:/L: 58 条主视频），主视频 PID 全部是 **0x1011**
（另有 2 条 UHD 的 DV 增强层 0x1015），所以本机没有“真实非 0x1011 主视频盘”可用——自动识别路径
用“合成 CLPI + 合成 m2ts（视频 PID 0x1100）”做端到端验证，并在真实盘上验证“自动 = 显式 0x1011”。

### 1.2 改法

- `App.xaml.cs`：视频 PID 解析优先级 = **命令行第 5 个参数（十六进制，可带 `0x`）＞ CLPI**。
  CLPI 侧先读 ProgramInfo 里编码类型属于视频的流（`ClpiFile.Model.VideoPids()`，与 `ClpiFile.IsVideoCoding`
  共用 tsMuxeR 的 `isVideoStreamType` 口径：MPEG-1/2、H.264、MVC、VC-1、HEVC、VVC），ProgramInfo 缺失时
  按 `CLPI` 的 CPI 里 `EP_stream_type=1` 的流兜底；有多个视频 PID（UHD 的 base + DV EL）时优先取
  **EP_map 首条流**的 PID 并与扫描/对拍保持一致。
- 两处都取不到时**明确报错**：报告写 `ERROR: 无法从 CLPI 自动识别视频 PID：…（可在命令行第 5 个参数显式指定视频 PID）`，
  退出码 **2**；绝不回退 0x1011。
- 报告新增三行：`视频 PID: 0xXXXX（来源：CLPI ProgramInfo（EP_map 首条流）/ 命令行参数）`、
  `EP_map : 流 #N（PID 0xXXXX）`；覆盖的 PID 与 EP_map 流不同时先写一条警告；扫到 0 个入口点时也给出提示。
- `--epscan <m2ts> <clpi> <报告> [视频PID]` 的用法写进 `--help`（中英）与 README。

### 1.3 验证

| 验证 | 结果 |
|---|---|
| 合成盘：CLPI 视频 PID=0x1100、m2ts 只有 0x1100、EP_map 2 条 | 自动识别 `0x1100`，包号一致 **2/2**，结论“EP_map 可精确重建”，退出码 0（selftest Z1） |
| 覆盖参数 `0x1100` / `1100` | 均识别为命令行来源，2/2（Z2） |
| 覆盖成不存在的 `1011` | 报告含 `警告 : 命令行视频 PID 0x1011 ≠ CLPI EP_map 首条流的 PID 0x1100`，包号 0/2（Z2） |
| 非法参数 `zzz` | 退出码 2，报告 `不是合法的 TS PID`（Z2） |
| 只有音频流的 CLPI | 退出码 2，报告 `无法从 CLPI 自动识别视频 PID` + 提示第 5 参数（Z3） |
| 真实盘 K: 00007.m2ts + 00007.clpi | 自动识别 `0x1011（CLPI ProgramInfo（EP_map 首条流））`；逐包扫描入口点 **181** 条，与 EP_map **181/181** 一致；与显式 `0x1011` 的扫描结果逐条相同（Z4） |

---

## 2. PGS 的 DTS 语义

### 2.1 我们原来的行为（读代码）

`Engine/M2tsSplicer.cs` 的 `BuildPgsPes()`：每个 PGS 段（PCS/WDS/PDS/ODS/END 一视同仁）都写
`flags1=0x84、flags2=0xC0、header_data_length=0x0A`，PTS 与 DTS 都写，**DTS = PTS − 7508**
（`7508 ≈ 2 帧 @23.976 fps`，PTS≤7508 时写 0），PTS 标记字节固定 `0x31`。
`Engine/PgsReader.cs` 的 `ReadSegments()`（注入用）只读 PTS，不读 SUP 头里的 DTS。
`--sup-shift` 另有自己的 SUP 读写，DTS=0 视为“未设置”，与本次无关。

### 2.2 零售盘实测（2.3 节给出 6 个来源）

从真实盘 m2ts 抓 PGS PES 头（`00 00 01 BD | len | 84 C0 | 0A | PTS | DTS`）逐段统计（脚本只读扫描，
每张盘扫 0.1–1 GB）：

| 来源 | 盘/流 | 显示集 | PCS | WDS | ODS | PDS | END |
|---|---|---|---|---|---|---|---|
| K: 魔女宅急便 FHD（零售 JP） | 00007.m2ts（3 分钟特典，3 条 PGS） | 6 | 有 DTS（5833 / 18768） | 有 DTS（5832） | 有 DTS（1） | **无 DTS**（仅 PTS） | **无 DTS** |
| K: 魔女宅急便 FHD 主片 | 00001.m2ts，PID 0x1200–0x1202 | 280 | 有 DTS（提前量可变 5,999–281,531） | 有 DTS（5832 ×77） | 有 DTS（提前量随对象大小，333/483/…） | **无 DTS** | **无 DTS** |
| 魔女宅急便 UHD（零售 JP） | 00001.m2ts，PID 0x12A0/0x12A1 | 38 | 有 DTS | 有 DTS（5832 ×14） | 有 DTS | **无 DTS** | **无 DTS** |
| L: 龙之谷 3D（DIY 盘，6 条 PGS） | 00002.m2ts | 501 | 有 DTS | 有 DTS（5832 ×251 / 1 ×250） | 有 DTS | **无 DTS** | **无 DTS** |
| I: 天官赐福 S2 DISC1（零售 JP） | 00001.m2ts | 56 | 有 DTS | 有 DTS（5832 / 1） | 有 DTS | **无 DTS** | **无 DTS** |
| I: 意大利版犬夜叉（零售 IT + DIY 字幕） | 00004.m2ts | 4 | 有 DTS | 有 DTS | 有 DTS | **无 DTS** | **无 DTS** |

同一显示集内的结构（以 K: 00007 第一组为例，相对 PCS PTS）：
`PCS dts = T−5833、WDS dts = T−5833（WDS PTS = T−1）、PDS 只有 PTS = T−5833、ODS PTS = T−5832、DTS = T−5833、END 只有 PTS = T−5832`。
提前量不是固定的“2 帧”，而是**按对象像素数算出的解码/窗口传输时间**：WDS 常见 5832（= 0.0648 s），
对象很小时 PCS/ODS 的提前量可以只有几十 tick，隐藏集（无 ODS）更小。

开源实现完全对上：
- tsMuxeR `pgsStreamReader.cpp renderTextShow()` 注释 *“composition segment. pts=x, dts = x-0.0648 (pts alignment
  to video grid) (I get constant value from real PGS track as example)”*，代码里
  `PRESENTATION_DTS_DELTA = 平面初始化时间 + 窗口传输时间`；PDS 的 `pts=dts=x-0.0648`，END 的 `pts=dts=odfPTS`
  —— 即 **PDS/END 的 PTS=DTS（写 PES 时只有 PTS 字段，与实测 flags2=0x80 一致）**。
  <https://github.com/justdan96/tsMuxer/blob/master/tsMuxer/pgsStreamReader.cpp>
- tsMuxeR PR #833（2024）：`pgsStreamReader: set DTS equal to PTS for packets with PTS_DTS_flags = 0b10`
  —— 工具侧对“只有 PTS 的 PGS PES”统一补 DTS=PTS，说明 PGS 的 DTS 在每个 PES 上都允许存在，但值语义是
  “解码时间”，不是“显示时间”。
  <https://github.com/justdan96/tsMuxer/pull/833>
- 转换工具侧：SubtitleEdit 写 SUP 时 DTS=0（没有单独 DTS），sub2sup 写 DTS=PTS；tsMuxeR 从零售盘抽 SUP 时
  把原 PES 的 DTS 原样写进 SUP 头（`writeAdditionData`）。→ 输入 SUP 的 DTS 有三种形态，我们的写法必须区分。

**结论：不一致。** 旧实现把 PDS/END 也写成 PTS+DTS，且所有段统一用 7508 提前量；零售盘是
“PDS/END 只写 PTS，PCS/WDS/ODS 的 DTS=该显示集的解码时间（典型 0.0648 s）”。

### 2.3 改法

`BuildPgsPes()` 新增 `ResolvePgsDts()`：

1. **SUP 自带真实解码时间**（`0 < DTS < PTS`，tsMuxeR 从零售盘抽出的 SUP 就是这种）→ 原样保留（随 delay 平移），
   这样“零售 SUP 注入后仍是原盘的解码时序”。
2. 否则（SubtitleEdit 的 DTS=0 / sub2sup 的 DTS=PTS）：PCS(0x16)/WDS(0x17)/ODS(0x15) 写
   **DTS = PTS − 5832**（`PgsDecodeLead`，= 0.0648 s，零售实测/tsMuxeR 常量），PTS≤5832 时夹到 0。
3. PDS(0x14)/END(0x80)：**只写 PTS**（`flags2=0x80`、`header_data_length=5`、PTS 标记 `0x21`），
   与零售盘/tsMuxeR 一致。

同时 `PgsReader.ReadSegments()` 补读 SUP 记录头里的 DTS（之前只读 PTS 并丢弃），让规则 1 能生效；
`--sup` / `--sup-shift` 的 SUP 读写不受影响。

### 2.4 回归：字幕注入产物与修复前逐字节对比

场景：K: 00007.m2ts（零售 3 分钟特典，592 MB）+ 00007.mpls/00007.clpi，注入「鬼灭之刃 无限列车篇 01」
截取前 170 s 的 SUP（210 个显示集 / 1,082 段：PCS 210、WDS 210、PDS 183、ODS 269、END 210）到新 PID 0x1203。
修复前二进制 = 改动前的发布构建（保留副本），修复后 = 本次构建；两者走同一个 `--apply2` 作业。

整体：

| 产物 | 修复前 | 修复后 | 结论 |
|---|---|---|---|
| m2ts | 595,941,696 B / 3,103,863 包 | 595,939,200 B / 3,103,850 包（**−13 包 / −2,496 B**） | 仅新字幕 PID 的 PES 头/长度变化（下表），源流逐包不动 |
| MPLS | 326 B | 326 B | **SHA-256 相同**（`528EFCA7…`） |
| CLPI | 1,600 B | 1,600 B | 字节有差异，但 172 处差异 = 1 处 `number_of_source_packets`（输出包数 3,103,850 vs 3,103,863）+ 171 处 CPI EP_map 的 SPN 字段——**因为插入包数少了 13，后面视频入口点的 SPN 整体前移**；EP_map 的 PTS/条目集合、SequenceInfo 均未变。属于“产物包数变化的连带结果”，不是 CLPI 逻辑变化 |

源流（逐 PES 比对）：PAT/PMT/PCR/主视频/3 条 LPCM/3 条原 PGS/空包 **全部逐包相同**（PES 内容 + ATS + 顺序）：

```
PID 0x0000=2253, 0x001F=201, 0x0100=9002, 0x1001=2002, 0x1011=2,206,277,
    0x1100/0x1101/0x1102 各 288,288, 0x1200/0x1201/0x1202 各 16, 0x1FFF=25
→ ALL SOURCE PIDS IDENTICAL: True
```

新增字幕 PID 0x1203（1,082 个 PES，PTS 序列修复前后完全相同，负载逐字节相同）——**按设计改变的只有两类**：

| 段类型 | 数量 | 修复前 | 修复后 | 变化 |
|---|---|---|---|---|
| PDS 0x14 | 183 | `84 C0 0A` + PTS + DTS=PTS−7508 | `84 80 05` + PTS | 去掉 DTS：PES 短 5 B（如 39→34、49→44），PTS/负载不变，PTS 标记 0x31→0x21 |
| END 0x80 | 210 | `84 C0 0A` + PTS + DTS=PTS−7508 | `84 80 05` + PTS | 同上（22→17 B） |
| PCS 0x16 | 210 | DTS=PTS−7508 | DTS=SUP 自带的零售解码时间（提前量 30–8,703 tick，首条 6,272） | 仅 DTS 5 字节变化；PES 长度/负载/PTS 不变 |
| WDS 0x17 | 210 | DTS=PTS−7508 | DTS=SUP 自带（提前量 1–5,832，众数 5,832） | 同上 |
| ODS 0x15 | 269 | DTS=PTS−7508 | DTS=SUP 自带（提前量 37–5,742，众数 58） | 同上 |

说明：本例的 SUP 是“tsMuxeR 形态”（带真实零售 DTS），所以 PCS/WDS/ODS 走规则 1 原样保留；
如果换成 SubtitleEdit 的 SUP（DTS=0），同一实现会写 DTS=PTS−5832（Z5 自检覆盖），PDS/END 仍然只写 PTS。
没有负数 DTS（本片最小 PTS 远大于 5832）；`PTS<5832` 时夹 0 由 Z5 的自检覆盖。

补充两条同场景验证：

1. **SubtitleEdit 形态（把同一 SUP 的 1,082 条记录 DTS 全部置 0）**再注入：输出 1,082 个 PES 中
   PCS/WDS/ODS 的 `(pts−dts)` **全部恰为 5832**（flags2=0xC0、hdr=10），PDS/END 全部 `flags2=0x80`、
   hdr=5、无 DTS（无 7508 残留）。
2. **可逆性**：用 ffmpeg 把产物里的新 PGS 流抽成 SUP（`-map 0:7 -c:s copy`），再用 `--sup` 回读：
   `SEGS 1082 / 显示集 210 / 有 ODS 183 / ODS 分片 269 / 警告 0`，与输入 SUP 的段数/显示集数完全一致
   （SUP 文件大小也相同，仅 PTS/DTS 因 180,000 tick 的基准偏移不同而出现 1,204 个字节差异）——
   说明新 PES 的段结构完整、可被独立工具原样取出。

`ffprobe` 把产物识别为 4 条 `hdmv_pgs_subtitle`（原 3 条 + 新 1 条），3 条 LPCM 识别为
`pcm_bluray 48000 Hz 24 bit 2ch`——封装层面可被独立解析器接受。

---

## 3. LPCM 的 20bit 与 >2ch 实测

### 3.1 样本扫描（I:/J:/K:/L:）

- **K:**（魔女宅急便 MGVC 零售 ISO）：00007.m2ts 3 条 LPCM，PES 帧头 `05 A0 31 C0` →
  **24bit / 48kHz / 2ch**。
- **L:**（龙之谷 3D ISO）：00026.m2ts 1 条 LPCM，帧头 `03 C0 31 40` → **16bit / 48kHz / 2ch**；
  00007 等菜单 clip 无 LPCM。
- **I:**（20 个 BDMV 全量 `--dump`）：LPCM 出现在天官赐福 S2（4 张盘）、转校先（2 张）、
  柯南剧场版（2 张）、UHD 魔女宅急便、意大利版犬夜叉等；MPLS 属性**全部是“立体声 / 48 kHz”**，
  逐 clip 抓 PES 帧头实测：
  - 天官赐福 00001.m2ts、转校先 00002.m2ts、UHD 魔女宅急便 00005.m2ts → `05 A0 31 C0` = **24bit/48k/2ch**；
  - 柯南 00006.m2ts（0x1101–0x1103）→ `03 C0 31 40` = **16bit/48k/2ch**；
  - 意大利版犬夜叉 00004.m2ts → `03 C0 31 40` = **16bit/48k/2ch**。
- **J:**（云盘，9 个根目录枚举到 **117 个 BDMV**，`--dump` 全量扫描 116 个；1 个 UHD 盘因云盘读取慢超时）：
  其中 **93 个盘含 LPCM**，共 5,748 条 LPCM 条目（playlist 出现次数）。绝大多数是“立体声 / 48 kHz”，
  但发现 **173 条“多声道 / 48 kHz”**，分布在 4 个盘上：
  - 中二病也要谈恋爱 Take On Me（日亚初回限定版）：`00000.mpls` → clip 00011, PID 0x1101 → 帧头 `10 E0 91 C0` =
    **24bit / 48kHz / 6ch（5.1）**；
  - 空之境界 未来福音（DIY）与 空之境界 未来福音 extra chorus（日版原盘）：`00003.mpls` → clip 00006/00007 等，
    PID 0x1100 → 同样的 **24bit/48k/6ch**（extra chorus 的 `00001.m2ts` 只有 10.7 MB，是最小样本）；
  - 生化危机：无尽黑暗（美版原盘）：`00098.mpls`/`00099.mpls` → clip 00098/00099，PID 0x1100 →
    帧头 `0B 40 91 40` = **16bit / 48kHz / 6ch（5.1）**。
- 20bit：所有抽查到的 LPCM 帧头 bits_code 只有 1（16bit）和 3（24bit），**仍然没有 20bit 真盘样本**；
  7ch / 8ch 真盘样本也仍然没有（6ch 已找到）。20bit 按 §3.4 用合成数据验证。

**结论：>2ch 的真盘样本找到了（6ch 16bit / 24bit，4 个盘），20bit 真盘样本仍然没有。**
6ch 的“解码 → 再注入 → 与零售逐字节比对”结果见 §3.3（另发现并修复了 LPCM PES flags1 与零售多数的 1 bit 差异）。

> 2026-11-29 补充：20bit 与 7/8 声道（仍无零售真盘样本）已用**自造样本 + 独立解码器**核对通过——
> 7/8 声道用 ffmpeg `pcm_bluray` + tsMuxeR 2.7.0 逐样本解码比对；20bit 用按 BD 规范/tsMuxeR 规则重写的
> 独立解析器逐帧逐样本核对，并由 tsMuxeR 2.7.0 解回 WAV 与源逐字节一致。方法与结果见
> `docs/lpcm-verification.md`；`--apply2` 报告现在会对这两类规格输出“提示级、不阻断注入”的 ⚠ 提示（自检 Z12）。

### 3.2 代码审查（`Engine/LpcmFile.cs`）

对照 tsMuxeR `lpcmStreamReader.cpp encode`（`convertWavToPCM` / `decodeLPCMHeader` / `getTSDescriptor`）
与 FFmpeg `libavcodec/pcm-bluray.c`：

| 检查点 | 我们的实现 | 参考实现 | 结论 |
|---|---|---|---|
| 20bit 位打包 | WAV 3 字节小端容器 → 大端（`payload[w+0]=src[off+2]` 等，整段 3 字节翻转）；payload_size 按 24bit 口径（`(bits==20?24:bits)*freq*ch/8/200`）；帧头 bits_code=(bits−12)/4=2 | tsMuxeR 同样对 >16bit 的 3 字节做首尾交换、20bit 尺寸按 24bit 算、bits_code=(bits−12)/4 | **一致** |
| 16/24bit | 16bit 只翻 2 字节、bits_code 1/3 | 同 | 一致 |
| 6ch 重排 | BD 顺序 = FL FR FC **BL BR LFE**（源下标 {0,1,2,4,5,3}） | tsMuxeR `copyChannelData(5→4, 6→5, LFE→6)`；FFmpeg `pcm_bluray` 5.1 分支读 `L R C LBack RBack LF` | **一致**（两种参考独立口径相同） |
| 7ch 重排 | FL FR FC **SL BL BR SR** + 末尾补 1 个零声道（源下标 {0,1,2,5,3,4,6}） | tsMuxeR 7ch 搬运；FFmpeg 7POINT0 分支 `L R C LSide LBack RBack RSide` | **一致** |
| 8ch 重排 | FL FR FC **SL BL BR SR LFE**（源下标 {0,1,2,6,4,5,7,3}） | tsMuxeR 8ch 搬运；FFmpeg 7POINT1 分支 `L R C LSide LBack RBack RSide LF` | **一致** |
| 奇数声道补零 | 1→2、3→4、5→6、7→8 个声道，最后补全零 | tsMuxeR 同 | 一致 |
| PMT ES_info | `05 08 'HDMV' FF 80 (pres<<4|sr) ((bits−12)<<4|0x3F)` | tsMuxeR `getTSDescriptor` 完全同式；24bit→`0x C0|3F=FF`、16bit→`0x40|3F=7F` | 一致 |
| PES | 0xBD、**flags1 0x84**（data_alignment_indicator=1）、flags2 0x80、header 5、仅 PTS、5 ms 一帧 | 零售盘实测 11 个 LPCM 流：**9 个 flags1=0x84**（L:/I:/J: 共 9 张盘）、2 个 0x80（K: 00007、UHD 魔女宅急便 00005）；payload 全部 `84 80 05`+PTS、PTS 步进 450 | 已修正为 0x84（原 0x80 只匹配 2 个离群样本，见 §3.3） |

发现的一个**语义差异（非错误，未改）**：普通 PCM WAV（formatTag=1、无 channelMask）的 3ch 输入，我们的
`LfeExists=false` → 3.0（L R C），tsMuxeR 的默认假设是 L R **LFE**（2.1）。两种都合理（WAV 无声道掩码时
本来就不确定），且要求用户用 WAVE_FORMAT_EXTENSIBLE 才能明确；因此保持现状，在文档记录。

### 3.3 真实样本验证：“零售 LPCM 解码 → WAV → 再注入 → 与零售逐字节比对”

做法（`lpcm_mc_check.py`，只读零售盘）：用 ffmpeg 的 `pcm_bluray` 把零售 LPCM 轨解成 WAV（按帧头位深选
`pcm_s16le`/`pcm_s24le`）→ 用 `--apply2` 把该 WAV 作为新轨注入同一 clip → 从产物反抽新 PID 的 PES，
与零售原 PID 的 PES 逐个比“头部字段形状 + 负载字节”，并要求 PES 数相同：

| 样本 | 配置 | PES 数 | 负载逐字节相同 | PES 头形状相同 | 首 PTS |
|---|---|---|---|---|---|
| J: 空之境界 extra chorus clip 00001（PID 0x1100→新 0x1105） | 6ch **24bit**/48k | 1,276 | **1,276/1,276** | **1,276/1,276** | 856,046,250（两者相同） |
| J: 生化危机 clip 00098（0x1100→0x1105） | 6ch **16bit**/48k | 8,225 | **8,225/8,225** | **8,225/8,225** | 1,048,560（相同） |
| L: 00026.m2ts（0x1100→0x1101） | 2ch 16bit/48k | 8,492 | **8,492/8,492** | **8,492/8,492** | 1,048,560（相同） |
| K: 00007.m2ts（0x1100→0x1103） | 2ch 24bit/48k | 36,036 | **36,036/36,036** | 头部仅 flags1 1 bit 不同¹ | 180,000（相同） |

¹ K: 00007 的零售 PES flags1 是 0x80（11 个零售 LPCM 流里的 2 个离群样本之一），我们的 LPCM 现在写
0x84（对齐 9 个多数样本）。除此之外头字段/长度/PTS/payload 全部相同。修正前我们写 0x80，在 J:/L:/I:
的 9 个多数样本上会差这 1 bit —— 本轮按“与零售多数一致 + data_alignment_indicator 语义”改成 0x84。

多声道 6ch 的字节级结论：**逐字节相同** —— 帧头（payload_size/ch/sr/bits）、5 ms 帧边界、
小端→大端转换、6ch 重排（FL FR FC BL BR LFE）、PES 分片与 PTS 起点全部与零售一致；这是“>2ch 实测注入”
的直接证据。

### 3.4 20bit / 6ch 合成数据 + ffmpeg 解码验证

`SelfTest.Compat3.cs` 的 Z8/Z9/Z10 覆盖纯合成数据（全部通过），另外做了端到端合成验证：

- 构造 48kHz/6ch/20bit（24bit 容器、valid_bits=20、WAVE_FORMAT_EXTENSIBLE）WAV，每个样本值可区分；
- 用 `--apply2` 注入 K: 00007.m2ts（新 PID 0x1103，20 帧 / 100 ms）；
- 反抽 PES：20 个 PES；帧头 `payload_size=4320`（24bit 口径）、`ch/sr=0x91`（6ch/48k）、
  `bits_code=2`（20bit）；
- 把 PES 里的 24bit 大端样本拼成裸流，`ffmpeg -f s24be -ar 48000 -ac 6` 解码：
  **28,800 个样本 0 个不符**，且按“BD 顺序 = FL FR FC BL BR LFE”逐样本对得上源 WAV 的独立计算值
  ——20bit 位打包、6ch 重排、5 ms 帧边界端到端正确。
- 注：FFmpeg 的 `pcm_bluray` 解码器本身不认 20bit（`bits_per_samples[4] = {0,16,20,24}` 但只接受
  16/24，见 <https://github.com/FFmpeg/FFmpeg/blob/master/libavcodec/pcm-bluray.c>），所以 20bit 用
  `s24be`（容器口径）解码验证；16/24bit 的多声道用真正的 `pcm_bluray` 解码验证（Z10）。

### 3.5 J: 云盘扫描结果

`J:\115open` 下 9 个根目录（盘 / 电影 / 动画 / 剧 / 音乐 / 综艺 / 最后可以 / 炎之刻印 / 星河战队动画电影）
递归枚举到 **117 个 BDMV**，逐个跑 `BDTool --dump`（116 个成功；1 个 UHD 盘 115 云盘读取过慢，102.9 s 后
被外部超时终止）：

- 93 / 116 个盘含 LPCM，LPCM 条目共 **5,748 条**；
- 声道/采样率属性：立体声 / 48 kHz 为主；**173 条“多声道 / 48 kHz”**，全部落在 4 个盘上
  （中二病、空之境界 未来福音 ×2、生化危机），帧头实测为 6ch 16bit / 24bit（见 §3.1）；
- 单盘 `--dump` 3–9 s（UHD/大 playlist 更慢），全部为只读操作。

（逐盘 `--dump` 报告在验证期间位于 `I:\BDTest\_tail_tmp\jdumps\`，按约束已删除。）

---

## 4. `--selftest`

- 基线（改动前部署构建）：**147 项全过**（4.4 s）。
- 本次新增 **Z 组 11 项**（Z1–Z4b、Z5–Z10，见上）。组字母用 **Z** 是为了避开并行新增的
  「字幕自动对齐」组（它先占用了 X）。当前共享树另含并行改动新增的 Y 组 5 项、字幕自动对齐 4 项：
  当前树 `--selftest`：**167 项 / 失败 0**（6.7 s，含真实盘只读回归 Z4/Z7）。
- `dotnet build -c Release --nologo`：0 错误（仅仓库里既有的几个警告）。

Z 组清单：

| 项 | 内容 |
|---|---|
| Z1 | `--epscan` 自动识别视频 PID（合成盘故意用 0x1100，2/2 匹配） |
| Z2 | 第 5 参数覆盖（`0x1100`/`1100` 正确、`1011` 警告 0/2、非法参数退出码 2） |
| Z3 | 取不到视频 PID → 退出码 2 + 明确原因 |
| Z4 | 真实盘 K: 00007：自动识别 0x1011、扫描与 EP_map 181/181、等于显式 0x1011 |
| Z4b | 多视频 PID（UHD base + DV EL）：取 EP_map 首条流 0x1011 并列出全部视频 PID |
| Z5 | PGS DTS 规则（DTS=0 SUP → PCS/WDS/ODS=PTS−5832、PDS/END 只写 PTS、PTS<5832 夹 0、无 7508 残留） |
| Z6 | 零售 SUP 自带 DTS 原样保留；DTS=PTS（sub2sup）回退到 5832 |
| Z7 | 真实零售盘 PGS PES 实测规则（PDS/END 无 DTS，PCS/WDS/ODS 有 DTS 且早于 PTS） |
| Z8 | LPCM 20bit 位打包 + 16/24bit bits_code 回归 |
| Z9 | LPCM 6/7/8 声道重排表 + 奇数声道补零 |
| Z10 | ffmpeg `pcm_bluray` 解码回环（2ch/6ch 24bit；无 ffmpeg 时跳过） |

---

## 5. 改动文件清单

| 文件 | 改动 |
|---|---|
| `src/App.xaml.cs` | `--epscan` 视频 PID 自动识别 / 第 5 参数覆盖 / 明确报错 / 报告三行 / 退出码 2 |
| `src/Engine/M2tsSplicer.cs` | `BuildPgsPes` 的 DTS/PES 头规则（`PgsDecodeLead=5832`、`ResolvePgsDts`）；LPCM 的 PES `flags1` 由 0x80 改为零售多数 0x84 |
| `src/Engine/PgsReader.cs` | `ReadSegments` 读取 SUP 记录头的 DTS（注入时保留零售解码时间） |
| `src/Engine/LpcmFile.cs` | 只改注释里的 PES flags1 说明（0x84）；20bit/多声道代码经审查未发现错误，未改逻辑 |
| `src/Engine/SelfTest.Compat3.cs` | 新增 Z 组 11 项 |
| `src/Engine/SelfTest.Compat2.cs` | U9 的 LPCM `flags1` 断言 0x80→0x84（与零售多数一致） |
| `src/Engine/SelfTest.cs` | 注册 `RunCompat3`、补文件头说明 |
| `src/Localization/Strings.cs` | `--help` 的 `--epscan` 用法（中英） |
| `README.md` / `README.en.md` | `--epscan` 行说明 |
| `CHANGELOG.md` | 本三项的修复记录 |
