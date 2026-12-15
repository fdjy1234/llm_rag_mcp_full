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
}
