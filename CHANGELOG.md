## v1.1.4

复现并处理论坛反馈的「死亡诗社 UHD 用本软件无法完成」（替换轨道）。

### 复现

拿 v1.1.0 构建 + 死亡诗社 UHD 原盘（61GB / 30 流 / DV FEL）做「替换轨道」：
同 PID 替换时 InjectGuard 的四处校验误判失败 →
		新增 PID 0x1100 未写入任何包 / 已删除 PID 0x1100 仍残留 → 自检未通过 → 回滚 → 「不能完成」。

该缺陷在 v1.1.1 已修（同 PID 替换的校验没有区分"删旧轨 + 同 PID 加新轨"）。
v1.1.3 上同一作业、替换国配音轨 0x1109、替换字幕 0x12B1、换 TrueHD、加字幕 0x12C0 全部通过。

### 本次修复（在这张盘上测出来的遗留问题）

- **构建后 BDMV\BACKUP 没同步**：改过的 CLIPINF\00294.clpi / PLAYLIST\00800.mpls 仍为旧版，
  `--check` 报 2 项 BACKUP 不一致。现在构建结束自动同步 BACKUP。
- **成品缺 CERTIFICATE**：源盘有 AACS 证书（6 个文件），构建只拷 BDMV，CERTIFICATE 只在 `--iso` 时补占位。
  现在把源盘 CERTIFICATE 一并带到成品根目录。
- **主播放列表判错**：按「时长最长」把 01627.mpls（251 段、仅用两个 45 秒 clip 循环拼成 2:51:34）
  当成主播放列表 → 盘型显示「肉酱盘」。现在按「引用 clip 的总字节数」选：
  选到 00800.mpls（2:08:44，引用 59.8GB 的 00294），盘型显示「单片盘」，也不会再显示「肉酱盘一键注入」按钮。
- **多段播放列表的「开始构建」会静默只改 PI#1**：现在多 PlayItem 直接拒绝并提示用「肉酱盘一键注入…」向导。
- `--guibuild` 失败时打印「guibuild 失败 : 原因」并 exit 2（以前静默 exit 0）。

### 验证

- 复现失败：`新增 PID 0x1100 未写入任何包`、`已删除 PID 0x1100 仍残留` → 回滚
- 61GB 全量替换构建 107s；`--check`：11 通过 / 0 警告 / 0 错误 / 1 跳过（BACKUP、CERTIFICATE 均 ✓）
- 小盘 1.2GB：01627 被拒绝（exit 2，不产输出）；00156 正常构建并同步 BACKUP
- `--selftest`：173 通过 / 0 失败 / 11 跳过（跳过项为未挂载的零售盘素材）
## v1.1.3

### 修复

**封装 ISO 后不再产生多余文件**

- ImgBurn 日志改为写入临时目录，读完即删（此前会留下 `名字.iso.log`）
- ImgBurn 生成的 `名字.mds` 边车在封装完成后自动删除
- 兼容清理历史遗留的 `<iso>.log` / `.mds`

---

## v1.1.2

### 新增

**界面可选 ISO 封装后端**（状态栏右下角下拉框）

`
自动     有 ImgBurn 用 ImgBurn，没有则用系统 IMAPI2（默认）
ImgBurn  强制 ImgBurn
IMAPI2   强制系统 imapi2fs
自研 UDF 使用内置写入器（兼容性最差，仅排查用）
`

选择结果写入 `%APPDATA%\BDTool\settings.txt` 的 `IsoBackend`，与作业文件的 `BACKEND=` 等效。
中英文均已配置。

### 调查记录

**自研 UDF 写入器兼容性偏差（未定位，暂不影响使用）**

用同一份小盘素材分别以 `BACKEND=udf` 和 `BACKEND=imgburn` 生成镜像后逐层比对：

| 结构 | 结果 |
|---|---|
| 卷识别序列（BEA01/NSR03/TEA01） | 一致 |
| 锚点描述符（AVDP@256、主/备 VDS 位置） | 一致 |
| 卷描述符顺序（PVD→IUVD→PD→LVD→USD→TD） | 一致 |
| 分区描述符（访问类型、内容 +NSR03） | 一致 |
| 逻辑卷描述符（分区映射、元数据分区映射字节） | **逐字节一致** |
| 元数据分区参数（元数据文件、镜像、分配单元） | **逐字节一致** |
| PVD 卷标识 / FSD 根目录 ICB | 一致 |

差异只剩分区起点（257 vs 288）与镜像整体块数（填充策略不同），不足以解释播放器拒绝。
偏差应在更深的文件入口（FE/EFE）与分配描述符链上，需要专门的 UDF 遍历器才能定位。

本次新增只读遍历器 `--udfwalk <iso> <报告>`（AVDP → VDS → PD/LVD → FSD → ICB → FID）。

进一步确认：两边都使用 **UDF 2.50 元数据分区**（分区首块为 EFE，逻辑块 0 映射到元数据文件自身）。
因此访问根目录必须先实现元数据分区的虚拟块寻址（LVD 映射 → 元数据文件 FE → AD 链）。
固定描述符层面已确认一致，偏差只可能在元数据文件的分配链或其指向的文件入口上。

---
## v1.1.1

### 修复

- **同 PID 替换轨道被自检误判为失败**：`InjectGuard` 的四处校验（新增 PID 包数合计、已删除 PID 残留、PMT 声明、STN 声明）未区分"删旧轨 + 同 PID 加新轨"。替换场景下不该要求该 PID 消失，也不该用源包数做增量基线。修复后替换操作退出码为 0。
- **ISO 卷标导致播放器无法识别**：默认卷标由 `BDROM` 改为 `BDAREA`（空值同样兜底）。实测同内容同写入器，仅卷标不同，`BDROM` 会被 CD2/播放器判为无法识别。
- **ISO 默认后端改为 ImgBurn**：`auto` 时优先 ImgBurn（自研 UDF 仍保留为最后备选）。

### 新增

**IMAPI2 后端**（系统 `imapi2fs.dll`，与 BDMV2ISO 同机制）

`
BACKEND=imapi2      （别名 bdmv2iso）
`

要点：`FileSystemsToCreate = 4`（仅 UDF，设成 7 会带 ISO9660/Joliet，VRS 变 `CD001`）、
`UDFRevision = 0x0250`（默认 0x0102 蓝光不认）、放开 `FreeMediaBlocks`（默认上限约 8.5 GB）。
实测 22.07 GB 镜像 13 秒完成，11,571,040 块，与 BDMV2ISO 产出一致。

### 已知问题

自研 UDF 写入器产出的镜像，Windows 可挂载、内部自检通过，但部分播放器判为无法识别。
暂以 ImgBurn / IMAPI2 作为可用的两条后端路径。

---
## v1.1.0

新增**轨道提取保存**：把盘里的轨道抽成标准文件。

### 新命令

`
--extract      <BDMV> <mpls> <PID> <输出文件> <报告>      按播放列表抽（自动裁剪到 PI 的 in/out 并映射时间轴）
--extract-pid  <m2ts> <PID> <输出文件> <报告>             直接从 m2ts 抽整条
--extract-all  <BDMV> <mpls> <输出目录> <报告>           把该播放列表的全部轨道都抽出来
`

### 支持的格式

