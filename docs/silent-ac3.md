# 免 ffmpeg 的静音 AC-3 伴轨（`SilentAc3` / `--mkac3silent`）

> 对应代码：`src/Engine/SilentAc3.cs`；命令行：`BDTool.exe --mkac3silent`；自检：`--selftest` 的 L 组。
>
> 结论先行：论坛流出的 TrueHD 素材经常缺 AC-3 伴轨。伴轨只承担“兼容老播放机 / 占位”的作用，
> 内容不必与正片一致，因此不需要把 TrueHD 解码再编码——直接合成**一个 CRC 正确的静音 AC-3 帧**，
> 按 1536 样本 = 32 ms 一帧重复到目标时长即可：零依赖、零进程、体积 = 码率 × 时长，且不会二次降质。

---

## 1. 为什么可以这样做

零售蓝光 TrueHD 轨常见“一条 TrueHD + 一条 AC-3 伴轨封装在同一个 PID”的结构（PMT 一条
`stream_type 0x83`，PES 子流标记 `0F 81 72` = TrueHD、`0F 81 76` = AC-3）。BDTool 的
`AUDPAIR` 注入按 PTS 把两条流交织进同一 PID（`--selftest` H 组），其中 AC-3 一侧只要求：

- 是**合法的 AC-3 帧链**（同步字、BSI、帧长、CRC 自洽，严格的解复用器不会丢帧）；
- 时长与 TrueHD 大致对齐（PTS 步进 2880 tick @90 kHz = 1536 样本 = 32 ms/帧）；
- 解码出来是静音（不能是杂音，更不能再降质）。

thdmerge 1.2 的说明也明确写着伴轨可以是 silent 的 AC-3（≥ 64 kbps）。所以 `--mkac3silent`
（本文件）与 `--mkac3`（ffmpeg 解码 + 编码）是两条路：

| | `--mkac3`（ffmpeg） | `--mkac3silent`（本实现） |
|---|---|---|
| 依赖 | ffmpeg / ffprobe 在 PATH | 无 |
| 输入 | TrueHD 裸流（可为任意 ffmpeg 能解的音频） | 只要时长 / 码率 / 声道 |
| 内容 | TrueHD 解码后重新编码的真实内容（有损） | 纯静音 |
| 耗时 | 一条 ffmpeg 命令（数十秒~数分钟） | 毫秒级（写文件即完成） |
| 体积 | 与内容相关（CBR 同码率同体积） | 码率 × 时长 |
| 适用 | 想保留伴轨声音（少见）、需要给不支持 TrueHD 的设备提供可听 AC-3 | **仅兼容占位**（绝大多数 TrueHD 素材场景） |

---

## 2. AC-3 同步帧结构（48 kHz、bsid=8）

一帧 = 1536 PCM 样本 = 32 ms。48 kHz 下帧字节数只由码率决定：

```
帧字节数 = 码率(kbps) / 250 千字节 = kbps × 4 字节
例：640 kbps → 2560 字节/帧；448 kbps → 1792；192 kbps → 768；32 kbps → 128
```

`frmsizecod` 按 A/52 Table 5.18 查表（48 kHz 表值 = 帧长 / 2 个 16 位字）：

| 码率 kbps | 32 | 40 | 48 | 56 | 64 | 80 | 96 | 112 | 128 | 160 | 192 | 224 | 256 | 320 | 384 | 448 | 512 | 576 | 640 |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| frmsizecod | 0 | 2 | 4 | 6 | 8 | 10 | 12 | 14 | 16 | 18 | 20 | 22 | 24 | 26 | 28 | 30 | 32 | 34 | 36 |
| 帧字节 | 128 | 160 | 192 | 224 | 256 | 320 | 384 | 448 | 512 | 640 | 768 | 896 | 1024 | 1280 | 1536 | 1792 | 2048 | 2304 | 2560 |

### 2.1 帧头 + BSI（共 69 bit，之后才是 audio block）

