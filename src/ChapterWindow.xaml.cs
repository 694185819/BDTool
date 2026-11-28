using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using BDTool.Engine;
using L = BDTool.Localization.Strings;

namespace BDTool;

/// <summary>
/// 章节编辑窗口：列出当前播放列表的 PlayListMark（时间 / PI / 时长），
/// 支持新增 / 删除 / 上移下移（重排编辑列表）/ 直接改时间；保存时调 <see cref="PlaylistMarks.Write"/>
/// 覆盖源 mpls（先由 GuiTasks.SaveChapters 备份为 .bak）。等价于命令行 --marks / --marks-set。
/// </summary>
public partial class ChapterWindow : Window
{
    private readonly string _mplsPath;
    private readonly Action<string> _mainLog;
    private readonly PlaylistTimeline _timeline;
    private readonly ObservableCollection<ChapterRow> _rows = new();

    /// <summary>是否保存成功（供主窗口写日志 / 刷新状态）。</summary>
    public bool Saved { get; private set; }

    /// <summary>保存的 mark 条数。</summary>
    public int SavedCount { get; private set; }

    /// <summary>当前编辑列表里的 mark 条数（供验证 / 诊断）。</summary>
    public int ChapterRowCount => _rows.Count;

    public ChapterWindow(string mplsPath, Action<string> mainLog)
    {
        _mplsPath = mplsPath;
        _mainLog = mainLog;
        L.Initialize();
        InitializeComponent();

        Title = L.T("chapter.title");
        LblNewTime.Text = L.T("chapter.newTime");
        BtnAdd.Content = L.T("chapter.add");
        BtnUp.Content = L.T("chapter.up");
        BtnDown.Content = L.T("chapter.down");
        BtnDelete.Content = L.T("chapter.delete");
        BtnSave.Content = L.T("chapter.save");
        BtnClose.Content = L.T("chapter.cancel");
        TxtHint.Text = L.T("chapter.hint");
        GridMarks.Columns[0].Header = L.T("chapter.colNo");
        GridMarks.Columns[1].Header = L.T("chapter.colTime");
        GridMarks.Columns[2].Header = L.T("chapter.colPi");
        GridMarks.Columns[3].Header = L.T("chapter.colDuration");
        GridMarks.Columns[4].Header = L.T("chapter.colType");
        TxtNewTime.Text = "00:00:00.000";

        GridMarks.ItemsSource = _rows;
        _rows.CollectionChanged += (_, _) => Renumber();

        try
        {
            _timeline = PlaylistTimeline.Build(mplsPath);
            TxtHeader.Text = L.T("chapter.header", Path.GetFileName(mplsPath),
                PlaylistMarks.FormatTime(_timeline.TotalTicks));
            LoadMarks();
        }
        catch (Exception ex)
        {
            _timeline = new PlaylistTimeline();
            TxtHeader.Text = L.T("chapter.header", Path.GetFileName(mplsPath), "--:--:--.---");
            LogLine(L.T("chapter.loadFail", ex.Message));
        }
    }

    private void LoadMarks()
    {
        var sec = PlaylistMarks.ReadSection(_mplsPath);
        foreach (var w in sec.Warnings) LogLine("⚠ " + w);

        int skipped = 0;
        var rows = new List<ChapterRow>();
        foreach (var m in sec.Marks)
        {
            var mapped = PlaylistMarks.ToPlaylistTicks(_timeline, m.PlayItemId, m.TimeTicks);
            if (mapped is not long ticks)
            {
                skipped++;
                continue;   // 不在时间轴上的 mark 载不进来（保存会丢），下面明确警告
            }
            rows.Add(new ChapterRow
            {
                Ticks = ticks,
                Duration = m.Duration,
                EsPid = m.EsPid,
                Type = m.Type,
            });
        }
        rows.Sort((a, b) => a.Ticks.CompareTo(b.Ticks));
        foreach (var r in rows) AttachRow(r);
        foreach (var r in rows) _rows.Add(r);

        LogLine(L.T("chapter.loaded", sec.Marks.Count, _rows.Count));
        if (skipped > 0) LogLine(L.T("chapter.loadWarn", skipped));
        if (_rows.Count == 0) LogLine(L.T("chapter.none"));
    }

