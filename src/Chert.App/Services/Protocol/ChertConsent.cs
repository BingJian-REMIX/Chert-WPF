using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Rlrs.Protocol;

namespace Chert.App.Services.Protocol;

/// <summary>GUI 侧的 L1/L2 用户授权确认：弹原生 MessageBox，无界面时一律拒绝。</summary>
public sealed class ChertConsent : IUserConsent
{
    public Task<bool> AuthorizeAsync(Endpoint caller, string action, AccessLevel level, CancellationToken ct)
    {
        var app = Application.Current;
        if (app?.Dispatcher is null) return Task.FromResult(false);
        try
        {
            return Task.FromResult(app.Dispatcher.Invoke(() => MessageBox.Show(
                $"RLRS 生态成员请求执行 Chert 能力：\n\n调用方：{caller.AppId}\n设备：{caller.DeviceId}\n" +
                $"动作：{action}\n权限：{level}\n\n是否允许？",
                "燧石启动器 — RLRS 生态授权", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes));
        }
        catch
        {
            return Task.FromResult(false);
        }
    }
}
