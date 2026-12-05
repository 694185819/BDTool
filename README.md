[English](README.en.md) | [更新记录](CHANGELOG.md)

# BDTool — 蓝光原盘编辑器

命令行工具，用于在蓝光原盘（BDMV）上增删字幕轨、音轨，重建索引，并封装成可播放的 ISO。
支持单片盘、肉酱盘（seamless branching）、3D 盘（SSIF/MVC）、UHD（HDR / 杜比视界），
并提供无损裁切、章节生成、字幕对齐、盘体检、在线自更新。

- 主程序：`C:\BDTool\BDTool.exe`
- 源码：`C:\BDTool\src`（.NET，WPF）
- 构建：`cd C:\BDTool\src; dotnet build -c Release --nologo`
- 部署：`Copy-Item C:\BDTool\src\bin\Release\net10.0-windows\* C:\BDTool -Recurse -Force`

> GUI 只在完全不带参数时启动；带任何参数都会执行命令或报错退出。
>
> 退出码：0 成功；1 `--check-update` 发现新版本；2 未知命令 / 参数不足 / 预检中止；
> 3 更新检查或下载失败（限流 / 网络不可达 / 仓库或资产不存在 / 更新包无效）；4 更新目标目录不可写 / 空间不足；
> 5 等待进程超时 / 替换失败（已回滚）。
>
> 每次带参数运行都会在 exe 同目录生成 run_<时间戳>.log（上限 4 MB）。

---

## 一、命令速查

| 命令 | 用途 |
|---|---|
| `--help` | 分类命令速查，退出码 0 |
| `--version` | 程序版本、编译时间、运行时 |
| `--selftest <报告>` | 核心算法自检回归：EpScan / MPLS STN / PlayListMark 章节标记 / CLPI ProgramInfo / InjectGuard / 时间轴 / 同步字节 / TrueHD / TrueHD+AC-3 伴轨 / **TrueHD 注入后校验闭环（major sync CRC / 参数一致性 / AU 逐字节 / ffprobe）** / SUP 时间轴偏移 / PGS 边界规则 / PGS HDR 调色板 / 在线更新纯逻辑 / 静音 AC-3 合成 / 轨道提取保存（AC 组：PGS/AC-3/DTS-HD/TrueHD/LPCM/视频 + 时间裁剪）/ SSIF 重新交织 / 结构修复（MPLS 2.1 STN_table_SS 同步与拒绝、二级引用重编号、index·MovieObject·BDJO）/ **MPLS 无损裁切（V 组：in/out 与时长、入点吸附 IRAP、mark 删除/前移、肉酱盘跨 PI、越界、多角度、SubPath/扩展块保护）** / **章节自动生成（W 组：黑场/静音/scene 解析与配对、最小间隔合并、EP_map 吸附与去重、作业文件→PlayListMarks 回读闭环、首章偏移）**（合成数据 + 真实盘只读副本，秒级；有失败时退出码 2） |
| `--dump <作业文件>` | 扫描盘结构，列出所有播放列表与其流（作业文件两行：BDMV 路径、报告路径） |
| `--diag <BDMV> <报告>` | 盘类型诊断：单片盘 / 肉酱盘 / 3D 盘，附播放列表明细与 clip 复用统计 |
| `--verify <BDMV> <报告>` | 完整性检查：每个 clip 实际包数 vs CLPI 声明，发现截断或替换 |
| `--compare <原盘BDMV> <成品BDMV> <报告>` | 成品对比：文件差异、流的新增/删除/属性变化 |
| `--epscan <m2ts> <clpi> <报告> [视频PID]` | EP_map 扫描对拍（支持 H.264 / HEVC / MPEG-2 / VC-1）：包号逐条比对、PTS 按 512 tick 量化窗口判定、条目集合差异（EP_map 只登记入口点）与 10 条抽样对照；**视频 PID 从 CLPI 的 ProgramInfo/CPI 自动识别**（不再写死 0x1011），第 5 个参数（十六进制）可覆盖，取不到时明确报错（退出码 2）；详见 `docs/epmap-accuracy.md` |
| `--ssifcheck <ssif> <base m2ts> <报告> [原SSIF]` | SSIF 3D 叠层结构校验：base 路径（视频/音频/字幕）逐包对拍 188 字节 + ATS 时间轴判据，并检查 base/dependent 交织块交替与块大小；给原 SSIF 时额外把 dependent 视图逐包（含 ATS）对拍。详见 `docs/ssif-validation.md`、`docs/ssif-reinterleave.md` |
| `--ssifrebuild <新base m2ts> <原SSIF> <输出SSIF> <报告> [参考SSIF]` | SSIF 重新交织：用注入后的 base m2ts + 原 SSIF 的 dependent 视图按原 6144 字节块结构重装块（`--inject3d` 的 3D 路径）；给参考 SSIF 时逐字节比对（未注入的原盘重新交织应与原 SSIF 完全相同） |
| `--dtsinfo <文件> <报告>` | DTS / DTS-HD / TrueHD 解析自检（自动识别类型） |
| `--thdinfo <文件> <报告>` | TrueHD / MLP 解析自检（帧数、声道、采样率、位深、时长）；**每个** major sync 都校验 16-bit checksum，并检查全片采样率 / 声道 / 位深 / 每 AU 样本数是否一致（不一致列出分歧点） |
| `--thdverify <m2ts> <PID十六进制> <报告> [源THD]` | **TrueHD 注入后校验闭环**：从 m2ts 抽出该 PID 的 TrueHD 流逐帧校验——PES 结构（`00 00 01 FD` / `0F 81 72` / PTS 步进 75）、每个 major sync 的 16-bit checksum、全片参数一致性、给源 THD 时与源 AU **逐字节比对（数量 + 内容）**、ffprobe 第三方识别；报告给出 PES/AU/major sync 数、CRC 失败数、参数、PTS 范围与步进、ffprobe 结果、结论。退出码 0 = PASS / 1 = FAIL / 2 = 参数或运行错误。`--apply2` 注入 TrueHD 后会自动跑同一条校验（只警告不中止） |
| `--mkac3 <输入THD> <输出AC3> <码率kbps> <报告>` | 从 TrueHD 生成 AC-3 伴轨（ffmpeg 解码 + 编码）；报告给出源/输出时长、帧数、声道、码率、大小。若只需兼容占位，可用 `--mkac3silent`，**不依赖 ffmpeg** |
| `--mkac3silent <输出AC3> <时长毫秒> <码率kbps> <声道数> <报告>` | 直接合成**静音 AC-3 伴轨**（不依赖 ffmpeg）：帧头 CRC 正确、1/2/6 声道、码率 32~640 kbps；内容为纯静音，仅供兼容占位（详见 `docs/silent-ac3.md`） |
| `--sup <作业文件>` | SUP 字幕文件信息（作业文件两行：SUP 路径、报告路径） |
| `--sup-shift <输入SUP> <输出SUP> <偏移毫秒> <报告>` | SUP（PGS）字幕时间轴整体偏移：按显示集整组平移 PTS/DTS（负数 = 提前），整组时间 ≤ 0 的显示集连 PCS/ODS 一起丢弃；写完自检段字节与单调性 |
| `--sup-hdr <输入SUP> <输出SUP> <报告> [--ref-white 203] [--peak 1000] [--bt709]` | 把 SDR 字幕调色板转成 UHD/HDR 用的 **BT.2020 + PQ** 调色板：只改 PDS 段里的 Y/Cr/Cb（alpha / 段结构 / PTS / ODS 原样），写完做字节级结构不变性自检；默认参考白 203 nits、容器峰值 1000 nits，`--bt709` 保持 BT.709 矩阵只做 PQ |
| `--extract <BDMV> <mpls> <PID十六进制> <输出文件> <报告>` | **轨道提取保存**：按播放列表抽一条轨道并保存成标准文件（PGS→`.sup`、AC-3→`.ac3`、E-AC-3→`.eac3`、DTS/DTS-HD→`.dtshd`、TrueHD→`.thd`、LPCM→`.wav`、H.264→`.h264`、HEVC→`.hevc`）；按各 PI 的 in/out 裁剪、PTS 映射到播放列表时间轴；类型自动从 STN/PMT 识别，写完用项目里的解析器回读自检（退出码 0 = 成功） |
| `--extract-pid <m2ts> <PID十六进制> <输出文件> <报告>` | 直接从一条 m2ts 抽整条轨道（类型自动识别：先 PMT，再按首个 PES 载荷嗅探；IG 菜单 / 文字字幕 / MPEG-2 / VC-1 不支持） |
| `--extract-all <BDMV> <mpls> <输出目录> <报告>` | 把该播放列表的全部轨道抽到输出目录，命名 `<mpls>_<pid>_<语言>.<扩展名>`；每个 clip 只扫一遍（多轨同时分流），不支持的流列出后跳过 |
| `--pidscan <m2ts> <报告>` | PID 包数统计 |
| `--refs <BDMV> <报告>` | 引用检查：index 标题 → 影片对象 / BDJO → 播放列表（自动识别 BD-J 盘；MovieObject 里 PlayPL 的立即数与 GPR 数据流都会解析，动态目标单独标注） |
| `--mplsx <mpls> <报告>` | MPLS 扩展段结构 dump：2.1 STN_table_SS（逐 PlayItem 的 PG/IG 项与 3D 标志）、2.2 SubPath（type 8/9 与 clip）、3.5 UHD 静态元数据（HDR 类型 / maxCLL / maxFALL）；无扩展段时明确指出 |
| `--apply2 <作业文件>` | **核心**：单段注入（字幕/音轨/删轨 + 重建 CLPI/MPLS） |
| `--inject3d <作业文件> <报告>` | **3D 一键双路**：2D 路径照旧注入 m2ts；3D 路径不再在 SSIF 上原地插包，而是用"注入后的 base m2ts + 原 SSIF 的 dependent 视图"按原 6144 字节交织块结构**重新交织**（base 视图与 m2ts 逐包一致、dep 视图原样保留），并更新 2D/3D 播放列表与 CLPI |
| `--iso <作业文件>` | ISO 封装（UDF 2.50 + 自动补 CERTIFICATE） |
| `--guibuild <作业文件>` | 界面流程的批量构建 |

