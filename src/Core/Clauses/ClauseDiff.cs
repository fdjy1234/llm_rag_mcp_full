using System.Text;
using System.Text.RegularExpressions;
using LlmRag.Core.Rag;

namespace LlmRag.Core.Clauses;

public enum SectionChangeKind { Added, Removed, Changed, Renamed }

public enum DiffKind { Same, Removed, Added }

public record DiffPart(DiffKind Kind, string Text);

/// <summary>一條條文的差異。Renamed 代表只有條號或標題不同，內文相同。新增時沒有 OldTitle，刪除時沒有 NewTitle。</summary>
public record SectionChange(SectionChangeKind Kind, string? OldTitle, string? NewTitle, IReadOnlyList<DiffPart> Parts);

public record ClauseDiffResult(IReadOnlyList<SectionChange> Changes, int UnchangedSections)
{
    public int Count(SectionChangeKind kind) => Changes.Count(c => c.Kind == kind);
}

/// <summary>
/// 比對兩版條款。先把條文配對（標題相同，或內文夠相似），再標出每一條改了哪些字。
/// 插入一條造成後面條號順移時，後面的條文仍配得起來。空白與換行的差異不算改動。
/// </summary>
public static partial class ClauseDiff
{
    private const int MaxCells = 4_000_000;   // LCS 表格上限；超過就整段視為改寫，避免超長文件耗盡記憶體

    private sealed record Section(string Parent, string Number, string Name, string Title, string Body)
    {
        public string Key { get; } = Squash(Body);
        private HashSet<(char, char)>? _pairs;
        public HashSet<(char, char)> Pairs => _pairs ??= Key.Zip(Key.Skip(1)).ToHashSet();
    }

    public static ClauseDiffResult Compare(string oldText, string newText)
    {
        var (old, current) = (Parse(oldText), Parse(newText));
        var matchOfOld = Match(old, current);
        var matchOfNew = new int[current.Count];
        Array.Fill(matchOfNew, -1);
        for (var i = 0; i < old.Count; i++) if (matchOfOld[i] >= 0) matchOfNew[matchOfOld[i]] = i;

        // 依新版的順序列出；刪除的條文放在它原本前一條的後面
        var removedAfter = new Dictionary<int, List<Section>>();
        var anchor = -1;
        for (var i = 0; i < old.Count; i++)
        {
            if (matchOfOld[i] >= 0) { anchor = matchOfOld[i]; continue; }
            if (!removedAfter.TryGetValue(anchor, out var list)) removedAfter[anchor] = list = [];
            list.Add(old[i]);
        }

        var changes = new List<SectionChange>();
        var unchanged = 0;
        void AddRemoved(int after)
        {
            foreach (var s in removedAfter.GetValueOrDefault(after) ?? [])
                changes.Add(new(SectionChangeKind.Removed, s.Title, null, Whole(DiffKind.Removed, s.Body)));
        }
        AddRemoved(-1);
        for (var j = 0; j < current.Count; j++)
        {
            var s = current[j];
            if (matchOfNew[j] < 0) changes.Add(new(SectionChangeKind.Added, null, s.Title, Whole(DiffKind.Added, s.Body)));
            else
            {
                var before = old[matchOfNew[j]];
                if (before.Key != s.Key) changes.Add(new(SectionChangeKind.Changed, before.Title, s.Title, DiffText(before.Body, s.Body)));
                else if (Squash(before.Title) != Squash(s.Title)) changes.Add(new(SectionChangeKind.Renamed, before.Title, s.Title, []));
                else unchanged++;
            }
            AddRemoved(j);
        }
        return new(changes, unchanged);
    }

    private static List<DiffPart> Whole(DiffKind kind, string body) => body.Length == 0 ? [] : [new(kind, body)];

    // ---------- 分條 ----------

    private const string Numerals = "〇零一二三四五六七八九十百千";

    [GeneratedRegex(@"^\s*(第\s*[" + Numerals + @"\d]+\s*[編章節條款](?:\s*之\s*[" + Numerals + @"\d]+)?|[" + Numerals + @"]+、|\d+(?:\.\d+)*[.、]?(?=\s))[\s:：]*(.*)$")]
    private static partial Regex NumberedTitle();

    /// <summary>純文字檔沒有 # 標題，行首的「第一條 標題」就是標題；後面直接接內文的不拆開。</summary>
    [GeneratedRegex(@"^\s*第\s*[" + Numerals + @"\d]+\s*[編章節條](?:\s*之\s*[" + Numerals + @"\d]+)?(?:[\s:：].{0,40})?$")]
    private static partial Regex PlainHeading();

    private static List<Section> Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var headings = new string?[7];
        var (level, body, sections, inFence) = (0, new List<string>(), new List<Section>(), false);

