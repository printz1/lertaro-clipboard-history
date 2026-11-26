using System.IO;
using Lertaro.Plugins.ClipboardHistory;

// v0.14.0 回归探针。
//
// 覆盖范围：
//   1) 存储回路：文本 / 图片 / 文件 三类负载的落盘与恢复
//   2) 收藏：唯一标记、淘汰豁免、独立落盘、Ctrl+N 新建（AddFavorite）
//   3) 检索：多关键词 AND（这是 v0.13 的真 bug，不是缺失功能）、全文兜底、
//            模糊只在单关键词时兜底、from: 来源筛选
//   4) 高亮：FirstMatchIndex 定位到最早命中
//   5) 队列：FIFO / LIFO / 去重 / 容量淘汰 / 移除 / 清空 / 条目转换
//   6) 旧数据兼容：老 JSON 里的 X/TD/AR/AA/PU/RA 字段不报错，X 并入 F
//
// 只输出 ASCII（终端是 GBK，中文经管道会乱码）；中文测试数据一律用码点转义。

var failures = 0;
var passes = 0;

void Check(string name, bool ok)
{
    if (ok)
    {
        passes++;
        Console.WriteLine("  PASS  " + name);
    }
    else
    {
        failures++;
        Console.WriteLine("  FAIL  " + name);
    }
}

