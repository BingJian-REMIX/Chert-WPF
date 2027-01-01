using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rlrs.Protocol;

namespace Chert.Core.Services.Protocol;

/// <summary>Chert 主叫侧把截图/文本推送到 Cobble（rlrs.cobble）剪贴板的参数。</summary>
public sealed record CobblePushOptions
{
    /// <summary>显式 Cobble /rlrs 控制面地址，如 ws://127.0.0.1:51234/rlrs；留空时自动发现。</summary>
    public string? ControlUrl { get; init; }

    /// <summary>Cobble 侧签发的 L2 HMAC 令牌（cobble.clipboard.set）；留空时读 TokenFile。</summary>
    public string? Token { get; init; }

    /// <summary>令牌文件路径（默认 %LOCALAPPDATA%/Chert/protocol/cobble.token）。</summary>
    public string? TokenFile { get; init; }

    /// <summary>
    /// Cobble 侧 xfer 数据面接收端口（CobbleProtocolHost.PrepareTransferAsync 返回的端口）。
    /// 留空时按 TransferId 查 pumice-daemon 服务表的 xfer.&lt;transfer_id&gt;。
    /// </summary>
    public int? DataPort { get; init; }

    /// <summary>数据面目标主机；默认 127.0.0.1，跨机联调时可填对端地址或 daemon 代理地址。</summary>
    public string DataHost { get; init; } = "127.0.0.1";

    /// <summary>目标 Cobble 的 device_id；留空时用占位 UUID（SDK Endpoint 要求 UUID 格式）。</summary>
    public string? TargetDeviceId { get; init; }

    /// <summary>指定 transfer_id；留空时自动生成。需与 Cobble 预登记的 xfer 服务一致。</summary>
    public Guid? TransferId { get; init; }

    /// <summary>pumice-daemon loopback 控制面端口。</summary>
    public int PumiceHttpPort { get; init; } = 47626;

    /// <summary>数据面与请求等待上限。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>单次内容的字节上限，与 Cobble 侧 MaxTransferBytes 对齐。</summary>
    public long MaxBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>本机 Chert Protocol 状态目录（用于 device_id 与默认令牌文件）。</summary>
    public string? StateDirectory { get; init; }
}

/// <summary>一次 cobble.clipboard.set 调用的结果。</summary>
public sealed record CobblePushResult
{
    public bool Applied { get; init; }
    public string Mime { get; init; } = "";
    public long Bytes { get; init; }
    public string? HistoryId { get; init; }
    public string ControlUrl { get; init; } = "";
    public Guid TransferId { get; init; }
}

/// <summary>
/// Chert 侧 RLRS-Protocol 主叫：把游戏截图（或文本）经 Pumice 数据面 xfer.&lt;id&gt;
/// 推给 Cobble（rlrs.cobble），再调用 cobble.clipboard.set（L2）写入其系统剪贴板。
/// <para>
/// 数据面顺序：TransferSink 在读到 TCP EOF 后即完成 Payload，因此先推完字节并关闭连接、
/// 再发控制面请求，可避免「宿主等字节、主叫等响应」的死锁；SHA-256 由双方核对。
/// </para>
/// </summary>
public static class CobbleClipboardSender
{
    public const string ClipboardSetAction = "cobble.clipboard.set";

