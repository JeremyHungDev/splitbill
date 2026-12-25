using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using SplitBill.Api.Identity;
using SplitBill.Api.Ops;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace SplitBill.Api.Repayments;

/// <summary>還款：成員之間實際付錢。不檢查金額有沒有超過欠款：多付的部分會變成對方欠他，記反了也可以反向再記一筆更正。</summary>
public static class RepaymentEndpoints
{
    private const string OpType = "repayment.create";
    private const int SchemaVersion = 1;

    public static IEndpointRouteBuilder MapRepaymentEndpoints(this IEndpointRouteBuilder app)
    {
        var repayments = app.MapGroup("/groups/{groupId:guid}/repayments").WithTags("Repayments");
        repayments.MapPost("/", CreateRepayment).WithName("CreateRepayment");
        repayments.MapGet("/", ListRepayments).WithName("ListRepayments");
        return app;
    }

    private static async Task<IResult> CreateRepayment(
        Guid groupId, CreateRepaymentRequest request, NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> jsonOptions)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.OpId is null || request.OpId == Guid.Empty)
            errors["opId"] = ["opId 必填（由客戶端產生的 UUID）"];
        if (request.FromMemberId is null)
            errors["fromMemberId"] = ["付款人必填"];
        if (request.ToMemberId is null)
            errors["toMemberId"] = ["收款人必填"];
        else if (request.ToMemberId == request.FromMemberId)
            errors["toMemberId"] = ["付款人和收款人不能是同一個人"];
        if (request.Amount is null or <= 0)
            errors["amount"] = ["金額必須是正整數"];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var (opId, fromId, toId, amount) = (request.OpId!.Value, request.FromMemberId!.Value, request.ToMemberId!.Value, request.Amount!.Value);
        var payload = JsonSerializer.Serialize(new { groupId, fromMemberId = fromId, toMemberId = toId, amount }, JsonSerializerOptions.Web);
        var payloadHash = OpLog.Hash(payload);

        await using var conn = await db.OpenConnectionAsync();
        if (await OpLog.FindOp(conn, opId) is { } existing)
            return OpLog.ReplayOrConflict(existing, payloadHash, http);

        await using var tx = await conn.BeginTransactionAsync();
        var currency = await conn.QuerySingleOrDefaultAsync<string>(
            "SELECT currency FROM groups WHERE id = @groupId", new { groupId }, tx);
        if (currency is null)
            return Results.Problem(statusCode: 404, title: "找不到群組");

        // FOR KEY SHARE：記錄期間成員不能離開（見 MemberEndpoints.Leave）
        var members = (await conn.QueryAsync<MemberRow>(
            """
            SELECT id, display_name AS DisplayName, left_at IS NOT NULL AS HasLeft FROM group_members
            WHERE group_id = @groupId AND id IN (@fromId, @toId) ORDER BY id FOR KEY SHARE
            """,
            new { groupId, fromId, toId }, tx)).ToDictionary(m => m.Id);
        foreach (var (field, id) in new[] { ("fromMemberId", fromId), ("toMemberId", toId) })
        {
            if (!members.TryGetValue(id, out var member)) errors[field] = ["不是這個群組的成員"];
            else if (member.HasLeft) errors[field] = [$"{member.DisplayName} 已經離開群組"];
        }
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var repayment = new RepaymentResponse(
            Guid.CreateVersion7(), groupId, opId, fromId, members[fromId].DisplayName, toId, members[toId].DisplayName,
            amount, currency.Trim(), OpLog.TruncateToMicroseconds(DateTimeOffset.UtcNow));
        var resultJson = JsonSerializer.Serialize(repayment, jsonOptions.Value.SerializerOptions);

        if (!await OpLog.TryInsert(conn, tx, opId, groupId, OpType, SchemaVersion, payload, resultJson, http.GetPerson().PersonId))
        {
            await tx.RollbackAsync();
            var winner = await OpLog.FindOp(conn, opId) ?? throw new InvalidOperationException("op 衝突後卻讀不到既有紀錄");
            return OpLog.ReplayOrConflict(winner, payloadHash, http);
        }
        await conn.ExecuteAsync(
            """
            INSERT INTO repayments (id, group_id, op_id, from_member_id, to_member_id, amount, created_at)
            VALUES (@Id, @GroupId, @OpId, @FromMemberId, @ToMemberId, @Amount, @CreatedAt)
            """,
            new { repayment.Id, repayment.GroupId, repayment.OpId, repayment.FromMemberId, repayment.ToMemberId, repayment.Amount, CreatedAt = repayment.CreatedAt.UtcDateTime },
            tx);
        await tx.CommitAsync();
        return Results.Text(resultJson, "application/json; charset=utf-8", Encoding.UTF8, 201);
    }

    /// <summary>還款紀錄，新到舊。limit：1–200，預設 50。</summary>
    private static async Task<IResult> ListRepayments(Guid groupId, int? limit, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        var currency = await conn.QuerySingleOrDefaultAsync<string>(
            "SELECT currency FROM groups WHERE id = @groupId", new { groupId });
        if (currency is null)
            return Results.Problem(statusCode: 404, title: "找不到群組");

        var rows = await conn.QueryAsync<RepaymentRow>(
            """
            SELECT r.id, r.op_id AS OpId, r.from_member_id AS FromId, f.display_name AS FromName,
                   r.to_member_id AS ToId, t.display_name AS ToName, r.amount, r.created_at AS CreatedAt
            FROM repayments r
            JOIN group_members f ON f.id = r.from_member_id
            JOIN group_members t ON t.id = r.to_member_id
            WHERE r.group_id = @groupId
            ORDER BY r.created_at DESC, r.id DESC
            LIMIT @take
            """,
            new { groupId, take = Math.Clamp(limit ?? 50, 1, 200) });
        return Results.Ok(rows.Select(r => new RepaymentResponse(
            r.Id, groupId, r.OpId, r.FromId, r.FromName, r.ToId, r.ToName, r.Amount, currency.Trim(), r.CreatedAt)));
    }

    private sealed record MemberRow(Guid Id, string DisplayName, bool HasLeft);

    private sealed record RepaymentRow(
        Guid Id, Guid OpId, Guid FromId, string FromName, Guid ToId, string ToName, long Amount, DateTime CreatedAt);
}
