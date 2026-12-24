using LlmRag.Core.Rag;

namespace LlmRag.Tests.Core;

public class MarkdownChunkerTests
{
    private const string Policy = """
        ---
        insurer: 範例產物保險股份有限公司
        product_code: "123"
        ---

        # 範例強制汽車責任保險

        - **保險公司**：範例產物保險股份有限公司
        - **給付項目**：死亡、失能、傷害醫療

        ---

        ## 主條款：範例強制汽車責任保險

        ### 第一條 契約之構成

        本保險條款均係本保險契約之構成部分。

        ### 第五條 代位權之行使

        被保險人有下列情事之一，本公司仍負保險給付之責：
        - 一、飲用酒類後駕駛汽車。
        - 二、吸食毒品後駕駛汽車。

        ---

        ## 批註條款：微型電動二輪車適用

        ### 第一條 適用之標的

        本批註條款僅適用於微型電動二輪車。
        """;

    [Fact]
    public void Split_OneChunkPerArticle_EachPrefixedWithItsPath()
    {
        var chunks = MarkdownChunker.Split(Policy, "policy.md");

        Assert.Equal(
        [
            "範例強制汽車責任保險\n- **保險公司**：範例產物保險股份有限公司\n- **給付項目**：死亡、失能、傷害醫療",
            "範例強制汽車責任保險 › 主條款：範例強制汽車責任保險 › 第一條 契約之構成\n本保險條款均係本保險契約之構成部分。",
            "範例強制汽車責任保險 › 主條款：範例強制汽車責任保險 › 第五條 代位權之行使\n被保險人有下列情事之一，本公司仍負保險給付之責：\n- 一、飲用酒類後駕駛汽車。\n- 二、吸食毒品後駕駛汽車。",
            "範例強制汽車責任保險 › 批註條款：微型電動二輪車適用 › 第一條 適用之標的\n本批註條款僅適用於微型電動二輪車。",
        ], chunks);
    }

    [Fact]
    public void Split_FrontMatterIsNotIndexed()
    {
        var chunks = MarkdownChunker.Split(Policy, "policy.md");

        Assert.DoesNotContain(chunks, c => c.Contains("product_code") || c.Contains("insurer:"));
    }

    [Fact]
    public void Split_FrontMatterTitle_WinsOverHeading()
    {
        var chunks = MarkdownChunker.Split("---\ntitle: 正式名稱\n---\n# 標題\n內容", "x.md");

        Assert.Equal(["正式名稱 › 標題\n內容"], chunks);
    }

    [Fact]
    public void Split_NoHeadings_UsesFileNameAsTitle()
    {
        Assert.Equal(["shop\n我們賣咖啡"], MarkdownChunker.Split("我們賣咖啡", "shop.md"));
    }

    [Fact]
    public void Split_UnclosedFrontMatter_IsKeptAsText()
    {
        var chunks = MarkdownChunker.Split("---\n不是 front matter\n內容", "x.md");

        Assert.Single(chunks);
        Assert.Contains("內容", chunks[0]);
        Assert.Contains("不是 front matter", chunks[0]);
    }

    [Fact]
    public void Split_HeadingInsideCodeFence_IsNotASection()
    {
        var chunks = MarkdownChunker.Split("# 文件\n## 範例\n```\n# 這是註解\n```\n說明", "x.md");

        Assert.Equal(["文件 › 範例\n```\n# 這是註解\n```\n說明"], chunks);
    }

    [Fact]
    public void Split_LongArticle_SplitsAtLineBreaks_AndEveryPartKeepsItsPath()
    {
        var lines = Enumerable.Range(1, 30).Select(i => $"- 第 {i} 款：" + new string('字', 40));
        var text = "# 保單\n### 第二十二條 理賠申請手續\n" + string.Join("\n", lines);

        var chunks = MarkdownChunker.Split(text, "x.md", maxChars: 400);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.StartsWith("保單 › 第二十二條 理賠申請手續\n- 第 ", c));
        Assert.All(chunks, c => Assert.True(c.Length <= 400 + "保單 › 第二十二條 理賠申請手續\n".Length));
        var body = string.Join("\n", chunks.Select(c => c[(c.IndexOf('\n') + 1)..]));
        Assert.Equal(string.Join("\n", lines), body);   // 不漏字、不重複
    }

    [Fact]
    public void Split_SingleLineLongerThanLimit_IsStillSplit()
    {
        var text = "# 保單\n" + new string('字', 1000);

        var chunks = MarkdownChunker.Split(text, "x.md", maxChars: 400);

        Assert.True(chunks.Count >= 3);
        Assert.All(chunks, c => Assert.StartsWith("保單\n", c));
    }

    [Fact]
    public void Split_EmptyOrOnlyHeadings_ReturnsNothing()
    {
        Assert.Empty(MarkdownChunker.Split("  \n ", "x.md"));
        Assert.Empty(MarkdownChunker.Split("# 標題\n## 小節\n---", "x.md"));
    }

    [Fact]
    public void Split_WindowsLineEndings_AreHandled()
    {
        Assert.Equal(["文件 › 小節\n內容"], MarkdownChunker.Split("# 文件\r\n## 小節\r\n內容\r\n", "x.md"));
    }

    [Fact]
    public void SplitPages_RecordsPageWhereEachChunkStarts()
    {
        var chunks = MarkdownChunker.SplitPages("# 合約\n## 第一條\n甲\n\f\n乙\n## 第二條\n丙\n\f\n\f\n丁", "c.pdf");

        Assert.Equal([("合約 › 第一條\n甲", 1), ("合約 › 第一條\n乙", 2), ("合約 › 第二條\n丙", 2), ("合約 › 第二條\n丁", 4)],
            chunks.Select(c => (c.Text, c.Page!.Value)));
    }

    [Fact]
    public void SplitPages_WithoutPageBreaks_HasNoPage() =>
        Assert.Null(Assert.Single(MarkdownChunker.SplitPages("內容", "a.docx")).Page);

    [Fact]
    public void SplitPages_SinglePagePdf_IsPageOne() =>
        Assert.Equal(1, Assert.Single(MarkdownChunker.SplitPages("內容", "a.pdf")).Page);
}
