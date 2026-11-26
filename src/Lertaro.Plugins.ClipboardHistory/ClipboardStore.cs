using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lertaro.PluginSdk;

namespace Lertaro.Plugins.ClipboardHistory;

/// <summary>
/// 剪贴板历史存储。三层结构，为"长期使用、条目持续增长"设计：
///   1. 索引层（常驻内存）：Cf. ClipboardIndexEntry —— 只有预览+元数据，约 2 KB/条；
///   2. 负载层：文本在 P1 的内存字典里（P2 换磁盘/SQLite，接口不变）；
///      图片是缓存目录里的 PNG 文件，字典只存路径；
///   3. 检索层：新→旧的顺序扫描 + 廉价子串预筛，命中够了就停，不做全量模糊匹配。
///
/// 三重上限，任何一维超标都会从最旧的开始淘汰（已收藏的条目豁免）：
///   条数上限、单条时效、负载总预算。
///   注意：预算单位是"字符"，图片按字节计入（1 字节 = 1 字符），文本实际占用的
///   UTF-16 内存约是字符数的 2 倍 —— 混算偏保守，只会提前淘汰，不会超用。
/// </summary>
internal sealed class ClipboardStore
{
    /// <summary>实例编号：诊断"同进程出现多份 store"用（每 new 一个自增）。</summary>
    private static int _instanceCounter;
    internal int InstanceId { get; }

    private readonly object _gate = new();

    /// <summary>
    /// 跨进程写盘互斥。Lertaro 的 App 与 hook 两个进程都会实例化本插件、各持一份 store，
    /// 各自 5 秒落盘一次。没有互斥时"后写者整份覆盖"，对方的收藏/删除就丢了。
    /// 命名用 Local\（同一登录会话内可见），不申请 Global\ 以免触发额外权限。
    /// </summary>
    private static readonly System.Threading.Mutex PersistMutex =
        new(false, @"Local\Lertaro.ClipboardHistory.Snapshot");

    private readonly List<ClipboardIndexEntry> _index = [];          // 新 → 旧
    private readonly Dictionary<ulong, ClipboardIndexEntry> _byHash = [];
    private readonly Dictionary<long, string> _payloads = [];        // 文本全文（P1：内存）
    private readonly Dictionary<long, string> _imagePayloads = [];   // 图片 PNG 路径
    private readonly List<string> _pendingImageDeletes = [];         // 淘汰的图片文件，锁外删

    /// <summary>
    /// 删除墓碑：hash → 删除时刻。双进程合并时用它表达"这条被删了"，
    /// 否则另一进程仍持有该条，下一次写盘会把它复活。
    /// 只对"创建时间早于墓碑"的条目生效 —— 删掉后又复制同样的内容属于新一轮，应当保留。
    /// </summary>
    private readonly Dictionary<ulong, long> _tombstones = [];

    /// <summary>
    /// 复活标记：hash → 撤销删除的时刻。墓碑一旦落盘，撤销删除本身也必须能跨进程表达，
    /// 否则下一次合并读回自己的墓碑又会把刚恢复的条目删掉。
    /// 判定规则：复活时刻 ≥ 墓碑时刻时墓碑作废。
    /// </summary>
    private readonly Dictionary<ulong, long> _revived = [];

    /// <summary>最近一次删除的快照，供 Ctrl+Z 撤销（只有一层）。</summary>
    private DeletedSnapshot? _lastDeleted;

    private int _capacity;
    private TimeSpan _maxAge;
    private readonly long _payloadCharBudget;

    private long _nextId = 1;
    private long _payloadChars;
    private int _favoriteCount;
    private int _version;
    private bool _dirty;
    private ClipboardIndexEntry[] _cachedSnapshot = [];
    private int _cachedVersion = -1;

    /// <summary>内容有变化且尚未落盘。由持久化定时器轮询消费。</summary>
    internal bool Dirty
    {
        get
        {
            lock (_gate)
            {
                return _dirty;
            }
        }
    }

