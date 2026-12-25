using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlmRag.Core.Cases;

/// <summary>
/// 依 docs/case-api.md 的格式向核保理賠系統讀取案件。資料有缺漏時拒絕整個案件，不猜測：
/// 猜錯基準日會選錯條款，猜錯個資標示會把個資送給模型。
/// </summary>
public class HttpCaseSource : ICaseSource
{
    private const int MaxTextLength = 20_000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(null, allowIntegerValues: false) } };

    private readonly HttpClient _http;
    private readonly Uri _url;
    private readonly string? _apiKey;

    /// <param name="handler">測試用；預設的 handler 不跟隨轉址，避免把金鑰帶到其他網站。</param>
    public HttpCaseSource(Uri url, string? apiKey, string name, HttpMessageHandler? handler = null)
    {
        (_url, _apiKey, Name) = (url, apiKey, name);
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout, MaxResponseContentBufferSize = 5 * 1024 * 1024,
        };
    }

    public string Name { get; }
    public bool IsSimulated => false;

    /// <summary>個人資料與金鑰會以明文經過網路。</summary>
    public bool IsPlaintext => _url.Scheme == "http" && !_url.IsLoopback;

    public async Task<IReadOnlyList<CaseSummary>> SearchAsync(string query, Actor actor, CancellationToken ct = default)
    {
        var items = await SendAsync<List<SummaryDto?>>($"cases?q={Uri.EscapeDataString(query)}&limit={ICaseSource.MaxResults}", actor, ct)
            ?? throw new CaseSourceException($"{Name}沒有提供案件搜尋（404），請通知系統管理員檢查 Cases:Url。");
        return items.Take(ICaseSource.MaxResults).Select(c =>
        {
            var caseNo = Required(c?.CaseNo, "清單", "caseNo");
            return new CaseSummary(caseNo, c!.Kind ?? throw Invalid(caseNo, "kind"), Required(c.Line, caseNo, "line"), Required(c.Title, caseNo, "title"));
        }).ToList();
    }

    public async Task<CaseFile?> GetAsync(string caseNo, Actor actor, CancellationToken ct = default)
    {
        // 「.」「..」編碼後仍是路徑的上一層，會讀到別的端點
        if (caseNo.Trim() is not { Length: > 0 and <= 100 } || caseNo.All(c => c == '.')) return null;
        if (await SendAsync<CaseDto>($"cases/{Uri.EscapeDataString(caseNo)}", actor, ct) is not { } c) return null;

        if (c.CaseNo != caseNo) throw new CaseSourceException($"{Name}回傳的案件編號（{c.CaseNo}）和要求的（{caseNo}）不同，已拒絕使用。");
        var file = new CaseFile(caseNo, c.Kind ?? throw Invalid(caseNo, "kind"), Required(c.Line, caseNo, "line"),
            c.BaseDate ?? throw Invalid(caseNo, "baseDate"), Required(c.BaseDateLabel, caseNo, "baseDateLabel"),
            Required(c.Title, caseNo, "title"), Required(c.Summary, caseNo, "summary"),
            (c.Fields ?? throw Invalid(caseNo, "fields")).Select((f, i) => new CaseField(
                Required(f?.Label, caseNo, $"fields[{i}].label"), f!.Value ?? throw Invalid(caseNo, $"fields[{i}].value"),
                f.Personal ?? throw Invalid(caseNo, $"fields[{i}].personal"))).ToList(),
            ReadCoverage(c.Coverage, caseNo), c.Kind == CaseKind.Claim ? ReadClaimItems(c.ClaimItems, caseNo) : null);
        if (file.Title.Length + file.Summary.Length + file.Fields.Sum(f => f.Label.Length + f.Value.Length)
            + (file.Coverage?.Items.Sum(i => i.Name.Length + (i.InsuredAmount?.Length ?? 0) + (i.Deductible?.Length ?? 0)) ?? 0)
            + (file.Coverage?.Clauses.Sum(n => n.Length) ?? 0) + (file.ClaimItems?.Sum(i => i.Name.Length + (i.Amount?.Length ?? 0)) ?? 0) > MaxTextLength)
            throw new CaseSourceException($"案件 {caseNo} 的內容超過 {MaxTextLength:N0} 字，無法處理。");
        return file;
    }

    /// <summary>可以整個不提供；有提供就必須完整，否則會誤以為保單沒有買某些條款。</summary>
    private Coverage? ReadCoverage(CoverageDto? coverage, string caseNo)
    {
        if (coverage is null) return null;
        if (coverage.Items is not { Count: > 0 }) throw Invalid(caseNo, "coverage.items");
        if (coverage.Clauses is not { Count: > 0 }) throw Invalid(caseNo, "coverage.clauses");
        return new Coverage(
            coverage.Items.Select((x, i) => new CoverageItem(Required(x?.Name, caseNo, $"coverage.items[{i}].name"), Optional(x!.InsuredAmount), Optional(x.Deductible))).ToList(),
            coverage.Clauses.Select((x, i) => Required(x, caseNo, $"coverage.clauses[{i}]").Trim()).Distinct().ToList());
    }

    private List<ClaimItem>? ReadClaimItems(List<ClaimItemDto?>? items, string caseNo) =>
        items is null ? null
        : items.Count == 0 ? throw Invalid(caseNo, "claimItems")
        : items.Select((x, i) => new ClaimItem(Required(x?.Name, caseNo, $"claimItems[{i}].name"), Optional(x!.Amount))).ToList();

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>404 時為 null；其他失敗都丟出 CaseSourceException。</summary>
    private async Task<T?> SendAsync<T>(string path, Actor actor, CancellationToken ct) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_url.ToString().TrimEnd('/')}/{path}");
        if (_apiKey is not null) request.Headers.Authorization = new("Bearer", _apiKey);
        if (actor.Verified) request.Headers.Add("X-Acting-User", actor.Login);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK: break;
                case HttpStatusCode.NotFound: return null;
                case HttpStatusCode.Unauthorized: throw new CaseSourceException($"{Name}拒絕了金鑰，請通知系統管理員檢查設定。");
                case HttpStatusCode.Forbidden: throw new CaseSourceException($"你在{Name}沒有查看的權限。");
                default: throw new CaseSourceException($"{Name}暫時無法使用（回應 {(int)response.StatusCode}），請稍後再試。");
            }
            return JsonSerializer.Deserialize<T>(await response.Content.ReadAsByteArrayAsync(ct), Json)
                ?? throw new CaseSourceException($"{Name}回傳了空的內容。");
        }
        catch (JsonException ex) { throw new CaseSourceException($"{Name}回傳的資料不符合格式（{ex.Path ?? "不是 JSON"}），請通知系統管理員。"); }
        catch (HttpRequestException ex) { throw new CaseSourceException($"連不到{Name}，請稍後再試。（{ex.HttpRequestError}）"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new CaseSourceException($"{Name}沒有在 {Timeout.TotalSeconds} 秒內回應，請稍後再試。"); }
    }

    private string Required(string? value, string caseNo, string field) => string.IsNullOrWhiteSpace(value) ? throw Invalid(caseNo, field) : value;

    private CaseSourceException Invalid(string caseNo, string field) => new($"{Name}的案件資料不完整（{caseNo} 缺少 {field}），已拒絕使用。請通知系統管理員。");

    private record SummaryDto(string? CaseNo, CaseKind? Kind, string? Line, string? Title);
    private record FieldDto(string? Label, string? Value, bool? Personal);
    private record CoverageItemDto(string? Name, string? InsuredAmount, string? Deductible);
    private record CoverageDto(List<CoverageItemDto?>? Items, List<string?>? Clauses);
    private record ClaimItemDto(string? Name, string? Amount);
    private record CaseDto(string? CaseNo, CaseKind? Kind, string? Line, DateOnly? BaseDate, string? BaseDateLabel, string? Title, string? Summary, List<FieldDto?>? Fields, CoverageDto? Coverage, List<ClaimItemDto?>? ClaimItems);
}
