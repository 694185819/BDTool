# 蓝光影音（PGS / TrueHD / DTS-HD / 时间轴）开源代码深挖报告

> 目标：为 `C:\BDTool`（C#/WPF 蓝光原盘编辑工具）在 5 个已知能力缺口上，定位**可直接移植或可交叉验证的具体代码位置（文件 + 函数 + 行号）**。
> 上一轮 `ecosystem-subtitle-audio.md` 停在 README/项目级；本报告下沉到**函数级**，并对每一条给出「能抄 / 只能借算法 / 只能外部调用」的许可证判定。
>
> - 调研日期：2026-11-29
> - 方法：从 `raw.githubusercontent.com` 拉取真实源码（web_fetch 与本地 HTTP 抓取结合），下载到临时目录后本地 grep 定位函数与行号；**未 clone 仓库，未修改 `C:\BDTool\src`**（本次唯一写入是本文档）。
> - 行号基准：`SubtitleEdit@master`、`FFmpeg@master`、`truehdd@main`、`SUPer@main`、`avs2bdnxml@master`、`libass@master`、`ffsubsync@master`、`alass@master`、`thdmerge_1.2@main`、`delaycut@master`、`ProofPGS@main`、`tsMuxer@master`，均为 2026-11-29 抓取。
> - 本地现状基准：`src/Engine/DtsFile.cs`、`TrueHdFile.cs`、`PgsReader.cs`、`SilentAc3.cs`、`M2tsSplicer.cs`、`SupShift.cs`，以及 `sub2sup/sub2sup-main/src/sub2sup/{pgs,textsub,render}.py`。

---

## 0. TL;DR —— 5 个缺口的"最佳参考实现"排名

| # | 缺口 | 最佳参考（可直接用） | 次优/交叉验证 | 结论 |
|---|---|---|---|---|
| 1 | PGS 渲染质量 | **SubtitleEdit** 的 `ImageRenderer` + `BluRaySupPicture` + `BluRaySupPalette`（C#，MIT/Apache-2.0）——开源里唯一"文本→位图→PGS→HDR 调色板"闭环 | avs2bdnxml（GPL，SDR 编码器范本）、libass（ISC，AA/描边引擎）、SUPer（GPL，编码器模型/verifier） | **可直接移植**，是本次最大发现 |
| 2 | DTS-HD EXSS 容错 | **FFmpeg `libavcodec/dca_exss.c`**（LGPL，字段级重写） | `DtsFile.cs` 现状对比：缺 CRC、缺 `exss_size ≤ 可用长度`、缺 asset 长度累加越界、`coding_mode==1/2` 漏读 XLL/LBR 参数 | 只能**按字段重写**，不能复制代码 |
| 3 | TrueHD 坏流恢复 | **truehdd**（Apache-2.0，`parse_recovering` + `reset_for_next_major_sync` + 19 域 ~180 条 verify 规则） | FFmpeg `mlp_parse.c::ff_mlp_read_major_sync`（LSB-first 的 16-bit checksum）、`mlpdec.c::read_major_sync` | 恢复策略可**算法移植**；校验规则建议**进程调用** `truehdd verify --json` |
| 4 | 字幕整体偏移自动检测 | **ffsubsync**（MIT，FFT 互相关 + 黄金分割搜索帧率比） | alass（GPL，分段 DP，可给"逐句偏移"） | ffsubsync 的**算法可移植**（MIT），alass 只能进程调用 |
| 5 | 音轨延迟/同步 | **thdmerge 1.2**（GPL，时间轴交织 + `-t` 截断）、**delaycut**（GPL，帧级延迟/静音帧） | tsMuxer `setPtsOffset`（PTS 基准） | 都只能**借算法**；BDTool 现有 `M2tsSplicer` 的 `DelayMs/PTS 平移` 已接近 thdmerge，缺"短于/长于目标时间轴"的显式策略 |

---

## 1. SubtitleEdit（C#，MIT；`libse/BluRaySup/*` 为 Apache-2.0）★★★★★

- **URL**：https://github.com/SubtitleEdit/SubtitleEdit ｜ 语言 C# (.NET/Avalonia 5.x) ｜ Star ~15k
- **许可证（已核对原文）**：
  - 仓库 `LICENSE` 第 1–3 行：`MIT License / Copyright (c) 2026 Nikolaj Olsson` → 全仓库默认 MIT。
  - `src/libse/BluRaySup/BluRaySupPicture.cs` 文件头 1–18 行：`Copyright 2009 Volker Oth` + `Licensed under the Apache License, Version 2.0`（BDSup2Sub 血统，Nikse 转写 C#）。
  - `src/libuilogic/Export/ImageRenderer.cs`、`ExportHandlerBluRaySup.cs` **没有**文件头声明 → 归仓库 MIT。
  - 结论：**代码可并入 MIT 工程**；Apache-2.0 部分保留版权/NOTICE 即可。

### 1.1 它是唯一把"文本 → 位图 → PGS → HDR 调色板"打通的实现（这是 Q1 的答案）

管线三层，函数级路径如下（全部 C#，可逐函数搬）：

```
src/libuilogic/Export/ImageRenderer.cs
  GenerateBitmap(ImageParameter)                         :16     ← 入口
  RenderBitmap(ip, effects)                              :130    ← 排版总控
  MeasureLines(lines, fonts)                             :459    ← 逐行度量（含 <font size> 局部放大）
  GetBaselineOffsets(lineMetrics, lineSpacing)           :492    ← 行距
  RenderTextToCanvas(...)                                :577    ← 经典路径：shadow → outline → fill
  RenderTextWithEffects(...)                             :747    ← 高级特效（模糊阴影/发光/立体）
  RenderTextWithGlyphGeometry(...)                       :844    ← 用字形路径做变换
  PaintEffectLayers(...)                                 :996
  ForEachFontRun / MeasureTextWithShaping / DrawShapedText :1240/:1461/:1497  ← HarfBuzz 整形
  GetShapedTextPath                                      :1573   ← 把整形结果转 SKPath（描边用）
  ParseTextWithStyling / ParseTag                        :1648/:1785 ← ASS 风格标签解析
  ResolveTypeface / GetFallbackTypeface / FontSet        :352/:1451/:367

src/libse/BluRaySup/BluRaySupPicture.cs
  CreateSupFrame(pic, bmp, fontColor, fps, bottomMargin, margin, alignment, overridePos) :1521
  CreateSupFrame(pic, objects, fps, writeClear)          :1601   ← 多对象（重叠字幕）版本
  EncodeObjects(pic, objects)                            :1252   ← 每对象调色板 + RLE + 位置钳制
  EncodeImage(bm, palette, indexOffset)                  :160   ← PGS RLE 编码
  GetBitmapPalette / MedianCut / RefinePalette           :900/:615/:706 ← 中位切分量化
  PremultipliedPalette.Nearest                           :452    ← alpha 感知的最近色
  BuildPcs / BuildWds / BuildPds / WriteOds              :1338/:1366/:1389/:1423
  GetFadeSteps                                           :1081   ← 淡入淡出 → palette update 列表
  MillisecondsToPts / FrameToPts / UsesBt601 / GetFpsId  :1023/:1039/:1049/:921

src/libuilogic/Export/ExportHandlerBluRaySup.cs
  CreateParagraph / WriteParagraph                       :66/:71
  FlushPending / BridgeGapShorterThanHalfAFrame          :132/:166  ← 间隙 < 半帧时桥接
  WriteOverlapping / Compose / Merge                     :249/:355/:409 ← 重叠字幕合成 epoch
  MakeBluRaySupImage                                     :460

src/libse/BluRaySup/BluRaySupPalette.cs
  Rgb2YCbCr (BT.601/709)                                 :120–148
  Rgb2YCbCrHdr(r,g,b,whiteNits)                          :158    ← BT.709→BT.2020 + PQ ★
  PqEncode(nits)                                         :184    ← ST 2084 逆 EOTF
  SetHdrColor(index, color, whiteNits)                   :313
```

### 1.2 五个子问题（抗锯齿/描边/行距/组合字符/HDR）的具体做法

**(a) 抗锯齿有几档 alpha？**
PGS 规范里 alpha 是 8-bit，没有"档位"概念；真正的画质差异来自**渲染器的覆盖率精度**和**调色板量化策略**：
- SE 在 SkiaSharp 上**全路径 `IsAntialias = true`**（`ImageRenderer.cs:670, 685, 704, 718`），Skia 的解析覆盖率栅格器输出 8-bit alpha → 理论上 256 档。SE **不做 alpha 降档**。
- 真正"降档"发生在 PGS 位图 → 调色板：`EncodeObjects` 里每个对象最多 254 色（`MaxPaletteColors = 254`，`BluRaySupPicture.cs:59`），`PremultipliedPalette.Nearest`（:452）按**预乘色距**找最近色（`Distance` :530），即 AA 边缘的灰阶被量化到有限的 (R,G,B,A) 组合。对象间调色板总预算 255 项，超出时按"需求小的对象先满足、剩余额度再分配"（`EncodeObjects` :1273–1298，注释明说"一行纯白不该把旁边带抗锯齿的招牌的调色板砍半"）。
- 未量化的 alpha 仍逐项写到 PDS 第 5 字节：`BuildPds` :1412 `(byte)(alpha[i] * entryAlphaPercent[i] / 100)`。
- **对照**：avs2bdnxml/palletize.c 同为 254 色（`#define COLORS 254 /* One reserved for 100% transparent */`，:26）+ 16 叉 hexnode 量化树（`#define LEVELS 5`，:25）；libass 是 6-bit 子像素定位 + 256 级覆盖率（见 §4）。

**(b) 描边宽度**
- 关键实现细节（`ImageRenderer.cs:644–647` 注释 + :651–712）：**描边不是用 `SKPaint.Style=Stroke` 直接画字形，而是把字形取成 `SKPath`（`GetShapedTextPath` :1573），再用 `StrokeWidth = outlineWidth * 2`、`StrokeJoin/Cap = Round` 描路径，然后把 fill 叠在上面**——因为"通过字形栅格器描边会让细的水平描边整条消失（issue #12206）"。这是 PGS/位图字幕描边最容易踩的坑，直接抄这个手法即可。
- 阴影同理：先画 `shadowPath`（同宽描边 + 偏移 `shadowWidth`，:662–695），再画 outline，最后画 fill。
- 描边宽度本身来自 `ImageParameter.OutlineWidth`（`ImageParameter.cs`），由导出 UI 以"像素@目标分辨率"给出；`GetStyledSegmentGap`（:1516）处理带样式片段之间额外 0.17em 间距。

