# 蓝光 字幕 / 音轨处理 开源生态调研报告

> 目的：为 BDTool（C#/WPF 蓝光编辑工具）寻找可借鉴、可引入的开源实现，覆盖 **PGS/SUP 编解码**、**字幕渲染为 PGS**、**AC-3 / E-AC-3 / TrueHD / DTS-HD 解析与编码**、**音轨延迟对齐**、**字幕时间轴处理** 五个方向。
>
> - 调研日期：2026-11-29
> - 数据口径：Star 数量级来自 `img.shields.io` 徽章（`api.github.com` 在本机网络被限流，403）；许可证来自各仓库 LICENSE 或 GitHub 许可证徽章；版本号来自 release 徽章。**未 clone 任何仓库，未修改 `C:\BDTool\src`**。
> - 结论按"对 BDTool 的借鉴价值"排序，共 **18 个主条目 + 7 个附录条目**。

---

## 0. 摘要（TL;DR）

| 结论 | 内容 |
|---|---|
| 最值得立刻移植的代码 | **SubtitleEdit**（C#，MIT，其中 `src/libse/BluRaySup/BluRaySupParser.cs` 文件头为 Apache-2.0）——现成的 C# PGS/SUP 解析器、RLE 解码、调色板/淡入淡出处理逻辑，可直接移植进 BDTool。 |
| 最值得对标的 PGS 编码器 | **SUPer**（Python，GPL-3.0）——按 PGS 解码器模型做显示集调度、调色板更新、丢事件控制，支持 `--bt 601/709/2020` 与 PES+MUI 输出，是目前开源最强的 BDN→SUP 编码器。 |
| 我们 TrueHD+AC-3 伴轨交织的直接参照 | **thdmerge 1.2**（C，GPL-3.0，4★）+ **TD-Audio-Tools**（C++ GUI 封装）。关键事实：**伴轨可以是静音单声道 AC-3，码率 ≥ 64 kbps 即可**。 |
| 纯代码 AC-3 编码器 | **有**：`oxideav-ac3`（Rust，MIT，含完整 base AC-3 编码器 + E-AC-3 编码器）；另有 `aften`（C，FFmpeg 派生，CLI）与 FFmpeg 的 `ac3enc`（LGPL）。若只需静音伴轨，其实**不需要编码器**（见 §1.1 与 §6 批次 A-2）。 |
| HDR/UHD 亮度映射的 PGS 工具 | 编码方向**没有**一体化开源工具；解码/校验方向有 **ProofPGS**（Python，GPL-3.0）——完整 BT.2020+PQ → BT.709 管线、`clip`(203 nit)/`reinhard` tone map、SDR/HDR 自动判别。SUPer 只能选 BT.2020 **矩阵**，不做亮度映射。 |
| DTS-HD MA 的 EXSS 帧解析 | **有**：FFmpeg `libavcodec/dca_exss.c`（LGPL-2.1，Copyright foo86，源自 dcadec），完整解析 EXSS 头、nassets、asset descriptor、CORE/XBR/XXCH/X96/LBR/XLL 分量偏移与 `hd_stream_id`。 |
| 最大空白 | ① 没有"ASS → UHD PGS（含 HDR 亮度编码）"的开源一体化工具；② 没有 C# 版 AC-3 编码器；③ 没有专门做"PGS 双语合并"的开源项目（需自研布局）。 |

---

## 1. 三个"点名问题"的直接回答

### 1.1 有没有纯代码实现的 AC-3 编码器（替代 ffmpeg 生成伴轨）？

**有，而且不止一个，但都不是 C#。**

| 方案 | 语言/许可 | 说明 |
|---|---|---|
| `oxideav-ac3` | Rust / **MIT** | 唯一 MIT 的完整实现：base AC-3 编码器（acmod 1/0…3/2+LFE、5-fbw 耦合、D15/D25/D45 指数刷新策略、§8.2.2 瞬态检测、双 CRC）+ E-AC-3 编码器（AHT/SPX/增强耦合）。README 给出 5.1 448kbps 约 **25.6× 实时**、与参考编码器同码率对比表。 |
| `aften` | C / LGPL-2.1（镜像标注；上游历史为 GPL，引入前须核实） | 经典 A/52 编码器，源自 FFmpeg 的 `ac3enc`，CLI 即可用。 |
| FFmpeg `libavcodec/ac3enc.c` | C / LGPL-2.1 | 事实标准参考实现，BDTool 目前正是通过 ffmpeg 进程调用。 |

**对 BDTool 的现实建议**：伴轨（companion track）绝大多数场景只需要**静音 AC-3**（硬件播放机只为兼容性存在）。thdmerge 明确写明 *"input.ac3 can be a silent and mono stream; the ac3 bitrate must be equal to or greater than 64 kbps"*，所以：
- **最优解**：不编码，直接预置一个 CRC 正确的静音 AC-3 帧，按 1536 samples/帧重复拼接（48 kHz 下每帧字节数 = 码率/250，如 640 kbps → 2560 B/帧 ≈ 32 ms/帧）。零依赖、零进程。
- **需要非静音伴轨时**：调用 `oxideav-ac3`（MIT，可嵌入/可作 sidecar）或保留 ffmpeg；不建议为此自研 C# 编码器。

### 1.2 有没有支持 HDR/UHD 亮度映射的 PGS 渲染器？

**没有"一体化"的；分两半，各有可用件。**

- **编码侧（我们缺的一半）**：`SUPer` 只支持选择矩阵 `--bt 601|709|2020`（UHD 用 2020），不做 PQ/亮度映射；`ass2bdnxml` / `avs2bdnxml` 只输出 SDR 域 BDN。**"先把 sRGB 文字渲染成图、再编码到 BT.2020+PQ 调色板"这一步没有现成开源实现，需要自研。**
- **解码侧（可借鉴全部换算公式）**：`ProofPGS` 把整条反向管线写清楚了：
  ```
  BT.2020 YCbCr(limited) → BT.2020 矩阵 → PQ EOTF(线性化)
    → BT.2020 → BT.709 色域映射 → tonemap → sRGB gamma → PNG
  ```
  并在 README 给出可直接复用的判据：
  - HDR 参考白落在 **Y=143**（SDR 白是 Y=235）；彩色文字 SDR 金色 Y=178 在 PQ 解读下会变成约 4800 nit，从而证伪 HDR。
  - `clip` 模式：三通道**同比缩放**到峰值 203 nit 参考白（避免单独裁红通道导致橙色偏黄）；`reinhard` 为软衰减。
  - 过滤规则：alpha 低于约 12.5% 的条目视为淡入、不参与判别；无任何像素引用的 "ghost" 调色板条目不参与判别。
  - 深色图形：最亮通道须在 PQ 下达到约 150 nit（码值 0.55）才认 HDR，且需持续 500 ms 稳定、源 PQ 峰值波动 ≤ 0.015。

