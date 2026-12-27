using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace SplitBill.Api.Ops;

/// <summary>
/// 寫入操作的冪等紀錄（ops 資料表）。op_id 由客戶端產生：同 op_id 同內容回第一次的結果，不同內容回 409。
/// 用法：FindOp → 有就 ReplayOrConflict；沒有就開交易、驗證、TryInsert，回 false（同時有人先寫了）就回滾再 FindOp。
/// </summary>
public static class OpLog
{
    private const string ReplayHeader = "Idempotent-Replayed";

    public sealed record Entry(string PayloadHash, int ResultStatus, string Result);

    public static string Hash(string payload) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    public static Task<Entry?> FindOp(NpgsqlConnection conn, Guid opId) =>
        conn.QuerySingleOrDefaultAsync<Entry>(
            """
            SELECT payload_hash AS PayloadHash, result_status AS ResultStatus, result::text AS Result
            FROM ops WHERE op_id = @opId
            """,
            new { opId });

    /// <summary>寫入一筆 op。回傳 false：同 op_id 的另一個請求先寫進去了（ON CONFLICT 會等對方交易結束才回來）。</summary>
    public static async Task<bool> TryInsert(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid opId, Guid groupId, string opType, int schemaVersion, string payload, string resultJson, Guid personId, int resultStatus = 201) =>
        await conn.ExecuteScalarAsync<long?>(
            """
            INSERT INTO ops (op_id, group_id, op_type, schema_version, payload, payload_hash, result_status, result, person_id)
            VALUES (@opId, @groupId, @opType, @schemaVersion, CAST(@payload AS jsonb), @payloadHash, @resultStatus, CAST(@resultJson AS json), @personId)
            ON CONFLICT (op_id) DO NOTHING
            RETURNING seq
            """,
            new { opId, groupId, opType, schemaVersion, payload, payloadHash = Hash(payload), resultJson, personId, resultStatus }, tx) is not null;

    /// <summary>
    /// 只留紀錄的 op：成員變動、建立群組。這些操作本來就可以安全重送，沒有客戶端的 op_id，由這裡產生。
    /// 要和資料的變動在同一個交易裡；沒有真的改變（例如已經離開又按一次）就不要記。
    /// </summary>
    public static Task Record(NpgsqlConnection conn, NpgsqlTransaction tx, Guid groupId, string opType, Guid personId, object result, object? payload = null)
    {
        var resultJson = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
        return TryInsert(conn, tx, Guid.CreateVersion7(), groupId, opType, schemaVersion: 1,
            payload is null ? resultJson : JsonSerializer.Serialize(payload, JsonSerializerOptions.Web), resultJson, personId, 200);
    }

    public static IResult ReplayOrConflict(Entry existing, string payloadHash, HttpContext http)
    {
        if (existing.PayloadHash != payloadHash)
            return Results.Problem(
                statusCode: 409,
                title: "opId 已被使用",
                detail: "這個 opId 先前送過不同的內容。重送請保持內容相同；新的操作請產生新的 opId。");

        http.Response.Headers[ReplayHeader] = "true";
        return Results.Text(existing.Result, "application/json; charset=utf-8", Encoding.UTF8, existing.ResultStatus);
    }

    // PostgreSQL timestamptz 只到微秒，.NET 到 100 奈秒。先截掉，回應和資料庫才會一致。
    public static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value)
    {
        var utcTicks = value.UtcTicks;
        return new DateTimeOffset(utcTicks - utcTicks % 10, TimeSpan.Zero);
    }
}