| 字段 | 位宽 | 本实现取值 | 说明 |
|---|---|---|---|
| `syncword` | 16 | `0x0B77` | 固定 |
| `crc1` | 16 | 计算回填 | 见 §3 |
| `fscod` | 2 | `0`（48 kHz） | 蓝光 AC-3 固定 48 kHz |
| `frmsizecod` | 6 | 码率查表 | §2 表 |
| `bsid` | 5 | `8` | 标准 AC-3（6 = 备用语法，10 = E-AC-3） |
| `bsmod` | 3 | `0` | 主音频（complete main） |
| `acmod` | 3 | 1ch→`1`、2ch→`2`、6ch→`7` | 1/0、2/0、3/2 |
| `cmixlev` | 2 | `0` | 仅 acmod ∈ {3,5,7} 存在 |
| `surmixlev` | 2 | `0` | 仅 acmod ≥ 4 存在 |
| `dsurmod` | 2 | `0` | 仅 acmod = 2（立体声）存在 |
| `lfeon` | 1 | 6ch→`1`，其余 `0` | LFE 存在位 |
| `dialnorm` | 5 | `31`（-31 dB） | 最常见值；0 也会被解码器按 -31 处理 |
| `compre` | 1 | `0` | 不带压缩控制字 |
| `langcode` | 1 | `0` | 不带语言码 |
| `audprodie` | 1 | `0` | 不带混音电平/房间类型 |
| `copyrightb` / `origbs` | 1+1 | `0` / `1` | 原始码流 |
| `timecod1e` / `timecod2e` | 1+1 | `0` / `0` | 不带时间码（bsid=8 分支） |
| `addbsie` | 1 | `0` | 不带附加 BSI |

可对照零售/ffmpeg 编码帧：640 kbps 5.1 的首字节相同为
`0B 77 ?? ?? 24 40 E1 F8 40 ...`（`0x24` = fscod 0 + frmsizecod 36，`0x40` = bsid 8 + bsmod 0）。

### 2.2 audio block：为什么不能“音频数据全零”

任务书里说“音频数据全零（静音）即可”，但实测 ffmpeg 8.1.1 的 AC-3 解码器（`libavcodec/ac3dec.c`）
会拒绝**整块全零**的 audio block，报：

```
new coupling strategy must be present in block 0
new bit allocation info must be present in block 0
new snr offsets must be present in block 0
→ error decoding the audio block / corrupt decoded frame
```

也就是说，A/52 规定块 0 必须携带“新”的耦合策略、bit allocation 参数、SNR offset 等边信息；
全零位流缺这些字段，解码器会走 concealment（输出静音但整帧标 corrupt，严格的播放机可能整帧丢弃）。
所以本实现只写**块 0 必须存在的边信息**，其余音频数据全 0：

块 0（6 声道/满带宽时约 3105 bit，占 2560 字节帧的 15%）：

| 字段 | 位宽 | 取值 |
|---|---|---|
| `blksw` 块切换标志 | 5×1 | 0（长块） |
| `dithflag` 抖动标志 | 5×1 | **0**（bap=0 时抖动会生成噪声，必须关） |
| `dynrnge` 动态范围 | 1 | 0 |
| `cplstre` / `cplinu` 耦合策略 | 1+1 | 块 0 = `1`/`0`（策略存在但不耦合） |
| `chexpstr` 指数策略 | 5×2 + LFE×1 | 块 0 全 `D15`（新指数）；块 1~5 全 `EXP_REUSE` |
| `bwcode` 带宽码 | 5×6 | 满带宽 60（end_freq = 253）；低码率帧太长时逐级降低 |
| 指数 `absexp` + 差分组 | 4 + n×7 | 绝对指数 15 → 两组差分 +2/+2/+2、+2/+1/0 抬到 **24（最安静）**；其余组差分 0 |
| `gainrng` | 5×2 | 0 |
| `baie` + bit allocation 参数 | 1 + 11 | 块 0 = 1，参数全 0（合法索引） |
| `snroffststr` + csnr + 每声道 snr/fastgain | 1 + 6 + 6×(4+3) | 块 0 = 1，取值 0（不抬高比特分配） |
| `dba` / `skip` | 1+1 | 0 / 0 |

块 1~5 只写 27 bit 的“全部 reuse”结构（块切换/抖动/动态范围/耦合策略/指数策略/bit allocation/SNR/dba/skip）。

结果：所有频点的指数是 24（最安静档），bit allocation 为 0 或极小，**不写任何尾数**；解码器
重建出的是 PCM 全零，而不是随机噪声。尾数字节全部保持 0。

> 实现上先按“帧容量 ≥ 帧内容比特数”从 bwcode=60 向下选：640 kbps 5.1 用满带宽 60；
> 96 kbps 5.1 约用 52；40 kbps 5.1 用 1。1/2 声道在 32 kbps 即可容纳；**5.1 最低 40 kbps**，
> 32 kbps（128 字节帧）放不下合法的块 0 边信息，会直接报错并提示换高码率。

