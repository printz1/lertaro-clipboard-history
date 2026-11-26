namespace Lertaro.Plugins.ClipboardHistory;

/// <summary>
/// 搜索词解析：把输入拆成"结构化条件"与"内容关键词"。
///
/// 语义（检索、筛选面板、行内高亮共用同一份解析结果，避免"搜到了却没高亮"这类不一致）：
///   - 空格分隔的多个词是 **AND**：`合同 2026` 只留同时含这两个词的条目；
///   - `from:应用名` 是来源条件，可多个（AND）；
///   - `type:文本|图片|文件` 过滤条目类型（同义写法 text/image/file）；
///   - `fav:yes|no` 只看收藏 / 只看未收藏；
///   - `after:2026-11-01` / `before:2026-11-30` 按日期过滤（含当天）；
///   - 其余 token 一律作为内容关键词。
///   - 冒号支持全角（：）；日期也接受 `2026/11/01`。
///
/// 只写结构化条件（如 `type:image`）时同样生效 —— 不会退化成"返回最新 N 条"。
/// </summary>
internal sealed class ClipboardSearchQuery
{
    private const int MaxKeywords = 12;

    private ClipboardSearchQuery(
        List<string> sourceTerms,
        List<string> keywords,
        ClipboardEntryKind? kind,
        bool? favorite,
        DateTime? after,
        DateTime? before)
    {
        SourceTerms = sourceTerms;
        Keywords = keywords;
        Kind = kind;
        Favorite = favorite;
        After = after;
        Before = before;
    }

    /// <summary>来源条件（已去重、保序）。</summary>
    internal IReadOnlyList<string> SourceTerms { get; }

    /// <summary>内容关键词（已去重、保序、上限 12 个）。</summary>
    internal IReadOnlyList<string> Keywords { get; }

    /// <summary>`type:` 指定的条目类型；null = 不限。</summary>
    internal ClipboardEntryKind? Kind { get; }

    /// <summary>`fav:` 指定的收藏状态；null = 不限。</summary>
    internal bool? Favorite { get; }

    /// <summary>`after:`（含当天 00:00）；null = 不限。</summary>
    internal DateTime? After { get; }

    /// <summary>`before:`（含当天 23:59:59.999）；null = 不限。</summary>
    internal DateTime? Before { get; }

    /// <summary>没有任何有效条件。</summary>
    internal bool IsEmpty => SourceTerms.Count == 0
        && Keywords.Count == 0
        && Kind is null
        && Favorite is null
        && After is null
        && Before is null;

    /// <summary>是否带结构化条件（类型 / 收藏 / 日期）。</summary>
    internal bool HasClauses => Kind is not null || Favorite is not null || After is not null || Before is not null;

    internal static ClipboardSearchQuery Parse(string? filter)
    {
        var source = new List<string>();
        var keywords = new List<string>();
        ClipboardEntryKind? kind = null;
        bool? favorite = null;
        DateTime? after = null;
        DateTime? before = null;

        if (!string.IsNullOrWhiteSpace(filter))
        {
            // null 分隔符 = 按任意空白切分（含制表符、全角空格）
            foreach (var raw in filter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.Trim().Replace('：', ':');
                if (token.Length == 0)
                {
                    continue;
                }

                if (TryTakeValue(token, "from", out var fromValue))
                {
                    if (fromValue.Length > 0 && !source.Contains(fromValue, StringComparer.OrdinalIgnoreCase))
                    {
                        source.Add(fromValue);
                    }

                    continue;
                }

                if (TryTakeValue(token, "type", out var typeValue))
                {
                    kind = ParseKind(typeValue) ?? kind;
                    continue;
                }

                if (TryTakeValue(token, "fav", out var favValue))
                {
                    favorite = ParseBool(favValue) ?? favorite;
                    continue;
                }

                if (TryTakeValue(token, "after", out var afterValue))
                {
                    after = ParseDate(afterValue, endOfDay: false) ?? after;
                    continue;
                }

                if (TryTakeValue(token, "before", out var beforeValue))
                {
                    before = ParseDate(beforeValue, endOfDay: true) ?? before;
                    continue;
                }

                if (keywords.Count < MaxKeywords && !keywords.Contains(token, StringComparer.OrdinalIgnoreCase))
                {
                    keywords.Add(token);
                }
            }
        }

        return new ClipboardSearchQuery(source, keywords, kind, favorite, after, before);
    }

    /// <summary>关键词是否全部命中（AND）。空关键词集合视为命中。</summary>
    internal static bool MatchesAll(string haystack, IReadOnlyList<string> keywords)
    {
        if (keywords.Count == 0)
        {
            return true;
        }

        if (string.IsNullOrEmpty(haystack))
        {
            return false;
        }

        for (var i = 0; i < keywords.Count; i++)
        {
            if (haystack.IndexOf(keywords[i], StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>关键词在文本里首次出现的位置；都没有则 -1。用于长文本的摘要定位。</summary>
    internal static int FirstMatchIndex(string text, IReadOnlyList<string> keywords)
    {
        if (string.IsNullOrEmpty(text))
        {
            return -1;
        }

        var best = -1;
        for (var i = 0; i < keywords.Count; i++)
        {
            var at = text.IndexOf(keywords[i], StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && (best < 0 || at < best))
            {
                best = at;
            }
        }

        return best;
    }

    /// <summary>条目是否满足结构化条件（类型 / 收藏 / 日期）。</summary>
    internal bool Matches(ClipboardIndexEntry entry)
    {
        if (Kind is not null && entry.Kind != Kind)
        {
            return false;
        }

        if (Favorite is not null && entry.IsFavorite != Favorite)
        {
            return false;
        }

        if (After is not null && entry.CreatedAt < After)
        {
            return false;
        }

        if (Before is not null && entry.CreatedAt > Before)
        {
            return false;
        }

        return true;
    }

    /// <summary>拆出 `前缀:值`；前缀大小写不敏感，值允许为空（视为无效，调用方忽略）。</summary>
    private static bool TryTakeValue(string token, string prefix, out string value)
    {
        value = string.Empty;
        var head = prefix.Length + 1;
        if (token.Length <= head)
        {
            return false;
        }

        if (!token.StartsWith(prefix + ":", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        value = token[head..].Trim();
        return true;
    }

    private static ClipboardEntryKind? ParseKind(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "text" or "txt" or "文本" => ClipboardEntryKind.Text,
            "image" or "img" or "图片" => ClipboardEntryKind.Image,
            "file" or "files" or "文件" => ClipboardEntryKind.File,
            _ => null
        };
    }

    private static bool? ParseBool(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "yes" or "true" or "1" or "on" or "是" => true,
            "no" or "false" or "0" or "off" or "否" => false,
            _ => null
        };
    }

    private static DateTime? ParseDate(string value, bool endOfDay)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var normalized = value.Replace('/', '-');
        if (!DateTime.TryParse(normalized, out var parsed))
        {
            return null;
        }

        // after: 从当天 00:00 起算；before: 含当天，取 23:59:59.999
        return endOfDay
            ? parsed.Date.AddDays(1).AddTicks(-1)
            : parsed.Date;
    }
}
