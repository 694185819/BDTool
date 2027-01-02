using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BDTool.Engine;
using BDTool.Models;
using Microsoft.Win32;
using L = BDTool.Localization.Strings;

namespace BDTool;

public partial class MainWindow : Window
{
    private string? _bdmvRoot;
    private Playlist? _currentPlaylist;
    private PlayItem? _currentPi;
    private int _currentPiIndex;
    /// <summary>语言候选（可下拉选择，也可直接输入自定义值）。</summary>
    public string[] LanguageOptions { get; } =
    {
        "zho", "chi", "yue", "jpn", "eng", "kor", "fre", "ger", "spa", "ita", "por", "rus", "und"
    };
    private readonly ObservableCollection<NewTrack> _newTracks = new();

    // ---------- 本地化状态：语言切换后用这些字段重建界面文字 ----------
    private TreeViewItem? _treeRoot;
    private readonly List<(TreeViewItem Item, PlayItem PlayItem)> _piNodes = new();
    private string? _discKind;      // 引擎诊断出的中文盘类型（数据值，显示时翻译）
    private bool _discFailed;
    private bool _discIs3D;
    private bool _suppressLanguageEvent;
    private string _statusKey = "status.ready";
    private object?[] _statusArgs = Array.Empty<object?>();
    private string _statusProgressRaw = "";
    private int _statusProgressPct;
    private bool _statusIsProgress;

    // ---------- 在线更新状态 ----------
    /// <summary>最近一次检查到的新版本（工具栏「有新版本」按钮点击时用）。</summary>
    private UpdateCheckResult? _pendingUpdate;
    /// <summary>检查 / 下载进行中（避免重复点击）。</summary>
    private bool _updateBusy;
    /// <summary>启动自动检查失败时是否已经在状态栏提示过（每次启动只提示一次，不打断用户）。</summary>
    private bool _updateFailureHintShown;

    public MainWindow(string? autoOpen = null, string? autoSup = null)
    {
        // 语言：优先读取上次保存的选择，没有则按系统区域判断（中文 → zh，否则 en）
        L.Initialize();
        InitializeComponent();
        GridNew.ItemsSource = _newTracks;
        InitializeLanguageCombo();
        L.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) =>
        {
            L.LanguageChanged -= OnLanguageChanged;
            if (_cts == null) foreach (var path in _converted) SubtitleJob.Clean(path);
        };
        ApplyLanguage();
        InitIsoBackend();

        LogLine(L.T("log.welcome"));
        LogLine(L.T("log.welcome1"));
        LogLine(L.T("log.welcome2"));
        LogLine(L.T("log.welcome3"));
        LogLine(L.T("log.welcome4"));
        _newTracks.CollectionChanged += (_, _) => UpdateNewTrackCount();

        LogLine(L.T("log.ready"));
        LogLine(L.T("log.versionNote"));

        // 启动 3 秒后在后台检查更新（不阻塞界面；AutoCheckUpdate=0 可关闭）
        Loaded += async (_, _) => await AutoCheckUpdateAsync();