        void Flush()
        {
            var content = string.Join('\n', body).Trim();
            body.Clear();
            var title = level == 0 ? "" : headings[level]!;
            if (content.Length == 0 && title.Length == 0) return;
            var match = NumberedTitle().Match(title);
            var parents = headings.Take(level).Where(h => h is not null).Select(h => NameOf(h!));
            sections.Add(new(string.Join('›', parents), match.Success ? Squash(match.Groups[1].Value) : "", NameOf(title),
                title.Length == 0 ? "標題之前的內容" : title, content));
        }

        for (var i = MarkdownChunker.SkipFrontMatter(lines, out _); i < lines.Length; i++)
        {
            var line = lines[i];
            if (line == "\f") continue;   // PDF 換頁
            if (line.TrimStart().StartsWith("```") || line.TrimStart().StartsWith("~~~")) inFence = !inFence;
            var heading = inFence ? System.Text.RegularExpressions.Match.Empty : MarkdownChunker.HeadingRegex().Match(line);
            var isPlain = !inFence && !heading.Success && PlainHeading().IsMatch(line);
            if (!heading.Success && !isPlain) { body.Add(line); continue; }
            Flush();
            level = heading.Success ? heading.Groups[1].Length : 6;
            headings[level] = heading.Success ? heading.Groups[2].Value.Trim() : line.Trim();
            Array.Clear(headings, level + 1, headings.Length - level - 1);
        }
        Flush();
        return sections;
    }

    /// <summary>去掉條號的標題，例如「第五條 應備文件」→「應備文件」。</summary>
    private static string NameOf(string title) => Squash(NumberedTitle().Match(title) is { Success: true } m ? m.Groups[2].Value : title);

    private static string Squash(string text)
    {
        if (!text.Any(char.IsWhiteSpace)) return text;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text) if (!char.IsWhiteSpace(c)) sb.Append(c);
        return sb.ToString();
    }

    // ---------- 配對 ----------

    /// <summary>每一條舊條文對應的新條文；沒有對應時為 -1。</summary>
    private static int[] Match(List<Section> old, List<Section> current)
    {
        var result = new int[old.Count];
        Array.Fill(result, -1);
        var taken = new bool[current.Count];

        // 標題與內文都相同的先配對，剩下的才需要比相似度
        var same = new Dictionary<(string, string, string), Queue<int>>();
        for (var j = 0; j < current.Count; j++)
        {
            var key = (current[j].Parent, current[j].Name, current[j].Key);
            if (!same.TryGetValue(key, out var queue)) same[key] = queue = new();
            queue.Enqueue(j);
        }
        for (var i = 0; i < old.Count; i++)
            if (same.TryGetValue((old[i].Parent, old[i].Name, old[i].Key), out var queue) && queue.TryDequeue(out var j)) (result[i], taken[j]) = (j, true);

        var left = Enumerable.Range(0, old.Count).Where(i => result[i] < 0).ToList();
        var right = Enumerable.Range(0, current.Count).Where(j => !taken[j]).ToList();
        var compareAll = (long)left.Count * right.Count <= 250_000;
        var candidates = new List<(double Score, int Old, int New)>();
        foreach (var i in left)
            foreach (var j in right)
            {
                var (a, b) = (old[i], current[j]);
                var sameName = a.Name.Length > 0 && a.Name == b.Name;
                var sameNumber = a.Number.Length > 0 && a.Number == b.Number;
                if (!compareAll && !sameName && !sameNumber) continue;
                var sameParent = a.Parent == b.Parent;
                var similar = Similarity(a, b);
                if ((sameName && (sameParent || similar >= 0.3)) || similar >= 0.5 || (sameNumber && sameParent && similar >= 0.3))
                    candidates.Add((similar + (sameName ? 1 : 0) + (sameParent ? 0.3 : 0) + (sameNumber ? 0.2 : 0), i, j));
            }
        foreach (var (_, i, j) in candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Old).ThenBy(c => c.New))
            if (result[i] < 0 && !taken[j]) (result[i], taken[j]) = (j, true);
        return result;
    }

    /// <summary>相鄰兩字組合的重疊程度，0 到 1。</summary>
    private static double Similarity(Section a, Section b)
    {
        if (a.Pairs.Count == 0 || b.Pairs.Count == 0) return a.Key.Length > 0 && a.Key == b.Key ? 1 : 0;
        var (small, large) = a.Pairs.Count < b.Pairs.Count ? (a.Pairs, b.Pairs) : (b.Pairs, a.Pairs);
        return 2.0 * small.Count(large.Contains) / (small.Count + large.Count);
    }

    // ---------- 逐字比對 ----------

    [GeneratedRegex(@"[^。；\n]*(?:[。；\n]\s*|$)")]
    private static partial Regex Sentence();

    /// <summary>數字（含國字數字）與英文單字不拆開，「三千」改「五千」才會整個標出來。</summary>
    [GeneratedRegex(@"(?:\d+(?:[.,]\d+)*|[A-Za-z]+|[" + Numerals + @"萬億]+|.)\s*", RegexOptions.Singleline)]
    private static partial Regex Token();

    internal static IReadOnlyList<DiffPart> DiffText(string before, string after)
    {
        // 先比句子，再對改過的句子比字：長條文才不會太慢
        var parts = new List<DiffPart>();
        foreach (var (same, a, b) in Runs(Split(Sentence(), before), Split(Sentence(), after)))
        {
            if (same) { parts.Add(new(DiffKind.Same, string.Concat(b))); continue; }
            var words = Runs(Split(Token(), string.Concat(a)), Split(Token(), string.Concat(b))).ToList();
            for (var i = 0; i < words.Count; i++)
            {
                // 兩處改動之間只隔一兩個字時併在一起，才讀得懂
                var (equal, x, y) = words[i];
                var isIsland = equal && i > 0 && i < words.Count - 1 && Squash(string.Concat(y)).Length <= 2;
                if (equal && !isIsland) { parts.Add(new(DiffKind.Same, string.Concat(y))); continue; }
                parts.Add(new(DiffKind.Removed, string.Concat(x)));
                parts.Add(new(DiffKind.Added, string.Concat(y)));
            }
        }
        return Merge(parts);
    }

    private static List<string> Split(Regex pattern, string text) => pattern.Matches(text).Select(m => m.Value).Where(v => v.Length > 0).ToList();

    /// <summary>把兩次「相同」之間的刪除併成一段、新增併成一段，刪除在前。</summary>
    private static List<DiffPart> Merge(List<DiffPart> parts)
    {
        var result = new List<DiffPart>();
        var (removed, added, same) = (new StringBuilder(), new StringBuilder(), new StringBuilder());
        void Emit(StringBuilder sb, DiffKind kind)
        {
            if (sb.Length > 0) result.Add(new(kind, sb.ToString()));
            sb.Clear();
        }
        foreach (var p in parts.Where(p => p.Text.Length > 0))
        {
            if (p.Kind == DiffKind.Same)
            {
                Emit(removed, DiffKind.Removed);
                Emit(added, DiffKind.Added);
                same.Append(p.Text);
                continue;
            }
            Emit(same, DiffKind.Same);
            (p.Kind == DiffKind.Removed ? removed : added).Append(p.Text);
        }
        Emit(same, DiffKind.Same);
        Emit(removed, DiffKind.Removed);
        Emit(added, DiffKind.Added);
        return result;
    }

    /// <summary>最長共同子序列，切成「相同」與「不同」交替的區段。比較時忽略空白。</summary>
    private static IEnumerable<(bool Same, List<string> Old, List<string> New)> Runs(List<string> a, List<string> b)
    {
        // 字詞換成編號再比，比直接比字串快很多
        var ids = new Dictionary<string, int>();
        int Id(string text)
        {
            var key = Squash(text);
            if (!ids.TryGetValue(key, out var id)) ids[key] = id = ids.Count;
            return id;
        }
        var (ka, kb) = (a.Select(Id).ToArray(), b.Select(Id).ToArray());
        var start = 0;
        while (start < ka.Length && start < kb.Length && ka[start] == kb[start]) start++;
        var end = 0;
        while (end < ka.Length - start && end < kb.Length - start && ka[^(end + 1)] == kb[^(end + 1)]) end++;
        var (n, m) = (ka.Length - start - end, kb.Length - start - end);

        var keep = new List<(int, int)>();
        for (var i = 0; i < start; i++) keep.Add((i, i));
        if (n > 0 && m > 0 && (long)n * m <= MaxCells)
        {
            var width = m + 1;
            var lcs = new int[(n + 1) * width];
            for (var i = n - 1; i >= 0; i--)
            {
                var row = lcs.AsSpan(i * width, width);
                var below = lcs.AsSpan((i + 1) * width, width);
                var token = ka[start + i];
                for (var j = m - 1; j >= 0; j--)
                    row[j] = token == kb[start + j] ? below[j + 1] + 1 : Math.Max(below[j], row[j + 1]);
            }
            for (int i = 0, j = 0; i < n && j < m;)
            {
                if (ka[start + i] == kb[start + j]) keep.Add((start + i++, start + j++));
                else if (lcs[(i + 1) * width + j] >= lcs[i * width + j + 1]) i++;
                else j++;
            }
        }
        for (var i = end; i > 0; i--) keep.Add((ka.Length - i, kb.Length - i));
        keep.Add((ka.Length, kb.Length));

        var (x, y) = (0, 0);
        var (sameOld, sameNew) = (new List<string>(), new List<string>());
        foreach (var (i, j) in keep)
        {
            if (i > x || j > y)
            {
                if (sameNew.Count > 0) { yield return (true, sameOld, sameNew); (sameOld, sameNew) = ([], []); }
                yield return (false, a[x..i], b[y..j]);
            }
            if (i < a.Count && j < b.Count) { sameOld.Add(a[i]); sameNew.Add(b[j]); }
            (x, y) = (i + 1, j + 1);
        }
        if (sameNew.Count > 0) yield return (true, sameOld, sameNew);
    }
}
