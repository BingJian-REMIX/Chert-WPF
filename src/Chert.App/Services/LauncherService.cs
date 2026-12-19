using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using Chert.Core.Auth;
using Chert.Core.Download;
using Chert.Core.Installers;
using Chert.Core.Launcher;
using Chert.Core.Models;
using Chert.Core.Profiles;
using Chert.Core.Save;
using Chert.Core.Utils;

namespace Chert.App.Services;

/// <summary>
/// 应用级服务：持有 HttpClient / 下载器 / 游戏目录，并暴露安装、启动、下载 Mod、版本列表等操作。
/// 实现 ILogger 以将进度回传到 UI。
/// </summary>
public class LauncherService : ILogger
{
    public static LauncherService Instance { get; private set; } = new(GameConstants.DefaultGameRoot);

    /// <summary>
    /// Java 轮换排除集：本次崩溃自动修复链中已证实会崩的 Java 路径。
    /// 仅存在于进程内，不写入 profile；用户主动启动 / 修复链结束时清空。
    /// </summary>
    private readonly HashSet<string> _javaRotationExcluded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>清空 Java 轮换排除集（每次用户主动启动时调用）。</summary>
    public void ResetJavaRotation() => _javaRotationExcluded.Clear();

    /// <summary>游戏目录切换后触发，供各页面刷新版本列表 / 存档列表等（bug #26）。</summary>
    public static event Action? GameRootChanged;

    /// <summary>成功安装/下载一个新版本后触发（参数为版本 Id），供游戏页快速启动下拉实时刷新（bug：下载后不显示新版本）。</summary>
    public static event Action<string>? VersionInstalled;

    /// <summary>
    /// 已安装版本集合发生变化（新增 <b>或删除</b>）后触发，供各页面刷新版本列表。
    /// 与 <see cref="VersionInstalled"/> 的区别：后者只在安装成功时带版本 Id 触发，
    /// 删除版本没有「新 Id」可带，因此统一由本事件通知。
    /// </summary>
    public static event Action? VersionListChanged;

    /// <summary>主动通知「已安装版本集合已变化」（删除版本等场景调用）。订阅者异常不影响调用方。</summary>
    public static void RaiseVersionListChanged()
    {
        try { VersionListChanged?.Invoke(); } catch { /* 订阅者异常不得冒泡 */ }
    }

    /// <summary>
    /// 以新的游戏目录重建单例（bug #26：设置 → 启动 中切换 Minecraft 游戏路径）。
    /// 目录未变化时不做任何事，避免无谓地丢弃已建立的 HttpClient 连接池。
    /// </summary>
    public static void Reinitialize(string gameRoot)
    {
        if (string.IsNullOrWhiteSpace(gameRoot)) return;
        var full = Path.GetFullPath(gameRoot);
        if (string.Equals(full, Instance.GameRoot, StringComparison.OrdinalIgnoreCase)) return;

        try { Directory.CreateDirectory(full); } catch { /* 目录不可创建时交由后续操作报错 */ }

        Instance = new LauncherService(full);
        GameRootChanged?.Invoke();
    }

    // 挂 CurseForgeAuthHandler：发往 forgecdn 的请求自动附加 x-api-key（2026-07 起 CDN 强制认证）
    private readonly HttpClient _client = new(new CurseForgeAuthHandler(new HttpClientHandler()));
    private readonly HttpDownloader _downloader;

    /// <summary>整合包在线源注册表（当前仅 Modrinth 常驻可用）。</summary>
    private readonly IModpackSource[] _modpackSources;

    public string GameRoot { get; }

    public event Action<string>? Logged;

    /// <summary>底层 HttpClient（供外联图标/封面等 UI 层复用，已带 MCLCS User-Agent）。</summary>
    public HttpClient ApiClient => _client;

    /// <summary>用内置下载器下载单个文件到本地（更新包等），支持进度回调与取消。</summary>
    public async Task DownloadFileAsync(string url, string destination, IProgress<double>? progress = null, CancellationToken ct = default)
        => await _downloader.DownloadAsync(new DownloadItem(new[] { url }, destination, null, null), progress, ct);

    /// <summary>像素茶艺（PixelMap）地图站客户端（下载页 → 地图）。</summary>
    public PixelmapClient Pixelmap { get; }

    public LauncherService(string gameRoot)
    {
        GameRoot = gameRoot;
        _downloader = new HttpDownloader(_client, 8, this);

        // 规格 2.2：地图站要求 User-Agent 为 Chert/版本号 (Windows; +仓库地址)
        _client.DefaultRequestHeaders.UserAgent.TryParseAdd(
            $"Chert/{GameConstants.LauncherVersion} (Windows; +{GameConstants.GitHubRepoUrl})");

        Pixelmap = new PixelmapClient(_client);

        // 整合包在线源：Modrinth 免 Key 常驻可用；CurseForge 需 API Key（未配置时
        // IsAvailable=false，界面显示原因且不影响 Modrinth）。
        var cfSource = new CurseForgeModpackSource(_client);
        CurseForge = cfSource.Client;
        _modpackSources = new IModpackSource[]
        {
            new ModrinthModpackSource(_client),
            cfSource
        };

        // 把 profile 里的 CurseForge 设置（用户 Key 覆盖 / API Root / 开关）同步到 Core 静态配置
        ApplyCurseForgeSettings();
        ApplyDownloadPreferences();
    }

    /// <summary>
    /// 把 profile 里的下载偏好同步进 Core：镜像源顺序 / 全局限速 / 并发数。
    /// 此前这三项「存了不用」——<c>MirrorPolicy.Preference</c> 全仓零赋值、
    /// 并发数在构造时硬编码 8、限速只在不可达的下载中心页里被设置。
    /// </summary>
    public void ApplyDownloadPreferences()
    {
        try
        {
            var profile = ProfileStore.Load(GameRoot);
            MirrorPolicy.Preference = profile.DownloadSource;
            DownloadSpeedLimiter.SetKilobytesPerSecond(profile.DownloadSpeedLimitKbps);
            _downloader.MaxConcurrency = Math.Max(1, profile.MaxConcurrentDownloads);
        }
        catch
        {
            // 读配置失败不影响启动，按默认处理
        }
    }

    /// <summary>当前可用的整合包在线源。</summary>
    public IReadOnlyList<IModpackSource> ModpackSources => _modpackSources;

    /// <summary>CurseForge API 客户端（搜索 / 详情 / 指纹匹配 / 直链解析）。未配置 Key 时不可用。</summary>
    public CurseForgeClient CurseForge { get; }

    /// <summary>
    /// 重新读取 profile 并同步 CurseForge 配置（设置页保存 Key / API Root / 开关后调用）。
    /// </summary>
    public void ApplyCurseForgeSettings()
    {
        try
        {
            var profile = ProfileStore.Load(GameRoot);
            CurseForgeConfig.Apply(profile.CurseForge);
        }
        catch
        {
            // 读配置失败不影响启动，按未配置处理
        }
    }

    /// <summary>按 Id 取得整合包源（未知 Id 回退到 Modrinth）。</summary>
    public IModpackSource GetModpackSource(string? id) =>
        _modpackSources.FirstOrDefault(s => s.Id == (id ?? "")) ?? _modpackSources[0];

