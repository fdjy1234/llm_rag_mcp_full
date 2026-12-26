# 核保理賠助理

協助產物保險公司的核保與理賠人員：依案件適用的條款版本提出建議，並保存日後查核所需的紀錄。**系統只提供資訊，決定由人員負責。**

- **案件建議**：從核保理賠系統帶入案件，依基準日選用條款版本，建議附上依據的條文。
- **查核紀錄**：每筆建議與人員決定都保存，只能新增，不能修改或刪除。
- **條款問答**：用聊天查詢今天有效的條款與作業文件，回答附來源。

以 .NET 10、Blazor（MudBlazor）、PostgreSQL（pgvector）與本機模型（Ollama）製作。

不熟悉這個系統的人，可以先用瀏覽器打開 [`docs/intro/index.html`](docs/intro/index.html)：互動式的系統介紹，不需要啟動任何服務。架構方向與待討論的事項見 [`docs/superpowers/specs/2026-12-25-two-workflows-design.md`](docs/superpowers/specs/2026-12-25-two-workflows-design.md)。

## 架構

```mermaid
flowchart TB
    Browser["瀏覽器"]
    Core["核保理賠系統<br/>（唯讀；未設定時用虛構案件）"]

    subgraph Docker["Docker Compose"]
        subgraph Web["web 容器（ASP.NET Core + Blazor Server，:8080）"]
            Advice["AdviceService<br/>選條款版本 → 找段落 → 檢查 → 存紀錄"]
            Chat["ChatService<br/>條款問答"]
            Search["SearchService<br/>向量 + 關鍵字搜尋 → RRF 合併排序"]
            Docs["ClauseService、DocumentService<br/>轉成文字 → 切段 → 向量化"]
            Gateway["ModelGateway<br/>聊天模型的唯一出口，決定個資怎麼處理"]
        end
        Db[("PostgreSQL + pgvector")]
    end

    Ollama["Ollama（主機上，不在 Docker 裡）<br/>qwen3 聊天 / bge-m3 embedding"]

    Browser --> Advice
    Browser --> Chat
    Browser -->|上傳條款與文件| Docs
    Advice -->|讀取案件| Core
    Advice --> Search
    Chat --> Search
    Advice --> Gateway
    Chat --> Gateway
    Gateway -->|聊天| Ollama
    Advice -->|查核紀錄| Db
    Chat -->|對話紀錄| Db
    Docs --> Db
    Search --> Db
    Docs -->|embedding| Ollama
    Search -->|embedding| Ollama
```

