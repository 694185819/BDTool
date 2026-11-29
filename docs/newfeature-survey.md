# 第三次摸排：BDTool 新功能候选调研

- 日期：2026-11-29
- 范围：BDTool（C# / WPF，`C:\BDTool`）在「蓝光原盘编辑与制作」概念内的新功能候选；不含纯转码、播放器、纯 remux 类产品化建议。
- 方法：`web_fetch` 直接读开源仓库源码/文档（不 clone、不改 `C:\BDTool\src`），结合本地 `src/Engine/*` 与 README 的已知限制评估改动面；引用的文件/函数均为本轮实际读到或第二轮已逐字核对过的位置。
- 结论口径：**价值**看"原盘 DIY 用户是否真的会反复用"；**契合度**看是否属于"蓝光原盘的编辑/制作"（把盘转成 MKV 这类不算主功能）；**成本**按单人 C# 增量开发估。
- 本轮相对第二轮的增量证据（第二次摸排未覆盖或结论需修正）：
  1. `kajisho5/bdmvkit` 已到 0.8，**开源侧第一次出现完整的 HDMV 菜单/导航生成器**（按钮、方向键、弹窗、动效菜单、播放列表、index/MovieObject），并用 libbluray 回放做验收；
  2. `b-town-bit/hdmv-menus`（**MIT**，Rust + C API）能直接读出现有盘的 IG 菜单页/按钮/图片，并**解释 HDMV 程序**算出每个按钮最终跳到哪个 playlist —— "菜单读取"从"只能解析段"升级为"能读懂导航"；
  3. FFmpeg 出现**非上游**的 PGS 工具链分支（`n8.1-pgs7.0`：ASS/SRT → PGS，保留 fade/move/颜色动画；29–30 个补丁，未合并），使"ASS 特效字幕转 PGS"的可行性明显上升，但依赖风险仍高；
  4. `dovi_tool` / `libdovi` 的 C API 形态确认（`dovi_parse_rpu_bin_file`、`dovi_rpu_get_header`），C# 可通过 P/Invoke 使用，但**原盘内 DV 流重封装**仍是另一个量级的工程；
  5. tsMuxer（Apache-2.0）的 CLI 语义确认：`--cut-start/--cut-end`、`--auto-chapters/--custom-chapters`、`--insertBlankPL`、MKV 输入、`--blu-ray/--blu-ray-v3` —— 是裁切/章节/反向往制作的现成语义参考（但它是重写流的做法，我们可做得更轻）。

---

## 0. 结论先行

- 共评估 **23 个候选**；其中 **14 个值得做**（含 3 个"先做"、7 个"下一批"、4 个"顺手做"）、3 个观察、2 个暂缓、4 个明确不做（见第 3 节矩阵）。
- **推荐下一步做这 3 个**（理由见第 4 节）：
  1. **P1 MPLS 级无损裁切**（去片头/片尾，视频+音轨+字幕一起裁，不动码流）；
  2. **P3 章节自动生成**（黑场/静音/镜头切换 → PlayListMark，并自动吸附关键帧）；
  3. **S3 字幕自动对齐**（ffsubsync 式 FFT 指纹 + 帧率检测，接现有 `--sup-shift`）。
- 三个都满足：**工期 3 天–2 周**、只在现有 `Engine` 层增量、不引入新的重量级运行时、直接命中最高频用户诉求（裁片头 / 自制盘章节 / 外挂字幕对轴）。
- **最被高估的方向**：IG 菜单制作。开源侧现在有 bdmvkit 这个强参考，但"从零做菜单"是 2–3 个月、且要实机兼容矩阵的独立产品；BDTool 更适合先做**菜单只读体检**（M1），而不是重绘/新建。
- **最被低估的方向**：盘体检报告（Q1）。现有 `--diag/--verify/--compare` 已有一半原料，补成"人类可读 + 机器可读 + 严重级"的报告只需 1–2 周，是发布前 QC 和售后诊断的抓手。
- **明确不做**：视频转码、预览播放、DV7→8 的回灌流水线、BDMV→MKV 作为主功能、MKV→BDMV（本期）。理由见第 5 节。

---

## 1. 判定基准：我们有什么、缺什么

### 1.1 已有能力（与本次候选直接相关的部分）

| 层 | 现有实现 | 对新功能的意义 |
|---|---|---|
| 播放列表读 | `src/Engine/MplsParser.cs`（含 `ConnectionCondition` at :48/:135、still_mode/time :142-143、STN 8 组计数 :189） | MPLS 裁切/合并/多入口的解析基础已具备 |
| 播放列表写 | `BdmvWriter.cs` 只做 STN 增删与二级引用重编号；`PlaylistMarks.cs` 只重写 mark 段（段外逐字节不变）；`MplsExtensions.cs` 重写扩展块 | **没有"完整 MPLS 写入器"**，这是 P2/P4 的主要成本 |
| 章节 | `PlaylistMarks.cs` + `--marks/--marks-set`（14 字节/项，45 kHz，写后自检） | P3 自动章节只差"候选点生成" |
| EP_map | `EpScan.cs`（H.264/HEVC IRAP 扫描）、`ClpiRebuild.cs` | 裁切点时吸附 IRAP、合并/裁切后重建 CLPI 的原料 |
| M2TS 编辑 | `M2tsSplicer.cs`（逐 192B 包插入/删流/PMT 维护；:48-51 已有"插入内容超过剪辑出点则截断"的 `DroppedAtEnd`） | 音轨裁切可扩展；但**不裁已有音轨** |
| 字幕 | `PgsReader.cs`、`SupShift.cs`（整体平移）、`PgsHdrPalette.cs`（HDR 调色板）、外部 `sub2sup/`（SRT/ASS→SUP） | 自动对轴可直接接 `SupShift`；合并/特效渲染要扩 sub2sup |
| 音轨 | `Ac3File/Eac3File/DtsFile/TrueHdFile`、`SilentAc3.cs`（免 ffmpeg 静音 AC-3）、`--mkac3` | LPCM 是唯一缺的注入格式；TrueHD 静音补齐是裁切/补齐的难点 |
| 盘级检查 | `DiscDiagnosis.cs`（盘型/复用/明细）、`CompareReport.cs`（文件清单 :62 + 播放列表 :80 + 汇总 :173）、`ReferenceScan.cs`、`--verify` | Q1/Q2 的整合基础 |
| 导航读 | `NavParser.cs`（index/MovieObject/BDJO）、`ReferenceScan.cs`（标题→对象→playlist） | 菜单只读体检 M1 的落点；写 index/MovieObject 尚缺（P2/P4 才需要） |
| 自动化 | `App.xaml.cs` 的 CLI 表（:16-19）、job 文件、`BuildRunner`/`IsoRunner`/`GuiTasks` | 批量队列 B1 的落点 |
| ISO | `UdfWriter.cs`（UDF 2.50 自写）+ `IsoRunner`（ImgBurn 兜底） | 容量/层断裂预算（并入 Q1） |

### 1.2 已确认的缺口（本轮不会重复调研）

- 菜单（IG）修改：README「已知限制」明确"菜单（IG）修改能力已移除"；`App.xaml.cs:1324` 还留着 `--igbuild`（改字并回写 clip）的注释，但命令不在 CLI 表里 —— 上一版走的是"改字"，不是"重绘/新建"；
- 视频转码、DV/HDR10+ 元数据解析、批量队列、预览播放、段落级音轨编辑：均无。

### 1.3 许可证基线（决定"能不能抄代码"）

