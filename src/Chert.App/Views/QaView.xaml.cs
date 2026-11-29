using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace Chert.App.Views;

/// <summary>一条问答。</summary>
public sealed class QaItem
{
    public QaItem(string question, string answer)
    {
        Question = question;
        Answer = answer;
    }

    public string Question { get; }
    public string Answer { get; }
}

/// <summary>一组问答（工具箱面板的一个分区）。</summary>
public sealed class QaGroup
{
    public QaGroup(string title, params QaItem[] items)
    {
        Title = title;
        Items = items;
    }

    public string Title { get; }
    public QaItem[] Items { get; }
}

/// <summary>
/// 工具箱顶部的「使用指南 Q&amp;A」面板：覆盖启动器全部功能的静态问答。
/// 纯本地数据，不联网、不依赖 AI。
/// </summary>
public partial class QaView : UserControl
{
    private static readonly QaGroup[] AllGroups =
    {
        new("一、快速上手",
            new QaItem("第一次用，怎么启动游戏？",
                "首页「快速启动」选好版本和账号 → 点「启动游戏」。首次启动会自动检查 Java 与游戏文件；缺 Java 时按提示安装或到设置页手动指定 java.exe 路径。"),
            new QaItem("怎么安装新版本？",
                "下载页 →「安装新版本」，选类型（正式版 / 快照 / 版本）与版本后下载。装好的版本出现在首页版本列表里。"),
            new QaItem("账号和用户名在哪里设置？",
                "首页「账号」区填用户名；正版登录与离线登录在 设置 → 账户。"),
            new QaItem("怎么建桌面快捷方式？",
                "工具箱 →「快捷方式生成器」，选版本与显示名称即可生成。")),

        new("二、游戏与启动",
            new QaItem("设置页的 Java 是全局 Java 吗？",
                "不是。设置页里的 Java 列表是「找到的 Java 测试优先级」：崩溃时按这个顺序自动轮换重试。具体版本用哪个 Java，仍由 JSON 版本配置决定，不要混为一谈。"),
            new QaItem("找不到 Java 怎么办？",
                "启动器会扫描 JAVA_HOME、注册表、Program Files 下的常见目录，以及 %APPDATA%\\.hmcl\\java、%USERPROFILE%\\.jdks、%LOCALAPPDATA%\\Programs。仍找不到时到 设置 → Java 手动指定 java.exe 完整路径。注意老版本 Minecraft 要求精确 Java 8，Java 17/21 不能兜底。"),
            new QaItem("游戏崩了怎么分析？",
                "工具箱 →「崩溃分析」会读取最近的 crash report 并给出建议（缺失前置、存档降级、疑似 Mod 冲突等）。也可把日志发给 AI 助手分析。"),
            new QaItem("提示存档版本高于当前游戏版本？",
                "启动前会检测存档版本，高于目标版本时弹窗提示，避免降级损坏存档。请升级游戏版本，或选择不加载该存档。"),
            new QaItem("挂机工作流怎么用？",
                "工具箱 →「挂机工作流」，配置动作类型 / 参数 / 令牌，让启动器按预设序列自动操作，适合长时间挂机场景。")),

        new("三、下载与资源",
            new QaItem("下载页有哪些分类？",
                "Minecraft 版本、Mod、光影、资源包、整合包、地图、安装新版本，共 7 个副标签，侧边栏可直接切换。"),
            new QaItem("怎么装 Mod？",
                "下载页 →「Mod」搜索并下载，安装后到 Mod 管理页启用 / 禁用。「缺失依赖」会列出需要的加载器与前置 Mod。"),
            new QaItem("整合包怎么导入导出？",
                "工具箱 →「整合包导入导出」，可导出整合包（显示名称、包含 Mods）或导入他人整合包。"),
            new QaItem("地图 zip 怎么装？",
                "工具箱 →「地图安装」选 zip，启动器自动安装到 saves/，并检测根目录前缀避免套娃。"),
            new QaItem("资源包缓存占空间怎么办？",
                "工具箱 →「资源包缓存」查看容量与份数，可清理冗余缓存。"),
            new QaItem("智能推荐是什么？",
                "下载页 →「智能推荐」，按当前已装内容给出配套资源建议。")),

        new("四、存档与备份",
            new QaItem("存档管理器能做什么？",
                "工具箱 →「存档管理器」：检测目标版本、存档降级与回滚、损坏检测（只检测不修复）。"),
            new QaItem("怎么备份？",
                "工具箱 →「备份管理器」，设置备份策略与存储路径，支持定时备份。"),
            new QaItem("冗余文件怎么清理？",
                "工具箱 →「冗余清理」，列出可清理文件。「直接删除」不可还原，删除前确认。"),
            new QaItem("截图在哪看？",
                "工具箱 →「截图管理器」集中查看游戏截图。")),

        new("五、诊断与排障",
            new QaItem("日志在哪里看？",
                "工具箱 →「日志管理」，可按「仅错误」过滤。崩溃时先看这里的红色条目。"),
            new QaItem("网络诊断查什么？",
                "工具箱 →「网络诊断」，检查下载源、STUN、NAT 类型等网络链路状态。"),
            new QaItem("性能监控看什么？",
                "工具箱 →「性能/实例」，查看运行实例、系统 CPU 与内存占用。"),
            new QaItem("数据包冲突检测做什么？",
                "工具箱 →「数据包冲突检测」，选存档与目标版本，检查数据包之间的冲突。"),
            new QaItem("终端反馈的崩溃日志是「启动器崩溃」吗？",
                "不一定。启动器会把启动命令里的业务异常（如 Java 缺失 / 取消安装）也写进 chert_crash.log；这类已做过滤，不再误记为崩溃。真正的进程崩溃需看日志中的异常堆栈。")),

        new("六、联机（局域网联动）",
            new QaItem("联机功能入口在哪？",
                "工具箱 →「局域网联动」。默认关闭，需先打开顶部「允许被局域网发现」开关。"),
            new QaItem("同一 Wi-Fi 下怎么联机？",
                "两端都打开联动开关 → 房主启动游戏并对局域网开放（游戏内 /publish 或点「一键开放」）→ 点「读取本机端口」→「生成邀请码」发给对方 → 对方在「世界地址」粘贴邀请码点「加入」。也可在设备列表选中对方后直接「邀请加入我的世界」。"),
            new QaItem("搜不到对方怎么办？",
                "确认两端都开启联动、防火墙放行 UDP 47624 / TCP 47625。广播被禁时手动填对方局域网 IP 点「探测」。"),
            new QaItem("邀请码有几种写法？",
                "CHERT1: 开头的完整邀请码（含地址、设备名、MC 版本、配对码、有效期，10 分钟内有效）、chert-lan://host:port、裸 host:port 三种都支持。版本不一致会被拒绝。"),
            new QaItem("不在同一个局域网怎么联机？",
                "用同页下方的「广域网直连」：房主先开放世界并读端口 → 点「① 我有世界，生成邀请码」→ 把码发给对方 → 对方点「② 我收到了对方的邀请码」得到应答码 → 双方把对方的码填进「对方的码」并都点「开始连接」→ 成功后加入者用 localhost:<代理端口> 连接。需要 Win11 / Server 2022+ 的 MsQuic；打洞失败可填自定义 STUN 或改用 ZeroTier 等组虚拟局域网后走局域网联动。"),
            new QaItem("为什么要核对指纹？",
                "双方界面上的指纹数字应一致，确认连的是对方本人，避免误连他人。"),
            new QaItem("打洞失败怎么重试？",
                "码在有效期内点「重新连接」即可，双方都要点——单边重试只会超时。")),

        new("七、开发工具",
            new QaItem("Mod 开发环境怎么用？",
                "工具箱 →「Mod 开发环境」/「Mod 开发」，填 Mod 名称、加载器、版本号等信息，快速搭好开发骨架。"),
            new QaItem("资源包创建器做什么？",
                "工具箱 →「资源包创建器」，生成资源包目录结构与基础配置。"),
            new QaItem("NBT 编辑器安全吗？",
                "工具箱 →「NBT 编辑器」可编辑存档 NBT 节点；默认开启「保存前自动备份」，误操作可回滚。"),
            new QaItem("命令语法表怎么用？",
                "工具箱 →「命令助手」查常用 Minecraft 命令语法，支持命令拼接与编辑。"),
            new QaItem("皮肤编辑器做什么？",
                "工具箱 →「皮肤编辑器」按身体部位绘制皮肤，支持对称绘制与工具操作。"),
            new QaItem("光影配置参数是干什么的？",
                "工具箱 →「光影配置」查看 / 编辑完整 Token 参数，用于光影渲染配置。")),

        new("八、AI 与其他",
            new QaItem("AI 助手能做什么？",
                "工具箱 →「AI 助手」：分析崩溃日志、推荐 Mod、翻译描述、生成年度总结，也可直接聊天。设置 → AI 里可切换本地 Ollama 或外部 API。"),
            new QaItem("本地 Ollama 怎么配置？",
                "设置 → AI → 启用 AI 助手 → 本地部署。模型列表会从本机 Ollama 的 /api/tags 动态读取，也支持自定义 tag；填好后点「测试连接」验证。"),
            new QaItem("音乐播放器有什么用？",
                "工具箱 →「音乐播放器」，设置音源与账号，配合歌词叠加层显示。"),
            new QaItem("年度报告怎么看？",
                "工具箱 →「年度报告」，按年份查看游玩时长、年度称号等统计。"),
            new QaItem("成就展示是什么？",
                "工具箱 →「成就展示」，查看启动器内的成就条目。"),
            new QaItem("节日中心是什么？",
                "工具箱 →「节日中心」，按档期展示限时活动与节日主题效果。"),
            new QaItem("设置页有哪些分区？",
                "通用、启动、下载、推荐、账户、音乐、AI、外观，以及底部的「关于」。切换亮暗主题、界面风格、毛玻璃开关都在「外观」。"))
    };

    public ObservableCollection<QaGroup> Groups { get; } = new();

    public QaView()
    {
        InitializeComponent();
        DataContext = this;
        ApplyFilter("");
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        => ApplyFilter(SearchBox.Text);

    private void ApplyFilter(string query)
    {
        var q = query.Trim();
        Groups.Clear();
        foreach (var group in AllGroups)
        {
            var items = q.Length == 0
                ? group.Items
                : System.Array.FindAll(group.Items, i =>
                    i.Question.Contains(q, System.StringComparison.OrdinalIgnoreCase) ||
                    i.Answer.Contains(q, System.StringComparison.OrdinalIgnoreCase) ||
                    group.Title.Contains(q, System.StringComparison.OrdinalIgnoreCase));
            if (items.Length > 0)
                Groups.Add(new QaGroup(group.Title, items));
        }
        EmptyText.Visibility = Groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
