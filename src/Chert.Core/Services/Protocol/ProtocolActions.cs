using System.Text.Json;
using Chert.Core.Download;
using Chert.Core.Installers;
using Rlrs.Protocol;

namespace Chert.Core.Services.Protocol;

/// <summary>
/// Chert 在 RLRS-Protocol 下对外提供的业务能力（与 capabilities.json 的 provider=rlrs.chert 对齐）：
/// chert.installModpack（L1）与 stratic.notifyChange 事件消费（L0）。
/// </summary>
internal sealed class ProtocolActions
{
    private readonly ProtocolHost _host;

    public ProtocolActions(ProtocolHost host) => _host = host;

    public async Task<(string Status, object? Result, ProtocolError? Error)> HandleAsync(ProtocolMessage msg)
    {
        var p = msg.Params;
        return msg.Action switch
        {
            "chert.installModpack" => await InstallModpackAsync(p).ConfigureAwait(false),
            "stratic.notifyChange" => await NotifyChangeAsync(msg).ConfigureAwait(false),
            _ => Fail(ErrorCodes.CapabilityMissing, "Chert 未声明能力：" + msg.Action),
        };
    }

    // ---------------- chert.installModpack ----------------

    private async Task<(string Status, object? Result, ProtocolError? Error)> InstallModpackAsync(JsonElement? p)
    {
        string? file = Str(p, "file_path", "path", "archive_path");
        if (string.IsNullOrWhiteSpace(file))
        {
            // 数据面 file.accept 落盘后的相对文件名：只允许取 stateDir/incoming 内的文件
            string? name = Str(p, "file_name", "filename", "transfer_id");
            if (string.IsNullOrWhiteSpace(name))
                return Fail(ErrorCodes.InvalidParams, "缺少 file_path 或 file_name");
            file = Path.GetFullPath(Path.Combine(_host.StateDirectory, "incoming", name));
            string incomingRoot = Path.GetFullPath(Path.Combine(_host.StateDirectory, "incoming"));
            if (!file.StartsWith(incomingRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return Fail(ErrorCodes.InvalidParams, "file_name 超出 incoming 目录");
        }
        else
        {
            file = Path.GetFullPath(file);
        }

        if (!File.Exists(file))
            return Fail(ErrorCodes.InvalidParams, "整合包文件不存在：" + file);

        bool isolated = Bool(p, "isolated") ?? true;
        string? preferredName = Str(p, "preferred_name", "name");
        string packType = (Str(p, "pack_type", "type") ?? "auto").ToLowerInvariant();

        try
        {
            using var client = new HttpClient(new CurseForgeAuthHandler(new HttpClientHandler()));
            var installer = new ModpackInstaller(_host.GameRoot, client,
                new HttpDownloader(client), new ProtocolLogger(_host));

            ModpackInstallResult result = packType switch
            {
                "modrinth" => await installer.InstallAsync(file, isolated, preferredName).ConfigureAwait(false),
                "curseforge" => await installer.InstallCurseForgeAsync(file, isolated, preferredName).ConfigureAwait(false),
                "auto" => await installer.InstallAnyAsync(file, isolated, preferredName).ConfigureAwait(false),
                _ => throw new ArgumentException("pack_type 仅支持 modrinth / curseforge / auto"),
            };

            _host.LogInfo($"Protocol 安装整合包成功：{file} -> {result.VersionId}（{result.ModCount} mods）");
            return (ResponseStatuses.Ok, new
            {
                name = result.Name,
                version_id = result.VersionId,
                game_dir = result.GameDir,
                isolated = result.Isolated,
                renamed = result.Renamed,
                mod_count = result.ModCount,
                via_pumice = true,
            }, null);
        }
        catch (ArgumentException ex) { return Fail(ErrorCodes.InvalidParams, ex.Message); }
        catch (InvalidDataException ex) { return Fail(ErrorCodes.InvalidParams, ex.Message); }
        catch (InvalidOperationException ex) { return Fail(ErrorCodes.InvalidParams, ex.Message); }
        catch (Exception ex)
        {
            _host.LogError("安装整合包失败", ex);
            return Fail(ErrorCodes.Busy, "安装整合包失败：" + ex.Message);
        }
    }

    // ---------------- stratic.notifyChange（L0 事件消费） ----------------

    private async Task<(string Status, object? Result, ProtocolError? Error)> NotifyChangeAsync(ProtocolMessage msg)
    {
        var p = msg.Params;
        string repo = Str(p, "repo", "repository", "path") ?? "";
        var paths = StrList(p, "paths", "changes", "changed_paths");
        string? instance = Str(p, "instance_id");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        _host.LogInfo($"收到 Stratic 变更通知：repo={repo} paths={paths.Count} from={msg.From?.AppId}");
        await _host.PublishEventAsync("status.changed", new
        {
            source = "stratic.notifyChange",
            repo,
            paths,
            instance_id = instance,
            ts,
        }).ConfigureAwait(false);
        _host.RaiseNotifyChange(msg);
        return (ResponseStatuses.Ok, new
        {
            notified = true,
            repo,
            paths,
            ts,
        }, null);
    }

    // ---------------- 工具 ----------------

    private static (string Status, object? Result, ProtocolError? Error) Fail(string code, string message)
        => (ResponseStatuses.Error, null, new ProtocolError(code, message));

    private static string? Str(JsonElement? p, params string[] keys)
    {
        if (p is not { ValueKind: JsonValueKind.Object } obj) return null;
        foreach (var k in keys)
            if (obj.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        return null;
    }

    private static bool? Bool(JsonElement? p, params string[] keys)
    {
        if (p is not { ValueKind: JsonValueKind.Object } obj) return null;
        foreach (var k in keys)
            if (obj.TryGetProperty(k, out var v))
            {
                if (v.ValueKind == JsonValueKind.True) return true;
                if (v.ValueKind == JsonValueKind.False) return false;
            }
        return null;
    }

    private static List<string> StrList(JsonElement? p, params string[] keys)
    {
        var result = new List<string>();
        if (p is not { ValueKind: JsonValueKind.Object } obj) return result;
        foreach (var k in keys)
        {
            if (!obj.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                    result.Add(s);
            if (result.Count > 0) break;
        }
        return result;
    }

    private sealed class ProtocolLogger(ProtocolHost host) : ILogger
    {
        public void Log(string message) => host.LogInfo(message);
    }
}
