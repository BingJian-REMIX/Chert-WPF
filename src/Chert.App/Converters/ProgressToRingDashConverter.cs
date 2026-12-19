using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Chert.App.Converters;

/// <summary>
/// 把 0–100 的进度转为环形进度条的 <see cref="System.Windows.Shapes.Ellipse.StrokeDashArray"/> 虚线段。
/// 配合固定的环半径使用（ConverterParameter 传圆周长像素 + 可选线宽）。
/// 对齐 MCLCS-Linux 的细环形进度指示（bug.txt #7）。
///
/// 注意：WPF 的 StrokeDashArray 每个数值的单位是「线宽倍数」而不是像素
/// （实际长度 = 数值 × StrokeThickness）。早先把像素周长直接填进去，
/// 3 号线宽下 dash 长度是整圈周长的 3 倍，环永远是满的、看不出进度变化。
/// 这里统一在转换器内除以线宽，并直接返回已冻结的 DoubleCollection。
/// </summary>
public class ProgressToRingDashConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double progress = 0;
        if (value is double d) progress = d;
        else if (value is int i) progress = i;
        progress = Math.Max(0, Math.Min(100, progress));

        double circumference = 56.55; // 默认对应半径 9（直径 18）
        double thickness = 3;         // 与 MainWindow 环形进度条的 StrokeThickness 一致

        // 参数格式："周长" 或 "周长,线宽"（也接受分号分隔）
        if (parameter is double c && c > 0) circumference = c;
        else if (parameter is string s)
        {
            var parts = s.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0
                && double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var pc)
                && pc > 0)
                circumference = pc;
            if (parts.Length > 1
                && double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var pt)
                && pt > 0)
                thickness = pt;
        }

        var usedPx = progress / 100.0 * circumference;
        var usedUnits = usedPx / thickness;
        // 线宽为 0 或 100% 时 gap 不能为 0（WPF 要求虚线段为正），留一个极小余量
        var gapUnits = Math.Max(0.001, (circumference - usedPx) / thickness);

        var dash = new DoubleCollection { usedUnits, gapUnits };
        dash.Freeze();
        return dash;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
