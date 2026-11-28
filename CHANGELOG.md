# 更新记录 / Changelog

所有版本的变更说明。每次发版必须在此登记，并同步到 GitHub Release 说明。

---

## v0.5.2

**更新检查：缓存 + 失败分类 + GUI 提示**

- 检查结果缓存 6 小时（`--check-update` 默认走缓存，`--force` 强制刷新；GUI 手动按钮强制刷新、启动检查走缓存）
- 失败分类：限流 / 网络不可达 / 仓库·资产不存在，各自不同的提示与建议
- Atom 兜底不再携带 Authorization（坏 token 不会连累兜底），并新增 `来源：` 行标明数据来自 API / Atom / 缓存
- GUI 检查失败时在状态栏非阻塞提示一次（不弹窗、不阻塞启动）
- 自检 38 → 40 项（新增 Atom 解析、失败分类与缓存往返）
- 修复：真实安装目录更新时，若顶层有被占用的无关文件会失败并回滚——安装目录顶层请勿放临时文件
## v0.5.1

**修复更新检查在匿名访问时被 GitHub API 限流**

- GitHub 的 REST API 匿名额度只有 60 次/小时/IP，共享出口 IP 下几乎必然 403，导致"检查更新"直接失败
- 现在 API 失败自动退回 **releases.atom**（免限流），从 feed 里取最新 tag，按命名约定推导资产下载地址
  `.../releases/download/<tag>/BDTool-<tag>-win-x64.zip`；报告里标明 `来源：GitHub API` /
  `来源：Atom（API 限流兜底）`
- Atom 没有 digest：下载时跳过 sha256 摘要校验，但仍然校验 HTTP 状态、Content-Length / 实际长度、
  zip 结构与包内 `BDTool.exe`（不会因为是兜底路径就放松安装包校验）
- **结果缓存**：上次成功的检查结果（时间、最新版本、来源、资产、说明）写进
  `%APPDATA%\BDTool\settings.txt`（沿用 `ReadSetting/WriteSetting`）；距上次检查不足 6 小时时
  直接复用缓存、**不发网络请求**（报告显示 `来源：缓存（Xs 前）`），GUI 启动自动检查也走缓存；
  新增 `--check-update --force` 强制刷新（GUI 手动点「检查更新」同样强制刷新）
- **失败分类**：限流（403/429）/ 网络不可达（超时、DNS、连接失败等）/ 仓库或资产不存在（404/410、内容不可解析）
  三类分开提示，命令行输出带分类的完整原因；GUI 不再只写日志，启动自动检查失败时在状态栏**非阻塞提示一次**
  （如「更新检查失败（限流）：6 小时后再试，或设置 BDTOOL_GITHUB_TOKEN…」，不弹窗、不打断操作）
- `--help` 与 `README.md` / `README.en.md` 补充 `BDTOOL_GITHUB_TOKEN` / `GITHUB_TOKEN` / `GH_TOKEN`
  环境变量、`--force` 参数与缓存行为
- `--selftest` 新增 J6（releases.atom 解析 + 资产名 / 下载地址推导）与 J7（失败分类、缓存有效期 /
  正文编码 / 年龄文本），总计 **40/40** 通过
- 实测（本机 IP 已被 GitHub API 限流，未设任何 token）：`--check-update --force` 退出码 1，
  报告显示 `来源：Atom（API 限流兜底）`、`API 失败：限流 — HTTP 403 rate limit exceeded（…）`，
  最新版本与按约定推导的资产名正确；连续第二次 `--check-update` 显示 `来源：缓存（Xs 前）` 且
  在断网（死代理）下仍成功，证明缓存命中不联网；`--update --yes` 用 Atom 推导的 URL 正常下载并安装
- 设置 `BDTOOL_GITHUB_TOKEN` 环境变量仍可提高 API 额度并保留摘要校验

## v0.5.0

**新增版本检测与在线自更新**

**新增：版本检测 + 在线自更新（GitHub Release）**

