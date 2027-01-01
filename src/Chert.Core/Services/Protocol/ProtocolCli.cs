using System.Runtime.InteropServices;
using System.Text;
using Rlrs.Protocol;

namespace Chert.Core.Services.Protocol;

/// <summary>
/// Chert 一次性 Protocol CLI（与 Basalt / Breccia 的 token.key / --issue-token 口径一致）：
///   --issue-token|protocol-token --caller &lt;app_id&gt; --device-id &lt;uuid&gt;
///       [--caps a,b|all] [--level L1|L2] [--ttl 600] [--trust] [--state-dir dir] [--out token.txt]
///   --trust|--untrust &lt;app_id&gt; &lt;device_id&gt; [--state-dir dir]
///   --list-trust [--state-dir dir]
///   protocol [--port N] [--pumice-port 47626] [--device-id UUID] [--state-dir P]
///            [--game-dir P] [--auto-consent] [--no-discovery] [--no-pumice] [--selftest]
/// <para>
/// 用 stateDir/token.key 签发令牌，与运行中 /rlrs 宿主的 DefaultTokenAuthority 共用同一 HMAC 密钥，
/// 解决宿主进程内随机密钥无法跨进程签发的问题。
/// </para>
/// </summary>
public static class ProtocolCli
{
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] private static extern bool AllocConsole();
    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();

    private const int AttachParentProcess = -1;

    /// <summary>WinExe 默认无控制台：优先附加父控制台，避免管道输出丢失；已有控制台时不再分配。</summary>
    public static void EnsureConsole()
    {
        if (GetConsoleWindow() != IntPtr.Zero) return;
        try { if (!AttachConsole(AttachParentProcess)) AllocConsole(); } catch { }
    }

    public static int Run(string[] args) => Run(args, ensureConsole: true);

    public static int Run(string[] args, bool ensureConsole)
    {
        if (ensureConsole) EnsureConsole();
        if (args.Length == 0) return Usage("缺少命令");
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "protocol" => args.Length > 1 && args[1] is "push-screenshot" or "clipboard-set"
                    ? PushScreenshot(args[1..])
                    : RunHost(args),
                "push-screenshot" or "clipboard-set" => PushScreenshot(args),
                "--protocoltest" or "protocoltest" => RunSelfTest(),
                "--issue-token" or "protocol-token" => IssueToken(args),
                "--trust" or "--untrust" => TrustCommand(args),
                "--list-trust" => ListTrust(args),
                _ => Usage("未知命令：" + args[0]),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("chert: " + ex.Message);
            return 1;
        }
    }

    private static int RunSelfTest()
    {
        string report = ProtocolSelfTest.Run();
        Console.WriteLine(report);
        return ProtocolHost.HasTestFailure(report) ? 1 : 0;
    }

    private static int RunHost(string[] args)
    {
        if (args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
            return RunSelfTest();

        var opt = new ProtocolHostOptions();
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length: opt.ControlPort = int.Parse(args[++i]); break;
                case "--pumice-port" when i + 1 < args.Length: opt.PumiceHttpPort = int.Parse(args[++i]); break;
                case "--device-id" when i + 1 < args.Length: opt.DeviceId = args[++i]; break;
                case "--state-dir" when i + 1 < args.Length: opt.StateDirectory = args[++i]; break;
                case "--game-dir" when i + 1 < args.Length: opt.GameRoot = args[++i]; break;
                case "--auto-consent": opt.AutoConsent = true; break;
                case "--no-discovery": opt.StartDiscovery = false; break;
                case "--no-pumice": opt.RegisterPumice = false; break;
                default:
                    Console.WriteLine($"未知参数：{args[i]}");
                    return 2;
            }
        }
        using var host = new ProtocolHost(opt);
        host.StartAsync().GetAwaiter().GetResult();
        Console.WriteLine($"READY {host.ControlUrl} device={host.DeviceId} " +
                          $"caps=[{string.Join(",", host.Capabilities)}] pumice={host.PumiceRegistered} " +
                          $"discovery={host.DiscoveryActive}");
        using var stop = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
        // 仅在交互式控制台监听 "stop" 命令；后台进程 stdin 重定向后 EOF 不应导致宿主秒退。
        if (!Console.IsInputRedirected)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    while (Console.ReadLine() is { } line && !line.Equals("stop", StringComparison.OrdinalIgnoreCase)) { }
                }
                catch { /* stdin 已关闭 */ }
                finally { stop.Set(); }
            });
        }
        stop.Wait();
        host.StopAsync().GetAwaiter().GetResult();
        Console.WriteLine("Protocol 宿主已退出");
        return 0;
    }

    private static int PushScreenshot(string[] args)
    {
        string? path = null;
        string? url = GetOption(args, "--url");
        string? token = GetOption(args, "--token");
        string? tokenFile = GetOption(args, "--token-file");
        string? dataHost = GetOption(args, "--data-host");
        string? stateDir = GetOption(args, "--state-dir");
        string? targetDevice = GetOption(args, "--target-device-id");
        string? pumicePortText = GetOption(args, "--pumice-port");
        string? dataPortText = GetOption(args, "--data-port");
        string? transferText = GetOption(args, "--transfer-id");

        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) { path = a; break; }
            if (a.Contains('=', StringComparison.Ordinal)) continue;
            // 带值的选项跳过其参数
            if (a is "--url" or "--token" or "--token-file" or "--data-host" or "--state-dir"
                or "--target-device-id" or "--pumice-port" or "--data-port" or "--transfer-id") i++;
        }
        if (string.IsNullOrWhiteSpace(path))
            return Usage("push-screenshot 需要 <截图或文本文件路径>");

        int? dataPort = null;
        if (!string.IsNullOrWhiteSpace(dataPortText) && (!int.TryParse(dataPortText, out int dp) || dp < 1 || dp > 65535))
            return Usage("--data-port 必须是 1..65535 的端口");
        if (dataPortText is not null) dataPort = int.Parse(dataPortText);

        Guid? transferId = null;
        if (!string.IsNullOrWhiteSpace(transferText))
        {
            if (!Guid.TryParse(transferText, out var tid)) return Usage("--transfer-id 必须是 UUID");
            transferId = tid;
        }

        int pumicePort = 47626;
        if (!string.IsNullOrWhiteSpace(pumicePortText) && (!int.TryParse(pumicePortText, out pumicePort) || pumicePort < 1))
            return Usage("--pumice-port 必须是正整数端口");

        var opt = new CobblePushOptions
        {
            ControlUrl = url,
            Token = token,
            TokenFile = tokenFile,
            DataPort = dataPort,
            DataHost = string.IsNullOrWhiteSpace(dataHost) ? "127.0.0.1" : dataHost,
            TargetDeviceId = targetDevice,
            TransferId = transferId,
            PumiceHttpPort = pumicePort,
            StateDirectory = stateDir,
        };
        var result = CobbleClipboardSender.PushFileAsync(path, opt).GetAwaiter().GetResult();
        Console.WriteLine($"PUSHED {result.Bytes} bytes mime={result.Mime} transfer={result.TransferId:D} " +
                          $"url={result.ControlUrl} applied={result.Applied}" +
                          (string.IsNullOrEmpty(result.HistoryId) ? "" : $" history={result.HistoryId}"));
        return 0;
    }

    private static int IssueToken(string[] args)
    {
        string? caller = GetOption(args, "--caller");
        string? deviceId = GetOption(args, "--device-id");
        string stateDir = GetOption(args, "--state-dir") ?? ProtocolState.DefaultDirectory;
        if (caller is null || deviceId is null || !ProtocolState.IsValidIdentity(caller, deviceId))
            return Usage("--issue-token 需要合法的 --caller <rlrs.app_id> 与 --device-id <uuid>");

        string capsArg = GetOption(args, "--caps") ?? "all";
        var declared = ProtocolHost.DeclaredCapabilities();
        string[] caps = capsArg.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? declared
            : capsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string cap in caps)
            if (!declared.Contains(cap, StringComparer.Ordinal))
            {
                Console.Error.WriteLine($"chert: 未知或未由 Chert 声明的 capability：{cap}");
                return 2;
            }

        string levelText = GetOption(args, "--level") ?? "L1";
        if (!Enum.TryParse<AccessLevel>(levelText, true, out var level) || level < AccessLevel.L1)
        {
            Console.Error.WriteLine("chert: --level 必须是 L1 或 L2");
            return 2;
        }
        int ttl = int.TryParse(GetOption(args, "--ttl"), out int parsedTtl) && parsedTtl > 0 ? parsedTtl : 600;

        var authority = new DefaultTokenAuthority(ProtocolState.LoadOrCreateTokenKey(stateDir));
        long exp = DateTimeOffset.UtcNow.AddSeconds(ttl).ToUnixTimeSeconds();
        string token = authority.IssueToken(new AuthToken(caller, deviceId, caps, level, exp, Guid.NewGuid().ToString("N")));

        if (args.Contains("--trust", StringComparer.OrdinalIgnoreCase))
            ProtocolState.Trust(caller, deviceId, stateDir);

        string outPath = GetOption(args, "--out") ?? "";
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string full = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, token, new UTF8Encoding(false));
        }
        Console.WriteLine(token);
        return 0;
    }

    private static int TrustCommand(string[] args)
    {
        var values = Values(args);
        if (values.Count < 2) return Usage($"usage: {args[0]} <app_id> <device_id> [--state-dir dir]");
        string stateDir = GetOption(args, "--state-dir") ?? ProtocolState.DefaultDirectory;
        if (args[0].Equals("--trust", StringComparison.OrdinalIgnoreCase))
            ProtocolState.Trust(values[0], values[1], stateDir);
        else
            ProtocolState.Untrust(values[0], values[1], stateDir);
        Console.WriteLine("ok");
        return 0;
    }

    private static int ListTrust(string[] args)
    {
        string stateDir = GetOption(args, "--state-dir") ?? ProtocolState.DefaultDirectory;
        foreach (var entry in ProtocolState.LoadTrustedEntries(stateDir).OrderBy(x => x))
            Console.WriteLine(entry);
        return 0;
    }

    private static string? GetOption(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(name.Length + 1)..];
        }
        return null;
    }

    private static List<string> Values(string[] args)
    {
        var result = new List<string>();
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                if (!a.Contains('=', StringComparison.Ordinal) &&
                    a is not ("--trust" or "--untrust" or "--auto-consent" or "--no-discovery" or "--no-pumice"))
                    i++; // 跳过选项值
                continue;
            }
            result.Add(a);
        }
        return result;
    }

    private static int Usage(string message)
    {
        Console.Error.WriteLine("chert: " + message);
        Console.Error.WriteLine("commands:");
        Console.Error.WriteLine("  protocol [--port N] [--pumice-port 47626] [--device-id UUID] [--state-dir P] [--game-dir P] [--auto-consent] [--no-discovery] [--no-pumice] [--selftest]");
        Console.Error.WriteLine("  protocol push-screenshot <file> [--url ws://host:port/rlrs] [--token T|--token-file P] [--data-port N] [--data-host H] [--transfer-id UUID] [--pumice-port 47626] [--state-dir P]");
        Console.Error.WriteLine("  --protocoltest");
        Console.Error.WriteLine("  --issue-token|--protocol-token --caller <app_id> --device-id <uuid> [--caps a,b|all] [--level L1|L2] [--ttl 600] [--trust] [--state-dir P] [--out token.txt]");
        Console.Error.WriteLine("  --trust|--untrust <app_id> <device_id> [--state-dir P] | --list-trust [--state-dir P]");
        return 2;
    }
}
