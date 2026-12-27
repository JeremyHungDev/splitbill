using System.Text.Json.Nodes;
using Dapper;
using Npgsql;

namespace SplitBill.Api.Ops;

/// <param name="Type">
/// expense / repayment 加上 .create / .update / .delete / .restore；
/// member 加上 .add（先加名字）/ .join（本人加入）/ .leave / .remove（被移除）/ .rejoin / .release（解除身分）；
/// rate.set / rate.clear；group.create
/// </param>
/// <param name="ByMemberId">誰做的。null：開始記錄身分之前的操作</param>
/// <param name="Item">
/// 做完之後的費用（ExpenseResponse）或還款（RepaymentResponse），名稱是當時的。
/// member.*：{ id, displayName }；rate.*：{ currency, rate, recalculated: 重算了幾筆 }；group.create：{ id, name }
/// </param>
/// <param name="Before">修改之前的內容，只有 .update 才有</param>
/// <param name="CanRestore">這次刪除還可以復原（還是刪除狀態，之後也沒有別的變動）；復原時 version 用 Item 的</param>
public record ActivityResponse(
    Guid OpId, string Type, DateTimeOffset At, Guid? ByMemberId, string? ByDisplayName,
    JsonNode Item, JsonNode? Before, bool CanRestore);

/// <summary>操作紀錄：誰在什麼時候做了什麼。直接讀 ops，不另外存。</summary>
public static class ActivityEndpoints
{
    public static IEndpointRouteBuilder MapActivityEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/groups/{groupId:guid}/activity", List).WithTags("Activity").WithName("ListActivity").Produces<List<ActivityResponse>>();
        return app;
    }

    /// <summary>新到舊。limit：1–200，預設 50。下一頁：before 帶這一頁最後一筆的 opId；回來的筆數少於 limit 就是最後一頁。</summary>
    private static async Task<IResult> List(Guid groupId, Guid? before, int? limit, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        long? beforeSeq = null;
        if (before is not null)
        {
            beforeSeq = await conn.ExecuteScalarAsync<long?>("SELECT seq FROM ops WHERE op_id = @before AND group_id = @groupId", new { before, groupId });
            if (beforeSeq is null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["before"] = ["這個群組沒有這筆紀錄"] });
        }

        // by：做的人現在是哪位成員；身分被解除過的，由那次解除找回當時的名字。
        // recalc：訂群組匯率會重算費用但不會每筆各記一個 op，所以「改之前」的金額和匯率要從那次重算拿
        var rows = await conn.QueryAsync<Row>(
            """
            WITH page AS MATERIALIZED (
                SELECT * FROM ops
                WHERE group_id = @groupId AND (@beforeSeq::bigint IS NULL OR seq < @beforeSeq)
                ORDER BY seq DESC LIMIT @take
            ),
            releases AS MATERIALIZED (
                SELECT seq, (payload->>'personId')::uuid AS person_id, (payload->>'memberId')::uuid AS member_id
                FROM ops WHERE group_id = @groupId AND op_type = 'member.release'
            ),
            recalcs AS MATERIALIZED (
                SELECT x->>'id' AS id, (x->>'version')::int AS version, (x->>'amount')::bigint AS amount, (p.result->>'rate')::numeric AS rate
                FROM ops p CROSS JOIN LATERAL json_array_elements(p.result->'recalculated') x
                WHERE p.group_id = @groupId AND p.op_type = 'rate.set'
            )
            SELECT o.op_id AS OpId, o.op_type AS Type, o.created_at AS At, by.id AS ByMemberId, by.display_name AS ByDisplayName,
                   o.result::text AS Item, prev.result::text AS Before,
                   recalc.amount AS RecalculatedAmount, recalc.rate AS RecalculatedRate,
                   (e.id IS NOT NULL OR r.id IS NOT NULL) AS CanRestore
            FROM page o
            LEFT JOIN LATERAL (
                SELECT m.id, m.display_name FROM group_members m
                LEFT JOIN releases p ON p.member_id = m.id AND p.person_id = o.person_id AND p.seq > o.seq
                WHERE m.group_id = o.group_id AND (m.person_id = o.person_id OR p.seq IS NOT NULL)
                ORDER BY p.seq NULLS LAST LIMIT 1
            ) by ON TRUE
            LEFT JOIN LATERAL (
                SELECT p.result FROM ops p
                WHERE o.op_type LIKE '%.update' AND p.result->>'id' = o.result->>'id' AND p.seq < o.seq
                ORDER BY p.seq DESC LIMIT 1
            ) prev ON TRUE
            LEFT JOIN recalcs recalc ON o.op_type = 'expense.update' AND recalc.id = o.result->>'id' AND recalc.version = (o.result->>'version')::int - 1
            LEFT JOIN expenses e ON o.op_type = 'expense.delete' AND e.id = (o.result->>'id')::uuid
                AND e.deleted_at IS NOT NULL AND e.version = (o.result->>'version')::int
            LEFT JOIN repayments r ON o.op_type = 'repayment.delete' AND r.id = (o.result->>'id')::uuid
                AND r.deleted_at IS NOT NULL AND r.version = (o.result->>'version')::int
            ORDER BY o.seq DESC
            """,
            new { groupId, beforeSeq, take = Math.Clamp(limit ?? 50, 1, 200) });

        return Results.Ok(rows.Select(r => new ActivityResponse(
            r.OpId, r.Type, new DateTimeOffset(DateTime.SpecifyKind(r.At, DateTimeKind.Utc)), r.ByMemberId, r.ByDisplayName,
            ItemOf(r), BeforeOf(r), r.CanRestore)));
    }

    private static JsonNode ItemOf(Row row)
    {
        var item = JsonNode.Parse(row.Item)!;
        if (item["recalculated"] is JsonArray recalculated) item["recalculated"] = recalculated.Count;   // 可能有幾百筆，畫面只要筆數
        return item;
    }

    private static JsonNode? BeforeOf(Row row)
    {
        if (row.Before is null) return null;
        var before = JsonNode.Parse(row.Before)!;
        if (row.RecalculatedAmount is not { } amount) return before;
        before["amount"] = amount;
        if (before["foreign"] is JsonObject foreign) foreign["rate"] = row.RecalculatedRate;
        return before;
    }

    private sealed record Row(
        Guid OpId, string Type, DateTime At, Guid? ByMemberId, string? ByDisplayName, string Item, string? Before,
        long? RecalculatedAmount, decimal? RecalculatedRate, bool CanRestore);
}