BDTool 是 MIT。按第二轮已核对的许可证矩阵：
- **MIT/Apache-2.0/BSD 可移植算法**：dovi_tool、hdr10plus_tool、tsMuxer、truehdd、udfkit、SubtitleEdit、ssifSource、libpgs 等；
- **LGPL（libbluray、bdmvkit、BDInfo 等）**：只读规范/外部进程对拍，不逐行翻译；
- **GPL（SUPer、avs2bdnxml、delaycut、thdmerge、MKVToolNix、HandBrake）**：只作命令行外部工具或算法思路；
- **bdmvkit 是 LGPL-3.0-or-later**：README 声明"可在任意许可证的程序中使用"，但跨语言逐行翻译风险高；本项目把它当**独立进程/oracle**最稳；
- **hdmv-menus 是 MIT**：C API 可直接 P/Invoke（需随包分发 `hdmvmenus.dll`，保留版权声明）；
- **FFmpeg 是 LGPL-2.1**：不复制代码，只进程调用；PGS 分支同样只能外部调用。

---

## 2. 逐项调研（固定格式）

> 编号 M/D/S/A/P/Q/B/R 分别对应：菜单 / DV·HDR / 字幕 / 音轨 / 盘级 / 质量保障 / 批量 / 其他。
> "实现成本"里的"改动面"是建议落点，不是承诺。

### 2.1 菜单（IG）

【功能】M1 IG 菜单只读体检与导出（`--menus`：列出页面/按钮/方向键/命令/最终去向，导出每页与按钮 PNG）
用户价值：**中高**。修菜单、翻译菜单、合盘前确认"这个按钮到底播哪个 playlist"是高频疑问；只读、零破坏，能直接并入现有 `--diag`/`--refs` 报告。
开源参考：`b-town-bit/hdmv-menus`（MIT，Rust + C API）——`crates/hdmv-menus-c/include/hdmv_menus.h` 的 `hdmv_disc_open` / `hdmv_disc_menus_json` / `hdmv_disc_menu` / `hdmv_menu_draw` / `hdmv_picture_free` / `hdmv_menu_free`，HDMV 程序解释器在 `crates/hdmv-menus/src/vm`（Python/Rust 侧另有 `menu.buttons(page)`/`disc.links(menu)`/`disc.crawl()`，可直接取每个按钮的最终去向）；`SAPikachu/igstools`（Python）`igstopng`（IGS→PNG，旧但可直接跑）；`libbluray` `src/libbluray/decoders/ig_decode.c::ig_decode_interactive/_decode_interactive_composition/_decode_page/_decode_bog/_decode_button`（字段级规范）。
实现成本：**1–1.5 周**。改动面：新增 `src/Engine/MenuReader.cs`（优先 P/Invoke `hdmvmenus.dll`，纯 C# 兜底解析 ICS/PDS/ODS）+ `App.xaml.cs` 新命令 + `MainWindow` 菜单页 + 报告并入 `DiscDiagnosis`。
风险与坑：hdmv-menus 较新、版本/发布形态需锁定（随包分发 DLL、x64/ARM64 两套）；BD-J 盘它只报"runs Java"、不跟；AACS 加密盘需要 libaacs（我们通常操作解密后的盘，问题不大）；菜单动效/弹窗只能读首帧；C API 返回的字符串/图片内存要按 `hdmv_*_free` 释放。
与我们概念契合度：**高**（纯原盘结构理解，天然属于"编辑前诊断"）。

【功能】M2 现有 IG 菜单的按钮图片/文字重绘（原地替换 ODS/PDS，导航命令保持不变）
用户价值：**中**。零售盘改中文菜单/换按钮文字是真实需求，但用户面窄；上一版 `--igbuild` 已证明"改字并回写 clip"这条路存在，但被移除。
开源参考：`b-town-bit/hdmv-menus`（解码/渲染，MIT）+ `kajisho5/bdmvkit` `bdmvkit/igs.py::ig_stream/_objects/quantize/auto_nav/patch_ig_stream_type`（**完整的 IG 流编码器**：ICS/PDS/ODS、按钮 12 字节命令、PMT stream type 0x91 修正；LGPL，只作算法参考/外部进程）+ `libbluray` `ig_decode.c` 字段表。
实现成本：**3–4 周**。改动面：新增 `src/Engine/IgWriter.cs`（段编码 + PES 封装 + PMT/PCR 修正），改 `M2tsSplicer` 支持"删旧 IG PID + 插新 IG PES"，再用 `ClpiRebuild` 重算包数/EP_map（IG 段长度变化会改变 clip 包数），GUI 加"菜单编辑"页。
风险与坑：菜单是导航核心，错一个命令就"卡菜单"；不同播放机对 IG 缓冲/超时/多页行为差异大，必须 VLC/mpv/PowerDVD/松下/索尼实机矩阵；替换后要同步 PMT、CLPI 的 stream 属性与包数；动画按钮（多 ODS）和调色板复用容易错位；工作量主要不在编码，在验证。
与我们概念契合度：**高**，但**本期不建议**（成本/风险与用户面不匹配）。

【功能】M3 新 IG 菜单制作（从零给自制盘做带按钮的菜单，含弹窗/动效/播放列表入口）
用户价值：**中**。自制盘/剧集盘确实需要菜单，但 BDTool 现有用户主要是"改零售盘"，不是从零授权；这会把产品推向另一个赛道。
开源参考：`kajisho5/bdmvkit` 0.8（Python/LGPL）——`Disc.add_menu/add_popup`、`MenuButton`、`bdmvkit/igs.py::ig_stream`、`bdmvkit/nav.py::Navigation/write_program/chapter_marks`、`bdmvkit/hdmv.py::jump_title/play_pl/set_button/if_equal/movie_objects/index_bdmv`、`bdmvkit/playlist.py::mpls`；README 明确"每个盘用 libbluray 回放验收"（按钮/章节/播放列表/弹窗/循环全部有测试）。这是目前**唯一成熟的开源完整参考**。
实现成本：**2–3 个月**。改动面：IG 编码器 + HDMV 命令汇编 + 完整 MPLS/index.bdmv/MovieObject.bdmv 写入 + 菜单素材流程 + GUI；现有 `NavParser` 只读、`BdmvWriter` 只能改 STN，等于新建一个子系统。
风险与坑：极高。导航/命令/寄存器语义、菜单 loop/still/pop-up、BD-J 与 HDMV 混用、多播放机兼容，任何一项都能吞掉数周；bdmvkit 是 LGPL，直接翻译有合规风险（独立进程调用最稳，但 Python + ffmpeg 又引入新依赖）。
与我们概念契合度：**高**（"制作"侧），但**本期不做**；若将来做，建议以"独立进程调用 bdmvkit/自研 clean-room"两条线分别打样。

### 2.2 Dolby Vision / HDR10+

【功能】D1 DV 层与 RPU 体检（profile/level、BL/EL 是否存在、RPU 帧数、STN `num_dv`/CLPI 属性是否一致）
用户价值：**中高**。UHD 盘发布前确认"DV 层没坏、播放机为什么不亮 DV"是真实痛点；比外部 dovi_tool 更贴原盘结构（能查 MPLS/CLPI 与视频流是否自洽）。
开源参考：`quietvoid/dovi_tool`（MIT）——`dolby_vision/examples/capi_rpu_file.c` 的 `dovi_parse_rpu_bin_file` / `dovi_rpu_get_header` / `dovi_rpu_get_error`（libdovi C API，可 P/Invoke）；`dolby_vision/src/rpu/dovi_rpu.rs::parse_rpu`(:107) / `write_hevc_unspec62_nalu`(:236) / `get_enhancement_layer_type`(:341)；`dolby_vision/src/rpu/rpu_data_header.rs::RpuDataHeader::validate`(:130) / `get_dovi_profile`(:178)；libbluray `mpls_parse.c::_parse_stn`（`num_dv`）、`clpi_parse.c::_parse_stream_attr`（0x24 的 `dynamic_range_type`）、`index_parse.c::_parse_indx_extension_hevc`（3.1 的 `dv` flag）。
实现成本：**1–1.5 周**。改动面：新增 `src/Engine/DvProbe.cs`（从 M2TS PES 重组 HEVC NAL，找 NAL_UNSPEC62，解析 RPU header 最小字段），接 `--dump/--verify`；深度校验可选 P/Invoke `libdovi.dll`。
风险与坑：RPU 可能跨 PES 边界被切开，要先按 PES 长度 + NAL 起始码重组；profile 4/5/7/8 字段不同，`validate` 不可全信；EL 是独立 PID/子路径，RPU 在 BL 还是 EL 要按 profile 判断；P/Invoke 的 `DoviRpuOpaque` 生命周期要按 C API 释放。
与我们概念契合度：**中高**（UHD 原盘 QC 是"编辑/制作"的一部分）。

