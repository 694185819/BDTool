# 蓝光原盘处理开源生态调研（对标 BDTool 0.4.2）

> 调研日期：2026-11-29（Asia/Shanghai）
> 目标：为 BDTool（MIT，.NET/WPF，C#）寻找可参考、可对拍、可摘取的开源实现
> 方式：只读资料调研（README / 源码文件 / 包注册表 / 仓库元数据），**未 clone 任何仓库，未修改 `C:\BDTool\src`**
> 数据来源说明：GitHub REST API 在本机被限流（HTTP 403），Star 数改用 shields.io 与 ecosyste.ms 读取，为 2026-11-28/29 快照；量级即可，不保证精确。
> 本文所有 URL 均为实测可访问（除个别标注"无仓库"者）。

---

## 0. 结论先行

1. **我们的核心难点（MPLS STN 原位增删流）在开源世界里没有直接实现。** 最接近的是 tsMuxer 的"从零生成 STN"、BluraySharp 的"MPLS/CLPI 读写数据模型"、bdmvkit 的"按模型授权"，真正的交互式 STN 增删只存在于闭源 BDedit / BD Rebuilder 一类工具里。这块仍是 BDTool 的护城河。
2. **最值得抄的三块"硬骨头"都在 tsMuxer 里**：`BlurayHelper::createCLPIFile / createMPLSFile`（CLPI + MPLS 生成，含 3D 的 `isMvcBaseViewR`）、`composeSTN_table(... bool isSSEx)`（STN 二进制布局，含 3D SS 扩展）、`IsoWriter`（UDF 2.50 Metadata Partition + **SSIF 交织** + 可复现 ISO 头）。
3. **SSIF 交织的黄金常量**：`MAIN_INTERLEAVE_BLOCKSIZE = 6144*3168`、`SUB_INTERLEAVE_BLOCKSIZE = 6144*1312`，以及 `createInterleavedFile(base, dependent, out)`——这是公开代码里最直接的 SSIF 重组参考。
4. **MPLS/CLPI 字段级权威参考是 libbluray 的 `bdnav/mpls_parse.c`**，它把 STN 里 8 组流计数、二级音频/二级视频的**变长引用表**、以及 MPLS 三个扩展块（1.1 / 2.2 / 3.5）全都写清楚了——这些正是"增删流后最容易写错"的地方。
5. **EP_map 有独立开源生成实现**：tsMuxer 的 `createCLPIFile` 与 bdmvkit 的 CLPI writer，可以拿来做三方差分验证；解析端有 libbluray / BDInfo 家族 / bdinfo-rs / oxideav 四方。
6. **UHD/杜比视界方向**：`dovi_tool`（MIT）+ `hdr10plus_tool`（MIT）+ tsMuxer 活跃分支的"每个 RAP 重复 HDR mastering/CLL"是最有价值的三条实践。
7. **许可证提醒**：BDTool 是 MIT。Apache-2.0 / BSD / MIT 项目（tsMuxer、udfkit、dovi_tool、truehdd、ssifSource、oxideav、bdgm、SubtitleEdit…）可移植；**LGPL 系（libbluray、BDInfo、bdmvkit、BluraySharp、ReadMpls）建议只做"外部进程对拍"或 clean-room 重写**；**GPL-2（MKVToolNix）只看不抄**。

### 借鉴价值 Top 5

| # | 项目 | URL | 一句话可借鉴点 |
|---|---|---|---|
| 1 | **tsMuxer**（justdan96） | https://github.com/justdan96/tsMuxer | `BlurayHelper` 生成 CLPI/MPLS + `IsoWriter` 写 UDF 2.50/交织 SSIF，是我们 `--apply2/--finish/--inject3d/--iso` 的等价参考实现 |
| 2 | **tsMuxer 活跃分支**（teaching-droid，v4.0.0） | https://github.com/teaching-droid/tsMuxer | `--bdmv-to-iso`、`--3d-single-copy`（3D 只存一份视频）、层断裂保护、杜比视界双层往返、TrueHD AC-3 core 合并 |
| 3 | **libbluray**（VideoLAN） | https://code.videolan.org/videolan/libbluray | `mpls_parse.c` 是 STN 字段级权威；其 ChangeLog 的加固项可直接变成我们的 selftest 清单 |
| 4 | **BluraySharp**（NuGet，无 GitHub） | https://www.nuget.org/packages/BluraySharp/ | 唯一"读写 MPLS/CLPI"的 **C#** 数据模型，和我们技术栈最接近（LGPL，只能看设计不能抄实现） |
| 5 | **bdmvkit** | https://github.com/kajisho5/bdmvkit | 纯 Python 独立生成 **EP_map + PlayListMark**，并用 libbluray 回放验收，正好和我们的 `--epscan/--marks-set` 对拍 |

---

## 1. 总表（按借鉴价值排序）

| 排名 | 名称 | Star 量级 | 语言 | 许可证 | 核心重合点 |
|---|---|---|---|---|---|
| 1 | justdan96/tsMuxer | 1.1k+ | C++ | Apache-2.0 | MPLS/CLPI/SSIF/ISO 生成，3D |
| 2 | teaching-droid/tsMuxer（活跃分支） | 50+ | C++20 | Apache-2.0 | BDMV→ISO、3D 单份存储、层断裂、DV、TrueHD |
| 3 | libbluray | N/A（GitLab） | C/Java | LGPL-2.1 | MPLS/CLPI/M2TS 解析权威 |
| 4 | BluraySharp | 无仓库 | C# | LGPL | MPLS/CLPI 读写模型 |
| 5 | bdmvkit | 10+ | Python | LGPL-3.0+ | MPLS mark + CLPI EP_map 生成 |
| 6 | udfkit | <10 | Python | Apache-2.0 | UDF 2.50 镜像（含 metadata partition） |
| 7 | UniqProject/BDInfo（+BDInfoCLI-ng） | 300+ / 10+ | C# | LGPL-2.1 | MPLS/CLPI 解析、码率报告、UHD |
| 8 | agentjp/bdinfo-rs | 40+ | Rust | LGPL-2.1 | BDMV/M2TS/SSIF/UDF 现代重写 |
| 9 | dovi_tool（libdovi） | 1.1k+ | Rust | MIT | 杜比视界 RPU 提取/注入/转换 |
| 10 | hdr10plus_tool | 470+ | Rust | MIT | HDR10+ SEI ↔ JSON |
| 11 | truehdd | 260+ | Rust | Apache-2.0 | TrueHD 位流解析/校验/解码 |
| 12 | MediaInfoLib | 800+ | C++ | BSD-2-Clause | MPLS/BDMV/M2TS 元数据"第二意见" |
| 13 | ssifSource | 10+ | C++ | MIT | .ssif/.mpls 直读、3D 字幕深度 |
| 14 | mvc-source（+edge264-mvc） | <10 | C | BSD-3 | MVC 依赖视图解码（3D 校验） |
| 15 | VapourSynth-ReadMpls | 10+ | C++ | LGPL-3.0 | libbluray 的 MPLS→clip 列表最小绑定 |
| 16 | tsduck | 1.1k+ | C++ | BSD-2-Clause | TS/M2TS 分析与时序校验 |
| 17 | oxideav-bluray | <10 | Rust | MIT | clean-room 只读 STN/ProgramInfo/EP_map 模型 |
| 18 | bdgm（bdgm-build） | <10 | Rust | MIT | 第二个独立 UDF 2.50 写入实现 |
| 19 | SubtitleEdit | 15k+ | C# | MIT | SUP/PGS 读写、时间轴、OCR |
| 20 | BDSup2Sub（mjuhasz 分支） | 200+ | C++ | Apache-2.0 | SUP ↔ VobSub 转换 |
| 21 | MKVToolNix | N/A（GitLab） | C++ | **GPL-2.0** | 直接以 .mpls 为章节源（仅对拍） |

> Star 数按量级归档：`1.1k+` = 1100 左右；`10+` = 十几到几十；`<10` = 个位数。详见各条目的精确快照。

---

## 2. 逐项详述

### 2.1 justdan96/tsMuxer —— 规范级参考实现（最该读代码的一个）

| 项 | 内容 |
|---|---|
| URL | https://github.com/justdan96/tsMuxer |
| Star | 1.1k（shield 快照 `1.1k`） |
| 语言 | C++ |
| 许可证 | Apache-2.0 |
| 状态 | README 首行：**"PROJECT NO LONGER UNDER DEVELOPMENT"**，最后版本 v2.7.0 |

