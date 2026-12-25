using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using SplitBill.Api.Identity;
using SplitBill.Api.Ops;

namespace SplitBill.Api.Inbox;

public record PhoneKeyRequest(string? Name);
/// <param name="Token">只在建立時給這一次，之後查不到</param>
/// <param name="InboxUrl">手機要送到的網址（設定 PublicUrl 的對外網址；沒設定時是 localhost，手機連不到）</param>
public record NewPhoneKeyResponse(Guid Id, string Name, string Token, string InboxUrl);
/// <param name="LastResult">added：新增了一筆；duplicate：同一則送過了；ignored：不是付款完成的通知；test：測試</param>
public record PhoneKeyResponse(Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, string? LastResult);

/// <param name="RawText">通知原文，店名或金額沒抓到時給使用者看</param>
public record InboxItemResponse(Guid Id, string? Merchant, long? Amount, DateTimeOffset OccurredAt, string? RawText);
/// <param name="Status">added / duplicate / ignored / test</param>
public record ReceiveResponse(string Status);

/// <summary>待確認：手機送進來的付款，本人按過才會變成費用（記帳時在 POST /groups/{id}/expenses 帶 inboxItemId）。</summary>
public static class InboxEndpoints
{
    private const int MaxBodyBytes = 8 * 1024;
    private const int MaxKeys = 10;
    private const int MaxPending = 500;
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(10);

    public static IEndpointRouteBuilder MapInboxEndpoints(this IEndpointRouteBuilder app)
    {
        // 手機沒有 cookie，用自己的金鑰，所以不經過 AccessMiddleware 的檢查
        app.MapPost("/inbox", Receive).WithTags("Inbox").WithName("ReceiveNotification").AllowAnonymous()
            .Accepts<string>("text/plain", "application/json").Produces<ReceiveResponse>();

        var me = app.MapGroup("/me").WithTags("Inbox");
        me.MapGet("/inbox", ListPending).WithName("ListInbox");
        me.MapPost("/inbox/{itemId:guid}/skip", Skip).WithName("SkipInboxItem");
        me.MapPost("/inbox/{itemId:guid}/reopen", Reopen).WithName("ReopenInboxItem");
        me.MapGet("/phone-keys", ListKeys).WithName("ListPhoneKeys");
        me.MapPost("/phone-keys", CreateKey).WithName("CreatePhoneKey");
        me.MapPut("/phone-keys/{keyId:guid}", RenameKey).WithName("RenamePhoneKey");
        me.MapDelete("/phone-keys/{keyId:guid}", DeleteKey).WithName("DeletePhoneKey");
        return app;
    }