【功能】D2 DV Profile 7 → 8.1 转换/回灌（去 EL、RPU 重注入回原盘）
用户价值：**中**。需求真实（兼容非 DV 播放机/重编码），但 BDTool 不做视频转码，真正要的是"外部重编码后把 RPU 灌回去"，流程长。
开源参考：`dovi_tool` README 的 `-m 2 convert --discard`、`demux`/`mux`（BL+EL 交织）；`src/dovi/rpu_injector.rs::inject_rpu`(:92) / `interleave_rpu_nals`(:121) / `get_rpu_and_index_to_insert`(:158)（RPU 必须是 AU 最后一个 NALU）；`src/dovi/rpu_extractor.rs::extract_rpu`(:49) / `extract_rpu_from_el`(:59)。
实现成本：**4–6 周**。要做 HEVC ES 级解包/重封装 + M2TS 重打 + EP_map/CLPI/MPLS 重建；BDTool 没有视频 ES 重封装器（`M2tsSplicer` 只做插入/删流，不重排视频 PES）。
风险与坑：高。改视频流等于重打整段 M2TS：PCR/PTS、EP_map、CLPI 的 `num_source_packets`、MPLS STN 的 `num_dv`/SubPath_type=10 全要同步；一个包级错位就全片不可播；还要实机验证 DV 灯是否亮。
与我们概念契合度：**低-中**（更像压制流水线，不是原盘编辑）。

【功能】D3 HDR10+ (ST 2094-40) SEI 检测与校验
用户价值：**中**。零售 UHD 盘存在 HDR10+；可查"元数据是否存在/顺序错乱/与 DV 冲突"，属于发布 QC 的便宜项。
开源参考：`quietvoid/hdr10plus_tool`（MIT）——`src/main.rs`（`Extractor::extract_json` / `Injector::inject_json` / `Remover::remove_sei`，`--verify`、`skip_validation`）；README 的"解码序 vs 显示序"错乱判据（`SceneFrameNumbers` 出现大量 1–3 帧场景）；`agentjp/bdinfo-rs` 的 `bdinfo_rs_core/codec/hevc.rs`（HDR SEI 扫描，`is_hdr10_plus`，docs.rs 源码可见）；dovi_tool `--drop-hdr10plus` 说明两者会冲突。
实现成本：**3–5 天**（只读检测；SEI 解析 < 300 行）。改动面：`--dump/--verify` 增加 HDR10+ 字段与"顺序可疑"警告；不写。
风险与坑：低（只读）。真正的坑是"检测到≠能处理"：注入/删除 HDR10+ 要改视频流，本期不做；HDR10+ 与 DV 同时存在时播放机行为取决于机型，报告里要写清楚"检测到冲突，不自动改"。
与我们概念契合度：**中高**（UHD QC，和 D1 同一份报告里出）。

### 2.3 字幕进阶

【功能】S1 ASS/SSA 特效字幕 → PGS（保留 `\move`/`\fad`/`\t`/`\clip`/颜色动画等排版与动画）
用户价值：**高**。这是中文 DIY 最大的单点痛点：现有 `sub2sup` 对复杂 ASS 排版/动画支持有限，而特效字幕直接决定观感。
开源参考：FFmpeg 的非上游 PGS 分支（LGPL-2.1，`n8.1-pgs7.0`，29 个补丁，未合并）——PGS encoder + libass 渲染 + `fftools/ffmpeg_enc_sub.c` 编排（render/quantize/animate/coalesce）、palette delta、overlap lookahead、`max_cdb_usage` 缓冲区控制；`cubicibo/SUPer`（GPL-3.0，`bytestream/verifier.py` 合规判定）；`avs2bdnxml`（GPL-3.0，`sup.c::write_subtitle` 带宽预算）；libass（ISC，`ass_render.c` / `ass_parse.c` / `ass_rasterizer.c`）；SubtitleEdit（MIT/Apache 子目录）`src/libuilogic/Export/ImageRenderer.cs::GenerateBitmap`、`src/libse/BluRaySup/BluRaySupPicture.cs::CreateSupFrame`。
实现成本：**2–3 周**（若接受"可选外部 ffmpeg-pgs 构建"则 3–5 天接入 + 回读校验；自研 ASS 渲染引擎不建议）。改动面：`FfmpegTool.cs` 增加能力探测（`-encoders` 里找 `pgssub`）、`sub2sup` 增加后端选择、SUP 回读复用 `PgsReader`、写出后接 PGS 合规自检。
风险与坑：高。依赖非上游构建，版本/参数/输出都可能变；libass 对 `\blur`/`\be`/某些 VSFilter 扩展也不是 100%；PGS 缓冲区（CDB/窗口）超限要丢弃或拆事件；HDR 盘的字幕还要接 `--sup-hdr` 的调色板链路；必须逐帧哈希对拍 SubtitleEdit/SUPer 输出，并实机验证。
与我们概念契合度：**高**（字幕注入的核心竞争力）。

【功能】S2 双语/多字幕合并（中英同屏、两条 SUP 合成一条）
用户价值：**中高**。DIY 常见需求；现在要先用 Aegisub 合并字幕再转 SUP。
开源参考：SubtitleEdit `src/libuilogic/Export/ExportHandlerBluRaySup.cs::WriteOverlapping`(:249) / `Compose`(:355) / `Merge`(:409)、`src/libse/BluRaySup/BluRaySupPicture.cs::CreateSupFrame(objects)`(:1601)（多对象显示集）；`avs2bdnxml`/SUPer 的多事件合成；`libpgs`（Rust，Apache-2.0 OR MIT）`src/pgs/display_set.rs` 的显示集模型。
实现成本：**1–2 周**。改动面：优先在 `sub2sup/` 里做（按时间切片 → 多对象 PCS/ODS、位置偏移、epoch start 清屏策略）；或新增 `src/Engine/SupMerge.cs` 处理两条 SUP。
风险与坑：中。PGS 一个 epoch 的对象/窗口数上限，播放机容忍度不同；两套调色板要合并量化（颜色多时用 Median Cut）；重叠字幕的"谁先结束"决定显示集切分；必须逐帧哈希对拍 SubtitleEdit 输出。
与我们概念契合度：**高**。