    internal ClipboardStore(
        int capacity,
        TimeSpan maxAge,
        long payloadCharBudget = 64L * 1024 * 1024)
    {
        InstanceId = Interlocked.Increment(ref _instanceCounter);
        _capacity = Math.Max(1, capacity);
        // 0 或负数 = 不限时（TimeSpan.MaxValue）。必须归一化：
        // 否则 TimeSpan.Zero 会被 Trim 解释为"全部立即过期"，把非收藏记录清空。
        _maxAge = maxAge <= TimeSpan.Zero ? TimeSpan.MaxValue : maxAge;
        _payloadCharBudget = Math.Max(1024, payloadCharBudget);
    }

    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _index.Count;
            }
        }
    }

    internal int Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <summary>全文总字符数，用于观察内存占用。</summary>
    internal long PayloadChars
    {
        get
        {
            lock (_gate)
            {
                return _payloadChars;
            }
        }
    }

    /// <summary>
    /// 写入一条记录。重复内容提到最前，不新增条目。
    /// 返回是否为新内容。
    /// </summary>
    internal bool Add(string text, string? sourceProcess)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var hash = ClipboardIndexEntry.HashOf(text);
        bool added;

        lock (_gate)
        {
            if (_byHash.TryGetValue(hash, out var existing))
            {
                var index = _index.IndexOf(existing);
                if (index > 0)
                {
                    _index.RemoveAt(index);
                    _index.Insert(0, existing);
                    _version++;
                    _dirty = true;
                }

                DeletePendingImages();
                return false;
            }

            var entry = new ClipboardIndexEntry(_nextId++, text, sourceProcess, DateTime.Now);
            _index.Insert(0, entry);
            _byHash[hash] = entry;
            _payloads[entry.Id] = text;
            _payloadChars += text.Length;

            Trim();
            _version++;
            _dirty = true;
            added = true;
        }

        DeletePendingImages();
        return added;
    }

    /// <summary>取全文。P1 直接从内存字典取；P2 换成磁盘读取时签名不变。图片条目返回 null。</summary>
    internal string? TryGetText(long id)
    {
        lock (_gate)
        {
            return _payloads.TryGetValue(id, out var text) ? text : null;
        }
    }

    /// <summary>
    /// 写入一条文件记录。负载是换行分隔的路径清单（体积小，与文本共用负载层）。
    /// 哈希由调用方对清单字符串计算；返回 false 表示重复，旧条目已置顶。
    /// </summary>
    internal bool AddFiles(string pathList, ulong hash, int fileCount, string? sourceProcess)
    {
        bool added;

        lock (_gate)
        {
            if (_byHash.TryGetValue(hash, out var existing))
            {
                var index = _index.IndexOf(existing);
                if (index > 0)
                {
                    _index.RemoveAt(index);
                    _index.Insert(0, existing);
                    _version++;
                    _dirty = true;
                }

                return false;
            }

            var entry = new ClipboardIndexEntry(_nextId++, hash, fileCount, pathList, sourceProcess, DateTime.Now);
            _index.Insert(0, entry);
            _byHash[hash] = entry;
            _payloads[entry.Id] = pathList;
            _payloadChars += pathList.Length;

            Trim();
            _version++;
            _dirty = true;
            added = true;
        }

        DeletePendingImages();
        return added;
    }

    /// <summary>取图片的 PNG 文件路径。文本条目返回 null。</summary>
    internal string? TryGetImagePath(long id)
    {
        lock (_gate)
        {
            return _imagePayloads.TryGetValue(id, out var path) ? path : null;
        }
    }

    /// <summary>
    /// 历史里出现过的全部来源进程名（去重、按名称排序）。
    /// 供面板的来源下拉筛选器填充选项。
    /// </summary>
    internal List<string> SourceProcesses()
    {
        lock (_gate)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _index)
            {
                if (!string.IsNullOrEmpty(entry.SourceProcess))
                {
                    set.Add(entry.SourceProcess!);
                }
            }

            var list = set.ToList();
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }
    }

    /// <summary>
    /// 写入一条图片记录。哈希由调用方对原始剪贴板字节计算 —— 同一张图重复复制去重并置顶。
    /// 返回 false 表示与已有条目重复，调用方应删除刚落盘的 PNG 文件。
    /// </summary>
    internal bool AddImage(
        string imagePath,
        ulong hash,
        int pixelWidth,
        int pixelHeight,
        long payloadBytes,
        string? sourceProcess)
    {
        bool added;

        lock (_gate)
        {
            if (_byHash.TryGetValue(hash, out var existing))
            {
                var index = _index.IndexOf(existing);
                if (index > 0)
                {
                    _index.RemoveAt(index);
                    _index.Insert(0, existing);
                    _version++;
                    _dirty = true;
                }

                return false;
            }

            var entry = new ClipboardIndexEntry(
                _nextId++, hash, pixelWidth, pixelHeight, payloadBytes, imagePath, sourceProcess, DateTime.Now);

            _index.Insert(0, entry);
            _byHash[hash] = entry;
            _imagePayloads[entry.Id] = imagePath;
            _payloadChars += payloadBytes;

            Trim();
            _version++;
            _dirty = true;
            added = true;
        }

        DeletePendingImages();
        return added;
    }

    /// <summary>按时间倒序索引快照。内容未变时复用同一个数组，调用方不得修改。</summary>
    internal IReadOnlyList<ClipboardIndexEntry> Snapshot()
    {
        lock (_gate)
        {
            if (_cachedVersion == _version)
            {
                return _cachedSnapshot;
            }

            _cachedSnapshot = _index.ToArray();
            _cachedVersion = _version;
            return _cachedSnapshot;
        }
    }

    /// <summary>
    /// 检索。语义：多个空格分隔的关键词取 AND（"合同 2026" = 同时含这两段），
    /// "from:应用名" 走来源匹配。解析规则见 <see cref="ClipboardSearchQuery"/>。
    ///
    /// 两级：
    ///   一级 = 在索引的 SearchText（前 600 字符）上判断关键词是否全中，命中 limit 条立即返回；
    ///   二级 = 一级没找全、且条目正文长于索引窗口时回落到全文再判断一次 ——
    ///          长文本后半段也能搜到，但探测次数有上限（FullProbeLimit），不会退化成全表全文扫描。
    /// 索引是"新→旧"，所以结果天然是最新的在前。
    /// </summary>
    internal IReadOnlyList<ClipboardIndexEntry> Search(
        string? filter,
        int limit,
        Func<string, string, bool>? fuzzyMatcher = null,
        int fuzzyScanLimit = 1500)
    {
        if (limit <= 0)
        {
            return [];
        }

        var snapshot = Snapshot();
        if (snapshot.Count == 0)
        {
            return [];
        }

        var query = ClipboardSearchQuery.Parse(filter);
        if (query.IsEmpty)
        {
            var headCount = Math.Min(limit, snapshot.Count);
            var head = new List<ClipboardIndexEntry>(headCount);
            for (var i = 0; i < headCount; i++)
            {
                head.Add(snapshot[i]);
            }

            return head;
        }

        var results = new List<ClipboardIndexEntry>(Math.Min(limit, 16));
        var fullProbes = 0;
        const int FullProbeLimit = 600;

        foreach (var entry in snapshot)
        {
            // 结构化条件（type: / fav: / after: / before:）优先：不满足的直接跳过，
            // 省掉后续的关键词比对与全文探测。
            if (!query.Matches(entry))
            {
                continue;
            }

            if (!MatchesSource(entry, query.SourceTerms))
            {
                continue;
            }

            if (query.Keywords.Count == 0)
            {
                results.Add(entry);
                if (results.Count >= limit)
                {
                    return results;
                }

                continue;
            }

            var hit = ClipboardSearchQuery.MatchesAll(entry.SearchText, query.Keywords);

            // 索引窗口外的内容：文本/文件条目有全文可查，图片没有；探测次数受限
            var needsFullProbe = entry.Kind == ClipboardEntryKind.File
                || entry.Length > ClipboardIndexEntry.SearchTextLength;
            if (!hit && needsFullProbe && fullProbes < FullProbeLimit)
            {
                fullProbes++;
                var full = TryGetTextLocked(entry.Id);
                if (full is not null)
                {
                    hit = ClipboardSearchQuery.MatchesAll(full, query.Keywords);
                }
            }

            if (!hit)
            {
                continue;
            }

            results.Add(entry);
            if (results.Count >= limit)
            {
                return results;
            }
        }

        // 模糊兜底只在"单个关键词"时启用：多关键词做模糊会放大噪音 ——
        // 用户既然写了多个词，期望的是精确收窄，不是猜。
        if (fuzzyMatcher is null || results.Count >= limit || query.Keywords.Count != 1)
        {
            return results;
        }

        var needle = query.Keywords[0];
        var seen = new HashSet<ClipboardIndexEntry>(results);
        var scanned = 0;
        foreach (var entry in snapshot)
        {
            if (scanned++ >= fuzzyScanLimit)
            {
                break;
            }

            if (!query.Matches(entry)
                || !MatchesSource(entry, query.SourceTerms)
                || entry.Kind != ClipboardEntryKind.Text
                || !seen.Add(entry))
            {
                continue;
            }

            if (fuzzyMatcher(needle, entry.SearchText))
            {
                results.Add(entry);
                if (results.Count >= limit)
                {
                    break;
                }
            }
        }

        return results;
    }

    /// <summary>来源条件匹配：全部满足才算命中（AND）。</summary>
    private static bool MatchesSource(ClipboardIndexEntry entry, IReadOnlyList<string> sourceTerms)
    {
        if (sourceTerms.Count == 0)
        {
            return true;
        }

        if (string.IsNullOrEmpty(entry.SourceProcess))
        {
            return false;
        }

        for (var i = 0; i < sourceTerms.Count; i++)
        {
            if (!entry.SourceProcess!.Contains(sourceTerms[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>取全文（加锁版）：检索期间读负载必须拿锁，捕获线程正在写 _payloads。</summary>
    private string? TryGetTextLocked(long id)
    {
        lock (_gate)
        {
            return _payloads.TryGetValue(id, out var text) ? text : null;
        }
    }

    /// <summary>清空全部历史与收藏（面板不直接暴露，供宿主/调试用）。</summary>
    internal void Clear()
    {
        lock (_gate)
        {
            var now = DateTime.Now.Ticks;
            foreach (var entry in _index)
            {
                _tombstones[entry.Hash] = now;
            }

            _index.Clear();
            _byHash.Clear();
            _payloads.Clear();
            _payloadChars = 0;
            _favoriteCount = 0;
            _pendingImageDeletes.AddRange(_imagePayloads.Values);
            _imagePayloads.Clear();
            _lastDeleted = null;
            _version++;
            _dirty = true;
        }

        DeletePendingImages();
    }

    /// <summary>
    /// 墓碑上限：只保留最近 3000 条、且不超过 90 天。
    /// 墓碑只用于"另一个进程别把删掉的条目搬回来"，双方都合并过就不再需要。
    /// </summary>
    private void PruneTombstonesLocked()
    {
        const int limit = 3000;
        if (_tombstones.Count <= limit && _revived.Count <= limit)
        {
            return;
        }

        var cutoff = DateTime.Now.AddDays(-90).Ticks;
        foreach (var stale in _tombstones.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
        {
            _tombstones.Remove(stale);
        }

        foreach (var stale in _revived.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
        {
            _revived.Remove(stale);
        }

        if (_tombstones.Count > limit)
        {
            foreach (var oldest in _tombstones.OrderBy(kv => kv.Value).Take(_tombstones.Count - limit).Select(kv => kv.Key).ToList())
            {
                _tombstones.Remove(oldest);
            }
        }

        if (_revived.Count > limit)
        {
            foreach (var oldest in _revived.OrderBy(kv => kv.Value).Take(_revived.Count - limit).Select(kv => kv.Key).ToList())
            {
                _revived.Remove(oldest);
            }
        }
    }

    /// <summary>删除单条（面板里的 Ctrl+Delete）。会记一份快照供 Ctrl+Z 撤销。</summary>
    internal bool Remove(long id)
    {
        bool removed;
        lock (_gate)
        {
            var position = _index.FindIndex(e => e.Id == id);
            if (position < 0)
            {
                return false;
            }

            var entry = _index[position];
            var text = _payloads.TryGetValue(id, out var t) ? t : null;
            var imagePath = _imagePayloads.TryGetValue(id, out var p) ? p : null;

            RemoveAt(position);

            // 图片文件先别删：撤销要用。真正的清理交给 DeletePendingImages
            // （撤销成功会把它从待删名单里摘掉，进程退出则由启动清扫兜底）。
            if (!string.IsNullOrEmpty(imagePath))
            {
                _pendingImageDeletes.Remove(imagePath);
            }

            _lastDeleted = new DeletedSnapshot(entry, text, imagePath, Math.Min(position, _index.Count));
            _version++;
            _dirty = true;
            removed = true;
        }

        DeletePendingImages();
        return removed;
    }

    /// <summary>
    /// 撤销最近一次删除（Ctrl+Z，只有一层）。图片文件若已被外部删除则恢复失败。
    /// </summary>
    internal bool TryUndoDelete()
    {
        bool restored;
        lock (_gate)
        {
            var snapshot = _lastDeleted;
            if (snapshot is null)
            {
                return false;
            }

            _lastDeleted = null; // 只允许撤销一次，失败也不保留
            var entry = snapshot.Entry;

            if (_byHash.ContainsKey(entry.Hash))
            {
                return false;
            }

            if (entry.Kind == ClipboardEntryKind.Image
                && (string.IsNullOrEmpty(snapshot.ImagePath) || !File.Exists(snapshot.ImagePath)))
            {
                return false;
            }

            var position = Math.Clamp(snapshot.Position, 0, _index.Count);
            _index.Insert(position, entry);
            _byHash[entry.Hash] = entry;

            if (entry.Kind == ClipboardEntryKind.Image)
            {
                _imagePayloads[entry.Id] = snapshot.ImagePath!;
                _payloadChars += entry.Length;
            }
            else if (snapshot.Text is not null)
            {
                _payloads[entry.Id] = snapshot.Text;
                _payloadChars += snapshot.Text.Length;
            }

            if (entry.IsFavorite)
            {
                _favoriteCount++;
            }

            // 撤销即否认这次删除：墓碑必须一并撤掉，并留下"复活时刻"，
            // 否则下一次合并（包括读回自己刚写的墓碑）又会把它判成已删除。
            _tombstones.Remove(entry.Hash);
            _revived[entry.Hash] = DateTime.Now.Ticks;
            PruneTombstonesLocked();
            entry.UpdatedAt = DateTime.Now;
            _version++;
            _dirty = true;
            restored = true;
        }

        return restored;
    }

    /// <summary>最近一次删除的快照（仅内存，不落盘）。</summary>
    private sealed record DeletedSnapshot(
        ClipboardIndexEntry Entry,
        string? Text,
        string? ImagePath,
        int Position);

    /// <summary>
    /// 切换收藏。收藏是唯一的标记：条目永不淘汰（Trim 跳过）、随快照永久持久化，
    /// 面板里单独成组并可在"收藏"空间集中查看。
    /// </summary>
    internal bool ToggleFavorite(long id)
    {
        lock (_gate)
        {
            var entry = _index.Find(e => e.Id == id);
            if (entry is null)
            {
                return false;
            }

            entry.IsFavorite = !entry.IsFavorite;
            entry.UpdatedAt = DateTime.Now;
            _favoriteCount += entry.IsFavorite ? 1 : -1;
            var released = DropIfOrphaned(entry);
            _version++;
            _dirty = true;
            return !released && entry.IsFavorite;
        }
    }

    /// <summary>
    /// 新建一条只存在于收藏存储的条目（面板里的 Ctrl+N）。
    /// 内容重复时不新建，直接把已有条目转为收藏并返回它的 id。
    /// </summary>
    internal long AddFavorite(string text, string? sourceProcess)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var hash = ClipboardIndexEntry.HashOf(text);
        long id;

        lock (_gate)
        {
            if (_byHash.TryGetValue(hash, out var existing))
            {
                if (!existing.IsFavorite)
                {
                    existing.IsFavorite = true;
                    _favoriteCount++;
                }

                existing.UpdatedAt = DateTime.Now;

                // 刻意**不**把它挪到索引最前：Ctrl+F 收藏一条老记录不会改变历史顺序，
                // Ctrl+N 也不该例外 —— 否则"收藏了一下去，它突然跳到最上面"会让人以为
                // 历史被重排了。面板选中走 SelectEntryById，位置在哪都能定位到。
                _version++;
                _dirty = true;
                return existing.Id;
            }

            var entry = new ClipboardIndexEntry(_nextId++, text, sourceProcess, DateTime.Now)
            {
                IsFavorite = true,
                MarksOnly = true
            };

            _index.Insert(0, entry);
            _byHash[hash] = entry;
            _payloads[entry.Id] = text;
            _payloadChars += text.Length;
            _favoriteCount++;
            _version++;
            _dirty = true;
            id = entry.Id;
        }

        return id;
    }

    /// <summary>
    /// 取消收藏后，若该条已无标记、且内容只存在于收藏存储（不在历史里），
    /// 就从列表移除 —— 它的内容本就只因为"被收藏"才被保留。返回是否已移除。
    /// </summary>
    private bool DropIfOrphaned(ClipboardIndexEntry entry)
    {
        if (entry.IsFavorite || !entry.MarksOnly)
        {
            return false;
        }

        var position = _index.IndexOf(entry);
        if (position >= 0)
        {
            RemoveAt(position);
            _version++;
            _dirty = true;
        }

        return true;
    }

    /// <summary>
    /// 当前收藏条数，用于底部状态显示与刷新签名。
    /// 计数器增量维护：面板每次刷新都会读它，直接扫全表等于每次击键都在锁内遍历一遍。
    /// </summary>
    internal int FavoriteCount
    {
        get
        {
            lock (_gate)
            {
                return _favoriteCount;
            }
        }
    }

    /// <summary>三重上限淘汰：条数、时效、全文预算。固定的条目豁免时效淘汰。
    /// maxAge 传 <see cref="TimeSpan.MaxValue"/> 表示关闭时效淘汰（配置里"保留天数 = 0"）。</summary>
    private void Trim()
    {
        var expiryEnabled = _maxAge != TimeSpan.MaxValue;
        var cutoff = expiryEnabled ? DateTime.Now - _maxAge : default;

        while (_index.Count > 0)
        {
            var overCapacity = _index.Count > _capacity;
            var overBudget = _payloadChars > _payloadCharBudget;

            // 收藏永不淘汰：从尾部往前找第一个可淘汰项。
            var victimIndex = -1;
            for (var i = _index.Count - 1; i >= 0; i--)
            {
                if (!_index[i].IsFavorite)
                {
                    victimIndex = i;
                    break;
                }
            }

            if (victimIndex < 0)
            {
                break; // 全是收藏，无可淘汰
            }

            var victim = _index[victimIndex];
            var expired = expiryEnabled && victim.CreatedAt < cutoff;

            if (!overCapacity && !overBudget && !expired)
            {
                break;
            }

            RemoveAt(victimIndex);
        }
    }

    private void RemoveAt(int index)
    {
        var entry = _index[index];
        _index.RemoveAt(index);
        _byHash.Remove(entry.Hash);

        // 所有删除路径（手动删除 / 淘汰 / 取消收藏后释放）都留墓碑：
        // 否则另一进程的快照合并会把刚删掉的条目又搬回来。
        _tombstones[entry.Hash] = DateTime.Now.Ticks;
        PruneTombstonesLocked();

        if (entry.IsFavorite)
        {
            _favoriteCount--;
        }

        if (entry.Kind == ClipboardEntryKind.Image)
        {
            _payloadChars -= entry.Length;
            if (_imagePayloads.Remove(entry.Id, out var path))
            {
                // 文件删除放锁外：磁盘 IO 不该发生在锁内
                _pendingImageDeletes.Add(path);
            }
        }
        else if (_payloads.Remove(entry.Id, out var text))
        {
            _payloadChars -= text.Length;
        }
    }

    /// <summary>把淘汰条目的 PNG 文件删掉。调用时机：任何会触发 Trim/Remove 的公开方法返回之后。</summary>
    private void DeletePendingImages()
    {
        string[] paths;
        lock (_gate)
        {
            if (_pendingImageDeletes.Count == 0)
            {
                return;
            }

            paths = [.. _pendingImageDeletes];
            _pendingImageDeletes.Clear();
        }

        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 删不掉就留着，孤儿文件由启动清扫兜底
            }
        }
    }

    /// <summary>当前索引引用的全部图片路径（启动清扫用：不在名单里的缓存文件就是孤儿）。</summary>
    internal List<string> ReferencedImagePaths()
    {
        lock (_gate)
        {
            return [.. _imagePayloads.Values];
        }
    }

    // ---- 持久化（P2）：JSON 快照，文本全文 + 图片引用一起存 ----
    // 为什么不全量每次变更都写：几千条的 JSON 有几 MB，5 秒合并一次足够
    // —— 最坏丢最后 5 秒的记录，对剪贴板历史无所谓。

    private sealed class PersistedEntry
    {
        public int K { get; set; }          // 0 = 文本, 1 = 图片, 2 = 文件
        public string H { get; set; } = "0"; // 去重指纹（ulong 字符串，避免 JSON 数字精度问题）
        public string? T { get; set; }      // 文本全文 / 文件路径清单
        public string? P { get; set; }      // 图片路径
        public int W { get; set; }          // 像素宽
        public int G { get; set; }          // 像素高
        public long L { get; set; }         // PNG 字节数 / 文件数
        public string? S { get; set; }      // 来源进程
        public long C { get; set; }         // CreatedAt.Ticks
        public bool F { get; set; }         // 已收藏（永久保留）

        /// <summary>
        /// 最后一次状态变更时间（UpdatedAt.Ticks），双进程合并时用它收敛收藏状态：
        /// 同一条在两份快照里 F 不一致，谁的 U 新就听谁的。0 = 与 C 相同（省字节，多数条目如此）。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long U { get; set; }

        /// <summary>
        /// 旧版 v0.13 的"置顶"标记。只读兼容：加载时并入收藏（X → F），
        /// 新快照不再写入 —— 置顶与收藏语义重叠，已合并为收藏一套。
        /// </summary>
        /// <remarks>
        /// <see cref="JsonIgnoreCondition.WhenWritingDefault"/> 让旧字段在**写出**时省略，
        /// 但**读取**照常生效（Condition 只作用于序列化）。不这么写的话，
        /// 每条记录都会多带 6 个恒为默认值的字段，5000 条白占几百 KB。
        /// </remarks>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool X { get; set; }

        /// <summary>旧版的待办/提醒字段（TD/AR/AA/PU/RA）。保留声明只为读旧文件不报错，
        /// 加载时一律丢弃；新快照不写入。System.Text.Json 对未知字段本就会忽略，
        /// 这里显式保留是为了让"旧版数据被显式忽略"这件事在代码里可见。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool TD { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool AR { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long? AA { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long? PU { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long? RA { get; set; }
    }

    private sealed class PersistedState
    {
        public int V { get; set; } = 1;     // 格式版本
        public long N { get; set; }         // nextId
        public List<PersistedEntry> E { get; set; } = [];

        /// <summary>
        /// 删除墓碑：hash → 删除时刻（Ticks）。合并时"这条被删了"必须能跨进程表达，
        /// 否则对方仍持有该条，下一次写盘又把它复活。
        /// 键用字符串：JSON 对象的键只能是字符串，ulong 直接当键会序列化失败。
        /// 只有 marks 快照写它（历史快照可能不写，见 Persist 注释）。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, long>? D { get; set; }

        /// <summary>
        /// 复活标记：hash → 撤销删除的时刻。墓碑落盘后用户立刻 Ctrl+Z 撤销，
        /// 若不把这个"撤销"也带出去，下一次合并读回自己的墓碑又会把它删掉。
        /// 规则：复活时刻 ≥ 墓碑时刻 时，墓碑作废。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, long>? R { get; set; }
    }

    private static readonly JsonSerializerOptions PersistOptions = new() { WriteIndented = false };

    /// <summary>
    /// 全量快照写盘（临时文件 + File.Replace 原子替换）。锁内取数，锁外写盘。
    /// **收藏与普通历史分开存储**：
    ///   - marksPath：收藏条目（含内容），永不淘汰，不受"重启保留历史"开关影响；
    ///   - historyPath：其余条目。传 null 表示不写历史（持久化关闭时只保标记数据）。
    /// </summary>
    internal void Persist(string? historyPath, string marksPath)
    {
        // 写盘前先把对方进程的增量并进来。合并只做"补齐 + 按时间收敛"，
        // 不会抹掉本地数据，但能保证这一份输出是两边的并集，
        // 而不是把对方的收藏切换、删除动作整份覆盖掉。
        try
        {
            MergeFromDisk(historyPath, marksPath);
        }
        catch (Exception ex)
        {
            ClipboardListener.Log("pre-persist merge failed: " + ex.Message, LogLevel.Warn);
        }

        var state = new PersistedState();
        var textCount = 0;
        var imageCount = 0;
        int stamp;

        lock (_gate)
        {
            // 记下快照对应的版本号：写盘期间若又有新内容进来（_version 变了），
            // 就不能把 dirty 清掉，否则那一批增量要等下一次内容变化才落盘。
            stamp = _version;
            state.N = _nextId;

            foreach (var entry in _index)
            {
                if (entry.Kind == ClipboardEntryKind.Text)
                {
                    if (!_payloads.TryGetValue(entry.Id, out var text))
                    {
                        continue; // 全文已淘汰的条目没有恢复价值
                    }

                    textCount++;
                    state.E.Add(new PersistedEntry
                    {
                        K = 0,
                        H = entry.Hash.ToString(),
                        T = text,
                        S = entry.SourceProcess,
                        C = entry.CreatedAt.Ticks,
                        F = entry.IsFavorite,
                        U = UpdatedStamp(entry)
                    });
                }
                else if (entry.Kind == ClipboardEntryKind.File)
                {
                    // 文件条目：负载是路径清单，存进 T，L 存文件数
                    if (!_payloads.TryGetValue(entry.Id, out var pathList))
                    {
                        continue;
                    }

                    textCount++;
                    state.E.Add(new PersistedEntry
                    {
                        K = 2,
                        H = entry.Hash.ToString(),
                        T = pathList,
                        L = entry.Length,
                        S = entry.SourceProcess,
                        C = entry.CreatedAt.Ticks,
                        F = entry.IsFavorite,
                        U = UpdatedStamp(entry)
                    });
                }
                else
                {
                    if (!_imagePayloads.TryGetValue(entry.Id, out var imagePath))
                    {
                        continue;
                    }

                    imageCount++;
                    state.E.Add(new PersistedEntry
                    {
                        K = 1,
                        H = entry.Hash.ToString(),
                        P = imagePath,
                        W = entry.PixelWidth,
                        G = entry.PixelHeight,
                        L = entry.Length,
                        S = entry.SourceProcess,
                        C = entry.CreatedAt.Ticks,
                        F = entry.IsFavorite,
                        U = UpdatedStamp(entry)
                    });
                }
            }
        }

        // 按"是否带标记"拆成两份：marks 独立落盘（永不受淘汰与保留设置影响）
        var marksState = new PersistedState { N = state.N };
        var historyOnly = new List<PersistedEntry>(state.E.Count);
        foreach (var persisted in state.E)
        {
            if (persisted.F)
            {
                marksState.E.Add(persisted);
            }
            else
            {
                historyOnly.Add(persisted);
            }
        }

        state.E = historyOnly;

        // 墓碑与复活标记只写 marks：它不受"保留历史"开关影响，始终落盘，
        // 因此是双进程沟通删除意图唯一可靠的通道；写进 history 只是白白翻倍体积。
        Dictionary<string, long>? tombstones;
        Dictionary<string, long>? revived;
        lock (_gate)
        {
            tombstones = SnapshotMarks(_tombstones);
            revived = SnapshotMarks(_revived);
        }

        marksState.D = tombstones;
        marksState.R = revived;

        // 两个进程各自 5 秒落盘一次，没有互斥就是"后写者整份覆盖"。
        // 拿不到锁就放弃这一轮：dirty 还在，5 秒后自然重试。
        if (!TryEnterPersistMutex(3000))
        {
            ClipboardListener.Log("persist skipped: another process is writing the snapshot", LogLevel.Debug);
            return;
        }

        var succeeded = false;
        try
        {
            WriteState(marksPath, marksState);
            ClipboardListener.Log(
                "marks persisted: " + marksState.E.Count + " entries, store#" + InstanceId,
                LogLevel.Debug);

            if (historyPath is not null)
            {
                WriteState(historyPath, state);
                ClipboardListener.Log(
                    "history persisted: " + state.E.Count + " entries (text=" + textCount + ", image=" + imageCount + "), store#" + InstanceId,
                    LogLevel.Debug);
            }

            succeeded = true;
        }
        catch (Exception ex)
        {
            ClipboardListener.Log("persist failed: " + ex.Message, LogLevel.Warn);
        }
        finally
        {
            PersistMutex.ReleaseMutex();
        }

        lock (_gate)
        {
            // 只有"内容没再变过"才允许清 dirty；写失败也保持 dirty，下一轮重试
            if (succeeded && _version == stamp)
            {
                _dirty = false;
            }
        }
    }

    /// <summary>UpdatedAt 与 CreatedAt 相同时返回 0（快照里省略该字段，省体积）。</summary>
    private static long UpdatedStamp(ClipboardIndexEntry entry)
    {
        var ticks = entry.UpdatedAt.Ticks;
        return ticks == entry.CreatedAt.Ticks ? 0 : ticks;
    }

    private static Dictionary<string, long>? SnapshotMarks(Dictionary<ulong, long> source)
    {
        if (source.Count == 0)
        {
            return null;
        }

        var copy = new Dictionary<string, long>(source.Count);
        foreach (var (hash, ticks) in source)
        {
            copy[hash.ToString()] = ticks;
        }

        return copy;
    }

    private static bool TryEnterPersistMutex(int timeoutMs)
    {
        try
        {
            return PersistMutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            // 对方进程写盘途中被杀：锁已归我们，可以直接写
            return true;
        }
        catch (Exception ex)
        {
            ClipboardListener.Log("persist mutex unavailable: " + ex.Message, LogLevel.Warn);
            return false;
        }
    }

    /// <summary>
    /// 原子写快照，并保留一份 .bak：
    ///   1. 先序列化自校验（能读回来才算写对了，避免坏 JSON 覆盖好文件）；
    ///   2. 写临时文件 → File.Replace 原子替换，旧文件自动落到 .bak；
    ///   3. 失败时清掉临时文件，主文件与 .bak 都还是好的。
    /// </summary>
    private static void WriteState(string path, PersistedState state)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(state, PersistOptions);
        if (JsonSerializer.Deserialize<PersistedState>(json, PersistOptions) is null)
        {
            throw new InvalidDataException("snapshot self-check failed: " + path);
        }

        var temp = path + ".tmp";
        var backup = path + ".bak";
        File.WriteAllText(temp, json);

        try
        {
            if (File.Exists(path))
            {
                // 第三参数 = 备份文件名：旧内容挪到 .bak，主文件坏掉时可回退
                File.Replace(temp, path, backup, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, path);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // 清不掉就留着，下次写盘会覆盖同一个 .tmp
            }

            throw;
        }
    }

    /// <summary>
    /// 读快照，主文件读不出来就退回 .bak（上次写盘前的完好副本）。
    /// 两条都不行返回 null —— 调用方按"没有快照"处理，绝不带病运行。
    /// </summary>
    private static PersistedState? ReadState(string? path, string what)
    {
        if (path is null)
        {
            return null;
        }

        var candidates = new[] { path, path + ".bak" };
        for (var i = 0; i < candidates.Length; i++)
        {
            var candidate = candidates[i];
            if (!File.Exists(candidate))
            {
                continue;
            }

            try
            {
                var parsed = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(candidate), PersistOptions);
                if (parsed is not null)
                {
                    if (i > 0)
                    {
                        ClipboardListener.Log(what + ": main snapshot unreadable, recovered from .bak", LogLevel.Warn);
                    }

                    return parsed;
                }
            }
            catch (Exception ex)
            {
                ClipboardListener.Log(what + ": read failed (" + candidate + "): " + ex.Message, LogLevel.Warn);
            }
        }

        return null;
    }

    /// <summary>
    /// 从快照恢复；文件不存在或损坏返回全新实例（损坏时先退回 .bak，都不行才当空库）。
    /// **先读收藏存储（独立文件），再合并历史**：同一指纹以"在历史里"为准
    /// （MarksOnly=false），因此取消全部标记后它仍作为普通历史存在。
    /// 文本条目的指纹用全文重算，与原始哈希必然一致；图片条目的指纹是对
    /// 剪贴板原始字节算的，重算不出来，所以直接存进快照。
    /// </summary>
    internal static ClipboardStore LoadOrCreate(
        int capacity,
        TimeSpan maxAge,
        string historyPath,
        string marksPath,
        bool loadHistory,
        long payloadCharBudget = 64L * 1024 * 1024)
    {
        var store = new ClipboardStore(capacity, maxAge, payloadCharBudget);
        var restored = 0;
        var images = 0;

        void Restore(string? path, bool marksOrigin)
        {
            if (path is null || !File.Exists(path))
            {
                return;
            }

            var state = ReadState(path, "load " + Path.GetFileName(path));
            if (state is null)
            {
                return;
            }

            lock (store._gate)
            {
                // 先装删除意图：marks 里有墓碑而 history 里还留着这条时，
                // 顺序反了就会把它复活。
                store.MergeDeletedLocked(state);

                foreach (var item in state.E)
                {
                    if (store.InsertPersistedLocked(item, marksOrigin, appendAtEnd: true, out var isImage)
                        == InsertOutcome.Skipped)
                    {
                        continue;
                    }

                    restored++;
                    if (isImage)
                    {
                        images++;
                    }
                }

                // 与旧快照的 nextId 取最大值，避免后续 Add 撞上历史 id
                store._nextId = Math.Max(store._nextId, state.N);
            }
        }

        Restore(marksPath, marksOrigin: true);
        Restore(loadHistory ? historyPath : null, marksOrigin: false);

        lock (store._gate)
        {
            // 两份文件都读完再统一执行删除：墓碑可能晚于条目所在的那份文件被读到
            store.ApplyTombstonesLocked();
            store.Trim();
            store._cachedVersion = -1;
        }

        store.DeletePendingImages();
        ClipboardListener.Log(
            "store loaded: " + restored + " entries (" + images + " images), store#" + store.InstanceId
                + " (marks=" + marksPath + ", history=" + (loadHistory ? historyPath : "off") + ")",
            LogLevel.Info);
        return store;
    }

    private enum InsertOutcome
    {
        Skipped,
        Inserted,
        Revised
    }

    /// <summary>
    /// 把快照里的一条装进内存。三条规则：
    ///   1. 墓碑优先 —— 删除时刻晚于条目创建时刻，这条就是被删掉的（之后重新复制的内容会重新入册）；
    ///   2. 已存在同指纹 → 用 U（更新时间）收敛收藏状态，谁新听谁的，避免两进程来回覆盖；
    ///   3. 不存在 → 新建。加载时追加到尾部（文件本来就是新→旧），合并时按时间插到正确位置。
    /// 调用方必须已持有 _gate。
    /// </summary>
    private InsertOutcome InsertPersistedLocked(
        PersistedEntry item,
        bool marksOrigin,
        bool appendAtEnd,
        out bool isImage)
    {
        isImage = false;
        if (!ulong.TryParse(item.H, out var hash))
        {
            return InsertOutcome.Skipped;
        }

        // U 缺省（旧快照 / 从未改过状态）时用创建时间兜底，语义等价
        var diskTicks = item.U > 0 ? item.U : item.C;

        if (_tombstones.TryGetValue(hash, out var deletedAt) && item.C < deletedAt)
        {
            return InsertOutcome.Skipped;
        }

        var favorite = item.F || item.X; // 旧版的置顶并入收藏

        if (_byHash.TryGetValue(hash, out var existing))
        {
            var revised = false;

            if (diskTicks > existing.UpdatedAt.Ticks)
            {
                if (existing.IsFavorite != favorite)
                {
                    existing.IsFavorite = favorite;
                    _favoriteCount += favorite ? 1 : -1;
                }

                existing.UpdatedAt = new DateTime(diskTicks, DateTimeKind.Local);
                revised = true;
            }

            // 出现在历史快照里 = 它本来就在历史里，不再"只存在于收藏存储"
            if (!marksOrigin && existing.MarksOnly)
            {
                existing.MarksOnly = false;
                revised = true;
            }

            return revised ? InsertOutcome.Revised : InsertOutcome.Skipped;
        }

        ClipboardIndexEntry entry;
        if (item.K == 0)
        {
            if (string.IsNullOrEmpty(item.T))
            {
                return InsertOutcome.Skipped;
            }

            entry = new ClipboardIndexEntry(_nextId++, item.T, item.S, new DateTime(item.C, DateTimeKind.Local));
        }
        else if (item.K == 2)
        {
            // 文件条目：T 是路径清单
            if (string.IsNullOrEmpty(item.T))
            {
                return InsertOutcome.Skipped;
            }

            var fileCount = item.L > 0 ? (int)item.L : item.T.Split('\n').Length;
            entry = new ClipboardIndexEntry(_nextId++, hash, fileCount, item.T, item.S, new DateTime(item.C, DateTimeKind.Local));
        }
        else
        {
            if (string.IsNullOrEmpty(item.P))
            {
                return InsertOutcome.Skipped;
            }

            if (!File.Exists(item.P))
            {
                return InsertOutcome.Skipped; // 图片文件已被外部删除，条目作废
            }

            entry = new ClipboardIndexEntry(
                _nextId++, hash, item.W, item.G,
                item.L > 0 ? item.L : new FileInfo(item.P).Length,
                item.P, item.S, new DateTime(item.C, DateTimeKind.Local));
            isImage = true;
        }

        entry.IsFavorite = favorite;
        entry.MarksOnly = marksOrigin;
        if (diskTicks > 0)
        {
            entry.UpdatedAt = new DateTime(diskTicks, DateTimeKind.Local);
        }

        if (favorite)
        {
            _favoriteCount++;
        }

        if (appendAtEnd)
        {
            _index.Add(entry); // 快照按新→旧顺序存，保持原序
        }
        else
        {
            // 对方进程可能补进很新的条目：按 CreatedAt 插到正确位置，时间线顺序仍然成立
            var pos = 0;
            while (pos < _index.Count && _index[pos].CreatedAt >= entry.CreatedAt)
            {
                pos++;
            }

            _index.Insert(pos, entry);
        }

        _byHash[hash] = entry;

        if (entry.Kind == ClipboardEntryKind.Image)
        {
            _imagePayloads[entry.Id] = entry.ImagePath;
        }
        else
        {
            _payloads[entry.Id] = item.T!;
        }

        _payloadChars += entry.Length;
        return InsertOutcome.Inserted;
    }

    /// <summary>
    /// 把快照里的删除/撤销意图并进本进程。规则：删除时刻晚于撤销时刻 → 删除生效；
    /// 撤销晚于删除 → 墓碑作废（用户按了 Ctrl+Z，这条不能又被合并删掉）。
    /// 调用方必须已持有 _gate。
    /// </summary>
    private bool MergeDeletedLocked(PersistedState state)
    {
        var changed = false;

        if (state.D is { Count: > 0 })
        {
            foreach (var (key, ticks) in state.D)
            {
                if (ticks <= 0 || !ulong.TryParse(key, out var hash))
                {
                    continue;
                }

                if (_revived.TryGetValue(hash, out var revivedAt) && revivedAt >= ticks)
                {
                    continue; // 撤销发生在这条删除之后
                }

                if (_tombstones.TryGetValue(hash, out var local) && local >= ticks)
                {
                    continue;
                }

                _tombstones[hash] = ticks;
                _revived.Remove(hash);
                changed = true;
            }
        }

        if (state.R is { Count: > 0 })
        {
            foreach (var (key, ticks) in state.R)
            {
                if (ticks <= 0 || !ulong.TryParse(key, out var hash))
                {
                    continue;
                }

                if (_revived.TryGetValue(hash, out var local) && local >= ticks)
                {
                    continue;
                }

                _revived[hash] = ticks;
                if (_tombstones.TryGetValue(hash, out var deletedAt) && deletedAt <= ticks)
                {
                    _tombstones.Remove(hash);
                }

                changed = true;
            }
        }

        return changed;
    }

    /// <summary>按墓碑删掉本地对应条目，返回删除条数。调用方必须已持有 _gate。</summary>
    private int ApplyTombstonesLocked()
    {
        if (_tombstones.Count == 0)
        {
            return 0;
        }

        var removed = 0;
        for (var i = _index.Count - 1; i >= 0; i--)
        {
            var entry = _index[i];
            if (!_tombstones.TryGetValue(entry.Hash, out var deletedAt) || entry.CreatedAt.Ticks >= deletedAt)
            {
                continue;
            }

            RemoveAt(i);
            removed++;
        }

        return removed;
    }

    /// <summary>
    /// 上限热更新：设置面板里改条数上限 / 保留天数后即时生效，不用重启宿主。
    /// </summary>
    internal void ApplyLimits(int capacity, TimeSpan maxAge)
    {
        lock (_gate)
        {
            _capacity = Math.Max(1, capacity);
            // 与构造器同一套归一化：0 = 不限时，不能解释成"全部立即过期"
            _maxAge = maxAge <= TimeSpan.Zero ? TimeSpan.MaxValue : maxAge;
            Trim();
            _version++;
            _cachedVersion = -1;
            _dirty = true;
        }

        DeletePendingImages();
    }

    /// <summary>
    /// 把磁盘快照并进内存（双进程数据兜底）。5.8 起 hook 进程与 App 进程各持一份 store，
    /// 面板可能由任一进程打开；对方进程捕获、收藏、删除过的内容都要在这里收敛：
    ///   - 本进程没有的条目 → 补进来（对方可能刚复制了一条）；
    ///   - 两边都有、收藏状态不一致 → 比 U，新的赢；
    ///   - 对方删掉了 → 按墓碑删掉本进程的副本，否则下一次写盘又把它复活。
    /// 合并**不置 dirty**：数据本就在磁盘上，不该触发新一轮写盘。返回并入的条目数。
    /// </summary>
    internal int MergeFromDisk(string? historyPath, string marksPath)
    {
        if (!File.Exists(marksPath) && (historyPath is null || !File.Exists(historyPath)))
        {
            return 0;
        }

        var marks = ReadState(marksPath, "merge marks");
        var history = historyPath is null ? null : ReadState(historyPath, "merge history");

        var merged = 0;
        var revised = 0;

        void Merge(PersistedState? state, bool marksOrigin)
        {
            if (state is null)
            {
                return;
            }

            lock (_gate)
            {
                MergeDeletedLocked(state);

                foreach (var item in state.E)
                {
                    switch (InsertPersistedLocked(item, marksOrigin, appendAtEnd: false, out _))
                    {
                        case InsertOutcome.Inserted:
                            merged++;
                            break;
                        case InsertOutcome.Revised:
                            revised++;
                            break;
                    }
                }

                _nextId = Math.Max(_nextId, state.N);
            }
        }

        Merge(marks, marksOrigin: true);
        Merge(history, marksOrigin: false);

        int deleted;
        lock (_gate)
        {
            deleted = ApplyTombstonesLocked();
            _cachedVersion = -1;

            if (merged > 0 || revised > 0 || deleted > 0)
            {
                _version++;
            }

            Trim();
        }

        if (merged > 0 || revised > 0 || deleted > 0)
        {
            ClipboardListener.Log(
                "merged from disk: +" + merged + " new, ~" + revised + " revised, -" + deleted + " deleted, store#" + InstanceId,
                LogLevel.Info);
        }

        return merged;
    }
}