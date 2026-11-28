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