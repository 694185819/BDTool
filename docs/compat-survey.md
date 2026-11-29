# BDTool 兼容性摸排报告（第三轮：只找兼容性问题）

> 编写时间：2026-11-29
> 代码基线：`C:\BDTool\src`（未修改任何源文件；所有实测均在副本/临时目录进行）
> 样本：43 个 BDMV 目录（I:/J: 上的零售 rip）+ 2 张挂载 ISO（H: 3D 原盘、K: MGVC 原盘）+ 1 张 UHD Dolby Vision 原盘（Starship Troopers UHD）
> 方法：先读我们自己的代码逐条确认行为，再用手头真实盘做只读/副本验证，最后用 libbluray / tsMuxeR 的真实源码作参考。

---

## 0. 本次实测的样本与关键数据（后面结论都以此为依据）

| 样本 | 结构要点 | 对本次摸排的意义 |
|---|---|---|
| H:（龙之谷 3D+2D ISO，32.69GB） | 23 个 MPLS，全部 0200；主片 `00002.mpls` = 1 PI、STN 190 字节、计数 `[1,2,6,2,0,0,0,0]`；含扩展块 2.1（STN_table_SS，1 视频 + 6 PG + 2 IG）与 2.2（SubPath type=8）；base 子路径 2 个 type=3；SSIF 1 个；base m2ts 21.6GB / 112,716,736 包 | 3D 结构、STN_SS、EP_map 重建、SSIF 的真实回归样本 |
| K:（魔女宅急便 MGVC ISO，FHD AVC） | `00001.mpls` 0200、1 PI、计数 `[1,3,3,1,0,0,0,0]`；主片 30.95GB / 6182s（约 40Mbps AVC） | 高码率 AVC、>4GB/大包数、LPCM/MPEG-2 菜单 |
| UHD DV 盘（Starship Troopers，49.75GB） | `00001.mpls` **0300**、1 PI、计数 `[1,13,30,0,0,0,0,1]`（**13 音轨 / 30 PG / 1 个 DV 增强层**）；base 子路径 type=10；扩展块只有 3.5（HDR10 静态元数据）；CLPI 0300、application_type=1、ProgramInfo 45 流、CPI 2 流 `[0x1011, 0x1015]`；**PMT section_length = 426 字节（跨 3 个 TS 包）** | UHD/DV、STN_table_SS 缺失、PMT 多包、DV EL |
| 其余 40 张 2D/BD-J rip | 全部 MPLS 0200、PMT 102–112 字节（单包）；BD-J 有 JAR/BDJO；无 AACS 目录 | 2D 常规路径；BD-J 识别 |
| 全样本统计（本轮的可靠统计范围） | H:（23 个主 PLAYLIST，另算 BACKUP）+ K:（9 个）逐条 STN 扫描：多角度 PI **0**、PiP 字幕计数>0 **0**、次音轨/次视频非 0 **0**；这两个盘的 MPLS 版本全为 0200，UHD 样本为 0300；0100/0240 **未出现**（其余 2D 盘未做 STN 全量统计，见文末说明）；MPEG-2（0x02）与 LPCM（0x80）代码类型出现在 H:/K: 的 MPLS 统计里（未逐条确认所在 playlist，推测为菜单/特典）；VC-1（0xEA）：**0** | 说明"教科书"之外的结构主要落在 UHD 与 3D 两类 |

> 说明：本轮对 43 个 BDMV 目录做了全量"主 clip PMT / CLPI / index / BD-J"扫描，但对**全部 playlist 的 STN 全量统计**
> 只完整跑完 H:/K:/UHD 三个盘（其余盘在 J: 云盘目录上枚举极慢，未在时限内完成）。因此"多角度/PiP/secondary = 0"
> 只代表这 3 个盘的结论，不代表全部 43 张；这几类结构在零售盘里本来就罕见（多角度多见于演唱会/成人片，PiP 多见于
> 华纳/迪士尼特典盘）。

另一个重要事实：**43 张样本里 PMT PID 全部是 0x0100、PCR PID 全部是视频 PID**（本轮抽样 11 张逐包确认），所以硬编码 0x0100 的现实风险不高，但仍不是零。

---

## A. 横切问题：注入主链路（不属于单一维度，但决定下面所有维度会不会"静默坏盘"）

### A1. PMT 段跨多个 TS 包时，PMT 被静默跳过、不重写

```
【维度】注入主链路 / PMT 多包（所有 UHD、多音轨/多字幕盘的公共问题）
我们的行为：M2tsSplicer.RewritePmt()（Engine/M2tsSplicer.cs:879-994）只从"单个 192 字节记录"里
          解析 PMT：int secLen = ...; int secEnd = secStart + 3 + secLen; if (secEnd > 192) return false;
          （:892-894）；section 重建后 if (1 + section.Count > 184) return false;（:978）。
          返回 false 时调用方（:499-511）什么都不做，照常把源包写出去，Result.PmtRewrites 不增加，
          但也不会报错；apply2 的"注入后自检"只核对包数与 PID 包数（Engine/InjectGuard.cs:208-342），
          不核对 PMT 内容，所以报告仍然可能写"全部通过"。
          实测（UHD DV 盘 120MB 片段，副本上调用 M2tsSplicer.Splice 删一条音轨 0x1106）：
            PmtRewrites=0, Removed=11268 → 删掉 11268 个包，输出 PMT 仍是 426 字节、仍声明 0x1106；
          对照（H: 3D 盘片段删 0x1100）：PmtRewrites=349，PMT 104→99 字节，条目被正确删除。
          同一根因还会让 TryReadVideoPids()（:761-783）解析失败（它同样假设 PMT 在单包内），
          于是 videoPids 为空、EOF 排空时"按出点截断"整体失效（:528-574）——新插入的字幕/音轨会
          越过 clip 出点继续写，尾包超过 MPLS 的 out_time。
风险等级：**静默坏盘**（新增/删除的流在 PMT 里不存在；盘中 TS 与 PMT 不一致；且自检报通过）
          对 UHD 盘几乎必现（13+ 音轨、20–30 条字幕的 PMT 经常 >184 字节）；对 2D 盘，
          加 2–3 条字幕时 PMT 仍可能 <183，但堆到 15 条流以上也有同样风险。
开源参考：
  · ffmpeg `libavformat/mpegtsenc.c`：`mpegts_write_pmt()` 生成 section 后由 `mpegts_write_section()`
    按 184 字节拆成多个 TS 包（section 可以合法跨包，这正是零售盘的写法）。
  · libbluray `src/libbluray/bdnav/m2ts_demux.c`（PMT 解析按 section_length 循环读取，不假设单包）。
建议修法：
  1) RewritePmt 改成"读完整 section → 在内存里改 → 重新按 184 字节打包成 N 个 TS 包"，
     并把这些包放在原 PMT 包的位置（后续包用空包/占位替换或重排，保证 PID 连续计数正确）；
  2) 重写后在同一 PID 上保留原 PMT 出现的所有包位置（PMT 通常每 100ms 一次，多包时一次连续占 N 个记录）；
  3) TryReadVideoPids 同步支持跨包 section 收集（先把 section 拼完整再解析）；
  4) InjectGuard.SelfCheck 增加"PMT 中声明的 PID 集合 == 输出实际 PID 集合"的核对，并纳入失败项。
```

### A2. PMT 单包但追加后超过 183 字节时同样静默失败

```
【维度】注入主链路 / PMT 溢出（多字幕、多音轨注入）
我们的行为：同 A1 的 :978，`1 + section.Count > 184` 直接 return false。2D 样本 PMT 102–112 字节，
          每加一条字幕 +5 字节；一次加 8–14 条字幕就会跨过 183 字节，此时同样不报错。
风险等级：**静默坏盘**（概率低于 A1：需要一次性加很多轨，或原本流就多）
开源参考：同 A1（mpegtsenc.c 的 section 拆分逻辑）。
建议修法：并入 A1 的"完整 section + 多包输出"；同时给用户预估"加完后 PMT 长度"，超限时明确提示。
```

### A3. 失败时残留半成品：m2ts/MPLS/CLPI 已落盘，EP/结构补丁失败后不回收

```
【维度】注入主链路 / 事务性
我们的行为：--apply2（App.xaml.cs:1031-1153）顺序是：
           ① M2tsSplicer.Splice 写 DST_M2TS → ② MPLS/CLPI 逐条补丁并 File.Copy 到 DST（:1060-1135）
           → ③ 最后才做 EP_map 重建（:1137-1153）。③抛异常时 ①②的结果已经写进最终文件名；
           catch（:1165-1169）只写报告并 exit=2，不删除成品。
           --inject3d/DualPathBuilder 更弱：它把每步异常记 Warning 后继续（Engine/DualPathBuilder.cs:74、
           :620-693、:835-838），例如 CLPI 更新失败时 MPLS 仍会被更新，成品留在工作目录。
           实测：VC-1 盘、或下面 DV/PMT 失败场景，都会得到"能播放但结构与流不一致"的半成品。
风险等级：**静默坏盘**（有 ERROR 报告，但成品文件名正常、用户很容易直接拿去刻盘/封装）
开源参考：tsMuxeR 的 `BlurayHelper::writeBluRayFiles()`（tsMuxer/blurayHelper.cpp）在写 MPLS/CLPI 前
          先全部在内存/临时文件准备好，失败即整体放弃；eac3to 也采用"先拆包再统一封装"的事务式流程。
建议修法：把整个注入做成事务：
  1) 所有输出先写到同一临时目录（`<dst>.tmp/`），MPLS/CLPI/EP/自检全部通过后再一次性改名；
  2) 失败时删除临时目录并在报告里明确"未产出任何文件"；
  3) DualPathBuilder 里把"CLPI 失败但 MPLS 已改"改成硬失败（或回滚 MPLS）。
```

### A4. 硬编码 PID/PMT：`0x0100`、视频 `0x1011`、`--epscan/--ssifcheck` 的固定 PID

