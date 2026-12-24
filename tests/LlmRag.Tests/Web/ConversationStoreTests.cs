using LlmRag.Core.Data;
using LlmRag.Tests.Support;
using LlmRag.Web.Chat;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Tests.Web;

[Collection("postgres")]
public class ConversationStoreTests(PostgresFixture pg)
{
    private static readonly Guid Owner = Guid.NewGuid();

    private async Task<(ConversationStore Store, TestDbFactory Factory)> CreateAsync()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        return (new ConversationStore(factory), factory);
    }

    [Fact]
    public async Task Create_UsesDefaultTitle()
    {
        var (store, _) = await CreateAsync();

        var id = await store.CreateAsync(Owner);

        Assert.Equal(ConversationStore.DefaultTitle, (await store.ListAsync(Owner)).Single(c => c.Id == id).Title);
    }

    [Fact]
    public async Task Store_FirstMessageSetsTitle_TrimmedTo30Chars_SingleLine()
    {
        var (store, _) = await CreateAsync();
        var id = await store.CreateAsync(Owner);

        await store.AddAsync(id, "user", "星河咖啡的\n退貨期限是幾天？" + new string('長', 50));

        var title = (await store.ListAsync(Owner)).Single().Title;
        Assert.Equal(30, title.Length);
        Assert.DoesNotContain('\n', title);
        Assert.StartsWith("星河咖啡的 退貨期限是幾天？", title);
    }

    [Fact]
    public async Task Store_SecondMessage_DoesNotChangeTitle()
    {
        var (store, _) = await CreateAsync();
        var id = await store.CreateAsync(Owner);
        await store.AddAsync(id, "user", "第一個問題");

        await store.AddAsync(id, "assistant", "回答");
        await store.AddAsync(id, "user", "第二個問題");

        Assert.Equal("第一個問題", (await store.ListAsync(Owner)).Single().Title);
    }

    [Fact]
    public async Task Store_RenamedTitle_IsNotOverwrittenByFirstMessage()
    {
        var (store, _) = await CreateAsync();
        var id = await store.CreateAsync(Owner);
        await store.RenameAsync(id, "我的標題");

        await store.AddAsync(id, "user", "問題");

        Assert.Equal("我的標題", (await store.ListAsync(Owner)).Single().Title);
    }

    [Fact]
    public async Task Store_Load_ReturnsMessagesInOrder_WithJsonFields()
    {
        var (store, _) = await CreateAsync();
        var id = await store.CreateAsync(Owner);
        await store.AddAsync(id, "user", "q");
        await store.AddAsync(id, "assistant", "a", toolCallsJson: "[1]", sourcesJson: "[2]");

        var messages = await store.LoadAsync(id);

        Assert.Equal(["user", "assistant"], messages.Select(m => m.Role));
        Assert.Equal("[1]", messages[1].ToolCallsJson);
        Assert.Equal("[2]", messages[1].SourcesJson);
    }

    [Fact]
    public async Task Store_LoadUnknown_ReturnsEmpty_AndExistsIsFalse()
    {
        var (store, _) = await CreateAsync();

        Assert.Empty(await store.LoadAsync(Guid.NewGuid()));
        Assert.False(await store.ExistsAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Store_List_NewestFirst()
    {
        var (store, _) = await CreateAsync();
        var first = await store.CreateAsync(Owner);
        await Task.Delay(20);
        var second = await store.CreateAsync(Owner);

        Assert.Equal([second, first], (await store.ListAsync(Owner)).Select(c => c.Id));
    }

    [Fact]
    public async Task Store_DeleteConversation_CascadesMessages()
    {
        var (store, factory) = await CreateAsync();
        var id = await store.CreateAsync(Owner);
        await store.AddAsync(id, "user", "q");

        await store.DeleteAsync(id);

        await using var db = factory.CreateDbContext();
        Assert.Equal(0, await db.Conversations.CountAsync());
        Assert.Equal(0, await db.Messages.CountAsync());
    }
}