---

## 3. 双 CRC：算法与依据

依据 A/52（Dolby AC-3）§5.4.1 / §7.10.1：一帧有 **两个** CRC-16，`crc1` 覆盖帧起始的 **5/8**，
`crc2` 覆盖最后 **3/8**；生成多项式为 `x^16 + x^15 + x^2 + 1`（`0x18005`，低 16 位 `0x8005`），
初值 0、MSB-first、无最终异或。FFmpeg `libavcodec/ac3enc.c: output_frame_end()` 的实现与此一致
（其 CRC 表内部按字节反序存放，`av_bswap16` 之后写大端，等价于常规 MSB-first 余数大端存放）。

```
fs58 = ((frameBytes >> 2) + (frameBytes >> 4)) << 1        // 5/8 帧长（字节），2560 → 1600
crc2 = CRC16(frame[fs58 .. frameBytes-2])                  // 尾部 3/8，不含帧尾 2 字节 crc2 字段
写入大端 [frameBytes-2] [frameBytes-1]
crc1 = CRC16(frame[4 .. fs58)) * x^(-(8*fs58-16)) mod P    // 见下
写入大端 frame[2] frame[3]
```

### 3.1 为什么 crc1 要“乘一个逆”

crc1 字段在它覆盖的数据**之前**，不能简单地“算完追加”。设

- `B = frame[4 .. fs58)`（同步字与 crc1 之后的 5/8 部分）；
- `R = CRC16(B)`（初值 0 的常规余数）。

把 16 bit 字段 `V` 放在 B 前面时，`CRC16(V‖B) = V·x^(8·|B|+16) + R (mod P)`。
要让余数为 0，取

```
V = R · x^(-(8·|B|+16)) = R · x^(-(8·fs58-16))  (mod P)
```

`x^-1` 可以用 `x^15 + x^14 + x`（即 `0x8005 >> 1 = 0xC002`）表示，再用快速幂
`pow_poly(x^-1, 8·fs58-16)` 求逆幂。这与 ffmpeg `ac3enc.c` 里的
`crc_inv = pow_poly(CRC16_POLY >> 1, 8*frame_size_58 - 16, CRC16_POLY)` 是同一个做法
（`CRC16_POLY = 0x18005`，乘法为 GF(2)[x] 上的模 P 乘法）。

### 3.2 一眼可验的三条等式

实现写完两段 CRC 后必须同时满足（`--selftest` L2 就是这么验的）：

```
CRC16(frame[2 .. fs58))       == 0     // crc1 覆盖区（含 crc1 字段、不含同步字）
CRC16(frame[fs58 .. end))     == 0     // crc2 覆盖区（含 crc2 字段）
CRC16(frame[2 .. end))        == 0     // 整帧去同步字：两段都正确时的必然结果
```

严格解码器（ffmpeg `-err_detect crccheck`）检查的正是
`av_crc(AV_CRC_16_ANSI, 0, &buf[2], frame_size-2) == 0`，即上表第三条。
任意改动 1 个数据字节，三条都会变非 0（L2 里也验证了这一点）。

---

## 4. 生成与自检流程（`SilentAc3.Create`）

1. 校验参数：时长 > 0、码率 ∈ {32,40,…,640}（A/52 表值，非表值直接报错并列出合法值）、声道 ∈ {1,2,6}；
2. 帧数 `frames = ceil(durationMs / 32)`（例如 10 s = 312.5 帧 → 313 帧，实际 10.016 s，误差 16 ms < 1 帧）；
3. 按码率取 `frmsizecod` / 帧长，按声道取 `acmod` / `lfeon`；从 bwcode=60 向下选能装下的最大带宽；
4. 构造一帧（§2）→ 回填 crc1/crc2（§3）→ 断言整帧 CRC 余数为 0；
5. 把同一帧重复 `frames` 次写入目标文件；
6. **回读自检**：`Ac3File.LoadStreaming` 解析输出，校验帧数 / 采样率 48000 / 声道 / 码率 / 每帧帧长 /
   文件大小与预期完全一致，不一致抛异常且不返回结果（CLI 退出码 2）。

`SilentAc3` 不调用 ffmpeg，也不依赖 `FfmpegTool`；生成一帧后整条流只是字节重复，2 小时 640 kbps
也只要写 576 MB 文件的时间。

---