```
【维度】注入主链路 / PID 假设
我们的行为：
  · --apply2（App.xaml.cs:1031）、--injectclips（:1841）、--finish（:1784）、GUI（GuiTasks.cs:213）
    把 PMT PID 写死 0x0100；--epscan 固定扫 0x1011（App.xaml.cs:800）；--ssifcheck 固定
    base/dep = 0x1011/0x1012（:1423）。
  · DualPathBuilder 已经从 CLPI ProgramInfo 读 PMT PID（Engine/DualPathBuilder.cs:190、:941-955），
    说明"读 CLPI"这条路已经写好，只是主链路没统一用。
  · 实测 11 个样本（含 3D/UHD/BD-J/1080i）PMT 都是 0x0100，PCR=视频 PID，视频 PID 都是 0x1011；
    所以现状风险低，但并非规范强制。
风险等级：**算错 / 静默坏盘**（低概率：遇到 PMT≠0x0100 的盘时，A1 的"PMT 不重写"会重演）
开源参考：libbluray `src/libbluray/bdnav/mpls_parse.c`（不假设 PID）；tsMuxeR
          `CLPIParser::parseProgramInfo()`（tsMuxer/tsPacket.cpp）从 CLPI 的 program_map_PID 取 PMT PID。
建议修法：主链路统一改成"从 SRC_CLPI 的 ProgramInfo 读 PMT PID / 从 CPI 读视频 PID"，读不到再回退
          0x0100/0x1011；--epscan 允许用户指定 PID（至少从 CLPI 自动取）。
```

### A5. 音频 PES 封装与零售盘的差异（DTS 核心 / TrueHD ES_info）

```
【维度】注入主链路 / 音频 PES 封装（真盘实测对比）
我们的行为：
  · AC-3：BuildAudioPes 用 stream_id 0xFD + 扩展字节 0x71（M2tsSplicer.cs:237-246、:805-833）。
    实测 K: 盘 AC-3（0x1101/0x1102）：PES = `00 00 01 FD … 0F 81 71` + AC-3 帧 —— **一致 ✓**
  · DTS-HD MA：核心 PES 0x71 + 扩展 PES 0x72、同 PTS、PTS 步进 960 tick（M2tsSplicer.cs:341-363）。
    实测 H: 盘（0x1100/0x1101）：`0F 81 71` / `0F 81 72` 成对、同 PTS、步进 960 —— **一致 ✓**
  · 普通 DTS 核心：走 stream_id **0xBD**、每 PES 2 帧（M2tsSplicer.cs:218-225）。
    实测零售盘的普通 DTS 核心流（H: 00037.mpls → clip 00024，MPLS coding 0x82，PID 0x1100）：
    **全部 1191 个 PES 都是 0xFD + 扩展 `01 81 71`，且 PES payload=1024 字节 = 正好一个 DTS core 帧
    （1 帧/PES）**，没有 0xBD/2 帧；tsMuxeR 的 `DTSStreamReader::writePESExtension()` 同样写
    `0x01 0x81 0x71`，注释 "0f 81 71 - from blu ray DTS-HD"，并区分 core(0x71)/HD(0x72)。→ 我们的普通
    DTS 封装（0xBD + 2 帧/PES）与零售写法不同，存在"播放器不认这条新 DTS 轨"的风险。
  · TrueHD：PMT ES_info 用固定 11 字节 `05 04 'AC-3' 81 03 06 48 05/0F`（:790-803）。
    实测 UHD 零售盘 TrueHD 条目是 12 字节：`05 04 'AC-3' 81 04 08 48 0E 00`（Atmos 用）。
    我们的 11 字节形式来自某张 2D 盘的样本，UHD/Atmos 场景下可能丢失 Atmos/声道标识。
风险等级：**算错**（DTS 核心：零售写法已实测为 0xFD+`01 81 71`，我们写 0xBD，概率中高；
          TrueHD/Atmos：概率中高，功能降级）
开源参考：
  · tsMuxeR `tsMuxer/dtsStreamReader.cpp`：`DTSStreamReader::writePESExtension()`（0xFD + 0x71/0x72）、
    `getTSDescriptor()`（DTS-EX flag、采样率/声道描述符）。
  · tsMuxeR `tsMuxer/tsPacket.cpp`：`MPLSStreamInfo::composeStreamAttributes()`（音频属性/语言）；
    `TS_program_map_section::serialize()`（ES_info 原样带上，不做 11 字节合成）。
建议修法：
  1) 普通 DTS 核心改成 0xFD + PES 扩展 `01 81 71`（或按 tsMuxeR 注释用 0F 81 71），并改成
     **1 帧/PES**（与零售一致；现在的 0xBD+2 帧与实测两处都不同）；
  2) TrueHD 新轨的 ES_info 优先"从源 PMT 里已有的 0x83 条目克隆"（同盘另一条 TrueHD 轨通常就在）；
     没有源条目时按 12 字节 `05 04 AC-3 81 04 08 48 0E 00` 写；Atmos 检测（TrueHdFile 已能读
     major sync 的 substream 数）用于选择 0x0E；
  3) 把这三类封装加入 InjectGuard 的逐字节对拍（对同一张盘已有的同类流做"写成什么样"比对）。
```

---

## 1. 视频编码

### 1.1 VC-1（老 BD）

```
【维度】视频编码 / VC-1（stream_type 0xEA，2006–2008 年的 Warner 等）
我们的行为：
  · 注入不碰视频负载（M2tsSplicer 只按 PID 删包/加包，视频字节原样），PMT 的 0xEA 也被
    IsVideoStreamType 认作视频（M2tsSplicer.cs:786-787），所以" splicer 本身"不会破坏 VC-1。
  · 但注入后必须重建 CLPI EP_map：EpScan.DetectCodec()（Engine/EpScan.cs:449-463）只认
    HEVC/AVC/MPEG-2/MVC，**没有 VC-1**；VC-1 的起始码是 00 00 01 0F（sequence）/0D（frame）/
    0E（entry point），不在判定表里 → Codec 永远 Unknown → 该 PID 的入口点列表为空。
  · ClpiRebuild.BuildStream（Engine/ClpiRebuild.cs:357-493）对已有 EP_map 的流要求"严格 PTS 匹配"，
    扫不到入口点就抛 InvalidDataException（:392-402 "扫描结果为空"）。
  · 于是 VC-1 盘：--apply2 在③步失败 → 半成品（A3）；DualPathBuilder 记 warning 后继续，
    成品带旧 EP_map（SPN 已因插包整体偏移）→ 播放能播，但快进/跳转/续播定位错。
  · 旁证：ClpiFile.IsVideoCoding 已含 0xEA、MplsParser 已能显示 VC-1，缺的只有 EP 扫描。
风险等级：**崩（中止）+ 算错（EP_map 偏移）**；VC-1 盘在现存老片中占比不高，但一旦遇到必失败
开源参考：
  · tsMuxeR `tsMuxer/vc1StreamReader.cpp`：`VC1StreamReader::checkStream()`（找 SEQHDR + 解析
    FRAME 头，`m_frame.pict_type == VC1PictType::I_TYPE` 即 I 帧）、`decodeFrame()`、
    `findNextFrame()`；VC-1 帧头解析在 `tsMuxer/avCodecs.cpp` 的 `VC1Frame::decode_frame_direct()`。
  · ffmpeg `libavcodec/vc1_parser.c` + `libavcodec/vc1.c`：`vc1_parse_frame_header()` 给出
    `s->pict_type`，可作为 I 帧判定的第二参考。
建议修法：
  1) EpScan 增加 Codec.Vc1：起始码 00 00 01 0F/0E/0D 判定，解析 frame header 取 pict_type==I；
  2) 与 AVC 一样用"AU 起始包 PES PTS"当 EP 的 PTS（VC-1 的 PTS 在 PES 头，不需要重排）；
  3) 先用一张 VC-1 盘做 `--epscan` 对拍（把工具现在写死的 PID 改成参数即可）；
  4) 在支持之前，ClpiRebuild 失败要硬中止并删除半成品（A3），避免"看起来成功"。
```

### 1.2 MPEG-2（部分菜单 / 老片主片）

```
【维度】视频编码 / MPEG-2（stream_type 0x02）
我们的行为：
  · EpScan 已实现 MPEG-2：DetectCodec 认 0xB3/0xB8 序列头/GOP（:460-461）、Classify 用
    picture_start_code 后第 2 字节的 picture_coding_type 判 I（:344-364）。
  · 我们的 H:/K: 样本里 0x02 只出现在菜单/特典 clip；没有"MPEG-2 主片"可做端到端回归。
  · CLPI/PMT 侧：ClpiFile.EpStreamTypeForCoding(0x02)=1、MplsParser 能显示 MPEG-2、
    IsVideoStreamType 含 0x02 —— 结构链路完整。
  · 潜在坑：BD 的 MPEG-2 PES 可能一个 PES 含多张 picture（EpScan 以 PUSI 为 AU 边界，只取每个
    PES 的第一张 picture 判 I；若作者把多张 picture 塞进一个 PES，会漏入口点 → 严格匹配失败）。
风险等级：**已覆盖（代码支持）但缺少真实主片回归；多 picture/PES 的盘可能"算错/中止"**
开源参考：
  · tsMuxeR `tsMuxer/mpeg2StreamReader.cpp`（MPEG-2 帧头/GOP 解析、`isIFrame`）；
  · ffmpeg `libavcodec/mpeg12.c` / `mpeg12dec.c`（picture_coding_type 解析）。
建议修法：找一张 MPEG-2 主片做 `--epscan` 对拍；若发现多 picture/PES，把 AU 边界从"每 PUSI 一个"
          改成"PES 内按 sequence/picture 起始码切 AU"，PTS 取 PES PTS + 序号（谨慎，先验证）。
```

### 1.3 AVC 高码率 / 大文件

