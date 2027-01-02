using System.Runtime.CompilerServices;
using Npgsql;

namespace SplitBill.Api.Tests;

/// <summary>
/// 每個測試類別用一個全新的資料庫（照 db/init 建表），跑完就刪，不碰真的帳。
/// 預設連 docker compose 的資料庫；連不到時跳過。別的位置用 SPLITBILL_TEST_DB 指定。
/// </summary>
public sealed class TestDatabase : IAsyncLifetime
{
    private static readonly string Server = Environment.GetEnvironmentVariable("SPLITBILL_TEST_DB")
        ?? "Host=127.0.0.1;Port=5433;Username=splitbill;Password=splitbill_dev;Timeout=3";

    private readonly string _name = $"splitbill_test_{Guid.NewGuid():N}";
    private NpgsqlDataSource? _db;

    public NpgsqlDataSource Db
    {
        get
        {
            Assert.SkipWhen(_db is null, "連不到資料庫（docker compose up -d db）");
            return _db!;
        }
    }

    public async ValueTask InitializeAsync()
    {
        try
        {
            await OnServer($"CREATE DATABASE {_name}");
        }
        catch (NpgsqlException ex) when (ex is not PostgresException)
        {
            return;
        }
        _db = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Server) { Database = _name });
        foreach (var file in Directory.GetFiles(InitScripts(), "*.sql").Order(StringComparer.Ordinal))
        {
            await using var command = _db.CreateCommand(await File.ReadAllTextAsync(file));
            await command.ExecuteNonQueryAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is null) return;
        await _db.DisposeAsync();
        await OnServer($"DROP DATABASE {_name} WITH (FORCE)");
    }

    private static async Task OnServer(string sql)
    {
        await using var server = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Server) { Database = "postgres", Pooling = false });
        await using var command = server.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static string InitScripts([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "db", "init");
}
