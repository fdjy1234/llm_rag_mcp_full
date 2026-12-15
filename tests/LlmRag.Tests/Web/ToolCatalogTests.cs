using System.ComponentModel;
using LlmRag.Tests.Support;
using LlmRag.Web.Chat;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace LlmRag.Tests.Web;

public class ToolCatalogTests
{
    [Fact]
    public void Describe_ReadsNameDescriptionAndParameters()
    {
        var tool = AIFunctionFactory.Create(
            ([Description("城市的英文名稱")] string city, int days = 1) => "",
            "get_weather", "查詢某個城市目前的天氣");

        var info = ToolCatalog.Describe(tool);

        Assert.Equal("get_weather", info.Name);
        Assert.Equal("查詢某個城市目前的天氣", info.Description);
        Assert.Collection(info.Parameters,
            p =>
            {
                Assert.Equal("city", p.Name);
                Assert.Equal("string", p.Type);
                Assert.True(p.Required);
                Assert.Equal("城市的英文名稱", p.Description);
            },
            p =>
            {
                Assert.Equal("days", p.Name);
                Assert.Equal("integer", p.Type);
                Assert.False(p.Required);
            });
    }

    [Fact]
    public void Describe_NoParameters_ReturnsEmptyList()
    {
        var info = ToolCatalog.Describe(AIFunctionFactory.Create(() => "", "get_current_time", "取得時間"));

        Assert.Empty(info.Parameters);
    }

    [Fact]
    public async Task Describe_RealMcpServerTools_ExposeTheirSchemas()
    {
        await using var provider = new McpToolProvider(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["McpServer:Dll"] = McpServerLocator.FindDll(),
            ["McpServer:DocumentsApiUrl"] = "http://127.0.0.1:1",
        }).Build());

        var infos = (await provider.GetToolsAsync()).Select(ToolCatalog.Describe).ToDictionary(i => i.Name);

        var city = Assert.Single(infos["get_weather"].Parameters);
        Assert.Equal("city", city.Name);
        Assert.Equal("string", city.Type);
        Assert.True(city.Required);
        Assert.False(string.IsNullOrWhiteSpace(infos["list_documents"].Description));
    }
}