版本更新：

| 命令 | 用途 |
|---|---|
| `--check-update [--force]` | 检查 GitHub 最新 Release：API 每次 5 秒超时，失败自动退回 `releases.atom`（免限流）；6 小时内的结果直接复用缓存（不发请求），`--force` 强制刷新。打印当前版本 / 数据来源 / 最新版本 / 资产 / 是否有更新。退出码 0 无更新，1 有更新，3 检查失败（限流 / 网络不可达 / 仓库或资产不存在） |
| `--update [--yes]` | 检查并下载安装（前台显示进度；检查同样优先用 6 小时缓存）：下载校验完成后启动 `%TEMP%` 里的更新器，本进程退出后由更新器替换文件并启动新版本；`--yes` 跳过确认 |
| `--apply-update <zip> <目标目录> [--wait-pid N]` | 内部命令（更新器模式）：等 pid 退出（最多 60 秒）→ 解压到临时子目录 → 备份旧文件 → 替换 → 启动新版本；失败回滚，日志写 `<目标目录>\update.log` |

肉酱盘专用：

| 命令 | 用途 |
|---|---|
| `--plan <mpls> <sup> <报告>` | 分段计划：字幕在播放列表时间轴上的分布，映射到各 clip 的 clip 内时间 |
| `--split <mpls> <sup> <输出目录> <报告>` | 按 clip 拆分字幕，每个 clip 一个 SUP |
| `--injectclips <BDMV> <mpls> <sup> <输出目录> <PID> <报告> [数量] [clip过滤]` | 逐 clip 注入 |
| `--finish <BDMV> <mpls名> <clips逗号列表> <PID> <报告>` | 重建各 clip 的 CLPI，并给每个 PI 追加流 |
| `--mplsall <BDMV> <clips逗号列表> <PID> <报告>` | 全盘一致性：给所有"只引用这批 clip"的播放列表追加流 |

章节标记（PlayListMark）：

| 命令 | 用途 |
|---|---|
| `--marks <mpls> <报告>` | 列出播放列表的章节 / 链接标记（类型、PlayItem、播放列表时间轴时间、时长；末尾附可直接复用的作业文件块） |
| `--marks-set <mpls> <作业文件> <输出mpls> <报告>` | 按作业文件重写 PlayListMark 段：整片时间自动换算到 (PlayItem, PI 内时间)，只改该段与头部地址，写完自检 |
| `--autochapters <m2ts> <clpi目录> <输出作业文件> <报告> [选项]` | **章节自动生成（只检测、不改盘）**：ffmpeg blackdetect / silencedetect（可选 scene）→ 候选章节点，吸附 CLPI EP_map 入口点、去重 + 最小间隔合并，输出预览表（时间 / 来源 / 吸附损失）与 `--marks-set` 兼容的作业文件；`--mpls <mpls>` 时时间换算到真实播放列表时间轴 |
| `--autochapters-apply <mpls> <m2ts> <clpi目录> <报告> [选项]` | 章节自动生成并**直接写回** MPLS：先备份 `<mpls>.bak`，只改 PlayListMark 段，写完用 `--marks` 同路径回读逐条核对时间（失败不留半成品） |

MPLS 级无损裁切（去片头 / 片尾）：

| 命令 | 用途 |
|---|---|
| `--trim <mpls> <clpi目录> <输出mpls> <片头毫秒> <片尾毫秒> <报告>` | 只改 PlayItem 的 in_time/out_time 与 PlayListMark，**不重编码、不动 CLPI/M2TS**（视频/音轨/字幕/3D 一起裁，保留菜单与多音轨）；入点自动吸附 CLPI EP_map 的 IRAP，肉酱盘按播放列表时间轴换算，多角度盘拒绝，写完回读自检（0 = 不裁） |

---

## 二、典型流程

### 1. 单片盘（最常见）

```
# 1) 看一眼盘
BDTool.exe --diag "X:\盘\BDMV" diag.txt

# 2) 准备注入（先把原盘复制到打包目录）
#    作业文件 job.txt：
#      SRC_M2TS=X:\盘\BDMV\STREAM\00001.m2ts
#      DST_M2TS=Y:\build\BDMV\STREAM\00001.m2ts
#      SRC_MPLS=X:\盘\BDMV\PLAYLIST\00001.mpls
#      DST_MPLS=Y:\build\BDMV\PLAYLIST\00001.mpls
#      SRC_CLPI=X:\盘\BDMV\CLIPINF\00001.clpi
#      DST_CLPI=Y:\build\BDMV\CLIPINF\00001.clpi
#      PI=0
#      SUB=12A2|zho|0|C:\subs\中文.sup
#      AUD=1102|zho|0|C:\audio\中文.ac3
BDTool.exe --apply2 job.txt

# 3) 封 ISO
#    作业文件 iso.txt：打包目录、ISO 路径、卷标、日志
BDTool.exe --iso iso.txt

# 4) 对比一下
BDTool.exe --compare "X:\盘\BDMV" "Y:\build\BDMV" cmp.txt
```

### 2. 肉酱盘（正片被切成多段）

```
BDTool.exe --diag   "X:\盘\BDMV" diag.txt
BDTool.exe --plan   "X:\盘\BDMV\PLAYLIST\00001.mpls" "C:\subs\中文.sup" plan.txt
BDTool.exe --split  "X:\盘\BDMV\PLAYLIST\00001.mpls" "C:\subs\中文.sup" Y:\split rep.txt
BDTool.exe --injectclips "X:\盘\BDMV" "X:\盘\BDMV\PLAYLIST\00001.mpls" "C:\subs\中文.sup" Y:\out 12A2 inj.txt
BDTool.exe --finish "Y:\build\BDMV" 00001.mpls "00501,00503,00506" 12A2 fin.txt
BDTool.exe --iso    iso.txt
```

要点：

- 字幕按播放列表时间轴切分，写入各 clip 时用的是 **clip 内绝对 PTS**，所以注入时基准必须传 0（`--injectclips` 已内置）。
- 同一 clip 被多个 PI 引用时只注入一次。
- 其它播放列表若引用了未被注入的 clip，`--mplsall` 会跳过并在报告里说明。

### 3. 3D 盘（SSIF/MVC）——推荐一键双路注入

```
# 1) 确认盘类型与 SSIF 完整
BDTool.exe --diag   "X:\盘\BDMV" diag.txt
BDTool.exe --verify "X:\盘\BDMV" ver.txt

# 2) 一键双路注入（原盘只读，成品写到工作目录；同名文件被覆盖）
#    inject3d.txt：
#      SRC_BDMV=X:\盘\BDMV
#      DST_BDMV=Y:\build\BDMV
#      MPLS=00001.mpls
#      PID=1207
#      SUB=1207|zho|0|C:\subs\中文.sup
#      AUD=1103|zho|0|C:\audio\中文.dtshd
BDTool.exe --inject3d inject3d.txt report.txt

# 3) 校验 / 封 ISO
BDTool.exe --verify "Y:\build\BDMV" ver2.txt
BDTool.exe --iso    iso.txt
```

