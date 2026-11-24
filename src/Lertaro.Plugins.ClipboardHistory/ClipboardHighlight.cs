namespace Lertaro.Plugins.ClipboardHistory;

/// <summary>
/// 命中高亮的纯计算部分：给定文本和关键词，算出要高亮的字符区间。
///
/// 单独拆出来的理由：这段逻辑原先埋在 <see cref="ClipboardPanel"/> 的 UI 代码里，
/// 既跟 WPF 的 Run 拼装混在一起，也没办法被 tests/StoreProbe 覆盖 ——
/// 区间合并、大小写、重叠这类边界只能靠手点面板验证。拆成纯函数后可回归测试。
/// </summary>
internal static class ClipboardHighlight
{
    /// <summary>单次最多标记的区间数。整屏就 150 行，再多也没有视觉意义。</summary>
    internal const int MaxRanges = 64;

    /// <summary>摘要两侧预留的字符数（前 / 后）。</summary>
    internal const int SnippetLead = 24;

    internal const int SnippetTail = 66;

    /// <summary>
    /// 算出所有关键词在文本里的命中区间，已排序并合并重叠/相邻段
    /// （相邻段不合并会让两个 Run 之间出现一道接缝，底色看着断成两块）。
    /// 大小写不敏感：调用方的检索就是 OrdinalIgnoreCase，这里必须一致。
    /// </summary>
    internal static List<(int Start, int End)> Ranges(string? text, IReadOnlyList<string> tokens)
    {
        var ranges = new List<(int Start, int End)>();
        if (string.IsNullOrEmpty(text) || tokens.Count == 0)
        {
            return ranges;
        }

        foreach (var token in tokens)
        {
            if (string.IsNullOrEmpty(token))
            {
                continue;
            }

            var from = 0;
            while (from < text.Length && ranges.Count < MaxRanges)
            {
                var at = text.IndexOf(token, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    break;
                }

                ranges.Add((at, at + token.Length));
                from = at + Math.Max(1, token.Length);
            }
        }

        if (ranges.Count == 0)
        {
            return ranges;
        }

        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));

        var merged = new List<(int Start, int End)>(ranges.Count);
        foreach (var range in ranges)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                if (range.Start <= last.End)
                {
                    merged[^1] = (last.Start, Math.Max(last.End, range.End));
                    continue;
                }
            }

            merged.Add(range);
        }

        return merged;
    }

    /// <summary>文本里是否至少命中一个关键词（用于判断是否需要改用摘要）。</summary>
    internal static bool HasHit(string? text, IReadOnlyList<string> tokens)
    {
        if (string.IsNullOrEmpty(text) || tokens.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            if (!string.IsNullOrEmpty(tokens[i])
                && text.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 取第一个命中点前后各一段作为摘要，两侧截断处补省略号。
    /// 换行会破坏"行高恒定"的约定，统一压成空格。
    /// 返回 null 表示全文里根本没命中（此时调用方保留原文预览即可）。
    /// </summary>
    internal static string? Snippet(string? full, IReadOnlyList<string> tokens)
    {
        if (string.IsNullOrEmpty(full))
        {
            return null;
        }

        var at = ClipboardSearchQuery.FirstMatchIndex(full, tokens);
        if (at < 0)
        {
            return null;
        }

        var start = Math.Max(0, at - SnippetLead);
        var end = Math.Min(full.Length, at + SnippetTail);
        var snippet = ClipboardIndexEntry.SanitizeLine(full[start..end]);

        if (start > 0)
        {
            snippet = "…" + snippet;
        }

        if (end < full.Length)
        {
            snippet += "…";
        }

        return snippet;
    }
}
