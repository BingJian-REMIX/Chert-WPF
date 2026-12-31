using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Chert.App.Converters;

/// <summary>
/// 把标题栏背景画刷转成在它上面足够醒目的前景色（标题栏下载环、标题文字、搜索框、图标变体共用）。
/// 标题栏颜色跟随四色主题（TabThemeConfig）或节日资源字典，可为任意颜色：若前景固定用白色，
/// 用户把标题栏设成白/浅色时前景就与背景同色、看不见。这里取背景色的相对亮度，
/// 低于 0.5 用白色，达到 0.5 改用近黑 #1A1A1A。
/// <para>
/// ConverterParameter：
/// <list type="bullet">
/// <item>空 / null：不透明对比色（文字、进度环、光标）</item>
/// <item><c>track</c>：alpha 0x55（进度环背景轨）</item>
/// <item><c>soft</c>：alpha 0x30（搜索框底）</item>
/// <item><c>line</c>：alpha 0x40（搜索框边框）</item>
/// <item><c>hover</c>：alpha 0x33（标题栏按钮悬停底）</item>
/// <item><c>tone</c>：返回图标变体名 —— 深色前景返回 <c>"light"</c>（浅底深色图标组），
///       浅色前景返回 <c>"dark"</c>（深底白色图标组），供 <c>PngIcon.Tone</c> 使用</item>
/// </list>
/// </para>
/// </summary>
public class ContrastForegroundConverter : IValueConverter
{
    private static readonly Color LightColor = Color.FromRgb(0xFF, 0xFF, 0xFF);
    private static readonly Color DarkColor = Color.FromRgb(0x1A, 0x1A, 0x1A);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var color = value switch
        {
            SolidColorBrush sb => sb.Color,
            Color c => c,
            _ => default(Color)
        };

        // 透明/未知背景按暗底处理（默认 #4CAF50 绿栏用白前景）
        var useDark = color.A > 0 && Luminance(color) >= 0.50;
        var fg = useDark ? DarkColor : LightColor;

        var mode = parameter as string;
        if (string.Equals(mode, "tone", StringComparison.OrdinalIgnoreCase))
            return useDark ? "light" : "dark";

        var alpha = mode switch
        {
            "track" => (byte)0x55,
            "soft" => (byte)0x30,
            "line" => (byte)0x40,
            "hover" => (byte)0x33,
            _ => (byte)0xFF
        };

        var brush = new SolidColorBrush(Color.FromArgb(alpha, fg.R, fg.G, fg.B));
        brush.Freeze();
        return brush;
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
}