一键双路做的事：

- 用文件系统判断该 clip 是否有 `STREAM\SSIF\<clip>.ssif`：有则走 2D + 3D 双路，没有则只注入 m2ts；
- **2D 路径**：照旧用 Splicer 往 base m2ts 插包（单时间轴，ATS 连续）；
- **3D 路径**：不在 SSIF 上原地插包（SSIF 是"base / dependent 各自独立 ATS + 6144 字节块交替"结构，
  原地插包会把 base 路径 ATS 改写成伪递增、把字幕包插进 dependent 块——见 `docs/ssif-validation.md`），
  而是用**注入后的 base m2ts + 原 SSIF 的 dependent 视图**按原盘块结构重新交织：base 包用新 m2ts 的包与 ATS、
  dep 包用原 SSIF 的包与 ATS，每包原样搬运；新字幕包只会进 base 块（`docs/ssif-reinterleave.md`）；
- 两条路径使用 **同一个新 PID、同一个基准 PTS**，字幕/音轨时间轴一致；成品写到 `DST_BDMV`；
  注入后重建 CLPI 的 EP_map，并给所有"只引用该 clip"的播放列表追加轨道（3D 的 SubPath 播放列表与 2D 播放列表各一份）；
- 3D 路径写完后自动用 `--ssifcheck` 的全量逻辑复核一遍（base 视图逐包 188 字节 + ATS 时间轴 + 交织块交替），
  结论写进报告；需要 dependent 视图逐包对拍时手动跑 `--ssifcheck <ssif> <m2ts> <报告> <原SSIF>`；
- 全程逐行日志（`[双路] 2D 路径完成 …` / `[双路] 3D 路径完成 …`）与自检结论写进报告。

GUI 里也有同样能力：打开 BDMV 后状态栏显示 `盘类型：3D 盘（检测到 SSIF）`，
工具栏出现 `3D 双路注入` 勾选框，勾选后「开始构建」即走双路注入。

> 旧的两次 `--apply2` 手工流程不再推荐：SSIF 不是单时间轴流，`--apply2` 直接处理 `.ssif` 会破坏 3D 交织结构。
> 需要单独处理 3D 路径时请用 `--ssifrebuild`（先注入 m2ts，再用新 m2ts + 原 SSIF 重新交织）。

实测结论：对未注入的原盘，"新 base m2ts（= 原 m2ts）+ 原 SSIF"重新交织的输出与原 SSIF **逐字节相同**
（28,529,915,904 字节，SHA256 一致），说明"两路源流按 6144 字节块交替"的提取 / 装块逻辑可以完整复现原盘结构。

### 4. TrueHD + AC-3 伴轨（AUDPAIR）

零售蓝光 TrueHD 轨常见"一条 TrueHD + 一条 AC-3 伴轨封装在同一个 PID 上"的结构（PMT 一条
`stream_type 0x83`，PES 子流标记 `0F 81 72` = TrueHD、`0F 81 76` = AC-3）。BDTool 可复刻这种结构：

```
# 1) 生成 AC-3 伴轨（二选一）
#    a) 有 ffmpeg：解码 TrueHD 再编码成真实内容（需要 ffmpeg 在 PATH，如 C:\ffmpeg\bin）
BDTool.exe --mkac3 "X:\audio\日语.thd" "C:\audio\日语_640k.ac3" 640 mkac3.txt
#    b) 只需兼容占位：直接合成静音 AC-3，不依赖 ffmpeg（推荐，见 docs/silent-ac3.md）
#       --mkac3silent <输出AC3> <时长毫秒> <码率kbps> <声道数> <报告>
BDTool.exe --mkac3silent "C:\audio\日语_640k.ac3" 5400000 640 6 silent.txt

# 2) 用 AUDPAIR 把两条流交织进同一个新 PID（作业文件其余字段与普通 --apply2 相同）
#      AUDPAIR=<PID>|<语言>|<延迟ms>|<TrueHD路径>|<AC3路径>
BDTool.exe --apply2 job.txt
```

- **静音伴轨（`--mkac3silent`）**：伴轨只用于兼容老播放机，内容不必与正片一致。直接重复一个
  CRC 正确的静音 AC-3 帧即可（48 kHz 下一帧 1536 样本 = 32 ms，帧字节数 = 码率/250 千字节），
  零进程、零编码损耗；`--mkac3` 则是 ffmpeg 解码 + 编码，保留伴轨内容但依赖 ffmpeg 且二次有损。
  帧结构 / CRC 算法 / 实测验证见 **`docs/silent-ac3.md`**。
- TrueHD 每帧一个 PES、PTS 步进 75 tick（40 样本）；AC-3 每帧一个 PES、PTS 步进 2880 tick（1536 样本 = 32 ms）；
  两条流按 PTS 顺序交错写入同一个 PID。
- PMT 只有一个 0x83 条目，ES_info 11 字节（`05 04 "AC-3"` + Dolby 私有描述符，末字节立体声 0x05 / 多声道 0x0F）；
  MPLS/CLPI 里仍按一条 TrueHD 音轨登记（coding 0x83，fmt 0x31 立体声 / 0x61 多声道），播放器会从同一 PID 解出两条子流。
- 合成数据自检覆盖该结构（`--selftest` 的 H 组）；`AUDPAIR` 与原有 `AUD=` 并存、互不影响。

### 5. 章节标记（PlayListMark）

蓝光播放列表的章节跳转点存在 MPLS 的 PlayListMark 段（`mark_type=1` 章节点 / `0` 链接点）。BDTool 可列出与重写该段，其余字节不动：

```
# 1) 列出 mark（时间 = 播放列表时间轴；末尾附“可直接复制”的作业文件块，时间用 90kHz ticks 保精度）
BDTool.exe --marks "X:\盘\BDMV\PLAYLIST\00001.mpls" marks.txt

# 2) 编辑作业文件后重写（每行一个 mark；type|playitem|time|pid|duration，# 开头是注释）
#      1|0|00:00:00.000|FFFF|0
#      1||00:10:00.000||          ← playitem 留空 = 按整片时间自动推算 PI
BDTool.exe --marks-set "X:\盘\BDMV\PLAYLIST\00001.mpls" job.txt "Y:\build\BDMV\PLAYLIST\00001.mpls" set.txt

# 3) 回读确认
BDTool.exe --marks "Y:\build\BDMV\PLAYLIST\00001.mpls" check.txt
```

- 作业文件里的时间一律是**播放列表时间轴**时间（`HH:MM:SS.mmm` 或 90kHz ticks），
  写入时用 `PlaylistTimeline` 换算成 `(PlayItem 序号, PI 内时间) → mark_time_stamp(45kHz)`；
  playitem 填了只作校验，与自动推算不一致直接报错（退出码 2）。
- 空作业文件 = 清空全部 mark（保留 length=2 / count=0 的空段）；时间超出播放列表总长 → 退出码 2，不产出文件。
- 只重写 PlayListMark 段：其余段与字节原样保留，头部 `PlayListMark_start_address` / `ExtensionData_start_address`
  随段长同步更新；写完自动重读比对全部字段，再做段外逐字节核对。
- 段内顺序强制按 `(PlayItem, 时间)` 升序（输入乱序会自动排序并提示）；pid 留空或写 0 → `0xFFFF`（不指向具体基本流）。

### 6. MPLS 级无损裁切（去片头 / 片尾，`--trim`）

只想删掉片头 logo / 发行商片头 / 片尾字幕时，不必重编码：蓝光播放器按 MPLS 里每个 PlayItem 的
`in_time` / `out_time` 决定从哪一帧起播、播到哪一帧，所以**只改播放列表**就能把视频、音轨、字幕
（3D 盘的 SSIF 双路也一样）一起裁掉，菜单 / 多音轨 / 多字幕 / 3D 结构全部保留：

```
# 裁掉片头 5 分钟、片尾 2 分钟；输出到另一个目录（源盘只读）
BDTool.exe --trim "X:\盘\BDMV\PLAYLIST\00001.mpls" "X:\盘\BDMV\CLIPINF" ^
           "Y:\build\BDMV\PLAYLIST\00001.mpls" 300000 120000 trim.txt

# 回读确认：新总长 / 章节时间
BDTool.exe --marks "Y:\build\BDMV\PLAYLIST\00001.mpls" check.txt
```

- **入点吸附**：`in_time` 必须落在 EP_map 的入口点（IRAP）上，否则起播会花屏/卡顿。工具把目标入点
  吸附到 EP_map 里"不大于目标值的最近一个入口点"，报告给出吸附前后的时间与损失；找不到入口点
  直接报错并列出候选（**不猜一个时间点写进去**）。EP_map 的 PTS 按 512 tick 量化，
  所以入点精度是 5.69 ms、并可能比请求早最多一个关键帧间隔。