`
字幕 PGS        → .sup
AC-3 / E-AC-3  → .ac3 / .eac3
DTS / DTS-HD   → .dtshd（DTSHDHDR + STRMDATA + NAVI-TBL，能被 DtsFile 读）
TrueHD / MLP   → .thd（自动剔除同 PID 的 AC-3 伴轨子流）
LPCM           → .wav（WAV 头 + 声道顺序还原 + 大端转小端）
视频           → .h264 / .hevc（Annex-B 裸流）
`

类型自动识别（STN → PMT → 流头嗅探），提取完自动用项目内解析器回读自检。

### GUI

轨道表新增「提取选中轨道…」：选中轨道 → 保存对话框（默认文件名含 PID 与语言）→
进度条显示 → 日志给出回读结论与警告。

### 实测（真实盘往返）

`
PGS        24 段 / 6 显示集，与盘上 PES 载荷逐字节相同，--sup 回读 0 警告
AC-3       672,000 字节，sha256 == 盘上载荷串接
DTS-HD MA  1.6 GB，--dtsinfo 347,770 AU（核心+扩展），ffprobe 识别 DTS-HD MA
LPCM       200 帧 = 1 秒，样本与盘上 5ms 帧逐字节一致
H.264      57 MB，sha256 == 盘上载荷串接
多 PI      LPCM 6,608 帧 / 33.040 秒，时间轴从 0 连续
注回往返    AC-3 / LPCM / TrueHD / E-AC-3 抽出→注回→再抽出，全部逐字节相同
`

### 顺带修复

`Eac3File` 的帧长解析只取了 2 位（应为 11 位），E-AC-3 帧 ≥512 字节时帧长算错，
会导致 E-AC-3 注入按错误步长切帧。已修。

### 自检

178 → **186 项**（新增 AC 组 8 项）
## v1.0.1

补丁版：修一处真实缺陷 + 文档与版本对齐。

### 修复：单片盘被误判为肉酱盘

`DiscDiagnosis` 的判据是"全盘引用的 clip 数 > 1 即肉酱盘"，把花絮/预告/菜单 clip 也算进去，
导致主片只有 1 段的普通单片盘（如魔女宅急便 UHD）被判为肉酱盘。

`
修复前：肉酱盘：主播放列表仅 1 段，但全盘共引用 9 个不同 clip
修复后：单片盘：主播放列表 00001.mpls 只有 1 段、引用 1 个 clip
        （全盘另有 8 个 clip 用于花絮/菜单等）
`

判据改为**只看主播放列表是否被拆成多段**。这个误判会让 GUI 在单片盘上显示
"肉酱盘一键注入"入口，属于会误导操作的问题。

### 其他

- `csproj` 的 `<Version>` 从 0.4.2 对齐到 1.0.0（源码部署时自报版本与实际发布一致，
  否则会一直提示"有新版本"）
- README 标题去掉硬编码版本号，简介补充 UHD / 杜比视界 / 裁切 / 章节 / 字幕对齐 / 盘体检
## v1.0.0

首个正式版。下面是完整的功能与修复清单。

### 一、新增功能

**字幕**
- 字幕注入（PGS/SUP），按显示集整组处理，不产生半组
- `--sup-shift`：整条字幕时间轴平移 ±N 毫秒
- `--sup-hdr`：SDR 调色板转 UHD 的 BT.2020 + PQ（参考白可调，与零售盘白点吻合）
- `--subsync`：字幕自动对齐（语音活动 vs 字幕事件的 FFT 互相关，输出偏移/帧率比/置信度）
- PGS 边界规则：0xFF 恒透明、alpha<14 黑化、EpochStart 清表、纯调色板更新、ODS 分片拼接

**音轨**
- 注入：AC-3 / E-AC-3 / DTS / DTS-HD MA / TrueHD / MLP / LPCM（WAV）
- TrueHD + AC-3 伴轨同 PID 交织（`AUDPAIR`），复刻零售盘 0x72/0x76 子流结构
- `--mkac3` 用 ffmpeg 生成伴轨；`--mkac3silent` 纯代码合成静音 AC-3（零依赖）
- `--thdinfo` / `--dtsinfo`：裸流解析信息
- `--thdverify`：注入后校验（PES 结构 / major sync CRC / 参数一致性 / 与源逐字节 / ffprobe）
- 封装与零售对齐：普通 DTS 用 `0xFD`+`01 81 71` 一帧/PES、LPCM 用 `0x84` flags、TrueHD 的 11/12 字节 ES_info

**盘结构**
- 删轨、增轨，MPLS STN / CLPI ProgramInfo 原地更新
- EP_map 重建（IRAP 扫描 → 512 tick 量化 → 严格 PTS 匹配）
- `--marks` / `--marks-set`：章节标记读写
- `--autochapters` / `--autochapters-apply`：黑场/静音/场景检测自动生成章节
- `--trim`：MPLS 级无损裁切（只改 IN/OUT，不重编码）
- `--mplsx`：MPLS 扩展段（2.1 STN_table_SS / 2.2 SubPath / 3.5 HDR 元数据）查看
- `--clpi3d`：3D CLPI 的三个扩展块（Extent_Start_Point / ProgramInfo_SS / CPI_SS）
- `--ssifrebuild` / `--ssifcheck`：SSIF 重新交织与校验
- `--dvcheck`：Dolby Vision 体检（盘级标记 + 流内 RPU + 增强层一致性）
- `--check`：盘体检（11 项检查 + 可执行建议）
- `--refs`：index / MovieObject / BDJO 引用关系（含 BD-J 识别）
- `--dump` / `--diag` / `--verify` / `--epscan` / `--pidscan` / `--compare`

**肉酱盘与 3D**
- 肉酱盘分段注入（`--plan` / `--split` / `--injectclips` / `--finish`）
- 3D 双路注入（`--inject3d`），base 与 dependent 视图分别处理

**ISO 与交付**
- 自写 UDF 2.50 镜像（`--iso`，默认后端），可复现、支持大文件；ImgBurn 保留为回退
- 在线更新（`--check-update` / `--update`）：API 失败自动退 Atom 源，6 小时缓存，失败分类提示
- GUI（WPF）：轨道表、章节编辑、字幕偏移、肉酱盘向导、TrueHD+AC3 伴轨、中英双语
- `--selftest`：178 项核心算法自检

### 二、修复清单

**静默坏盘类**
- 跨多个 TS 包的 PMT 不重写（UHD 盘轨多时必现，注入看似成功但不生效）
- 3D 注入破坏 SSIF 交织结构（ATS 被改写、字幕包插进 dependent 块）
- 肉酱盘/单片盘注入时字幕排期未对齐 ATS 回绕周期（字幕整体错位或全丢）
- 拼接结束时未排空队列（每条新轨尾部丢约 0.6 秒）
- 注入后首条记录 ATS 被 +1 tick
- CLPI 重建的 coarse 分组缺 PTS 条件，导致 EP PTS 被截断
- CLPI 的 I_end 分档 / EP_stream_type / angle 标志 / SequenceInfo 不符合规范

**崩溃与中断类**
- VC-1 视频流无法扫描入口点（直接抛异常）
- 3D dependent CLPI 无基础 CPI（直接报错）
- clip 末尾 PMT 被边界截断时误判为坏盘（这类盘完全无法注入）

**结构安全类**
- 3D 盘加字幕未同步 MPLS 的 STN_table_SS
- 删主音轨时二级引用留悬空
- 失败残留半成品 → 改为事务式输出，失败自动回滚
- 多角度盘无守卫（切角度后新轨消失）→ 改为明确拒绝

