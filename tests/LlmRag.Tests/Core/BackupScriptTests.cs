using LlmRag.Core.Data;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace LlmRag.Tests.Core;

/// <summary>在真正的資料庫容器裡執行 deploy/backup.sh。</summary>
public class BackupScriptTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("pgvector/pgvector:pg17").WithDatabase("llmrag").Build();
    private TestDbFactory _factory = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "deploy", "backup.sh"))) dir = dir.Parent;
        await _container.CopyAsync(await File.ReadAllBytesAsync(Path.Combine(dir.FullName, "deploy", "backup.sh")), "/backup.sh");
        await ShellAsync("mkdir /backups");

        var cs = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Pooling = false }.ConnectionString;
        _factory = new TestDbFactory(new DbContextOptionsBuilder<AppDbContext>().UseLlmRagPostgres(cs).Options);
        await using var db = _factory.CreateDbContext();
        await DatabaseMigrator.MigrateAsync(db);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    private async Task<(bool Ok, string Output)> ShellAsync(string command)
    {
        var r = await _container.ExecAsync(["bash", "-c", $"export PGHOST=localhost PGUSER=postgres PGPASSWORD=postgres PGDATABASE=llmrag; {command}"]);
        return (r.ExitCode == 0, r.Stdout + r.Stderr);
    }

    private Task<(bool Ok, string Output)> RunAsync(string arguments) => ShellAsync($"bash /backup.sh {arguments}");

    private async Task<string> BackupAsync()
    {
        var (ok, output) = await RunAsync("now");
        Assert.True(ok, output);
        return (await ShellAsync("cd /backups && ls *.dump | tail -1")).Output.Trim();
    }

    private async Task AddAdviceAsync(string caseNo)
    {
        await using var db = _factory.CreateDbContext();
        db.AdviceRecords.Add(new AdviceRecord { CaseNo = caseNo, Conclusion = "建議賠付", Decisions = [new AdviceDecision { Actor = "王承辦", Reason = "可" }] });
        await db.SaveChangesAsync();
    }

    private async Task<List<string>> CasesAsync()
    {
        await using var db = _factory.CreateDbContext();
        return await db.AdviceRecords.OrderBy(a => a.CaseNo).Select(a => a.CaseNo).ToListAsync();
    }

    [Fact]
    public async Task Restore_BringsBackDataAndProtection_AndKeepsTheReplacedDatabase()
    {
        await AddAdviceAsync("C1");
        var file = await BackupAsync();
        await AddAdviceAsync("C2");

        var (ok, output) = await RunAsync($"restore {file}");

        Assert.True(ok, output);
        Assert.Contains("還原前 2 筆，還原後 1 筆", output);
        Assert.Equal(["C1"], await CasesAsync());
        await using (var db = _factory.CreateDbContext())
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => db.AdviceRecords.ExecuteDeleteAsync());
            Assert.Contains("不可修改或刪除", ex.MessageText);
            await DatabaseMigrator.MigrateAsync(db);   // 還原後程式能正常啟動
        }
        var kept = (await ShellAsync("psql -Atc \"SELECT datname FROM pg_database WHERE datname LIKE 'llmrag\\_%'\"")).Output.Trim();
        Assert.StartsWith("llmrag_before_", kept);   // 只剩保留的那一個，暫時的已經清掉
        Assert.Equal("2", (await ShellAsync($"psql -d {kept} -Atc 'SELECT count(*) FROM \"AdviceRecords\"'")).Output.Trim());
    }

    /// <summary>換一台機器時，網站的資料庫帳號還不存在；還原後由 migrate 重新設定。</summary>
    [Fact]
    public async Task Restore_WorksWithoutTheAppAccount_AndPermissionsCanBeSetAgain()
    {
        await using (var db = _factory.CreateDbContext()) await DatabaseRoles.GrantAsync(db, "site", "pw");
        await AddAdviceAsync("C1");
        var file = await BackupAsync();
        var dropped = await ShellAsync("psql -v ON_ERROR_STOP=1 -c 'DROP OWNED BY site' -c 'DROP ROLE site'");
        Assert.True(dropped.Ok, dropped.Output);

        var (ok, output) = await RunAsync($"restore {file}");

        Assert.True(ok, output);
        await using (var db = _factory.CreateDbContext()) await DatabaseRoles.GrantAsync(db, "site", "pw");
        const string asSite = "PGUSER=site PGPASSWORD=pw psql -h localhost -At";
        Assert.Equal("1", (await ShellAsync($"{asSite} -c 'SELECT count(*) FROM \"AdviceRecords\"'")).Output.Trim());
        Assert.Contains("permission denied", (await ShellAsync($"{asSite} -c 'DELETE FROM \"AdviceRecords\"'")).Output);
    }

    [Fact]
    public async Task Restore_IsRefused_WhileInUseOrWhenTheFileIsDamaged()
    {
        await AddAdviceAsync("C1");
        var file = await BackupAsync();
        await AddAdviceAsync("C2");

        await using (var db = _factory.CreateDbContext())
        {
            await db.Database.OpenConnectionAsync();
            var busy = await RunAsync($"restore {file}");
            Assert.False(busy.Ok);
            Assert.Contains("docker compose stop web", busy.Output);
        }

        await ShellAsync($"printf x | dd of=/backups/{file} bs=1 seek=2000 conv=notrunc");
        var damaged = await RunAsync($"restore {file}");
        Assert.False(damaged.Ok);
        Assert.Contains("損壞或被改過", damaged.Output);

        await ShellAsync($"rm /backups/{file}.info; truncate -s 5000 /backups/{file}");   // 沒有雜湊可比時，靠試還原擋下
        Assert.False((await RunAsync($"restore {file}")).Ok);
        Assert.False((await RunAsync("restore ../etc/x.dump")).Ok);

        Assert.Equal(["C1", "C2"], await CasesAsync());
    }

    [Fact]
    public async Task Verify_ChecksCounts_WithoutTouchingCurrentData()
    {
        await AddAdviceAsync("C1");
        var file = await BackupAsync();
        await AddAdviceAsync("C2");

        var good = await RunAsync($"verify {file}");
        Assert.True(good.Ok, good.Output);
        Assert.Contains("AdviceRecords=1", good.Output);

        await ShellAsync($"sed -i 's/AdviceRecords=1/AdviceRecords=9/' /backups/{file}.info");
        var bad = await RunAsync($"verify {file}");
        Assert.False(bad.Ok);
        Assert.Contains("筆數不符", bad.Output);
        Assert.Equal(["C1", "C2"], await CasesAsync());
    }

    [Fact]
    public async Task Backup_Fails_WhenProtectionWasTurnedOff_AndKeepsOldBackups()
    {
        await ShellAsync("touch /backups/llmrag-20200101-020000.dump /backups/llmrag-20200101-020000.dump.info /backups/other.dump");
        await ShellAsync("psql -c 'ALTER TABLE \"AdviceRecords\" DISABLE TRIGGER advice_records_append_only'");

        var (ok, output) = await RunAsync("now");

        Assert.False(ok);
        Assert.Contains("AdviceRecords 缺少", output);
        Assert.Contains("llmrag-20200101-020000.dump", (await ShellAsync("ls /backups")).Output);

        await ShellAsync("psql -c 'ALTER TABLE \"AdviceRecords\" ENABLE TRIGGER advice_records_append_only'");
        Assert.False((await RunAsync("healthy")).Ok);
        await BackupAsync();
        Assert.True((await RunAsync("healthy")).Ok);
        var files = (await ShellAsync("ls -A /backups")).Output;
        Assert.DoesNotContain("20200101", files);   // 有了新的備份才清掉過期的
        Assert.Contains("other.dump", files);
        Assert.DoesNotContain(".partial", files);
    }

    [Fact]
    public async Task Daily_CatchesUpAMissedBackup_Once()
    {
        await AddAdviceAsync("C1");

        var (_, output) = await ShellAsync("BACKUP_TIME=00:00 timeout 15 bash /backup.sh daily");

        Assert.Contains("備份完成並已試還原", output);
        Assert.Equal("1", (await ShellAsync("ls /backups/*.dump | wc -l")).Output.Trim());
    }
}