**(c) 行距**
`ImageRenderer.cs:172–174`：基线高 = `|Ascent| + |Descent|`（取字体 metrics），`lineSpacing = baseLineHeight * ip.LineSpacingPercent / 100.0`，再由 `GetBaselineOffsets`（:492）累加。**不是**用字体默认行高，因此 100% 时行间无额外空隙，与蓝光原盘观感一致。逐行度量 `MeasureLines`（:459）按行内最大字号算该行盒高（`<font size=..>` 只撑高自己那行）。

**(d) Unicode 组合字符 / 复杂脚本**
- SE 用 **SkiaSharp.HarfBuzz**（`ImageRenderer.cs:3` `using SkiaSharp.HarfBuzz;`）：`DrawShapedText`（:1497，内部 `new SKShaper(typeface).Shape(...)` :1501–1502）与 `MeasureTextWithShaping`（:1461，:1467–1468 同）走 HarfBuzz 整形，组合字符（combining marks）、连字、kerning 由 HarfBuzz 完成；`RenderTextWithEffects` 的 `ForEachFontRun`（:1240）里也有 shaper（:872–873）。`GetShapedTextPath`（:1573）拿整形后的字形路径，保证"测量/绘制/描边"三者一致。
- 字体回退：`GetFallbackTypeface`（:1451）+ `ForEachFontRun`（:1240）按码点逐字找回退 face（缓存 key 为 `(family, weight, width, slant, codepoint)`，:1228）；`ResolveTypeface`（:352）在 face 缺失时回退到 Skia 默认 face，避免 null typeface 触发 native crash（注释在 :349–351）。
- RTL：`StartsWithRightToLeft`（:1381）、`ReverseAndLatinOnly`（:1969）、`ReverseAndMirror`（:1407）——数字/拉丁段在 RTL 行内不参与反转。
- **对照**：libass 的做法见 §4（HarfBuzz + `ass_shaper`），`avs2bdnxml` 自身不做整形（交给 VSFilter/AviSynth）。

**(e) HDR（PQ/HLG 下的亮度映射）—— 这是 BDTool 目前最缺的一层**
`BluRaySupPalette.cs:151–179` 是完整答案，且注释直接写了依据（BT.2408 显示光映射、SDR 白按 BT.1886 显示后再缩放到 `whiteNits`）：

```csharp
// Rgb2YCbCrHdr :158
linearR = pow(r/255.0, 2.4)                      // sRGB → 线性（2.4 而非 2.2，贴合 BT.1886）
// BT.709 primaries → BT.2020 primaries（矩阵常数 0.6274/0.3293/0.0433 …）
pqR = PqEncode((0.6274*linearR + 0.3293*linearG + 0.0433*linearB) * whiteNits);
// BT.2020 NCL 矩阵 → YCbCr
y  = 0.2627*pqR + 0.6780*pqG + 0.0593*pqB;
cb = (pqB - y) / 1.8814;  cr = (pqR - y) / 1.4746;
// 8-bit limited range
Y  = round(16 + y*219);  Cb = round(128 + cb*224);  Cr = round(128 + cr*224);
```
`PqEncode`（:184）即 ST 2084 逆 EOTF：`m1=2610/16384, m2=2523/32, c1=3424/4096, c2=2413/128, c3=2392/128`。
调用点：`BluRaySupPicture.cs:1630–1632` `if (pic.HdrWhiteNits > 0) pal.SetHdrColor(...)`；UI 侧可选 100/150/203/250/300/400/500 nit，默认 **203**（`ExportImageBasedViewModel.cs:93–94`，属性名 `HdrWhiteNits`/`SelectedHdrWhiteNits`，并明确只对 BluRaySup 显示：:817）。

> **两个必须注意的实现细节（否则抄了也不对）**
> 1. **alpha 不做线性光补偿**：SE 只把"调色板颜色"转 PQ，alpha 原样保留（`SetHdrColor` :313 只改 Y/Cb/Cr）。半透明 AA 边缘在 PQ 域混合，视觉上会比线性光混合更亮。BDTool 若追求更准，应在 sRGB→线性后先按 alpha 合成到背景（原盘字幕一般是黑底），再 PQ 编码——这是 SE 也没做的优化点。
> 2. **HDR 只换调色板，不改位图**：因此同一个位图可同时用于 SDR/HDR 两条流，成本几乎为零。这正好适合 BDTool 的"同一份字幕多版本"场景。

### 1.3 与我们现有 `sub2sup`（Python）的逐项对比

| 维度 | 我们 `sub2sup/.../pgs.py` | SubtitleEdit | 差距结论 |
|---|---|---|---|
| HDR | `scale_luma(y, target_y)`（:222–228）**只把 Y 线性压到目标白**，无矩阵/无 PQ | `Rgb2YCbCrHdr` + `PqEncode`（:158/:184） | **必须换**。`scale_luma` 在 UHD 上只是"变暗"，播放机按 PQ 解读仍会偏色/偏亮 |
| 重叠字幕 | `write_sup`（:304）逐条独立 epoch，仅 `next_start > end` 才清屏 | `WriteOverlapping/Compose/Merge`（:249/:355/:409）按时间切片 + 双对象合成 | 重叠字幕（双语/特效）会互相顶掉 |
| 淡入淡出 | 无 palette update 显示集 | `GetFadeSteps`（:1081）+ `BuildPds`（:1389）+ `palette_version` | 缺一个功能维度 |
| 调色板 | `build_palette`（:231）**逐色直出**，未做量化/未限 255 | 中位切分 254 色 + 跨对象预算分配（:900/:1273） | AA 灰阶多时可能超 255 项（需核对 textsub 的颜色上限） |
| ODS 分片 | `_ods`（:270）chunk 60,000 B | `WriteOds`（:1423）`FirstOdsPayload=0xffe4` / `NextOdsPayload=0xffeb`（:1072–1073） | 60000 安全但非上界；大图会多切几段，合规 |
| 时间戳 | `emit`（:313）**PTS=DTS=同值**，每段都写 | `SegmentWriter`：**所有段用同一个显示集 PTS，DTS=0（unset）**，注释说明这是原盘形态、ffmpeg 把 DTS 0 当 unset、tsMuxeR 从 PCS 重算（:1459–1470） | 语义差异，需播放机实测 |
| BT.601/709 | `bt709 = video_height > 576`（:234） | `UsesBt601(height) => height>0 && height<720`（:1049） | 720p 及以上一致；576/480 一致 → 无实际差异 |
| 合成数 | `comp` 每段 +1，16-bit 回绕 | `CompositionNumbersPerParagraph = MaxFadeSteps+2`（:458），每字幕预留块 | 原盘更喜欢"预留块"，但非硬性 |

### 1.4 可移植性判定与改写要点

- **判定：可直接抄（MIT / Apache-2.0）**。建议整文件移植 `BluRaySupPicture.cs`（Apache-2.0 头保留）+ `BluRaySupPalette.cs` + `BluRaySupEncodedBitmap.cs` + `BluRaySupCompositionObject.cs`，以及 `ExportHandlerBluRaySup.cs` 的 `WriteOverlapping/Compose/Merge`。
- 改写要点：
  1. SkiaSharp 依赖可保留（BDTool 是 .NET；SkiaSharp 有 NuGet），比替换成 System.Drawing 更省事，且 `SKPath`/`SKShaper` 是描边/整形的关键。
  2. `BluRaySupPicture` 里有 `_lastEndTimeForWrite` 静态字段（:1054）——**有状态**，多线程导出时要改成实例字段（SE 自己也踩过 issue #16714，见 `ExportHandlerBluRaySup.cs:58–61` 注释）。
  3. `HdrWhiteNits` 只在 palette 层生效，注意把它接到 BDTool 的 UHD 判定（`DiscDiagnosis.cs`）上，而不是让用户手填。
  4. 移植后先与 sub2sup 做**逐显示集位图哈希 + 调色板条目逐字节**对拍，再切换。

---

## 2. SUPer（Python，GPL-3.0）★★★★☆ —— 编码器模型与合规验证器

- **URL**：https://github.com/cubicibo/SUPer ｜ Python ｜ Star ~53 ｜ `LICENSE` 第 1–2 行：`GNU GENERAL PUBLIC LICENSE Version 3` → **GPL-3.0**
- **可移植性：不能并入（GPL-3.0 传染）**，只能独立进程调用（`supercli.py`）或"算法重写"。

关键函数（`SUPer/` 包）：

| 文件 | 函数 | 解决的问题 |
|---|---|---|
| `encoder/engine.py:59` | `EpochEncoderEngine`，`shape_stream`:157 | 按帧时间轴把显示集排布成流（decode/acquire/present 三类节点） |
| `encoder/engine.py:238` | `insert_acquisition_after_palette_effects` | 调色板动画后必须补 acquisition，否则解码器状态错 |
| `encoder/engine.py:317` | `align_palette_updates` | palette update 显示集对齐到解码时间 |
| `encoder/engine.py:343` | `shift_forward_overlay` | 显示集提前送（`--ahead`），防丢事件 |
| `encoder/engine.py:485` | `filter_events` | 丢事件决策（缓冲区超限时保哪个） |
| `encoder/engine.py:868/916/979` | `_plan_bytestream` / `_encode_assets` / `_generate_bytestream` | 字节流规划与生成 |
| `codecctx.py:105` | `PGObjectBuffer`（`get_capacity`/`get_or_allocate`/`allocate_indexed`；`__MAX_SIZE = 4<<20`、`__MAX_SLOTS = 64`，:106–107） | PGS 解码器**对象缓冲容量 4 MiB / 64 槽**建模与复用 |
| `codecctx.py:60/81` | `DecoderPalette` / `ObjectSlot`（`reserve`/`is_available_at`/`version`） | 解码器端调色板/对象的**版本与存活期**建模 |
| `codecctx.py:159` | `PGEpochContext`（`register_object`:209 / `register_palette`:243 / `get_window_definition_segment`:264） | epoch 内段注册与 ID/版本分配 |
| `bytestream/segments.py:135/203/234/300/357/373` | `PCS`/`PDS`/`ODS`/`WDS`/`END`/`SegmentParser` | 段结构 + `fix_dts_at_start` 容错 |
| `bytestream/verifier.py:44/108/144/182/427` | `LeakyBuffer`（`SIZE = 1<<20`、默认码率 2 Mbps，:45/:50）/ `test_rx_bitrate` / `test_diplayset` / `is_compliant` / `check_pts_dts_sanity` | **PGS 解码器漏桶合规判定 + PTS/DTS 合理性** ★（`step`:59 按两段 DTS 差注入字节、扣掉 `len(payload)+13` 的 PES 开销，:66–68；`is_compliant`:182 汇总） |
| `display/palette.py:98/128/132` | `Palette` / `from_rgba_array` / `from_stacked_rgba` | 多套调色板堆叠（palette 序列动效） |
| `encoder/imgproc.py:49..185` | `QuantizerWrap`/`HexTreeWrap`/`QtzrWrap`/`PillowWrap`/`ImageQuantWrap` | 4 种量化器抽象（位图↔调色板） |
| `encoder/imgproc.py:268/295` | `solve_sequences` / `PaletteSequenceEffect` | 调色板动效的序列求解 |