var root = Path.Combine(Path.GetTempPath(), "cb-probe-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);

// ---------------------------------------------------------------- 1. 存储回路
Console.WriteLine("[1] store round trip");

var historyPath = Path.Combine(root, "history.json");
var marksPath = Path.Combine(root, "marks.json");

var store = new ClipboardStore(5000, TimeSpan.FromDays(30));
Check("add text returns true", store.Add("alpha test content", "procA"));
Check("add text 2 returns true", store.Add("beta test content", "procB"));
Check("duplicate add returns false", !store.Add("alpha test content", "procA"));
Check("duplicate merged (count=2)", store.Count == 2);

var imgPath = Path.Combine(root, "img.png");
await File.WriteAllTextAsync(imgPath, "fake-png");
Check(
    "add image returns true",
    store.AddImage(imgPath, 0xDEADBEEFUL, 100, 50, 123, "procC"));

var fileList = "C:\\probe\\a.txt\nC:\\probe\\b.txt";
Check(
    "add files returns true",
    store.AddFiles(fileList, ClipboardIndexEntry.HashOf(fileList), 2, "procD"));

Check("count=4", store.Count == 4);
Check("dirty flag set", store.Dirty);

store.Persist(historyPath, marksPath);
Check("history.json written", File.Exists(historyPath));
Check("marks.json written", File.Exists(marksPath));

var restored = ClipboardStore.LoadOrCreate(5000, TimeSpan.FromDays(30), historyPath, marksPath, loadHistory: true);
Check("restore count=4", restored.Count == 4);

var textOk = 0;
var payloadOk = 0;
foreach (var entry in restored.Snapshot())
{
    if (entry.Kind == ClipboardEntryKind.Text)
    {
        if (!string.IsNullOrEmpty(restored.TryGetText(entry.Id)))
        {
            textOk++;
        }
    }
    else if (entry.Kind == ClipboardEntryKind.File)
    {
        if (!string.IsNullOrEmpty(restored.TryGetText(entry.Id)))
        {
            payloadOk++;
        }
    }
    else if (!string.IsNullOrEmpty(restored.TryGetImagePath(entry.Id)))
    {
        payloadOk++;
    }
}

Check("2 text payloads restored", textOk == 2);
Check("image+file payloads restored", payloadOk == 2);

// ---------------------------------------------------------------- 2. 收藏
Console.WriteLine("[2] favorite");

var favTarget = restored.Snapshot().First(e => e.Kind == ClipboardEntryKind.Text && e.Preview.Contains("beta", StringComparison.Ordinal));
Check("toggle favorite on", restored.ToggleFavorite(favTarget.Id));
var favEntry = restored.Snapshot().First(e => e.Id == favTarget.Id);
Check("favorite flag set", favEntry.IsFavorite);
Check("favorite count = 1", restored.FavoriteCount == 1);
Check("subtitle marks favorite", favEntry.Subtitle.Contains("favor", StringComparison.OrdinalIgnoreCase)
    || favEntry.Subtitle.Contains("\u5DF2\u6536\u85CF", StringComparison.Ordinal));

restored.Persist(historyPath, marksPath);
var historyJson = await File.ReadAllTextAsync(historyPath);
var marksJson = await File.ReadAllTextAsync(marksPath);
Check("favorite content lives in marks.json", marksJson.Contains("beta test content", StringComparison.Ordinal));
Check("favorite content absent from history.json", !historyJson.Contains("beta test content", StringComparison.Ordinal));

var restored2 = ClipboardStore.LoadOrCreate(5000, TimeSpan.FromDays(30), historyPath, marksPath, loadHistory: true);
Check("favorite survives restart", restored2.Snapshot().Any(e => e.IsFavorite && e.Preview.Contains("beta", StringComparison.Ordinal)));
Check("favorite count restored", restored2.FavoriteCount == 1);

// 淘汰豁免：容量 3，收藏最旧一条后继续塞 10 条
var tiny = new ClipboardStore(3, TimeSpan.FromDays(30));
tiny.Add("keep-me-favorite", "probe");
var tinyFavId = tiny.Snapshot()[0].Id;
tiny.ToggleFavorite(tinyFavId);
for (var i = 0; i < 10; i++)
{
    tiny.Add("filler-" + i, "probe");
}

var favoriteKept = tiny.Snapshot().Any(e => e.Id == tinyFavId && e.IsFavorite);
Check("capacity 3 respected", tiny.Count == 3);
Check("favorite exempt from trim", favoriteKept);

// 保留天数 0 = 不限时
var noExpiry = new ClipboardStore(100, TimeSpan.Zero);
for (var i = 0; i < 5; i++)
{
    noExpiry.Add("keep-" + i, "probe");
}

Check("retention 0 = unlimited", noExpiry.Count == 5);

// Ctrl+N：新建常驻条目
var newEntry = new ClipboardStore(100, TimeSpan.FromDays(30));
var newId = newEntry.AddFavorite("standalone favorite", "panel");
Check("AddFavorite returns id", newId > 0);
var added = newEntry.Snapshot().First(e => e.Id == newId);
Check("AddFavorite marks favorite", added.IsFavorite);
Check("AddFavorite is marks-only", added.MarksOnly);
Check("AddFavorite content retrievable", newEntry.TryGetText(newId) == "standalone favorite");
Check("AddFavorite blank rejected", newEntry.AddFavorite("   ", "panel") == 0);

// 取消收藏后，只存在于收藏存储的条目应被释放
newEntry.ToggleFavorite(newId);
Check("marks-only entry released on unfavorite", newEntry.Count == 0);

// 内容已存在于历史：AddFavorite 不新建，只把它转为收藏
var dupStore = new ClipboardStore(100, TimeSpan.FromDays(30));
dupStore.Add("already in history", "procX");
var dupCountBefore = dupStore.Count;
var dupId = dupStore.AddFavorite("already in history", "panel");
Check("AddFavorite dedupes to existing", dupStore.Count == dupCountBefore);
Check("AddFavorite promoted existing", dupStore.Snapshot().First(e => e.Id == dupId).IsFavorite);
Check("favorite count after promote = 1", dupStore.FavoriteCount == 1);

// ---------------------------------------------------------------- 3. 检索
Console.WriteLine("[3] search");

// 回归核心：v0.13 把 token 拼回整串再做 Contains，"合同 2026" 搜不到 "2026年合同条款"
var cn = new ClipboardStore(100, TimeSpan.FromDays(30));
const string contractLine = "2026\u5E74\u5408\u540C\u6761\u6B3E";   // 2026年合同条款
cn.Add(contractLine, "Word");
cn.Add("unrelated invoice text", "Excel");

var multiHit = cn.Search("2026 \u5408\u540C", 10);                  // "2026 合同"
Check("multi-keyword AND finds reordered text", multiHit.Count == 1);
Check("multi-keyword AND excludes others", multiHit.Count == 1 && multiHit[0].Preview.Contains("2026", StringComparison.Ordinal));

var negHit = cn.Search("2026 \u53D1\u7968", 10);                    // "2026 发票" 不该命中合同
Check("multi-keyword AND rejects partial match", negHit.Count == 0);

var singleHit = cn.Search("\u5408\u540C", 10);
Check("single keyword still works", singleHit.Count == 1);

// 全文兜底：关键词落在索引窗口（600 字符）之外
var deep = new ClipboardStore(100, TimeSpan.FromDays(30));
var padding = new string('x', 1500);
deep.Add(padding + "TAILNEEDLE", "Notepad");
var deepHit = deep.Search("tailneedle", 10);
Check("full-text probe beyond index window", deepHit.Count == 1);

// 索引窗口内正常命中，不应走全文探测
var shallow = new ClipboardStore(100, TimeSpan.FromDays(30));
shallow.Add("HEADNEEDLE then padding " + padding, "Notepad");
Check("index-window hit works", shallow.Search("headneedle", 10).Count == 1);

// 模糊兜底只在单关键词时启用：多关键词必须精确收窄
var fuzzyNoise = 0;
var fuzzy = new ClipboardStore(100, TimeSpan.FromDays(30));
fuzzy.Add("zzz qqq", "probe");
fuzzy.Search("aaa bbb", 10, (_, _) =>
{
    fuzzyNoise++;
    return true;
});

Check("fuzzy skipped for multi-keyword", fuzzyNoise == 0);

var fuzzyUsed = 0;
fuzzy.Search("aaa", 10, (_, _) =>
{
    fuzzyUsed++;
    return false;
});

Check("fuzzy consulted for single keyword", fuzzyUsed > 0);

// from: 来源筛选
var src = new ClipboardStore(100, TimeSpan.FromDays(30));
src.Add("alpha wechat content", "Weixin");
src.Add("chrome content", "Chrome");
Check("from: half-width", src.Search("from:weixin", 10).Count == 1);
Check("from: full-width colon", src.Search("from\uFF1Aweixin", 10).Count == 1);
Check("from: plus keyword", src.Search("from:weixin alpha", 10).Count == 1);
Check("from: other source", src.Search("from:chrome", 10).Count == 1);
Check("from: no match", src.Search("from:qq", 10).Count == 0);
Check("from: case-insensitive", src.Search("FROM:WEIXIN", 10).Count == 1);

// 空过滤器 = 取头部
Check("empty filter returns head", src.Search("", 10).Count == 2);
Check("empty filter limit respected", src.Search("", 1).Count == 1);

// 高亮定位
var q = ClipboardSearchQuery.Parse("2026 \u5408\u540C");
Check("query parses 2 keywords", q.Keywords.Count == 2);
Check("query parses 0 sources", q.SourceTerms.Count == 0);
var locate = "xxxxx\u5408\u540Cyyy2026";                             // 合同在第 5 位，2026 在后
Check("FirstMatchIndex = earliest hit", ClipboardSearchQuery.FirstMatchIndex(locate, q.Keywords) == 5);
Check("MatchesAll true", ClipboardSearchQuery.MatchesAll(locate, q.Keywords));
Check("MatchesAll false", !ClipboardSearchQuery.MatchesAll("only 2026 here", q.Keywords));
Check("FirstMatchIndex -1 on miss", ClipboardSearchQuery.FirstMatchIndex("nothing", q.Keywords) == -1);

// ---------------------------------------------------------------- 4. 队列
Console.WriteLine("[4] paste queue");

ClipboardPasteQueue.Clear();
ClipboardPasteQueue.Lifo = false;
Check("queue starts empty", ClipboardPasteQueue.Count == 0);
Check("take on empty returns null", ClipboardPasteQueue.Take() is null);

ClipboardQueueItem Item(string text) => new()
{
    Kind = ClipboardQueueKind.Text,
    Preview = text,
    Text = text
};

Check("enqueue a", ClipboardPasteQueue.Enqueue(Item("a")));
Check("enqueue b", ClipboardPasteQueue.Enqueue(Item("b")));
Check("enqueue c", ClipboardPasteQueue.Enqueue(Item("c")));
Check("duplicate enqueue rejected", !ClipboardPasteQueue.Enqueue(Item("b")));
Check("queue count = 3", ClipboardPasteQueue.Count == 3);

Check("FIFO takes first", ClipboardPasteQueue.Take()?.Text == "a");
Check("queue count = 2", ClipboardPasteQueue.Count == 2);

ClipboardPasteQueue.Lifo = true;
Check("LIFO takes last", ClipboardPasteQueue.Take()?.Text == "c");
ClipboardPasteQueue.Lifo = false;

var remaining = ClipboardPasteQueue.Snapshot();
Check("remaining is b", remaining.Count == 1 && remaining[0].Text == "b");
Check("remove existing", ClipboardPasteQueue.Remove(remaining[0]));
Check("queue empty after remove", ClipboardPasteQueue.Count == 0);

// 容量上限：满了丢最早一条，不拒收新内容
for (var i = 0; i < 105; i++)
{
    ClipboardPasteQueue.Enqueue(Item("item-" + i));
}

Check("queue capped at 100", ClipboardPasteQueue.Count == 100);
Check("oldest evicted", ClipboardPasteQueue.Snapshot()[0].Text == "item-5");
ClipboardPasteQueue.Clear();
Check("clear empties queue", ClipboardPasteQueue.Count == 0);

// 条目转换：图片文件不存在时返回 null
var qStore = new ClipboardStore(100, TimeSpan.FromDays(30));
qStore.Add("queue source text", "probe");
var qTextEntry = qStore.Snapshot().First(e => e.Kind == ClipboardEntryKind.Text);
var fromText = ClipboardPasteQueue.FromEntry(qTextEntry, qStore);
Check("FromEntry text ok", fromText is not null && fromText.Text == "queue source text");

var ghostImage = Path.Combine(root, "ghost.png");
await File.WriteAllTextAsync(ghostImage, "x");
qStore.AddImage(ghostImage, 0x1234UL, 10, 10, 1, "probe");
var qImageEntry = qStore.Snapshot().First(e => e.Kind == ClipboardEntryKind.Image);
File.Delete(ghostImage);
Check("FromEntry missing image returns null", ClipboardPasteQueue.FromEntry(qImageEntry, qStore) is null);

// ---------------------------------------------------------------- 5. 旧数据兼容
Console.WriteLine("[5] legacy snapshot compatibility");

var legacyHistory = Path.Combine(root, "legacy-history.json");
var legacyMarks = Path.Combine(root, "legacy-marks.json");
var now = DateTime.Now.Ticks;

// 旧版字段：X(置顶) / TD(待办) / AR(归档) / AA(归档时间) / PU(置顶到期) / RA(提醒时间)
var legacyJson =
    "{\"V\":1,\"N\":4,\"E\":[" +
    "{\"K\":0,\"H\":\"" + ClipboardIndexEntry.HashOf("legacy pinned item") + "\",\"T\":\"legacy pinned item\",\"S\":\"probe\",\"C\":" + now + ",\"F\":false,\"X\":true,\"PU\":" + now + "}," +
    "{\"K\":0,\"H\":\"" + ClipboardIndexEntry.HashOf("legacy todo item") + "\",\"T\":\"legacy todo item\",\"S\":\"probe\",\"C\":" + now + ",\"F\":false,\"TD\":true,\"AR\":true,\"AA\":" + now + ",\"RA\":" + now + "}" +
    "]}";
await File.WriteAllTextAsync(legacyHistory, legacyJson);
await File.WriteAllTextAsync(legacyMarks, "{\"V\":1,\"N\":4,\"E\":[]}");

var legacy = ClipboardStore.LoadOrCreate(100, TimeSpan.FromDays(30), legacyHistory, legacyMarks, loadHistory: true);
Check("legacy snapshot loads without error", legacy.Count == 2);

var pinned = legacy.Snapshot().FirstOrDefault(e => e.Preview.Contains("pinned", StringComparison.Ordinal));
Check("legacy pin (X) merged into favorite", pinned is not null && pinned.IsFavorite);

var todo = legacy.Snapshot().FirstOrDefault(e => e.Preview.Contains("todo", StringComparison.Ordinal));
Check("legacy todo (TD) ignored, not favorite", todo is not null && !todo.IsFavorite);
Check("legacy favorite count = 1", legacy.FavoriteCount == 1);

// 重写一遍：旧字段不再被写出
var rewrittenHistory = Path.Combine(root, "rewritten-history.json");
var rewrittenMarks = Path.Combine(root, "rewritten-marks.json");
legacy.Persist(rewrittenHistory, rewrittenMarks);
var rewrittenJson = await File.ReadAllTextAsync(rewrittenHistory);
var rewrittenMarksJson = await File.ReadAllTextAsync(rewrittenMarks);
Check("legacy X not re-emitted", !rewrittenJson.Contains("\"X\":", StringComparison.Ordinal));
Check("legacy TD not re-emitted", !rewrittenJson.Contains("\"TD\":", StringComparison.Ordinal));
Check("legacy RA not re-emitted", !rewrittenJson.Contains("\"RA\":", StringComparison.Ordinal));

// 损坏文件不拖垮加载
var brokenPath = Path.Combine(root, "broken.json");
await File.WriteAllTextAsync(brokenPath, "{ this is not json ");
var broken = ClipboardStore.LoadOrCreate(100, TimeSpan.FromDays(30), brokenPath, brokenPath, loadHistory: true);
Check("broken snapshot falls back to empty", broken.Count == 0);

// ---------------------------------------------------------------- 6. 规模压测
Console.WriteLine("[6] scale (5000 entries x ~200 chars)");

var scalePath = Path.Combine(root, "scale.json");
var scaleMarks = Path.Combine(root, "scale-marks.json");
var scaleStore = new ClipboardStore(5000, TimeSpan.FromDays(30));
var rng = new Random(20260916);
for (var i = 0; i < 5000; i++)
{
    var chars = new char[200];
    for (var c = 0; c < chars.Length; c++)
    {
        chars[c] = (char)('a' + rng.Next(26));
    }

    scaleStore.Add(new string(chars), "bench");
}

Check("scale populated", scaleStore.Count == 5000);

var sw = System.Diagnostics.Stopwatch.StartNew();
scaleStore.Persist(scalePath, scaleMarks);
sw.Stop();
Console.WriteLine("        persist 5000: " + sw.ElapsedMilliseconds + " ms, size " + (new FileInfo(scalePath).Length / 1024) + " KB");

sw.Restart();
var scaleRestored = ClipboardStore.LoadOrCreate(5000, TimeSpan.FromDays(30), scalePath, scaleMarks, loadHistory: true);
sw.Stop();
var restoreMs = sw.ElapsedMilliseconds;
Console.WriteLine("        restore 5000: " + restoreMs + " ms, count " + scaleRestored.Count);
Check("scale restore count", scaleRestored.Count == 5000);
Check("restore 5000 under 3000ms", restoreMs < 3000);

sw.Restart();
scaleRestored.Persist(scalePath, scaleMarks);
sw.Stop();
Console.WriteLine("        re-persist (unchanged): " + sw.ElapsedMilliseconds + " ms");

// 检索延迟：5000 条上跑一次双关键词
sw.Restart();
var scaleHit = scaleRestored.Search("aaaa bbbb", 50);
sw.Stop();
Console.WriteLine("        search 5000 entries: " + sw.ElapsedMilliseconds + " ms, hits " + scaleHit.Count);
Check("search on 5000 under 200ms", sw.ElapsedMilliseconds < 200);

// ---------------------------------------------------------------- 7. 真实数据（只读副本）
if (args.Length > 0 && Directory.Exists(args[0]))
{
    Console.WriteLine("[7] real data load (read-only copy of " + args[0] + ")");

    var copyRoot = Path.Combine(root, "real");
    Directory.CreateDirectory(copyRoot);
    var realHistory = Path.Combine(copyRoot, "history.json");
    var realMarks = Path.Combine(copyRoot, "marks.json");
    File.Copy(Path.Combine(args[0], "history.json"), realHistory, true);
    File.Copy(Path.Combine(args[0], "marks.json"), realMarks, true);

    var real = ClipboardStore.LoadOrCreate(5000, TimeSpan.FromDays(90), realHistory, realMarks, loadHistory: true);
    var texts = real.Snapshot().Count(e => e.Kind == ClipboardEntryKind.Text);
    var images = real.Snapshot().Count(e => e.Kind == ClipboardEntryKind.Image);
    var files = real.Snapshot().Count(e => e.Kind == ClipboardEntryKind.File);
    Console.WriteLine("        loaded " + real.Count + " entries (text " + texts + ", image " + images + ", file " + files + "), favorites " + real.FavoriteCount);

    Check("real snapshot loads without error", real.Count > 0);

    var missingPayload = 0;
    foreach (var entry in real.Snapshot())
    {
        var ok = entry.Kind == ClipboardEntryKind.Image
            ? !string.IsNullOrEmpty(real.TryGetImagePath(entry.Id))
            : !string.IsNullOrEmpty(real.TryGetText(entry.Id));
        if (!ok)
        {
            missingPayload++;
        }
    }

    Console.WriteLine("        entries with missing payload: " + missingPayload);
    Check("no missing payloads in real data", missingPayload == 0);

    // 拿一条真实记录的首个词做检索，验证"加载出来的数据真的能搜到"
    var probeEntry = real.Snapshot().FirstOrDefault(e => e.Kind == ClipboardEntryKind.Text);
    if (probeEntry is not null)
    {
        var token = probeEntry.SearchText
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(t => t.Length >= 2) ?? string.Empty;

        if (token.Length > 0)
        {
            var hits = real.Search(token, 20);
            Console.WriteLine("        search token len " + token.Length + " -> hits " + hits.Count);
            Check("real data searchable", hits.Count > 0);
        }
    }

    // 真实数据重写一遍：不应报错，且旧字段不再出现
    var realOutHistory = Path.Combine(copyRoot, "out-history.json");
    var realOutMarks = Path.Combine(copyRoot, "out-marks.json");
    real.Persist(realOutHistory, realOutMarks);
    var realOutJson = await File.ReadAllTextAsync(realOutHistory);
    Check("real data re-persist drops legacy fields", !realOutJson.Contains("\"X\":", StringComparison.Ordinal) && !realOutJson.Contains("\"TD\":", StringComparison.Ordinal));

    var realReload = ClipboardStore.LoadOrCreate(5000, TimeSpan.FromDays(90), realOutHistory, realOutMarks, loadHistory: true);
    Check("real data survives rewrite round-trip", realReload.Count == real.Count);
}

// ---------------------------------------------------------------- 8. 设置兼容
// 旧 settings.json 里带着已删除的键（ReminderSound / SortTodosByDue / TodoAutoPin / WhenQuickOptions）。
// 如果反序列化失败，Load() 会静默回退默认值 —— 用户的 Win+V 热键就被悄悄改回 Ctrl+Shift+V。
// 这类静默失败只能靠"读回来的值 vs 文件里的值"对比发现。
Console.WriteLine("[8] settings compatibility");

var settingsPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "Lertaro",
    "Lertaro.Plugins.ClipboardHistory",
    "settings.json");

