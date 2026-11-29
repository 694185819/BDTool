# 菜单（IG）计划 —— 暂缓执行，仅记录

> 状态：**已记录，未开工**。等兼容性与核心功能稳定后再评估。
> 来源：`docs/newfeature-survey.md` 的 M1/M2 条目、第三次摸排结论。

## 现有布局

BDMV 的交互菜单由三部分组成：

```
IG 流（0x1400 或 0x1401）    在 m2ts 里，PGS 的变体：页面/按钮/图片/动画
HDMV 程序                     在 MovieObject.bdmv 里，按钮动作（JMP/CALL/PlayPL/SetButton…）
导航结构                      index.bdmv 的 FirstPlayback / TopMenu / 标题
```

我们目前**完全不处理菜单**：`NavParser` 只能只读解析 index/MovieObject/BDJO，`BdmvWriter` 只改 STN。

历史上做过又删掉的部分（供参考，不要重复踩坑）：

```
IgMenu.cs / IgIcsEditor.cs / IgRepack.cs / IgEncode.cs / IgTextEdit.cs（已删除）
踩过的坑：IG 重打时丢掉 PAT/PMT → 播放器崩溃
          包数不匹配破坏 CLPI → 填充/跳过空包保持总数一致后修复
```

## 开源参考（已核实）

### 读：`b-town-bit/hdmv-menus`（**MIT**，Rust + C API）

```
能力：读 IG 流的页面/按钮/图片，解释 HDMV 程序，算出每个按钮最终跳到哪个 playlist
价值：做"菜单只读体检"的现成后端
移植方式：C API 可 P/Invoke；Rust 也能编译成静态库
```

### 读写：`bdmvkit` 0.8（LGPL-3.0）

```
能力：首个开源完整 IG/导航生成器
      igs.py::ig_stream（IG 流生成）
      nav.py::Navigation / write_program（HDMV 程序）
      hdmv.py::jump_title / play_pl / set_button / movie_objects
验收方式：用 libbluray 回放校验
限制：LGPL → 只能外部进程调用，不能直接链进我们的 MIT 代码
```

## 三阶段计划（成本递增）

### 阶段 M1：菜单只读体检（1–1.5 周，低风险）

```
做什么：--menu <BDMV> <报告>
  · 列出每个 IG 流：页面数、按钮数、按钮矩形、图片资源
  · 列出每个按钮对应的 HDMV 程序与跳转目标 playlist
  · 标注异常：按钮跳转到不存在的 playlist、IG 流引用的 PID 不在 STN 里、程序引用越界
参考：b-town-bit/hdmv-menus
价值：用户改完盘后能验证"菜单还能用"；也是后续重绘的基础
风险：低（纯只读）
```

### 阶段 M2：菜单局部替换（3–4 周，中高风险）

```
做什么：替换 IG 流里的图片与文字，保持页面/按钮结构不变
  · 只改 ODS（图片）与调色板，不动 ICS/PCS 的布局
  · 包数保持恒定（历史上丢 PAT/PMT 的教训：重打时必须复制系统包）
参考：bdmvkit 的 igs.py 生成逻辑 + 我们自己的 IgRepack 历史代码
风险：中高（播放器兼容性靠实测）
前置：M1 完成
```

### 阶段 M3：从零制作菜单（2–3 个月，高风险）

```
做什么：给定背景图 + 按钮布局 + 动作，生成完整 IG 流 + MovieObject 程序 + index
参考：bdmvkit 0.8 的全套
风险：高（涉及 HDMV 虚拟机指令、IG 动画时序、与 BD-J 的互斥）
建议：这一阶段只在有明确需求时做
```

## 当前明确不做

```
· 改 BD-J 菜单（Java 应用在 JAR 里，需要反编译与重编译，超出工具范围）
· 在 UHD 盘上做菜单（UHD 的 IG 规格与 BD-J 混用更复杂，样本也少）
· 与菜单联动的"标题"编辑（index.bdmv 的标题表，属于另一个模块）
```

## 何时重启这个计划

```
触发条件（满足任一）：
  ① 用户明确要求菜单功能
  ② 兼容性列表里"M1 只读体检"被多次提到
  ③ 核心注入链路稳定（连续 3 个版本无结构性缺陷）
```

## 相关文档

```
docs/newfeature-survey.md       M1/M2 条目与成本估算
docs/compat-survey.md           盘结构兼容性（菜单相关的 IG 流变体）
docs/deep-bluray-repos.md       libbluray 的 bdjo_parse / mobj_parse 字段表
```
