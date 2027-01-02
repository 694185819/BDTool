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
        ["音轨（TrueHD+AC3）"] = ("音轨（TrueHD+AC3）", "Audio (TrueHD+AC3)"),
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
            "BDTool {0} — 原盘编辑器（可直接把 BDMV 文件夹拖进窗口）",
            "BDTool {0} — Disc Editor (drop a BDMV folder onto this window)"),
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
            "调用 sub2sup 把 ASS/SSA/SRT/VTT/VobSub 转成 PGS（按主视频选择 SDR 或 HDR 亮度）",
            "Convert ASS/SSA/SRT/VTT/VobSub to PGS via sub2sup (SDR or HDR brightness based on the main video)"),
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

        // ==== TrueHD + AC-3 伴轨 / 章节 / 字幕偏移 / 肉酱盘向导（工具栏与新增轨道区） ====
        ["main.chapters"] = ("章节…", "Chapters…"),
        ["main.chaptersTip"] = (
            "编辑当前播放列表的章节标记（保存时直接改写源 mpls，编辑前自动备份为 .bak）",
            "Edit the current playlist's chapter marks (saving rewrites the source mpls; a .bak backup is made first)"),
        ["main.supShift"] = ("字幕偏移…", "Subtitle Shift…"),
        ["main.supShiftTip"] = (
            "把整份 SUP 的时间轴整体前移 / 后移若干毫秒，另存为新文件",
            "Shift a whole SUP timeline earlier/later by milliseconds and save it to a new file"),
        ["main.extract"] = ("提取选中轨道…", "Extract Selected Track…"),
        ["main.extractTip"] = (
            "把轨道表里选中的字幕 / 音轨 / 视频从原盘抽成标准文件（SUP / AC-3 / E-AC-3 / DTS-HD / TrueHD / WAV / 裸视频），按当前播放列表的 in/out 裁剪",
            "Extract the selected subtitle / audio / video track to a standard file (SUP / AC-3 / E-AC-3 / DTS-HD / TrueHD / WAV / raw video), cropped to the current playlist's in/out points"),
        ["main.branchWizard"] = ("肉酱盘一键注入…", "Branching Inject…"),
        ["main.branchWizardTip"] = (
            "肉酱盘专用：复制盘结构 → 按 clip 拆字幕 → 逐 clip 注入 → 重建 CLPI / MPLS",
            "For seamless-branching discs: copy structure → split subtitles per clip → inject each clip → rebuild CLPI/MPLS"),
        ["main.addPair"] = ("添加音轨(TrueHD+AC3)…", "Add Audio (TrueHD+AC3)…"),
        ["main.addPairTip"] = (
            "加入一条 TrueHD 主音轨 + AC-3 伴轨（构建时两条子流交织进同一个 PID：0x72 / 0x76）",
            "Add a TrueHD track with an AC-3 companion (both substreams are interleaved into one PID at build time: 0x72 / 0x76)"),
        ["main.makeAc3"] = ("生成 AC-3 伴轨", "Create AC-3 Companion"),
        ["main.makeAc3Tip"] = (
            "对选中的 TrueHD 轨道调 ffmpeg 生成伴轨，默认 640 kbps，输出到 THD 同目录 <name>.ac3",
            "Run ffmpeg for the selected TrueHD track to create its companion at 640 kbps (default), written next to the THD as <name>.ac3"),
        ["main.pickAc3"] = ("指定 AC-3…", "Pick AC-3…"),
        ["main.pickAc3Tip"] = (
            "手动指定已有的 AC-3 伴轨文件",
            "Pick an existing AC-3 companion file"),
        ["grid.ac3"] = ("AC-3 伴轨", "AC-3 Companion"),

        ["status.ac3"] = ("生成 AC-3 伴轨中…", "Creating AC-3 companion…"),
        ["status.ac3Done"] = ("AC-3 伴轨已生成", "AC-3 companion created"),
        ["status.ac3Fail"] = ("AC-3 伴轨生成失败", "AC-3 companion creation failed"),
        ["status.chapterSaved"] = ("章节已保存", "Chapters saved"),
        ["status.supShiftDone"] = ("字幕偏移完成", "Subtitle shift complete"),
        ["status.extract"] = ("提取轨道中…", "Extracting track…"),
        ["status.extractDone"] = ("轨道提取完成", "Track extracted"),
        ["status.extractFail"] = ("轨道提取失败", "Track extraction failed"),
        ["status.branchDone"] = ("肉酱盘注入完成", "Branching injection complete"),
        ["status.branchFailed"] = ("肉酱盘注入失败", "Branching injection failed"),

        ["progress.split"] = ("拆分字幕", "Splitting subtitles"),
        ["progress.inject"] = ("注入 clip", "Injecting clips"),
        ["progress.finish"] = ("重建 CLPI", "Rebuilding CLPI"),
        ["progress.extract"] = ("提取中", "Extracting"),

        ["dlg.thdTitle"] = ("选择 TrueHD / MLP 音轨文件", "Select a TrueHD / MLP audio file"),
        ["dlg.thdFilter"] = (
            "TrueHD / MLP (*.thd;*.truehd;*.mlp)|*.thd;*.truehd;*.mlp|所有文件 (*.*)|*.*",
            "TrueHD / MLP (*.thd;*.truehd;*.mlp)|*.thd;*.truehd;*.mlp|All files (*.*)|*.*"),
        ["dlg.ac3Title"] = ("选择已有的 AC-3 伴轨", "Select an existing AC-3 companion"),
        ["dlg.ac3Filter"] = ("AC-3 (*.ac3)|*.ac3|所有文件 (*.*)|*.*", "AC-3 (*.ac3)|*.ac3|All files (*.*)|*.*"),
        ["dlg.supOutTitle"] = ("选择输出 SUP 路径", "Select the output SUP path"),
        ["dlg.supOutFilter"] = ("PGS 字幕 (*.sup)|*.sup|所有文件 (*.*)|*.*", "PGS subtitles (*.sup)|*.sup|All files (*.*)|*.*"),
        ["dlg.extractTitle"] = ("保存提取出的轨道", "Save extracted track"),
        ["dlg.extractFilter"] = (
            "轨道文件 (*{0})|*{0}|所有文件 (*.*)|*.*",
            "Track file (*{0})|*{0}|All files (*.*)|*.*"),
        ["log.extractNeedLoad"] = ("请先打开 BDMV 并选中一个播放列表", "Open a BDMV and select a playlist first"),
        ["log.extractNeedTrack"] = ("请先在轨道表里选中一条轨道", "Select a track in the track table first"),
        ["log.extractUnsupported"] = (
            "PID {0}（{1}）暂不支持提取（IG 菜单 / 文字字幕 / MPEG-2 / VC-1 等）",
            "PID {0} ({1}) cannot be extracted (IG menu / text subtitle / MPEG-2 / VC-1 etc.)"),
        ["log.extractStart"] = ("提取 {0}：PID {1} → {2} …", "Extracting {0}: PID {1} → {2} …"),
        ["log.extractDone"] = (
            "✔ 轨道已保存：{0}（{1:N0} 字节 / {2:F3} 秒）",
            "✔ Track saved: {0} ({1:N0} bytes / {2:F3} s)"),
        ["log.extractFail"] = ("✗ 轨道提取失败：{0}", "✗ Track extraction failed: {0}"),
        ["log.extractCancelled"] = ("轨道提取已取消", "Track extraction cancelled"),

        ["log.addPair"] = (
            "＋ 音轨（TrueHD+AC3）{0}  语言 {1}  大小 {2}",
            "＋ Audio (TrueHD+AC3) {0}  language {1}  size {2}"),
        ["log.pairAc3Exists"] = (
            "   伴轨已存在：{0}（{1:F1} MB），可直接构建",
            "   Companion already exists: {0} ({1:F1} MB); ready to build"),
        ["log.pairNeedAc3Hint"] = (
            "   点「生成 AC-3 伴轨」（默认 640 kbps）或「指定 AC-3…」补上伴轨",
            "   Use \"Create AC-3 Companion\" (640 kbps default) or \"Pick AC-3…\" to add the companion"),
        ["log.ac3NeedPair"] = (
            "请先在新增轨道表里选中一条「音轨（TrueHD+AC3）」轨道",
            "Select a \"TrueHD+AC3\" track in the new-tracks table first"),
        ["log.ac3ThdMissing"] = ("✗ THD 源文件不存在：{0}", "✗ TrueHD source file not found: {0}"),
        ["log.ac3OverwriteConfirm"] = (
            "伴轨 {0} 已存在，重新生成会覆盖它。继续？",
            "Companion {0} already exists and will be overwritten. Continue?"),
        ["log.makeAc3Start"] = (
            "生成 AC-3 伴轨：{0} → {1}（{2} kbps）…",
            "Creating AC-3 companion: {0} → {1} ({2} kbps)…"),
        ["log.makeAc3Done"] = (
            "✔ AC-3 伴轨已生成：{0}（{1:F1} MB）",
            "✔ AC-3 companion created: {0} ({1:F1} MB)"),
        ["log.makeAc3Fail"] = ("✗ 生成 AC-3 伴轨失败：{0}", "✗ AC-3 companion creation failed: {0}"),
        ["log.ac3Picked"] = ("AC-3 伴轨 ← {1}（{0}）", "AC-3 companion ← {1} ({0})"),
        ["log.errPairNoAc3"] = (
            "  ✗ {0} 缺少 AC-3 伴轨（先点「生成 AC-3 伴轨」或「指定 AC-3…」）",
            "  ✗ {0}: AC-3 companion missing (use \"Create AC-3 Companion\" or \"Pick AC-3…\")"),
        ["log.pairInfo"] = (
            "  {0}：伴轨 {1}（{2:F1} MB）→ AUDPAIR",
            "  {0}: companion {1} ({2:F1} MB) → AUDPAIR"),
        ["log.buildAborted"] = (
            "✗ 有音轨缺少 AC-3 伴轨，构建已取消",
            "✗ Some audio tracks are missing their AC-3 companion; build cancelled"),

        ["log.chapterNoFile"] = ("✗ 找不到播放列表文件：{0}", "✗ Playlist file not found: {0}"),
        ["log.chapterBackupFail"] = ("✗ 备份播放列表失败：{0}", "✗ Failed to back up the playlist: {0}"),
        ["log.chapterBackup"] = ("播放列表已备份：{0}", "Playlist backed up: {0}"),
        ["log.chapterSaved"] = ("✔ {0} 章节已写入（{1} 条）", "✔ Chapters written to {0} ({1} mark(s))"),
        ["log.branchDetected"] = (
            "检测到肉酱盘：工具栏已提供「肉酱盘一键注入…」",
            "Seamless-branching disc detected: \"Branching Inject…\" is available in the toolbar"),
        ["log.branchResultFail"] = (
            "========== 肉酱盘注入失败：{0} ==========",
            "========== Branching injection failed: {0} =========="),
        ["log.branchCopy"] = ("复制盘结构（{0:F2} GB）…", "Copying disc structure ({0:F2} GB)…"),
        ["log.branchCopyDone"] = ("复制完成（robocopy {0}）", "Copy complete (robocopy {0})"),
        ["log.branchSplit"] = (
            "拆分子幕：{0} + {1} → 每个 clip 一个 SUP",
            "Splitting subtitles: {0} + {1} → one SUP per clip"),
        ["log.branchDone"] = (
            "肉酱盘注入完成：{0} 个 clip，PID 0x{1:X4}，语言 {2}",
            "Branching injection complete: {0} clip(s), PID 0x{1:X4}, language {2}"),
        ["log.branchFail"] = ("✗ 肉酱盘注入失败：{0}", "✗ Branching injection failed: {0}"),

        // ==== 章节编辑窗口 ====
        ["chapter.title"] = ("章节编辑", "Chapter Editor"),
        ["chapter.header"] = ("播放列表：{0}    总长 {1}", "Playlist: {0}    duration {1}"),
        ["chapter.colNo"] = ("#", "#"),
        ["chapter.colTime"] = ("时间 (HH:MM:SS.mmm)", "Time (HH:MM:SS.mmm)"),
        ["chapter.colPi"] = ("PlayItem", "PlayItem"),
        ["chapter.colDuration"] = ("时长", "Duration"),
        ["chapter.colType"] = ("类型", "Type"),
        ["chapter.typeChapter"] = ("章节点", "Chapter"),
        ["chapter.typeLink"] = ("链接点", "Link point"),
        ["chapter.newTime"] = ("新增时间：", "New time:"),
        ["chapter.add"] = ("添加", "Add"),
        ["chapter.up"] = ("上移", "Move up"),
        ["chapter.down"] = ("下移", "Move down"),
        ["chapter.delete"] = ("删除选中", "Delete selected"),
        ["chapter.save"] = ("保存到源播放列表", "Save to Source Playlist"),
        ["chapter.cancel"] = ("取消", "Cancel"),
        ["chapter.hint"] = (
            "提示：mark 在 MPLS 里按 (PlayItem, 时间) 排序保存，所以「上移/下移」只调整编辑列表顺序；要改章节时间请直接编辑「时间」列。保存前自动备份为 .bak，保存后立即重读自检。",
            "Tip: marks are stored sorted by (PlayItem, time), so Move up/down only reorders the editing list; edit the Time column to change a chapter's time. A .bak is created before saving and the result is re-read and verified."),
        ["chapter.confirmTitle"] = ("改写源播放列表", "Rewrite source playlist"),
        ["chapter.confirmText"] = (
            "这会直接改写源播放列表 {0}（已备份为 .bak）。打开章节编辑器继续？",
            "This will rewrite the source playlist {0} directly (it has already been backed up as .bak). Open the chapter editor?"),
        ["chapter.loaded"] = ("已载入 {0} 条 mark（可编辑 {1} 条）", "Loaded {0} mark(s); {1} editable"),
        ["chapter.loadWarn"] = (
            "⚠ {0} 条 mark 不在播放列表时间轴上，未载入（保存后这些 mark 会丢失）",
            "⚠ {0} mark(s) are not on the playlist timeline and were not loaded (saving will drop them)"),
        ["chapter.none"] = ("（没有 mark，可手动新增）", "(no marks; add one manually)"),
        ["chapter.loadFail"] = ("✗ 读取播放列表失败：{0}", "✗ Failed to read the playlist: {0}"),
        ["chapter.badTime"] = (
            "✗ 时间格式不对：“{0}”（要 HH:MM:SS.mmm）",
            "✗ Bad time \"{0}\" (expected HH:MM:SS.mmm)"),
        ["chapter.outOfRange"] = (
            "✗ 时间 {0} 超出播放列表总长 {1}",
            "✗ Time {0} is beyond the playlist duration {1}"),
        ["chapter.added"] = ("＋ 新增章节 {0}", "＋ Added chapter {0}"),
        ["chapter.deleted"] = ("－ 删除章节 {0}", "－ Deleted chapter {0}"),
        ["chapter.needSelect"] = ("请先在列表里选中一条 mark", "Select a mark in the list first"),
        ["chapter.moveEdge"] = ("已经到头，无法继续移动", "Already at the edge"),
        ["chapter.saveDone"] = ("✔ 已保存 {0} 条 mark，备份：{1}", "✔ Saved {0} mark(s); backup: {1}"),
        ["chapter.saveFail"] = ("✗ 保存失败：{0}", "✗ Save failed: {0}"),

        // ==== 字幕整体偏移窗口 ====
        ["supShift.title"] = ("字幕整体偏移", "Subtitle Shift"),
        ["supShift.source"] = ("SUP 输入：", "SUP input:"),
        ["supShift.output"] = ("SUP 输出：", "SUP output:"),
        ["supShift.offset"] = ("偏移(ms)：", "Offset (ms):"),
        ["supShift.browse"] = ("浏览…", "Browse…"),
        ["supShift.run"] = ("执行偏移", "Apply Shift"),
        ["supShift.close"] = ("关闭", "Close"),
        ["supShift.hint"] = (
            "正数整体延后、负数提前（如 +1500 / -1500）；偏移后整组时间 ≤ 0 的显示集会整组丢弃。填 0 可用于校验文件。",
            "Positive delays the whole timeline, negative advances it (e.g. +1500 / -1500); display sets at/before time 0 are dropped as a whole. Use 0 to verify a file."),
        ["supShift.needFile"] = ("✗ 请选择存在的 SUP 文件", "✗ Select an existing SUP file"),
        ["supShift.needOffset"] = ("✗ 偏移量“{0}”不是整数毫秒", "✗ Offset \"{0}\" is not integer milliseconds"),
        ["supShift.samePath"] = (
            "✗ 输出不能与输入同名（会覆盖源字幕）",
            "✗ Output must differ from the input (it would overwrite the source)"),
        ["supShift.running"] = ("执行偏移：{0} → {1}（{2} ms）…", "Shifting: {0} → {1} ({2} ms)…"),
        ["supShift.shift"] = ("偏移：{0} ms（{1} ticks @90kHz）", "Shift: {0} ms ({1} ticks @90kHz)"),
        ["supShift.resultIn"] = (
            "输入 {0}：{1} 段 / {2} 个显示集，原时间 {3} ~ {4}",
            "Input {0}: {1} segment(s) / {2} display set(s), original {3} ~ {4}"),
        ["supShift.resultOut"] = (
            "输出 {0}：{1} 段 / {2} 个显示集，新时间 {3} ~ {4}",
            "Output {0}: {1} segment(s) / {2} display set(s), new {3} ~ {4}"),
        ["supShift.dropped"] = (
            "丢弃：{0} 段 / {1} 个显示集（平移后整组时间戳 ≤ 0）",
            "Dropped: {0} segment(s) / {1} display set(s) (whole set at/before time 0)"),
        ["supShift.empty"] = (
            "⚠ 所有显示集都在时间 0 之前，输出为空文件",
            "⚠ Every display set ended up before time 0; the output is empty"),
        ["supShift.selfCheck"] = (
            "自检：段字节与源逐字节相同 ✓；PTS 单调 ✓",
            "Self-check: segment bytes identical to source ✓; PTS monotonic ✓"),
        ["supShift.zero"] = (
            "零偏移：输出与输入逐字节相同（MD5 {0}）",
            "Zero shift: output is byte-identical to input (MD5 {0})"),
        ["supShift.done"] = ("✔ 字幕偏移完成：{0} → {1}（{2} ms）", "✔ Subtitle shift complete: {0} → {1} ({2} ms)"),
        ["supShift.fail"] = ("✗ 字幕偏移失败：{0}", "✗ Subtitle shift failed: {0}"),

        // ==== 肉酱盘一键注入向导 ====
        ["branch.title"] = ("肉酱盘一键注入", "Branching Inject"),
        ["branch.intro"] = (
            "肉酱盘一键注入：复制盘结构 → 按 clip 拆分字幕 → 逐 clip 注入 → 重建 CLPI / MPLS",
            "Branching injection: copy structure → split subtitles per clip → inject each clip → rebuild CLPI / MPLS"),
        ["branch.playlist"] = ("播放列表：", "Playlist:"),
        ["branch.piCount"] = ("{0} PI", "{0} PI"),
        ["branch.sup"] = ("字幕 SUP：", "Subtitle SUP:"),
        ["branch.out"] = ("成品目录：", "Output folder:"),
        ["branch.pid"] = ("新 PID(hex)：", "New PID (hex):"),
        ["branch.lang"] = ("语言：", "Language:"),
        ["branch.browse"] = ("浏览…", "Browse…"),
        ["branch.run"] = ("开始注入", "Start Injection"),
        ["branch.cancel"] = ("取消", "Cancel"),
        ["branch.close"] = ("关闭", "Close"),
        ["branch.hint"] = (
            "成品写到「输出目录/BDMV」，报告写到「输出目录/branch_injection_report.txt」。源盘只读不改；大工程请留足磁盘空间。",
            "The build goes to <output>/BDMV and the report to <output>/branch_injection_report.txt. The source disc is only read; leave enough free space for the copy."),
        ["branch.noPlaylist"] = ("✗ 没有可用的播放列表", "✗ No usable playlist"),
        ["branch.needPlaylist"] = ("✗ 请选择播放列表", "✗ Select a playlist"),
        ["branch.needSup"] = ("✗ 请选择存在的字幕 SUP", "✗ Select an existing subtitle SUP"),
        ["branch.badPid"] = (
            "✗ PID“{0}”不是合法的十六进制（如 12A0）",
            "✗ PID \"{0}\" is not valid hex (e.g. 12A0)"),
        ["branch.running"] = (
            "开始注入：{0} + {1}，PID 0x{2}，语言 {3}",
            "Starting injection: {0} + {1}, PID 0x{2}, language {3}"),
        ["branch.resultPath"] = ("成品 BDMV：{0}", "Built BDMV: {0}"),
        ["branch.doneTitle"] = ("肉酱盘注入完成", "Branching injection complete"),
        ["branch.doneText"] = (
            "注入完成。\n成品：{0}\n\n可直接用「封装 ISO」继续。",
            "Injection complete.\nOutput: {0}\n\nYou can continue with \"Build ISO\"."),
        ["branch.failTitle"] = ("肉酱盘注入失败", "Branching injection failed"),
        ["branch.failText"] = (
            "注入失败：{0}\n\n详情见窗口日志与成品目录下的报告。",
            "Injection failed: {0}\n\nSee the window log and the report in the output folder."),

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
        ["iso.backend"] = ("封装后端", "ISO backend"),
        ["iso.backend.tip"] = (
            "auto：找不到或无法启动 ImgBurn 时使用系统 IMAPI2；\n自研 UDF 为最后备选（部分播放器可能不识别）",
            "Auto uses IMAPI2 if ImgBurn is missing or cannot start.\nBuilt-in UDF writer is a last resort (some players may reject it)."),
        ["iso.backend.auto"] = ("自动", "Auto"),
        ["iso.backend.imgburn"] = ("ImgBurn", "ImgBurn"),
        ["iso.backend.imapi2"] = ("IMAPI2", "IMAPI2"),
        ["iso.backend.udf"] = ("自研 UDF", "Built-in UDF"),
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
        ["log.welcome"] = ("欢迎使用 BDTool " + BDTool.Engine.UpdateChecker.CurrentVersion, "Welcome to BDTool " + BDTool.Engine.UpdateChecker.CurrentVersion),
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
            "调用 sub2sup：{0} → PGS（{2}，{1} fps）…",
            "Calling sub2sup: {0} → PGS ({2}, {1} fps)…"),
        ["log.mainCandidate"] = ("主片候选 {0}，构建前请确认版本。", "Suggested main playlist {0}. Verify the edition before building."),
        ["log.changedTarget"] = ("转换期间切换了片段，未添加字幕。", "Clip changed during conversion. Subtitle not added."),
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

        // ==== 拖放（目录 / 字幕 / 音轨分流） ====
        ["log.dropUnsupported"] = (
            "⛔ 不支持的文件类型：{0}（可拖入含 BDMV 的文件夹、.sup/.ass/.srt 字幕，或 .ac3/.dts/.dtshd/.thd 音轨）",
            "⛔ Unsupported file type: {0} (drop a folder containing BDMV, a .sup/.ass/.srt subtitle, or a .ac3/.dts/.dtshd/.thd audio track)"),
        ["log.dropAddFailed"] = ("✗ 添加失败：{0}（{1}）", "✗ Failed to add {0}: {1}"),
        ["log.dropKeepCurrent"] = (
            "已保留当前已加载的盘（拖入的新盘未切换）",
            "Kept the currently loaded disc (the dropped disc was not switched in)"),
        ["log.dropSameDisc"] = (
            "拖入的是当前已加载的盘，已忽略（新增轨道保持不变）",
            "The dropped folder is the disc already loaded; ignored (new tracks unchanged)"),
        ["dlg.dropSwitchTitle"] = ("切换原盘", "Switch disc"),
        ["dlg.dropSwitchConfirm"] = (
            "当前已加载：\n{0}\n\n要切换为：\n{1}\n\n切换会清空已配置的新增轨道，确定切换吗？",
            "Currently loaded:\n{0}\n\nSwitch to:\n{1}\n\nThis clears the configured new tracks. Continue?"),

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
            "BDTool " + BDTool.Engine.UpdateChecker.CurrentVersion + " — 蓝光原盘编辑器（命令行模式）",
            "BDTool " + BDTool.Engine.UpdateChecker.CurrentVersion + " — Blu-ray disc editor (command line mode)"),
        ["help.usage"] = ("用法：BDTool.exe <命令> [参数...]", "Usage: BDTool.exe <command> [args...]"),
        ["help.groupCommon"] = ("【通用】", "[General]"),
        ["help.cmdHelp"] = (
            "  --help  显示本帮助（分类命令速查）后退出",
            "  --help  Show this help (commands by category) and exit"),
        ["help.cmdVersion"] = (
            "  --version  显示程序版本、编译时间与运行时信息后退出",
            "  --version  Show program version, build time and runtime info, then exit"),
        ["help.cmdSelfTest"] = (
            "  --selftest <报告>  核心算法自检回归：EpScan / MPLS STN / PlayListMark 章节标记 / CLPI ProgramInfo / InjectGuard / 时间轴 / 同步字节 / TrueHD / TrueHD+AC-3 伴轨 / SUP 时间轴偏移 / PGS 边界规则 / PGS HDR 调色板 / 在线更新纯逻辑 / 静音 AC-3 合成 / 轨道提取保存（PGS/AC-3/DTS-HD/TrueHD/LPCM/视频 + 时间裁剪）（合成数据 + 真实盘只读副本，秒级；有失败时退出码 2）",
            "  --selftest <report>  Core algorithm self-test: EpScan / MPLS STN / PlayListMark chapters / CLPI ProgramInfo / InjectGuard / timeline / sync bytes / TrueHD / TrueHD+AC-3 companion pair / SUP timeline shift / PGS boundary rules / PGS HDR palette / online-update pure logic / silent AC-3 synthesis / track extraction (PGS/AC-3/DTS-HD/TrueHD/LPCM/video + time range) (synthetic data + read-only copy of a real disc, takes seconds; exit code 2 on failure)"),
        ["help.cmdDump"] = (
            "  --dump <作业文件>  扫描盘结构，列出所有播放列表与其流（作业文件两行：BDMV 路径、报告路径）",
            "  --dump <job file>  Scan the disc structure and list all playlists and their streams (job file: 2 lines — BDMV path, report path)"),
        ["help.cmdDiag"] = (
            "  --diag <BDMV> <报告>  盘类型诊断：单片盘 / 肉酱盘 / 3D 盘，附播放列表明细与 clip 复用统计",
            "  --diag <BDMV> <report>  Disc type diagnosis: single-clip / seamless-branching / 3D disc, with playlist details and clip reuse statistics"),
        ["help.cmdVerify"] = (
            "  --verify <BDMV> <报告>  完整性检查：每个 clip 实际包数 vs CLPI 声明，发现截断或替换",
            "  --verify <BDMV> <report>  Integrity check: actual packet count of each clip vs the CLPI declaration, detecting truncation or replacement"),
        ["help.cmdCheck"] = (
            "  --check <BDMV目录> <报告> [--deep]  盘体检：一次汇总文件完整性 / 结构一致性（MPLS-CLPI-m2ts 配对、STN 的 PID 是否都在 PMT 里）/ EP_map / PMT / 3D 交织 / MPLS 扩展段 / 章节 / BACKUP / CERTIFICATE / TrueHD / 盘型，给出逐项结论、可执行建议与「能否刻盘」总判定（--deep = EP_map 全扫 + SSIF 逐包 + TrueHD 逐帧，耗时长；退出码 0 = 无错误）",
            "  --check <BDMV dir> <report> [--deep]  Disc health check: one pass over file integrity / structural consistency (MPLS-CLPI-m2ts pairing, STN PIDs present in PMT) / EP_map / PMT / 3D interleave / MPLS extension data / chapters / BACKUP / CERTIFICATE / TrueHD / disc type, with per-item verdicts, actionable recommendations and a burn-or-not conclusion (--deep = full EP_map scan + packet-level SSIF + per-frame TrueHD, slow; exit 0 = no errors)"),
        ["help.cmdCompare"] = (
            "  --compare <原盘BDMV> <成品BDMV> <报告>  成品对比：文件差异、流的新增 / 删除 / 属性变化",
            "  --compare <source BDMV> <built BDMV> <report>  Compare builds: file differences plus added/removed/changed streams"),
        ["help.cmdEpScan"] = (
            "  --epscan <m2ts> <clpi> <报告> [视频PID]  EP_map 扫描对拍（支持 H.264 / HEVC / MPEG-2 / VC-1）；视频 PID 从 CLPI 的 ProgramInfo/CPI 自动识别（不再写死 0x1011），也可用第 5 个参数（十六进制）覆盖；都取不到时明确报错（退出码 2）",
            "  --epscan <m2ts> <clpi> <report> [video PID]  EP_map scan comparison (H.264 / HEVC / MPEG-2 / VC-1); the video PID is auto-detected from the CLPI ProgramInfo/CPI (no hard-coded 0x1011) and can be overridden by the 5th argument (hex); a clear error (exit 2) is reported when it cannot be determined"),
        ["help.cmdSsifCheck"] = (
            "  --ssifcheck <ssif> <base m2ts> <报告> [原SSIF]  SSIF 3D 叠层结构校验：base view 逐包对拍 + 交织块交替 / 上限；给原 SSIF 时额外对拍 dependent 视图",
            "  --ssifcheck <ssif> <base m2ts> <report> [original SSIF]  SSIF 3D structure check: packet-level base-view comparison + interleave block alternation / limits; with the original SSIF, the dependent view is compared packet by packet as well"),
        ["help.cmdClpi3d"] = (
            "  --clpi3d <clpi> <报告> [ssif]  CLPI 3D 扩展块 dump / 校验：解析 0x00020004 Extent_Start_Point / 0x00020005 ProgramInfo_SS / 0x00020006 CPI_SS（字段级），校验 extent 首项/单调性/6144 字节对齐、CPI_SS 条目 SPN/PTS 递增与 coarse 表自洽；给 ssif 时与 SSIF 实际交织块表逐项交叉校验；dependent-view CLPI 还会扫描 dependent m2ts 重建三个扩展块并做逐字节往返对拍（退出码 0 = 通过）",
            "  --clpi3d <clpi> <report> [ssif]  Dump / validate the CLPI 3D extension blocks: field-level parse of 0x00020004 Extent_Start_Point / 0x00020005 ProgramInfo_SS / 0x00020006 CPI_SS, checking extent first-item/monotonicity/6144-byte alignment and CPI_SS entry SPN/PTS monotonicity plus coarse-table consistency; with an SSIF argument, cross-checks every extent against the real interleave block table; for dependent-view CLPI it also scans the dependent m2ts, rebuilds all three blocks and byte-compares the round trip (exit 0 = pass)"),
        ["help.cmdSsifRebuild"] = (
            "  --ssifrebuild <新base m2ts> <原SSIF> <输出SSIF> <报告> [参考SSIF]  SSIF 重新交织：用注入后的 base m2ts + 原 SSIF 的 dependent 视图按原块结构重装块（--inject3d 的 3D 路径；给参考 SSIF 时逐字节比对）",
            "  --ssifrebuild <new base m2ts> <original SSIF> <output SSIF> <report> [reference SSIF]  SSIF re-interleave: rebuild the 3D interleave from the injected base m2ts plus the original dependent view, reusing the original 6144-byte block layout (the --inject3d 3D path; byte-compares against the reference SSIF when given)"),
        ["help.cmdDtsInfo"] = (
            "  --dtsinfo <文件> <报告>  DTS / DTS-HD 解析自检（帧数、声道、采样率、时长）",
            "  --dtsinfo <file> <report>  DTS / DTS-HD parse self-check (frames, channels, sample rate, duration)"),
        ["help.cmdThdInfo"] = (
            "  --thdinfo <文件> <报告>  TrueHD / MLP 解析自检（帧数、采样率、声道、时长；每个 major sync 的 16-bit checksum 校验 + 参数一致性检查；--dtsinfo 也会自动识别）",
            "  --thdinfo <file> <report>  TrueHD / MLP parse self-check (frames, sample rate, channels, duration; 16-bit checksum of every major sync + parameter consistency; --dtsinfo auto-detects too)"),
        ["help.cmdThdVerify"] = (
            "  --thdverify <m2ts> <PID十六进制> <报告> [源THD]  注入后 TrueHD 校验闭环：PES 结构（0xFD / 0F 81 72 / PTS 步进 75）、每个 major sync 的 16-bit checksum、全片参数一致性、给源 THD 时逐 AU 逐字节比对、ffprobe 识别；报告给出 PES/AU/major sync 数、CRC 失败数、参数、PTS 范围与步进、结论（退出码 0 = PASS / 1 = FAIL）",
            "  --thdverify <m2ts> <PID hex> <report> [source THD]  Post-injection TrueHD check: PES structure (0xFD / 0F 81 72 / PTS step 75), 16-bit checksum of every major sync, whole-stream parameter consistency, per-AU byte comparison against the source THD when given, and ffprobe identification; the report lists PES/AU/major-sync counts, CRC failures, parameters, PTS range/step and the verdict (exit 0 = PASS / 1 = FAIL)"),
        ["help.cmdMkAc3"] = (
            "  --mkac3 <输入THD> <输出AC3> <码率kbps> <报告>  生成 TrueHD 的 AC-3 伴轨（调 ffmpeg 解码 + 编码；报告给出源/输出时长、声道、码率、大小；若只需兼容占位，可用 --mkac3silent，不依赖 ffmpeg）",
            "  --mkac3 <input THD> <output AC3> <bitrate kbps> <report>  Create the AC-3 companion track for a TrueHD stream (calls ffmpeg to decode + encode; report lists source/output duration, channels, bitrate, size). If only a compatibility placeholder is needed, use --mkac3silent instead — no ffmpeg required"),
        ["help.cmdMkAc3Silent"] = (
            "  --mkac3silent <输出AC3> <时长毫秒> <码率kbps> <声道数> <报告>  直接合成静音 AC-3 伴轨（不依赖 ffmpeg；帧头 CRC 正确、1/2/6 声道、码率 32~640，内容为纯静音，仅供兼容占位）",
            "  --mkac3silent <output AC3> <duration ms> <bitrate kbps> <channels> <report>  Synthesize a silent AC-3 companion track directly (no ffmpeg; correct frame-header CRCs, 1/2/6 channels, 32–640 kbps, pure silence — for compatibility placeholder use only)"),
        ["help.cmdSup"] = (
            "  --sup <作业文件>  SUP 字幕文件信息（作业文件两行：SUP 路径、报告路径）",
            "  --sup <job file>  SUP subtitle file info (job file: 2 lines — SUP path, report path)"),
        ["help.cmdSupShift"] = (
            "  --sup-shift <输入SUP> <输出SUP> <偏移毫秒> <报告>  SUP（PGS）字幕时间轴整体偏移：按显示集整组平移 PTS/DTS（负数=提前；整组时间 <= 0 的显示集连 PCS/ODS 一起丢弃），写完自检段字节与单调性",
            "  --sup-shift <input SUP> <output SUP> <offset ms> <report>  Shift the whole SUP (PGS) timeline: move every display set's PTS/DTS by the offset (negative = earlier; display sets that end up at/before time 0 are dropped as a whole, PCS and ODS together), then self-check segment bytes and monotonicity"),
        ["help.cmdSubSync"] = (
            "  --subsync <m2ts> <输入SUP> <报告> [--apply <输出SUP>] [--max-offset 120] [--min-confidence 0.3] [--no-framerate]  字幕自动对齐：音轨→16 kHz 语音活动 + SUP→显示活动，FFT 互相关求整体偏移，并试 1.0 / 25:23.976 / 25:24 等帧率比（报告给出偏移、帧率比、置信度、候选与实测证据；置信度不足明确标“不可靠”）；--apply 用 SupShift 整体平移落盘并回读自检，帧率比 ≠ 1 时拒绝落盘（--ignore-framerate 可强制只平移）",
            "  --subsync <m2ts> <input SUP> <report> [--apply <output SUP>] [--max-offset 120] [--min-confidence 0.3] [--no-framerate]  Auto-align subtitles: audio → 16 kHz speech activity + SUP → display activity, FFT cross-correlation for the global offset, trying 1.0 / 25:23.976 / 25:24 and other framerate ratios (the report lists offset, ratio, confidence, alternatives and measured evidence; low confidence is explicitly marked unreliable); --apply shifts the SUP with SupShift and re-reads it for verification, refusing to write when the framerate ratio != 1 (--ignore-framerate forces offset-only)"),
        ["help.cmdSupHdr"] = (
            "  --sup-hdr <输入SUP> <输出SUP> <报告> [--ref-white 203] [--peak 1000] [--bt709]  把 SDR 字幕调色板转成 UHD/HDR 用的 BT.2020 + PQ 调色板：只改 PDS 段里的 Y/Cr/Cb（alpha / 段结构 / PTS / ODS 原样），写完做字节级结构不变性自检；默认参考白 203 nits、峰值 1000 nits，--bt709 保持 BT.709 矩阵只做 PQ",
            "  --sup-hdr <input SUP> <output SUP> <report> [--ref-white 203] [--peak 1000] [--bt709]  Convert an SDR subtitle palette to a UHD/HDR BT.2020 + PQ palette: only the Y/Cr/Cb bytes of PDS segments change (alpha, segment structure, PTS and ODS stay byte-identical), followed by a byte-level structural self-check; defaults are a 203-nit reference white and a 1000-nit peak, --bt709 keeps the BT.709 matrix and only applies PQ"),
        ["help.cmdExtract"] = (
            "  --extract <BDMV> <mpls> <PID十六进制> <输出文件> <报告>  按播放列表抽一条轨道并保存成标准文件：PGS→.sup、AC-3→.ac3、E-AC-3→.eac3、DTS/DTS-HD→.dtshd、TrueHD→.thd、LPCM→.wav、H.264→.h264、HEVC→.hevc；按各 PI 的 in/out 裁剪、PTS 映射到播放列表时间轴；类型自动从 STN/PMT 识别，写完用项目里的解析器回读自检（退出码 0 = 成功）",
            "  --extract <BDMV> <mpls> <PID hex> <output file> <report>  Extract one track by playlist into a standard file: PGS→.sup, AC-3→.ac3, E-AC-3→.eac3, DTS/DTS-HD→.dtshd, TrueHD→.thd, LPCM→.wav, H.264→.h264, HEVC→.hevc; cropped to each PI's in/out with PTS mapped onto the playlist timeline; the kind is auto-detected from STN/PMT and the result is re-read with the project's parsers as a self-check (exit 0 = success)"),
        ["help.cmdExtractPid"] = (
            "  --extract-pid <m2ts> <PID十六进制> <输出文件> <报告>  直接从一条 m2ts 抽整条轨道（类型自动识别：先 PMT，再按首个 PES 载荷嗅探；IG 菜单 / 文字字幕 / MPEG-2 / VC-1 不支持）",
            "  --extract-pid <m2ts> <PID hex> <output file> <report>  Extract a whole track directly from one m2ts (kind auto-detected: PMT first, then PES payload sniffing; IG menus / text subtitles / MPEG-2 / VC-1 are not supported)"),
        ["help.cmdExtractAll"] = (
            "  --extract-all <BDMV> <mpls> <输出目录> <报告>  把该播放列表的全部轨道抽到输出目录，命名 <mpls>_<pid>_<语言>.<扩展名>；每个 clip 只扫一遍（多轨同时分流），不支持的流列出后跳过",
            "  --extract-all <BDMV> <mpls> <output dir> <report>  Extract every track of the playlist into the output directory as <mpls>_<pid>_<language>.<ext>; each clip is scanned once (all tracks demuxed in one pass), unsupported streams are listed and skipped"),
        ["help.cmdPidScan"] = (
            "  --pidscan <m2ts> <报告>  PID 包数统计",
            "  --pidscan <m2ts> <report>  PID packet count statistics"),
        ["help.cmdRefs"] = (
            "  --refs <BDMV> <报告>  引用检查：index 标题 ↔ 影片对象 / BDJO ↔ 播放列表（自动识别 BD-J 盘）",
            "  --refs <BDMV> <report>  Reference check: index titles ↔ movie objects / BDJO ↔ playlists (BD-J aware)"),
        ["help.cmdMplsX"] = (
            "  --mplsx <mpls> <报告>  MPLS 扩展段结构 dump（2.1 STN_table_SS / 2.2 SubPath / 3.5 HDR），用于诊断 3D / UHD 盘",
            "  --mplsx <mpls> <report>  Dump MPLS ExtensionData blocks (2.1 STN_table_SS / 2.2 SubPath / 3.5 HDR) for 3D/UHD diagnosis"),
        ["help.cmdDvCheck"] = (
            "  --dvcheck <BDMV目录> <报告> [--mpls 00001.mpls] [--deep] [--sample MB] [--at MB]  Dolby Vision 体检：盘级标记（STN 的 DV 流条目 / dynamic_range_type / 3.5 静态元数据 / PMT 的 DOVI 描述符）+ 流内 RPU（HEVC NAL 62）解析 + 增强层（EL）一致性；默认只抽主播放列表开头 32 MB，--deep 整片全量（退出码 0 = 无错误，2 = 发现问题）",
            "  --dvcheck <BDMV dir> <report> [--mpls 00001.mpls] [--deep] [--sample MB] [--at MB]  Dolby Vision health check: disc-level markers (STN DV stream entries / dynamic_range_type / 3.5 static metadata / PMT DOVI descriptor) + in-stream RPU (HEVC NAL 62) parsing + enhancement-layer (EL) consistency; samples the first 32 MB of the main playlist by default, --deep scans the whole clip (exit 0 = no errors, 2 = problems found)"),
        ["help.cmdApply2"] = (
            "  --apply2 <作业文件>  核心：单段注入（字幕 / 音轨 / 删轨 + 重建 CLPI / MPLS）",
            "  --apply2 <job file>  Core: single-segment injection (subtitle / audio / remove tracks + rebuild CLPI / MPLS)"),
        ["help.cmdInject3d"] = (
            "  --inject3d <作业文件> <报告>  3D 盘一键双路注入：2D 路径注入 m2ts，3D 路径用\"新 m2ts + 原 dependent 视图\"重新交织 SSIF（同一组新 PID），并更新 MPLS / CLPI",
            "  --inject3d <job file> <report>  One-step 3D dual-path injection: 2D path injects the m2ts, 3D path re-interleaves the SSIF from the new m2ts plus the original dependent view (same new PIDs), then updates MPLS / CLPI"),
        ["help.cmdIso"] = (
            "  --iso <作业文件>  ISO 封装（作业文件第 5 行起可加 BACKEND=auto|imapi2|udf|imgburn）",
            "  --iso <job file>  ISO packaging (optional BACKEND=auto|imapi2|udf|imgburn from line 5)"),
        ["help.cmdGuiBuild"] = (
            "  --guibuild <作业文件>  界面流程的批量构建",
            "  --guibuild <job file>  Batch build equivalent to the GUI workflow"),
        ["help.groupUpdate"] = ("【版本更新】", "[Version update]"),
        ["help.cmdCheckUpdate"] = (
            "  --check-update [--force]  检查最新 GitHub Release：API 5 秒超时，失败自动退回 releases.atom（免限流）；\n"
            + "                            6 小时内的结果直接复用缓存（不发请求），--force 强制刷新；退出码 0 无更新 / 1 有更新 / 3 检查失败",
            "  --check-update [--force]  Check the latest GitHub Release: GitHub API (5 s timeout), falling back to releases.atom\n"
            + "                            when the API fails (rate limit); results younger than 6 h come from the cache without any\n"
            + "                            request, --force refreshes. Exit 0 = up to date, 1 = update available, 3 = check failed"),
        ["help.cmdUpdate"] = (
            "  --update [--yes]  检查并下载安装：显示进度，主进程退出后由 %TEMP% 里的更新器替换文件并启动新版本（检查同样优先用 6 小时缓存）",
            "  --update [--yes]  Check, download and install: shows progress, then hands over to a updater copied to %TEMP% which replaces files after this process exits (the check also prefers the 6 h cache)"),
        ["help.cmdApplyUpdate"] = (
            "  --apply-update <zip> <目标目录> [--wait-pid N]  内部命令：更新器模式（等主进程退出 → 解压 → 备份旧文件 → 替换 → 启动；失败回滚）",
            "  --apply-update <zip> <target dir> [--wait-pid N]  Internal updater mode (wait for the main process, extract, back up old files, replace, launch; rolls back on failure)"),
        ["help.token"] = (
            "环境变量：BDTOOL_GITHUB_TOKEN=ghp_xxx 提高 GitHub API 额度（未认证只有 60 次/小时/IP；不设也能用 Atom 兜底）",
            "Env: BDTOOL_GITHUB_TOKEN=ghp_xxx raises the GitHub API limit (unauthenticated: 60 requests/hour/IP; the Atom fallback works without it)"),
        ["help.groupMarks"] = ("【章节标记】", "[Playlist marks]"),
        ["help.cmdMarks"] = (
            "  --marks <mpls> <报告>  列出播放列表的章节 / 链接标记（类型、PlayItem、播放列表时间轴时间、时长）",
            "  --marks <mpls> <report>  List playlist marks (chapter / link points): type, PlayItem, playlist-timeline time, duration"),
        ["help.cmdMarksSet"] = (
            "  --marks-set <mpls> <作业文件> <输出mpls> <报告>  按作业文件重写 PlayListMark 段（整片时间自动换算到 PlayItem；只改该段与头部地址）",
            "  --marks-set <mpls> <job file> <output mpls> <report>  Rewrite the PlayListMark section from a job file (playlist time is mapped to PlayItem automatically; only that section and header addresses change)"),
        ["help.cmdAutoChapters"] = (
            "  --autochapters <m2ts> <clpi目录> <输出作业文件> <报告> [选项]  章节自动生成（只检测、不改盘）：ffmpeg blackdetect / silencedetect（可选 scene）→ 候选章节点，吸附 CLPI EP_map 入口点、去重 + 最小间隔合并，输出预览表（时间 / 来源 / 吸附损失）与 --marks-set 兼容的作业文件；选项 --min-gap 60 --first-offset 0 --black-d 0.5 --black-pix 0.1 --black-ratio 0.98 --silence-d 0.5 --silence-n -50 --silence-only-min 2 --scene --scene-th 0.4 --snap-max 2 --mpls <mpls>（给 mpls 时时间换算到真实播放列表时间轴并带 PI 序号）",
            "  --autochapters <m2ts> <clpi dir> <output job file> <report> [options]  Auto chapters (detect only, never touches the disc): ffmpeg blackdetect / silencedetect (optional scene) → candidate chapter points, snapped to CLPI EP_map entry points, de-duplicated and merged by minimum gap; prints a preview table (time / source / snap loss) plus a --marks-set-compatible job file; options --min-gap 60 --first-offset 0 --black-d 0.5 --black-pix 0.1 --black-ratio 0.98 --silence-d 0.5 --silence-n -50 --silence-only-min 2 --scene --scene-th 0.4 --snap-max 2 --mpls <mpls> (with an mpls the times map onto the real playlist timeline and PI numbers are included)"),
        ["help.cmdAutoChaptersApply"] = (
            "  --autochapters-apply <mpls> <m2ts> <clpi目录> <报告> [选项]  章节自动生成并直接写回：先把原 MPLS 备份成 .bak，只改 PlayListMark 段，写完用 --marks 同路径回读逐条核对时间；选项同 --autochapters",
            "  --autochapters-apply <mpls> <m2ts> <clpi dir> <report> [options]  Auto chapters and write them back in place: backs up the MPLS to .bak first, changes only the PlayListMark section, then re-reads it like --marks and verifies every time entry; same options as --autochapters"),
        ["help.groupTrim"] = ("【无损裁切】", "[Lossless trimming]"),
        ["help.cmdTrim"] = (
            "  --trim <mpls> <clpi目录> <输出mpls> <片头毫秒> <片尾毫秒> <报告>  MPLS 级无损裁切（去片头/片尾）：只改 PlayItem 的 in/out 与章节标记，不重编码、不动 CLPI/M2TS（视频/音轨/字幕/3D 一起裁，保留菜单与多音轨）；入点自动吸附 EP_map 的 IRAP，肉酱盘按时间轴换算，多角度盘拒绝，写完回读自检",
            "  --trim <mpls> <clpi dir> <output mpls> <head ms> <tail ms> <report>  Lossless MPLS-level trim (cut head/tail): only PlayItem in/out and playlist marks change; no re-encode, CLPI/M2TS untouched (video/audio/subtitles/3D trimmed together, menus and multi-track preserved); the in-point snaps to an EP_map IRAP, seamless-branching discs are mapped on the playlist timeline, multi-angle discs are refused, and the result is re-read and verified"),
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
            "退出码：0 = 成功；1 = --check-update 发现新版本；2 = 未知命令 / 参数不足 / 预检中止；\n"
            + "        3 = 更新检查 / 下载失败（限流 / 网络不可达 / 仓库或资产不存在 / 更新包无效）；4 = 更新目标目录不可写 / 空间不足；\n"
            + "        5 = 等待进程超时 / 替换失败（已回滚）。失败原因见报告或 update.log。",
            "Exit codes: 0 = success; 1 = --check-update found a newer version; 2 = unknown command / missing arguments / preflight abort;\n"
            + "        3 = update check / download failed (rate limited / network unreachable / repository or asset missing / invalid package); 4 = update target not writable / not enough disk space;\n"
            + "        5 = wait for process timed out / replacement failed (rolled back). See the report or update.log for details."),
        ["help.readme"] = (
            "完整说明见 C:\\BDTool\\README.md",
            "Full documentation: C:\\BDTool\\README.md"),

        // ==== 在线更新（GUI 工具栏 / 对话框 / 状态栏） ====
        ["update.checkButton"] = ("检查更新", "Check Updates"),
        ["update.checkTip"] = (
            "检查 GitHub 上的最新 Release（只读网络，API 限流时自动退回 releases.atom；6 小时内的结果复用缓存，点击本按钮强制刷新）",
            "Check the latest GitHub Release (read-only; falls back to releases.atom when the API is rate limited; results younger than 6 h are cached, clicking this button forces a refresh)"),
        ["update.checking"] = ("正在检查更新…", "Checking for updates…"),
        ["update.statusChecking"] = ("正在检查更新…", "Checking for updates…"),
        ["update.statusLatest"] = ("已是最新版本 {0}", "Already the latest version {0}"),
        ["update.statusFound"] = ("发现新版本 {0}，点击右上角高亮按钮查看", "New version {0} available — click the highlighted button"),
        ["update.statusCheckFailed"] = ("更新检查失败（网络不可用，已忽略）", "Update check failed (network unavailable, ignored)"),
        ["update.statusCheckFailedKind"] = (
            "更新检查失败（{0}）：{1}",
            "Update check failed ({0}): {1}"),
        ["update.statusCheckFailedTip"] = (
            "更新检查失败（{0}）：{1}",
            "Update check failed ({0}): {1}"),
        ["update.cacheUsedLog"] = (
            "更新检查：使用 {0} 前的缓存结果（本次不联网，点「检查更新」可强制刷新）",
            "Update check: using the cached result from {0} ago (no network request; click \"Check Updates\" to force a refresh)"),
        ["update.atomFallbackLog"] = (
            "更新检查：GitHub API 失败（{0}），已退回 releases.atom 兜底",
            "Update check: GitHub API failed ({0}); fell back to releases.atom"),
        ["update.statusDownloading"] = ("正在下载更新…", "Downloading update…"),
        ["update.newVersionButton"] = ("有新版本 {0}", "New version {0}"),
        ["update.newVersionTip"] = (
            "点击查看更新说明并下载安装",
            "Click to see the release notes and download/install"),
        ["update.dialogTitle"] = ("发现新版本", "Update Available"),
        ["update.dialogHeader"] = ("当前版本 {0}  →  最新版本 {1}", "Current version {0}  →  latest version {1}"),
        ["update.notesLabel"] = ("更新说明（Release 说明前 20 行）：", "Release notes (first 20 lines):"),
        ["update.notesEmpty"] = ("（该版本没有发布说明）", "(This release has no notes)"),
        ["update.download"] = ("下载并更新", "Download & Update"),
        ["update.later"] = ("稍后", "Later"),
        ["update.skip"] = ("跳过此版本", "Skip This Version"),
        ["update.skippedLog"] = ("已跳过版本 {0}（写入设置 SkipVersion）", "Skipped version {0} (saved as SkipVersion)"),
        ["update.autoDisabled"] = ("设置里 AutoCheckUpdate=0，已关闭启动时自动检查", "Auto check disabled by AutoCheckUpdate=0"),
        ["update.latestLog"] = ("更新检查：当前 {0}，最新 {1}（已是最新版本）", "Update check: current {0}, latest {1} (up to date)"),
        ["update.foundLog"] = ("更新检查：发现新版本 {0}（当前 {1}）", "Update check: new version {0} found (current {1})"),
        ["update.checkFailedLog"] = ("更新检查失败（已忽略）：{0}", "Update check failed (ignored): {0}"),
        ["update.downloading"] = ("正在下载 {0}…", "Downloading {0}…"),
        ["update.downloadProgress"] = ("下载更新 {0}%（{1} / {2}）", "Downloading update {0}% ({1} / {2})"),
        ["update.downloadDone"] = ("下载完成：{0}（{1}）", "Download complete: {0} ({1})"),
        ["update.downloadFailed"] = ("更新下载失败：{0}", "Update download failed: {0}"),
        ["update.applyConfirmTitle"] = ("准备安装更新", "Ready to install the update"),
        ["update.applyConfirm"] = (
            "更新包已下载并通过校验：\n{0}\n\n现在退出 BDTool 并安装吗？\n"
            + "退出后更新器会替换程序文件（保留 settings.txt 与日志），然后自动启动新版本。",
            "The update package has been downloaded and verified:\n{0}\n\nQuit BDTool and install now?\n"
            + "The updater will replace the program files (keeping settings.txt and logs), then launch the new version."),
        ["update.applyLaunchFailed"] = ("无法启动更新器：{0}", "Could not start the updater: {0}"),
        ["update.zipKept"] = ("已取消安装，更新包保留在 {0}", "Installation cancelled; the package is kept at {0}"),
        ["update.busy"] = ("正在更新，请稍候…", "Updating, please wait…"),

        // ==== 在线更新（命令行） ====
        ["update.cliTitle"] = ("BDTool 在线更新", "BDTool online update"),
        ["update.cliRepo"] = ("仓库      : {0}", "Repository : {0}"),
        ["update.cliCurrent"] = ("当前版本  : {0}", "Current    : {0}"),
        ["update.cliSource"] = ("来源：{0}", "Source: {0}"),
        ["update.cliApiFailed"] = ("API 失败  : {0}", "API failed : {0}"),
        ["update.cliChecking"] = (
            "查询 GitHub 最新 Release（API 5 秒超时，失败退回 releases.atom；6 小时内的缓存结果直接复用）…",
            "Querying the latest GitHub Release (GitHub API 5 s timeout, falls back to releases.atom; cached results younger than 6 h are reused)…"),
        ["update.cliLatest"] = ("最新版本  : {0}（{1}）", "Latest     : {0} ({1})"),
        ["update.cliLatestUnknown"] = ("最新版本  : 获取失败", "Latest     : unavailable"),
        ["update.cliCheckFailed"] = ("更新检查失败：{0}", "Update check failed: {0}"),
        ["update.cliAsset"] = ("下载资产  : {0}（{1}，{2}）", "Asset      : {0} ({1}, {2})"),
        ["update.cliSizeUnknown"] = ("大小以下载响应为准", "size from the download response"),
        ["update.cliNoDigest"] = ("无 digest，跳过 sha256 校验", "no digest, sha256 check skipped"),
        ["update.cliAvailable"] = ("是否有更新: 是（{0} → {1}）", "Update     : yes ({0} -> {1})"),
        ["update.cliUpToDate"] = ("是否有更新: 否（已是最新版本 {0}）", "Update     : no (already latest {0})"),
        ["update.cliAssetMissing"] = (
            "⚠ 有更新，但这个 Release 没有 -win-x64.zip 资产，无法自动安装",
            "⚠ An update exists, but this release has no -win-x64.zip asset; cannot install automatically"),
        ["update.cliNotes"] = ("更新说明：", "Release notes:"),
        ["update.cliConfirm"] = ("是否现在下载并安装？[Y/n] ", "Download and install now? [Y/n] "),
        ["update.cliCancelled"] = ("已取消，未下载任何文件。", "Cancelled; nothing was downloaded."),
        ["update.cliDownloading"] = ("下载到 {0}", "Downloading to {0}"),
        ["update.cliProgress"] = ("  下载中 {0}%  {1} / {2}", "  Downloading {0}%  {1} / {2}"),
        ["update.cliDownloaded"] = ("下载并校验完成：{0}（{1}）", "Downloaded and verified: {0} ({1})"),
        ["update.cliDownloadFailed"] = ("更新下载失败：{0}", "Update download failed: {0}"),
        ["update.cliLaunchFailed"] = ("无法启动更新器：{0}", "Could not start the updater: {0}"),
        ["update.cliExitForUpdate"] = ("本进程即将退出，由更新器完成替换并启动新版本…", "Exiting now; the updater will replace the files and launch the new version…"),

        // ==== 在线更新（引擎 / 更新器错误与日志，zh/en 供 GUI 与命令行共用） ====
        ["update.errTimeout"] = ("更新检查超时（{0} 秒），请检查网络后重试", "Update check timed out after {0} s; check your network and retry"),
        ["update.sourceApi"] = ("GitHub API", "GitHub API"),
        ["update.sourceAtom"] = ("Atom（API 限流兜底）", "Atom (API rate-limit fallback)"),
        ["update.sourceCache"] = ("缓存（{0} 前）", "cache ({0} ago)"),
        ["update.errKindRateLimited"] = ("限流", "rate limited"),
        ["update.errKindUnreachable"] = ("网络不可达", "network unreachable"),
        ["update.errKindNotFound"] = ("仓库/资产不存在", "repository/asset not found"),
        ["update.errHintRateLimited"] = (
            "6 小时后再试，或设置 BDTOOL_GITHUB_TOKEN 提高 GitHub API 额度",
            "retry in 6 hours, or set BDTOOL_GITHUB_TOKEN to raise the GitHub API limit"),
        ["update.errHintUnreachable"] = ("请检查网络连接后重试", "check your network connection and retry"),
        ["update.errHintNotFound"] = (
            "请确认仓库地址 / Release 资产是否存在（见 README 的在线更新说明）",
            "check that the repository and release assets exist (see the online-update section in README)"),
        ["update.errBoth"] = (
            "{0} — {1}；{2}",
            "{0} — {1}; {2}"),
        ["update.errApiFailedLine"] = ("API 失败：{0}", "API failed: {0}"),
        ["update.errAtomFailedLine"] = ("Atom 兜底也失败：{0}", "Atom fallback also failed: {0}"),
        ["update.errApiUnparsable"] = (
            "GitHub 返回内容无法解析（缺少 tag_name）",
            "Cannot parse the GitHub response (no tag_name)"),
        ["update.errAtomUnparsable"] = (
            "releases.atom 内容无法解析（没有可用的 release entry）",
            "Cannot parse releases.atom (no usable release entry)"),
        ["update.errBadVersion"] = ("无法解析最新版本号：{0}", "Cannot parse the latest version: {0}"),
        ["update.errNoAsset"] = ("该 Release 没有可下载的 win-x64 zip 资产", "This release has no downloadable win-x64 zip asset"),
        ["update.errEmptyDownload"] = ("下载到的更新包是空文件", "The downloaded update package is empty"),
        ["update.errSizeMismatch"] = ("更新包大小不一致：下载 {0} 字节，应为 {1} 字节", "Update package size mismatch: got {0} bytes, expected {1} bytes"),
        ["update.errDigestMismatch"] = ("SHA-256 校验失败（期望 {0}），更新包可能不完整，已删除", "SHA-256 mismatch (expected {0}); the package may be incomplete and was deleted"),
        ["update.errDiskSpace"] = ("磁盘空间不足：可用 {0}，本次更新至少需要 {1}", "Not enough disk space: {0} free, at least {1} required"),
        ["update.errDownloadRetries"] = (
            "下载失败（已尝试 {0} 次，可能是网络/SSL 抖动）：{1}",
            "Download failed after {0} attempts (network/SSL issue?): {1}"),
        ["update.errZipMissing"] = ("更新包不存在：{0}", "Update package not found: {0}"),
        ["update.errZipEmpty"] = ("更新包是空 zip", "The update package is an empty zip"),
        ["update.errZipNoExe"] = ("更新包里没有 BDTool.exe，拒绝安装", "The update package contains no BDTool.exe; refusing to install"),
        ["update.errApplyArgs"] = (
            "参数错误。用法：--apply-update <zip> <目标目录> [--wait-pid N]",
            "Invalid arguments. Usage: --apply-update <zip> <target dir> [--wait-pid N]"),
        ["update.launchNoZip"] = ("更新包不存在：{0}", "Update package not found: {0}"),
        ["update.launchNoTarget"] = ("目标目录不存在：{0}", "Target directory not found: {0}"),
        ["update.launchNoSelf"] = ("无法定位当前程序文件（Environment.ProcessPath 为空）", "Cannot locate the running executable (Environment.ProcessPath is empty)"),
        ["update.launchStartFailed"] = ("启动更新器进程失败：{0}", "Failed to start the updater process: {0}"),
        ["update.launchStarted"] = ("更新器已启动：{0}（pid={1}）", "Updater started: {0} (pid={1})"),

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
