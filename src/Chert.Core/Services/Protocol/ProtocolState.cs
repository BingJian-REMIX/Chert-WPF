using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rlrs.Protocol;

namespace Chert.Core.Services.Protocol;

/// <summary>
/// Chert 侧 RLRS-Protocol 与 CLI 共享的落盘状态：device_id、32 字节 HMAC token.key、trust.json。
/// 与 Basalt / Breccia 同源设计：--issue-token 用同一 token.key 签发的令牌可被运行中的 /rlrs 宿主验签，
/// 从而让 Agate 等跨进程调用方无需依赖宿主进程内 IssueToken 入口。
/// </summary>
public static class ProtocolState
{
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Chert", "protocol");

    public static byte[] LoadOrCreateTokenKey(string? stateDir = null)
    {
        string dir = EnsureDir(stateDir);
        string file = Path.Combine(dir, "token.key");
        try
        {
            if (File.Exists(file))
            {
                byte[] existing = File.ReadAllBytes(file);
                if (existing.Length == 32) return existing;
            }
        }
        catch { }

        byte[] key = RandomNumberGenerator.GetBytes(32);
        string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, key);
            if (!File.Exists(file)) File.Move(tmp, file);
            else File.Delete(tmp);
            return File.ReadAllBytes(file);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return key;
        }
    }

    public static HashSet<string> LoadTrustedEntries(string? stateDir = null)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string dir = EnsureDir(stateDir);
        string file = Path.Combine(dir, "trust.json");
        try
        {
            if (!File.Exists(file)) return result;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("trusted", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var item in arr.EnumerateArray())
            {
                string? s = item.GetString();
                if (IsValidEntry(s)) result.Add(s!);
            }
        }
        catch { /* 损坏的信任名单按空处理，绝不阻断启动 */ }
        return result;
    }

    public static void SaveTrustedEntries(IEnumerable<string> entries, string? stateDir = null)
    {
        string dir = EnsureDir(stateDir);
        string file = Path.Combine(dir, "trust.json");
        string tmp = file + ".tmp";
        string json = JsonSerializer.Serialize(new
        {
            trusted = entries.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()
        });
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, file, true);
    }

    public static void Trust(string appId, string deviceId, string? stateDir = null)
    {
        ValidateIdentity(appId, deviceId);
        var set = LoadTrustedEntries(stateDir);
        set.Add($"{deviceId}|{appId}");
        SaveTrustedEntries(set, stateDir);
    }

    public static void Untrust(string appId, string deviceId, string? stateDir = null)
    {
        ValidateIdentity(appId, deviceId);
        var set = LoadTrustedEntries(stateDir);
        set.Remove($"{deviceId}|{appId}");
        SaveTrustedEntries(set, stateDir);
    }

    public static bool IsValidIdentity(string appId, string deviceId) =>
        AppIds.IsValid(appId) && Guid.TryParse(deviceId, out _);

    private static void ValidateIdentity(string appId, string deviceId)
    {
        if (!IsValidIdentity(appId, deviceId))
            throw new ArgumentException($"非法 app_id 或 device_id：{appId} / {deviceId}");
    }

    private static bool IsValidEntry(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return false;
        var parts = entry.Split('|');
        return parts.Length == 2 && IsValidIdentity(parts[1], parts[0]);
    }

    /// <summary>device_id 落盘：显式 --device-id 同样写入，避免跨进程读不到目标设备。</summary>
    public static string LoadOrCreateDeviceId(string? explicitId, string? stateDir = null)
    {
        string dir = EnsureDir(stateDir);
        string file = Path.Combine(dir, "device_id");
        if (!string.IsNullOrWhiteSpace(explicitId))
        {
            if (!Guid.TryParse(explicitId, out _))
                throw new ArgumentException("device-id 必须是 UUID v4", nameof(explicitId));
            try { File.WriteAllText(file, explicitId, new UTF8Encoding(false)); } catch { }
            return explicitId;
        }
        try
        {
            if (File.Exists(file))
            {
                string saved = File.ReadAllText(file).Trim();
                if (Guid.TryParse(saved, out _)) return saved;
            }
        }
        catch { }
        string id = Guid.NewGuid().ToString("D");
        try { File.WriteAllText(file, id, new UTF8Encoding(false)); } catch { }
        return id;
    }

    private static string EnsureDir(string? stateDir)
    {
        string dir = string.IsNullOrWhiteSpace(stateDir) ? DefaultDirectory : Path.GetFullPath(stateDir);
        Directory.CreateDirectory(dir);
        return dir;
    }
}