- **肉酱盘**：按播放列表时间轴换算，片头/片尾可以裁进第几个 PlayItem 就裁进第几个；
  被整段裁掉的 PI 从 PlayList 段删除，边界 PI 的 in/out 按剩余区间改；新首 PI 原来是
  `connection_condition=5/6`（与前一 PI 无缝连接）时归一为 1。
- **章节标记**：裁切区外的 mark 删除、保留区内的整体前移（`mark_time_stamp` 是 clip 内 PTS，不改写），
  PI 序号同步重编号；报告逐条列出"保留 / 删除原因 / 旧→新播放列表时间"。
- **结构保护**：多角度盘直接拒绝；含 SubPath 或按 PlayItem 编号组织的扩展块（3D 的 2.1/2.2、
  UHD 的 1.1/3.1 等）时，只允许在边界 PI 内部裁切（不删 PI），此时 SubPath/扩展段逐字节不变；
  只有 3.5（HDR 静态元数据，与 PI 序号无关）允许随 PI 删除原样保留。
- **自检**：写完先写到临时文件 → 重读核对 PI 数量与 in/out、时间轴总长、mark 字段、SubPath 与
  扩展段字节、头部地址，任一项不过即删除临时文件、不落成品（退出码 2）。

### 7. 章节自动生成（黑场 / 静音 → 章节，`--autochapters` / `--autochapters-apply`）

自制盘、合并盘、裁切后的盘往往没有章节；零售盘也可以用它检查"章节是否卡在剧情点上"。
工具用 ffmpeg 扫黑场（`blackdetect`）与静音（`silencedetect`，可选镜头切换 `scene`），
把候选点吸附到 CLPI EP_map 的入口点后写成 MPLS 的 PlayListMark：

```
# 1) 只生成：输出预览表 + 与 --marks-set 兼容的作业文件（不改盘）
#    真实播放列表时间轴需要 --mpls（时间会换算成播放列表时间，并带 PI 序号）
BDTool.exe --autochapters "X:\盘\BDMV\STREAM\00006.m2ts" "X:\盘\BDMV\CLIPINF" ^
           auto_job.txt auto_report.txt --mpls "X:\盘\BDMV\PLAYLIST\00001.mpls"

# 2) 写回副本（源盘只读）：先 --marks-set 写副本，或直接 --autochapters-apply 写就地副本
BDTool.exe --autochapters-apply "Y:\build\BDMV\PLAYLIST\00001.mpls" ^
           "X:\盘\BDMV\STREAM\00006.m2ts" "X:\盘\BDMV\CLIPINF" auto_apply.txt

# 3) 回读确认
BDTool.exe --marks "Y:\build\BDMV\PLAYLIST\00001.mpls" check.txt
```

- **检测与候选**：黑场取 `black_end`（画面恢复处）；黑场结束与紧随其后（≤2 s）的静音结束配对，
  置信度最高；未配对的黑场也作为候选；只有静音时默认要求静音 ≥2 s（`--silence-only-min`，短对话间隙
  不算场景边界）；`--scene` 可额外用镜头切换补候选（离已有候选 <0.75 s 的自动去重）。
- **吸附 EP_map**：每个候选吸附到最近入口点（等距取较早），超过 `--snap-max`（默认 2 s）时退而取
  前一个入口点（`--snap-fallback` 默认 10 s 内）；附近没有入口点的候选直接丢弃并在报告列出，
  **不把未对齐关键帧的时间写进 MPLS**。报告逐条给出吸附损失（毫秒）。
- **最小间隔与首章**：首章固定 00:00:00（`--first-offset` 可整体后移，跳片头用），相邻章节默认
  ≥60 s（`--min-gap`），太近的按置信度合并；吸附到同一入口点的去重。输出预览表（时间 / 来源 / 吸附损失）
  与被丢弃候选的原因。
- **两种写回**：`--autochapters` 只写作业文件（与 `--marks-set` 的 `type|playitem|time|pid|duration` 兼容）；
  `--autochapters-apply` 先备份 `<mpls>.bak`（已存在则 `.bak2`…），`PlaylistMarks.Write` 写完做段外
  逐字节自检，再按 `--marks` 语义回读每条时间与生成计划逐条比对，失败不落成品。
- **与 `--trim` 协同**：裁切后的播放列表 in_time 变晚；给 `--mpls` / `--autochapters-apply` 时会自动
  丢弃 PI 入点之前的候选，首章仍从新 00:00:00 开始，其余章节时间按新时间轴换算。
- 大文件实测速度：1h49m / 24 GB 的 1080p 正片，黑场扫描约 3–4 分钟、静音扫描约 1.5 分钟
  （CPU 解码约 40× 实时）；只写 mark 段，不重编码、不动 M2TS/CLPI。
- 已知限制见"五、已知限制"。

### 8. 字幕时间轴整体偏移（SUP / PGS）

字幕与画面差半秒到几秒时，用 `--sup-shift` 把整份 SUP 的所有时间戳整体前移 / 后移，不必重新做字幕：

```
# 字幕整体延后 1.5 秒（正数 = 延后，负数 = 提前）
BDTool.exe --sup-shift "C:\subs\中文.sup" "C:\subs\中文_shift.sup" +1500 shift.txt

# 字幕整体提前 3 秒；平移后落到时间 0 之前的显示集会被整组丢弃
BDTool.exe --sup-shift "C:\subs\中文.sup" "C:\subs\中文_shift.sup" -3000 shift.txt

# 用现有命令回读，确认输出能被正常解析（分辨率 / 帧率 / 段数 / 时长）
BDTool.exe --sup sup_job.txt
```

- **按“显示集”整组处理，不按单段处理**：显示集以 PCS（0x16）开头、END（0x80）结尾，中间是 WDS（0x17）/ PDS（0x14）/ ODS（0x15）。
  平移后整组时间戳（含组内非 0 的 DTS）只要有一项 ≤ 0，就连 PCS 带 ODS 整组丢弃——只丢 PCS 留 ODS 会让解码器保留上一状态、后续显示集错乱。
- PTS 是每段必填时间戳，全部平移；DTS=0 视为“该段没有单独 DTS”（PDS / END 常见），保持 0 不参与平移，
  非 0 的 DTS 与 PTS 同步平移，组内解码 / 显示相对时序不变。
- 段字节（`[type][size][data]`，即 `PgsReader` 的粒度）原样保留；输出按显示集首段 PTS 升序（稳定排序，组内顺序不变）。
- 写完立刻回读自检：段数守恒、每段字节与源逐字节相同、PTS 单调；偏移 0 时还校验整文件与输入逐字节相同（MD5 一致）。
- 偏移量非数字 / 输入文件不存在 / 输出路径与输入相同 → 退出码 2，且不产出输出文件（先写临时文件，自检通过才改名）。
- 合成数据自检覆盖该能力（`--selftest` 的 I 组）。

### 9. UHD 字幕 HDR 调色板转换（`--sup-hdr`）

UHD HDR 盘（HDR10）的字幕调色板要按 **BT.2020 + PQ（SMPTE ST 2084）** 编码，参考白约 203 nits；
把 SDR（BT.709/601）字幕直接塞进 UHD 盘，播放机按 PQ 解读后字幕会偏暗/偏色。`--sup-hdr` 只重写
PDS 段里的 Y/Cr/Cb，位图、alpha、PTS/DTS、ODS 与段结构全部原样保留：

```
# 默认：参考白 203 nits、容器峰值 1000 nits、BT.2020 原色矩阵
BDTool.exe --sup-hdr "C:\subs\中文.sup" "C:\subs\中文_hdr.sup" hdr.txt

# 可选参数：改参考白 / 峰值；--bt709 = 不做原色矩阵转换、只做 PQ
BDTool.exe --sup-hdr in.sup out.sup hdr.txt --ref-white 203 --peak 1000 --bt709
```

转换数学（与 SubtitleEdit 的 `BluRaySupPalette.Rgb2YCbCrHdr / PqEncode` 一致，Apache-2.0）：

1. 受限范围 YCbCr → R'G'B'（0..1）。源矩阵按 SubtitleEdit 规则判定：PCS 高度 < 720 用 BT.601，否则 BT.709；
2. `linear = R'^gamma`（BT.1886 近似，默认 2.4）；
3. BT.709 原色 → BT.2020 原色（0.6274/0.3293/0.0433 …），乘参考白 nits；
4. 每个分量做 PQ 逆 EOTF（`m1=2610/16384`、`m2=2523/32`、`c1=3424/4096`、`c2=2413/128`、`c3=2392/128`），
   再按 BT.2020 NCL 矩阵得到 YCbCr（0.2627/0.6780/0.0593，Cb/1.8814、Cr/1.4746）；