    private void AttachRow(ChapterRow r)
    {
        r.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChapterRow.Ticks)) RefreshLabels();
        };
        r.InvalidTime += text => LogLine(L.T("chapter.badTime", text));
    }

    /// <summary>重新编号并刷新 PI 列（时间轴映射）。</summary>
    private void Renumber()
    {
        for (int i = 0; i < _rows.Count; i++) _rows[i].No = i + 1;
        RefreshLabels();
    }

    private void RefreshLabels()
    {
        foreach (var r in _rows)
        {
            var mapped = PlaylistMarks.FromPlaylistTicks(_timeline, r.Ticks);
            r.PiText = mapped is { } m ? $"PI#{m.PlayItemId + 1}" : "—";
        }
    }

    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        var text = TxtNewTime.Text.Trim();
        if (!PlaylistMarks.TryParseTime(text, out long ticks))
        {
            LogLine(L.T("chapter.badTime", text));
            return;
        }
        if (PlaylistMarks.FromPlaylistTicks(_timeline, ticks) == null)
        {
            LogLine(L.T("chapter.outOfRange", PlaylistMarks.FormatTime(ticks),
                PlaylistMarks.FormatTime(_timeline.TotalTicks)));
            return;
        }

        var row = new ChapterRow { Ticks = ticks, Type = 1 };
        AttachRow(row);
        int at = 0;
        while (at < _rows.Count && _rows[at].Ticks <= ticks) at++;
        _rows.Insert(at, row);
        GridMarks.SelectedItem = row;
        LogLine(L.T("chapter.added", PlaylistMarks.FormatTime(ticks)));
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (GridMarks.SelectedItem is not ChapterRow row)
        {
            LogLine(L.T("chapter.needSelect"));
            return;
        }
        _rows.Remove(row);
        LogLine(L.T("chapter.deleted", PlaylistMarks.FormatTime(row.Ticks)));
    }

    private void BtnUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);

    private void BtnDown_Click(object sender, RoutedEventArgs e) => MoveSelected(+1);

    /// <summary>上移 / 下移：调整编辑列表顺序（mark 在 MPLS 里按时间排序保存，时间列可直接改）。</summary>
    private void MoveSelected(int delta)
    {
        if (GridMarks.SelectedItem is not ChapterRow row)
        {
            LogLine(L.T("chapter.needSelect"));
            return;
        }
        int i = _rows.IndexOf(row);
        int j = i + delta;
        if (i < 0 || j < 0 || j >= _rows.Count)
        {
            LogLine(L.T("chapter.moveEdge"));
            return;
        }
        _rows.Move(i, j);
        GridMarks.SelectedItem = row;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var marks = new List<Mark>();
        foreach (var row in _rows)
        {
            var mapped = PlaylistMarks.FromPlaylistTicks(_timeline, row.Ticks);
            if (mapped is not { } m)
            {
                LogLine(L.T("chapter.outOfRange", PlaylistMarks.FormatTime(row.Ticks),
                    PlaylistMarks.FormatTime(_timeline.TotalTicks)));
                return;
            }
            marks.Add(new Mark
            {
                Type = row.Type,
                PlayItemId = m.PlayItemId,
                TimeTicks = m.TimeTicks,
                EsPid = row.EsPid,
                Duration = row.Duration,
            });
        }

        try
        {
            var r = GuiTasks.SaveChapters(_mplsPath, marks, LogLine);
            Saved = true;
            SavedCount = marks.Count;
            LogLine(L.T("chapter.saveDone", marks.Count, Path.GetFileName(r.BackupPath)));
            _mainLog?.Invoke(L.T("chapter.saveDone", marks.Count, Path.GetFileName(r.BackupPath)));
            DialogResult = true;   // ShowDialog 下自动关闭窗口
        }
        catch (Exception ex)
        {
            LogLine(L.T("chapter.saveFail", ex.Message));
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void LogLine(string s)
    {
        Log.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}{Environment.NewLine}");
        Log.ScrollToEnd();
    }
}

/// <summary>章节编辑窗口的一行（时间用 90kHz ticks 保存，编辑时显示 HH:MM:SS.mmm）。</summary>
public sealed class ChapterRow : INotifyPropertyChanged
{
    private long _ticks;
    private int _no;

    public long Ticks
    {
        get => _ticks;
        set
        {
            if (_ticks == value) return;
            _ticks = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Ticks)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeText)));
        }
    }

    /// <summary>时间文本（可编辑）：改完解析成 90kHz ticks；非法输入回滚原值并报错。</summary>
    public string TimeText
    {
        get => PlaylistMarks.FormatTime(_ticks);
        set
        {
            if (PlaylistMarks.TryParseTime(value, out long t)) Ticks = t;
            else
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeText)));
                InvalidTime?.Invoke(value ?? "");
            }
        }
    }

    public int No
    {
        get => _no;
        set
        {
            if (_no == value) return;
            _no = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(No)));
        }
    }

    public string PiText { get; set; } = "";
    public long Duration { get; set; }
    public ushort EsPid { get; set; } = PlaylistMarks.NoPid;
    public int Type { get; set; } = 1;

    public string DurationText => PlaylistMarks.FormatTime(Duration);
    public string TypeText => Type == 1 ? L.T("chapter.typeChapter") : L.T("chapter.typeLink");

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? InvalidTime;
}
