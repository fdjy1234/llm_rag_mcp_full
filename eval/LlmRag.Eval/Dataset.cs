using System.Text.Json;

namespace LlmRag.Eval;

/// <summary>答案所在的位置：哪個檔案、哪一段原文。</summary>
public record Evidence(string File, string Text);

/// <summary>
/// 一題標準問答。Answer 的每一項都是必須出現在回答裡的事實（正規表示式，用 | 列出可接受的寫法）。
/// Evidence 為空代表文件裡沒有答案，正確行為是說不知道。
/// </summary>
public record EvalQuestion(string Id, string Kind, string Question, IReadOnlyList<Evidence> Evidence, IReadOnlyList<string> Answer)
{
    public bool Answerable => Evidence.Count > 0;
}

public static class Dataset
{
    public static string CorpusDirectory => Path.Combine(AppContext.BaseDirectory, "corpus");

    public static IReadOnlyList<EvalQuestion> Load() =>
        JsonSerializer.Deserialize<List<EvalQuestion>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "questions.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
}