    /// <summary>
    /// 手機送來一則通知。Authorization: Bearer 金鑰。內容有兩種：
    ///   * 純文字（標題和內文）：Android 的 MacroDroid 把通知原樣塞進去，裡面有引號或換行，組不出合法的 JSON。
    ///   * JSON { "title", "text" }：iPhone 的捷徑會自己跳脫，用欄位填比較好設定。
    /// at：通知的時間（毫秒），沒帶或不合理就用現在。重送時帶同一個 at 就不會變成兩筆。
    /// 不是付款完成的通知不會存下來。
    /// </summary>
    private static async Task<IResult> Receive(string? at, HttpContext http, NpgsqlDataSource db)
    {
        const string scheme = "Bearer ";
        var header = http.Request.Headers.Authorization.ToString();
        var token = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";

        await using var conn = await db.OpenConnectionAsync();
        var key = await conn.QuerySingleOrDefaultAsync<KeyOwner>(
            "SELECT id, person_id AS PersonId FROM phone_keys WHERE token_hash = @hash", new { hash = Sessions.Hash(token) });
        if (key is null)
            return Results.Problem(statusCode: 401, title: "手機金鑰不正確，或已經被刪除");

        if (await ReadText(http.Request) is not { } body)
            return Results.Problem(statusCode: 413, title: "通知內容太長");
        if (http.Request.HasJsonContentType())
        {
            if (TextFromJson(body) is not { } fromJson)
                return Results.Problem(statusCode: 400, title: "JSON 格式不正確，要像 { \"title\": \"…\", \"text\": \"…\" }");
            body = fromJson;
        }
        var text = PaymentNotice.Clean(body);
        var notice = PaymentNotice.Parse(text);

        await using var tx = await conn.BeginTransactionAsync();
        // 鎖住金鑰再確認一次是誰的：手機可能正好在換身分（LoginLinks.MovePhones）
        key = await conn.QuerySingleOrDefaultAsync<KeyOwner>(
            "SELECT id, person_id AS PersonId FROM phone_keys WHERE id = @Id FOR NO KEY UPDATE", new { key.Id }, tx);
        if (key is null)
            return Results.Problem(statusCode: 401, title: "手機金鑰不正確，或已經被刪除");
        // 同一個人的通知排隊處理，兩則同時到才擋得住重複
        await conn.ExecuteAsync("SELECT 1 FROM people WHERE id = @PersonId FOR NO KEY UPDATE", new { key.PersonId }, tx);
        var status = PaymentNotice.IsTest(text) ? "test" : "ignored";
        if (notice is not null)
        {
            var occurredAt = OccurredAt(at, DateTimeOffset.UtcNow).UtcDateTime;
            var dedupeKey = OpLog.Hash(notice is { Merchant: null, Amount: null } ? text : $"{notice.Merchant}\n{notice.Amount}");
            // 處理過的也要比對：記完帳之後手機才重送，不能又跑出一筆
            var isDuplicate = await conn.ExecuteScalarAsync<bool>(
                """
                SELECT EXISTS (SELECT 1 FROM inbox_items WHERE person_id = @PersonId AND dedupe_key = @dedupeKey
                               AND occurred_at BETWEEN @occurredAt - @DuplicateWindow AND @occurredAt + @DuplicateWindow)
                """,
                new { key.PersonId, dedupeKey, occurredAt, DuplicateWindow }, tx);
            if (!isDuplicate)
            {
                if (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM inbox_items WHERE person_id = @PersonId AND status = 'pending'", new { key.PersonId }, tx) >= MaxPending)
                    return Results.Problem(statusCode: 429, title: $"待確認已經有 {MaxPending} 筆，請先處理");
                await conn.ExecuteAsync(
                    """
                    INSERT INTO inbox_items (id, person_id, merchant, amount, occurred_at, raw_text, dedupe_key)
                    VALUES (@id, @PersonId, @Merchant, @Amount, @occurredAt, @text, @dedupeKey)
                    """,
                    new { id = Guid.CreateVersion7(), key.PersonId, notice.Merchant, notice.Amount, occurredAt, text, dedupeKey }, tx);
            }
            status = isDuplicate ? "duplicate" : "added";
        }
        await conn.ExecuteAsync("UPDATE phone_keys SET last_used_at = now(), last_result = @status WHERE id = @Id", new { key.Id, status }, tx);
        await tx.CommitAsync();
        return Results.Ok(new ReceiveResponse(status));
    }

    /// <summary>手機給的時間（毫秒）。沒給、看不懂、在未來或超過 7 天前，都當作現在。</summary>
    public static DateTimeOffset OccurredAt(string? at, DateTimeOffset now)
    {
        var time = now;
        if (long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) && ms <= now.AddMinutes(5).ToUnixTimeMilliseconds()
            && ms >= now.AddDays(-7).ToUnixTimeMilliseconds())
            time = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return OpLog.TruncateToMicroseconds(time);
    }

