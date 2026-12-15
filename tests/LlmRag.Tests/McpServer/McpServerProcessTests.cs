using ModelContextProtocol.Client;

namespace LlmRag.Tests.McpServer;

/// <summary>真的把 MCP Server 當子行程啟動，確認 stdio 通道乾淨、工具有被列出。</summary>
public class McpServerProcessTests
{
    private static string FindServerDll()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LlmRagMcpFull.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var candidates = Directory.GetFiles(Path.Combine(dir!.FullName, "src", "McpServer", "bin"), "LlmRag.McpServer.dll", SearchOption.AllDirectories);
        return candidates.OrderByDescending(File.GetLastWriteTimeUtc).First();
    }

    [Fact]
    public async Task McpServer_ListsExpectedTools()
    {
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "test",
            Command = "dotnet",
            Arguments = [FindServerDll()],
            EnvironmentVariables = new Dictionary<string, string?> { ["DOCUMENTS_API_URL"] = "http://localhost:1" },
        }));

        var tools = (await client.ListToolsAsync()).Select(t => t.Name).Order().ToList();

        Assert.Equal(["get_current_time", "get_weather", "list_documents", "read_document", "search_documents"], tools);
    }

    [Fact]
    public async Task McpServer_ToolCallWhenRemoteApiIsDown_ReturnsReadableError_NotProtocolError()
    {
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "test",
            Command = "dotnet",
            Arguments = [FindServerDll()],
            // 連到沒人監聽的埠
            EnvironmentVariables = new Dictionary<string, string?> { ["DOCUMENTS_API_URL"] = "http://127.0.0.1:1", ["REMOTE_API_TIMEOUT_SECONDS"] = "3" },
        }));

        var result = await client.CallToolAsync("list_documents", new Dictionary<string, object?>());

        Assert.NotEqual(true, result.IsError);
        var text = string.Concat(result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(c => c.Text));
        Assert.StartsWith("錯誤：", text);
    }
}
