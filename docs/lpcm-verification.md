# LPCM 20bit 与 7/8 声道注入路径验证与加固

> 日期：2026-11-29　对应代码：`src/Engine/LpcmFile.cs`、`src/Engine/M2tsSplicer.cs`、`src/App.xaml.cs`；
> 自检：`--selftest` 的 Z8–Z12；验证脚本与临时素材在验证后已删除（见 §6）。

## 1. 结论

| 规格 | 有无零售真盘样本 | 实现是否有错 | 独立核对结果 |
|---|---|---|---|
| 20bit（2ch/48k） | **无** | **无错**（未改 `LpcmFile.cs` 的编码逻辑） | 独立解析器 16/16 通过；tsMuxeR 2.7.0 解回 WAV 与源 **SHA-256 相同** |
| 7 声道（24bit/48k） | **无** | **无错** | ffmpeg `pcm_bluray` 解码逐样本位精确；tsMuxeR 解回数据逐字节相同 |
| 8 声道（24bit/48k） | **无** | **无错** | 同上；每声道主频 100/200/…/800 Hz 无错位 |

- **验证方式是真独立的**：7/8 声道用 ffmpeg 的 `pcm_bluray`（另有 tsMuxeR 2.7.0）解码后逐样本/逐声道比对；
  20bit 因 ffmpeg 不支持，改用「按 BD 规范 + tsMuxeR `lpcmStreamReader.cpp` 重写的独立解析器」逐帧逐样本核对，
  再用 **tsMuxeR 2.7.0**（第三个独立实现）解回 WAV 比对；三者结论一致。
- **未验证规格提示已落地**：20bit 与 ≥7 声道的提示写入 `--apply2` 报告（见 §3）。由于仍无零售真盘样本，
  提示保留 ⚠ 前缀，但标注为「提示级、不阻断注入」并附独立核对结论——即任务要求的「验证通过后降级为提示」。

## 2. 验证方法

### 2.1 环境