**解析错误类**
- `--refs` 的 index / MovieObject 偏移全错（所有盘都报"未被引用"）
- E-AC-3 / DTS-HD / TrueHD 的解析健壮性

### 三、已知限制

- 多角度盘、BD-J 菜单、DV 双层重制、菜单编辑明确不支持（拒绝或只读）
- 20bit 与 7/8 声道 LPCM 无零售真盘样本（已用独立解码器交叉验证）
- 章节自动生成是启发式，需人工复核预览表
- 注入的 TrueHD 不含 AC-3 伴轨（可用 `--mkac3` + `AUDPAIR` 补齐）
## v0.12.2

LPCM 20bit 与 7/8 声道的交叉验证（自造样本 + 独立解码器），并加"未验证规格"提示。

### 验证方法

这两类规格没有零售真盘，所以自己造样本，再用**独立于我们代码的解码器**核对：

- **7/8 声道**：ffmpeg 生成每个声道不同频率（100–800 Hz 正弦）的 WAV → 注入 → 用 ffmpeg 的
  `pcm_bluray` 解码 → 逐样本比对 + FFT 主频检查声道顺序
- **20bit**：ffmpeg 的 `pcm_bluray` 不支持 20bit，改用**按 tsMuxeR 规则独立重写的解析器**
  （Python，完全不复用我们的代码）+ tsMuxeR 2.7.0 直接 demux 交叉核对

### 结果：没有发现实现错误

`
8ch   480,000×8 样本与源 WAV 位精确一致，各声道主频 100–800Hz 无错位
7ch   480,000×7 样本位精确一致，补零声道全零
20bit 480,000×2 样本逐字节一致（tsMuxeR demux 出的 WAV 与源 SHA-256 相同）
反向   用 tsMuxeR 编码同一 WAV，我们的解析结果同样正确
逐帧   20bit / 7ch / 8ch 三组，tsMuxeR 与 BDTool 的音频载荷 2000/2000 帧逐字节相同
`

### 提示落地

20bit 或 7/8 声道输入时，`--apply2` 报告会多一行提示（不阻断注入）：

`
⚠ 20bit LPCM：该规格未在零售真盘上验证过，建议注入后在播放器上试听关键段落
`

16/24bit 的 2ch/6ch（有零售样本）不会误报。

### 自检

176 → **178 项**（新增 20bit 全链路重组核对、提示正负向）
## v0.12.1

DV 盘注入保真验证 + 两个修复。

### 验证结论：给 DV 盘注入是安全的

对 49.75 GB 的 DV profile 7 FEL 盘整盘注入 1 条 PGS 字幕（插入 194,530 包 / 8,071 段），实测：

- **增强层 EL（0x1015）逐字节不变**：515,517 条记录全部相同，126,216 个 PES 内容抽样一致
- **MPLS 3.5 静态元数据 SHA-256 不变**
- **STN 的 num_dv 正确保持 1**，DV 流条目内容不变、只随插入位置后移 16 字节
- **--dvcheck --deep 前后结论完全一致**（profile 7、RPU 126,216/126,216、EL 状态、3.5 元数据全部相同）
- 原有 49 个 PID 共 2.78 亿条记录逐字节相同，0 条不同

### 修复：clip 末尾 PMT 被边界截断时被误判为坏盘

有些盘的 clip 切点落在 PSI 中间，末尾最后一个 PMT section 只写了一半（前面已有几万个完整 PMT）。
这是**正常结构**（播放器丢弃不完整 section、沿用前一个），但 InjectGuard 把它记进错误列表，
导致这类盘**整盘注入被回滚、无法处理**。

现在改为：只有"整条流里一个完整 PMT 都没有"才算错误；末尾截断只记提示。
修复后该 DV 盘整盘注入一次通过。仍保留真损坏判定（防放宽掩盖问题）。

### 修复：注入后首条记录的 ATS 被 +1 tick

M2tsSplicer 初始化 outCursor 时少了 1，导致第一条记录命中"强制递增"分支，ATS +1 tick。
37 纳秒、不影响播放，但破坏了"除插入包外逐字节不变"的口径。已修，全盘比对差异归零。

### 自检

175 → **176 项**（新增 T8：末尾截断 PMT 只提示、真损坏仍报错、注入后首条 ATS 不变）
## 未发布

### 修复：剪辑末尾 PMT 被边界截断时 --apply2 误判坏盘并回滚（DV 盘实测）

实测 49.75 GB 的 DV profile 7 盘（星河战队：火星叛徒 UHD，00001.m2ts = 278,218,688 包）：
clip 的最后一条 PMT section 只写到 367/429 字节。PSI 是周期重复的，clip 的切点落在 section
中间属正常结构（播放器会丢弃这条不完整 section、沿用之前 55,943 个完整 PMT），
但 `InjectGuard.Scan` 把它记进 `PmtErrors` → `--apply2` 的 PMT 自检判失败 → 整盘回滚、无法注入。

- `InjectGuard`：末尾不完整 PMT 单独记为 `PmtTrailingPartial`（提示项），PMT 自检 / 盘体检只提示、
  不判失败；“整条流连一个完整 PMT 都没有”仍算错误（真正的截断/损坏）
- `M2tsSplicer`：首条记录的 ATS 不再被“强制偏移” +1 tick（27MHz 下 37ns，不影响播放，
  但破坏“除插入包外逐字节不变”的校验口径）；顺带修掉“未插入字幕段 N$”里多出来的 `$`
- 自检 175 → **176 项**（新增 T8：末尾 PMT 截断只提示不失败 + 输出首条 ATS 保持源值；
  并确认“一个完整 PMT 都没有”仍报错）

### 验证：DV 盘整盘注入后 DV 元数据完好（49.75 GB 实测）

同一张 DV 盘整盘注入 1 条 PGS 字幕（+194,530 包，8,071 段）后：

- DV 增强层 0x1015：515,517 个 192 字节记录、126,216 个 PES 与源**逐字节相同**；
  原有 49 个 PID 共 278,050,857 条记录全部逐字节相同（0 条不同）
- MPLS 3.5 静态元数据块 SHA-256 不变（3A0F5AD2…FF52B）；STN 的 num_dv 保持 1，
  DV 条目内容不变、仅位置 +16 字节（新条目插在 PG 组末尾）
- CLPI EP_map：0x1011 / 0x1015 各 7,332 条入口点的 PTS 集合不变，SPN 按插入包数后移
  （ΔSPN 0..194,530）；与注入后 m2ts 逐条对拍 14,664 / 14,664 命中
- `--dvcheck --deep` 注入前后：profile 7 / RPU 126,216 帧 100% / RPU 参数 / EL 126,216 帧 /
  CRC 126,216 全过 / 结论完全一致（只有 PMT 流数与文件大小变化）

## v0.12.0

新增 **Dolby Vision 体检**（`--dvcheck`），纯自写 RPU 解析，不依赖 libdovi。

### 为什么需要

UHD 的 DV 盘在视频流里带逐帧 RPU 元数据（HEVC NAL 62）。我们注入字幕/音轨会重写 m2ts，
如果 RPU 顺序被打乱，**盘能播但杜比视界颜色会悄悄出错**，而 `--verify` 查不出来。

### 实现