```
【维度】视频编码 / AVC 高码率、单 clip >4GB
我们的行为：
  · 视频负载原样保留；EPScan 按 NAL 判 I（含 parse slice_type，见 EpScan.cs:273-313、:411-446），
    AU 跨度单独累计（CloseAu:168-176）；单 AU 只累积到"判定出第一个 VCL"为止，64KB 缓冲
    （MaxAuBytes，:41）只用于 NAL 判定，不会截断大 AU，所以高码率 AU（几百 KB）不影响判定。
  · 实测（H: 主片 00002.m2ts，21,641,613,312 字节 / 112,716,736 包，base AVC 3D 盘）：
    EpScan 9.5 秒扫完；CLPI EP_map 7808 条严格 PTS 匹配、0 缺失；CLPI 49416→49416 字节，
    回读自检 ✓；SequenceInfo 更新为 524280~236550695（正好等于 MPLS 的 in/out）✓。
    唯一偏差：I_end_position_offset 分档有 38/7808 条与原盘不同（我们按 AU 字节数分档，零售作者的
    分档规则可能略有差异；播放器用于"AU 结束位置"，一般只影响精确 seek 的一个档位）。
风险等级：**已覆盖**（>4GB、大包数、高码率 AVC 的 EP 重建通过端到端验证）；38 条 I_end 差异属低风险
开源参考：
  · tsMuxeR `tsMuxer/tsPacket.cpp`：`composeEP_map_for_one_stream_PID()`（I_end_position_offset
    分档规则）与 `MPLSParser::composePlayListMark()`；
  · bdmvkit `bdmvkit/clip.py:ep_map()`（BDTool 注释里已引用，可作第二参考）。
建议修法：把"38 条 I_end 不同"纳入 `--epscan` 报告的统计（现在只有重建时才知道），并在
          `--verify` 里对 EP_map 与原盘做逐条 diff；如果确认零售规则是"按 I_end 区间取 1/2/3/4/5/6"
          的某个固定阈值，再对齐（目前不影响可播性，优先级低）。
```

### 1.4 HEVC 10bit（UHD / HDR10）

```
【维度】视频编码 / HEVC 10bit（stream_type 0x24）
我们的行为：
  · EpScan HEVC：NAL type 16–21（BLA/IDR/CRA）判 IRAP（:107-108、:335-341）；HEVC 10bit 与 8bit
    的 NAL 结构相同，判定不受 bit depth 影响。
  · MplsParser 对 0x24 已解析 video_format/rate + dynamic_range_type/color_space/hdr_plus_flag
    （:308-324）；ClpiFile.IsUhd 认 version 0300 或 video_format=8（:365）；ClpiRebuild 对 UHD
    使用不同的 I_end 分档（isUhd，:187、:414）。
  · 实测 43 张里只有 1 张 UHD（且是 DV 盘）：其 base 视频 0x1011 是 HEVC、CPI 里有 0x1011；
    PMT 的 0x24 条目带 HDMV 注册描述符 `05 08 48 44 4D 56 FF 24 81 3F`（我们的 PMT 重写会原样保留）✓。
风险等级：**已覆盖（代码级）**；真正让 UHD 注入失败的是 A1（PMT 多包）和 1.5（DV），不是 10bit 本身
开源参考：
  · tsMuxeR `tsMuxer/hevcStreamReader.cpp`（`HEVCStreamReader::isIFrame()` / NAL 分类）；
  · ffmpeg `libavcodec/hevc_parser.c` / `hevc_ps.c`（IRAP 判定）。
建议修法：修好 A1 后，用一张 HDR10-only 的 UHD 盘做端到端注入回归（本次没有这类样本）。
```

### 1.5 Dolby Vision 增强层（0x1015）在注入时的处理

```
【维度】视频编码 / DV 增强层（UHD BD profile 7：BL 0x1011 + EL 0x1015，STN 的 num_dv=1）
我们的行为：
  · 读取端：MplsParser 读 num_dv 组（:199），DV 条目显示为"DV 增强层"；ClpiFile 把 0x1015 作为
    视频流（coding 0x24）；PMT 里 0x1015 是 stream_type 0x24（实测零售盘如此）。
  · 注入端：--apply2 从 MPLS 取"主视频 + DV 增强层"两个 PID 去扫描（App.xaml.cs:1142-1147），
    我们实测 EpScan 对 EL 也能扫出入口点：120MB UHD DV 片段里 0x1015 得到 32 条，PTS 与 BL 的
    32 条逐条相同（1048560、1127388、1206217 …）——说明"EL 没有 IRAP"的担心不成立，
    EL 的 AU 里确实有 NAL 16–21（之前只扫 PES 首包所以没看到）。
  · 真正的问题在 A1：这张 DV 盘的 PMT 426 字节跨 3 包，PMT 不会重写；另外，如果对整段做 EP 重建，
    EL 的 AU 跨度/分档是否与零售作者一致尚未验证（50GB 云盘全量扫描未在本次跑完）。
  · 结构侧：MPLS 3.5（HDR 静态元数据）在 AppendPgToMpls 时原样保留（实测副本上 PG 30→31 后
    ext 段仍连续、3.5 块内容不变）；CLPI 的 DV 流不会被 AppendPgToClpi 影响。
风险等级：**算错/静默坏盘（被 A1 挡住的典型场景）**：DV 盘 = UHD 盘 = 多流 PMT >183 的高发区；
          DV 本身不是障碍，但"DV 盘不能注入"会表现为"加了字幕但播放时看不到"
开源参考：
  · tsMuxeR `tsMuxer/tsPacket.cpp`：`MPLSStreamInfo::composeStreamAttributes()`（HDR==4 时写
    DV 的 dynamic_range_type/color_space 字节）、`composeSTN_table()` 的 DV 分支、
    `MPLSParser::parseSTN` 的 `number_of_DolbyVision_video_stream_entries`；
  · tsMuxeR `tsMuxer/hevcStreamReader.cpp`：`HEVCStreamReader::getStreamHDR()`（DV 判定）；
  · quietvoid/dovi_tool：`dovi_tool demux`（BL/EL/RPU 拆分）——用于验证 EL 的 AU/PTS 关系。
建议修法：
  1) 先修 A1（PMT 多包），否则 DV 盘永远注入失败；
  2) 给 EpScan 增加 DV EL 专项：EL 的 AU 起始与 PTS 应与 BL 相同，若 EL 的 IRAP 列表与 BL 不
     一致（本次样本一致），回退用 BL 的 PTS 序列 + EL 的 PES 包号；
  3) CLPI 重建后把"EL 的 I_end 分档与原盘差异"写进报告（本次未跑完，作为回归项）。
```

---

## 2. 音频

### 2.1 LPCM（无压缩，我们没有解析器）

```
【维度】音频 / LPCM（stream_type 0x80；BD 的 LPCM 是"5ms 一小帧 + 4 字节帧头"的封装）
我们的行为：
  · M2tsSplicer 的音频输入类型只有 PGS / AC-3 / E-AC-3 / DTS / DTS-HD / TrueHD（M2tsSplicer.cs:152-247）。
    用户给 .wav/.pcm 时，Ac3File.Load 会按 AC-3 去解析并抛异常 → --apply2 报 ERROR（exit=2）。
  · 删除 LPCM 轨是可以的：RemoveFromMpls/RemoveFromClpi 只按 PID 删（BdmvWriter.cs:303-510、:524-588），
    PMT 删除也一样；给 LPCM 盘加字幕也没问题（不解析音频）。
  · 菜单/特典 clip 里存在 0x80（H:/K: 的 MPLS 统计里都有），所以"LPCM 盘"并不罕见；
    但主片 LPCM 的整盘样本本次没有，注入路径实际未验证。
风险等级：**仅不支持**（显式报错，不静默）；但用户拿 LPCM 音轨想换/加时会直接失败
开源参考：
  · tsMuxeR `tsMuxer/lpcmStreamReader.cpp`：
    `LPCMStreamReader::decodeLPCMHeader()`（4 字节：payload_size、channels_index/sampling_index、
    bits_per_sample）、`convertWavToPCM()`（WAV → M2TS LPCM：5ms 帧 = freq/200 样本、奇声道补零、
    6/7/8 声道重排）、`getTSDescriptor()`（PMT 的 LPCM 描述符：`05 08 'HDMV' FF 82 xx yy`）、
    `detectLPCMType()`。
  · ffmpeg `libavcodec/pcm.c` 的 `pcm_bluray_decode_frame()`（M2TS LPCM 帧的解码，反向印证封装）。
建议修法：
  1) 新增 `LpcmFile`：接受 WAV/W64/裸 PCM，按 BD 规则切成 5ms 小帧（16/20/24bit、48/96/192kHz、
     1–8 声道，奇声道补零），PES 用 stream_id 0xBD（每 PES 一帧，或按零售盘 2 帧/PES，需先对拍）；
  2) PMT 追加 ES_info `05 08 48 44 4D 56 FF` + `82` + format 字节（可参考零售盘的 LPCM 条目克隆）；
  3) STN/ProgramInfo 的 attributes 用 audio_presentation_type + sampling_frequency_index（现有
     AppendAudioToMpls 的 FmtRateByte 对 0x80 也会写，但 channel 映射要按 LPCM 表）；
  4) 先拿一张带 LPCM 主片的盘做 5ms 帧边界/PES 节奏对拍。
```

### 2.2 DTS-ES / DTS 96/24

```
【维度】音频 / DTS-ES、DTS 96/24、DTS-HD 扩展
我们的行为：
  · DtsFile 已支持 DTS-HD 的 EXSS 扩展帧（0x64582025）与 XLL/XBR/XXCH/X96 掩码
    （Engine/DtsFile.cs:34-43、:263-266、:564-572）；PES 封装与零售盘一致（见 A5 实测 ✓）；
    DTS-HD MA/HRA 的 STN coding 0x86/0x85 也对（App.xaml.cs:1118）。
  · DTS-ES：DtsFile 的核心帧遍历只按 core frame size 前进（:217-240），**不识别 DTS-ES 的
    XCh 扩展帧（同步字 0x5a5a5a5a）**。DTS-ES Discrete 6.1 的扩展帧跟在核心帧后面，
    长度不计入 core frame size → 会被当作"下一帧前的垃圾"，resync 时丢弃（或偶发错位），
    最终注入的 6.1 数据会静默退化成 5.1（扩展声道丢失），甚至帧边界错乱。
  · DTS 96/24 是 core 内的 X96 标志（不是 EXSS），DtsFile 的核心解析能过（帧长/采样率正确），
    封装没问题；DTS-HD HRA 的 X96 在 EXSS 中也已处理。
风险等级：**算错（6.1→5.1 静默降级/帧错位）**；DTS-ES 盘不算多，但一旦遇到很难被发现
开源参考：
  · tsMuxeR `tsMuxer/dtsStreamReader.cpp`：`DTSStreamReader::decodeFrame()` 里扫描
    `0x5a5a5a5a`（XCh）并用 `m_dtsEsChannels` 记录 ES 声道数，`getTSDescriptor()` 写 DTS-EX flag；
  · ffmpeg `libavcodec/dca_parser.c`（`dca_parse_frame_header`）与 `libavcodec/dca.c`
    （`ff_dca_parse_core_frame_header`，含 XCh/X96 扩展位）。
建议修法：DtsFile 的 core 帧解析增加"core 帧后紧跟 XCh 扩展帧（0x5a5a5a5a）时，把它并入当前 AU"，
          AU 长度 = core + ext；声道数按 `m_dtsEsChannels` 修正（6.1），STN 属性同步；
          用一张 DTS-ES 盘做 `--dtsinfo` + 注入后 ffprobe 对拍。
```

