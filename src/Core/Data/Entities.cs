using Pgvector;

namespace LlmRag.Core.Data;

public enum DocumentStatus { Processing, Ready, Failed }

/// <summary>使用者上傳的一份文件（保留原文，方便檢視與重新處理）。</summary>
public class Document
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string FileName { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string Content { get; set; } = "";
    public DocumentStatus Status { get; set; } = DocumentStatus.Processing;
    public string? Error { get; set; }
    public int ChunkCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>等待處理的新內容；處理完成才取代 Content。存在資料庫裡，所以重新啟動後可以接著做。null 代表沒有待處理的工作。</summary>
    public string? PendingContent { get; set; }
    public string? PendingHash { get; set; }

    /// <summary>目前這次處理的進度（段數）。</summary>
    public int ProcessedChunks { get; set; }
    public int TotalChunks { get; set; }

    /// <summary>還有內容等待處理。已就緒的文件更新時也會是 true，但舊版仍可搜尋。</summary>
    public bool IsProcessing => PendingHash is not null || Status == DocumentStatus.Processing;

    public List<DocumentChunk> Chunks { get; set; } = [];
}

/// <summary>文件切出來的一段文字與它的向量。</summary>
public class DocumentChunk
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DocumentId { get; set; }
    public Document Document { get; set; } = null!;
    public int Index { get; set; }
    public string Text { get; set; } = "";
    /// <summary>在原始檔案的第幾頁（從 1 開始）；沒有頁的格式為 null。</summary>
    public int? Page { get; set; }
    public Vector Embedding { get; set; } = null!;
}

public class Conversation
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Title { get; set; } = "新對話";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<StoredMessage> Messages { get; set; } = [];
}

public class StoredMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ConversationId { get; set; }
    public Conversation Conversation { get; set; } = null!;
    /// <summary>"user" 或 "assistant"。</summary>
    public string Role { get; set; } = "user";
    public string Content { get; set; } = "";
    public string? ToolCallsJson { get; set; }
    public string? SourcesJson { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