if (File.Exists(settingsPath))
{
    var rawSettings = await File.ReadAllTextAsync(settingsPath);
    using var settingsDoc = System.Text.Json.JsonDocument.Parse(rawSettings);
    var rawHotkey = settingsDoc.RootElement.TryGetProperty("Hotkey", out var hk) ? hk.GetString() : null;

    var live = ClipboardSettings.Current;
    Console.WriteLine("        file hotkey len " + (rawHotkey?.Length ?? 0) + ", loaded hotkey len " + live.Hotkey.Length);
    Check("settings with removed keys still parse", rawHotkey is null || live.Hotkey == rawHotkey);
    Check("LastSpace in range", live.LastSpace is >= 0 and <= 2);
    Check("MaxEntries preserved", live.MaxEntries is >= 50 and <= 200_000);
}
else
{
    Console.WriteLine("        (no settings.json, skipped)");
}

// ---------------------------------------------------------------- 9. 高亮区间
Console.WriteLine("[9] highlight ranges");

var hlTokens = new List<string> { "abc" };
var hl1 = ClipboardHighlight.Ranges("abc and abc again", hlTokens);
Check("two occurrences -> two ranges", hl1.Count == 2);
Check("first range at 0", hl1.Count == 2 && hl1[0] == (0, 3));
Check("second range at 8", hl1.Count == 2 && hl1[1] == (8, 11));

