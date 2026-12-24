using LlmRag.Web.Components.Shared;

namespace LlmRag.Tests.Web;

/// <summary>Markdig 的 {屬性} 語法可以加上 onclick、style 等任意 HTML 屬性，等於讓文件執行腳本。</summary>
public class SafeMarkdownAttributeTests
{
    [Theory]
    [InlineData("# 標題 {onmouseover=alert(1)}")]
    [InlineData("[x](https://a.example){onclick=alert(1)}")]
    [InlineData("文字 {onfocus=\"alert(1)\" tabindex=0 autofocus=1}")]
    [InlineData("**粗體**{style=\"position:fixed;inset:0\" onmouseover=alert(1)}")]
    [InlineData("```js {onclick=alert(1)}\nx\n```")]
    [InlineData("::: box {onclick=alert(1)}\nx\n:::")]
    [InlineData("{onclick=alert(1)}\n段落")]
    public void ToHtml_DoesNotTurnBracesIntoHtmlAttributes(string markdown)
    {
        // 屬性語法只能以文字出現，不能出現在任何標籤裡
        Assert.DoesNotMatch(@"<[^>]*\s(on\w+|style|tabindex|autofocus)=", SafeMarkdown.ToHtml(markdown));
    }
}
