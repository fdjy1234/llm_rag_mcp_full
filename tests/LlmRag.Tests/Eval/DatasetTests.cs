using System.Text.RegularExpressions;
using LlmRag.Core.Rag;
using LlmRag.Eval;

namespace LlmRag.Tests.Eval;

/// <summary>題庫本身寫錯，分數就沒有意義：每個答案依據都必須真的存在於某一個切段裡。</summary>
public class DatasetTests
{
    private static readonly IReadOnlyList<EvalQuestion> Questions = Dataset.Load();

    [Fact]
    public void EveryEvidence_IsReachableInSomeChunk()
    {
        var missing = Questions.SelectMany(q => q.Evidence.Select(e => (q.Id, Evidence: e))).Where(x =>
        {
            var content = File.ReadAllText(Path.Combine(Dataset.CorpusDirectory, x.Evidence.File));
            var chunks = x.Evidence.File.EndsWith(".md") ? MarkdownChunker.Split(content, x.Evidence.File) : TextChunker.Split(content);
            return Scoring.RankOf(chunks.Select(c => new RankedChunk(x.Evidence.File, c)).ToList(), x.Evidence) is null;
        });

        Assert.Empty(missing);
    }

    [Fact]
    public void Questions_AreConsistent()
    {
        Assert.Equal(Questions.Count, Questions.Select(q => q.Id).Distinct().Count());
        Assert.All(Questions, q => Assert.Equal(q.Answerable, q.Answer.Count > 0));
        Assert.All(Questions, q => Assert.Equal(q.Kind == "unanswerable", !q.Answerable));
        Assert.All(Questions.SelectMany(q => q.Answer), pattern => Regex.Match("", pattern));   // 都是合法的正規表示式
    }

    [Fact]
    public void Sample_CoversEveryKindBeforeRepeating()
    {
        var kinds = Questions.Select(q => q.Kind).Distinct().ToList();

        var sample = AnswerEval.Sample(Questions, kinds.Count * 2);

        Assert.All(kinds, kind => Assert.Equal(2, sample.Count(q => q.Kind == kind)));
    }
}
