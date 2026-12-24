namespace LlmRag.Core.Rag;

/// <summary>切出來的一段文字；Page 是它在原始檔案的起始頁（沒有頁的格式為 null）。</summary>
public record TextChunk(string Text, int? Page = null);