var hl2 = ClipboardHighlight.Ranges("ABCDEF", ["abc"]);
Check("case-insensitive hit", hl2.Count == 1 && hl2[0] == (0, 3));

var hl3 = ClipboardHighlight.Ranges("abcdef", ["bcd", "cde"]);
Check("overlapping ranges merged", hl3.Count == 1 && hl3[0] == (1, 5));

var hl4 = ClipboardHighlight.Ranges("abcdef", ["abc", "def"]);
Check("touching ranges merged into one run", hl4.Count == 1 && hl4[0] == (0, 6));

var hl5 = ClipboardHighlight.Ranges("aaaa", ["aa", "aa"]);
Check("duplicate tokens merged", hl5.Count == 1 && hl5[0] == (0, 4));

// 上限作用在"合并前的原始命中"上：200 个连续命中被截到 64 个，
// 合并后是一整段 (0,64)，而不是 200 段把整行刷满。
var hl6 = ClipboardHighlight.Ranges(new string('a', 200), ["a"]);
Check("raw hit count capped at 64, then merged", hl6.Count == 1 && hl6[0] == (0, ClipboardHighlight.MaxRanges));

Check("empty text -> no ranges", ClipboardHighlight.Ranges("", hlTokens).Count == 0);
Check("empty tokens -> no ranges", ClipboardHighlight.Ranges("abc", []).Count == 0);
Check("null text -> no ranges", ClipboardHighlight.Ranges(null, hlTokens).Count == 0);