- **对我们的价值**：`verifier.py` 是唯一现成的"PGS 合规验证器"（漏桶 + 每显示集预算 + PTS/DTS 检查）。GPL 不能抄代码，但**判定规则可重写**：把 `LeakyBuffer.step`（:59）与 `test_rx_bitrate`（:108）的语义（每段按解码时间消耗、按码率上限注入）用 C# 实现，就能在 BDTool 写出 SUP 后自检。
- 交叉验证用法：`supercli.py` 对同一份 BDN+PNG 出 SUP，与 sub2sup/SE 的三份输出做字节/丢事件对比。

---

## 3. avs2bdnxml（C++，GPL-3.0）★★★☆☆ —— "缓冲区受限的分图/切事件"范本

- **URL**：https://github.com/koroban/avs2bdnxml ｜ C++ ｜ Star ~26 ｜ `COPYING` 第 1–2 行 GPL v3 → **GPL-3.0，不可并入**

| 文件 | 函数 | 解决的问题 |
|---|---|---|
| `sup.c:58` | `rl_encode(im, w, h, crop, *len)` | PGS RLE 编码（与 SE `EncodeImage` 等价，可互校） |
| `sup.c:46` | `count(im,x,w,col)` | RLE 游程计数 |
| `sup.c:305` | `write_palette(..., colorspace)` | 调色板写出（**`colorspace` 参数决定 BT.601/709**） |
| `sup.c:516` | `write_subtitle(...)` | ★ 核心：把一张图排成 PCSS/WDS/PAL/IMG/MARK/PCSE，并计算**解码时间预算**：`frame_ts=(w*h*9+3199)/3200`、`window_ts_list[i]=(w*h*9+3199)/3200`、`decode_ts_list[i]=(w*h*9+1599)/1600`（:544–560） |
| `sup.c:649` | `write_composition` / `collect_si`:738 | 合成号、follower 判定（`start == follower_end` 视为逐帧跟随） |
| `palletize.c:26` | `#define COLORS 254`、`LEVELS 5` | 6 级八叉树量化，254 色留 1 给全透明 |
| `palletize.c:208/161/278` | `insert_color` / `reduce` / `get_palette` | 八叉树插入/剪枝/取色 |
| `auto_split.c:199` | `auto_split(p, c, ugly, even_y)` | 按 PG 缓冲区限制把一帧切成多个 crop（`-b buffer-opt`） |
| `auto_split.c:398/543` | `find_windows` / `enforce_even_y` | 合并窗口（≤2 窗口）、强制偶数 Y |
| `auto_split.c:28/152/139` | `auto_crop` / `score_rect` / `merge_rects` | 自动裁剪与矩形评分 |

- **价值**：`sup.c` 的 `frame_ts / window_ts / decode_ts` 是"带宽预算"的经典近似（按面积估解码时间），可作为 BDTool 写 SUP 前的预算检查；`auto_split` 的 `ugly`/`even_y` 是 UHD 大字幕多窗口布局的实用策略。
- **判定**：GPL → 只借算法；公式（面积×9/3200 之类）属事实性常数，可自由使用。

---

## 4. libass（C，ISC）★★★★☆ —— 排版/抗锯齿/描边的"标准答案"

- **URL**：https://github.com/libass/libass ｜ C ｜ Star ~1.2k ｜ `COPYING` 第 1 行 `ISC License` → **ISC（≈MIT，可商用/可移植）**

| 文件 | 函数 | 解决的问题 |
|---|---|---|
| `ass_render.c:89` | `ass_rasterizer_init(&engine, &rasterizer, RASTERIZER_PRECISION)` | 栅格器初始化；`RASTERIZER_PRECISION` 决定曲线细分精度 |
| `ass_render.c:42/47` | `#define SUBPIXEL_MASK 63` / `SUBPIXEL_ORDER 3` | **6-bit 子像素定位**（64 档）+ 覆盖率累积 → 256 级 AA |
| `ass_rasterizer.c:630/722` | `rasterizer_fill_level` / `ass_rasterizer_fill` | 解析覆盖率填充（非超采样，质量/性能优于 SSAA） |
| `ass_rasterizer.c:157/204/231` | `add_line` / `add_quadratic` / `add_cubic` | 贝塞尔按 `outline_error` 自适应细分 |
| `ass_outline.c:1489` | `ass_outline_stroke(result, result1, ...)` | **真·描边**（含 `draw_arc`:697 / `process_cubic`:1161 的圆角处理），比"膨胀位图"精确 |
| `ass_bitmap.c:68/149/205` | `ass_synth_blur` / `ass_outline_to_bitmap` / `ass_fix_outline` | 阴影模糊、轮廓→位图、outline/shadow 的 alpha 修正 |
| `ass_render.c:1234` | `ass_outline_construct` | 字形 outline 构造（缓存） |
| `ass_render.c:2253` | `pen.y += render_priv->settings.line_spacing` | **行距**（`ass_set_line_spacing`，与 SE 的 percent 语义不同：libass 是像素增量） |
| `ass_render.c:1984` | `ASS_HINTING_NONE` 时传真实字号 | 缩放渲染时避免 hinting 破坏抗锯齿 |
| `ass_shaper.c:158/626` | `init_features` / `shape_harfbuzz_process_run` | HarfBuzz 整形，特性 `vert/vkna/kern/liga/clig`（:161–169）；组合字符由 HarfBuzz cluster 处理 |
| `ass_render.c:1097–1099` | `border_style/border_x/border_y` | 3 种边框风格（outline / opaque box / box per line） |

- **对 BDTool 的用法**：
  1. **对拍**：用 libass 渲染同一条 ASS（同一字体、同一字号、同一分辨率）→ 与 sub2sup 的位图做 SSIM/差异图，定位描边宽度、字距、行距的偏差。ISC 许可，甚至可以做成内部工具链的一环。
  2. **若将来自研 ASS→PGS**：libass 是唯一现实后端（ISC 可 P/Invoke），但要注意它输出的是内存位图，需要自己接 PGS 编码（可参考 SE 的 `CreateSupFrame`）。
- **判定**：ISC → 可直接抄/链接；本项目短期建议"只对拍不替换"。

---

## 5. FFmpeg（LGPL-2.1）★★★★★ —— EXSS / TrueHD / AC-3 / PGS 的规格级参考

- **URL**：https://github.com/FFmpeg/FFmpeg ｜ C ｜ 各文件头均 `GNU Lesser General Public License v2.1+`
- **可移植性：不复制代码**（LGPL 传染到静态链接/衍生作品）；**字段级事实与算法可重写**（不受版权保护）。

### 5.1 `libavcodec/dca_exss.c`（DTS-HD EXSS 解析，Q2 的答案）

解析顺序（函数级，行号已核）：

| 行 | 代码 | 含义 |
|---|---|---|
| :378 | `int ff_dca_exss_parse(DCAExssParser *s, const uint8_t *data, int size)` | 总入口 |
| :393 | `skip_bits_long(&s->gb, 32)` / :396 `skip_bits(8)` / :399 `get_bits(2)` | sync / user bits / `exss_index` |
| :395 | `wide_hdr = get_bits1()` | 宽头标志 |
| :398 | `header_size = get_bits(8 + 4*wide_hdr) + 1` | 头长（bit 数随 wide_hdr 变） |
| :401 | `ff_dca_check_crc(avctx, &gb, 32+8, header_size*8)` | **EXSS 头 CRC 校验**（从 bit40 到 header_size*8）★ |
| :406 | `exss_size_nbits = 16 + 4*wide_hdr` | 尺寸字段位宽 |
| :409 | `exss_size = get_bits(exss_size_nbits) + 1` | 子流总字节 |
| :410 | `if (exss_size > size) → AVERROR_INVALIDDATA` | **子流声明长度 vs 实际可用长度** ★ |
| :424 | `npresents = get_bits(3)+1`；:433 `if (npresents>1) → PATCHWELCOME` | 多表现不支持（现实码流=1） |
| :438 | `nassets = get_bits(3)+1`；:441 `if (nassets>1) → PATCHWELCOME` | 多资产不支持（现实码流=1） |
| :450–460 | `active_exss_mask[i] = get_bits(exss_index+1)`，再 `skip(popcount*8)` | 表现→EXSS 掩码、资产掩码 |
| :463–478 | `mix_metadata_enabled` → 跳过 2、`spkr_mask_nbits=(get_bits(2)+1)<<2`、`nmixoutconfigs`、`nmixoutchs[i]=ff_dca_count_chs_for_mask(...)` | 混音元数据 |
| :471 | `offset = header_size`；循环：`asset_offset=offset; asset_size=get_bits(exss_size_nbits)+1; offset += size; if (offset > exss_size) → INVALIDDATA` | **资产长度累加 + 越界检查** ★ |
| :483 | `parse_descriptor(s, &assets[i])` | 资产描述符 |
| :488 | `set_exss_offsets(&assets[i])` | 各分量偏移（见下） |
| :506 | `ff_dca_seek_bits(&gb, header_size*8)` | **头部对齐检查（越过即 INVALIDDATA）** ★ |
| :60 | `parse_descriptor` | `descr_size=get_bits(9)+1; asset_index=get_bits(3)` |
| :91 | `if (get_bits_left(&gb) < text_size*8) return INVALIDDATA` | **附加文本长度越界检查** ★ |
| :105–122 | `pcm_bit_res=get_bits(5)+1; max_sample_rate=ff_dca_sampling_freqs[get_bits(4)]; nchannels_total=get_bits(8)+1` | 静态属性 |
| :129 | `if ((spkr_remap_nsets=get_bits(3)) && !spkr_mask_nbits) → INVALIDDATA` | **扬声器重映射需先有掩码** ★ |
| :139–155 | 每 remap set：`nch_for_remaps=get_bits(5)+1`，再 `remap_ch_mask=get_bits_long(nch_for_remaps)`、`skip(popcount*5)` | 重映射码 |
| :164–196 | DRC/DNC/mixing metadata（`drc_present`、dialnorm、embedded_stereo 的 DRC） | 动态范围元数据 |
| :203 | `coding_mode = get_bits(2)` | 编码模式 |
| :206–243 | mode0：`extension_mask=get_bits(12)` + 逐位读 size（CORE 14+1+sync、XBR/XXCH 14+1、X96 12+1、LBR、XLL、RSV16） | 多分量 |
| :245–247 | mode1：`extension_mask=XLL; parse_xll_parameters()` | 纯无损（MA 无 core）★ |
| :249–251 | mode2：`extension_mask=LBR; parse_lbr_parameters()` | 低码率 |
| :253–264 | mode3：辅助（skip 14、skip 8、sync 位） | aux |
| :266–268 | `if (extension_mask & XLL) hd_stream_id = get_bits(3)` | **DTS-HD stream id** |
| :25 | `parse_xll_parameters`：`xll_size=get_bits(exss_size_nbits)+1`；`xll_sync_present` → skip4、`xll_delay_nbits=get_bits(5)+1`、`xll_delay_nframes=get_bits_long(nbits)`、`xll_sync_offset=get_bits(exss_size_nbits)` | XLL 参数 |
| :50 | `parse_lbr_parameters`：`lbr_size=get_bits(14)+1`；sync 位 → skip 2 | LBR 参数 |
| :322 | `set_exss_offsets`：按 CORE→XBR→XXCH→X96→LBR→XLL 顺序累加，**每段 `if (size > 剩余) INVALIDDATA`** | 分量边界 |
| :306 | `if (ff_dca_seek_bits(descr_pos + descr_size*8))` → "Read past end of EXSS asset descriptor" | 描述符对齐 |

