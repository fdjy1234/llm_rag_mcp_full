# Local LLM + RAG + MCP 完整版 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 一個 .NET 10 Blazor 網頁應用：可上傳 `.md`/`.txt` 建立持久化的 RAG 知識庫，與本機 Ollama 模型聊天，模型可透過 MCP 工具呼叫遠端 Web API，並以 `docker compose` 啟動。

**Architecture:** `Core`（EF Core + pgvector + 切段 + 混合搜尋 + 文件匯入）被 `Web`（Blazor + MudBlazor + REST API + 聊天協調 + MCP Client）使用；`McpServer`（stdio）內有 `RemoteApiClient` 層，呼叫 Web 自己的 `/api/documents` 與外部的 Open-Meteo。Postgres 與 Web 在 Docker，Ollama 在主機。

**Tech Stack:** .NET 10、Blazor Web App（Interactive Server）、MudBlazor 9.x、EF Core 10 + Npgsql 10.0.x + Pgvector.EntityFrameworkCore 0.3.0、Microsoft.Extensions.AI 11.x、OllamaSharp 5.5.x、ModelContextProtocol 2.4.x、Microsoft.Extensions.Http.Resilience、Markdig、xUnit、Testcontainers.PostgreSql、Microsoft.AspNetCore.Mvc.Testing（10.0.x，與 runtime 對齊）。

**Spec:** `docs/superpowers/specs/2026-12-15-full-version-design.md`

## Global Constraints
- TargetFramework `net10.0`；方案檔 `LlmRagMcpFull.slnx`；專案 `src/Core/LlmRag.Core.csproj`、`src/Web/LlmRag.Web.csproj`、`src/McpServer/LlmRag.McpServer.csproj`、`tests/LlmRag.Tests/LlmRag.Tests.csproj`；根命名空間 `LlmRag.Core` / `LlmRag.Web` / `LlmRag.McpServer`。
- chat `qwen3:30b-a3b`；embedding `bge-m3`（向量 1024 維）；Ollama 網址取自設定 `Ollama:Url`，預設 `http://localhost:11434`，compose 內為 `http://host.docker.internal:11434`。
- 上傳限 `.md`/`.txt`、UTF-8、單檔 ≤ 2 MB（2 097 152 bytes）。
- 切段 500/重疊 100；Top-K 預設 4；RRF k=60。
- Postgres 映像 `pgvector/pgvector:pg17`；資料放 named volume `pgdata`。
- stdio MCP Server 的 stdout 只能放協定，log 一律寫 stderr。
- 遠端目標一律來自設定，不提供任意 URL 的通用呼叫工具。
- UI 文案為繁體中文；漂亮但簡潔，支援深色模式。
- 每個 Task 結束 commit（本機 git，不 push，除非使用者另外要求）；commit 訊息結尾加 `Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>`。
- 套件版本以 `dotnet add package` 在 net10.0 能還原為準；Microsoft.AspNetCore.* / EntityFrameworkCore.* 用 10.0.x。

## Review Focus
1. 上傳非 UTF-8／二進位、超過 2 MB、副檔名不符、空檔 → 拒絕並回傳可讀訊息，資料庫不留殘留（Task 3、4）。
2. 同檔名同內容重傳 → 不重新 embedding；同檔名內容不同 → 舊段落被取代而非累積（Task 3）。
3. 上傳或搜尋時 Ollama 不可用 → 文件標記 Failed 並記錄錯誤、不留半套段落；搜尋回傳明確錯誤而非崩潰（Task 3、5）。
4. 遠端 API 逾時／404／非 JSON／查無城市 → MCP 工具回傳可讀錯誤字串，不丟例外（Task 5）。
5. 知識庫為空時聊天、MCP Server 起不來時聊天 → 仍可聊天，UI 顯示提示（Task 6、7）。
6. 容器重啟後文件與對話仍在；Docker 內能連到主機 Ollama（Task 9 實測）。

---

### Task 1: 方案骨架與測試基礎

**Files:**
- Create: `LlmRagMcpFull.slnx`、四個專案（見 Global Constraints）、`.gitignore`、`tests/LlmRag.Tests/Support/PostgresFixture.cs`、`tests/LlmRag.Tests/Support/FakeEmbedder.cs`
- Web 以 `dotnet new blazor --interactivity Server --all-interactive` 為底；Core 為 classlib；McpServer 為 console；Tests 為 xunit，參照三個 src 專案。