Check("HasHit true", ClipboardHighlight.HasHit("xxABCxx", hlTokens));
Check("HasHit false", !ClipboardHighlight.HasHit("xxxxxxx", hlTokens));
Check("HasHit empty tokens", !ClipboardHighlight.HasHit("abc", []));

// 摘要：命中点远离行首时必须改用命中处附近的片段，两侧补省略号
var deepText = new string('x', 1500) + "TAILNEEDLE" + new string('y', 200);
var deepSnippet = ClipboardHighlight.Snippet(deepText, ["tailneedle"]);
Check("snippet not null", deepSnippet is not null);
Check("snippet starts with ellipsis", deepSnippet is not null && deepSnippet.StartsWith("…", StringComparison.Ordinal));
Check("snippet ends with ellipsis", deepSnippet is not null && deepSnippet.EndsWith("…", StringComparison.Ordinal));
Check("snippet contains the keyword", deepSnippet is not null && deepSnippet.Contains("TAILNEEDLE", StringComparison.OrdinalIgnoreCase));

// 换行必须压成空格：行高恒定是列表的硬约束
var multiline = "line1\nline2 NEEDLE line3\nline4";
var mlSnippet = ClipboardHighlight.Snippet(multiline, ["needle"]);
Check("snippet has no raw newline", mlSnippet is not null && !mlSnippet.Contains('\n'));

