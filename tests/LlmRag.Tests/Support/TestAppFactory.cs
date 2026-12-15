using LlmRag.Core.Rag;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LlmRag.Tests.Support;

/// <summary>啟動真正的 Web 應用，但把資料庫指到測試容器、embedding 換成假的。</summary>
public sealed class TestAppFactory(string connectionString, FakeEmbedder embedder, Action<IServiceCollection>? configure = null)
    : WebApplicationFactory<Program>
{
    public FakeEmbedder Embedder { get; } = embedder;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Default", connectionString);
        builder.UseSetting("Ollama:Url", "http://127.0.0.1:1");   // 測試不要碰到真的 Ollama
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(Embedder);
            configure?.Invoke(services);
        });
    }
}