### 5.2 与 BDTool `src/Engine/DtsFile.cs` 的差异（**这是本轮最有价值的可执行发现**）

BDTool 已有 `TryParseExssSpan`（DtsFile.cs:433–607），字段顺序大体正确，但对比 FFmpeg 有 6 处容错缺口：

| # | FFmpeg 有 | BDTool 现状 | 后果 | 建议 |
|---|---|---|---|---|
| 1 | `ff_dca_check_crc` 校验 EXSS 头（:401） | **完全没有 CRC 校验** | 头损坏但长度字段"看起来正常"时会被当作 MA 接受 | 补 CRC-16（同 DTS core 的 poly `0x8005`），失败则降级为"未知扩展" |
| 2 | `exss_size > size` → 拒绝（:410） | 只判 `exssSize < headerSize || > 1<<20`（:447），**未与可用字节比较** | 截断流会把 `FrameSize` 当真，后续 `FindMarker` 落点全错 | 加 `exssSize <= avail`（`TryParseExss` 里已算 `avail`，:429） |
| 3 | `offset > exss_size` 逐资产检查（:471–488） | 只 `br.Take(sizeNbits)` 跳过每个资产长度（:478），**不累加/不检查** | 资产表声明越界时无法发现，且无法定位 core/xll 偏移 | 补累加 + 越界；顺便把 `asset_offset/asset_size` 存进 `ExssInfo` |
| 4 | `coding_mode==1` 调 `parse_xll_parameters`（:245–247） | `else if (codingMode == 1) extMask = ExssMaskXll;`（:586）**不读 xll_size/sync** | 后续 `hd_stream_id = Take(3)` **位错位**，MA 流的 `HdStreamId` 不可信 | 补 `xll_size` + sync 分支；mode2 同理补 `lbr_size` |
| 5 | `get_bits_left < text_size*8` → **立即**拒绝（:91） | `br.Skip(textSize*8)`（:496）：`Bits.Skip` 越界**会**置 `Bad`（DtsFile.cs:735–740），但要等到函数末尾 `if (br.Bad) return info.FrameSize > 0;`（:599）才生效，期间 `maxSr/nch/pcmBitRes` 已被读成 0 | 畸形流不会崩，但会把"已拿到的参数"污染成 0，且白跑一遍解析 | 在 `text_size` 前显式 `if (br.Pos + textSize*8 > limit) return info.FrameSize > 0;`；`br.Pos = descrStart + descrSize*8`（:597）同样要加边界判断（直接赋值不会置 `Bad`） |
| 6 | `spkr_remap_nsets && !spkr_mask_nbits` → 拒绝（:129） | 读 `nsets` 后直接 `nspk[i]=PopCount(Take(spkrMaskNbits))`（:511–514），mask=0 时 nspk=0 继续 | 与 FFmpeg 的语义分叉；后续字段可能整体错位 | 加同样的互斥检查，失败即 `return true`（已拿到 FrameSize 足够切帧） |

另外两条**行为**差异（不是 bug，但要知道）：
- FFmpeg 对 `npresents>1`/`nassets>1` 直接 `AVERROR_PATCHWELCOME`（不解析）；BDTool 选择"继续解析第一个资产"（:460–478）。对"只判断是否 MA + 取 hd_stream_id"的目标，BDTool 的方向是对的，但要在 `Warnings` 里注明。
- FFmpeg 的 `descr_size` 对齐用 `seek_bits`（越界报错）；BDTool 直接 `br.Pos = descrStart + descrSize*8`（:597）**不校验**。

### 5.3 `libavcodec/mlp_parse.c` + `mlpdec.c`（TrueHD major sync，Q3 的一半）

- `mlp_parse.c:63` `mlp_get_major_sync_size(buf, bufsize)`：TrueHD(0xBA) 基础 28 B，若 `buf[25]&1` 有扩展则 `size += 2 + extensions*2`（`extensions = buf[26]>>4`）——**MLP(0xBB) 固定 28，TrueHD 可变长**。BDTool 的 `MajorSyncBytes = 28` 常量对扩展头会读短。
- `mlp_parse.c:86` `ff_mlp_read_major_sync()`：
  - :93 先算 header_size，`:94` 检查 `gb->size_in_bits < header_size<<3` → "packet too short"；
  - :99–103 **`ff_mlp_checksum16(buffer, header_size-2)` 与尾部 `AV_RL16(buffer+header_size-2)` 比对** → 失败 `AVERROR_INVALIDDATA` ★（BDTool 没有这步）；
  - :105 `get_bits(24)!=0xf8726f` 校验同步字；:108 `stream_type`；
  - :111–149 分别解析 0xBB（MLP：group1/2 bits+samplerate、channel_arrangement）与 0xBA（TrueHD：ratebits、channel modifier、两组 channel map 5+13 bit）；
  - :151 `access_unit_size = 40 << (ratebits & 7)`、`access_unit_size_pow2 = 64 << (ratebits & 7)`；
  - :156–164 `is_vbr`、`peak_bitrate`、`num_substreams`、`substream_info`。
- `mlpdec.c:338` `read_major_sync()` 在上面的基础上再加语义校验：`group1_bits==0`、`group2_bits>group1_bits`、两组采样率不一致、`group1_samplerate==0/>MAX`、`access_unit_size>MAX_BLOCKSIZE`、`num_substreams==0`、MLP 只允许 ≤2 substream、`num_substreams>MAX_SUBSTREAMS` → 全部拒绝（:346–395）。
- `mlpdec.c:525` `read_restart_header()`：`:601–608` `lossless_check` 与上次 `lossless_check_data` 比对，不一致只告警（解码器可继续）。
- `libavcodec/mlp_parser.c:53` `mlp_parse()`：帧长 = 12 bit × 2（与 BDTool 的 `size = 12bit * 2` 一致），并用 major sync 校验决定是否接受帧。
- **对 BDTool `TrueHdFile.cs` 的具体建议**：
  1. `ApplyMajorSync`（:222）补 `ff_mlp_checksum16`（BDTool 已有 CRC 工具函数可用于 SilentAc3，见 `SilentAc3.Crc16`:464，poly 同族）；
  2. `MajorSyncBytes` 支持 TrueHD 扩展头（读 `buf[25]&1`/`buf[26]>>4`，与 FFmpeg 一致）；
  3. 现在只在 `!HaveParameters` 时读第一个 major sync（:196）——**中途 major sync 参数变化（无缝分支/采样率切换）不会更新**，建议每个 major sync 都解析并比对，差异写入 warnings；
  4. `DurationSeconds = Frames.Count * SamplesPerFrame / SampleRate`（:218）假设采样数恒定；建议用每个 AU 的 `SamplesPerFrame` 实际累加，并在参数变化处断开。

### 5.4 `libavcodec/ac3enc.c` / `ac3tab.c` / `pgssubdec.c`（旁证）

- AC-3 编码：`ac3enc.c:1659 ac3_output_frame_header`、`:661 compute_exp_strategy`（`exp_strategy_reuse_tab`:650）、`:727 encode_exponents_blk_ch`、`:2523 ff_ac3_encode_init`。帧长表在 `ac3tab.c`：`const uint16_t ff_ac3_frame_size_tab[38][3]` + `ff_ac3_bitrate_tab[19]`。
  - **BDTool 已经不需要它**：`SilentAc3.cs` 已自研完整静音 AC-3（`BuildFrame`:303、`WriteExponents`:428、`FillCrcs`:443、`Frmsizecod48`:216、`ChooseBandwidthCode`:240、`ExpGroups`:233），能力上超过 thdmerge 对伴轨的要求。**cross-check 建议**：用 ffmpeg 生成同码率静音帧，与 `SilentAc3` 输出做 BSI/CRC 字节对比即可。
- PGS 解码（与我们 `PgsReader.cs` 对拍）：`pgssubdec.c:162 decode_rle`、`:232 parse_object_segment`、`:334 parse_palette_segment`、`:396 parse_presentation_segment`、`:504 display_end_segment`、`:601 decode`。我们的 `PgsReader` 在"0xFF 透明 / alpha<14 / ODS 分片 / palette update 不带动 ODS"上都已对齐（§1.4 上一轮已核），可用 ffmpeg 导出的 `-c:s dvdsub`/位图做第三方对拍。

---

## 6. truehdd（Rust，Apache-2.0）★★★★★ —— TrueHD「工业级」解析/恢复/校验（Q3 的答案）

