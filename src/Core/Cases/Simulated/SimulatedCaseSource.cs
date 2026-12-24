using System.Text.Json;
using System.Text.Json.Serialization;
using LlmRag.Core.Data;

namespace LlmRag.Core.Cases.Simulated;

/// <summary>模擬的核保理賠系統：內建虛構案件，用來在串接真正系統之前開發與展示。</summary>
public class SimulatedCaseSource : ICaseSource
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static readonly IReadOnlyList<CaseFile> Cases = JsonSerializer.Deserialize<List<CaseFile>>(ReadText("cases.json"), Json)!;

    public string Name => "模擬核保理賠系統";
    public bool IsSimulated => true;

    public Task<IReadOnlyList<CaseFile>> ListAsync(CancellationToken ct = default) => Task.FromResult(Cases);

    public Task<CaseFile?> GetAsync(string caseNo, CancellationToken ct = default) =>
        Task.FromResult(Cases.FirstOrDefault(c => c.CaseNo == caseNo));

    internal static string ReadText(string name)
    {
        using var reader = new StreamReader(typeof(SimulatedCaseSource).Assembly.GetManifestResourceStream($"Simulated/{name}")
            ?? throw new InvalidOperationException($"缺少內建的模擬資料 {name}。"));
        return reader.ReadToEnd();
    }
}

/// <summary>搭配模擬案件的虛構條款。</summary>
public record SampleClause(string Line, string Name, ClauseKind Kind, DateOnly EffectiveFrom, string File)
{
    public static IReadOnlyList<SampleClause> All { get; } =
        JsonSerializer.Deserialize<List<SampleClause>>(SimulatedCaseSource.ReadText("clauses.json"), SimulatedCaseSource.Json)!;

    public byte[] ReadBytes() => System.Text.Encoding.UTF8.GetBytes(SimulatedCaseSource.ReadText($"clauses/{File}"));
}