**对 BDTool 的落地**：UHD 字幕 QC 用 ProofPGS 的思路（甚至直接进程调用它）判 SDR/HDR 与原盘视频动态范围是否匹配；UHD 编码走 "自研 PQ 编码 + SUPer 的 `--bt 2020`" 组合，白色应取 Y≈143 而不是 SDR 的 235。

### 1.3 有没有能处理 DTS-HD MA 的 EXSS 帧的解析实现？

**有，最权威的是 FFmpeg 的 `libavcodec/dca_exss.c`（LGPL-2.1，Copyright foo86，源自 dcadec）。** 已逐行确认，其解析路径为：

1. EXSS 头：32 bit sync、8 bit user bits、2 bit `exss_index`、1 bit `wide_hdr`、`header_size = get_bits(8 + 4*wide_hdr) + 1`、CRC 校验、`exss_size_nbits = 16 + 4*wide_hdr`、`exss_size`。
2. 静态字段：参考时钟、帧时长、timecode、`npresents`、`nassets`、active EXSS mask、mixing metadata（`nmixoutconfigs`/`nmixoutchs`）。
3. 资产：`asset_offset` / `asset_size` 逐个累加并做越界检查 → `parse_descriptor()` 解析 asset 描述符（`asset_index`、24 bit 语言码、文本、`pcm_bit_res`、采样率、`nchannels_total`、`one_to_one_map_ch_to_spkr`、扬声器掩码、重映射集、`coding_mode`）。
4. `coding_mode`：`0` 多编码分量（`extension_mask` 位域 CORE/XBR/XXCH/X96/LBR/XLL/RSV1/RSV2）、`1` 纯无损（强制 XLL，即 MA）、`2` LBR（DTS Express）、`3` 辅助。
5. `set_exss_offsets()` 依次算出 `core_offset / xbr_offset / xxch_offset / x96_offset / lbr_offset / xll_offset`，并检查每段 `size` 不越界；无损资产再读 `hd_stream_id`（3 bit）。

> 对 BDTool（已有 `src/Engine/DtsFile.cs`）意味着：若要校验/解析 DTS-HD MA 的扩展子流（而不是只搬字节），照这个顺序实现即可；注意 `npresents > 1`、`nassets > 1` 在 FFmpeg 里是 `AVERROR_PATCHWELCOME`，即现实码流基本单资产单表现。

---

## 2. 总览表（按借鉴价值降序）

| # | 名称 | GitHub | Star | 语言 | 许可证 | 一句话 |
|---|---|---|---|---|---|---|
| 1 | SubtitleEdit | https://github.com/SubtitleEdit/SubtitleEdit | 15k | C# | MIT（`libse/BluRaySup/*` 文件头 Apache-2.0） | 全能字幕编辑器，含可直接移植的 C# PGS/SUP 解析器与图形字幕导出，有 `seconv` CLI。 |
| 2 | SUPer | https://github.com/cubicibo/SUPer | 53 | Python | GPL-3.0 | BDN XML+PNG → 合规 SUP/PES+MUI 的 PGS 编码器，带解码器模型级流控。 |
| 3 | thdmerge 1.2 | https://github.com/filler56789/thdmerge_1.2 | 4 | C | GPL-3.0 | TrueHD 与 AC-3 帧交织成单流的原始实现（Donald Graft）。 |
| 4 | truehdd | https://github.com/truehdd/truehdd | 266 | Rust | Apache-2.0 | TrueHD/MLP 低层解析+解码+合规校验 CLI（v0.6.3）。 |
| 5 | oxideav-ac3 | https://github.com/OxideAV/oxideav-ac3 | 2 | Rust | **MIT** | 纯 Rust AC-3/E-AC-3 解码器 + 编码器，零 C 依赖。 |
| 6 | dcadec / FFmpeg dca_exss | https://github.com/foo86/dcadec （现行：https://github.com/FFmpeg/FFmpeg/blob/master/libavcodec/dca_exss.c） | 128 | C | LGPL-2.1 | DTS（含 DTS-HD MA XLL）解码器；EXSS 解析的事实标准实现。 |
| 7 | tsMuxer | https://github.com/justdan96/tsMuxer | 1.1k | C++ | Apache-2.0 | TS/M2TS/BD 复用与 BD authoring，含 TrueHD+AC-3 core、DTS core 提取、音轨 shift。 |
| 8 | ProofPGS | https://github.com/matthane/ProofPGS | 1（很新） | Python | GPL-3.0 | PGS 检查/PNG 导出，带完整 HDR→SDR 色彩管线与 SDR/HDR 自动判别。 |
| 9 | BDSup2Sub | https://github.com/mjuhasz/BDSup2Sub | 248 | Java | Apache-2.0 | 位图字幕转换/缩放/延迟/帧率转换/forced 编辑的老牌工具，CLI 全功能。 |
| 10 | libpgs | https://github.com/matthane/libpgs | 3 | Rust | Apache-2.0 OR MIT | PGS 抽取/编码/变换库 + CLI，MKV Cues 索引直跳，NDJSON 往返（v0.6.0）。 |
| 11 | Spp2Pgs | https://github.com/subelf/Spp2Pgs | 91 | C++ | GPL-3.0 | ASS 等经 `ISubPicProvider` 渲染成 HDMV PG 流（`PgsEncoder`+`FrameStream`）。 |
| 12 | avs2bdnxml | https://github.com/koroban/avs2bdnxml | 26 | C++ | GPL-3.0 | AVS(RGBA) → BDN XML/SUP，含缓冲区优化分图与事件切分选项。 |
| 13 | ass2bdnxml | https://github.com/cubicibo/ass2bdnxml | 23 | Python | 未标注 | ASSA → Sony BDN XML+PNG（SUPer 的官方上游）。 |
| 14 | libass | https://github.com/libass/libass | 1.2k | C | ISC | ASS/SSA 渲染器事实标准（VSFilter 兼容），可作自研渲染后端。 |
| 15 | alass | https://github.com/kaegi/alass | 1.5k | Rust | GPL-3.0 | 基于音频的字幕自动同步（常量偏移、分断、帧率差异）。 |
| 16 | pysubs2 | https://github.com/tkarabela/pysubs2 | 455 | Python | **MIT** | 字幕文本库（ASS 内部模型 + SRT/VTT/TTML…），shift/重定时 + CLI。 |
| 17 | pgsrip | https://github.com/ratoaq2/pgsrip | 83 | Python | **MIT** | PGS → SRT（MKVToolNix + Tesseract OCR）。 |
| 18 | delaycut | https://github.com/darealshinji/delaycut | 33 | C++ | GPL-3.0 | AC-3/DTS/MPA/WAV 延迟修正与切割，顺带修 CRC。 |

