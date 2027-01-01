using System.Net;
using System.Net.Sockets;
using Chert.Core.Toolbox;
using Chert.Core.Utils;
using Rlrs.Protocol;

namespace Chert.Core.Services.Protocol;

/// <summary>Chert 侧 RLRS-Protocol + Pumice 宿主的启动选项。</summary>
public sealed class ProtocolHostOptions
{
    /// <summary>本机 device_id（UUID v4）；留空时自动生成并持久化。</summary>
    public string? DeviceId { get; set; }
    /// <summary>/rlrs WebSocket 控制面端口；0 表示自动分配空闲端口。</summary>
    public int ControlPort { get; set; }
    /// <summary>pumice-daemon loopback 控制面端口。</summary>
    public int PumiceHttpPort { get; set; } = 47626;
    /// <summary>是否向 pumice-daemon 注册 rlrs.chert。</summary>
    public bool RegisterPumice { get; set; } = true;
    /// <summary>是否启用 UDP 47624 能力发现广播。</summary>
    public bool StartDiscovery { get; set; } = true;
    /// <summary>无界面/自动化模式下是否自动同意 L1/L2 请求（默认拒绝）。</summary>
    public bool AutoConsent { get; set; }
    /// <summary>状态与信任名单持久化目录。</summary>
    public string? StateDirectory { get; set; }
    /// <summary>整合包安装目标游戏目录；留空取 GameConstants.DefaultGameRoot。</summary>
    public string? GameRoot { get; set; }
    /// <summary>自定义用户授权回调（由 GUI 层注入弹窗，优先于内置 Headless 拒绝）。</summary>
    public IUserConsent? Consent { get; set; }
}

/// <summary>
/// Chert 的 RLRS-Protocol 控制面宿主（v1.0.0）。
/// <para>
/// 声明 registry/capabilities.json 中 provider=rlrs.chert 的能力（chert.installModpack L1、
/// stratic.notifyChange L0），经 RlrsServer 提供 /rlrs 控制面，通过 PumiceBridge 把
/// rlrs.chert 注册到 pumice-daemon，并用 DiscoveryBeacon 广播 UDP 47624 能力。
/// 权限分级（L0/L1/L2）由 SDK 的 RequestAuthorizer + TrustPolicy + IUserConsent 执行。
/// </para>
/// </summary>
public sealed class ProtocolHost : IAsyncDisposable, IDisposable
{
    private readonly ProtocolHostOptions _options;
    private readonly string _stateDir;
    private readonly string _gameRoot;
    private readonly string _deviceId;
    private readonly Endpoint _self;
    private readonly string[] _capabilities;
    private readonly DefaultTokenAuthority _tokens;
    private readonly TrustPolicy _trust;
    private readonly RequestAuthorizer _authorizer;
    private readonly PumiceBridge _bridge;
    private readonly ProtocolActions _actions;
    private readonly object _trustGate = new();
    private readonly HashSet<string> _trustedEntries = new(StringComparer.OrdinalIgnoreCase);
    private RlrsServer? _server;
    private DiscoveryBeacon? _beacon;
    private bool _registered;
    private bool _disposed;

    /// <summary>当前进程中运行中的宿主；供 Chert 主叫侧复用发现面目录定位 rlrs.cobble。</summary>
    public static ProtocolHost? Active { get; private set; }

    /// <summary>能力清单直接取自 SDK 内嵌的权威能力注册表，避免与 SPEC 漂移。</summary>
    public static string[] DeclaredCapabilities()
        => CapabilityRegistry.Default.GetDeclaredCapabilities(AppIds.Chert).ToArray();

    /// <summary>逐行判定自测是否存在失败项，避免 "0 FAIL" 汇总行被误判为失败。</summary>
    public static bool HasTestFailure(string report)
        => report.Split('\n').Any(l => l.TrimEnd('\r').StartsWith("FAIL ", StringComparison.Ordinal));

