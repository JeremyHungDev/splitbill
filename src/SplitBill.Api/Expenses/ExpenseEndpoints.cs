using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;
using Npgsql;

namespace SplitBill.Api.Expenses;

public static class ExpenseEndpoints
{
    private const string OpType = "expense.create";
    private const int SchemaVersion = 1;
    private const string ReplayHeader = "Idempotent-Replayed";

    // 沒傳 occurredTz 時的預設值。之後改成自動偵測使用者時區（見 TODO.md）
    private const string DefaultOccurredTz = "Asia/Taipei";

    public static IEndpointRouteBuilder MapExpenseEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/groups/{groupId:guid}/expenses", CreateExpense)
            .WithTags("Expenses")
            .WithName("CreateExpense");
        return app;
    }

    private static async Task<IResult> CreateExpense(
        Guid groupId, CreateExpenseRequest request, NpgsqlDataSource db, HttpContext http,
        IOptions<HttpJsonOptions> jsonOptions)
    {
        // 1. 不需要查資料庫的格式驗證
        var errors = new Dictionary<string, string[]>();
        var occurredTz = request.OccurredTz?.Trim();
        var participantIds = request.ParticipantIds ?? [];

        if (request.OpId is null || request.OpId == Guid.Empty)
            errors["opId"] = ["opId 必填（由客戶端產生的 UUID）"];
        if (request.PayerId is null || request.PayerId == Guid.Empty)
            errors["payerId"] = ["payerId 必填"];
        if (request.Amount is null or <= 0)
            errors["amount"] = ["amount 必須是正整數（群組幣別的最小單位）"];
        if (participantIds.Count == 0)
            errors["participantIds"] = ["至少需要一位參與者"];
        else if (participantIds.Distinct().Count() != participantIds.Count)
            errors["participantIds"] = ["參與者不可重複"];
        if (occurredTz is not null && !TimeZoneInfo.TryFindSystemTimeZoneById(occurredTz, out _))
            errors["occurredTz"] = ["occurredTz 必須是有效的 IANA 時區，例如 Asia/Taipei"];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var opId = request.OpId!.Value;
        var payerId = request.PayerId!.Value;
        var amount = request.Amount!.Value;

        // 2. 正規化請求內容並算出雜湊。「同內容」的定義就在這裡：
        //    參與者排序後比較（順序不同視為同內容）、時間換成 UTC、預設值還沒套用前的樣子。
        var occurredAtInput = request.OccurredAt is { } oa ? TruncateToMicroseconds(oa) : (DateTimeOffset?)null;
        var payload = JsonSerializer.Serialize(new
        {
            groupId,
            payerId,
            amount,
            participantIds = participantIds.Select(p => p.ToString()).Order(StringComparer.Ordinal).ToList(),
            occurredAt = occurredAtInput,
            occurredTz,
        }, JsonSerializerOptions.Web);
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

        await using var conn = await db.OpenConnectionAsync();

        // 3. 快速路徑：這個 op_id 已經處理過了
        var existing = await FindOp(conn, opId);
        if (existing is not null)
            return ReplayOrConflict(existing, payloadHash, http);

        // 4. 一個 op 一個交易
        await using var tx = await conn.BeginTransactionAsync();

        var currency = await conn.QuerySingleOrDefaultAsync<string>(
            "SELECT currency FROM groups WHERE id = @groupId", new { groupId }, tx);
        if (currency is null)
            return Results.Problem(statusCode: 404, title: "找不到群組");

        // 依 id 排序，餘數規則的「member_id 最小」以資料庫的 uuid 排序為準
        var members = (await conn.QueryAsync<MemberRow>(
            "SELECT id, display_name AS DisplayName FROM group_members WHERE group_id = @groupId ORDER BY id",
            new { groupId }, tx)).ToList();
        var memberIds = members.Select(m => m.Id).ToHashSet();

        if (!memberIds.Contains(payerId))
            errors["payerId"] = ["付款人不是這個群組的成員"];
        if (participantIds.Any(p => !memberIds.Contains(p)))
            errors["participantIds"] = ["有參與者不是這個群組的成員"];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var participantSet = participantIds.ToHashSet();
        var orderedParticipants = members.Where(m => participantSet.Contains(m.Id)).ToList();
        var shares = EvenSplit.Split(amount, orderedParticipants.Select(m => m.Id).ToList(), payerId);

        // 5. 先在記憶體組好完整回應，連同請求一起寫進 ops（ops 只新增、不回頭更新）
        var receivedAt = TruncateToMicroseconds(DateTimeOffset.UtcNow);
        var expense = new ExpenseResponse(
            Id: Guid.CreateVersion7(),
            GroupId: groupId,
            OpId: opId,
            PayerId: payerId,
            Amount: amount,
            Currency: currency.Trim(),
            Version: 1,
            OccurredAt: occurredAtInput ?? receivedAt,
            OccurredTz: occurredTz ?? DefaultOccurredTz,
            ReceivedAt: receivedAt,
            Splits: shares
                .Select(s => new ExpenseSplitResponse(s.MemberId, members.First(m => m.Id == s.MemberId).DisplayName, s.Share))
                .ToList());
        // 用 ASP.NET 自己的 JSON 設定，輸出格式和其他 API 一致（例如中文不跳脫成 \uXXXX）
        var resultJson = JsonSerializer.Serialize(expense, jsonOptions.Value.SerializerOptions);

        var inserted = await conn.ExecuteScalarAsync<long?>(
            """
            INSERT INTO ops (op_id, group_id, op_type, schema_version, payload, payload_hash, result_status, result)
            VALUES (@OpId, @GroupId, @OpType, @SchemaVersion, CAST(@Payload AS jsonb), @PayloadHash, 201, CAST(@Result AS json))
            ON CONFLICT (op_id) DO NOTHING
            RETURNING seq
            """,
            new { OpId = opId, GroupId = groupId, OpType, SchemaVersion, Payload = payload, PayloadHash = payloadHash, Result = resultJson },
            tx);

        if (inserted is null)
        {
            // 併發：步驟 3 之後，另一個同 op_id 的請求先寫進去了。
            // ON CONFLICT 會等對方交易結束才回來，所以現在一定讀得到它的結果。
            await tx.RollbackAsync();
            var winner = await FindOp(conn, opId)
                ?? throw new InvalidOperationException("op 衝突後卻讀不到既有紀錄");
            return ReplayOrConflict(winner, payloadHash, http);
        }

        await conn.ExecuteAsync(
            """
            INSERT INTO expenses (id, group_id, op_id, payer_id, amount, version, occurred_at, occurred_tz, received_at)
            VALUES (@Id, @GroupId, @OpId, @PayerId, @Amount, @Version, @OccurredAt, @OccurredTz, @ReceivedAt)
            """,
            new
            {
                expense.Id, expense.GroupId, expense.OpId, expense.PayerId, expense.Amount, expense.Version,
                OccurredAt = expense.OccurredAt.UtcDateTime, expense.OccurredTz, ReceivedAt = expense.ReceivedAt.UtcDateTime,
            },
            tx);

        await conn.ExecuteAsync(
            "INSERT INTO expense_splits (expense_id, member_id, share) VALUES (@ExpenseId, @MemberId, @Share)",
            shares.Select(s => new { ExpenseId = expense.Id, s.MemberId, s.Share }),
            tx);

        // 6. 從資料庫實際寫入的資料再驗一次總和；不相等就丟例外，交易整個回滾
        var storedSum = await conn.ExecuteScalarAsync<long>(
            "SELECT COALESCE(SUM(share), 0) FROM expense_splits WHERE expense_id = @Id", new { expense.Id }, tx);
        if (storedSum != amount)
            throw new InvalidOperationException($"分攤總和 {storedSum} 不等於金額 {amount}，交易回滾");

        await tx.CommitAsync();

        return Results.Text(resultJson, "application/json; charset=utf-8", Encoding.UTF8, 201);
    }

    private static Task<OpRow?> FindOp(NpgsqlConnection conn, Guid opId) =>
        conn.QuerySingleOrDefaultAsync<OpRow>(
            """
            SELECT payload_hash AS PayloadHash, result_status AS ResultStatus, result::text AS Result
            FROM ops WHERE op_id = @opId
            """,
            new { opId });

    private static IResult ReplayOrConflict(OpRow existing, string payloadHash, HttpContext http)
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
    private static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value)
    {
        var utcTicks = value.UtcTicks;
        return new DateTimeOffset(utcTicks - utcTicks % 10, TimeSpan.Zero);
    }

    private sealed record MemberRow(Guid Id, string DisplayName);

    private sealed record OpRow(string PayloadHash, int ResultStatus, string Result);
}
