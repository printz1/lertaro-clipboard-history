using System.IO;
using System.Windows.Media;
using Lertaro.PluginSdk;
using Lertaro.PluginSdk.Abstractions;
using Lertaro.PluginSdk.Abstractions.Plugins;
using Lertaro.PluginSdk.Services;

namespace Lertaro.Plugins.ClipboardHistory;

/// <summary>
/// 剪贴板历史插件入口。
/// 触发词：cb / clip，后面可跟关键词过滤，例如 "clip token"。
/// 回车即把该条内容复制回剪贴板（交给宿主执行，ActionType = Copy）。
/// 全局热键（默认 Ctrl+Shift+V）直接打开搜索窗并预填 cb，等价于 Win+V 的用法。
///
/// 线程约定：本类的所有方法都在宿主 UI 线程上被调用，只读内存索引，
/// 绝不碰剪贴板 —— 剪贴板的读取全在 ClipboardListener 自己的线程上完成。
/// </summary>
public sealed class ClipboardHistoryPlugin : IPlugin, IInstantResultProvider, IActionProvider, IConfigurable, ITranslationProvider
{
    private const int MaxResults = 30;
    private const int FuzzyScanLimit = 1500;

    /// <summary>持久化轮询间隔：内容变化后最迟 5 秒落盘。</summary>
    private const int PersistIntervalMs = 5000;

    private static readonly object InitGate = new();
    private static ClipboardStore? _store;
    private static ClipboardListener? _listener;
    private static ClipboardPoller? _poller;
    private static ClipboardSettings? _stagedSettings;
    private static IReadOnlyList<string>? _supportedCultures;
    private static System.Threading.Timer? _persistTimer;

    /// <summary>供面板读取当前历史（面板是插件的一部分，同进程内直接取）。</summary>
    internal static ClipboardStore? Store => _store;

    public string Name => Localized("ClipboardHistoryPlugin_Name", "剪贴板历史");

    public string Description => Localized(
        "ClipboardHistoryPlugin_Description",
        "记录复制过的文本、图片与文件，输入 cb 或 clip 调用；支持多关键词组合搜索、收藏常驻与连续粘贴队列。");

    public string WebsiteUrl => string.Empty;

    public string WebsiteLabel => string.Empty;

    /// <summary>
    /// 插件显示名/描述的本地化（对照开发指南：ITranslationProvider 也负责插件自身文案）。
    /// 键缺失或翻译尚未加载时回退到中文原文，避免界面显示成裸键名。
    /// </summary>
    private static string Localized(string key, string fallback)
    {
        try
        {
            var value = TranslationService.Get(key);
            return string.IsNullOrWhiteSpace(value)
                || string.Equals(value, key, StringComparison.Ordinal)
                ? fallback
                : value;
        }
        catch
        {
            return fallback;
        }
    }

    public ClipboardHistoryPlugin()
    {
        EnsureStarted();
    }