    /// <summary>搜索整合包（当前仅 Modrinth，依 <paramref name="sourceId"/> 选择来源）。</summary>
    public Task<List<ModpackItem>> SearchModpacksAsync(string? keyword, string? gameVersion,
        string? loader, string? sourceId, CancellationToken ct)
        => SearchModpacksAsync(keyword, gameVersion, loader, sourceId, ct, 24, 0);

    /// <summary>带分页的整合包搜索（bug #16：整合包页此前无法翻页）。</summary>
    public async Task<List<ModpackItem>> SearchModpacksAsync(string? keyword, string? gameVersion,
        string? loader, string? sourceId, CancellationToken ct, int limit, int offset)
    {
        var source = GetModpackSource(sourceId);
        if (!source.IsAvailable) return new List<ModpackItem>();
        return await source.SearchAsync(keyword, gameVersion, loader, limit, offset, ct);
    }

    /// <summary>获取整合包详情（含可安装版本列表）。</summary>
    public async Task<ModpackDetail?> GetModpackDetailAsync(string? sourceId, string id, CancellationToken ct)
    {
        var source = GetModpackSource(sourceId);
        if (!source.IsAvailable) return null;
        return await source.GetDetailAsync(id, ct);
    }

    /// <summary>
    /// 安装指定整合包（按 <paramref name="version"/> 直链下载后落地）。
    /// Modrinth .mrpack 支持<paramref name="isolated"/> 隔离目录。
    /// </summary>
    public async Task<ModpackInstallResult?> InstallModpackVersionAsync(
        string? sourceId, ModpackVersion version, bool isolated, string? preferredName,
        IProgress<double>? progress, CancellationToken ct)
    {
        var isCurseForge = string.Equals(sourceId, "curseforge", StringComparison.OrdinalIgnoreCase);

        // CurseForge 的版本条目不带直链（作者可关闭第三方分发），此处按 modId + fileId 现解析
        var url = version.FileUrl;
        if (string.IsNullOrWhiteSpace(url) && isCurseForge)
        {
            if (int.TryParse(version.ProjectId, out var modId) && int.TryParse(version.Id, out var fileId))
                url = await CurseForge.ResolveDownloadUrlAsync(modId, fileId, ct);

            if (string.IsNullOrWhiteSpace(url))
            {
                Log("该整合包未开放第三方分发，请前往 CurseForge 官网手动下载后「从 Zip 导入」。");
                return null;
            }
        }
        if (string.IsNullOrWhiteSpace(url)) return null;

        var tmp = Path.Combine(Path.GetTempPath(),
            Guid.NewGuid().ToString("N") + (isCurseForge ? ".zip" : ".mrpack"));
        try
        {
            await _downloader.DownloadAsync(new DownloadItem(new[] { url }, tmp, version.Sha1), progress, ct);

            var installer = new ModpackInstaller(GameRoot, _client, _downloader, this);
            return isCurseForge
                ? await installer.InstallCurseForgeAsync(tmp, isolated, preferredName, null, ct)
                : await installer.InstallAsync(tmp, isolated, preferredName, null, ct);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 忽略 */ }
        }
    }

    /// <summary>
    /// 从本地归档导入整合包（「从 Zip 导入」降级路径）。
    /// 自动识别 Modrinth <c>.mrpack</c> 与 CurseForge 整合包 zip；无法识别时抛
    /// <see cref="InvalidDataException"/> 并说明缺哪个特征文件。
    /// </summary>
    public async Task<ModpackInstallResult> ImportModpackAsync(string archivePath, bool isolated = false,
        string? preferredName = null,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        var installer = new ModpackInstaller(GameRoot, _client, _downloader, this);
        return await installer.InstallAnyAsync(archivePath, isolated, preferredName, progress, ct);
    }

    /// <summary>
    /// 便捷安装：按项目 Id 取详情并挑选最新（匹配 <paramref name="gameVersion"/> 优先）版本安装。
    /// 默认隔离安装（规格用户决策：独立版本隔离目录）。
    /// </summary>
    public async Task<ModpackInstallResult?> InstallModpackAsync(
        string? sourceId, string projectId, string? gameVersion, string? preferredName,
        IProgress<double>? progress, CancellationToken ct)
    {
        var detail = await GetModpackDetailAsync(sourceId, projectId, ct);
        if (detail is null || detail.Versions.Count == 0) return null;

        var version = detail.Versions.FirstOrDefault(v =>
                          string.IsNullOrEmpty(gameVersion) || string.Equals(v.GameVersion, gameVersion, StringComparison.OrdinalIgnoreCase))
                      ?? detail.Versions[0];

        return await InstallModpackVersionAsync(sourceId, version, isolated: true, preferredName, progress, ct);
    }

    public void Log(string message) => Logged?.Invoke(message);

    // ---- 版本列表 ----

    public async Task<List<string>> GetVanillaVersionsAsync()
    {
        try
        {
            var json = await MirrorPolicy.GetVersionManifestJsonAsync(_client);
            var manifest = System.Text.Json.JsonSerializer.Deserialize<VersionManifest>(json);
            return manifest?.Versions.Select(v => v.Id).ToList() ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    public List<(string Id, string Type)> ListInstalledVersions()
    {
        var result = new List<(string Id, string Type)>();
        var versionsDir = PathEx.VersionsDir(GameRoot);
        if (!Directory.Exists(versionsDir)) return result;

        foreach (var dir in Directory.GetDirectories(versionsDir))
        {
            var id = Path.GetFileName(dir);
            var jsonPath = PathEx.VersionJsonPath(GameRoot, id);
            if (!File.Exists(jsonPath)) continue;
            var type = "";
            try
            {
                var json = File.ReadAllText(jsonPath);
                var v = System.Text.Json.JsonSerializer.Deserialize<VersionJson>(json);
                type = v?.Type ?? "";
            }
            catch { /* 忽略解析错误 */ }
            result.Add((id, type));
        }
        return result;
    }

    // ---- 安装 ----

    public async Task InstallAsync(string installType, string versionId,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        InstallerBase installer = installType.ToLowerInvariant() switch
        {
            "fabric" => new FabricInstaller(GameRoot, _client, _downloader, this),
            "forge" => new ForgeInstaller(GameRoot, _client, _downloader, this),
            "neoforge" => new NeoForgeInstaller(GameRoot, _client, _downloader, this),
            "quilt" => new QuiltInstaller(GameRoot, _client, _downloader, this),
            _ => new VanillaInstaller(GameRoot, _client, _downloader, this)
        };

        switch (installer)
        {
            case VanillaInstaller v: await v.InstallAsync(versionId, progress, ct); break;
            case FabricInstaller f: await f.InstallAsync(versionId, progress, ct); break;
            case ForgeInstaller g: await g.InstallAsync(versionId, progress, ct); break;
            case NeoForgeInstaller n: await n.InstallAsync(versionId, progress, ct); break;
            case QuiltInstaller q: await q.InstallAsync(versionId, progress, ct); break;
        }
    }

    // ---- 版本安装（下载页 → Minecraft 下载）----

    /// <summary>返回完整版本清单条目（含类型 / 发布时间），供下载页 Minecraft 子页列举与分类。</summary>
    public async Task<List<VersionEntry>> GetVanillaVersionsDetailedAsync()
    {
        try { return await FetchVanillaVersionsDetailedAsync(); }
        catch { return new List<VersionEntry>(); }
    }

    /// <summary>
    /// 与 <see cref="GetVanillaVersionsDetailedAsync"/> 相同，但远端失败时抛出异常：
    /// 下载页据此区分「远端不可达」和「关键词无匹配」，并在下次搜索时重试。
    /// </summary>
    public async Task<List<VersionEntry>> FetchVanillaVersionsDetailedAsync(CancellationToken ct = default)
    {
        var json = await MirrorPolicy.GetVersionManifestJsonAsync(_client, ct);
        var manifest = System.Text.Json.JsonSerializer.Deserialize<VersionManifest>(json);
        return manifest?.Versions ?? new List<VersionEntry>();
    }

    /// <summary>
    /// 安装一个 Minecraft 版本（下载页 Minecraft 子页调用）。
    /// <paramref name="loader"/> 为 none / forge / fabric / neoforge / quilt；
    /// fabric 由 <see cref="FabricInstaller"/> 自动配对最新稳定 Fabric API。
    /// 返回安装得到的新版本 Id（原版返回 <paramref name="mcVersion"/>）。
    /// </summary>
    public async Task<string?> InstallVersionAsync(string mcVersion, string loader,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        // 进度适配：各安装器上报 (已完成, 总数)，这里折算成 0-1 的 double。
        // 此前一律传 null —— 装版本时进度条永远不动，用户只能干等一个没有任何反馈的窗口。
        IProgress<(int Done, int Total)>? stageProgress = progress is null
            ? null
            : new Progress<(int Done, int Total)>(p =>
                progress.Report(p.Total <= 0 ? 0 : Math.Clamp((double)p.Done / p.Total, 0, 1)));

        string? id;
        switch (loader.ToLowerInvariant())
        {
            case "fabric":
                id = await new FabricInstaller(GameRoot, _client, _downloader, this).InstallAsync(mcVersion, stageProgress, ct);
                break;
            case "forge":
                id = await new ForgeInstaller(GameRoot, _client, _downloader, this).InstallAsync(mcVersion, stageProgress, ct);
                break;
            case "neoforge":
                id = await new NeoForgeInstaller(GameRoot, _client, _downloader, this).InstallAsync(mcVersion, stageProgress, ct);
                break;
            case "quilt":
                id = await new QuiltInstaller(GameRoot, _client, _downloader, this).InstallAsync(mcVersion, stageProgress, ct);
                break;
            default:
                await new VanillaInstaller(GameRoot, _client, _downloader, this).InstallAsync(mcVersion, stageProgress, ct);
                id = mcVersion;
                break;
        }

        // 安装成功：通知各页面（游戏页快速启动下拉）刷新版本列表，使新下载的版本立即可见。
        if (!string.IsNullOrEmpty(id))
        {
            // issue #5：按全局「新建版本默认隔离」落地隔离状态。
            // 此前原版 / Fabric / Forge / NeoForge / Quilt 安装全程不落隔离状态：
            // 既没有 .mclcs-isolated 标记也没有 profile.json，于是启动走共享根、
            // 而版本设置按 profile 默认 Auto 判定为隔离 —— 两套真值分裂。
            ApplyDefaultIsolation(id);
            try { VersionInstalled?.Invoke(id); } catch { }
            RaiseVersionListChanged();
        }
        return id;
    }

    /// <summary>
    /// 安装 / 导入一个新版本后，按全局「新建版本默认隔离」落地隔离状态（issue #5）。
    /// <para>
    /// 方案甲要求 .mclcs-isolated 标记是隔离的唯一真值，因此全局默认<b>不能</b>只在
    /// 「读取 profile.json 时」生效（那会出现「读出来是 Auto、标记却没有」的分裂），
    /// 而必须在安装完成的这一刻就落到文件系统上。
    /// </para>
    /// </summary>
    private void ApplyDefaultIsolation(string id)
    {
        try
        {
            var mode = ProfileStore.Load(GameRoot).DefaultVersionIsolation;
            // Custom 需要具体目录路径，安装流程里没有可填的上下文 → 退化为自动隔离
            if (mode == IsolationMode.Custom) mode = IsolationMode.Auto;

            var vp = VersionProfileStore.Load(GameRoot, id);
            vp.Isolation = mode;
            // 先落文件系统状态：Auto 建 .mclcs-isolated 并预建子目录，Shared 移除标记
            VersionProfileStore.ApplyIsolation(GameRoot, id, vp);
            // 再写 profile.json，使版本设置页的回显与实际状态一致
            VersionProfileStore.Save(GameRoot, id, vp);
        }
        catch
        {
            // 落状态失败不影响安装结果本身，交由用户在版本设置里手动调整
        }
    }

    // ---- 启动 ----

    /// <summary>
    /// 使用指定认证方式启动游戏。authenticator 为 null 时默认离线。cliOverrides 可覆盖内存/用户名/Java。
    /// <para>
    /// 会叠加「每版本覆盖层」<c>versions/&lt;id&gt;/profile.json</c>（对齐 MCLCS-Linux）：
    /// 每版本 Java / 内存 / 分辨率 / 全屏 / 额外 JVM 参数 / 工作目录 / 绑定账号，未设置则回落全局。
    /// </para>
    /// </summary>
    public async Task<LaunchResult> LaunchAsync(string versionId,
        IAuthenticator? authenticator = null,
        LaunchCliOverrides? cliOverrides = null,
        CancellationToken ct = default,
        bool waitForExit = true)
    {
        var profile = ProfileStore.Load(GameRoot);
        var vp = VersionProfileStore.Load(GameRoot, versionId);
        var java = await ResolveJavaAsync(profile, vp, cliOverrides, versionId, ct);

        // 解析账号优先级：UI 显式选择 > 该版本绑定账号 > 全局「最后使用」
        var account = ResolveAccount(cliOverrides?.AccountId, vp.BoundAccountId);
        AuthSession session;
        if (authenticator is not null)
        {
            var username = cliOverrides?.Username ?? account?.Username ?? profile.DefaultUsername;
            session = await authenticator.AuthenticateAsync(username, ct);
        }
        else if (account is { } bound && !string.IsNullOrWhiteSpace(bound.Uuid)
                 && !string.IsNullOrWhiteSpace(bound.AccessToken))
        {
            // 已保存的账号会话（含每版本绑定）：直接复用，无需重新认证
            session = new AuthSession
            {
                Username = bound.Username,
                Uuid = bound.Uuid,
                AccessToken = bound.AccessToken,
                UserType = bound.AuthType == "microsoft" ? "msa" : bound.AuthType
            };
        }
        else
        {
            var username = cliOverrides?.Username ?? account?.Username ?? profile.DefaultUsername;
            session = await new OfflineAuthenticator().AuthenticateAsync(username, ct);
        }

        // 额外 JVM 参数：全局额外参数在前，每版本追加在后（可被其覆盖语义）
        var extraJvm = new List<string>(profile.ExtraJvmArgs);
        extraJvm.AddRange(vp.ExtraJvmArgs);
        if (cliOverrides?.ExtraJvmArgs is { Count: > 0 } cliJvm) extraJvm.AddRange(cliJvm);

        var options = new LaunchOptions
        {
            Username = session.Username,
            Uuid = session.Uuid,
            AccessToken = session.AccessToken,
            UserType = session.UserType,
            MaxMemoryMb = cliOverrides?.MaxMemoryMb ?? vp.MaxMemoryMb ?? profile.MaxMemoryMb,
            MinMemoryMb = cliOverrides?.MinMemoryMb ?? vp.MinMemoryMb ?? profile.MinMemoryMb,
            ExtraJvmArgs = extraJvm,
            ServerAddress = cliOverrides?.ServerAddress,
            Fullscreen = vp.Fullscreen,
            GameDir = ResolveGameDir(GameRoot, versionId, vp),

        };

        // 分辨率：每版本覆盖优先，否则用全局
        if (vp.ResolutionWidth is > 0 && vp.ResolutionHeight is > 0)
            options.Resolution = (vp.ResolutionWidth.Value, vp.ResolutionHeight.Value);
        else if (profile.ResolutionWidth.HasValue && profile.ResolutionHeight.HasValue)
            options.Resolution = (profile.ResolutionWidth.Value, profile.ResolutionHeight.Value);

        // 记住最后使用的版本
        profile.LastVersionId = versionId;
        ProfileStore.Save(profile);

        System.IProgress<double>? vanillaProgress = new System.Progress<double>(p =>
        {
            var svm = Chert.App.ViewModels.StatusBarViewModel.Current;
            svm.DownloadProgress = Math.Clamp(p, 0, 1) * 100;
            svm.DownloadText = $"补全前置原版：{p:P0}";
        });
        var launchResult = await GameLauncher.LaunchAsync(GameRoot, versionId, java, options, this, vanillaProgress, ct, waitForExit);
        Chert.App.ViewModels.StatusBarViewModel.Current.DownloadProgress = 0;
        return launchResult;
    }

    /// <summary>
    /// 只启动、不等待游戏退出（problem3 多实例）。
    ///
    /// <para>供「启动按钮」类入口使用：它们不消费 <see cref="LaunchResult"/> 的崩溃分析，
    /// 而 <see cref="LaunchResult"/> 的取得要等进程退出 —— 若沿用默认等待，调用方的
    /// <c>AsyncRelayCommand._isRunning</c> 会在**整个游戏运行期间**都为 true，
    /// 启动按钮全程灰着，无法再开第二个实例。</para>
    ///
    /// <para>需要崩溃分析的入口（LaunchCoordinator / 崩溃恢复流程）必须用
    /// <see cref="LaunchAsync(string, IAuthenticator?, LaunchCliOverrides?, CancellationToken, bool)"/>
    /// 的默认 <c>waitForExit: true</c>。</para>
    /// </summary>
    public Task<LaunchResult> LaunchAndDetachAsync(string versionId,
        IAuthenticator? authenticator = null,
        LaunchCliOverrides? cliOverrides = null,
        CancellationToken ct = default)
        => LaunchAsync(versionId, authenticator, cliOverrides, ct, waitForExit: false);

    /// <summary>
    /// 解析该版本的有效工作目录。仅当用户<b>已显式保存过</b>版本设置时才用覆盖层，
    /// 否则沿用 <see cref="VersionIsolation"/> 既有标记行为（返回 null 交给底层判定）。
    /// </summary>
    private static string? ResolveGameDir(string gameRoot, string versionId, VersionProfile vp) =>
        VersionProfileStore.HasProfile(gameRoot, versionId)
            ? VersionProfileStore.EffectiveGameDir(gameRoot, versionId, vp)
            : null;

    /// <summary>
    /// 解析启动应使用的账号：UI 显式选择 &gt; 每版本绑定 &gt; 全局「最后使用」。
    /// 显式选择的账号若已被删除（Id 找不到），静默回落到每版本绑定逻辑。
    /// </summary>
    private AccountEntry? ResolveAccount(string? explicitAccountId, string? boundAccountId)
    {
        if (!string.IsNullOrWhiteSpace(explicitAccountId))
        {
            var picked = AccountStore.Load(GameRoot).FirstOrDefault(a => a.Id == explicitAccountId);
            if (picked is not null) return picked;
        }
        return AccountStore.GetForVersion(GameRoot, boundAccountId);
    }

    /// <summary>
    /// 执行一次崩溃自动修复。所有修复均为非破坏性：
    /// 调大内存仅改启动器配置、切换 Java 仅影响外部 Java、重下库仅重写依赖缓存、
    /// 禁用冲突 Mod 仅重命名为 .disabled（可还原）、安装缺失前置仅向 mods 目录新增文件。
    /// 返回修复是否成功执行。
    /// </summary>
    public async Task<bool> ApplyRepairAsync(CrashRepairPlan plan, CancellationToken ct = default)
    {
        var profile = ProfileStore.Load(GameRoot);

        switch (plan.Strategy)
        {
            case RepairStrategy.IncreaseMemory:
                if (plan.TargetMemoryMb is not null)
                {
                    profile.MaxMemoryMb = plan.TargetMemoryMb.Value;
                    ProfileStore.Save(profile);
                    Log($"自动修复：内存调整至 {plan.TargetMemoryMb.Value}MB");
                    return true;
                }
                return false;

            case RepairStrategy.SwitchJava:
            {
                // 轮换兜底：排除本次导致崩溃的 Java，重启时 ResolveJavaAsync 按优先级落到下一候选。
                // 不再写 profile.JavaPath —— 那是「误定义全局 Java」，会把所有版本锁死在同一个 Java 上，
                // 且 FindBestAsync 每次都挑同一个最高版本，自动修复循环永远切不出去。
                if (!string.IsNullOrWhiteSpace(plan.FailedJavaPath))
                    _javaRotationExcluded.Add(plan.FailedJavaPath);

                var required = plan.RequiredJavaMajor
                    ?? (string.IsNullOrEmpty(plan.VersionId)
                        ? GameConstants.MinimumJavaMajorVersion
                        : JavaDetector.RequiredMajorForVersionId(GameRoot, plan.VersionId));

                var remaining = (await JavaDetector.DetectAsync(new[] { Path.Combine(GameRoot, "runtime") }))
                    .Where(j => !_javaRotationExcluded.Contains(j.JavaExe))
                    .Where(j => required == 8 ? j.MajorVersion == 8 : j.MajorVersion >= required)
                    .ToList();
                if (remaining.Count > 0)
                {
                    Log($"自动修复：排除崩溃的 Java，剩余 {remaining.Count} 个兼容候选，重启时自动轮换");
                    return true;
                }

                // 候选轮换耗尽才下载安装（装到 {GameRoot}/runtime，重启时自然被检测到）
                Log($"兼容 Java 已轮换耗尽，尝试下载安装 Java {required}（{profile.PreferredJavaVendor}）…");
                var java = await EnsureJavaWithUiAsync(required, GameRoot, profile, ct);
                if (java is null)
                {
                    Log($"自动修复失败：无法获取 Java {required}+");
                    return false;
                }
                Log($"自动修复：已安装 {java}，重启时自动选用");
                return true;
            }

            case RepairStrategy.RedownloadLibraries:
                if (string.IsNullOrEmpty(plan.VersionId)) return false;
                var repair = await LibraryRepair.RepairAsync(GameRoot, plan.VersionId, _client, _downloader, this, ct);
                return repair.Success || repair.AllHealthy;

            case RepairStrategy.DisableConflictingMods:
                return ApplyDisableConflictingMods(plan);

            case RepairStrategy.InstallMissingModDependency:
                return await ApplyInstallMissingModsAsync(plan, ct);

            case RepairStrategy.ResetResourcePacks:
            {
                var r = Chert.Core.Resources.ResourcePackRepairer.ResetToVanilla(GameRoot);
                foreach (var a in r.Actions) Log(a);
                if (!r.Success) Log($"资源包/光影回滚失败：{r.Error}");
                return r.Success;
            }

            // §四.2 降级联动
            case RepairStrategy.RevertDowngradeBackup:
            case RepairStrategy.RetryDowngradeOtherMethod:
            case RepairStrategy.InstallOriginalVersion:
                return await ApplyDowngradeRecoveryAsync(plan, ct);

            case RepairStrategy.None:
            default:
                return false;
        }
    }

    /// <summary>禁用冲突 Mod：保留用户选定的一个，其余重命名为 .disabled（不删除）。</summary>
    private bool ApplyDisableConflictingMods(CrashRepairPlan plan)
    {
        bool any = false;
        foreach (var mod in plan.ConflictingMods)
        {
            if (string.IsNullOrEmpty(mod.FilePath)) continue;
            if (string.Equals(mod.FilePath, plan.KeepModFile, StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(mod.FilePath)) continue;
            if (mod.FilePath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) continue;

            var disabled = mod.FilePath + ".disabled";
            try
            {
                if (File.Exists(disabled))
                {
                    // 已存在 .disabled 副本，直接移除启用的那份
                    File.Delete(mod.FilePath);
                }
                else
                {
                    File.Move(mod.FilePath, disabled);
                }
                Log($"禁用冲突 Mod：{Path.GetFileName(mod.FilePath)} → {Path.GetFileName(disabled)}");
                any = true;
            }
            catch (Exception ex)
            {
                Log($"禁用 Mod 失败 {mod.FilePath}：{ex.Message}");
            }
        }
        return any || plan.ConflictingMods.Count > 0;
    }

    /// <summary>自动安装缺失的 Mod 前置依赖（从 Modrinth 下载到 mods 目录）。</summary>
    private async Task<bool> ApplyInstallMissingModsAsync(CrashRepairPlan plan, CancellationToken ct)
    {
        if (plan.MissingModDependencies.Count == 0) return false;

        var loader = DetectLoader(GameRoot, plan.VersionId);
        var gameVersion = ExtractGameVersion(GameRoot, plan.VersionId);
        var client = new ModrinthClient(_client);

        var allOk = true;
        foreach (var id in plan.MissingModDependencies)
        {
            try
            {
                var ok = await InstallModDependencyAsync(client, id, loader, gameVersion, plan.VersionId, ct);
                if (ok) Log($"已安装缺失前置：{id}");
                else { Log($"未找到可安装的缺失前置：{id}"); allOk = false; }
            }
            catch (Exception ex)
            {
                Log($"安装缺失前置失败 {id}：{ex.Message}");
                allOk = false;
            }
        }
        return allOk;
    }

    /// <summary>§四.2 降级联动恢复：回滚备份 / 改用 Amulet 重试 / 安装存档原版本。</summary>
    private async Task<bool> ApplyDowngradeRecoveryAsync(CrashRepairPlan plan, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(plan.SavePath))
        {
            Log("降级联动恢复失败：未指定存档路径。");
            return false;
        }

        switch (plan.Strategy)
        {
            case RepairStrategy.RevertDowngradeBackup:
            {
                if (string.IsNullOrEmpty(plan.BackupPath) || !Directory.Exists(plan.BackupPath))
                {
                    Log("回滚失败：找不到降级备份。");
                    return false;
                }
                var replaced = SaveDowngrader.RestoreBackupAsync(plan.BackupPath, plan.SavePath);
                Log($"已回滚到降级前备份（当前存档另存于 {replaced}）。");
                return true;
            }

            case RepairStrategy.RetryDowngradeOtherMethod:
            {
                if (string.IsNullOrEmpty(plan.BackupPath) || !Directory.Exists(plan.BackupPath))
                {
                    Log("改用其他方式失败：找不到降级备份。");
                    return false;
                }
                // 以当前存档的目标 DataVersion 为基准，先回滚到干净备份，再用 Amulet 重做降级
                var targetDv = SaveDowngrader.GetSaveDataVersion(plan.SavePath);
                var targetVer = DataVersionMap.ToGameVersion(targetDv);
                if (targetVer is null)
                {
                    Log($"改用其他方式失败：目标 DataVersion {targetDv} 不在对照表中。");
                    return false;
                }
                SaveDowngrader.RestoreBackupAsync(plan.BackupPath, plan.SavePath);
                var dp = await SaveDowngrader.DowngradeAsync(plan.SavePath, targetVer, DowngradeMethod.Amulet);
                if (dp.Success) Log($"已用 Amulet 重新降级到 {targetVer}。");
                else Log($"改用 Amulet 降级失败：{dp.ErrorMessage}");
                return dp.Success;
            }

            case RepairStrategy.InstallOriginalVersion:
            {
                if (string.IsNullOrEmpty(plan.VersionId))
                {
                    Log("安装原版本失败：未记录原版本号。");
                    return false;
                }
                try
                {
                    var installType = DetectInstallType(plan.VersionId);
                    Log($"正在安装存档原版本 {plan.VersionId}（{installType}）…");
                    await InstallAsync(installType, plan.VersionId, ct: ct);
                    // 安装后把"最后使用版本"指向原版本，使后续启动用正确版本打开存档
                    var p = ProfileStore.Load(GameRoot);
                    p.LastVersionId = plan.VersionId;
                    ProfileStore.Save(p);
                    Log($"已安装原版本 {plan.VersionId}，将用该版本打开存档。");
                    return true;
                }
                catch (Exception ex)
                {
                    Log($"安装原版本失败：{ex.Message}（可手动在「安装新版本」中安装 {plan.VersionId}）");
                    return false;
                }
            }

            default:
                return false;
        }
    }

    /// <summary>由版本 id 前缀推断安装类型（vanilla / fabric / forge / quilt / neoforge）。</summary>
    private static string DetectInstallType(string versionId)
    {
        var v = versionId.ToLowerInvariant();
        if (v.StartsWith("neoforge")) return "neoforge";
        if (v.StartsWith("fabric")) return "fabric";
        if (v.StartsWith("forge")) return "forge";
        if (v.StartsWith("quilt")) return "quilt";
        return "vanilla";
    }

    private async Task<bool> InstallModDependencyAsync(ModrinthClient client, string modId,
        LoaderType loader, string? gameVersion, string? versionId, CancellationToken ct)
    {
        var search = await client.SearchAsync(modId, gameVersion, loader, ModrinthProjectType.Mod, limit: 5, ct: ct);
        var hit = search.Hits.FirstOrDefault(h => string.Equals(h.Slug, modId, StringComparison.OrdinalIgnoreCase))
                  ?? search.Hits.FirstOrDefault();
        if (hit is null) return false;

        var versions = await client.GetVersionsAsync(hit.ProjectId, ct);
        var ver = versions.FirstOrDefault(v =>
                        (gameVersion is null || v.GameVersions.Contains(gameVersion))
                        && (loader == LoaderType.Any || v.Loaders.Contains(ModrinthClient.LoaderString(loader), StringComparer.OrdinalIgnoreCase)))
                  ?? versions.FirstOrDefault();
        if (ver is null) return false;

        var file = client.SelectBestFile(ver, gameVersion, loader);
        if (file is null) return false;

        // ★ issue #5-②：前置必须装进**该版本实际工作目录**的 mods ——
        //   隔离版装进共享 mods 等于装错地方，游戏照样加载不到。
        //   WatchDirFor 与启动时的 --gameDir 同源（隔离 → versions/<id>/，共享 → gameRoot）。
        var modsDir = PathEx.ModsDir(Chert.Core.Toolbox.FileChangeDetector.WatchDirFor(GameRoot, versionId ?? ""));
        Directory.CreateDirectory(modsDir);
        var dest = Path.Combine(modsDir, file.FileName);
        await _downloader.DownloadAsync(new DownloadItem(new[] { file.Url }, dest, file.Hashes.Sha1), null, ct);
        return true;
    }

    /// <summary>从版本合并结果推断加载器类型。</summary>
    private static LoaderType DetectLoader(string gameRoot, string? versionId)
    {
        if (string.IsNullOrEmpty(versionId)) return LoaderType.Any;
        try
        {
            var merged = VersionMerger.Merge(gameRoot, versionId);
            var mc = merged.MainClass ?? "";
            if (mc.Contains("fabricmc", StringComparison.OrdinalIgnoreCase)) return LoaderType.Fabric;
            if (mc.Contains("neoforge", StringComparison.OrdinalIgnoreCase)) return LoaderType.NeoForge;
            if (mc.Contains("forge", StringComparison.OrdinalIgnoreCase)) return LoaderType.Forge;
            if (mc.Contains("quilt", StringComparison.OrdinalIgnoreCase)) return LoaderType.Quilt;
        }
        catch { /* 忽略 */ }
        return LoaderType.Any;
    }

    /// <summary>从版本 id（如 fabric-1.20.1）中提取 Minecraft 游戏版本号。</summary>
    private static string? ExtractGameVersion(string gameRoot, string? versionId)
    {
        if (string.IsNullOrEmpty(versionId)) return null;
        var m = Regex.Match(versionId, @"\d+\.\d+(?:\.\d+)?");
        return m.Success ? m.Value : null;
    }

    /// <summary>
    /// 解析启动该版本应使用的 Java：
    /// 1. CLI 参数 / 每版本覆盖是「本次启动或该版本的明确决定」，保持强制语义；
    /// 2. 全局设置页的 <see cref="LauncherProfile.JavaPath"/> 只是 <b>Java 轮换优先级首选</b>，
    ///    不是全局 Java：把它提到候选首位，兼容该版本需求才优先使用，不兼容则自动落下一位；
    /// 3. 其余按 version.json 的 javaVersion 挑「满足且尽可能低」，原有挑包逻辑完全不动；
    /// 4. 崩溃轮换中已证实会崩的 Java 从候选里剔除，重启时自然落到下一个；
    /// 5. 本地没有满足要求的才询问并下载安装；安装失败/取消不静默用不兼容 Java 启动。
    /// </summary>
    private async Task<JavaInfo> ResolveJavaAsync(LauncherProfile profile, VersionProfile vp,
        LaunchCliOverrides? cliOverrides, string versionId, CancellationToken ct)
    {
        var required = JavaDetector.RequiredMajorForVersionId(GameRoot, versionId);

        // ① 强制层：CLI > 每版本覆盖。针对单次启动 / 单个版本，仍完全尊重用户决定。
        var forcedPath = cliOverrides?.JavaPath ?? vp.JavaPath;
        if (!string.IsNullOrEmpty(forcedPath) && File.Exists(forcedPath))
        {
            var (major, raw) = await JavaDetector.QueryVersionAsync(forcedPath);
            if (major > 0)
                return new JavaInfo { JavaExe = forcedPath, MajorVersion = major, RawVersion = raw };

            ToastService.Show("Java 路径已失效",
                $"指定的 Java 无法执行：{forcedPath}\n已改用自动挑选的 Java，请更新该路径。",
                ToastKind.Warning);
        }

        // ② 候选清单：本机检测 + 自定义目录 runtime；剔除本轮崩溃轮换已排除的 Java。
        var detected = (await JavaDetector.DetectAsync(new[] { Path.Combine(GameRoot, "runtime") }))
            .Where(j => !_javaRotationExcluded.Contains(j.JavaExe)).ToList();

        // ③ 设置页 Java = 轮换优先级（不是全局强制）：有效且兼容才优先，否则交给按 JSON 挑包。
        var preferred = profile.JavaPath;
        JavaInfo? preferredPick = null;
        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred)
            && !_javaRotationExcluded.Contains(preferred))
        {
            var p = detected.FirstOrDefault(j =>
                string.Equals(j.JavaExe, preferred, StringComparison.OrdinalIgnoreCase));
            if (p is null)
            {
                var (pMajor, pRaw) = await JavaDetector.QueryVersionAsync(preferred);
                if (pMajor > 0)
                {
                    p = new JavaInfo { JavaExe = preferred, MajorVersion = pMajor, RawVersion = pRaw };
                    detected.Insert(0, p);   // 提到候选首位 = 提升轮换优先级
                }
            }
            if (p is not null)
            {
                bool compatible = required == 8 ? p.MajorVersion == 8 : p.MajorVersion >= required;
                if (compatible)
                    preferredPick = p;
                else
                    ToastService.Show("首选 Java 版本不兼容",
                        $"该版本需要 Java {required}，设置页首选为 Java {p.MajorVersion}。已自动改用兼容的 Java。",
                        ToastKind.Warning);
            }
        }
        else if (!string.IsNullOrWhiteSpace(preferred) && !File.Exists(preferred))
        {
            ToastService.Show("Java 路径已失效",
                $"设置页首选的 Java 不存在：{preferred}\n已按版本自动挑选 Java。", ToastKind.Warning);
        }

        // ④ 首选兼容则优先使用；否则沿用原有按 version.json 的挑包逻辑，规则完全不动。
        if (preferredPick is not null) return preferredPick;

        var satisfying = (required == 8
                ? detected.Where(j => j.MajorVersion == 8)
                : detected.Where(j => j.MajorVersion >= required))
            .OrderBy(j => j.MajorVersion).ToList();
        if (satisfying.Count > 0) return satisfying[0];

        // ⑤ 本地没有满足要求的 Java：询问后下载安装该版本所需主版本
        var java = await EnsureJavaWithUiAsync(required, GameRoot, profile, ct);
        if (java is not null) return java;

        // 精确需求（如 Java 8）自动安装失败时，绝不兜底更高版本（否则会静默崩溃）；直接报错提示手动安装
        if (required == 8)
            throw new InvalidOperationException("未找到 Java 8，自动安装失败，请手动安装 Java 8 后重试。");

        var fallback = detected.Count > 0 ? detected.OrderByDescending(j => j.MajorVersion).First() : null;
        if (fallback is null)
            throw new InvalidOperationException($"未找到 Java {required}+，且自动安装失败，请手动安装 Java {required} 后重试。");

        // 兜底使用不满足要求的 Java 时明确告知：拿 Java 8 启动 1.21 会当场崩，不能无声无息
        ToastService.Show("Java 版本不足",
            $"未找到 Java {required}+，已改用 Java {fallback.MajorVersion} 启动，可能无法进入游戏。",
            ToastKind.Warning);
        return fallback;
    }

    /// <summary>
    /// 自动下载 Java 前的确认（约 180MB）。无 UI 场景（CLI / 测试，Dispatcher 不可用）直接放行。
    /// 此前点「启动」后就默默开始下载，用户并不知道流量花在哪、也无法拒绝。
    /// </summary>
    private static bool ConfirmJavaDownload(int required)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return true;
        try
        {
            return app.Dispatcher.Invoke(() => System.Windows.MessageBox.Show(
                $"本机没有 Java {required}+，是否立即自动下载并安装 Java {required}（约 180 MB）？\n\n"
                + "选择「否」将取消本次启动，你也可以在「设置 → Java」手动指定已有的 Java。",
                "需要安装 Java",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 解析可用 Java；本地缺失时自动安装（Temurin / Oracle），并在右下角 Toast 提示、
    /// 可选地将其作为一条「Java 自动安装」任务显示于下载队列（实时进度）。
    /// 仅当 UI 层 Chert.App.ViewModels.DownloadPageViewModel.Current 已就绪时才入队，否则仅弹 Toast。
    /// </summary>
    private async Task<JavaInfo?> EnsureJavaWithUiAsync(int required, string gameRoot, LauncherProfile profile, CancellationToken ct)
    {
        // ★ issue #5-②：补 extraDirs —— 自定义游戏目录的 runtime 要一起查，
        //   否则已装好的 Java 被误判缺失，反复自动安装。
        var existing = await JavaDetector.FindBestAsync(required, required == 8,
            new[] { Path.Combine(gameRoot, "runtime") });
        // 崩溃轮换中已排除的 Java 不能再被当作「本地已有」直接返回，否则会切回刚崩的那个
        if (existing is not null && !_javaRotationExcluded.Contains(existing.JavaExe)) return existing;

        if (!ConfirmJavaDownload(required))
            throw new InvalidOperationException("已取消 Java 自动安装，启动中止。请在「设置 → Java」手动指定 Java 后重试。");

        // required=8 时「未找到 Java 8+」的措辞会让装着 17/21 的用户一头雾水：
        // 老版本 MC 必须精确匹配 Java 8，这里把需求说清楚。
        var need = required == 8 ? "Java 8（该版本必须精确使用 Java 8）" : $"Java {required}+";
        ToastService.Show("正在自动安装 Java",
            $"未找到 {need}，启动器正在自动下载并安装运行环境（Temurin / Oracle）。", ToastKind.Info);

        Chert.App.ViewModels.DownloadQueueItem? item = null;
        CancellationTokenSource? cts = null;
        var dlVm = Chert.App.ViewModels.DownloadPageViewModel.Current;
        if (dlVm is not null)
        {
            cts = new CancellationTokenSource();
            item = new Chert.App.ViewModels.DownloadQueueItem
            {
                Title = $"Java {required}（自动安装）",
                Summary = "启动器自动安装运行环境",
                Kind = "java",
                Status = "安装中"
            };
            item.Cts = cts;
            dlVm.Queue.Add(item);
        }

        IProgress<double>? progress = item is null ? null : new Progress<double>(p =>
        {
            item!.Progress = p * 100;
            Chert.App.ViewModels.StatusBarViewModel.Current.DownloadProgress = p * 100;
            Chert.App.ViewModels.StatusBarViewModel.Current.DownloadText = $"安装 Java {required}：{p:P0}";
        });

        CancellationTokenSource? linkedCts = null;
        var effectiveCt = cts is null ? ct : (linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token)).Token;

        JavaInfo? java;
        try
        {
            java = await JavaInstaller.EnsureJavaAsync(required, gameRoot, _downloader, profile.PreferredJavaVendor, progress, this, effectiveCt);
        }
        finally
        {
            linkedCts?.Dispose();
        }

        if (effectiveCt.IsCancellationRequested)
        {
            if (item is not null && item.Status != "已取消") item.Status = "已取消";
            return null;
        }

        if (java is null)
        {
            if (item is not null) item.Status = "失败";
            ToastService.Show("Java 自动安装失败",
                $"无法自动安装 Java {required}+，请手动安装后重试。", ToastKind.Error, seconds: 8);
            return null;
        }

        if (item is not null)
        {
            item.Status = "已完成";
            item.Progress = 100;
            // 自动安装任务非用户手动队列，完成后延迟自动移除，避免一直留在队列里
            _ = System.Threading.Tasks.Task.Delay(System.TimeSpan.FromSeconds(5)).ContinueWith(_ =>
            {
                var app = System.Windows.Application.Current;
                if (app is not null) app.Dispatcher.Invoke(() => dlVm.Queue.Remove(item));
                else dlVm.Queue.Remove(item);
            }, System.Threading.CancellationToken.None);
        }
        Chert.App.ViewModels.StatusBarViewModel.Current.DownloadProgress = 0;
        Chert.App.ViewModels.StatusBarViewModel.Current.DownloadText = "Java 安装完成";
        ToastService.Show("Java 安装完成",
            $"已安装 Java {java.MajorVersion}（{java.RawVersion}）。", ToastKind.Success);
        return java;
    }

    // ---- 下载中心（Modrinth）----

    public async Task<List<ModrinthHit>> SearchModsAsync(string query, string? gameVersion, LoaderType loader, ModrinthProjectType type)
    {
        var client = new ModrinthClient(_client);
        var result = await client.SearchAsync(query, gameVersion, loader, type);
        return result.Hits;
    }

    /// <summary>
    /// 分页搜索 Modrinth 项目（bug #16：mod / 光影 / 资源包此前一次性只取前 25 条且无法翻页）。
    /// 返回本页条目与远端总命中数，供 UI 计算总页数。
    /// </summary>
    public async Task<(List<ModrinthHit> Hits, int TotalHits)> SearchModsPagedAsync(
        string? query, string? gameVersion, LoaderType loader, ModrinthProjectType type,
        int limit, int offset, CancellationToken ct = default)
    {
        var client = new ModrinthClient(_client);
        var result = await client.SearchAsync(query, gameVersion, loader, type, limit, offset, null, ct);
        return (result.Hits, result.TotalHits);
    }

    public async Task<bool> DownloadModAsync(string projectId, string targetDir, string? gameVersion, LoaderType loader)
    {
        var client = new ModrinthClient(_client);
        var versions = await client.GetVersionsAsync(projectId);
        var ver = versions.FirstOrDefault(v =>
                        (string.IsNullOrEmpty(gameVersion) || v.GameVersions.Contains(gameVersion))
                        && (loader == LoaderType.Any || v.Loaders.Contains(ModrinthClient.LoaderString(loader), StringComparer.OrdinalIgnoreCase)))
                  ?? versions.FirstOrDefault();
        if (ver is null) return false;

        var file = client.SelectBestFile(ver, gameVersion, loader);
        if (file is null) return false;

        Directory.CreateDirectory(targetDir);
        var dest = Path.Combine(targetDir, file.FileName);
        await _downloader.DownloadAsync(new DownloadItem(new[] { file.Url }, dest, file.Hashes.Sha1), null, CancellationToken.None);
        return true;
    }

    /// <summary>
    /// bug #14：拉取项目版本列表（含每个版本的最佳文件直链），供 mod / 光影 / 资源包详情页选择版本。
    /// 按当前筛选的游戏版本与加载器挑文件；无可用文件的版本会被跳过。
    /// </summary>
    public async Task<List<ProjectVersionChoice>> GetProjectVersionChoicesAsync(
        string projectId, string? gameVersion, LoaderType loader, CancellationToken ct = default)
    {
        var client = new ModrinthClient(_client);
        var versions = await client.GetVersionsAsync(projectId, ct);
        var list = new List<ProjectVersionChoice>();
        foreach (var v in versions)
        {
            var file = client.SelectBestFile(v, gameVersion, loader);
            if (file is null) continue;
            list.Add(new ProjectVersionChoice
            {
                Id = v.Id,
                Name = v.Name,
                VersionNumber = v.VersionNumber,
                GameVersionSummary = v.GameVersions.Count > 0 ? string.Join(", ", v.GameVersions.Take(4)) : "-",
                LoaderSummary = v.Loaders.Count > 0 ? string.Join(", ", v.Loaders) : "-",
                FileUrl = file.Url,
                FileName = file.FileName,
                FileSha1 = file.Hashes.Sha1
            });
        }
        return list;
    }

    /// <summary>
    /// bug #14：按指定文件直链下载（详情页选择了具体版本时使用）。
    /// 与 <see cref="DownloadModAsync"/> 的区别是不再自动挑版本，用户选哪个就装哪个。
    /// </summary>
    public async Task<bool> DownloadModFileAsync(string fileUrl, string fileName, string? sha1,
        string targetDir, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(targetDir);
        var dest = Path.Combine(targetDir, fileName);
        await _downloader.DownloadAsync(new DownloadItem(new[] { fileUrl }, dest, sha1), progress, ct);
        return true;
    }

    /// <summary>
    /// 外链文件名解析：目标地址看似没有文件名（如 /download、签名直链）时用一次轻量请求问服务器。
    /// 先发 HEAD；服务器不支持 HEAD（405/403/501）再退化 Range GET，只读响应头不拉正文。
    /// 从 Content-Disposition（filename* 优先）或重定向后的最终 URL 提取文件名；解析不出返回 null。
    /// </summary>
    public async Task<string?> ResolveExternalFileNameAsync(string url, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var headResp = await _client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, token);
            if (headResp.IsSuccessStatusCode) return ExtractSuggestedFileName(headResp);
            if (headResp.StatusCode is not (System.Net.HttpStatusCode.MethodNotAllowed
                    or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotImplemented))
                return ExtractSuggestedFileName(headResp);

            using var get = new HttpRequestMessage(HttpMethod.Get, url);
            get.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var getResp = await _client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, token);
            return ExtractSuggestedFileName(getResp);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    /// <summary>从响应头 Content-Disposition 或最终 URL 末段提取建议文件名（未清洗，调用方须校验）。</summary>
    private static string? ExtractSuggestedFileName(HttpResponseMessage resp)
    {
        var cd = resp.Content.Headers.ContentDisposition;
        var raw = cd?.FileNameStar ?? cd?.FileName;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var leaf = raw.Trim().Trim('"').Replace('\\', '/');
            var slash = leaf.LastIndexOf('/');
            if (slash >= 0) leaf = leaf[(slash + 1)..];
            try { leaf = Uri.UnescapeDataString(leaf); } catch { /* 保留原样 */ }
            if (leaf.Length > 0) return leaf;
        }

        var finalUri = resp.RequestMessage?.RequestUri;
        if (finalUri is null) return null;
        try
        {
            var seg = Uri.UnescapeDataString(Path.GetFileName(finalUri.AbsolutePath));
            return string.IsNullOrWhiteSpace(seg) ? null : seg;
        }
        catch { return null; }
    }

    /// <summary>带进度与取消的 Mod 下载（供下载队列使用）。</summary>
    public async Task<bool> DownloadModAsync(string projectId, string targetDir, string? gameVersion,
        LoaderType loader, IProgress<double>? progress, CancellationToken ct)
    {
        var client = new ModrinthClient(_client);
        var versions = await client.GetVersionsAsync(projectId);
        var ver = versions.FirstOrDefault(v =>
                        (string.IsNullOrEmpty(gameVersion) || v.GameVersions.Contains(gameVersion))
                        && (loader == LoaderType.Any || v.Loaders.Contains(ModrinthClient.LoaderString(loader), StringComparer.OrdinalIgnoreCase)))
                  ?? versions.FirstOrDefault();
        if (ver is null) return false;

        var file = client.SelectBestFile(ver, gameVersion, loader);
        if (file is null) return false;

        Directory.CreateDirectory(targetDir);
        var dest = Path.Combine(targetDir, file.FileName);
        await _downloader.DownloadAsync(new DownloadItem(new[] { file.Url }, dest, file.Hashes.Sha1), progress, ct);
        return true;
    }

    // ---- 下载页：地图（像素茶艺）----

    /// <summary>下载并安装地图：先取详情直链，下载压缩包，再用 MapInstaller 解压进 saves。</summary>
    public async Task<bool> DownloadMapAsync(string slug, IProgress<double>? progress, CancellationToken ct)
    {
        var detail = await Pixelmap.GetDetailAsync(slug, ct);
        if (detail is null || !detail.CanDownload) return false;

        var item = PixelmapClient.ToDownloadItem(detail, GameRoot);
        if (item is null) return false;

        await _downloader.DownloadAsync(item, progress, ct);
        var result = MapInstaller.Install(item.Destination, GameRoot);
        return result.Ok;
    }

    /// <summary>
    /// 下载地图的附加资源（资源包 / 光影）并智能分发到 resourcepacks / shaderpacks。
    /// 详情不含附加资源直链时返回 null。
    /// </summary>
    public async Task<ExtraResourceInstallResult?> DownloadMapExtraAsync(
        PixelMapDetail detail, IProgress<double>? progress, CancellationToken ct)
    {
        var item = PixelmapClient.ToExtraDownloadItem(detail, GameRoot);
        if (item is null) return null;

        await _downloader.DownloadAsync(item, progress, ct);
        return ExtraResourceInstaller.Install(item.Destination, GameRoot, detail.Title);
    }

    // ---- 下载页：整合包（Modrinth .mrpack）----
    // 安装入口见 InstallModpackAsync / InstallModpackVersionAsync（源无关、支持隔离安装）。
}

/// <summary>CLI 传入的启动参数覆盖（不持久化）。</summary>
public class LaunchCliOverrides
{
    public string? Username { get; set; }
    public int? MaxMemoryMb { get; set; }
    public int? MinMemoryMb { get; set; }
    public string? JavaPath { get; set; }
    public List<string>? ExtraJvmArgs { get; set; }
    /// <summary>
    /// 显式指定使用的账号 Id（用户在游戏页下拉里手动选择时传入）。
    /// 优先级高于「每版本绑定账号」与「全局最后使用」；为空时回落到每版本绑定逻辑。
    /// </summary>
    public string? AccountId { get; set; }
    /// <summary>直接连入服务器地址（host:port），启动后跳过主菜单自动加入。</summary>
    public string? ServerAddress { get; set; }
}
