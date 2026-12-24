using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using LlmRag.Core.Rag;
using LlmRag.Core.Rag.Import;
using LlmRag.Tests.Support;

namespace LlmRag.Tests.Core;

public class DocumentConverterTests
{
    private static string Convert(string fixture) => DocumentConverter.ToText(fixture, Fixtures.Read(fixture));

    private static string[] Lines(string text) => text.Split('\n').Where(l => l.Trim().Length > 0).ToArray();

    // ---- PDF ----

    [Fact]
    public void Pdf_LargerTextBecomesNestedHeadings()
    {
        var lines = Lines(Convert("保險合約.pdf"));

        Assert.Contains("# 星河保險合約範本", lines);
        Assert.Contains("## 主條款", lines);
        Assert.Contains("### 第一條 名詞定義", lines);
        Assert.Contains("### 第四條 爭議處理", lines);
    }

    [Fact]
    public void Pdf_WrappedLinesAreJoined_SoWordsAreNotSplit()
    {
        var text = Convert("保險合約.pdf");

        Assert.Contains("自然人或法人", text);       // 原稿在「自然人」後換行
        Assert.Contains("本合約負賠償責任。", text);
    }

    [Fact]
    public void Pdf_KeepsTableRowsTogether() => Assert.Contains("體傷 200 萬元", Lines(Convert("保險合約.pdf")));

    [Fact]
    public void Pdf_RemovesRepeatedHeaderAndPageNumbers()
    {
        var lines = Lines(Convert("保險合約.pdf"));

        Assert.DoesNotContain(lines, l => l.Contains("內部文件"));
        Assert.DoesNotContain(lines, l => l.Trim() is "1" or "2" or "3");
    }

    [Fact]
    public void Pdf_SeparatesPagesWithFormFeed()
    {
        var pages = Convert("保險合約.pdf").Split('\f');

        Assert.Equal(3, pages.Length);
        Assert.Contains("理賠程序", pages[1]);
        Assert.Contains("管轄法院", pages[2]);
    }

    [Fact]
    public void Pdf_TwoColumns_AreReadOneColumnAtATime()
    {
        var text = Convert("雙欄.pdf");

        var order = new[] { "會員權益說明", "點數累積", "左欄開始", "雙倍點數回饋", "點數兌換", "右欄開始", "不得與其他優惠併用" }
            .Select(s => text.IndexOf(s, StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        Assert.Contains("點數自入帳日起一年內有效，逾期自動失效且不予補發。", text);
    }

    [Fact]
    public void Pdf_Scanned_IsRejectedWithReason() =>
        Assert.Contains("掃描", Assert.Throws<ImportException>(() => Convert("掃描檔.pdf")).Message);

    [Theory]
    [InlineData("a.pdf")]
    [InlineData("a.docx")]
    public void CorruptFile_IsRejected(string name) =>
        Assert.Contains("無法讀取", Assert.Throws<ImportException>(() => DocumentConverter.ToText(name, "不是真的檔案"u8.ToArray())).Message);

    // ---- Word ----

    [Fact]
    public void Docx_StylesBecomeHeadings_WithAutomaticNumbering()
    {
        var lines = Lines(Convert("保險合約.docx"));

        Assert.Equal("# 星河保險合約範本", lines[0]);
        Assert.Contains("## 主條款", lines);
        // 「第一條」是 Word 的自動編號，不在文字內容裡，必須自己算出來
        Assert.Contains("### 第一條 名詞定義", lines);
        Assert.Contains("### 第四條 爭議處理", lines);
    }

    [Fact]
    public void Docx_TablesBecomeMarkdownRows()
    {
        var lines = Lines(Convert("保險合約.docx"));

        Assert.Contains("| 項目 | 保額 |", lines);
        Assert.Contains("| 體傷 | 200 萬元 |", lines);
    }

    private static byte[] Docx(params OpenXmlElement[] body)
    {
        using var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
            doc.AddMainDocumentPart().Document = new Document(new Body(body));
        return stream.ToArray();
    }

    private static Paragraph P(params string[] runs) => new(runs.Select(r => new Run(new Text(r) { Space = SpaceProcessingModeValues.Preserve })));

    [Fact]
    public void Docx_ClausesWithoutHeadingStyle_AreRecognized()
    {
        var text = DocumentConverter.ToText("c.docx", Docx(
            P("第一章 總則"), P("第一條 目的"), P("為規範雙方權利義務，特訂定本合約。"),
            P("第二條　", "乙方應於收到通知後七日內完成改善，逾期未改善者甲方得逕行終止合約。"),
            P("依第二條規定辦理。")));

        var lines = Lines(text);
        Assert.Contains("# 第一章 總則", lines);
        Assert.Contains("## 第一條 目的", lines);
        Assert.Contains("## 第二條", lines);           // 條號和內文同一段：拆開
        Assert.Contains("乙方應於收到通知後七日內完成改善，逾期未改善者甲方得逕行終止合約。", lines);
        Assert.Contains("依第二條規定辦理。", lines);   // 內文引用條號不是標題
    }

    [Fact]
    public void Docx_SkipsDeletedRevisions_AndEscapesMarkdownSyntax()
    {
        var p = P("保留");
        p.Append(new DeletedRun(new Run(new DeletedText("刪掉"))) { Id = "1", Author = "a" });

        var text = DocumentConverter.ToText("c.docx", Docx(p, P("# 這不是標題")));

        Assert.DoesNotContain("刪掉", text);
        Assert.Contains("\\# 這不是標題", Lines(text));
    }

    [Fact]
    public void Docx_Empty_IsRejected() =>
        Assert.Contains("空的", Assert.Throws<ImportException>(() => DocumentConverter.ToText("e.docx", Docx(P("  ")))).Message);

    // ---- 共通 ----

    [Fact]
    public void Text_IsReturnedAsIs() => Assert.Equal("# a\n內容", DocumentConverter.ToText("a.md", Encoding.UTF8.GetBytes("# a\n內容")));

    [Fact]
    public void Unsupported_IsRejected() =>
        Assert.Contains(".docx", Assert.Throws<ImportException>(() => DocumentConverter.ToText("a.xlsx", [1])).Message);

    [Fact]
    public void SizeLimit_DependsOnFormat()
    {
        Assert.Contains("2 MB", Assert.Throws<ImportException>(() => DocumentConverter.ToText("a.txt", new byte[2 * 1024 * 1024 + 1])).Message);
        Assert.Contains("20 MB", Assert.Throws<ImportException>(() => DocumentConverter.ToText("a.pdf", new byte[20 * 1024 * 1024 + 1])).Message);
    }
}