**Interfaces:**
- Produces: `PostgresFixture : IAsyncLifetime`（`string ConnectionString`；啟動 `pgvector/pgvector:pg17` Testcontainer；集合名稱 `"postgres"`，`[CollectionDefinition("postgres")] class PostgresCollection : ICollectionFixture<PostgresFixture>`）。
- Produces: `FakeEmbedder : IEmbeddingGenerator<string, Embedding<float>>`：回傳 1024 維向量；文字含「咖啡」→ 第 0 維為 1，含「退貨」→ 第 1 維為 1，其餘 → 第 2 維為 1；另有 `bool FailNext` 屬性，為 true 時下一次 `GenerateAsync` 丟 `HttpRequestException("ollama down")` 並重設。

- [ ] **Step 1:** 建立方案與專案、加入套件（Core：EF Core、Npgsql、Pgvector.EntityFrameworkCore、Microsoft.Extensions.AI；Web：MudBlazor、OllamaSharp、ModelContextProtocol、Markdig、Microsoft.Extensions.AI；McpServer：ModelContextProtocol、Microsoft.Extensions.Hosting、Microsoft.Extensions.Http.Resilience；Tests：Testcontainers.PostgreSql、Mvc.Testing）。
- [ ] **Step 2:** `git init -b main`，加 .NET `.gitignore`。
- [ ] **Step 3:** 寫 `PostgresFixture` 與 `FakeEmbedder`；加一個 smoke test `Fixture_StartsPostgres`：連線執行 `SELECT 1` 回傳 1。
- [ ] **Step 4:** Run `dotnet test LlmRagMcpFull.slnx` → Expected: 1 passed（需 Docker 執行中）。
- [ ] **Step 5:** Commit。

### Task 2: Core 資料模型、切段、RRF

**Files:**
- Create: `src/Core/Data/Entities.cs`、`src/Core/Data/AppDbContext.cs`、`src/Core/Rag/TextChunker.cs`、`src/Core/Rag/Rrf.cs`
- Test: `tests/LlmRag.Tests/Core/TextChunkerTests.cs`、`RrfTests.cs`、`DbContextTests.cs`

**Interfaces:**
- Produces（`LlmRag.Core.Data`）：`enum DocumentStatus { Processing, Ready, Failed }`；`class Document { Guid Id; string FileName; string ContentHash; string Content; DocumentStatus Status; string? Error; int ChunkCount; DateTime CreatedAt; List<DocumentChunk> Chunks }`；`class DocumentChunk { Guid Id; Guid DocumentId; Document Document; int Index; string Text; Pgvector.Vector Embedding }`；`class Conversation { Guid Id; string Title; DateTime CreatedAt; List<StoredMessage> Messages }`；`class StoredMessage { Guid Id; Guid ConversationId; string Role; string Content; string? ToolCallsJson; string? SourcesJson; DateTime CreatedAt }`。
- Produces：`AppDbContext(DbContextOptions<AppDbContext>)`，含 `DbSet<Document> Documents`、`Chunks`、`Conversations`、`Messages`；啟用 `vector` extension；`Embedding` 欄位 `vector(1024)`；`Documents.FileName` 唯一索引；刪除 Document 級聯刪除 Chunks，刪除 Conversation 級聯刪除 Messages。
- Produces：`static IReadOnlyList<string> TextChunker.Split(string text, int chunkSize = 500, int overlap = 100)`（行為同簡易版：trim、空白回空、重疊；`overlap >= chunkSize` 或 `overlap < 0` 丟 `ArgumentOutOfRangeException`；不得把 surrogate pair 切成兩半）。
- Produces：`static IReadOnlyList<(Guid Id, double Score)> Rrf.Merge(IReadOnlyList<Guid> vectorRanked, IReadOnlyList<Guid> keywordRanked, int k = 60)`；分數 = Σ 1/(k+rank)，rank 從 1 起；依分數遞減。

