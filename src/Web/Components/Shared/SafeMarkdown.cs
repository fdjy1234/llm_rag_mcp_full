using Markdig;
using Markdig.Extensions.GenericAttributes;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LlmRag.Web.Components.Shared;

/// <summary>
/// Markdown → HTML，但先把危險的東西中和掉：
/// 原始 HTML 與 {屬性} 語法一律當文字；javascript:/data: 等連結換成 #；圖片不載入（避免把對話內容編進圖片網址偷偷送出去）。
/// </summary>
public static class SafeMarkdown
{
    private static readonly string[] SafeSchemes = ["http", "https", "mailto"];

    private static readonly MarkdownPipeline Pipeline = CreatePipeline();

    public static string ToHtml(string? markdown) =>
        string.IsNullOrEmpty(markdown) ? "" : Markdown.ToHtml(markdown, Pipeline);

    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml();
        builder.Extensions.TryRemove<GenericAttributesExtension>();   // {onclick=…} 語法可加任意屬性，等於能執行腳本
        builder.DocumentProcessed += document =>
        {
            foreach (var auto in document.Descendants<AutolinkInline>())
                if (!IsSafe(auto.Url)) auto.Url = "#";

            foreach (var link in document.Descendants<LinkInline>().ToList())
            {
                link.IsImage = false;   // 圖片當一般連結（顯示替代文字），不會自動載入
                if (!IsSafe(link.Url)) link.Url = "#";
            }
        };
        return builder.Build();
    }

    private static bool IsSafe(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return true;
        url = url.Trim();
        if (url.StartsWith('#') || url.StartsWith('/')) return !url.StartsWith("//");   // 站內錨點與相對路徑；「//host」是外站
        var colon = url.IndexOf(':');
        if (colon < 0) return true;                                                      // 沒有 scheme 的相對路徑
        return SafeSchemes.Contains(url[..colon], StringComparer.OrdinalIgnoreCase);
    }
}
