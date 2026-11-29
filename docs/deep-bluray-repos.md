# 蓝光原盘开源实现深挖（文件 / 函数级）

> 调研日期：2026-11-29（Asia/Shanghai）
> 对象：`C:\BDTool`（MIT，.NET 10 / WPF / C#，当前 0.4.2 线）
> 目的：为 5 个能力缺口（UDF 2.50 写入 / MPLS 扩展块 / CLPI CPI / BD-J 与 index·MovieObject / 盘结构体检）找出**可直接移植或用于交叉验证**的具体代码位置。
> 方式：**未 clone 任何仓库**。GitHub 仓库用 `raw.githubusercontent.com` 读单文件、用 `github.com/<repo>/tree/...` 的 HTML 包内嵌路径清单枚举目录；libbluray 因 GitLab raw 被 Anubis 反爬拦截，改用 **Debian pool 的官方发布 tarball**（`libbluray_1.5.0.orig.tar.xz`，即上游 1.5.0 源码）；bdinfo-rs 的 GitHub 仓库已 404，改用 **crates.io 的 `bdinfo-rs-core 5.0.0` 源码包**。
> 本文所有函数名 / 行号均来自上述真实源码，未凭记忆书写；行号是本文快照下的行号，函数名才是稳定锚点。

---

## 0. 结论先行：对上一轮 `ecosystem-bluray.md` 的 5 处修正

上一轮是"项目级"调研，本轮定位到函数后，有 5 条需要修正或收紧：

1. **`composeSTN_table` 不是自由函数**，而是 `MPLSParser` 的成员：`tsMuxer/tsPacket.cpp:2177` `void MPLSParser::composeSTN_table(BitStreamWriter&, const size_t PlayItem_id, const bool isSSEx)`。3D 分支 `composeSTN_tableSS()` 在 `tsPacket.cpp:1363`，它只是对每个 PlayItem 调 `composeSTN_table(..., true)`。
2. **`IsoWriter::createInterleavedFile` 不是"SSIF 交织算法"本身**，而是 **UDF extent 登记**：它把两个"实时文件"（base `.m2ts` 与 dep `.m2ts`）的 extent 按 `[sub, main]` 交替写进一个新的 UDF File Entry，从而让 `SSIF/00000.ssif` 这个"虚拟文件"的扇区序列 = 交织后的序列。数据本身的交织由**双 muxer 的块切换**完成：`MuxerManager::preinitMux` 设置 `setBlockMuxMode(MAIN_INTERLEAVE_BLOCKSIZE - MAX_FRAME_SIZE, BLURAY_SECTOR_SIZE)`（`muxerManager.cpp:128-130`），`MuxerManager::asyncWriteBuffer` 延迟 main 块以让 sub 块先落盘（`muxerManager.cpp:298-315`）。`createInterleavedFile` 的调用点在 `tsMuxer/main.cpp:771`（仅 ISO 虚拟文件系统模式 + 有 subMuxer 时）。
3. **libbluray 完全不解析 STN_table_SS（扩展块 2.1）**：`mpls_parse.c:1061 _parse_mpls_extension()` 对 `id1==2 && id2==1` **直接 `return 0`**（注释都没有）。所以 3D 的二级音视频表**不能用 libbluray 当"读取预言机"**；能同时读写的公开实现只有 tsMuxer 自己（写 `composeSTN_tableSS`，读 `parseStnTableSS`）。bdinfo-rs 也显式跳过 MPLS 扩展（`bdrom/mpls.rs:142` 注释 "The extensions offset (at 16) plays no part in the model — skipped"）。
4. **ssifSource 没有自己的 SSIF 交织算法**：它把 `.mpls` 解析成 clip 列表后，**调用外部 `tsMuxer.exe` 做 demux**（`ssifSource/Filter.mplsSource2.cpp:134-138`），自己只负责 DirectShow 管线和 3D 字幕。它对 MPLS 的直接读写只有一处值得抄：`mpls_file.data[0x38] & 0x10` 读 `mvc_base_view_r_flag`（`Filter.mplsSource2.cpp:78`）。
5. **bdinfo-rs 的 `bdrom/interleaved.rs` 里没有交织数学**：`TsInterleavedFile` 只是"文件名 + 句柄"（`interleaved.rs:25-52`），真正的去交织靠 TS 解析器按 0x47 同步字节顺序扫。因此"用 interleaved.rs 核对交织粒度"的说法不成立；bdinfo-rs 只适合核对"把 `.ssif` 当整体 TS 读"这一事实。

另外两个**新增的重要事实**（下文 Q2/Q3 展开）：

- **3D 的 CLPI 扩展块是 3 个**：`0x00020004 Extent_Start_Point`、`0x00020005 ProgramInfo_SS`、`0x00020006 CPI_SS`（`tsPacket.cpp:1044-1115 composeExtentInfo`）。我们现在的 `ClpiRebuild` 只重写基础 CPI，**3D 盘注入后 depend-view 的 EP_map / ProgramInfo / extent 表全是旧的**。
- **BD-J 的 index 标题对象类型 = 1（bdj）**，其 playlist 引用在 `BDJO` 的 `accessible_playlists` 里（`bdjo_data.h:44-54`，`bdjo_parse.c:120-143`），**不在 MovieObject 里**。我们 `ReferenceScan` 目前把 BD-J 盘的播放列表全部报成"未被任何影片对象引用"，且 index / MovieObject 的解析偏移是错的（详见 Q4）。

---

## 1. 版本与许可证快照

| 仓库 | 版本 / 快照 | 语言 | 许可证（依据文件） | 本轮读到的关键文件 |
|---|---|---|---|---|
| justdan96/tsMuxer | master，最后 commit `2025-04-21` | C++17 | **Apache-2.0**（`LICENSE` 首行 "Apache License Version 2.0"） | `tsMuxer/{blurayHelper,iso_writer,tsPacket,tsMuxer,muxerManager,abstractMuxer,main}.cpp` 及 3 个头文件 |
| libbluray（VideoLAN） | **1.5.0**（Debian `libbluray_1.5.0.orig.tar.xz`） | C | **LGPL-2.1-or-later**（`COPYING` 首行 GNU LGPL 2.1；每个 `.c` 文件头亦声明） | `src/libbluray/bdnav/{mpls_parse,clpi_parse,index_parse,bdmv_parse,extdata_parse}.c`、`{mpls,clpi,index}_data.h`、`src/libbluray/hdmv/mobj_parse.c`、`src/libbluray/bdj/bdjo_parse.c` |
| kajisho5/bdmvkit | main，最后 commit `2026-11-27` | Python | **LGPL-3.0-or-later**（`pyproject.toml: license = "LGPL-3.0-or-later"`） | `bdmvkit/{clip,playlist,hdmv,disc}.py` |
| kajisho5/udfkit | main，最后 commit `2026-11-19` | Python | **Apache-2.0**（`pyproject.toml`；`LICENSE`） | `udfkit/{bluray,manifest}.py` |
| VideoLAN/libudfread | **1.2.0**（Debian tarball） | C | **LGPL-2.1-or-later**（`COPYING`） | `src/udfread.c`、`src/ecma167.{c,h}` |
| agentjp/bdinfo-rs | crate `bdinfo-rs-core 5.0.0`（crates.io；GitHub 仓库已 404） | Rust | **LGPL-2.1-or-later**（`Cargo.toml: license`） | `src/bdrom/{mpls,interleaved,clpi}.rs`、`src/vfs/udf/*.rs` |
| slavanap/ssifSource | master，最后 commit `2020-07-11` | C++ | **MIT**（`LICENSE` 首行 "MIT license"） | `ssifSource/{mplsReader.c,Filter.mplsSource2.cpp,Filter.ssifSource.cpp}` |
| quietvoid/dovi_tool | main，最后 commit `2026-10-24` | Rust | **MIT**（`LICENSE` 首行 "MIT License"） | `src/dovi/{rpu_extractor,rpu_injector}.rs`、`dolby_vision/src/rpu/{dovi_rpu,rpu_data_header}.rs` |

> 许可证结论：**tsMuxer / udfkit / ssifSource / dovi_tool 可摘取算法甚至小段翻译（Apache-2.0 / MIT）**；**libbluray / libudfread / bdmvkit / bdinfo-rs 是 LGPL，只能"读它的字段表 + 当外部预言机"，不能逐行翻译进 MIT 工程**。跨语言翻译（C/Python/Rust→C#）在 LGPL 下是否构成衍生作品有争议，BDTool 单文件 exe 形态更不宜冒这个风险。

---

## 2. justdan96/tsMuxer —— 可直接移植的实现（Apache-2.0）

仓库：<https://github.com/justdan96/tsMuxer>，master `2025-04-21`（README 仍写着 "PROJECT NO LONGER UNDER DEVELOPMENT"，v2.7.0 后停更，但代码是完整的 BD 授权实现）。

### 2.1 文件与函数地图