5. `Y = 16 + y*219`、`Cb/Cr = 128 + c*224` 量化；线性光超过 `--peak` 的部分限幅并计数。
   `--bt709` 时保持 BT.709 矩阵（0.2126/0.7152/0.0722，Cb/1.8556、Cr/1.5748），只把输出换成 PQ。

- 透明项（索引 `0xFF` 或 `T < 14`）原样保留；同一 epoch 内多次 PDS 全部转换，同一索引在不同 PDS 里颜色不同也各自转换。
- 写完做**字节级结构不变性自检**：文件长度、段数、段头（PTS/DTS/type/len）、ODS 字节、alpha/索引/T 必须一致，
  只允许非透明项的 Y/Cr/Cb 变化；报告给出调色板项数 / 转换数 / 限幅数、白点与转换后 Y 分布。
- 实测：1080p 中文 SUP（1,165 显示集 / 834 PDS / 123,992 项）→ 转换 118,010 项、0 限幅；ODS 载荷
  20,552,326 字节逐字节相同、调色板以外变化 0 字节。零售 UHD「魔女宅急便」日文字幕白色 Y=136（0x88，≈148 nits）；
  203 nits 默认输出 Y=143（0x8F，≈201 nits），`--ref-white 150` 时输出 Y=136 与零售盘白点一致。
- 自检覆盖：`--selftest` 的 Q 组（Q1 PQ 白点 / Q2 往返色差 / Q3 透明项不变 / Q4 灰阶单调 / Q5 限幅）。

### 10. 版本检测 / 在线更新

```
# 只查（不下载、不碰安装目录）：退出码 0 无更新 / 1 有更新 / 3 检查失败
BDTool.exe --check-update --lang en

# 强制刷新（忽略 6 小时缓存）
BDTool.exe --check-update --force

# 检查 + 下载安装（前台显示进度；--yes 跳过确认）
BDTool.exe --update --yes
```

**数据来源（API → Atom 兜底）**

1. 优先查 GitHub REST API：`GET https://api.github.com/repos/694185819/BDTool/releases/latest`，
   取 `tag_name` 与 `assets[]` 里第一个 `*-win-x64.zip`（含 GitHub 的 `digest`，可做 sha256 校验）。
2. API 失败（403/429 限流、超时、网络错误、内容无法解析）→ **自动退回免限流的
   `https://github.com/694185819/BDTool/releases.atom`**：取最新 `<entry>`，`<title>` 是 tag，
   并优先用 `<link rel="alternate" href=".../releases/tag/<tag>">` 里的 tag 再确认一次；
   资产名按约定推导 `BDTool-<tag>-win-x64.zip`，下载地址
   `https://github.com/694185819/BDTool/releases/download/<tag>/BDTool-<tag>-win-x64.zip`。
3. 报告 / 日志标明来源：`来源：GitHub API` / `来源：Atom（API 限流兜底）` / `来源：缓存（Xs 前）`。
   Atom 没有 digest，下载时跳过 sha256，但仍校验 HTTP 状态、Content-Length / 实际长度、zip 结构与包内 `BDTool.exe`。

**结果缓存（6 小时）**

- 最近一次**成功**检查的结果（时间、最新版本、来源、资产名 / 地址 / 大小 / digest、Release 说明）写进
  `%APPDATA%\BDTool\settings.txt`（沿用原有的 `ReadSetting/WriteSetting` 键值机制，不影响其它设置）。
- 距上次检查**不足 6 小时**直接用缓存、**不发网络请求**（命令行与 GUI 启动自动检查都走缓存）；
  `--check-update --force` 或 GUI 手动点「检查更新」强制刷新。失败（限流 / 断网）不写缓存，
  以免把一次失败当成“刚检查过”。
- 缓存里只存“最新版本是什么”，是否有更新按**当前程序版本**重新计算（程序刚更新过也不会误报）。

**失败分类（命令行退出码 3；GUI 状态栏非阻塞提示）**

| 分类 | 判定 | GUI 提示 |
|---|---|---|
| 限流 | API 403 / 429（`X-RateLimit-Remaining: 0` / `Retry-After`）、或 Atom 也 403/429 | 更新检查失败（限流）：6 小时后再试，或设置 `BDTOOL_GITHUB_TOKEN` 提高额度 |
| 网络不可达 | 超时、DNS、连接失败、SSL、5xx 等 | 更新检查失败（网络不可达）：请检查网络连接后重试 |
| 仓库/资产不存在 | 404 / 410、返回内容无法解析 | 更新检查失败（仓库/资产不存在）：请确认仓库与 Release 资产是否存在 |

**GUI**：启动 3 秒后在后台检查一次（不阻塞界面；允许用 6 小时缓存，避免每次启动都请求）；有新版时工具栏右侧
显示高亮按钮「有新版本 vX.Y.Z」，点击弹出对话框：当前版本 / 最新版本、Release 说明前 20 行、「下载并更新」
「稍后」「跳过此版本」。下载时状态栏与进度条显示百分比；下载校验完成后再确认一次才退出安装。
自动检查失败不再只写日志：每次启动会在状态栏**提示一次**分类后的原因与建议（非阻塞、不弹窗）。

**更新过程（关键：更新器自举）**