Check("snippet null when no hit", ClipboardHighlight.Snippet("nothing here", ["zzz"]) is null);
Check("snippet null on empty", ClipboardHighlight.Snippet("", ["zzz"]) is null);

// 收藏一条历史里已存在的条目，不应改变历史顺序（v0.14.0 曾经把它挪到第 0 位）
var order = new ClipboardStore(100, TimeSpan.FromDays(30));
order.Add("first-added", "probe");
order.Add("second-added", "probe");
order.Add("third-added", "probe");
var beforeOrder = order.Snapshot().Select(e => e.Preview).ToList();
var promotedId = order.AddFavorite("first-added", "panel");
var afterOrder = order.Snapshot().Select(e => e.Preview).ToList();
Check("AddFavorite keeps index order", beforeOrder.SequenceEqual(afterOrder));
Check("AddFavorite still marks favorite", order.Snapshot().First(e => e.Id == promotedId).IsFavorite);
Check("AddFavorite promoted content intact", order.TryGetText(promotedId) == "first-added");

// 面板层面"收藏不置顶"的存储侧不变量：ToggleFavorite 只是翻标记，绝不改动索引顺序。
// 早先历史视图会为收藏单独建一个置顶分组，同一条记录因此在历史里出现两行。
var toggleOrder = new ClipboardStore(100, TimeSpan.FromDays(30));
toggleOrder.Add("alpha", "probe");
toggleOrder.Add("beta", "probe");
toggleOrder.Add("gamma", "probe");
var beforeToggle = toggleOrder.Snapshot().Select(e => e.Preview).ToList();
var alphaId = toggleOrder.Snapshot().First(e => e.Preview == "alpha").Id;
toggleOrder.ToggleFavorite(alphaId);
var afterToggle = toggleOrder.Snapshot().Select(e => e.Preview).ToList();
Check("ToggleFavorite keeps index order", beforeToggle.SequenceEqual(afterToggle));
Check("ToggleFavorite count unchanged", toggleOrder.Count == 3);
Check("ToggleFavorite keeps alpha last", afterToggle[2] == "alpha");
Check("ToggleFavorite sets flag", toggleOrder.Snapshot().First(e => e.Id == alphaId).IsFavorite);

