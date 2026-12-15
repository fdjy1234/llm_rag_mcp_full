using LlmRag.Tests.Support;
using LlmRag.Web.Chat;
using Microsoft.Extensions.Configuration;

namespace LlmRag.Tests.Web;

public class McpToolProviderTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public async Task McpToolProvider_BadDllPath_ReturnsEmptyAndSetsLastError()
    {
        await using var provider = new McpToolProvider(Config(("McpServer:Dll", @"C:\does\not\exist\Nope.dll")));

        var tools = await provider.GetToolsAsync();

        Assert.Empty(tools);
        Assert.Contains("Nope.dll", provider.LastError);
    }

    [Fact]
    public async Task McpToolProvider_BadDllPath_RetriesOnNextCall()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(dir, "late.dll");
            await using var provider = new McpToolProvider(Config(("McpServer:Dll", path)));
            Assert.Empty(await provider.GetToolsAsync());

            File.Copy(McpServerLocator.FindDll(), path);   // 檔案之後才出現（缺少相依檔，仍會失敗，但要證明有重試）
            await provider.GetToolsAsync();

            Assert.DoesNotContain("找不到", provider.LastError ?? "");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task McpToolProvider_RealServer_ReturnsFiveTools_AndCachesThem()
    {
        await using var provider = new McpToolProvider(Config(
            ("McpServer:Dll", McpServerLocator.FindDll()),
            ("McpServer:DocumentsApiUrl", "http://127.0.0.1:1")));

        var first = await provider.GetToolsAsync();
        var second = await provider.GetToolsAsync();

        Assert.Null(provider.LastError);
        Assert.Equal(["get_current_time", "get_weather", "list_documents", "read_document", "search_documents"], first.Select(t => t.Name).Order());
        Assert.Same(first, second);
    }
}
