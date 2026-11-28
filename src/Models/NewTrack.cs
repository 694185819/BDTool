using System.ComponentModel;
using System.IO;
using BDTool.Engine;

namespace BDTool.Models;

public sealed class NewTrack : INotifyPropertyChanged
{
    private string _language = "und";
    private int _delayMs;

    public string FilePath { get; init; } = "";
    public string FileName => Path.GetFileName(FilePath);
    public string MediaKind { get; init; } = "字幕";
    public long FileSize { get; init; }
    /// <summary>替换已有轨道时指定目标 PID；0 表示新增。</summary>
    public ushort TargetPid { get; init; }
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

    public string SizeText => FileSize > 0 ? $"{FileSize / 1024.0 / 1024:F1} MB" : "";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