- **URL**：https://github.com/truehdd/truehdd ｜ Rust ｜ Star ~266 ｜ `LICENSE` 第 2–3 行 `Apache License Version 2.0` → **Apache-2.0（兼容 MIT，可移植但要留 NOTICE）**
- 结构：`truehd/`（库 crate：`src/process/parse.rs`、`src/structs/access_unit.rs`、`src/utils/diagnostic.rs`…）+ `src/cli/verify/{mod,report,severity,tally}.rs` + `src/cli/{decode,info,evo}.rs`

### 6.1 AU 分组与坏流恢复（我们最该抄的语义）

| 位置 | 函数/字段 | 语义 |
|---|---|---|
| `truehd/src/process/parse.rs:39` | `Parser::parse(frame) -> Result<AccessUnit>` | 正常解析 |
| `parse.rs:43` | `parse_inner` | `state.au_index/au_offset` 记录定位；**:49 `if !has_parsed_au && !frame.is_major_sync() → MissingInitialSync`**（"在读头之前就拒绝，因为读头会移动时序状态"）★ |
| `parse.rs:75` | `parse_recovering(frame) -> Option<AccessUnit>` | **坏流恢复主循环**：`if resyncing && !frame.is_major_sync() { 只更新 index/offset; return None }`；解析失败 → `record_parse_failure` → `reset_for_next_major_sync()` → `resyncing=true`；**恢复中的帧不解析、不产生新诊断** ★ |
| `parse.rs:106` | `record_parse_failure` | 把"结束 AU 的错误"记成带 `RuleId`+`Location(au_offset/au_index/bit_offset)` 的诊断（若 fail-level 检查已记录则不重复） |
| `parse.rs:307` | `reset_for_next_major_sync` | 保留配置（fail level/无缝分支容忍/FIFO 开关/required presentations）与累计测量值（峰值码率、max AU、总字节、branches），**只丢流状态** |
| `parse.rs:773` | `ParserState::reset_for_next_major_sync` | 用 `..Default::default()` 重建，显式保留"测量类"字段（:778–796） |
| `parse.rs:64–73` | 文档注释 | **配对 Decoder 必须同点 reset，否则状态静默分叉** —— 我们做"解析器 + 注入器"双协同时要照抄这条纪律 |
| `access_unit.rs:38/74/94` | `access_unit_length: u16` / `AccessUnit::read` | 12-bit 长度字段；`:134 au_end_pos_bit += length<<4`（即 ×2 字节）；`:130–131` 注释给出边界（FBA `<=2000`、FBB `<=768`） |
| `access_unit.rs:557/594` | `prev_access_unit_length<<8 > input_timing_interval*peak_data_rate` 等 | **AU 时长 vs 输入时序间隔**的一致性检查（DataRate/Timing 系列规则） |
| `access_unit.rs:459` | `fifo_duration = (length<<8).div_ceil(peak_data_rate)` | FIFO 占用时长估算 |

**与我们 `TrueHdFile.cs` 的差距**：
- BDTool 用**字节扫描重同步**（`Resync` + `MaxResyncScan = 1 MiB`，:47/:184–190），truehdd 用**下一个 major sync 边界恢复**（不猜字节位置）。前者能在任意坏点续上，但**会把伪帧头当帧**（BDTool 用 `requireNext` 缓解，:182）；后者更严格且不会时序漂移。建议：保留字节扫描作为最后手段，**优先跳到下一个 major sync**（4 字节 `F8 72 6F BA/BB` 且 major sync 头 checksum 通过），并把"跳过了多少 AU/多少字节"计量出来。
- BDTool 的 `Resyncs`/`SkippedBytes` 已有，但缺少 **AU 序号/bit 位置的诊断**，注入后做根因分析不够。

### 6.2 verify 规则全集（19 个域、约 180 条；可用于"注入后校验"）

来源：`truehd/src/utils/diagnostic.rs:97–270`（`rule_ids!` 宏，每条规则有稳定 ID `domain.rule`，`RuleId::domain/rule` :67–80，`Display` 实现 :272–276）。

| 域 | 条数 | 代表规则（ID 后缀） |
|---|---|---|
| `decode` | 7 | `recorrelator_positive_saturation`、`outputs_exceed_max_bits`、`unreadable_object_audio_metadata` |
| `extract` | 5 | `invalid_access_unit_length`、`substream_mismatch`、`parity_check_failed`、`invalid_substream_count`、`insufficient_data` |
| `parse` | 2 | `no_substream`、`invalid_substream_index` |
| `access_unit` | 18 | `missing_initial_sync`、`fba_sync_too_far`、`fbb_sync_too_far`、`misaligned_sync`、`nibble_parity`、`timing_too_short`、`timing_too_short_after_jump`、`timing_shorter_than_previous`、`timing_too_long`、`peak_data_rate_too_high`、`data_rate_exceeded`、`access_unit_too_long`、`fixed_rate_mismatch`、`hires_output_timing_mismatch`、`restart_gap_invalid` |
| `block` | 16 | `invalid_block_size_range`、`block_size_exceeds_au`、`block_data_bit_count_mismatch`、`huffman_positive_saturation`、`quantiser_step_too_large`、`substream_size_underflow` |
| `channel` | 5 | `filter_order_too_high`、`coeff_q_mismatch`、`drc_start_up_gain_too_large` |
| `extra_data` | 10 | `padding_not_zero`、`length_parity_failed`、`extra_data_too_long`、`evo_frame_overrun`、`evo_frame_padding_not_zero` |
| `filter` | 9 | `filter_a_order_too_high`、`invalid_coeff_q`、`filter_state_out_of_range` |
| `matrix` | 3 | `matrix_channel_too_high`、`frac_bits_too_high`、`invalid_lsb_bypass` |
| `restart_header` | 26 | `invalid_restart_sync_word`、`restart_header_crc_mismatch`、`lossless_check_mismatch`、`invalid_hires_output_timing_sequence`、`branch_advance_exceeds_75ms`、`channel_assign_duplicate`、`output_timing_mismatch` |
| `substream` | 14 | `crc_mismatch`、`parity_mismatch`、`substream_end_mismatch`、`sample_count_mismatch`、`too_many_zero_samples`、`unaligned_segment_end` |
| `sync` | 21 | `invalid_format_sync`、`invalid_audio_sampling_freq`、`invalid_major_sync_signature`、`major_sync_crc_mismatch`、`substream_count_mismatch`、`sixch_and_eightch_channel_assignment_mismatch` |
| `timestamp` | 2 | `invalid_sync_bytes`、`invalid_bcd_digit` |
| `fifo` | 4 | `substream0_depth_exceeded`、`group_depth_exceeded`、`whole_stream_depth_exceeded`、`underrun` |

配套：
- `src/cli/verify/mod.rs:23 cmd_verify`；`:139 access_unit` 逐 AU 走 `parse_recovering`，`:154` 决定 severity，`:204 report` 去重/限量（`max_per_rule`），`:225 finish` 汇总每规则计数；`:272 exit_with(Verdict)`。
- `src/cli/verify/report.rs:283 disc_validity()` + `:407 Verdict::of(...)`：给出 **`CONFORMANT, NOT DISC-AUTHORABLE`** 这类"码流合法但不可压盘"的判定；`:752 cumulative_fifo`、`:835 branch_points`、`:878 diagnostics` 报表分节。
- `src/cli/verify/report.rs:179 substream_cap()`（每声道 15,000 B 上限）、`:322 max_fifo_latency_ms` 等盘片约束。

- **可移植性**：Apache-2.0 → 代码可搬；但**更推荐进程调用**（`truehdd verify --json`），因为规则会随版本演进，而 BDTool 只需要"注入后是否合规 + 违规规则 ID + AU 定位"。这正好补上 BDTool 目前"注入后只自检字节守恒"的空白。

---

## 7. 字幕时间轴自动对齐（Q4）—— ffsubsync（MIT）与 alass（GPL）

### 7.1 ffsubsync（Python，MIT）：**首推**，算法可搬运

- **URL**：https://github.com/smacke/ffsubsync ｜ Python ｜ `LICENSE` 第 1 行 `Copyright 2019 Stephen Macke` + MIT 正文 → **MIT**
- 核心算法（`ffsubsync/aligners.py`）：
  - `FFTAligner.fit(refstring, substring)` :50 —— 把参考语音 VAD 序列与字幕时间轴都变成 **±1 的二值序列**（:55–57 `2*array-1`），补零到 2 的幂（:67–69），用 **FFT 互相关**求偏移：`ifft(fft(sub) * fft(flip(ref)))`（:70–74），`argmax` 得到 `best_offset_`（:45–48），偏移单位 = 采样点，而采样率是 **`SAMPLE_RATE = 100` Hz（即 10 ms 精度）**（`constants.py:7`）。
  - `MaxScoreAligner.fit_gss(refstring, subpipe_maker)` :111 —— **帧率自动检测**：对 `framerate_ratio ∈ [0.9, 1.1]`（`MIN/MAX_FRAMERATE_RATIO` :16–17）做**黄金分割搜索**（`golden_section_search.py::gss`，本地 `gss.py:1–75`），每次用某个 ratio 缩放字幕再算 FFT 相关分数，取分数最高者（:154–167 用 `max` 选，含 `--max-offset-seconds` 过滤 :156–159）。
  - 候选帧率比：`constants.py:9 FRAMERATE_RATIOS = [24/23.976, 25/23.976, 25/24]`；`DEFAULT_MAX_OFFSET_SECONDS=60`（:18）、`DEFAULT_FRAME_RATE=48000`（:11，音频采样率，非视频帧率）。
  - `subtitle_transformers.py`：`SubtitleShifter`（:14，常量偏移）、`VariableSubtitleShifter`（:30，**逐句偏移**，"alass-style piecewise alignment"）、`SubtitleScaler`（:62，帧率缩放）、`SubtitleMerger`（:86）。
  - `split_aligner.py:88 compute_split_offsets`（:88）—— 广告/剪辑造成分断时的分段偏移。
- **给 BDTool 的落地形态**：
  1. **算法移植（MIT 允许）**：C# 实现 10 ms 栅格 VAD → 补零到 2^n → 自己写 radix-2 FFT（或 `System.Numerics.Complex` 手写，几百行）→ 互相关取峰。60 s 偏移上限 → 6000 个滞后，10 分钟片约 36k 采样点，FFT 规模 65536/131072，C# 毫秒级可完成。
  2. **帧率检测**：黄金分割搜索 15–25 次，每次一次 FFT，可接受；也可直接用候选表 `[24/23.976, 25/23.976, 25/24]` 试算 3 次取最优（更快，覆盖 99% 场景）。
  3. **参考信号**：用 ffmpeg 抽音轨 → `aresample` 到 8 kHz 单声道 → 能量/过零率 VAD；ffsubsync 自己用 `webrtcvad`（`ffsubsync/ffmpeg_utils.py`），BDTool 已有 ffmpeg 调用链，可取巧。
  4. 输出：`(offset_seconds, framerate_ratio)`，再交给现有 `SupShift.Shift`（`src/Engine/SupShift.cs:78`）应用 —— 两者天然解耦。