1. 主进程把**自身**复制到 `%TEMP%\BDTool_update\updater_<pid>_<时间>\`（单文件发布只复制 exe；
   框架依赖复制 exe + `BDTool.dll` + `BDTool.deps.json` + `BDTool.runtimeconfig.json`）。
2. 主进程用 `--apply-update <zip> <安装目录> --wait-pid <自己的 pid>` 启动该副本，然后退出。
   更新器不在安装目录里，旧 `BDTool.exe` / `BDTool.dll` 才能被替换。
3. 更新器等待主进程退出（最多 60 秒；超时不动任何文件），然后：
   校验 zip（含 `BDTool.exe`）→ 检查目标目录可写 / 剩余空间 → 解压到 `<安装目录>\.update_tmp`
   → 把安装目录里的**旧版顶层文件**移到 `.update_backup`（`settings.txt`、`*.log` 保留；子目录不碰）
   → 新文件移入 → 确认 `BDTool.exe` 就位 → 启动新版本 → 删除临时目录 / 备份 / 更新器副本。
4. 任一步失败：新文件撤掉、旧文件从 `.update_backup` 原样搬回（回滚），全过程写 `<安装目录>\update.log`。

**安全策略**

- 下载到 `%TEMP%\BDTool_update\`，先写 `.part`；校验 Content-Length、GitHub Release 的 `digest`
  （`sha256:...`，没有就跳过：Atom 兜底路径没有 digest）、zip 能打开且内含 `BDTool.exe`，全部通过才改名为正式文件。
- 网络抖动自动重试（最多 3 次）；检查超时**每次请求** 5 秒（API 失败后再用 5 秒尝试 Atom，最坏约 10 秒），
  下载单次超时 30 分钟。
- 目标目录不可写 / 磁盘空间不足 / 压缩包损坏 / 更新器直接在目标目录内运行 → 只报错并退出，
  旧版本一个字节都不动。
- 更新器副本完成后自清理 `%TEMP%` 目录；`%TEMP%` 里超过 1 小时的旧副本会在下次更新时清掉。

**设置（`%APPDATA%\BDTool\settings.txt`）**

- `AutoCheckUpdate=0`：关闭启动时自动检查（手动点「检查更新」仍可用）。
- `SkipVersion=vX.Y.Z`：跳过该版本，下次启动不再提示（点「跳过此版本」自动写入）。
- `UpdatePreserve=foo.txt;bar.dat`：额外要保留、不当作旧版本删除的文件名（分号或逗号分隔，可选）。
- 检查结果缓存的键（`UpdateCheckTime` / `UpdateCheckTag` / `UpdateCheckVersion` / `UpdateCheckSource` 等）
  由程序自动维护，一般不用手改；想强制刷新用 `--check-update --force`（删掉这些键效果相同）。
- 可选环境变量 `BDTOOL_GITHUB_TOKEN` / `GITHUB_TOKEN` / `GH_TOKEN`：GitHub API 未认证只有
  60 次/小时/IP，带 token 时额度更高并保留 `digest` 摘要校验；不设也能用 Atom 兜底，只是没有 sha256。

**安装目录建议**：更新只删除目标目录的**顶层旧文件**（子目录保留不碰），但顶层无关文件会被当作旧版本文件替换掉，
所以请把 BDTool 装在独立目录（默认 `C:\BDTool`），不要把别的程序 / 素材直接堆在它的顶层。

### 11. 盘结构检查（`--refs`）与 3D 扩展诊断（`--mplsx`）

```
BDTool.exe --refs "X:\盘\BDMV" refs.txt     # index 标题 → 影片对象/BDJO → 播放列表
BDTool.exe --mplsx "X:\盘\BDMV\PLAYLIST\00002.mpls" mplsx.txt   # 扩展段结构 dump
```

`--refs` 按 libbluray 的 `index.bdmv` / `MovieObject.bdmv` / `BDJO` 布局解析：

- `index.bdmv`：FirstPlayback / TopMenu / 每个标题的 `object_type`（**1=HDMV、2=BD-J**）、
  HDMV 的影片对象号 `id_ref` 或 BD-J 的 BDJO 名字；
- `MovieObject.bdmv`：逐对象、逐命令解析 `PlayPL / PlayPL_PI / PlayPL_PM / LinkPI`，
  playlist 号取命令 `dst`（32 位）；对 `dst` 是 GPR 的情况做静态数据流求值（MOVE/ADD/SUB…），
  运行期才能确定的单独标“动态”；标题的播放列表按 `JumpObject/CallObject/JumpTitle/CallTitle` 求可达；
- **BD-J 盘**：index 中存在 `object_type=2` 的标题，或 `BDMV/BDJO`、`BDMV/JAR` 有内容时识别为 BD-J，
  报告会明确写“引用关系来自 BDJO 的 accessible_playlists（以及 JAR 内 Java 应用），不在 MovieObject”，
  并区分 `access_to_all_flag=1`（Java 可访问全部播放列表，静态不可枚举）与显式列出两种形态——
  不会再把 BD-J 盘的播放列表误报成“未被任何影片对象引用”。

`--mplsx` 只读 dump MPLS 的扩展数据段（`extension_data_start_address` 指向的块表）：

- `2.1 STN_table_SS`：逐 PlayItem 的表长、主视频（MVC 依赖视图）项、PG 项数/标志
  （`is_SS_PG / is_top_AS / is_bottom_AS / offset_sequence_id`）、IG 项（3D 菜单左右眼）、尾部对齐；
- `2.2 SubPath entries extension`：子路径 type 与 SubPlayItem 的 clip；
- `3.5 Static metadata`：UHD 的 HDR 类型与 maxCLL / maxFALL；
- 无扩展段时直接报“无 ExtensionData”，不会把非 3D 播放列表当成 3D。

> 写入侧的安全边界（见下面「已知限制」）：3D 播放列表追加字幕时会同步 2.1 的 PG 数组；
> 若 2.1 形态无法按已知布局完整解析，`--apply2` / `--inject3d` 的字幕注入会明确**拒绝**而不是写出可能损坏的盘。

---

### 12. 轨道提取保存（`--extract` / `--extract-pid` / `--extract-all`）

把盘上的轨道抽成标准文件（源盘只读、全程流式处理，不整读大文件）：

```
# 按播放列表抽一条（自动按各 PI 的 in/out 裁剪，PTS 映射到播放列表时间轴）
BDTool.exe --extract "X:\盘\BDMV" 00001.mpls 1200 "C:\out\00001_1200_jpn.sup" extract.txt

# 直接从一条 m2ts 抽整条（类型自动识别：先 PMT，再按首个 PES 载荷嗅探）
BDTool.exe --extract-pid "X:\盘\BDMV\STREAM\00001.m2ts" 1100 "C:\out\main.ac3" ac3.txt

# 把播放列表的全部轨道抽到一个目录（命名 <mpls>_<pid>_<语言>.<扩展名>；每个 clip 只扫一遍）
BDTool.exe --extract-all "X:\盘\BDMV" 00001.mpls "C:\out\tracks" all.txt
```

输出格式：PGS → `.sup`（PG + PTS + DTS + 段，能被 `--sup` / `SupFile` / `PgsReader` 解析）；
AC-3 → `.ac3`、E-AC-3 → `.eac3`（裸 ES）；DTS / DTS-HD MA → `.dtshd`
（`DTSHDHDR` 140 字节 + `STRMDATA` + `NAVI-TBL`，能被 `--dtsinfo` / `DtsFile` 解析）；
TrueHD / MLP → `.thd`（裸 AU 流；同一 PID 的 AC-3 伴轨 `0F 81 76` 自动剔除）；
LPCM → `.wav`（正确的 WAV 头、大端转小端、Blu-ray 声道顺序还原成 WAV 顺序）；
H.264 / HEVC → `.h264` / `.hevc`（Annex-B 裸 ES）。

写完会用项目里的解析器回读自检（帧数 / AU 数 / 显示集数 / 时长 / major sync CRC 等），报告给出
字节数、时长与回读结论；跨边界被裁到一半的 PGS 显示集会补完或整组丢弃，不会写出半截字幕。
GUI 里选中轨道后点「提取选中轨道…」等价于 `--extract`（默认文件名 `<播放列表>_<PID>_<语言>.<扩展名>`，
进度显示在状态栏进度条）。

---

## 三、作业文件格式

`--apply2`：

```
SRC_M2TS=   源 m2ts（3D 时指向 .ssif）
DST_M2TS=   输出 m2ts
SRC_MPLS=   源播放列表
DST_MPLS=   输出播放列表
SRC_CLPI=   源 CLPI
DST_CLPI=   输出 CLPI
PI=         PlayItem 序号（0 基，默认 0）
REMOVE=     要删除的 PID，逗号分隔十六进制（可选）
SUB=        PID|语言|延迟ms|字幕文件路径     （可多行）
AUD=        PID|语言|延迟ms|音轨文件路径     （可多行）
AUDPAIR=    PID|语言|延迟ms|TrueHD路径|AC3路径（可多行；两条流交织进同一个 PID）
REPORT=     报告文件路径（默认 apply2.txt）
OVERWRITE=  1 允许覆盖已存在的输出文件（默认禁止：输出已存在时预检中止，退出码 2）
```

`--iso`：第一行源目录、第二行 ISO 路径、第三行卷标、第四行日志路径。

`--inject3d`（KEY=value，可多行 SUB/AUD/AUDPAIR；PID 省略或写 0 表示用 `PID=` 的值）：

```
SRC_BDMV=   源盘 BDMV 目录（只读）
DST_BDMV=   工作 BDMV 目录（成品写这里，同名文件被覆盖）
MPLS=       播放列表文件名，如 00001.mpls
PID=        默认新 PID（十六进制）
SUB=        PID|语言|延迟ms|字幕文件路径     （可多行）
AUD=        PID|语言|延迟ms|音轨文件路径     （可多行）
AUDPAIR=    PID|语言|延迟ms|TrueHD路径|AC3路径（可多行；PID 省略或写 0 表示用 PID= 的值）
REMOVE=     要删除的既有 PID，逗号分隔十六进制（可选）
```

`--marks-set`（每行一个 mark，`|` 分隔、`#` 开头或行尾为注释；pid / duration 可留空）：

```
type|playitem|time|pid|duration
  type      1 = 章节点（chapter），0 = 链接点（link point）
  playitem  PlayItem 序号（0 基）；留空 = 按时间自动推算，填了则用于校验（不一致报错，退出码 2）
  time      播放列表时间轴时间：HH:MM:SS.mmm 或 90kHz ticks
  pid       entry_ES_PID，十六进制（可空；留空或写 0 → FFFF，表示不指向具体基本流）
  duration  mark duration，90kHz ticks（可空 → 0；MPLS 原生 45kHz 已 ×2）
```

---

## 四、支持格式

| 类型 | 支持 |
|---|---|
| 视频 | H.264 / HEVC（含 UHD HDR10、杜比视界增强层仅透传） |
| 音轨注入 | AC-3 / E-AC-3 / DTS / DTS-HD MA（`.dtshd` 容器自动剥头） / TrueHD（`.thd` `.truehd` `.mlp`） / TrueHD + AC-3 伴轨（`AUDPAIR`，同一 PID 双子流） |
| 字幕注入 | SUP（PGS） |
| 轨道提取保存 | PGS → `.sup`；AC-3 → `.ac3`；E-AC-3 → `.eac3`；DTS / DTS-HD HRA / MA → `.dtshd`（DTSHDHDR + STRMDATA + NAVI-TBL）；TrueHD / MLP → `.thd`；LPCM → `.wav`；H.264 → `.h264`；HEVC → `.hevc`（裸 Annex-B ES）。`--extract` 按播放列表 PI 的 in/out 裁剪，PTS 映射到播放列表时间轴；写完回读自检 |
| 字幕 HDR 调色板 | `--sup-hdr`：SDR（BT.709/601）→ BT.2020 + PQ（只改 PDS 的 Y/Cr/Cb，参考白默认 203 nits；见“典型流程 §7”） |
| 字幕转换 | 通过 `C:\BDTool\sub2sup`（需 `PYTHONPATH=src`） |
| 3D | SSIF（MVC）可注入：2D 路径注入 m2ts，3D 路径用"新 m2ts + 原 dependent 视图"重新交织 SSIF（同一组新 PID；base 视图与 m2ts 逐包一致、dep 视图原样保留） |