【功能】S3 字幕自动对齐（音频指纹/FFT + 帧率检测，输出 offset 与置信度，接 `--sup-shift`）
用户价值：**高**。外挂字幕时间轴不匹配是最高频问题；现在只能手动猜 `--sup-shift` 的毫秒数，试错成本高。
开源参考：`smacke/ffsubsync`（MIT）——`ffsubsync/aligners.py::FFTAligner.fit/_compute_argmax`、`MaxScoreAligner.fit_gss/fit`、`ffsubsync/constants.py`（`SAMPLE_RATE=100` Hz、`FRAMERATE_RATIOS=[24/23.976, 25/23.976, 25/24]`、`DEFAULT_MAX_OFFSET_SECONDS=60`）；`kaegi/alass`（GPL-3.0）`alass-core/src/alass.rs::align_constant_delta`(:155) / `align_with_splits`(:361)（分段偏移参考）。
实现成本：**1.5–2 周**。改动面：新增 `src/Engine/SubtitleSync/`（VAD、radix-2 FFT 或 `System.Numerics.Complex` 手写、黄金分割帧率搜索），`SupShiftWindow` 加"自动检测"按钮 + `--sup-sync` 命令；参考语音用现有 `FfmpegTool` 抽音轨解码。
风险与坑：中低。错偏移会毁字幕 → 必须显示 offset/帧率比/置信度并支持预览；中文 VAD 阈值要调；片头长静音/多段广告会造成分段偏移（先做单段整体偏移，分段留二期）；23.976/25 的采样误差要按 100 Hz 栅格舍入。
与我们概念契合度：**高**（字幕注入的前置工序）。

【功能】S4 PGS 输出合规自检（缓冲/CDB/窗口/时间戳，只报错不改流）
用户价值：**中**。避免"自己看没问题、播放机卡顿/丢字幕"；发布前体检的一环。
开源参考：`cubicibo/SUPer`（GPL-3.0）`bytestream/verifier.py`（漏桶、每显示集预算、PTS/DTS sanity）；FFmpeg pgs 分支的 `max_cdb_usage` 速率控制；`libpgs`（Apache-2.0 OR MIT）`src/pgs/{display_set,rle,segment}.rs`。
实现成本：**3–5 天**。改动面：新增 `src/Engine/PgsCompliance.cs`，接在 `SupShift`/注入路径的 SUP 写出后。
风险与坑：低（只报错）；需要真实播放机样片校准阈值，避免误报。
与我们概念契合度：**中高**。

### 2.4 音轨进阶

【功能】A1 独立音轨段落裁切/静音补齐（按时间裁 AC-3/E-AC-3/DTS/DTS-HD/TrueHD，含 TrueHD+AC3 双子流）
用户价值：**高**。删片头/广告、把音轨对齐剪辑后的画面、给短音轨补静音，都是"注入前/后"的常见手工活；现在只能整体 delay，不能裁。
开源参考：tsMuxer（Apache-2.0）`tsMuxer/main.cpp` 的 `--cut-start/--cut-end`（USAGE.md）；`delaycut`（GPL-3.0）`src/delayac3.cpp::Delayac3::delayFile`（正延迟插静音帧、负延迟丢帧，`sil48.h` 预置合法帧）；`thdmerge 1.2`（GPL）的 `-t` 截断语义；FFmpeg `-ss/-to -c copy`（LGPL，仅外部）；BDTool `M2tsSplicer.cs` 的 `Result.DroppedAtEnd`（现有只在"插入内容超过剪辑出点"时截断，不裁已有音轨）。
实现成本：**1–2 周**。改动面：新增 `src/Engine/AudioTrimmer.cs`（按 AU 边界裁/补；TrueHD 补静音用 ffmpeg truehd 编码或重复末 AU；AUDPAIR 双子流同步裁）+ `M2tsSplicer` 挂钩 + 报告。
风险与坑：中。播放机对"音轨比视频短"的容忍度不同；PES 头 PTS 必须与剪辑入点对齐；TrueHD 的 major sync/参数头要保留；DTS-HD 要保留 core；裁完 CLPI 时长/MPLS OUT_time 要一致（否则 seek 花屏）。
与我们概念契合度：**高**（但若已做 P1，音轨在播放时已被 MPLS IN/OUT 天然裁掉；A1 主要服务"导出独立音轨/替换外挂轨"场景，优先级略低于 P1）。

【功能】A2 LPCM 注入（WAV/裸 PCM → 蓝光 LPCM 轨，16/20/24-bit、48/96/192 kHz、1–8 声道）
用户价值：**中**。演唱会/老片/自录素材有 LPCM 轨；需求频率低于 AC-3/DTS，但属于"格式覆盖"的明显缺口（README 支持格式里没有 LPCM）。
开源参考：tsMuxer `tsMuxer/lpcmStreamReader.cpp`（4 字节 LPCM 头/5 ms 帧；`m2tsFreqs` 48/96/192 kHz；16/20/24-bit；奇数声道补零；6/7/8 声道 LFE 重排；HDMV LPCM registration descriptor + `TSDescriptorTag::LPCM`；PES `--new-audio-pes` 0xFD）；`docs/USAGE.md` 的 `A_LPCM`；`kajisho5/bdmvkit` `encode.py` 的 `AudioTrack(..., "lpcm")`。
实现成本：**1–2 周**。改动面：`M2tsSplicer` 新增 `TrackKind.Lpcm`（5 ms 帧表/PES 头/PMT descriptor），`BdmvWriter`/CLPI 写 audio coding 0x80 + sampling/bits，GUI 加格式选项。
风险与坑：中低。PES/PMT 描述符错→播放机不识别；20-bit 的 3 字节打包与声道顺序；LPCM 每 5 ms 一帧、PES 粒度与现有 AC-3/DTS 不同，插入排期要按 ATS 重算；与 TrueHD/AC-3 的 PID 分配不能冲突。
与我们概念契合度：**中高**（格式完整性）。

【功能】A3 多音轨一次性注入 + 默认轨/次级音轨（PiP 评论）管理
用户价值：**中低**。`--apply2` 已能多轨注入；真正缺的是"默认轨标记/次级音轨（DD+/DTS-Express）和菜单里的音轨切换入口"。
开源参考：tsMuxer `docs/USAGE.md` 的 `default`、`secondary`（DD+/DTS-Express）、`down-to-ac3`；`bdmvkit` `Disc.add_title(audio=[...])` + `nav.set_streams(audio, subtitle)`（菜单按钮切音轨/字幕）；libbluray `mpls_parse.c` 的 STN 属性（audio attr 的 `coding_type/format/lang`）。
实现成本：**1 周**。改动面：`BdmvWriter` 补默认标记/STN 属性，`PlaylistInjection` 增加"多轨批量"作业格式，GUI 提供默认轨选择。
风险与坑：中低。默认轨是播放机行为，改 STN 的 `default` 位不保证所有机器遵守；次级音轨（PiP）需要 secondary audio 引用表，做错会静音/错轨；先只做"默认标记"，次级音轨留到有真实需求。
与我们概念契合度：**中**。

### 2.5 盘级功能

【功能】P1 MPLS 级无损裁切（改 PlayItem IN_time/OUT_time + 章节平移，视频/音轨/字幕一起裁，不动码流）
用户价值：**高**。去片头/片尾/广告是 DIY 最高频的"改造"需求；不重编码、几分钟完成、保留菜单/多音轨/多字幕，这是 BDTool 现有能力最自然的延伸。
开源参考：libbluray `src/libbluray/bdnav/mpls_parse.c::_parse_playitem`(:438)（`IN_time/OUT_time` 45 kHz、`connection_condition` 只接受 0x01/0x05/0x06）；`kajisho5/bdmvkit` `bdmvkit/playlist.py::mpls(items, marks)`（PlayItem in/out + marks 的独立实现）；tsMuxer `--cut-start/--cut-end`（语义相同，但它是重写流，我们可做得更轻）；BDTool 现有 `MplsParser.cs`/`PlaylistMarks.cs`/`EpScan.cs`。
实现成本：**3–5 天**。改动面：新增 `src/Engine/MplsTrim.cs`（原位改 IN/OUT 4 字节字段 + mark 时间平移/丢弃 + 头部地址不动；无需动 CLPI/M2TS），`--trim <mpls> <in> <out>` 命令 + GUI；报告列出裁掉时长/mark 变化/吸附点。
风险与坑：中。IN_time 必须吸附到 EP_map 的 IRAP（否则起播黑屏/花屏）——用现成 `EpScan`；`connection_condition=5` 的肉酱盘要逐 PI 处理；多角度盘要处理 `is_multi_angle`；菜单的"章节跳转"按 mark 序号，mark 列表平移后仍要保证序号连续；`--marks-set` 的段外逐字节不变自检可复用；做完必须回读 + 播放器验证。
与我们概念契合度：**高**（本轮性价比最高的功能）。

