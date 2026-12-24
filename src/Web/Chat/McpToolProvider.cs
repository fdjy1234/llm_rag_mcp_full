using LlmRag.Web.Infrastructure;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace LlmRag.Web.Chat;

public interface IMcpToolProvider : IAsyncDisposable
{
    /// <summary>取得 MCP 工具。連不上時不會丟例外：回傳空清單並把原因放在 LastError。</summary>
    Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken ct = default);

    /// <summary>最近一次啟動 MCP Server 失敗的原因；成功時為 null。</summary>
    string? LastError { get; }
}

/// <summary>
/// 以子行程啟動自己寫的 MCP Server（stdio），當它的 Client，並把它的工具交給聊天模型。
/// 第一次需要工具時才啟動；失敗不會讓聊天壞掉，下次再試。
/// </summary>
public sealed class McpToolProvider(IConfiguration config, ILogger<McpToolProvider>? logger = null) : IMcpToolProvider
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private McpClient? _client;
    private IReadOnlyList<AITool> _tools = [];

    public string? LastError { get; private set; }

    public async Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_client is { Completion.IsCompleted: false }) return _tools;   // 還活著，直接用

            await DisposeClientAsync();   // 子行程已結束就丟掉，下面重新啟動
            McpClient? client = null;   // 兩步（啟動、列出工具）都成功才指派給欄位；中途被取消時不能留下「活著但沒有工具」的 client
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(StartTimeout);

                var dll = ResolveServerDll();
                if (!File.Exists(dll)) throw new FileNotFoundException($"找不到 MCP Server：{dll}");

                client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = "LlmRagMcpServer",
                    Command = "dotnet",
                    Arguments = [dll],
                    EnvironmentVariables = BuildEnvironment(),
                }), cancellationToken: timeout.Token);
                var tools = (await client.ListToolsAsync(cancellationToken: timeout.Token)).Cast<AITool>().ToList();
                _client = client;
                _tools = tools;
                client = null;
                LastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (client is not null) await client.DisposeAsync();
                throw;
            }
            catch (Exception ex)
            {
                if (client is not null) await client.DisposeAsync();
                LastError = ex is OperationCanceledException ? "啟動 MCP Server 逾時" : ex.Message;
                logger?.LogWarning("MCP Server 無法使用：{Error}", LastError);
                await DisposeClientAsync();
                _tools = [];
            }
            return _tools;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeClientAsync();
        _gate.Dispose();
    }

    private async Task DisposeClientAsync()
    {
        if (_client is not null) await _client.DisposeAsync();
        _client = null;
    }

    /// <summary>設定 McpServer:Dll 優先；否則在開發時從 src/Web/bin/... 對應到 src/McpServer/bin/...。</summary>
    private string ResolveServerDll()
    {
        if (config["McpServer:Dll"] is { Length: > 0 } configured) return configured;

        var sep = Path.DirectorySeparatorChar;
        var baseDir = AppContext.BaseDirectory;
        return Path.Combine(baseDir.Replace($"{sep}Web{sep}bin{sep}", $"{sep}McpServer{sep}bin{sep}"), "LlmRag.McpServer.dll");
    }

    /// <summary>子行程會繼承目前的環境變數；這裡只補上遠端 API 的位置。</summary>
    private Dictionary<string, string?> BuildEnvironment()
    {
        var env = new Dictionary<string, string?>
        {
            ["DOCUMENTS_API_URL"] = config["McpServer:DocumentsApiUrl"] ?? "http://localhost:8080",
        };
        if (RequestProtection.DocumentsApiKey(config) is { } key) env["DOCUMENTS_API_KEY"] = key;
        return env;
    }
}
