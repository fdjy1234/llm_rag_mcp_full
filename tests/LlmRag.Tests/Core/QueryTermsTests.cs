using LlmRag.Core.Rag;

namespace LlmRag.Tests.Core;

public class QueryTermsTests
{
    [Fact]
    public void Extract_ChineseWord_ProducesWholeTokenAndBigrams()
    {
        Assert.Equal(["退貨期限", "退貨", "貨期", "期限"], QueryTerms.Extract("退貨期限"));
    }

    [Fact]
    public void Extract_SplitsOnWhitespaceAndPunctuation()
    {
        Assert.Equal(["hello", "world"], QueryTerms.Extract("hello, world!"));
    }

    [Fact]
    public void Extract_DropsSingleLatinLetters_ButKeepsSingleCjk()
    {
        Assert.Equal(["茶"], QueryTerms.Extract("a 茶"));
    }

    [Fact]
    public void Extract_Blank_ReturnsEmpty() => Assert.Empty(QueryTerms.Extract("  ，。 "));

    [Fact]
    public void Extract_CapsTermCount()
    {
        Assert.True(QueryTerms.Extract(new string('字', 200)).Count <= 30);
    }

    [Theory]
    [InlineData("100%", "100\\%")]
    [InlineData("a_b", "a\\_b")]
    [InlineData("c\\d", "c\\\\d")]
    public void EscapeLike_EscapesSpecialCharacters(string input, string expected)
    {
        Assert.Equal(expected, QueryTerms.EscapeLike(input));
    }

    [Theory]
    [InlineData("E-17 是什麼", "E-17")]
    [InlineData("錯誤代碼E-17怎麼辦", "E-17")]
    [InlineData("NV300咖啡機", "NV300")]
    [InlineData("0800-111-222 是哪家", "0800-111-222")]
    public void Extract_KeepsCodesWhole(string query, string code) => Assert.Contains(code, QueryTerms.Extract(query));

    [Theory]
    [InlineData("E-17", true)]
    [InlineData("NV300", true)]
    [InlineData("0800-111-222", true)]
    [InlineData("2026", false)]       // 純數字太常見，不能當成代碼
    [InlineData("coffee", false)]
    [InlineData("退貨", false)]
    public void IsCode_RecognizesModelNumbersAndErrorCodes(string term, bool expected) => Assert.Equal(expected, QueryTerms.IsCode(term));
}