【功能】P2 多段/多盘合并（两段正片接成一条，或把两张盘的内容并到一张盘）
用户价值：**高**。"上下集合一/两部曲连播/把花絮并进正片盘"是真实需求；BDTool 的肉酱盘/多 PlayItem 经验是天然基础。
开源参考：`bdmvkit` `bdmvkit/playlist.py::mpls`（多 PlayItem + marks + still）、`bdmvkit/nav.py::parts_items`（多段章节）、`bdmvkit/program.py`（playlist/playall/shuffle）；libbluray `_parse_playitem` 的 connection_condition；tsMuxer README 的"Ability to join files"；BDTool `DualPathBuilder.cs`/`PlaylistInjection.cs` 的多 clip 处理模式。
实现成本：**2–3 周**。改动面：新增 `src/Engine/MplsMerge.cs` + `BdmvWriter` 扩展（完整 MPLS 写入，不再只改 STN）；复制/重编号 clip、逐 item 生成 STN、mark 跨 item 合并、音轨/字幕流集合取交集、`connection_condition=1`（非无缝）。
风险与坑：中高。两条正片流参数/音轨数不同 → 切 item 时播放机切流失败；PTS/STC 不连续（无缝=要重封装/对齐，成本翻倍）；菜单仍指向原 playlist → 要么保留原 playlist ID 替换内容，要么新增 title（需要写 index/MovieObject，BDTool 目前没有）；章节/时长/容量同步变化。
与我们概念契合度：**高**（P1 的自然延伸，建议 P1 之后做）。

【功能】P3 章节自动生成（黑场/静音/镜头切换 → PlayListMark，自动吸附关键帧）
用户价值：**中高**。自制盘、合并后的盘、裁切后的盘都需要章节；零售盘也可用它校验"章节是否卡在剧情点上"。
开源参考：FFmpeg（LGPL）`libavfilter/vf_blackdetect.c::filter_frame`（输出 `lavfi.black_start/black_end`，参数 `d/pic_th/pix_th`）、`libavfilter/af_silencedetect.c::filter_frame`（输出 `silence_start/end/duration`，参数 `n/d/mono`）、`libavfilter/vf_scdet.c`（镜头切换，可选）；tsMuxer `--auto-chapters`/`--custom-chapters`（固定间隔/自定义列表）；`bdmvkit` `nav.py::chapter_marks`（把章节时间吸附到 CLPI 关键帧）。
实现成本：**3–5 天**。改动面：新增 `src/Engine/ChapterAuto.cs`（调 ffmpeg 扫黑场/静音 → 合并候选点 → 吸附 `EpScan` 的 IRAP → 生成 mark 列表），复用 `PlaylistMarks.Write`；提供"每 N 分钟/固定条数"兜底；GUI 预览 + 手改。
风险与坑：低（只写 mark，误检可预览删除）。扫描耗时=解码（可用 metadata-only + 降分辨率/跳帧降低）；黑场阈值/静音阈值要按片源调；片头 logo 的黑场可能被误当章节；多段盘要在 playlist 时间轴（不是单 clip）上换算。
与我们概念契合度：**高**。

【功能】P4 播放列表批量生成（多入口/playall/随机播放，给同一批 clip 生成多个 MPLS）
用户价值：**中**。多剪辑版/剧集盘/多入口盘需要，普通单片盘不需要；用户面明显窄于 P1/P2。
开源参考：`bdmvkit` `Disc.add_playlist(order="shuffle")`、`bdmvkit/nav.py::_picked`（随机/洗牌/play all 的寄存器逻辑）、`bdmvkit/hdmv.py::movie_objects/index_bdmv`；tsMuxer `--insertBlankPL`/`--mplsOffset`；libbluray `mpls_parse.c`。
实现成本：**2–3 周**（完整 MPLS 写入 + index/MovieObject 写入 + 标题号/菜单联动）。改动面：`BdmvWriter` 扩展为完整 MPLS writer，新增 `MplsBatch`/入口模板。
风险与坑：中高。写错 index/MovieObject 会黑屏或无法启动；标题号/寄存器/菜单入口要一起设计；随机播放的寄存器逻辑容易错；建议等 P2 的 MPLS 写入器落地后再做。
与我们概念契合度：**中高**（"制作"侧，但优先级低于 P1/P2）。

### 2.6 质量保障

【功能】Q1 人类可读的盘体检报告（BDInfo 风格 + 合规项 + 严重级，Markdown/HTML + JSON；含菜单覆盖与容量/层断裂）
用户价值：**高**。发布前"这张盘是否合规/能不能烧"、售后诊断"为什么播放机不认"，现在只有碎片化的 `--diag/--verify/--compare`；一份可交付报告是刚需。
开源参考：BDInfo（C#，LGPL）→ `zoffline/BDInfoCLI-ng`（UHD 支持，`-w/-m/-l`，报告字段事实标准）；`agentjp/bdinfo-rs`（Rust，LGPL，`bdinfo_rs_core/codec/hevc.rs` 的 HDR/DV/HDR10+ 识别）；tsduck `src/libtsduck/dtv/analysis/tsTSAnalyzer.cpp`（连续计数器错误/PCR 码率）；libbluray `devtools/{mpls_dump,clpi_dump,mobj_dump,bdjo_dump}`（外部 oracle）；BDTool 现有 `DiscDiagnosis.cs`/`CompareReport.cs`/`ReferenceScan.cs`/`UdfWriter.cs`。
实现成本：**1–2 周**。改动面：`DiscDiagnosis` 扩展为 `DiscReport`（现有检查 + 容量/层断裂预算 + STN 8 组计数/二级引用 + UDF 版本 + HDR/DV/HDR10+ + 菜单引用闭环 + `BACKUP` 一致性），输出 Markdown/HTML/JSON，严重级分"错误/警告/信息"；`--report` 命令 + GUI 一键。
风险与坑：中低。误报会吓用户 → 规则分级、给"为什么/怎么修"；BDInfo 字段口径差异要注明；UHD/3D 分支规则不同；真实盘样本（好盘/坏盘）是验收关键。
与我们概念契合度：**高**（本轮第 4 优先，做完 P1/P3 就该做它）。

【功能】Q2 成品对比增强（语义 diff + "预期变更"模型 + pass/fail）
用户价值：**中高**。自动化验收：注入/裁切后应只多出 X 流、包数变化在预算内；现在 `--compare` 只到文件清单/播放列表层（`CompareReport.cs:62/80/173`）。
开源参考：BDTool 现有 `CompareReport.cs`；BDInfo 报告字段；`bdmvkit` 的"写完用 libbluray 回读"验收法（README Tests）；libbluray `mpls_dump/clpi_dump` 做逐条对拍。
实现成本：**1–2 周**。改动面：对比粒度下沉到 PlayItem/STN/stream attributes/EP_map 条目/包数；预置"预期变更"规则（加轨道/加章节/裁切/合并）；输出 pass/fail + 差异清单。
风险与坑：低（只读）；阈值要按功能配置，否则每次都"有差异"；EP_map 逐条对比在大盘上耗时。
与我们概念契合度：**高**。

### 2.7 批量与自动化