- [ ] **Step 1: 失敗測試**
  - `Split_ShortText_ReturnsOneChunk`、`Split_Whitespace_ReturnsEmpty`、`Split_LongText_ChunksOverlap`（1200 字 → 3 段，段間重疊 100 字）、`Split_DoesNotBreakSurrogatePairs`（含 emoji 的文字，每段皆為合法 UTF-16）、`Split_BadOverlap_Throws`
  - `Merge_ItemInBothLists_RanksFirst`（A 在兩份、B 只在第一份 → A 先）、`Merge_EmptyInputs_ReturnsEmpty`、`Merge_UsesReciprocalFormula`（單一清單第 1 名分數 == 1/61，容差 1e-9）
  - `DbContext_RoundTripsChunkWithVector`（Postgres：存入含向量的 chunk 再讀回，向量相等）、`DbContext_DeletingDocument_CascadesChunks`、`DbContext_DuplicateFileName_Throws`
- [ ] **Step 2:** `dotnet test` → FAIL（型別不存在）。
- [ ] **Step 3:** 實作上述型別。`DbContext` 測試以 `EnsureCreatedAsync` 建表（每個測試用新的資料庫名稱）。
- [ ] **Step 4:** `dotnet test` → 全部 PASS。
- [ ] **Step 5:** Commit。

### Task 3: DocumentService 與 SearchService

**Files:**
- Create: `src/Core/Rag/DocumentService.cs`、`src/Core/Rag/SearchService.cs`
- Test: `tests/LlmRag.Tests/Core/DocumentServiceTests.cs`、`SearchServiceTests.cs`

**Interfaces:**
- Consumes: Task 2 的 `AppDbContext`、`TextChunker`、`Rrf`；`IEmbeddingGenerator<string, Embedding<float>>`。
- Produces：`enum ImportOutcome { Created, Replaced, Unchanged, Failed }`；`record ImportResult(Guid DocumentId, ImportOutcome Outcome, int ChunkCount, string? Error = null)`；`class ImportException(string message) : Exception`。
- Produces：`DocumentService(IDbContextFactory<AppDbContext> dbFactory, IEmbeddingGenerator<string, Embedding<float>> embedder)`：`Task<ImportResult> ImportAsync(string fileName, byte[] bytes, CancellationToken ct = default)`、`Task<IReadOnlyList<Document>> ListAsync()`（不含 Content 與 Chunks，依 CreatedAt 遞減）、`Task<Document?> GetAsync(Guid id)`（含 Content）、`Task<bool> DeleteAsync(Guid id)`。
- Produces：`record SearchResult(Guid DocumentId, string FileName, int ChunkIndex, string Text, double Score)`；`SearchService(IDbContextFactory<AppDbContext>, IEmbeddingGenerator<string, Embedding<float>>)`：`Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int topK = 4, CancellationToken ct = default)`。

行為規則：
- `ImportAsync` 驗證失敗（副檔名非 .md/.txt（不分大小寫）、> 2 097 152 bytes、空白內容、非嚴格 UTF-8（用 `UTF8Encoding(false, throwOnInvalidBytes: true)`，BOM 去除））→ 丟 `ImportException`，資料庫不變。檔名取 `Path.GetFileName`。
- 內容雜湊 SHA-256 hex。同檔名同雜湊且 Status=Ready → `Unchanged`，不呼叫 embedder。同檔名雜湊不同 → 於同一交易刪舊段落、更新文件、寫新段落 → `Replaced`。新檔名 → `Created`。
- embedder 丟例外 → 文件存在，Status=Failed，Error=例外訊息，無任何段落，回傳 `Failed`（不丟）。同檔名同雜湊但 Status=Failed → 視為需重試，重新處理。
- 搜尋 = 向量（cosine distance 排序，取前 20）與關鍵字（查詢以空白切詞；CJK 字元另產生 bigram；以 `ILIKE` 計算命中詞數，取前 20，命中 0 者不入列）以 `Rrf.Merge` 合併後取 topK；只搜 Status=Ready 的文件；知識庫為空 → 回空清單且不呼叫 embedder。

