using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Chert.Core.Ai;
using Chert.Core.Launcher;
using Chert.Core.Mvvm;
using Chert.Core.Statistics;
using Chert.App.Services;

namespace Chert.App.ViewModels;

/// <summary>聊天消息：role 为 user / assistant。</summary>
public class ChatMessage : ObservableObject
{
    public string Role { get; }
    public bool IsUser => Role == "user";

    private string _content;
    /// <summary>流式期间会被反复追加，所以必须走通知而不是只读字段。</summary>
    public string Content
    {
        get => _content;
        set => SetField(ref _content, value);
    }

    public ChatMessage(string role, string content)
    {
        Role = role;
        _content = content;
    }
}

/// <summary>AI 助手面板（工具箱 aichat）：单页聊天界面，对齐网页 AI 对话（DeepSeek/Kimi）结构。
/// 自由输入走 Assistant.ChatAsync（带上下文）；另保留崩溃解读 / Mod 翻译 / 配装推荐 / 年度总结 快捷操作。</summary>
public class AiAssistViewModel : ObservableObject
{
    private const string WelcomeText =
        "你好！我是燧石 AI 助手。可直接输入问题，支持崩溃分析、Mod 推荐、翻译等。";

    /// <summary>自由对话的人设。快捷操作各自有更贴合的 system，不共用这一条。</summary>
    private const string ChatSystemPrompt =
        "你是「燧石启动器」内置的 AI 助手，用中文回答。涉及 Minecraft / 启动器 / Mod / 崩溃的问题请给出可操作步骤，" +
        "不要复述用户的问题；不确定时直说不确定。";

    // 上下文窗口：条数与字数两个闸门，任一超了就从最老的开始丢。
    // 不设上限的话，聊久了每次请求都会把整段历史重发一遍，token 与延迟都线性上涨。
    private const int MaxContextMessages = 20;
    private const int MaxContextChars = 12_000;

    /// <summary>一轮提问里最多允许模型连续调用工具几次，防止它反复读同一个文件绕圈。</summary>
    private const int MaxToolRounds = 6;

    /// <summary>流式增量缓冲：模型吐字很快，逐个 token 走一次 Dispatcher 会把 UI 拖住。</summary>
    private readonly System.Text.StringBuilder _deltaBuffer = new();
    private readonly object _deltaLock = new();
    private DateTime _lastDeltaFlush = DateTime.MinValue;

    /// <summary>带工具时的系统提示：先取证再回答，路径用相对写法。</summary>
    private const string AgentSystemPrompt =
        "你是「燧石启动器」内置的 AI 助手，可以调用只读工具查看玩家的 Minecraft 目录。规则：\n" +
        "1. 涉及日志、配置、文件是否存在这类事实，先调用工具确认，不要凭猜测回答。\n" +
        "2. 路径一律写相对游戏目录的形式，例如 logs/latest.log、mods、config。\n" +
        "3. 工具返回可能被截断，需要更精确时可换关键字或缩小目录再查。\n" +
        "4. 最终回答用中文：先一句话结论，再给 2~3 条可操作步骤，不要复述工具返回的原文。";

    public ObservableCollection<ChatMessage> Messages { get; } = new();

    /// <summary>发给模型的上下文。与界面气泡<b>不是一回事</b>：模型没参与的回答（未启用 / 调用失败 / 本地回退）
    /// 只显示在界面上，不进这里 —— 否则「AI 未启用」会被当成助手自己说过的话，一路污染后续对话。</summary>
    private readonly List<AiChatMessage> _context = new();

    private string _inputText = "";
    public string InputText
    {
        get => _inputText;
        set
        {
            if (SetField(ref _inputText, value))
                (_sendCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetField(ref _isBusy, value)) RefreshCommandStates();
        }
    }

    private string _statusMessage = "";
    public string StatusMessage { get => _statusMessage; set => SetField(ref _statusMessage, value); }

    /// <summary>实时读配置：用户在设置页改完 AI 开关回到这一页，不该还是旧状态。</summary>
    public bool AiEnabled => Assistant.Config.Enabled;

    /// <summary>对话区是否仍处于欢迎态（仅有首条问候，未产生任何真实对话）。</summary>
    public bool ShowWelcome => Messages.Count <= 1;

