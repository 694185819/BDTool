using System.ComponentModel;
using System.IO;
using BDTool.Engine;

namespace BDTool.Models;

public sealed class NewTrack : INotifyPropertyChanged
{
    /// <summary>新增轨道类型（数据值保持中文，显示时由 Localization 的转换器翻译）。</summary>
    public const string KindSubtitle = "字幕";
    public const string KindAudio = "音轨";
    public const string KindAudioPair = "音轨（TrueHD+AC3）";

    private string _language = "und";
    private int _delayMs;
    private string _ac3Path = "";

    public string FilePath { get; init; } = "";
    public string FileName => Replaces == null ? Path.GetFileName(FilePath)
        : $"[{Replaces.PidText}] ← {Path.GetFileName(FilePath)}";
    public string MediaKind { get; init; } = "字幕";
    public bool IsSubtitle => MediaKind == KindSubtitle;
    public bool IsAudioPair => MediaKind == KindAudioPair;
    public long FileSize { get; init; }
    /// <summary>替换已有轨道时指定目标 PID；0 表示新增。</summary>
    public StreamEntry? Replaces { get; init; }
    public ushort TargetPid => Replaces?.Pid ?? 0;

    // 删除标记只代表用户明确勾选的删除。替换的删除部分在构建时由仍在列表的替换项派生。
    internal static HashSet<ushort> Removals(PlayItem pi, IEnumerable<NewTrack> tracks)
    {
        var remove = pi.Streams.Where(s => s.Marked).Select(s => s.Pid).ToHashSet();
        foreach (var t in tracks)
        {
            if (t.Replaces is not { } original) continue;
            if (!pi.Streams.Contains(original))
                throw new InvalidOperationException($"替换 {original.PidText} 属于其他播放项，请返回原播放项或移除替换");
            if (!remove.Add(original.Pid))
                throw new InvalidOperationException($"轨道 {original.PidText} 被重复替换或同时勾选删除");
        }
        return remove;
    }

    public string Resolution { get; init; } = "";
    public string FrameRateText { get; init; } = "";
    public string DurationText { get; init; } = "";
    public double SupFps { get; init; }
    public int SupWidth { get; init; }
    public int SupHeight { get; init; }
    public double SupDuration { get; init; }
    public SupFile? Sup { get; init; }

    public string Language
    {
        get => _language;
        set
        {
            if (_language == value) return;
            _language = value;
            OnPropertyChanged(nameof(Language));
            OnPropertyChanged(nameof(LanguageDisplay));
        }
    }

    public string LanguageDisplay
    {
        get
        {
            var n = StreamEntry.LanguageName(_language);
            return n.Length > 0 ? $"{_language}（{n}）" : _language;
        }
    }

    public int DelayMs
    {
        get => _delayMs;
        set
        {
            if (_delayMs == value) return;
            _delayMs = value;
            OnPropertyChanged(nameof(DelayMs));
        }
    }

    /// <summary>
    /// 仅「音轨（TrueHD+AC3）」使用：AC-3 伴轨路径。
    /// 可由「生成 AC-3 伴轨」自动生成（THD 同目录同名 .ac3），也可手动指定已有文件。
    /// </summary>
    public string Ac3Path
    {
        get => _ac3Path;
        set
        {
            if (_ac3Path == value) return;
            _ac3Path = value ?? "";
            OnPropertyChanged(nameof(Ac3Path));
            OnPropertyChanged(nameof(Ac3Display));
        }
    }

    /// <summary>伴轨列显示：只显示文件名；未指定时空白。</summary>
    public string Ac3Display => Ac3Path.Length > 0 ? Path.GetFileName(Ac3Path) : "";

    public string SizeText => FileSize > 0 ? $"{FileSize / 1024.0 / 1024:F1} MB" : "";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