语言代码必须是 3 位 ISO 639-2（如 `zho`/`jpn`/`eng`），否则写入时回落为 `und`。

---

## 五、已知限制

```
· 3D 盘的 MVC 交织器不重建：可以往 SSIF 注入字幕/音轨，但不能改视频
· 3D 路径的 SSIF 重新交织依赖"原盘是两路源流按 6144 字节块交替"的结构：块边界由"视图相关 PID 的切换点 +
  32 条记录（6144 字节）对齐"推断；若原盘交织单位不是 6144 字节、或出现"整块只有系统包"的极端结构，
  报告会给出告警（块长非 32 倍数 / 交替被打断），此时建议只注入 2D 路径
· 注入后 base 块预算按包数比例缩放（相对原盘块边界最多平移约 0.1%，块上限 / 交替 / 6144 对齐都保持）；
  未注入时重新交织与原盘 SSIF 逐字节相同
· 注入后新 SSIF 的最后一个 extent 允许是部分交织单位（base m2ts 包数不一定是 32 的倍数），不影响解复用
· 3D 的 MPLS 扩展数据：2.1（STN_table_SS）在给 PG 计数 +1 时会同步插入 PG 项并修正表长/32 位对齐/
  扩展块长度/块地址/ext_pos；2.2 与 3.5 原样保留。若 2.1 的形态无法按已知布局完整解析（IG 段/尾部对齐/
  计数与基础 STN 不一致），追加字幕会被拒绝并提示用 --inject3d；含 2.1 的播放列表删除主视频/字幕/菜单/DV
  同样拒绝（只允许删音轨类）。含 PiP 字幕（number_of_PiP_PG_textST_stream_entries_plus>0）的 STN 追加/删除一律拒绝
· 章节标记（--marks-set）只重写 PlayListMark 段，不检查 / 重建菜单（IG）或 MovieObject 里对章节序号的引用
· MPLS 级无损裁切（--trim）只改播放列表：不重建 CLPI / EP_map / M2TS，入点吸附使用 CLPI EP_map 里
  按 512 tick（5.69 ms）量化的入口点，实际入点可能比请求早最多一个关键帧间隔（报告给出吸附损失）；
  目标入点之前没有任何 EP_map 入口点时直接报错，不会猜时间点
· --trim 拒绝多角度盘；含 SubPath 或按 PlayItem 编号组织的扩展块（3D 的 2.1/2.2、PiP 的 1.1、3.1 等）
  的播放列表只允许在边界 PI 内部裁切（不删 PI，SubPath/扩展段逐字节不变）；只有 3.5（与 PI 序号无关）
  允许随被裁掉的 PI 原样保留。SubPlayItem 同步的 PI 被裁掉时拒绝（不猜 SubPath 语义）
· --trim 裁掉整个 PI 时会对 SubPath 的 sync_PlayItem_id 重编号并把新首 PI 的 connection_condition
  5/6 归一为 1；菜单/播放器里"按章节序号""按 mark 序号"的引用（index.bdmv / MovieObject / IG 菜单）
  不检查也不重写，裁切后章节序号会前移，需要人工复核
· 章节自动生成（--autochapters / --autochapters-apply）是启发式检测，不是"理解剧情"：黑场/静音只能
  覆盖一部分场景边界（实测 1h49m 动画电影 20 个零售章节里 8 个落在 15 s 内），静音密集的对话/动作片
  会多出候选；请先看预览表（时间 / 来源 / 吸附损失）再用 --silence-only-min / --min-gap / --scene 收紧，
  确认后再 --marks-set / --autochapters-apply 写回
· 自动章节的时间换算：给 --mpls（或 --autochapters-apply 的位置参数）才用真实播放列表时间轴；只给
  m2ts + CLPI 时作业文件以该 clip 首个 EP_map 入口点为 0 点，只有"单 PI 正片且 in_time 正好等于该入口点"
  才能直接 --marks-set
· 肉酱盘 / 多 PI 播放列表：只对引用了该 m2ts 的 PlayItem 生成章节，其余片段没有自动章节（报告会警告）；
  多角度 PlayItem 直接拒绝。章节吸附到 EP_map 入口点有 512 tick（5.69 ms）量化误差，报告里的"吸附损失"
  相对检测到的时间（ffmpeg -copyts 的帧时间戳，通常 <100 ms）
· 自动章节只改 PlayListMark 段：不重建 / 不检查菜单（IG）、MovieObject、index 里对章节序号或标题的引用
· 检测耗时按解码速度算（1080p h264 约 40× 实时，UHD / HEVC 更慢）；--autochapters-apply 每次都会重新检测，
  批量盘建议先 --autochapters 出作业文件、人工调好后再 --marks-set
· 肉酱盘多入口：每个入口播放列表需要各自切分一次（--mplsall 只处理"纯引用已注入 clip"的列表）
· DTS-HD MA 注入已验证无损，但只支持带核心帧的 MA 流
· 杜比视界增强层（0x1015）只透传，不解析
· 菜单（IG）修改能力已移除
· 轨道提取保存（--extract / --extract-pid / --extract-all）只做解复用、不解密：AACS / BD+ / 总线加密盘
  需要先用其它工具解密后再抽；BD-J 盘可以抽（播放列表里登记的轨道都能取），但 BD-J 的菜单/JAR 不处理
· 轨道提取不支持 IG 菜单（0x91）、文字字幕（0x92）、MPEG-2 / VC-1 视频、MVC 依赖视点之外的其它视频编码；
  --extract-all 会把不支持的流列出来并跳过（有跳过项时退出码 2）
· 视频提取只产出 Annex-B 裸 ES（.h264 / .hevc），不含 SPS/PPS 之外的容器信息；播放列表跨 PI 拼接时
  各 PI 的 PES 载荷直接串接，PTS 不写进裸流（需要按帧时间轴时请用 --epscan / ffprobe 另算）
· 音轨提取的 .dtshd 容器头为最小合法形态（DTSHDHDR 140 字节 + STRMDATA + 空 NAVI-TBL）；
  依赖完整 DTS-HD 头字段（如 CORE 采样率/码率、AUPR-HDR 原始样本数）的第三方工具可能读不到这些可选信息
· 字幕时间范围裁剪以 PCS 的 PTS 判定显示集是否保留；跨 PI out 点最多向后补 1 秒，保证跨边界的
  显示集能完整收尾（不会写出只有 PCS/ODS 没有 END 的半截字幕）
· SUP 时间轴偏移（--sup-shift）只整体平移 PTS/DTS：不做画面内容对位检查，也不改变显示集内部的原始相对时序；
  平移后整组 ≤ 0 的显示集是整组丢弃（不保留半个显示集）
· SUP HDR 调色板（--sup-hdr）只换调色板颜色、不改位图：与 SubtitleEdit 一致，alpha 不做线性光补偿
  （半透明 AA 边缘在 PQ 域混合会比线性光略亮）；参考白/峰值是作者参数（零售 UHD 盘实测有 ~150 nits 量级
  的参考白，需要对齐特定盘时用 --ref-white）；源矩阵按 PCS 高度推断（<720 用 BT.601），没有 PCS 时按 BT.709
· 在线更新只替换安装目录的顶层文件：用户自己放进去的子目录（tools/ 等）不删除，但顶层无关文件会被当作旧版本文件替换
· v0.4.2 及更早 Release 的二进制是版本注入加入前构建的，程序集版本仍是 0.2.0；v0.4.3 起版本号与 tag 一致
· 自动更新需要 GitHub Release 提供 `*-win-x64.zip` 资产；没有该资产的 Release 只能手动下载
· GitHub API 未认证限流 60 次/小时/IP；撞限流时检查失败（GUI 静默、命令行退出码 3），可设置 token 环境变量提高额度
```

---

## 六、源码结构

