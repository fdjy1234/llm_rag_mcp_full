# Local LLM + RAG + MCP 完整版（.NET 10 / Blazor / PostgreSQL / Docker）設計

## 目的
把簡易版 demo（https://github.com/fdjy1234/llm_rag_mcp_simple）升級成較完整的應用：有好看的網頁介面、RAG 資料持久化、可在介面上傳文件、可用 Docker 啟動，MCP 能呼叫遠端 Web API。使用者仍是自己學習，所以架構要分層清楚但不過度抽象。

## 目標
- Blazor Web App（Interactive Server）：左側文件庫（拖放上傳 `.md`/`.txt`、清單、段數、處理狀態、刪除），右側聊天（串流回答、工具呼叫可展開卡片、引用來源段落）、深色模式、對話紀錄保存。
- PostgreSQL + pgvector 持久化：文件原文、段落、向量、對話。重複上傳以內容雜湊判斷，未變更則略過。
- 混合搜尋：向量（cosine）+ 關鍵字（PostgreSQL 全文檢索或 ILIKE），以 Reciprocal Rank Fusion 合併。
- MCP Server（stdio，主程式在容器內啟動）：以「遠端 API 後端」層呼叫 Web API。
- `docker compose up` 啟動 web + postgres；Ollama 跑在主機，容器以 `host.docker.internal:11434` 連線。

## 非目標
- 登入與多使用者、雲端部署、GPU 容器化、Ollama 進 Docker、PDF/Word 解析。

## 反目標
- 為了「複雜」而堆疊無用抽象；介面花俏但不好用；容器重啟後資料消失。

## 限制
- .NET 10；chat `qwen3:30b-a3b`、embedding `bge-m3`（1024 維）；Ollama 在主機。
- 上傳檔限 `.md`/`.txt`，單檔 ≤ 2 MB，UTF-8。

## MCP 遠端 API 後端（我的決定，使用者未指定 API）
- McpServer 內加一層 `RemoteApiClient`（IHttpClientFactory 型別化 HttpClient），可設定 BaseUrl、逾時、重試（Microsoft.Extensions.Http.Resilience）、選用 API Key header。
- 兩個遠端目標，皆用同一層：
  1. **文件 API**：Web 應用自己的 REST API（`/api/documents`），工具 `list_documents`、`read_document`、`search_documents`。這取代簡易版的本機檔案工具。
  2. **範例外部 API**：Open-Meteo（免金鑰天氣），工具 `get_weather(city)`，示範呼叫第三方遠端 API。BaseUrl 可在設定換成使用者自己的 API。
- 保留 `get_current_time`。
- 不提供「任意 URL」的通用呼叫工具（避免 SSRF）；遠端目標一律來自設定。
- 遠端失敗（逾時、非 2xx）→ 工具回傳可讀的錯誤字串，不丟例外。

## 做法比較
1. **Blazor + Postgres/pgvector + EF Core（採用）**：單一語言、真正資料庫、產品常見做法。
2. SQLite + 向量擴充：輕量，但 Docker 內處理擴充較麻煩。
3. Qdrant：專業向量庫，但多一個服務，文件原文仍需另存。

## 結構
```
LlmRagMcpFull.slnx
src/Core/        資料模型、EF Core、切段、embedding 呼叫、混合搜尋、文件匯入
src/Web/         Blazor 介面 + REST API（/api/documents）+ 聊天協調 + MCP Client
src/McpServer/   stdio MCP Server + RemoteApiClient
tests/           Core、McpServer 的單元測試（Web 以 WebApplicationFactory 做 API 測試）
Dockerfile、docker-compose.yml、README.md
```

## 留給實作者決定
- 切段 500/100、Top-K 4、RRF k=60；UI 細節與配色（簡潔、不花俏）。
- 套件版本以實作時 NuGet 最新穩定版為準；pgvector 映像用 `pgvector/pgvector:pg17`。
- 測試對 Postgres 用 Testcontainers 或僅測純邏輯，由實作者依 Docker 可用性決定。