    private static readonly string[] ImageExts = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];
    private static readonly string[] TextExts = [".txt", ".md", ".json", ".log"];

    public static string MimeForFile(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".png") return "image/png";
        if (ext is ".jpg" or ".jpeg") return "image/jpeg";
        if (ext == ".webp") return "image/webp";
        if (ext == ".bmp") return "image/bmp";
        if (ext is ".txt" or ".md") return "text/plain";
        if (ext == ".json") return "application/json";
        if (ext == ".log") return "text/plain";
        throw new ProtocolException(ErrorCodes.InvalidParams,
            $"不支持推送到剪贴板的文件类型：{ext}（仅支持 {string.Join("/", ImageExts)} 与 {string.Join("/", TextExts)}）");
    }

    public static async Task<CobblePushResult> PushFileAsync(
        string filePath, CobblePushOptions? options = null, CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
            throw new ProtocolException(ErrorCodes.NotFound, "截图文件不存在：" + filePath);

        string mime = MimeForFile(filePath);
        byte[] data = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
        return await PushBytesAsync(data, mime, Path.GetFileName(filePath), options, ct).ConfigureAwait(false);
    }

    /// <summary>推送原始字节到 Cobble 剪贴板；mime 限 image/* 与 text/*。</summary>
    public static async Task<CobblePushResult> PushBytesAsync(
        byte[] data, string mime, string? name,
        CobblePushOptions? options = null, CancellationToken ct = default)
    {
        options ??= new CobblePushOptions();
        mime = (mime ?? "").Trim().ToLowerInvariant();
        bool isImage = mime.StartsWith("image/", StringComparison.Ordinal);
        bool isText = mime.StartsWith("text/", StringComparison.Ordinal);
        if (!isImage && !isText)
            throw new ProtocolException(ErrorCodes.InvalidParams, $"不支持的剪贴板 mime：{mime}");
        if (data.Length == 0)
            throw new ProtocolException(ErrorCodes.InvalidParams, "推送内容为空");
        if (data.Length > options.MaxBytes)
            throw new ProtocolException(ErrorCodes.InvalidParams,
                $"内容 {data.Length} 字节超过上限 {options.MaxBytes} 字节");

        string controlUrl = await ResolveControlUrlAsync(options, ct).ConfigureAwait(false);
        Guid transferId = options.TransferId ?? Guid.NewGuid();
        int dataPort = await ResolveDataPortAsync(transferId, options, ct).ConfigureAwait(false);
        string token = ResolveToken(options);
        if (string.IsNullOrWhiteSpace(token))
            throw new ProtocolException(ErrorCodes.AuthRequired,
                "缺少 Cobble L2 令牌：请由 Cobble 侧 --issue-token 签发并传 --token 或放入 " + DefaultTokenFile(options));

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(data));
        string deviceId = ProtocolState.LoadOrCreateDeviceId(null, options.StateDirectory);
        var self = new Endpoint(AppIds.Chert, deviceId);
        string targetDevice = options.TargetDeviceId;
        if (string.IsNullOrWhiteSpace(targetDevice))
            targetDevice = Guid.Empty.ToString("D");
        if (!Guid.TryParse(targetDevice, out _))
            throw new ProtocolException(ErrorCodes.InvalidParams, "TargetDeviceId 必须是 UUID");
        var target = new Endpoint(AppIds.Cobble, targetDevice);

        // 1) 先把字节推进 xfer 数据面；TransferSink 读到 EOF 即置 Payload，不依赖控制面请求先后顺序
        await PushDataAsync(options.DataHost, dataPort, data, ct).ConfigureAwait(false);

        // 2) 调用 L2 cobble.clipboard.set，由 Cobble 核对 sha256 并写系统剪贴板
        await using var client = new RlrsClient(self, [ClipboardSetAction]);
        await client.ConnectAsync(controlUrl, ct).ConfigureAwait(false);
        var response = await client.SendRequestAsync(
            target,
            ClipboardSetAction,
            new { mime, transfer_id = transferId.ToString("D"), sha256, name },
            new AuthInfo(Token: token),
            ttl: Math.Max(10, (int)options.Timeout.TotalSeconds),
            ct: ct).ConfigureAwait(false);

        if (response.Status == ResponseStatuses.Error)
            throw new ProtocolException(response.Error?.Code ?? ErrorCodes.Busy,
                response.Error?.Message ?? "cobble.clipboard.set 返回错误");

        JsonElement result = response.Result ?? default;
        return new CobblePushResult
        {
            Applied = result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("applied", out var applied) && applied.ValueKind == JsonValueKind.True,
            Mime = result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("mime", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() ?? mime : mime,
            Bytes = result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("bytes", out var b) && b.TryGetInt64(out long n) ? n : data.Length,
            HistoryId = result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("history_id", out var h) && h.ValueKind == JsonValueKind.String
                ? h.GetString() : null,
            ControlUrl = controlUrl,
            TransferId = transferId,
        };
    }

    /// <summary>定位 Cobble 的 /rlrs 控制面：显式地址 → pumice-daemon 服务表 → 发现面广播。</summary>
    public static async Task<string> ResolveControlUrlAsync(CobblePushOptions options, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(options.ControlUrl))
            return NormalizeControlUrl(options.ControlUrl);

        var active = ProtocolHost.Active;
        if (active is not null)
        {
            foreach (var announce in active.Directory.Query(new DiscoverFilter(AppId: AppIds.Cobble)))
            {
                if (announce.Port is > 0 && !string.IsNullOrWhiteSpace(announce.Ip))
                    return $"ws://{announce.Ip}:{announce.Port}{ProtocolConstants.ControlPath}";
            }
        }

        using var bridge = new PumiceBridge($"http://127.0.0.1:{options.PumiceHttpPort}");
        try
        {
            var services = await bridge.GetServicesAsync().ConfigureAwait(false);
            if (services.TryGetProperty("services", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var svc in arr.EnumerateArray())
                {
                    if (svc.TryGetProperty("name", out var n) && n.GetString() == AppIds.Cobble
                        && svc.TryGetProperty("port", out var p) && p.TryGetInt32(out int port) && port > 0)
                        return $"ws://127.0.0.1:{port}{ProtocolConstants.ControlPath}";
                }
            }
        }
        catch { /* daemon 未启动或不可用，继续走发现面 */ }

        try
        {
            var links = await bridge.GetLinksAsync().ConfigureAwait(false);
            if (links.TryGetProperty("links", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in list.EnumerateArray())
                {
                    if (!link.TryGetProperty("service_proxies", out var proxies)
                        || proxies.ValueKind != JsonValueKind.Object) continue;
                    foreach (var prop in proxies.EnumerateObject())
                    {
                        if (prop.Name == AppIds.Cobble && prop.Value.TryGetInt32(out int port) && port > 0)
                            return $"ws://127.0.0.1:{port}{ProtocolConstants.ControlPath}";
                    }
                }
            }
        }
        catch { /* 同上 */ }

        throw new ProtocolException(ErrorCodes.NotFound,
            "未发现在线的 rlrs.cobble 控制面：请启动 Cobble，或显式传 --url ws://host:port/rlrs");
    }

    private static async Task<int> ResolveDataPortAsync(Guid transferId, CobblePushOptions options, CancellationToken ct)
    {
        if (options.DataPort is > 0) return options.DataPort.Value;
        if (options.DataPort is not null)
            throw new ProtocolException(ErrorCodes.InvalidParams, "--data-port 必须为正整数端口");

        string name = ProtocolConstants.TransferServicePrefix + transferId.ToString("D").ToLowerInvariant();
        using var bridge = new PumiceBridge($"http://127.0.0.1:{options.PumiceHttpPort}");
        try
        {
            var services = await bridge.GetServicesAsync().ConfigureAwait(false);
            if (services.TryGetProperty("services", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var svc in arr.EnumerateArray())
                {
                    if (svc.TryGetProperty("name", out var n) && n.GetString() == name
                        && svc.TryGetProperty("port", out var p) && p.TryGetInt32(out int port) && port > 0)
                        return port;
                }
            }
        }
        catch { /* daemon 不可用 */ }

        throw new ProtocolException(ErrorCodes.NotFound,
            $"找不到 xfer.{transferId:D} 数据面：Cobble 需先调用 PrepareTransferAsync 并告知接收端口（--data-port），" +
            "或由 Cobble 侧提供协议化的 prepare 入口");
    }

    private static string ResolveToken(CobblePushOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Token)) return options.Token.Trim();
        string file = options.TokenFile ?? Environment.GetEnvironmentVariable("CHERT_COBBLE_TOKEN_FILE") ?? DefaultTokenFile(options);
        if (File.Exists(file))
        {
            try
            {
                string saved = File.ReadAllText(file).Trim();
                if (saved.Length > 0) return saved;
            }
            catch { /* 读不到按缺少令牌处理 */ }
        }
        return Environment.GetEnvironmentVariable("CHERT_COBBLE_TOKEN") ?? "";
    }

    public static string DefaultTokenFile(CobblePushOptions? options = null)
    {
        string dir = string.IsNullOrWhiteSpace(options?.StateDirectory)
            ? ProtocolState.DefaultDirectory : Path.GetFullPath(options.StateDirectory);
        return Path.Combine(dir, "cobble.token");
    }

    private static string NormalizeControlUrl(string url)
    {
        url = url.Trim();
        if (!url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            url = "ws://" + url;
        if (!url.Contains(ProtocolConstants.ControlPath, StringComparison.OrdinalIgnoreCase))
            url = url.TrimEnd('/') + ProtocolConstants.ControlPath;
        return url;
    }

    private static async Task PushDataAsync(string host, int port, byte[] data, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
        await using var stream = client.GetStream();
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