| 文件 | 行 | 函数 / 常量 | 解决什么问题 | 对应我们 |
|---|---|---|---|---|
| `tsMuxer/blurayHelper.cpp` | 14 | `uint8_t bdIndexData[]` | **index.bdmv 的静态模板**（V1/V2 用前 0x78 字节；V3 用 0x9C，0x78 起是 UHD 扩展） | index 校验/生成 |
| | 206 | `writeBdMovieObjectData(...)` | 写 `MovieObject.bdmv`：3 个固定 MO + 可选"默认音轨/字幕"命令；版本 `"0100"/"0200"/"0300"` | MovieObject |
| | 281 | `BlurayHelper::open(dst, dt, diskSize, extraISOBlocks, useReproducibleIsoHeader)` | 输出 `.iso` 时创建 `IsoWriter`，并 `setLayerBreakPoint(0xBA7200)`（≈25GB 处） | `--iso` |
| | 299 | `createBluRayDirs()` | 预建 `BDMV/{META,BDJO,JAR,CLIPINF,PLAYLIST,STREAM,AUXDATA}`、`BACKUP/*`、`CERTIFICATE/BACKUP` | `--iso`/目录骨架 |
| | 345 | `writeBluRayFiles(...)` | 写 index.bdmv（主+备份），再调 `writeBdMovieObjectData` | index/MovieObject |
| | 413 | `createCLPIFile(TSMuxer*, int clpiNum, bool doLog)` | **CLPI 生成**：version `0200/0300`、`application_type=1/8`（MVC 从流=8）、`TS_recording_rate=48M/109M/35M÷8`、`firstPts/2` 作 45kHz 起始时间 | CLPI |
| | 533 | `createMPLSFile(...)` | **MPLS 生成**：AppInfo/PlayItem/STN/Mark + MVC 3D 的 SS 表 | MPLS |
| `tsMuxer/iso_writer.h` | 9-26 | `SECTOR_SIZE=2048`、`ALLOC_BLOCK_SIZE=64K`、`METADATA_START_ADDR=320`、`MAX_EXTENT_SIZE=0x40000000`、`NEXT_EXTENT=0xc0000000`、`META_BLOCK_PER_DATA`、`MAX_EXTENTS_IN_EXTFILE=(2048-216-32)/16`、`MAX_EXTENTS_IN_EXTCONT=(2048-24-32)/16`、`MAIN/SUB_INTERLEAVE_BLOCKSIZE`、`MAX_*_MUXER_RATE` | UDF 布局常量 / SSIF 块 / 码率上限 | UDF、SSIF |
| | 28-69 | `enum class DescriptorTag` / `FileTypes` | UDF 标签号、`Metadata=250 / MetadataMirror=251 / MetadataBitmap=252` | UDF |
| | 168-177 | `struct IsoHeaderData { appId, impId, fileTime, volumeId; normal(); reproducible(); }` | **可复现 ISO 头** | UDF |
| `tsMuxer/iso_writer.cpp` | 615 | `IsoWriter::open(...)` | 32K 空 + VRS(`BEA01/NSR03/TEA01`@16..18) + 填到 576K + 分区起点 288 + 64K 对齐到 640K（metadata 起点 320） | UDF |
| | 727 | `IsoWriter::createInterleavedFile(in1,in2,out)` | 把 base/dep 两文件的 extent **交替登记**进 `SSIF/*.ssif` 的 File Entry（`[sub, main]` 成对） | SSIF |
| | 802/814 | `writeMetadata(int lbn)` / `allocateMetadata()` | 写 FileSet+TD、目录/文件 FE/FID、`*UDF Unique ID Mapping Data` | UDF |
| | 854 | `IsoWriter::close()` | 写 metadata mirror、分区尾、EOF 后锚点 | UDF |
| | 895 | `writeDescriptors()` | 64K 处主 VDS、128K 处 LVID、512K 处 AVDP、文件尾第二套 VDS + AVDP | UDF |
| | 995 | `writeExtendedFileEntryDescriptor(...)` | ExtendedFileEntry（FE/目录/元数据/镜像）＋短 AD / 长 AD / 续接（`NEXT_EXTENT`） | UDF |
| | 1244/1267 | `writePartitionDescriptor()` / `writeLogicalVolumeDescriptor()` | `+NSR03`、Type1+**Type2 Metadata Partition Map**、bitmap 填 `0xFFFF`（不用 bitmap）、alloc/align unit=32 | UDF |
| | 1353 | `writeLogicalVolumeIntegrityDescriptor()` | 闭合 LVID：min read/write rev = `0x0250` | UDF |
| | 1430 | `IsoHeaderData::reproducible()` | `{"*tsMuxeR", "*tsMuxeR", 1, 1593630000}` | 可复现 |
| `tsMuxer/tsPacket.cpp` | 626 | `CLPIParser::composeProgramInfo(writer, isSsExt)` | ProgramInfo：`SPN_program_sequence_start=0`、`program_map_PID=DEFAULT_PMT_PID`、每流 PID+coding info；SS 版只写 MVC | CLPI ProgramInfo |
| | 752 | `CLPIParser::composeSequenceInfo` | 1 个 ATC / 1 个 STC，`presentation_start/end_time`（45kHz 32 位） | CLPI |
| | 786/806/872/898 | `composeCPI` / `composeEP_map` / `buildCoarseInfo` / `composeEP_map_for_one_stream_PID` | **EP_map 生成的全部规则**（见 Q3） | CLPI EP_map |
| | 1025/1044 | `composeExtentStartPoint` / `composeExtentInfo` | **CLPI 扩展块 2.4/2.5/2.6**（Extent_Start_Point / ProgramInfo_SS / CPI_SS） | 3D CLPI |
| | 1188 | `CLPIParser::compose(buffer,size)` | CLPI 总装：ClipInfo→SequenceInfo→ProgramInfo→CPI→ClipMark(0)→ExtentInfo，各段 32 位对齐 | CLPI |
| | 1363 | `MPLSParser::composeSTN_tableSS` | 3D 的 STN_table_SS 块（对每个 PI 调 `composeSTN_table(..., true)`） | MPLS 2.1 |
| | 1384 | `composeUHD_metadata` | UHD 扩展 3.5 的 28 字节静态 HDR10 元数据 | MPLS 3.5 |
| | 1403 | `MPLSParser::compose` | MPLS 总装 + 扩展块调度（1.1 PiP / 2.1 STN_SS / 2.2 SubPath / 3.5 UHD） | MPLS |
| | 1727 | `composePip_metadata` | 扩展 1.1 PiP metadata | MPLS 1.1 |
| | 1840 | `parseStnTableSS(data,len)` | **STN_table_SS 的读取实现**（唯一的公开读取实现） | MPLS 2.1 |
| | 1951 | `parseExtensionData` | 扩展块分发表：`0x00020001`→STN_SS，`0x00020002`→SubPath | MPLS |
| | 1999 | `composeExtensionData` | 扩展数据表：`length(32)+data_block_start_address(32)+reserved(24)+num(8)` + 每项 `id1(16) id2(16) addr(32) len(32)` | MPLS |
| | 2177 | `composeSTN_table(writer, PlayItem_id, isSSEx)` | **STN 的 8 组计数 + 二级引用表 + DV 表** | STN |
| | 2687/2754 | `MPLSStreamInfo::composeStreamEntry` / `composeStreamAttributes` | 流项（type 1/2/3/4）与属性（video format/frame rate/HDR/DV 字节） | STN |

### 2.2 可移植性结论

- **可直接抄（改写为 C#）**：UDF 结构布局（`iso_writer.h` 常量 + `iso_writer.cpp` 各 `write*Descriptor` 的字段偏移）、EP_map 生成规则（`composeEP_map*`）、STN 布局（`composeSTN_table`）、CLPI 3D 扩展块三元组、`IsoHeaderData::reproducible()`。
- **只能参考算法**：SSIF 双 muxer 块切换（依赖 tsMuxer 的流式 muxer 架构，我们是后处理工具，不能照搬；但可抄 `MAIN_INTERLEAVE_BLOCKSIZE/SUB_INTERLEAVE_BLOCKSIZE` 常量含义与 `Extent_Start_Point` 写法）。
- **需要改写的地方**：
  - C++ 的 `reinterpret_cast<uint32_t*>` 位域写入 → C# 必须用显式 `BinaryPrimitives.WriteUInt32BigEndian` / 自写 BitWriter（**大端**；tsMuxer 内部大量 `my_htonl`，但 ByteFileWriter 是 **小端** 的 UDF 侧，别混淆）；
  - `localtime` 时间戳 → C# 要固定 UTC，否则同内容不同机器出的 ISO 字节不同（见 Q1 的"可复现"）；
  - 指针式 `new uint8_t[]` 缓冲 → `Span<byte>`/`ArrayPool`；
  - 异常风格 `THROW(ERR_COMMON,...)` → C# 异常 + 明确错误码。
- **Apache-2.0 义务**：保留版权与 NOTICE、修改文件需标注（建议在 `docs/THIRD-PARTY.md` 记一笔）。

---

## 3. libbluray 1.5.0 —— 字段级"可执行规范"（LGPL，不可抄实现）

仓库：<https://code.videolan.org/videolan/libbluray>（官方在 VideoLAN GitLab；本次从 Debian `libbluray_1.5.0.orig.tar.xz` 取源码）。

### 3.1 MPLS 解析（`src/libbluray/bdnav/mpls_parse.c`）

| 行 | 函数 | 要点 | 对应我们 |
|---|---|---|---|
| 92 | `_parse_header` | `MPLS`+version、`playList_start / playListMark_start / extensionData_start` | MPLS 头 |
| 116 | `_parse_stream` | 流项 4 种 type；type 2/3/4 的 subpath/subclip 引用 | STN |
| 215 | `_parse_stn` | **8 组计数**（`num_video/audio/pg/ig/secondary_audio/secondary_video/pip_pg/dv`）；顺序：video→audio→**PG+PIP_PG**→IG→secondary audio→secondary video→DV | STN |
| 326-338 | 同函数内 | 二级音频每条后：`sa_num_primary_audio_ref(8)+reserved(8)+refs`，**奇数补 1 字节** | 删主音轨时要重编号 |
| 356-383 | 同函数内 | 二级视频每条后：`sv_num_secondary_audio_ref` + refs（奇补）+ `sv_num_pip_pg_ref` + refs（奇补） | 同上 |
| 438 | `_parse_playitem` | `connection_condition` 只接受 `0x01/0x05/0x06`；`is_multi_angle`、`is_different_audio`、`is_seamless_angle`、`still_mode/time` | 肉酱盘 PI |
| 690 | `_parse_playlistmark` | mark = `reserved(8) mark_type(8) play_item_ref(16) time(32,45kHz) entry_es_pid(16) duration(32,45kHz)` = 14 字节 | `PlaylistMarks.cs`（我们已一致） |
| 912/953 | `_parse_pip_metadata_extension` / `_parse_subpath_extension` | 扩展 1.1 / 2.2 | 3D SubPath |
| 991 | `_parse_static_metadata` | 扩展 3.5：`dynamic_range_type(4)+reserved(4)+reserved(24)` + 3 组 primaries(G,B,R)×16 + white point×2 + max/min luminance + maxCLL + maxFALL | UHD 3.5 |
| 1018 | `_parse_static_metadata_extension` | 3.5 的外层：`len(32)`、`sm_count(8)+reserved(24)`、逐项 28 字节 | UHD 3.5 |
| **1061** | `_parse_mpls_extension` | 1.1→PiP；**2.1→`return 0`（不解析 STN_table_SS）**；2.2→SubPath；3.5→静态元数据 | **关键缺口** |
| 1095 | `_mpls_parse` | 解析失败会由 `mpls_get` 回落 `BDMV/BACKUP/PLAYLIST` | 我们的兜底参照 |

### 3.2 CLPI 解析（`src/libbluray/bdnav/clpi_parse.c` + `clpi_data.h`）

| 行 | 函数 | 要点 | 对应我们 |
|---|---|---|---|
| 45 | `_parse_stream_attr` | 编码类型分支：`0x01/0x02/0xEA/0x1B/0x20/0x24` 视频；HEVC(0x24) 额外 `cr_flag/dynamic_range_type/color_space/hdr_plus_flag`；音频/字幕各自 lang | MplsParser/Clpi 读取 |
| 126 | `_parse_header` | 5 个段地址（SequenceInfo/ProgramInfo/CPI/ClipMark/ExtData） | CLPI 头 |
| 147 | `_parse_clipinfo` | `ts_recording_rate`、`num_source_packets`、`is_atc_delta`、`application_type==6`（文字字幕）字体表 | CLPI |
| 223 | `_parse_sequence` | ATC/STC：`pcr_pid`、`spn_stc_start`、`presentation_start/end_time` | CLPI |
| 266 | `_parse_program` | `spn_program_sequence_start`、`program_map_pid`、`num_streams`、`num_groups` | ProgramInfo |
| 316 | `_parse_ep_map_stream` | coarse = 18-bit ref + 14-bit PTS + 32-bit SPN；fine = 1-bit angle + 3-bit `i_end_position_offset` + 11-bit PTS + 17-bit SPN；**每 fine 项 4 字节**，并检查 `bs_avail()/(8*4) < num_ep_fine` | EP_map |
| 369 | `_parse_cpi` | `length(32)`→0 直接返回；`reserved(12)+CPI_type(4)`；`reserved(8)+num_stream_pid(8)`；流项 12 字节；`ep_map_stream_start_addr` **相对 EP_map 起点**（实现里 `+ ep_map_pos`） | CPI |
| 439 | `clpi_lookup_spn` | **PTS 重建**：`pts45 = ((coarse.pts_ep & ~0x01) << 18) + (fine.pts_ep << 8)`；`spn = (coarse.spn_ep & ~0x1FFFF) + fine.spn_ep` | EP_map 语义 |
| 545 | `clpi_access_point` | 按 SPN 反查、`is_angle_change_point` 扫描（多角度 seek） | 角度盘 |
| 631 | `_parse_extent_start_points` | `len(32)`、`num_point(32)`、逐项累积 SPN —— **3D SSIF 的真正 authoritative extent 表** | SSIF |
| 652 | `_parse_clpi_extension` | id 1.1 LPCM downmix；2.4 Extent_Start_Point；2.5 ProgramInfo_SS；2.6 CPI_SS | 3D CLPI |