【功能】B1 批量作业队列（一次排多张盘/多个作业，顺序执行、失败继续、每项报告汇总、断点续跑）
用户价值：**中高**。剧集/多盘用户现在只能一张张跑 job 文件；队列能把"注入→封装→对比"串起来过夜跑。
开源参考：MKVToolNix GUI（GPL，设计参考）`src/mkvtoolnix-gui/jobs/job.cpp::saveQueueFile/loadJob/runProgramsAfterCompletion`（状态机 `PendingAuto/PendingManual/Running/DoneOk/DoneWarnings/Failed`）；HandBrake（GPL，设计参考）`libhb/work.c::work_func`（job list 串行消费）；BDTool 现有 job 文件 + `BuildRunner`/`GuiTasks`。
实现成本：**1–1.5 周**。改动面：JSON 作业清单 + 队列窗口 + 顺序执行 + 失败继续 + 每项报告汇总 + 断点续跑；复用现有 CLI 引擎，不碰盘语义。
风险与坑：低。磁盘/IPC 清理、临时目录冲突、失败后中间产物要保留可诊断；不允许两作业同时写同一盘（队列天然串行即可）。
与我们概念契合度：**中高**。

【功能】B2 机器可读报告 + CLI 脚本模板（`--json` 输出、退出码规范、PowerShell 模板）
用户价值：**中**。自动化/CI、批量脚本、外部工具对接；当前报告是中文文本，程序难解析。
开源参考：BDTool 现有 `--compare/--verify` 文本报告与 CLI 表（`App.xaml.cs:16-19`）；`hdr10plus_tool` 的"`--verify` 命中即成功"退出码设计（`src/main.rs` 里把 `ParserError::MetadataDetected` 当非错误）；tsMuxer/BDInfoCLI 的退出码习惯。
实现成本：**3–5 天**。改动面：核心报告结构体 → JSON 序列化 + `--json` 开关 + 退出码表（0 通过/1 有错误/2 参数错/3 检查失败，沿用现有更新命令的约定）+ 模板脚本。
风险与坑：低。JSON schema 一旦发布要兼容；中文/多语言字段命名统一。
与我们概念契合度：**中高**。

### 2.8 其他（remux / 反向制作）

【功能】R1 BDMV → MKV remux（从原盘直接导出 MKV）
用户价值：**高需求，但契合度低**。用户常问，但这是"转到别的容器"，不是原盘编辑；MakeMKV/ffmpeg 已覆盖，做了也难超过它们。
开源参考：FFmpeg `libavformat/bluray.c::bluray_open/bluray_read/bluray_seek`（`bluray:` 协议；选项 `playlist/angle/chapter`；默认选最长 playlist；AACS/BD+ 检查），`doc/protocols.texi` 的 bluray 节；MKVToolNix `mkvmerge --chapters <mpls>`（只读章节，不读视频）；tsMuxer `docs/USAGE.md`（MPLS 作为输入容器）。
实现成本：**1–2 周**（只做"调用 ffmpeg bluray:"封装则 3–5 天；但 ffmpeg 必须带 libbluray，Windows 官方构建需确认；AACS/BD+ 需 libaacs/libbdplus；肉酱盘要选 playlist）。改动面：`FfmpegTool` + 新导出命令 + GUI。
风险与坑：中。依赖用户 ffmpeg 构建/解密库、合规风险、remux 后章节/音轨映射、肉酱盘选错 playlist；且与"编辑原盘"定位冲突。
与我们概念契合度：**低**。建议：**不做主功能**，最多在 README/报告里给"外部工具操作指引"。

【功能】R2 从 MKV 反向生成 BDMV（把下载/自压的 MKV 做成可播蓝光盘）
用户价值：**中高需求，但成本和风险最高**。属于"制作"，但需要素材合规预检 + 可能转码 + 菜单/章节/多标题，等于从零授权。
开源参考：tsMuxer（Apache-2.0）`docs/USAGE.md`（MKV 输入 + `--blu-ray/--blu-ray-v3` + `--auto-chapters`）；`bdmvkit` `encode.py::encode_clip`（ffmpeg+x264 蓝光参数，`AudioTrack` 支持 LPCM/DTS-HD）+ `Disc.write`（写完后 libbluray 回放测试）；MediaInfo/BDInfo 做素材合规预检。
实现成本：**3–5 周起**。改动面：视频合规预检（H.264/HEVC profile/level/位深/GOP）、音频重编码、EP_map/CLPI/MPLS/ISO 部分可复用现有引擎、章节/多标题/菜单另算。
风险与坑：高。兼容性/合规/转码质量/用户预期；BD-J/菜单缺失；AACS 加密盘不适用；与"编辑零售盘"的用户心智不同。
与我们概念契合度：**中**（偏"从零授权"）。建议：**本期不做**；最多做"素材合规预检 + tsMuxer 编排"的引导。

---

## 3. 功能优先级矩阵

> 价值 1–5（越高越刚需）；成本 1–5（越小越省）；契合度 1–5（是否属于"原盘编辑/制作"）；风险看"做错会怎样"。
> 建议：**先做** / **下一批** / **观察** / **不做**。

| # | 功能 | 价值 | 成本 | 契合 | 风险 | 建议 |
|---|---|---:|---:|---:|---|---|
| P1 | MPLS 级无损裁切 | 5 | 1 | 5 | 中 | **先做（Top1）** |
| P3 | 章节自动生成 | 4 | 1 | 5 | 低 | **先做（Top2）** |
| S3 | 字幕自动对齐（FFT 指纹） | 5 | 2 | 5 | 中低 | **先做（Top3）** |
| Q1 | 盘体检报告（含菜单/容量） | 5 | 2 | 5 | 中低 | 下一批（第 4 个） |
| B1 | 批量作业队列 | 4 | 2 | 4 | 低 | 下一批 |
| M1 | IG 菜单只读体检/导出 | 3 | 2 | 4 | 低 | 下一批（便宜，可插队） |
| D1 | DV 层/RPU 体检 | 4 | 2 | 3 | 低 | 下一批（UHD QC） |
| S2 | 双语/多字幕合并 | 3 | 2 | 5 | 中 | 下一批 |
| A2 | LPCM 注入 | 3 | 2 | 4 | 中低 | 下一批 |
| Q2 | 成品对比增强（语义 diff） | 3 | 2 | 5 | 低 | 下一批 |
| B2 | 机器可读报告 + CLI 模板 | 3 | 1 | 4 | 低 | 可顺手做 |
| A3 | 多轨默认/次级音轨管理 | 2 | 1 | 3 | 低 | 可顺手做 |
| D3 | HDR10+ SEI 检测 | 3 | 1 | 3 | 低 | 可顺手做（并入 Q1） |
| S4 | PGS 合规自检 | 2 | 1 | 4 | 低 | 可顺手做 |
| A1 | 独立音轨裁切/静音补齐 | 3 | 2 | 5 | 中 | 观察（P1 后按需） |
| P2 | 多段/多盘合并 | 4 | 3 | 5 | 中高 | 观察（P1 之后） |
| S1 | ASS 特效→PGS | 5 | 3 | 5 | 中高 | 观察（FFmpeg PGS 上游化再说） |
| M2 | 菜单按钮图片/文字重绘 | 3 | 4 | 4 | 高 | 暂缓 |
| P4 | 播放列表批量生成 | 3 | 3 | 4 | 中高 | 暂缓（等 P2 的 MPLS writer） |
| M3 | 新 IG 菜单制作 | 3 | 5 | 5 | 极高 | 不做（本期） |
| D2 | DV7→8.1 转换/回灌 | 2 | 5 | 2 | 极高 | 不做 |
| R1 | BDMV→MKV remux | 4 | 2 | 1 | 中 | 不做主功能 |
| R2 | MKV→BDMV | 4 | 5 | 2 | 高 | 不做（本期） |

