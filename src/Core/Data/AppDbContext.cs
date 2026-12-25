using Microsoft.EntityFrameworkCore;

namespace LlmRag.Core.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    /// <summary>bge-m3 的向量維度。</summary>
    public const int EmbeddingDimensions = 1024;

    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentChunk> Chunks => Set<DocumentChunk>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<StoredMessage> Messages => Set<StoredMessage>();

    public DbSet<Clause> Clauses => Set<Clause>();
    public DbSet<ClauseFile> ClauseFiles => Set<ClauseFile>();
    public DbSet<AdviceRecord> AdviceRecords => Set<AdviceRecord>();
    public DbSet<AdviceDecision> AdviceDecisions => Set<AdviceDecision>();
    public DbSet<AdviceOriginal> AdviceOriginals => Set<AdviceOriginal>();
    public DbSet<DecisionOriginal> DecisionOriginals => Set<DecisionOriginal>();

    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<SystemEvent> SystemEvents => Set<SystemEvent>();
    public DbSet<ProtectionKey> ProtectionKeys => Set<ProtectionKey>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasPostgresExtension("vector");

        b.Entity<Document>(e =>
        {
            e.HasIndex(d => d.FileName).IsUnique();
            e.Property(d => d.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(d => d.FileName).HasMaxLength(260);
            e.Property(d => d.ContentHash).HasMaxLength(64);
            e.Property(d => d.PendingHash).HasMaxLength(64);
            e.HasIndex(d => new { d.ClauseId, d.EffectiveFrom }).IsUnique();
            e.HasOne(d => d.Clause).WithMany(c => c.Versions).HasForeignKey(d => d.ClauseId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<DocumentChunk>(e =>
        {
            e.Property(c => c.Embedding).HasColumnType($"vector({EmbeddingDimensions})");
            e.HasOne(c => c.Document).WithMany(d => d.Chunks).HasForeignKey(c => c.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(c => new { c.DocumentId, c.Index });
            // HNSW 索引讓向量搜尋在段落很多時仍然很快
            e.HasIndex(c => c.Embedding).HasMethod("hnsw").HasOperators("vector_cosine_ops");
        });

        b.Entity<Clause>(e =>
        {
            e.HasIndex(c => new { c.Line, c.Name }).IsUnique();
            e.Property(c => c.Line).HasMaxLength(80);
            e.Property(c => c.Name).HasMaxLength(80);
            e.Property(c => c.Kind).HasConversion<string>().HasMaxLength(20);
        });

        b.Entity<ClauseFile>(e =>
        {
            e.HasKey(f => f.DocumentId);
            e.HasOne(f => f.Document).WithOne().HasForeignKey<ClauseFile>(f => f.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.Property(f => f.FileName).HasMaxLength(260);
        });

        b.Entity<AdviceRecord>(e =>
        {
            e.HasIndex(a => a.CreatedAt);
            e.HasIndex(a => a.CaseNo);
            e.Property(a => a.Status).HasConversion<string>().HasMaxLength(16);
        });

        b.Entity<AdviceDecision>(e =>
        {
            e.Property(d => d.Kind).HasConversion<string>().HasMaxLength(16);
            e.HasOne(d => d.Advice).WithMany(a => a.Decisions).HasForeignKey(d => d.AdviceId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AdviceOriginal>(e =>
        {
            e.HasKey(o => o.AdviceId);
            e.HasOne(o => o.Advice).WithOne(a => a.Original).HasForeignKey<AdviceOriginal>(o => o.AdviceId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<DecisionOriginal>(e =>
        {
            e.HasKey(o => o.DecisionId);
            e.HasOne(o => o.Decision).WithOne(d => d.Original).HasForeignKey<DecisionOriginal>(o => o.DecisionId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AppUser>(e =>
        {
            e.HasIndex(u => u.Login).IsUnique();
            e.Property(u => u.Login).HasMaxLength(50);
            e.Property(u => u.DisplayName).HasMaxLength(50);
        });

        b.Entity<SystemEvent>(e => e.HasIndex(s => s.CreatedAt));

        b.Entity<Conversation>(e => e.HasIndex(c => new { c.OwnerId, c.CreatedAt }));

        b.Entity<StoredMessage>(e =>
        {
            e.HasOne(m => m.Conversation).WithMany(c => c.Messages).HasForeignKey(m => m.ConversationId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(m => new { m.ConversationId, m.CreatedAt });
        });
    }
}
