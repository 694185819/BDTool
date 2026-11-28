# PGS / SUP 边界规则说明（移植自 SubtitleEdit）

本文记录 BDTool 在 `--sup` / `--sup-shift` 链路上补强的 PGS（`.sup`）边界规则：
规则从开源项目 **SubtitleEdit** 的 `src/libse/BluRaySup/` 移植/改写而来，许可证为
**Apache License 2.0**（与 BDTool 自身的 MIT 兼容，保留原始版权与许可声明）。

## 1. 来源与许可

| 项目 | 路径 | 许可 | 版权 |
|---|---|---|---|
| SubtitleEdit | [`src/libse/BluRaySup/BluRaySupParser.cs`](https://github.com/SubtitleEdit/subtitleedit/blob/master/src/libse/BluRaySup/BluRaySupParser.cs)、`BluRaySupPalette.cs` | Apache-2.0 | Copyright 2009 Volker Oth (0xdeadbeef)；C# 移植/修改 Nikse.dk@gmail.com |
| BDTool | `src/Engine/PgsReader.cs`、`src/Engine/SupShift.cs` | MIT | Copyright (c) 2026 BDTool contributors |

参考的上游实现包括：

- `BluRaySupParser.ParseBluRaySup` 的段循环、PDS/ODS/PCS 解析、`CompletePcs` 校验、EpochStart 清表；
- `BluRaySupParser.SupDecoder.DecodePalette` 的 `AlphaCrop = 14` 与“索引 0xFF 恒透明”约定；
- `BluRaySupParser.ParseOds` 的分片防御（首片 11 字节头 / 续片 4 字节头、`first_in_seq` / `last_in_seq`）；
- `BluRaySupParser.ParseBluRaySup` 末尾对 fade（同画面、只改调色板）显示集的合并思路。

> 说明：BDTool 的实现是**按规则重写**的独立代码（不包含 SkiaSharp/图像解码依赖），
> 只保留解析、校验与状态机部分；上游版权与许可声明在本文件与 `PgsReader.cs` 文件头中保留。

## 2. 移植的规则与实现位置

| # | 规则 | 实现 | 说明 |
|---|---|---|---|
| 1 | 调色板索引 **0xFF 恒为透明**（不论文件里的 T 值）；**T < 14 视为全黑** | `PgsReader.ProcessPds` / `PgsReader.MakePaletteEntry` | 0xFF 强制使用 `TransparentEntry`（T=0）；T<14 时 Y=16、Cb=Cr=128（limited-range 黑），`PgsPaletteEntry.IsBlack` / `Rgb` 反映该规则；`0xFF` 与 `T=0` 均满足 `IsTransparent`。 |
| 2 | **EpochStart 清空调色板表**（`palette_update_flag=0` 且 composition_state=EpochStart） | `PgsReader.BuildDisplaySets` | 新 epoch 的首个 PCS 到达时清空 `palettes` 与 ODS 对象表，避免上一个 epoch 的调色板/对象残留；未完成的 ODS 分片在此一并丢弃并记 warning。 |
| 3 | **PaletteUpdate 组忽略 ODS 相关校验**（PCS 带 `palette_update_flag`、无 ODS） | `PgsReader.BuildDisplaySets`（`pcs.PaletteUpdate` 分支） | 纯调色板更新组不因“没有 ODS / 引用的对象不存在”报错；标记 `PgsDisplaySet.IsPaletteUpdateOnly = true`。 |
| 4 | **ODS 分片防御**：按 `object_id`（+ `seq`）拼接；识别 `first_in_seq(0x80)` / `last_in_seq(0x40)`；不完整对象丢弃而不是崩溃 | `PgsReader.ProcessOds` / `ObjectAssembly.Build` | 首片 11 字节头（object_id/version/seq/长度/宽高），续片 4 字节头；分片按 `seq` 稳定排序后拼接；缺首片、缺末片、版本不一致、首片头过短都记 warning 并丢弃，不抛异常。对象缓存跨显示集保留，EpochStart 清空。 |
| 5 | **淡入淡出重复显示集合并**：连续多个 PCS 指向同一 `object_id` 且只改调色板时合并为“保留最后一个” | `PgsReader.MergeFadeDisplaySets` | 合并连续 `IsPaletteUpdateOnly` 且 object_id 列表相同的显示集，保留最后一帧（最终调色板）。**默认不在 `--sup-shift` 写路径启用**，以保持既有输出逐字节不变；需要时显式调用（见 §4）。 |
| 6 | **段长度自检**：`len` 字段与实际剩余字节不符时按实际可读长度处理并记 warning，不抛异常 | `PgsReader.ParseSegments` | 越界时截断到文件剩余字节，warning 含“按实际可读 N 字节截断处理”；截断后停止解析并交给出显示集收尾（缺 END 也记 warning）。`ParseSegmentsStrict` 仍保留严格抛异常路径给 `SupShift`。 |

## 3. 数据模型与 API（`src/Engine/PgsReader.cs`）

```csharp
public sealed class PgsSegment
{
    public long Pts;            // 段 PTS（90kHz）
    public long Dts;            // 段 DTS；0 = 源文件未设置
    public byte[] Bytes;        // [type][len_hi][len_lo][data...]（与旧结构一致）
    public byte Type;           // 0x14/0x15/0x16/0x17/0x80
}

public sealed class PgsDisplaySet
{
    public long Pts;                        // PCS 的 PTS
    public int PcsSegmentIndex;             // PCS 在原始 segment 列表里的下标
    public List<PgsSegment> Segments;       // 本显示集全部段（PCS…END）
    public int PaletteId;                   // PCS 的 palette_id_ref
    public bool IsPaletteUpdateOnly;        // 只有 PCS+PDS、无 ODS
    public bool HasOds;                     // 本显示集是否出现 ODS
    public List<int> ObjectIds;             // PCS 引用的 object_id
    public List<PgsObject> Objects;         // 本显示集内拼接完成的 ODS 对象
    public PgsPalette? Palette;             // 生效的调色板（已应用规则 1）
    public List<string> Warnings;           // 本显示集相关警告
    public PgsCompositionState CompositionState;   // Normal / AcquisitionPoint / EpochStart / EpochContinue
}

public sealed class PgsPalette
{
    public const int EntryCount = 256;
    public int PaletteId; public int Version;
    public IReadOnlyList<PgsPaletteEntry> Entries;
    public PgsPaletteEntry GetEntry(int index);
}

public sealed class PgsObject
{
    public int ObjectId; public int Version;
    public int Width; public int Height;
    public int DeclaredDataLength;     // 首片声明长度（只记录，不用于完整性判定）
    public bool IsComplete;            // 首片 + 末片都收到
    public int FragmentCount;
    public byte[] ImageData;           // 按 seq 拼接后的 RLE 位图数据
}

public static class PgsReader
{
    public static PgsDocument Read(string supPath);                                    // 容错全量解析
    public static List<PgsDisplaySet> ReadDisplaySets(string supPath, out List<string> warnings);
    public static List<PgsDisplaySet> ReadDisplaySets(byte[] supBytes, out List<string> warnings,
                                                      bool mergeFadeDisplaySets = false);
    public static List<PgsDisplaySet> MergeFadeDisplaySets(
        IReadOnlyList<PgsDisplaySet> sets, out int removedCount);                       // 规则 5
}
```

`--sup` 报告新增两行统计（无结构改动，只是追加字段）：

```
PGS    : 显示集 N / 有 ODS M / 纯调色板更新 K / 警告 W
PGS+   : EpochStart E / ODS 分片 F / 多片对象 O / 低alpha黑化项 A
```

## 4. `--sup-shift` 的兼容性策略

`--sup-shift` 必须保持“整组平移 / 整组丢弃”的既有行为，并且输出与改动前**逐字节相同**。
因此：

- `SupShift` 改用 `PgsReader.ParseSegmentsStrict` + `PgsReader.BuildDisplaySetsStrict` 的
  `PgsSegment` / `PgsDisplaySet` 模型，**严格校验与异常文案保持原样**（容错解析只用于
  `PgsReader.Read*`，避免写文件时产出半成品）；
- 规则 5 的“淡入淡出合并”是**显式 API**（`MergeFadeDisplaySets` / `ReadDisplaySets(..., mergeFadeDisplaySets: true)`），
  `--sup-shift` 默认不启用，保证既有输出逐字节不变。若后续确认零售 SUP 的 fade 需要合并，
  可在调用侧显式开启并单独回归。

## 5. 自检（`--selftest` K 组）

`Engine/SelfTest.cs` 新增 K1–K8（合成数据，不依赖外部素材）：

| 项 | 覆盖规则 |
|---|---|
| K1 | 0xFF 索引 T=255 仍解析为透明；文件入口与内存入口一致 |
| K2 | T=10 的索引按全黑处理（`IsBlack`、RGB=0x000000） |
| K3 | 两个 ODS 分片（seq 0/1）拼成一个对象，数据按 seq 顺序拼接 |
| K4 | 只有 PCS+PDS 的调色板更新组不报错，标记 `IsPaletteUpdateOnly` |
| K5 | 同 object 连续 3 个纯调色板 PCS：合并后剩 1 个（保留最后一帧调色板） |
| K6 | `len` 越界时截断解析并记 warning，不抛异常 |
| K7 | EpochStart 清空调色板，不继承上一个 epoch 的残留 |
| K8 | 缺 `last_in_seq` 的 ODS 对象被丢弃且不崩溃 |

## 6. 已知限制

1. **PGS 解码本身未移植**：本模块只做结构/调色板/对象解析，不生成位图（BDTool 不需要解码
   画面）；因此 `IsBlack` 等规则体现在调色板项与后续可选解码的输入上。
2. **ODS 分片默认在同一显示集内完成**：跨显示集延续的分片只在“首片未完成 → 到达新首片 /
   EpochStart / 文件结束”时按不完整丢弃；零售盘常见形态（同组内多片）已覆盖。
3. **`object_data_length` 只记录不校验**：实测不同封装工具口径不一致（常见为实际数据 +4），
   完整性以 `first_in_seq` + `last_in_seq` 为准；这与 SubtitleEdit 的判定一致。
4. **淡入淡出合并默认关闭**：为满足 `--sup-shift` 逐字节回归要求；需要时显式调用
   `MergeFadeDisplaySets`，合并只保留每组最后一帧调色板，会丢失中间渐变帧。
5. **`--sup` 统计会为每个显示集保留拼接后的 ODS 数据**：超大 SUP（数百 MB）统计时内存占用
   约为文件大小的 2 倍；`--sup-shift` 不启用该分析路径，无此开销。
