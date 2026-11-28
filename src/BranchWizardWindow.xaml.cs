using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using BDTool.Engine;
using Microsoft.Win32;
using L = BDTool.Localization.Strings;

namespace BDTool;

/// <summary>
/// 肉酱盘一键注入向导：选播放列表 → 选字幕 SUP → 选成品目录 → 后台依次跑
/// 复制盘结构 / 拆分子幕 / 逐 clip 注入 / 重建 CLPI + MPLS（等价于 --split / --injectclips / --finish）。
/// </summary>
public partial class BranchWizardWindow : Window
{
    private sealed class PlaylistItem
    {
        public Playlist? Playlist;
        public string Text = "";
        public override string ToString() => Text;
    }

    private readonly string _bdmvRoot;
    private readonly Action<string> _mainLog;
    private readonly Action<int, string> _mainProgress;
    private readonly ObservableCollection<PlaylistItem> _playlists = new();
    private CancellationTokenSource? _cts;

    /// <summary>后台执行结果（成功后由主窗口取用，用于启用「封装 ISO」等）。</summary>
    public GuiTasks.BranchResult? Result { get; private set; }

    /// <summary>向导里可选的播放列表数量（供验证 / 诊断）。</summary>
    public int PlaylistCount => _playlists.Count;

    public BranchWizardWindow(string bdmvRoot, Playlist? current,
        Action<string> mainLog, Action<int, string> mainProgress)
    {
        _bdmvRoot = bdmvRoot;
        _mainLog = mainLog;
        _mainProgress = mainProgress;
        L.Initialize();
        InitializeComponent();

        Title = L.T("branch.title");
        TxtIntro.Text = L.T("branch.intro");
        LblPlaylist.Text = L.T("branch.playlist");
        LblSup.Text = L.T("branch.sup");
        LblOut.Text = L.T("branch.out");
        LblPid.Text = L.T("branch.pid");
        LblLang.Text = L.T("branch.lang");
        BtnBrowseSup.Content = L.T("branch.browse");
        BtnBrowseOut.Content = L.T("branch.browse");
        BtnRun.Content = L.T("branch.run");
        BtnCancel.Content = L.T("branch.cancel");
        BtnClose.Content = L.T("branch.close");
        TxtHint.Text = L.T("branch.hint");
        TxtPid.Text = "12A0";
        CmbLang.Items.Add("zho");
        CmbLang.Items.Add("jpn");
        CmbLang.Items.Add("eng");
        CmbLang.SelectedIndex = 0;

        var lastOut = L.ReadSetting("LastOutput");
        if (!string.IsNullOrEmpty(lastOut) && Directory.Exists(lastOut)) TxtOut.Text = lastOut;

        CmbPlaylist.ItemsSource = _playlists;
        LoadPlaylists(current);
    }

    private void LoadPlaylists(Playlist? current)
    {
        try
        {
            var dir = Path.Combine(_bdmvRoot, "PLAYLIST");
            foreach (var f in Directory.GetFiles(dir, "*.mpls").OrderBy(x => x, StringComparer.Ordinal))
            {
                try
                {
                    var pl = MplsParser.Parse(f);
                    _playlists.Add(new PlaylistItem
                    {
                        Playlist = pl,
                        Text = $"{pl.Name}   {pl.DurationText}   "
                             + L.T("branch.piCount", pl.PlayItems.Count),
                    });
                }
                catch (Exception ex)
                {
                    LogLine("⚠ " + Path.GetFileName(f) + "  " + ex.Message);
                }
            }
            var pick = _playlists.FirstOrDefault(x =>
                current != null && x.Playlist != null && x.Playlist.Name == current.Name);
            CmbPlaylist.SelectedItem = pick ?? _playlists.FirstOrDefault();
            if (_playlists.Count == 0) LogLine(L.T("branch.noPlaylist"));
        }
        catch (Exception ex)
        {
            LogLine(L.T("log.branchFail", ex.Message));
        }
    }