### 3.3 index / MovieObject / BDJO（Q4 的答案基础）

- `src/libbluray/bdnav/index_parse.c`
  - `_parse_header:184`：`INDX`+version，`index_start`、`extension_data_start`；`bdmv_parse_header` 只接受版本 `0100/0200/0240/0300`（`bdmv_parse.c:59-69`）。
  - `_parse_app_info:155`：定位到 **字节 40**，`len(32)` 必须 = 34；之后 1+1+1+1+4+4+4 位 = output_mode/content_exist/dynamic_range/video_format/frame_rate，再 32 字节 user_data。
  - `_parse_index:88`：**Indexes 段**：`length(32)`，然后 `first_play(12B) + top_menu(12B) + num_titles(16)`，每个 title 12B。
  - `_parse_playback_obj:71`：`object_type(2)+reserved(30)`；HDMV：`playback_type(2)+reserved(14)+id_ref(16)+reserved(32)`；BD-J：`playback_type(2)+reserved(14)+name[5]+reserved(8)`。
  - `_parse_indx_extension_hevc:198`：**UHD 扩展 3.1**：`disc_type(4)+reserved(3)+exist_4k(1)+reserved(8)+reserved(3)+hdr10plus(1)+reserved(1)+dv(1)+hdr_flags(2)+reserved(8)+reserved(32)`。
- `src/libbluray/hdmv/mobj_parse.c`
  - `_mobj_parse_header:42`、`mobj_parse_cmd:53`（12 字节命令：`op_cnt(3) grp(2) sub_grp(3)` / `imm1+imm2+reserved2+branch_opt(4)` / `reserved4+cmp_opt(4)` / `reserved3+set_opt(5)` / `dst(32)` / `src(32)`）、`_mobj_parse_object:77`、`_mobj_parse:128`（**字节 40 = data_len，44 = reserved(32)，48 = num_objects(16)，对象从 50 开始**）、`mobj_get:223`（回落 BACKUP）。
  - 指令枚举在 `hdmv/hdmv_insn.h`：`INSN_GROUP_BRANCH=0`、`BRANCH_PLAY=2`、`INSN_PLAY_PL=0`；因此 **PlayPL 首字节是 `0x22`（1 操作数立即数）或 `0x42`（2 操作数）**，playlist 号在 `dst`（字节 4..7）。
- `src/libbluray/bdj/bdjo_parse.c` + `bdjo_data.h`：`_parse_header:484`（跳过 40 字节地址表）、`_parse_accessible_playlists:120`（`len(32)`、`num_pl(11)+access_to_all(1)+autostart(1)+padding(19)`、每项 5 字节 playlist 名 + 1 字节 padding）、`_bdjo_parse:498` 依次 terminal_info / app_cache / accessible_playlists / app_management / key_interest / file_access。
- `src/devtools/`：**`clpi_dump.c`、`mpls_dump.c`、`mobj_dump.c`、`bdjo_dump.c`** —— 现成的"外部预言机"，尤其 `clpi_dump.c` 支持 `-e` 打印 **Extent Start Table**（`clpi_dump.c:209 _show_extent_start`），`mpls_dump.c` 能 dump 全部扩展块。**建议 CI 里直接编译这几个小工具对拍**（LGPL 外部进程，不进产品）。

### 3.4 可移植性结论

**只能读规范、不能翻译代码**。可行做法：

1. 把上表的字段顺序 / 位宽 / 地址基准抄成 C# 的 `struct` 与 `ReadOnlySpan` 解析器（clean-room，按字段表写，不参考其代码结构）；
2. 用 `mpls_dump` / `clpi_dump` / `mobj_dump` / `bdjo_dump` 做 CI 预言机；
3. libbluray 的 `ChangeLog` 里的加固项继续作为坏盘用例来源（上一轮已记录）。

---

## 4. kajisho5/bdmvkit —— 独立生成器（LGPL-3.0+，只对拍）

仓库：<https://github.com/kajisho5/bdmvkit>（PyPI `bdmvkit`），main `2026-11-27`。纯标准库；**它的价值是"第二实现"**：同一份输入分别由它和 BDTool 生成 CLPI/MPLS，逐字段 diff。

| 文件:行 | 函数 | 内容 | 对拍点 |
|---|---|---|---|
| `bdmvkit/clip.py:9` | `ep_map(entries)` | **EP_map 生成**：coarse 键 `(pts>>19, spn & 0xFFFE0000)`；`I_end_position_offset` 阈值 `131072/262144/393216/589824/917504/1310720`；fine 打包 `end<<28 | (pts>>9 & 0x7FF)<<17 | spn & 0x1FFFF`；流项头 `counts = 1<<34 | len(coarse)<<18 | len(fine)`（EP_stream_type=1） | 我们的 `ClpiRebuild` |
| `bdmvkit/clip.py:33` | `clpi(scan, video_format, frame_rate, audio, pg, ig)` | CLPI 总装（ClipInfo/SequenceInfo/ProgramInfo/CPI/无 mark），`parts` 每段 **4 字节对齐**，头部 40 字节 | `ClpiRebuild`/`BdmvWriter` |
| `bdmvkit/playlist.py:23` | `mpls(items, marks, uo)` | MPLS：AppInfo len=14、STN（8 计数，PG/IG/无二级）、PlayItem 34 字节、mark 14 字节 | `BdmvWriter`/`PlaylistMarks` |
| `bdmvkit/playlist.py:56-59` | 同函数 | mark 段：`num_marks(16)` + 每条 `type(8)=1, reserved(8), PI ref(16), time(32), pid=0xFFFF(16), duration(32)` | 与 `PlaylistMarks.cs` 完全一致 |
| `bdmvkit/hdmv.py:25` | `index_bdmv(title_objects, first_play, top_menu, ...)` | **index.bdmv 生成**：`app = len=34 + bytes([0, vf<<4|fr]) + 32B`；`first_play/top_menu` = `0x4000_0000`（HDMV+access permitted）+ `hdmv(obj, playback_type<<14)`；`index_start = 40+len(app)` | 我们的 ReferenceScan/index 校验 |
| `bdmvkit/hdmv.py:147` | `movie_objects(objects)` | **MovieObject.bdmv 生成**：每条 `0x8000`（resume_intention）+ `len(cmds)` + 12B 命令；`body = 0 + num_objects + data`，`MOBJ`+version+0+28B+len+body | MovieObject |
| `bdmvkit/hdmv.py:43-144` | `_cmd`/`play_pl`/`set_subtitles`/`jump_title`/`set_streams`… | **导航命令构造**：如 `play_pl` = `0x22,0x80, dst=playlist`；`set_subtitles` = `0x51,0xC0, 0xC000|n, 0, set_opt=1` | 未来"改默认轨"时可直接照抄 |
| `bdmvkit/disc.py` | `Disc.add_title/add_menu/write` | 组装整盘：MPLS+CLPI+index+MovieObject+IG 菜单 | 端到端对拍样本 |

**可移植性**：LGPL-3.0，**不能抄代码**；但它是**字段级最透明的 Python 参考**（70 行就写完 CLPI），适合写成"我们写、它读/它写、我们读"的双向对拍脚本。它生成的是 **HDMV-only** 盘，没有 BD-J，也没有 UDF（UDF 交给同作者 `udfkit`）。

---

## 5. udfkit + libudfread —— UDF 2.50 的最短路径

### 5.1 udfkit（Apache-2.0，可移植算法）

仓库：<https://github.com/kajisho5/udfkit>，main `2026-11-19`。`udfkit/bluray.py` 开头有**整盘扇区布局图**（`bluray.py:10-33`），是全网最短的 UDF 2.50 说明：

```
0-15 zeros
16-18 VRS: BEA01, NSR03, TEA01
32-47 Main VDS: PVD, IUVD("*UDF LV Info"), Partition D, Logical Volume D
      (type 1 map + type 2 metadata partition map), Unallocated Space D, Terminating D
48-63 Reserve VDS (同一套)
64-65 LVID + Terminating D
256   Anchor Volume Descriptor Pointer
P=257 partition block 0: Extended File Entry of metadata file
      block 1: Extended File Entry of metadata mirror
      block 32: metadata file (M blocks, 32-block units):
        block 0,1  File Set Descriptor, Terminating D
        then       每个目录: File Entry + FIDs（root 先，前序）
        then       每个文件一个 File Entry
      then 文件数据，连续，按树序
      then metadata mirror（同样的 M 块，32 块对齐）
N-1   Anchor Volume Descriptor Pointer again
```

| 行 | 函数 | 说明 |
|---|---|---|
| 53-74 | 常量 | `UDF_REVISION=0x0250`、`DESCRIPTOR_VERSION=3`、`+NSR03`、`*UDF Metadata Partition`、`TAG_EXTENDED_FILE_ENTRY=266`、`FILE_TYPE_METADATA=250 / _MIRROR=251`、`VRS=16 / VDS=32 / RVDS=48 / LVIS=64 / ANCHOR=256 / PARTITION_START=257 / META_UNIT=32 / META_START=32` |
| 100/107/119/129 | `anchor_pointer` / `primary_volume` / `implementation_use_volume` / `partition` | 每个描述符一个函数，字段直白 |
| 138 | `metadata_partition_map(meta_block, mirror_block)` | **Type 2 map**：`"*UDF Metadata Partition"`、`meta/mirror` 位置、**bitmap=0xFFFFFFFF**、`META_UNIT, META_UNIT, flags=1` |
| 148/165/171/175 | `logical_volume` / `unallocated_space` / `terminating` / `logical_volume_integrity` | LVD 里 map 表长 70（6+64）；LVID 闭合 |
| 197/210/222/232/237/263 | `file_set` / `file_identifier` / `_extents` / `_icb_tag` / `file_entry` / `metadata_file_entry` | FE 与 FID；目录用 `short_ad`（元数据分区内部），文件数据用 `long_ad`（物理分区） |
| 334/360/390/416 | `write_image` / `_plan` / `_metadata` / `_write` | 先规划（dirs→files→metadata 大小→mirror 位置），再一次性写 |
| 467-471 | 同 `_write` | **末尾写 mirror + 最后一个 AVDP，并断言 `out.tell()==total_bytes`** |

**没有**：VAT、ISO9660 bridge、metadata bitmap、sparing table —— 这正是 BD-ROM 不需要的（见 Q1）。**可移植性：Apache-2.0，算法可照抄为 C#**（Python 的 `struct.pack_into` → C# `BinaryPrimitives`）。

### 5.2 libudfread（LGPL，只作读取预言机）

仓库：<https://code.videolan.org/videolan/libudfread>（1.2.0）。它被 libbluray 用来挂载 ISO，是最贴近播放器的 UDF 读取器：

