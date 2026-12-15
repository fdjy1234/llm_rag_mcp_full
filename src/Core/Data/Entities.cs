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