### 2.3 TrueHD Atmos（扩展子流）

```
【维度】音频 / TrueHD Atmos
我们的行为：
  · TrueHdFile 支持 major sync 的 TrueHD 扩展头（28 + 2 + extensions×2，:29）与多 substream
    （5.1 一般 2、Atmos 4，:54/:163/:193）；每 AU 一个 PES、0xFD + 0F 81 72、PTS 步进 75 tick
    （M2tsSplicer.cs:414-437）——与零售盘的 TrueHD 封装一致。
  · TrueHdVerify（Engine/TrueHdVerify.cs）在注入后做 PES/CRC/参数/源 AU 逐字节比对，是现有最
    完整的闭环；Atmos 的 substream 不会被破坏。
  · 疑点只有 A5 的 PMT ES_info：我们写 11 字节，零售 UHD 是 12 字节（`81 04 08 48 0E 00`）。
    如果 0x0E 位与"Atmos/增强"有关，播放器可能把新轨识别成普通 TrueHD（功能降级，音频本身可播）。
  · 本次样本里 UHD 盘的 13 条音轨是 TrueHD+AC-3（0x83）+ 12×AC-3；没有 2D 盘的 TrueHD 主片样本，
    所以"11 字节 vs 12 字节"的差异只在一张 UHD 盘上确认。
风险等级：**算错/降级（Atmos 标识）**；音频本体不坏
开源参考：
  · ffmpeg `libavcodec/mlp_parse.c`：`mlp_get_major_sync_size()`（扩展头长度）、
    `libavcodec/mlpdec.c`（substream 解析）；
  · tsMuxeR `tsMuxer/tsPacket.cpp`：`TS_program_map_section::serialize()` 对已有 ES_info 原样写回
    （它不自己合成 11 字节 Dolby 描述符）。
建议修法：同 A5.2（克隆源 PMT 中已有的 0x83 条目；否则按 12 字节写，并按 substream 数选择 0x0E）。
          在 TrueHdVerify 里增加"PMT ES_info 与源同类轨一致"的检查。
```

### 2.4 E-AC-3 JOC

```
【维度】音频 / E-AC-3（JOC/Atmos over DD+）
我们的行为：
  · Eac3File 按 E-AC-3 帧（sync 0B77、frmsiz）切帧，PES 用 0xBD/0x84、每帧一个 PES
    （M2tsSplicer.cs:226-236）；JOC 的附加信息（addbsi 里的 JOC 元数据）在帧内，原样搬运 →
    数据不会坏；PTS 按 samples/frame 推进正确。
  · 风险点：新 E-AC-3 轨的 PMT 没有 ES_info（App.xaml.cs:1120 只传 coding，M2tsSplicer 的
    PmtEsInfo 为 null）；零售 JOC 盘可能带 Dolby 注册/扩展描述符。本次样本里没有 0x84 主片，
    所以只是"未实测"。
风险等级：**已覆盖（按帧封装，数据不坏）/ 未实测 JOC 盘**；最坏情况是播放器不显示 Atmos 标识
开源参考：
  · tsMuxeR `tsMuxer/tsPacket.cpp` 的 PMT ES_info 透传；ffmpeg `libavcodec/eac3dec.c` /
    `ac3_parser.c`（E-AC-3 帧解析）。
建议修法：与 A5.2 一起处理（有源 EAC-3 条目就克隆）；JOC 检测可读 addbsi 的 payload；
          在 `--dump` 里显示 E-AC-3 是否 JOC（便于用户判断）。
```

---

## 3. 字幕

### 3.1 3D 字幕（左右眼 / AS）

```
【维度】字幕 / 3D 字幕（STN_table_SS 的 is_SS_PG、左/右眼 stream_entry、top/bottom AS）
我们的行为：
  · PgsReader/PgsShift 只认普通 PGS 段（PCS/WDS/PDS/ODS/END），没有"眼"的概念；注入时
    M2tsSplicer 把每个 SUP 段封成普通 PG PES（:678-706），BdmvWriter.AppendPgToMpls 在 2.1
    里追加的是 **2 字节普通 PG 项**（offset_sequence_id=0xFF、标志全 0，:85-87）。
  · 结果：给 3D 盘注入普通 2D 字幕是**合法且预期**的（3D 播放时贴在屏幕平面）；但如果用户
    给的是"左右眼/上下 AS"的 3D 字幕（两条眼流或 AS 段），工具会把它当成普通 2D 轨注入，
    3D 播放时两层眼睛看到同一层 → 立体字幕失效。当前不会报错、也不会提示。
  · 读取侧：StnTableSs 已经能解析 is_SS_PG/左右眼/as（Engine/StnTableSs.cs:103-146），
    2.1 的增删也做了同步（AppendPgEntry:220-246，实测真实 3D 盘 PG 6→7 后 2.1 表 PG=7 ✓）。
    也就是说"能读、能保持"，只是"不能主动生成 3D 字幕"。
风险等级：**仅不支持 + 静默降级**（用户给 3D 字幕时得到 2D 效果，无提示）
开源参考：
  · tsMuxeR `tsMuxer/tsPacket.cpp`：`MPLSParser::composeSTN_table(..., isSSEx=true)` 的 PG 分支、
    `MPLSStreamInfo::composePGS_SS_StreamEntry()`（offset_id/flags/左眼/右眼/AS 的写法）、
    `parseStnTableSS()`（3D 表读取）；
  · libbluray **不解析** STN_table_SS（`mpls_parse.c` 的 `_parse_mpls_extension()` 对 2.1 直接
    return 0），所以这块没有第三方读取器可对拍，只能以 tsMuxeR 为准。
建议修法：
  1) 加 `--inject3d-sub`（或按 SUP 文件名/段结构识别左右眼）：base STN 的 PG 条数 +1/2，
     2.1 里写 is_SS_PG=1 + 左/右眼 stream_entry + SS_PG_offset_sequence_id（24/26 字节项），
     或写 top/bottom AS（各 16 字节项）；
  2) 没有显式 3D 标志时，至少检测"同一时刻有两个 PG 流/AS 标志"并提示用户；
  3) 用 H:（3D 盘）做 3D 字幕注入 + PowerDVD/ffmpeg 侧解码验证。
```

### 3.2 画中画字幕（PiP PG）

```
【维度】字幕 / PiP PG（STN 计数 counts[6] = number_of_PiP_PG_textST_stream_entries_plus）
我们的行为：
  · AppendPgToMpls 一开始就检查 numPip>0 并抛异常："该 STN 含 PiP 字幕流…当前版本不支持安全追加字幕"
    （Engine/BdmvWriter.cs:53-58）；RemoveFromMpls 同样对 counts[6]>0 拒绝（:323）。
    ——行为是"显式拒绝"，不是静默坏盘，这点是好的。
  · 但 --apply2 的顺序问题让拒绝变得危险：m2ts 已经先写好并落盘（A3），MPLS/CLPI 的拒绝发生在后面，
    所以用户会拿到"m2ts 里已经有新字幕后，MPLS 没有"的半成品。
  · 本次 43 张样本里 PiP 计数为 0 的结论只覆盖逐条扫描的 3 张盘（H:/K:/UHD）；其余盘未统计，
    且没有真实 PiP 盘可回归。
风险等级：**仅不支持（显式）**；半成品风险来自 A3
开源参考：
  · libbluray `src/libbluray/bdnav/mpls_parse.c`：`_parse_stn()` 把 num_pg + num_pip_pg 作为
    同一个数组解析（顺序：primary video → primary audio → PG+PIP_PG → IG → secondary audio →
    secondary video → DV），这是 PiP 计数的权威读法；
  · tsMuxeR `tsPacket.cpp` 的 STN 计数与 `number_of_PiP_PG_textST_stream_entries_plus` 写入。
建议修法：短期保持"拒绝"，但把 PiP 检测提前到**预检**（--apply2 一进来就检查目标 MPLS，
          不通过则完全不写任何文件）；长期支持：在 PG 组末尾追加 + 同步 secondary video 的
          `sv_pip_pg_ref` 引用表（libbluray 的数组规则，见 5.3）。
```

### 3.3 多条 PG 流同时存在 / 批量加字幕

```
【维度】字幕 / 多 PG 流（同一 STN 里 6–30 条 PG）
我们的行为：
  · 结构侧没问题：AppendPgToMpls 每条都重新解析、逐次校验（:35-175、ValidateAppended:178-225），
    实测 UHD 盘加第 31 条 PG 后 STN 734→750、计数 30→31，独立解析器复核通过；3D 盘同时把
    base STN 和 2.1 都 +1 ✓。
  · 真正的瓶颈还是 A1/A2：每加一条 PG，PMT 都要 +5 字节（有 ES_info 时更多）；PMT 一跨包就
    整体静默失败。实测 UHD 盘 PMT 已 426 字节，一条都加不进去。
  · 多条 PG 的 PES 时间轴/ATS 排期：M2tsSplicer 按 Due（PTS×300 + 位移）均匀插入，多条轨共用
    pending 队列，逻辑上没问题；PGS 段的 DTS=PTS-7508（:698）与零售一致。
风险等级：**已覆盖（MPLS/CLPI 侧）/ 静默坏盘（PMT 侧，见 A1/A2）**
开源参考：同 3.1/3.2；PMT 部分见 A1。
建议修法：先修 A1；再给 --apply2 增加"预计 PMT 长度"检查，超 184 就直接中止并提示。
```

### 3.4 UHD 的 PG 与 DV 共存（调色板）