附录（价值较低或仅作旁证）：`mbolaric/pgs`（Rust PGS 解析，MIT，1★）、`monyone/pgs.js`（TS，MIT，2★）、`Arcus92/libpgs-js`（浏览器 PGS 渲染，MIT，14★）、`Sec-ant/BDSupReader`（TS 解析器，21★，许可证未标注）、`aften`（C，AC-3 编码 CLI）、`stuckj/mkvdup#148`（TrueHD+AC3 AU 边界切分的工程笔记）、`gmipf/sync-offset-tool`（FFT/互相关测音轨偏移）。

---

## 3. 逐项点评

### 3.1 SubtitleEdit —— 最直接可复用的 C# 实现 ★★★★★

- **URL / 语言 / 许可**：https://github.com/SubtitleEdit/SubtitleEdit ｜ C# (.NET) ｜ 仓库 LICENSE 为 **MIT**（Copyright (c) 2026 Nikolaj Olsson）；但 `src/libse/BluRaySup/BluRaySupParser.cs` 文件头为 **Apache-2.0**（"Copyright 2009 Volker Oth, converted to C# by Nikse"），即源自 BDSup2Sub 的代码。两种许可都与 MIT 目标项目兼容（Apache-2.0 需保留版权/NOTICE）。
- **它做什么**：字幕编辑器；支持直接编辑/导出 Blu-ray SUP、BDN XML、VobSub、DVB 图形字幕（无需 OCR），文本字幕可渲染成 Blu-ray SUP / BDN-XML 等图形目标；命令行工具 `seconv` 提供相应批处理与 "image output styling"。
- **可借鉴的具体点**（已读源码确认，全部是 C#，可直接搬）：
  - **SUP 段循环**：`.sup` 头 13 字节（`"PG"` + 4B PTS + 4B DTS + 1B 类型 + 2B 长度）；类型 `0x14` PDS / `0x15` ODS / `0x16` PCS / `0x17` WDS / `0x80` END。Matroska 的 PGS 轨道是**裸段流**（无 PG 头），代码用 `ParseRawPgsSegmentStream` 处理，并把 Matroska block 重新包成 `.sup` 再统一解析（含跨 block 拆段、段 PTS 取起始 block 时码）。
  - **PGS RLE 解码**（`SupDecoder.DecodeImage`）：`00 00` 换行（`ofs = ofs / w * w`，且 `xpos < w` 时 `ofs += w`）；`00 4x xx` = 长零串；`00 8x yy` = x 个 y；`00 cx yy zz` = xyy 个 z；`00 xx` = 连续 xx 个 0；其他 = 单像素。对畸形流做了 span 越界钳制。
  - **调色板**：每项 5 字节（index,Y,Cr,Cb,A）；**索引 0xFF 恒为全透明**；alpha 低于常量 `AlphaCrop=14` 时把 Y 置 16、Cr/Cb 置 128（避免缩放算法污染）；检测到 alpha 变小即判定"淡出"并打补丁；**BT.601 还是 709 按画面高度推断**（`UsesBt601(Size.Height)`）。
  - **ODS 分片**：首片 11 字节头（含 width/height），续片 4 字节头；`segment.Size < 11 / < 4` 有防御式返回（否则 `new byte[Size-11]` 会抛 OverflowException 直接中断整份解析）；最后按序拼回。
  - **淡入淡出导致的重复显示集合并**：相邻显示集时间差 < 10、尺寸相同、位图字节完全相同 → 分组，取组内中间一张并合并起止时间；并有 `QualifiesForMerge` 的时长/调色板条数/宽高启发式，避免误并真正不同的字幕。
- **边界/坑**：`EpochStart` 会清空 `bitmapObjects`/`palettes`；`PaletteUpdate` 的显示集**忽略 ODS**（只更新调色板）——这点很多自研实现会漏。
- **引入判断**：**最高优先级**。把 `libse/BluRaySup/*`（及极少的 `libse` 公共类型）移植进 BDTool 的 `src/Engine`，替换/补齐现有 `PgsReader.cs` 的容错与"淡出合并"逻辑；SkiaSharp 依赖可替换为 `System.Drawing`/`ImageSharp` 或直接只取 RLE+palette 逻辑。保留 Apache-2.0 头声明即可商用；或直接调 `seconv` 做对拍测试。

### 3.2 SUPer —— PGS 编码器的事实参考 ★★★★★

- **URL / 语言 / 许可**：https://github.com/cubicibo/SUPer ｜ Python ｜ GPL-3.0 ｜ release 标签 v0.3.0（main 分支更活跃）。
- **它做什么**：只吃 Sony BDN XML + PNG，输出 `.sup` 与/或 `PES+MUI`（专业 authoring 用）。内置多种量化器（Qtzr / Pillow / HexTree / PILIQ=libimagequant），并按 PGS **解码器模型**做带宽与调度控制。
- **可借鉴的具体点**：
  - **显示集调度**：`--compression`（两次事件间的最小时间余量，决定是否插入 acquisition）、`--acqrate`、`--ahead`（提前解码以减少丢事件）、`--extra-acq`（调色板动画后强制刷新）、`--redraw-period`（长事件定期重绘）。
  - **对象/调色板策略**：`--allow-normal`/`--prefer-normal` 决定"只更新一个对象"还是"两个都刷"；`--palette` 强制全调色板；`--layout 0/1/2` 的 epoch/window 定义（推荐 2=opportunist，编码缓冲安全）。
  - **码率与合规**：`-m/--max-kbps` 用于**测试**输出是否超出预算（不是码率整形）；`--ssim-tol` 用 **SSIM** 给位图分类以决定能否复用对象/做动效；`-q` 选量化器（质量 PILIQ > Qtzr > HexTree >> Pillow）。
  - **UHD**：`-b/--bt` 可选 `2020`，即输出 UHD 色彩矩阵；**但不做 PQ/亮度映射**。
  - `--ssim-tol`、`--log-to-file -10` 会输出"过滤决策"清单（丢事件/对象重定义），非常适合做回归对比。
- **边界/坑**：输入只能是 BDN XML；事件被丢弃是"合规换质量"的正常行为（需要看日志确认丢了多少）；需外部 `pngquant`/`libimagequant` 才能拿最高画质。
- **引入判断**：GPL-3.0 → **不得把代码并入 BDTool**，但**可以（推荐）作为独立 CLI 调用**（`supercli.py`），把它当作 UHD/复杂特效字幕的"第二编码器"，与现有 `sub2sup` 双轨对拍（比较：字节数、丢事件数、播放机兼容性）。

### 3.3 thdmerge 1.2 —— TrueHD+AC-3 交织的原始实现 ★★★★☆