**象限解读**：
- **左上（高价值/低成本，立刻做）**：P1、P3、S3；Q1 紧随其后（价值 5、成本 2）。
- **右上（高价值/高成本，规划做）**：P2、S1（等外部条件）。
- **左下（低价值/低成本，顺手做）**：B2、A3、D3、S4。
- **右下（成本高、暂缓/不做）**：M2/M3、D2、P4、R2。
- **低契合**：R1（remux）——需求再高也不作为主功能。

---

## 4. 推荐下一步做的 3 个

### Top 1：P1 MPLS 级无损裁切（去片头/片尾）

**为什么是它**
- 用户价值最高、成本最低（3–5 天）：`MPLS` 的 `IN_time/OUT_time` 是现成字段，`MplsParser` 已解析、`PlaylistMarks` 已能安全重写 mark 段；不需要碰码流、不需要重建 CLPI、几分钟处理一张盘。
- 直接命中最高频诉求："删掉片头 logo/发行商片头/片尾字幕"，且保留菜单/多音轨/多字幕/3D。
- 是 P2（多盘合并）和 A1（音轨裁切）的地基：裁切逻辑（IRAP 吸附、mark 平移、PI 边界）在 P2 里复用。
- 风险可控：只改 MPLS 两个 4 字节字段 + mark 段；有现成的"段外逐字节不变"自检。

**实施路径（建议）**
1. `src/Engine/MplsTrim.cs`：解析 → 校验 `in/out` → `EpScan` 找 ≤ 目标时间的最近 IRAP → 改 IN/OUT（45 kHz）→ mark 平移/丢弃/序号连续 → 写临时文件 → 回读自检 → 备份 `.bak`。
2. `--trim <mpls> <in> <out> [--snap-irap]` + GUI（时间轴选点，显示吸附后的实际时间）。
3. 报告：裁掉时长、实际入/出点、mark 变化（删除/平移条数）、`connection_condition` 类型告警。
4. 验收：`--marks` 回读、VLC/mpv 起播、`--verify`、`--compare`（预期只该有 mpls 差异）。
5. 注意：多角度盘、`connection_condition=5` 的肉酱盘先给"不支持/需逐 PI"的明确报错，别静默写坏。

### Top 2：P3 章节自动生成（黑场/静音/镜头切换）

**为什么是它**
- 3–5 天、纯增量、几乎无风险（只写 PlayListMark，误检可预览删除）。
- 与 Top1 强协同：裁切/合并后章节会错位，自动生成正好补上；零售盘也能用来"校验章节是否卡点"。
- 现成算法与工具：FFmpeg `blackdetect`/`silencedetect`/`scdet` 都能以 metadata-only 方式跑，解析 stderr 即可；吸附关键帧用现有 `EpScan`；写 mark 用现有 `PlaylistMarks.Write`。
- 价值密度高：一条命令把"手工听/看找章节"变成"预览 + 微调"。

**实施路径（建议）**
1. `src/Engine/ChapterAuto.cs`：ffmpeg 扫全片（低分辨率/跳帧）→ 收集 `black_start/end`、`silence_start/end`、可选 `scdet` → 合并成候选点（默认：黑场中点或静音结束点）→ 去重/最小间隔（如 90 s）→ `EpScan` 吸附 IRAP → 生成 `Mark` 列表（首个 0，type=1）。
2. 兜底：`--every N`（固定分钟）与 `--count N`（等分），保证任何片都能出章节。
3. `--chapters-auto <mpls|clip> [--dry-run]`：先输出候选表（时间/来源/吸附后时间/时长），确认后再 `PlaylistMarks.Write`。
4. 验收：`--marks` 回读、播放器章节跳转、`--compare` 预期只有 mpls 差异。

### Top 3：S3 字幕自动对齐（ffsubsync 式 FFT + 帧率检测）

**为什么是它**
- 价值 5：外挂字幕对不上时间轴是字幕注入链路里最耗时的一步；现在只能猜 `--sup-shift` 的毫秒值。
- 成本 1.5–2 周：ffsubsync 算法是 MIT，核心就是一个 10 ms 栅格的 FFT 互相关 + 三点黄金分割帧率搜索；参考语音用现有 `FfmpegTool` 解码音轨即可，无需新依赖。
- 风险中低：输出是"建议 offset + 帧率比 + 置信度"，用户预览后再应用；错了也能撤销，不会静默毁盘。
- 与现有 `SupShift` 天然解耦：同步算法只产出 `(offset_seconds, framerate_ratio)`，应用仍走 `SupShift.Shift`。
- 二期可加分段偏移（alass `align_with_splits` 思路），覆盖"片头广告/删减导致的分段错位"。

**实施路径（建议）**
1. `src/Engine/SubtitleSync/`：`Vad.cs`（音轨 → 8/16 kHz 单声道 → 能量/过零 VAD → 100 Hz 二值序列）、`FftAligner.cs`（补零到 2^n、`ifft(fft(sub)*fft(flip(ref)))`、取峰 ±60 s）、`FrameRateSearch.cs`（候选 `[24/23.976, 25/23.976, 25/24]` 三选一，必要时黄金分割细化）。
2. `--sup-sync <sup> <audio|m2ts> [--max-offset 60] [--apply]`；默认只报告"建议 offset/帧率/置信度/前 5 个对齐点"，`--apply` 才调用 `SupShift` 写新 SUP。
3. 置信度：相关峰/次峰比 + 对齐后字幕覆盖率；低于阈值明确说"建议人工确认"。
4. 验收：用已知 offset 的样片（含 23.976→25 转换）回归；对同一片换音轨（不同语言）测试鲁棒性；`--sup` 回读确认时间轴。

### 为什么不是 Q1 / B1 / M1（它们排第 4–6）

- **Q1 盘体检报告**：价值同为 5，但 1–2 周且要"规则分级 + 真实盘样本调误报"，适合放在 P1/P3 之后作为"发布前闭环"；它不是单点功能，而是把已有检查整合成产品。
- **B1 批量队列**：价值 4、成本 1–1.5 周、风险低，但它放大的是"单盘操作已经稳定"之后的吞吐；P1/P3 会让单盘操作更完整，队列随后做更顺。
- **M1 菜单只读体检**：便宜且低风险，可作为"顺手插队"项；但它的用户面小于裁切/章节/字幕对轴。

---

## 5. 明确不建议做 / 低价值

1. **M3 新 IG 菜单制作（本期）**：2–3 个月、极高兼容风险，且会把产品从"编辑零售盘"推向"从零授权"；开源侧 bdmvkit 已证明可行，但那是另一个产品的工程量。若将来做，先做 M2 的"只读 + 改字"打样，再评估。
2. **D2 DV7→8.1 回灌流水线**：需要视频 ES 级重封装 + 整段 M2TS 重打 + EP_map/CLPI/STN 同步，4–6 周且一错全片不可播；BDTool 无视频重封装器，做它等于新开一条产品线。
3. **R1 BDMV→MKV 作为主功能**：需求高但契合度低（转容器不是原盘编辑），MakeMKV/ffmpeg 已覆盖；最多给外部工具指引。
4. **R2 MKV→BDMV（本期）**：3–5 周起、要转码/合规预检/菜单，风险和预期管理都重；tsMuxer/bdmvkit 已覆盖"能做的部分"。
5. **视频转码（H.264/HEVC 重编码、BD Rebuilder 类）**：与"无损编辑"定位冲突，且需要 x264/x265 依赖与画质验收体系。
6. **预览播放**：等于做播放器（解码/渲染/导航/BD-J），VLC/mpv 已足够；BDTool 应做"生成 + 校验"，不做播放。
7. **音轨响度归一/重编码**：要解码+编码，破坏无损与 TrueHD/DTS-HD 原味，不是原盘编辑该做的事。
8. **PGS 位图缩放/帧率转换（BDSup2Sub 类）**：价值 2、成本 2，属于"字幕工具"而非"盘工具"，且 SE/BDSup2Sub 已覆盖；除非用户明确要求，不做。