- Ollama **不在 Docker 裡**，執行在主機上；容器透過 `host.docker.internal:11434` 連它。
- 送往聊天模型的內容一律經過 `ModelGateway`，呼叫端要先說明資料種類。哪種模型可以收到哪些資料寫在同一張表（`PersonalDataPolicy`）：內部模型收到完整內容，外部模型只收到遮蔽個資後的內容，案件、條款問答與文件段落都一樣。見[更換聊天模型](#更換聊天模型)。

## 前置需求

1. [Docker Desktop](https://www.docker.com/products/docker-desktop/)
2. [Ollama](https://ollama.com/)，並下載兩個模型：

```powershell
ollama pull qwen3:30b-a3b
ollama pull bge-m3
```

> 硬體不夠跑 30B 模型時，可改用較小的模型，例如 `qwen3:8b`，並設定環境變數 `Ollama__ChatModel`（見下表）。條款問答需要支援工具呼叫（tools）的模型。

## 啟動（Docker）

```powershell
docker compose up --build
```

開啟 <http://localhost:8080>。第一次建置會下載映像，需要幾分鐘。

第一次開啟時會要求建立第一個帳號，它擁有全部角色，既有的聊天紀錄也會歸給它。**請在讓其他人連得到之前先完成這一步。**

> compose 只把 8080 開放給本機（`127.0.0.1`）。要讓其他機器連線，請在前面加上 HTTPS，否則密碼與登入 cookie 會以明文傳送。其他網站經由瀏覽器送來的操作會被拒絕（403），`Host` 不在 `AllowedHosts` 的請求也會被拒絕（400）。

### 帳號與角色

| 角色 | 可以做的事 |
|---|---|
| 承辦 | 查看案件、產生建議、記錄決定 |
| 主管 | 同承辦，並可查詢與匯出所有查核紀錄、查看成效統計 |
| 稽核 | 查詢與匯出查核紀錄、查看成效統計與系統事件 |
| 條款管理 | 新增、刪除條款版本；管理作業文件 |
| 系統管理 | 管理帳號、查看系統事件 |

所有人都能使用條款問答與檢視條款，對話紀錄只有本人看得到。新帳號與重設密碼會產生暫時密碼，第一次登入必須更換；密碼連續錯 5 次會鎖定 15 分鐘。帳號只能停用、不能刪除，停用後立即不能再執行任何動作。帳號、登入與條款異動都記在「系統事件」，只能新增。

### 第一次試用

1. 用有「條款管理」角色的帳號打開「條款」，按「載入虛構範例」，等狀態變成就緒。
2. 打開「案件建議」，選一個虛構案件，產生建議並記錄決定。
3. 打開「條款問答」，詢問「汽車車體損失保險的自負額是多少？」。回答下方可展開引用來源。

### 條款問答與作業文件

- 搜尋範圍是**今天有效**的條款與作業文件。處理個案請用「案件建議」，才會選用當時的條款並留下紀錄。
- 這裡的內容**不寫入查核紀錄**。使用內部模型時原樣送出；使用外部模型時，問題、歷史對話與查到的段落會先遮蔽固定格式的個資，但**姓名、生日與銀行帳號認不出來**，請不要輸入。
- 作業手冊等文件在同一頁左邊上傳：PDF、Word（`.docx`）、`.md` 或 `.txt`，可多選；PDF 與 Word 上限 20 MB，文字檔 2 MB。文件在背景處理，重新啟動也會接著做。可先試 `docs/sample/` 裡的兩份虛構手冊。
- 同名文件再上傳：內容相同會略過，內容不同會取代舊版。新版處理完成前仍使用舊版；處理失敗會保留舊版並顯示原因。

## 案件建議（產險核保與理賠）

依案件適用的條款版本提出建議，並保存日後查核所需的紀錄。建議只供參考，決定由人員負責；系統不計算金額，也不回寫核保理賠系統。

> 沒有設定 `CASES_URL` 時，案件來自**內建的虛構資料**，畫面會標示「模擬資料」。串接真正的核保理賠系統時，請對方依 [`docs/case-api.md`](docs/case-api.md) 提供兩個唯讀端點，再設定 `CASES_URL`、`CASES_API_KEY`、`CASES_NAME`。對方系統可以用 `/cases/{案件編號}` 的連結直接開啟案件，沒登入的人員登入後會回到同一個案件。

1. **條款**：填險種、名稱、類別與生效日後上傳。改版時用新的生效日新增，舊版與原始檔都會保留；存檔前會先列出與前一版不同的條文供確認，之後也能隨時比對。試用時按「載入虛構範例」。
2. **案件建議**：選案件後產生建議，紀錄會記在登入的帳號名下。系統選用「生效日不晚於案件基準日」的最新一版；那一版還沒處理完成時會拒絕，不會退回舊版。來源有提供承保內容時，只使用這張保單列出的條款與附加條款，列出的條款缺一份就拒絕；沒有提供時依險種取用全部保單條款，並在建議中提醒。每條理由都標示依據的段落，沒有有效依據時結論一律是「資料不足，無法建議」。
   - **理賠**會逐項列出「可賠付／不賠付／待確認」、依據的條文與還要補的文件。沒有有效依據、模型漏掉或判斷不一致的項目一律是「待確認」；整案結論由系統依各項目推導，不由模型決定。
   - **核保**會列出風險重點、建議條件與缺少的資料，條件同樣要標示依據的準則。
3. **記錄決定**：採納、修改後採納或不採納，並填寫原因。修改或不採納時要選擇最終結論；附條件承保時要填寫附加條件。更正時新增一筆，原本的保留。
4. **查核紀錄**：可依案件編號、人員與日期查詢並匯出 CSV。每筆包含當時的案件（個資原文另外存放）、送給模型的完整內容、條款段落與版本、模型、提示詞版本與原始輸出；失敗與中斷也會記錄。「匯出微調資料」見[下方](#個資的保存與微調資料)。
5. **成效統計**：建議被採納、修改與不採納的比例（核保與理賠分開，再依險種、結論、模型），等待決定的案件，以及最近不採納的原因。條款晚於生效日才上傳時，也會列出用錯版本、需要重新產生的案件；承辦人員在案件建議頁會看到自己處理過的。採納率不等於正確率；刻意不依人員統計。

需要注意：

- 使用內部模型（預設）時，案件會連同個資送給模型。使用外部模型時，來源系統標示為個資的欄位不會送出，文字中出現相同內容時也會遮蔽；身分證字號、電話、電子郵件、卡號、車牌與門牌號碼會依格式自動遮蔽。產生建議前可以查看實際會送出的案件內容。摘要或補充說明裡**姓名、生日、銀行帳號與其他寫法無法辨識**，改用外部模型前須先與法遵、資安確認。
- 查核紀錄有兩層保護：網站的資料庫帳號沒有修改或刪除的權限，也不能停用觸發器；觸發器則會拒絕任何帳號的修改與刪除。但資料庫的**管理帳號**仍可停用觸發器，密碼只能交給少數人保管。
- 有登入功能之前的紀錄，人員姓名是自行填寫的，會標示「未驗證」。

### 個資的保存與微調資料

查核紀錄不能修改或刪除，所以裡面只存**遮蔽個資後的版本**；原文（包含送給內部模型的內容與它的輸出）放在另一張表，可以刪除但不能修改。有權限的人員在畫面與 CSV 看到的是原文，原文刪除後才會看到遮蔽版。

- 在 `.env` 設定 `PERSONAL_DATA_RETENTION_DAYS`（天數）後，網站啟動時與之後每天會刪除超過期限的原文，並記在系統事件。**刪除後無法復原；沒有設定時不會刪除**。保存年限請由法遵決定。
- 這個功能上線之前的紀錄直接存了原文，因為不能修改，裡面的個資仍然無法刪除。備份檔裡的原文要等備份過期才會消失。
- 主管與稽核可以在查核紀錄頁「匯出微調資料」：JSONL 格式，一行是一筆已有最終結論的建議，包含送給模型的內容、模型的輸出與人員的決定。所有文字都會遮蔽，不含案件編號與人員姓名，每次匯出都記在系統事件。
- 沒有標示的姓名、生日與銀行帳號認不出來，會留在紀錄與匯出檔裡；內部模型把姓名寫成「王先生」之類的簡稱時也一樣。**使用匯出檔之前請人工抽查**。試用時用虛構案件產生的紀錄也會一併匯出。

設計理由見 [設計文件](docs/superpowers/specs/2026-12-26-personal-data-separation-design.md)。

## 更換聊天模型

條款問答與案件建議預設使用本機 Ollama，也可以改用 vLLM 或任何 OpenAI 相容端點（OpenAI、Azure OpenAI 的 `/openai/v1`、閘道）。**`LLM_PROVIDER` 決定個資會不會送出去**：

| `LLM_PROVIDER` | 類別 | 送出的內容 |
|---|---|---|
| `ollama`（預設）、`vllm` | 內部模型 | 案件、對話與文件段落的完整內容，**包含個資** |
| `openai` | 外部模型 | 標示為個資的欄位不送，其他文字遮蔽固定格式的個資 |

在 `.env` 設定後重新啟動：

```
LLM_PROVIDER=openai
LLM_URL=https://api.example.com/v1
LLM_MODEL=模型名稱
LLM_API_KEY=金鑰
```

- 內部模型（含 `Ollama__Url`）的主機必須是本機、內網 IP、沒有網域的主機名稱或 `host.docker.internal`。公司內部的網域名稱要列在 `LLM_INTERNAL_HOSTS`（多個以分號分隔），否則系統拒絕啟動。
- 內網閘道若會把內容轉送到公司外，請設成 `openai`；系統無法分辨。Ollama 的雲端模型（名稱帶 `-cloud` 或 `:cloud`）也在公司外執行，不能當成內部模型。
- **從舊版更新**：之前用 `openai` 連公司 vLLM 的環境會視為外部模型，確認在公司內後再改成 `vllm`。Ollama 更新後會開始收到案件個資。
- 模型不接受 `temperature` 參數時（部分推理模型），再加上 `LLM_OMIT_TEMPERATURE=true`。
- 設定不完整時系統會拒絕啟動，原因在 `docker compose logs web`。
- 向量模型仍使用本機 Ollama，條款與文件不必重新索引。
- 畫面上方會顯示「內部模型」或「外部模型」。使用外部模型時，遮蔽後的對話、文件段落與案件會離開公司，而且**姓名、生日與銀行帳號可能認不出來**，啟用前須先經法遵與資安確認。設計理由見 [設計文件](docs/superpowers/specs/2026-12-26-model-trust-design.md)。
- 更換前先用核保理賠題庫比較新舊模型，見 [`eval/README.md`](eval/README.md)。

## 法規對照

對照產壽險公會的[《保險業運用人工智慧系統自律規範》](https://law.lia-roc.org.tw/Law/Content?lsid=FL104924)（2026 年 3 月修正）。公會的問答集說明，全自動、半自動或**輔助決策**都在適用範圍，管理強度依風險調整，所以「建議只供參考」不代表不適用。

> 這是開發端的初步整理，**不是法律意見，也不代表已經符合規範**。條文重點依網路搜尋摘要改寫，尚未逐條核對原文，也沒有涵蓋全部條文；正式使用前請法遵以最新版原文確認。

| 條文 | 重點 | 系統目前提供 | 還缺少 |
|---|---|---|---|
| 第 3 條 適用範圍 | 影響客戶權益，或對營運有重大影響時適用；重大性由公司自行評估 | 建議由人員決定，不回寫核保理賠系統 | 公司的重大性評估 |
| 第 4 條 風險管理與定期檢視 | 依風險建立管理與定期檢視機制，必要時由獨立第三方評估 | 成效統計、改版影響清單、20 件虛構案件的模型比較題庫 | 可匯出的定期檢視報告；真實模型的評估分數；公平性檢查 |
| 第 5 條 第三方業者 | 評估與監督受託業者，確認對方留存運算軌跡 | 區分內部與外部模型，外部模型一律遮蔽可辨識的個資；每筆紀錄都有模型與服務主機 | 使用外部模型時的廠商評估與合約 |
| 第 8 條 紀錄保存 | 自行開發或優化時，保存技術文件與影響決策的重要紀錄 | 只能新增的查核紀錄（送出內容、條款版本、模型、提示詞版本、輸出、人員決定）、設計文件、每日備份 | 由法遵決定保存年限；個資原文到期刪除後只剩遮蔽版 |
| 第 9 條 公平待客與生成式 AI | 評估並控管生成內容的風險，避免對客戶不公平 | 沒有有效依據時改為「資料不足」或「待確認」；決定須由人員填寫原因 | 不同客群的結果差異檢查 |
| 第 11 條 告知消費者 | 與消費者直接互動時要告知使用 AI | 只供內部人員使用，不直接面對消費者 | 若日後對外提供，要加上告知與替代方案 |
| 第 15 條 透明與可解釋 | 提出可解釋性報告，掌握架構、演算法與決策因素 | 每條理由標示依據的條文與版本，並保留送給模型的內容 | 正式的可解釋性報告 |

## 設定

以環境變數設定（巢狀用雙底線）。`docker-compose.yml` 已設好預設值。

| 變數 | 預設 | 說明 |
|---|---|---|
| `ConnectionStrings__Default` | 見 compose | 網站的 PostgreSQL 連線字串，正式環境用權限較低的帳號，見[資料庫帳號](#資料庫帳號) |
| `POSTGRES_PASSWORD` | `postgres` | 資料庫管理帳號的密碼，只給 `migrate` 與 `backup` 使用。只在第一次建立資料庫時生效 |
| `POSTGRES_APP_PASSWORD` | `llmrag_app` | 網站帳號的密碼，改了之後重新執行 `docker compose up -d` 就會更新。兩個密碼都不要含分號或引號 |
| `Ollama__Url` | `http://localhost:11434` | Ollama 位址（compose 內為 `http://host.docker.internal:11434`） |
| `Ollama__ChatModel` | `qwen3:30b-a3b` | 聊天模型（需支援 tools） |
| `Ollama__EmbeddingModel` | `bge-m3` | 向量模型（1024 維；換模型要重建資料庫） |
| `LLM_PROVIDER`、`LLM_URL`、`LLM_MODEL`、`LLM_API_KEY`、`LLM_OMIT_TEMPERATURE` | `ollama`，其餘空 | 更換聊天模型，見上一節（`Llm__Provider` 等效果相同） |
| `LLM_INTERNAL_HOSTS` | 空 | 確定在公司內部的模型主機名稱，以分號分隔（`Llm__InternalHosts` 效果相同） |
| `CASES_URL`、`CASES_API_KEY`、`CASES_NAME` | 空（使用虛構案件） | 核保理賠系統的介接，見 [`docs/case-api.md`](docs/case-api.md)（`Cases__Url` 等效果相同） |
| `PERSONAL_DATA_RETENTION_DAYS` | 空（不刪除） | 個資原文保存幾天後刪除（`PersonalData__RetentionDays` 效果相同） |
| `AllowedHosts` | `localhost;127.0.0.1;[::1]` | 允許的 `Host` 名稱，以分號分隔；用其他網域名稱開啟時要加進來 |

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

## 文件怎麼切段

- **`.md`：依標題切段。** 每個標題底下的內容自成一段（例如保單的「第五條 代位權之行使」），
  段落開頭加上它的位置，例如「新光產物強制汽車責任保險 › 主條款：… › 第五條 代位權之行使」，
  讓搜尋與模型都看得出這段來自哪份文件的哪一條。
  - 文件標題依序取 front matter 的 `title:`、第一個 `#` 標題、檔名。
  - 開頭的 YAML front matter 不會被索引。
  - 一節超過 800 字時在換行處拆開，每一部分都保留同樣的位置前綴。
- **`.txt`：照固定長度切。** 每 500 字一段，前後重疊 100 字。

切段方式改版或換了 embedding 模型後，在清單按文件旁的**重新索引**，就會用已儲存的內容重算，不必重新上傳。處理期間舊的段落仍可搜尋。

### PDF 與 Word

上傳時會先轉成帶標題的 Markdown，再用和 `.md` 相同的方式切段。

- **PDF**：字級明顯比內文大的行當成標題，「第一條 標題」這類條號也會辨識。會接回自動換行、去掉重複的頁首頁尾、雙欄依欄讀取。每段都記得頁碼，引用時顯示「第 N 頁」。
- **Word**：依標題樣式與自動編號（Word 自動產生的「第一條」）還原標題，表格轉成 Markdown 表格。Word 檔本身沒有頁碼資訊，引用時顯示第幾段。
- **限制**：沒有文字層的掃描檔會被退回並說明原因，請先用 OCR 軟體處理；部分頁面是掃描影像時，會在該頁標明沒讀到。不支援舊版 `.doc`。PDF 的表格只保留每一列的文字，不還原欄位。

## 資料庫帳號

| 帳號 | 誰使用 | 可以做的事 |
|---|---|---|
| 管理帳號（`postgres`） | `migrate`、`backup` | 升級資料表、備份與還原 |
| 網站帳號（`llmrag_app`） | `web` | 讀寫資料；查核紀錄與系統事件只能讀取和新增；不能改資料表結構 |

`docker compose up` 會先執行 `migrate`：用管理帳號升級資料庫、建立網站帳號並設定權限，完成後才啟動網站。網站的環境變數裡沒有管理帳號的密碼。

- **從舊版升級**：先[備份](#備份與還原)，再執行 `docker compose up -d --build`。資料不變，網站會自動改用新的帳號。正式環境請在 `.env` 設定 `POSTGRES_APP_PASSWORD`。
- **不用 Compose 部署**：每次升級或還原之後，先用管理帳號執行一次 `migrate`，再啟動網站：

```powershell
$env:ConnectionStrings__Owner = "Host=…;Database=llmrag;Username=管理帳號;Password=…"
$env:ConnectionStrings__Default = "Host=…;Database=llmrag;Username=llmrag_app;Password=…"
dotnet LlmRag.Web.dll migrate
```

- 直接用管理帳號執行網站仍然可行，本機開發就是這樣；正式環境這麼做時，啟動紀錄會出現警告。

## 資料庫結構

啟動時會自動把資料庫升級到最新結構（Compose 由 `migrate` 執行）並保留資料，包含早期沒有 migration 紀錄的版本。更新前建議先[備份](#備份與還原)。修改資料模型後新增 migration：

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

專案結構：`src/Core`（資料模型、切段、搜尋、條款版本與案件建議）、`src/Web`（條款問答、帳號、UI）、`tests/`、`eval/`（RAG 評估）。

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

## 待辦

- [ ] **法規對照**：請法遵依原文確認[對照表](#法規對照)並補齊其餘條文。
- [ ] **定期檢視報告**：依期間匯出採納與不採納比例、不採納原因、用錯條款版本的案件、使用的模型與提示詞版本，供第 4 條的定期檢視使用。
- [ ] **加入重新排序模型（reranker）**：先多取一些段落，再由模型重排。Anthropic 的[測試](https://www.anthropic.com/engineering/contextual-retrieval)中，加上脈絡的混合搜尋再配合重新排序，前 20 段的檢索失敗率由 5.7% 降到 1.9%（沒有重新排序時為 2.9%）。目前題庫的 Hit@4 已是 100%，量不出差別，要先加入真實條款與問題，再用 [eval/](eval/README.md) 比較。
- [ ] **評估改用 [RAGFlow](https://github.com/infiniflow/ragflow)**：它的強項是解析複雜格式的文件。要先確認能否保留依案件日期選條款版本、查核紀錄與個資遮蔽；也可以只用它解析文件，其餘維持現狀。
