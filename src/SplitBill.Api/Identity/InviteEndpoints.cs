using Dapper;
using Npgsql;
using SplitBill.Api.Groups;
using SplitBill.Api.Ops;

namespace SplitBill.Api.Identity;

public record InviteLinkResponse(string Token);
public record InviteMemberResponse(Guid Id, string DisplayName);

/// <param name="MyStatus">none：還沒加入；active：已經在群組裡；left：離開過</param>
/// <param name="Members">還沒有人選的名字</param>
public record InviteResponse(Guid GroupId, string GroupName, string MyStatus, IReadOnlyList<InviteMemberResponse> Members);

/// <summary>memberId（選現有的名字）和 displayName（新成員）擇一</summary>
public record AcceptInviteRequest(Guid? MemberId, string? DisplayName);
public record AcceptInviteResponse(Guid GroupId);

public static class InviteEndpoints
{
    public static IEndpointRouteBuilder MapInviteEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/groups/{groupId:guid}").WithTags("Invites");
        group.MapGet("/invite", GetInviteLink).WithName("GetInviteLink");
        group.MapPost("/invite/reset", ResetInviteLink).WithName("ResetInviteLink");
        group.MapPost("/members/{memberId:guid}/release", ReleaseMember).WithName("ReleaseMember");

        var invites = app.MapGroup("/invites/{token}").WithTags("Invites").AllowAnonymous();
        invites.MapGet("/", GetInvite).WithName("GetInvite");
        invites.MapPost("/accept", AcceptInvite).WithName("AcceptInvite");
        return app;
    }

    /// <summary>群組的邀請連結；每個成員都能拿。還沒有就產生一個。</summary>
    private static async Task<IResult> GetInviteLink(Guid groupId, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        return Results.Ok(new InviteLinkResponse((await conn.ExecuteScalarAsync<string>(
            "UPDATE groups SET invite_token = COALESCE(invite_token, @fresh) WHERE id = @groupId RETURNING invite_token",
            new { groupId, fresh = Sessions.NewToken(16) }))!));
    }

    /// <summary>換一個新的邀請連結，舊的立即失效；已經加入的人不受影響。只有建立者可以。</summary>
    private static async Task<IResult> ResetInviteLink(Guid groupId, HttpContext http, NpgsqlDataSource db)
    {
        if (!http.GetPerson().IsOwner) return OwnerOnly("只有建立群組的人能重設邀請連結");
        var token = Sessions.NewToken(16);
        await using var conn = await db.OpenConnectionAsync();
        await conn.ExecuteAsync("UPDATE groups SET invite_token = @token WHERE id = @groupId", new { token, groupId });
        return Results.Ok(new InviteLinkResponse(token));
    }

    /// <summary>
    /// 解除「這個名字是誰」：選錯名字，或手機遺失又沒有其他裝置時，讓本人用邀請連結重新選。
    /// 只影響這個群組：建立者不會因此拿到對方在其他群組的權限。只有建立者可以，而且不能解除自己。
    /// </summary>
    private static async Task<IResult> ReleaseMember(Guid groupId, Guid memberId, HttpContext http, NpgsqlDataSource db)
    {
        var me = http.GetPerson();
        if (!me.IsOwner) return OwnerOnly("只有建立群組的人能解除身分");
        if (me.MemberId == memberId) return Results.Problem(statusCode: 409, title: "不能解除自己的身分");
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var member = await conn.QuerySingleOrDefaultAsync<ReleasedRow>(
            "SELECT display_name AS DisplayName, person_id AS PersonId FROM group_members WHERE id = @memberId AND group_id = @groupId FOR NO KEY UPDATE",
            new { memberId, groupId }, tx);
        if (member is null) return Results.Problem(statusCode: 404, title: "找不到這位成員");
        if (member.PersonId is null) return Results.NoContent();
        await conn.ExecuteAsync("UPDATE group_members SET person_id = NULL WHERE id = @memberId", new { memberId }, tx);
        // payload 留著原本是誰：操作紀錄才查得到他解除之前做的事是用哪個名字
        await OpLog.Record(conn, tx, groupId, "member.release", me.PersonId, new { id = memberId, displayName = member.DisplayName },
            new { memberId, personId = member.PersonId });
        await tx.CommitAsync();
        return Results.NoContent();
    }

    /// <summary>打開邀請連結看到的內容。拿到連結的人都能看，所以只給群組名稱和還沒人選的名字。</summary>
    private static async Task<IResult> GetInvite(string token, HttpContext http, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        var group = await conn.QuerySingleOrDefaultAsync<GroupRow>("SELECT id, name FROM groups WHERE invite_token = @token AND deleted_at IS NULL", new { token });
        if (group is null) return InvalidInvite();
        var status = await MyStatus(conn, null, group.Id, http.TryGetPerson()?.PersonId);
        var members = await conn.QueryAsync<InviteMemberResponse>(
            """
            SELECT id, display_name AS DisplayName FROM group_members
            WHERE group_id = @Id AND left_at IS NULL AND person_id IS NULL ORDER BY sort_order
            """,
            new { group.Id });
        return Results.Ok(new InviteResponse(group.Id, group.Name, status, members.ToList()));
    }

    private static async Task<IResult> AcceptInvite(string token, AcceptInviteRequest request, HttpContext http, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // 鎖住群組：和重設連結、成員變動、其他人同時加入排隊
        var groupId = await conn.ExecuteScalarAsync<Guid?>(
            "SELECT id FROM groups WHERE invite_token = @token AND deleted_at IS NULL FOR NO KEY UPDATE", new { token }, tx);
        if (groupId is null) return InvalidInvite();

        var personId = http.TryGetPerson()?.PersonId;
        switch (await MyStatus(conn, tx, groupId.Value, personId))
        {
            case "active": return Results.Ok(new AcceptInviteResponse(groupId.Value));
            case "left": return Results.Problem(statusCode: 409, title: "你離開過這個群組，請群組裡的人在「成員」按重新加入");
        }

        string? newSession = null;
        if (personId is null)
        {
            personId = Guid.CreateVersion7();
            await conn.ExecuteAsync("INSERT INTO people (id) VALUES (@personId)", new { personId }, tx);
            newSession = await Sessions.Start(conn, tx, http, personId.Value);
        }

        string? joined;
        var joinedId = request.MemberId;
        if (request.MemberId is { } memberId)
        {
            joined = await conn.ExecuteScalarAsync<string?>(
                """
                UPDATE group_members SET person_id = @personId
                WHERE id = @memberId AND group_id = @groupId AND left_at IS NULL AND person_id IS NULL
                RETURNING display_name
                """,
                new { personId, memberId, groupId }, tx);
            if (joined is null) return Results.Problem(statusCode: 409, title: "這個名字已經有人選了，請選別的或輸入新名字");
        }
        else
        {
            (joinedId, var error) = await MemberEndpoints.InsertMember(conn, tx, groupId.Value, request.DisplayName, personId);
            if (error is not null) return error;
            joined = request.DisplayName!.Trim();
        }
        await OpLog.Record(conn, tx, groupId.Value, "member.join", personId.Value, new { id = joinedId, displayName = joined });
        await tx.CommitAsync();
        if (newSession is not null) Sessions.SetCookie(http, newSession);
        return Results.Ok(new AcceptInviteResponse(groupId.Value));
    }

    private static async Task<string> MyStatus(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid groupId, Guid? personId) =>
        personId is null ? "none" : await conn.ExecuteScalarAsync<string>(
            """
            SELECT CASE WHEN left_at IS NULL THEN 'active' ELSE 'left' END
            FROM group_members WHERE group_id = @groupId AND person_id = @personId
            """,
            new { groupId, personId }, tx) ?? "none";

    private static IResult InvalidInvite() => Results.Problem(statusCode: 404, title: "邀請連結無效或已經重設，請朋友再傳一次");
    public static IResult OwnerOnly(string message) => Results.Problem(statusCode: 403, title: message);

    private sealed record GroupRow(Guid Id, string Name);
    private sealed record ReleasedRow(string DisplayName, Guid? PersonId);
}
