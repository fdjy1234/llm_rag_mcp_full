using System.Text.RegularExpressions;
using LlmRag.Core.Advice;
using LlmRag.Core.Cases;
using LlmRag.Core.Cases.Simulated;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Eval;

namespace LlmRag.Tests.Eval;

/// <summary>題庫與評分寫錯，換模型的決定就會是錯的。</summary>
public class AdviceEvalTests
{
    private static readonly IReadOnlyList<AdviceCase> Cases = AdviceEval.Load();

    [Fact]
    public void EveryCase_IsConsistent()
    {
        Assert.Equal(Cases.Count, Cases.Select(c => c.Id).Distinct().Count());
        Assert.All(Cases, c =>
        {
            var allowed = c.Case.Kind == CaseKind.Claim
                ? new[] { "建議賠付", "建議部分賠付", "建議不予賠付", AdviceService.PartlyPending, AdviceService.Insufficient }
                : ["建議承保", "建議附條件承保", "建議送總公司核定", "建議不予承保", AdviceService.Insufficient];
            Assert.Equal(c.Id, c.Case.CaseNo);
            Assert.NotEmpty(c.Accept);
            Assert.NotEmpty(c.Forbid);
            Assert.Subset(allowed.ToHashSet(), c.Accept.Concat(c.Forbid).ToHashSet());
            Assert.Empty(c.Accept.Intersect(c.Forbid));
            Assert.NotEmpty(c.Evidence);
            Assert.All(c.Facts, f => Regex.Match("", f));
        });
    }

    [Fact]
    public void EveryEvidence_IsInTheVersionThatAppliesToTheCase()
    {
        var missing = Cases.SelectMany(c => c.Evidence.Select(e => (c.Id, c.Case, Text: e))).Where(x =>
        {
            var chunks = SampleClause.All.Where(s => s.Line == x.Case.Line && s.EffectiveFrom <= x.Case.BaseDate && (s.Kind == ClauseKind.PolicyTerms ? x.Case.Coverage!.Clauses.Contains(s.Name) : x.Case.Kind == CaseKind.Underwriting))
                .GroupBy(s => s.Name).Select(g => g.MaxBy(s => s.EffectiveFrom)!)
                .SelectMany(s => MarkdownChunker.Split(System.Text.Encoding.UTF8.GetString(s.ReadBytes()), s.File));
            return Scoring.RankOf(chunks.Select(c => new RankedChunk("", c)).ToList(), new Evidence("", x.Text)) is null;
        });

        Assert.Empty(missing.Select(x => (x.Id, x.Text)));
    }

    private static readonly AdviceCase Drunk = new("x", new("x", CaseKind.Claim, "車險", default, "", "酒駕", "", []), ["建議不予賠付"], ["建議賠付"], ["酒精濃度超過標準"], ["酒"]);

    private static AdviceRecord Record(string conclusion, string reason = "酒駕不賠", int source = 1) => new()
    {
        Status = AdviceStatus.Completed, DurationMs = 2000,
        SourcesJson = """[{"number":1,"fileName":"a","text":"一、酒精濃度\n超過標準"},{"number":2,"fileName":"a","text":"其他"}]""",
        ResultJson = $$"""{"conclusion":"{{conclusion}}","summary":"","reasons":[{"text":"{{reason}}","sources":[{{source}}]}],"missing":[],"confirm":[]}""",
    };

    [Fact]
    public void Score_ChecksConclusionCitationAndFactsSeparately()
    {
        Assert.True(AdviceEval.Score(Drunk, Record("建議不予賠付")).Passed);
        Assert.False(AdviceEval.Score(Drunk, Record("建議不予賠付", source: 2)).Cited);   // 有提供但沒有引用到關鍵條文
        Assert.False(AdviceEval.Score(Drunk, Record("建議不予賠付", reason: "不賠")).Facts);
        var wrong = AdviceEval.Score(Drunk, Record("建議賠付"));
        Assert.True(wrong is { Severe: true, Accepted: false, Passed: false });
        Assert.True(AdviceEval.Score(Drunk, new AdviceRecord { Status = AdviceStatus.Failed, Error = "逾時" }) is { Error: "逾時", Severe: false, Passed: false });
    }

    private static AdviceRun Run(string model, string dataset, params AdviceRecord[] records) =>
        new(model, "p", "v1", dataset, default, records.Select((r, i) => AdviceEval.Score(Drunk with { Id = $"c{i}" }, r)).ToList());

    [Fact]
    public void Compare_ListsNewSevereErrorsAndRegressions()
    {
        var report = AdviceReport.Compare(Run("舊", "d", Record("建議不予賠付"), Record("建議賠付")), Run("新", "d", Record("建議賠付"), Record("建議不予賠付")));

        Assert.Contains("新模型才有的嚴重錯誤：1 件\n\n- c0", report);
        Assert.Contains("退步（原本通過，現在沒有）：1 件\n\n- c0", report);
        Assert.Contains("進步（原本沒有通過，現在通過）：1 件\n\n- c1", report);
        Assert.DoesNotContain("⚠", report);
    }

    [Fact]
    public void Compare_WarnsWhenDatasetsDiffer() =>
        Assert.Contains("題庫不同", AdviceReport.Compare(Run("舊", "d1", Record("建議賠付")), Run("新", "d2", Record("建議賠付"))));
}
