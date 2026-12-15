// MCP Server：透過 stdio（標準輸入/輸出）與 Client 溝通，通常由 Web 應用自動啟動。
// 手動執行：dotnet <LlmRag.McpServer.dll>（不要用 dotnet run：它的建置訊息會印到 stdout，破壞 MCP 協定）
//
// 遠端 API 設定（環境變數）：
//   DOCUMENTS_API_URL  文件庫 API（預設 http://localhost:8080）    DOCUMENTS_API_KEY  選用
//   WEATHER_API_URL    天氣 API（預設 https://api.open-meteo.com）
//   GEOCODING_API_URL  地名查詢 API（預設 https://geocoding-api.open-meteo.com）
//   REMOTE_API_TIMEOUT_SECONDS  逾時秒數（預設 10）
using LlmRag.McpServer.Remote;
using LlmRag.McpServer.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

// 重要：stdout 是 MCP 的通訊管道，所有 log 都必須寫到 stderr，否則會破壞協定。
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

var config = builder.Configuration;
var timeout = int.TryParse(config["REMOTE_API_TIMEOUT_SECONDS"], out var seconds) ? seconds : 10;

builder.Services.AddRemoteApi("documents",
    new RemoteApiOptions(config["DOCUMENTS_API_URL"] ?? "http://localhost:8080", config["DOCUMENTS_API_KEY"], TimeoutSeconds: timeout));
builder.Services.AddRemoteApi("weather",
    new RemoteApiOptions(config["WEATHER_API_URL"] ?? "https://api.open-meteo.com", TimeoutSeconds: timeout));
builder.Services.AddRemoteApi("geocoding",
    new RemoteApiOptions(config["GEOCODING_API_URL"] ?? "https://geocoding-api.open-meteo.com", TimeoutSeconds: timeout));

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithTools<DocumentTools>()
    .WithTools<WeatherTools>()
    .WithTools<TimeTools>();

await builder.Build().RunAsync();
