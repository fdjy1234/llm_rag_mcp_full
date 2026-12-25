# 本機 AI 知識助理（Ollama · RAG · MCP）

用 .NET 10 把三樣技術串在一起的完整範例：**本機 LLM（Ollama）** 負責思考與回答，**RAG** 讓它依據你上傳的 PDF、Word、`.md`、`.txt` 文件作答並標示來源（PDF 標到頁碼），**MCP** 讓它呼叫外部工具（其中一組工具會再去呼叫遠端 Web API）。介面是 Blazor + MudBlazor，資料存在 PostgreSQL（pgvector），重啟後不會消失。

不熟悉這個系統的人，可以先用瀏覽器打開 [`docs/intro/index.html`](docs/intro/index.html)：互動式的系統介紹，不需要啟動任何服務。

## 架構

```mermaid
flowchart TB
    Browser["瀏覽器<br/>知識庫 / MCP 工具 / 聊天"]

    subgraph Docker["Docker Compose"]
        subgraph Web["web 容器（ASP.NET Core + Blazor Server，:8080）"]
            Chat["ChatService<br/>qwen3 + 工具呼叫迴圈（串流輸出）"]
            Api["REST API<br/>/api/documents、/api/search"]
            Docs["DocumentService<br/>轉成文字 → 切段 → bge-m3 向量化"]
            Search["SearchService<br/>向量 + 關鍵字搜尋 → RRF 合併排序"]
            Mcp["MCP Server（子行程）<br/>list_documents / read_document / search_documents<br/>get_weather / get_current_time"]
        end
        Db[("PostgreSQL + pgvector")]
    end

    Ollama["Ollama（主機上，不在 Docker 裡）<br/>qwen3 聊天 / bge-m3 embedding"]
    Meteo["Open-Meteo<br/>天氣與地理編碼 API"]

    Browser -->|提問| Chat
    Browser -->|上傳與管理文件| Docs
    Chat -->|內建工具 search_knowledge| Search
    Chat <-->|MCP · stdio| Mcp
    Mcp -->|HTTP| Api
    Mcp -->|HTTPS| Meteo
    Api --> Docs
    Api --> Search
    Docs --> Db
    Search --> Db
    Chat -->|對話紀錄| Db
    Chat -->|聊天| Ollama
    Docs -->|embedding| Ollama
    Search -->|embedding| Ollama
```

- Ollama **不在 Docker 裡**，執行在主機上；容器透過 `host.docker.internal:11434` 連它。
- MCP Server 是 Web 啟動的子行程（stdio）。它本身不碰資料庫，而是透過 **遠端 Web API** 取得資料，所以日後把文件 API 換成別台機器也只要改網址。
- 聊天時模型有兩種取得文件的方式：內建工具 `search_knowledge`（直接查資料庫），以及 MCP 的 `search_documents`（經 API 繞一圈）。

## 前置需求