### 7.2 alass（Rust，GPL-3.0）：逐句/分断偏移的最佳参考

- **URL**：https://github.com/kaegi/alass ｜ Rust ｜ Star ~1.5k ｜ `LICENSE` GPL v3 → **只能进程调用/借算法**
- 函数级：
  - `alass-core/src/lib.rs:81 align_nosplit(...)`（纯平移）、`:123 align(...)`（含分断）、`:158 get_split_rating`、`:184 get_nosplit_score`；
  - `alass-core/src/alass.rs:53 impl Aligner`：`:54 get_offsets_bounds`（偏移上下界）、`:70 align_constant_delta_bucket_sort`、`:155 align_constant_delta`、`:172 align_constant_delta_merge_sort`、`:361 align_with_splits`；
  - `alass-core/src/segments.rs`：DP 数据结构 `Segment<D>`:338、`FullSegment<D>`:356、`DifferentialRatingBufferBuilder`:239、`combined_maximum_of_dual_iterators`:1332 —— 分段最大权路径（"插入/删除分段"的罚分）。
- **算法思路（可重写）**：把时间轴切成候选分段边界；对每个 (段, 偏移) 计算评分（`ratio`/`overlap` 两种评分函数见 lib.rs:61/69）；用动态规划求"整段偏移 + 分段数惩罚"最优；`--split-penalty`（默认 7，0–1000）控制分断代价。
- **判定**：GPL → 进程调用（`alass-cli`）或按论文级思路自研；ffsubsync 的 `split_aligner.py` 也可作为分断的 MIT 参考。

---

## 8. 音轨延迟 / 交织 / 静音填充（Q5）

### 8.1 thdmerge 1.2（C++，GPL-3.0）：TrueHD+AC-3 交织的**全部源码只有 188 行**

- **URL**：https://github.com/filler56789/thdmerge_1.2 ｜ `thdmerge_1.2.cpp` ｜ `LICENSE` GPL v3
- 关键位置：
  - `next_ac3(buf, ac3_fd, out_fd)` :6 —— 用 `buf[4] & 0b00111110` 查 **AC-3 frmsizecod 帧长表**（:15–64，15 档 32→640 kbps），**不校验 0x0B77 同步**；
  - `next_truehd(buf, truehd_fd, out_fd)` :78 —— `length = 2 * (((buf[0]<<8)|buf[1]) & 0xfff)`（:87），与 BDTool 一致；
  - `main` :101 的交织循环 :154–180：**按时间轴推进**，`ac3_time += 0.032f`（:167）、`truehd_time += 1.0f/1200`（:178，= 40 样本/48 kHz ≈ 0.833 ms）；只要 `ac3_time <= truehd_time` 就先写 AC-3（:158），`-t` 时任一 EOF 立即 `break`（:163/:174），否则继续写长的直到双方 EOF。
- **交叉验证 BDTool `M2tsSplicer.cs`**：BDTool 用 `thdPts = BasePts + AudioDelayTicks + FrameIdx*Step`、`ac3Pts = BasePts + AudioDelayTicks + PairFrameIdx*PairStep`（:379–380）——按 **AU 索引** 推 PTS，比 thdmerge 的浮点累加更准（thdmerge 的 `1.0f/1200` 在 96 kHz/AU≠40 样本时会漂）。**但**：thdmerge 的 `-t` 语义（截断到短流）可直接对拍"目标时间轴更长/更短"的期望行为。
- 注意：thdmerge 的 AC-3 帧长表**只覆盖 32–640 kbps 的 15 档**（默认分支 return -1），且没有 `bsid` 校验；BDTool 的 `SilentAc3.Frmsizecod48` 覆盖更全。

### 8.2 delaycut（C++，GPL-3.0）：帧级延迟 + **预置静音帧**

- **URL**：https://github.com/darealshinji/delaycut ｜ `src/delayac3.cpp` / `src/frame.cpp` / `src/sil48.h` ｜ `COPYING` GPL v3
- 关键位置：
  - `Delayac3::delayFile` :84 分发；`delayac3` :706（AC-3）/`delayeac3` :171（E-AC-3）/DTS 分支 :1043；
  - **正延迟 = 插入静音帧**：`if(i64 == fileInfo->i64StartSilenceFrame) { for(...) writeac3frame(outputFile, fileInfo->silence[0]); }`（:778–786、:1043–1052）；
  - **静音帧从哪来**：`getac3info` :416，注释 `// Fill silence frame, If acmod or bitrate is not included, use first frame`（:594–597）——**直接把输入第一帧当静音模板**（保证 BSI/CRC 合法），另有 `sil48.h` 里预置的 `ac3_2channels[176]`、`ac3_6channels[432]`、`dts_768k_48[1006]`、`dts_1536k_48[2013]` 常量帧；帧长表 `FrameSize_ac3[256]`（:42）、`bitrate[64]`（:60）；
  - **负延迟 = 丢帧**（`WF_SKIP`）；CRC 修复 `crc = CRC_SILENCE`/`CRC_SKIP`（:189–191、:730–732）。
- **给 BDTool 的策略建议（Q5 答案）**：
  1. **源比目标长** → 按 AU 边界截断（TrueHD 用 12-bit 长度头走帧，AC-3 用 1536 样本/帧），并把截断量写进注入报告；不要留 PES 超尾（现有 `M2tsSplicer` 只加 Delay，未见显式截断）。
  2. **源比目标短** → 尾部补**合法静音 AU**：TrueHD 需要 major sync + 静音 substream（可用 `SilentAc3` 的思路，但要 TrueHD 帧结构，成本高）；**更稳的做法是补 AC-3 伴轨静音帧 + 在 CLPI/MPLS 里把轨时长标到目标长度**（伴轨本来只做兼容），主轨（TrueHD）不足的部分用"重复末 AU"或"gap 声明"处理，播放机对 gap 的容忍度取决于 spec —— 必须有实机验证。
  3. **gap 填充（中间空洞，如删广告造成）** → 现有 `M2tsSplicer` 用 `Due`/`PTS` 分离处理（`ClipPtAlignment.cs:52 DueShiftPts`），这正是"gap 不重写 PTS"的正确方向；参考 thdmerge 的 `-t` 与 delaycut 的 `i64StartSilenceFrame` 语义补 UI。
  4. **PTS 基准**：tsMuxer 的做法是**给所有流一个统一 `m_timeOffset`**（`tsMuxer/tsMuxer.cpp:127 setPtsOffset`，:129–131 `m_timeOffset`/`m_fixed_pcr_offset`/`m_prevM2TSPCR`；:605–606 每包 `curPts = internalClockToPts(pts) + m_timeOffset`），PCR 同步偏移（:946–950 `firstPtsShift`）。BDTool 的 `ClipPtAlignment` 已经测出"首个视频 PES 的 (ATS,PTS) 锚点"，思路一致。

### 8.3 TrueHD+AC-3 交织的"工业级"要求（综合 thdmerge + tsMuxer + truehdd）

- AC-3 伴轨码率 **≥ 64 kbps**、可静音单声道（`thdmerge_1.2/README.md:16–18` 原文，与 `thdmerge_1.2.cpp:114–116` 的 printf 同文）；
- 交织粒度必须是 **AU 边界**（thdmerge 天然是整帧读写）；
- 时长不一致必须显式选：截断（`-t`）/ 补静音 / 保留（播放机会截）；
- 交织后要用 `truehdd verify` + `ffprobe -count_frames` 双验证（truehdd 的 `access_unit.timing_*`、`fifo.*` 规则正好覆盖"交织导致的时序漂移"）。

---

## 9. ProofPGS（Python，GPL-3.0）★★★★☆ —— HDR/SDR 判据（QC 用）

- **URL**：https://github.com/matthane/ProofPGS ｜ `LICENSE.txt` GPL v3 → **只能借公式/阈值或进程调用**
- 关键位置：
  - `proofpgs/color.py:8 pq_eotf(E)`（PQ EOTF）、`:30 srgb_gamma`、`:39 _tonemap_rgb`（`clip`/`reinhard`）、`:55 decode_palette_hdr(entries, tonemap)`、`:120 decode_palette_sdr(entries)`；
  - `proofpgs/detect.py`：`_PQ_IMPLAUSIBLE = 0.75`（≈1000 nit，:51）、`_PQ_PLAUSIBLE = 0.65`（≈400 nit，:52）、`_Y_SDR_HIGH = 210`（SDR 黄 219/白 235，:55）、`_Y_HDR_HIGH = 170`（HDR 1000nit=181/参考白=143，:56）、`_MIN_ALPHA = 32`（:71）、`_HDR_MIN_CHANNEL = 0.55`（≈150 nit，:75）、`_HDR_SETTLE_MS = 500`/`_HDR_SETTLE_TOL = 0.015`（:82–83）、`PaletteDetector`（:155，只统计被位图引用的调色板项 :177）；
  - 判据核心（README + detect.py 注释：12–23）：彩色文字 SDR 金色 Y=178 在 PQ 解读下 R'≈0.92 → ~4800 nit，显然不是 HDR；真 HDR 文字 203 nit → R'≈0.58 → ~200 nit。
- **对 BDTool**：这是唯一可用来判"我们生成的 UHD 字幕调色板是否真的按 PQ 编码"的独立工具。**建议**：BDTool 写完 UHD SUP 后，调用 `proofpgs --mode validate`（或按上述阈值自实现，公式不受版权保护）做 QC —— 与 SE 的 `Rgb2YCbCrHdr` 形成"编码→自检"闭环。
- 参考：ProofPGS 的 `_Y_HDR_HIGH=170` 与 SE 默认白 203 nit 的 Y≈143 是同一量级，可直接作为回归基线。

---

## 10. 其余可对拍项（低优先级，但便宜）

