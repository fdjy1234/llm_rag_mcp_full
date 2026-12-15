using System.ComponentModel;
using ModelContextProtocol.Server;

namespace LlmRag.McpServer.Tools;

[McpServerToolType]
public class TimeTools
{
    [McpServerTool(Name = "get_current_time"), Description("取得目前的日期、時間與時區。")]
    public string GetCurrentTime() => DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz dddd");
}