        if (!string.IsNullOrWhiteSpace(autoOpen))
        {
            Loaded += (_, _) =>
            {
                Load(autoOpen);
                if (!string.IsNullOrWhiteSpace(autoSup)) AddSup(autoSup);
            };
        }
    }

    // ---------- 语言切换 ----------

    private void InitializeLanguageCombo()
    {
        _suppressLanguageEvent = true;
        try
        {
            CmbLang.Items.Clear();
            CmbLang.Items.Add(L.LanguageSelfName(L.Zh));   // 中文
            CmbLang.Items.Add(L.LanguageSelfName(L.En));   // English
            CmbLang.SelectedIndex = L.IsZh ? 0 : 1;
        }
        finally
        {
            _suppressLanguageEvent = false;
        }
    }

    private void CmbLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLanguageEvent) return;
        var lang = CmbLang.SelectedIndex == 1 ? L.En : L.Zh;
        if (lang == L.Language) return;
        L.SetLanguage(lang, persist: true);   // 触发 LanguageChanged → 立即刷新全部界面文字
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _suppressLanguageEvent = true;
        try { CmbLang.SelectedIndex = L.IsZh ? 0 : 1; }
        finally { _suppressLanguageEvent = false; }

        ApplyLanguage();
        InitIsoBackend();
        LogLine(L.T("log.langChanged", L.LanguageSelfName(L.Language)));
    }

    /// <summary>把所有静态界面文字（含列头、提示、状态栏）刷新为当前语言。</summary>
    private void ApplyLanguage()
    {
        Title = L.T("window.title", UpdateChecker.CurrentVersion);

        BtnOpen.Content = L.T("main.open");
        BtnOpen.ToolTip = L.T("main.openTip");
        BtnChapters.Content = L.T("main.chapters");
        BtnChapters.ToolTip = L.T("main.chaptersTip");
        BtnSupShift.Content = L.T("main.supShift");
        BtnSupShift.ToolTip = L.T("main.supShiftTip");
        BtnExtract.Content = L.T("main.extract");
        BtnExtract.ToolTip = L.T("main.extractTip");
        BtnBranchWizard.Content = L.T("main.branchWizard");
        BtnBranchWizard.ToolTip = L.T("main.branchWizardTip");
        TxtHint.Text = L.T("main.hint");
        TxtLangLabel.Text = L.T("main.language");
        TxtPath.Text = _bdmvRoot ?? L.T("main.notLoaded");

        TxtNewTrackCaption.Text = L.T("newTrack.title");
        BtnAddSub.Content = L.T("main.addSub");
        BtnAddAudio.Content = L.T("main.addAudio");
        BtnAddPair.Content = L.T("main.addPair");
        BtnAddPair.ToolTip = L.T("main.addPairTip");
        BtnMakeAc3.Content = L.T("main.makeAc3");
        BtnMakeAc3.ToolTip = L.T("main.makeAc3Tip");
        BtnPickAc3.Content = L.T("main.pickAc3");
        BtnPickAc3.ToolTip = L.T("main.pickAc3Tip");
        BtnConvert.Content = L.T("main.convert");
        BtnConvert.ToolTip = L.T("main.convertTip");
        BtnReplace.Content = L.T("main.replace");
        BtnRemove.Content = L.T("main.remove");
        BtnValidate.Content = L.T("main.validate");
        ChkDual3D.Content = L.T("main.dual3d");
        ChkDual3D.ToolTip = L.T("main.dual3dTip");
        BtnBuild.Content = L.T("main.build");
        BtnBuild.ToolTip = L.T("main.buildTip");

        // 在线更新（检查更新按钮常驻；有新版本时前面的高亮按钮才显示）
        BtnCheckUpdate.Content = L.T("update.checkButton");
        BtnCheckUpdate.ToolTip = L.T("update.checkTip");
        if (_pendingUpdate != null)
        {
            BtnNewVersion.Content = L.T("update.newVersionButton", _pendingUpdate.LatestTag ?? _pendingUpdate.LatestVersion);
            BtnNewVersion.ToolTip = L.T("update.newVersionTip");
        }

        BtnCancel.Content = L.T("status.cancel");
        BtnIso.Content = L.T("status.iso");
        RefreshIsoBackendItems();
        BtnIso.ToolTip = L.T("status.isoTip");
        TxtDiscType.ToolTip = L.T("status.discTip");

        // 列头按索引对应 XAML 里的列顺序（DataGridColumn 不在可视树里，无法用 x:Name 直接引用）
        Grid1.Columns[0].Header = L.T("grid.delete");       // 删
        Grid1.Columns[3].Header = L.T("grid.typeCode");     // 类型码
        Grid1.Columns[4].Header = L.T("grid.kind");         // 归属
        Grid1.Columns[5].Header = L.T("grid.codec");        // 编码
        Grid1.Columns[6].Header = L.T("grid.language");     // 语言
        Grid1.Columns[7].Header = L.T("grid.attributes");   // 属性

        GridNew.Columns[0].Header = L.T("grid.file");        // 文件
        GridNew.Columns[1].Header = L.T("grid.mediaType");   // 类型
        GridNew.Columns[2].Header = L.T("grid.language");    // 语言
        GridNew.Columns[3].Header = L.T("grid.delay");       // 延迟(ms)
        GridNew.Columns[4].Header = L.T("grid.resolution");  // 分辨率
        GridNew.Columns[5].Header = L.T("grid.frameRate");   // 帧率
        GridNew.Columns[6].Header = L.T("grid.duration");    // 时长
        GridNew.Columns[7].Header = L.T("grid.size");        // 大小
        GridNew.Columns[8].Header = L.T("grid.ac3");         // AC-3 伴轨
        GridNew.Columns[9].Header = L.T("grid.displayName"); // 中名

        UpdateNewTrackCount();
        UpdateClipText();
        UpdateDiscTypeText();
        RefreshTreeTexts();
        RefreshStatusText();

        // 让“归属 / 类型”列里的引擎中文枚举值按新语言重新显示
        Grid1.Items.Refresh();
        GridNew.Items.Refresh();
    }

    private void UpdateNewTrackCount() =>
        TxtNewCount.Text = L.T("main.newTrackCount", _newTracks.Count);

    private void UpdateClipText()
    {
        if (_currentPi == null)
        {
            TxtClip.Text = L.T("main.noClip");
            return;
        }
        var prefix = _currentPlaylist != null && _currentPlaylist.PlayItems.Count > 1
            ? $"[PI#{_currentPiIndex + 1}/{_currentPlaylist.PlayItems.Count}] "
            : "";
        TxtClip.Text = prefix + L.DisplayEngineText(_currentPi.Header);
    }

    private void UpdateDiscTypeText()
    {
        if (_bdmvRoot == null) { TxtDiscType.Text = L.T("status.discNone"); return; }
        if (_discFailed) { TxtDiscType.Text = L.T("status.discFailed"); return; }
        var suffix = _discIs3D ? L.T("status.ssifDetected") : "";
        TxtDiscType.Text = L.T("status.discType", L.Display(_discKind), suffix);
    }

    private void RefreshTreeTexts()
    {
        if (_treeRoot != null) _treeRoot.Header = L.T("tree.playlists", _treeRoot.Items.Count);
        foreach (var (item, pi) in _piNodes)
            item.Header = L.T("tree.piNode", pi.Clip, pi.DurationText, pi.Streams.Count);
    }

    // ---------- 状态栏 ----------

    private void SetStatus(string key, params object?[] args)
    {
        _statusIsProgress = false;
        _statusKey = key;
        _statusArgs = args;
        RefreshStatusText();
    }

    private void SetProgressStatus(string raw, int pct)
    {
        _statusIsProgress = true;
        _statusProgressRaw = raw;
        _statusProgressPct = pct;
        RefreshStatusText();
    }

    private void RefreshStatusText()
    {
        if (!_statusIsProgress)
        {
            TxtStatus.Text = L.T(_statusKey, _statusArgs);
            return;
        }
        var msg = TranslateProgress(_statusProgressRaw);
        TxtStatus.Text = string.IsNullOrEmpty(msg) ? $"{_statusProgressPct}%" : $"{msg}  {_statusProgressPct}%";
    }

    /// <summary>BuildRunner / IsoRunner 传上来的进度消息是中文的技术串，只在显示时翻译（不改那两个文件）。</summary>
    private static string TranslateProgress(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        switch (raw)
        {
            case "复制盘结构": return L.T("progress.copy");
            case "3D 双路注入中": return L.T("progress.dual3d");
            case "重封装中": return L.T("progress.remux");
            case "校验": return L.T("progress.verify");
            case "完成": return L.T("progress.done");
            case "封装中": return L.T("progress.iso");
            case "校验 UDF": return L.T("progress.verifyUdf");
            case "拆分字幕": return L.T("progress.split");
            case "注入 clip": return L.T("progress.inject");
            case "重建 CLPI": return L.T("progress.finish");
        }
        int sp = raw.IndexOf(' ');
        if (sp > 0)
        {
            var head = raw[..sp];
            var tail = raw[(sp + 1)..];
            if (head == "复制盘结构") return L.T("progress.copy") + " " + tail;
            if (head == "封装中") return L.T("progress.iso") + " " + tail;
        }
        return raw; // 未知的新进度文案原样显示
    }

    private void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("dlg.openBdmvTitle") };
        if (dlg.ShowDialog() != true) return;
        Load(dlg.FolderName);
    }

    // ---------- 在线更新（GitHub Release 检查 / 下载 / 交给更新器） ----------

    /// <summary>启动时后台检查：延迟 3 秒，不阻塞界面；AutoCheckUpdate=0 时跳过。</summary>
    private async Task AutoCheckUpdateAsync()
    {
        if (IsAutoCheckDisabled())
        {
            LogLine(L.T("update.autoDisabled"));
            return;
        }
        try
        {
            await Task.Delay(3000);
        }
        catch
        {
            return;
        }
        if (!IsLoaded) return;
        await CheckUpdateAsync(manual: false);
    }

    private static bool IsAutoCheckDisabled()
    {
        var v = ReadSetting("AutoCheckUpdate");
        if (string.IsNullOrWhiteSpace(v)) return false;
        v = v.Trim();
        return v == "0"
               || v.Equals("false", StringComparison.OrdinalIgnoreCase)
               || v.Equals("off", StringComparison.OrdinalIgnoreCase)
               || v.Equals("no", StringComparison.OrdinalIgnoreCase);
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e) => await CheckUpdateAsync(manual: true);

    private async void BtnNewVersion_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null) return;
        var choice = ShowUpdateDialog(_pendingUpdate);
        switch (choice)
        {
            case UpdateChoice.Download:
                await DownloadAndApplyUpdateAsync(_pendingUpdate);
                break;
            case UpdateChoice.Skip:
                WriteSetting("SkipVersion", _pendingUpdate.LatestTag ?? _pendingUpdate.LatestVersion ?? "");
                LogLine(L.T("update.skippedLog", _pendingUpdate.LatestTag ?? _pendingUpdate.LatestVersion ?? ""));
                break;
            default:
                break; // 稍后：什么都不做
        }
    }

    /// <summary>
    /// 检查更新：手动点按钮 = 强制刷新（force，忽略 6 小时缓存）；启动自动检查 = 允许用缓存，避免每次启动都发请求。
    /// manual=true 时在状态栏 / 日志给出结果；自动检查只在日志写一行，失败时状态栏提示一次（非阻塞，不弹窗）。
    /// 有更新时显示工具栏「有新版本 vX.Y.Z」按钮，同时记住结果供点击使用。
    /// </summary>
    private async Task CheckUpdateAsync(bool manual)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        BtnCheckUpdate.IsEnabled = false;
        try
        {
            if (manual)
            {
                SetStatus("update.statusChecking");
                LogLine(L.T("update.checking"));
            }

            var r = await UpdateChecker.CheckAsync(force: manual);

            // 数据来源写进日志：缓存命中说明这次没有网络请求；Atom 兜底说明 API 被限流了。
            if (r.FromCache)
                LogLine(L.T("update.cacheUsedLog", UpdateChecker.FormatAge(r.CacheAge ?? TimeSpan.Zero)));
            if (r.Source == UpdateSource.AtomFallback && !string.IsNullOrWhiteSpace(r.ApiErrorMessage))
                LogLine(L.T("update.atomFallbackLog", UpdateChecker.DescribeFailure(r.ApiErrorKind, r.ApiErrorMessage)));

            if (r.Status != UpdateCheckStatus.Ok)
            {
                LogLine(L.T("update.checkFailedLog", r.ErrorMessage ?? ""));
                var kindText = UpdateChecker.DescribeErrorKind(r.ErrorKind);
                var hint = UpdateChecker.ErrorHint(r.ErrorKind);
                // 手动检查：每次都提示；自动检查：每次启动只提示一次（状态栏，非阻塞）
                if (manual || !_updateFailureHintShown)
                {
                    _updateFailureHintShown = true;
                    SetStatus("update.statusCheckFailedKind", kindText, hint);
                    TxtStatus.ToolTip = L.T("update.statusCheckFailedTip", kindText, r.ErrorMessage ?? "");
                }
                return;
            }
            if (!r.HasUpdate)
            {
                LogLine(L.T("update.latestLog", r.CurrentVersion, r.LatestVersion ?? "?"));
                if (manual)
                {
                    TxtStatus.ToolTip = null;
                    SetStatus("update.statusLatest", r.CurrentVersion);
                }
                return;
            }

            // 自动检查：遵守「跳过此版本」；手动检查永远显示
            if (!manual)
            {
                var skip = ReadSetting("SkipVersion");
                if (!string.IsNullOrWhiteSpace(skip)
                    && string.Equals(skip.Trim(), r.LatestTag, StringComparison.OrdinalIgnoreCase))
                {
                    LogLine(L.T("update.skippedLog", r.LatestTag ?? ""));
                    return;
                }
            }

            _pendingUpdate = r;
            BtnNewVersion.Content = L.T("update.newVersionButton", r.LatestTag ?? r.LatestVersion ?? "?");
            BtnNewVersion.ToolTip = L.T("update.newVersionTip");
            BtnNewVersion.Visibility = Visibility.Visible;
            LogLine(L.T("update.foundLog", r.LatestTag ?? "?", r.CurrentVersion));
            if (manual)
            {
                TxtStatus.ToolTip = null;
                SetStatus("update.statusFound", r.LatestTag ?? "?");
            }
        }
        catch (Exception ex)
        {
            // 自动检查绝不能因为更新逻辑异常弹窗 / 崩溃
            LogLine(L.T("update.checkFailedLog", ex.Message));
            if (manual) SetStatus("update.statusCheckFailed");
        }
        finally
        {
            _updateBusy = false;
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    private enum UpdateChoice
    {
        Download,
        Later,
        Skip,
    }

    /// <summary>更新对话框：当前 / 最新版本 + Release 说明前 20 行 + 下载并更新 / 稍后 / 跳过此版本。</summary>
    private UpdateChoice ShowUpdateDialog(UpdateCheckResult r)
    {
        var choice = UpdateChoice.Later;
        var win = new Window
        {
            Title = L.T("update.dialogTitle"),
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            Width = 660,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            FontFamily = FontFamily,
            FontSize = 13,
        };

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = L.T("update.dialogHeader", r.CurrentVersion, r.LatestVersion ?? r.LatestTag ?? "?"),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10),
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.T("update.notesLabel"),
            Foreground = System.Windows.Media.Brushes.Gray,
            Margin = new Thickness(0, 0, 0, 4),
        });

        var notes = UpdateChecker.FirstLines(r.Body, 20);
        var notesBox = new TextBox
        {
            Text = notes.Length > 0 ? notes : L.T("update.notesEmpty"),
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 220,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xFC, 0xFC, 0xFC)),
            IsTabStop = false,
            Margin = new Thickness(0, 0, 0, 4),
        };
        panel.Children.Add(notesBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };

        Button MakeButton(string text, UpdateChoice c, bool isDefault, bool isCancel)
        {
            var b = new Button
            {
                Content = text,
                Padding = new Thickness(14, 5, 14, 5),
                Margin = new Thickness(8, 0, 0, 0),
                MinWidth = 96,
                IsDefault = isDefault,
                IsCancel = isCancel,
            };
            b.Click += (_, _) => { choice = c; win.Close(); };
            return b;
        }

        buttons.Children.Add(MakeButton(L.T("update.later"), UpdateChoice.Later, false, true));
        buttons.Children.Add(MakeButton(L.T("update.skip"), UpdateChoice.Skip, false, false));
        buttons.Children.Add(MakeButton(L.T("update.download"), UpdateChoice.Download, true, false));
        panel.Children.Add(buttons);
        win.Content = panel;
        win.ShowDialog();
        return choice;
    }

    /// <summary>下载 → 校验 → 用户确认 → 复制更新器到 %TEMP% 并启动 → 本进程退出（更新器替换文件后启动新版本）。</summary>
    private async Task DownloadAndApplyUpdateAsync(UpdateCheckResult r)
    {
        if (r.Asset == null)
        {
            MessageBox.Show(this, L.T("update.cliAssetMissing"), L.T("update.dialogTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_updateBusy) return;
        _updateBusy = true;
        BtnCheckUpdate.IsEnabled = false;
        BtnNewVersion.IsEnabled = false;
        try
        {
            var dir = UpdateChecker.CreateDownloadDirectory();
            var zip = Path.Combine(dir, Path.GetFileName(r.Asset.Name));
            LogLine(L.T("update.downloading", r.Asset.Name));
            SetStatus("update.statusDownloading");

            var progress = new Progress<DownloadProgress>(p =>
            {
                Bar.Value = p.Percent < 0 ? 0 : p.Percent;
                SetProgressStatus(
                    L.T("update.downloadProgress",
                        p.Percent < 0 ? "?" : p.Percent.ToString(),
                        UpdateChecker.FormatBytes(p.Received),
                        p.Total > 0 ? UpdateChecker.FormatBytes(p.Total) : "?"),
                    p.Percent < 0 ? 0 : p.Percent);
            });
            await UpdateChecker.DownloadAsync(r.Asset, zip, progress);
            Bar.Value = 100;
            LogLine(L.T("update.downloadDone", zip, UpdateChecker.FormatBytes(new FileInfo(zip).Length)));
            SetStatus("status.ready");

            var answer = MessageBox.Show(this,
                L.T("update.applyConfirm", zip),
                L.T("update.applyConfirmTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                LogLine(L.T("update.zipKept", zip));
                return;
            }

            if (!SelfUpdater.Launch(zip, AppContext.BaseDirectory, out var launchMessage))
            {
                LogLine(L.T("update.applyLaunchFailed", launchMessage));
                MessageBox.Show(this, L.T("update.applyLaunchFailed", launchMessage),
                    L.T("update.dialogTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            LogLine(launchMessage);
            LogLine(L.T("update.cliExitForUpdate"));
            // 退出本进程，让更新器（已复制到 %TEMP%）等到句柄释放后替换文件并启动新版本
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            LogLine(L.T("update.downloadFailed", ex.Message));
            SetStatus("status.ready");
            Bar.Value = 0;
            MessageBox.Show(this, L.T("update.downloadFailed", ex.Message), L.T("update.dialogTitle"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _updateBusy = false;
            BtnCheckUpdate.IsEnabled = true;
            BtnNewVersion.IsEnabled = true;
        }
    }

    // ---------- 拖放与路径记忆 ----------

    private static string? ReadSetting(string key) => L.ReadSetting(key);

    private static void WriteSetting(string key, string value) => L.WriteSetting(key, value);
    // ---------- ISO 封装后端选择 ----------

    private static readonly string[] IsoBackendKeys = { "auto", "imgburn", "imapi2", "udf" };
    private bool _isoBackendReady;

    private static string IsoBackendLabel(string key) => key switch
    {
        "imgburn" => L.T("iso.backend.imgburn"),
        "imapi2" => L.T("iso.backend.imapi2"),
        "udf" => L.T("iso.backend.udf"),
        _ => L.T("iso.backend.auto"),
    };

    private void InitIsoBackend()
    {
        var saved = ReadSetting("IsoBackend");
        int idx = Array.IndexOf(IsoBackendKeys, (saved ?? "").Trim().ToLowerInvariant());
        if (idx < 0) idx = 0;
        _isoBackendReady = true;
        RefreshIsoBackendItems(idx);
    }

    private void RefreshIsoBackendItems(int? forceIndex = null)
    {
        if (!_isoBackendReady) return;
        int keep = CmbIsoBackend.SelectedIndex;
        if (forceIndex.HasValue) keep = forceIndex.Value;
        if (keep < 0 || keep >= IsoBackendKeys.Length) keep = 0;

        _isoBackendReady = false;
        CmbIsoBackend.Items.Clear();
        foreach (var k in IsoBackendKeys) CmbIsoBackend.Items.Add(IsoBackendLabel(k));
        CmbIsoBackend.SelectedIndex = keep;
        CmbIsoBackend.ToolTip = L.T("iso.backend.tip");
        _isoBackendReady = true;
    }

    private string IsoBackendKey()
    {
        int i = CmbIsoBackend.SelectedIndex;
        return i >= 0 && i < IsoBackendKeys.Length ? IsoBackendKeys[i] : "auto";
    }

    private void CmbIsoBackend_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isoBackendReady) return;
        WriteSetting("IsoBackend", IsoBackendKey());
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] items || items.Length == 0) return;
        e.Handled = true;

        var split = SplitDroppedPaths(items);
        var discs = split[0];
        var subs = split[1];
        var auds = split[2];
        var unknown = split[3];

        // 1) 先处理盘：只有当前没加载盘、或用户确认后才切换；拖入字幕/音轨绝不影响已加载的盘
        if (discs.Count > 0) LoadDroppedDisc(discs);

        // 2) 把字幕 / 音轨加进「新增轨道」（混合拖入时盘已先加载，这里按盘的时间轴做校验）
        foreach (var p in subs) await AddDroppedSubtitle(p);
        foreach (var p in auds) AddAudio(p);

        // 3) 无法识别的文件：只提示，不改变任何状态
        foreach (var p in unknown) LogLine(L.T("log.dropUnsupported", Path.GetFileName(p)));
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        var items = e.Data.GetData(DataFormats.FileDrop) as string[];
        e.Effects = items != null && items.Any(x => ClassifyDrop(x) != DropKind.Unsupported)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>拖入路径的分类（只看目录/扩展名，不读文件内容）。</summary>
    private enum DropKind { Disc, Subtitle, Audio, Unsupported }

    private static readonly string[] SubtitleExts = { ".sup", ".ass", ".srt" };
    private static readonly string[] AudioExts = { ".ac3", ".dts", ".dtshd", ".thd" };

    private static DropKind ClassifyDrop(string path)
    {
        if (Directory.Exists(path)) return DropKind.Disc;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (SubtitleExts.Contains(ext)) return DropKind.Subtitle;
        if (AudioExts.Contains(ext)) return DropKind.Audio;
        return DropKind.Unsupported;
    }

    /// <summary>
    /// 把一次拖入的路径分流成 4 组：[0] 目录（候选原盘）/ [1] 字幕 / [2] 音轨 / [3] 不支持。
    /// 纯函数（不碰界面状态），窗口的 Drop / DragOver 与回归检查共用同一套判断。
    /// </summary>
    internal static List<string>[] SplitDroppedPaths(IEnumerable<string> items)
    {
        var discs = new List<string>();
        var subs = new List<string>();
        var auds = new List<string>();
        var unknown = new List<string>();
        foreach (var raw in items)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            switch (ClassifyDrop(raw))
            {
                case DropKind.Disc: discs.Add(raw); break;
                case DropKind.Subtitle: subs.Add(raw); break;
                case DropKind.Audio: auds.Add(raw); break;
                default: unknown.Add(raw); break;
            }
        }
        return new List<string>[] { discs, subs, auds, unknown };
    }

    /// <summary>
    /// 拖入目录 / 含 BDMV 的路径：按“打开 BDMV”流程处理。
    /// 已加载其它盘时先弹确认框；确认框里选“否”只保留当前盘，不动新增轨道。
    /// </summary>
    private void LoadDroppedDisc(List<string> paths)
    {
        string? target = null;
        string? resolved = null;
        foreach (var p in paths)
        {
            var r = Bdmv.Resolve(p);
            if (r != null) { target = p; resolved = r; break; }
        }
        if (target == null || resolved == null)
        {
            LogLine(L.T("log.bdmvNotFound", paths[0]));
            return;
        }
        if (_bdmvRoot != null && string.Equals(_bdmvRoot, resolved, StringComparison.OrdinalIgnoreCase))
        {
            LogLine(L.T("log.dropSameDisc"));
            return;
        }
        if (_bdmvRoot != null)
        {
            var answer = MessageBox.Show(this,
                L.T("dlg.dropSwitchConfirm", _bdmvRoot, resolved),
                L.T("dlg.dropSwitchTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                LogLine(L.T("log.dropKeepCurrent"));
                return;
            }
        }
        Load(target);
    }

    /// <summary>拖入字幕：.sup 直接读；.ass / .srt 先经 sub2sup 转成 PGS 再加入。</summary>
    private async Task AddDroppedSubtitle(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() == ".sup")
        {
            try { AddSup(path); }
            catch (Exception ex) { LogLine(L.T("log.dropAddFailed", Path.GetFileName(path), ex.Message)); }
            return;
        }
        await ConvertAndAddSub(path);
    }

    private void Load(string path)
    {
        Tree.Items.Clear();
        Grid1.ItemsSource = null;
        _currentPlaylist = null;
        _currentPi = null;
        _newTracks.Clear();
        _lastBuildRoot = null;
        BtnIso.IsEnabled = false;
        _treeRoot = null;
        _piNodes.Clear();
        _bdmvRoot = null;
        _discKind = null;
        _discFailed = false;
        _discIs3D = false;
        Log.Clear();
        try { File.WriteAllText(LogPath, ""); } catch { }
        TxtPath.Text = L.T("main.notLoaded");
        UpdateClipText();
        UpdateDiscTypeText();
        ChkDual3D.Visibility = Visibility.Collapsed;
        ChkDual3D.IsChecked = false;
        BtnChapters.IsEnabled = false;
        BtnBranchWizard.Visibility = Visibility.Collapsed;

        var bdmv = Bdmv.Resolve(path);
        if (bdmv == null)
        {
            LogLine(L.T("log.bdmvNotFound", path));
            return;
        }

        _bdmvRoot = bdmv;
        TxtPath.Text = bdmv;
        LogLine(L.T("log.bdmvRoot", bdmv));

        // 盘类型诊断：3D 盘（检测到 SSIF）时才显示「3D 双路注入」勾选框
        try
        {
            var diag = DiscDiagnosis.Run(bdmv);
            bool is3D = diag.Kind == "3D 盘";
            bool isBranch = diag.Kind == "肉酱盘";
            _discKind = diag.Kind;
            _discIs3D = is3D;
            _discFailed = false;
            UpdateDiscTypeText();
            LogLine(L.T("log.discType", L.Display(diag.Kind), diag.Summary));
            ChkDual3D.Visibility = is3D ? Visibility.Visible : Visibility.Collapsed;
            ChkDual3D.IsEnabled = is3D;
            if (!is3D) ChkDual3D.IsChecked = false;
            // 肉酱盘才显示「肉酱盘一键注入…」按钮
            BtnBranchWizard.Visibility = isBranch ? Visibility.Visible : Visibility.Collapsed;
            if (isBranch) LogLine(L.T("log.branchDetected"));
        }
        catch (Exception ex)
        {
            _discFailed = true;
            UpdateDiscTypeText();
            ChkDual3D.Visibility = Visibility.Collapsed;
            ChkDual3D.IsChecked = false;
            BtnBranchWizard.Visibility = Visibility.Collapsed;
            LogLine(L.T("log.discFail", ex.Message));
        }

        var m2tsDir = Path.Combine(bdmv, "STREAM");
        if (Directory.Exists(m2tsDir))
        {
            var clips = Directory.GetFiles(m2tsDir, "*.m2ts");
            long total = 0;
            foreach (var c in clips) total += new FileInfo(c).Length;
            LogLine(L.T("log.stream", clips.Length, total / 1024.0 / 1024 / 1024));
        }

        var plDir = Path.Combine(bdmv, "PLAYLIST");
        if (!Directory.Exists(plDir))
        {
            LogLine(L.T("log.noPlaylist"));
            return;
        }

        var files = Directory.GetFiles(plDir, "*.mpls").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        LogLine(L.T("log.playlistCount", files.Length));
        LogLine("");

        _treeRoot = new TreeViewItem { Header = L.T("tree.playlists", files.Length), IsExpanded = true };
        Tree.Items.Add(_treeRoot);

        int ok = 0, fail = 0;
        foreach (var f in files)
        {
            Playlist pl;
            try { pl = MplsParser.Parse(f); ok++; }
            catch (Exception ex)
            {
                fail++;
                LogLine(L.T("log.parseFail", Path.GetFileName(f), ex.Message));
                continue;
            }

            var node = new TreeViewItem { Header = pl.TreeNodeText, Tag = pl };
            foreach (var pi in pl.PlayItems)
            {
                var piNode = new TreeViewItem
                {
                    Header = L.T("tree.piNode", pi.Clip, pi.DurationText, pi.Streams.Count),
                    Tag = pi
                };
                node.Items.Add(piNode);
                _piNodes.Add((piNode, pi));
            }
            _treeRoot.Items.Add(node);

            LogLine($"  {pl.Name}  {pl.DurationText}  {pl.PlayItems.Count} PI  " +
                    $"{pl.PlayItems.Sum(x => x.Streams.Count)} 轨  SubPath={pl.SubPathCount}");
            foreach (var w in pl.Warnings) LogLine($"      ⚠ {w}");
        }

        LogLine("");
        LogLine(L.T("log.loadDone", ok, fail));
        var nodes = _treeRoot.Items.OfType<TreeViewItem>().Where(n => n.Tag is Playlist { PlayItems.Count: > 0 }).ToList();
        var main = DiscDiagnosis.FindMainPlaylist(nodes.Select(n => (Playlist)n.Tag).ToList(), bdmv);
        var selected = main == null ? nodes.FirstOrDefault() : nodes.First(n => ReferenceEquals(n.Tag, main));
        if (selected != null) selected.IsSelected = true;
        if (main != null) LogLine(L.T("log.mainCandidate", main.Name));
    }

    private void Tree_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem item) return;

        switch (item.Tag)
        {
            case PlayItem pi:
                if (item.Parent is not TreeViewItem { Tag: Playlist owner }) return;
                _currentPlaylist = owner;
                ShowPlayItem(pi);
                break;
            case Playlist pl:
                _currentPlaylist = pl;
                if (pl.PlayItems.Count > 0) ShowPlayItem(pl.PlayItems[0]);
                else
                {
                    _currentPi = null;
                    _currentPiIndex = -1;
                    Grid1.ItemsSource = null;
                    BtnExtract.IsEnabled = false;
                    UpdateClipText();
                }
                break;
        }
    }

    private void ShowPlayItem(PlayItem pi)
    {
        _currentPi = pi;
        _currentPiIndex = _currentPlaylist?.PlayItems.IndexOf(pi) ?? -1;
        UpdateClipText();
        Grid1.ItemsSource = pi.Streams;
        // 默认选中第一条轨道，让「提取选中轨道…」按钮可用
        Grid1.SelectedIndex = pi.Streams.Count > 0 ? 0 : -1;
        BtnExtract.IsEnabled = pi.Streams.Count > 0;
        BtnChapters.IsEnabled = _currentPlaylist != null && ResolveMplsPath(_currentPlaylist) is { } m && File.Exists(m);

        var v = pi.Streams.FirstOrDefault(s => s.Kind == "主视频");
        if (v != null)
            LogLine(L.T("log.selected", pi.Clip, v.Codec, v.Attributes));
    }

    /// <summary>播放列表对应的 mpls 完整路径（解析时已记录 FullPath；兜底用 BDMV/PLAYLIST/名字）。</summary>
    private string? ResolveMplsPath(Playlist pl)
    {
        if (!string.IsNullOrWhiteSpace(pl.FullPath) && File.Exists(pl.FullPath)) return pl.FullPath;
        if (_bdmvRoot == null) return null;
        var p = Path.Combine(_bdmvRoot, "PLAYLIST", pl.Name);
        return File.Exists(p) ? p : null;
    }

    // ---------- 新增轨道 ----------

    /// <summary>调用 sub2sup 把各种字幕格式转成 PGS（按主视频选择配置）。</summary>
    private async void BtnConvert_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("dlg.subFileTitle"),
            Filter = L.T("dlg.subFileFilter"),
        };
        if (dlg.ShowDialog() != true) return;

        await ConvertAndAddSub(dlg.FileName);
    }

    /// <summary>把 .ass / .srt 等字幕转成 PGS（sub2sup），成功后再作为新增字幕轨道加入。</summary>
    private readonly List<string> _converted = new();

    private async Task ConvertAndAddSub(string input)
    {
        var target = _currentPi;
        var source = _bdmvRoot;
        var srcRoot = ReadSetting("Sub2SupSrc") ?? @"C:\BDTool\sub2sup\sub2sup-main\src";
        if (!Directory.Exists(srcRoot))
        {
            LogLine(L.T("log.sub2supMissing", srcRoot));
            LogLine(L.T("log.sub2supHint"));
            return;
        }

        double fps = 23.976;
        var v = _currentPi?.Streams.FirstOrDefault(s => s.Kind == "主视频");
        if (v != null)
            fps = v.RawRate switch
            {
                1 => 23.976, 2 => 24, 3 => 25, 4 => 29.97, 6 => 50, 7 => 59.94, _ => 23.976
            };

        var (profile, brightness) = SubtitleJob.Profile(v);
        LogLine("");
        LogLine(L.T("log.sub2supCall", Path.GetFileName(input), fps, profile + " / Y=" + brightness));
        string? outSup = null;
        try
        {
            outSup = SubtitleJob.CreateOutput(input);
            var psi = new System.Diagnostics.ProcessStartInfo("py")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in new[]
            {
                "-3", "-m", "sub2sup", "--cli", input,
                "--out", outSup,
                "--profile", profile,
                "--hdr-target", brightness,
                "--fps", fps.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                "--verify",
            }) psi.ArgumentList.Add(a);
            psi.Environment["PYTHONPATH"] = srcRoot;
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            var log = new System.Text.StringBuilder();
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) { LogLine(L.T("log.pythonFail")); return; }
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            log.AppendLine(await stdout).AppendLine(await stderr);
            if (!ReferenceEquals(target, _currentPi) || source != _bdmvRoot || !IsLoaded)
            {
                LogLine(L.T("log.changedTarget"));
                return;
            }
            if (!SubtitleJob.Accept(p.ExitCode, outSup))
            {
                LogLine("sub2sup exit=" + p.ExitCode);
                LogLine(L.T("log.convertFail"));
                foreach (var line in log.ToString().Split('\n').Take(12)) LogLine("   " + line.TrimEnd());
                return;
            }
            foreach (var line in log.ToString().Split('\n').Where(x => x.Contains("自检") || x.Contains("写入完成")).Take(3))
                LogLine("   " + line.Trim());

            LogLine(L.T("log.convertDone", outSup));
            AddSup(outSup);
            _converted.Add(outSup);
            outSup = null;
        }
        catch (Exception ex)
        {
            LogLine(L.T("log.convertError", ex.Message));
        }
        finally { if (outSup != null) SubtitleJob.Clean(outSup); }
    }

    private void BtnAddSub_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("dlg.supTitle"),
            Filter = L.T("dlg.supFilter"),
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;

        foreach (var f in dlg.FileNames) AddSup(f);
    }

    private void AddSup(string path)
    {
        var sup = SupFile.Load(path);
        var lang = LanguageDetect.Detect(path);

        var t = new NewTrack
        {
            FilePath = path,
            MediaKind = "字幕",
            FileSize = new FileInfo(path).Length,
            Sup = sup,
            SupWidth = sup.Width,
            SupHeight = sup.Height,
            SupFps = sup.FrameRate,
            SupDuration = sup.DurationSeconds,
            Language = lang,
            Resolution = sup.ResolutionText,
            FrameRateText = sup.FrameRateText,
            DurationText = sup.DurationSeconds > 0
                ? TimeSpan.FromSeconds(sup.DurationSeconds).ToString(@"hh\:mm\:ss\.fff")
                : "",
        };

        _newTracks.Add(t);

        LogLine(L.T("log.addSub", t.FileName));
        LogLine(L.T("log.subLang", lang, StreamEntry.LanguageName(lang)));
        LogLine(L.T("log.subInfo", sup.ResolutionText, sup.FrameRateText, t.DurationText, sup.SegmentCount));
        if (!sup.Valid) foreach (var w in sup.Warnings) LogLine($"   ⚠ {w}");

        CheckSupAgainstVideo(t);
    }

    private void CheckSupAgainstVideo(NewTrack t)
    {
        if (_currentPi == null) return;
        var v = _currentPi.Streams.FirstOrDefault(s => s.Kind == "主视频");
        if (v == null) return;

        var (vw, vh) = FormatToSize(v.RawFormat);
        var vfps = RateToFps(v.RawRate);

        if (t.SupWidth > 0 && vw > 0 && !SubtitleJob.Fits(t.SupWidth, t.SupHeight, vw, vh))
            LogLine(L.T("log.warnSupSize", t.SupWidth, t.SupHeight, vw, vh));

        if (t.SupFps > 0 && vfps > 0 && Math.Abs(t.SupFps - vfps) > 0.01)
            LogLine(L.T("log.warnSupFps", t.SupFps, vfps));

        if (t.SupDuration > 0 && t.SupDuration > _currentPi.DurationSeconds + 0.5)
            LogLine(L.T("log.warnSupDur", t.DurationText, _currentPi.DurationText));
    }

    private void BtnAddAudio_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("dlg.audioTitle"),
            Filter = L.T("dlg.audioFilter"),
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;

        foreach (var f in dlg.FileNames) AddAudio(f);
    }

    /// <summary>新增一条音轨（AC-3 / DTS / DTS-HD / TrueHD）；界面按钮与拖放共用。</summary>
    private void AddAudio(string path)
    {
        try
        {
            var lang = LanguageDetect.Detect(path);
            var t = new NewTrack
            {
                FilePath = path,
                MediaKind = "音轨",
                FileSize = new FileInfo(path).Length,
                Language = lang,
                DurationText = "",
            };
            _newTracks.Add(t);
            LogLine(L.T("log.addAudio", t.FileName, lang, t.SizeText));
        }
        catch (Exception ex)
        {
            LogLine(L.T("log.dropAddFailed", Path.GetFileName(path), ex.Message));
        }
    }

    private void BtnRemove_Click(object sender, RoutedEventArgs e)
    {
        if (GridNew.SelectedItem is NewTrack t)
        {
            _newTracks.Remove(t);
            LogLine(L.T("log.removeTrack", t.FileName));
        }
    }

    // ---------- TrueHD + AC-3 伴轨（--mkac3 / AUDPAIR 的界面入口） ----------

    private void BtnAddPair_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("dlg.thdTitle"),
            Filter = L.T("dlg.thdFilter"),
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;
        foreach (var f in dlg.FileNames) AddPair(f);
    }

    /// <summary>新增一条「音轨（TrueHD+AC3）」：THD 为 Path，AC-3 伴轨为 Path2。</summary>
    private void AddPair(string path)
    {
        var lang = LanguageDetect.Detect(path);
        var t = new NewTrack
        {
            FilePath = path,
            MediaKind = NewTrack.KindAudioPair,
            FileSize = new FileInfo(path).Length,
            Language = lang,
        };
        var ac3 = GuiTasks.CompanionAc3Path(path);
        if (File.Exists(ac3)) t.Ac3Path = ac3;
        _newTracks.Add(t);

        LogLine(L.T("log.addPair", t.FileName, lang, t.SizeText));
        if (t.Ac3Path.Length > 0)
            LogLine(L.T("log.pairAc3Exists", Path.GetFileName(ac3), new FileInfo(ac3).Length / 1024.0 / 1024));
        else
            LogLine(L.T("log.pairNeedAc3Hint"));
    }

    /// <summary>对选中的 TrueHD+AC3 轨道生成伴轨：等价于 --mkac3 &lt;THD&gt; &lt;同目录同名.ac3&gt; 640 &lt;报告&gt;。</summary>
    private async void BtnMakeAc3_Click(object sender, RoutedEventArgs e)
    {
        if (GridNew.SelectedItem is not NewTrack t || !t.IsAudioPair)
        {
            LogLine(L.T("log.ac3NeedPair"));
            return;
        }
        if (!File.Exists(t.FilePath))
        {
            LogLine(L.T("log.ac3ThdMissing", t.FilePath));
            return;
        }

        var outPath = GuiTasks.CompanionAc3Path(t.FilePath);
        if (File.Exists(outPath)
            && MessageBox.Show(this, L.T("log.ac3OverwriteConfirm", Path.GetFileName(outPath)),
                    L.T("main.makeAc3"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SetBusy(true);
        Bar.IsIndeterminate = true;
        SetStatus("status.ac3");
        LogLine("");
        LogLine(L.T("log.makeAc3Start", t.FileName, outPath, GuiTasks.DefaultAc3Kbps));
        try
        {
            var r = await Task.Run(() => GuiTasks.CreateAc3Companion(t.FilePath, GuiTasks.DefaultAc3Kbps,
                s => Dispatcher.Invoke(() => LogLine("  " + s))));
            t.Ac3Path = r.OutputPath;
            LogLine(L.T("log.makeAc3Done", r.OutputPath, new FileInfo(r.OutputPath).Length / 1024.0 / 1024));
            SetStatus("status.ac3Done");
        }
        catch (Ac3Creator.CreateException ex)
        {
            // 报告里已有完整过程与 ffmpeg stderr 摘要，挑前几行展示
            LogLine(L.T("log.makeAc3Fail", ex.Message));
            foreach (var line in ex.Report.Split('\n').Take(8)) LogLine("  " + line.TrimEnd());
            SetStatus("status.ac3Fail");
        }
        catch (Exception ex)
        {
            LogLine(L.T("log.makeAc3Fail", ex.Message));
            SetStatus("status.ac3Fail");
        }
        finally
        {
            Bar.IsIndeterminate = false;
            Bar.Value = 0;
            SetBusy(false);
        }
    }

    /// <summary>手动指定已有的 AC-3 伴轨文件。</summary>
    private void BtnPickAc3_Click(object sender, RoutedEventArgs e)
    {
        if (GridNew.SelectedItem is not NewTrack t || !t.IsAudioPair)
        {
            LogLine(L.T("log.ac3NeedPair"));
            return;
        }
        var dlg = new OpenFileDialog
        {
            Title = L.T("dlg.ac3Title"),
            Filter = L.T("dlg.ac3Filter"),
        };
        if (dlg.ShowDialog() != true) return;
        t.Ac3Path = dlg.FileName;
        LogLine(L.T("log.ac3Picked", t.FileName, Path.GetFileName(dlg.FileName)));
    }

    /// <summary>生成/构建这类耗时操作期间锁住相关按钮。</summary>
    private void SetBusy(bool busy)
    {
        BtnMakeAc3.IsEnabled = !busy;
        BtnPickAc3.IsEnabled = !busy;
        BtnBuild.IsEnabled = !busy;
        BtnAddPair.IsEnabled = !busy;
        BtnAddSub.IsEnabled = !busy;
        BtnAddAudio.IsEnabled = !busy;
        BtnConvert.IsEnabled = !busy;
        BtnRemove.IsEnabled = !busy;
        BtnValidate.IsEnabled = !busy;
        BtnExtract.IsEnabled = !busy && Grid1.SelectedItem is StreamEntry;
    }

    // ---------- 章节 / 字幕偏移 / 肉酱盘向导 ----------

    private void BtnChapters_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPlaylist == null || _bdmvRoot == null)
        {
            LogLine(L.T("log.needPlaylist"));
            return;
        }
        var mpls = ResolveMplsPath(_currentPlaylist);
        if (mpls == null)
        {
            LogLine(L.T("log.chapterNoFile", _currentPlaylist.Name));
            return;
        }

        // 编辑前先备份，再明确提示“会直接改写源播放列表”
        string bak;
        try
        {
            bak = mpls + ".bak";
            File.Copy(mpls, bak, true);
        }
        catch (Exception ex)
        {
            LogLine(L.T("log.chapterBackupFail", ex.Message));
            return;
        }
        LogLine(L.T("log.chapterBackup", Path.GetFileName(bak)));

        var ok = MessageBox.Show(this, L.T("chapter.confirmText", Path.GetFileName(mpls)),
            L.T("chapter.confirmTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK;
        if (!ok) return;

        var w = new ChapterWindow(mpls, LogLine) { Owner = this };
        w.ShowDialog();
        if (w.Saved)
        {
            LogLine(L.T("log.chapterSaved", Path.GetFileName(mpls), w.SavedCount));
            SetStatus("status.chapterSaved");
        }
    }

    private void BtnSupShift_Click(object sender, RoutedEventArgs e)
    {
        var w = new SupShiftWindow(LogLine) { Owner = this };
        w.ShowDialog();
        if (w.Done) SetStatus("status.supShiftDone");
    }

    // ---------- 轨道提取保存（等价于命令行 --extract） ----------

    /// <summary>
    /// 「提取选中轨道…」：把轨道表里选中那条轨道按当前播放列表抽成标准文件。
    /// 类型优先用 STN 的 coding_type，STN 没有（少数只登记在 PMT 的流）时用 TrackExtractor.DetectKind 嗅探；
    /// 提取中进度显示在状态栏进度条，完成/警告写日志。
    /// </summary>
    private async void BtnExtract_Click(object sender, RoutedEventArgs e)
    {
        if (_bdmvRoot == null || _currentPlaylist == null)
        {
            LogLine(L.T("log.extractNeedLoad"));
            return;
        }
        if (Grid1.SelectedItem is not StreamEntry se)
        {
            LogLine(L.T("log.extractNeedTrack"));
            return;
        }

        var kind = TrackExtractor.KindFromCodingType(se.CodingType);
        if (kind == null && _currentPi != null)
        {
            var clip = Path.Combine(_bdmvRoot, "STREAM", _currentPi.Clip + ".m2ts");
            if (File.Exists(clip)) kind = TrackExtractor.DetectKind(clip, se.Pid);
        }
        if (kind == null)
        {
            LogLine(L.T("log.extractUnsupported", TrackExtractor.PidText(se.Pid), se.Codec));
            return;
        }

        var ext = TrackExtractor.Extension(kind.Value);
        var lang = string.IsNullOrWhiteSpace(se.Language) ? "und" : se.Language.Trim();
        var mplsBase = Path.GetFileNameWithoutExtension(_currentPlaylist.Name);
        var dlg = new SaveFileDialog
        {
            Title = L.T("dlg.extractTitle"),
            Filter = L.T("dlg.extractFilter", ext),
            FileName = $"{mplsBase}_{se.Pid:x4}_{lang}{ext}",
            DefaultExt = ext,
            AddExtension = true,
        };
        var lastDir = ReadSetting("LastExtract");
        if (!string.IsNullOrEmpty(lastDir) && Directory.Exists(lastDir)) dlg.InitialDirectory = lastDir;
        if (dlg.ShowDialog() != true) return;
        WriteSetting("LastExtract", Path.GetDirectoryName(dlg.FileName) ?? "");

        SetBusy(true);
        Bar.Value = 0;
        SetStatus("status.extract");
        LogLine("");
        LogLine(L.T("log.extractStart", TrackExtractor.KindName(kind.Value), TrackExtractor.PidText(se.Pid), dlg.FileName));
        _cts = new CancellationTokenSource();
        BtnCancel.IsEnabled = true;
        try
        {
            var r = await Task.Run(() => TrackExtractor.ExtractFromPlaylist(
                _bdmvRoot, _currentPlaylist.Name, se.Pid, kind.Value, dlg.FileName,
                log: s => Dispatcher.Invoke(() => LogLine("  " + s)),
                progress: (pct, _) => Dispatcher.Invoke(() =>
                {
                    Bar.Value = pct;
                    SetProgressStatus(L.T("progress.extract"), pct);
                }),
                token: _cts.Token));
            Bar.Value = 100;
            LogLine(L.T("log.extractDone", Path.GetFileName(dlg.FileName), r.PayloadBytes, r.DurationSeconds));
            if (r.VerifyText.Length > 0) LogLine("  " + r.VerifyText);
            foreach (var w in r.Warnings.Take(10)) LogLine("  ⚠ " + w);
            if (r.Warnings.Count > 10) LogLine($"  …其余 {r.Warnings.Count - 10} 条警告省略");
            SetStatus("status.extractDone");
        }
        catch (OperationCanceledException)
        {
            LogLine(L.T("log.extractCancelled"));
            SetStatus("status.ready");
        }
        catch (Exception ex)
        {
            LogLine(L.T("log.extractFail", ex.Message));
            SetStatus("status.extractFail");
        }
        finally
        {
            Bar.Value = 0;
            Bar.IsIndeterminate = false;
            BtnCancel.IsEnabled = false;
            _cts?.Dispose();
            _cts = null;
            SetBusy(false);
        }
    }

    private void BtnBranchWizard_Click(object sender, RoutedEventArgs e)
    {
        if (_bdmvRoot == null)
        {
            LogLine(L.T("log.needLoad"));
            return;
        }
        var w = new BranchWizardWindow(_bdmvRoot, _currentPlaylist, LogLine,
            (pct, msg) =>
            {
                Bar.Value = pct;
                SetProgressStatus(msg, pct);
            })
        { Owner = this };
        w.ShowDialog();
        if (w.Result is { Ok: true } r)
        {
            _lastBuildRoot = Directory.GetParent(r.OutputBdmv.TrimEnd('\\', '/'))?.FullName;
            BtnIso.IsEnabled = _lastBuildRoot != null && Directory.Exists(Path.Combine(_lastBuildRoot, "BDMV"));
            LogLine("========== " + r.Summary + " ==========");
            SetStatus("status.branchDone");
            Bar.Value = 0;
        }
        else if (w.Result != null)
        {
            LogLine(L.T("log.branchResultFail", w.Result.Summary));
            SetStatus("status.branchFailed");
            Bar.Value = 0;
        }
    }

    // ---------- 校验 ----------

    private void BtnValidate_Click(object sender, RoutedEventArgs e)
    {
        LogLine("");
        LogLine(L.T("log.validateHeader"));

        if (_currentPi == null) { LogLine(L.T("log.needPlaylist")); return; }
        if (_newTracks.Count == 0) { LogLine(L.T("log.needTracks")); return; }

        var v = _currentPi.Streams.FirstOrDefault(s => s.Kind == "主视频");
        if (v == null) { LogLine(L.T("log.noMainVideo")); return; }

        int err = 0, warn = 0;

        var (vw, vh) = FormatToSize(v.RawFormat);
        var vfps = RateToFps(v.RawRate);

        LogLine(L.T("log.mainVideo", _currentPi.Clip, v.Codec, vw, vh, vfps, _currentPi.DurationText));

        long videoBytes = 0;
        var clipFile = Path.Combine(_bdmvRoot ?? "", "STREAM", _currentPi.Clip + ".m2ts");
        if (File.Exists(clipFile)) videoBytes = new FileInfo(clipFile).Length;

        double videoMbps = videoBytes > 0 && _currentPi.DurationSeconds > 0
            ? videoBytes * 8.0 / _currentPi.DurationSeconds / 1_000_000
            : 0;
        LogLine(L.T("log.mainSize", videoBytes / 1024.0 / 1024 / 1024, videoMbps));

        double addMbps = 0;
        foreach (var t in _newTracks)
        {
            if (t.IsAudioPair)
            {
                if (string.IsNullOrWhiteSpace(t.Ac3Path) || !File.Exists(t.Ac3Path))
                {
                    LogLine(L.T("log.errPairNoAc3", t.FileName));
                    err++;
                }
                else
                {
                    LogLine(L.T("log.pairInfo", t.FileName, Path.GetFileName(t.Ac3Path),
                        new FileInfo(t.Ac3Path).Length / 1024.0 / 1024));
                }
            }

            if (t.Sup is { DurationSeconds: > 0 } s)
            {
                double mb = t.FileSize * 8.0 / s.DurationSeconds / 1_000_000;
                addMbps += mb;
                LogLine(L.T("log.trackBitrate", t.FileName, t.SizeText, t.DurationText, mb));
            }

            if (t.Language == "und")
            {
                LogLine(L.T("log.warnLang", t.FileName));
                warn++;
            }

            if (t.SupWidth > 0 && !SubtitleJob.Fits(t.SupWidth, t.SupHeight, vw, vh))
            {
                LogLine(L.T("log.errRes", t.FileName, t.SupWidth, t.SupHeight, vw, vh));
                err++;
            }

            if (t.SupFps > 0 && Math.Abs(t.SupFps - vfps) > 0.01)
            {
                LogLine(L.T("log.errFps", t.FileName, t.SupFps, vfps));
                err++;
            }

            if (t.SupDuration > 0 && t.SupDuration > _currentPi.DurationSeconds + 0.5)
            {
                LogLine(L.T("log.errDur", t.FileName));
                err++;
            }

            if (Math.Abs(t.DelayMs) > 5000)
            {
                LogLine(L.T("log.warnDelay", t.FileName, t.DelayMs));
                warn++;
            }
        }

        double total = videoMbps + addMbps;
        LogLine(L.T("log.bitrateBudget", videoMbps, addMbps, total));
        if (total > 128) { LogLine(L.T("log.bitrateOver")); err++; }

        LogLine(err == 0
            ? (warn == 0 ? L.T("log.validatePass") : L.T("log.validatePassWarn", warn))
            : L.T("log.validateFail", err));
    }

    // ---------- 构建计划 ----------

    private void BtnPlan_Click(object sender, RoutedEventArgs e)
    {
        LogLine("");
        LogLine(L.T("log.planHeader"));

        if (_bdmvRoot == null || _currentPi == null) { LogLine(L.T("log.planNeedLoad")); return; }
        if (_newTracks.Count == 0) { LogLine(L.T("log.planNoTracks")); return; }

        var pl = _currentPlaylist;
        var pi = _currentPi;

        LogLine(L.T("log.planSource", _bdmvRoot));
        LogLine(L.T("log.planPlaylist", pl?.Name, pl?.DurationText));
        LogLine(L.T("log.planClip", pi.Clip, pi.DurationText, pi.Streams.Count));
        LogLine("");

        LogLine(L.T("log.planOrder"));
        int idx = pi.Streams.Count;
        foreach (var t in _newTracks)
        {
            idx++;
            LogLine(L.T("log.planTrack", idx, L.Display(t.MediaKind), t.FileName, t.Language, t.DelayMs));
        }

        LogLine("");
        LogLine(L.T("log.planFiles"));
        LogLine(L.T("log.planFile1", pi.Clip));
        LogLine(L.T("log.planFile2", pi.Clip));
        LogLine(L.T("log.planFile3", pl?.Name, _newTracks.Count));

        LogLine("");
        LogLine(L.T("log.planNotes"));
        LogLine(L.T("log.planNote1"));
        LogLine(L.T("log.planNote2"));
        LogLine(L.T("log.planNote3"));
        LogLine("");
        LogLine(L.T("log.planTodo"));
    }

    private void BtnReplace_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPi == null) { LogLine(L.T("log.replaceNeedPlaylist")); return; }
        if (Grid1.SelectedItem is not StreamEntry se) { LogLine(L.T("log.replaceNeedStream")); return; }

        var dlg = new OpenFileDialog
        {
            Title = L.T("dlg.replaceTitle", se.Pid, L.Display(se.Kind), se.Codec),
            Filter = L.T("dlg.replaceFilter"),
        };
        if (dlg.ShowDialog() != true) return;

        var path = dlg.FileName;
        bool isSup = path.EndsWith(".sup", StringComparison.OrdinalIgnoreCase);
        if (isSup ? se.Kind != "字幕" || se.CodingType != 0x90 : se.Kind != "主音轨")
        {
            LogLine("仅支持以 SUP 替换普通 PGS 字幕，或以音频替换主音轨");
            return;
        }
        if (se.Marked || _newTracks.Any(x => x.Replaces == se))
        {
            LogLine($"轨道 {se.PidText} 已标记删除或替换，请先撤销原操作");
            return;
        }
        var lang = LanguageDetect.Detect(path);
        SupFile? sup = isSup ? SupFile.Load(path) : null;

        var t = new NewTrack
        {
            FilePath = path,
            MediaKind = isSup ? "字幕" : "音轨",
            FileSize = new FileInfo(path).Length,
            Language = lang,
            Replaces = se,
            Sup = sup,
            SupWidth = sup?.Width ?? 0,
            SupHeight = sup?.Height ?? 0,
            SupFps = sup?.FrameRate ?? 0,
            SupDuration = sup?.DurationSeconds ?? 0,
            Resolution = sup?.ResolutionText ?? "",
            FrameRateText = sup?.FrameRateText ?? "",
            DurationText = sup != null && sup.DurationSeconds > 0
                ? TimeSpan.FromSeconds(sup.DurationSeconds).ToString(@"hh\:mm\:ss\.fff")
                : "",
        };

        _newTracks.Add(t);
        LogLine(L.T("log.replaced", se.Pid, L.Display(se.Kind), t.FileName, lang));
    }

    private CancellationTokenSource? _cts;
    private string? _lastBuildRoot;

    private async void BtnBuild_Click(object sender, RoutedEventArgs e)
    {
        if (_bdmvRoot == null || _currentPi == null || _currentPlaylist == null)
        {
            LogLine(L.T("log.needLoad"));
            return;
        }

        var dlg = new OpenFolderDialog { Title = L.T("dlg.outDirTitle") };
        var lastOut = ReadSetting("LastOutput");
        if (!string.IsNullOrEmpty(lastOut) && Directory.Exists(lastOut)) dlg.InitialDirectory = lastOut;
        if (dlg.ShowDialog() != true) return;
        var outRoot = dlg.FolderName;
        WriteSetting("LastOutput", outRoot);

        HashSet<ushort> remove;
        try { remove = NewTrack.Removals(_currentPi, _newTracks); }
        catch (InvalidOperationException ex) { LogLine(ex.Message); return; }

        if (remove.Count == 0 && _newTracks.Count == 0)
        {
            LogLine(L.T("log.nothingToDo"));
            return;
        }

        var tracks = new List<TrackSpec>();
        bool pairMissing = false;
        foreach (var t in _newTracks)
        {
            if (t.IsAudioPair && (string.IsNullOrWhiteSpace(t.Ac3Path) || !File.Exists(t.Ac3Path)))
            {
                LogLine(L.T("log.errPairNoAc3", t.FileName));
                pairMissing = true;
                continue;
            }

            ushort pid = t.TargetPid;
            if (pid == 0)
            {
                var used = _currentPi.Streams.Select(s => s.Pid).ToHashSet();
                foreach (var x in tracks) used.Add(x.Pid);
                ushort b = t.IsSubtitle ? (ushort)0x12A0 : (ushort)0x1100;
                for (int i = 0; i < 32; i++) { if (!used.Contains((ushort)(b + i))) { pid = (ushort)(b + i); break; } }
                if (pid == 0) { LogLine("没有空闲 PID，已中止构建"); return; }
            }
            var langCode = (t.Language ?? "").Trim().ToLowerInvariant();
            if (langCode.Length != 3)
            {
                LogLine(L.T("log.badLangCode", t.Language));
                langCode = "und";
            }
            var kind = t.IsSubtitle ? TrackKind.Subtitle
                     : t.IsAudioPair ? TrackKind.AudioPairThdAc3
                     : TrackKind.Audio;
            tracks.Add(new TrackSpec
            {
                Kind = kind,
                Path = t.FilePath,
                Path2 = t.IsAudioPair ? t.Ac3Path : "",
                Pid = pid,
                Language = langCode,
                DelayMs = t.DelayMs,
            });
        }
        if (pairMissing)
        {
            LogLine(L.T("log.buildAborted"));
            return;
        }

        var useDual = ChkDual3D.IsChecked == true && ChkDual3D.Visibility == Visibility.Visible;
        if (useDual)
        {
            LogLine("");
            LogLine(L.T("log.dual3d"));
            LogLine(L.T("log.dual3d2"));
        }

        var o = new BuildRunner.Options
        {
            SourceBdmv = _bdmvRoot,
            OutputRoot = outRoot,
            PlaylistFile = _currentPlaylist.Name,
            Clip = _currentPi.Clip,
            PiIndex = _currentPiIndex,
            Remove = remove,
            Tracks = tracks,
            Dual3D = useDual,
            Log = s => Dispatcher.Invoke(() => LogLine(s)),
            Progress = (pct, msg) => Dispatcher.Invoke(() =>
            {
                Bar.Value = pct;
                SetProgressStatus(msg, pct);
            }),
            Token = default,
        };

        _cts = new CancellationTokenSource();
        o.Token = _cts.Token;
        _lastBuildRoot = null;
        BtnIso.IsEnabled = false;
        BtnBuild.IsEnabled = false;
        BtnCancel.IsEnabled = true;
        Bar.Value = 0;
        LogLine("");
        LogLine(L.T("log.buildStart"));
        try
        {
            var r = await Task.Run(() => BuildRunner.Run(o));
            if (r.Ok) LogLine("========== " + r.Summary + " ==========");
            else LogLine(L.T("log.buildResultFail", r.Summary));
            BtnIso.IsEnabled = r.Ok;
            if (r.Ok && !string.IsNullOrEmpty(r.OutputRoot)) _lastBuildRoot = r.OutputRoot;
            SetStatus(r.Ok ? "status.buildDone" : "status.buildFailed");
            if (r.Ok) Bar.Value = 100;
        }
        catch (Exception ex)
        {
            LogLine(L.T("log.buildException", ex.Message));
            SetStatus("status.buildError");
        }
        finally
        {
            BtnBuild.IsEnabled = true;
            BtnCancel.IsEnabled = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        SetStatus("status.canceling");
        LogLine(L.T("log.cancelRequest"));
    }

    private async void BtnIso_Click(object sender, RoutedEventArgs e)
    {
        if (_lastBuildRoot == null || !Directory.Exists(Path.Combine(_lastBuildRoot, "BDMV")))
        {
            LogLine(L.T("log.needBuild"));
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = L.T("dlg.isoTitle"),
            Filter = L.T("dlg.isoFilter"),
            FileName = Path.GetFileName(_lastBuildRoot) + ".iso",
            InitialDirectory = Path.GetDirectoryName(_lastBuildRoot),
        };
        if (dlg.ShowDialog() != true) return;

        var o = new IsoRunner.Options
        {
            RootFolder = _lastBuildRoot,
            IsoPath = dlg.FileName,
            Label = "BDAREA",
            Backend = IsoBackendKey(),
            Log = s => Dispatcher.Invoke(() => LogLine(s)),
            Progress = (pct, msg) => Dispatcher.Invoke(() =>
            {
                Bar.Value = pct;
                SetProgressStatus(msg, pct);
            }),
        };

        _cts = new CancellationTokenSource();
        o.Token = _cts.Token;
        BtnIso.IsEnabled = false;
        BtnBuild.IsEnabled = false;
        BtnCancel.IsEnabled = true;
        Bar.Value = 0;
        LogLine("");
        LogLine(L.T("log.isoStart"));
        try
        {
            var r = await Task.Run(() => IsoRunner.Run(o));
            if (r.Ok) LogLine("========== " + r.Summary + " ==========");
            else LogLine(L.T("log.isoResultFail", r.Summary));
            SetStatus(r.Ok ? "status.isoDone" : "status.isoFailed");
        }
        catch (Exception ex)
        {
            LogLine(L.T("log.isoException", ex.Message));
            SetStatus("status.isoError");
        }
        finally
        {
            BtnIso.IsEnabled = true;
            BtnBuild.IsEnabled = true;
            BtnCancel.IsEnabled = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    private ushort AllocPid(ushort basePid, HashSet<ushort> remove)
    {
        var used = _currentPi!.Streams.Select(s => s.Pid).ToHashSet();
        for (int i = 0; i < 32; i++)
        {
            ushort p = (ushort)(basePid + i);
            if (!used.Contains(p) || remove.Contains(p)) return p;
        }
        return basePid;
    }

    // ---------- 工具 ----------

    private static (int W, int H) FormatToSize(int fmt) => fmt switch
    {
        1 or 3 => (720, 480),
        2 => (720, 576),
        4 or 6 => (1920, 1080),
        5 => (1280, 720),
        8 => (3840, 2160),
        _ => (0, 0),
    };

    private static double RateToFps(int rate) => rate switch
    {
        1 => 23.976, 2 => 24, 3 => 25, 4 => 29.97, 6 => 50, 7 => 59.94, _ => 0,
    };

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.F5) { BtnValidate_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.F6) { BtnPlan_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }

    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "BDTool.log");

    private void LogLine(string s)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {s}";
        Log.AppendText(line + Environment.NewLine);
        Log.ScrollToEnd();
        try { File.AppendAllText(LogPath, line + Environment.NewLine); } catch { /* 日志不可写时忽略 */ }
    }
}
