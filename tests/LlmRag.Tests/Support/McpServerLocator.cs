namespace LlmRag.Tests.Support;

public static class McpServerLocator
{
    /// <summary>找到建置好的 LlmRag.McpServer.dll（取最新的一份）。</summary>
    public static string FindDll()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LlmRagMcpFull.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Directory.GetFiles(Path.Combine(dir!.FullName, "src", "McpServer", "bin"), "LlmRag.McpServer.dll", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc).First();
    }
}
