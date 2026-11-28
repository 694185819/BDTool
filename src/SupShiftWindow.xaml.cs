using System.Globalization;
using System.IO;
using System.Windows;
using BDTool.Engine;
using Microsoft.Win32;
using L = BDTool.Localization.Strings;

namespace BDTool;

/// <summary>
/// 字幕整体偏移窗口：选 SUP、填毫秒、另存新文件。实际调用 <see cref="SupShift.Shift"/>
/// （经 <see cref="GuiTasks.ShiftSubtitle"/>），等价于命令行 --sup-shift。
/// </summary>
public partial class SupShiftWindow : Window
{
    private readonly Action<string> _mainLog;

    /// <summary>是否至少成功执行过一次偏移。</summary>
    public bool Done { get; private set; }

    public SupShiftWindow(Action<string> mainLog)
    {
        _mainLog = mainLog;
        L.Initialize();
        InitializeComponent();

        Title = L.T("supShift.title");
        LblSource.Text = L.T("supShift.source");
        LblOutput.Text = L.T("supShift.output");
        LblOffset.Text = L.T("supShift.offset");
        BtnBrowseSrc.Content = L.T("supShift.browse");
        BtnBrowseOut.Content = L.T("supShift.browse");
        BtnRun.Content = L.T("supShift.run");
        BtnClose.Content = L.T("supShift.close");
        TxtHint.Text = L.T("supShift.hint");
        TxtOffset.Text = "0";
    }

    private void BtnBrowseSrc_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("dlg.supTitle"),
            Filter = L.T("dlg.supFilter"),
        };
        if (dlg.ShowDialog() != true) return;
        TxtSource.Text = dlg.FileName;
        TxtOutput.Text = DefaultOutputPath(dlg.FileName);
    }

    private void BtnBrowseOut_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = L.T("dlg.supOutTitle"),
            Filter = L.T("dlg.supOutFilter"),
            FileName = string.IsNullOrWhiteSpace(TxtOutput.Text)
                ? Path.GetFileName(DefaultOutputPath(TxtSource.Text))
                : Path.GetFileName(TxtOutput.Text),
        };
        if (dlg.ShowDialog() != true) return;
        TxtOutput.Text = dlg.FileName;
    }

    private static string DefaultOutputPath(string src) =>
        string.IsNullOrWhiteSpace(src)
            ? ""
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(src)) ?? "",
                Path.GetFileNameWithoutExtension(src) + "_shift.sup");

    private async void BtnRun_Click(object sender, RoutedEventArgs e)
    {
        var src = TxtSource.Text.Trim();
        var dst = TxtOutput.Text.Trim();
        if (!File.Exists(src)) { LogLine(L.T("supShift.needFile")); return; }
        if (string.IsNullOrWhiteSpace(dst)) dst = DefaultOutputPath(src);
        if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
        {
            LogLine(L.T("supShift.samePath"));
            return;
        }
        if (!long.TryParse(TxtOffset.Text.Trim().TrimStart('+'), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out long shiftMs))
        {
            LogLine(L.T("supShift.needOffset", TxtOffset.Text));
            return;
        }

        BtnRun.IsEnabled = false;
        BtnClose.IsEnabled = false;
        BtnBrowseSrc.IsEnabled = false;
        BtnBrowseOut.IsEnabled = false;
        Bar.IsIndeterminate = true;
        LogLine("");
        LogLine(L.T("supShift.running", Path.GetFileName(src), dst, shiftMs));
        try
        {
            var r = await Task.Run(() => GuiTasks.ShiftSubtitle(src, dst, shiftMs));
            Done = true;
            string Signed(long v) => v > 0 ? "+" + v.ToString("N0") : v.ToString("N0");
            LogLine(L.T("supShift.shift", Signed(shiftMs), Signed(shiftMs * 90)));
            LogLine(L.T("supShift.resultIn", Path.GetFileName(src), r.TotalSegments, r.TotalDisplaySets,
                PlaylistMarks.FormatTime(r.OriginalFirstPts), PlaylistMarks.FormatTime(r.OriginalLastPts)));
            int writtenSets = r.TotalDisplaySets - r.DroppedDisplaySets;
            LogLine(L.T("supShift.resultOut", Path.GetFileName(dst), r.WrittenSegments, writtenSets,
                PlaylistMarks.FormatTime(r.FirstPts), PlaylistMarks.FormatTime(r.LastPts)));
            if (r.DroppedDisplaySets > 0)
                LogLine(L.T("supShift.dropped", r.DroppedSegments, r.DroppedDisplaySets));
            if (r.WrittenSegments == 0) LogLine(L.T("supShift.empty"));
            LogLine(L.T("supShift.selfCheck"));
            if (shiftMs == 0)
            {
                var md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(dst)));
                LogLine(L.T("supShift.zero", md5));
            }
            _mainLog?.Invoke(L.T("supShift.done", Path.GetFileName(src), Path.GetFileName(dst), Signed(shiftMs)));
        }
        catch (Exception ex)
        {
            LogLine(L.T("supShift.fail", ex.Message));
            _mainLog?.Invoke(L.T("supShift.fail", ex.Message));
        }
        finally
        {
            Bar.IsIndeterminate = false;
            Bar.Value = 0;
            BtnRun.IsEnabled = true;
            BtnClose.IsEnabled = true;
            BtnBrowseSrc.IsEnabled = true;
            BtnBrowseOut.IsEnabled = true;
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void LogLine(string s)
    {
        Log.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}{Environment.NewLine}");
        Log.ScrollToEnd();
    }
}