- [ ] **Step 1: 失敗測試（Postgres + FakeEmbedder）**
  - Import：`Import_NewFile_CreatesReadyDocumentWithChunks`、`Import_SameContent_ReturnsUnchanged_AndDoesNotEmbed`（以 embedder 呼叫計數驗證）、`Import_ChangedContent_ReplacesChunks`（舊段落不留、ChunkCount 更新）、`Import_WrongExtension_Throws`、`Import_TooLarge_Throws`（2 097 153 bytes）、`Import_InvalidUtf8_Throws`（bytes `FF FE FD`）、`Import_Empty_Throws`、`Import_EmbedderFails_MarksFailedWithNoChunks`（`FailNext`）、`Import_RetryAfterFailure_Succeeds`、`Delete_RemovesDocumentAndChunks`、`Import_PathInFileName_UsesBaseName`（`"..\\x\\a.md"` → `a.md`）
  - Search：`Search_EmptyLibrary_ReturnsEmpty_WithoutEmbedding`、`Search_FindsByVector`（「咖啡」文件排在「退貨」文件之前）、`Search_FindsByKeywordWhenVectorIsNeutral`（查「星河」，文件含「星河」但向量為中性軸）、`Search_HybridRanksDocInBothListsFirst`、`Search_IgnoresFailedDocuments`、`Search_RespectsTopK`
- [ ] **Step 2:** `dotnet test --filter "FullyQualifiedName~Core"` → FAIL。
- [ ] **Step 3:** 實作；embedding 以每 16 段一批呼叫；整個替換流程使用單一交易。
- [ ] **Step 4:** 同上指令 → PASS。
- [ ] **Step 5:** Commit。

### Task 4: Web REST API 與啟動接線

**Files:**
- Create: `src/Web/Api/DocumentsApi.cs`（Minimal API 擴充 `MapDocumentsApi`）、`src/Web/Program.cs`（修改）、`src/Web/appsettings.json`
- Test: `tests/LlmRag.Tests/Web/DocumentsApiTests.cs`

**Interfaces:**
- Consumes: Task 3 服務。
- Produces（HTTP）：
  - `GET /api/documents` → `200 [{id,fileName,status,chunkCount,createdAt,error}]`
  - `GET /api/documents/{id}` → `200 {…, content}` 或 `404`
  - `POST /api/documents`（multipart，欄位 `file`）→ `201 {documentId,outcome,chunkCount,error}`；`ImportException` → `400 {error}`；無檔案 → `400`；請求大小上限 3 MB
  - `DELETE /api/documents/{id}` → `204`/`404`
  - `GET /api/search?q=&topK=` → `200 [SearchResult]`；q 為空 → `400`；embedder 失敗 → `503 {error}`
- Produces：`Program.cs` 註冊 `AddDbContextFactory<AppDbContext>`（連線字串 `ConnectionStrings:Default`）、`IEmbeddingGenerator<string,Embedding<float>>`（OllamaSharp，模型 `bge-m3`，網址 `Ollama:Url`）、`DocumentService`、`SearchService`；啟動時 `EnsureCreatedAsync`（含 `CREATE EXTENSION IF NOT EXISTS vector`）；測試可透過 `WebApplicationFactory<Program>`（`public partial class Program`）替換 embedder 與連線字串。

- [ ] **Step 1: 失敗測試**（WebApplicationFactory + Postgres + FakeEmbedder）：`Post_ValidMd_Returns201AndAppearsInList`、`Post_TxtWithChinese_RoundTripsContent`、`Post_WrongExtension_Returns400WithMessage`、`Post_NoFile_Returns400`、`Get_UnknownId_Returns404`、`Delete_Existing_Returns204_ThenGet404`、`Search_ReturnsHitsWithFileName`、`Search_EmptyQuery_Returns400`、`Search_EmbedderDown_Returns503`
- [ ] **Step 2:** 執行 → FAIL。
- [ ] **Step 3:** 實作端點與接線。
- [ ] **Step 4:** 執行 → PASS。
- [ ] **Step 5:** Commit。

### Task 5: McpServer 與遠端 API 後端

**Files:**
- Create: `src/McpServer/Program.cs`、`Remote/RemoteApiOptions.cs`、`Remote/RemoteApiClient.cs`、`Tools/DocumentTools.cs`、`Tools/WeatherTools.cs`、`Tools/TimeTools.cs`
- Test: `tests/LlmRag.Tests/McpServer/RemoteApiClientTests.cs`、`DocumentToolsTests.cs`、`WeatherToolsTests.cs`

