using System.Net;
using System.Text.RegularExpressions;
using LlmRag.Core;
using LlmRag.Core.Cases;
using LlmRag.Core.Cases.Simulated;
using LlmRag.Tests.Support;
using LlmRag.Web.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace LlmRag.Tests.Core;

public class HttpCaseSourceTests
{
    private static readonly Actor Wang = new("王", "wang");

    private const string Valid = """
        {"caseNo":"C 1/2","kind":"Claim","line":"車險","baseDate":"2026-03-01","baseDateLabel":"保單生效日","title":"碰撞","summary":"路口碰撞",
         "fields":[{"label":"被保險人","value":"王小明","personal":true},{"label":"備註","value":"","personal":false}]}
        """;

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Last;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(Last = request));
        }
    }

    private static (HttpCaseSource Source, Stub Stub) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var stub = new Stub(respond);
        return (new HttpCaseSource(new Uri("https://claims.test/api/"), "key1", "測試系統", stub), stub);
    }

    private static HttpCaseSource Returning(string json) => Create(_ => FakeHttpFactory.Json(json)).Source;

    [Fact]
    public async Task Get_SendsKeyAndUser_AndReadsCase()
    {
        var (source, stub) = Create(_ => FakeHttpFactory.Json(Valid));

        var file = await source.GetAsync("C 1/2", Wang);

        Assert.Equal("https://claims.test/api/cases/C%201%2F2", stub.Last!.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer key1", stub.Last.Headers.Authorization!.ToString());
        Assert.Equal("wang", stub.Last.Headers.GetValues("X-Acting-User").Single());
        Assert.Equal((CaseKind.Claim, "車險", new DateOnly(2026, 3, 1)), (file!.Kind, file.Line, file.BaseDate));
        Assert.Equal([new CaseField("被保險人", "王小明", true), new CaseField("備註", "")], file.Fields);
    }

    [Theory]
    [InlineData("\"kind\":\"Claim\",", "", "kind")]
    [InlineData("\"line\":\"車險\"", "\"line\":\" \"", "line")]
    [InlineData("\"baseDate\":\"2026-03-01\",", "", "baseDate")]
    [InlineData("\"value\":\"王小明\",\"personal\":true", "\"value\":\"王小明\"", "fields[0].personal")]   // 漏標不能當成「不是個資」
    [InlineData("\"value\":\"王小明\",\"personal\":true", "\"value\":\"王小明\",\"personal\":null", "fields[0].personal")]
    [InlineData("\"kind\":\"Claim\"", "\"kind\":1", "$.kind")]
    [InlineData("\"kind\":\"Claim\"", "\"kind\":\"Other\"", "$.kind")]
    [InlineData("\"baseDate\":\"2026-03-01\"", "\"baseDate\":\"115/03/01\"", "$.baseDate")]
    [InlineData("\"caseNo\":\"C 1/2\"", "\"caseNo\":\"C2\"", "不同")]
    public async Task Get_IncompleteOrWrongData_IsRejectedNamingTheField(string from, string to, string expected)
    {
        Assert.Contains(from, Valid);

        var ex = await Assert.ThrowsAsync<CaseSourceException>(() => Returning(Valid.Replace(from, to)).GetAsync("C 1/2", Wang));

        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData("<html>")]
    [InlineData("null")]
    [InlineData("")]
    public async Task Get_NotACase_IsRejected(string body) =>
        await Assert.ThrowsAsync<CaseSourceException>(() => Returning(body).GetAsync("C 1/2", Wang));

    [Fact]
    public async Task Get_TooLong_IsRejected() =>
        await Assert.ThrowsAsync<CaseSourceException>(() => Returning(Valid.Replace("路口碰撞", new string('長', 20_001))).GetAsync("C 1/2", Wang));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "金鑰")]
    [InlineData(HttpStatusCode.Forbidden, "權限")]
    [InlineData(HttpStatusCode.Redirect, "302")]
    [InlineData(HttpStatusCode.InternalServerError, "500")]
    public async Task Failure_IsNotReportedAsMissingCase(HttpStatusCode status, string expected)
    {
        var source = Create(_ => FakeHttpFactory.Status(status)).Source;

        Assert.Contains(expected, (await Assert.ThrowsAsync<CaseSourceException>(() => source.GetAsync("C1", Wang))).Message);
        Assert.Contains(expected, (await Assert.ThrowsAsync<CaseSourceException>(() => source.SearchAsync("", Wang))).Message);
    }

    [Fact]
    public async Task Unreachable_OrTimeout_IsExplained_ButUserCancellationIsNot()
    {
        await Assert.ThrowsAsync<CaseSourceException>(() => Create(_ => throw new HttpRequestException("x")).Source.GetAsync("C1", Wang));
        await Assert.ThrowsAsync<CaseSourceException>(() => Create(_ => throw new TaskCanceledException()).Source.GetAsync("C1", Wang));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Returning(Valid).GetAsync("C1", Wang, cts.Token));
    }

    [Fact]
    public async Task NotFound_IsNullForCase_ButErrorForSearch()
    {
        var source = Create(_ => FakeHttpFactory.Status(HttpStatusCode.NotFound)).Source;

        Assert.Null(await source.GetAsync("C1", Wang));
        await Assert.ThrowsAsync<CaseSourceException>(() => source.SearchAsync("", Wang));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(" ")]
    public async Task Get_PathTricks_NeverReachTheServer(string caseNo)
    {
        var (source, stub) = Create(_ => FakeHttpFactory.Json(Valid));

        Assert.Null(await source.GetAsync(caseNo, Wang));
        Assert.Null(stub.Last);
    }

    [Fact]
    public async Task Search_EncodesQuery_AndCapsResults()
    {
        var (source, stub) = Create(_ => FakeHttpFactory.Json("[" + string.Join(',', Enumerable.Repeat("""{"caseNo":"C1","kind":"Underwriting","line":"火險","title":"倉庫"}""", 150)) + "]"));

        var found = await source.SearchAsync("a&limit=9", Wang);

        Assert.Equal(ICaseSource.MaxResults, found.Count);
        Assert.Equal("?q=a%26limit%3D9&limit=100", stub.Last!.RequestUri!.Query);
    }

    /// <summary>對方會照文件實作，所以文件裡的範例必須真的能用。</summary>
    [Fact]
    public async Task DocumentedExamples_AreAccepted()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "LlmRagMcpFull.slnx"))) root = Path.GetDirectoryName(root)!;
        var examples = Regex.Matches(await File.ReadAllTextAsync(Path.Combine(root, "docs", "case-api.md")), "```json\r?\n(.*?)```", RegexOptions.Singleline).Select(m => m.Groups[1].Value).ToList();

        Assert.Equal("CLM-2026-0001", (await Returning(examples[0]).SearchAsync("", Wang)).Single().CaseNo);
        var file = (await Returning(examples[1]).GetAsync("CLM-2026-0001", Wang))!;
        Assert.Equal(2, file.Fields.Count);
        Assert.Equal(("新臺幣 3,000 元", "保單條款"), (file.Coverage!.Items.Single().Deductible, file.Coverage.Clauses.Single()));
        Assert.Equal("前保險桿修復", file.ClaimItems!.Single().Name);
    }

    private static Task<CaseFile?> WithCoverage(string coverage) =>
        Returning(Valid.TrimEnd().TrimEnd('}') + $$""","coverage":{{coverage}}}""").GetAsync("C 1/2", Wang);

    [Fact]
    public async Task Coverage_IsOptional()
    {
        Assert.Null((await Returning(Valid).GetAsync("C 1/2", Wang))!.Coverage);
        Assert.Null((await WithCoverage("null"))!.Coverage);
        Assert.Null((await WithCoverage("""{"items":[{"name":"車體","insuredAmount":""}],"clauses":["保單條款"]}"""))!.Coverage!.Items[0].InsuredAmount);
    }

    [Fact]
    public async Task ClaimItems_AreOptional_ButMustBeCompleteWhenGiven()
    {
        Task<CaseFile?> With(string items, string kind = "Claim") =>
            Returning(Valid.Replace("Claim", kind).TrimEnd().TrimEnd('}') + $$""","claimItems":{{items}}}""").GetAsync("C 1/2", Wang);

        Assert.Null((await With("null"))!.ClaimItems);
        Assert.Equal(new ClaimItem("車門", "1 元"), (await With("""[{"name":"車門","amount":"1 元"}]"""))!.ClaimItems!.Single());
        Assert.Null((await With("""[{"name":"車門"}]""", "Underwriting"))!.ClaimItems);
        await Assert.ThrowsAsync<CaseSourceException>(() => With("[]"));
        Assert.Contains("claimItems[1].name", (await Assert.ThrowsAsync<CaseSourceException>(() => With("""[{"name":"車門"},{}]"""))).Message);
    }

    [Theory]
    [InlineData("""{"items":[],"clauses":["a"]}""", "coverage.items")]
    [InlineData("""{"items":[{"name":"車體"}],"clauses":[]}""", "coverage.clauses")]
    [InlineData("""{"items":[{"name":"車體"}]}""", "coverage.clauses")]
    [InlineData("""{"items":[{"insuredAmount":"1"}],"clauses":["a"]}""", "coverage.items[0].name")]
    [InlineData("""{"items":[{"name":"車體"}],"clauses":[" "]}""", "coverage.clauses[0]")]
    public async Task IncompleteCoverage_IsRejected(string coverage, string field) =>
        Assert.Contains(field, (await Assert.ThrowsAsync<CaseSourceException>(() => WithCoverage(coverage))).Message);

    private static ICaseSource FromConfig(string? url, string? key = null) => CaseSources.Create(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Cases:Url"] = url, ["Cases:ApiKey"] = key }).Build());

    [Fact]
    public void Settings_ChooseSource_AndNeverFallBackToFictionalCasesByMistake()
    {
        Assert.IsType<SimulatedCaseSource>(FromConfig(""));
        Assert.True(FromConfig("http://claims.internal/api") is HttpCaseSource { IsSimulated: false, IsPlaintext: true });
        Assert.True(FromConfig("https://claims.internal/api") is HttpCaseSource { IsPlaintext: false });
        Assert.Throws<InvalidOperationException>(() => FromConfig("claims.internal/api"));
        Assert.Throws<InvalidOperationException>(() => FromConfig("", "key"));
    }
}