## 5. 实测验证（本机 ffmpeg 8.1.1 / BDTool Release 构建）

### 5.1 本体解码

```
--mkac3silent out.ac3 10000 640 6 report.txt
ffmpeg -err_detect crccheck -i out.ac3 -f wav out.wav
```

- ffmpeg 退出码 0，无 `frame CRC mismatch` / `corrupt decoded frame` / `overread` 报错；
- ffprobe：`ac3 / 48000 Hz / 6 ch / 5.1(side) / 640 kbps / duration 10.016000`；
- 解码后的 PCM：6 ch × 48000 Hz × 10.016 s（480,768 采样/声道），**2,884,608 个样本全部为 0**
  （min = max = 0）。

同一命令用 `--dtsinfo` 不行（它只识别 TrueHD / DTS），但 `Ac3File.LoadStreaming` 回读给出
313 帧 / 48000 Hz / 6 ch / 640 kbps，且 313 × 2560 = 801,280 字节与文件大小一致。

### 5.2 端到端 AUDPAIR 注入（`I:\...\UHDBDROM\BDMV\STREAM\00002.m2ts`，240,740,352 字节）

用 ffmpeg 从同盘 `00001.m2ts` 抽出真实 TrueHD（仅验证用，不是生成依赖），与生成的静音 AC-3 一起
用 `--apply2` 的 `AUDPAIR=` 注入 `00002.m2ts`：

```
AUDPAIR=1104|jpn|0|real20.thd|silent640_2ch_35s.ac3
```

结果（报告原文）：

```
[注入] 完成 1,312,584 包（+58,728）
[自检] 新增 PID 0x1104: 58,728 包 ✓
[自检] 原有 7 个 PID 包数一致 ✓
[自检] 全部通过
```

- 包数增量 **58,728 = 新 PID 0x1104 的包数**（原有 PID 逐条一致）；
- ffprobe 在**同一 PID 0x1104** 下识别出两条流：
  `truehd 2ch stereo` + `ac3 2ch stereo 640 kbps`；
- 从输出 m2ts 抽出的 AC-3 子流与生成的静音文件**逐字节相同**（SHA-256 一致），
  解码 PCM 6,709,248 字节全部为 0；
- 同样的测试用 **10 秒 640 kbps 6ch** 文件（`0B 77 2D 0F 24 40 E1 F8 40 00 95 5F ...`，
  crc1 = `0x2D0F`，crc2 = `0x0000`）注入真实 TrueHD 5.0：包数增量 22,565 = 新 PID 0x1105 包数，
  ffprobe 在同一 PID 下识别出 `truehd 5ch 5.0(side)` + `ac3 6ch 5.1(side)`，AC-3 子流解码
  10.016 s / 6 ch / 48000 Hz、**2,884,608 个样本全部为 0**。
  （该盘主音轨本身是 5.0，所以报告里有一条预期的“两条流声道数不一致：5 / 6”提示；
  实际使用时应让静音伴轨的声道数与 TrueHD 一致，例如 `--mkac3silent ... 640 6` 配 5.1 TrueHD。）

### 5.3 自检

`--selftest` 的 L 组 4 项（L1~L4）与其余 48 项一起全过：52 通过 / 0 失败（L 组内容见
`src/Engine/SelfTest.cs` 的 `RunSilentAc3`）。L2 按 `0x8005` 多项式独立重算 CRC1/CRC2 并验证
“改 1 个数据字节必失配”，L3 覆盖 192/448/640 kbps × 1/2/6 ch，L4 覆盖时长向上取整与 1/32/33 ms 边界。

---

## 6. 参考资料

- A/52（Dolby AC-3）：§5.4.1 同步帧、Table 5.18 帧长、§5.4.1.1 CRC 位置、§7.10.1 双 CRC 生成与多项式。
- FFmpeg 8.1.1：`libavcodec/ac3enc.c`（`output_frame_end` 的 crc_inv 做法、`ac3_output_frame_header` 的 BSI 字段顺序）、
  `libavcodec/ac3dec.c`（`decode_audio_block` 对块 0 边信息的强制要求、CRC 校验 `AV_EF_CRCCHECK`）、
  `libavutil/crc.c`（`AV_CRC_16_ANSI` = poly 0x8005 / init 0 / MSB-first）。
- 生态调研：`docs/ecosystem-subtitle-audio.md` §3.3 thdmerge（静音 AC-3 伴轨可用）与 §7 建议第 2 条。