    public Endpoint Self => _self;
    public string DeviceId => _deviceId;
    public string StateDirectory => _stateDir;
    public string GameRoot => _gameRoot;
    public ProtocolHostOptions Options => _options;
    public int Port => _server?.Port ?? 0;
    public string ControlUrl => _server?.ControlUrl ?? "";
    public IReadOnlyList<string> Capabilities => _capabilities;
    public DefaultTokenAuthority Tokens => _tokens;
    public TrustPolicy TrustPolicy => _trust;
    public PeerDirectory Directory => _server?.Directory ?? new PeerDirectory();
    public bool PumiceRegistered => _registered;
    public bool DiscoveryActive => _beacon is not null;
    public RlrsServer? Server => _server;

    public event Func<ProtocolMessage, Task>? EventReceived;
    public event Action<ProtocolMessage>? NotifyChangeReceived;
    public event Action<string>? Log;

    public ProtocolHost(ProtocolHostOptions? options = null)
    {
        _options = options ?? new ProtocolHostOptions();
        _stateDir = _options.StateDirectory ?? ProtocolState.DefaultDirectory;
        _gameRoot = _options.GameRoot ?? GameConstants.DefaultGameRoot;
        System.IO.Directory.CreateDirectory(_stateDir);
        _deviceId = ProtocolState.LoadOrCreateDeviceId(_options.DeviceId, _stateDir);
        _self = new Endpoint(AppIds.Chert, _deviceId, Guid.NewGuid().ToString("D"));
        _capabilities = DeclaredCapabilities();
        _tokens = new DefaultTokenAuthority(ProtocolState.LoadOrCreateTokenKey(_stateDir));
        _trust = new TrustPolicy(_options.Consent ?? new HeadlessConsent(_options.AutoConsent));
        _authorizer = new RequestAuthorizer(_tokens, _trust);
        _bridge = new PumiceBridge($"http://127.0.0.1:{_options.PumiceHttpPort}");
        _actions = new ProtocolActions(this);

        LoadTrust();
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _server = new RlrsServer(_self, _capabilities, _authorizer,
            options: new RlrsServerOptions { Port = _options.ControlPort });
        _server.RequestReceived += HandleRequestAsync;
        _server.EventReceived += m =>
        {
            EventReceived?.Invoke(m);
            return Task.CompletedTask;
        };
        await _server.StartAsync(ct).ConfigureAwait(false);

        if (_options.StartDiscovery) TryStartDiscovery();
        if (_options.RegisterPumice) TryRegisterPumice();
        Active = this;

        LogInfo($"Protocol 宿主启动：{ControlUrl} device={_deviceId} caps=[{string.Join(",", _capabilities)}] " +
                $"pumice={_registered} discovery={DiscoveryActive}");
    }

