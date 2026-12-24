using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Exceptions;

namespace LlmRag.Core.Rag.Import;

/// <summary>
/// PDF → Markdown。PDF 只記錄每個字的位置，沒有段落或標題，所以要自己重建：
/// 同一基線的字組成一行、雙欄先讀完一欄、去掉重複的頁首頁尾、把自動換行接回來、字級明顯較大的行當成標題。
/// </summary>
internal static partial class PdfConverter
{
    private const int MaxPages = 2000;
    private const int MaxHeadingLength = 60;
    private const int MaxFontHeadingLevels = 4;
    private const double HeadingRatio = 1.15;     // 比內文大 15% 以上才算標題
    private const double MarginRatio = 0.12;      // 頁首頁尾只在上下 12% 的範圍內找

    [GeneratedRegex(@"^[-–—\s]*(?:第?\s*\d+\s*頁?|\d+\s*[/／]\s*\d+|第\s*\d+\s*頁.{0,6}共\s*\d+\s*頁|page\s*\d+(\s*of\s*\d+)?)[-–—\s]*$", RegexOptions.IgnoreCase)]
    private static partial Regex PageNumberRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    /// <summary>項目符號或編號開頭的行，不會是上一行的延續。</summary>
    [GeneratedRegex(@"^(?:[•●■◆▪○‧·*-]\s*|[(（]?[一二三四五六七八九十\d]{1,3}[)）、.．]\s*)")]
    private static partial Regex ListItemRegex();

    /// <summary>一行字。Right 用來判斷這行是不是寫到欄位邊界才換行；Edge 是所在欄位的右邊界。</summary>
    private sealed record Line(string Text, double Size, double Left, double Right, double Baseline)
    {
        public double Edge { get; init; }
    }

    private sealed record PageLines(double Height, IReadOnlyList<Line> Lines, bool HasImages);

    public static string Convert(byte[] bytes)
    {
        List<PageLines> pages;
        try
        {
            using var pdf = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            if (pdf.NumberOfPages > MaxPages) throw new ImportException($"PDF 超過 {MaxPages} 頁上限。");
            pages = pdf.GetPages().Select(p => new PageLines(p.Height, ReadLines(p), p.GetImages().Any())).ToList();
        }
        catch (PdfDocumentEncryptedException)
        {
            throw new ImportException("這個 PDF 有密碼保護，請先移除密碼再上傳。");
        }
        catch (Exception ex) when (ex is not ImportException and not OutOfMemoryException)
        {
            throw new ImportException("無法讀取這個 PDF 檔案，可能已損毀。");   // PdfPig 對損毀檔案會丟出各種例外
        }

        var characters = pages.Sum(p => p.Lines.Sum(l => l.Text.Length));
        if (characters == 0) throw new ImportException("這個 PDF 沒有可擷取的文字，看起來是掃描檔。請先用 OCR 軟體轉成可搜尋的 PDF 再上傳。");
        var unreadable = pages.Sum(p => p.Lines.Sum(l => l.Text.Count(c => c == '\uFFFD' || char.IsControl(c) || c is >= '\uE000' and <= '\uF8FF')));
        if (unreadable > characters * 0.3) throw new ImportException("這個 PDF 的字型沒有文字對照資訊，擷取出來會是亂碼。請先用 OCR 軟體轉換再上傳。");

        return MarkdownBlocks.Render(ToBlocks(RemoveHeadersAndFooters(pages)));
    }

    private static List<Block> ToBlocks(List<PageLines> pages)
    {
        var bodySize = pages.SelectMany(p => p.Lines).GroupBy(l => l.Size).MaxBy(g => g.Sum(l => l.Text.Length))?.Key ?? 0;
        bool IsHeading(Line l) => l.Size >= bodySize * HeadingRatio && l.Text.Length <= MaxHeadingLength && l.Text.Any(char.IsLetter);
        var headingSizes = pages.SelectMany(p => p.Lines).Where(IsHeading).Select(l => l.Size).Distinct().OrderDescending().ToList();
        int? LevelOf(Line l) => IsHeading(l) ? Math.Min(MaxFontHeadingLevels, headingSizes.IndexOf(l.Size) + 1) : null;

        var blocks = new List<Block>();
        for (var i = 0; i < pages.Count; i++)
        {
            if (i > 0) blocks.Add(new Block("", PageBreak: true));
            // 不能默默漏掉：讓使用者與模型都知道這頁有內容沒讀到
            if (pages[i] is { Lines.Count: 0, HasImages: true }) blocks.Add(new Block($"（第 {i + 1} 頁沒有可擷取的文字，可能是掃描影像。）"));

            Line? previous = null;
            foreach (var line in pages[i].Lines)
            {
                var level = LevelOf(line);
                if (previous is not null && level == LevelOf(previous) && Continues(previous, line))
                    blocks[^1] = blocks[^1] with { Text = Join(blocks[^1].Text, line.Text) };
                else
                    blocks.Add(new Block(line.Text, level));
                previous = line;
            }
        }
        return blocks;
    }

