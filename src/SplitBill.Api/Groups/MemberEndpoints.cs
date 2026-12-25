using Dapper;
using Npgsql;

namespace SplitBill.Api.Groups;

/// <summary>
/// 群組成員變動。離開只標記 left_at、不刪除：舊費用、餘額都還要用到這個人。
/// 離開的條件是淨額為 0，所以「已離開的人淨額一定是 0」是不變量（db/seed/verify.sql 有檢查）。
/// </summary>
public static class MemberEndpoints
{
    public static IEndpointRouteBuilder MapMemberEndpoints(this IEndpointRouteBuilder app)
    {
        var members = app.MapGroup("/groups/{groupId:guid}/members").WithTags("Members");
        members.MapPost("/", AddMember).WithName("AddMember");
        members.MapPost("/{memberId:guid}/leave", Leave).WithName("LeaveGroup");
        members.MapPost("/{memberId:guid}/rejoin", Rejoin).WithName("RejoinGroup");
        return app;
    }

    /// <summary>新成員排在最後；只會分攤之後的費用（舊費用的分攤在記帳當下就固定了）。</summary>
    private static async Task<IResult> AddMember(Guid groupId, AddMemberRequest request, NpgsqlDataSource db)
    {
        var name = request.DisplayName?.Trim() ?? "";
        if (name.Length is 0 or > 50)
            return Invalid("成員名稱必填，且不可超過 50 字");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (!await LockGroup(conn, tx, groupId)) return GroupNotFound();

        var sameName = await conn.QuerySingleOrDefaultAsync<MemberRow>(
            $"{SelectMember} WHERE group_id = @groupId AND display_name = @name", new { groupId, name }, tx);
        if (sameName is not null)
            return Invalid(sameName.LeftAt is null ? $"群組裡已經有「{name}」" : $"「{name}」之前離開過，請改用重新加入");

        var id = Guid.CreateVersion7();
        await conn.ExecuteAsync(
            """
            INSERT INTO group_members (id, group_id, display_name, sort_order)
            SELECT @id, @groupId, @name, COALESCE(MAX(sort_order), -1) + 1 FROM group_members WHERE group_id = @groupId
            """,
            new { id, groupId, name }, tx);
        await tx.CommitAsync();
        return Results.Created($"/groups/{groupId}", new GroupMemberResponse(id, name));
    }

    /// <summary>離開群組。還有應收或應付時回 409；已經離開的再呼叫一次結果相同。</summary>
    private static async Task<IResult> Leave(Guid groupId, Guid memberId, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (!await LockGroup(conn, tx, groupId)) return GroupNotFound();

        // FOR UPDATE 和新增費用、還款的 FOR KEY SHARE 互斥：正在記的會先寫完，下面才算淨額；
        // 之後才開始記的會等這裡結束，然後看到這個人已經離開
        var member = await conn.QuerySingleOrDefaultAsync<MemberRow>(
            $"{SelectMember} WHERE group_id = @groupId AND id = @memberId FOR UPDATE", new { groupId, memberId }, tx);
        if (member is null) return MemberNotFound();
        if (member.LeftAt is not null) return Results.Ok(member.ToResponse());

        var net = await conn.ExecuteScalarAsync<long>(
            """
            SELECT (COALESCE((SELECT SUM(amount) FROM expenses
                              WHERE group_id = @groupId AND payer_id = @memberId AND deleted_at IS NULL), 0)
                  - COALESCE((SELECT SUM(s.share) FROM expense_splits s JOIN expenses e ON e.id = s.expense_id
                              WHERE e.group_id = @groupId AND s.member_id = @memberId AND e.deleted_at IS NULL), 0)
                  + COALESCE((SELECT SUM(CASE WHEN from_member_id = @memberId THEN amount ELSE -amount END) FROM repayments
                              WHERE group_id = @groupId AND @memberId IN (from_member_id, to_member_id)), 0))::bigint
            """,
            new { groupId, memberId }, tx);
        if (net != 0)
        {
            var currency = await conn.ExecuteScalarAsync<string>("SELECT currency FROM groups WHERE id = @groupId", new { groupId }, tx);
            return Results.Problem(statusCode: 409,
                title: $"{member.DisplayName} 還{(net > 0 ? "應收" : "應付")} {Math.Abs(net):N0} {currency}，結清後才能離開");
        }

        var others = await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM group_members WHERE group_id = @groupId AND id <> @memberId AND left_at IS NULL)",
            new { groupId, memberId }, tx);
        if (!others)
            return Results.Problem(statusCode: 409, title: "群組至少要留一位成員");

        return await SetLeftAt(conn, tx, memberId, "now()");
    }

    /// <summary>離開過的人回來：沿用原本的成員（舊帳都還在）。沒離開過的呼叫了結果相同。</summary>
    private static async Task<IResult> Rejoin(Guid groupId, Guid memberId, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (!await LockGroup(conn, tx, groupId)) return GroupNotFound();

        var exists = await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM group_members WHERE group_id = @groupId AND id = @memberId)", new { groupId, memberId }, tx);
        return exists ? await SetLeftAt(conn, tx, memberId, "NULL") : MemberNotFound();
    }

    private const string SelectMember = "SELECT id, display_name AS DisplayName, left_at AS LeftAt FROM group_members";

    // 同一個群組的成員變動排隊執行（避免兩個人同時離開、最後一個都不剩）。
    // NO KEY UPDATE 不會擋到新增費用（外鍵檢查只需要 KEY SHARE）
    private static async Task<bool> LockGroup(NpgsqlConnection conn, NpgsqlTransaction tx, Guid groupId) =>
        await conn.ExecuteScalarAsync<int?>("SELECT 1 FROM groups WHERE id = @groupId FOR NO KEY UPDATE", new { groupId }, tx) is not null;

    private static async Task<IResult> SetLeftAt(NpgsqlConnection conn, NpgsqlTransaction tx, Guid memberId, string value)
    {
        var updated = await conn.QuerySingleAsync<MemberRow>(
            $"UPDATE group_members SET left_at = {value} WHERE id = @memberId RETURNING id, display_name AS DisplayName, left_at AS LeftAt",
            new { memberId }, tx);
        await tx.CommitAsync();
        return Results.Ok(updated.ToResponse());
    }

    private static IResult Invalid(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["displayName"] = [message] });
    private static IResult GroupNotFound() => Results.Problem(statusCode: 404, title: "找不到群組");
    private static IResult MemberNotFound() => Results.Problem(statusCode: 404, title: "找不到這位成員");
}