    public async Task StopAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(Active, this)) Active = null;
        if (_registered)
        {
            try { await _bridge.UnregisterServiceAsync(AppIds.Chert, "chert.exe").ConfigureAwait(false); }
            catch { /* daemon 可能已退出 */ }
            _registered = false;
        }
        try { _beacon?.Dispose(); } catch { }
        _beacon = null;
        if (_server is not null) await _server.StopAsync().ConfigureAwait(false);
        _bridge.Dispose();
        LogInfo("Protocol 宿主已停止");
    }

    public ValueTask DisposeAsync() => new(StopAsync());
    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    /// <summary>把调用方加入本机信任名单并持久化（L1/L2 前置条件）。</summary>
    public void Trust(string appId, string deviceId)
    {
        ProtocolState.Trust(appId, deviceId, _stateDir);
        string entry = $"{deviceId}|{appId}";
        _trust.Trust(appId, deviceId);
        lock (_trustGate) _trustedEntries.Add(entry);
    }

    public void Untrust(string appId, string deviceId)
    {
        ProtocolState.Untrust(appId, deviceId, _stateDir);
        string entry = $"{deviceId}|{appId}";
        _trust.Untrust(appId, deviceId);
        lock (_trustGate) _trustedEntries.Remove(entry);
    }

    /// <summary>签发 L1/L2 访问令牌；Lithic 签名器接入生态前的过渡入口。</summary>
    public string IssueToken(string callerAppId, string deviceId, IEnumerable<string> capabilities,
        AccessLevel level, TimeSpan? ttl = null)
        => _tokens.IssueToken(new AuthToken(
            callerAppId, deviceId, capabilities.ToList(), level,
            DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromMinutes(10)).ToUnixTimeSeconds(),
            Guid.NewGuid().ToString("N")));

    /// <summary>向当前所有在线控制面会话广播事件（如 stratic.notifyChange 触发的 status.changed）。</summary>
    public async Task PublishEventAsync(string action, object parameters)
    {
        if (_server is null) return;
        var msg = ProtocolMessage.Event(_self, action, parameters);
        foreach (var s in _server.Sessions)
        {
            if (!s.IsOpen) continue;
            try { await s.SendAsync(msg).ConfigureAwait(false); } catch { }
        }
    }

    internal void RaiseNotifyChange(ProtocolMessage msg) => NotifyChangeReceived?.Invoke(msg);
    internal void LogInfo(string message)
    {
        Log?.Invoke(message);
        try { LogManager.Append(_gameRoot, "[RLRS-Protocol] " + message); } catch { }
    }
    internal void LogError(string message, Exception? ex = null)
    {
        string line = ex is null ? message : $"{message}：{ex.Message}";
        Log?.Invoke("ERROR " + line);
        try { LogManager.Append(_gameRoot, "[RLRS-Protocol] ERROR " + line); } catch { }
    }

    private async Task<(string Status, object? Result, ProtocolError? Error)> HandleRequestAsync(
        ProtocolMessage msg, ServerSession session)
    {
        LogInfo($"请求 action={msg.Action} from={msg.From?.AppId}");
        try
        {
            var (status, result, error) = await _actions.HandleAsync(msg).ConfigureAwait(false);
            if (error is not null) LogError($"请求失败 action={msg.Action} {error.Code}: {error.Message}");
            return (status, result, error);
        }
        catch (Exception ex)
        {
            LogError($"请求异常 action={msg.Action}", ex);
            return (ResponseStatuses.Error, null, new ProtocolError(ErrorCodes.Busy, ex.Message));
        }
    }

    private void TryStartDiscovery()
    {
        try
        {
            string ip = "127.0.0.1";
            foreach (var addr in Dns.GetHostAddresses(Dns.GetHostName()))
                if (addr.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr))
                {
                    ip = addr.ToString();
                    break;
                }
            _beacon = new DiscoveryBeacon(_self, ip, Port, _capabilities, _server!.Directory,
                appVersion: GameConstants.LauncherVersion, trustRequired: true,
                link: new LinkCapability(false, true));
            _beacon.Start();
        }
        catch (Exception ex)
        {
            // UDP 47624 可能被 LanPeerProtocol 占用：降级为仅 Pumice / 直连控制面
            LogError("UDP 47624 发现面不可用，已降级", ex);
        }
    }

    private void TryRegisterPumice()
    {
        try
        {
            var resp = _bridge.RegisterControlServiceAsync(AppIds.Chert, Port, "chert.exe")
                .GetAwaiter().GetResult();
            _registered = true;
            LogInfo($"已注册 rlrs.chert -> {Port} 到 pumice-daemon:{_options.PumiceHttpPort} ({resp})");
        }
        catch (Exception ex)
        {
            // pumice-daemon 未启动时不影响本机 /rlrs 服务
            LogError($"pumice-daemon 未就绪，跳过 rlrs.chert 注册", ex);
        }
    }

    private void LoadTrust()
    {
        foreach (string entry in ProtocolState.LoadTrustedEntries(_stateDir))
        {
            var parts = entry.Split('|');
            if (parts.Length != 2) continue;
            _trustedEntries.Add(entry);
            _trust.Trust(parts[1], parts[0]);
        }
    }

    /// <summary>默认 headless 授权策略：一律拒绝；GUI 启动时由 ChertConsent 注入弹窗实现。</summary>
    private sealed class HeadlessConsent(bool auto) : IUserConsent
    {
        public Task<bool> AuthorizeAsync(Endpoint caller, string action, AccessLevel level, CancellationToken ct)
            => Task.FromResult(auto);
    }
}