- **URL / 语言 / 许可**：https://github.com/filler56789/thdmerge_1.2 ｜ C ｜ GPL-3.0 ｜ 4★。GUI 封装：https://github.com/KSSW/TD-Audio-Tools （C++，**未标注许可证**，3★，`Core.dll` 原作者 Donald Graft）。
- **它做什么**：把 TrueHD 流与 AC-3 帧交织成一条流，供硬件蓝光机兼容播放。
- **用法/规则（README 原文）**：
  - `thdmerge input.thd input.ac3 output.thd+ac3 [-t]`；`-t` = 把长流截断到短流长度。
  - **AC-3 可以是静音单声道**；**AC-3 码率必须 ≥ 64 kbps**。
- **可借鉴的具体点**：
  - 交织以 **TrueHD AU** 为单位：沿 AU 长度头走边界，在"AC-3 帧应当出现"的位置按 1536 samples/帧（48 kHz = 32 ms）节奏插入 AC-3 帧；不要把 AC-3 sync（`0B 77`）当字节模式全局搜索（见附录 7.7 mkvdup 的坑）。
  - 伴轨不需要真实内容，只需要"时间上对齐、格式合法"的 AC-3 帧序列。
  - 长度不一致的策略（截断）与"伴轨码率下限"是两条容易漏的工程约束。
- **引入判断**：GPL-3.0 → 只作**行为参考**（算法 50 行以内，可自行重写为 C#）。BDTool 的 `Ac3Creator.cs` + TrueHD 注入路径可照此改为 AU-aware 交织，并直接生成静音 AC-3 帧（见 §6 批次 A-2）。

### 3.4 truehdd —— TrueHD 解析/校验的现代参考实现 ★★★★☆

- **URL / 语言 / 许可**：https://github.com/truehdd/truehdd ｜ Rust ｜ Apache-2.0 ｜ 266★ ｜ v0.6.3。库 crate：`truehd`。
- **它做什么**：TrueHD/MLP 低层解析 + 解码 + 合规校验 CLI（`decode` / `info` / `verify`）。
- **可借鉴的具体点**：
  - **AU 分组与 major sync**：解析器把每帧转成 access unit；`Parser::reset_for_next_major_sync` / `Decoder::reset_for_next_major_sync` 在坏流上丢弃状态、从下一个 major sync 恢复——这正是我们"注入后时间轴不能漂"的稳健策略。
  - **表现（presentation）选择**：`--presentation 0..3 / all / max`，第 3 表现即 Atmos 对象音频（`.atmos`/`.atmos.audio`/`.atmos.metadata` 三件套）；对多表现流"单遍共享子流解码"。
  - **合规校验**：`verify` 输出带 **规则 ID + 严重级 + AU/bit 位置** 的诊断、每条规则的计数、FIFO 峰值 vs 上限、无缝分支点（branch points）统计，并给出 `CONFORMANT, NOT DISC-AUTHORABLE` 这种"码流合法但不可压盘"的判定——**这正是 BDTool 注入后自检最需要的一类检查**。
  - 损坏帧以静音填充、保持样本数与时间戳不漂；`--json` 输出结构化结果便于自动化。
- **边界/坑**：项目自述 "Experimental / not for production"；`verify` 的盘片规则与编解码规则是两套。
- **引入判断**：Apache-2.0 兼容 MIT。**推荐以 CLI 形式接入**（`--json` 解析结果），作为"TrueHD 注入后校验器"；不必移植 Rust 代码。

### 3.5 oxideav-ac3 —— 唯一 MIT 的 AC-3/E-AC-3 编解码器 ★★★★☆

- **URL / 语言 / 许可**：https://github.com/OxideAV/oxideav-ac3 ｜ Rust ｜ **MIT** ｜ 2★（新项目）。
- **它做什么**：按 ATSC A/52:2018（= ETSI TS 102 366）实现 AC-3 与 E-AC-3 的**解码 + 编码**，零 C 依赖。
- **可借鉴的具体点**：
  - **编码器实现细节**：多声道（1/0 … 3/2.1）、指数刷新 cadence 的 D15/D25/D45 策略选择（按实测比特代价）、5-fbw 通道耦合、§8.2.2 瞬态检测（4 阶 Butterworth 8 kHz 分频，所有 fbw 通道同步切换、切换块及其后一块禁用 dither）、LFE 7 个 bin、每通道 `fsnroffst` 调优、§7.2.2.1.1 全零偏移特例、§7.10.1 双 CRC。
  - **码流元数据面**：`dialnorm`、`compr`、`dynrng`、`bsmod`、`cmixlev`、`surmixlev`、`dsurmod`、`langcod`、`copyright` 等 BSI 字段可写——伴轨若需要设置 dialnorm（蓝光要求）会用到。
  - **帧长表**（§5.4.1 / Table 5.18）与 CRC-16（poly `0x8005`）是多路复用时必需的常量表。
  - 性能参考：5.1 448 kbps 编码约 25× 实时；`equal_rate.rs` 给出与参考编码器的同码率 SNR 对比表（可作质量基线）。
- **引入判断**：MIT，**可直接移植算法**（但代码量以万行计，若只要静音伴轨则不必）。建议：先用它生成一次标准静音帧样本 → 固化进 BDTool 资源；需要真编码时以 CLI/sidecar 调用，长期再考虑移植。

### 3.6 dcadec / FFmpeg dca_exss —— DTS-HD MA 的 EXSS 参考实现 ★★★★☆

- **URL / 语言 / 许可**：https://github.com/foo86/dcadec （已 deprecated，作者并入 FFmpeg）｜ 现行：https://github.com/FFmpeg/FFmpeg/blob/master/libavcodec/dca_exss.c ｜ C ｜ LGPL-2.1 ｜ dcadec 128★。
- **它做什么**：DTS Coherent Acoustics 解码器，支持 core / ES / 96-24 / HR / **MA 无损 7.1 192 kHz** / 内嵌 2.0·5.1 downmix；EXSS 解析后来成为 FFmpeg 的实现。
- **可借鉴的具体点**：见 §1.3 的 5 步解析路径（EXSS 头 → 静态字段 → asset 表 → descriptor → 分量偏移/hd_stream_id）。重点边界处理：
  - `header_size` 依赖 `wide_hdr`（`8 + 4*wide_hdr` bit 编码 +1）；`exss_size_nbits = 16 + 4*wide_hdr`。
  - 每段 `*_size` 都要和剩余 `size` 比较，越界即 `AVERROR_INVALIDDATA`。
  - `coding_mode == 1`（纯无损）时 `extension_mask` 被强制为 XLL——**MA 帧的最短判定路径**。
  - 核心重同步：dcadec README 的 `-l` 宽容模式与 FFmpeg 的坏帧跳过策略，可参考用于我们遇到坏 EXSS 时不中断整轨。
