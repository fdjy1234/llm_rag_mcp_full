using System.Text.Json;
using Microsoft.Extensions.AI;

namespace LlmRag.Web.Chat;

/// <summary>工具的一個參數（從 JSON Schema 讀出來）。</summary>
public record ToolParameter(string Name, string Type, string? Description, bool Required);

/// <summary>畫面上要顯示的工具資訊。</summary>
public record ToolInfo(string Name, string Description, IReadOnlyList<ToolParameter> Parameters);

/// <summary>把模型看到的工具（含 MCP Server 提供的）轉成可以列給人看的資訊。</summary>
public static class ToolCatalog
{
    public static ToolInfo Describe(AITool tool)
    {
        var parameters = tool is AIFunction function ? ReadParameters(function.JsonSchema) : [];
        return new ToolInfo(tool.Name, tool.Description ?? "", parameters);
    }

    private static List<ToolParameter> ReadParameters(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object
            || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
            return [];

        var required = schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array
            ? req.EnumerateArray().Select(r => r.GetString()).ToHashSet()
            : [];

        return properties.EnumerateObject()
            .Select(p => new ToolParameter(p.Name, ReadType(p.Value), ReadString(p.Value, "description"), required.Contains(p.Name)))
            .ToList();
    }

    /// <summary>type 可能是字串，也可能是陣列（例如可為 null 時是 ["integer","null"]）。</summary>
    private static string ReadType(JsonElement property)
    {
        if (!property.TryGetProperty("type", out var type)) return "any";
        return type.ValueKind switch
        {
            JsonValueKind.String => type.GetString() ?? "any",
            JsonValueKind.Array => string.Join(" | ", type.EnumerateArray()
                .Select(t => t.GetString()).Where(t => t is not null and not "null")),
            _ => "any",
        };
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
