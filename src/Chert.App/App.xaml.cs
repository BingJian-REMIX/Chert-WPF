using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Chert.Core.Localization;
using Chert.Core.Profiles;
using Chert.Core.Theme;
using Chert.Core.UI;
using Chert.Core.Utils;

namespace Chert.App;

public partial class App : Application
{
    /// <summary>防止崩溃处理过程中重入导致级联弹窗。</summary>
    private static bool _crashHandling;

    /// <summary>RLRS-Protocol 控制面宿主（rlrs.chert），退出时统一注销服务。</summary>
    private static Chert.Core.Services.Protocol.ProtocolHost? _protocolHost;

    /// <summary>
    /// 静态构造函数：注册进程级未处理异常钩子。
    /// 必须在任何实例构造之前注册，才能捕获 Application 基类 LoadBaml（App.xaml 解析）
    /// 阶段的启动期崩溃——这类异常早于 <see cref="App"/> 实例构造函数与 OnStartup，
    /// 早先的崩溃处理器（注册在实例构造函数里）完全抓不到，表现为"点开 exe 没反应、零日志"。
    /// </summary>
    static App()
    {
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    public App()
    {
        // UI 线程未处理异常：写日志并弹窗，标记 Handled=true 让界面继续（不再静默崩溃退出）。
        DispatcherUnhandledException += (_, e) =>
        {
            WriteCrashLog("DispatcherUnhandledException", e.Exception);
            ShowFatalBox("启动器界面发生未处理异常，已写入 chert_crash.log。", e.Exception);
            e.Handled = true;
        };
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        WriteCrashLog("AppDomain.UnhandledException", ex);
        if (e.IsTerminating)
            ShowFatalBox("启动器发生未处理异常，已写入 chert_crash.log，即将退出。", ex);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        // 后台任务异常：仅记录，标记为已观察，不终止进程。
        WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    /// <summary>将崩溃信息追加写入 exe 同目录的 chert_crash.log（single-file 下用 Environment.ProcessPath 取真实路径）。</summary>
    private static void WriteCrashLog(string context, Exception? ex)
    {
        if (_crashHandling) return;
        _crashHandling = true;
        try
        {
            // 崩溃日志路径跟随 exe 实际文件名：GUI 启动器输出“Chert Launcher.exe”（AssemblyName 仍保留 Chert.App，
            // 仅用 RenameLauncherToChert 目标复制输出文件名），CLI 工具输出 chert.exe。优先用 Environment.ProcessPath 取真实路径，
            // 兜底取当前进程主模块路径，确保无论改名与否都能定位到真正的 exe 同目录。
            var exePath = Environment.ProcessPath
                          ?? (System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName)
                          ?? Path.Combine(AppContext.BaseDirectory, "chert launcher.exe");
            var dir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
            var logPath = Path.Combine(dir, "chert_crash.log");
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 燧石启动器崩溃（{context}）");
            sb.AppendLine($"版本：{GameConstants.LauncherVersion}");
            sb.AppendLine(ex?.ToString() ?? "(无异常对象)");
            sb.AppendLine(new string('-', 60));
            File.AppendAllText(logPath, sb.ToString());
        }
        catch
        {
            // 最后兜底：日志写入失败也不应再抛异常
        }
        finally
        {
            _crashHandling = false;
        }
    }

    /// <summary>命令里未捕获异常的统一出口：记日志 + Toast，不弹崩溃框。</summary>
    private static void ReportCommandError(Exception ex)
    {
        // Java 缺失/取消安装是用户可预期的业务分支（用户点"否"、或机器未装所需 Java），
        // 不是崩溃。只 Toast 提示，不写 chert_crash.log，避免反馈里出现假崩溃记录。
        bool expected = ex is OperationCanceledException
            || (ex is InvalidOperationException && ex.Message.Contains("Java", StringComparison.OrdinalIgnoreCase));
        if (!expected) WriteCrashLog("CommandError", ex);
        if (ex is OperationCanceledException) return;
        var msg = ex.Message;
        if (string.IsNullOrWhiteSpace(msg)) msg = ex.GetType().Name;
        try { Chert.App.Services.ToastService.Show("操作未完成", msg, Chert.App.Services.ToastKind.Warning); }
        catch { /* 提示失败不影响主流程 */ }
    }

    /// <summary>尽可能用原生 MessageBox 展示致命错误（WPF/Win32 存活时可用）。</summary>
    private static void ShowFatalBox(string prefix, Exception? ex)
    {
        try
        {
            // 可预期的失败（缺 Java / 文件占用 / 网络 / 用户取消）不该报成「崩溃」：
            // 只有真正的意外异常才用崩溃标题与错误图标。
            var business = ex is null
                || ex is InvalidOperationException or NotSupportedException or IOException
                     or UnauthorizedAccessException or OperationCanceledException
                     or System.Net.Http.HttpRequestException or System.Text.Json.JsonException;
            var title = business
                ? GameConstants.LauncherDisplayName
                : $"{GameConstants.LauncherDisplayName} 崩溃";
            var detail = ex is null ? "" : $"\n\n{ex.Message}";
            MessageBox.Show(prefix + detail, title, MessageBoxButton.OK,
                business ? MessageBoxImage.Warning : MessageBoxImage.Error);
        }
        catch
        {
            // 极端情况下 UI 尚未就绪，忽略
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 必须最先执行：读取用户自定义的游戏目录，之后所有 GameConstants.DefaultGameRoot 才是正确值（bug #26）
        GameConstants.LoadGameRootOverride();
        Chert.App.Services.LauncherService.Reinitialize(GameConstants.DefaultGameRoot);

        // 命令（ICommand）里未捕获的异常：写日志 + Toast，不再冒泡成「启动器崩溃」弹窗。
        // 典型场景：启动游戏时缺 Java，ResolveJavaAsync 抛的业务异常经 async void
        // 冒到 AppDomain.UnhandledException，用户看到的是「崩溃」而不是「缺 Java」。
        Chert.Core.Mvvm.CommandErrors.Reporter = ReportCommandError;

        // 载入上次保存的个人资料（语言 / 外观）
        // ★ 配置迁移（2.6 新增）：从启动器自动更新到本版本时，用户的旧配置还留在游戏目录里。
        //   触发条件由 ConfigMigrator 内部控制 —— **必须已存在旧配置文件**才迁移，
        //   所以「初次使用 / 全新安装」不会有任何提示（正是需求所要求的）。
        //   迁移失败只提示不阻断启动。
        RunConfigMigration();

        LauncherProfile profile;
        try
        {
            profile = ProfileStore.Load(GameConstants.DefaultGameRoot);
            var lang = LocaleManager.NormalizeLocaleCode(profile.Language);
            LocaleManager.CurrentLocale = lang;
            // Toast 停留时长跟随设置（默认 5 秒）
            Chert.App.Services.ToastService.DurationSeconds = profile.ToastDurationSeconds;
        // 开机自启：以 profile 为准同步注册表，避免重装 / 移动目录后残留指向旧路径的启动项
        Chert.App.Services.AutoStartService.Apply(profile.AutoStartLauncher);
        }
        catch
        {
            // 首次启动 / profile 损坏 → 使用默认配置
            profile = new LauncherProfile();
        }

        // 不再在首次启动时预填 profile.JavaPath：该字段现在是「Java 轮换优先级首选」而非全局 Java，
        // 预填会让用户从没设置过却被锁定在一个 Java 上。按 version.json 挑包 + 崩溃轮换已足够兜底。

        // 订阅主题变更事件
        ThemeManager.OnThemeChanged += ApplyTheme;
        // 清单 #12：界面风格变更 —— 叠加 / 移除风格资源字典（沉底导航由 MainWindow 另行订阅）
        ThemeManager.OnUiStyleChanged += _ => ApplyStyleDictionary();

        // bug #28：HUD 叠加层应在所有启动路径（首页/版本列表/游戏详情/崩溃恢复）启动游戏后触发。
        // 统一订阅 Core 的游戏进程启动事件（GameLauncher.GameProcessStarted），覆盖全部入口；
        // TryShow 内部已切回 UI 线程，且会读取 profile.Hud.Enabled 决定是否显示。
        Chert.Core.Launcher.GameLauncher.GameProcessStarted += (proc, maxMb) =>
        {
            try { Chert.App.Views.HudOverlayWindow.TryShow(proc, maxMb); }
            catch { /* HUD 非关键，失败不影响游戏运行 */ }
            // 清单 #11：触屏模式虚拟按键面板（与 HUD 同一时机；未开启时内部直接返回）
            try { Chert.App.Views.TouchOverlayWindow.TryShow(proc); }
            catch { /* 触屏面板非关键，失败不影响游戏运行 */ }
            // 清单 #35：登记游戏进程，供局域网联动投递 /publish 等指令
            Chert.App.Services.GameProcessRegistry.Set(proc);
            try
            {
                proc.EnableRaisingEvents = true;
                proc.Exited += (_, _) => Chert.App.Services.GameProcessRegistry.ClearIfSame(proc);
            }
            catch { /* 进程已退出 */ }

            // problem3：启动游戏时用 Toast 提示。
            //   挂在这个事件上可覆盖**全部**启动入口（首页快速启动 / 版本列表 /
            //   游戏详情 / 服务器加入 / 崩溃恢复），不必在每个入口各写一遍。
            //   事件由后台线程触发，ToastService 内部已处理跨线程调度。
            try { NotifyGameStarted(proc); }
            catch { /* 提示属非关键，失败不影响游戏运行 */ }
        };
        Chert.Core.Launcher.GameLauncher.GameOutputLine += Chert.App.Views.HudOverlayWindow.FeedGameLogLine;

        // 启动即加载已保存的主题偏好并应用（修复：默认亮色启动 + 外观未持久化恢复）
        ThemeManager.LoadPreference(GameConstants.DefaultGameRoot);
        // 清单 #35：局域网联动（默认关闭；开启后才监听发现 / 指令端口）
        try { Chert.App.Services.LanLinkService.Instance.ApplyConfig(profile.LanLink); }
        catch { /* 联动服务非关键，失败不影响启动 */ }

        // 清单 #18：跟随系统主题——开启时先按系统值校正一次，再应用
        Chert.App.Services.SystemThemeWatcher.ApplyFromSystem();
        ApplyTheme(ThemeManager.Current);
        Chert.App.Services.SystemThemeWatcher.Start();

        // 清单 #49：勋章接口预留 —— 记录启动次数并解锁「初次点亮」。
        // 当前仅本地持久化，UserId 字段预留待账号系统接入后回填。
        try
        {
            Chert.Core.Badges.BadgeService.Unlock(Chert.Core.Badges.BadgeIds.LauncherFirstStart);
            Chert.Core.Badges.BadgeService.Increment(Chert.Core.Badges.BadgeIds.LauncherLaunchCount);
        }
        catch { /* 勋章属非关键功能，失败不影响启动 */ }

        // 应用外观偏好：主题色 + 字体缩放，确保重启后恢复（bug #5 外观未持久化 / #10 字体缩放 / #11 主题色）
        ApplyAccentColor(profile.ThemeColor);
        ApplyFontScale(profile.FontScale);

        // 应用背景图片（bug #20：路径此前已持久化，但从未真正渲染到窗口）
        ApplyBackgroundImage(profile.BackgroundImagePath);

        // 节日特效（第一期）：半透明置顶叠加层。异步拉取远程配置并按档期挂载，
        // 网络 / 解析 / 加载任一失败均静默回退默认外观，绝不阻塞启动。
        Chert.App.Themes.SeasonalThemeManager.Enabled = profile.SeasonalEffectsEnabled;
        _ = Chert.App.Themes.SeasonalThemeManager.InitializeAsync(GameConstants.DefaultGameRoot);

        // issue #5-⑤：补记上次未收口的游玩会话（启动器中途退出/崩溃时留下的），
        // 进程仍存活的会话不动，等它自己退出时收口。
        try { Chert.Core.Statistics.PlaytimeTracker.ReconcileOpenSessions(GameConstants.DefaultGameRoot); }
        catch { /* 统计补记失败不得阻塞启动 */ }

        // RLRS 生态底座（rlrs.chert）：后台启动 /rlrs 控制面、Pumice 服务表注册与 UDP 47624 能力发现。
        // 不阻塞 UI 启动，daemon 未运行或端口被占时静默降级，授权由 ChertConsent 弹窗决定。
        try
        {
            var protocolHost = new Chert.Core.Services.Protocol.ProtocolHost(
                new Chert.Core.Services.Protocol.ProtocolHostOptions
                {
                    Consent = new Chert.App.Services.Protocol.ChertConsent(),
                    GameRoot = GameConstants.DefaultGameRoot,
                });
            protocolHost.NotifyChangeReceived += msg =>
            {
                try
                {
                    string? repo = null;
                    if (msg.Params is { ValueKind: System.Text.Json.JsonValueKind.Object } p
                        && p.TryGetProperty("repo", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.String)
                        repo = r.GetString();
                    Chert.App.Services.ToastService.Show("RLRS 生态同步",
                        string.IsNullOrWhiteSpace(repo) ? "收到 Stratic 变更通知" : $"收到 Stratic 变更通知：{repo}",
                        Chert.App.Services.ToastKind.Info);
                }
                catch { /* 提示非关键 */ }
            };
            _protocolHost = protocolHost;
            _ = Task.Run(async () =>
            {
                try { await protocolHost.StartAsync(); }
                catch (Exception ex)
                {
                    try { Chert.Core.Toolbox.LogManager.Append(GameConstants.DefaultGameRoot,
                        "[RLRS-Protocol] 后台启动失败：" + ex.Message); } catch { }
                }
            });
        }
        catch { /* 生态控制面非关键，失败不影响启动器 */ }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _protocolHost?.StopAsync().GetAwaiter().GetResult(); } catch { }
        base.OnExit(e);
    }

    /// <summary>
    /// 启动游戏后的 Toast 提示（problem3）。
    /// 多开时额外报当前运行实例数，让用户知道已经开了几个。
    /// </summary>
    private static void NotifyGameStarted(System.Diagnostics.Process proc)
    {
        int pid = -1;
        try { pid = proc.Id; } catch { /* 进程可能已退出 */ }

        // 含跨进程扫描：算上「启动器重启前就在跑」的实例
        var running = Chert.Core.MultiInstance.InstanceTracker
            .ActiveCountIncludingExternal(Chert.Core.Utils.GameConstants.DefaultGameRoot);

        var text = running > 1
            ? $"游戏已启动（进程 {pid}）· 当前运行 {running} 个实例"
            : $"游戏已启动（进程 {pid}）";

        Chert.App.Services.ToastService.Show("启动游戏", text,
            Chert.App.Services.ToastKind.Success);
    }

    /// <summary>
    /// 启动时的配置迁移（幂等）。仅当游戏目录里已存在旧版配置文件时才会真正执行，
    /// 因此**初次使用不会触发**；从旧版本自动更新上来才会弹提示。
    /// </summary>
    private static void RunConfigMigration()
    {
        ConfigMigrator.Result result;
        try
        {
            result = ConfigMigrator.Run(GameConstants.DefaultGameRoot);
        }
        catch (Exception ex)
        {
            // 迁移器内部已兜底，这里再兜一层，绝不让配置问题阻断启动
            Chert.App.Services.ToastService.Show("配置", $"配置迁移异常，已使用默认设置：{ex.Message}", Chert.App.Services.ToastKind.Warning);
            return;
        }

        switch (result.Outcome)
        {
            case ConfigMigrator.Outcome.Migrated:
                Chert.App.Services.ToastService.Show("配置",
                    $"已从旧版本 v{result.FromVersion} 迁移到 v{result.ToVersion}：\n"
                    + string.Join("\n", result.Changes), Chert.App.Services.ToastKind.Info);
                break;

            case ConfigMigrator.Outcome.VersionedOnly:
                Chert.App.Services.ToastService.Show("配置", $"配置已标记为 v{result.ToVersion}", Chert.App.Services.ToastKind.Info);
                break;

            case ConfigMigrator.Outcome.Failed:
                Chert.App.Services.ToastService.Show("配置",
                    result.Error ?? "配置迁移失败，已保留原配置", Chert.App.Services.ToastKind.Warning);
                break;

            // Skipped：初次使用或已是最新，不打扰用户
            case ConfigMigrator.Outcome.Skipped:
            default:
                break;
        }
    }

    private void ApplyTheme(ThemeType theme)
    {
        var name = theme == ThemeType.Light ? "LightTheme.xaml" : "DarkTheme.xaml";
        var asm = typeof(App).Assembly.GetName().Name;
        var uri = new Uri($"pack://application:,,,/{asm};component/Themes/{name}", UriKind.Absolute);
        var newDict = new ResourceDictionary { Source = uri };

        // 仅替换主题字典，保留 Palette.xaml（四色索引贴颜色）/Controls.xaml（全局样式）资源，
        // 否则切换主题后这些资源键丢失会导致全局样式与索引贴颜色失效（bug #11）。
        var md = Resources.MergedDictionaries;
        for (int i = md.Count - 1; i >= 0; i--)
        {
            var src = md[i].Source?.ToString() ?? "";
            if (src.Contains("DarkTheme.xaml") || src.Contains("LightTheme.xaml"))
                md.RemoveAt(i);
        }
        md.Add(newDict);

        // 捕获主题真实边框色，供「显示控件边框」开关在开/关之间切换（控件边框开关）。
        // 控件均通过 DynamicResource 引用 ControlBorder/InputBorder，改顶层键即实时显隐。
        if (newDict.Contains("ControlBorder") && newDict["ControlBorder"] is SolidColorBrush cb)
            _realControlBorderColor = cb.Color;
        if (newDict.Contains("InputBorder") && newDict["InputBorder"] is SolidColorBrush ib)
            _realInputBorderColor = ib.Color;
        ApplyControlBorders(_controlBordersEnabled);

        // 清单 #12：风格字典必须排在主题字典之后（MergedDictionaries 越靠后优先级越高），
        // 否则切换主题时新主题字典会被插到风格字典后面，把风格覆盖掉。
        ApplyStyleDictionary();
    }

    // ===== 界面风格（清单 #12 / #15 / #16）=====

    /// <summary>供设置页调用：切换界面风格并即时应用。</summary>
    public static void ApplyUiStyle(UiStyleKind kind)
    {
        ThemeManager.SetUiStyle(UiStyles.ToId(kind));
        try { ThemeManager.SavePreference(GameConstants.DefaultGameRoot); } catch { /* 持久化失败不影响当前会话 */ }
        if (Application.Current is App app) app.ApplyStyleDictionary();
    }

    /// <summary>
    /// 叠加当前界面风格对应的资源字典（AndroidStyle/GlassStyle 的亮 / 暗版）。
    /// standard 风格不叠加任何字典，完全沿用 LightTheme / DarkTheme。
    /// </summary>
    private void ApplyStyleDictionary()
    {
        var md = Resources.MergedDictionaries;
        for (var i = md.Count - 1; i >= 0; i--)
        {
            var src = md[i].Source?.ToString() ?? "";
            if (src.Contains("Style.Light.xaml") || src.Contains("Style.Dark.xaml"))
                md.RemoveAt(i);
        }

        var kind = UiStyles.Parse(ThemeManager.UiStyle);
        // 标准与灵动都直接复用 LightTheme/DarkTheme 配色，不叠加任何额外风格字典
        if (kind is not (UiStyleKind.Android or UiStyleKind.Glass)) return;

        var prefix = kind == UiStyleKind.Android ? "AndroidStyle" : "GlassStyle";
        var name = ThemeManager.Current == ThemeType.Light ? "Light" : "Dark";
        var asm = typeof(App).Assembly.GetName().Name;
        var uri = new Uri($"pack://application:,,,/{asm};component/Themes/Styles/{prefix}.{name}.xaml", UriKind.Absolute);
        try
        {
            md.Add(new ResourceDictionary { Source = uri });
        }
        catch
        {
            // 资源缺失时回退标准风格，绝不让外观问题阻断启动
        }
    }

    // ===== 控件边框开关 =====
    // 在 Application.Resources 顶层覆盖 ControlBorder/InputBorder（与 ApplyAccentColor 同一机制，
    // bug #11 已验证 DynamicResource 会实时跟随）。开启=主题真实边框色；关闭=透明（视觉隐藏边框，
    // 仍保留 1px 布局空间，不影响排版）。
    private static Color _realControlBorderColor = Color.FromRgb(0x2A, 0x2F, 0x3A);
    private static Color _realInputBorderColor = Color.FromRgb(0x2A, 0x2F, 0x3A);
    private static bool _controlBordersEnabled = true;

    public static void ApplyControlBorders(bool enabled)
    {
        _controlBordersEnabled = enabled;
        var res = Application.Current.Resources;
        res["ControlBorder"] = new SolidColorBrush(enabled ? _realControlBorderColor : Colors.Transparent);
        res["InputBorder"] = new SolidColorBrush(enabled ? _realInputBorderColor : Colors.Transparent);
    }

    // ===== 外观即时应用（主题色 / 字体缩放） =====

    /// <summary>将用户自定义主题色应用到全局 Accent 系列资源（bug #11：侧边栏/按键/滑动开关主题色失效）。</summary>
    public static void ApplyAccentColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        if (!hex.StartsWith("#", StringComparison.Ordinal)) hex = "#" + hex;
        if (ColorConverter.ConvertFromString(hex) is not Color color) return;

        var res = Application.Current.Resources;
        res["AccentBrush"] = new SolidColorBrush(color);
        res["AccentHoverBrush"] = new SolidColorBrush(Darken(color, 0.18));
        res["AccentForeground"] = new SolidColorBrush(Colors.White);
        res["ProgressForeground"] = new SolidColorBrush(color);
        res["ButtonBackground"] = new SolidColorBrush(color);
        res["ButtonHoverBackground"] = new SolidColorBrush(Darken(color, 0.18));
        // 清单 #60：侧边栏右边线 + 选中指示条统一跟随个性化主题色（设置 → 外观 → 主题色）。
        // 此前 SidebarIndicatorBrush 每切一次主标签就被 MainWindow.SetTabTheme 覆写成
        // 「当前索引贴色」，于是用户在设置里改了主题色、侧边栏指示条却纹丝不动 —— 现已解除该覆盖。
        res["SidebarEdgeBrush"] = new SolidColorBrush(color);
        res["SidebarIndicatorBrush"] = new SolidColorBrush(color);
    }

    /// <summary>将字体缩放系数应用到全局字号（bug #10：字体缩放失效）。</summary>
    public static void ApplyFontScale(double scale)
    {
        if (scale <= 0) scale = 1.0;
        var baseSize = 13.0 * scale;
        Application.Current.Resources["BaseFontSize"] = baseSize;
    }

    /// <summary>应用外观设置中的背景图片到主窗口（bug #20：此前仅持久化路径、从未真正应用）。</summary>
    public static void ApplyBackgroundImage(string? path)
    {
        try
        {
            if (Application.Current.MainWindow is MainWindow mw)
                mw.SetBackgroundImage(string.IsNullOrWhiteSpace(path) ? null : path);
        }
        catch
        {
            // 窗口尚未就绪等异常静默忽略
        }
    }

    /// <summary>清单 #17：外观页「窗口背景色」。空 = 跟随主题（移除顶层覆盖，落回合并的主题字典）。</summary>
    private static string? _customWindowBackground;

    public static void ApplyWindowBackgroundColor(string? hex)
    {
        _customWindowBackground = hex;
        ReapplyCustomWindowBackground();
    }

    /// <summary>
    /// 重新套用自定义窗口背景色。
    /// 必须同时用于两点：用户改色时、以及**主题字典重载之后**
    /// （ApplyStyleDictionary 会重置 WindowBackground，不重套就会被主题默认值盖掉）。
    /// </summary>
    public static void ReapplyCustomWindowBackground()
    {
        try
        {
            var app = Application.Current;
            if (app is null) return;
            if (string.IsNullOrWhiteSpace(_customWindowBackground)
                || !Controls.ColorMath.TryParseHex(_customWindowBackground, out var c))
            {
                app.Resources.Remove("WindowBackground");   // 跟随主题
                return;
            }
            app.Resources["WindowBackground"] = new SolidColorBrush(c);
        }
        catch { /* 窗口/资源尚未就绪等异常静默忽略 */ }
    }

    private static Color Darken(Color c, double amount)
    {
        var f = 1.0 - amount;
        return Color.FromRgb((byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));
    }
}
