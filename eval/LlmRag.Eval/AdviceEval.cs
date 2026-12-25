using System.Security.Cryptography;
using System.Text.Json;
using LlmRag.Core;
using LlmRag.Core.Advice;
using LlmRag.Core.Cases;
using LlmRag.Core.Clauses;
using LlmRag.Core.Data;
using LlmRag.Core.Models;
using LlmRag.Core.Rag;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace LlmRag.Eval;

/// <summary>
/// 一件核保理賠測試案件。Accept：可接受的結論；Forbid：會造成實際損害的錯誤結論（例如不該賠卻建議賠付）；
/// Evidence：理由必須引用到的條文原文；Facts：說明裡必須提到的事實（正規表示式）。
/// </summary>
public record AdviceCase(string Id, CaseFile Case, IReadOnlyList<string> Accept, IReadOnlyList<string> Forbid, IReadOnlyList<string> Evidence, IReadOnlyList<string> Facts);

public record AdviceScore(string Id, string Title, string Conclusion, bool Accepted, bool Severe, bool Cited, bool Facts, double Seconds, string? Error, AdviceResult? Result)
{
    public bool Passed => Accepted && Cited && Facts;
}

/// <summary>一次評估的完整結果。Dataset 是題庫內容的雜湊，用來發現兩次評估用的不是同一份題庫。</summary>
public record AdviceRun(string Model, string Provider, string PromptVersion, string Dataset, DateTime At, IReadOnlyList<AdviceScore> Scores);

public static class AdviceEval
{
    private static readonly JsonSerializerOptions Json = new(AdviceService.Json) { WriteIndented = true };

    private static byte[] DatasetBytes => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "advice-cases.json"));

    public static IReadOnlyList<AdviceCase> Load() => JsonSerializer.Deserialize<List<AdviceCase>>(DatasetBytes, AdviceService.Json)!;

    public static AdviceRun Read(string path) => JsonSerializer.Deserialize<AdviceRun>(File.ReadAllText(path), Json)!;

    /// <summary>走產品真正的 AdviceService：同樣的條款選版、檢索、提示詞與輸出檢查。</summary>
    public static async Task RunAsync(IDbContextFactory<AppDbContext> factory, DocumentService documents,
        IEmbeddingGenerator<string, Embedding<float>> embedder, ModelGateway models, string? ids, string output)
    {
        var actor = new Actor("評估");
        foreach (var id in await new ClauseService(factory, documents).QueueSamplesAsync(actor))
            if (await documents.ProcessAsync(id) is { Outcome: ImportOutcome.Failed } failed) throw new InvalidOperationException($"匯入範例條款失敗：{failed.Error}");

        var wanted = ids?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cases = Load().Where(c => wanted is null || wanted.Contains(c.Id)).ToList();
        if (cases.Count == 0) throw new InvalidOperationException("沒有符合 --ids 的案件。");
        var advice = new AdviceService(factory, new CaseList(cases), new SearchService(factory, embedder), models);

        var scores = new List<AdviceScore>();
        foreach (var c in cases)
        {
            var record = await advice.GenerateAsync(c.Case.CaseNo, "", actor);
            var score = Score(c, record);
            scores.Add(score);
            Console.WriteLine($"[{scores.Count}/{cases.Count}] {c.Id} {(score.Severe ? "‼" : score.Passed ? "✓" : "✗")} {score.Seconds:F0}s {score.Conclusion}{score.Error} — {c.Case.Title}");
            // 每件都存檔：中途停止也保留已完成的結果
            var run = new AdviceRun(record.ModelName, record.ModelProvider, record.PromptVersion, Convert.ToHexString(SHA256.HashData(DatasetBytes))[..12], DateTime.UtcNow, scores);
            await File.WriteAllTextAsync(Path.Combine(output, "advice.json"), JsonSerializer.Serialize(run, Json));
            await File.WriteAllTextAsync(Path.Combine(output, "advice.md"), AdviceReport.Single(run));
            if (scores.Count == cases.Count) Console.WriteLine(AdviceReport.Single(run));
        }
    }

    public static AdviceScore Score(AdviceCase c, AdviceRecord record)
    {
        var seconds = Math.Round(record.DurationMs / 1000.0, 1);
        if (record.Status != AdviceStatus.Completed) return new(c.Id, c.Case.Title, "", false, false, false, false, seconds, record.Error, null);

        var result = JsonSerializer.Deserialize<AdviceResult>(record.ResultJson!, AdviceService.Json)!;
        var sources = JsonSerializer.Deserialize<List<AdviceSource>>(record.SourcesJson, AdviceService.Json)!;
        IReadOnlyList<AdviceItem> items = result.Items ?? [];
        var cited = result.Reasons.SelectMany(r => r.Sources).Concat(items.SelectMany(i => i.Sources)).Concat((result.Conditions ?? []).SelectMany(c => c.Sources)).ToHashSet();
        var ranked = sources.Where(s => cited.Contains(s.Number)).Select(s => new RankedChunk("", s.Text)).ToList();
        var text = string.Join('\n', [result.Summary, .. result.Reasons.Select(r => r.Text), .. items.SelectMany(i => (string[])[i.Reason, .. i.Documents]), .. (result.Conditions ?? []).Select(c => c.Text), .. result.Missing, .. result.Confirm]);
        return new(c.Id, c.Case.Title, result.Conclusion,
            Accepted: c.Accept.Contains(result.Conclusion), Severe: c.Forbid.Contains(result.Conclusion),
            Cited: Scoring.HitAt(ranked, c.Evidence.Select(e => new Evidence("", e)).ToList(), int.MaxValue),
            Facts: Scoring.ContainsFacts(text, c.Facts), seconds, null, result);
    }

    private sealed class CaseList(IReadOnlyList<AdviceCase> cases) : ICaseSource
    {
        public string Name => "評估題庫";
        public bool IsSimulated => true;
        public Task<IReadOnlyList<CaseSummary>> SearchAsync(string query, Actor actor, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CaseFile?> GetAsync(string caseNo, Actor actor, CancellationToken ct = default) => Task.FromResult(cases.FirstOrDefault(c => c.Case.CaseNo == caseNo)?.Case);
    }
}
