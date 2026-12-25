using Microsoft.Extensions.AI;

namespace LlmRag.Tests.Support;

/// <summary>
/// 測試用 embedding：1024 維。含「咖啡」→ 第 0 維；含「退貨」→ 第 1 維；其餘 → 第 2 維。
/// </summary>
public sealed class FakeEmbedder : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 1024;

    /// <summary>設為 true 時，下一次 GenerateAsync 會丟例外（模擬 Ollama 掛掉），之後自動恢復。</summary>
    public bool FailNext { get; set; }

    /// <summary>GenerateAsync 被呼叫的次數。</summary>
    public int CallCount { get; private set; }

    /// <summary>收到過的所有文字。</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Seen { get; } = new();

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        CallCount++;
        values = values.ToList();
        foreach (var v in values) Seen.Enqueue(v);
        if (FailNext)
        {
            FailNext = false;
            throw new HttpRequestException("ollama down");
        }
        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(v => new Embedding<float>(Vectorize(v)))));
    }

    public static float[] Vectorize(string text)
    {
        var v = new float[Dimensions];
        v[text.Contains("咖啡") ? 0 : text.Contains("退貨") ? 1 : 2] = 1;
        return v;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
