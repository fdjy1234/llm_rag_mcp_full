using LlmRag.Tests.Support;
using Npgsql;

namespace LlmRag.Tests.Support;

[Collection("postgres")]
public class PostgresFixtureTests(PostgresFixture pg)
{
    [Fact]
    public async Task Fixture_StartsPostgres()
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT 1", conn);

        Assert.Equal(1, await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Fixture_CanCreateVectorExtension()
    {
        await using var conn = new NpgsqlConnection(await pg.NewDatabaseAsync());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector", conn);

        await cmd.ExecuteNonQueryAsync();
    }
}