**Interfaces:**
- Produces：`record RemoteApiOptions { string BaseUrl; string? ApiKey; string? ApiKeyHeader = "X-Api-Key"; int TimeoutSeconds = 10 }`。
- Produces：`RemoteApiClient(HttpClient http)`：`Task<RemoteResult<T>> GetJsonAsync<T>(string relativeUrl, CancellationToken ct = default)`；`record RemoteResult<T>(T? Value, string? Error)`（`Error != null` 表示失敗）。逾時、連線失敗、非 2xx（錯誤含狀態碼）、JSON 解析失敗皆轉成 Error，不丟例外。
- Produces（具名 HttpClient，皆經 `IHttpClientFactory` + `AddStandardResilienceHandler`）：`"documents"`（`DOCUMENTS_API_URL`，預設 `http://localhost:8080`）、`"weather"`（`WEATHER_API_URL`，預設 `https://api.open-meteo.com`）、`"geocoding"`（`GEOCODING_API_URL`，預設 `https://geocoding-api.open-meteo.com`）。
- Produces（MCP 工具名稱）：`list_documents()`、`read_document(string id)`、`search_documents(string query)`、`get_weather(string city)`、`get_current_time()`。工具回傳字串；失敗時以 `"錯誤："` 開頭。`read_document` 的 id 非 GUID → `"錯誤：id 格式不正確"`。`get_weather`：先以 geocoding `/v1/search?name=&count=1&language=zh` 取經緯度，再呼叫 `/v1/forecast?latitude=&longitude=&current=temperature_2m,weather_code,wind_speed_10m`；查無城市 → `"錯誤：找不到城市 <city>"`。
- 測試以假的 `HttpMessageHandler` 注入回應，工具類別建構子接受 `IHttpClientFactory`。

- [ ] **Step 1: 失敗測試**：`GetJson_Success_ReturnsValue`、`GetJson_404_ReturnsErrorWithStatus`、`GetJson_Timeout_ReturnsError`、`GetJson_InvalidJson_ReturnsError`、`ListDocuments_FormatsLines`、`ReadDocument_BadGuid_ReturnsError`、`ReadDocument_NotFound_ReturnsError`、`SearchDocuments_FormatsHitsWithSource`、`GetWeather_Success_ContainsTemperatureAndCity`、`GetWeather_UnknownCity_ReturnsError`、`GetWeather_ApiDown_ReturnsError`
- [ ] **Step 2:** 執行 → FAIL。
- [ ] **Step 3:** 實作；`Program.cs`：Host、log 導向 stderr、`WithStdioServerTransport`、`WithTools<…>()`；工具類別用建構子注入（MCP SDK 以 DI 建立）。
- [ ] **Step 4:** 執行 → PASS。再以直接送 JSON-RPC（`initialize` → `tools/list`）確認列出 5 個工具。
- [ ] **Step 5:** Commit。

### Task 6: ChatService 與 MCP Client 整合

**Files:**
- Create: `src/Web/Chat/ChatEvents.cs`、`McpToolProvider.cs`、`ChatService.cs`、`ConversationStore.cs`、`src/Web/Chat/KnowledgeTool.cs`
- Test: `tests/LlmRag.Tests/Web/ChatServiceTests.cs`、`ConversationStoreTests.cs`、`McpToolProviderTests.cs`

