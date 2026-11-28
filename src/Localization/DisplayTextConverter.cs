using System.Globalization;
using System.Windows.Data;

namespace BDTool.Localization;

/// <summary>
/// 把引擎层的中文枚举值（数据值，如“主视频”“字幕”“3D 盘”）按当前界面语言显示。
/// 只影响显示，不修改数据本身；切换语言后调用 DataGrid.Items.Refresh() 即可刷新。
/// 未知值原样返回。
/// </summary>
public sealed class DisplayTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Strings.Display(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 引擎拼出来的复合显示文本（流属性、clip 表头、语言显示名）的显示翻译；
/// 中文模式原样显示，英文模式替换已知中文片段。
/// </summary>
public sealed class EngineTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Strings.DisplayEngineText(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