- `DoviRpu.cs`：RPU 位流解析（头 / 映射 / NLQ / MEL-FEL 判据 / CRC32），字段顺序按 dovi_tool 与 FFmpeg 的实现逐项核对
- `DvCheck.cs`：盘级标记（STN 的 DV 流条目 + 3.5 静态元数据 + PMT 的 0xB0 描述符）+ 流内 RPU 抽样扫描 + 增强层一致性
- 接入 `--check` 作为「杜比视界」类别（仅检测到 DV 时出现）

### 实测：两个重要发现

1. **零售 UHD BD 的 profile 7 盘，RPU 在增强层（PID 0x1015），不在基础层（0x1011）**
2. **魔女宅急便 UHD 其实是 DV profile 7 FEL，不是普通 HDR10**
   （之前只看到 3.5 块的 dynamic_range_type=1，那只是基础层的 HDR10 元数据）

`
星河战队动画 UHD：profile 7 FEL，RPU 覆盖 156/156 帧（CRC 全过）
                  但 EL 抽样码率仅 0.12 Mbps（FEL 常见 1-10 Mbps）→ 提示复核
魔女宅急便 UHD：  profile 7 FEL，EL 12.19 Mbps，RPU 85/85 → 元数据完整
同盘 4K 花絮：    正确报"未检测到 Dolby Vision"
`

RPU 字段与 ffprobe 的 DOVI 元数据逐项一致（rpu_type / bl_bit_depth / pivots / nlq_offset 等）。

### 自检

167 → **175 项**（新增 AA 组 8 项：RPU 解析、CRC 篡改、合成 DV/HDR10 盘、标记不一致、0xB0 描述符）
## v0.11.0

计划链 P12：兼容收尾 + 两个新功能。

### 兼容尾巴

- `--epscan` 不再硬编码 PID 0x1011：从 CLPI ProgramInfo 自动识别视频 PID（UHD 的 DV 增强层也能列出），可用第 5 个参数覆盖
- **PGS 的 DTS 语义修正**：实测零售盘 PDS/END 只写 PTS、PCS/WDS/ODS 写 DTS 且早于 PTS（我们此前对 DTS=0 的 SUP 处理不一致），现已对齐
- **LPCM 20bit 与 >2ch**：20bit 位打包与 6/7/8 声道重排用合成数据 + ffmpeg 回环验证；并在 J: 云盘找到 6ch 16/24bit 真盘样本，实测注入后 PES 头/负载与零售逐字节一致（顺带把 LPCM PES flags1 从 0x80 修正为零售多数写法 0x84）

### 新功能：`--subsync` 字幕自动对齐

移植 ffsubsync（MIT）的算法：音轨 VAD 包络 vs 字幕显示事件 → FFT 互相关 → 偏移 + 帧率比 + 置信度。

实测（柯南剧场版 1:48:50 + 自带零售 PGS）：

`
偏移 +140ms，置信度 0.915，匹配 1,267/1,716 个字幕事件（73.8%）
人为把字幕整体延后 2000ms → 算回 −1,860ms（误差 0ms）
25fps 版字幕 → 正确识别帧率比 1.042709（25/23.976）
完全无关的字幕 → 置信度 0.000，明确报"不可靠"并拒绝落盘
`

### 新功能：`--check` 盘体检

一次运行汇总 11 项检查（盘型 / 文件完整性 / 结构一致性 / EP_map / PMT / 3D 交织 / 扩展段 / 章节 / BACKUP / CERTIFICATE / TrueHD），
输出人类可读结论与可执行建议。

实测：龙之谷 3D 盘 10✓/1⚠（2 块 dependent 超参考长度），柯南盘 10✓/1⚠，
故意破坏（删 m2ts / 改 PMT / 改 BACKUP）全部能定位，且给出修复建议。

### 自检

147 → **167 项**（X 组字幕对齐 4 项、Y 组盘体检 5 项、Z 组兼容收尾 11 项：--epscan PID 自动识别/覆盖/报错/真实盘/多视频 PID、PGS DTS 规则/保留零售 DTS/真实盘实测、LPCM 20bit/6ch 多声道/ffmpeg 回环）
### 兼容尾巴明细（第四次摸排最后三项）

第四次摸排（`docs/compat-survey.md`）的最后三项收尾。详细数据与样本见 `docs/compat-tail.md`。

### 修复：`--epscan` 写死视频 PID 0x1011

`--epscan` 之前固定扫 `0x1011`，主视频 PID 不是 0x1011 的盘（0x1012 / 0x1100 等）会扫空且静默给出
“0 条入口点”。现在：

- 视频 PID 从 **CLPI 的 ProgramInfo**（视频编码流；缺失时按 CPI 的 `EP_stream_type=1` 兜底）自动识别，
  多视频 PID（UHD 的 base + DV EL）优先取 EP_map 首条流；
- 命令行第 5 个参数可覆盖：`--epscan <m2ts> <clpi> <报告> [视频PID]`（十六进制，可带 `0x`）；
- 两处都取不到时**明确报错**（报告写清原因 + 提示显式指定，退出码 2），绝不回退 0x1011；
- 报告新增 `视频 PID / EP_map 流` 两行，覆盖的 PID 与 EP_map 流不同时警告。

实测：真实盘 K: 00007 自动识别 0x1011，逐包扫描 181 条入口点与 EP_map 181/181 一致，且与显式 0x1011
逐条相同；合成盘（CLPI/m2ts 视频 PID 都是 0x1100）自动识别 0x1100 并 2/2 匹配；只剩音频流的 CLPI
退出码 2 并给出原因。

### 修复：PGS PES 的 DTS 语义与零售盘不一致

旧实现给 **所有** PGS 段都写 `84 C0 0A + PTS + DTS`，且统一 `DTS = PTS − 7508`（≈2 帧）。
6 个不同来源的零售盘实测（K: FHD/主片、魔女宅急便 UHD、L: DIY 3D、天官赐福 S2、意大利版犬夜叉）逐段统计：

- **PDS(0x14) 与 END(0x80) 只写 PTS**（`flags2=0x80`、`header_data_length=5`，零售 6/6 来源一致）；
- **PCS(0x16)/WDS(0x17)/ODS(0x15) 写 PTS+DTS**，DTS 是该显示集的**解码时间**，提前量不固定
  （典型 5832 tick = 0.0648 s；对象小时可小到几十 tick）——与 tsMuxeR `pgsStreamReader.cpp` 的
  `PRESENTATION_DTS_DELTA` 公式/注释完全对应。

现在：SUP 自带真实 DTS（`0 < DTS < PTS`，tsMuxeR 从零售盘抽出的 SUP 就是这种）原样保留；
SubtitleEdit 式 DTS=0 / sub2sup 式 DTS=PTS 时，PCS/WDS/ODS 写 `DTS = PTS − 5832`（PTS 太小夹 0），
PDS/END 只写 PTS（PTS 标记 0x21）。`PgsReader.ReadSegments` 同步补读 SUP 头的 DTS。

回归（K: 00007 + 鬼灭之刃 SUP 前 170 s / 210 显示集 / 1,082 段，修复前后逐字节比对）：
源流（PAT/PMT/PCR/视频/3×LPCM/3×原 PGS）逐包相同；MPLS SHA-256 相同；产物 −13 包 / −2,496 B
（PDS 183 + END 210 各少 5 字节 PES 头）；PCS/WDS/ODS 仅 DTS 5 字节变化（保留零售解码时间），
PES 长度/负载/PTS 不变；CLPI 172 字节差异全部是 `number_of_source_packets` 与 EP_map SPN 的连带前移。

