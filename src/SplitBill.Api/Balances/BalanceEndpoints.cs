using Dapper;
using Npgsql;
using SplitBill.Api.Currencies;

namespace SplitBill.Api.Balances;

public static class BalanceEndpoints
{
    public static IEndpointRouteBuilder MapBalanceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/groups/{groupId:guid}/balances", GetBalances)
            .WithTags("Balances")
            .WithName("GetGroupBalances");
        return app;
    }

    private static async Task<IResult> GetBalances(Guid groupId, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();

        var currency = await conn.QuerySingleOrDefaultAsync<string>(
            "SELECT currency FROM groups WHERE id = @groupId", new { groupId });
        if (currency is null)
            return Results.Problem(statusCode: 404, title: "找不到群組");

        // 付出、分攤、還款、筆數在同一條 SQL 算完：同一個 statement 看到的是同一份快照，
        // 不會出現「算付出時有這筆、算分攤時沒有」的不一致。已軟刪除的不算。
        var rows = (await conn.QueryAsync<BalanceRow>(
            """
            WITH live AS (
                SELECT id, payer_id, amount
                FROM expenses
                WHERE group_id = @groupId AND deleted_at IS NULL
            ),
            paid AS (
                SELECT payer_id AS member_id, SUM(amount) AS paid
                FROM live GROUP BY payer_id
            ),
            owed AS (
                SELECT s.member_id, SUM(s.share) AS owed
                FROM expense_splits s JOIN live ON live.id = s.expense_id
                GROUP BY s.member_id
            ),
            repaid AS (
                SELECT from_member_id AS member_id, SUM(amount) AS repaid
                FROM repayments WHERE group_id = @groupId AND deleted_at IS NULL GROUP BY from_member_id
            ),
            received AS (
                SELECT to_member_id AS member_id, SUM(amount) AS received
                FROM repayments WHERE group_id = @groupId AND deleted_at IS NULL GROUP BY to_member_id
            ),
            totals AS (
                SELECT COUNT(*)::int AS expense_count, COALESCE(SUM(amount), 0)::bigint AS total_amount FROM live
            ),
            -- 最近一次結清：照記錄的順序累加每個人的淨額，找「還有人不是 0」變成「全部是 0」的時間點。
            -- 一直都是 0 的（例如只有自己分攤的費用）不算，沒有人欠錢就沒有結清這回事
            changes AS (
                SELECT payer_id AS member_id, received_at AS at, amount AS delta
                FROM expenses WHERE group_id = @groupId AND deleted_at IS NULL
                UNION ALL
                SELECT s.member_id, e.received_at, -s.share
                FROM expense_splits s JOIN expenses e ON e.id = s.expense_id
                WHERE e.group_id = @groupId AND e.deleted_at IS NULL
                UNION ALL
                SELECT from_member_id, created_at, amount FROM repayments WHERE group_id = @groupId AND deleted_at IS NULL
                UNION ALL
                SELECT to_member_id, created_at, -amount FROM repayments WHERE group_id = @groupId AND deleted_at IS NULL
            ),
            nets AS (
                SELECT member_id, at, (SUM(SUM(delta)) OVER (PARTITION BY member_id ORDER BY at) <> 0)::int AS unsettled
                FROM changes GROUP BY member_id, at
            ),
            flips AS (
                SELECT at, unsettled - COALESCE(LAG(unsettled) OVER (PARTITION BY member_id ORDER BY at), 0) AS flip FROM nets
            ),
            unsettled_counts AS (
                SELECT at, SUM(SUM(flip)) OVER (ORDER BY at) AS n FROM flips GROUP BY at
            ),
            settled AS (
                SELECT MAX(at) AS settled_through
                FROM (SELECT at, n, LAG(n) OVER (ORDER BY at) AS before FROM unsettled_counts) u
                WHERE n = 0 AND before > 0
            )
            SELECT m.id                          AS MemberId,
                   m.display_name                AS DisplayName,
                   m.left_at                     AS LeftAt,
                   COALESCE(p.paid, 0)::bigint   AS Paid,
                   COALESCE(o.owed, 0)::bigint   AS Owed,
                   COALESCE(rp.repaid, 0)::bigint   AS Repaid,
                   COALESCE(rc.received, 0)::bigint AS Received,
                   t.expense_count               AS ExpenseCount,
                   t.total_amount                AS TotalAmount,
                   st.settled_through            AS SettledThrough
            FROM group_members m
            CROSS JOIN totals t
            CROSS JOIN settled st
            LEFT JOIN paid p ON p.member_id = m.id
            LEFT JOIN owed o ON o.member_id = m.id
            LEFT JOIN repaid rp ON rp.member_id = m.id
            LEFT JOIN received rc ON rc.member_id = m.id
            WHERE m.group_id = @groupId
            ORDER BY m.sort_order
            """,
            new { groupId })).ToList();

        var members = rows
            .Select(r => new MemberBalanceResponse(r.MemberId, r.DisplayName, r.Paid, r.Owed, r.Repaid, r.Received, r.Paid - r.Owed + r.Repaid - r.Received, r.LeftAt))
            .ToList();

        // 不變量：群組內淨額總和必須為 0（每筆費用 SUM(share) = amount；每筆還款一加一減）
        var netSum = members.Sum(m => m.Net);
        if (netSum != 0)
            throw new InvalidOperationException($"群組 {groupId} 淨額總和為 {netSum}，不是 0：資料不一致");

        var names = members.ToDictionary(m => m.MemberId, m => m.DisplayName);
        var settlements = SettleUp.Compute(members.Select(m => (m.MemberId, m.Net)).ToList())
            .Select(t => new SettlementResponse(t.From, names[t.From], t.To, names[t.To], t.Amount))
            .ToList();

        // 只用來顯示匯率，不參與上面的計算
        var otherCurrencies = (await conn.QueryAsync<CurrencyRow>(
            """
            SELECT COALESCE(e.currency, r.currency) AS Currency, COALESCE(e.n, 0)::int AS ExpenseCount, COALESCE(e.total, 0) AS TotalAmount,
                   r.rate AS Rate, e.min_rate AS MinRate, e.max_rate AS MaxRate
            FROM (SELECT original_currency AS currency, COUNT(*) AS n, SUM(original_amount) AS total,
                         MIN(exchange_rate) AS min_rate, MAX(exchange_rate) AS max_rate
                  FROM expenses WHERE group_id = @groupId AND deleted_at IS NULL AND original_currency IS NOT NULL
                  GROUP BY original_currency) e
            FULL JOIN (SELECT currency, rate FROM group_rates WHERE group_id = @groupId) r ON r.currency = e.currency
            ORDER BY 1
            """,
            new { groupId }))
            .Select(c => new CurrencyUsageResponse(c.Currency, c.ExpenseCount, Foreign.Trim(c.TotalAmount), Trim(c.Rate), Trim(c.MinRate), Trim(c.MaxRate)))
            .ToList();

        return Results.Ok(new GroupBalanceResponse(
            groupId,
            currency.Trim(),
            rows.FirstOrDefault()?.ExpenseCount ?? 0,
            rows.FirstOrDefault()?.TotalAmount ?? 0,
            members,
            settlements,
            otherCurrencies,
            rows.FirstOrDefault()?.SettledThrough is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null));

        static decimal? Trim(decimal? value) => value is { } v ? Foreign.Trim(v) : null;
    }

    private sealed record CurrencyRow(string Currency, int ExpenseCount, decimal TotalAmount, decimal? Rate, decimal? MinRate, decimal? MaxRate);

    private sealed record BalanceRow(Guid MemberId, string DisplayName, DateTime? LeftAt, long Paid, long Owed, long Repaid, long Received, int ExpenseCount, long TotalAmount, DateTime? SettledThrough);
}