- `src/udfread.c:226`：`meta_domain_id = "*UDF Metadata Partition"`。
- `src/udfread.c:508 _map_metadata_partition()`：从 **partition block 0/1** 读 `ExtendedFileEntry`，校验 `file_type == 250/251`、`content_inline` 必须为 0、`ads.num_ad` 必须非 0；**主 metadata 读失败自动用 mirror**（`udfread.c:559` 起）。
- `src/udfread.c:767 _read_metadata_blocks()`：元数据块读取，读失败回退 mirror。
- `src/udfread.c:643`：解析 Type 2 partition map（UDF 2.60 2.2.10 §）。

**用法**：我们自写 ISO 后，用 libudfread 写个 20 行 C 小程序把 `BDMV/**` 全读一遍并比对 SHA-256 —— 比"自己读自己"强。LGPL 下作为**独立命令行工具**（不链接进 BDTool）完全可行。

---

## 6. agentjp/bdinfo-rs 5.0.0（LGPL-2.1+，只读对拍）

crate 源码（crates.io `bdinfo-rs-core 5.0.0`；GitHub `agentjp/bdinfo-rs` 现已 404，`Cargo.toml` 仍写该 URL）。

| 文件:行 | 项 | 说明 |
|---|---|---|
| `src/bdrom/mpls.rs:76` | `TsPlaylistFile::scan` | 入口；`walk():134` 逐 PlayItem |
| `src/bdrom/mpls.rs:134` | `PlaylistParse::walk` | 解析头/AppInfo/PlayList/Mark |
| `src/bdrom/mpls.rs:142` | 注释 | **"The extensions offset (at 16) plays no part in the model — skipped"** → 不解析任何扩展块（STN_SS 也没有） |
| `src/bdrom/mpls.rs:391` | `skip_comb_info` | 二级音频/视频的**变长引用表跳过**（奇偶补齐） |
| `src/bdrom/mpls.rs:418/452` | `create_playlist_stream` / `build_playlist_stream` | 流项 → 内部模型 |
| `src/bdrom/interleaved.rs:25` | `TsInterleavedFile` | **只有文件名 + VFS 句柄，无交织数学**；doc 注释（1-14 行）说 `.ssif` 被当整体 TS 顺序解复用 |
| `src/bdrom/clpi.rs:58` | `interleaved_file_size` | 只统计 `.ssif` 体积 |
| `src/vfs/udf/{descriptor,icb,source}.rs` | — | 纯 Rust 的 UDF 只读器（可参考"读回校验"清单，LGPL 不能抄） |

**结论**：bdinfo-rs 适合当**第二份只读报告**（`BDInfo` 兼容输出），不适合作为"3D/扩展块"参考；它的 UDF 读取代码可以帮我们列出"播放器读 ISO 时会访问哪些结构"。
**对应我们**：`--dump/--diag/--compare` 的第二意见；`vfs/udf/*.rs` 是我们自写 ISO 后"读取侧要满足什么"的清单。
**可移植性**：LGPL-2.1+，**不可抄代码**；只能当外部 CLI/对拍。

---

## 7. slavanap/ssifSource（MIT，2020 停更）