- **引入判断**：LGPL-2.1 → 不复制代码进 MIT 项目；可作为**规格文档**逐字段重写（字段级事实不受版权保护），或以独立进程/动态链接方式使用。BDTool 的 `DtsFile.cs` 建议补：EXSS 头解析 → 资产表 → 判断是否 MA(XLL) → 取 `hd_stream_id`。

### 3.7 tsMuxer —— 蓝光复用的工程约束大全 ★★★★☆

- **URL / 语言 / 许可**：https://github.com/justdan96/tsMuxer ｜ C++ ｜ Apache-2.0 ｜ 1.1k★ ｜ 项目已于 2.7.0 停止开发。
- **它做什么**：EVO/VOB/MPG/MKV/MP4/TS ↔ M2TS 复用，可 authoring 成合规 BD/AVCHD，支持 BD-3D。
- **可借鉴的具体点**：
  - **TrueHD 必须保留 AC-3 core**（README 原文："please note TrueHD must have the AC3 core intact"）——与我们的伴轨工作直接对应。
  - **从 DTS-HD 抽 DTS core**、**音轨 shift**、muxing fps 手动/自动、H.264 level 修改、多文件 join。
  - TS 复用的 PID/PES 封装、interleave 缓冲、BD 的 stream 类型与 `mpls`/`clpi` 一致性约束（BDTool 已有 `MplsParser.cs`/`ClpiAdjust.cs`，可用 tsMuxer 的产物对拍）。
- **边界/坑**：已知 TrueHD 1.0 + AC-3 的 interleave 有问题（issues #674，社区改用 thdmerge）；不支持的：MPEG-4 ASP、Opus、24-bit DTS Express。
- **引入判断**：Apache-2.0 兼容；但项目停更，**只作参考/对照工具**（其输出可直接用来验证 BDTool 的 mux 结果），不建议把代码并入。

### 3.8 ProofPGS —— HDR/UHD 字幕色彩管线的唯一详尽文档 ★★★★☆

- **URL / 语言 / 许可**：https://github.com/matthane/ProofPGS ｜ Python ｜ GPL-3.0 ｜ 很新（1★，但 README 技术密度极高）。
- **它做什么**：检查/导出 PGS：逐轨判 SDR/HDR，按正确色彩管线导出 PNG（`auto`/`compare`/`hdr`/`sdr`/`validate`）。
- **可借鉴的具体点**：§1.2 的全部判据与公式；另外两条工程细节：
  - 判别基于**字幕自身调色板颜色**而不是视频流元数据（字幕可能来自别的片源），并用 ffprobe 的视频动态范围做"不匹配徽章"提示。
  - 输入可以是 `.sup`、`.mkv`、`.mk3d`、`.m2ts`；底层通过 `libpgs` 子进程 NDJSON 流式取显示集（no temp files）。
- **引入判断**：GPL-3.0 → 只借鉴公式与阈值（公式/常数可自由使用，代码不可复制）；或直接 CLI 调用做 QC。**这是我们 UHD 字幕功能唯一可参考的"亮度映射"资料。**

### 3.9 BDSup2Sub —— 位图字幕时序/几何语义的经典 ★★★☆☆

- **URL / 语言 / 许可**：https://github.com/mjuhasz/BDSup2Sub ｜ Java ｜ Apache-2.0 ｜ 248★。
- **它做什么**：Blu-ray SUP / BDN XML / HD-DVD SUP / VobSub / DVD-SUP 互转；缩放（bilinear→bicubic→Lanczos3/Mitchell）、加固定延迟、帧率转换（PAL speedup）、forced 标记、裁边、去 fade。
- **可借鉴的具体点**：
  - **延迟（delay）与帧率转换**的语义：`delay` 为所有时间戳加常量；fps 转换同时缩放进/出点；"同步到输出帧率"是第三种模式（两者不要混）。
  - 强制标记（forced）批量设置/清除、单条字幕排除导出、矩形擦除（erase regions）、`even-Y`/裁边约束。
  - **它的 C# 转写就是 SubtitleEdit 的 `libse/BluRaySup`**——所以对 BDTool 而言，**直接用 §3.1 的 C# 版即可**，BDSup2Sub 留作语义对照与"为什么这么处理"的注释来源。
- **引入判断**：Apache-2.0 兼容；Java 不便嵌入，**只做语义参照 + CLI 对照**（`BDSup2Sub.jar` 有完整命令行）。

### 3.10 libpgs —— 最干净的 PGS 数据模型 + 往返 CLI ★★★☆☆

- **URL / 语言 / 许可**：https://github.com/matthane/libpgs ｜ Rust ｜ Apache-2.0 OR MIT ｜ 3★ ｜ v0.6.0。
- **它做什么**：从 MKV/M2TS/SUP 抽取、编码、变换 PGS；库 + CLI。
- **可借鉴的具体点**：
  - **MKV Cues 索引直跳**：只读字幕所在 cluster（`CueRelativePosition` 做簇内定位），典型 40 GB remux 只读 <1%，无 Cues 才退化为顺序扫描；M2TS 用二分收敛、SUP 用码率估算。**BDTool 若做"只抽字幕轨"，这是正确做法。**
  - **`DisplaySetBuilder`**：从零构造显示集，自动 RLE 编码、自动按 PGS 规范**分片大位图到多个 ODS**。
  - **NDJSON 协议**：`stream` 输出每行一个显示集（含 `composition`/`windows`/`palettes`/`objects`，位图 base64），`encode` 读回写 `.sup`，可 `stream | python | encode` 往返。这是**跨语言解耦的范本**，BDTool 可照抄协议做插件。
  - 时间范围过滤（`--start/--end`）在指定区间直接 seek，不预读。
- **引入判断**：Apache-2.0/MIT 双许可 → 代码可参考/移植；但它是 Rust，**建议以 CLI 接入或只借协议设计**。

### 3.11 Spp2Pgs —— ASS→PGS 的 C++ 管线范本 ★★★☆☆

- **URL / 语言 / 许可**：https://github.com/subelf/Spp2Pgs ｜ C++ ｜ GPL-3.0 ｜ 91★。
- **它做什么**：把 ass 等文本字幕经 `ISubPicProvider` 渲染成 HDMV PG 流（.sup）；仓库自述含 `PgsEncoder`（写 pgs 文件）与 `FrameStream`（读字幕并渲染成图）。
- **可借鉴的具体点**：
  - **分层**：字幕提供者（ISubPicProvider）→ 逐帧位图（FrameStream）→ PGS 编码器（PgsEncoder）→ PES/SUP。与 BDTool 现有 `sub2sup` 调用链同构，可作为"自研渲染+编码"的结构模板。
  - 与 VSFilter 系渲染结果一致（很多人用它与 avs2bdnxml 对拍），**是很好的"标准答案"用来验证我们的 ASS 渲染**。