### 修复/核实：LPCM 20bit 与 >2ch（找到 6ch 真盘样本，20bit 仍无）

- 扫描范围：I: 20 个 BDMV + K:/L: 挂载 ISO + J: 云盘 116 个 BDMV（117 个枚举，1 个 UHD 盘读取超时）。
  J: 上 93 / 116 个盘含 LPCM、共 5,748 条 LPCM 条目，其中 **173 条“多声道 / 48 kHz”**分布在 4 个盘
  （中二病、空之境界 未来福音 ×2、生化危机），帧头实测 **6ch 16bit** 与 **6ch 24bit**；
  **20bit 真盘样本仍然没有**（所有抽查帧头 bits_code 只有 1/3），7/8ch 真盘样本也没有；
- 代码审查（对照 tsMuxeR `lpcmStreamReader.cpp` 与 FFmpeg `pcm-bluray.c`）：20bit 位打包/帧头尺寸、
  16/24bit、6/7/8ch 重排表、奇数声道补零、PMT ES_info 全部一致；仅“普通 3ch WAV 的 LFE 假设”与
  tsMuxeR 默认不同（我们的 3.0 vs tsMuxeR 的 2.1），属声道掩码缺失时的合理差异，未改；
- **真实 6ch 样本实测**（ffmpeg `pcm_bluray` 解码零售轨 → WAV → `--apply2` 注入 → 反抽 PES 与零售逐字节比）：
  6ch/24bit（J: 空之境界 extra chorus）1,276/1,276 个 PES 的**头部字段 + 负载全部相同**；
  6ch/16bit（J: 生化危机）8,225/8,225 相同；16bit/2ch（L: 00026）8,492/8,492 相同；首 PTS 也相同；
- 顺带发现 LPCM PES 的 `flags1`：零售 11 个 LPCM 流里 **9 个是 0x84**（data_alignment_indicator=1，
  L:/I:/J: 多张盘）、2 个是 0x80（K: 00007、UHD 魔女宅急便 00005）。旧实现写 0x80，只匹配离群样本，
  已改为 **0x84**；改后 6ch/6ch/2ch 三例与零售逐字节一致（K: 00007 仅剩 flags1 与离群盘不同 1 bit）；
- 合成 20bit/6ch：注入后 PES 头 `payload_size=4320 / ch=0x91 / bits_code=2`，用 ffmpeg `s24be` 解码
  28,800 个样本 0 不符、BD 声道顺序逐样本正确（FFmpeg 的 `pcm_bluray` 本身不认 20bit，故按容器口径解码）。

构建/自检明细：`dotnet build -c Release` 0 错误；`--selftest` 167 项全过（见本节开头“自检”）。

## v0.10.0

新功能第二弹：章节自动生成。

### 新增 `--autochapters` / `--autochapters-apply`

用 ffmpeg 的 `blackdetect` / `silencedetect` / `scene` 检测场景边界，
生成候选章节点 → **吸附到 EP_map 入口点** → 按最小间隔合并 → 输出 mark 作业文件或直接写回。

`
--autochapters <m2ts> <clpi目录> <输出作业文件> <报告> [--mpls ...]   只检测
--autochapters-apply <mpls> <m2ts> <clpi目录> <报告>                先备份 .bak 再写回
`

实测（柯南剧场版 1:48:50）：黑场 19 段、静音 243 段 → 34 个候选 → 22 个章节，
与零售 20 章对比 15 秒内命中 8 个；写回后 `--marks` 回读逐条一致。
与 `--trim` 协同验证：裁片头 5 分钟后重新生成章节正常。

已知限制：启发式检测无法覆盖"普通镜头切换"式的零售章节，建议先看预览表再写回。

### 自检

142 → **147 项**（新增 W 组 5 项）
## v0.9.0（未发布）

### 新增：MPLS 级无损裁切（`--trim`，去片头 / 片尾）

去片头 / 片尾不必重编码：只改 MPLS 里 PlayItem 的 `in_time` / `out_time` 与 PlayListMark，
视频 / 音轨 / 字幕 / 3D（SSIF 双路）在播放时一起被裁，CLPI / M2TS / 菜单 / 多音轨全部不动。

- 入点吸附 EP_map 的 IRAP（45kHz 精度；EP_map 按 512 tick 量化，报告给出吸附损失）；
  目标入点之前没有任何 EP_map 入口点时直接报错并列出候选，不猜时间点。
- 肉酱盘按播放列表时间轴换算：可跨 PlayItem 裁切、删除整段 PI，新首 PI 的
  `connection_condition` 5/6 归一为 1；mark 删除 / 整体前移 + PI 引用重编号。
- 保护：多角度盘拒绝；含 SubPath / 按 PI 编号组织的扩展块（3D 的 2.1/2.2 等）时只允许在
  边界 PI 内部裁切（SubPath / 扩展段逐字节不变）；只有 3.5（与 PI 序号无关）允许随 PI 删除原样保留；
  SubPlayItem 同步的 PI 被裁掉时拒绝。
- 写完回读自检（PI 数量与 in/out、时间轴总长、mark 字段、SubPath / 扩展段字节、头部地址），
  任一项不过即删除临时文件、不落成品；0/0 裁切输出与源逐字节相同（SHA-256 一致）。

实测（真盘只读，输出写临时目录）：

- UHD 单 PI（魔女宅急便 00001.mpls，SubPath=2 + 3.5）：裁 5 min 片头 + 2 min 片尾，总长
  01:43:02.676 → 01:36:02.921，入点吸附损失 244 ms，marks 25 → 21（保留 21 条位置整体前移），
  SubPath / 3.5 字节与源相同。
- UHD 100 PI 肉酱盘（星河战队 00098.mpls）：PI 100 → 95（片头裁掉 4、片尾裁掉 1）、
  总长 01:48:39.011 → 01:41:39.589、marks 100 → 94，3.5 扩展块原样保留。
- 3D 盘（龙之谷 00002.mpls，SubPath=2 + 2.1/2.2）：裁 5 min + 2 min，总长 01:27:25.031 →
  01:20:25.528，marks 13 → 11，SubPath（sha256 相同）与 2.1/2.2 扩展块 / SSIF 引用未受影响。
- 以上三例用独立的 Python（libbluray 字段布局、与 C# 实现零共享代码）复核：结构可解析、
  新 in_time×2 精确命中 CLPI EP_map 入口点、mark 是原 mark 的子集（type + 时间戳不变）、
  SubPath / 扩展段 sha256 与源相同。
- 播放验证（VLC 3.0.24 的 libbluray 访问层 + 镜像 BDMV）：把 3D 盘裁成 5 分钟短片 → 输出 TS
  时长 300.467 s（新 MPLS 时长 300.497 s）；播放首帧与源盘裁切入点（PTS 311.1538 s）逐像素相同
  （PSNR = ∞）；出点之后（PTS > 611.651 s）的源帧在播放输出里一帧都不出现。
- `--selftest` 新增 V 组 12 项（合成数据）：V1 单 PI 裁切、V2 入点吸附 / V2b 无 IRAP 报错、
  V3 mark 删除与前移、V4 肉酱盘跨 PI、V5 越界、V6 多角度拒绝、V7 SubPath / 3.5 不变、
  V8 SubPath 重编号 / V8b 拒绝、V9 2.1 扩展块保护、V10 0/0 逐字节相同。

