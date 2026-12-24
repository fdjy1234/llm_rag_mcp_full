using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace LlmRag.Core.Rag.Import;

/// <summary>Word → Markdown：標題樣式變成 #，表格變成 Markdown 表格，自動編號（不在文字裡的「第一條」）自己算出來。頁首頁尾與目錄略過。</summary>
internal static partial class DocxConverter
{
    private const long MaxUncompressedBytes = 200L * 1024 * 1024;

    [GeneratedRegex(@"[ \t\u00A0]+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^heading ([1-9])$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingStyleName();

    public static string Convert(byte[] bytes)
    {
        try
        {
            using (var zip = new ZipArchive(new MemoryStream(bytes)))
                if (zip.Entries.Sum(e => e.Length) > MaxUncompressedBytes) throw new ImportException("檔案展開後過大，無法處理。");

            using var document = WordprocessingDocument.Open(new MemoryStream(bytes), isEditable: false);
            var main = document.MainDocumentPart;
            if (main?.Document?.Body is not { } body) throw new ImportException("無法讀取這個 Word 檔案，可能已損毀。");

            var reader = new Reader(main);
            var blocks = Elements(body).SelectMany(reader.Read).ToList();
            return blocks.Count == 0 ? "" : MarkdownBlocks.Render(blocks);
        }
        catch (Exception ex) when (ex is InvalidDataException or OpenXmlPackageException or FileFormatException or XmlException or IOException or InvalidOperationException)
        {
            throw new ImportException("無法讀取這個 Word 檔案，可能已損毀、有密碼保護，或其實是舊版 .doc 格式。");
        }
    }

    private static IEnumerable<OpenXmlElement> Elements(OpenXmlElement parent) =>
        parent.ChildElements.SelectMany(e => e is SdtBlock sdt ? (sdt.SdtContentBlock is { } c ? Elements(c) : []) : [e]);

    private sealed class Reader(MainDocumentPart main)
    {
        private readonly Dictionary<string, Style> _styles = (main.StyleDefinitionsPart?.Styles?.Elements<Style>() ?? [])
            .Where(s => s.StyleId?.Value is not null).DistinctBy(s => s.StyleId!.Value!).ToDictionary(s => s.StyleId!.Value!);
        private readonly Numbering? _numbering = main.NumberingDefinitionsPart?.Numbering;
        private readonly Dictionary<int, int[]> _counters = [];   // abstractNumId → 各層目前的號碼
        private bool _hasTitle;

        public IEnumerable<Block> Read(OpenXmlElement element) => element switch
        {
            Paragraph p => ReadParagraph(p),
            Table t => ReadTable(t),
            _ => [],
        };

        private IEnumerable<Block> ReadParagraph(Paragraph p)
        {
            var styles = StyleChain(p.ParagraphProperties?.ParagraphStyleId?.Val?.Value).ToList();
            var names = styles.Select(s => s.StyleName?.Val?.Value ?? "").ToList();
            if (names.Any(n => n.StartsWith("toc ", StringComparison.OrdinalIgnoreCase))) yield break;

            var text = TextOf(p);
            if (text.Length == 0) yield break;
            var label = NumberLabel(p, styles);
            if (label.Length > 0) text = $"{label} {text}";

            if (names.Contains("Title", StringComparer.OrdinalIgnoreCase))
            {
                _hasTitle = true;
                yield return new Block(text, 1);
            }
            else if (HeadingLevel(p, styles, names) is { } level) yield return new Block(text, Math.Min(6, level + (_hasTitle ? 1 : 0)));
            else yield return new Block(text);
        }

        private static int? HeadingLevel(Paragraph p, List<Style> styles, List<string> names)
        {
            // 中文版 Word 的樣式 ID 是「1」「2」，名稱才是固定的 heading 1、heading 2
            foreach (var name in names)
                if (HeadingStyleName().Match(name) is { Success: true } match) return int.Parse(match.Groups[1].Value);

            var outline = p.ParagraphProperties?.OutlineLevel?.Val?.Value
                ?? styles.Select(s => s.StyleParagraphProperties?.OutlineLevel?.Val?.Value).FirstOrDefault(v => v is not null);
            return outline is >= 0 and < 9 ? outline + 1 : null;   // 9 代表內文
        }

        /// <summary>樣式本身與它繼承的上層樣式。</summary>
        private IEnumerable<Style> StyleChain(string? id)
        {
            for (var depth = 0; depth < 20 && id is not null && _styles.TryGetValue(id, out var style); depth++)
            {
                yield return style;
                id = style.BasedOn?.Val?.Value;
            }
        }

        private static string TextOf(OpenXmlElement element)
        {
            var sb = new StringBuilder();
            foreach (var node in element.Descendants())
            {
                if (node.Ancestors<AlternateContentFallback>().Any()) continue;   // 文字方塊會存兩份，只取一份
                switch (node)
                {
                    case Text t: sb.Append(t.Text); break;                         // 被刪除的修訂是 DeletedText，不會進來
                    case TabChar: sb.Append(' '); break;
                    case CarriageReturn: sb.Append('\n'); break;
                    case Break b when b.Type is null || b.Type.Value == BreakValues.TextWrapping: sb.Append('\n'); break;
                }
            }
            return Spaces().Replace(sb.ToString().Replace("\0", ""), " ").Trim();
        }

        private static IEnumerable<Block> ReadTable(Table table)
        {
            var rows = table.Elements<TableRow>()
                .Select(r => r.Descendants<TableCell>().Where(c => c.Ancestors<TableRow>().First() == r)
                    .Select(c => string.Join(" ", c.Descendants<Paragraph>().Select(TextOf).Where(t => t.Length > 0)).ReplaceLineEndings(" ")).ToList())
                .Where(r => r.Any(c => c.Length > 0)).ToList();
            if (rows.Count == 0) yield break;

            if (rows.All(r => r.Count == 1))   // 單欄表格通常只是外框，當成一般段落
            {
                foreach (var row in rows) yield return new Block(row[0]);
                yield break;
            }

            var lines = rows.Select(r => $"| {string.Join(" | ", r.Select(c => c.Replace("|", "\\|")))} |").ToList();
            lines.Insert(1, "|" + string.Concat(Enumerable.Repeat(" --- |", rows[0].Count)));
            yield return new Block(string.Join('\n', lines), Raw: true);
        }

        /// <summary>計算自動編號的文字，例如「第一條」「1.2」；項目符號一律用「-」。</summary>
        private string NumberLabel(Paragraph p, List<Style> styles)
        {
            var own = p.ParagraphProperties?.NumberingProperties;
            var numStyle = styles.FirstOrDefault(s => s.StyleParagraphProperties?.NumberingProperties is not null);
            var inherited = numStyle?.StyleParagraphProperties?.NumberingProperties;
            var numId = own?.NumberingId?.Val?.Value ?? inherited?.NumberingId?.Val?.Value;
            if (numId is null or 0 || _numbering is null) return "";

            var abstractId = _numbering.Elements<NumberingInstance>().FirstOrDefault(n => n.NumberID?.Value == numId)?.AbstractNumId?.Val?.Value;
            var definition = _numbering.Elements<AbstractNum>().FirstOrDefault(a => a.AbstractNumberId?.Value == abstractId);
            if (definition is null) return "";

            var levels = definition.Elements<Level>().Where(l => l.LevelIndex?.Value is >= 0 and < 9)
                .DistinctBy(l => l.LevelIndex!.Value).ToDictionary(l => l.LevelIndex!.Value);
            var index = own?.NumberingLevelReference?.Val?.Value
                ?? levels.Values.FirstOrDefault(l => l.ParagraphStyleIdInLevel?.Val?.Value is { } id && id == numStyle?.StyleId?.Value)?.LevelIndex?.Value
                ?? inherited?.NumberingLevelReference?.Val?.Value ?? 0;
            if (!levels.TryGetValue(index, out var level)) return "";

            if (!_counters.TryGetValue(abstractId!.Value, out var counters)) _counters[abstractId.Value] = counters = new int[9];
            int Start(int i) => levels.TryGetValue(i, out var l) ? l.StartNumberingValue?.Val?.Value ?? 1 : 1;
            counters[index] = counters[index] == 0 ? Start(index) : counters[index] + 1;
            Array.Clear(counters, index + 1, 8 - index);

            var format = level.NumberingFormat?.Val?.InnerText;
            if (format == "bullet") return "-";
            if (format == "none") return "";
            return Regex.Replace(level.LevelText?.Val?.Value ?? "", "%([1-9])", m =>
            {
                var i = int.Parse(m.Groups[1].Value) - 1;
                return NumberFormat.Format(counters[i] == 0 ? Start(i) : counters[i], levels.GetValueOrDefault(i)?.NumberingFormat?.Val?.InnerText);
            }).Trim();
        }
    }
}
