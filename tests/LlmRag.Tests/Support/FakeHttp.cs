using System.Net;
using System.Text;

namespace LlmRag.Tests.Support;

/// <summary>測試用 IHttpClientFactory：依用戶端名稱回傳由 lambda 假造回應的 HttpClient。</summary>
public sealed class FakeHttpFactory : IHttpClientFactory
{
    private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _handlers = new();

    public List<HttpRequestMessage> Requests { get; } = [];

    public FakeHttpFactory On(string clientName, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _handlers[clientName] = respond;
        return this;
    }

    public HttpClient CreateClient(string name)
    {
        var respond = _handlers.GetValueOrDefault(name)
            ?? throw new InvalidOperationException($"測試沒有設定 '{name}' 這個用戶端的回應。");
        return new HttpClient(new StubHandler(r => { Requests.Add(r); return respond(r); }), disposeHandler: true)
        {
            BaseAddress = new Uri("http://fake.test"),
        };
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