1. [Docker Desktop](https://www.docker.com/products/docker-desktop/)
2. [Ollama](https://ollama.com/)，並下載兩個模型：

```powershell
ollama pull qwen3:30b-a3b
ollama pull bge-m3
```

> 硬體不夠跑 30B 模型時，可改用較小的模型，例如 `qwen3:8b`，並設定環境變數 `Ollama__ChatModel`（見下表）。需要支援工具呼叫（tools）的模型才能使用 MCP / 知識庫搜尋。

## 啟動（Docker）

```powershell
docker compose up --build
```

開啟 <http://localhost:8080>。第一次建置會下載映像，需要幾分鐘。

第一次開啟時會要求建立第一個帳號，它擁有全部角色，既有的聊天紀錄也會歸給它。**請在讓其他人連得到之前先完成這一步。**

### 帳號與角色

| 角色 | 可以做的事 |
|---|---|
| 承辦 | 查看案件、產生建議、記錄決定 |
| 主管 | 同承辦，並可查詢與匯出所有查核紀錄、查看成效統計 |
| 稽核 | 查詢與匯出查核紀錄、查看成效統計與系統事件 |
| 條款管理 | 新增、刪除條款版本；管理知識庫文件 |
| 系統管理 | 管理帳號、查看系統事件 |

所有人都能聊天與檢視條款，聊天紀錄只有本人看得到。新帳號與重設密碼會產生暫時密碼，第一次登入必須更換；密碼連續錯 5 次會鎖定 15 分鐘。帳號只能停用、不能刪除，停用後立即不能再執行任何動作。帳號、登入與條款異動都記在「系統事件」，只能新增。

### 使用方式

1. 左邊「知識庫」：把 PDF、Word（`.docx`）、`.md` 或 `.txt` 拖進虛線框（或點擊選檔，可多選；PDF 與 Word 上限 20 MB，文字檔 2 MB）。文件在背景處理並顯示進度，可以離開頁面，重新啟動也會接著做。可先試 `docs/sample/` 裡的兩份範例文件。
2. 狀態變成「就緒」後，右邊「聊天」就能依文件回答。試試：
   - 「未拆封商品退貨期限幾天？」→ 呼叫 `搜尋知識庫`，答出 23 天並列出引用來源
   - 「知識庫裡有哪些文件？」→ 呼叫 MCP 的 `list_documents`
   - 「台中現在天氣如何？」→ 呼叫 MCP 的 `get_weather`
3. 工具呼叫會以可展開的卡片顯示（參數與結果），回答下方可展開「引用來源」。
4. 同名文件再上傳：內容相同會略過，內容不同會取代舊版。新版處理完成前搜尋仍使用舊版；處理失敗（例如 Ollama 沒開）會保留舊版並顯示原因。

也可以用 API 上傳（要先設定 `DOCUMENTS_API_KEY`）：

```powershell
curl.exe -H "X-Api-Key: 你設定的金鑰" -F "file=@docs/sample/退貨與退款政策.md" http://localhost:8080/api/documents
```

## 案件建議（產險核保與理賠）

依案件適用的條款版本提出建議，並保存日後查核所需的紀錄。建議只供參考，決定由人員負責；系統不計算金額，也不回寫核保理賠系統。

> 沒有設定 `CASES_URL` 時，案件來自**內建的虛構資料**，畫面會標示「模擬資料」。串接真正的核保理賠系統時，請對方依 [`docs/case-api.md`](docs/case-api.md) 提供兩個唯讀端點，再設定 `CASES_URL`、`CASES_API_KEY`、`CASES_NAME`。

1. **條款**：填險種、名稱、類別與生效日後上傳。改版時用新的生效日新增，舊版與原始檔都會保留；存檔前會先列出與前一版不同的條文供確認，之後也能隨時比對。試用時按「載入虛構範例」。
2. **案件建議**：選案件後產生建議，紀錄會記在登入的帳號名下。系統選用「生效日不晚於案件基準日」的最新一版；那一版還沒處理完成時會拒絕，不會退回舊版。每條理由都標示依據的段落，沒有有效依據時結論一律是「資料不足，無法建議」。
3. **記錄決定**：採納、修改後採納或不採納，並填寫原因。更正時新增一筆，原本的保留。
4. **查核紀錄**：可依案件編號、人員與日期查詢並匯出 CSV。每筆包含當時的案件、送給模型的完整內容、條款段落與版本、模型、提示詞版本與原始輸出；失敗與中斷也會記錄。
5. **成效統計**：建議被採納、修改與不採納的比例（依險種、結論、模型），等待決定的案件，以及最近不採納的原因。條款晚於生效日才上傳時，也會列出用錯版本、需要重新產生的案件；承辦人員在案件建議頁會看到自己處理過的。採納率不等於正確率；刻意不依人員統計。

需要注意：

- 來源系統標示為個資的欄位不會送給模型，文字中出現相同內容時也會遮蔽；身分證字號、電話、電子郵件、卡號、車牌與門牌號碼會依格式自動遮蔽。產生建議前可以查看實際會送出的案件內容。摘要或補充說明裡**姓名、生日、銀行帳號與其他寫法無法辨識**，改用雲端模型前須先與法遵、資安確認。
- 資料庫觸發器會拒絕修改或刪除查核紀錄，但資料庫管理員仍可停用觸發器，正式環境要搭配權限控管與備份。
- 有登入功能之前的紀錄，人員姓名是自行填寫的，會標示「未驗證」。

## MCP 工具

| 工具 | 說明 | 資料來源 |
|---|---|---|
| `list_documents` | 列出知識庫文件 | Web `GET /api/documents` |
| `read_document` | 讀取單份文件全文（過長會截斷） | Web `GET /api/documents/{id}` |
| `search_documents` | 語意＋關鍵字搜尋 | Web `GET /api/search` |
| `get_weather` | 查某城市目前天氣 | Open-Meteo（免 API key） |
| `get_current_time` | 取得目前時間 | 本機時鐘 |

遠端呼叫都有逾時與重試；失敗時工具會回傳「錯誤：…」讓模型能向使用者說明，而不是整個聊天中斷。刻意**不提供**「呼叫任意網址」的通用工具，避免模型被誘導去打內網位址。

## REST API

| 方法 | 路徑 | 說明 |
|---|---|---|
| GET | `/api/documents` | 文件清單 |
| GET | `/api/documents/{id}` | 單份文件（含全文） |
| POST | `/api/documents` | 上傳（multipart 欄位 `file`），處理完才回應。201 新增、200 更新或未變更、400 格式不符、503 處理失敗 |
| DELETE | `/api/documents/{id}` | 刪除；已用於案件建議的條款版本回 409 |
| GET | `/api/search?q=&topK=` | 搜尋 |

> `/api` 一律要帶 `X-Api-Key` 標頭，否則回 401。要從外部程式呼叫時，先設定 `DOCUMENTS_API_KEY`；沒有設定時，系統每次啟動產生一把只有內建 MCP Server 知道的金鑰。持有金鑰等於可以讀寫整個知識庫，請妥善保管。
>
> 其他網站經由瀏覽器送來的請求會被拒絕（403），`Host` 不是本機名稱的請求也會被拒絕（400）。compose 只把 8080 開放給本機（`127.0.0.1`）；要讓其他機器連線，請在前面加上 HTTPS，否則密碼與登入 cookie 會以明文傳送。

## 更換聊天模型

聊天與案件建議預設使用本機 Ollama，可以改用任何 OpenAI 相容端點（OpenAI、Azure OpenAI 的 `/openai/v1`、vLLM、公司內部閘道）。在 `.env` 設定後重新啟動：

```
LLM_PROVIDER=openai
LLM_URL=https://api.example.com/v1
LLM_MODEL=模型名稱
LLM_API_KEY=金鑰
```

- 模型不接受 `temperature` 參數時（部分推理模型），再加上 `LLM_OMIT_TEMPERATURE=true`。
- 設定不完整時系統會拒絕啟動，原因在 `docker compose logs web`。
- 向量模型仍使用本機 Ollama，知識庫不必重新索引。
- **對話、查到的文件段落與案件內容會送到該端點**，畫面上方會顯示「外部模型」。啟用前須先經法遵與資安確認。
- 更換前先用核保理賠題庫比較新舊模型，見 [`eval/README.md`](eval/README.md)。

## 設定

以環境變數設定（巢狀用雙底線）。`docker-compose.yml` 已設好預設值。

| 變數 | 預設 | 說明 |
|---|---|---|
| `ConnectionStrings__Default` | 見 compose | PostgreSQL 連線字串 |
| `Ollama__Url` | `http://localhost:11434` | Ollama 位址（compose 內為 `http://host.docker.internal:11434`） |
| `Ollama__ChatModel` | `qwen3:30b-a3b` | 聊天模型（需支援 tools） |
| `Ollama__EmbeddingModel` | `bge-m3` | 向量模型（1024 維；換模型要重建資料庫） |
| `McpServer__Dll` | 自動推算 | MCP Server 的 dll 路徑（compose 內為 `/app/mcp/LlmRag.McpServer.dll`） |
| `McpServer__DocumentsApiUrl` | `http://localhost:8080` | MCP 要呼叫的文件 API 位址 |
| `LLM_PROVIDER`、`LLM_URL`、`LLM_MODEL`、`LLM_API_KEY`、`LLM_OMIT_TEMPERATURE` | `ollama`，其餘空 | 更換聊天模型，見上一節（`Llm__Provider` 等效果相同） |
| `CASES_URL`、`CASES_API_KEY`、`CASES_NAME` | 空（使用虛構案件） | 核保理賠系統的介接，見 [`docs/case-api.md`](docs/case-api.md)（`Cases__Url` 等效果相同） |
| `DOCUMENTS_API_KEY` | 自動產生 | 呼叫 `/api` 要帶的 `X-Api-Key`；要從外部程式呼叫時才需要設定（`McpServer__DocumentsApiKey` 效果相同且優先） |
| `AllowedHosts` | `localhost;127.0.0.1;[::1]` | 允許的 `Host` 名稱，以分號分隔；用其他網域名稱開啟時要加進來 |
| `WEATHER_API_URL` / `GEOCODING_API_URL` | Open-Meteo | 天氣與地理編碼 API |
| `REMOTE_API_TIMEOUT_SECONDS` | `10` | 遠端 API 逾時秒數 |

## 疑難排解

**畫面上方 Ollama 標籤是紅色／黃色**
點它可以重新檢查，滑鼠移上去會看到原因。黃色代表缺少模型，照提示執行 `ollama pull`。

**容器連不到主機上的 Ollama**
Ollama 預設只聽 `127.0.0.1`，容器從外部連不到。請讓它聽所有網卡後重啟 Ollama：

```powershell
setx OLLAMA_HOST 0.0.0.0
```

> 注意：這會讓區域網路上的其他裝置也連得到你的 Ollama。只在信任的私人網路使用，並確認防火牆沒有對公用網路開放。

（設定後要完全結束 Ollama 再重開。Windows 防火牆若詢問，請允許私人網路。）

**第一次提問等很久**
大模型第一次要載入記憶體（沒有 GPU 時更慢），之後會快很多。

**MCP 標籤顯示不可用**
聊天仍可使用知識庫搜尋。查看容器 log：`docker compose logs web`。

## 文件怎麼切段

- **`.md`：依標題切段。** 每個標題底下的內容自成一段（例如保單的「第五條 代位權之行使」），
  段落開頭加上它的位置，例如「新光產物強制汽車責任保險 › 主條款：… › 第五條 代位權之行使」，
  讓搜尋與模型都看得出這段來自哪份文件的哪一條。
  - 文件標題依序取 front matter 的 `title:`、第一個 `#` 標題、檔名。
  - 開頭的 YAML front matter 不會被索引。
  - 一節超過 800 字時在換行處拆開，每一部分都保留同樣的位置前綴。
- **`.txt`：照固定長度切。** 每 500 字一段，前後重疊 100 字。

切段方式改版或換了 embedding 模型後，在知識庫清單按文件旁的**重新索引**，就會用已儲存的內容重算，不必重新上傳。處理期間舊的段落仍可搜尋。

### PDF 與 Word

上傳時會先轉成帶標題的 Markdown，再用和 `.md` 相同的方式切段。

- **PDF**：字級明顯比內文大的行當成標題，「第一條 標題」這類條號也會辨識。會接回自動換行、去掉重複的頁首頁尾、雙欄依欄讀取。每段都記得頁碼，引用時顯示「第 N 頁」。
- **Word**：依標題樣式與自動編號（Word 自動產生的「第一條」）還原標題，表格轉成 Markdown 表格。Word 檔本身沒有頁碼資訊，引用時顯示第幾段。
- **限制**：沒有文字層的掃描檔會被退回並說明原因，請先用 OCR 軟體處理；部分頁面是掃描影像時，會在該頁標明沒讀到。不支援舊版 `.doc`。PDF 的表格只保留每一列的文字，不還原欄位。

## 資料庫結構

啟動時會自動把資料庫升級到最新結構並保留資料，包含早期沒有 migration 紀錄的版本。更新前建議先[備份](#備份與還原)。修改資料模型後新增 migration：

```powershell
dotnet ef migrations add 名稱 --project src/Core --startup-project src/Web -o Data/Migrations
```

## 本機開發（不經 Docker）

```powershell
# 只用 Docker 跑資料庫
docker run -d --name llmrag-db -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=llmrag -p 5432:5432 pgvector/pgvector:pg17

dotnet build
dotnet run --project src/Web --launch-profile http     # http://localhost:5143
dotnet test                                            # 需要 Docker（用 Testcontainers 起臨時資料庫）
```

專案結構：`src/Core`（資料模型、切段、搜尋、條款版本與案件建議）、`src/Web`（API、聊天、UI）、`src/McpServer`（MCP 工具與遠端 API 用戶端）、`tests/`、`eval/`（RAG 評估）。

調整切段、搜尋或換模型時，用 [eval/](eval/README.md) 的標準問答比較前後的分數。

## 備份與還原

`docker compose up` 會一併啟動 `backup` 服務，每天 02:00 備份到 `./backups`，保留 30 天。關機錯過的，開機後會補做。每份備份都會先還原到暫時的資料庫，核對查核紀錄的筆數與「不可修改或刪除」的保護，通過才保留。

```powershell
docker compose exec backup bash /backup.sh now             # 立刻備份
docker compose exec backup bash /backup.sh list            # 列出備份
docker compose exec backup bash /backup.sh verify 檔名      # 試還原並核對，不影響現有資料
docker compose logs backup                                 # 查看結果；備份沒完成時，docker compose ps 會顯示 unhealthy
```

### 還原

```powershell
docker compose stop web
docker compose exec backup bash /backup.sh restore 檔名
docker compose up -d web
```

先完整還原並核對，全部通過才切換；中途失敗時現有資料不變。原本的資料庫會改名保留（`llmrag_before_日期_時間`），所以磁碟要有足夠空間。**備份之後新增的紀錄不會出現在還原後的資料庫**，需要時可從保留的資料庫查。確認不需要後再刪除：

```powershell
docker compose exec backup dropdb llmrag_before_日期_時間
```

換一台機器時，把備份檔（`.dump` 與 `.dump.info`）放進 `backups`，先執行 `docker compose up -d db backup`，再照上面的步驟還原。`.env` 不在備份裡，要另外保存。

### 設定（寫在 `.env`）

| 變數 | 預設 | 說明 |
|---|---|---|
| `BACKUP_DIR` | `./backups` | 備份位置。**正式使用請改到另一顆磁碟或網路磁碟**，否則磁碟損壞時備份也會一起遺失 |
| `BACKUP_TIME` | `02:00` | 每天備份的時間 |
| `BACKUP_KEEP_DAYS` | `30` | 保留天數。只有新的備份成功後才會刪除過期的 |
| `BACKUP_TZ` | `Asia/Taipei` | 時區 |

> 備份檔**沒有加密**，內含案件個資與帳號的密碼雜湊。請限制資料夾的存取權限，並放在有加密的磁碟。備份失敗不會主動通知，請定期查看狀態。資料庫不要加 `docker compose down -v`，那會刪除全部資料。

不經 Docker Compose 執行時沒有自動備份，可以自行用 `pg_dump -Fc`。