- 本地版本取程序集版本（`--version` 同一来源，如 `0.4.2`）；远端取
  `https://api.github.com/repos/694185819/BDTool/releases/latest` 的 `tag_name` 与
  `assets[]` 里第一个 `*-win-x64.zip`；检查超时 5 秒，网络失败不阻塞启动（GUI 只写日志）。
- 新增命令：
  - `--check-update`：只读网络，打印当前 / 最新版本与是否有更新；退出码 0 无更新 / 1 有更新 / 3 网络或接口失败。
  - `--update [--yes]`：检查 → 下载（显示进度）→ 启动 `%TEMP%` 里的更新器 → 主进程退出，由更新器替换并启动新版本。
  - `--apply-update <zip> <目标目录> [--wait-pid N]`：内部命令（更新器模式）。
- 更新器自举：主程序先把自身（单文件发布只复制 exe；框架依赖复制 exe+dll+deps+runtimeconfig）复制到
  `%TEMP%\BDTool_update\updater_<pid>_<时间>\` 再以 `--apply-update ... --wait-pid <主进程 pid>` 启动，
  这样更新器不在目标目录里，旧 `BDTool.exe` / `BDTool.dll` 才能被替换。更新器等主进程退出（最多 60 秒）后：
  校验 zip → 目标目录可写 / 剩余空间 → 解压到 `<目标>\.update_tmp` → 旧版顶层文件移到 `.update_backup`
  （`settings.txt`、`*.log` 保留；用户子目录不碰）→ 新文件移入 → 启动新版本 → 清理临时目录 / 备份 / 更新器副本。
  任一步失败都会把旧文件从备份原样搬回（回滚），并把全过程写进目标目录的 `update.log`。
- 安全：下载到 `%TEMP%\BDTool_update\`，先写 `.part`，校验 Content-Length、GitHub `digest`（`sha256:...`，没有则跳过）、
  zip 能打开且内含 `BDTool.exe` 后才改名；目标目录不可写 / 空间不足 / 压缩包损坏都只会报错、不碰旧版本。
- GUI：启动 3 秒后后台检查（`AutoCheckUpdate=0` 可关闭）；有新版在工具栏显示高亮「有新版本 vX.Y.Z」，
  点击弹出对话框（当前 / 最新版本、Release 说明前 20 行、「下载并更新」「稍后」「跳过此版本」）；
  下载显示进度条与百分比；确认后退出并交给更新器。「跳过此版本」写入 `SkipVersion=vX.Y.Z`。
- `--selftest` 增加 J 组 5 项（版本号解析/比较、GitHub JSON 与资产选择、sha256 校验、zip 载荷校验、
  保留规则 / 参数解析），总计 **38/38** 通过。
- 发布流程：Release CI 用 tag 注入 `-p:Version=<tag>`，保证程序集版本与 tag 一致（v0.4.3 起）；
  可选环境变量 `BDTOOL_GITHUB_TOKEN` / `GITHUB_TOKEN` / `GH_TOKEN` 提高 GitHub API 限流额度。
- 已知：v0.4.2 及更早的 Release 二进制是在版本注入加入前构建的，程序集版本仍是 `0.2.0`；
  升级到 v0.4.3 后版本号即与 tag 一致。

---

## v0.4.2

**修复：部分盘的注入字幕在播放器里"选了但不显示"**

- 根因：`--apply2`（普通单片盘构建路径）缺少字幕插入排期的 ATS↔PTS 回绕对齐。
  当正片视频 PTS 起点较高（例如从 1:10:00 开始）时，ATS 与 PTS×300 相差整数个
  2^30 回绕周期，导致字幕的插入时机整体延后数千秒——只有片尾一小段"到期"的字幕
  被写入，其余从未插入。结构（STN/PMT/PES）完全正常，`--verify` 查不出来。
- 修复：`--apply2` 使用 `ClipPtAlignment` 计算排期位移，与 3D 双路、肉酱盘路径
  保持一致。同周期的盘位移为 0，输出逐字节不变。
- 实测：柯南剧场版两个 SUP 从「5,174 / 12,729 段」恢复到「12,729 / 12,751 段全插入」。

**修复：拖入 SUP 会把已加载的盘清空**

- 拖拽处理按扩展名分流：目录/BDMV → 打开盘；`.sup/.ass/.srt` → 加字幕轨；
  `.ac3/.dts/.dtshd/.thd` → 加音轨；无法识别 → 仅提示，不改变状态。
- 已加载盘时拖入另一个 BDMV 会先弹确认。

---

## v0.4.1

**修复：肉酱盘逐 clip 注入时字幕全丢（0 段插入）**

- 根因：`--injectclips` 传的排期基准是 0，而切分出的字幕 PTS 已是 clip 内绝对时间；
  当 ATS 与 PTS×300 跨多个 2^30 回绕周期时，所有字幕都"迟到"，等不到插入时机。
- 修复：新增 `Engine/ClipPtAlignment.cs`，扫描 clip 的首个视频 PES 得到 (PTS, ATS)，
  推算出排期位移；`M2tsSplicer` 增加只影响排期、不影响 PES 时间戳的可选参数。
- 实测：天官赐福 clip 00007 从 0/7853 段恢复到 7853/7853 段；正常盘输出逐字节不变。

---

## v0.4.0

**GUI 接入命令行已有能力**

- 新增轨道类型「音轨（TrueHD+AC3）」，可一键生成 AC-3 伴轨或指定现成文件
- 新增「章节编辑」窗口（增删标记点，保存前备份 `.bak`）
- 新增「字幕整体偏移」窗口
- 新增「肉酱盘一键注入」向导（仅肉酱盘显示）
- 新增 128 条中英文案；GUI 与命令行产物逐字节等价（已用 MD5 验证）

---

## v0.3.2

- 验证 CI 自动发布流水线：推 tag 即自动构建 + 自检 + 上传单文件资产

## v0.3.1

**新增 `--sup-shift`：字幕时间轴整体偏移**

- 按显示集整组平移；负偏移导致某组时间 ≤ 0 时整组丢弃，绝不留下半组
- 0 偏移时输出与输入逐字节相同

## v0.3.0

**新增章节标记编辑**

- `--marks` 列出标记点，`--marks-set` 按作业文件重写
- 作业文件用整片时间轴书写，自动换算成 (PlayItem, PI 内 45kHz 时间)
- 写入后自检：重读一致 + 除标记段外逐字节未变

## v0.2.3

**修复拼接器在文件结束时未写出剩余队列**

- 每条新音轨的尾部不再丢失（实测 TrueHD 原来少写 2,220 包 ≈ 0.61 秒）
- 超出剪辑出点的尾部按出点截断并计数
- 正常路径输出在 6 个场景下逐字节不变

## v0.2.2

**TrueHD 补上 AC-3 伴轨兼容**

- `--mkac3` 从 TrueHD 生成 AC-3（32~640 kbps）
- `AUDPAIR=<PID>|<lang>|<delay>|<THD>|<AC3>` 把两条子流交织到同一 PID
  （TrueHD `0F 81 72` / AC-3 `0F 81 76`，PMT 单条 `0x83`）
- ffprobe 能在同一 PID 下同时识别两条流；PCM 与源逐字节一致

## v0.2.1

**新增 Dolby TrueHD / MLP 音轨注入**

- 封装规范从零售盘反推：PES `0xFD` + `0F 81 72`、PMT `0x83`、MPLS/CLPI `0x83`
- 新增 `--thdinfo`
- 已知限制：注入的 TrueHD 不含 AC-3 伴轨（v0.2.2 已解决）

## v0.2.0

首个公开版本。

- 字幕注入（PGS/SUP）、音轨注入（AC-3 / E-AC-3 / DTS / DTS-HD MA）
- 删轨、EP_map 重建、CLPI/MPLS 更新
- 肉酱盘（seamless branching）分段处理
- 3D 盘（SSIF/MVC）双路注入
- ISO 封装（UDF 2.50）、盘完整性检查、成品对比
- 界面中英文切换