### 新增：章节自动生成（`--autochapters` / `--autochapters-apply`）

用 ffmpeg 扫黑场（`blackdetect`）与静音（`silencedetect`，可选镜头切换 `scene`），把候选点吸附到
CLPI EP_map 的入口点后写成 MPLS 的 PlayListMark；只改 mark 段，不重编码、不动 M2TS/CLPI。

- 候选：黑场取 `black_end`（画面恢复处）；黑场结束与紧随其后（≤2 s）的静音结束配对（置信度 1.0）；
  未配对黑场 0.65；只有静音的默认要求静音 ≥2 s（`--silence-only-min`，短对话间隙不算场景边界）；
  `--scene` 用 scene 分数补候选（<0.75 s 近点去重）。
- 吸附：最近 EP_map 入口点（等距取较早）；超过 `--snap-max`（2 s）退而取前一个入口点（兜底 10 s）；
  找不到入口点直接丢弃并在报告列出（绝不写非 IRAP 时间）。报告逐条给出吸附损失（ms）。
- 首章 00:00:00（`--first-offset` 可后移，跳片头用）；相邻章节默认 ≥60 s（`--min-gap`），太近按置信度合并；
  同一入口点去重；输出预览表（时间 / 来源 / 吸附损失）与丢弃原因。
- 两种写回：`--autochapters` 只写与 `--marks-set` 兼容的作业文件；`--autochapters-apply` 先备份
  `<mpls>.bak`（占用则 .bak2…），写完段外逐字节自检 + 按 `--marks` 语义回读逐条核对时间，失败不落成品。
  给 `--mpls` / `--autochapters-apply` 时按真实播放列表时间轴换算；只给 m2ts+CLPI 时以首入口点为 0 点。
- 与 `--trim` 协同：给 mpls 时自动丢弃新 PI 入点之前的候选，首章仍从新 00:00:00 开始，其余时间按新时间轴换算。

实测（真盘只读，输出写临时目录）：

- 1h49m / 24 GB 1080p AVC 正片（名侦探柯南 00006.m2ts + 00001.mpls，零售章节 20 个）：
  黑场 19 段（累计 54.3 s，扫描 197 s）/ 静音 243 段（累计 275.7 s，扫描 82 s）→ 候选 34 个
  （黑场+静音 10 / 黑场 9 / 静音 15）→ 60 s 最小间隔后 22 个章节，吸附损失最大 0.5 s（多数 0~5 ms）。
- 与零售 20 章对比：5 s 内 6 个、15 s 内 8 个、30 s 内 10 个，最近距离中位数 32.9 s；
  差异来自"零售章节多数是普通镜头切换、没有黑场/静音"，属于该方法的已知局限（已写入 README 五）。
- 写回：`--marks-set` 把作业文件写到 00001.mpls 副本（20 → 22 个 mark，段外字节不变），
  `--marks` 回读 22 个时间与作业一致；`--autochapters-apply` 在"片头裁 5 min"的副本上
  直接写回（18 → 21 个 mark，先备份 .bak，回读逐条一致）。
- `--selftest` 新增 W 组 5 项（合成数据）：W1 ffmpeg 输出解析 + 配对、W2 最小间隔合并、
  W3 吸附 / 同一入口点去重 / 前一个入口点兜底、W4 作业文件 → PlaylistMarks 写入与回读、
  W5 首章 00:00:00 与偏移（142 → 147 项全部通过）。
## v0.8.0

第三次摸排（`docs/compat-survey.md`）后的兼容性修复。三项都是"会静默产出坏盘"级别。

### 修复：PMT 跨多个 TS 包时静默不重写（最严重）

UHD 盘轨多（13 音轨 / 30 字幕）时 PMT 超过 188 字节会跨 3 个 TS 包，
旧实现遇到跨包直接 `return false`，调用方不报错、自检只看包数。

实测（UHD DV 盘副本，删波兰语 AC-3 + 加字幕后）：

`
修复前：PmtRewrites = 0，输出 PMT 仍 426 字节且仍声明被删的 PID
        同时 TryReadVideoPids 失效 → 出点截断失效（TimelineEndPts=0）
修复后：800/800 段全部改写，PMT 417 字节，被删 PID 消失、新字幕出现
        TimelineEndPts=7,827,836（正常）
`

新增 `Engine/PmtSection.cs`：完整 section 解析 / 重建 / 按 184 字节重新切包。
PMT 包数变化显式传给调用方（CLPI 的 number_of_source_packets 按输出实际包数重写）。
PMT 在 clip 中途变化 → 报错中止，不按模板硬改。

### 修复：失败残留半成品

`--apply2` 先写 m2ts、再打 MPLS/CLPI 补丁，第三步（EP_map 重建）失败时前两步已落盘。
`DualPathBuilder` 更严重，失败只记 warning 继续。

现在改为**事务式**（`Engine/FileTransaction.cs`）：所有产物先写临时名，全部成功才提交；
失败自动回滚并删除临时产物。实测把 CLPI 的 CPI_type 改成非法值触发第三步失败：

`
== 总结：失败，已回滚 —— 已删除全部临时产物，未留下半成品 ==
输出目录与操作前完全一致（文件列表 + 大小 + 时间戳）
`

### 修复：多角度盘无守卫

STN 由所有角度共享，旧实现只处理角度 0 的 clip → 切角度后新轨消失。
现在检测到 `is_multi_angle` 直接拒绝并说明原因，接入 `--apply2` / 双路 / 肉酱盘 / `--finish` / `--mplsall`。

### 新增文档

`docs/menu-plan.md`：菜单（IG）三阶段计划（只读体检 → 局部替换 → 从零制作），暂缓执行。

### 自检

112 → **120 项**（新增 T 组 8 项：跨包 PMT、PMT 中途变化、PMT 超上限、事务回滚、多角度拒绝、真实盘三步失败回滚）
## v0.7.0

计划链 P10 收官：3D CLPI 扩展块重建 + 自写 UDF 2.50 镜像。

### 新增：3D CLPI 的三个扩展块

`
0x00020004  Extent_Start_Point    SSIF 交织块起点表（单位是 192 字节源包，不是 6144 字节块）
0x00020005  ProgramInfo_SS        dependent view 的 ProgramInfo（只挑 MVC 流 0x20）
0x00020006  CPI_SS                dependent view 的 EP_map
`

对龙之谷的 dependent CLPI（45,364 字节）做"解析 → 重建 → 对拍"：
**与原盘逐字节相同**（1,160 条 extent / 7,808 条 CPI_SS）。

--inject3d 现在会：更新 base CLPI 的 Extent_Start_Point（1,159/1,160 条因交织变化而变），
并论证 dependent CLPI 无需变更（dep 视图逐包保留）。

新增 --clpi3d <clpi> <报告> [ssif] 查看/校验三个扩展块。

### 新增：自写 UDF 2.50 镜像（--iso 默认后端，不再依赖 ImgBurn）

完整实现 Metadata Partition + Mirror、FSD、FE/FID、部分 AVDP、可复现时间戳。
Windows 可直接挂载读写；同一目录两次生成 **SHA256 相同**；4.5 GiB 单文件自动拆成多个 extent。
ImgBurn 保留为回退（BACKEND=imgburn 可强制）。

