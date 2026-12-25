using Dapper;
using Npgsql;

namespace SplitBill.Api.Groups;

public static class GroupEndpoints
{
    public static IEndpointRouteBuilder MapGroupEndpoints(this IEndpointRouteBuilder app)
    {
        var groups = app.MapGroup("/groups").WithTags("Groups");

        groups.MapGet("/", ListGroups).WithName("ListGroups");
        groups.MapPost("/", CreateGroup).WithName("CreateGroup");
        groups.MapGet("/{id:guid}", GetGroup).WithName("GetGroup");

        return app;
    }

    /// <summary>
    /// 群組列表，新建的在前。q：名稱包含的文字（不分大小寫）；limit：1–200，預設 50。
    /// 目前沒有使用者 / 權限的概念，所以會列出所有群組（包含 seed 假資料）。
    /// </summary>
    private static async Task<IResult> ListGroups(string? q, int? limit, NpgsqlDataSource db)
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
            WHERE @pattern::text IS NULL OR g.name ILIKE @pattern
            ORDER BY g.created_at DESC, g.id
            LIMIT @take
            """,
            new { pattern, take });

        return Results.Ok(rows.Select(r =>
            new GroupSummaryResponse(r.Id, r.Name, r.Currency.Trim(), r.CreatedAt, r.MemberCount, r.ExpenseCount)));
    }

    private static async Task<IResult> CreateGroup(CreateGroupRequest request, NpgsqlDataSource db)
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

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await conn.ExecuteAsync(
            "INSERT INTO groups (id, name, currency) VALUES (@Id, @Name, @Currency)",
            new { Id = groupId, Name = name, Currency = currency }, tx);

        await conn.ExecuteAsync(
            """
            INSERT INTO group_members (id, group_id, display_name, sort_order)
            VALUES (@Id, @GroupId, @DisplayName, @SortOrder)
            """,
            members.Select((m, i) => new { Id = Guid.CreateVersion7(), GroupId = groupId, DisplayName = m, SortOrder = i }), tx);

        await tx.CommitAsync();

        var created = await LoadGroup(conn, groupId);
        return Results.CreatedAtRoute("GetGroup", new { id = groupId }, created);
    }

    private static async Task<IResult> GetGroup(Guid id, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        var group = await LoadGroup(conn, id);
        return group is null ? Results.NotFound() : Results.Ok(group);
    }

    private static async Task<GroupResponse?> LoadGroup(NpgsqlConnection conn, Guid id)
    {
        var row = await conn.QuerySingleOrDefaultAsync<GroupRow>(
            "SELECT id, name, currency, created_at AS CreatedAt FROM groups WHERE id = @id",
            new { id });
        if (row is null) return null;

        var members = await conn.QueryAsync<MemberRow>(
            """
            SELECT id, display_name AS DisplayName, left_at AS LeftAt
            FROM group_members
            WHERE group_id = @id
            ORDER BY sort_order
            """,
            new { id });

        return new GroupResponse(row.Id, row.Name, row.Currency, row.CreatedAt, members.Select(m => m.ToResponse()).ToList());
    }

    private sealed record GroupSummaryRow(Guid Id, string Name, string Currency, DateTime CreatedAt, int MemberCount, int ExpenseCount);

    private sealed record GroupRow(Guid Id, string Name, string Currency, DateTime CreatedAt);
}