| 项 | 值 |
|---|---|
| ffmpeg | 8.1.1 gyan.dev build（`C:\ffmpeg\bin\ffmpeg.exe`） |
| tsMuxeR | 2.7.0 win64（github `justdan96/tsMuxer` release，临时下载，验证后删除） |
| 注入目标 | `I:\BDTest\Starship.Troopers.Traitor.of.Mars...\BDMV` 的 `00082.m2ts`（10.0s，4K HEVC base + DV EL，无音轨） |
| 注入方式 | `BDTool.exe --apply2 <job>`，新 PID 0x1120/0x1121/0x1122（8ch/7ch/20bit），OVERWRITE=1 |
| 临时目录 | `I:\BDTest\_lpcm_tmp\`（验证后整目录删除） |
| 零售只读样本 | `K:\BDMV\STREAM\00007.m2ts`（3 条 24bit/48k/2ch LPCM）、`L:\BDMV\STREAM\00026.m2ts`（16bit/48k/2ch） |

### 2.2 7/8 声道：ffmpeg 解码真回环

1. 用 ffmpeg 生成自造 WAV（48k/24bit/10s），**每个声道一个不同频率的正弦**：

   ```
   ffmpeg -f lavfi -i "aevalsrc=0.5*sin(2*PI*100*t)|0.5*sin(2*PI*200*t)|0.5*sin(2*PI*300*t)|0.5*sin(2*PI*400*t)|0.5*sin(2*PI*500*t)|0.5*sin(2*PI*600*t)|0.5*sin(2*PI*700*t)|0.5*sin(2*PI*800*t):s=48000:d=10:c=7.1" -c:a pcm_s24le out8.wav
   ffmpeg -f lavfi -i "aevalsrc=0.5*sin(2*PI*100*t)|…|0.5*sin(2*PI*700*t):s=48000:d=10:c=7.0" -c:a pcm_s24le out7.wav
   ```

   8ch 的 channel mask = 0x63F（7.1）、7ch = 0x637（7.0），正好是 tsMuxeR/BD 假定的源顺序。
2. `--apply2` 把 WAV 注入 `00082.m2ts`（新 PID），产物再用 **ffmpeg 的 `pcm_bluray`** 解成 `s32le`：

   ```
   ffprobe <dst>: codec_name=pcm_bluray channels=8 channel_layout=7.1 bits_per_raw_sample=24
   ffmpeg -i <dst> -map 0:a:0 -f s32le -c:a pcm_s32le decoded.raw
   ```
3. 逐样本比对 + FFT/过零率分析（Python + numpy）：

   | 产物 | 解出采样 | 与源 WAV 逐样本 | 各声道 FFT 主频（Hz） | 过零率 |
   |---|---|---|---|---|
   | 8ch | 480,000×8（15,360,000 B） | **位精确一致** | 100 200 300 400 500 600 700 800 | 同 |
   | 7ch | 480,000×7（13,440,000 B） | **位精确一致** | 100 200 300 400 500 600 700 | 同 |

   若声道重排表错一档，各声道主频就会错位——实测第 N 声道仍是第 N 个频率，**无错位**。
   ffmpeg 是独立于 BDTool 的反向映射（`libavcodec/pcm-bluray.c`，映射表按 BD 规范），
   BDTool 写出的 BD 顺序 ↔ ffmpeg 解出的 WAV 顺序正好还原源顺序。
4. 补充第二解码器：tsMuxeR 2.7.0 直接 demux BDTool 产物（`A_LPCM, …, track=<PID>`），
   解出的 WAV（8ch 11,520,000 B / 7ch 10,080,000 B）与源 WAV 的 **data 区逐字节相同**，
   连 fmt 的 channel mask（0x63F / 0x637）也一致。

### 2.3 20bit：ffmpeg 拒绝 → 独立解析 + tsMuxeR 解回

**（1）先确认 ffmpeg 真的不支持 20bit**

```
$ ffprobe <BDTool 注入产物>      → [pcm_bluray @ …] unsupported sample depth (20)
$ ffmpeg -i <产物> -map 0:a:0 …  → 同一报错，解码失败（非 0 退出码）
```

依据 `libavcodec/pcm-bluray.c`：`bits_per_samples[4] = {0,16,20,24}`，但只接受 16/24（20 会 `AVERROR_INVALIDDATA`）。

**（2）造 20bit WAV 并注入**

- 用 ffmpeg 生成 2ch/48k/10s 24bit 正弦（440/660 Hz），再用 Python 重写 WAV 头：
  `WAVE_FORMAT_EXTENSIBLE`、`wBitsPerSample=24`、`wValidBitsPerSample=20`、channelMask=0x3，
  并把每个样本低 4 位置 0（20bit 有效位左对齐在 24bit 容器高位，与 WAVE_FORMAT_EXTENSIBLE 约定、tsMuxeR 一致）。
- `--apply2` 注入（2ch/20bit），产物：**2,000 帧**（10.000 s），插入 16,000 包。

**（3）独立解析器（不复用 BDTool 的任何解码代码）**

按 BD LPCM 帧结构 + tsMuxeR `lpcmStreamReader.cpp` 的 `convertWavToPCM`/`decodeLPCMHeader`/`getTSDescriptor` 规则，
用 Python 重新实现：`192 字节记录 → 4 字节 ATS + 188 字节 TS → 按 PUSI 重组 PES → 4 字节 LPCM 帧头 + 大端音频样本`。
注意：**PES 的 PUSI 载荷没有 pointer_field**（pointer_field 只在 PSI 里，见 §4.2）。

16 项检查全部通过（16/16）：

| 检查 | 结果 |
|---|---|
| PES 数 = 2,000、一帧一个 PES、PES_packet_length = 1452 | ✓ |
| stream_id 0xBD、flags1 0x84、flags2 0x80、header_data_length 5 | ✓ |
| PTS 起点 1,048,560、步进 450、2,000 帧全覆盖 | ✓ |
| 帧头 `05 A0 31 80`（payload=1440 按 24bit 口径；2ch/48k；bits_code=2 → 0x80） | ✓ |
| 480,000 样本×2ch 逐样本：BD 大端 3 字节 == 源 WAV 小端 3 字节翻转（**左对齐、不移位**） | ✓ |
| 源 WAV `valid_bits=20`，解出样本数 480,000 == 源 | ✓ |
| PMT：stream_type 0x80、ES_info `05 08 48 44 4D 56 FF 80 31 BF`（bits=(20−12)<<4|0x3F）、CRC32/MPEG-2 | ✓ |

**（4）tsMuxeR 2.7.0 独立解码（第三个实现）**

```
tsMuxeR <BDTool 注入产物>
  Track ID 4386 / Stream type LPCM → Bitrate 2304Kbps, 48KHz, Channels: 2, Bits per sample: 20bit