### 自检

89 → **112 项**（R 组 3D CLPI 11 项、S 组 UDF 12 项），
其中 R11 需要挂载真实盘，未挂载时跳过，其余全部通过。
## v0.6.3

**新增 `--sup-hdr`：把 SDR 字幕调色板转成 UHD/HDR（BT.2020 + PQ）**

UHD 盘的字幕调色板应为 BT.2020 色彩空间 + PQ（ST 2084）编码，参考白约 203 nits。
之前直接把 SDR 字幕塞进 UHD 盘，HDR 下会偏暗偏色。

`
转换：SDR YCbCr(BT.709/601) → 线性光 → BT.2020 矩阵 → 限幅 → PQ → 受限 8-bit
只改调色板的 Y/Cr/Cb，alpha、段结构、PTS、ODS 一律不动
`

实测（鬼灭之刃 SUP，5,494 段 / 123,992 个调色板项）：

`
转换 118,010 项，透明保留 5,982 项，限幅 0
白点输出 Y=143（对应 203 nits 理论值）
结构不变：段数/PTS/ODS 与源逐字节相同，只有 231,763 个颜色字节变化
`

**与零售 UHD 盘的对照**：魔女宅急便 UHD 的日文字幕白点 Y=136（约 148 nits），
用 `--ref-white 150` 可逐字节复现；15 级抗锯齿阶梯与零售盘差 0–2 个码值。
说明转换数学与零售盘一致，差别只是参考白选择。

### 自检

84 → **89 项**（新增 Q 组 5 项：PQ 白点、往返色差、透明项、灰阶单调、限幅）
## v0.6.2

CLPI 规范化 + TrueHD 校验闭环。

### 修复：CLPI 重建的六项规范问题

- **I_end_position_offset 按 AU 长度分 7 档**（非 4K / 4K 两套阈值，照 tsMuxer 实现）——
  之前恒为 1。魔女宅急便 13,722 条 100% 复现
- **is_angle_change_point 保留原值**（之前恒 0）
- **EP_stream_type 按流类型**（视频 1 / 主音 3 / 次音 4），之前恒 1
- **去掉最近邻匹配**，改为 PTS 量化格精确匹配，找不到即报错（之前会静默错配 SPN）
- **finePts 越界报错**（之前置 0，会让读取端 PTS 回退最多 5.8 秒）
- **SequenceInfo 的 presentation_start/end 同步更新**（TS_recording_rate 保留原值）

顺带：EpScan 现在识别 **H.264 的非 IDR I 帧**（龙之谷部分 EP 落在其上）与 **MPEG-2**（菜单 clip）。

实测：魔女宅急便 UHD 主片重建后与原盘 CLPI **逐字节相同**；龙之谷 24 个 clip 中 14 个完全一致，
主片仅 38 字节差异（全在 I_end 位域，该盘是重灌盘，规范量与原 muxer 记账略有出入）。

### 新增：TrueHD major sync 校验与注入后验证

- 每个 major sync 都校验 16-bit checksum（FFmpeg 口径：CRC-16 poly 0x2D + 尾部异或），
  全片 87,151 个全部通过；参数不一致会列出分歧点
- 新增 `--thdverify <m2ts> <PID> <报告> [源THD]`：校验 PES 结构、major sync CRC、
  参数一致性、与源 AU 逐字节一致、ffprobe 识别，输出 PASS/FAIL
- `--apply2` 注入 TrueHD 后自动跑一次（失败只警告，不中止）

### 自检

68 → **84 项**（新增 O 组 CLPI 规范化 9 项、P 组 TrueHD 校验 7 项）
## v0.6.1

基于开源代码深挖（`docs/deep-bluray-repos.md`、`docs/deep-media-repos.md`）修正三处结构性缺陷。

### 修复：`--refs` 的 index / MovieObject 解析偏移全错

index.bdmv 之前读的是 AppInfo 内部字段，MovieObject 把 data_len 当成对象表地址，
PlayPL 取错操作数字段——导致所有盘都报"影片对象 0 个 / 未被任何影片对象引用"。
现在按 libbluray 的字段布局重写，并新增 **BD-J 识别**：
BD-J 盘的播放列表引用在 BDJO 的 accessible_playlists，不在 MovieObject，报告会明确区分。

（同时纠正调研报告一处错误：index 里 object_type 是 1=HDMV、2=BD-J。）

### 修复：3D 盘加字幕未同步 MPLS 的 STN_table_SS

2.1 扩展段的 PG 数组没跟着变，读取端按基础 STN 的计数循环会多读 2/24 字节，
3D 字幕或 PiP 可能失效。现在会同步 2.1 的 PG 数组并修正三层长度与对齐；
形态无法可靠解析时**拒绝并报错**，不再静默产出可能坏掉的盘。
新增 `--mplsx <mpls> <报告>` 查看扩展段结构。

### 修复：删主音轨时二级引用留悬空

`RemoveFromMpls` 现在会重编号 `sa_primary_audio_ref` / `sv_secondary_audio_ref` /
`sv_pip_pg_ref`，写前写后双向校验引用范围。

### 自检

59 → **68 项**（新增 N 组：2.1 同步与拒绝、二级引用重编号、index/MovieObject/BDJO 偏移、BD-J 识别）
## 未发布

本轮修复三处结构性缺陷（依据 `docs/deep-bluray-repos.md` 的调研结论，并用真实盘逐字节验证）。

### 修复：`--refs` 的 index.bdmv / MovieObject.bdmv 解析偏移全错（重要）

- index.bdmv 原先读 AppInfo 内部字段（`b[42]/b[44]`）当 FirstPlayback/TopMenu 的影片对象号；
  正确位置是 `index_start + 4` 起的 FirstPlayback / `+16` 起的 TopMenu，HDMV `id_ref` 分别在 `+10` / `+22`。
- MovieObject.bdmv 原先把 `@40` 的 `data_len` 当对象表地址；正确是 `@40 data_len`、`@44 reserved`、
  `@48 num_objects`、对象从 `@50` 开始，对象头 4 字节（3 位标志 + 13 位 padding + 16 位命令数），命令 12 字节。
- PlayPL 判定重写为字节 0 的 `grp/sub_grp` 与字节 1 的 `branch_opt`；playlist 号取 `dst`（字节 4..7，32 位），
  并按 `imm_op1/imm_op2` 位区分立即数 / 寄存器，对 GPR 做静态数据流求值（MOVE/ADD/SUB…），
  无法静态确定的目标明确标注“动态”而不是当成 0。
- 新增 index 标题 → 影片对象 → 播放列表的可达性（含 JumpObject/CallObject/JumpTitle/CallTitle）。
- **BD-J 识别与 BDJO**：object_type 按 libbluray 为 **1=HDMV、2=BD-J**（旧调研里“1=BD-J”的说法是错的，
  零售 HDMV 盘的 FirstPlayback/TopMenu 字节正是 `0x40…`）。BD-J 标题的播放列表引用来自
  `BDJO` 的 `accessible_playlists`（`bdjo_parse.c` 布局），报告会明确写“这是 BD-J 盘，引用关系来自
  BDJO/JAR，不能据此判断某播放列表未被引用”，并区分 `access_to_all_flag=1` 与显式列出两种形态。