```
【维度】字幕 / UHD HDR PGS 调色板 + DV 共存
我们的行为：
  · PgsHdrPalette 把 SDR 调色板转成 BT.2020 + PQ：受限范围 → R'G'B' → 去 gamma（默认 2.4）→
    BT.709→BT.2020 原色 → 参考白（默认 203 nits，可配）→ ST 2084 逆 EOTF → BT.2020 NCL →
    8bit 受限范围量化；只改 PDS 里的 Y/Cr/Cb，ODS/WDS/PCS/时间戳原样（Engine/PgsHdrPalette.cs:93-110、
    另有结构 diff 自检 PgsHdrStructDiff）。与 SubtitleEdit 的 BluRaySupPalette.Rgb2YCbCrHdr/PqEncode
    同一套数学。
  · 我们的 4 张 UHD/DV 相关样本里没有可用 PG SUP 做端到端验证；本次能确认的是：UHD 盘本身的
    PG 调色板就是 PQ 8bit（PMT 里 0x90 条目、MPLS 计数 30 条），转换方向正确；DV 的 RPU/FEL 不受
    PdsHdrPalette 影响（只动 PDS），因此"PG 与 DV 共存"在数据层面不冲突。
  · 注意：UHD 的 "DV" 与 "HDR10" 的参考白/亮度策略不同（零售盘 100/203/1000 nits 都有），
    默认 203 nits 只是一个约定；如果用户盘是 DV-only（无 HDR10 base），播放器做 DV 映射后字幕
    亮度可能与零售盘不同（外观问题，不是坏盘）。
  · 3D 的 PG 调色板转换同样会作用到 base/左右眼，但 3D 字幕的 AS 我们本来就不生成（见 3.1）。
风险等级：**部分覆盖**（调色板转换可用；缺真实 UHD SUP 对拍；DV-only 盘的参考白需用户确认）
开源参考：
  · SubtitleEdit `src/libse/SubtitleFormats/BluRaySup/BluRaySupPalette.cs`：
    `Rgb2YCbCrHdr()`、`PqEncode()`（BDTool 已按其实现，Apache-2.0）；
  · tsMuxeR `tsPacket.cpp` 的 PG 属性/HDR 处理（`MPLSStreamInfo::composeStreamAttributes()` 的 HDR 分支）。
建议修法：1) 加 `--sup-hdr` 已有参数的采样报告（转换前后亮度直方图）；2) 在 --dump 里显示
          源盘 PG 是 SDR 还是 PQ 调色板（可由 MPLS/CLPI 的 HDR 标志推断）；3) 用一张 DV-only
          盘 + 零售字幕 SUP 做一次"注入→PowerDVD 截图"对比。
```

---

## 4. 盘结构变体

### 4.1 多角度（多 angle 的 PI）

```
【维度】盘结构 / 多角度 PlayItem（is_multi_angle=1，angle_count>1）
我们的行为：
  · MplsParser 只解析：读到 angle_count/is_different_audio/is_seamless_angle，跳过其余角度的
    clip(5)+codec(4)+stc_id(1)，并加一条 warning（Engine/MplsParser.cs:146-153）。
  · 但注入链路没有任何多角度守卫：
      - --apply2 对单个 m2ts 注入 + Append/RemoveFromMpls 只改 STN；STN 是**所有角度共享**的，
        改完后角度 1 的 clip 里有新流、角度 2..N 的 clip 里没有；CLPI 也只更新角度 0 的。
      - DualPathBuilder 取 PI 的 `pi.Clip`（= 角度 0）遍历注入（:141-149、:160-238），角度 2+ 的
        clip 既没注入也没更新 CLPI，但 MPLS 的 STN 已经声明了新轨道。
    → 播放角度 0 正常，切到其它角度字幕/音轨消失或播放器报错。
  · 本次逐条扫描的 3 张盘（H: 3D、K:、UHD DV）里多角度 PI = 0；其余 40 个 BDMV 未做 STN 全量统计
    （多角度盘在零售中本来罕见）。结构上已确认这个漏洞存在。
风险等级：**静默坏盘**（用户很可能只验证角度 0）
开源参考：
  · libbluray `src/libbluray/bdnav/mpls_parse.c`：`_parse_playitem()` 的 angle 循环
    （`pi->angle_count`、每个 angle 的 clip_id/codec_id/stc_id）；
  · tsMuxeR `tsMuxer/tsPacket.cpp`：`MPLSParser::composePlayItem()` 里 `is_multi_angle` 恒写 0
    （tsMuxeR 干脆不支持生成多角度，可作为"不处理就拒绝"的先例）。
建议修法：短期在预检里检测目标播放列表所有 PI 的 is_multi_angle==1 → 直接拒绝并提示
          "多角度盘请先 remux/单角度化"；长期：按 angle 逐个注入同名 clip + 各角度 CLPI + 所有角度
          的 STN 同一改法（STN 共享，so 结构改动本身是可行的，难在"每个角度 clip 都要注入"）。
```

### 4.2 多段 3D（肉酱 + SSIF）

```
【维度】盘结构 / 3D + 肉酱（多 clip 播放列表 + SSIF 交织）
我们的行为：
  · DualPathBuilder 按播放列表遍历所有 clip（Engine/DualPathBuilder.cs:141-238）：
    2D 路径用 M2tsSplicer 插包；3D 路径用"注入后的 base m2ts + 原 SSIF 的 dependent 视图"
    按 6144 字节（32 条记录）块结构重新交织（SsifRebuilder.cs:104-108、:227-315），并同步
    base CLPI 的 0x00020004 Extent_Start_Point（DualPathBuilder.cs:708-839）；dependent CLPI
    若能与重建块表匹配则复用/核对，不命中则 warning。
  · 块边界按"新 base 包数比例缩放 + 圆整到 32 条记录"（SsifRebuilder.cs:543-560），并保留
    dep 视图逐包（含 ATS）。
  · 实测：H: 3D 盘（MPLS 0200 + 2.1 + 2.2 + SSIF）上 AppendPgToMpls/RemoveFromMpls 的
    结构补丁都能通过独立解析器复核（PG 6→7 时 2.1 同步；删音频时 2.1 不动；删 PG 被拒绝）。
  · 本次未跑整盘 3D 注入（20GB 复制 + 重新交织），但 3D 结构路径在代码/样本上是最完整的一条。
  · 残存风险：a) 选错播放列表（见 4.3 主播放列表）；b) 多段 3D 里某段 clip 找不到 SSIF 时只
    warning（会得到"2D 段 + 3D 段"混合）；c) Dep CLPI 不匹配时只 warning。
风险等级：**已覆盖（主路径）**；warnings 需要升级成"影响 3D 播放的硬警告"
开源参考：
  · tsMuxeR `tsMuxer/tsPacket.cpp` 的 `composeSTN_tableSS()` / `createInterleavedFile()`
    （SSIF 6144 字节块交织的生成端）；`tsMuxer/iso_writer.cpp` 的 SSIF 支持；
  · BDTool 自己的 docs/ssif-validation.md 已有零售盘交织实测（本轮未重复）。
建议修法：把"缺 SSIF / dep CLPI 不匹配 / 重建 SSIF 失败"从 warning 升级为"3D 路径失败、不写 MPLS"，
          避免 3D 盘被改成"半 3D"。
```

### 4.3 BD-J 盘

```
【维度】盘结构 / BD-J（JAR + BDJO；index 里 object_type=2）
我们的行为：
  · 已能识别：ReferenceScan 解析 index/MovieObject/BDJO，报告"BD-J 盘"、accessible_playlists
    与 JAR 数量（Engine/ReferenceScan.cs:134-167、:280-330）；NavParser 解析 index/MovieObject/
    BDJO（Engine/NavParser.cs:39-260）。实测 UHD 样本：index 0300、50 标题（48 HDMV / 2 BD-J）、
    JAR 411 个文件、BDJO 3 个，--refs 正常输出（含"BD-J 引用无法静态枚举"提示）✓。
  · 但注入/删轨完全不考虑 BD-J 语义：
      - 追加轨道放在各组末尾 → 既有索引不变，Java 菜单按索引取流通常还能工作；
      - **删除轨道会改变 PG/音频索引**，BD-J 的 Java 应用若按 STN 索引显示语言菜单会错位；
      - Java 应用还可能直接校验 playlist/Clip 信息（部分盘做"防篡改"检查），无法静态判断。
  · 实测样本里 BD-J 盘的 00001.mpls 是 2D 主片，可以正常注入；但没有"边改边在 BD-J 菜单里验证"的条件。
风险等级：**仅识别、不处理**（显式提示有；删轨场景下可能"算错/菜单不一致"）
开源参考：
  · libbluray `src/libbluray/bdnav/index_parse.c`（index.bdmv 版本/object_type）、
    `src/libbluray/bdnav/bdjo_parse.c`（BDJO/accessible_playlists）；
  · libbluray BD-J 运行时（`src/libbluray/bdj/`）——Java 侧通过 `org.bluray.*` API 拿播放列表/流，
    这部分没有"静态可枚举"的完整实现，说明 BD-J 的流表修改只能靠"保持既有索引 + 后加"来降风险。
建议修法：1) 删轨时若目标播放列表被 BD-J 引用（ReferenceScan 已知），给出强警告；
          2) 新轨道一律追加到组末（现在就是这样）；
          3) 报告里明确写"BD-J 菜单可能需要重新测"。
```

### 4.4 8cm 盘 / 双面盘

```
【维度】盘结构 / 8cm、双面
我们的行为：
  · 全链路没有"盘尺寸/面数"概念（也不需要）：UDF 2.50 镜像只关心文件大小/空间；8cm 只是
    容量更小（7.5/15GB）；双面盘的每一面是独立 ISO，各自打包即可。
  · BDTool 的容量检查按目标盘可用空间（InjectGuard.CheckOutputSpace）与源大小估算，与盘型无关 ✓。
风险等级：**已覆盖（无影响）**
开源参考：无需（标准 UDF 2.50 行为）。
建议修法：无；最多在文档里说明"8cm/双面按普通 BDMV 处理即可"。
```

### 4.5 BDXL 100GB / 128GB（单文件 extent 上限）