    private void BtnBrowseSup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("dlg.supTitle"),
            Filter = L.T("dlg.supFilter"),
        };
        if (dlg.ShowDialog() != true) return;
        TxtSup.Text = dlg.FileName;
        var lang = LanguageDetect.Detect(dlg.FileName);
        if (lang.Length == 3) CmbLang.Text = lang;
    }

    private void BtnBrowseOut_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("dlg.outDirTitle") };
        var lastOut = L.ReadSetting("LastOutput");
        if (!string.IsNullOrEmpty(lastOut) && Directory.Exists(lastOut)) dlg.InitialDirectory = lastOut;
        if (dlg.ShowDialog() != true) return;
        TxtOut.Text = dlg.FolderName;
    }

    private async void BtnRun_Click(object sender, RoutedEventArgs e)
    {
        if (CmbPlaylist.SelectedItem is not PlaylistItem { Playlist: { } pl })
        {
            LogLine(L.T("branch.needPlaylist"));
            return;
        }
        var sup = TxtSup.Text.Trim();
        if (!File.Exists(sup))
        {
            LogLine(L.T("branch.needSup"));
            return;
        }
        var pidText = TxtPid.Text.Trim();
        if (pidText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) pidText = pidText[2..];
        if (!ushort.TryParse(pidText, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out ushort pid))
        {
            LogLine(L.T("branch.badPid", TxtPid.Text));
            return;
        }
        var lang = (CmbLang.Text ?? "").Trim().ToLowerInvariant();
        if (lang.Length != 3) lang = "zho";

        var job = new GuiTasks.BranchJob
        {
            SourceBdmv = _bdmvRoot,
            OutputRoot = TxtOut.Text.Trim(),
            MplsPath = string.IsNullOrWhiteSpace(pl.FullPath)
                ? Path.Combine(_bdmvRoot, "PLAYLIST", pl.Name)
                : pl.FullPath,
            SupPath = sup,
            Pid = pid,
            Language = lang,
        };

        _cts = new CancellationTokenSource();
        SetBusy(true);
        Bar.Value = 0;
        LogLine("");
        LogLine(L.T("branch.running", pl.Name, Path.GetFileName(sup), $"0x{pid:X4}", lang));
        try
        {
            var r = await Task.Run(() => GuiTasks.RunBranchInjection(job,
                s => Dispatcher.Invoke(() => { LogLine("  " + s); _mainLog?.Invoke(s); }),
                (pct, msg) => Dispatcher.Invoke(() =>
                {
                    Bar.Value = pct;
                    _mainProgress?.Invoke(pct, msg);
                }),
                _cts.Token));
            Result = r;
            if (r.Ok)
            {
                LogLine("");
                LogLine("========== " + r.Summary + " ==========");
                LogLine(L.T("branch.resultPath", r.OutputBdmv));
                Bar.Value = 100;
                if (!string.IsNullOrEmpty(TxtOut.Text)) L.WriteSetting("LastOutput", TxtOut.Text.Trim());
                MessageBox.Show(this, L.T("branch.doneText", r.OutputBdmv), L.T("branch.doneTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Close();
            }
            else
            {
                LogLine(L.T("log.branchResultFail", r.Summary));
                MessageBox.Show(this, L.T("branch.failText", r.Summary), L.T("branch.failTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            LogLine(L.T("log.branchFail", ex.Message));
            Result = new GuiTasks.BranchResult { Ok = false, Summary = ex.Message };
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetBusy(false);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        LogLine(L.T("log.cancelRequest"));
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) return;   // 运行中不允许直接关（先取消）
        Close();
    }

    private void SetBusy(bool busy)
    {
        BtnRun.IsEnabled = !busy;
        BtnClose.IsEnabled = !busy;
        BtnBrowseSup.IsEnabled = !busy;
        BtnBrowseOut.IsEnabled = !busy;
        CmbPlaylist.IsEnabled = !busy;
        TxtPid.IsEnabled = !busy;
        CmbLang.IsEnabled = !busy;
        BtnCancel.IsEnabled = busy;
    }

    private void LogLine(string s)
    {
        Log.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}{Environment.NewLine}");
        Log.ScrollToEnd();
    }
}