tsMuxeR demux20.meta <out>  → 00082.track_4386.wav
```

- tsMuxeR 自己识别出 **20bit**（说明帧头 bits_code=2 正确），解出的 WAV 是
  `WAVE_FORMAT_EXTENSIBLE / 24bit 容器 / valid=20`，**文件名/大小/头/数据与源 WAV 完全一致，SHA-256 相同**
  （`3d297a3a77416c17a8714ecfbe8bbaa9cea9a809cce0e259d382c58e0095fb8e`）。
- 反向交叉：用 tsMuxeR 把同一 20bit WAV 编成 m2ts，再用同一独立解析器核对 → **16/16 通过**；
  且 tsMuxeR 编码产物与 BDTool 产物的 LPCM 音频载荷**逐帧逐字节相同**（2000/2000 帧）。

### 2.4 实现审查（对照 tsMuxeR `lpcmStreamReader.cpp`）

逐项核对 `LpcmFile.cs`，结论**一致，无需修改**：

- 5 ms 帧长公式 `bits(20→24) × rate × ((ch+1)&~1) / 8 / 200`；
- 20bit 按 **3 字节容器**、`BytesPerSample=3`、payload 长度按 24bit 口径；
- 样本 WAV 小端 → BD 大端只翻 3 字节（20bit 不做移位，保持左对齐）；
- 帧头 `bits_code=(bits−12)/4`（16→1、20→2、24→3）、`channel_assignment` 表（1/3/4…/11）、采样率索引；
- 6/7/8 声道重排与奇数声道**末尾补零**（补零声道在 BD 顺序末尾，6/8 声道不补）；
- PES 形状（0xBD、`flags1=0x84` 零售多数、`flags2=0x80` 仅 PTS、header=5、一 PES 一帧、PTS 步进 450）；
- PMT ES_info 10 字节：`05 08 "HDMV" FF 80 (type<<4|sr) ((bits−12)<<4|0x3F)`（20bit → 末字节 0xBF）。

三份产物（20bit/2ch、7ch、8ch）与 tsMuxeR 2.7.0 **编码器**对同一 WAV 的输出逐字节对比：
LPCM 帧头、PES 头、PMT ES_info、音频载荷全部相同（唯一差异见 §4.1）。

## 3. 加固：未验证规格提示（已落地）

新增在 `LpcmFile`：

- `IsUnverifiedSpec`：`BitDepth == 20 || Channels >= 7`；
- `UnverifiedWarnings`：完整提示（20bit / ≥7 声道各一条，可同时命中）；
- `UnverifiedShortWarning`：一行式短提示（拼进拼接器消息，覆盖 `--apply2` 之外的调用路径）。

`--apply2` 报告中的实际输出（20bit 示例）：

```
  LPCM: 2,000 个 5ms 帧（48000Hz / 2ch / 20bit，00:00:10.000）
  ⚠ 20bit LPCM：该规格未在零售真盘上验证过，建议注入后在播放器上试听关键段落（提示级，不阻断注入；已用 tsMuxeR 2.7.0 独立解码核对，见 docs/lpcm-verification.md）