    private ImageSource? _assistantLogo;
    public ImageSource? AssistantLogo
    {
        get => _assistantLogo;
        private set => SetField(ref _assistantLogo, value);
    }

    private bool _hasLogo;
    public bool HasLogo
    {
        get => _hasLogo;
        private set
        {
            if (SetField(ref _hasLogo, value))
                UpdateRobotFallback();
        }
    }

    /// <summary>品牌首字徽章（favicon 失败时兜底）。</summary>
    private string _assistantInitial = "AI";
    public string AssistantInitial
    {
        get => _assistantInitial;
        private set => SetField(ref _assistantInitial, value);
    }

    private Brush _assistantBrandBrush = Brushes.Gray;
    public Brush AssistantBrandBrush
    {
        get => _assistantBrandBrush;
        private set => SetField(ref _assistantBrandBrush, value);
    }

    private bool _hasBrand;
    public bool HasBrand
    {
        get => _hasBrand;
        private set
        {
            if (SetField(ref _hasBrand, value))
                UpdateRobotFallback();
        }
    }

    private bool _showRobotFallback = true;
    public bool ShowRobotFallback
    {
        get => _showRobotFallback;
        private set => SetField(ref _showRobotFallback, value);
    }

    private void UpdateRobotFallback() => ShowRobotFallback = !HasLogo && !HasBrand;

    private readonly ICommand _sendCommand;
    private readonly ICommand _crashCommand;
    private readonly ICommand _translateCommand;
    private readonly ICommand _recommendCommand;
    private readonly ICommand _summaryCommand;
    private readonly ICommand _clearCommand;

    public ICommand SendCommand => _sendCommand;
    public ICommand CrashCommand => _crashCommand;
    public ICommand TranslateCommand => _translateCommand;
    public ICommand RecommendCommand => _recommendCommand;
    public ICommand SummaryCommand => _summaryCommand;
    public ICommand ClearCommand => _clearCommand;