- **引入判断**：GPL-3.0 → 不并入；作 Windows 侧对照工具（同为 Windows 项目，编译成本低）。

### 3.12 avs2bdnxml —— 缓冲区约束下的分图/切事件策略 ★★★☆☆

- **URL / 语言 / 许可**：https://github.com/koroban/avs2bdnxml ｜ C++ ｜ GPL-3.0 ｜ 26★。
- **它做什么**：AviSynth(RGBA) → BDN XML+PNG 或直接 `.sup`。
- **可借鉴的具体点**（命令选项就是工程经验）：
  - `-b buffer-opt`：**按 PG 缓冲区限制切分图像**（最值钱的策略）；`-u ugly` 允许"难看"的切法以解缓冲问题；`-z stricter` 更严格的 SUP 写出检查（可能牺牲优化换兼容性）。
  - `-s split-at` / `-m min-split`：超长事件按帧切分及最小片段长度。
  - `-e even-y`（强制偶数 Y）、`-a autocrop`（自动裁剪）、`-p`（8bit 调色板 PNG）、`-x/-y` 局部帧偏移、`-d t-offset`（按帧或非丢帧时码整体偏移）、`-F` 全 forced。
- **引入判断**：GPL-3.0 → 只借策略；其 `-d` 的"帧数或 HH:MM:SS:FF 两种偏移输入"与我们 `SupShiftWindow` 的交互设计可以对齐。

### 3.13 ass2bdnxml —— SUPer 的官方上游 ★★☆☆☆

- **URL / 语言 / 许可**：https://github.com/cubicibo/ass2bdnxml ｜ Python ｜ **未标注许可证**（务必先确认！） ｜ 23★。
- **它做什么**：ASSA → Sony BDN XML + PNG。
- **可借鉴的具体点**：ASS 事件 → BDN `<Event InTC/OutTC><Graphic X Y Width Height>` 的映射、裁剪框计算、帧率时码生成；是"ASS→BDN→SUP"两段式的粘合层。若 BDTool 要接 SUPer，这个转换器是必备上游。
- **引入判断**：**无许可证 → 不可复制代码**；仅作行为参考或用其输出做格式样例。若只是要 BDN，可自研（格式简单，§3.12 README 内有完整 XML 样例）。

### 3.14 libass —— ASS 渲染的事实标准 ★★☆☆☆

- **URL / 语言 / 许可**：https://github.com/libass/libass ｜ C ｜ **ISC** ｜ 1.2k★。
- **它做什么**：ASS/SSA 可移植渲染器，**基本兼容 VSFilter**。
- **可借鉴的具体点**：字体回退/选择、行布局（对白、竖排、旋转）、描边/阴影、`\p` 绘图、位图输出 API。若要"自研 ASS→PGS"（摆脱 sub2sup），libass 是唯一现实选择，且 ISC 许可天然兼容。
- **引入判断**：ISC 可商用；C API 需 P/Invoke 或用社区的 .NET 封装。**短期不建议替换 sub2sup**，但可先用 libass 做"渲染对拍"来定位 sub2sup 的偏差。

### 3.15 alass —— 音轨↔字幕自动同步 ★★☆☆☆

- **URL / 语言 / 许可**：https://github.com/kaegi/alass ｜ Rust ｜ GPL-3.0 ｜ 1.5k★ ｜ v2.0.0。
- **它做什么**：命令行字幕同步；自动修正常量偏移、广告插入/导演剪辑造成的分断、以及**不同帧率**导致的漂移；语言无关。
- **可借鉴的具体点**：
  - 用**音频 VAD（语音活动检测）**做参考信号，与字幕行的时间分布做**分段动态规划**，`--split-penalty`（0–1000，默认 7；5–20 实用）控制"引入/删除分断"的代价；`--no-splits` 退化为纯平移（很快）。
  - 效果数据：同步后 50% 行误差 <50 ms、80% <100 ms、90% <400 ms。
  - 架构上 `alass-core`（算法库）与 `alass-cli` 分离，适合被别的工具调用。
- **引入判断**：GPL-3.0 → 进程调用；**可给 BDTool 提供"检测字幕与音轨偏移"的一键功能**（输入：参考音轨/视频 + 待校字幕，输出：偏移值，再由我们自己的 shifter 应用）。

### 3.16 pysubs2 —— 文本时间轴操作的标准库 ★★☆☆☆

- **URL / 语言 / 许可**：https://github.com/tkarabela/pysubs2 ｜ Python ｜ **MIT** ｜ 455★。
- **它做什么**：字幕文件编辑库；内部统一转 ASS 模型，支持 SRT/MicroDVD/MPL2/TMP/WebVTT/TTML/SAMI 与 Whisper 字幕。
- **可借鉴的具体点**：`SSAFile.shift(s=...)` 的统一时间平移语义；CLI `pysubs2 --shift 0.3s *.srt`、`--to srt`；对"野生"字幕语法的健壮解析（时间戳毫秒、逗号/句点、BOM、编码）。
- **引入判断**：MIT；**思路可照搬到 C#**（BDTool 已有 `SupShiftWindow`，文本侧可做同样的 shift/帧率换算）。CLI 适合做批处理脚本。

### 3.17 pgsrip —— PGS→SRT 的 OCR 流水线 ★★☆☆☆

- **URL / 语言 / 许可**：https://github.com/ratoaq2/pgsrip ｜ Python ｜ **MIT** ｜ 83★。
- **它做什么**：PGS 字幕 → SRT（依赖 MKVToolNix 与 tesseract-ocr + tessdata）。
- **可借鉴的具体点**：显示集 → PNG → OCR → 去重/合并的批处理流程；对"PGS 转文本"这类需求（校对、双语制作）是现成方案。
- **引入判断**：MIT；作为外部 CLI 集成成本极低。注意 OCR 质量依赖 tesseract 及语言包。

### 3.18 delaycut —— 音轨延迟/切割的字节级做法 ★★☆☆☆

- **URL / 语言 / 许可**：https://github.com/darealshinji/delaycut ｜ C++ ｜ GPL-3.0 ｜ 33★。
- **它做什么**：修正延迟、切割 AC-3/DTS/MPA/WAV 音频，并修复 AC-3/MPA 的 CRC 错误。
- **可借鉴的具体点**：整体平移在**帧级**实现（按帧长表走帧：正延迟=插入静音帧/重写时间戳，负延迟=丢帧 + 可能补一段静音再做淡入），而不是重编码；AC-3 帧头 CRC 重算。
- **引入判断**：GPL-3.0 → 只借鉴算法；与 thdmerge/tsMuxer 的 shift 一起构成"音轨延迟"三份对照实现。

---

## 4. 方向覆盖矩阵