| 项目 | 许可 | 可用的点 |
|---|---|---|
| **tsMuxer** (`tsMuxer/pgsStreamReader.cpp`、`textSubtitlesRender.cpp`、`tsMuxer.cpp:127 setPtsOffset`) | Apache-2.0 | PGS 读入 + SRT→PGS 渲染（SDR）+ 统一 PTS 偏移；**产物可当对拍样本** |
| **libpgs**（Rust，Apache-2.0/MIT 双许可） | 可直接参考 | `src/pgs/{display_set,rle,segment,payload}.rs`；`src/sup/`、`src/mkv/`（Cues 直跳）。Rust，建议只借设计（NDJSON 协议） |
| **oxideav-ac3**（Rust，MIT） | 可直接抄 | AC-3/E-AC-3 编码器；BDTool 已有静音编码，仅在需要"非静音伴轨"时才用 |
| **BDSup2Sub**（Java，Apache-2.0） | 借语义 | 延迟/帧率转换三种模式、缩放算法（bilinear/bicubic/Lanczos3）——PGS 重缩放画质参考 |

---

## 11. 五个必答问题（结论汇总）

### Q1：开源里"渲染 → PGS"最完整的实现是哪一段？抗锯齿/描边/行距/组合字符/HDR 怎么处理？

**SubtitleEdit**，三段代码构成闭环（全部 C#、MIT/Apache-2.0）：

1. 渲染：`src/libuilogic/Export/ImageRenderer.cs::GenerateBitmap`(:16) → `RenderBitmap`(:130) → `RenderTextToCanvas`(:577)
   - 抗锯齿：SkiaSharp 全路径 `IsAntialias=true`（:670/685/704/718），解析覆盖率 256 级；**不降 alpha 档**，质量损失只来自随后 254 色调色板量化（`BluRaySupPicture.GetBitmapPalette`:900 + `MedianCut`:615 + `PremultipliedPalette.Nearest`:452）。
   - 描边：**字形路径 + 双倍宽度 stroke**（`:644–647` 注释、`:651–712`；`StrokeWidth = outlineWidth*2`、Round join/cap），fill 覆盖内半圈 → 可见描边恰好等于设定宽度，且不会丢细横边（issue #12206）。
   - 行距：`baseLineHeight = |Ascent|+|Descent|`，`lineSpacing = baseLineHeight * ip.LineSpacingPercent/100`（:172–179）。
   - 组合字符：SkiaSharp.HarfBuzz `SKShaper`（:1461/:1497/:1573）+ 逐码点字体回退（:1451），RTL 数字/拉丁保护（:1969）。
2. 编码：`src/libse/BluRaySup/BluRaySupPicture.cs::CreateSupFrame`(:1521/:1601) → `EncodeObjects`(:1252) → `EncodeImage`(:160，完整 RLE 四类转义 + `00 00` 行尾) → `BuildPcs/BuildWds/BuildPds/WriteOds`(:1338/1366/1389/1423)。
3. HDR：`src/libse/BluRaySup/BluRaySupPalette.cs::Rgb2YCbCrHdr`(:158) + `PqEncode`(:184)，调用点 `BluRaySupPicture.cs:1630`；白点可选 100–500 nit，默认 203。
4. 多字幕合成：`src/libuilogic/Export/ExportHandlerBluRaySup.cs::WriteOverlapping`(:249)/`Compose`(:355)/`Merge`(:409)。

**补充实现**：avs2bdnxml `sup.c::write_subtitle`(:516) 的带宽预算公式、libass 的解析覆盖率栅格器（`ass_rasterizer.c:630`）与真描边（`ass_outline.c:1489`）、SUPer 的 `verifier.py` 合规判定。

### Q2：`dca_exss.c` 的解析顺序与边界检查？我们的实现漏了什么？

顺序见 §5.1 表（EXSS 头 → 静态字段 → 资产表 → 描述符 → 分量偏移 → 头对齐，逐段有边界检查）。**BDTool `DtsFile.cs` 漏掉的 6 条容错**：
1. EXSS 头 **CRC**（FFmpeg :401）；
2. `exss_size ≤ 实际可用字节`（:410）；
3. 每资产 `asset_size` 累加 + `offset > exss_size` 越界（:471–488）；
4. `coding_mode==1/2` 必须读 **XLL/LBR 参数**（:245–251）—— 否则 `hd_stream_id` 位错位；
5. descriptor `text_size` 的 `get_bits_left` 检查（:91）；
6. `spkr_remap_nsets && !spkr_mask_nbits` 互斥检查（:129）。
另外 `seek_bits` 越界（:506）与 `descr_size` 对齐（:315）BDTool 都是"直接改 pos、不校验"。
`wide_hdr` 我们处理正确（DtsFile:442–444）。

### Q3：truehdd 怎么处理 major sync 丢失/帧链断裂？verify 规则有哪些？

- 恢复：`Parser::parse_recovering`（parse.rs:75）——失败即 `reset_for_next_major_sync`（:307/:773，保留配置与累计测量，丢弃流状态），置 `resyncing`，**在下一个 major sync 帧之前跳过所有帧且不产生诊断**；初始无 major sync 直接 `MissingInitialSync`（:49）。**配对 Decoder 必须在同点 reset**（:64–73 注释）。AU 分组用 12-bit 长度字段（access_unit.rs:94，×2 字节）。
- 校验：19 域 ~180 条规则（§6.2 表），核心可用的：`sync.major_sync_crc_mismatch`、`access_unit.missing_initial_sync`/`fba_sync_too_far`/`fbb_sync_too_far`/`misaligned_sync`、`access_unit.timing_too_short|too_long`、`substream.crc_mismatch`/`parity_mismatch`/`sample_count_mismatch`、`restart_header.lossless_check_mismatch`、`fifo.underrun`；判定分 `Conformant / NonConformant / Disc-Authorable`（report.rs:283/407）。**建议把 `verify --json` 接进 BDTool 的注入后自检**。

### Q4：有没有开源实现做"自动检测字幕偏移"？

**有，ffsubsync（MIT）是可直接移植的答案**：±1 二值 VAD 序列 FFT 互相关（aligners.py:50–78，10 ms 精度）+ 黄金分割搜索帧率比 0.9–1.1（:111–129）+ 候选帧率表（constants.py:9）。**逐句偏移**用 alass（GPL，DP，alass.rs:53/361 + segments.rs:239/338）或 ffsubsync 的 `VariableSubtitleShifter`(:30)/`split_aligner.py:88`。落地：输出 `(offset, ratio)` → 交给现有 `SupShift.Shift`（SupShift.cs:78）。

### Q5：注入音轨时"目标时间轴比源短/长"怎么处理？

开源成熟策略（§8）：**统一 PTS 偏移**（tsMuxer `setPtsOffset`）+ **帧级截断/补静音**（thdmerge `-t`；delaycut `i64StartSilenceFrame`/`WF_SKIP`/`sil48.h` 预置静音帧）+ **AU 边界交织**（thdmerge 整帧读写）。BDTool 现状：`M2tsSplicer` 用 `DelayMs`+`AudioDelayTicks` 平移 PTS、`ClipPtAlignment.DueShiftPts` 只移排期不移 PTS（架构正确），但**未见"源长于/短于目标"的显式截断/补齐策略**，也没有 gap 声明。建议按 §8.2 的四条补齐，并用 `truehdd verify` + 实机播放验证。

---

## 12. 优先级 backlog（价值 × 成本，8–12 项）

> 评分：价值 1–5，成本 1–5（越小越省），优先级 = 价值/成本。**风险**指"做错会破坏现有产物/合规"的程度。

| # | 项 | 价值 | 成本 | 参考位置 | 预计改动 | 风险 |
|---|---|---|---|---|---|---|
| **1** | **UHD 字幕真 HDR 调色板**：用 SE `Rgb2YCbCrHdr`(:158)+`PqEncode`(:184) 替换 sub2sup `scale_luma`（pgs.py:222） | 5 | 1 | `se/BluRaySupPalette.cs`；调用点 `BluRaySupPicture.cs:1630` | 新增 `HdrPalette.cs`（约 120 行），`sub2sup/pgs.py::build_palette` 增加 `matrix/pq` 分支；UI 加白点 nit 选择（默认 203） | 低。颜色若算错会全片偏色 → 必须用 ProofPGS 判据回归（§9） |
| **2** | **DtsFile EXSS 6 条容错**（CRC/exss_size/asset 边界/coding_mode 1·2/text_size/remap 互斥） | 5 | 1 | FFmpeg `dca_exss.c:401/410/471/245/91/129` | 改 `TryParseExssSpan`（DtsFile.cs:433–607），`Bits` 增加左边界；`ExssInfo` 加 `AssetCount/AssetOffset` | 低。纯解析加固，失败只降级 |
| **3** | **TrueHD major sync 校验 + 动态参数**（checksum16、扩展头长度、每个 major sync 都解析、AU 时长校验） | 4 | 1.5 | FFmpeg `mlp_parse.c:86–166`、`mlpdec.c:338–395`；truehdd `access_unit.rs:557` | 改 `TrueHdFile.cs::ApplyMajorSync`(:222) + `Load` 循环(:180–199)；`Finish`(:207) 改累加实际样本 | 低。会让部分"以前能过"的流被标记为可疑 → 用白名单/降级 |
| **4** | **注入后校验闭环**：`truehdd verify --json` + `ffprobe -count_frames` + CLPI 时长三方比对 | 5 | 2 | truehdd `src/cli/verify/mod.rs:23`、`report.rs:283/407`；规则表 §6.2 | 新增 `Engine/TrueHdVerify.cs`（进程封装 + JSON 解析 + 规则→中文诊断映射）；接入 `InjectGuard`/`CompareReport` | 低（外部进程）；注意 truehdd 自述 experimental |
| **5** | **sub2sup 重叠字幕合成**（移植 `WriteOverlapping/Compose/Merge`） | 4 | 2.5 | `se/ExportHandlerBluRaySup.cs:249/355/409`；`BluRaySupPicture.CreateSupFrame(objects)`(:1601) | 重写 `sub2sup/pgs.py::write_sup` 的显示集规划：按时间切片 → 最多 2 对象 → epoch start 替代清屏 | 中。双语/特效字幕形态会变 → 需 20 条样例逐帧哈希对拍 |
| **6** | **sub2sup 输出规范对齐**：ODS 上界 0xFFE4/0xFFEB、DTS=0（或与 tsMuxeR/ffmpeg 一致性验证）、合成数预留块、palette version | 3 | 1 | `se/BluRaySupPicture.cs:1067–1073`、`:1459–1470`；`avs2bdnxml/sup.c:544–560` | 改 `pgs.py::_ods`(:270)、`emit`(:313)、`_pcs`(:244) | 低。但 DTS 语义需实机验证（不同播放机容忍度不同） |
| **7** | **字幕自动偏移（整体 + 帧率）**：ffsubsync 算法 C# 化 | 4 | 3 | `ffsubsync/aligners.py:50/111`、`constants.py:7/9/18` | 新增 `Engine/SubtitleSync/{Vad,Fft,Aligner}.cs`；UI 在 `SupShiftWindow` 加"自动检测" | 中。VAD 阈值需调；错误偏移会毁字幕 → 提供"检测值 + 置信度 + 预览" |
| **8** | **PGS 输出合规自检**（SUPer verifier 重写）：漏桶 + 每显示集预算 + PTS/DTS sanity | 3 | 2.5 | `SUPer/bytestream/verifier.py:44/108/144/182/427` | 新增 `Engine/PgsCompliance.cs`；接在 SUP 写出后（SupShift/注入路径） | 低（只报错不改流） |
| **9** | **音轨"短于/长于目标"策略**：显式截断 / 尾补合法静音 / gap 声明 | 4 | 2.5 | `thdmerge.cpp:154–180`（`-t`）；`delaycut/delayac3.cpp:778–786/594–597`、`sil48.h`；`tsMuxer.cpp:127` | 改 `M2tsSplicer`（`DelayMs` 旁加 `TruncateAtMs/FillPolicy`），`InjectGuard` 加时长校验 | 中高。会影响可播放性 → 必须实机 + truehdd 双验证 |
| **10** | **重缩放/帧率转换画质**：PGS 位图缩放算法（bilinear/bicubic/Lanczos3） | 2 | 2 | BDSup2Sub `SupImgScaler`（Java，Apache-2.0，语义参考）+ SE `BluRaySupPicture` 的 `PadToMinimumSize`(:1228)/`ClampPosition`(:1207) | 新增 `Engine/SupRescale.cs` | 低 |
| **11** | **libass 渲染对拍工具**（内部，不发布）：定位 sub2sup 描边/字距偏差 | 3 | 2 | libass `ass_render.c:577/89`、`ass_outline.c:1489`、`ass_bitmap.c:68` | `tools/RenderCompare`（ISC 可 P/Invoke） | 低。仅内部工具 |
| **12** | **AC-3 静音 vs 参考实现字节对拍**（现有能力的可信度加固） | 2 | 0.5 | FFmpeg `ac3enc.c:1659/2523`、`ac3tab.c ff_ac3_frame_size_tab` | 仅测试：`ffmpeg -f lavfi -i anullsrc` 生成同码率帧，与 `SilentAc3.Create` 比 BSI/CRC | 低 |