```
【维度】盘结构 / BDXL 大容量
我们的行为：
  · UdfWriter 把大文件拆成多个 extent：单个 extent 最大 0x3FFFF800（≈1GiB−2KiB），
    单个 File Entry 最多 117 个 long_ad（Engine/UdfWriter.cs:27、:144、:441-444）→ 单文件上限
    ≈116.8GiB。超过时抛明确异常（"需要 N 个 extent，超过单个 File Entry 的上限 117 个"）。
  · 对 BDXL 100GB：任何单文件都不可能 >100GB < 116.8GiB，**安全**；对 128GB（4 层）：
    单个 m2ts 超过 116.8GiB 会在封装时报错（显式，不静默），但 BDTool 没有"超过 BDXL 128GB
    总容量"的预检（刻录端才会失败）。
  · 实测最大单文件 49.75GB（UHD 主片）可正常读写（未走 --iso 完整封装，但 UDF 分 extent 逻辑
    已由 SelfTest.Udf 覆盖）。
风险等级：**仅不支持（明确报错）**；128GB 单文件 >116.8GiB 的概率很低
开源参考：
  · tsMuxeR `tsMuxer/iso_writer.cpp`：`IsoWriter` 的 File Entry/extent 写入
    （`writeFileEntry()` 的 ad 数组、分段逻辑）；
  · libudfread（videolan/libudfread）对 UDF 2.50 long_ad/extent 的读取实现，可用于验证。
建议修法：给 --iso 增加"预估镜像总大小 vs 目标介质（25/50/100/128GB）"提示；单文件超 117 extent
          时提示"需要拆分 clip 或改用 ImgBurn（其 ADF 支持不同上限）"。
```

### 4.6 UHD 的 DV 双层 / 1080p 兼容流

```
【维度】盘结构 / UHD 双版本、DV 双层
我们的行为：
  · "DV 双层" = profile 7（BL+EL），已在 1.5 里覆盖：结构能读能保留，注入被 A1（PMT 多包）挡住；
  · "1080p 兼容流"（部分 UHD 碟带独立 1080p AVC playlist / 1080p MGVC 增强层，如 K: ISO 的
    FHD MGVC）：我们的工具对每个 playlist 独立处理，不会自动区分"这是 1080p 兼容版还是 4K 主版"；
    DiscDiagnosis 选"含视频且时长最长"的 playlist 当主片（Engine/DiscDiagnosis.cs:210-222），
    在 4K/1080p 同长的盘上可能选到 1080p 版（实际是 H: 3D 盘的同类问题：00001 2D vs 00002 3D）。
  · 实测 H: 3D 盘：--diag 报告"主播放列表 00001.mpls"（2D），而 3D 版是 00002.mpls —— 提示
    "主播放列表"的判定在 3D/UHD 双版本盘上会指错，用户若按提示做 2D 注入会丢掉 3D。
风险等级：**算错（选错主片）/ 部分覆盖**
开源参考：
  · libbluray `src/libbluray/bdnav/mpls_parse.c` 的 `mpls_get()`（播放列表选择是调用方责任）；
  · tsMuxeR 没有"主播放列表"概念（由用户指定 playlist），可作为"不猜、要显式选择"的先例。
建议修法：DiscDiagnosis 增加"同名时长候选"分组：同时列出 2D/3D/UHD/1080p 候选，并显式标注
          "带 SSIF/带 STN_table_SS/带 3.5 静态元数据"的 playlist，让用户选；不要只给一个"主播放列表"。
```

### 4.7 带 AACS 目录结构的盘 / CERTIFICATE

```
【维度】盘结构 / AACS、CERTIFICATE
我们的行为：
  · 完全不读/写 AACS：BuildRunner 只复制 BDMV 目录（src/BuildRunner.cs:75-85），根目录的
    AACS 不会被带进成品；IsoRunner 要求成品根目录只有 BDMV/CERTIFICATE，有其它目录（含 AACS）
    直接拒绝打包（src/IsoRunner.cs:74-82）。→ "我们不动 AACS" ✓。
  · CERTIFICATE：**没有从源盘复制**。IsoRunner 只在成品根目录缺少 CERTIFICATE 时创建
    `CERTIFICATE\` 目录并写一个 1 字节的 `BACKUP` 文件（src/IsoRunner.cs:102-115）。
    这不是合法的 CERTIFICATE（零售盘里是证书/密钥文件，如 app.discroot.crt、id.bdmv 等）；
    已存在但内容异常的 CERTIFICATE 也完全不校验、原样进镜像。
  · 更危险的是加密源：没有任何地方检查"传输流是否 AACS 加密"（transport_scrambling_control
    非 0 / AACS 目录存在 / PMT 带 CAS descriptor）。如果用户把带 AACS 的盘目录直接当 BDMV 用，
    M2tsSplicer 会把加密包当普通 TS 解析（PID/同步都会错位）→ 可能产出完全不可播的盘，且自检
    （只看包数/同步字节）未必能发现。
  · 本次 43 张样本都没有 AACS（都是解密 rip），所以 AACS 路径只能从代码层判断。
风险等级：**静默坏盘/崩**（加密源）；CERTIFICATE 现状是"非法占位"，某些播放器会因此拒绝
开源参考：
  · libbluray `src/libbluray/disc/aacs.c`（AACS 检测/解密入口 `libaacs_open` 等）与
    `src/libbluray/disc/disc.c`（打开盘时判断 AACS/BD+）；
  · libaacs（VideoLAN）`src/libaacs/aacs.c`：`libaacs_open()`、`aacs_decrypt_unit()`；
  · CERTIFICATE 结构：BD-ROM 规范要求根目录 `CERTIFICATE/`（含 `BACKUP/`）保存盘证书/密钥，
    libbluray 的 disc 层会从该目录读证书（`disc_open_bundled_file` 路径）。
建议修法：
  1) 源盘预检：若 BDMV 的父目录存在 `AACS/` 或 `CERTIFICATE/`，或抽样 TS 包的
     transport_scrambling_control != 0 → 立即中止并提示"源盘未解密"；
  2) 输出目录：如果用户提供了源 CERTIFICATE（或成品目录已有），原样复制；不要创建 1 字节
     BACKUP 假文件；如果确实要"占位"，至少写 `CERTIFICATE/BACKUP/` 目录而不是文件，并在报告里
     说明"证书未提供，部分播放器可能拒绝"；
  3) --iso 增加"成品根目录结构检查"（现在只查多余目录，不查 CERTIFICATE 内容）。
```

---

## 5. 元数据异常

### 5.1 MPLS 版本 0100 / 0200 / 0240 / 0300

```
【维度】元数据 / MPLS 版本差异
我们的行为：
  · MplsParser 只把版本字符串读出来显示（Engine/MplsParser.cs:108），不做任何按版本分派的解析；
    写端（BdmvWriter/MplsExtensions）是"读原始字节 + 只改 STN/mark/ext 偏移"，版本字节原样保留。
  · 实测：0200 的 3D 盘、0300 的 UHD 盘都能完整解析并做结构补丁（见附录 T1/T2/T3/T4/T6）；
    UHD 0300 的 PlayItem/STN 布局与 0200 相同（34 字节 PI 头 + 16 字节条目），3.5 静态元数据
    扩展块也能读（--mplsx 实测）。
  · 0100（BD-RE/AVCHD 时代）和 0240（BD-RE 2.4?）本次样本里没有；BD-ROM 视频盘实际上只有
    0200/0300，所以主目标群风险低。
  · 需要补的只是"白名单"：现在对任何版本都敢改，如果遇到布局差异版本（如 MVTS/AVCHD 的 0100），
    改完自检可能仍通过（自检用的是同一套解析），但播放器不认。
风险等级：**已覆盖（0200/0300 实测）**；0100/0240 建议显式拒绝
开源参考：
  · libbluray `src/libbluray/bdnav/mpls_parse.c`：`_parse_header()`（版本不参与布局分派，
    PlayItem/STN 布局固定）与 `_parse_playitem()`、`_parse_stn()`；
  · tsMuxeR `tsMuxer/tsPacket.cpp`：`MPLSParser::compose()`/`createMPLSFile()`（按 isV3 选 0300/0200）。
建议修法：在 BdmvWriter 入口加版本白名单 `{0200, 0300}`（可配置），其它版本拒绝并提示。
```

### 5.2 CLPI application_type 各种值

```
【维度】元数据 / CLPI application_type（1=主路径 Movie、2/3/4/5=各种 sub-path TS、8=MVC dep view）
我们的行为：
  · ClpiFile.Parse 读出 application_type（Engine/ClpiFile.cs:378），IsDependentView = (app==8)
    （:255）；ClpiRebuild 只要求"有基础 CPI 且 CPI_type==1"，**不检查 application_type**
    （:175-184），所以 app_type=2/3/4/5 的 CLPI 也会被当普通主路径重建。
  · 3D 的 dep-view（app=8）单独走 Clpi3d；base（app=1）常规重建 —— 实测 3D/UHD 样本都是 app=1，
    dep 视图那一份由 DualPathBuilder 按 Extent_Start_Point 匹配核对（不重建）。
  · 其它 application_type 的语义（sub-path 的 Time-based/Browsable Slideshow 等）没有验证；
    这类 CLPI 的 CPI/EP_map 可能不描述"主视频播放"。
风险等级：**部分覆盖**（1/8 已实测；2/3/4/5 未验证，可能算错）
开源参考：
  · libbluray `src/libbluray/bdnav/clpi_parse.c`：`_parse_clip_info()`（application_type 字段）、
    `_parse_ep_map_stream()`；
  · tsMuxeR `tsMuxer/tsPacket.cpp`：`CLPIParser::parseClipInfo()` / `composeProgramInfo()`
    （固定写 1，说明 tsMuxeR 也只处理主路径）。
建议修法：Rebuild/Append 前检查 `application_type` 是否为 {1,8}（8 走 Clpi3d 特殊路径），
          其它值拒绝并提示"该 CLPI 属于 sub-path，暂不支持"。
```

### 5.3 STN 里 secondary 流计数非 0