**它做什么**：TS/M2TS 重封装器，可把基本流（H.264/HEVC/VC-1/MPEG2 + AAC/AC-3/E-AC-3/DTS/DTS-HD/TrueHD）授权输出为**合规 Blu-ray Disc 或 AVCHD 目录结构**，支持 Blu-ray 3D。

**与我们重合**：`--apply2 / --finish / --mplsall`（MPLS/CLPI 写入）、`--apply2`（音轨类型）、`--inject3d`（3D/SSIF）、`--iso`（UDF 2.50）、`--mkac3`（TrueHD→AC-3 core 思路）。

**可借鉴的具体点**（均已核对源码/头文件）：

- [`tsMuxer/blurayHelper.h`](https://raw.githubusercontent.com/justdan96/tsMuxer/master/tsMuxer/blurayHelper.h)：
  - `bool createCLPIFile(TSMuxer* muxer, int clpiNum, bool doLog)` —— CLPI 生成（含 EP_map）
  - `bool createMPLSFile(TSMuxer* mainMuxer, TSMuxer* subMuxer, int autoChapterLen, const std::vector<double>& customChapters, DiskType dt, int mplsOffset, bool isMvcBaseViewR)` —— **MPLS 生成 + 自动/自定义章节 + MVC base-view 左右眼标志**
  - `bool writeBluRayFiles(..., bool stereoMode)` / `ssifFileName(int num)` —— M2TS + SSIF 双路写入
  - 我们 `--mkac3` 的对应能力：README 明确 "TrueHD must have the AC3 core intact"
- `tsMuxer/tsPacket.cpp` 中的 `composeSTN_table(BitStreamWriter& writer, size_t PlayItem_id, bool isSSEx)`：**8 组流计数 + 3D 的 SS（Secondary Stream）扩展写法**，`isSSEx` 为真时走 3D 分支。这是"生成 STN"最完整的公开实现。
- [`tsMuxer/iso_writer.h`](https://raw.githubusercontent.com/justdan96/tsMuxer/master/tsMuxer/iso_writer.h)（本轮调研的最大收获）：
  - UDF 2.50 全套：`Partition{MainPartition, MetadataPartition}`、`Metadata / MetadataMirror / MetadataBitmap` 文件类型、`m_metadataMirrorLBN`、`setLayerBreakPoint()` —— 正是 BD-ROM 要求的 metadata partition 结构
  - **`createInterleavedFile(inFile1, inFile2, outFile)` —— SSIF 交织实现**
  - `MAIN_INTERLEAVE_BLOCKSIZE = 6144 * 3168`、`SUB_INTERLEAVE_BLOCKSIZE = 6144 * 1312` —— SSIF 主/子交织块大小常量
  - `MAX_EXTENT_SIZE = 0x40000000`、`NEXT_EXTENT = 0xc0000000` —— UDF extent 1GiB 上限与 next-extent 续接（蓝光镜像的经典坑）
  - `MAX_MAIN_MUXER_RATE = 48000000`、`MAX_4K_MUXER_RATE = 109000000`、`MAX_SUBMUXER_RATE = 35000000` —— 对应 CLPI 的 TS_recording_rate 上限
  - `MAX_EXTENTS_IN_EXTFILE = (2048-216-32)/16`、`MAX_EXTENTS_IN_EXTCONT = (2048-24-32)/16` —— 描述符容量边界
  - `IsoHeaderData::reproducible()` —— **可复现 ISO 头**（同内容同字节，便于回归测试）
- README 的 Todo 里有一条对我们特别重要：**"issues with the 3D plane lists when there are mismatches between the MPLS and M2TS"** —— 3D 盘的 plane list（PID 映射）与 M2TS 不一致时的已知缺陷，正是 `--inject3d` 要防的坑。

**是否值得直接引入代码**：**值得（移植级）**。Apache-2.0 与 MIT 兼容，BDTool 是 C#，建议"移植常量与算法 + 在 NOTICE 中署名"而不是逐行翻译。优先移植顺序：交织常量与 `createInterleavedFile` 逻辑 → UDF metadata partition 写入 → `composeSTN_table` 布局。

---

### 2.2 teaching-droid/tsMuxer —— 活跃分支，工程实践最丰富

| 项 | 内容 |
|---|---|
| URL | https://github.com/teaching-droid/tsMuxer |
| Star | 50+（shield 快照 `58`） |
| 语言 | C++20 / Qt6 |
| 许可证 | Apache-2.0 |
| 版本 | v4.0.0（fork 链：justdan96 → jaminmc → teaching-droid） |

**它做什么**：在 justdan96 基础上现代化（C++20/Qt6），并加入**多层盘授权**：BDMV→ISO、层断裂保护、容量守卫、3D 单份存储、杜比视界双层往返。

**与我们重合**：`--iso`（BDMV 封 ISO）、`--inject3d`（3D 存储模式）、UHD/DV 方向、TrueHD 伴轨。

**可借鉴的具体点**：

- `--bdmv-to-iso`：把已有未加密 BDMV 目录**逐字节**包成可烧录 BD-ROM ISO，保持 BD-J 菜单与所有 clip/playlist 引用不变 —— 与我们 `--iso` 目标一致，可对拍输出。
- `--3d-single-copy`：**3D 盘只存一份视频**（按源盘的 stereo interleaved 模式），镜像体积减半、能塞回原盘 —— 直接对应 SSIF/m2ts 双份冗余问题。
- `--layer-break-guard` / `--layer-break-lbn` / `--disc-size` / `--allow-oversize`：BD-R DL / BD-R XL 层过渡扇区补零、层断裂点计算 —— BDTool 目前没有，属于可加的差异化能力。
- 杜比视界：双层 DV 单轨载入 Matroska 并能**拆回两层重新授权**（作者称整片与肉酱盘均字节一致）；可转 profile 8.1 同时保留原盘元数据。
- TrueHD：`merge-ac3-track` 在 mux 时把 TrueHD 与 AC-3 core 合并成蓝光风格交织流 —— 与 `--mkac3` 的"伴轨"是同一问题的两种解法。
- HEVC：无重编码改 level；**每帧写 AUD**（蓝光要求每 picture 一个）；**在每个随机访问点重复 HDR mastering display / CLL**（否则 seek 后播放器拿不到 HDR10 元数据）—— 最后这条对我们 `--epscan`/IRAP 扫描与 HDR 注入有直接启发。

**是否值得直接引入代码**：值得参考/移植（Apache-2.0）。注意 README 明示 `tsmuxer.net` 与该仓库无关（第三方站点），只应从 Releases 取包——调研时引用的站点信息需二次核实。

---

### 2.3 libbluray —— MPLS/CLPI 字段级权威

| 项 | 内容 |
|---|---|
| URL | https://code.videolan.org/videolan/libbluray （**GitLab，非 GitHub**，无官方 GitHub 镜像） |
| Star | N/A（GitLab 无 star 口径；仓库约 3,184 commits） |
| 语言 | C（+ Java BD-J） |
| 许可证 | LGPL-2.1 |

**它做什么**：VLC/mpv/Kodi 使用的蓝光播放库：导航、播放列表解析、菜单、BD-J。

**与我们重合**：MPLS/CLPI/M2TS **读取**（我们写入，它读取——正好互为对拍）。

**可借鉴的具体点**（核对 [`bdnav/mpls_parse.c`](https://code.videolan.org/videolan/libbluray/-/raw/master/src/libbluray/bdnav/mpls_parse.c)）：

- **STN 的 8 组计数**：`num_video / num_audio / num_pg / num_ig / num_secondary_audio / num_secondary_video / num_pip_pg / num_dv`。注意最后的 **`num_dv`（杜比视界增强层流）** —— UHD 盘必须处理。
- **变长附加字段（增删流最易踩坑处）**：
  - 二级音频每条后有 `sa_num_primary_audio_ref` + 引用索引数组（**奇数个时要补 1 字节对齐**）
  - 二级视频每条后有 `sv_num_secondary_audio_ref` 与其引用数组、`sv_num_pip_pg_ref` 与其引用数组（同样有奇偶补齐）
  - 结论：**删一条主音频，所有二级音频里指向它的索引都要重编号**；这是 STN 增删的真正难点，公开代码里只有这里写全了。
- **PlayListMark 定长 14 字节**：`reserved(8) + mark_type(8) + play_item_ref(16) + time(32) + entry_es_pid(16) + duration(32)` —— 可直接用于我们 `--marks / --marks-set` 的结构自检。
- **MPLS 扩展块**（`_parse_mpls_extension`）：`1.1` PiP metadata、`2.2` SubPath entries、`3.5` Static metadata（UHD/HDR 的 mastering display、maxCLL/maxFALL）。→ **改写 MPLS 时必须保留这些块并更新 header 里的 `ext_pos`**，否则 UHD 盘会丢 HDR 元数据或播放器拒绝播放。
- **AppInfo 标志**：`mvc_base_view_r_flag`（3D 左右眼）、`sdr_conversion_notification_flag`、`random_access_flag`。
- **PlayItem**：`connection_condition` 只接受 `0x01 / 0x05 / 0x06`；`is_multi_angle`、`is_different_audio`、`is_seamless_angle`、`still_mode/still_time` —— 肉酱盘 `--finish` 重建 PI 时的合法性约束。
- **错误处理**：ChangeLog 1.5.1 是一份现成的"坏盘测试用例清单"，例如：
  - `Harden clip info (CLPI) parsing against out-of-range indexes and empty tables`
  - `Fix chapter and playmark search range checks`
  - `Fix possible buffer overread when parsing PTS/DTS in m2ts demuxer`
  - `Fix NULL dereference in playlist subpath cleanup`
  - `Fix invalid memory access with out-of-range angles on multi-angle discs`
- **健壮性设计**：`mpls_get()` 主文件解析失败会自动回落到 `BDMV/BACKUP/PLAYLIST` —— 我们 `--dump/--diag` 也可以这样兜底。
- 3D/SSIF 与 UHD 相关里程碑：1.4.1 `Add SSIF files support to bd_open_file_dec()`；1.0.0 `Add support for heavily fragmented 3D .m2ts files`；1.5.0 `Expose dynamic range, color space, cr_flag and HDR10+ flags in stream info`、`report the number of Dolby Vision tracks`。

**是否值得直接引入代码**：**不建议直接抄**（LGPL-2.1 + C → C# 跨语言移植会构成衍生作品争议）。做法：**把它的字段表当规范读，用 clean-room 重写**；把它的加固项做成我们的回归用例；需要自动化对拍时以其 CLI/库为外部进程。

---

### 2.4 BluraySharp —— 唯一读写 MPLS/CLPI 的 C# 库

| 项 | 内容 |
|---|---|
| URL | https://www.nuget.org/packages/BluraySharp/ （**无 GitHub 仓库**，原站已消失；owner `subelf`） |
| Star | N/A（约 6.8K 总下载） |
| 语言 | C# / .NET Framework 4.0 |
| 许可证 | LGPL |
| 版本 | 0.3.7，2016-05-28 最后更新 |

**它做什么**：NuGet 描述原文："A blu-ray disc editor library. Including classes for reading and writing BD-Spec files like mpls and clpi."

**与我们重合**：**MPLS/CLPI 读写数据模型**——全生态里唯一与 BDTool 同技术栈的此类库。

**可借鉴的具体点**：
- 分层数据模型：MPLS（Header / AppInfo / PlayList / PlayItem / STN / PlayListMark）、CLPI（ClipInfo / SequenceInfo / ProgramInfo / CPI）。适合拿来对照我们的中间表示（IR）是否划分得当。
- "读—改—写"对称序列化 + 写回后自检，正是我们 `--marks-set` 的 round-trip 思路，可作为设计对照。
- 版本停留在 2016：没有 UHD、没有 `num_dv`、没有 HDR 扩展块 —— **说明"UHD 时代 MPLS 写入"没有现成 C# 参考，需要我们自己按 2.3 的字段表补**。

**是否值得直接引入代码**：**不建议**。理由：(1) LGPL 且只有 DLL（反编译抄实现有合规风险）；(2) 2016 年停止维护，UHD 不适用；(3) 与 BDTool 单文件 exe 形态冲突。**只建议读公开类型签名做设计参考，不复制实现**。

---

### 2.5 bdmvkit —— 独立 EP_map / PlayListMark 生成器（对拍神器）

| 项 | 内容 |
|---|---|
| URL | https://github.com/kajisho5/bdmvkit （PyPI: `bdmvkit`） |
| Star | <10（shield 快照 `3`） |
| 语言 | Python（纯标准库，仅编码时用 ffmpeg） |
| 许可证 | LGPL-3.0-or-later |

**它做什么**：纯 Python 写 BDMV 授权层：**带章节 mark 的 MPLS**、**带 entry-point map 的 CLPI**、`index.bdmv` / `MovieObject.bdmv`、IG 交互菜单（按钮/方向键/命令）、PGS 字幕；用 ffmpeg+x264 按蓝光参数编码 clip。

**与我们重合**：
- `--marks-set`：MPLS PlayListMark 写入
- `--epscan`：**CLPI EP_map 的独立生成实现**
- `--apply2` 的"整链自洽"思路（标题声明的每条轨必须在 clip 里存在，会做一致性检查）
- `--iso` 之外的 UDF 由同作者 `udfkit` 负责（见 2.6）

**可借鉴的具体点**：
- EP_map 生成链路：从编码计划 / 关键帧 → EP 条目（含 `is_angle_change_point`、`I_end_position_offset` 等蓝光细节），可作为我们 `--epscan` 的三方差分对象。
- 验收方式非常值得抄：**"写出来的盘用 libbluray 真实回放"**——把"我们的写入"交给"别人的读取"验证，比自测可靠。我们 `--selftest` 的"合成数据 + 真实盘只读副本"策略可以再加一环："生成盘 → libbluray/kodi 侧读回"。
- 章节 = 每个 chapter 一个关键帧（`encode_clip(..., chapters=[0,300,600])`）—— 说明其 mark 与 EP_map 是联动的，正是肉酱盘场景要对齐的两张表。
- 文档里 `docs/PLANNING.md` 的码率规划（BD-25/BD-50）可作为 `--iso` 容量预检参考。

**是否值得直接引入代码**：**只作对拍与算法参考**（LGPL-3.0 + Python 跨语言）。但它体量小（个位数 star、纯 Python），逻辑透明，适合作为"第二实现"来交叉验证我们的 EP_map 与 mark 写入。

---

### 2.6 udfkit —— 纯 Python 的 UDF 2.50 写入（ISO 对拍）

| 项 | 内容 |
|---|---|
| URL | https://github.com/kajisho5/udfkit （PyPI: `udfkit`） |
| Star | <10（shield 快照 `1`） |
| 语言 | Python（无依赖） |
| 许可证 | Apache-2.0 |

**它做什么**：纯 Python 写 DVD-Video（UDF 1.02 + ISO9660 bridge）与**蓝光 UDF 2.50（含 metadata partition）**镜像；并带 `--manifest/verify` 校验清单。

**与我们重合**：`--iso`（UDF 2.50 + CERTIFICATE 补充）。

**可借鉴的具体点**：
- **最小 UDF 2.50 metadata partition 实现**：读代码可核对我们 `--iso` 的 descriptor 序列（Primary/ImplementationUse/Partition/LogicalVolume/UnallocatedSpace/Termination/LogicalVolumeIntegrity + FileSet/ExtendedFileEntry）。
- 测试策略：**写完后用 `libudfread`（libbluray 使用的 UDF 读取器）把每个文件读回来**——我们也可以引入该验证环，比"自己读自己"强得多。
- README 明确一条重要事实：**"Python 的 ISO 库 pycdlib 只写 UDF 2.60；DVD 播放器要 1.02，蓝光要 2.50"** —— 说明 2.50 不是"随便一个 UDF 写库"能满足的，我们的自研是有必要的。
- `dvd.write_image(..., shift=n)`：把层断裂点对齐到 ECC 块（16 扇区）—— 与 tsMuxer 的 `--layer-break-*` 是同一问题的两个层次，可互为参考。
- `--manifest` 输出"每个文件的起始扇区 + 大小 + SHA-256"，并可从镜像反读比对 —— 建议我们 `--iso` 也输出同款清单，便于 `--compare` 复用。

**是否值得直接引入代码**：值得（Apache-2.0），但 Python→C# 建议**按算法重写**（UDF 是公开规范，实现细节可自由借鉴）。

---

### 2.7 UniqProject/BDInfo（+ BDInfoCLI-ng）—— 报告与码率解析的事实标准

| 项 | 内容 |
|---|---|
| URL | https://github.com/UniqProject/BDInfo ；CLI 分支 https://github.com/tetrahydroc/BDInfoCLI ；另有 https://github.com/jellyfin/BDInfo |
| Star | 300+ / 10+ / <10（shield 快照 `330` / `16` / `8`） |
| 语言 | C#（CLI 分支为 .NET 8） |
| 许可证 | LGPL-2.1（CLI 分支 shield 确认 LGPL-2.1） |

**它做什么**：采集蓝光光盘技术规格：盘大小、**播放列表文件内容**、流 codec 与码率细节；CLI 分支支持 UHD 与 `-m/--mpls=` 指定播放列表批量扫描。

**与我们重合**：`--dump / --diag / --compare`（播放列表与流清单）、码率统计、UHD。

**可借鉴的具体点**：
- 报告字段设计（按 playlist 列出 PI/stream/PID/codec/bitrate/时长）可直接对照我们的报告结构，便于用户迁移。
- **已知缺陷说明**（README 原文）：
  - "Occasionally inaccurate bit-depth measurement on Dolby TrueHD and DTS-HD Master audio streams" —— 正好是我们 `--thdinfo / --dtsinfo` 的差异化点，可在文档中对比说明。
  - "BDInfo will NOT function correctly with copy-protected discs"（需要 AnyDVD 一类解密）—— 说明生态里"先解密再处理"是常态，我们的前置条件写得清楚是优势。
- BDInfoCLI-ng 的 CLI 设计（`--mpls` 逗号列表、构建在 .NET 8 上、跨平台）值得参考我们的参数解析。

**是否值得直接引入代码**：不建议（LGPL-2.1）。作**外部对拍工具**：同一张盘跑 BDInfo 与我们 `--dump`，逐字段 diff。

---

### 2.8 agentjp/bdinfo-rs —— BDInfo 的 Rust 现代化重写

| 项 | 内容 |
|---|---|
| URL | https://github.com/agentjp/bdinfo-rs （crate `bdinfo-rs-core`，v5.0.0，2026-11） |
| Star | 40+（ecosyste.ms 快照 `41`） |
| 语言 | Rust（crate 约 31k 行） |
| 许可证 | LGPL-2.1-or-later |

**它做什么**：内存安全的 BDInfo 重写，可直接分析 BDMV 目录与 `.iso`，零 C 依赖，输出经典 BDInfo 报告。

**与我们重合**：MPLS/CLPI/M2TS/UDF/SSIF 解析；`--diag / --verify` 的旁证。

**可借鉴的具体点**：
- 源码结构 `bdrom/interleaved.rs`：**"3D Blu-ray 把 base-view 与 dependent-view (MVC) 的传输流以 packet 对齐的 extent 交织在 `BDMV/STREAM/SSIF/*.ssif`"** —— 对 SSIF 布局的一句话规格描述，配代码可核对我们的交织粒度。
- 零 `unsafe`、零 C 依赖的工程约束，值得作为我们 P/Invoke 边界设计的对照。
- topic 标签含 `dolby-vision / hdr / m2ts / wasm`，说明其后续方向（UHD/DV、WASM 移植）与我们的 UHD 方向一致。
- ⚠️ 需注意：其 `ABOUT.md` 自述"written and maintained through LLMs"（原文如此），引用其结论时应以报告实测为准，不宜当规范依据。

**是否值得直接引入代码**：不建议（LGPL）。作对拍与**格式描述**参考。

---

### 2.9 dovi_tool（libdovi）—— 杜比视界的标准工具链

| 项 | 内容 |
|---|---|
| URL | https://github.com/quietvoid/dovi_tool （内含 `dolby_vision` crate，C 接口即 `libdovi`） |
| Star | 1.1k（shield 快照 `1.1k`） |
| 语言 | Rust |
| 许可证 | MIT |

**它做什么**：杜比视界元数据全套工具：`info / generate / editor / export / plot`（元数据）+ `convert / demux / mux / extract-rpu / inject-rpu / remove`（HEVC）。

**与我们重合**（UHD 方向）：杜比视界层（profile 4/5/7/8）的元数据提取与注入；若未来做 UHD 盘的 DV 流处理，这是必经环节。

**可借鉴的具体点**：
- **"只动元数据不动码流"的注入策略**：`extract-rpu` 抽 RPU 为二进制 → 编辑 → `inject-rpu` 按 NALU 插回；`inject-rpu` 明确"**RPU 放在访问单元的最后一个 NALU**"（2.3.1 release note），并处理 EOS/EOB 存在的边界 —— 与我们"插字幕/音轨不改视频"是同一类"外科手术"思路。
- `-m/--mode` 的枚举化转换（0 原样 / 1 MEL / 2→8.1 / 3 p5→8.1 / 4 8.4 / 5 保留映射）—— 我们作业文件里的流属性改写也可以做成这种显式枚举，而不是布尔堆叠。
- **JSON 配置 + 可导出 JSON/CSV**（`editor` / `export`）—— 便于回归测试与人工 diff，我们的 `--marks-set` 作业文件可借鉴其 `"remove": ["0-39"]` 这种"帧区间"表达。
- `--start-code four|annexb`：写码流时的 start code 风格选择，蓝光兼容性细节。
- `demux/mux` 是**互逆**的一对（`mux` 明确"demux 的逆操作"）—— 我们的 `--split` 与 `--finish` 也应保证可逆性并写测试。

**是否值得直接引入代码**：值得借鉴/移植（MIT）。Rust → C# 需重写，但算法与 CLI 契约可直接照搬；也可作为 UHD 阶段的独立 CLI 依赖（MIT 友好）。

---

### 2.10 hdr10plus_tool —— HDR10+ SEI 的提取/注入

| 项 | 内容 |
|---|---|
| URL | https://github.com/quietvoid/hdr10plus_tool |
| Star | 470+（shield 快照 `473`） |
| 语言 | Rust |
| 许可证 | MIT |

**它做什么**：HEVC 中 HDR10+ 元数据的 `extract / inject / remove / plot / editor`，带一致性校验。

**与我们重合**（UHD 方向）：HDR 动态元数据注入；与 tsMuxer 分支"每个 RAP 重复 HDR 元数据"互为补充。

**可借鉴的具体点**：
- `--verify` / `--skip-validation`（`Invalid metadata is set to profile N/A`）：**校验与容错分离**的开关设计，我们的 `--sup/--thdinfo` 也可提供 `--strict/--lenient`。
- **`--skip-reorder` 的坑值得记**：部分零售盘把元数据按**解码顺序**而非**显示顺序**写入，有 B 帧时元数据会错配到错误的画面；判据是 JSON 里 `SceneFrameNumbers` 出现大量 1–3 帧的"场景"。→ 我们做肉酱盘/3D 的 PTS 重排时，本质是同一个"解码序 vs 显示序"问题，建议在文档里显式声明我们的时间基准。
- `editor` 的 JSON 编辑契约（`remove` 区间 + `duplicate{source,offset,length}`）简洁可测，可作我们章节/字幕偏移作业文件的模板。
- 与 `dovi_tool generate --hdr10plus-json` 打通（HDR10+ → DV L1），说明"元数据可跨标准转换"，是 UHD 工具链的组合方式。

**是否值得直接引入代码**：值得借鉴（MIT）。

---

### 2.11 truehdd —— TrueHD 位流解析与一致性校验

| 项 | 内容 |
|---|---|
| URL | https://github.com/truehdd/truehdd |
| Star | 260+（shield 快照 `266`） |
| 语言 | Rust |
| 许可证 | Apache-2.0（Cargo.toml 标注） |

**它做什么**：Dolby TrueHD 位流的检查、解码、一致性校验（`extract / decode / verify / info`）。三段式：Extractor 找帧 → Parser 成访问单元 → Decoder 出 PCM。

**与我们重合**：`--thdinfo`、`--mkac3`（TrueHD/AC-3 core 处理）、`--dtsinfo` 的同族问题。

**可借鉴的具体点**：
- **`verify` 子命令**："对照一致性规则检查位流"——我们 `--thdinfo` 目前是"解析自检"，可升级为"规范级校验"，并直接借鉴其检查项（帧长、major sync、channel assignment、样本率一致性）。
- 三段式流水线（extract/parse/decode）与我们"扫描 → 重建 EP → 写 CLPI"的分层是同构的，适合作为内部架构参照。
- 是 `harletty-bridge` 等新项目的上游（被 vendor），说明其解析质量已被生态采用。

**是否值得直接引入代码**：值得（Apache-2.0）移植其校验规则。

---

### 2.12 MediaInfoLib —— 元数据"第二意见"

| 项 | 内容 |
|---|---|
| URL | https://github.com/MediaArea/MediaInfoLib |
| Star | 800+（shield 快照 `809`） |
| 语言 | C++ |
| 许可证 | BSD-2-Clause |

**它做什么**：通用多媒体元数据识别库（含 BDMV/MPLS/M2TS 的格式探测与字段输出），`mediainfo` CLI 被几乎所有压制/整理流程使用。

**与我们重合**：`--dump / --diag` 与 `--compare` 的字段级旁证。

**可借鉴的具体点**：
- 格式探测与字段派发结构（同一份 M2TS 既可按 TS 解析也可按 BDMV 语境解析），对我们"按盘类型分派解析器"有参考价值。
- 社区曾报告其 MPLS 章节信息在**多 M2TS / 多 PlayItem** 场景下不完整（只在第一个 M2TS 里找章节）——反向提醒我们：**PlayListMark 的时间是播放列表全局时间轴，必须按 PI 累计换算**（我们 `--marks` 的换算逻辑要保持并加测试）。
- 作为 CLI 对拍：`mediainfo --Output=JSON` 与我们 `--dump` 的 JSON 报告可做字段级 diff，成本极低。

**是否值得直接引入代码**：C++ 库引入 .NET 成本高、收益低；**建议只用 `mediainfo` CLI 对拍**（BSD-2 友好，可分发）。

---

### 2.13 ssifSource —— 直接读 .ssif / .mpls 的 3D 参考实现

| 项 | 内容 |
|---|---|
| URL | https://github.com/slavanap/ssifSource |
| Star | 10+（shield 快照 `19`） |
| 语言 | C++（AviSynth 插件集） |
| 许可证 | MIT（LICENSE 已核对；`thirdparty/` 下 dgmvccombine、JM、libdvdnav 非 MIT，但作者声明未启用） |

**它做什么**：AviSynth 插件集。`ssifSource` 能**直接渲染 .ssif 与 .mpls（含 ISO 内文件）**，用管道串起第三方解码器做 BD3D 流程；`Sub3D` 负责 3D 字幕的渲染与**深度估计**。

**与我们重合**：`--inject3d`（SSIF 多段处理）、3D 字幕（我们注入 PGS 到 3D 盘）。

**可借鉴的具体点**：
- "**从 MPLS 选 clip → 逐 clip 喂解码器 → 拼接**"的流程，与我们 `--plan/--split/--injectclips/--finish` 的分段处理是同一套问题分解。
- 支持**直接从 ISO 读 SSIF**（不落地中间文件）——如果我们想省掉解包步骤，这是可参考的挂载/直读策略。
- `Sub3D` 的 3D 字幕深度估计（按视差把 2D 字幕推到合适景深）——若我们做 3D 盘字幕注入，这是"字幕放在哪个深度"的参考（虽然我们主要做平面 PGS 注入）。
- 其 `thirdparty/dgmvccombine` 正是"把 MVC 两路合成"的工具名，可作为 MVC 合并语义的线索。

**是否值得直接引入代码**：值得（MIT），但 AviSynth 插件形态与 .NET 差异大；**建议只移植"分段/直读 ISO"的思路**。

---

### 2.14 mvc-source（+ edge264-mvc）—— MVC 依赖视图解码

| 项 | 内容 |
|---|---|
| URL | https://github.com/jens-duttke/mvc-source ；解码器 https://github.com/jens-duttke/edge264-mvc |
| Star | <10（shield 快照 `9`） |
| 语言 | C |
| 许可证 | BSD-3-Clause |

**它做什么**：VapourSynth / AviSynth+ 的 H.264 **MVC** 源插件（3D 蓝光的编码格式），输出单眼/上下/左右/交替帧；基于 edge264-mvc，无运行时依赖。

**与我们重合**：`--inject3d` 之后**验证双路是否真的同步/可解码**；理解 base/dependent 视图关系。

**可借鉴的具体点**：
- README 明确：3D 盘 demux 后是 **base-view `.264` + dependent-view `.mvc` 两个文件（tsMuxeR 与 BD3D2MK3D 的产物）** —— 说明生态里"MVC 拆分"是标准中间态，我们的 SSIF 处理可与之对齐。
- **seek 用 IDR / recovery point**（"entry points a 3D Blu-ray uses"）——与 EP_map 的 IRAP 概念完全一致，可作我们 `--epscan` 的术语与语义对照。
- 两文件输入时的帧数统计缓存 `.mvcidx`：与我们的"索引/缓存"设计同构。
- ⚠️ 它只解码、不封装；**SSIF 交织仍要我们自己做**（与 2.2 的 `--3d-single-copy` 配合看）。

**是否值得直接引入代码**：BSD-3 可借鉴；但它是解码器，与 BDTool 的封装定位互补，**不建议引入**，只作为 3D 正确性验证的第三方工具。

---

### 2.15 VapourSynth-ReadMpls —— libbluray 的 MPLS→clip 列表最小绑定

| 项 | 内容 |
|---|---|
| URL | https://github.com/HomeOfVapourSynthEvolution/VapourSynth-ReadMpls |
| Star | 10+（shield 快照 `12`） |
| 语言 | C++（VapourSynth 插件，Python 调用） |
| 许可证 | LGPL-3.0 |

**它做什么**：把 MPLS 解成 clip 列表：返回 `{'count', 'clip': [完整 m2ts 路径...], 'filename': [...]}`，支持 `angle` 选角。

**与我们重合**：`--plan`（MPLS → 各 clip 的分段计划）、`--dump` 的 clip 枚举。

**可借鉴的具体点**：
- **最小 API 用法示例**：用 libbluray 的 `bd_open` + `bd_get_playlist_info` 拿到 title/clip 列表，不到百行——我们若要写"用 libbluray 做对拍"的小工具，可直接照这个结构。
- 其 changelog 提到 "Update libbluray to support **UHD Blu-ray playlist**"：说明 libbluray 的 playlist 解析对 UHD 有版本差异，我们做 UHD 时要注意版本。
- `angle` 参数：多角度盘的 clip 选择——我们 `--diag` 输出角度信息时可参考其语义。

**是否值得直接引入代码**：不建议（LGPL-3.0）。作"如何调 libbluray"的示范。

---

### 2.16 tsduck —— TS/M2TS 层分析与校验

| 项 | 内容 |
|---|---|
| URL | https://github.com/tsduck/tsduck |
| Star | 1.1k（shield 快照 `1.1k`） |
| 语言 | C++ |
| 许可证 | BSD-2-Clause |

**它做什么**：MPEG-TS 工具集：TS 分析、解复用、重组、PSI 表检查、时序/连续计数器检查、封装。

**与我们重合**：`--pidscan`（PID 包数统计）、`--verify`（包数 vs CLPI 声明）、M2TS 层合法性。

**可借鉴的具体点**：
- **TS 合法性检查项清单**（continuity counter 跳变、PCR 间隔、PTS/DTS 单调性、PAT/PMT 版本）——可把我们的 `--verify/--pidscan` 从"计数"升级为"协议级体检"。
- 报告结构（每 PID 的包数/码率/时间范围）与我们的报告字段对齐。
- BSD-2 友好，可作为**开发/CI 期的外部检查器**（不一定要进产品）。

**是否值得直接引入代码**：不建议整库引入（体量大、C++）；**建议用其 CLI 做 CI 对拍**，并抄它的检查项清单。

---

### 2.17 oxideav-bluray —— clean-room 只读解析模型（方法论价值）

| 项 | 内容 |
|---|---|
| URL | https://github.com/OxideAV/oxideav-bluray （docs.rs: `oxideav-bluray`） |
| Star | <10（shield 快照 `2`） |
| 语言 | Rust |
| 许可证 | MIT |

**它做什么**：只读的 BD-ROM 解析：UDF 挂载 + BDMV 遍历 + `PLAYLIST/*.mpls`（PlayList + PlayItem + STN_table summary + ClipMark）解析 + `CLIPINF/*.clpi`（ClipInfo + SequenceInfo + ProgramInfo + CPI EP_map）+ `.m2ts` 流式读取。

**与我们重合**：MPLS/CLPI/EP_map 的**读取模型**（我们写，它读）。

**可借鉴的具体点**：
- **设计亮点**：CLPI 的 `ProgramInfo` 里 `stream_coding_info()` 与 MPLS 的 `STN_table` **用同一套 typed surface 解码** —— 这正是 BDTool 该做的：`--dump` 与 `--epscan` 共用一套流描述类型，避免两处逻辑漂移。
- **方法论价值**："clean-room implementation per BDA whitepapers + ECMA-167"——它示范了"不碰 LGPL 代码、只按公开规范实现"的合规路径，正是我们需要对 libbluray 采用的方式。
- 覆盖 UDF + BDMV + MPLS + CLPI + M2TS 的**单一只读栈**，可作为我们"只读校验路径"（`--verify / --dump`）的结构参考。

**是否值得直接引入代码**：MIT 可借鉴；但项目极新（2★），**只作结构与规范对照，不作正确性依据**。

---

### 2.18 bdgm（bdgm-build）—— 第二个独立 UDF 2.50 写入实现

| 项 | 内容 |
|---|---|
| URL | https://github.com/yesser-studios/bdgm （crate `bdgm-play` / `bdgm-build`） |
| Star | <10（shield 快照 `3`） |
| 语言 | Rust |
| 许可证 | MIT |

**它做什么**：BDGM 是一个"用光盘存游戏"的 UDF 规范；`bdgm-build path/to/disc/root image-bd.bin` **生成 UDF 2.50 镜像**（`--dvd` 切 UDF 2.01），`bdgm-play` 播放。

**与我们重合**：`--iso`。

**可借鉴的具体点**：
- **第三方独立 UDF 2.50 实现**：与 tsMuxer `IsoWriter`、udfkit 构成三方交叉验证——同一份 BDMV 目录，三个工具出镜像，逐扇区 diff（或至少描述符字段 diff），能快速定位我们 `--iso` 的结构偏差。
- `--dvd` 参数化的"文件系统版本由介质类型决定"设计，与我们"按盘类型切换 UDF 版本"同构。

**是否值得直接引入代码**：MIT 可借鉴；项目很小，**作对拍工具最合适**。

---

### 2.19 SubtitleEdit —— C# 生态里最成熟的 PGS/SUP 处理

| 项 | 内容 |
|---|---|
| URL | https://github.com/SubtitleEdit/SubtitleEdit |
| Star | 15k+（shield 快照 `15k`） |
| 语言 | C# |
| 许可证 | MIT |

**它做什么**：字幕编辑器，支持 Blu-ray SUP（PGS）导入/导出/OCR、BDN XML、时间轴编辑、批量转换。

**与我们重合**：`--sup`（SUP 信息）、`--sup-shift`（时间轴整体偏移）、PGS 显示集处理。

**可借鉴的具体点**：
- **同语言（C#）+ MIT**，是最容易"直接读代码就学"的项目：PGS 段解析（PCS/WDS/PDS/ODS）、显示集模型、窗口裁剪、调色板处理。
- 时间轴整体偏移的边界处理（负偏移导致显示集 ≤0 时怎么删）——我们 `--sup-shift` 已有此逻辑，可对照其实现检查边界。
- 其错误兜底与用户可恢复（坏 SUP 部分可读）比我们"写完自检段字节与单调性"更宽容，可对比取舍。
- OCR 能力（PGS→SRT）是生态常见需求，可作为未来扩展方向。

**是否值得直接引入代码**：**值得**（MIT，同技术栈）。建议**读其 PGS 解析与 SUP 写出实现**，必要时摘取小段并署名。

---

### 2.20 BDSup2Sub（mjuhasz 分支）—— SUP 转换的经典实现

| 项 | 内容 |
|---|---|
| URL | https://github.com/mjuhasz/BDSup2Sub |
| Star | 200+（shield 快照 `248`） |
| 语言 | C++（BDSup2Sub++ 分支；上游原版为 Java） |
| 许可证 | Apache-2.0 |

**它做什么**：最初用于把 M2TS 解出的字幕转成 DVD VobSub，支持 Blu-ray SUP 读写与格式互转。

**与我们重合**：`--sup / --sup-shift` 的 SUP 读写。

**可借鉴的具体点**：
- SUP 读取的容错（不同工具写出的 PGS 时间戳/段顺序差异）——可作为我们 `--sup` 的鲁棒性对照。
- 位图/调色板/RLE 的转换细节（PGS 的 RLE 编码规则在社区文档里有详细描述，AviSynth 系工具常用）。
- 是"单一格式转换工具"的成熟样本：命令行 + 批处理 + 退出码约定，可对照我们的 CLI 风格。

**是否值得直接引入代码**：可借鉴（Apache-2.0），但 C++ → C# 移植成本高，**优先看 SubtitleEdit（同语言）**。

---

### 2.21 MKVToolNix —— 直接把 .mpls 当章节源（仅对拍）

| 项 | 内容 |
|---|---|
| URL | https://gitlab.com/mbunkus/mkvtoolnix （官网 https://mkvtoolnix.download） |
| Star | N/A（GitLab；无 GitHub 官方仓库） |
| 语言 | C++ |
| 许可证 | **GPL-2.0-only**（Debian/Ubuntu copyright 与官方论坛均确认） |

**它做什么**：Matroska 工具箱（mkvmerge/mkvextract/…）。

**与我们重合**：`--marks`（章节标记）。

**可借鉴的具体点**：
- **mkvmerge 的 `--chapters` 可直接吃 `.mpls`**（官方 man page 示例：`--chapters /path/BDMV/PLAYLIST/00001.mpls`）——这是**零成本的 PlayListMark 对拍**：我们的 `--marks` 输出 vs mkvmerge 读到的章节 XML，逐条比时间。
- 3D MVC 打包策略（`--stereo-mode` 等）可作 `--inject3d` 输出侧的参考。

**是否值得直接引入代码**：**不可**（GPL-2.0 有传染性）。**只作对拍工具**。

---

## 3. 三个特别标注问题的直接答案

### 3.1 有没有已实现"MPLS STN 增删流"的？

**结论：开源项目里没有"原位增删"的完整实现。** 逐项核对如下：

| 项目 | 能力性质 | 说明 |
|---|---|---|
| tsMuxer | **从零生成** STN | `composeSTN_table(writer, PlayItem_id, isSSEx)` 按所选流集合重写整张 STN（含 3D SS 扩展），不是"读旧 STN → 改 → 写回" |
| BluraySharp | 读写数据模型 | 有 mpls/clpi 的读写类，但属通用序列化，不含"增删后修引用"的语义逻辑 |
| bdmvkit | 按模型生成 | 从标题/音轨声明生成 MPLS+CLPI，同样不是增量编辑 |
| libbluray | 只读 | 字段最全，但无写路径 |
| BDInfo / bdinfo-rs / oxideav / MediaInfo | 只读 | — |
| **BDedit（闭源）** | **交互式改 mpls/clpi 流** | 生态里唯一成熟的"改流"工具，闭源 |
| BD Rebuilder / multiAVCHD / Clown_BD（闭源） | 重打包时重建 | 不直接编辑 STN |

**对我们的行动建议**：
1. 用 libbluray `mpls_parse.c` 的字段清单（尤其**二级音频/二级视频的变长引用数组 + 奇偶补齐**、**8 组流计数**、**`num_dv`**）做一份"STN 增删后结构完整性"检查器，纳入 `--selftest`。
2. 用 tsMuxer 做**语义对拍**：同一组流（同 PID/同属性）分别由 tsMuxer 授权与我们 `--finish` 写入，STN 字节级差异应能被解释（顺序、保留位、扩展块差异可接受，语义必须等价）。
3. 在文档中明确我们的定位差异：**"能对已有盘做原位增删并保持其余引用不变"** —— 这是 BDedit 之外唯一的实现。

### 3.2 有没有实现"SSIF 交织/解交织"的？

| 项目 | 交织（写） | 解交织（读） | 说明 |
|---|---|---|---|
| **tsMuxer** | ✅ | — | `IsoWriter::createInterleavedFile(base, dependent, out)`；常量 `MAIN_INTERLEAVE_BLOCKSIZE=6144*3168`、`SUB_INTERLEAVE_BLOCKSIZE=6144*1312` |
| tsMuxer 活跃分支 | ✅ | — | `--3d-single-copy`：3D 盘只存一份视频（按源盘 stereo interleaved 模式） |
| libbluray | — | ✅ | 1.4.1 `Add SSIF files support to bd_open_file_dec()`；1.0.0 支持 heavily fragmented 3D m2ts |
| bdinfo-rs | — | ✅ | `bdrom/interleaved.rs`：SSIF 为 "packet-aligned extents" |
| ssifSource | — | ✅ | 直接读 `.ssif`/`.mpls`/ISO |
| mvc-source | — | ✅ | 读 demux 后的 base/dependent 两路（非 SSIF 容器） |

**结论**：**写侧只有 tsMuxer 一家开源**（外加 BDTool `--inject3d`）。我们的差异化点：
- 在**注入后重新交织**并保持 M2TS/SSIF 双路 PID 一致（tsMuxer 是"授权时一次成型"，不做"改完再交织"）；
- 已知风险可参考 tsMuxer README 的自述缺陷：**3D plane list 与 M2TS 不一致**时的处理。
- 建议对拍：拿一张 3D 盘，用 tsMuxer `--3d-single-copy` 重新出镜像，与我们 `--inject3d` 的输出在 SSIF 的 extent 边界与 interleave block 大小上逐段核对。

### 3.3 有没有"EP_map 生成"的独立实现（可与 IRAP 扫描交叉验证）？

| 类型 | 项目 | 说明 |
|---|---|---|
| **生成** | tsMuxer `BlurayHelper::createCLPIFile(...)` | 授权时从 muxer 的帧信息生成 CLPI（含 EP_map） |
| **生成** | bdmvkit CLPI writer | 纯 Python，README 明示"clip information with the entry-point map players seek with (.clpi)"，且用 libbluray 回放验收 |
| 解析 | libbluray `clpi_parse.c` | 读取方权威 |
| 解析 | BDInfo / BDInfoCLI-ng / bdinfo-rs / oxideav-bluray / MediaInfo | 报告或 API 层面读取 |

**交叉验证建议（三方差分）**：
1. 同一 `m2ts + clpi`：BDTool `--epscan` 的 IRAP 列表 vs libbluray/BDInfo 从 CLPI 读出的 EP 条目 → 验证"读"；
2. 用 tsMuxer 从同一 m2ts 重新授权出 CLPI，与我们生成的 EP_map 比 → 验证"写"；
3. 用 bdmvkit 生成一张带章节的盘，跑我们的 `--verify`/`--epscan`/`--marks` → 验证我们"能读别人写的盘"。
4. 补一条 3D/MVC 场景：mvc-source 的"seek 用 IDR/recovery point"与 EP_map 的 `is_angle_change_point` 语义对照。

---

## 4. 对拍矩阵：BDTool 命令 ↔ 参考实现

| BDTool 命令 | 首选对拍对象 | 对拍方式 | 期望结论 |
|---|---|---|---|
| `--dump` / `--diag` | BDInfoCLI-ng、bdinfo-rs、MediaInfo CLI | JSON/文本字段 diff | 播放列表、流、PID、码率一致 |
| `--verify` | BDInfo（包数/时长）、tsduck（CC/PCR） | 包数 vs CLPI 声明；TS 合法性 | 截断/替换可被发现 |
| `--epscan` | libbluray `clpi_parse`、BDInfo、bdmvkit 生成的 CLPI | EP 条目逐条 diff | IRAP 列表一致 |
| `--marks` | `mkvmerge --chapters *.mpls` | Matroska 章节 XML vs 我们的报告 | 时间逐条一致 |
| `--marks-set` | bdmvkit 生成的盘 + libbluray 回放 | 写后读回 | 章节时间不漂移 |
| `--apply2` / `--finish` | tsMuxer 重新授权 | STN 语义等价性 diff | 流集合/属性一致 |
| `--mplsall` | BDInfo 全盘扫描 | 哪些播放列表引用了这批 clip | 追加范围一致 |
| `--inject3d` | libbluray SSIF 读取、ssifSource、tsMuxer `--3d-single-copy` | 双路 PID/交织边界 | 可播放、双路同步 |
| `--iso` | udfkit、bdgm-build、tsMuxer `--bdmv-to-iso` | 扇区/描述符 diff + `libudfread` 回读 | ISO 可被 libbluray 读出全部文件 |
| `--sup` / `--sup-shift` | SubtitleEdit、BDSup2Sub | 显示集/时间轴 diff | 段与时间一致 |
| `--thdinfo` / `--mkac3` | truehdd `verify`、tsMuxer `merge-ac3-track` | 帧数/声道/采样率/时长 | 校验项一致 |
| `--dtsinfo` | truehdd（同族思路）、tsMuxer DTS core | 帧数/codec 属性 | 一致 |
| `--compare` | BDInfo 前后两次报告 | 新增/删除流集合 | 一致 |

---

## 5. 许可证矩阵与"能否引入代码"决策

BDTool 是 **MIT**。结论按"可移植性"排序：

| 许可证 | 项目 | 能否移植/摘取 | 条件 |
|---|---|---|---|
| **MIT** | dovi_tool、hdr10plus_tool、ssifSource、oxideav-bluray、bdgm、SubtitleEdit | ✅ 可以 | 保留版权与许可声明 |
| **BSD-2 / BSD-3** | MediaInfoLib、tsduck、mvc-source | ✅ 可以 | 保留版权声明与免责条款；BSD-3 另有"不得用作者名义背书"条款 |
| **Apache-2.0** | tsMuxer（两个）、truehdd、udfkit、BDSup2Sub | ✅ 可以 | 保留 NOTICE/版权；若修改文件需标注；专利授权更友好 |
| **LGPL-2.1 / 3.0** | libbluray、BDInfo、BDInfoCLI-ng、bdinfo-rs、bdmvkit、BluraySharp、ReadMpls | ⚠️ 不建议抄代码 | 跨语言重写易被认定衍生；建议 **(a) clean-room 按规范实现；(b) 作为独立进程/外部工具对拍**。BDTool 是单文件 exe，动态链接 LGPL 也有合规负担 |
| **GPL-2.0** | MKVToolNix | ❌ 不可 | 传染性；仅作 CLI 对拍工具 |

**实操建议**：
- **可移植算法/常量**（Apache-2.0/BSD/MIT）：SSIF 交织常量与流程、UDF 2.50 metadata partition、STN 8 组计数与变长引用布局、PGS 段解析、TrueHD 校验规则、DV/HDR10+ 元数据模型。
- **只读规范、不抄实现**（LGPL）：MPLS/CLPI 字段表（用 libbluray 的解析器当"可执行规范"来做差分测试，而不是翻译其代码）。
- **只在 CI 跑**：BDInfoCLI-ng、mkvmerge、mediainfo、tsduck、bdmvkit、udfkit、bdgm-build、truehdd、tsMuxer —— 全部作为"外部预言机（oracle）"，不进产品、不分发。

---

## 6. 生态地图：闭源但必须知道的工具（不可引入，用于定位竞品与验证）

| 工具 | 类型 | 与我们重合 | 备注 |
|---|---|---|---|
| **BDedit**（Pelican9） | 闭源免费 | **MPLS/CLPI/index.bdmv 结构与流编辑** | 生态里唯一成熟的"改流"工具，是我们最直接的功能对照；讨论见 https://forum.doom9.org/showthread.php?t=125903 |
| **BD Rebuilder**（jdobbs） | 闭源免费 | 整盘重压缩/重打包（UHD 也有） | 依赖 tsMuxer/x264 等；社区讨论 https://forum.doom9.org/showthread.php?t=143716 |
| **multiAVCHD**（deank） | 闭源免费，已停更 | 蓝光/AVCHD 授权 + 菜单 | 曾是最全的免费授权工具；https://forum.doom9.org/showthread.php?t=143744 |
| **Clown_BD** | 闭源免费 | 蓝光拷贝/流选择 | 老工具，参考其"保菜单+选流"流程 |
| **BD3D2MK3D**（r0lZ） | 闭源免费 | 3D 蓝光 → SBS/TAB，内部含 SSIF 拆分 | https://forum.doom9.org/showthread.php?t=170828 ；与 ssifSource/mvc-source 配套 |
| **eac3to**（madshi） | 闭源免费 | TrueHD/DTS-HD 解码与 AC-3 core 提取 | `--mkac3` 的同类需求；无源码 |
| **ImgBurn** | 闭源免费 | 刻录/ISO 写入 | 本地 `C:\BDTool\ImgBurn` 已带 |
| **MakeMKV / DVDFab / CloneBD** | 闭源商业 | 解密 + 重封装 | AACS/BD+ 处理；开源侧对应 libaacs/libbdplus（VideoLAN） |
| **BD Demuxer Pro 3D UHD**、**IGEditor**、**Quick BD Menu** | 闭源商业 | 解复用/IG 菜单编辑 | 本地 `C:\BDTool\tools`、`C:\BDTool\archives` 已有 |

> 另：AACS/BD+ 解密参考（如需读加密盘）：libaacs https://code.videolan.org/videolan/libaacs 、libbdplus https://code.videolan.org/videolan/libbdplus 、UDF 读取 libudfread https://code.videolan.org/videolan/libudfread （均为 LGPL）。

---

## 7. 空白与下一步建议

### 7.1 生态里没人做、而我们该做的（差异化）

1. **MPLS STN 原位增删 + 引用修复**：含二级音频/二级视频变长引用表重编号、8 组计数、`num_dv`、扩展块（1.1/2.2/3.5）保留与 `ext_pos` 更新。
2. **注入后重新交织 SSIF**：不是"授权时一次成型"，而是"改完 base/dependent 再按 interleave block 重组"。可参考 tsMuxer 常量，但流程我们要自己定义。
3. **3D plane list 一致性校验**：tsMuxer 自认的已知缺陷（MPLS 与 M2TS 的 3D plane list 不一致），我们可以做成主动检查 + 修复建议（`--verify` 扩展）。
4. **可复现构建**：`IsoHeaderData::reproducible()` 思路（同内容 → 同字节 ISO），配合 `--manifest`（每文件扇区/大小/SHA-256）做发布级回归。
5. **UHD 时代的 STN**：`num_dv` 流条目 + MPLS 3.5 静态元数据扩展块，目前 **C# 生态无参考实现**（BluraySharp 2016 年就停了）。

### 7.2 立刻可做的四件事（成本低、收益高）

1. **抄一份检查清单**：把 libbluray ChangeLog 1.5.1 的加固项 + BDInfo 的已知缺陷，改写成 `--selftest` 的坏盘用例（空表、越界索引、奇偶引用、章节越界）。
2. **搭 CI 预言机**：GitHub Actions 里装 `bdinfo-rs`（或 BDInfoCLI-ng）、`mkvmerge`、`mediainfo`、`bdmvkit`、`udfkit`、`truehdd`、`tsMuxer`，对合成盘与真实盘只读副本跑对拍（不 clone 源码，只取发布包）。
3. **补三方 EP_map 差分**：`--epscan` 的 IRAP 列表 ↔ bdmvkit 生成的 CLPI ↔ tsMuxer 生成的 CLPI，写成一个可重复脚本。
4. **SSIF 常量与流程核对**：把 `MAIN/SUB_INTERLEAVE_BLOCKSIZE` 与 `createInterleavedFile` 的 extent 切分逻辑，跟我们的 `--inject3d` 输出做 byte-range 对照。

### 7.3 不建议做的事

- 不要把 LGPL 实现逐行翻译进 MIT 工程（法律与维护双输）。
- 不要引入 GPL-2 的 MKVToolNix 代码；它只适合当命令行对拍器。
- 不要依赖 2016 年停更的 BluraySharp 做 UHD（它没有 `num_dv`/HDR 扩展）。

---

## 8. 参考链接汇总

**蓝光封装/重封装**
- tsMuxer（原版）：https://github.com/justdan96/tsMuxer
- tsMuxer（活跃分支，v4.0.0）：https://github.com/teaching-droid/tsMuxer
- BDInfo（UniqProject）：https://github.com/UniqProject/BDInfo
- BDInfoCLI-ng：https://github.com/tetrahydroc/BDInfoCLI
- BDInfo（Jellyfin 分支）：https://github.com/jellyfin/BDInfo
- bdinfo-rs：https://github.com/agentjp/bdinfo-rs

**MPLS/CLPI/M2TS 底层解析**
- libbluray：https://code.videolan.org/videolan/libbluray
- libbluray `mpls_parse.c`：https://code.videolan.org/videolan/libbluray/-/raw/master/src/libbluray/bdnav/mpls_parse.c
- BluraySharp（NuGet）：https://www.nuget.org/packages/BluraySharp/
- bdmvkit：https://github.com/kajisho5/bdmvkit
- oxideav-bluray：https://github.com/OxideAV/oxideav-bluray
- MediaInfoLib：https://github.com/MediaArea/MediaInfoLib
- VapourSynth-ReadMpls：https://github.com/HomeOfVapourSynthEvolution/VapourSynth-ReadMpls
- tsduck：https://github.com/tsduck/tsduck

**章节/播放列表**
- mkvmerge man page（`--chapters` 读 MPLS）：https://manpages.debian.org/unstable/mkvtoolnix/mkvmerge.1.en.html
- MKVToolNix：https://gitlab.com/mbunkus/mkvtoolnix
- BDedit（闭源，功能对照）：https://forum.doom9.org/showthread.php?t=125903

**3D/MVC/SSIF**
- ssifSource：https://github.com/slavanap/ssifSource
- mvc-source：https://github.com/jens-duttke/mvc-source
- edge264-mvc：https://github.com/jens-duttke/edge264-mvc
- BD3D2MK3D（闭源免费）：https://forum.doom9.org/showthread.php?t=170828

**UHD/杜比视界**
- dovi_tool：https://github.com/quietvoid/dovi_tool
- hdr10plus_tool：https://github.com/quietvoid/hdr10plus_tool
- truehdd：https://github.com/truehdd/truehdd

**ISO/UDF**
- udfkit：https://github.com/kajisho5/udfkit
- bdgm：https://github.com/yesser-studios/bdgm
- libudfread：https://code.videolan.org/videolan/libudfread

**字幕**
- SubtitleEdit：https://github.com/SubtitleEdit/SubtitleEdit
- BDSup2Sub：https://github.com/mjuhasz/BDSup2Sub

**关键源码文件（建议直接打开读）**
- tsMuxer `blurayHelper.h`：https://raw.githubusercontent.com/justdan96/tsMuxer/master/tsMuxer/blurayHelper.h
- tsMuxer `iso_writer.h`：https://raw.githubusercontent.com/justdan96/tsMuxer/master/tsMuxer/iso_writer.h
- libbluray `mpls_parse.c`：https://code.videolan.org/videolan/libbluray/-/raw/master/src/libbluray/bdnav/mpls_parse.c
- libbluray `ChangeLog`（加固项/SSIF/3D 里程碑）：https://code.videolan.org/videolan/libbluray/-/raw/master/ChangeLog

---

## 附：调研过程说明

- 未 clone 任何仓库；仅通过 `raw.githubusercontent.com` / GitLab raw / NuGet / crates.io / shields.io / ecosyste.ms / 各项目 README 读取公开信息。
- GitHub REST API 在本机被限流（403 rate limit exceeded），因此 Star 数改用 shields.io（GitHub stars 端点）与 ecosyste.ms 仓库 API 取值；两者为 2026-11-28/29 快照，仅保证量级。
- libbluray 官方仓库在 VideoLAN GitLab，GitHub 上无官方镜像（`videolan/libbluray` 在 GitHub 不存在），Star 无口径可比。
- BluraySharp 原 GitHub 仓库已不可访问（404），仅 NuGet 包存在，故无 Star。
- 所有"可借鉴点"均来自本次实际抓取的 README / 头文件 / 源文件内容，未凭记忆描述 API；个别第三方站点信息（如 tsmuxer.net）已按仓库 README 的声明标注为不可信来源。
- 未修改 `C:\BDTool\src` 下的任何文件；本文件为唯一新增产物。