```

7/8 声道同理（`⚠ 7 声道 LPCM：…` / `⚠ 8 声道 LPCM：…`，核对依据写明 ffmpeg `pcm_bluray` + tsMuxeR）；
16bit/24bit 的 2ch/6ch（有零售样本）**不误报**。

实现位置（均为追加式改动）：
- `Engine/LpcmFile.cs`：新增三个成员（编码逻辑未动）；
- `Engine/M2tsSplicer.cs`：LPCM 分支在消息里追加一句 `（⚠ … 未在零售真盘验证，建议注入后试听关键段落）;`；
- `App.xaml.cs`：`--apply2` 每轨 `LPCM: …` 行下方输出完整提示行（GUI 构建日志会原样显示报告）。

## 4. 验证中发现、值得记录的两点

### 4.1 `first_frame` 位：BDTool 与零售一致，不改

- tsMuxeR 2.7.0 **编码器**只在第一帧写 `first_frame=1`（1/2000 帧不同），BDTool 恒写 0；
- 零售实测：`K:` 00007 的 3 条 24bit LPCM 与 `L:` 00026 的 16bit LPCM，**首帧均为 0**
  （帧头 `05 A0 31 C0` / `03 C0 31 40` 的 bit5=0）；
- ffmpeg `pcm_bluray` 与 tsMuxeR 解码器都**不读**该位。
- 结论：保持 BDTool 行为（与零售一致），不改；tsMuxeR 这是编码器侧差异，不影响解码。

### 4.2 PES 的 PUSI 载荷没有 pointer_field

- 零售 m2ts（K:/L:）、ffmpeg 的 mpegts 复用/解复用、tsMuxeR 一致：`PUSI=1` 的载荷**直接以 `00 00 01` 起始**，
  没有 pointer_field；pointer_field 只出现在 PSI（PAT/PMT）里。
- 独立解析器最初按「通用 TS 规范先跳过 pointer_field」写，导致零售样本 `0001BD05…` 错位——修正为 PES 不跳后一切吻合；
  BDTool 的 `Packetize` 也是直接以 PES 起始，与零售一致。**以后不要"修"成加 pointer_field。**

## 5. 自检与构建

- 基线：部署后 `--selftest` **176 项 / 0 失败**；本次新增 2 项并把 Z10 扩到 7/8 声道，最终 **178 项 / 0 失败，退出码 0**（约 7 s）。
- 新增/增强项：
  - **Z10**（增强）：ffmpeg 回环从 2/6ch 扩到 **2/6/7/8 声道**；
  - **Z11**（新增）：20bit 全链路——注入后用**自带的最小独立重组器**（192B 记录→TS→PES，不复用 `LpcmFile.ReadFrame`）
    逐帧解析、逐样本比对，并独立校验 PMT 的 `0x80 + 10 字节 ES_info(0xBF)` 与 CRC32；
  - **Z12**（新增）：未验证规格提示的正向（20bit / 7/8 声道 / 两者叠加）与负向（16/24bit 2/6ch 不误报）。
- 构建：`dotnet build src\BDTool.csproj -c Release --nologo` → **0 错误**（6 个既有警告不变）。

## 6. 复现要点

```
# 1) 造样本（20bit 用 Python 重写 WAV 头：EXTENSIBLE / 24bit 容器 / valid=20）
ffmpeg -f lavfi -i "aevalsrc=…:s=48000:d=10:c=7.1" -c:a pcm_s24le out8.wav
# 2) 注入（job 文件：SRC_* 指向零售素材，DST_* 指向临时目录，AUD=<新PID>|jpn|0|<wav>，OVERWRITE=1）
BDTool.exe --apply2 job8.txt
# 3) 7/8ch：ffmpeg pcm_bluray 解码 → 逐样本/FFT 核对；tsMuxeR demux → WAV 逐字节比对
# 4) 20bit：ffprobe 确认 ffmpeg 拒绝（unsupported sample depth (20)）；
#           Python 独立解析器按 BD 帧结构逐帧/逐样本核对；
#           tsMuxeR 2.7.0 识别 20bit 并 demux → WAV 与源 SHA-256 相同
```

说明：验证脚本（`analyze.py` / `lpcm_inspect.py` / `compare_encoders.py` 等）与自造 WAV、注入产物都在
`I:\BDTest\_lpcm_tmp\`，属于一次性验证素材，**验证完成后已整体删除**，不进入仓库；
需要复跑时按本节命令重建即可（脚本逻辑已在 Z11 中固化为 C# 自检项）。

## 7. 局限

- 20bit 与 7/8 声道**仍然没有零售真盘样本**：本报告证明的是「按 BD 规范/tsMuxeR 规则编码正确，
  且两个独立解码器能完整还原」，不能替代零售盘回放。建议按报告提示在播放器上试听关键段落
  （重点听环绕/LFE 声道路由、以及播放器是否支持 20bit LPCM）。
- ffmpeg 的 `pcm_bluray` 不支持 20bit 是 **ffmpeg 自身的限制**（`libavcodec/pcm-bluray.c` 只认 16/24），
  与本实现无关；20bit 的独立核对由 tsMuxeR + 按规范重写的解析器完成。
