using System.Collections.Concurrent;
using System.Text;
using Rlrs.Protocol;

namespace Chert.Core.Services.Protocol;

/// <summary>
/// Chert 侧 RLRS-Protocol 宿主自测：不依赖 pumice-daemon 或第二台机器，
/// 通过真实 WebSocket /rlrs 控制面验证能力声明、L0/L1 鉴权、信任持久化、
/// chert.installModpack 分发与 stratic.notifyChange 事件闭环。
/// </summary>
public static class ProtocolSelfTest
{
    private const string CallerDevice = "22222222-3333-4444-8555-666666666666";

    public static string Run()
    {
        var log = new StringBuilder();
        int pass = 0, fail = 0;
        void Check(string name, bool ok, string detail = "")
        {
            log.AppendLine($"{(ok ? "PASS" : "FAIL")} {name}{(detail.Length > 0 ? " — " + detail : "")}");
            if (ok) pass++; else fail++;
        }

        log.AppendLine("=== Chert RLRS-Protocol 宿主自测 ===");
        var caps = ProtocolHost.DeclaredCapabilities();
        Check("能力声明来自 capabilities.json",
            caps.Length == 2 && caps.SequenceEqual(CapabilityRegistry.Default.GetDeclaredCapabilities(AppIds.Chert)),
            string.Join(", ", caps));
        Check("包含 chert.installModpack 与 stratic.notifyChange",
            caps.Contains("chert.installModpack") && caps.Contains("stratic.notifyChange"));

        string stateDir = Path.Combine(Path.GetTempPath(), "chert_protocoltest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var broadcast = new ConcurrentQueue<ProtocolMessage>();
            var notified = new ConcurrentQueue<ProtocolMessage>();
            using var host = new ProtocolHost(new ProtocolHostOptions
            {
                StateDirectory = stateDir,
                ControlPort = 0,
                RegisterPumice = false,
                StartDiscovery = false,
                AutoConsent = true,
            });
            host.EventReceived += m => { broadcast.Enqueue(m); return Task.CompletedTask; };
            host.NotifyChangeReceived += m => notified.Enqueue(m);
            host.StartAsync().GetAwaiter().GetResult();
            Check("RlrsServer 已启动", host.Port > 0 && host.ControlUrl.EndsWith(ProtocolConstants.ControlPath),
                host.ControlUrl);
            Check("本机端点为 rlrs.chert 且 device_id 合法",
                host.Self.AppId == AppIds.Chert && host.Self.DeviceId == host.DeviceId
                && Guid.TryParse(host.DeviceId, out _));
            Check("device_id 持久化",
                File.Exists(Path.Combine(stateDir, "device_id"))
                && File.ReadAllText(Path.Combine(stateDir, "device_id")).Trim() == host.DeviceId);

            byte[] tokenKey = ProtocolState.LoadOrCreateTokenKey(stateDir);
            var cliAuthority = new DefaultTokenAuthority(tokenKey);
            string externalToken = cliAuthority.IssueToken(new AuthToken(
                AppIds.Agate, CallerDevice, ["chert.installModpack"], AccessLevel.L1,
                DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), Guid.NewGuid().ToString("N")));
            Check("token.key 落盘 32 字节且跨实例验签通过",
                tokenKey.Length == 32
                && File.Exists(Path.Combine(stateDir, "token.key"))
                && host.Tokens.ValidateToken(externalToken) is not null);

            var caller = new Endpoint(AppIds.Agate, CallerDevice);
            var client = new RlrsClient(caller, ["chert.installModpack", "stratic.notifyChange"]);
            client.EventReceived += m => { broadcast.Enqueue(m); return Task.CompletedTask; };
            client.ConnectAsync(host.ControlUrl).GetAwaiter().GetResult();
            Check("客户端连上 /rlrs", client.IsConnected);

            var ping = client.SendRequestAsync(host.Self, ActionNames.Ping, new { seq = 1 }).GetAwaiter().GetResult();
            Check("L0 PING", ping.Status == ResponseStatuses.Ok);
            var disc = client.SendRequestAsync(host.Self, ActionNames.Discover, new { }).GetAwaiter().GetResult();
            Check("L0 DISCOVER", disc.Status == ResponseStatuses.Ok);

            var denied = client.SendRequestAsync(host.Self, "chert.installModpack",
                new { file_path = @"C:\__chert_missing__.mrpack" }).GetAwaiter().GetResult();
            Check("L1 无令牌被拒 E_AUTH_REQUIRED",
                denied.Error?.Code == ErrorCodes.AuthRequired, denied.Error?.Message ?? "");

            var missingCap = client.SendRequestAsync(host.Self, "basalt.mountImage", new { }).GetAwaiter().GetResult();
            Check("未声明能力被拒 E_CAPABILITY_MISSING",
                missingCap.Error?.Code == ErrorCodes.CapabilityMissing, missingCap.Error?.Message ?? "");

            // L0 stratic.notifyChange：无需令牌，返回 ok 并触发 status.changed 广播
            var notify = client.SendRequestAsync(host.Self, "stratic.notifyChange",
                new { repo = "RLRS-Protocol", paths = new[] { "SPEC.md", "README.md" } }).GetAwaiter().GetResult();
            Check("L0 stratic.notifyChange 返回 ok", notify.Status == ResponseStatuses.Ok,
                notify.Error?.Message ?? "");
            Check("触发 status.changed 广播与本机通知",
                broadcast.Any(m => m.Action == "status.changed") && !notified.IsEmpty);

            host.Trust(AppIds.Agate, CallerDevice);
            Check("信任名单持久化", File.ReadAllText(Path.Combine(stateDir, "trust.json")).Contains(CallerDevice));
            string token = host.IssueToken(AppIds.Agate, CallerDevice, ["chert.installModpack"], AccessLevel.L1);
            var auth = new AuthInfo(Token: token);

            // --issue-token CLI 与运行中宿主共用 token.key：跨进程签发的令牌必须被宿主接受
            var savedOut = Console.Out;
            string cliToken;
            try
            {
                using var capture = new StringWriter();
                Console.SetOut(capture);
                int rc = ProtocolCli.Run(new[]
                {
                    "--issue-token", "--caller", AppIds.Agate, "--device-id", CallerDevice,
                    "--caps", "chert.installModpack", "--level", "L1", "--state-dir", stateDir
                }, ensureConsole: false);
                cliToken = capture.ToString().Trim();
                Check("--issue-token CLI 签发成功", rc == 0 && cliToken.Contains('.'),
                    cliToken.Length > 0 ? "token issued" : "empty");
            }
            finally { Console.SetOut(savedOut); }
            var cliResp = client.SendRequestAsync(host.Self, "chert.installModpack",
                new { file_path = @"C:\__chert_missing__.mrpack" }, new AuthInfo(Token: cliToken)).GetAwaiter().GetResult();
            Check("--issue-token 跨进程令牌被 /rlrs 宿主接受",
                cliResp.Error?.Code == ErrorCodes.InvalidParams, cliResp.Error?.Message ?? "");

            var badPath = client.SendRequestAsync(host.Self, "chert.installModpack",
                new { file_path = @"C:\__chert_missing__.mrpack" }, auth).GetAwaiter().GetResult();
            Check("L1 令牌通过后进入 chert.installModpack 参数校验",
                badPath.Error?.Code == ErrorCodes.InvalidParams, badPath.Error?.Message ?? "");

            var traversal = client.SendRequestAsync(host.Self, "chert.installModpack",
                new { file_name = @"..\..\escape.mrpack" }, auth).GetAwaiter().GetResult();
            Check("file_name 路径穿越被拒",
                traversal.Error?.Code == ErrorCodes.InvalidParams, traversal.Error?.Message ?? "");

            string invalidPack = Path.Combine(stateDir, "invalid.mrpack");
            File.WriteAllText(invalidPack, "not-a-modpack");
            var detected = client.SendRequestAsync(host.Self, "chert.installModpack",
                new { file_path = invalidPack }, auth).GetAwaiter().GetResult();
            Check("真实进入 ModpackInstaller 格式识别并返回 E_INVALID_PARAMS",
                detected.Error?.Code == ErrorCodes.InvalidParams, detected.Error?.Message ?? "");

            var badType = client.SendRequestAsync(host.Self, "chert.installModpack",
                new { file_path = invalidPack, pack_type = "unknown" }, auth).GetAwaiter().GetResult();
            Check("pack_type 非法被拒",
                badType.Error?.Code == ErrorCodes.InvalidParams, badType.Error?.Message ?? "");

            // stratic.notifyChange 为 L0 不校验令牌 scope；用只含 L0 能力的 L1 令牌调用 L1 action 才触发范围拒绝
            string narrowToken = host.IssueToken(AppIds.Agate, CallerDevice, ["stratic.notifyChange"], AccessLevel.L1);
            var tokenScope = client.SendRequestAsync(host.Self, "chert.installModpack",
                new { file_path = invalidPack }, new AuthInfo(Token: narrowToken)).GetAwaiter().GetResult();
            Check("令牌能力范围不足被拒 E_FORBIDDEN",
                tokenScope.Error?.Code == ErrorCodes.Forbidden, tokenScope.Error?.Message ?? "");

            client.DisconnectAsync().GetAwaiter().GetResult();
            host.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            log.AppendLine("FAIL 自测异常 — " + ex);
            fail++;
        }
        finally
        {
            try { Directory.Delete(stateDir, true); } catch { }
        }

        log.AppendLine($"=== 合计 {pass} PASS / {fail} FAIL ===");
        return log.ToString();
    }
}