```
src/Engine/
  M2tsSplicer.cs    轨道注入核心（逐 192 字节复制 + 插入 + PMT 维护；AUDPAIR 双子流交织）
  TrueHdFile.cs     TrueHD / MLP 解析（流式帧表 + 每个 major sync 的 16-bit checksum + 参数一致性）
  TrueHdVerify.cs   注入后 TrueHD 闭环校验（PES 结构 / CRC / AU 逐字节 / PTS 步进 / ffprobe）
  DtsFile.cs        DTS / DTS-HD MA 解析（流式，AU 模型）
  Ac3File.cs        AC-3（整读 / 流式解析）
  Eac3File.cs       E-AC-3
  FfmpegTool.cs     ffmpeg / ffprobe 定位与调用（--mkac3 用）
  Ac3Creator.cs     --mkac3：TrueHD → AC-3 伴轨 + 报告校验
  SilentAc3.cs      --mkac3silent：免 ffmpeg 的静音 AC-3 合成（帧头 BSI / 双 CRC / 回读自检）
  PgsReader.cs      SUP 解析
  TrackExtractor.cs 轨道提取保存（--extract / --extract-pid / --extract-all、GUI「提取选中轨道」）：
                    流式 192 字节记录 → 按 PID 重组 PES → 字幕/音轨/视频分流成标准文件；
                    PGS→SUP、DTS-HD→DTSHDHDR 容器、TrueHD 剔除 AC-3 伴轨、LPCM→WAV 声道/字节序还原；
                    按 PES PTS 裁剪、播放列表 PI in/out 与时间轴映射、写后解析器回读自检
  SupFile.cs        SUP 信息
  SupShift.cs       SUP 时间轴整体偏移（按 PCS…END 切显示集、整组平移/丢弃、回读自检）
  PgsHdrPalette.cs  --sup-hdr：SDR 调色板 → BT.2020 + PQ（ST 2084）调色板，只改 PDS 的 Y/Cr/Cb；
                    参考白/峰值限幅、透明项保留、写完字节级结构不变性自检
  EpScan.cs         EP_map 扫描（H.264 + HEVC，跨包 AU 状态机）
  ClpiRebuild.cs    CLPI 重建
  ClpiAdjust.cs     CLPI 微调
  MplsParser.cs     播放列表解析
  MplsExtensions.cs MPLS 扩展段（ExtensionData）解析/重写 + 基础 PlayItem 只读布局
  StnTableSs.cs     STN_table_SS（2.1）解析 / 追加 PG 项 / 32 位对齐与表长修正
  MplsExtDump.cs    --mplsx：2.1 / 2.2 / 3.5 扩展块结构 dump
  NavParser.cs      index.bdmv / MovieObject.bdmv / BDJO 解析 + MovieObject 静态数据流
  ReferenceScan.cs  --refs：标题→影片对象/BDJO→播放列表、clip→播放列表引用
  BdmvWriter.cs     MPLS/CLPI 写入（STN 追加/删除；2.1 同步、二级引用重编号、写前写后自检）
  PlaylistMarks.cs  章节标记（PlayListMark）读写：14 字节/项，只改 mark 段 + 头部地址，段外逐字节校验
  MplsTrim.cs       MPLS 级无损裁切（--trim）：PlayItem in/out + mark 平移/删除；入点吸附 CLPI EP_map 的 IRAP；
                    肉酱盘跨 PI 换算与 PI 删除；SubPath sync_id 重编号 / 扩展块保护；写完回读自检
  SceneScan.cs      章节候选检测（--autochapters）：ffmpeg blackdetect / silencedetect / scene 输出解析，
                    "黑场结束 + 紧随的静音结束"配对、置信度评分、近点去重；-copyts 保持 PTS 与 EP_map 同域
  ChapterGenerator.cs 候选点 → PlayListMark：EP_map 入口点吸附（最近点 + 前一个入口点兜底）、最小间隔合并、
                    同一入口点去重、首章 00:00:00 / --first-offset；播放列表时间轴换算、预览表、作业文件读写
  BuildRunner.cs    构建流程编排
  IsoRunner.cs      ISO 封装（调 ImgBurn）
  CompareReport.cs  成品对比
  DiscDiagnosis.cs  盘结构诊断
  DualPathBuilder.cs 3D 双路注入（2D 注入 m2ts + 3D 重新交织 SSIF，一键更新 MPLS/CLPI）
  SsifRebuilder.cs  SSIF 重新交织（PID 角色 PMT 解析 + 视频切点定块 + 按原 6144 字节块表重装块；dep 原样保留）
  SsifCheck.cs      SSIF 结构校验（base 视图逐包 + ATS 时间轴 + 交织块 + dependent 视图对拍）
  PlaylistTimeline.cs 肉酱盘时间轴映射
  PlaylistInjection.cs 肉酱盘字幕拆分
  LanguageDetect.cs 语言识别
  UpdateChecker.cs  版本检测（GitHub releases/latest、版本比较、下载 + sha256/zip 校验）
  SelfUpdater.cs    自更新替换器（自举到 %TEMP%、--apply-update、等待进程、备份/回滚、update.log）
  M2tsProbe.cs / PgsReader.cs
  SelfTest.cs / SelfTest.Ext.cs  核心算法自检（含结构修复的 N 组）
src/MainWindow.xaml(.cs)  GUI
src/App.xaml.cs           命令行入口
```

---

## 七、外部依赖

```
C:\BDTool\ImgBurn\ImgBurn.exe           ISO 封装
C:\BDTool\sub2sup\sub2sup-main\         SRT/ASS → SUP（py -3 app_main.py，需 PYTHONPATH=src）
C:\ffmpeg\bin\ffmpeg.exe                --mkac3 的 TrueHD 解码 + AC-3 编码（按 PATH / 程序目录 / 常见安装位置自动查找）
C:\ffmpeg\bin\ffprobe.exe               --thdverify / 注入后自检的第三方识别（可选：找不到时该步记警告跳过，不影响其它校验）
C:\BDTool\tools\IGEditor 等             参考工具（GUI，不参与自动化）
```

---

## 八、第三方组件

- **sub2sup** — 字幕转 SUP（SRT/ASS/VobSub → PGS）。完整源码位于 `sub2sup/sub2sup-main/`，保留其原许可证（MIT，见该目录 `LICENSE`）。版权归原作者。
- **ImgBurn** — ISO 封装。外部依赖，不随仓库分发；`--iso` 调用本地 `ImgBurn/ImgBurn.exe`，请自行从 ImgBurn 官网获取并遵守其许可。
- **IGEditor / Quick BD Menu / BD Demuxer Pro** — 仅作参考研究，不随仓库分发，也不参与任何自动化流程。已通过 `.gitignore` 排除（`tools/`、相关压缩包与解压目录）。

本仓库代码以 MIT 发布，见 [LICENSE](LICENSE)；构建、自检与提交约定见 [CONTRIBUTING.md](CONTRIBUTING.md)。

---

## 九、界面语言（中文 / English）

界面支持中文 / English 两种语言，运行时可切换并记忆选择。

**GUI**

- 工具栏右侧的「语言 / Language」下拉框（中文 / English）随时可切换，所有可见文字立即刷新，无需重启。
- 选择持久化在 `%APPDATA%\BDTool\settings.txt` 的 `UiLanguage=zh|en`，下次启动沿用（与 `LastOutput`、`Sub2SupSrc` 共用同一个文件）。
- 首次启动（尚无保存选项时）按系统区域判断：`CultureInfo.CurrentUICulture` 为中文 → 中文，否则 → English。

**命令行**

- `--help` / `--version` 的文本语言由 `--lang zh|en` 参数或 `BDTOOL_LANG` 环境变量决定，默认中文；只影响本次进程，不写设置文件。

```
BDTool.exe --help                      # 中文
BDTool.exe --help --lang en            # English
BDTool.exe --version --lang=en         # English
set BDTOOL_LANG=en && BDTool.exe --help
```

**范围说明**

- 必须双语的：GUI 全部可见文字（按钮 / 列头 / 提示 / 状态栏 / 日志中的界面流程提示）、`--help`、`--version`。
- 仍为中文的：报告文件内容、日志里的引擎技术明细（BuildRunner / IsoRunner / 各解析器的原样输出）、引擎数据值
  （如播放列表名、`主视频` 等枚举值仅做显示翻译，数据本身不变）。

**新增界面文字**

文案集中在 `src/Localization/Strings.cs`（`key → (中文, English)` 字典 + 语言持久化）；
XAML 里为元素起 `x:Name`，在 `MainWindow.ApplyLanguage()` 里按 key 赋值即可；
引擎层的中文数据值（盘类型、流归属等）用 `Strings.Display()` 做显示翻译，不改数据。