- `ssifSource/mplsReader.c`：`init_mpls` / `parse_stream_clips` / `free_*` —— 一个很小的 MPLS→clip 列表解析器（用于喂 tsMuxer 管道），**不处理 SSIF extent**。
- `ssifSource/Filter.mplsSource2.cpp:52-56`：如果 `STREAM/SSIF` 目录存在 → `flagMVC=true`，文件后缀改 `.ssif`；`:78`：**`flagSwapViews = TEST(mpls_file.data[0x38], 0x10)`** —— 直接读 MPLS 字节 0x38 的 bit4，即 AppInfo 的 `mvc_base_view_r_flag`（AppInfo 从 40 开始：len(4)+reserved(1)+playback_type(1)+count(2)+UO(8) → 0x38=56 是 flags 字节；bit 顺序 random_access(0x80)/audio_mix(0x40)/lossless(0x20)/**mvc_base_view_r(0x10)**）。这是"3D 左右眼标志"最廉价的自检点。
- `ssifSource/Filter.mplsSource2.cpp:134-138`：**调用外部 `tsMuxer.exe`** 做 demux（写 meta 文件 + 两条管道）——所以它**不是** SSIF 交织的独立实现。
- **可移植**：MIT，`mplsReader.c` 的 MPLS 解析可以作第三份对拍；0x38 bit4 的读法可直接用进 `--ssifcheck`/`--diag`。
- **对应我们**：`--inject3d` / `--ssifcheck` 的"3D 标志位"自检；MPLS→clip 列表的第三实现。
- **可移植性判断**：MIT，`mplsReader.c`（约 900 行 C）可读可摘；但 **SSIF 交织算法它没有**，不要指望从它抄交织。

---

## 8. quietvoid/dovi_tool（MIT，DV 方向）

- `src/dovi/rpu_extractor.rs:49 extract_rpu` / `:59 extract_rpu_from_el`：从 HEVC（含 EL 双层）抽 RPU。
- `src/dovi/rpu_injector.rs:92 inject_rpu`、`:121 interleave_rpu_nals`、`:158 get_rpu_and_index_to_insert`、`:237 process_nals`：按 NALU 位置把 RPU 插回（**RPU 是 AU 的最后一个 NALU** 的规则在这里）。
- `dolby_vision/src/rpu/dovi_rpu.rs`：`parse_rpu:107`、`read_rpu_data:162`、`write_rpu:247`、`write_hevc_unspec62_nalu:236`、`get_enhancement_layer_type:341`、`convert_with_mode:359`。
- `dolby_vision/src/rpu/rpu_data_header.rs`：`RpuDataHeader::validate:130`、`get_dovi_profile:178`、`write_header:193`、`p5_default/p8_default`。
- **对我们**：现阶段只在"UHD 盘 DV 层校验"时有价值（STN 的 `num_dv` + MPLS SubPath_type=10 + CLPI 的 DV 流属性）。**MIT 可移植**，但优先级低于 UDF/STN/CLPI。
- **对应我们**：`--dump` 的 DV profile 显示、未来 UHD 注入 DV 层；`RpuDataHeader::validate` 可作 DV 流体检。
- **可移植性判断**：MIT，Rust → C# 需重写；更省事的做法是**外部调用 `dovi_tool` CLI**（MIT 可分发）。

---

## 9. 特别关注 1：UDF 2.50 —— BD 到底需要哪些结构？

### 9.1 BD-ROM 必需的 UDF 结构（按写入顺序）

| # | 结构 | 位置（典型） | tsMuxer 参考 | udfkit 参考 | 必需字段 / 坑 |
|---|---|---|---|---|---|
| 1 | Volume Recognition Sequence | 逻辑扇区 16、17、18 | `iso_writer.cpp:632-660`（`BEA01/NSR03/TEA01`，`m_buffer[6]=1`） | `bluray.py:423-424` | **`NSR03` 是 UDF 2.50 的标识**（我们 `IsoRunner.cs:150-157` 现在就是这么验的）；BD 只认 UDF，不需要 ISO9660 |
| 2 | Anchor Volume Descriptor Pointer | 256、N-256、N-1 | `iso_writer.cpp:1388 writeAnchorVolumeDescriptor`，调用点 `:913-935` | `bluray.py:100`、`:439`、`:470` | 指向主 VDS（`0x8000/0x20`）与分区尾 |
| 3 | Main VDS（PVD→IUVD→PD→LVD→USD→TD） | 扇区 32 起 | `:901-906`；PVD `:1162`、IUVD `:1218`、PD `:1244`、LVD `:1267`、USD `:1331`、TD `:1344` | `:428-434` | **BD 必需**：PVD、IUVD（`*UDF LV Info`）、Partition（`+NSR03`、access type 1）、LVD（domain `*OSTA UDF Compliant` + flag 0x03、**Type1+Type2 map**）、USD、TD |
| 4 | Reserve VDS | 扇区 48 起 | tsMuxer 只在文件尾再写一套（`:925-930`） | `:428`（同一套写两遍） | 可选但对坏道友好 |
| 5 | LVID（闭合） | 扇区 64 | `:1353`（`min read/write rev=0x0250`、分区大小、文件/目录数、unique id） | `:175` | BD 播放器会读；free space 表语义 |
| 6 | Partition Descriptor | VDS 内 | `:1244`：`partition_number=0`、`contents="+NSR03"`、`access_type=1`、start/length | `:129` | start = 576K/2048=288（tsMuxer）或 257（udfkit），两者都被读通过 |
| 7 | **Metadata Partition Map（Type 2）** | LVD 内 | `:1300-1325`：map type 1 + type 2；`*UDF Metadata Partition`；metadata file location / **mirror location**；**bitmap = 0xFFFF（无 bitmap）**；`alloc unit=32`、`align=32`、flags=1 | `:138-147` | **BD 2.50 的核心**；不写它 = 不是 2.50（只是 1.02/2.01） |
| 8 | Metadata File ICB / Mirror ICB | 分区块 0 / 1 | `:865-887 writeExtendedFileEntryDescriptor(..., Metadata/MetadataMirror, ...)` | `:440-443` | 文件类型 **250/251**；短 AD（在分区内） |
| 9 | File Set Descriptor + TD | metadata 块 0/1 | `:1131 writeFileSetDescriptor`（`Root Directory ICB 0x800/2/1`、`*OSTA UDF Compliant`、`Domain Flags=0x03`、`System Stream Directory ICB`） | `:197` | FSD 必须指向 root FE；tsMuxer 还挂一个 `*UDF Unique ID Mapping Data` 系统流目录（metadata mapping file） |
| 10 | 目录 / 文件 FE + FID | metadata 区 | `:995 writeExtendedFileEntryDescriptor`、`:949 writeEntity`、`FileEntryInfo::serialize`；权限 `0x14A5`（目录）/`0x1084`（文件）；ICB flags `0x20`/`0x21`（long_ad） | `:237/263/210` | 目录用 **short_ad**（元数据分区内），文件数据用 **long_ad**（物理分区）；`File Link Count`；时间戳 |
| 11 | 文件数据 extent | 物理分区 | `:972-1105`：`MAX_EXTENT_SIZE=0x40000000`（1GiB）、`NEXT_EXTENT=0xc0000000` 续接、`MAX_EXTENTS_IN_EXTFILE=105`、`EXT_CONT` | `:222 _extents` | 单个 extent ≤ 1GiB；超出要续接描述符；**文件顺序 = 目录树前序**（udfkit） |
| 12 | 结尾 AVDP + 第二套 VDS | 文件尾 | `:918-935` | `:467-471` | 有些播放器只读开头、有些读结尾 |

### 9.2 BD **不需要**的结构（避免过度实现）

- **VAT（Virtual Allocation Table）**：UDF 1.50 为顺序写介质/ISO9660 bridge 设计，**BD-ROM 不用**。tsMuxer 源码里完全没有 VAT（grep 只命中注释里的 "Metadata Bitmap File Location"）；udfkit 也没有。**结论：不必做 VAT。**
- **ISO 9660 bridge**：BD 只有 UDF。
- **Metadata Bitmap（文件类型 252）**：可选；tsMuxer 与 udfkit 都填 `0xFFFF` 表示"无 bitmap"，只靠 **metadata mirror** 冗余。
- **Sparing Table**：BD-ROM 压盘不需要。

### 9.3 最小可行实现（MVP）清单（如果我们停用 ImgBurn）

按依赖顺序，C# 侧模块建议：

1. `UdfLayout`：把源目录扫描成 `dirs[]`、`files[]`（**排序键固定**：目录先、文件按 BDMV 规范顺序或名字序），分配 logical block；计算 metadata 文件大小（对齐 32 块）、mirror 偏移、分区长度。参考 `udfkit/bluray.py:360 _plan`、`tsMuxer iso_writer.cpp:606 setMetaPartitionSize`（`META_BLOCK_PER_DATA = 16*1e9`：每 1GB 数据预留 16 块 metadata）。
2. `DescriptorWriter`：6 个 VDS 描述符 + AVDP + LVID，字段偏移照 `iso_writer.cpp:1162-1401` 抄（那是逐字节偏移，最适合 C# 对照）；注意 **UDF 侧是小端**，与 MPLS/CLPI 的大端不同。
3. `MetadataPartition`：元数据文件内容（FSD + TD + 目录 FE/FID + 文件 FE），参考 `tsMuxer writeMetadata:802` + `allocateMetadata:814`（含 `*UDF Unique ID Mapping Data`）或 `udfkit _metadata:390`。
4. `FileDataWriter`：按 extent 顺序拷贝，处理 1GiB 续接（`iso_writer.cpp:1075-1105`）、64K 对齐、分区尾 64K 预留。
5. `Mirror`：把 metadata 区整块复制到 32 块对齐处（`iso_writer.cpp:860-881`；`udfkit:467-469`）。
6. `Interleave`：3D 盘在写 `SSIF/*.ssif` 前，需要 base/dep 两个实时文件各自的 extent 列表（我们从 M2TS 重建时天然有），按 `[sub, main]` 成对登记（`iso_writer.cpp:727 createInterleavedFile`）。
7. `Verify`：写完后用 libudfread 回读全部文件 + SHA-256（独立进程）；再与 ImgBurn 产物对比"描述符字段 diff"。

**工作量估计**：上面的 1-6 约 **900-1400 行 C#**（含位域结构、时间戳、D-string/OSTA Compressed Unicode、CRC-16 CCITT、tag checksum）；第 7 项 100 行 C 工具 + 脚本。**风险**：UDF 描述符 CRC/tag checksum/时间戳时区、无 bitmap 时 LVID 的 free-space 语义、3D extent 与 SSIF 顺序；这些都能用 libudfread + tsMuxer 对拍快速定位。

### 9.4 可复现 ISO 的两个隐藏坑

- tsMuxer 的 `IsoHeaderData::reproducible()`（`iso_writer.cpp:1430`）把 `appId/impId/fileTime(1)/volumeId(1593630000)` 固定，**但 `writeTimestamp()` 用 `localtime()` + 本地时区偏移**（`iso_writer.cpp:93-113`）→ **在不同时区/夏令时下同一内容出不同字节**。我们若做可复现，必须 **UTC + 固定时区字段 0**。
- `normal()` 用 `random32()` 生成 impId/volumeId（`:1424-1428`）；`volumeSetIdentifier = volumeId + spaces + volumeLabel`（`:1181-1184`）→ 不可复现来源。**我们应固定一个 UUID 或内容哈希**。

---

## 10. 特别关注 2：MPLS 扩展块（STN_table_SS 与 3D / DV）

### 10.1 MPLS 扩展数据段的通用格式

libbluray `extdata_parse.c:29 bdmv_parse_extension_data()` 与 tsMuxer `composeExtensionData:1999` 互相印证：

```
MPLS header: offset 16 = extension_data_start_address（0 = 无扩展）
扩展数据段:
  length (32)                       ; 段总长（本字段之后）
  data_block_start_address (32)     ; = 12 + 12*N，块数据区起点（相对段首）
  reserved (24)
  number_of_entries (8)
  每项 12 字节: id1(16) id2(16) ext_data_start_address(32) ext_data_length(32)
  ... 各块数据，按 ext_data_start_address（相对段首）定位
```

`ext_data_start_address` 是**绝对相对段首**（libbluray 用 `start_address + ext_start` 直接 seek，`extdata_parse.c:64`）；tsMuxer 写时用 `bits/8 - initPos + 4` 补偿 length 字段（`tsPacket.cpp:2017-2024`）。

### 10.2 各扩展块 ID 对照

| id1.id2 | 名称 | tsMuxer 写 | tsMuxer 读 | libbluray 读 | 用途 |
|---|---|---|---|---|---|
| 1.1 | PiP metadata | `composePip_metadata:1727` | **无读取实现**（`parseExtensionData` 只分发 0x00020001/2） | `_parse_pip_metadata_extension:912` | 画中画位置/缩放/luma key |
| **2.1** | **STN_table_SS** | `composeSTN_tableSS:1363` | `parseStnTableSS:1840`（由 `parseExtensionData:1951` 的 0x00020001 分发） | **不解析（return 0）** | **3D 二级音视频/左右眼字幕** |
| 2.2 | SubPath entries extension | `composeSubPathEntryExtension:1337` | `parseSubPathEntryExtension:1897`（0x00020002） | `_parse_subpath_extension:953` | 3D 的 MVC SubPath（type 8）、DV EL（type 10） |
| 3.5 | Static metadata（UHD） | `composeUHD_metadata:1384` | **无读取实现** | `_parse_static_metadata_extension:1018` | HDR10 mastering / maxCLL / maxFALL |

### 10.3 STN_table_SS 的精确布局（从 tsMuxer 写+读两端反推）

写入（`composeSTN_table(writer, PI, isSSEx=true)`，`tsPacket.cpp:2177`）：

1. `length(16)`（块长，不含自身）
2. `fixed_offset_during_PopUp_flag(1) + reserved(15)` —— **注意：SS 表没有 8 组计数**（`if (!isSSEx)` 才写计数，见 `:2223-2236`）
3. 主视频（MVC）项：`stream_entry` + `stream_attributes` + 若 MVC：`reserved(10)+number_of_offset_sequences(6)`
4. 主音轨项
5. **PG 项（来自基础 STN 的 `m_streamInfo`，每项）**：
   - `PG_textST_offset_sequence_id(8)`、`reserved(4)`、`dialog_region_offset_valid(1)`、`is_SS_PG(1)`、`is_top_AS_PG(1)`、`is_bottom_AS_PG(1)` = 2 字节
   - 若 `is_SS_PG`：左眼 `stream_entry`、右眼 `stream_entry`、`reserved(8)`、`SS_PG_offset_sequence_id(8)`
   - 若 `is_top_AS` / `is_bottom_AS`：各自的 `stream_entry` + `reserved(16)`
   （写侧 `composePGS_SS_StreamEntry:2670`；读侧 `parseStnTableSS:1858-1890`）
6. 二级音频（含 `primary_audio_ref` 数组）／二级视频（含两个 ref 数组）／DV 视频
7. 32 位对齐

读取（`parseStnTableSS:1840`）：跳过 `32 bits`（len+flag+reserved），然后 **用基础 STN 的 `number_of_primary_video_stream_entries` 和 `number_of_PG_textST_stream_entries` 当循环次数** —— 这意味着：**基础 STN 的计数一旦变化而 2.1 块没跟着改，读取端就会错位到下一个扩展块。**

### 10.4 我们现在的行为会不会漏改？——**会，且是确定性的**

- `Engine/BdmvWriter.cs:29 AppendPgToMpls`：只做基础 STN 的 PG 追加（`numPg+1`、插 16 字节条目）、把 `markPos/extPos` 各 +16。**对 3D 盘，2.1 块里的 PG 项没有增加** → 按 10.3 的读取规则，`number_of_PG_textST_stream_entries=旧值+1`，读取端会多读 2 字节（或 24 字节，取决于 isSS_PG），导致 2.1 块解析溢出/错位，**3D 字幕与 PiP 相关导航可能失效**。
- `Engine/BdmvWriter.cs:126 RemoveFromMpls`：遍历基础 STN 时把二级音频/视频的引用表**只用来算 span**（`:165-177`），删除条目后 **没有重编号** `sa_primary_audio_ref` / `sv_secondary_audio_ref` / `sv_pip_pg_ref`。删一条主音轨时，所有指向它的索引都会变成悬空/错位（libbluray 读侧不会校验，但播放器按索引找流会错）。
- `Engine/MplsParser.cs`：只解析基础 STN（`ParseStn:168`），**完全不读扩展段**；`PlaylistMarks.cs` 只平移 `ext_pos`（`:346`）。所以我们的 `--dump/--diag` 看不到 2.1/2.2/3.5 的存在，用户拿不到"这张 3D 盘有 SS 表"的提示。
- `Engine/SsifRebuilder.cs`：按 **6144 字节**为交织单位（`SsifRebuilder.cs:99 InterleaveUnit=6144`）；而 tsMuxer 用的是 `MAIN=6144*3168`、`SUB=6144*1312` 字节的块（`iso_writer.h:21-22`），且真实盘的块边界由 **CLPI 的 Extent_Start_Point（累积 SPN）** 决定（`tsMuxer composeExtentStartPoint:1025`；libbluray `_parse_extent_start_points:631`）。**"每 6144 字节交替"只可能对某些盘成立，不能当规范**。

### 10.5 建议的修复路径

1. **先读后写**：给 `MplsParser` 加扩展段枚举（只做"识别 + 保留"）：读出 `id1.id2`、地址、长度，存为 `byte[]` 原样；`--dump` 输出"含 2.1 STN_SS / 2.2 SubPath / 3.5 HDR"。
2. **3D 追加字幕**：在 `AppendPgToMpls` 里检测 `isDependStream`（存在 2.1）→ 同步在 2.1 块 PG 数组尾部插入 2 字节（普通 PG）或 24 字节（SS PG，若要左右眼），并修正 2.1 块 length、扩展表项 length、扩展段 length、`ext_pos`。**改动量 150-250 行 + 单测**。
3. **删除主音轨**：重编号基础 STN 里所有二级引用的索引（索引 > 被删序号则 -1），再删条目。**改动量 80-120 行**。
4. **PIP PG（counts[6]）**：目前直接抛异常（`BdmvWriter.cs:151`），可保留该保守行为，但在 `--diag` 里明确提示"含 PIP 字幕，删除功能不支持"。
5. **交叉验证**：用 tsMuxer 对同一组流生成 3D 盘，与我们写出的 2.1 块逐字节 diff（字段顺序/长度/对齐）；libbluray 不能当 2.1 的 oracle，但可以用 tsMuxer 自己的 `parseStnTableSS` 路径（如果编译 tsMuxer 的 `MPLSParser`）或写一个 20 行 Python 按 10.3 解析。

---

## 11. 特别关注 3：CLPI 的 CPI —— coarse/fine 精确规则与我们 `ClpiRebuild` 的差异

### 11.1 CPI / EP_map 的精确位布局（三方一致）

```
CLPI 头（40B）: "HDMV"+version(4) + SequenceInfo_addr(4) + ProgramInfo_addr(4) + CPI_addr(4)
                 + ClipMark_addr(4) + ExtData_addr(4) + reserved(12)
CPI 段:
  length(32)                     ; 不含自身
  reserved(12) + CPI_type(4)     ; CPI_type=1 (EP_map)
  ; ---- EP_map 起点（下面所有 offset 相对这里）----
  reserved(8) + number_of_stream_PID_entries(8)
  每流 12B: stream_PID(16) reserved(10) EP_stream_type(4)
            number_of_EP_coarse(16) number_of_EP_fine(18)
            EP_map_for_one_stream_PID_start_address(32)
  各流数据（16-bit 对齐）:
    EP_fine_table_start_address(32)          ; 相对本流数据起点
    coarse 项 8B: ref_to_EP_fine_id(18) PTS_EP_coarse(14) SPN_EP_coarse(32)
    fine 项 4B: is_angle_change_point(1) I_end_position_offset(3)
                PTS_EP_fine(11) SPN_EP_fine(17)
```

- `PTS_EP_coarse` = `(PTS90 >> 19) & 0x3FFF`
- `PTS_EP_fine` = `(PTS90 >> 9) & 0x7FF`
- `SPN_EP_coarse` = 该 coarse 组的基准 SPN（读取端按 `& ~0x1FFFF` 取 17 位对齐基址）
- `SPN_EP_fine` = `SPN - (SPN_EP_coarse & ~0x1FFFF)`（17 位）
- 重建（libbluray `clpi_lookup_spn:475-476`，45kHz）：`pts45 = ((coarse & ~0x01) << 18) + (fine << 8)`；换算 90kHz 即 `((coarse & ~1) << 19) + (fine << 9)`。
  **注意 `coarse & ~0x01`**：coarse 的最低位与 fine 的最高位（bit19）是**同一位的重复**，读取时必须清掉 coarse 的 bit0，否则就"截断/翻倍"——这就是我们踩过的 PTS 坑的根源。**我们 `ClpiRebuild.cs:103` 的 `(cp & 0x3FFE) << 19` 与 `:144-145` 的 `((p>>20)<<1)&0x3FFE` / `(p - coarse<<19)>>9` 正是按这个规则写的，与 libbluray 等价**（不是 bug）。
- coarse 分界条件（tsMuxer `buildCoarseInfo:872-895`）：`(PTS>>19)` 变化 **或** `(SPN & 0xFFFE0000)` 变化 → 新建 coarse 项，`ref_to_EP_fine_id` = 当前 fine 计数。
- `I_end_position_offset`（tsMuxer `:918-959`，bdmvkit `clip.py:19-21` 完全一致）：按**该访问单元长度**分 7 档：
  - 非 4K：`<131072→1, <262144→2, <393216→3, <589824→4, <917504→5, <1310720→6, else 7`
  - 4K：`<786432→1, <1572864→2, <2359296→3, <3145728→4, <3932160→5, <4718592→6, else 7`
- `EP_stream_type`：1=video；3=audio；4=secondary audio（tsMuxer `composeEP_map:825-838`）；无视频流时退化为音频。
- 对齐：每个 `EP_map_for_one_stream` 后补 16-bit；`number_of_EP_fine` 是 18 位（上限 262143）。

### 11.2 `ClpiRebuild.cs` 逐行对照

| 我们的代码 | 对应规范 | 结论 |
|---|---|---|
| `:62-68` 读 CPI/mark/ext 地址，`epMapPos = cpi+6`，`numStream = b[cpi+7]` | CPI 头 4+2 字节 | ✅ 正确 |
| `:73 offset = 2 + numStream*12` | EP_map 头 2 + 每流 12 | ✅ 正确 |
| `:77-82` 读流项、`rel`、`sb = epMapPos + rel` | 地址相对 EP_map 起点 | ✅ 正确 |
| `:88-106` 重建旧 PTS：`cp&0x3FFE`、`fp<<9` | 与 libbluray `& ~0x01 << 18` 等价 | ✅ 正确（见 11.1） |
| `:115 byIndex = list.Count == pts.Count` | 无规范依据 | ⚠️ **风险**：数量相同但顺序不同时会错配 SPN；建议改为"按 PTS 最近且 SPN 单调"并断言 |
| `:119-141` 找不到时取最近 PTS | 无规范依据 | ⚠️ 可能写出重复/逆序 SPN |
| `:144-146` 重算 coarse/fine，`finePts>0x7FF` 时置 0 | 11.1 | ⚠️ 静默清零会掩盖错误；应在越界时抛异常/告警 |
| `:151-152` 分组条件（17 位 SPN 溢出或 coarse 跨度 ≥ 2^20） | 与 tsMuxer `buildCoarseInfo` 等价 | ✅ 正确 |
| `:167 fine_start = 4 + groups*8` | fine 表相对本流起点 | ✅ 正确 |
| `:170-173` coarse 项 18/14/32 位 | 11.1 | ✅ 正确（`Base = spn & ~0x1FFFF`，与 libbluray 读法一致） |
| `:174-181` fine 项：`is_angle_change=0`、**`i_end_position_offset=1`**、11/17 位 | 11.1 | ❌ **两个规范偏差**：angle 恒 0；offset 恒 1（应按 AU 长度分档） |
| `:195-209` CPI 头 `length=totalLen-4`、`0x00 0x01`、`numStream` | 11.1 | ✅ 正确 |
| `:201-207` 流项 `EP_stream_type=1` | 11.1 | ⚠️ 只有视频时正确；音频-only CLPI 会被写成视频类型 |
| `:212-218` 保留旧 CPI 之后内容，delta 修正 mark/ext | 段地址平移 | ✅ 正确 |
| `:223` 只改 `number_of_source_packets`（offset 56） | CLPI ClipInfo | ⚠️ 未更新 SequenceInfo 的 `presentation_start/end_time`（45kHz 32 位，CLPI 偏移约 40+? 由段地址定位）、`TS_recording_rate` |
| 未触及 | 3D 的 `0x00020004/5/6` 扩展块 | ❌ depend-view CLPI 的 EP_map/ProgramInfo/extent 表不会更新 |

### 11.3 除 PTS 截断外还剩下的坑（按优先级）

1. **`I_end_position_offset` 恒 1**（`ClpiRebuild.cs:178`）：1080p 高码率帧常 >256KB，UHD 帧可 >1MB，seek 会偏；照 tsMuxer `:918-959` 的阈值表算即可（**10 行代码**）。
2. **`is_angle_change_point` 恒 0**（`:177`）：多角度盘（PlayItem `multi_angle`）上 seek/角度切换会退化；应从原 CPI 保留或按角度变化点置 1。
3. **`EP_stream_type` 恒 1**（`:204`）：音频-only CLPI（如纯演唱会音轨盘）会被错误标注。
4. **`byIndex` / 最近邻匹配**（`:115-141`）：静默错配；建议以 `(PTS>>9)` 为键，要求 SPN 严格递增，否则报错。
5. **`finePts` 越界置 0**（`:146`）：会把错误藏起来，PTS 会跳 5.8 秒；应抛异常并记录。
6. **SequenceInfo 不更新**：libbluray 的 `clpi_lookup_spn` 用 `spn_stc_start` 作为搜索起点（`clpi_parse.c:463`），播放器也会读 `presentation_*` 显示时长；注入改变首 PTS 或总时长时要同步。
7. **未做 CPI 段边界校验**：`Bits()` 读越界会抛 `IndexOutOfRangeException`（未包装成"CLPI 结构非法"），坏盘上体验差。
8. **3D 扩展块**：见 Q2；`Extent_Start_Point` 也是我们 `SsifRebuilder` 应该读取的权威表。
9. **CLPI 版本**：tsMuxer 写 `0200/0300`（`blurayHelper.cpp:419-423`）；我们保留原值没问题，但 UHD 盘建议校验 `0300`。

**交叉验证**：`libbluray/src/devtools/clpi_dump` 能逐条打印 coarse/fine（`clpi_dump.c:244-280`）和 Extent Start Table（`:209`）；`bdmvkit/clip.py` 是独立生成端；tsMuxer 是独立生成端。三方 diff 一次就能确认上面的偏差。

---

## 12. 特别关注 4：BD-J / index.bdmv / MovieObject.bdmv

### 12.1 结构（libbluray 提供完整字段表）

**index.bdmv**（`index_parse.c`）：

```
0    "INDX"
4    version (0100/0200/0240/0300)
8    Indexes_start_address (32)
12   ExtensionData_start_address (32)
16   reserved (24B)
40   AppInfo: length(32)=34, 1+1+1+1 位 + dynamic_range(4)+video_format(4)+frame_rate(4), user_data(32B)
Indexes_start:
  length(32)
  FirstPlayback(12B)  / TopMenu(12B)   ← 各: object_type(2)+reserved(30) + [HDMV: playback_type(2)+res(14)+id_ref(16)+res(32)] 或 [BD-J: playback_type(2)+res(14)+name[5]+res(8)]
  number_of_titles(16)
  每个 title(12B): object_type(2)+access_type(2)+reserved(28) + 同上对象
扩展 3.1 (UHD): disc_type(4)+4k(1)+hdr10plus(1)+dv(1)+hdr_flags(2) ...
```

**MovieObject.bdmv**（`mobj_parse.c`）：`MOBJ`+version、`extension_data_start(32)`@8、reserved 到 40；**@40 data_len(32)、@44 reserved(32)、@48 num_objects(16)**；之后每个 object = `resume_intention(1)+menu_call(1)+title_search(1)+padding(13)+num_cmds(16)` + `num_cmds × 12B` 命令。

**BDJO（BD-J 的对象表）**（`bdjo_parse.c` / `bdjo_data.h`）：`BDJO`+version，跳过 40 字节地址表，然后 TerminalInfo、AppCacheInfo、**AccessiblePlaylists**（`num_pl(11)+access_to_all(1)+autostart(1)+padding(19)` + 每项 5 字节 playlist 名 + 1 字节 padding）、AppManagementTable、KeyInterestTable、FileAccessInfo。

### 12.2 我们目前有什么？—— 有一个**偏移写错**的 `ReferenceScan`

`Engine/ReferenceScan.cs` 是唯一碰 index/MovieObject 的地方，但：

| 位置 | 代码 | 正确做法 | 影响 |
|---|---|---|---|
| `ReferenceScan.cs:62-64` | `p=40; FirstPlaybackObjects.Add(BE16(b,p+2)); TopMenuObjects.Add(BE16(b,p+4))` | first_play 在 `index_start+4`，其 HDMV `id_ref` 在 `index_start+10`；top_menu 在 `index_start+16`，`id_ref` 在 `index_start+22` | 现在读到的是 AppInfo 的 `length`/`initial_output_mode` 等字段，**输出恒为垃圾/0** |
| `ReferenceScan.cs:79-83` | `mobjStart=BE32(b,40); n=BE16(b,mobjStart)` | @40 是 `data_len`，**不是对象表地址**；num_objects 在 @48 | 同上，MovieObject 数量错误 |
| `ReferenceScan.cs:87` | `nCmd = BE16(b,p+3); q=p+5` | object 头 4 字节：flags(2)+num_cmds(2)，命令从 `p+4` 开始 | 命令流错位 1 字节 |
| `ReferenceScan.cs:91` | `opcode = b[q] >> 3` | 命令首字节 = `op_cnt(3) grp(2) sub_grp(3)`；PlayPL 是 `0x22`/`0x42`，**不能右移 3** | 永远匹配不到 `0x11-0x14` |
| `ReferenceScan.cs:95` | `plNum = BE16(b,q+4)` | playlist 号在 `dst`（字节 4..7，32 位）；且是否立即数由 `imm_op1` 位决定 | 取到高 16 位，恒 0 |

**结论**：`--refs` 目前在 HDMV 盘上给出的"某 mpls 未被任何影片对象引用"是**不可信**的；在 BD-J 盘上更是系统性错误（BD-J 的 playlist 引用在 BDJO，不在 MovieObject）。

### 12.3 遇到 BD-J 盘会怎样？

1. **读/分析**：`MplsParser` 按播放列表解析不受影响；但 `ReferenceScan` 会漏掉 BD-J 的 playlist 引用（BDJO accessible_playlists），`--refs` 结论错误。`--diag` 不区分 BD-J / HDMV。
2. **改 STN / CLPI 注入**：只要不改 index/MovieObject，播放路径通常还在；但 BD-J 应用（Java 菜单）可能：
   - 从 `BDJO` 的 `accessible_playlists` 取 playlist，从 MPLS STN 枚举音轨/字幕做语言菜单 —— **我们改 STN 后，Java 菜单里可能不出现新字幕/索引错位**（且无法像 HDMV 那样用 `Set Stream` 导航命令补偿）；
   - 依赖 `org_id/app_id` 与 JAR 内数据，**我们完全不碰 JAR**，所以不会破坏 Java 程序本身。
3. **`--iso`**：ImgBurn 逐字节封盘，BD-J 文件（`BDMV/JAR/*.jar`、`BDMV/BDJO/*.bdjo`、`BDMV/META`、`AUXDATA`）全保留，**安全**。
4. **风险点**：任何"重建盘"逻辑（`--finish`/`--mplsall` 新增 playlist、未来重写 index）若不更新 `BDJO` 的 accessible_playlists + JAR 内的 playlist 常量，BD-J 菜单会指向不存在的 playlist；而 MovieObject 不参与 BD-J，改它也救不了。
5. **MovieObject 重写风险**：我们目前**不写** index/MovieObject（`BdmvWriter` 只有 MPLS/CLPI 方法），这是对的。未来如果为了"新 playlist 可播放"去重写 MovieObject，**必须只对 HDMV 盘做**，BD-J 盘要提示"请在 BD-J 菜单里自行处理"，不能硬改。

### 12.4 可移植的校验实现（只读，建议做成 `--bdjcheck` / 并入 `--verify`）

按 libbluray 的解析逻辑逐条写 C#（clean-room，不抄代码）：

1. `index.bdmv`：magic/版本 ∈ {0100,0200,0240,0300}；`index_start` 在文件内；AppInfo `length==34`；first_play/top_menu 的 `object_type` ∈ {0,1}；`num_titles` × 12 不越界；BD-J title 的 `name` 必须有对应 `BDMV/BDJO/<name>.bdjo` 与 `BDMV/JAR/<name>.jar`；扩展 3.1（若有）解析 UHD 标志。
2. `MovieObject.bdmv`：magic/版本；@40 `data_len` 边界；@48 `num_objects`；每对象 `num_cmds × 12` 边界；命令 `grp/sub_grp/opt` 合法性（对照 `hdmv_insn.h` 枚举）；`PlayPL` 的 playlist 号必须存在于 `PLAYLIST/`；`id_ref`（Jump Object）必须 < num_objects。
3. `BACKUP/` 一致性：`BDMV/BACKUP/{index.bdmv,MovieObject.bdmv,PLAYLIST/*,CLIPINF/*}` 与主目录逐字节相同（libbluray 有回落，但规范要求；`disc.c:842` 还把 MovieObject 纳入 disc hash）。
4. **BD-J 识别**：`BDMV/JAR/` 或 `BDMV/BDJO/` 非空 → 标记"BD-J 盘"；`index` 中任一 title `object_type==1` → 强提示；输出警告"STN/CLPI 改动可能不被 Java 菜单感知"。
5. 引用闭环：MPLS→clip 存在（我们有）；`index/MovieObject/BDJO`→playlist 存在（**新增**）；`BDJO accessible_playlists` 的 5 字节名字 → `PLAYLIST/*.mpls`（**新增**）。

**工作量**：只读校验器约 **250-400 行 C#** + 单测；不需要写任何 BD-J 二进制。风险低。

---

## 13. 与 BDTool 现状的差距矩阵（具体文件:行）

| 能力 | BDTool 现状 | 差距 / 风险 | 参考实现 |
|---|---|---|---|
| MPLS STN 增删 | `BdmvWriter.cs:29/126/323`；`MplsParser.cs:168` | 只处理基础 STN；二级引用不重编号；扩展段不解析/不更新 | tsMuxer `composeSTN_table:2177`、`parseStnTableSS:1840`；libbluray `_parse_stn:215` |
| MPLS 扩展 2.1/2.2 | 未解析、未更新（仅平移 `ext_pos`，`PlaylistMarks.cs:346`） | **3D 盘注入后 SS 表失配** | tsMuxer `composeSTN_tableSS:1363`、`composeSubPathEntryExtension:1337` |
| MPLS 3.5（HDR） | 未解析 | UHD 盘写 MPLS 时若整段重建会丢 HDR 元数据（我们目前是原样保留字节，暂安全） | tsMuxer `composeUHD_metadata:1384`；libbluray `_parse_static_metadata:991` |
| CLPI EP_map 重建 | `ClpiRebuild.cs:58` | `i_end_position_offset` 恒 1、angle 恒 0、EP_stream_type 恒 1、SequenceInfo 未更新 | tsMuxer `composeEP_map*:806-963`；libbluray `clpi_lookup_spn:439` |
| CLPI ProgramInfo | `BdmvWriter.cs:249/406/466` | 追加/删除正常；未处理 3D 的 ProgramInfo_SS | tsMuxer `composeProgramInfo:626`、`composeExtentInfo:1044` |
| CLPI 3D 扩展块 | 未处理 | depend-view EP_map / extent 表陈旧 | 同上 |
| SSIF | `SsifRebuilder.cs`（6144 单位）+ `SsifCheck.cs` | 单位假设可能与真实盘不符；应以 CLPI Extent_Start_Point 为准 | tsMuxer `composeExtentStartPoint:1025`；libbluray `_parse_extent_start_points:631` |
| UDF / ISO | `IsoRunner.cs`（ImgBurn 外部进程） | 不能可复现、不能控制 extent/排序、依赖闭源工具 | tsMuxer `iso_writer.cpp`；udfkit `bluray.py`；libudfread 回读 |
| index / MovieObject | `ReferenceScan.cs`（偏移错误） | `--refs` 结论不可信；无 BD-J 识别 | libbluray `index_parse.c`、`mobj_parse.c`、`bdjo_parse.c` |
| 盘结构体检 | `DiscDiagnosis.cs`（只分类：单片/肉酱/3D） | 不做合规检查（UDF/CLPI/MPLS/index/BACKUP/引用闭环） | libbluray 全部 `_parse_*` + devtools |
| UHD 扩展 | 部分（`MplsParser.cs:308-324` 读 HEVC 属性） | index 3.1 / MPLS 3.5 / STN `num_dv` 未校验 | tsMuxer `writeBluRayFiles:345`、`composeUHD_metadata:1384` |

---

## 14. 交叉验证（oracle）矩阵

| 我们的写入 | 第一 oracle（读回） | 第二 oracle（独立生成后 diff） | 第三 oracle（字段级） |
|---|---|---|---|
| CLPI EP_map | `libbluray/src/devtools/clpi_dump -e -c`（LGPL，外部进程） | `bdmvkit/bdmvkit/clip.py:9 ep_map` 生成同输入 CLPI | tsMuxer `createCLPIFile` 产物 |
| MPLS STN / mark | `libbluray/src/devtools/mpls_dump` | tsMuxer `createMPLSFile` | `bdmvkit/playlist.py:23 mpls` |
| MPLS 2.1 STN_SS | **libbluray 不行** | tsMuxer 自己的 `parseStnTableSS`（可编一个小 C++ harness） | 自己写按 10.3 的 20 行 Python 解析器 |
| UDF 2.50 ISO | `libudfread`（LGPL，外部 C 工具） | tsMuxer `IsoWriter` 同内容出 ISO | udfkit `write_image` 出 ISO、`manifest` 逐文件扇区/SHA-256 |
| index / MovieObject | `libbluray/src/devtools/{mobj_dump,bdjo_dump}` | `bdmvkit/hdmv.py:25/147` 生成同结构 | tsMuxer `writeBluRayFiles` 的静态模板 diff |
| SSIF | libbluray 只把 `.ssif` 当文件读（`disc.c:716`），不解交织 | 用 CLPI Extent_Start_Point 反推 extent 序列与我们的输出比对 | tsMuxer `--3d-single-copy` / `createInterleavedFile` |
| UHD/HDR | libbluray `mpls_dump`（3.5 静态元数据） | tsMuxer v3 产物 | `MediaInfo`/`bdinfo-rs` 报告 |
| DV | dovi_tool `info`/`extract-rpu` | — | — |

---

## 15. 优先级 backlog（按"价值 × 成本"排序）

> 价值：对 5 个缺口的直接贡献；成本：C# 改动量 + 测试成本。风险写"做错会怎样"。

| # | 事项 | 参考（文件:函数） | 预计改动 | 风险 |
|---|---|---|---|---|
| **1** | **CLPI EP_map 规范修正**：`I_end_position_offset` 按 AU 长度分档（非 4K/4K 两套阈值）、`is_angle_change_point` 保留/设置、`EP_stream_type` 按流类型、`finePts` 越界抛错、SequenceInfo 的 `presentation_start/end_time` 同步 | tsMuxer `tsPacket.cpp:898 composeEP_map_for_one_stream_PID`（阈值 921-956）；bdmvkit `clip.py:19-21`；libbluray `clpi_parse.c:316/439` | **约 80-120 行 C# + 20 行单测**（改 `ClpiRebuild.cs` 一处 + `ClpiAdjust.cs` 补 SequenceInfo） | 低。做错只会 seek 偏移，可用 `clpi_dump` 对比立刻发现 |
| **2** | **删主音轨时重编号二级引用**：`sa_primary_audio_ref` / `sv_secondary_audio_ref` / `sv_pip_pg_ref` 全部按删除序号重映射；并校验数组长度与奇偶补齐 | libbluray `mpls_parse.c:326-383`；tsMuxer `composeSTN_table:2283-2335` | **约 80-120 行**（`BdmvWriter.RemoveFromMpls`） | 中低。做错会让二级音轨指向错误流，播放器行为异常但盘仍可读 |
| **3** | **MPLS 扩展段"识别 + 保留 + dump"**：解析 `ext_pos`、扩展表项（id1/id2/addr/len），`--dump/--diag` 显示 2.1/2.2/3.5；写入时原样保留（已做到，补校验） | tsMuxer `tsPacket.cpp:1951 parseExtensionData`、`1999 composeExtensionData`；libbluray `extdata_parse.c:29`、`mpls_parse.c:1061` | **约 150-200 行**（`MplsParser.cs` 新类 `MplsExtension`） | 低（纯读）；但为 #4 铺路，必须先做 |
| **4** | **3D 追加/删除字幕时同步 STN_table_SS（2.1）**：基础 PG 计数 +1/-1 时，在 2.1 的 PG 数组对应增删 2B（普通 PG）或 24B（SS PG），并修 3 层长度 + `ext_pos` | tsMuxer `tsPacket.cpp:2177 composeSTN_table(isSSEx)`、`2670 composePGS_SS_StreamEntry`、`1840 parseStnTableSS` | **约 200-300 行 + 3D 盘回归** | **中高**。做错会让 3D 盘的 2.1 块错位，影响 3D 字幕/PiP；必须配"写后按 10.3 解析"的自检 |
| **5** | **index / MovieObject / BDJO 只读校验器**：修正 `ReferenceScan` 偏移；新增 BD-J 识别、`BACKUP` 一致性、`BDJO accessible_playlists` → playlist 引用、PlayPL 解析（`dst` 32 位） | libbluray `index_parse.c:88/155/198`、`mobj_parse.c:53/128`、`bdjo_parse.c:120`、`bdmv_parse.c:34`；bdmvkit `hdmv.py:25/147` | **约 300-400 行**（新 `Engine/NavValidator.cs`，`ReferenceScan.cs` 重写 60 行） | 低（纯读）；但涉及 `--refs` 结论变更，需同步文档 |
| **6** | **盘结构体检 `--verify` 扩展**：UDF 版本/NSR03/AVDP/LVID/metadata partition map；CLPI 头/段地址/CPI 边界；MPLS STN 8 计数/二级引用长度/扩展表地址；index/MovieObject magic；`BACKUP` 与主目录逐字节；playlist↔clip↔index 引用闭环 | libbluray 全套 `_parse_*` 的边界检查 + `ChangeLog` 加固项；tsMuxer 的 `THROW` 条件 | **约 400-600 行**（`DiscDiagnosis.cs` 扩为 `DiscValidator`） | 中低（只读）；最大风险是"误报"，需要真实盘样本调阈值 |
| **7** | **SSIF 以 CLPI Extent_Start_Point 为准**：读 depend-view CLPI 的 `0x00020004`（累积 SPN），据此切 base/dep extent；替换 `SsifRebuilder.cs:99` 的 6144 固定假设 | tsMuxer `composeExtentStartPoint:1025`、`composeExtentInfo:1044`；libbluray `clpi_parse.c:631` | **约 150-250 行**（`SsifRebuilder.cs` + `ClpiRebuild` 读扩展段） | 中。做错会让重建的 SSIF 块边界与原盘不同（播放器仍可能容忍，但 `--ssifcheck` 会报差异）；做对后 `--inject3d` 兼容性显著提升 |
| **8** | **3D CLPI 扩展块重建**：depend-view 的 `ProgramInfo_SS`、`CPI_SS`、`Extent_Start_Point` 三元组随注入重算 | tsMuxer `tsPacket.cpp:1044 composeExtentInfo` | **约 250-350 行**（`ClpiRebuild.cs` 扩展） | 中高。仅 3D 盘受影响；必须与 #7 一起做 |
| **9** | **UDF 2.50 自写 ISO（MVP）**：VRS/AVDP/VDS/LVID/Partition+Metadata Partition Map/FSD/FE/FID/mirror/extent 分配，先只支持"无 3D、单层"；`--iso --writer=self` | tsMuxer `iso_writer.cpp:615/854/895/995/1244/1267/1353`；udfkit `bluray.py:138/148/334/360/390/416` | **约 900-1400 行 C#** + libudfread 回读脚本 100 行 C | 高。字段/CRC/时间戳易错；但可用 libudfread + ImgBurn 双回读兜底；建议分两阶段：先"只读校验我们的 ISO"再"自写" |
| **10** | **可复现 ISO**：固定 UTC 时间戳/时区字段、固定 volume UUID/`*tsMuxeR` 风格 impId、文件/目录排序键固定、extent 分配确定性；输出 `--manifest`（每文件 LBN/长度/SHA-256） | tsMuxer `iso_writer.cpp:1430`、`:93 writeTimestamp`、`:1181 volumeSetIdentifier`；udfkit `manifest.py` | **约 120-200 行**（依赖 #9） | 中低。做错只是不可复现；有 #9 的结构后可增量做 |
| **11** | **UHD 扩展校验**：index 3.1（disc_type/4K/HDR10+/DV）、MPLS 3.5（静态元数据）、STN `num_dv` 与 DV 流 coding=0x24 的 `dynamic_range_type` 一致性、CLPI HEVC 属性 | libbluray `index_parse.c:198`、`mpls_parse.c:991`、`clpi_parse.c:45`；tsMuxer `writeBluRayFiles:345`、`composeUHD_metadata:1384` | **约 200-300 行**（并入 #6） | 低（只读）；可发现"UHD 盘被当 BD 处理"的一类问题 |
| **12** | **DV RPU 提取/注入（按需）**：先只做"校验 DV 层存在 + profile 识别"，真要改再引入 dovi_tool 作为外部 CLI | dovi_tool `src/dovi/rpu_extractor.rs:49`、`rpu_injector.rs:92/121`、`dolby_vision/src/rpu/dovi_rpu.rs:107` | 校验 50 行；注入 300+ 行或外部进程 | 中。当前需求弱，建议延后；MIT 可外部调用 |

**推荐执行顺序**：1 → 2 → 3 → 5 → 6 → 4 → 7 → 8 → 9 → 10 → 11 → 12（其中 9/10 可以并行给一个人，4/7/8 需要 3D 样盘）。

---

## 16. 许可证与"可抄边界"（本轮核对结果）

| 项目 | 许可证 | 能否抄代码 | 本轮依据 |
|---|---|---|---|
| tsMuxer | Apache-2.0 | ✅ 可移植（保留 NOTICE，修改文件标注） | `LICENSE` 首行 |
| udfkit | Apache-2.0 | ✅ 可移植算法 | `pyproject.toml` + `LICENSE` |
| ssifSource | MIT | ✅ 可移植（mplsReader 小工具） | `LICENSE` "MIT license" |
| dovi_tool | MIT | ✅ 可移植 | `LICENSE` "MIT License" |
| bdmvkit | LGPL-3.0-or-later | ❌ 不抄，只对拍 | `pyproject.toml: license` |
| libbluray / libudfread | LGPL-2.1-or-later | ❌ 不抄；只读字段表 + 外部进程 | `COPYING` + 文件头 |
| bdinfo-rs | LGPL-2.1-or-later | ❌ 不抄 | `Cargo.toml: license` |

**结论**：BDTool 的 MIT 形态下，**真正能"翻译进 src"的只有 tsMuxer（UDF/EP_map/STN 布局）、udfkit（UDF 算法）、ssifSource（MPLS 读取小工具）、dovi_tool（DV）**。libbluray 的字段表仍然是最高权威，但只能"照着规范重写 + 用它的 dump 工具对拍"。

---

## 附录 A：本轮实际读取的文件（可复现）

**tsMuxer（raw.githubusercontent.com/justdan96/tsMuxer/master/）**
`tsMuxer/{blurayHelper.cpp,blurayHelper.h,iso_writer.cpp,iso_writer.h,tsPacket.cpp,tsMuxer.cpp,muxerManager.cpp,abstractMuxer.cpp,abstractMuxer.h,main.cpp,singleFileMuxer.cpp}`、`LICENSE`；目录枚举 `github.com/justdan96/tsMuxer/tree/master/tsMuxer`。

**libbluray 1.5.0（Debian `libbluray_1.5.0.orig.tar.xz`）**
`src/libbluray/bdnav/{mpls_parse.c,mpls_data.h,clpi_parse.c,clpi_data.h,index_parse.c,index_data.h,bdmv_parse.c,extdata_parse.c}`、`src/libbluray/hdmv/{mobj_parse.c,mobj_data.h,hdmv_insn.h,hdmv_vm.c}`、`src/libbluray/bdj/{bdjo_parse.c,bdjo_data.h}`、`src/devtools/{clpi_dump.c,mpls_dump.c,mobj_dump.c,bdjo_dump.c}`、`COPYING`。

**bdmvkit（raw.githubusercontent.com/kajisho5/bdmvkit/master/）**
`bdmvkit/{clip.py,playlist.py,hdmv.py,disc.py,formats.py,m2ts.py,nav.py,plan.py,program.py}`、`pyproject.toml`、`COPYING`。

**udfkit（raw.githubusercontent.com/kajisho5/udfkit/master/）**
`udfkit/{bluray.py,manifest.py,info.py,contract.py}`、`pyproject.toml`、`LICENSE`。

**libudfread 1.2.0（Debian tarball）**
`src/udfread.c`、`src/ecma167.h`、`COPYING`。

**bdinfo-rs-core 5.0.0（crates.io 源码包）**
`src/bdrom/{mpls.rs,interleaved.rs,clpi.rs,disc.rs}`、`src/vfs/udf/{descriptor.rs,icb.rs,source.rs}`、`Cargo.toml`。

**ssifSource（raw.githubusercontent.com/slavanap/ssifSource/master/）**
`ssifSource/{mplsReader.c,Filter.mplsSource2.cpp,Filter.ssifSource.cpp}`、`LICENSE`。

**dovi_tool（raw.githubusercontent.com/quietvoid/dovi_tool/main/）**
`src/dovi/{rpu_extractor.rs,rpu_injector.rs}`、`dolby_vision/src/rpu/{dovi_rpu.rs,rpu_data_header.rs}`、`LICENSE`。

**BDTool 本地只读**：`src/Engine/{ClpiRebuild,ClpiAdjust,EpScan,MplsParser,BdmvWriter,PlaylistMarks,SsifRebuilder,DiscDiagnosis,ReferenceScan}.cs`、`src/IsoRunner.cs`、`src/App.xaml.cs`（CLI 入口）、`docs/ecosystem-bluray.md`。未修改 `src` 下任何文件。

## 附录 B：关键常量速查

| 常量 | 值 | 出处 | 含义 |
|---|---|---|---|
| `SECTOR_SIZE` | 2048 | `tsMuxer/iso_writer.h:9` | UDF 逻辑扇区 |
| `METADATA_START_ADDR` | 320 | `iso_writer.h:11` | 640K/2048 |
| `MAX_EXTENT_SIZE` | 0x40000000 | `iso_writer.h:12` | 单 extent 上限 1GiB |
| `NEXT_EXTENT` | 0xc0000000 | `iso_writer.h:13` | 续接描述符标志 |
| `MAX_EXTENTS_IN_EXTFILE` | 105 | `iso_writer.h:18` | FE 内 AD 数上限 `(2048-216-32)/16` |
| `MAX_EXTENTS_IN_EXTCONT` | 124 | `iso_writer.h:19` | 续接描述符内 AD 数上限 |
| `META_BLOCK_PER_DATA` | 16×10^9 | `iso_writer.h:15` | 每 1GB 数据预留 16 块元数据 |
| `MAIN_INTERLEAVE_BLOCKSIZE` | 6144×3168 = 19,464,192 | `iso_writer.h:21` | 3D base 流交织块 |
| `SUB_INTERLEAVE_BLOCKSIZE` | 6144×1312 = 8,060,928 | `iso_writer.h:22` | 3D dep 流交织块 |
| `MAX_MAIN_MUXER_RATE` | 48,000,000 | `iso_writer.h:24` | 主 TS 码率上限（CLPI `TS_recording_rate` 用 /8） |
| `MAX_4K_MUXER_RATE` | 109,000,000 | `iso_writer.h:25` | UHD 码率上限 |
| `MAX_SUBMUXER_RATE` | 35,000,000 | `iso_writer.h:26` | MVC 从流上限 |
| `META_UNIT` | 32 | `udfkit/bluray.py:72` | metadata alloc/align unit（32 块=64K） |
| `PARTITION_START` | 257 | `udfkit/bluray.py:71` | 分区起点（udfkit 风格） |
| EP coarse/fine | 14/11 bit | 第 11.1 节 | PTS 分片规则 |
| `InterleaveUnit` | 6144 | `BDTool/SsifRebuilder.cs:99` | **我们的假设**，建议改为读 CLPI Extent_Start_Point |
| APPINFO 3D 标志 | 0x38 bit4 | `ssifSource/Filter.mplsSource2.cpp:78` | `mvc_base_view_r_flag` |