### 修复：3D 盘追加字幕不同步 MPLS 的 STN_table_SS（2.1）

- 新增 MPLS 扩展段解析（`id1/id2/length/ext_data_start_address`，tsMuxer `parseExtensionData` 格式）。
- `AppendPgToMpls` 检测到 2.1 时，同步在 STN_table_SS 的 PG 数组末尾插入一条 2 字节普通 PG 项
  （`offset_sequence_id=0xFF`、`is_SS_PG/is_top_AS/is_bottom_AS=0`），并修正 STN_table_SS 表长、
  32 位对齐、扩展块长度、后续块地址与 `ext_pos`；2.2 / 3.5 等其它块逐字节保留。
- 若 2.1 的形态无法按已知布局完整解析（含 IG 段、尾部对齐、PG/IG 计数与基础 STN 不一致等），
  **拒绝写入**并提示“请用 --inject3d 的重新交织路径”，绝不静默产出可能损坏的盘。
- `RemoveFromMpls` 在含 2.1 时只允许删音轨类（主音轨/次音轨/次视频），删主视频/字幕/菜单/DV 会破坏
  2.1 的数组计数 → 同样拒绝。
- 含 PiP 字幕（`number_of_PiP_PG_textST_stream_entries_plus>0`）的 STN 追加/删除一律拒绝（旧代码插入点会错位）。

### 修复：`RemoveFromMpls` 删主音轨不重编号二级引用

删除后按 libbluray `mpls_parse.c` 的数组规则重映射：`sa_primary_audio_ref`（次音轨→主音轨）、
`sv_secondary_audio_ref`（次视频→次音轨）、`sv_pip_pg_ref`（次视频→PiP 字幕）中指向被删索引的项移除、
大于被删索引的项 -1，并重写 count/奇偶补齐；写前写后各回读自检，确认所有引用都落在计数范围内，
自检失败会删除输出文件。

### 新增命令 `--mplsx <mpls> <报告>`

只读 dump MPLS 扩展段：块 id/地址/长度，2.1 STN_table_SS 的逐 PlayItem 表长、主视频/PG/IG 项、
2.2 SubPath（type 8/9 与 clip 名）、3.5 UHD 静态元数据（HDR 类型 / maxCLL / maxFALL）；
无扩展段时明确报“无 ExtensionData”。

### 自检

59 → 68 项：新增 N 组（2.1 解析/同步/拒绝、二级引用重编号、3D 删流保护、index/MovieObject/BDJO
正确偏移与 BD-J 识别、--mplsx 文本、魔女宅急便真实盘回归）。

---

## v0.6.0

本轮是"生态调研后的加固"，四项工作全部基于真实盘验证。

### 修复：3D 盘注入会破坏 SSIF 交织结构（重要）

`--inject3d` 原先直接往 SSIF 里原地插包，而 SSIF 是双视图独立 ATS + 6144 字节块交替，
单一 ATS 的拼接假设会把 75.8% 的 ATS 改写成"间隔 1 tick"的伪递增、99.7% 的字幕包插进
dependent 块内部。虽能播但不合规范。

现在改为重新交织：2D 路径照旧注入 m2ts，3D 路径由 SsifRebuilder 用
"注入后的 base m2ts + 原 SSIF 的 dependent 视图"按原盘块结构重新装块，每包 ATS 原样保留。
新增 `--ssifrebuild` / `--ssifcheck`。

实测：原盘回归逐字节相同；注入后 `--ssifcheck` 判结构合法，base 视图与新 m2ts 100% 一致，
dep 视图与原 SSIF 100% 一致，块最大仅 +0.09%。

### 修复：CLPI 重建的 PTS 截断

ClpiRebuild 的 coarse 分组只看 SPN 不看 PTS，组内 PTS 跨度超 2^20 时 11 位 fine 溢出被钳成 0，
导致 1,718/7,808 条 EP 的 PTS 被截断。加上 PTS 条件后重建与原盘 7,808/7,808 完全一致。

### 新增：PGS 边界规则（移植 SubtitleEdit，Apache-2.0）

0xFF 索引恒透明、alpha<14 黑化、EpochStart 清表、纯调色板更新不要求 ODS、
ODS 分片拼接、段长度越界截断并告警。8 个真实 SUP 零警告；`--sup-shift` 输出与改动前逐字节相同。

### 新增：`--mkac3silent` 静音 AC-3 伴轨（不依赖 ffmpeg）

按规范合成合法静音帧（含块 0 边信息、双 CRC），帧长 = 码率/250 千字节。
用于 TrueHD 兼容占位：零依赖、零编码损失、体积可控。

### 新增命令

`--mkac3silent` / `--ssifrebuild` / `--ssifcheck`，`--epscan` 报告重写。

### 自检

52 → 59 项（K 组 PGS 规则、L 组静音 AC-3、M 组 EP_map 与 SSIF）

### 文档

新增 `docs/`：生态调研×2、PGS 规则、静音 AC-3、EP_map 精度、SSIF 校验与重新交织。

---

## v0.6.0

本轮是"生态调研后的加固"，四项工作全部基于真实盘验证。

### 修复：3D 盘注入会破坏 SSIF 交织结构（重要）

`--inject3d` 原先直接往 SSIF 里原地插包，而 SSIF 是双视图独立 ATS + 6144 字节块交替，
单一 ATS 的拼接假设会把 75.8% 的 ATS 改写成"间隔 1 tick"的伪递增、99.7% 的字幕包插进
dependent 块内部。虽能播但不合规范。

现在改为重新交织：2D 路径照旧注入 m2ts，3D 路径由 SsifRebuilder 用
"注入后的 base m2ts + 原 SSIF 的 dependent 视图"按原盘块结构重新装块，每包 ATS 原样保留。
新增 `--ssifrebuild` / `--ssifcheck`。

实测：原盘回归逐字节相同；注入后 `--ssifcheck` 判结构合法，base 视图与新 m2ts 100% 一致，
dep 视图与原 SSIF 100% 一致，块最大仅 +0.09%。

### 修复：CLPI 重建的 PTS 截断

ClpiRebuild 的 coarse 分组只看 SPN 不看 PTS，组内 PTS 跨度超 2^20 时 11 位 fine 溢出被钳成 0，
导致 1,718/7,808 条 EP 的 PTS 被截断。加上 PTS 条件后重建与原盘 7,808/7,808 完全一致。

### 新增：PGS 边界规则（移植 SubtitleEdit，Apache-2.0）

0xFF 索引恒透明、alpha<14 黑化、EpochStart 清表、纯调色板更新不要求 ODS、
ODS 分片拼接、段长度越界截断并告警。8 个真实 SUP 零警告；`--sup-shift` 输出与改动前逐字节相同。

### 新增：`--mkac3silent` 静音 AC-3 伴轨（不依赖 ffmpeg）

按规范合成合法静音帧（含块 0 边信息、双 CRC），帧长 = 码率/250 千字节。
用于 TrueHD 兼容占位：零依赖、零编码损失、体积可控。

### 新增命令

`--mkac3silent` / `--ssifrebuild` / `--ssifcheck`，`--epscan` 报告重写。

### 自检

52 → 59 项（K 组 PGS 规则、L 组静音 AC-3、M 组 EP_map 与 SSIF）

### 文档

新增 `docs/`：生态调研×2、PGS 规则、静音 AC-3、EP_map 精度、SSIF 校验与重新交织。