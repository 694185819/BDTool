using System.Globalization;
using System.IO;

namespace BDTool.Localization;

/// <summary>
/// 界面双语文本与语言状态（中文 / English）。
/// 不引入 .resx 或第三方库：全部文案集中在 <see cref="Map"/> 里，按 key 取当前语言的文本。
/// 语言选择持久化到 %APPDATA%\BDTool\settings.txt（键 UiLanguage=zh|en），
/// 与 MainWindow 原有的 settings.txt（LastOutput / Sub2SupSrc）共用同一个文件。
/// </summary>
public static class Strings
{
    public const string Zh = "zh";
    public const string En = "en";

    /// <summary>设置文件路径（与原有 ReadSetting/WriteSetting 的机制一致）。</summary>
    public static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BDTool", "settings.txt");

    private const string LanguageSettingKey = "UiLanguage";

    private static string _language = Zh;
    private static bool _initialized;

    /// <summary>当前语言："zh" 或 "en"。</summary>
    public static string Language => _language;

    public static bool IsZh => _language == Zh;

    /// <summary>语言切换完成（GUI 用它刷新全部界面文字）。</summary>
    public static event EventHandler? LanguageChanged;

    /// <summary>按 key 取当前语言文本；缺失的 key 原样返回，便于发现漏配。</summary>
    public static string T(string key)
    {
        if (Map.TryGetValue(key, out var v)) return IsZh ? v.Zh : v.En;
        return key;
    }

    /// <summary>取文本并做 string.Format（占位符 0、1… 两种语言一致）。</summary>
    public static string T(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, T(key), args);

    /// <summary>把外部语言标记规范化为 "zh"/"en"；无法识别时返回 null。</summary>
    public static string? Normalize(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return null;
        var v = lang.Trim().ToLowerInvariant().Replace('_', '-');
        if (v is "zh" or "zh-cn" or "zh-tw" or "zh-hans" or "zh-hant" or "cn" or "chinese" or "中文") return Zh;
        if (v is "en" or "en-us" or "en-gb" or "english" || v.StartsWith("en-", StringComparison.Ordinal)) return En;
        return null;
    }

    /// <summary>语言自称（语言下拉框固定显示，不随界面语言变化）。</summary>
    public static string LanguageSelfName(string? lang) =>
        Normalize(lang) == En ? "English" : "中文";