    public AiAssistViewModel()
    {
        _sendCommand = new AsyncRelayCommand(_ => SendAsync(), _ => !IsBusy && !string.IsNullOrWhiteSpace(InputText));
        _crashCommand = new AsyncRelayCommand(_ => CrashAnalyzeAsync(), _ => !IsBusy);
        _translateCommand = new AsyncRelayCommand(_ => TranslateAsync(), _ => !IsBusy);
        _recommendCommand = new AsyncRelayCommand(_ => RecommendAsync(), _ => !IsBusy);
        _summaryCommand = new AsyncRelayCommand(_ => SummaryAsync(), _ => !IsBusy);
        _clearCommand = new RelayCommand(_ => ClearConversation(), _ => !IsBusy);

        Messages.Add(new ChatMessage("assistant", WelcomeText));
        Messages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowWelcome));

        ResolveBrand();                  // 同步推断品牌：设置首字/底色徽章
        _ = LoadAssistantLogoAsync();    // 异步尝试拉 favicon，成功则覆盖徽章
    }

    // ---- 助手头像：按后端品牌显示首字徽章，并异步拉取官方商标覆盖 ----
    private async Task LoadAssistantLogoAsync()
    {
        // 拉取候选：优先品牌官方图标（国内可直连），失败回退国内 iowen 聚合服务；
        // 仍失败则保留同步算出的品牌首字徽章（HasBrand 兜底）。
        var candidates = new List<string>(2);
        if (!string.IsNullOrEmpty(_brandLogoUrl)) candidates.Add(_brandLogoUrl!);
        if (!string.IsNullOrEmpty(_brandDomain)) candidates.Add($"https://api.iowen.cn/favicon/{_brandDomain}.png");
        if (candidates.Count == 0) return;

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chert");

        foreach (var url in candidates)
        {
            try
            {
                var data = await DownloadWithCacheAsync(client, url);
                if (data is null || data.Length == 0) continue;

                // WPF：从字节流解码 BitmapImage（OnLoad 立即解码，流可释放）
                var bmp = new BitmapImage();
                using (var ms = new MemoryStream(data))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                }
                AssistantLogo = bmp;
                HasLogo = true;
                return; // 任一来源成功即用
            }
            catch
            {
                // 该来源失败，尝试下一个候选
            }
        }
        // 全部失败：保持品牌首字徽章兜底
    }

    private static async Task<byte[]?> DownloadWithCacheAsync(HttpClient client, string url)
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "Chert");
        Directory.CreateDirectory(cacheDir);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16];
        var cacheFile = Path.Combine(cacheDir, "logo_" + key + ".png");
        if (File.Exists(cacheFile)) return await File.ReadAllBytesAsync(cacheFile);
        var data = await client.GetByteArrayAsync(url);
        try { await File.WriteAllBytesAsync(cacheFile, data); } catch { /* 缓存写入失败忽略 */ }
        return data;
    }

    private string? _brandDomain;

    /// <summary>品牌官方图标 URL（尽量 .ico/.png，避开 .svg；为 null 时仅回退 iowen）。</summary>
    private string? _brandLogoUrl;

    /// <summary>同步推断当前部署品牌：设置首字、品牌色、官方图标 URL 与回退域名；未配置则保持机器人兜底。</summary>
    private void ResolveBrand()
    {
        try
        {
            if (Assistant.Config is null || !Assistant.Config.Enabled)
            {
                HasBrand = false;
                return;
            }

            if (Assistant.Config.Mode == AiMode.Local)
            {
                _brandDomain = "ollama.com";
                _brandLogoUrl = "https://ollama.com/favicon.ico";
                AssistantInitial = "O";
                AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(0, 0, 0));
                HasBrand = true;
                return;
            }

            var ep = Assistant.Config.Endpoint ?? "";
            if (string.IsNullOrWhiteSpace(ep))
            {
                HasBrand = false;
                return;
            }

            string host;
            try { host = new Uri(ep).Host; }
            catch { HasBrand = false; return; }
            if (string.IsNullOrWhiteSpace(host))
            {
                HasBrand = false;
                return;
            }

            var h = host.ToLowerInvariant();

            if (h.Contains("openai.com") || h.Contains("api.openai.com"))
            {
                _brandDomain = "openai.com";
                _brandLogoUrl = "https://openai.com/favicon.ico";
                AssistantInitial = "O";
                AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(16, 163, 127));
                HasBrand = true;
                return;
            }
            if (h.Contains("deepseek.com"))
            {
                _brandDomain = "deepseek.com";
                _brandLogoUrl = "https://www.deepseek.com/favicon.ico";
                AssistantInitial = "D";
                AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(76, 154, 255));
                HasBrand = true;
                return;
            }
            if (h.Contains("anthropic.com"))
            {
                _brandDomain = "anthropic.com";
                _brandLogoUrl = "https://claude.ai/images/claude_app_icon.png";
                AssistantInitial = "A";
                AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(207, 90, 85));
                HasBrand = true;
                return;
            }
            if (h.Contains("moonshot.cn"))
            {
                _brandDomain = "moonshot.cn";
                _brandLogoUrl = "https://statics.moonshot.cn/kimi-web-seo/favicon.ico";
                AssistantInitial = "K";
                AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(255, 102, 0));
                HasBrand = true;
                return;
            }
            if (h.Contains("aliyun.com") || h.Contains("dashscope"))
            {
                _brandDomain = "aliyun.com";
                _brandLogoUrl = "https://g.alicdn.com/qwenweb/qwen-ai-fe/0.0.4/favicon.ico";
                AssistantInitial = "通";
                AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(109, 40, 217));
                HasBrand = true;
                return;
            }
            if (h.Contains("mistral.ai"))
            {
                _brandDomain = "mistral.ai";
                _brandLogoUrl = "https://mistral.ai/favicon.ico";
                AssistantInitial = "M";
                AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(255, 0, 106));
                HasBrand = true;
                return;
            }
            if (h.Contains("groq.com"))
            {
                _brandDomain = "groq.com";
                _brandLogoUrl = "https://groq.com/favicon.ico";
                AssistantInitial = "G";
                AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(250, 0, 80));
                HasBrand = true;
                return;
            }
            if (h.Contains("googleapis.com"))
            {
                _brandDomain = "google.com";
                _brandLogoUrl = null; // Gemini 官方图标在海外 gstatic，国内不稳，仅走 iowen 回退
                AssistantInitial = "G";
                AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(66, 133, 244));
                HasBrand = true;
                return;
            }

            _brandDomain = GetRegistrableDomain(host);
            _brandLogoUrl = null; // 未知品牌：仅走 iowen 回退
            AssistantInitial = char.ToUpperInvariant(host[0]).ToString();
            AssistantBrandBrush = new SolidColorBrush(Color.FromRgb(59, 130, 246));
            HasBrand = true;
        }
        catch
        {
            HasBrand = false;
        }
    }

    /// <summary>简化版注册域名提取（无额外依赖；未知品牌取二级域名，常见二级公共后缀单独处理）。</summary>
    private static string GetRegistrableDomain(string host)
    {
        var parts = host.Split('.');
        if (parts.Length <= 2) return host;
        var lastTwo = parts[^2] + "." + parts[^1];
        var twoLevelTlds = new[] { "co.uk", "com.cn", "org.cn", "net.cn", "com.au", "co.jp" };
        return Array.Exists(twoLevelTlds, t => t == lastTwo)
            ? parts[^3] + "." + lastTwo
            : lastTwo;
    }

    // ---- 自由对话（带上下文）----
    private async Task SendAsync()
    {
        var text = InputText?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        InputText = "";

        Messages.Add(new ChatMessage("user", text));
        IsBusy = true;
        StatusMessage = "";
        try
        {
            await RunAgentAsync(text);
        }
        catch (Exception ex)
        {
            Messages.Add(new ChatMessage("assistant", "调用失败：" + ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Agent 循环：提问 → 模型决定是否调工具 → 执行并把结果回灌 → 再问，直到它给出结论或触顶轮数。
    /// <para>工具本身是只读的（AiTools），写入/执行能力尚未开放，所以这里不需要额外确认框。
    /// 一旦将来接入写入工具，必须在执行前插入用户确认，不能沿用这条直通路径。</para>
    /// </summary>
    private async Task RunAgentAsync(string userText)
    {
        var context = WithPending(AiChatMessage.User(userText));

        for (var round = 0; round <= MaxToolRounds; round++)
        {
            // 先挂一个空气泡，增量边到边填
            var live = new ChatMessage("assistant", "");
            Messages.Add(live);

            var turn = await Assistant.ChatTurnStreamAsync(
                context, BuildAgentPrompt(), AiTools.Specs, piece => PushDelta(live, piece));
            FlushDelta(live);

            if (turn is null)
            {
                Messages.Remove(live);
                AppendReply(AiResult.Fallback("模型未响应，请检查网络或 API 设置后重试。", "本次调用没有拿到回复"),
                    userText: userText);
                return;
            }

            if (!turn.HasToolCalls)
            {
                var answer = string.IsNullOrWhiteSpace(live.Content) ? "（模型没有返回内容）" : live.Content;
                if (live.Content.Length == 0) live.Content = answer;
                _context.Add(AiChatMessage.User(userText));
                _context.Add(AiChatMessage.Assistant(answer));
                TrimContext();
                return;
            }

            // 工具轮：这一轮不产出正文（小模型还会把工具 JSON 当正文吐出来），直接撤掉气泡
            Messages.Remove(live);

            // assistant 的 tool_calls 必须原样回灌，否则 OpenAI 协议下一轮会报 400
            var assistantTurn = new AiChatMessage("assistant", turn.Text) { ToolCalls = turn.ToolCalls };
            context.Add(assistantTurn);
            _context.Add(assistantTurn);

            foreach (var call in turn.ToolCalls)
            {
                Messages.Add(new ChatMessage("tool", $"⚙ 调用工具 {call.Name} {ShortArgs(call.ArgumentsJson)}"));

                var output = AiTools.IsKnown(call.Name)
                    ? await AiTools.ExecuteAsync(call, default, ConfirmWriteAsync)
                    : $"[工具错误] 未知工具：{call.Name}";
                if (output.Length > 6000) output = output[..6000] + "\n…（结果过长已截断）";

                var toolMsg = new AiChatMessage("tool", output) { ToolCallId = call.Id, ToolName = call.Name };
                context.Add(toolMsg);
                _context.Add(toolMsg);

                Messages.Add(new ChatMessage("tool", "↳ " + HeadLines(output, 3)));
            }
        }

        Messages.Add(new ChatMessage("assistant", "工具调用轮数已达上限，先给结论：请根据上面已经读到的事实回答。"));
    }

    /// <summary>
    /// 写类工具的确认通道：弹模态框展示路径、原因与内容预览，用户点「是」才放行。
    /// <para>在后台线程（工具执行线程）调用，所以必须回到 Dispatcher 再弹窗，
    /// 否则会抛「调用线程无法访问此对象」。</para>
    /// </summary>
    private Task<bool> ConfirmWriteAsync(AiToolCall call)
    {
        var (path, reason, preview, bytes) = AiTools.DescribeWrite(call);
        var tcs = new TaskCompletionSource<bool>();

        Dispatch(() =>
        {
            var body =
                $"AI 想修改文件：\n{path}\n\n" +
                $"原因：{(string.IsNullOrWhiteSpace(reason) ? "（未说明）" : reason)}\n" +
                $"大小：{bytes} 字节（原文件会自动备份为 .bak-时间戳）\n\n" +
                $"内容预览：\n{preview}\n\n是否允许？";

            var result = System.Windows.MessageBox.Show(
                body, "AI 请求写入文件",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No);

            tcs.TrySetResult(result == System.Windows.MessageBoxResult.Yes);
        });

        return tcs.Task;
    }

    /// <summary>system prompt = 固定人设 + 跨会话记忆（没有记忆时就是原文）。</summary>
    private static string BuildAgentPrompt() => AgentSystemPrompt + AiMemory.BuildPromptBlock();

    /// <summary>流式增量入队；60ms 内多次到达只刷一次 UI。</summary>
    private void PushDelta(ChatMessage target, string piece)
    {
        if (string.IsNullOrEmpty(piece)) return;
        string? chunk = null;
        lock (_deltaLock)
        {
            _deltaBuffer.Append(piece);
            if ((DateTime.UtcNow - _lastDeltaFlush).TotalMilliseconds >= 60)
            {
                chunk = _deltaBuffer.ToString();
                _deltaBuffer.Clear();
                _lastDeltaFlush = DateTime.UtcNow;
            }
        }
        if (chunk is not null) Dispatch(() => target.Content += chunk);
    }

    /// <summary>把缓冲里剩下的尾巴刷出去（流结束时调用）。</summary>
    private void FlushDelta(ChatMessage target)
    {
        string? chunk = null;
        lock (_deltaLock)
        {
            if (_deltaBuffer.Length > 0)
            {
                chunk = _deltaBuffer.ToString();
                _deltaBuffer.Clear();
            }
            _lastDeltaFlush = DateTime.MinValue;
        }
        if (chunk is not null) Dispatch(() => target.Content += chunk);
    }

    private static void Dispatch(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app is null) { action(); return; }
        if (app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.BeginInvoke(action);
    }

    private static string ShortArgs(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return "";
        return json.Length > 120 ? json[..120] + "…" : json;
    }

    private static string HeadLines(string text, int count)
    {
        var lines = text.Split('\n');
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < lines.Length && i < count; i++)
        {
            if (lines[i].Length == 0) continue;
            sb.AppendLine(lines[i].Length > 160 ? lines[i][..160] + "…" : lines[i]);
        }
        var s = sb.ToString().TrimEnd();
        return string.IsNullOrEmpty(s) ? "（无输出）" : s;
    }

    // ---- 快捷操作：崩溃分析 ----
    private async Task CrashAnalyzeAsync()
    {
        IsBusy = true;
        try
        {
            var root = LauncherService.Instance.GameRoot;
            var latest = CrashDetector.FindLatestCrashReport(root);
            if (latest is null)
            {
                Messages.Add(new ChatMessage("user", "帮我分析上次崩溃"));
                Messages.Add(new ChatMessage("assistant",
                    "未找到崩溃报告文件（crash-reports 目录为空）。如有日志，可直接粘贴到下方输入框，我会帮你分析。"));
                return;
            }

            var prompt = $"帮我分析上次崩溃（{Path.GetFileName(latest)}）";
            Messages.Add(new ChatMessage("user", prompt));
            var result = await Assistant.InterpretCrashAsync(File.ReadAllText(latest));
            AppendReply(result, userText: prompt);
        }
        catch (Exception ex)
        {
            Messages.Add(new ChatMessage("assistant", $"分析失败：{ex.Message}"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- 快捷操作：Mod 描述翻译 ----
    private async Task TranslateAsync()
    {
        var text = InputText?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            StatusMessage = "请在输入框粘贴 Mod 描述后点击「Mod 翻译」";
            return;
        }

        var prompt = $"请翻译这段 Mod 描述：\n{text}";
        Messages.Add(new ChatMessage("user", prompt));
        InputText = "";
        IsBusy = true;
        try
        {
            var result = await Assistant.TranslateModDescriptionAsync(text);
            AppendReply(result, userText: prompt);
        }
        catch (Exception ex)
        {
            Messages.Add(new ChatMessage("assistant", $"翻译失败：{ex.Message}"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- 快捷操作：配装推荐 ----
    private async Task RecommendAsync()
    {
        var pref = InputText?.Trim();
        if (string.IsNullOrEmpty(pref))
        {
            StatusMessage = "请在输入框描述你的玩法偏好后点击「配装推荐」";
            return;
        }

        var prompt = $"帮我推荐适合的 Mod：{pref}";
        Messages.Add(new ChatMessage("user", prompt));
        InputText = "";
        IsBusy = true;
        try
        {
            // 以前这里调的是崩溃解读接口，prompt 会被拼上「说明崩溃原因」—— 现在走专门的推荐接口
            var result = await Assistant.RecommendModsAsync(pref);
            AppendReply(result, userText: prompt);
        }
        catch (Exception ex)
        {
            Messages.Add(new ChatMessage("assistant", $"推荐失败：{ex.Message}"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- 快捷操作：年度总结 ----
    private async Task SummaryAsync()
    {
        IsBusy = true;
        try
        {
            var prompt = "生成我的年度总结";
            Messages.Add(new ChatMessage("user", prompt));

            var data = AnnualReport.GenerateFrom(LauncherService.Instance.GameRoot, DateTime.Now.Year);
            var md = data.HasData ? AnnualReport.RenderMarkdown(data) : "今年还没有游玩记录。";
            var result = await Assistant.SummarizeAsync(md, "请把这份年度游戏报告总结成一段 100 字以内的话");
            AppendReply(result, userText: prompt);
        }
        catch (Exception ex)
        {
            Messages.Add(new ChatMessage("assistant", $"生成失败：{ex.Message}"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>清空对话（界面与模型上下文一起清）。</summary>
    private void ClearConversation()
    {
        _context.Clear();
        Messages.Clear();
        Messages.Add(new ChatMessage("assistant", WelcomeText));
        StatusMessage = "已清空对话，模型不再记得前面的内容。";
    }

    // ---- 上下文维护 ----

    /// <summary>把这一轮的新消息接到历史后面（不改动历史本身，失败时可以直接丢弃）。</summary>
    private List<AiChatMessage> WithPending(AiChatMessage pending)
    {
        var list = new List<AiChatMessage>(_context.Count + 1);
        list.AddRange(_context);
        list.Add(pending);
        return list;
    }

    /// <summary>展示回复，并按「模型是否真的参与」决定是否进上下文。</summary>
    private void AppendReply(AiResult result, string? userText = null)
    {
        if (result.FromAi)
        {
            if (!string.IsNullOrEmpty(userText)) _context.Add(AiChatMessage.User(userText!));
            _context.Add(AiChatMessage.Assistant(result.Text));
            TrimContext();
            StatusMessage = "";
        }
        else
        {
            StatusMessage = result.Error ?? "这次模型没参与，下面是本地规则给出的结果。";
        }

        Messages.Add(new ChatMessage("assistant", result.Text));
    }

    private void TrimContext()
    {
        while (_context.Count > MaxContextMessages) _context.RemoveAt(0);

        long total = 0;
        foreach (var m in _context) total += m.Content.Length;
        while (total > MaxContextChars && _context.Count > 1)
        {
            total -= _context[0].Content.Length;
            _context.RemoveAt(0);
        }
    }

    private void RefreshCommandStates()
    {
        OnPropertyChanged(nameof(AiEnabled));
        (_sendCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (_crashCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (_translateCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (_recommendCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (_summaryCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (_clearCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }
}