---

## 6. 证据与复现

### 6.1 本轮 `web_fetch` 实际读取（节选，全部为公开源码/文档）

**菜单**
- `https://raw.githubusercontent.com/kajisho5/bdmvkit/main/README.md`（0.8 功能、libbluray 回放测试、LGPL）
- `.../bdmvkit/main/bdmvkit/igs.py`（`ig_stream`/`Button`/`quantize`/`auto_nav`/`patch_ig_stream_type`）
- `.../bdmvkit/main/bdmvkit/nav.py`（`Navigation`/`write_program`/`chapter_marks`）
- `.../bdmvkit/main/bdmvkit/hdmv.py`（`jump_title`/`play_pl`/`set_button`/`movie_objects`/`index_bdmv`）
- `.../bdmvkit/main/bdmvkit/playlist.py`（`mpls` 多 PlayItem + marks）
- `https://raw.githubusercontent.com/b-town-bit/hdmv-menus/main/README.md`（MIT、C API 函数清单、`links`/`crawl`）
- `https://code.videolan.org/videolan/libbluray/-/raw/master/src/libbluray/decoders/ig_decode.c`（`ig_decode_interactive` 等）
- `https://raw.githubusercontent.com/SAPikachu/igstools/master/README.rst`

**DV / HDR10+**
- `.../quietvoid/dovi_tool/main/README.md`（extract-rpu/inject-rpu/mux/demux/convert/`-m 2`）
- `.../quietvoid/dovi_tool/main/src/dovi/rpu_extractor.rs`（`RpuExtractor::extract_rpu`）
- `.../quietvoid/dovi_tool/main/src/dovi/rpu_injector.rs`（`RpuInjector::inject_rpu`/`interleave_rpu_nals`/`get_rpu_and_index_to_insert`）
- `.../quietvoid/dovi_tool/main/dolby_vision/README.md`（libdovi C API）
- `.../quietvoid/dovi_tool/main/dolby_vision/examples/capi_rpu_file.c`（`dovi_parse_rpu_bin_file` 等）
- `.../quietvoid/hdr10plus_tool/main/README.md`、`.../src/main.rs`（`Extractor`/`Injector`/`Remover`、`--verify`）
- 第二轮本地已核：libbluray `mpls_parse.c`/`clpi_parse.c`/`index_parse.c` 字段表（`docs/deep-bluray-repos.md` §3）

**字幕**
- `.../FFmpeg/FFmpeg/master/libavfilter/vf_blackdetect.c`、`af_silencedetect.c`（章节检测）
- `https://blog.david.connol.ly/2026/05/pgs-release.html`、`https://connollydavid.github.io/pgs-release/development.html`（FFmpeg PGS 分支，非上游）
- `.../smacke/ffsubsync/master/ffsubsync/aligners.py`（`FFTAligner.fit`、`MaxScoreAligner.fit_gss`）
- 第二轮本地已核：SubtitleEdit `ImageRenderer.cs`/`ExportHandlerBluRaySup.cs`/`BluRaySupPicture.cs`；SUPer/avs2bdnxml/libass（`docs/deep-media-repos.md`）

**音轨**
- `.../justdan96/tsMuxer/master/tsMuxer/lpcmStreamReader.cpp`（LPCM 帧头/通道/LFE/descriptor）
- `.../justdan96/tsMuxer/master/tsMuxer/main.cpp`（`--cut-start/--cut-end`、`--auto-chapters/--custom-chapters`、`--insertBlankPL`、输入容器含 MPLS）
- `.../justdan96/tsMuxer/master/docs/USAGE.md`、`README.md`（join files、MKV 输入、`--blu-ray-v3`）
- 第二轮本地已核：delaycut/thdmerge/truehdd（`docs/deep-media-repos.md` §8）

**盘级 / QC / 批量 / remux**
- `.../UniqProject/BDInfo/master/README.md`；`.../rokibhasansagar/xBDInfoCLI-ng/master/README.md`（`-w/-m/-l` 报告）
- `.../FFmpeg/FFmpeg/master/libavformat/bluray.c`（`bluray_open`/`bluray_read`/`bluray_seek`）
- `https://ffmpeg.org/ffmpeg-protocols.html`（`bluray:` 协议、`playlist/angle/chapter`、默认最长 playlist）
- `https://codeberg.org/mbunkus/mkvtoolnix/raw/branch/main/src/mkvtoolnix-gui/jobs/job.cpp`（队列状态机/持久化）
- `.../HandBrake/HandBrake/master/libhb/work.c`（`work_func` 串行消费 job）
- 第二轮本地已核：libbluray `devtools` dump 工具、bdmvkit/udfkit、tsduck（`docs/ecosystem-bluray.md`）

### 6.2 本地代码证据（只读，未修改）

- `README.md`「五、已知限制」：菜单修改已移除、DV 仅透传、章节只改 mark、肉酱盘多入口限制；
- `src/App.xaml.cs:16-19`（CLI 命令表，无 `--trim/--chapters-auto/--sup-sync/--dvprobe/--report/--queue`）、`:1324`（`--igbuild` 遗留注释）；
- `src/Engine/MplsParser.cs:48/135/142-143/189`（ConnectionCondition/still/STN 计数）；
- `src/Engine/CompareReport.cs:62/80/173`（当前对比粒度）；
- `src/Engine/M2tsSplicer.cs:48-51`（`DroppedAtEnd`/`TimelineEndPts` 的现有截断语义）；
- `src/Engine/PlaylistMarks.cs`（mark 段重写 + 段外逐字节校验，P1/P3 可直接复用）；
- `src/Engine/EpScan.cs` / `ClpiRebuild.cs`（IRAP 扫描/CLPI 重建，P1/P2/P3 复用）。

### 6.3 不确定项（如实标注）

- **hdmv-menus 的成熟度**：README 很完整、MIT 明确，但仓库较新、发布形态（DLL/版本/平台）未在 README 里给出版本号；接入前需锁版本并做 x64 实测。
- **bdmvkit 的许可证边界**：LGPL-3.0-or-later，README 声称"可在任意许可证程序中使用"；但跨语言逐行翻译仍有合规风险，本项目只建议**独立进程调用/clean-room 重写**。
- **FFmpeg PGS 分支**：明确是"非上游补丁系列"（29–30 个补丁，第 7 版），不能假设用户装得到；若做 S1，必须"能力探测 + 可回退 sub2sup"，不能成为默认路径。
- **bdinfo-rs 仓库访问**：本轮 `agentjp/bdinfo-rs` 的 README/ABOUT 直链 404（仓库可能改名/分支变更），但 `docs.rs/bdinfo-rs-core` 源码页可见 `codec/hevc.rs` 的 HDR/HDR10+ 解析；报告里只把它当"字段参考"，不依赖其仓库形态。
- **Dolby Vision 原盘结构**：UHD BD 的 DV 以 BL+EL 双流（STN `num_dv` / SubPath_type=10）交付，本轮通过 libbluray 字段表与公开资料（IEEE 论文摘要）旁证；具体到某张盘的 EL PID/PES 组织仍需样盘验证。
- **成本估算**：按单人熟悉 BDTool 代码库估算；未计入实机兼容矩阵（菜单/裁切/合并必须实机）与 UI 打磨。

---

## 7. 一句话总结

这轮最值得做的不是"新赛道"，而是把**已有的 MPLS/章节/字幕时间轴能力**再往前推一步：**先裁切（P1）+ 自动章节（P3），再让字幕自动对轴（S3）**；这三件事合计 3 周左右，能把 BDTool 从"能注入"升级为"能改盘、能出片、能验收"。菜单制作、DV 回灌、MKV 双向转换都很大，等前三个落地、盘体检报告（Q1）闭环之后再谈。
