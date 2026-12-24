using System.Diagnostics;
using System.Text;
using LlmRag.Core.Rag;
using LlmRag.Web.Chat;
using Microsoft.Extensions.AI;

namespace LlmRag.Eval;

/// <summary>一題的回答結果。Correct：可回答的題目要含有全部事實；沒有答案的題目要說不知道。</summary>
public record AnswerResult(
    string Id, string Kind, string Question, bool Correct, bool Searched, bool? SourcesHit, bool? Cited, double Seconds, string Answer, string? Error);

public static class AnswerEval
{
    /// <summary>走產品真正的 ChatService（同樣的系統提示與工具迴圈），每題開新對話。不含 MCP 工具，只評估知識庫問答。</summary>
    public static async Task<AnswerResult> AskAsync(EvalQuestion q, ChatService chat, ConversationStore store)
    {
        var watch = Stopwatch.StartNew();
        var text = new StringBuilder();
        var searched = false;
        string? error = null;
        IReadOnlyList<SearchResult> sources = [];
        await foreach (var chatEvent in chat.AskAsync(await store.CreateAsync(Guid.Empty), q.Question))
        {
            switch (chatEvent)
            {
                case TokenEvent token: text.Append(token.Text); break;
                case ToolCallEvent { Name: KnowledgeTool.Name }: searched = true; break;
                case SourcesEvent s: sources = s.Sources; break;
                case ErrorEvent e: error = e.Message; break;
            }
        }

        var answer = text.ToString().Trim();
        var ranked = sources.Select(s => new RankedChunk(s.FileName, s.Text)).ToList();
        return new AnswerResult(q.Id, q.Kind, q.Question,
            Correct: error is null && (q.Answerable ? Scoring.ContainsFacts(answer, q.Answer) : Scoring.IsRefusal(answer)),
            Searched: searched,
            SourcesHit: q.Answerable ? Scoring.HitAt(ranked, q.Evidence, int.MaxValue) : null,
            Cited: q.Answerable ? Scoring.CitesFiles(answer, q.Evidence) : null,
            Seconds: Math.Round(watch.Elapsed.TotalSeconds, 1), Answer: answer, Error: error);
    }

    /// <summary>輪流從每一種題型取題，讓少量題目也涵蓋各題型。</summary>
    public static IReadOnlyList<EvalQuestion> Sample(IReadOnlyList<EvalQuestion> questions, int count) =>
        questions.GroupBy(q => q.Kind)
            .SelectMany(g => g.Select((q, index) => (q, index)))
            .OrderBy(x => x.index).Take(count).Select(x => x.q).ToList();
}

/// <summary>評估時不啟動 MCP 子行程。</summary>
public sealed class NoMcpTools : IMcpToolProvider
{
    public Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AITool>>([]);
    public string? LastError => null;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