**Interfaces:**
- Consumes: `SearchService`、`AppDbContext`、`Microsoft.Extensions.AI.IChatClient`。
- Produces：`abstract record ChatEvent`；`TokenEvent(string Text)`、`ToolCallEvent(string Name, string Arguments)`、`ToolResultEvent(string Name, string Preview)`、`SourcesEvent(IReadOnlyList<SearchResult> Sources)`、`ErrorEvent(string Message)`、`DoneEvent()`。
- Produces：`McpToolProvider(IConfiguration config)`：`Task<IReadOnlyList<AITool>> GetToolsAsync()`（首次呼叫才啟動 MCP 子行程：`dotnet <McpServer:Dll> ` 並傳 `DOCUMENTS_API_URL`；失敗不丟，回空清單並設 `string? LastError`；失敗後下次呼叫會重試）；`DisposeAsync`。
- Produces：`ConversationStore(IDbContextFactory<AppDbContext>)`：`Task<Guid> CreateAsync(string title)`、`Task<IReadOnlyList<Conversation>> ListAsync()`、`Task<IReadOnlyList<StoredMessage>> LoadAsync(Guid id)`、`Task AddAsync(Guid conversationId, string role, string content, string? toolCallsJson = null, string? sourcesJson = null)`、`Task RenameAsync(Guid id, string title)`、`Task DeleteAsync(Guid id)`。
- Produces：`ChatService(IChatClient chat, ConversationStore store, SearchService search, McpToolProvider mcp)`：`IAsyncEnumerable<ChatEvent> AskAsync(Guid conversationId, string userText, CancellationToken ct = default)`。流程：存使用者訊息 → 組歷史（system prompt 繁中，指示先 `search_knowledge` 再回答並註明來源）→ 工具 = MCP 工具 + `search_knowledge`（`KnowledgeTool.Create(SearchService, Action<IReadOnlyList<SearchResult>> onHits)`）→ 以 `UseFunctionInvocation` 串流；工具呼叫與結果轉為事件；收集的來源在結束前以 `SourcesEvent` 送出 → 存助理訊息（含工具呼叫與來源 JSON）→ `DoneEvent`。任何例外 → `ErrorEvent`（訊息可讀），不存半截助理訊息，使用者訊息保留。第一則使用者訊息自動作為對話標題（前 30 字）。

- [ ] **Step 1: 失敗測試**（假 `IChatClient`：可腳本化回傳文字片段，或要求呼叫 `search_knowledge`）：`Ask_StreamsTokensThenDone`、`Ask_PersistsUserAndAssistantMessages`、`Ask_ToolCall_EmitsCallResultAndSources`、`Ask_EmptyLibrary_StillAnswers`（`search_knowledge` 回「知識庫中沒有相關資料」）、`Ask_ChatClientThrows_EmitsErrorAndKeepsUserMessage`、`Ask_McpUnavailable_StillAnswers`（`McpToolProvider` 回空清單）、`Store_FirstMessageSetsTitle`、`Store_DeleteConversation_CascadesMessages`、`McpToolProvider_BadDllPath_ReturnsEmptyAndSetsLastError`
- [ ] **Step 2:** 執行 → FAIL。
- [ ] **Step 3:** 實作；`Program.cs` 註冊 `IChatClient`（OllamaSharp `qwen3:30b-a3b`，`UseFunctionInvocation`）、`McpToolProvider`（singleton）、`ChatService`、`ConversationStore`（scoped）。
- [ ] **Step 4:** 執行 → PASS。
- [ ] **Step 5:** Commit。

### Task 7: Blazor 介面

**Files:**
- Create/Modify: `src/Web/Components/Layout/MainLayout.razor`、`Components/Pages/Home.razor`、`Components/Library/DocumentPanel.razor`、`Components/Chat/ChatPanel.razor`、`Components/Chat/MessageBubble.razor`、`Components/Chat/ToolCallCard.razor`、`wwwroot/app.css`
- Test: `tests/LlmRag.Tests/Web/UiSmokeTests.cs`（WebApplicationFactory 取 `/` 回 200 且含「知識庫」「聊天」字樣）；其餘以瀏覽器實測。

**Interfaces:**
- Consumes: `DocumentService`、`ConversationStore`、`ChatService`、`McpToolProvider.LastError`。
- UI 規格：
  - 版面：頂欄（標題、深色模式切換、Ollama/MCP 狀態晶片）；左欄 4/12 為文件庫，右欄 8/12 為聊天；< 960px 時上下堆疊。
  - 文件庫：拖放上傳區（`MudFileUpload`，接受 `.md,.txt`，可多檔）；清單顯示檔名、段數、狀態晶片（處理中/就緒/失敗，失敗可看錯誤）、刪除（需確認）、點擊檢視內容（對話框）；上傳結果以 Snackbar 告知（新增/已更新/未變更/失敗）；`Unchanged` 顯示「內容未變更」；空狀態有引導文字。
  - 聊天：對話清單（側抽屜：新增、切換、重新命名、刪除）；訊息以 Markdig 渲染 Markdown；串流中顯示游標與「停止」按鈕；每則助理訊息下方可展開「工具呼叫」卡片（名稱、參數、結果預覽）與「引用來源」晶片（檔名＋段落預覽）；輸入框 Enter 送出、Shift+Enter 換行；Ollama 或 MCP 不可用時顯示提示列而非錯誤頁。
  - 互動模式：Interactive Server；文件上傳以 `IBrowserFile.OpenReadStream(maxAllowedSize: 2 MB)` 讀入後呼叫 `DocumentService.ImportAsync`。