| 调研方向 | 覆盖项目 |
|---|---|
| 1. PGS/SUP 编解码（BDSup2Sub、avs2bdnxml、SUPer、pgs 的 Python/JS/Rust 实现、SUP↔SRT/PNG） | SubtitleEdit(§3.1)、SUPer(§3.2)、libpgs(§3.10)、BDSup2Sub(§3.9)、Spp2Pgs(§3.11)、avs2bdnxml(§3.12)、ass2bdnxml(§3.13)、pgsrip(§3.17)、附录 mbolaric/pgs、pgs.js、libpgs-js、BDSupReader |
| 2. 字幕渲染到 PGS（ass 渲染器 + PGS 编码器、UHD 色彩、HDR 亮度映射） | libass(§3.14) + SUPer(§3.2)（渲染/编码两段）；ProofPGS(§3.8)（HDR 管线）；Spp2Pgs(§3.11)、avs2bdnxml(§3.12)（完整管线范本） |
| 3. 音频解析器（AC-3/E-AC-3/TrueHD/DTS/DTS-HD；AU 分组与 major sync；EXSS；AC-3 编码器） | truehdd(§3.4)、oxideav-ac3(§3.5)、dcadec/FFmpeg dca_exss(§3.6)、tsMuxer(§3.7)、thdmerge(§3.3)、附录 aften、mkvdup#148 |
| 4. 音频延迟/对齐（整体平移） | thdmerge(§3.3)、tsMuxer(§3.7)、delaycut(§3.18)、alass(§3.15)、附录 sync-offset-tool |
| 5. 字幕时间轴处理（整体偏移、帧率转换、双语合并） | BDSup2Sub(§3.9)、avs2bdnxml(§3.12)、pysubs2(§3.16)、alass(§3.15)、SubtitleEdit(§3.1) |

---

## 5. 覆盖里的"空白区"（没有现成轮子的）

1. **ASS → UHD PGS 的 HDR 亮度编码**：没有任何开源工具把"ASS 渲染出的 sRGB 位图"转成"BT.2020 + PQ 调色板"。SUPer 只有 `--bt 2020` 矩阵选项（它假设输入 PNG 已经是目标色域/传递函数）。**这一层必须自研**，公式可从 ProofPGS 的反向管线倒推（sRGB → 线性 → 缩放到 203 nit 参考白 → BT.709→BT.2020 色域映射 → PQ 编码 → 8bit YCbCr + alpha）。
2. **C# 版 AC-3 编码器**：没有。C# 侧只能 sidecar（oxideav/aften/ffmpeg）或固化静音帧。
3. **专门做"PGS 双语合并"的工具**：没有。BDN XML 支持一个事件多个 `<Graphic>`，SUPer 支持多对象，**理论上可做"上下两行 = 两个对象/两个窗口"**，但需要自己布局（含窗口高度、Y 坐标、bit 预算）。文本层双语合并可用 pysubs2/SubtitleEdit 的合并行功能，**但合并后再渲染成 PGS 需自测**。
4. **现代维护的 TrueHD+AC-3 交织实现**：只有 2010 年代的 thdmerge（GPL）与 AI 协助的 mkvdup PR；没有 C#/Rust 现成库。
5. **库/工具对 UHD PGS 的"写入"支持普遍缺失**：libpgs 可写显示集但无 UHD 色彩语义；SubtitleEdit 的导出也是 SDR（BT.709）路径。

---

## 6. 对 BDTool 的落地建议（按优先级）

> 前提：BDTool 是 C#/WPF（.NET），已有 `src/Engine/PgsReader.cs`、`Ac3Creator.cs`、`Ac3File.cs`、`Eac3File.cs`、`DtsFile.cs`、`FfmpegTool.cs`、`M2tsSplicer.cs`、`ClpiAdjust.cs` 等（按文件名推断职责）。以下只提建议，不改 `src`。

### 批次 A：立刻可做（1–2 周，收益最大）

1. **移植 SubtitleEdit 的 PGS 解码逻辑**（Apache-2.0 文件头）替换/加固 `PgsReader.cs`：补 `EpochStart` 清表、`PaletteUpdate` 忽略 ODS、淡出重复显示集合并、ODS 分片防御、alpha<14 的黑色化、BT.601/709 判定。**产出**：对 20 张原盘 SUP 做"逐显示集位图哈希"对拍，零差异才算过。
2. **伴轨生成去掉 ffmpeg 依赖**：预生成 1 帧 CRC 正确的静音 AC-3（如 640 kbps 5.1 = 2560 B/帧，或 192 kbps 立体声 = 768 B/帧，48 kHz 每帧 1536 samples = 32 ms），按时间轴重复拼接 → 体积小、无进程、无编码误差。
3. **TrueHD+AC-3 交织改为 AU-aware**：沿 TrueHD AU 长度头走边界，只在 AU 边界处插入 AC-3 帧（对照 thdmerge 语义 + mkvdup#148 的坑）。**验收**：用 `truehdd verify --json` 与 ffprobe/播放机验证。
4. **音轨延迟 UI 对齐**：把"整体平移"的三种语义分清（常量 delay / 帧率重采样 / 同步到输出帧率），参考 BDSup2Sub 与 avs2bdnxml 的 `-d` 输入形式（帧数或 `HH:MM:SS:FF`）。

### 批次 B：下一版（1–2 月）

5. **UHD 字幕 QC**：进程调用 `proofpgs --mode validate`（GPL，独立进程合规），对每条 UHD 曲线做"字幕 SDR/HDR 与视频动态范围是否匹配"的自动判定；把 ProofPGS 的 PQ 合理性判据写进 BDTool 的诊断报告（`DiscDiagnosis.cs`）。
6. **引入 SUPer 作为第二 PGS 编码器**（独立进程 + BDN XML 中间格式）：与 `sub2sup` 双轨输出，比较字节数/丢事件数/兼容性；为 `--bt 2020` 的 UHD 曲线做准备。
7. **加一个 TrueHD 注入后校验器**：`truehdd verify --json` + `ffprobe -count_frames` + 我们自己的 CLPI 时长比对，形成"注入 → 校验"闭环。
8. **字幕↔音轨自动偏移检测**：集成 alass 的 `--no-splits` 快速模式（GPL，独立进程）输出偏移量，由 BDTool 自己的 shifter 应用；或用附录的 sync-offset-tool 思路自研互相关。

### 批次 C：观察/自研

9. **自研 ASS→UHD PGS 管线**：libass(ISC) 渲染 → 自研 PQ/BT.2020 编码 → 送 SUPer 的 `--bt 2020`。这是"UHD 字幕不再依赖 sub2sup"的唯一路径，工作量集中在色彩转换与 alpha 处理（参考 ProofPGS 的 `clip` 三通道同比缩放）。
10. **DTS-HD EXSS 解析**：按 FFmpeg `dca_exss.c` 的字段顺序在 `DtsFile.cs` 里补 EXSS 头/资产/MA 判定，用于"注入前确认是否 MA 且 core 是否完整"。
11. **AC-3 真编码**：若将来需要非静音伴轨（如从 PCM 生成），优先 `oxideav-ac3`（MIT）；不建议自研 C# 编码器。