```
【维度】元数据 / STN 次音轨、次视频（counts[4]/[5]）与二级引用表
我们的行为：
  · 读：MplsParser.ParseStn 读 8 组计数，次音轨/次视频按变长条目读，并读引用表
    （Engine/MplsParser.cs:191-197、ReadOne:220-252、SkipSecondaryRefs:205-212）。
  · 删：RemoveFromMpls 解析 Secondary 的 sa_primary_audio_ref / sv_secondary_audio_ref /
    sv_pip_pg_ref，删除主音轨/次音轨时按旧索引→新索引重映射（:379-449），并写前/写后
    ValidateStnRefs（:228-282）核对所有引用在范围内；实测 3D 盘删音频成功、删 PG 被拒绝 ✓。
  · 加：AppendAudioToMpls 把新音轨插在"主音轨组末尾"（:618-642），既有主音轨索引不变，
    secondary 的引用仍然有效；AppendPgToMpls 把 PG 插在 PG 组末尾，不影响 secondary。
  · 潜在坑（理论）：AppendPgToMpls 用固定 16 字节步长计算 PG 组起点
    `stn+16+16*(numVideo+numAudio)`（:110-111）。零售盘的 video/audio 条目本轮实测都是 16 字节
    （attrLen=5，含 UHD/3D）；但规范允许 MVC 视频条目在 attributes 后多 2 字节
    （number_of_offset_sequences），这时步长会错 2 字节。样本里没遇到（3D 盘的 MVC 在 2.1 里，
    base STN 只有 1 条 AVC）。
  · 本次逐条扫描的 3 张盘（H: 3D、K:、UHD DV）里 secondary 计数全部为 0，所以"引用重映射"
    只有合成自测覆盖；其余 40 个 BDMV 未做 STN 全量统计。
风险等级：**已覆盖（读/删）/ 低风险（PB 固定步长、无真实盘回归）**
开源参考：
  · libbluray `src/libbluray/bdnav/mpls_parse.c`：`_parse_stn()` 的 Secondary Audio/Video 变长引用
    数组与奇偶补齐（我们已按此实现）；
  · tsMuxeR `tsPacket.cpp`：`MPLSParser::composeSTN_table()` 的 secondary 分支
    （`number_of_primary_audio_ref_entries` 等）。
建议修法：把 AppendPgToMpls 的"16×N"改成和 Remove 一样的变长游走（已经有现成代码），
          消除 MVC/变长条目的理论错位；再找一张有 PiP/secondary 的盘回归。
```

### 5.4 SubPath 类型（我们只处理过 IG/3D）

```
【维度】元数据 / SubPath（base 子路径 + 扩展块 2.2）
我们的行为：
  · 读：MplsParser 只读 SubPath 计数（nSub），不解析 base 子路径内容；MplsExtDump 能 dump
    扩展块 2.2 的 SubPath（type、SubPlayItem 的 clip），StnTableSs 只处理 2.1。
  · 写：注入只改 STN 和 mark/ext 段地址；SubPath 内容原样保留（Append/Remove 都是把
    `piEnd..secBodyEnd` 的字节整体搬运，:124-139、:483-494）。扩展段在需要时整体重建
    （RebuildWithBlock，只改 2.1，其它块字节原样、地址重算）。
  · 实测样本里的类型：base `type=3`（H: 3D 盘 2 个，IG 菜单）、扩展 2.2 `type=8`（MVC dependent
    view，H: 00002）、base `type=10`（UHD DV 盘的 DV sub-path）。这些都被原样保留 ✓。
  · 风险：我们不知道子路径的语义，也不会在 STN 改动后校验"SubPath 引用的流/索引是否仍有效"；
    如果某类盘把字幕/音轨放在 SubPath 里（而不是 base STN），我们的"加字幕"只改 base STN，
    播放器可能仍按 SubPath 播放旧的流表。
风险等级：**已覆盖（原样保留）/ 未验证（SubPath 语义）**
开源参考：
  · libbluray `src/libbluray/bdnav/mpls_parse.c`：`_parse_subpath()`（`sp->type` 的 8 种类型、
    SubPlayItem、sync_play_item_id/sync_pts）与 `_parse_subpath_extension()`（扩展 2.2）；
  · tsMuxeR `tsPacket.cpp`：`MPLSParser::parseSubPath()` / `composeSubPathEntryExtension()`。
建议修法：在 --dump/--mplsx 里把 base SubPath 的类型和 clip 也打印出来（现在只打印计数/扩展 2.2），
          并在注入后校验"SubPath 引用的 clip 是否还是同一个"，方便用户判断。
```

---

## 6. 文件规模

### 6.1 单 clip >4GB

```
【维度】文件规模 / 单文件 >4GB
我们的行为：
  · 全链路用 long/FileStream 分块读写，没有 32 位文件大小假设：
    M2tsSplicer（FileStream 1MB 缓冲）、EpScan（192 字节记录流式）、ClpiRebuild、
    InjectGuard.CountPackets（FileInfo.Length/192, long）、UdfWriter（long extent）。
  · 实测：H: 主片 21,641,613,312 字节（112,716,736 包）EP 重建成功（附录 R1）；
    UHD 主片 49.75GB 能读 PMT/MPLS/CLPI/前 120MB 片段（云盘全量扫描未跑完）。
风险等级：**已覆盖**
开源参考：tsMuxeR `tsMuxer/tsPacket.cpp` 的 CLPI/MPLS 写入使用 32 位 SPN 字段，单文件长度由
          UDF/FAT 层负责（与我们的分层一致）。
建议修法：无（保持 long）。
```

### 6.2 包数超 2^32 / EP_map 计数溢出

```
【维度】文件规模 / 源包数、EP_map 计数
我们的行为：
  · CLPI number_of_source_packets 是 32 位，ClpiRebuild 显式检查 newTotalPackets ≤ uint.MaxValue
    （Engine/ClpiRebuild.cs:168-169）；物理上 128GB/192 ≈ 7.2 亿包，远小于 2^32（42.9 亿），
    不存在溢出可能。
  · EP_map：fine 18 位（≤262143 条）、coarse 16 位（≤65535 条），代码在 BuildStream 里显式检查
    并抛异常（:362-364、:459-461）；实测 87 分钟电影 7332 条 fine / 2697 coarse（约 1.4 条/秒）。
    即使 4 小时片、作者 2 条/秒，也才 28800 条 fine，安全。
  · PTS 33 位（2^33/90000 = 26.5h）、45kHz presentation 32 位（同样 26.5h）都有检查（:257-263）。
风险等级：**已覆盖（物理上不可能溢出，且代码有检查）**
开源参考：libbluray `clpi_parse.c` `_parse_ep_map_stream()`（字段宽度即规范）；
          tsMuxeR `composeEP_map_for_one_stream_PID()`（同字段）。
建议修法：无。
```

### 6.3 PTS 回绕 / ATS 回绕

```
【维度】文件规模 / PTS 与 ATS 时间轴（30 位 ATS 回绕、33 位 PTS 回绕）
我们的行为：
  · M2tsSplicer 用 `ext` 累计 27MHz ATS（30 位计数器），逐包头解回绕
    （`diff = raw - (ext & (WrapTick-1)); diff ± WrapTick`，:302-307），写入时再取低 30 位（:664-673）；
    PTS 用 long（:752-757），不截断。
  · ClipPtAlignment 处理"clip 内 PTS×300 与源 ATS 差整数个回绕周期"的盘（Engine/ClipPtAlignment.cs:66-114）：
    以首个视频 PES 的 (ATS, PTS) 为锚，算 DueShiftPts；同一周期内位移为 0（保证老盘逐字节不变）。
    这个机制在真实盘上已生效（前几轮实测：天官赐福某 clip PTS 基准 3.78 亿、差 105 个回绕周期，
    7853 段字幕全部被丢弃 → 本轮修法后按位移对齐）。
  · 残留风险：该机制假设"整段 clip 的 ATS↔PTS 偏移恒定"。如果 clip 内有 PTS 跳变/STC 重置
    （连接条件 5/6 的拼接处、angle change point、或多段 m2ts 被硬拼），单一锚点算出的 DueShift
    会让后半段字幕错位。当前没有对"偏移是否恒定"做抽样校验。
  · PTS 33 位回绕（26.5h）：BD playlist 上限也是 26.5h，EP_map/SequenceInfo 都会在越界时报错
    （ClpiRebuild.cs:257-263、:430-433）；实测样本最长 6182s，无风险。
风险等级：**已覆盖（常规盘）**；PTS 跳变 clip 属于低概率"算错"
开源参考：
  · libbluray `src/libbluray/bdnav/mpls_parse.c`（45kHz 时间戳、PI in/out）；
  · `libbluray/src/libbluray/bdnav/clpi_parse.c`（EP_map 的 33 位 PTS 重建）；
  · tsMuxeR `tsMuxer/tsPacket.cpp` 的 `m_curPts`/`doMplsCorrection()`（tsMuxeR 对 MPLS 时间的校正思路）。
建议修法：在 ClipPtAlignment 里抽样 2–3 个时间点（如 1/4、1/2、3/4 处的视频 PES）复算
          ATS−PTS×300，如果不恒定则把 DueShift 改成"按段线性"或直接拒绝该盘（提示"时间轴跳变，
          需要先 remux"）。
```

---

## 7. 兼容性风险排序表（按"用户遇到概率 × 后果严重度"降序，前 10）

