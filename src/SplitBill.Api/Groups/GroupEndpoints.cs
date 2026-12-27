using Dapper;
using Npgsql;
using SplitBill.Api.Identity;
using SplitBill.Api.Ops;

namespace SplitBill.Api.Groups;

public static class GroupEndpoints
{
    public const string DeleteConfirmation = "刪除群組";

    public static IEndpointRouteBuilder MapGroupEndpoints(this IEndpointRouteBuilder app)
    {
        var groups = app.MapGroup("/groups").WithTags("Groups");

        groups.MapGet("/", ListGroups).WithName("ListGroups");
        groups.MapPost("/", CreateGroup).WithName("CreateGroup");
        groups.MapGet("/{groupId:guid}", GetGroup).WithName("GetGroup");
        groups.MapPost("/{groupId:guid}/delete", DeleteGroup).WithName("DeleteGroup");

        return app;
    }

    /// <summary>
    /// 自己參加的群組，新建的在前。q：名稱包含的文字（不分大小寫）；limit：1–200，預設 50。
    /// </summary>
    private static async Task<IResult> ListGroups(string? q, int? limit, HttpContext http, NpgsqlDataSource db)
    {
        var take = Math.Clamp(limit ?? 50, 1, 200);
        // LIKE 的萬用字元要跳脫，避免使用者輸入 % 或 _ 時變成模糊比對
        var pattern = string.IsNullOrWhiteSpace(q)
            ? null
            : "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

        await using var conn = await db.OpenConnectionAsync();
        var rows = await conn.QueryAsync<GroupSummaryRow>(
            """
            SELECT g.id, g.name, g.currency, g.created_at AS CreatedAt,
                   (SELECT COUNT(*) FROM group_members m WHERE m.group_id = g.id AND m.left_at IS NULL)::int AS MemberCount,
                   (SELECT COUNT(*) FROM expenses e WHERE e.group_id = g.id AND e.deleted_at IS NULL)::int AS ExpenseCount
            FROM groups g
            WHERE g.deleted_at IS NULL
              AND g.id IN (SELECT group_id FROM group_members WHERE person_id = @PersonId AND left_at IS NULL)
              AND (@pattern::text IS NULL OR g.name ILIKE @pattern)
            ORDER BY g.created_at DESC, g.id
            LIMIT @take
            """,
            new { pattern, take, http.GetPerson().PersonId });

        return Results.Ok(rows.Select(r =>
            new GroupSummaryResponse(r.Id, r.Name, r.Currency.Trim(), r.CreatedAt, r.MemberCount, r.ExpenseCount)));
    }

    private static async Task<IResult> CreateGroup(CreateGroupRequest request, HttpContext http, NpgsqlDataSource db)
    {
        var name = request.Name?.Trim() ?? "";
        var currency = (request.Currency?.Trim() ?? "TWD").ToUpperInvariant();
        var members = (request.Members ?? [])
            .Select(m => m?.Trim() ?? "")
            .ToList();

        var errors = new Dictionary<string, string[]>();
        if (name.Length is 0 or > 100)
            errors["name"] = ["群組名稱必填，且不可超過 100 字"];
        if (currency.Length != 3 || !currency.All(char.IsAsciiLetter))
            errors["currency"] = ["幣別須為 3 碼英文字母（ISO 4217），例如 TWD"];
        if (members.Count == 0)
            errors["members"] = ["至少需要一位成員"];
        else if (members.Any(m => m.Length is 0 or > 50))
            errors["members"] = ["成員名稱必填，且不可超過 50 字"];
        else if (members.Distinct(StringComparer.Ordinal).Count() != members.Count)
            errors["members"] = ["同一群組內成員名稱不可重複"];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var groupId = Guid.CreateVersion7();
        var me = http.GetPerson();

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await conn.ExecuteAsync(
            "INSERT INTO groups (id, name, currency, owner_person_id) VALUES (@Id, @Name, @Currency, @PersonId)",
            new { Id = groupId, Name = name, Currency = currency, me.PersonId }, tx);

        await conn.ExecuteAsync(
            """
            INSERT INTO group_members (id, group_id, display_name, sort_order, person_id)
            VALUES (@Id, @GroupId, @DisplayName, @SortOrder, @PersonId)
            """,
            members.Select((m, i) => new { Id = Guid.CreateVersion7(), GroupId = groupId, DisplayName = m, SortOrder = i, PersonId = i == 0 ? me.PersonId : (Guid?)null }), tx);
        await OpLog.Record(conn, tx, groupId, "group.create", me.PersonId, new { id = groupId, name });

        await tx.CommitAsync();

        var created = await LoadGroup(conn, groupId, me);
        return Results.CreatedAtRoute("GetGroup", new { groupId }, created);
    }

    private static async Task<IResult> GetGroup(Guid groupId, HttpContext http, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        var group = await LoadGroup(conn, groupId, http.GetPerson());
        return group is null ? Results.NotFound() : Results.Ok(group);
    }

    /// <summary>
    /// 刪除群組：所有成員都看不到，邀請連結失效。只有架站的人可以，還沒結清也能刪。
    /// 只做標記，資料都留著；刪錯了可以從資料庫救回來（db/init/014_delete_group.sql）。
    /// </summary>
    private static async Task<IResult> DeleteGroup(Guid groupId, DeleteGroupRequest request, HttpContext http, NpgsqlDataSource db)
    {
        var me = http.GetPerson();
        if (!me.IsSiteOwner)
            return Results.Problem(statusCode: 403, title: "只有架站的人能刪除群組");
        if (request.Confirm?.Trim() != DeleteConfirmation)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["confirm"] = [$"請輸入「{DeleteConfirmation}」"] });
        await using var conn = await db.OpenConnectionAsync();
        await conn.ExecuteAsync(
            "UPDATE groups SET deleted_at = now(), deleted_by_person_id = @PersonId WHERE id = @groupId AND deleted_at IS NULL",
            new { groupId, me.PersonId });
        return Results.NoContent();
    }

    private static async Task<GroupResponse?> LoadGroup(NpgsqlConnection conn, Guid id, CurrentPerson me)
    {
        var row = await conn.QuerySingleOrDefaultAsync<GroupRow>(
            "SELECT id, name, currency, created_at AS CreatedAt FROM groups WHERE id = @id",
            new { id });
        if (row is null) return null;

        var members = await conn.QueryAsync<MemberRow>(
            $"{MemberRow.Select} WHERE m.group_id = @id ORDER BY m.sort_order", new { id });
        var myMemberId = await conn.ExecuteScalarAsync<Guid>(
            "SELECT id FROM group_members WHERE group_id = @id AND person_id = @PersonId", new { id, me.PersonId });

        return new GroupResponse(row.Id, row.Name, row.Currency, row.CreatedAt, members.Select(m => m.ToResponse()).ToList(), myMemberId, me.IsSiteOwner);
    }

    private sealed record GroupSummaryRow(Guid Id, string Name, string Currency, DateTime CreatedAt, int MemberCount, int ExpenseCount);

    private sealed record GroupRow(Guid Id, string Name, string Currency, DateTime CreatedAt);
}