---

## 7. 许可证速查（对 MIT 项目）

| 许可 | 项目 | 能否复制代码进 BDTool | 建议用法 |
|---|---|---|---|
| MIT | SubtitleEdit（仓库）、oxideav-ac3、pysubs2、pgsrip、mbolaric/pgs、pgs.js、libpgs-js | ✅ 可以（保留声明） | 移植/内嵌 |
| Apache-2.0 | SubtitleEdit 的 `libse/BluRaySup/*`、libpgs、tsMuxer、BDSup2Sub、truehdd | ✅ 可以（保留 LICENSE/NOTICE，注意专利条款） | 移植/内嵌 |
| ISC | libass | ✅ 可以（等价 MIT） | P/Invoke 或移植 |
| LGPL-2.1 | dcadec、FFmpeg `dca_exss.c`、aften(标注) | ⚠️ 不复制；可动态链接或独立进程 | 规格重写 / 独立进程 |
| GPL-3.0 | SUPer、Spp2Pgs、avs2bdnxml、thdmerge、alass、delaycut、ProofPGS | ❌ 不可复制 | **仅独立进程调用**（不构成衍生作品） |
| 未标注 | ass2bdnxml、TD-Audio-Tools、BDSupReader、mkvdup | ❌ 默认不可用 | 只读行为/输出样例 |

> 提醒：`ass2bdnxml` 与 `TD-Audio-Tools` **没有 LICENSE 文件**（GitHub 显示 "not specified"），按默认版权法不可复制，只能观察行为或用其产物做样例。若必须用它做生产链路，应先联系作者或在 issue 中确认许可。

---

## 8. 证据与不确定项

- **已逐字核对**：SubtitleEdit `BluRaySupParser.cs` 源码（RLE/调色板/ODS/合并逻辑）、FFmpeg `libavcodec/dca_exss.c` 全文、truehdd/oxideav-ac3/libpgs/ProofPGS/SUPer/BDSup2Sub/avs2bdnxml/tsMuxer/thdmerge/alass/pysubs2/dcadec 的 README。
- **Star 数为徽章读数**（2026-11-29，量级仅供比较）：1★ 级项目（libpgs/ProofPGS/mbolaric/oxideav-ac3/mkvdup/sync-offset-tool/TD-Audio-Tools）均很新，不代表质量差，需自行评估代码稳定性。
- **不确定项**：
  - `SUPer` 的 release 徽章显示 v0.3.0，但 main 分支与文档明显更新（README 含 `--bt 2020`、PES+MUI 等），**以 main 分支为准**。
  - `aften` 的许可证在镜像仓库标为 LGPL-2.1，上游历史声明为 GPL v2+，**引入前必须核实上游 LICENSE**。
  - tsMuxer 仓库标注 Apache-2.0（README + License 徽章一致），但历史上曾以其他许可发布，复制具体文件前建议抽查文件头。
  - `mkvdup` 与 `sync-offset-tool` 未核实许可证，仅作算法旁证。
  - 未 clone 任何仓库：以上"可借鉴点"来自 README、源码片段（raw 文件）与项目文档；行号/函数名以抓取当时为准。

---

## 9. 参考链接汇总

**字幕 / PGS**
- SubtitleEdit — https://github.com/SubtitleEdit/SubtitleEdit ；图形字幕直接编辑特性 — https://subtitleedit.github.io/subtitleedit/features/binary-edit.html ；`seconv` 命令行 — https://github.com/SubtitleEdit/SubtitleEdit/blob/53aa8cf/docs/reference/command-line.md
- SUPer — https://github.com/cubicibo/SUPer ；作者在 Doom9 的说明（含"可作 Python 库解析/生成 SUP"）— https://forum.doom9.org/showthread.php?p=1967827
- libpgs — https://github.com/matthane/libpgs ；ProofPGS — https://github.com/matthane/ProofPGS
- BDSup2Sub — https://github.com/mjuhasz/BDSup2Sub ；avs2bdnxml — https://github.com/koroban/avs2bdnxml ；ass2bdnxml — https://github.com/cubicibo/ass2bdnxml
- Spp2Pgs — https://github.com/subelf/Spp2Pgs ；libass — https://github.com/libass/libass
- mbolaric/pgs — https://github.com/mbolaric/pgs ；pgs.js — https://github.com/monyone/pgs.js ；libpgs-js — https://github.com/Arcus92/libpgs-js ；BDSupReader — https://github.com/Sec-ant/BDSupReader
- pgsrip — https://github.com/ratoaq2/pgsrip ；PyPI 说明 — https://pypi.org/project/pgsrip/

**音频**
- truehdd — https://github.com/truehdd/truehdd ；crate 文档 — https://docs.rs/truehd
- oxideav-ac3 — https://github.com/OxideAV/oxideav-ac3 ；文档 — https://docs.rs/oxideav-ac3
- dcadec — https://github.com/foo86/dcadec ；FFmpeg EXSS 解析 — https://github.com/FFmpeg/FFmpeg/blob/master/libavcodec/dca_exss.c
- thdmerge 1.2 — https://github.com/filler56789/thdmerge_1.2 ；TD-Audio-Tools — https://github.com/KSSW/TD-Audio-Tools
- tsMuxer — https://github.com/justdan96/tsMuxer
- aften — https://github.com/Sound-Linux-More/aften
- delaycut — https://github.com/darealshinji/delaycut
- mkvdup AU-aware TrueHD+AC3 切分 PR — https://github.com/stuckj/mkvdup/pull/148
- TrueHD 高位速流描述（Dolby 官方，major sync 定义）— https://developer.dolby.com/globalassets/technology/dolby-truehd/dolbytruehdhighlevelbitstreamdescription.pdf
- Dolby TrueHD 与 AC-3 交织相关讨论（tsMuxer issue 674 / thdmerge 用法）— https://github.com/justdan96/tsMuxer/issues/674

**时间轴 / 同步**
- alass — https://github.com/kaegi/alass ；pysubs2 — https://github.com/tkarabela/pysubs2
- sync-offset-tool — https://github.com/gmipf/sync-offset-tool

**旁证（HDR 叠加渲染思路，非直接可用）**
- Kodi 支持 HDR overlay / UHD PGS 的 PR — https://github.com/xbmc/xbmc/pull/29119
- Kodi 将 HDR PGS 在 SDR 输出下 tone map 的 PR — https://github.com/xbmc/xbmc/pull/29075