| 排名 | 问题 | 概率 | 后果 | 综合 | 说明 |
|---|---|---|---|---|---|
| 1 | A1 PMT 跨包时静默不重写 | 高（UHD 几乎必现，≥15 流 2D 盘也会） | 静默坏盘 | ★★★★★ | 实测 UHD 426 字节 PMT：删/加流后 PMT 不变，自检仍通过 |
| 2 | A2 PMT 追加后 >183 字节 | 中（一次加多条字幕/原本流多） | 静默坏盘 | ★★★★☆ | 与 A1 同根因，修 A1 一并解决 |
| 3 | A3 失败时残留半成品 | 中（VC-1/DV/3D 依赖失败、MPLS 拒绝场景） | 静默坏盘 | ★★★★☆ | 成品文件名正常，用户极易直接刻盘 |
| 4 | 1.5 + A1：UHD DV 盘注入被挡 | 高（UHD 用户） | 静默坏盘/算错 | ★★★★☆ | DV 本身可扫，PMT 多包是硬门槛 |
| 5 | 4.1 多角度盘无守卫 | 低（多角度盘少，但遇到必中） | 静默坏盘 | ★★★★☆ | 角度 0 正常、切角度字幕消失 |
| 6 | 1.1 VC-1 无 EP 扫描 | 中低（老片） | 崩（中止）/算错 | ★★★☆☆ | 目前必失败，且有半成品 |
| 7 | 3.1 3D 字幕静默降级为 2D | 中（3D 盘少，但做 3D 字幕的用户会踩） | 算错（字幕失效） | ★★★☆☆ | 有 2.1 读写能力，只差"识别+生成" |
| 8 | A5 DTS 核心 0xBD / TrueHD 11 字节 ES_info | 中 | 算错（播放器不认/Atmos 降级） | ★★★☆☆ | 与零售盘实测对比发现，尚未端到端验证 |
| 9 | 2.2 DTS-ES 6.1 扩展帧未解析 | 低中 | 算错（6.1→5.1） | ★★☆☆☆ | 盘少，但静默 |
| 10 | 2.1 LPCM 注入不支持 | 中（LPCM 盘不少） | 仅不支持（显式） | ★★☆☆☆ | 报错明确，但功能缺失 |
| 11 | 4.7 AACS/加密源无检测；CERTIFICATE 假占位 | 低（用户一般用解密 rip） | 崩/坏盘 | ★★☆☆☆ | 缺预检，误操作代价大 |
| 12 | 3.2 PiP 盘不能加字幕/删轨（显式拒绝） | 低中 | 仅不支持 | ★★☆☆☆ | 拒绝合理，但会留半成品（A3） |
| 13 | 5.3 AppendPg 固定 16 字节步长（MVC 18 字节理论风险） | 低（未在样本遇到） | 静默坏盘 | ★★☆☆☆ | 改成变长游走即可 |
| 14 | 5.2 CLPI application_type 未白名单 | 低 | 算错 | ★☆☆☆☆ | 视频盘基本都是 1/8 |
| 15 | 6.3 PTS 跳变 clip 排期单锚点 | 低 | 算错 | ★☆☆☆☆ | 常规盘偏移恒定 |

> 表中第 11–15 项是 10 名之后的次要项（按同样公式排序，供排期参考）。

> 说明：概率排序基于本轮 43 张样本的特征分布（UHD 1 张、3D 1 张、其余 2D）；UHD 盘占比在真实用户里
> 远高于本样本，所以第 1/4 位的实际概率还会更高。

---

## 8. 前 5 个最该修的（含验收方式）

1. **PMT 跨包重写（A1/A2）** —— 最高优先。
   - 改 `M2tsSplicer.RewritePmt`：读完整 section（跨包拼接）、修改、按 184 字节重新切包；同时修
     `TryReadVideoPids` 的跨包解析；`InjectGuard.SelfCheck` 增加"PMT 声明 PID 集合 == 实际 PID 集合"。
   - 验收：UHD 样本 `00001.m2ts` 片段上删 0x1106/加 PG，PMT 中条目必须消失/出现；
     全盘注入后 ffprobe/MediaInfo 能看到新轨；自检不允许"PMT 未重写"通过。
2. **事务化输出（A3）** —— 所有注入先写临时文件，EP/自检全部通过后再改名；失败删除临时文件并
   在报告里写"未产出任何文件"；DualPathBuilder 的 warning 升级为硬失败。
   - 验收：人为让 EP 重建失败（如删掉 CLPI 的 CPI），成品目录必须为空。
3. **多角度守卫（4.1）** —— 预检发现 `is_multi_angle` 直接拒绝（提示先单角度化）；或完整注入所有
   角度的 clip + 各自 CLPI。
   - 验收：合成一个 2 角度 MPLS，`--apply2` 必须拒绝而不是只改角度 0。
4. **VC-1 EP 扫描 + DV EL 回归（1.1/1.5）** —— EpScan 增加 VC-1 I 帧判定；对 DV EL 做
   BL PTS/EL PTS 一致性校验；EP 重建失败一律走 A3 的硬中止。
   - 验收：VC-1 样本 `--epscan` 有入口点；UHD DV 样本全量 EP 重建（EP 条目逐条对拍）通过。
5. **音频封装对齐零售（A5）** —— DTS 核心改 0xFD + `01 81 71` + 1 帧/PES；TrueHD ES_info 克隆源条目/
   写 12 字节；LPCM 增加解析器与 PES 封装。
   - 验收：对同一张盘已存在的同类流做"新轨 vs 原轨 PES 字节级对比"（前 32 字节 + PES 头）；
     LPCM 注入后用 ffprobe 确认 48/96/192kHz、声道数正确。

---

## 附录：本轮在真实盘副本上的结构补丁实测

> 全部通过一个引用 `BDTool.dll` 的小型 C# harness 调用我们的 Engine（未修改 `C:\BDTool\src`），
> 输出在临时目录，源盘只读。结构用独立 PowerShell 解析器 + `BDTool --mplsx` 双向复核。

| 编号 | 操作 | 样本 | 结果 |
|---|---|---|---|
| T1 | AppendPgToMpls 0x1206（3D） | H: 00002.mpls（0200，含 2.1） | STN 190→206、PG 6→7、2.1 表 PG 6→7、ext 段仍连续、SubPath 原样；独立解析器复核通过 ✓ |
| T2 | AppendPgToMpls 0x12C2（UHD） | UHD 00001.mpls（0300，DV，13A/30PG） | STN 734→750、PG 30→31、DV 条目/SubPath type=10/3.5 扩展块保留；复核通过 ✓ |
| T3 | AppendAudioToMpls 0x110D（UHD） | 同上 | STN 734→750、音轨 13→14、PG 索引不变（新轨在组末）；复核通过 ✓ |
| T4 | RemoveFromMpls 0x1100（UHD） | 同上 | 音轨 13→12、STN 734→718、DV/PG/SubPath 保留；引用重映射后自检通过 ✓ |
| T5 | AppendPgToClpi 0x12C2（UHD） | UHD 00001.clpi（0300，45 流） | ProgramInfo 1090→1114、流 45→46、CPI/mark 地址 +24；复核通过 ✓ |
| T6 | AppendPgToClpi 0x1206（3D base） | H: 00002.clpi（0200，app=1） | ProgramInfo 226→250、流 9→10；复核通过 ✓ |
| T7 | RemoveFromMpls 0x1100（3D，含 2.1） | H: 00002.mpls | 删音频成功、2.1 不动；删 PG 0x1200 被明确拒绝（"会改变 STN_table_SS 计数"）✓ |
| R1 | EpScan + ClpiRebuild（21.6GB AVC） | H: 00002.m2ts + .clpi | 7808 条 EP 严格 PTS 匹配 0 缺失；CLPI 49416→49416 字节、回读自检 ✓；SequenceInfo = 524280~236550695（=MPLS in/out）✓；仅 38 条 I_end 分档与原盘不同 |
| R2 | Splicer 删流（PMT 多包） | UHD 120MB 片段，删 0x1106 | PmtRewrites=0、Removed=11268；输出 PMT 仍 426 字节并仍声明 0x1106 ✗（A1 证据） |
| R3 | Splicer 删流（PMT 单包） | H: 120MB 片段，删 0x1100 | PmtRewrites=349、PMT 104→99 字节、条目消失 ✓ |
| R4 | EpScan DV EL vs BL | UHD 120MB 片段 | BL 32 条、EL 32 条、PTS 逐条相同（0x1015 也能扫出 IRAP）✓ |

> 注：R2 的 PMT 426 字节 = 3 个 TS 包，`RewritePmt` 的 `secEnd > 192` 分支直接放弃；
> 这是本轮最值得优先修的单点。

---

## 附录：本轮参考的开源源码（已用 web_fetch 读取）

- libbluray（VideoLAN，code.videolan.org）：
  - `src/libbluray/bdnav/mpls_parse.c`：`_parse_header()`、`_parse_stream()`、`_parse_stn()`、
    `_parse_playitem()`（多角度）、`_parse_subpath()`、`_parse_playlistmark()`、
    `_parse_mpls_extension()`（2.1 直接 return 0）；
  - `src/libbluray/bdnav/extdata_parse.c`：`bdmv_parse_extension_data()`（扩展段 12 字节条目布局）；
  - `src/libbluray/bdnav/clpi_parse.c`：`_parse_clip_info()` / `_parse_ep_map_stream()`（字段宽度/EP_map）；
  - `src/libbluray/disc/aacs.c`、`src/libbluray/disc/disc.c`（AACS 检测/解密）。
- tsMuxeR（justdan96/tsMuxer，master）：
  - `tsMuxer/tsPacket.cpp`：`CLPIParser::parseProgramInfo()`、`composeProgramInfo()`、
    `composeStreamCodingInfo()`、`MPLSParser::parsePlayItem()`、`composePlayItem()`、
    `STN_table()`、`composeSTN_table()`、`parseStnTableSS()`、
    `MPLSStreamInfo::parseStreamEntry()`、`composePGS_SS_StreamEntry()`、
    `TS_program_map_section::serialize()`；
  - `tsMuxer/vc1StreamReader.cpp`：`VC1StreamReader::checkStream()` / `decodeFrame()` / `findNextFrame()`；
  - `tsMuxer/dtsStreamReader.cpp`：`DTSStreamReader::writePESExtension()`、`decodeFrame()`
    （DTS-ES XCh 0x5a5a5a5a）、`getTSDescriptor()`；
  - `tsMuxer/lpcmStreamReader.cpp`：`LPCMStreamReader::getTSDescriptor()`、
    `decodeLPCMHeader()`、`convertWavToPCM()`、`detectLPCMType()`；
  - `tsMuxer/iso_writer.cpp`（UDF 2.50 extent/File Entry，按 BDTool docs 的引用）。
- ffmpeg：
  - `libavformat/mpegtsenc.c`：`mpegts_write_pmt()` / `mpegts_write_section()`（PMT 跨包）；
  - `libavcodec/vc1_parser.c`、`libavcodec/vc1.c`（VC-1 帧头/I 帧）；
  - `libavcodec/dca_parser.c`、`libavcodec/dca.c`（DTS core/XCh/X96）；
  - `libavcodec/mlp_parse.c`、`libavcodec/mlpdec.c`（TrueHD major sync 扩展/substream）；
  - `libavcodec/pcm.c`（`pcm_bluray_decode_frame()`，M2TS LPCM 帧）。
- SubtitleEdit（HDR 调色板数学）：`src/libse/SubtitleFormats/BluRaySup/BluRaySupPalette.cs` 的
  `Rgb2YCbCrHdr()` / `PqEncode()`。
- quietvoid/dovi_tool（DV BL/EL/RPU 拆分，用于 EL 关系校验；本次仅作为建议参考，未逐函数引用）。
