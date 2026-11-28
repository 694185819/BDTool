# Contributing to BDTool

感谢参与。本文说明本地构建、自检与代码结构；功能与命令说明见 [README.md](README.md)。

## 环境要求

- Windows（WPF 程序，`net10.0-windows`，仅 Windows 可构建）
- .NET SDK 10 或更高
- 可选：ImgBurn，仅 `--iso` 需要（见 [第三方组件](README.md#八第三方组件)）

## 构建

```powershell
cd src
dotnet build -c Release --nologo
```

产物在 `src/bin/Release/net10.0-windows/`。要在仓库根目录直接使用（导入流程里 `ImgBurn/` 等按相对路径解析），把产物拷到根目录：

```powershell
Copy-Item src\bin\Release\net10.0-windows\* . -Recurse -Force
```

## 自检

```powershell
BDTool.exe --selftest selftest.txt
```

覆盖 EpScan / MPLS STN / PlayListMark 章节标记 / CLPI ProgramInfo / InjectGuard / 时间轴 / 同步字节等核心算法：合成素材写在 `%TEMP%\bdtool_selftest\`，真实盘素材缺失时相关分组整组跳过、不算失败。退出码 0 表示全部通过，2 表示有失败项，失败原因（`✓` / `✗`）写在报告里。

调试单个环节时更快的入口：`BDTool.exe --help` 列全部命令，`--epscan` / `--dtsinfo` / `--sup` / `--pidscan` 可对单个文件做只读检查，`--diag` / `--verify` / `--compare` 适合改动 Engine 后做整盘回归。

## 代码结构

```
src/App.xaml.cs            命令行入口：参数分发、--help / --version / --selftest
src/MainWindow.xaml(.cs)   WPF 界面（不带参数时启动）
src/Engine/                核心算法（逐文件说明见 README「源码结构」）
src/Localization/          界面多语言文案（Strings）与显示翻译
src/Models/NewTrack.cs     待注入轨道描述
sub2sup/                   第三方字幕转 SUP 项目（MIT，独立维护）
```

改动建议：

- 解析类改动（`EpScan` / `MplsParser` / `ClpiRebuild`）优先补自检项，避免回归
- 注入前预检逻辑集中在 `InjectGuard`，新增拒绝条件时同步更新报告文案
- 日志走 `RunLog`，不要把 `Console.WriteLine` 混进构建流程

## 提交约定

- 一个提交做一件事；提交信息用祈使句概括，例如 `Fix: EP_map scan mishandles cross-packet AU`
- 改动 Engine 层请在 PR 描述里附上 `--selftest` 报告结论
- 不提交构建产物、日志、镜像与第三方软件：`bin/`、`obj/`、`*.pdb`、`BDTool.exe`、`run_*.log`、`*.iso`、`*.m2ts`、`tools/`、`ImgBurn/`、`*.rar`、`*.zip` 等已在 `.gitignore` 中
- 代码风格见 `.editorconfig`（UTF-8、4 空格、CRLF）

## 许可

本仓库代码以 MIT 发布，见 [LICENSE](LICENSE)。第三方组件版权归各自作者，`sub2sup/` 保留其原许可证。