// ---------------------------------------------------------------- 10. 删除撤销
Console.WriteLine("[10] delete undo");

var undo = new ClipboardStore(100, TimeSpan.FromDays(30));
undo.Add("undo-alpha", "probe");
undo.Add("undo-beta", "probe");
undo.Add("undo-gamma", "probe");
var undoBefore = undo.Snapshot().Select(e => e.Preview).ToList();
var betaId = undo.Snapshot().First(e => e.Preview == "undo-beta").Id;

Check("remove returns true", undo.Remove(betaId));
Check("count drops after remove", undo.Count == 2);
Check("undo restores the entry", undo.TryUndoDelete());
Check("count back after undo", undo.Count == 3);
Check("undo keeps original position", undo.Snapshot().Select(e => e.Preview).SequenceEqual(undoBefore));
Check("undo keeps payload", undo.TryGetText(betaId) == "undo-beta");
Check("undo only once", !undo.TryUndoDelete());

// 墓碑不能被撤销事件误伤：重建 store 后同内容必须还能再写进来
var undoStorePath = Path.Combine(root, "undo-history.json");
var undoMarksPath = Path.Combine(root, "undo-marks.json");
undo.Persist(undoStorePath, undoMarksPath);
Check("undo survives persist round trip",
    ClipboardStore.LoadOrCreate(100, TimeSpan.FromDays(30), undoStorePath, undoMarksPath, loadHistory: true)
        .Snapshot().Any(e => e.Preview == "undo-beta"));

// ---------------------------------------------------------------- 11. 双进程收敛
// App 与 hook 各持一份 store、各写一份快照。这里用两个实例共用同一对文件来模拟：
// 新增要能补进来，收藏要按 U 收敛，删除要能靠墓碑传过去且不吞掉之后的新复制。
Console.WriteLine("[11] cross-process reconcile");

var xRoot = Path.Combine(root, "xproc");
Directory.CreateDirectory(xRoot);
var xHistory = Path.Combine(xRoot, "history.json");
var xMarks = Path.Combine(xRoot, "marks.json");

var app = new ClipboardStore(500, TimeSpan.FromDays(30));
app.Add("shared entry", "app");
app.Persist(xHistory, xMarks);

var hook = ClipboardStore.LoadOrCreate(500, TimeSpan.FromDays(30), xHistory, xMarks, loadHistory: true);
Check("second process restores the snapshot", hook.Count == 1);

app.Add("only in app", "app");
app.Persist(xHistory, xMarks);
var mergedNew = hook.MergeFromDisk(xHistory, xMarks);
Check("merge picks up entries from the other process", mergedNew == 1 && hook.Count == 2);

var sharedInHook = hook.Snapshot().First(e => e.Preview == "shared entry");
hook.ToggleFavorite(sharedInHook.Id);
hook.Persist(xHistory, xMarks);
app.MergeFromDisk(xHistory, xMarks);
Check("favorite reaches the other process",
    app.Snapshot().First(e => e.Preview == "shared entry").IsFavorite);

var sharedInApp = app.Snapshot().First(e => e.Preview == "shared entry");
app.ToggleFavorite(sharedInApp.Id);
app.Persist(xHistory, xMarks);
hook.MergeFromDisk(xHistory, xMarks);
Check("newer unfavorite wins over older favorite",
    !hook.Snapshot().First(e => e.Preview == "shared entry").IsFavorite);

var delTarget = app.Snapshot().First(e => e.Preview == "only in app");
app.Remove(delTarget.Id);
app.Persist(xHistory, xMarks);
hook.MergeFromDisk(xHistory, xMarks);
Check("delete propagates through the tombstone",
    !hook.Snapshot().Any(e => e.Preview == "only in app"));

Check("same content can be copied again after delete", hook.Add("only in app", "hook"));
hook.Persist(xHistory, xMarks);
app.MergeFromDisk(xHistory, xMarks);
Check("old tombstone does not swallow the new copy",
    app.Snapshot().Any(e => e.Preview == "only in app"));

// ---------------------------------------------------------------- 12. 筛选语法
Console.WriteLine("[12] search clauses");

var q1 = ClipboardSearchQuery.Parse("type:image fav:yes after:2026-01-01 alpha");
Check("type: parsed", q1.Kind == ClipboardEntryKind.Image);
Check("fav: parsed", q1.Favorite == true);
Check("after: parsed", q1.After is not null && q1.After.Value == new DateTime(2026, 1, 1));
Check("keywords kept alongside clauses", q1.Keywords.Count == 1 && q1.Keywords[0] == "alpha");
Check("HasClauses true", q1.HasClauses);