    /// <summary>
    /// 宿主在加载阶段可能多次实例化插件，因此后台监听做成进程级单例。
    /// 构造过程必须极快：只建对象和线程，不等待、不读剪贴板、不加载历史。
    /// </summary>
    private static void EnsureStarted()
    {
        lock (InitGate)
        {
            if (_store is not null)
            {
                return;
            }

            var settings = ClipboardSettings.Current;

            // 保留天数 0 表示关闭时效淘汰
            var maxAge = settings.RetentionDays <= 0
                ? TimeSpan.MaxValue
                : TimeSpan.FromDays(settings.RetentionDays);

            var historyPath = Path.Combine(ClipboardSettings.SettingsDirectory, "history.json");

            // 收藏独立存储：不受保留策略与"重启保留历史"开关影响，永远都在
            var marksPath = Path.Combine(ClipboardSettings.SettingsDirectory, "marks.json");

            // 历史持久化（P2）：启动时从快照恢复文本全文与图片引用；
            // 关闭持久化时保持旧行为（重启清空），但**标记数据仍然恢复**。
            // LoadOrCreate 自己抛异常绝不能带崩插件构造器 —— 退回空库，旧快照留在磁盘上不动。
            try
            {
                _store = ClipboardStore.LoadOrCreate(
                    settings.MaxEntries,
                    maxAge,
                    historyPath,
                    marksPath,
                    loadHistory: settings.PersistHistory);
            }
            catch (Exception ex)
            {
                ClipboardListener.Log("history restore crashed, starting empty: " + ex, LogLevel.Error);
                _store = new ClipboardStore(settings.MaxEntries, maxAge);
            }

            // ctor 期的日志宿主接不住（logger 未接线），恢复结果挂到首次捕获时再报
            var initSummary = (settings.PersistHistory ? "restored from snapshot; " : "persistence off; ")
                + "store#" + _store.InstanceId + " entries=" + _store.Count;

            // 清扫孤儿图片：名单来自恢复后的索引；持久化关闭时名单为空（全清，与旧行为一致）
            System.Threading.Tasks.Task.Run(() => ClipboardImageCache.SweepCache(_store.ReferencedImagePaths()));

            // 内容变化后 5 秒合并落盘，避免每条复制都写几 MB 的 JSON。
            // 定时器**始终**创建：设置里"保留历史"是个可以在运行期切换的开关，
            // 关着就不建定时器会导致重新打开后要重启宿主才生效；
            // 而且收藏（marks.json）本来就不受这个开关影响，任何时候都该落盘。
            _persistTimer = new System.Threading.Timer(
                _ =>
                {
                    try
                    {
                        var store = _store;
                        if (store is null || !store.Dirty)
                        {
                            return;
                        }

                        var persistHistory = ClipboardSettings.Current.PersistHistory;

                        // 空库不覆盖非空快照：万一恢复环节出了岔子（或出现第二份
                        // 插件实例），不能让一份空数据把用户的历史抹掉。
                        if (persistHistory && store.Count == 0 && File.Exists(historyPath))
                        {
                            ClipboardListener.Log("persist skipped: store is empty but a snapshot exists on disk", LogLevel.Warn);
                            return;
                        }

                        // 收藏数据始终落盘（不受历史保留设置影响）
                        store.Persist(persistHistory ? historyPath : null, marksPath);
                    }
                    catch (Exception ex)
                    {
                        ClipboardListener.Log("persist tick failed: " + ex.Message, LogLevel.Warn);
                    }
                },
                null,
                PersistIntervalMs,
                PersistIntervalMs);

            try
            {
                if (!IsComponentEnabled())
                {
                    ClipboardListener.Log("component disabled by host settings, monitor not started", LogLevel.Info);
                    return;
                }

                // 5.8 双进程抢热键根治：App 和 hook 都会实例化本插件并尝试注册 Win+V，
                // 而 RegisterHotKey 全局唯一、先到先得 —— hook 抢到时面板在无宿主环境里
                // 弹不出来（PluginWindow XAML 的 ResourceDictionary.Source 解析失败，
                // XamlParseException，实测 hook.log 多次 Error），表现为"Win+V 失效"。
                // 热键归 App：App 有完整宿主环境（Application.Current/主题/logger），
                // 面板永远正常；hook 进程判定 = Application.Current 为空，只保留监听本职。
                var isHookProcess = System.Windows.Application.Current is null;
                var hotkeyText = isHookProcess ? null : ClipboardSettings.Current.Hotkey;

                var listener = new ClipboardListener(
                    _store,
                    () => ClipboardSettings.Current.PauseCapture,
                    hotkeyText,
                    isHookProcess ? null : () => ClipboardHotkeyAction.Invoke("global hotkey"),
                    initSummary);

                if (listener.Start(TimeSpan.FromMilliseconds(750)))
                {
                    _listener = listener;
                    ClipboardListener.Log(
                        "event-driven listener started (AddClipboardFormatListener, no polling)",
                        LogLevel.Info);

                    if (!string.IsNullOrWhiteSpace(ClipboardSettings.Current.Hotkey) && !listener.HotkeyRegistered)
                    {
                        ClipboardListener.Log(
                            "hotkey '" + ClipboardSettings.Current.Hotkey + "' is not active; pick another combination in the plugin settings",
                            LogLevel.Warn);
                    }

                    // ctor 期的日志会被丢（宿主 logger 未接线），热键注册结果延迟到
                    // 运行期再报一次 —— 两个进程各报一条，随时可从日志确认热键归属
                    var listenerRef = listener;
                    var reportedHotkey = hotkeyText ?? "(none, hook process)";
                    new System.Threading.Timer(
                        _ => ClipboardListener.Log(
                            "hotkey status: " + reportedHotkey + " registered=" + listenerRef.HotkeyRegistered,
                            LogLevel.Info),
                        null,
                        3000,
                        System.Threading.Timeout.Infinite);
                }
                else
                {
                    listener.Dispose();
                    _poller = new ClipboardPoller(_store, () => ClipboardSettings.Current.PauseCapture);
                    ClipboardListener.Log("listener unavailable, fell back to sequence-number polling", LogLevel.Warn);
                }
            }
            catch (Exception ex)
            {
                ClipboardListener.Log("failed to start clipboard monitor: " + ex, LogLevel.Error);
            }
        }
    }