    /// <summary>上一行寫到右邊界才換行，而且兩行緊鄰、大小相同，就是同一段。</summary>
    private static bool Continues(Line previous, Line line) =>
        previous.Right >= previous.Edge - 2 * previous.Size
        && Math.Abs(previous.Size - line.Size) < 0.5
        && previous.Baseline - line.Baseline is var gap && gap > 0 && gap <= 2.5 * line.Size
        && !ListItemRegex().IsMatch(line.Text) && !MarkdownBlocks.IsClause(line.Text);

    private static string Join(string a, string b) => IsCjk(a[^1]) || IsCjk(b[0]) ? a + b : a + " " + b;

    private static List<PageLines> RemoveHeadersAndFooters(List<PageLines> pages)
    {
        static bool InMargin(PageLines p, Line l) => l.Baseline > p.Height * (1 - MarginRatio) || l.Baseline < p.Height * MarginRatio;
        static string Key(Line l) => Digits().Replace(l.Text, "#");

        var repeated = pages.SelectMany(p => p.Lines.Where(l => InMargin(p, l)).Select(Key).Distinct())
            .GroupBy(k => k).Where(g => g.Count() >= Math.Max(2, pages.Count * 0.5)).Select(g => g.Key).ToHashSet();
        return pages.Select(p => p with
        {
            Lines = p.Lines.Where(l => !(InMargin(p, l) && (repeated.Contains(Key(l)) || PageNumberRegex().IsMatch(l.Text)))).ToList(),
        }).ToList();
    }

    // ---- 從字的位置組成行 ----

    /// <summary>一個字；SpaceBefore 代表原稿在它前面有空白字元。</summary>
    private readonly record struct Glyph(Letter Letter, bool SpaceBefore);

    /// <summary>
    /// 部分軟體（例如 Chrome）產生的 PDF 會把「一」「日」「用」記成外觀相同的部首字（⼀⽇⽤）或相容字，
    /// 使用者打的字會搜尋不到，所以換回一般的字。全形標點不能動，因此只處理這幾個範圍。
    /// </summary>
    private static string Normalize(string value) => string.Concat(value.Where(c => c != '\0').Select(c =>
        c is >= '\u2E80' and <= '\u2FDF' or >= '\uF900' and <= '\uFAFF' or >= '\uFB00' and <= '\uFB06'
            ? c.ToString().Normalize(NormalizationForm.FormKC) : c.ToString()));

    private static List<Line> ReadLines(Page page)
    {
        var letters = page.Letters.Where(l => l.TextOrientation == TextOrientation.Horizontal && l.PointSize > 0 && l.Value.Length > 0)
            .OrderByDescending(l => l.StartBaseLine.Y).ToList();

        // 同一基線（容許些微誤差）的字是同一列
        var rows = new List<List<Letter>>();
        foreach (var letter in letters)
        {
            if (rows.Count > 0 && rows[^1][0].StartBaseLine.Y - letter.StartBaseLine.Y <= 0.3 * Math.Max(letter.PointSize, rows[^1][0].PointSize)) rows[^1].Add(letter);
            else rows.Add([letter]);
        }

        var segments = rows.Select(r => Segments(r.OrderBy(l => l.StartBaseLine.X).ToList())).Where(r => r.Count > 0).ToList();
        return FindGutter(segments.SelectMany(s => s).ToList(), page.Width) is { } gutter
            ? ReadColumns(segments, gutter)
            : WithEdge(segments.Select(MergeSegments).ToList());
    }