Check("full-width colon accepted", ClipboardSearchQuery.Parse("type\uFF1Atext").Kind == ClipboardEntryKind.Text);
Check("fav:no parsed", ClipboardSearchQuery.Parse("fav:no").Favorite == false);
Check("before: covers the whole day",
    ClipboardSearchQuery.Parse("before:2026-03-01").Before is { } b && b.TimeOfDay > TimeSpan.FromHours(23));
Check("slash date accepted", ClipboardSearchQuery.Parse("after:2026/03/01").After is not null);
Check("keyword alias txt", ClipboardSearchQuery.Parse("type:txt").Kind == ClipboardEntryKind.Text);
Check("unknown prefix stays a keyword", ClipboardSearchQuery.Parse("foo:bar").Keywords.Count == 1);
Check("plain text has no clauses", !ClipboardSearchQuery.Parse("alpha beta").HasClauses);

var clauseStore = new ClipboardStore(100, TimeSpan.FromDays(30));
clauseStore.Add("alpha text entry", "probe");
clauseStore.Add("alpha other entry", "probe");
var favClauseId = clauseStore.Snapshot().First().Id;
clauseStore.ToggleFavorite(favClauseId);

Check("type:text keeps text entries", clauseStore.Search("type:text alpha", 10).Count == 2);
Check("type:image excludes text entries", clauseStore.Search("type:image alpha", 10).Count == 0);
Check("fav:yes returns only favorites", clauseStore.Search("fav:yes", 10).Count == 1);
Check("fav:no returns the rest", clauseStore.Search("fav:no", 10).Count == 1);
Check("after: future date filters everything out", clauseStore.Search("after:2999-01-01", 10).Count == 0);
Check("before: future date keeps everything", clauseStore.Search("before:2999-01-01", 10).Count == 2);
Check("structured-only query is not 'latest N'", clauseStore.Search("type:file", 10).Count == 0);

// ---------------------------------------------------------------- 13. 快照损坏恢复
Console.WriteLine("[13] snapshot recovery");

var cRoot = Path.Combine(root, "corrupt");
Directory.CreateDirectory(cRoot);
var cHistory = Path.Combine(cRoot, "history.json");
var cMarks = Path.Combine(cRoot, "marks.json");

var c1 = new ClipboardStore(100, TimeSpan.FromDays(30));
c1.Add("recover one", "probe");
c1.Persist(cHistory, cMarks);
c1.Add("recover two", "probe");
c1.Persist(cHistory, cMarks);
Check("backup snapshot created on overwrite", File.Exists(cHistory + ".bak"));

File.WriteAllText(cHistory, "{ this is not json");
var recovered = ClipboardStore.LoadOrCreate(100, TimeSpan.FromDays(30), cHistory, cMarks, loadHistory: true);
Check("corrupt main snapshot recovered from .bak", recovered.Count == 1);
Check("recovered entry matches the backup", recovered.Snapshot().Any(e => e.Preview == "recover one"));
Check("recovered payload intact",
    recovered.Snapshot().Count == 1 && recovered.TryGetText(recovered.Snapshot()[0].Id) == "recover one");

File.WriteAllText(cHistory, "still broken");
File.WriteAllText(cHistory + ".bak", "broken too");
var noSnapshot = ClipboardStore.LoadOrCreate(100, TimeSpan.FromDays(30), cHistory, cMarks, loadHistory: true);
Check("both snapshots corrupt -> empty store, no crash", noSnapshot.Count == 0);

// ---------------------------------------------------------------- 14. 上限热更新
Console.WriteLine("[14] limit hot reload");

var lim = new ClipboardStore(100, TimeSpan.FromDays(30));
for (var i = 0; i < 6; i++)
{
    lim.Add("limit entry " + i, "probe");
}

lim.ToggleFavorite(lim.Snapshot().First(e => e.Preview == "limit entry 0").Id);
lim.ApplyLimits(3, TimeSpan.FromDays(30));
Check("capacity applied without restart", lim.Count == 3);
Check("favorite exempt from live trim", lim.Snapshot().Any(e => e.Preview == "limit entry 0"));
Check("live limit marks store dirty", lim.Dirty);

lim.ApplyLimits(100, TimeSpan.Zero);
Check("zero retention means unlimited, not 'expire all'", lim.Count == 3);

// ---------------------------------------------------------------- 汇总
Console.WriteLine();
Console.WriteLine("RESULT: " + passes + " passed, " + failures + " failed");
Console.WriteLine(failures == 0 ? "OVERALL = PASS" : "OVERALL = FAIL");

try
{
    Directory.Delete(root, true);
}
catch
{
    // 临时目录删不掉无妨
}

return failures == 0 ? 0 : 1;
