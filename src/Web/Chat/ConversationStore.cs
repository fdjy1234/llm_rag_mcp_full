using System.Text.RegularExpressions;
using LlmRag.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Web.Chat;

/// <summary>對話與訊息的存取。</summary>
public partial class ConversationStore(IDbContextFactory<AppDbContext> dbFactory)
{
    public const string DefaultTitle = "新對話";
    private const int MaxTitleLength = 30;

    public async Task<Guid> CreateAsync(Guid ownerId, string title = DefaultTitle)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var conversation = new Conversation { OwnerId = ownerId, Title = title };
        db.Conversations.Add(conversation);
        await db.SaveChangesAsync();
        return conversation.Id;
    }

    public async Task<bool> ExistsAsync(Guid id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Conversations.AnyAsync(c => c.Id == id);
    }

    public async Task<IReadOnlyList<Conversation>> ListAsync(Guid ownerId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Conversations.AsNoTracking().Where(c => c.OwnerId == ownerId)
            .OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<StoredMessage>> LoadAsync(Guid conversationId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Messages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .ToListAsync();
    }

    /// <summary>新增一則訊息。若這是對話的第一則使用者訊息且標題還是預設值，就用它的前 30 個字當標題。</summary>
    public async Task AddAsync(Guid conversationId, string role, string content, string? toolCallsJson = null, string? sourcesJson = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var conversation = await db.Conversations.FirstAsync(c => c.Id == conversationId);

        if (role == "user" && conversation.Title == DefaultTitle && !await db.Messages.AnyAsync(m => m.ConversationId == conversationId))
            conversation.Title = MakeTitle(content);

        db.Messages.Add(new StoredMessage
        {
            ConversationId = conversationId, Role = role, Content = content,
            ToolCallsJson = toolCallsJson, SourcesJson = sourcesJson,
        });
        await db.SaveChangesAsync();
    }

    public async Task RenameAsync(Guid id, string title)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Conversations.Where(c => c.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Title, string.IsNullOrWhiteSpace(title) ? DefaultTitle : title.Trim()));
    }

    public async Task DeleteAsync(Guid id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Conversations.Where(c => c.Id == id).ExecuteDeleteAsync();
    }

    private static string MakeTitle(string content)
    {
        var oneLine = Whitespace().Replace(content, " ").Trim();
        if (oneLine.Length <= MaxTitleLength) return oneLine.Length == 0 ? DefaultTitle : oneLine;
        var cut = char.IsHighSurrogate(oneLine[MaxTitleLength - 1]) ? MaxTitleLength - 1 : MaxTitleLength;
        return oneLine[..cut];
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