    /// <summary>把一列切成幾截：間隔超過 1.5 個字就分開（表格的格子，或雙欄的左右兩欄）。</summary>
    private static List<Line> Segments(List<Letter> row)
    {
        var segments = new List<Line>();
        var current = new List<Glyph>();
        var spaceBefore = false;
        void Flush()
        {
            if (ToLine(current) is { } line) segments.Add(line);
            current = [];
        }

        foreach (var letter in row)
        {
            if (string.IsNullOrWhiteSpace(letter.Value)) { spaceBefore = true; continue; }
            if (current.Count > 0)
            {
                var previous = current[^1].Letter;
                if (previous.Value == letter.Value && letter.StartBaseLine.X - previous.StartBaseLine.X < 0.2 * letter.PointSize) continue;   // 用重疊兩次做出的假粗體
                if (letter.StartBaseLine.X - previous.EndBaseLine.X > 1.5 * letter.PointSize) Flush();
            }
            current.Add(new Glyph(letter, spaceBefore));
            spaceBefore = false;
        }
        Flush();
        return segments;
    }

    private static Line? ToLine(List<Glyph> glyphs)
    {
        if (glyphs.Count == 0) return null;
        var letters = glyphs.Select(g => g.Letter).ToList();
        var sb = new StringBuilder();
        for (var i = 0; i < letters.Count; i++)
        {
            var value = Normalize(letters[i].Value);
            if (value.Length == 0) continue;
            if (sb.Length > 0)
            {
                var gap = letters[i].StartBaseLine.X - letters[i - 1].EndBaseLine.X;
                var bothCjk = IsCjk(sb[^1]) && IsCjk(value[0]);   // 左右對齊會把中文字距拉開，不算空白
                if (gap > (bothCjk && !glyphs[i].SpaceBefore ? 0.4 : 0.15) * letters[i].PointSize) sb.Append(' ');
            }
            sb.Append(value);
        }
        var text = sb.ToString().Trim();
        if (text.Length == 0) return null;
        var size = letters.GroupBy(l => Math.Round(l.PointSize * 2, MidpointRounding.AwayFromZero) / 2).MaxBy(g => g.Count())!.Key;
        return new Line(text, size, letters[0].StartBaseLine.X, letters.Max(l => l.EndBaseLine.X), letters[0].StartBaseLine.Y);
    }

    private static Line MergeSegments(IReadOnlyList<Line> row) => row.Count == 1 ? row[0] : row[0] with
    {
        Text = string.Join(' ', row.Select(s => s.Text)), Right = row[^1].Right, Size = row.MaxBy(s => s.Text.Length)!.Size,
    };

    /// <summary>找雙欄之間的空白帶。兩側都要有夠多且夠長的文字，才不會把表格誤認成雙欄。</summary>
    private static double? FindGutter(IReadOnlyList<Line> segments, double pageWidth)
    {
        double? best = null;
        var fewest = int.MaxValue;
        var total = segments.Sum(s => s.Text.Length);
        for (var x = pageWidth * 0.35; x <= pageWidth * 0.65; x += pageWidth * 0.01)
        {
            var left = segments.Where(s => s.Right <= x).ToList();
            var right = segments.Where(s => s.Left >= x).ToList();
            var crossing = segments.Count - left.Count - right.Count;
            if (crossing >= fewest || crossing > segments.Count * 0.3) continue;
            if (!IsColumn(left) || !IsColumn(right)) continue;
            (best, fewest) = (x, crossing);
        }
        return best;

        bool IsColumn(List<Line> side) =>
            side.Count >= 3 && side.Sum(s => s.Text.Length) >= total * 0.2 && side.Average(s => (s.Right - s.Left) / s.Size) >= 8;
    }

    /// <summary>橫跨兩欄的行（例如大標題）把頁面分成上下幾區，每一區先讀左欄再讀右欄。</summary>
    private static List<Line> ReadColumns(List<List<Line>> rows, double gutter)
    {
        var result = new List<Line>();
        List<Line> left = [], right = [];
        void Flush()
        {
            result.AddRange(WithEdge(left));
            result.AddRange(WithEdge(right));
            (left, right) = ([], []);
        }

        foreach (var row in rows)
        {
            if (row.Any(s => s.Left < gutter && s.Right > gutter))
            {
                Flush();
                result.AddRange(WithEdge([MergeSegments(row)]));
                continue;
            }
            if (row.Where(s => s.Right <= gutter).ToList() is { Count: > 0 } l) left.Add(MergeSegments(l));
            if (row.Where(s => s.Left >= gutter).ToList() is { Count: > 0 } r) right.Add(MergeSegments(r));
        }
        Flush();
        return result;
    }

    private static List<Line> WithEdge(List<Line> lines)
    {
        var edge = lines.Count == 0 ? 0 : lines.Max(l => l.Right);
        return lines.Select(l => l with { Edge = edge }).ToList();
    }

    private static bool IsCjk(char c) => c is >= '\u2E80' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF' or >= '\uAC00' and <= '\uD7AF';
}