    private static bool IsComponentEnabled()
    {
        try
        {
            return PluginSettingsService.IsComponentEnabled(
                "Lertaro.Plugins.ClipboardHistory.dll",
                nameof(IInstantResultProvider),
                nameof(ClipboardHistoryPlugin));
        }
        catch
        {
            // 宿主未注册回调时按启用处理
            return true;
        }
    }

    public IEnumerable<InstantResultItem> GetInstantResults(string query)
    {
        var store = _store;
        if (store is null)
        {
            return [];
        }

        var text = query?.Trim() ?? string.Empty;
        if (!TrySplitTrigger(text, out var filter))
        {
            return [];
        }

        var total = store.Count;
        if (total == 0)
        {
            return
            [
                new InstantResultItem
                {
                    Title = "剪贴板历史为空",
                    Description = "还没抓到内容；复制一段文本后再试",
                    ActionType = "None"
                }
            ];
        }

        var matched = store.Search(
            string.IsNullOrEmpty(filter) ? null : filter,
            MaxResults,
            IsMatch,
            FuzzyScanLimit);

        if (matched.Count == 0)
        {
            return
            [
                new InstantResultItem
                {
                    Title = "没有匹配的记录",
                    Description = "共 " + total + " 条历史，换个关键词试试",
                    ActionType = "None"
                }
            ];
        }

        var results = new List<InstantResultItem>(matched.Count);
        foreach (var entry in matched)
        {
            var fullText = store.TryGetText(entry.Id);
            if (string.IsNullOrEmpty(fullText))
            {
                // 全文已被淘汰：不给出无法复制的空结果
                continue;
            }

            results.Add(new InstantResultItem
            {
                Title = entry.Preview,
                Description = entry.Subtitle,
                ActionType = "Copy",
                ActionArgument = fullText
            });
        }

        return results;
    }