    /// <summary>系统区域默认语言：中文系统 → zh，其它 → en。</summary>
    public static string DetectSystemLanguage() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase) ? Zh : En;

    /// <summary>GUI 启动时初始化：优先用已保存的选择，否则按系统区域判断。只生效一次。</summary>
    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        _language = Normalize(ReadSetting(LanguageSettingKey)) ?? DetectSystemLanguage();
    }

    /// <summary>切换语言；persist=true 时写入设置文件（GUI 用户选择），命令行 --lang 不写盘。</summary>
    public static void SetLanguage(string? lang, bool persist = false)
    {
        var norm = Normalize(lang);
        if (norm == null) return;
        var changed = norm != _language;
        _language = norm;
        if (persist) WriteSetting(LanguageSettingKey, norm);
        if (changed) LanguageChanged?.Invoke(null, EventArgs.Empty);
        Proxy.RaiseAll();
    }

    // ---------- settings.txt 读写（与 MainWindow 共用同一份，保留其它键） ----------

    public static string? ReadSetting(string key)
    {
        try
        {
            if (!File.Exists(SettingsPath)) return null;
            foreach (var line in File.ReadAllLines(SettingsPath))
            {
                int i = line.IndexOf('=');
                if (i > 0 && line[..i].Trim() == key) return line[(i + 1)..];
            }
        }
        catch { }
        return null;
    }

    public static void WriteSetting(string key, string value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var dict = new Dictionary<string, string>();
            if (File.Exists(SettingsPath))
                foreach (var line in File.ReadAllLines(SettingsPath))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) dict[line[..i].Trim()] = line[(i + 1)..];
                }
            dict[key] = value;
            File.WriteAllLines(SettingsPath, dict.Select(x => $"{x.Key}={x.Value}"));
        }
        catch { }
    }

    // ---------- 引擎层中文枚举值的显示翻译（数据值本身不翻译） ----------

    private static readonly Dictionary<string, (string Zh, string En)> DisplayMap = new(StringComparer.Ordinal)
    {
        ["主视频"] = ("主视频", "Video"),
        ["主音轨"] = ("主音轨", "Primary audio"),
        ["次音轨"] = ("次音轨", "Secondary audio"),
        ["次视频"] = ("次视频", "Secondary video"),
        ["字幕"] = ("字幕", "Subtitle"),
        ["字幕/PIP"] = ("字幕/PIP", "Subtitle/PIP"),
        ["菜单"] = ("菜单", "Menu"),
        ["DV 增强层"] = ("DV 增强层", "DV enhancement layer"),
        ["音轨"] = ("音轨", "Audio"),
        ["单片盘"] = ("单片盘", "Single-clip disc"),
        ["肉酱盘"] = ("肉酱盘", "Seamless-branching disc"),
        ["3D 盘"] = ("3D 盘", "3D disc"),
        ["未知"] = ("未知", "Unknown"),
    };

    /// <summary>翻译引擎层的中文枚举值用于显示；未知值原样返回（不篡改数据）。</summary>
    public static string Display(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (!DisplayMap.TryGetValue(value, out var v)) return value;
        return IsZh ? v.Zh : v.En;
    }

    /// <summary>
    /// 翻译引擎层拼出来的复合显示文本（流属性、clip 表头、语言显示名等）：
    /// 中文模式原样返回；英文模式把已知中文片段替换成英文（只影响显示，不改数据）。
    /// </summary>
    public static string DisplayEngineText(string? value)
    {
        if (string.IsNullOrEmpty(value) || IsZh) return value ?? "";
        var s = value;
        foreach (var (zh, en) in EngineDisplayTokens)
        {
            if (s.Contains(zh, StringComparison.Ordinal))
                s = s.Replace(zh, en, StringComparison.Ordinal);
        }
        s = TrackCountPattern.Replace(s, "$1 track(s)");
        return s;
    }

    private static readonly System.Text.RegularExpressions.Regex TrackCountPattern =
        new(@"轨道 (\d+) 条", System.Text.RegularExpressions.RegexOptions.None);

    /// <summary>引擎输出里的中文片段 → 英文显示（仅在英文模式下替换，按顺序匹配）。</summary>
    private static readonly (string Zh, string En)[] EngineDisplayTokens =
    {
        // PlayItem.Header
        ("连接条件=", "connection="),
        ("时长 ", "duration "),
        // 编码（StreamEntry.Codec）
        ("PGS 字幕", "PGS subtitle"),
        ("IG 菜单", "IG menu"),
        ("文字字幕", "text subtitle"),
        ("未定义", "undefined"),
        ("未知", "unknown"),
        (" (次)", " (secondary)"),
        // 音频属性 / 语言显示名（StreamEntry.Attributes、LanguageName）
        ("单声道", "mono"),
        ("双声道", "dual mono"),
        ("立体声", "stereo"),
        ("多声道", "multichannel"),
        ("中文", "Chinese"),
        ("日语", "Japanese"),
        ("英语", "English"),
        ("韩语", "Korean"),
        ("法语", "French"),
        ("德语", "German"),
        ("西语", "Spanish"),
        ("意语", "Italian"),
        ("俄语", "Russian"),
        ("葡语", "Portuguese"),
        ("泰语", "Thai"),
    };

    // ---------- 供 XAML 绑定用的代理（DataTemplate 里的 ToolTip 等） ----------

    /// <summary>XAML 里用 {Binding Source={x:Static loc:Strings.Proxy}, Path=...} 绑定，切换语言时统一刷新。</summary>
    public static StringsProxy Proxy { get; } = new();

    public sealed class StringsProxy : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public string NewTrackLanguageTip => T("grid.newTrackLangTip");

        internal void RaiseAll() =>
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(string.Empty));
    }

    // ---------- 文案字典 ----------
    //
    // key 命名：main.* 主界面，grid.* 表格，status.* 状态栏，progress.* 进度消息，
    // tree.* 树节点，dlg.* 对话框，log.* 日志，help.* 命令行帮助，version.* 版本，
    // cli.* 命令行提示。占位符 {0}、{1}… 中英文必须一致。
    private static readonly Dictionary<string, (string Zh, string En)> Map = new(StringComparer.Ordinal)
    {
        // ==== 窗口 / 工具栏 ====
        ["window.title"] = (
            "BDTool 0.2 — 原盘编辑器（可直接把 BDMV 文件夹拖进窗口）",
            "BDTool 0.2 — Disc Editor (drop a BDMV folder onto this window)"),
        ["main.open"] = ("打开 BDMV 文件夹…", "Open BDMV Folder…"),
        ["main.openTip"] = (
            "选择包含 BDMV 的目录，或直接选 BDMV 本身；也可以把文件夹拖进窗口",
            "Select a folder containing BDMV (or the BDMV folder itself); you can also drag a folder onto the window"),
        ["main.notLoaded"] = ("未加载", "Not loaded"),
        ["main.hint"] = (
            "① 打开 BDMV　② 勾选删除 / 添加轨道　③ 开始构建　④ 封装 ISO",
            "① Open BDMV　② Check removal / add tracks　③ Start build　④ Build ISO"),
        ["main.language"] = ("语言", "Language"),
        ["main.noClip"] = ("—", "—"),
        ["main.addSub"] = ("添加字幕(SUP)…", "Add Subtitle (SUP)…"),
        ["main.addAudio"] = ("添加音轨…", "Add Audio Track…"),
        ["main.convert"] = ("字幕→SUP…", "Subtitle→SUP…"),
        ["main.convertTip"] = (
            "调用 sub2sup 把 ASS/SSA/SRT/VTT/VobSub 转成 PGS（UHD 配置，HDR 亮度 140）",
            "Convert ASS/SSA/SRT/VTT/VobSub to PGS via sub2sup (UHD profile, HDR brightness 140)"),
        ["main.replace"] = ("替换选中轨…", "Replace Selected Track…"),
        ["main.remove"] = ("移除", "Remove"),
        ["main.validate"] = ("校验", "Validate"),
        ["main.dual3d"] = ("3D 双路注入", "3D Dual-Path Injection"),
        ["main.dual3dTip"] = (
            "检测到 SSIF 时可用：m2ts 与 SSIF 两条播放路径用同一组新 PID 同时注入，并同时更新 2D / 3D 播放列表与 CLPI",
            "Available when SSIF is detected: inject the same new PIDs into both the m2ts and SSIF playback paths, updating 2D/3D playlists and CLPI at the same time"),
        ["main.build"] = ("开始构建…", "Start Build…"),
        ["main.buildTip"] = (
            "把原盘复制到输出目录，并写入删轨/新增轨道的结果",
            "Copy the disc to the output folder and apply the track removal/addition results"),
        ["main.newTrackCount"] = ("{0} 条", "{0} item(s)"),
        ["newTrack.title"] = ("新增轨道", "New Tracks"),

        // ==== 表格列头 ====
        ["grid.delete"] = ("删", "Del"),
        ["grid.typeCode"] = ("类型码", "Type Code"),
        ["grid.kind"] = ("归属", "Category"),
        ["grid.codec"] = ("编码", "Codec"),
        ["grid.language"] = ("语言", "Language"),
        ["grid.attributes"] = ("属性", "Attributes"),
        ["grid.file"] = ("文件", "File"),
        ["grid.mediaType"] = ("类型", "Type"),
        ["grid.delay"] = ("延迟(ms)", "Delay(ms)"),
        ["grid.resolution"] = ("分辨率", "Resolution"),
        ["grid.frameRate"] = ("帧率", "Frame rate"),
        ["grid.duration"] = ("时长", "Duration"),
        ["grid.size"] = ("大小", "Size"),
        ["grid.displayName"] = ("中名", "Name"),
        ["grid.newTrackLangTip"] = (
            "自动识别不可靠时可在这里选或直接输入（zho / 双语 / jpn 等）",
            "If auto-detection is unreliable, pick or type here (zho / bilingual / jpn, etc.)"),

        // ==== 状态栏 ====
        ["status.ready"] = ("就绪", "Ready"),
        ["status.discType"] = ("盘类型：{0}{1}", "Disc type: {0}{1}"),
        ["status.discNone"] = ("盘类型：—", "Disc type: —"),
        ["status.discFailed"] = ("盘类型：诊断失败", "Disc type: diagnosis failed"),
        ["status.ssifDetected"] = ("（检测到 SSIF）", " (SSIF detected)"),
        ["status.discTip"] = (
            "打开 BDMV 后自动诊断：单片盘 / 肉酱盘 / 3D 盘（检测到 SSIF 时可勾选「3D 双路注入」）",
            "Diagnosed automatically after opening BDMV: single-clip / seamless-branching / 3D disc (enable \"3D Dual-Path Injection\" when SSIF is detected)"),
        ["status.cancel"] = ("取消", "Cancel"),
        ["status.iso"] = ("封装 ISO…", "Build ISO…"),
        ["status.isoTip"] = (
            "把构建出来的目录封装成 UDF 2.50 的 ISO（会自动补 CERTIFICATE 并检查空间）",
            "Package the built folder into a UDF 2.50 ISO (auto-creates CERTIFICATE and checks free space)"),
        ["status.buildDone"] = ("构建完成", "Build complete"),
        ["status.buildFailed"] = ("构建失败", "Build failed"),
        ["status.buildError"] = ("构建异常", "Build error"),
        ["status.canceling"] = ("正在取消…", "Cancelling…"),
        ["status.isoDone"] = ("封装完成", "ISO build complete"),
        ["status.isoFailed"] = ("封装失败", "ISO build failed"),
        ["status.isoError"] = ("封装异常", "ISO build error"),

        // ==== 进度消息（BuildRunner / IsoRunner 传上来的中文串，在此按当前语言显示） ====
        ["progress.copy"] = ("复制盘结构", "Copying disc structure"),
        ["progress.dual3d"] = ("3D 双路注入中", "3D dual-path injection"),
        ["progress.remux"] = ("重封装中", "Remuxing"),
        ["progress.verify"] = ("校验", "Verifying"),
        ["progress.done"] = ("完成", "Done"),
        ["progress.iso"] = ("封装中", "Building ISO"),
        ["progress.verifyUdf"] = ("校验 UDF", "Verifying UDF"),

        // ==== 树节点 ====
        ["tree.playlists"] = ("播放列表 ({0})", "Playlists ({0})"),
        ["tree.piNode"] = ("PI → {0}.m2ts   {1}   {2} 轨", "PI → {0}.m2ts   {1}   {2} track(s)"),

        // ==== 文件对话框 ====
        ["dlg.openBdmvTitle"] = (
            "选择 BDMV 目录，或包含 BDMV 的上一级目录",
            "Select the BDMV folder, or its parent folder"),
        ["dlg.subFileTitle"] = (
            "选择字幕文件（ASS / SSA / SRT / VTT / VobSub / 单个 sub）",
            "Select a subtitle file (ASS / SSA / SRT / VTT / VobSub / single sub)"),
        ["dlg.subFileFilter"] = (
            "字幕文件 (*.ass;*.ssa;*.srt;*.vtt;*.idx;*.sub)|*.ass;*.ssa;*.srt;*.vtt;*.idx;*.sub|所有文件 (*.*)|*.*",
            "Subtitle files (*.ass;*.ssa;*.srt;*.vtt;*.idx;*.sub)|*.ass;*.ssa;*.srt;*.vtt;*.idx;*.sub|All files (*.*)|*.*"),
        ["dlg.supTitle"] = ("选择 PGS 字幕（.sup）", "Select PGS subtitles (.sup)"),
        ["dlg.supFilter"] = (
            "PGS 字幕 (*.sup)|*.sup|所有文件 (*.*)|*.*",
            "PGS subtitles (*.sup)|*.sup|All files (*.*)|*.*"),
        ["dlg.audioTitle"] = ("选择音轨文件", "Select audio track file(s)"),
        ["dlg.audioFilter"] = (
            "音轨 (*.ac3;*.eac3;*.dts;*.dtshd;*.dtsma;*.thd;*.truehd;*.flac;*.wav;*.m4a)|*.ac3;*.eac3;*.dts;*.dtshd;*.dtsma;*.thd;*.truehd;*.flac;*.wav;*.m4a|所有文件 (*.*)|*.*",
            "Audio tracks (*.ac3;*.eac3;*.dts;*.dtshd;*.dtsma;*.thd;*.truehd;*.flac;*.wav;*.m4a)|*.ac3;*.eac3;*.dts;*.dtshd;*.dtsma;*.thd;*.truehd;*.flac;*.wav;*.m4a|All files (*.*)|*.*"),
        ["dlg.replaceTitle"] = (
            "选择替换 0x{0:X4}（{1} {2}）的文件",
            "Select a file to replace 0x{0:X4} ({1} {2})"),
        ["dlg.replaceFilter"] = (
            "字幕或音轨 (*.sup;*.ac3;*.dts;*.dtshd;*.eac3;*.thd)|*.sup;*.ac3;*.dts;*.dtshd;*.eac3;*.thd|所有文件 (*.*)|*.*",
            "Subtitle or audio (*.sup;*.ac3;*.dts;*.dtshd;*.eac3;*.thd)|*.sup;*.ac3;*.dts;*.dtshd;*.eac3;*.thd|All files (*.*)|*.*"),
        ["dlg.outDirTitle"] = (
            "选择输出目录（会在其下创建 BDMV）",
            "Select the output folder (BDMV will be created inside)"),
        ["dlg.isoTitle"] = ("选择 ISO 输出路径", "Select the ISO output path"),
        ["dlg.isoFilter"] = ("ISO 镜像 (*.iso)|*.iso", "ISO image (*.iso)|*.iso"),

        // ==== 日志（GUI 自己写的流程提示 / 校验结论；引擎产出的技术明细保持中文） ====
        ["log.welcome"] = ("欢迎使用 BDTool 0.2", "Welcome to BDTool 0.2"),
        ["log.welcome1"] = ("  ① 打开或拖入包含 BDMV 的文件夹", "  ① Open or drag in a folder containing BDMV"),
        ["log.welcome2"] = (
            "  ② 左侧选播放列表，勾选要删除的轨道，或在下方「新增轨道」里添加字幕/音轨",
            "  ② Pick a playlist on the left, check tracks to remove, or add subtitles/audio under \"New Tracks\""),
        ["log.welcome3"] = (
            "  ③ 点「开始构建」选择输出目录（只会读取该目录，不会碰旁边的文件）",
            "  ③ Click \"Start Build\" and choose an output folder (only that folder is written; neighbouring files are untouched)"),
        ["log.welcome4"] = (
            "  ④ 构建完成后点「封装 ISO」生成可播放的光盘镜像",
            "  ④ When the build finishes, click \"Build ISO\" to create a playable disc image"),
        ["log.ready"] = (
            "就绪。点击「打开 BDMV 文件夹…」加载原盘。",
            "Ready. Click \"Open BDMV Folder…\" to load a disc."),
        ["log.versionNote"] = (
            "当前版本：只读浏览 + 轨道配置（尚不写盘）。",
            "This build: read-only browsing + track configuration (not written to disc yet)."),
        ["log.langChanged"] = ("界面语言已切换为 {0}", "UI language switched to {0}"),
        ["log.bdmvNotFound"] = ("未在「{0}」找到 BDMV 目录。", "No BDMV folder found under \"{0}\"."),
        ["log.bdmvRoot"] = ("BDMV 根目录：{0}", "BDMV root: {0}"),
        ["log.discType"] = ("盘类型：{0} — {1}", "Disc type: {0} — {1}"),
        ["log.discFail"] = ("盘类型诊断失败：{0}", "Disc type diagnosis failed: {0}"),
        ["log.stream"] = ("STREAM：{0} 个 m2ts，合计 {1:F2} GB", "STREAM: {0} m2ts file(s), {1:F2} GB total"),
        ["log.noPlaylist"] = ("缺少 PLAYLIST 目录，无法继续。", "PLAYLIST directory missing; cannot continue."),
        ["log.playlistCount"] = ("PLAYLIST：{0} 个播放列表", "PLAYLIST: {0} playlist(s)"),
        ["log.parseFail"] = ("  ✗ {0}  解析失败：{1}", "  ✗ {0}  parse failed: {1}"),
        ["log.loadDone"] = ("完成：成功 {0} 个，失败 {1} 个。", "Done: {0} succeeded, {1} failed."),
        ["log.selected"] = ("选中 {0}：{1} {2}", "Selected {0}: {1} {2}"),
        ["log.sub2supMissing"] = ("✗ 未找到 sub2sup 源码目录： {0}", "✗ sub2sup source directory not found: {0}"),
        ["log.sub2supHint"] = (
            "   可在 settings.txt 里设置 Sub2SupSrc=<src 目录>",
            "   Set Sub2SupSrc=<src folder> in settings.txt"),
        ["log.sub2supCall"] = (
            "调用 sub2sup：{0} → PGS（UHD 配置，{1} fps，HDR 亮度 140）…",
            "Calling sub2sup: {0} → PGS (UHD profile, {1} fps, HDR brightness 140)…"),
        ["log.pythonFail"] = ("✗ 无法启动 python", "✗ Failed to start python"),
        ["log.convertFail"] = ("✗ 转换失败：", "✗ Conversion failed:"),
        ["log.convertDone"] = ("✔ 转换完成：{0}", "✔ Conversion complete: {0}"),
        ["log.convertError"] = ("✗ 调用 sub2sup 失败：{0}", "✗ sub2sup call failed: {0}"),
        ["log.addSub"] = ("＋ 字幕 {0}", "＋ Subtitle {0}"),
        ["log.subLang"] = (
            "   语言自动识别：{0}（{1}）  延迟 0 ms",
            "   Auto-detected language: {0} ({1})  delay 0 ms"),
        ["log.subInfo"] = (
            "   分辨率 {0}  帧率 {1}  时长 {2}  段数 {3}",
            "   Resolution {0}  frame rate {1}  duration {2}  segments {3}"),
        ["log.addAudio"] = (
            "＋ 音轨 {0}  语言 {1}  大小 {2}（参数探测将在封装阶段接入）",
            "＋ Audio {0}  language {1}  size {2} (parameter probing will be added at packaging time)"),
        ["log.removeTrack"] = ("－ 移除 {0}", "－ Removed {0}"),
        ["log.warnSupSize"] = (
            "   ⚠ 字幕 {0}×{1} 与主片 {2}×{3} 不一致（UHD 盘通常需要 3840×2160）",
            "   ⚠ Subtitle {0}×{1} differs from main video {2}×{3} (UHD discs usually need 3840×2160)"),
        ["log.warnSupFps"] = (
            "   ⚠ 字幕帧率 {0} 与主片 {1} 不一致",
            "   ⚠ Subtitle frame rate {0} differs from main video {1}"),
        ["log.warnSupDur"] = (
            "   ⚠ 字幕时长 {0} 超过主片 {1}",
            "   ⚠ Subtitle duration {0} exceeds main video {1}"),

        // ==== 校验（F5） ====
        ["log.validateHeader"] = ("=== 校验 ===", "=== Validation ==="),
        ["log.needPlaylist"] = ("✗ 请先在左侧选中一个播放列表", "✗ Select a playlist on the left first"),
        ["log.needTracks"] = ("✗ 还没有新增轨道", "✗ No new tracks yet"),
        ["log.noMainVideo"] = ("✗ 没找到主视频流", "✗ Main video stream not found"),
        ["log.mainVideo"] = (
            "主片：{0}.m2ts  {1}  {2}×{3} @ {4:0.###} fps  {5}",
            "Main video: {0}.m2ts  {1}  {2}×{3} @ {4:0.###} fps  {5}"),
        ["log.mainSize"] = (
            "主片体积 {0:F2} GB，平均码率 {1:F2} Mbps",
            "Main video size {0:F2} GB, average bitrate {1:F2} Mbps"),
        ["log.trackBitrate"] = (
            "  {0}：{1} / {2} → {3:F2} Mbps",
            "  {0}: {1} / {2} → {3:F2} Mbps"),
        ["log.warnLang"] = (
            "  ⚠ {0} 语言未识别，默认 und（建议手动改成 zho/jpn/eng）",
            "  ⚠ {0}: language not detected, defaulting to und (consider setting zho/jpn/eng manually)"),
        ["log.errRes"] = (
            "  ✗ {0} 分辨率 {1}×{2} ≠ 主片 {3}×{4}",
            "  ✗ {0}: resolution {1}×{2} ≠ main video {3}×{4}"),
        ["log.errFps"] = (
            "  ✗ {0} 帧率 {1} ≠ 主片 {2:0.###}",
            "  ✗ {0}: frame rate {1} ≠ main video {2:0.###}"),
        ["log.errDur"] = ("  ✗ {0} 时长超出主片", "  ✗ {0}: duration exceeds main video"),
        ["log.warnDelay"] = (
            "  ⚠ {0} 延迟 {1} ms 偏大，请确认是否填错单位",
            "  ⚠ {0}: delay {1} ms looks large; check the unit"),
        ["log.bitrateBudget"] = (
            "码率预算：视频 {0:F2} + 新增 {1:F2} = {2:F2} Mbps（UHD 上限 128 Mbps）",
            "Bitrate budget: video {0:F2} + added {1:F2} = {2:F2} Mbps (UHD limit 128 Mbps)"),
        ["log.bitrateOver"] = ("  ✗ 总码率超限", "  ✗ Total bitrate over the limit"),
        ["log.validatePass"] = ("✓ 校验通过", "✓ Validation passed"),
        ["log.validatePassWarn"] = ("✓ 校验通过，{0} 条警告", "✓ Validation passed with {0} warning(s)"),
        ["log.validateFail"] = ("✗ 校验未通过：{0} 个错误", "✗ Validation failed: {0} error(s)"),

        // ==== 构建计划（F6） ====
        ["log.planHeader"] = (
            "=== 构建计划（干跑，不写盘）===",
            "=== Build plan (dry run, no writes) ==="),
        ["log.planNeedLoad"] = (
            "✗ 请先加载原盘并选中播放列表",
            "✗ Load a disc and select a playlist first"),
        ["log.planNoTracks"] = ("✗ 没有新增轨道", "✗ No new tracks"),
        ["log.planSource"] = ("源盘      : {0}", "Source    : {0}"),
        ["log.planPlaylist"] = ("播放列表  : {0}（{1}）", "Playlist  : {0} ({1})"),
        ["log.planClip"] = (
            "主片片段  : {0}.m2ts（{1}，{2} 轨）",
            "Main clip : {0}.m2ts ({1}, {2} track(s))"),
        ["log.planOrder"] = (
            "轨道追加顺序（拼在当前 STN 表末尾，原有轨道序号不变）：",
            "Track append order (appended at the end of the current STN table; existing track numbers unchanged):"),
        ["log.planTrack"] = (
            "  #{0}  {1}  {2}  语言={3}  延迟={4}ms",
            "  #{0}  {1}  {2}  language={3}  delay={4}ms"),
        ["log.planFiles"] = ("将改写的文件：", "Files to rewrite:"),
        ["log.planFile1"] = (
            "  STREAM/{0}.m2ts        重新封装（视频与既有音轨原样 copy，不重编码）",
            "  STREAM/{0}.m2ts        remux (video and existing audio copied as-is, no re-encode)"),
        ["log.planFile2"] = (
            "  CLIPINF/{0}.clpi       ProgramInfo 增加流条目 + EP_map 全表重算",
            "  CLIPINF/{0}.clpi       add stream entries to ProgramInfo + recompute the whole EP_map"),
        ["log.planFile3"] = (
            "  PLAYLIST/{0}          STN 追加 {1} 条，其余字段不动",
            "  PLAYLIST/{0}          append {1} STN entries; other fields untouched"),
        ["log.planNotes"] = ("注意：", "Notes:"),
        ["log.planNote1"] = (
            "  · 本盘主片含 Dolby Vision 增强层（0x1015），封装时必须保留并与 0x1011 同步",
            "  · The main clip has a Dolby Vision enhancement layer (0x1015); it must be preserved and kept in sync with 0x1011"),
        ["log.planNote2"] = (
            "  · 成品默认写为 ISO（UDF 2.50），中间产物为 BDMV 文件夹",
            "  · The final output is an ISO (UDF 2.50); the intermediate is a BDMV folder"),
        ["log.planNote3"] = (
            "  · 输出目录建议放在 G 盘（需约 170 GB 余量）",
            "  · Put the output on drive G (about 170 GB free is recommended)"),
        ["log.planTodo"] = (
            "当前版本尚未执行封装。下一步接入封装管线。",
            "Packaging is not performed in this build. The packaging pipeline comes next."),

        // ==== 替换 / 构建 / ISO ====
        ["log.replaceNeedPlaylist"] = ("请先选中一个播放列表", "Select a playlist first"),
        ["log.replaceNeedStream"] = (
            "请先在轨道表里选中要替换的轨道",
            "Select the track to replace in the track table first"),
        ["log.replaced"] = (
            "替换 0x{0:X4}（{1}）← {2}  语言 {3}",
            "Replaced 0x{0:X4} ({1}) ← {2}  language {3}"),
        ["log.needLoad"] = (
            "请先加载原盘并选中播放列表",
            "Load a disc and select a playlist first"),
        ["log.nothingToDo"] = (
            "没有要做的事：既没勾选删除，也没添加轨道",
            "Nothing to do: no tracks marked for removal and no tracks added"),
        ["log.badLangCode"] = (
            "  ⚠ 语言码“{0}”不是 3 位（ISO 639-2），已按 und 写入",
            "  ⚠ Language code \"{0}\" is not 3 letters (ISO 639-2); written as und"),
        ["log.dual3d"] = (
            "3D 双路注入已启用：m2ts（2D 路径）与 SSIF（3D 路径）将用同一组新 PID 同时注入，",
            "3D dual-path injection enabled: the same new PIDs will be injected into both m2ts (2D path) and SSIF (3D path),"),
        ["log.dual3d2"] = (
            "  完成后同时更新 2D / 3D 两份播放列表与 CLPI（全部改在输出目录里，不动原盘）。",
            "  and both 2D/3D playlists and CLPI files will be updated (all inside the output folder; the source disc is never modified)."),
        ["log.buildStart"] = (
            "========== 开始构建 ==========",
            "========== Build started =========="),
        ["log.buildResultFail"] = (
            "========== 失败：{0} ==========",
            "========== Failed: {0} =========="),
        ["log.buildException"] = ("构建异常：{0}", "Build error: {0}"),
        ["log.cancelRequest"] = (
            "用户请求取消，正在终止子进程…",
            "Cancel requested by user; terminating child processes…"),
        ["log.isoStart"] = (
            "========== 开始封装 ISO ==========",
            "========== ISO build started =========="),
        ["log.isoResultFail"] = (
            "========== 封装失败：{0} ==========",
            "========== ISO build failed: {0} =========="),
        ["log.isoException"] = ("封装异常：{0}", "ISO build error: {0}"),
        ["log.needBuild"] = (
            "还没有可封装的成品目录，请先构建",
            "No built folder to package yet; run a build first"),

        // ==== 命令行帮助 ====
        ["help.title"] = (
            "BDTool 0.2 — 蓝光原盘编辑器（命令行模式）",
            "BDTool 0.2 — Blu-ray disc editor (command line mode)"),
        ["help.usage"] = ("用法：BDTool.exe <命令> [参数...]", "Usage: BDTool.exe <command> [args...]"),
        ["help.groupCommon"] = ("【通用】", "[General]"),
        ["help.cmdHelp"] = (
            "  --help  显示本帮助（分类命令速查）后退出",
            "  --help  Show this help (commands by category) and exit"),
        ["help.cmdVersion"] = (
            "  --version  显示程序版本、编译时间与运行时信息后退出",
            "  --version  Show program version, build time and runtime info, then exit"),
        ["help.cmdSelfTest"] = (
            "  --selftest <报告>  核心算法自检回归：EpScan / MPLS STN / PlayListMark 章节标记 / CLPI ProgramInfo / InjectGuard / 时间轴 / 同步字节 / TrueHD / TrueHD+AC-3 伴轨 / SUP 时间轴偏移（合成数据 + 真实盘只读副本，秒级；有失败时退出码 2）",
            "  --selftest <report>  Core algorithm self-test: EpScan / MPLS STN / PlayListMark chapters / CLPI ProgramInfo / InjectGuard / timeline / sync bytes / TrueHD / TrueHD+AC-3 companion pair / SUP timeline shift (synthetic data + read-only copy of a real disc, takes seconds; exit code 2 on failure)"),
        ["help.cmdDump"] = (
            "  --dump <作业文件>  扫描盘结构，列出所有播放列表与其流（作业文件两行：BDMV 路径、报告路径）",
            "  --dump <job file>  Scan the disc structure and list all playlists and their streams (job file: 2 lines — BDMV path, report path)"),
        ["help.cmdDiag"] = (
            "  --diag <BDMV> <报告>  盘类型诊断：单片盘 / 肉酱盘 / 3D 盘，附播放列表明细与 clip 复用统计",
            "  --diag <BDMV> <report>  Disc type diagnosis: single-clip / seamless-branching / 3D disc, with playlist details and clip reuse statistics"),
        ["help.cmdVerify"] = (
            "  --verify <BDMV> <报告>  完整性检查：每个 clip 实际包数 vs CLPI 声明，发现截断或替换",
            "  --verify <BDMV> <report>  Integrity check: actual packet count of each clip vs the CLPI declaration, detecting truncation or replacement"),
        ["help.cmdCompare"] = (
            "  --compare <原盘BDMV> <成品BDMV> <报告>  成品对比：文件差异、流的新增 / 删除 / 属性变化",
            "  --compare <source BDMV> <built BDMV> <report>  Compare builds: file differences plus added/removed/changed streams"),
        ["help.cmdEpScan"] = (
            "  --epscan <m2ts> <clpi> <报告>  EP_map 扫描对拍（支持 H.264 / HEVC）",
            "  --epscan <m2ts> <clpi> <report>  EP_map scan comparison (H.264 / HEVC)"),
        ["help.cmdDtsInfo"] = (
            "  --dtsinfo <文件> <报告>  DTS / DTS-HD 解析自检（帧数、声道、采样率、时长）",
            "  --dtsinfo <file> <report>  DTS / DTS-HD parse self-check (frames, channels, sample rate, duration)"),
        ["help.cmdThdInfo"] = (
            "  --thdinfo <文件> <报告>  TrueHD / MLP 解析自检（帧数、采样率、声道、时长；--dtsinfo 也会自动识别）",
            "  --thdinfo <file> <report>  TrueHD / MLP parse self-check (frames, sample rate, channels, duration; --dtsinfo auto-detects too)"),
        ["help.cmdMkAc3"] = (
            "  --mkac3 <输入THD> <输出AC3> <码率kbps> <报告>  生成 TrueHD 的 AC-3 伴轨（调 ffmpeg 解码 + 编码；报告给出源/输出时长、声道、码率、大小）",
            "  --mkac3 <input THD> <output AC3> <bitrate kbps> <report>  Create the AC-3 companion track for a TrueHD stream (calls ffmpeg to decode + encode; report lists source/output duration, channels, bitrate, size)"),
        ["help.cmdSup"] = (
            "  --sup <作业文件>  SUP 字幕文件信息（作业文件两行：SUP 路径、报告路径）",
            "  --sup <job file>  SUP subtitle file info (job file: 2 lines — SUP path, report path)"),
        ["help.cmdSupShift"] = (
            "  --sup-shift <输入SUP> <输出SUP> <偏移毫秒> <报告>  SUP（PGS）字幕时间轴整体偏移：按显示集整组平移 PTS/DTS（负数=提前；整组时间 <= 0 的显示集连 PCS/ODS 一起丢弃），写完自检段字节与单调性",
            "  --sup-shift <input SUP> <output SUP> <offset ms> <report>  Shift the whole SUP (PGS) timeline: move every display set's PTS/DTS by the offset (negative = earlier; display sets that end up at/before time 0 are dropped as a whole, PCS and ODS together), then self-check segment bytes and monotonicity"),
        ["help.cmdPidScan"] = (
            "  --pidscan <m2ts> <报告>  PID 包数统计",
            "  --pidscan <m2ts> <report>  PID packet count statistics"),
        ["help.cmdRefs"] = (
            "  --refs <BDMV> <报告>  引用检查：clip ↔ 播放列表 ↔ 影片对象依赖",
            "  --refs <BDMV> <report>  Reference check: clip ↔ playlist ↔ movie object dependencies"),
        ["help.cmdApply2"] = (
            "  --apply2 <作业文件>  核心：单段注入（字幕 / 音轨 / 删轨 + 重建 CLPI / MPLS）",
            "  --apply2 <job file>  Core: single-segment injection (subtitle / audio / remove tracks + rebuild CLPI / MPLS)"),
        ["help.cmdInject3d"] = (
            "  --inject3d <作业文件> <报告>  3D 盘一键双路注入：m2ts 与 SSIF 用同一组新 PID 同时注入，并更新 MPLS / CLPI",
            "  --inject3d <job file> <report>  One-step 3D dual-path injection: inject the same new PIDs into m2ts and SSIF, updating MPLS / CLPI"),
        ["help.cmdIso"] = (
            "  --iso <作业文件>  ISO 封装（UDF 2.50 + 自动补 CERTIFICATE）",
            "  --iso <job file>  ISO packaging (UDF 2.50 + auto-created CERTIFICATE)"),
        ["help.cmdGuiBuild"] = (
            "  --guibuild <作业文件>  界面流程的批量构建",
            "  --guibuild <job file>  Batch build equivalent to the GUI workflow"),
        ["help.groupMarks"] = ("【章节标记】", "[Playlist marks]"),
        ["help.cmdMarks"] = (
            "  --marks <mpls> <报告>  列出播放列表的章节 / 链接标记（类型、PlayItem、播放列表时间轴时间、时长）",
            "  --marks <mpls> <report>  List playlist marks (chapter / link points): type, PlayItem, playlist-timeline time, duration"),
        ["help.cmdMarksSet"] = (
            "  --marks-set <mpls> <作业文件> <输出mpls> <报告>  按作业文件重写 PlayListMark 段（整片时间自动换算到 PlayItem；只改该段与头部地址）",
            "  --marks-set <mpls> <job file> <output mpls> <report>  Rewrite the PlayListMark section from a job file (playlist time is mapped to PlayItem automatically; only that section and header addresses change)"),
        ["help.groupBranching"] = ("【肉酱盘专用】", "[Seamless-branching discs]"),
        ["help.cmdPlan"] = (
            "  --plan <mpls> <sup> <报告>  分段计划：字幕在播放列表时间轴上的分布，映射到各 clip 的 clip 内时间",
            "  --plan <mpls> <sup> <report>  Segment plan: subtitle distribution on the playlist timeline, mapped to clip-internal time"),
        ["help.cmdSplit"] = (
            "  --split <mpls> <sup> <输出目录> <报告>  按 clip 拆分字幕，每个 clip 一个 SUP",
            "  --split <mpls> <sup> <output dir> <report>  Split subtitles by clip, one SUP per clip"),
        ["help.cmdInjectClips"] = (
            "  --injectclips <BDMV> <mpls> <sup> <输出目录> <PID> <报告> [数量] [clip过滤]  逐 clip 注入",
            "  --injectclips <BDMV> <mpls> <sup> <output dir> <PID> <report> [count] [clip filter]  Per-clip injection"),
        ["help.cmdFinish"] = (
            "  --finish <BDMV> <mpls名> <clips逗号列表> <PID> <报告>  重建各 clip 的 CLPI，并给每个 PI 追加流",
            "  --finish <BDMV> <mpls name> <clips CSV> <PID> <report>  Rebuild each clip's CLPI and append the stream to every PI"),
        ["help.cmdMplsAll"] = (
            "  --mplsall <BDMV> <clips逗号列表> <PID> <报告>  全盘一致性：给所有只引用这批 clip 的播放列表追加流",
            "  --mplsall <BDMV> <clips CSV> <PID> <report>  Disc-wide consistency: append the stream to every playlist that references only these clips"),
        ["help.langLine"] = (
            "语言：--lang en 或环境变量 BDTOOL_LANG=en 可切换命令行文本语言（默认中文）",
            "Language: --lang en or the BDTOOL_LANG=en environment variable switches CLI text (default: Chinese)"),
        ["help.hint"] = (
            "提示：不带参数会启动图形界面并一直运行，脚本中请始终带参数。",
            "Tip: without arguments the GUI starts and keeps running; always pass arguments in scripts."),
        ["help.exitCodes"] = (
            "退出码：0 = 成功，2 = 未知命令 / 预检中止；失败原因见报告。",
            "Exit codes: 0 = success, 2 = unknown command / preflight abort; see the report for failure reasons."),
        ["help.readme"] = (
            "完整说明见 C:\\BDTool\\README.md",
            "Full documentation: C:\\BDTool\\README.md"),

        // ==== 命令行版本 ====
        ["version.title"] = ("BDTool — 蓝光原盘编辑器", "BDTool — Blu-ray disc editor"),
        ["version.unknownTime"] = ("未知", "unknown"),
        ["version.program"] = ("程序    : BDTool", "Program  : BDTool"),
        ["version.version"] = ("版本    : {0}", "Version  : {0}"),
        ["version.built"] = ("编译时间: {0}", "Built    : {0}"),
        ["version.runtime"] = ("运行时  : {0}（{1}）", "Runtime  : {0} ({1})"),
        ["version.path"] = ("程序路径: {0}", "Exe path : {0}"),
        ["version.logDir"] = ("日志目录: {0}", "Log dir  : {0}"),

        // ==== 命令行提示 ====
        ["cli.unknownCommand"] = (
            "未知命令：{0}，用 --help 查看用法",
            "Unknown command: {0}; run --help for usage"),
        ["cli.badArgs"] = (
            "命令 {0} 参数不足或格式不对，用 --help 查看用法",
            "Command {0}: missing or invalid arguments; run --help for usage"),
        ["cli.notExecuted"] = ("未执行：{0}", "Not executed: {0}"),
    };
}