    /// <summary>標題和內文接起來。欄位沒填（捷徑的變數是空的）沒關係；不是 JSON 物件回 null。</summary>
    public static string? TextFromJson(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            return string.Join('\n', new[] { "title", "text" }
                .Select(name => json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "")
                .Where(value => value != ""));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)   // 後者：字串裡有不成對的 \uD800
        {
            return null;
        }
    }

    private static async Task<string?> ReadText(HttpRequest request)
    {
        var buffer = new byte[MaxBodyBytes + 1];
        var length = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, request.HttpContext.RequestAborted);
        return length > MaxBodyBytes ? null : Encoding.UTF8.GetString(buffer, 0, length);
    }

    /// <summary>自己還沒處理的，新到舊。</summary>
    private static async Task<IResult> ListPending(HttpContext http, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        var rows = await conn.QueryAsync<ItemRow>(
            """
            SELECT id, merchant, amount, occurred_at AS OccurredAt, raw_text AS RawText
            FROM inbox_items WHERE person_id = @PersonId AND status = 'pending'
            ORDER BY occurred_at DESC, id DESC
            """,
            new { http.GetPerson().PersonId });
        return Results.Ok(rows.Select(r => new InboxItemResponse(r.Id, r.Merchant, r.Amount, r.OccurredAt, r.RawText)));
    }

    /// <summary>不用分帳。已經略過的再按一次也是成功。</summary>
    private static Task<IResult> Skip(Guid itemId, HttpContext http, NpgsqlDataSource db) => SetStatus(itemId, http, db,
        "UPDATE inbox_items SET status = 'skipped', raw_text = NULL WHERE id = @itemId AND person_id = @PersonId AND status IN ('pending', 'skipped')");

    /// <summary>放回待確認：剛剛按了略過，或記成的費用已經刪掉。</summary>
    private static Task<IResult> Reopen(Guid itemId, HttpContext http, NpgsqlDataSource db) => SetStatus(itemId, http, db,
        """
        UPDATE inbox_items i SET status = 'pending', expense_id = NULL
        WHERE i.id = @itemId AND i.person_id = @PersonId
          AND (i.status <> 'recorded' OR EXISTS (SELECT 1 FROM expenses e WHERE e.id = i.expense_id AND e.deleted_at IS NOT NULL))
        """);

    private static async Task<IResult> SetStatus(Guid itemId, HttpContext http, NpgsqlDataSource db, string update)
    {
        await using var conn = await db.OpenConnectionAsync();
        var args = new { itemId, http.GetPerson().PersonId };
        if (await conn.ExecuteAsync(update, args) == 1) return Results.NoContent();
        return await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM inbox_items WHERE id = @itemId AND person_id = @PersonId)", args)
            ? Results.Problem(statusCode: 409, title: AlreadyRecorded)
            : Results.Problem(statusCode: 404, title: "找不到這筆待確認");
    }

    public const string AlreadyRecorded = "這筆待確認已經記過帳了";

    /// <summary>
    /// 記成費用，和寫入費用在同一個交易。回傳 false：不是自己的，或已經處理過了（呼叫的人要回滾）。
    /// 兩台裝置同時記同一筆時，UPDATE 會等對方的交易結束，只有一個會成功。
    /// </summary>
    public static async Task<bool> MarkRecorded(NpgsqlConnection conn, NpgsqlTransaction tx, Guid itemId, Guid personId, Guid expenseId) =>
        await conn.ExecuteAsync(
            """
            UPDATE inbox_items SET status = 'recorded', expense_id = @expenseId, raw_text = NULL
            WHERE id = @itemId AND person_id = @personId AND status = 'pending'
            """,
            new { itemId, personId, expenseId }, tx) == 1;

    // ---------- 手機金鑰 ----------

    private static async Task<IResult> ListKeys(HttpContext http, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        var rows = await conn.QueryAsync<KeyRow>(
            """
            SELECT id, name, created_at AS CreatedAt, last_used_at AS LastUsedAt, last_result AS LastResult
            FROM phone_keys WHERE person_id = @PersonId ORDER BY created_at
            """,
            new { http.GetPerson().PersonId });
        return Results.Ok(rows.Select(r => new PhoneKeyResponse(r.Id, r.Name, r.CreatedAt, r.LastUsedAt, r.LastResult)));
    }

    private static async Task<IResult> CreateKey(PhoneKeyRequest request, HttpContext http, NpgsqlDataSource db, IConfiguration config)
    {
        if (KeyName(request) is not { } name) return InvalidKeyName();
        var personId = http.GetPerson().PersonId;
        var key = new NewPhoneKeyResponse(Guid.CreateVersion7(), name, Sessions.NewToken(),
            $"{(config["PublicUrl"] ?? "http://localhost:8090").TrimEnd('/')}/inbox");

        await using var conn = await db.OpenConnectionAsync();
        var added = await conn.ExecuteAsync(
            """
            INSERT INTO phone_keys (id, person_id, name, token_hash)
            SELECT @Id, @personId, @Name, @hash WHERE (SELECT COUNT(*) FROM phone_keys WHERE person_id = @personId) < @MaxKeys
            """,
            new { key.Id, personId, key.Name, hash = Sessions.Hash(key.Token), MaxKeys });
        return added == 1 ? Results.Ok(key) : Results.Problem(statusCode: 409, title: $"最多 {MaxKeys} 支手機，請先刪掉不用的");
    }

    /// <summary>只改名稱，金鑰不變，手機不用重新設定。</summary>
    private static async Task<IResult> RenameKey(Guid keyId, PhoneKeyRequest request, HttpContext http, NpgsqlDataSource db)
    {
        if (KeyName(request) is not { } name) return InvalidKeyName();
        await using var conn = await db.OpenConnectionAsync();
        return await conn.ExecuteAsync("UPDATE phone_keys SET name = @name WHERE id = @keyId AND person_id = @PersonId", new { name, keyId, http.GetPerson().PersonId }) == 1
            ? Results.NoContent()
            : KeyNotFound();
    }

    private static string? KeyName(PhoneKeyRequest request) => request.Name?.Trim() is { Length: > 0 and <= 50 } name ? name : null;
    private static IResult InvalidKeyName() =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["請填 1–50 字的名稱，例如「我的手機」"] });
    private static IResult KeyNotFound() => Results.Problem(statusCode: 404, title: "找不到這支手機");

    /// <summary>作廢金鑰。那支手機已經送進來的待確認會留著。</summary>
    private static async Task<IResult> DeleteKey(Guid keyId, HttpContext http, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        return await conn.ExecuteAsync("DELETE FROM phone_keys WHERE id = @keyId AND person_id = @PersonId", new { keyId, http.GetPerson().PersonId }) == 1
            ? Results.NoContent()
            : KeyNotFound();
    }

    private sealed record KeyOwner(Guid Id, Guid PersonId);
    private sealed record KeyRow(Guid Id, string Name, DateTime CreatedAt, DateTime? LastUsedAt, string? LastResult);
    private sealed record ItemRow(Guid Id, string? Merchant, long? Amount, DateTime OccurredAt, string? RawText);
}
