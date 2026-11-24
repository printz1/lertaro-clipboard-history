namespace Lertaro.Plugins.ClipboardHistory;

/// <summary>
/// 搜索词解析：把输入拆成"来源条件"与"内容关键词"两组。
///
/// 语义（与检索和行内高亮共用同一份解析结果，避免"搜到了却没高亮"这类不一致）：
///   - 空格分隔的多个词是 **AND**：`合同 2026` 只留同时含这两个词的条目；
///   - `from:应用名` 是来源条件，可多个（AND），支持全角冒号；
///   - 其余 token 一律作为内容关键词。
/// </summary>
internal sealed class ClipboardSearchQuery
{
    private const int MaxKeywords = 12;

    private ClipboardSearchQuery(List<string> sourceTerms, List<string> keywords)
    {
        SourceTerms = sourceTerms;
        Keywords = keywords;
    }

    /// <summary>来源条件（已去重、保序）。</summary>
    internal IReadOnlyList<string> SourceTerms { get; }

    /// <summary>内容关键词（已去重、保序、上限 12 个）。</summary>
    internal IReadOnlyList<string> Keywords { get; }

    internal bool IsEmpty => SourceTerms.Count == 0 && Keywords.Count == 0;

    internal static ClipboardSearchQuery Parse(string? filter)
    {
        var source = new List<string>();
        var keywords = new List<string>();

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

                if (token.Length > 5 && token.StartsWith("from:", StringComparison.OrdinalIgnoreCase))
                {
                    var term = token[5..].Trim();
                    if (term.Length > 0 && !source.Contains(term, StringComparer.OrdinalIgnoreCase))
                    {
                        source.Add(term);
                    }

                    continue;
                }

                if (keywords.Count < MaxKeywords && !keywords.Contains(token, StringComparer.OrdinalIgnoreCase))
                {
                    keywords.Add(token);
                }
            }
        }

        return new ClipboardSearchQuery(source, keywords);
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
}