> **不建议做**：自研 AC-3 非静音编码（`SilentAc3` 已覆盖场景）、自研 ASS 排版引擎（用 libass 对拍即可）、移植 SUPer/avs2bdnxml 代码（GPL）。

---

## 13. 许可证矩阵与判定依据

| 项目 | 许可 | 依据（已读原文） | 可移植性 |
|---|---|---|---|
| SubtitleEdit（仓库） | **MIT** | `LICENSE` 1–3 行 `MIT License / Copyright (c) 2026 Nikolaj Olsson` | ✅ 内嵌 |
| SubtitleEdit `libse/BluRaySup/*` | **Apache-2.0** | `BluRaySupPicture.cs` 文件头 1–18 行（Volker Oth 2009 + Apache 2.0 + "converted to C# by Nikse"） | ✅ 内嵌（留版权/NOTICE） |
| SubtitleEdit `libuilogic/Export/*` | MIT（无文件头，随仓库） | `ImageRenderer.cs`/`ExportHandlerBluRaySup.cs` 第 1 行即 `using` | ✅ 内嵌 |
| SUPer | **GPL-3.0** | `LICENSE` 1–2 行 `GNU GENERAL PUBLIC LICENSE Version 3` | ❌ 仅独立进程 / 算法重写 |
| avs2bdnxml | **GPL-3.0** | `COPYING` 1–2 行 GPL v3 | ❌ 仅算法 |
| libass | **ISC** | `COPYING` 1–2 行 `ISC License / Copyright (C) 2006-2016 libass contributors` | ✅ 可链接/可移植 |
| FFmpeg | **LGPL-2.1** | `dca_exss.c` 头 6–12 行 "GNU Lesser General Public License … version 2.1" | ⚠️ 不复制；字段级重写 / 动态链接 / 进程 |
| truehdd | **Apache-2.0** | `LICENSE` 2–3 行 `Apache License Version 2.0`（另有 `NOTICE`） | ✅ 可移植；推荐进程调用 |
| ffsubsync | **MIT** | `LICENSE` 1 行 `Copyright 2019 Stephen Macke` + MIT 正文 | ✅ 算法可移植 |
| alass | **GPL-3.0** | `LICENSE` 1–2 行 GPL v3 | ❌ 仅进程 |
| thdmerge 1.2 | **GPL-3.0** | `LICENSE` 1–2 行 GPL v3 | ❌ 仅算法 |
| delaycut | **GPL-3.0** | `COPYING` / `sil48.h` 头 "DelayCut is free software … GPL v3" | ❌ 仅算法 |
| ProofPGS | **GPL-3.0** | `LICENSE.txt` GPL v3 | ❌ 仅公式/阈值或进程 |
| tsMuxer | **Apache-2.0** | 仓库 LICENSE（上一轮已核） | ⚠️ 停更，仅对拍 |
| libpgs | **Apache-2.0 OR MIT** | `LICENSE-APACHE` / `LICENSE-MIT` | ✅ 参考设计 |
| oxideav-ac3 | **MIT** | 仓库 LICENSE | ✅ 内嵌 |

> 判定原则：① **字段定义、表格、常数、公式**不受版权保护 → 可按规格重写；② **代码结构/注释/命名**受保护 → GPL/LGPL 项目不能逐行翻译；③ 独立进程调用不构成衍生作品（GPL 项目以此接入）。

---

## 14. 证据与不确定项

**已逐字核对（本地保存源码 + grep 行号）**：
- SubtitleEdit：`BluRaySupPicture.cs`(1738 行)、`BluRaySupPalette.cs`(436)、`ExportHandlerBluRaySup.cs`(511)、`ImageRenderer.cs`(2106)、`ImageParameter.cs`、`ExportTextTags.cs`、`BluRaySupParser.cs`(1362)、`LICENSE` 头。
- FFmpeg：`dca_exss.c`(515)、`mlp_parse.c`(170)、`mlpdec.c`(1479)、`ac3enc.c`(2576)、`pgssubdec.c`(713)、`ac3tab.c` 表名。
- truehdd：`parse.rs`、`access_unit.rs`、`sync.rs`、`diagnostic.rs`（规则宏全表）、`verify/{mod,report,tally}.rs`、`input.rs`。
- SUPer：`engine.py`、`codecctx.py`、`imgproc.py`、`segments.py`、`palette.py`、`verifier.py`（函数清单）。
- avs2bdnxml：`sup.c`、`palletize.c`、`auto_split.c`（函数清单 + 关键常数）。
- libass：`ass_render.c`、`ass_rasterizer.c`、`ass_outline.c`、`ass_bitmap.c`、`ass_shaper.c`（关键行）。
- ffsubsync：`aligners.py`（全）、`constants.py`、`subtitle_transformers.py`、`split_aligner.py`、`gss.py`。
- alass：`lib.rs`、`alass.rs`、`segments.rs`（公开 API/DP 结构）。
- thdmerge：`thdmerge_1.2.cpp`（**全文 188 行**）。
- delaycut：`delayac3.cpp`（关键段）、`sil48.h`、`COPYING`/头。
- ProofPGS：`color.py`、`detect.py`（阈值全表）。

**不确定项 / 需实测**：
1. `DtsFile.cs` 的 `coding_mode==1/2` 漏读 XLL/LBR 参数是否已在真实盘上造成 `HdStreamId` 错误——取决于 BDTool 是否真的消费该字段；建议加日志实测 3–5 张 MA 盘。
2. PGS 的 **DTS 语义**：SE 写 `DTS=0`（原盘形态，ffmpeg 视为 unset），sub2sup 写 `DTS=PTS`；不同播放机/复用器容忍度需实机验证（tsMuxeR/BD 播放机）。
3. `sub2sup` 的 `build_palette` 是否可能输出 >255 项（`textsub.py` 的颜色集合上限未在本轮确认）——若 >255 会产生非法 PDS，需加断言。
4. SE `ImageRenderer` 的 `HdrWhiteNits` 仅在 palette 层生效，**alpha 未做线性光补偿**——这是设计选择，是否要在 BDTool 修正需画质对比。
5. truehdd 自述 "Experimental / not for production"，其 `disc_validity` 规则的稳定性以 v0.6.3 为准；接入时把 JSON 版本号固定。
6. tsMuxer 已停止开发（2.7.0），仅作对拍样本来源。
7. 本报告行号以 2026-11-29 抓取为准，上游后续提交会使行号漂移；函数名比行号更稳定，移植时以函数名为锚。

**抓取地址样例**（便于复核）：
- `https://raw.githubusercontent.com/SubtitleEdit/SubtitleEdit/master/src/libse/BluRaySup/BluRaySupPicture.cs`
- `https://raw.githubusercontent.com/SubtitleEdit/SubtitleEdit/master/src/libuilogic/Export/ImageRenderer.cs`
- `https://raw.githubusercontent.com/SubtitleEdit/SubtitleEdit/master/src/libse/BluRaySup/BluRaySupPalette.cs`
- `https://raw.githubusercontent.com/FFmpeg/FFmpeg/master/libavcodec/dca_exss.c`
- `https://raw.githubusercontent.com/truehdd/truehdd/main/truehd/src/utils/diagnostic.rs`
- `https://raw.githubusercontent.com/cubicibo/SUPer/main/SUPer/bytestream/verifier.py`
- `https://raw.githubusercontent.com/koroban/avs2bdnxml/master/sup.c`
- `https://raw.githubusercontent.com/libass/libass/master/libass/ass_rasterizer.c`
- `https://raw.githubusercontent.com/smacke/ffsubsync/master/ffsubsync/aligners.py`
- `https://raw.githubusercontent.com/kaegi/alass/master/alass-core/src/alass.rs`
- `https://raw.githubusercontent.com/filler56789/thdmerge_1.2/main/thdmerge_1.2.cpp`
- `https://raw.githubusercontent.com/darealshinji/delaycut/master/src/delayac3.cpp`
- `https://raw.githubusercontent.com/matthane/ProofPGS/main/proofpgs/detect.py`
