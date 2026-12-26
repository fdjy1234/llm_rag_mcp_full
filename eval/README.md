# RAG 評估

用固定的文件與標準問答，量測搜尋與回答的品質。調整切段、搜尋、提示詞或換模型前後各跑一次，就知道是變好還是變差。

## 執行

需要 Docker（起一個用完即丟的資料庫，**不會碰到你的知識庫**）與 Ollama。

```powershell
# 只評估檢索：全部題目，約半分鐘
dotnet run --project eval/LlmRag.Eval

# 另外抽 12 題評估回答（各題型平均取題；qwen3:30b-a3b 實測多半每題 30–50 秒，偶爾會到數分鐘）
dotnet run --project eval/LlmRag.Eval -- --answers 12

# 只重問指定的題目
dotnet run --project eval/LlmRag.Eval -- --ids q06,q12
```

結果寫到 `eval/results/`（不進版控）：`retrieval.md`、`answers.md`，以及含完整回答的 `answers.json`。
換模型用環境變數 `Ollama__ChatModel`、`Ollama__EmbeddingModel`。

## 換模型前後的比較（案件建議）

`advice-cases.json` 有 20 件虛構的核保理賠案件，走產品真正的流程（同樣的條款選版、檢索、提示詞與檢查）。

```powershell
# 目前的模型
dotnet run --project eval/LlmRag.Eval -- --advice --out eval/results/old

# 新模型：設定和正式環境相同（見主 README「更換聊天模型」）；公司內部的 vLLM 用 "vllm"
$env:Llm__Provider="openai"; $env:Llm__Url="https://…/v1"; $env:Llm__Model="…"; $env:Llm__ApiKey="…"
dotnet run --project eval/LlmRag.Eval -- --advice --out eval/results/new

# 比較
dotnet run --project eval/LlmRag.Eval -- --compare eval/results/old/advice.json eval/results/new/advice.json
```

| 指標 | 意思 |
|---|---|
| 結論可接受 | 結論在這件案件允許的範圍內 |
| 引用到關鍵條文 | 理由真的引用了決定結論的那一條，不只是結論碰巧正確。把所有條文都列上的模型也會通過，請一併看 `advice.json` 的理由 |
| 提到必要事實 | 例如自負額、缺少的文件 |
| 嚴重錯誤 | 會造成實際損害的結論，例如不該賠卻建議賠付、應送總公司卻建議承保 |

**建議的更換標準**：沒有「新模型才有的嚴重錯誤」，而且三項都通過的比例不低於舊模型。模型輸出有隨機性，新舊各跑兩次以上再決定。
題庫是虛構的，**上線前請核保理賠人員加入真實案例，並先去識別化**：本專案是公開的，含真實案件的題庫不要提交進版本庫。

## 指標


| 指標 | 意思 |
|---|---|
| Hit@k | 前 k 段是否含有回答所需的**全部**依據。模型實際只看得到前 4 段，所以 Hit@4 最重要 |
| MRR | 第一個依據名次的倒數平均，越接近 1 代表排得越前面 |
| 答案正確 | 回答含有題目要求的每一項事實 |
| 引用來源含有依據段落 | 介面上列出的來源真的包含答案 |
| 沒有答案時說不知道 | 文件裡沒有的問題，不能編造 |

評分用固定規則，不用另一個模型當評審，所以同樣的輸出一定得到同樣的分數；代價是換了意想不到的說法可能誤判，請對照 `answers.json`。
檢索評估幾乎可重現，只有同分段落的先後會讓名次略有浮動（MRR 約 0.01）；回答有隨機性，題數少時差一兩題不代表真的有差別。

## 題庫

- `corpus/`：9 份虛構文件，刻意放入容易混淆的內容（例如另一家店的退貨政策、相近的錯誤代碼）。
- `questions.json`：69 題（61 題有答案）。`q` 開頭是調整時參考的題目；`v` 開頭是驗證題，**調參數時不要看它的結果**，最後才用來確認進步不是硬湊出來的。
  `evidence` 是答案所在的檔案與原文，`answer` 是回答必須包含的事實（正規表示式，`|` 分隔可接受的寫法）。
- `baseline.md`：各次調整前後的分數。
- 題型：`fact` 用字接近原文、`paraphrase` 換句話說、`exact` 代碼與型號、`confusable` 有相似干擾、`multi` 需要兩段、`unanswerable` 文件裡沒有答案。

加題目後執行 `dotnet test --filter DatasetTests`，它會檢查每個依據都真的存在於某個切段。

**限制**：語料只有 65 段，又是虛構文件，分數會比真實使用樂觀。要得到可靠的結論，請把你自己的文件與真實問題加進來。