- [ ] **Step 1:** 先寫 `UiSmokeTests`（`Home_RendersLibraryAndChat`）→ 執行 → FAIL。
- [ ] **Step 2:** 實作元件與樣式；Markdig 輸出需 `UseAdvancedExtensions` 且禁用原始 HTML（`DisableHtml`）。
- [ ] **Step 3:** 執行測試 → PASS。
- [ ] **Step 4:** 本機實測：`dotnet run --project src/Web`（需 docker 的 Postgres：`docker run` 啟一個 pgvector 容器並設連線字串）；用內建瀏覽器開啟，上傳 `docs/sample/*.md`、問問題、看工具卡片與來源；截圖確認淺色與深色皆可讀、手機寬度（375px）不破版。
- [ ] **Step 5:** Commit。

### Task 8: 範例文件與 README

**Files:**
- Create: `docs/sample/星河咖啡簡介.md`、`docs/sample/退貨與退款政策.md`（取自簡易版，內容含模型不可能預知的數字）、`README.md`

- [ ] **Step 1:** 複製範例文件；README 含：架構圖（文字）、前置需求（Docker、Ollama 與兩個模型的 `ollama pull`）、`docker compose up --build`、網址 `http://localhost:8080`、如何上傳、MCP 工具表、環境變數表、Docker 連主機 Ollama 的疑難排解（`OLLAMA_HOST=0.0.0.0`）、本機開發（不經 Docker）的指令、備份（`pg_dump`）。
- [ ] **Step 2:** Commit。

### Task 9: Docker 與端到端驗證

**Files:**
- Create: `Dockerfile`、`docker-compose.yml`、`.dockerignore`

**Interfaces:**
- 映像：多階段；建置 Web 與 McpServer（`dotnet publish -c Release`），McpServer 放 `/app/mcp/`；執行階段 `mcr.microsoft.com/dotnet/aspnet:10.0`，非 root 使用者，監聽 `8080`。
- compose：`db`（`pgvector/pgvector:pg17`、env `POSTGRES_PASSWORD`、volume `pgdata`、healthcheck `pg_isready`）、`web`（build `.`、`depends_on: db: condition: service_healthy`、port `8080:8080`、`extra_hosts: ["host.docker.internal:host-gateway"]`、env：`ConnectionStrings__Default`、`Ollama__Url=http://host.docker.internal:11434`、`McpServer__Dll=/app/mcp/LlmRag.McpServer.dll`、`restart: unless-stopped`）。

- [ ] **Step 1:** 寫上述檔案；Run `docker compose build` → Expected: 成功。
- [ ] **Step 2:** Run `docker compose up -d` → Expected: `docker compose ps` 兩個服務皆 running/healthy；`curl http://localhost:8080/api/documents` 回 `[]`。
- [ ] **Step 3:** 以 `curl -F file=@docs/sample/退貨與退款政策.md http://localhost:8080/api/documents` 上傳 → Expected: 201、`outcome":"Created"`；再傳一次 → `Unchanged`。
- [ ] **Step 4:** 用內建瀏覽器開 `http://localhost:8080`：UI 上傳另一份文件；問「未拆封商品退貨期限幾天？」→ Expected: 呼叫 `search_knowledge`，答出「23 天」並列出來源；問「台中現在天氣？」→ Expected: 呼叫 `get_weather`；問「知識庫裡有哪些文件？」→ Expected: 呼叫 `list_documents`（證明 MCP 經遠端 API 回呼 Web）。
- [ ] **Step 5:** `docker compose restart web`，再 `docker compose down`（不加 `-v`）後 `up -d` → Expected: 文件清單與對話紀錄仍在。
- [ ] **Step 6:** 停掉 Ollama 後上傳文件與聊天 → Expected: 文件標為失敗並顯示原因、聊天顯示可讀錯誤；重啟 Ollama 後可重試成功。
- [ ] **Step 7:** Commit；`docker compose down`。
