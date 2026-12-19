using System.Windows.Controls;
using System.Windows.Input;
using Chert.App.ViewModels;

namespace Chert.App.Views;

public partial class DownloadPageView : UserControl
{
    public DownloadPageViewModel ViewModel { get; }

    public DownloadPageView()
    {
        InitializeComponent();
        ViewModel = new DownloadPageViewModel();
        DataContext = ViewModel;
    }

    /// <summary>由 MainWindow 侧边栏路由调用，切换到指定副标签并加载内容。</summary>
    public void ShowSubTab(string? id)
    {
        // 副标签切换：旧内容向左滚出并淡出、新内容从右滚入并淡入（快照残影交叉过渡）
        MotionFX.SlideSwap(ContentHost, () => ViewModel.SetSubTab(id));
    }

    /// <summary>
    /// 全局搜索：先选对副标签（版本号 → Minecraft，其余默认 Mod 搜索）再一次性带关键词搜索。
    /// 此前不改副标签，默认停在 Minecraft 页按版本号过滤 Mod 关键词，结果恒为「未找到结果」。
    /// </summary>
    public void SetSearchKeyword(string keyword)
    {
        var target = ViewModel.ResolveSearchSubTab(keyword);
        if (!string.Equals(ViewModel.CurrentSubTab, target, System.StringComparison.Ordinal))
            ViewModel.SetSubTab(target, autoSearch: false);
        ViewModel.Query = keyword;
        ViewModel.SearchCommand.Execute(null);
    }

    /// <summary>下载页搜索框回车即搜索（此前只有点「搜索」按钮才触发）。</summary>
    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ViewModel.SearchCommand.Execute(null);
        e.Handled = true;
    }
}