    public bool[]? GetHighlightMask(string text, string query)
    {
        try
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            if (!TrySplitTrigger(query?.Trim() ?? string.Empty, out var filter) || string.IsNullOrEmpty(filter))
            {
                return null;
            }

            // 与面板同一套解析：空格分隔是 AND，关键词各自高亮。
            // 以前把整个过滤串当一个模糊 needle 交给宿主，多关键词时（"cb 合同 2026"）
            // 高亮会整排失效或错位，跟面板里的行为不一致。
            var keywords = ClipboardSearchQuery.Parse(filter).Keywords;
            if (keywords.Count == 0)
            {
                return null;
            }

            if (keywords.Count == 1)
            {
                return FuzzyMatchService.GetHighlightMask(text, keywords[0]);
            }

            var mask = new bool[text.Length];
            var any = false;

            foreach (var keyword in keywords)
            {
                var ranges = ClipboardHighlight.Ranges(text, [keyword]);
                if (ranges.Count > 0)
                {
                    foreach (var (start, end) in ranges)
                    {
                        for (var i = start; i < end && i < mask.Length; i++)
                        {
                            mask[i] = true;
                            any = true;
                        }
                    }

                    continue;
                }

                // 精确没命中时再退回宿主的模糊掩码：宿主可能是按模糊匹配把这行留下的，
                // 一个字符都不亮会让人以为结果错了。
                var fuzzy = FuzzyMatchService.GetHighlightMask(text, keyword);
                if (fuzzy is null || fuzzy.Length != text.Length)
                {
                    continue;
                }

                for (var i = 0; i < fuzzy.Length; i++)
                {
                    if (fuzzy[i])
                    {
                        mask[i] = true;
                        any = true;
                    }
                }
            }

            return any ? mask : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>识别触发词并取出过滤词（触发词可在配置面板里改）。"cb foo" -> filter = "foo"。</summary>
    private static bool TrySplitTrigger(string query, out string filter)
    {
        filter = string.Empty;

        if (query.Length == 0)
        {
            return false;
        }

        foreach (var keyword in ClipboardSettings.Current.TriggerKeywords)
        {
            if (query.Equals(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (query.Length > keyword.Length
                && query.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)
                && char.IsWhiteSpace(query[keyword.Length]))
            {
                filter = query[(keyword.Length + 1)..].Trim();
                return true;
            }
        }

        return false;
    }

    private static bool IsMatch(string filter, string text)
    {
        try
        {
            return FuzzyMatchService.IsMatch(filter, text);
        }
        catch
        {
            return text.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- IActionProvider：全局热键 / Ctrl+O 动作菜单 ----
    // 注意：动作必须由 IActionProvider.GetActions() 交出去，宿主才会读它的 Hotkey；
    // 只把 ISearchResultAction 实现在插件类上，宿主发现不了（这就是早期"按了没反应"的原因）。

    private static readonly ClipboardOpenAction OpenAction = new();

    public IEnumerable<ISearchResultAction> GetActions() => [OpenAction];

    public IEnumerable<IDynamicActionProvider> GetDynamicActionProviders() => [];

    // ---- IConfigurable：设置面板 ----

    /// <summary>
    /// 面板打开时给出一份设置副本，GetValue/SetValue 全在这份副本上操作；
    /// 只有 OnSave 才写回并落盘，OnRollback 直接丢弃 —— 改错不会留痕。
    /// </summary>
    public PluginConfigSchema GetConfigSchema()
    {
        var current = ClipboardSettings.Current;
        _stagedSettings = current.Clone();

        return ClipboardConfigSchema.Build(
            current,
            _stagedSettings,
            onSave: ApplyStagedSettings,
            onRollback: () =>
            {
                _stagedSettings = null;
                ClipboardListener.Log("settings changes discarded by user", LogLevel.Debug);
            });
    }

    private static void ApplyStagedSettings()
    {
        var staged = _stagedSettings;
        _stagedSettings = null;

        if (staged is null)
        {
            return;
        }

        var current = ClipboardSettings.Current;
        current.ApplyFrom(staged);

        // 热键立刻重注册，用户不用为了改键而重启宿主
        var applied = _listener?.UpdateHotkey(current.Hotkey) ?? false;

        // 条数上限与保留天数也即时生效：改造前它们只在启动时读一次，
        // 用户改完看不到任何变化，只能重启宿主 —— 存储层已支持热更新。
        try
        {
            var maxAge = current.RetentionDays <= 0
                ? TimeSpan.MaxValue
                : TimeSpan.FromDays(current.RetentionDays);
            _store?.ApplyLimits(current.MaxEntries, maxAge);
        }
        catch (Exception ex)
        {
            ClipboardListener.Log("apply limits failed: " + ex.Message, LogLevel.Warn);
        }

        ClipboardListener.Log(
            "settings applied -> hotkey=" + current.Hotkey
            + (applied ? " (re-registered live)" : " (will take effect on next start)")
            + ", keywords=" + string.Join("/", current.TriggerKeywords)
            + ", maxEntries=" + current.MaxEntries
            + ", retentionDays=" + current.RetentionDays
            + ", pause=" + current.PauseCapture
            + ", captureImages=" + current.CaptureImages
            + ", maxImageMB=" + current.MaxImageMB
            + ", persistHistory=" + current.PersistHistory
            + ", hoverPreview=" + current.HoverPreview
            + " (limits applied live)",
            LogLevel.Info);
    }

    // ---- ITranslationProvider：配置面板的多语言 ----

    public IReadOnlyList<string> SupportedCultures
    {
        get
        {
            if (_supportedCultures is not null)
            {
                return _supportedCultures;
            }

            try
            {
                _supportedCultures = TranslationService.GetSupportedCultures(typeof(ClipboardHistoryPlugin).Assembly);
            }
            catch (Exception ex)
            {
                ClipboardListener.Log("culture discovery failed: " + ex.Message, LogLevel.Warn);
                _supportedCultures = ["zh-CN", "en-US"];
            }

            return _supportedCultures;
        }
    }

    public IReadOnlyDictionary<string, string> GetTranslations(string cultureName)
    {
        try
        {
            return TranslationService.LoadEmbeddedTranslations(
                typeof(ClipboardHistoryPlugin).Assembly,
                cultureName,
                nameof(ClipboardHistoryPlugin));
        }
        catch (Exception ex)
        {
            ClipboardListener.Log("translation load failed for " + cultureName + ": " + ex.Message, LogLevel.Warn);
            return new Dictionary<string, string>();
        }
    }
}
