using System.IO;

namespace Lertaro.Plugins.ClipboardHistory;

/// <summary>队列条目的种类。跟历史条目一致，但队列自己持有负载快照。</summary>
internal enum ClipboardQueueKind
{
    Text,
    File,
    Image
}

/// <summary>
/// 队列里的一条。**持有内容快照而不是条目 id**：历史会被淘汰，
/// 队列里的东西必须还在 —— 否则"排好队却发现粘不出来"。
/// </summary>
internal sealed class ClipboardQueueItem
{
    internal ClipboardQueueKind Kind { get; init; }

    internal string Preview { get; init; } = string.Empty;

    /// <summary>文本正文，或文件条目的换行分隔路径清单。</summary>
    internal string? Text { get; init; }

    internal string? ImagePath { get; init; }

    internal DateTime EnqueuedAt { get; init; } = DateTime.Now;

    internal string? SourceLabel { get; init; }

    internal string Subtitle
    {
        get
        {
            var size = Kind switch
            {
                ClipboardQueueKind.Image => "图片",
                ClipboardQueueKind.File => (Text?.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length ?? 0) + " 个文件",
                _ => (Text?.Length ?? 0).ToString("N0") + " 字符"
            };

            var text = EnqueuedAt.ToString("HH:mm:ss") + "  ·  " + size;
            return string.IsNullOrEmpty(SourceLabel) ? text : text + "  ·  " + SourceLabel;
        }
    }
}

/// <summary>
/// 连续粘贴队列（FIFO / LIFO）。
///
/// 刻意**不做全局键盘钩子自动连续粘贴**：那需要在每个应用里注入 Ctrl+V，
/// 内容一旦含换行，粘进终端就是直接执行命令 —— 代价远大于便利。
/// 这里采用"单步出队"：每次只把队首写进剪贴板并关闭面板，
/// 用户自己按一次 Ctrl+V；队列记住进度，下次打开继续下一条。
/// 一个条目两次按键（热键 + Enter），不用再重新搜索。
///
/// 队列只活在本次会话内存里：它是"这一批要搬的数据"，不是长期存储 ——
/// 需要长期保存的东西应该收藏。
/// </summary>
internal static class ClipboardPasteQueue
{
    /// <summary>队列上限。满了丢最早的，不拒收新内容 —— 队列是临时工作区。</summary>
    internal const int Capacity = 100;

    private static readonly object Gate = new();
    private static readonly List<ClipboardQueueItem> Items = [];

    /// <summary>false = FIFO（先入先出），true = LIFO（后入先出，适合来回搬同一段）。</summary>
    internal static bool Lifo { get; set; }

    internal static int Count
    {
        get
        {
            lock (Gate)
            {
                return Items.Count;
            }
        }
    }

    internal static IReadOnlyList<ClipboardQueueItem> Snapshot()
    {
        lock (Gate)
        {
            return [.. Items];
        }
    }

    /// <summary>入队。重复内容不重复入队（返回 false）。</summary>
    internal static bool Enqueue(ClipboardQueueItem item)
    {
        lock (Gate)
        {
            foreach (var existing in Items)
            {
                if (existing.Kind == item.Kind
                    && string.Equals(existing.Text, item.Text, StringComparison.Ordinal)
                    && string.Equals(existing.ImagePath, item.ImagePath, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            if (Items.Count >= Capacity)
            {
                // 满了先丢最早的一条：队列是临时工作区，不能无声地拒绝新内容
                Items.RemoveAt(0);
            }

            Items.Add(item);
            return true;
        }
    }

    /// <summary>按当前顺序取下一条（并移除）。空队列返回 null。</summary>
    internal static ClipboardQueueItem? Take()
    {
        lock (Gate)
        {
            if (Items.Count == 0)
            {
                return null;
            }

            var index = Lifo ? Items.Count - 1 : 0;
            var item = Items[index];
            Items.RemoveAt(index);
            return item;
        }
    }

    /// <summary>移出指定的一条（右键"从队列移除"）。</summary>
    internal static bool Remove(ClipboardQueueItem item)
    {
        lock (Gate)
        {
            return Items.Remove(item);
        }
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            Items.Clear();
        }
    }

    /// <summary>把历史条目转成队列条目。图片需要文件仍在，否则返回 null。</summary>
    internal static ClipboardQueueItem? FromEntry(ClipboardIndexEntry entry, ClipboardStore store)
    {
        if (entry.Kind == ClipboardEntryKind.Image)
        {
            if (string.IsNullOrEmpty(entry.ImagePath) || !File.Exists(entry.ImagePath))
            {
                return null;
            }

            return new ClipboardQueueItem
            {
                Kind = ClipboardQueueKind.Image,
                Preview = entry.Preview,
                ImagePath = entry.ImagePath,
                SourceLabel = entry.SourceProcess
            };
        }

        var text = store.TryGetText(entry.Id);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return new ClipboardQueueItem
        {
            Kind = entry.Kind == ClipboardEntryKind.File ? ClipboardQueueKind.File : ClipboardQueueKind.Text,
            Preview = entry.Preview,
            Text = text,
            SourceLabel = entry.SourceProcess
        };
    }
}
