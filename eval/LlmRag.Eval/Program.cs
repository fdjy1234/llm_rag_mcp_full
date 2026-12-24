using System.Text;
using System.Text.Json;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Web.Chat;
using LlmRag.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Testcontainers.PostgreSql;

namespace LlmRag.Eval;

// 用真的 bge-m3 與聊天模型評估 RAG。資料庫是用完即丟的容器，不會碰到使用者的知識庫。
//   dotnet run --project eval/LlmRag.Eval                  只評估檢索（約半分鐘）
//   dotnet run --project eval/LlmRag.Eval -- --answers 7    另外抽 7 題評估回答（每題約 30–50 秒，偶爾數分鐘）
//   dotnet run --project eval/LlmRag.Eval -- --answers 69   全部題目
//   dotnet run --project eval/LlmRag.Eval -- --ids q06,q12  只評估指定題目的回答
//   --out <資料夾>  結果位置（預設 eval/results）
internal static class EvalProgram
{
    private sealed class DbFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var embeddingModel = config["Ollama:EmbeddingModel"] ?? "bge-m3";
        var chatModel = config["Ollama:ChatModel"] ?? "qwen3:30b-a3b";
        var output = Directory.CreateDirectory(Option(args, "--out") ?? Path.Combine("eval", "results")).FullName;
        var answerCount = 0;
        if (Option(args, "--answers") is { } value && (!int.TryParse(value, out answerCount) || answerCount < 0))
        {
            Console.Error.WriteLine("--answers 後面要接題數。");
            return 1;
        }

        await using var postgres = new PostgreSqlBuilder("pgvector/pgvector:pg17").Build();
        await postgres.StartAsync();
        var factory = new DbFactory(new DbContextOptionsBuilder<AppDbContext>().UseLlmRagPostgres(postgres.GetConnectionString()).Options);
        await using (var db = factory.CreateDbContext()) await DatabaseMigrator.MigrateAsync(db);

        var embedder = OllamaClients.Create(config, embeddingModel);
        var documents = new DocumentService(factory, embedder);
        var chunkCount = 0;
        var files = Directory.GetFiles(Dataset.CorpusDirectory);
        foreach (var file in files)
        {
            var result = await documents.ImportAsync(Path.GetFileName(file), await File.ReadAllBytesAsync(file));
            if (result.Outcome == ImportOutcome.Failed)
            {
                Console.Error.WriteLine($"匯入 {Path.GetFileName(file)} 失敗：{result.Error}");
                return 1;
            }
            chunkCount += result.ChunkCount;
        }

        var questions = Dataset.Load();
        var search = new SearchService(factory, embedder);
        var retrieval = Report.Retrieval(await RetrievalEval.RunAsync(questions, search, factory), files.Length, chunkCount, embeddingModel);
        await File.WriteAllTextAsync(Path.Combine(output, "retrieval.md"), retrieval);
        Console.WriteLine(retrieval);
        var ids = Option(args, "--ids")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var selected = ids is null ? AnswerEval.Sample(questions, answerCount) : questions.Where(q => ids.Contains(q.Id)).ToList();
        if (selected.Count == 0) return 0;

        var store = new ConversationStore(factory);
        var chat = new ChatService(OllamaClients.Create(config, chatModel), store, search, new NoMcpTools());
        var results = new List<AnswerResult>();
        foreach (var question in selected)
        {
            var result = await AnswerEval.AskAsync(question, chat, store);
            results.Add(result);
            Console.WriteLine($"[{results.Count}] {result.Id} {(result.Correct ? "✓" : "✗")} {result.Seconds:F0}s {result.Question}");
            // 每題都存檔：中途停止也保留已完成的結果
            await File.WriteAllTextAsync(Path.Combine(output, "answers.json"),
                JsonSerializer.Serialize(results, new JsonSerializerOptions(ChatJson.Options) { WriteIndented = true }));
            await File.WriteAllTextAsync(Path.Combine(output, "answers.md"), Report.Answers(results, chatModel));
        }
        Console.WriteLine(Report.Answers(results, chatModel));
        return 0;
    }

    private static string? Option(string[] args, string name) =>
        Array.IndexOf(args, name) is var i and >= 0 ? args.ElementAtOrDefault(i + 1) ?? "" : null;
}
