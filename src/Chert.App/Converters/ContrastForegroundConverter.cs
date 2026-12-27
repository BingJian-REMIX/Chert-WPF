using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Chert.App.Converters;

/// <summary>
/// 把标题栏背景画刷转成在它上面足够醒目的前景色（标题栏下载环用）。
/// 标题栏颜色跟随四色主题（TabThemeConfig）可为任意颜色：若环固定用白色，
/// 用户把标题栏设成白/浅色时环就与背景同色、看不见。这里取背景色的相对亮度，
/// 低于 0.5 用白色环（绿/蓝/橙等常规标题栏保持原样），达到 0.5 改用近黑 #1A1A1A。
/// ConverterParameter="track" 返回同色的半透明版本（alpha 0x55），用作背景轨。
/// </summary>
public class ContrastForegroundConverter : IValueConverter
{
    private static readonly Brush Light = Make(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    private static readonly Brush Dark = Make(Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A));
    private static readonly Brush LightTrack = Make(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
    private static readonly Brush DarkTrack = Make(Color.FromArgb(0x55, 0x1A, 0x1A, 0x1A));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var color = value switch
        {
            SolidColorBrush sb => sb.Color,
            Color c => c,
            _ => default(Color)
        };

        // 透明/未知背景按暗底处理（默认 #4CAF50 绿栏用白环）
        var useDark = color.A > 0 && Luminance(color) >= 0.50;
        var isTrack = parameter is string s && s.Equals("track", StringComparison.OrdinalIgnoreCase);

        return isTrack
            ? (useDark ? DarkTrack : LightTrack)
            : (useDark ? Dark : Light);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    /// <summary>WCAG 相对亮度（0 黑 – 1 白），按 sRGB 线性化后加权。</summary>
    private static double Luminance(Color c)
        => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

    private static double Linear(byte v)
    {
        var s = v / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static Brush Make(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
