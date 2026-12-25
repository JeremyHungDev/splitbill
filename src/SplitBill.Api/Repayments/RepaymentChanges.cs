using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using SplitBill.Api.Ops;
using static SplitBill.Api.Ops.Changes;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace SplitBill.Api.Repayments;

/// <summary>修改、刪除、復原還款。規則和費用一樣（見 ExpenseChanges）。</summary>
public static class RepaymentChanges
{
    public static IEndpointRouteBuilder MapRepaymentChangeEndpoints(this IEndpointRouteBuilder app)
    {
        var repayment = app.MapGroup("/groups/{groupId:guid}/repayments/{repaymentId:guid}").WithTags("Repayments");
        repayment.MapPut("/", Update).WithName("UpdateRepayment");
        repayment.MapPost("/delete", Delete).WithName("DeleteRepayment");
        repayment.MapPost("/restore", Restore).WithName("RestoreRepayment");
        return app;
    }

    private static async Task<IResult> Update(Guid groupId, Guid repaymentId, UpdateRepaymentRequest request,
        NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json)
    {
        var errors = RepaymentEndpoints.ValidateContent(new CreateRepaymentRequest(request.OpId, request.FromMemberId, request.ToMemberId, request.Amount));
        foreach (var (field, messages) in new VersionedRequest(request.OpId, request.Version).Validate()) errors[field] = messages;
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var (version, fromId, toId, amount) = (request.Version!.Value, request.FromMemberId!.Value, request.ToMemberId!.Value, request.Amount!.Value);
        var payload = JsonSerializer.Serialize(new { groupId, repaymentId, version, fromMemberId = fromId, toMemberId = toId, amount }, JsonSerializerOptions.Web);
        return await Change(groupId, repaymentId, request.OpId!.Value, version, "repayment.update", payload, expectDeleted: false, db, http, json, (old, members) =>
        {
            var problems = RepaymentEndpoints.ValidateMembers(members, fromId, toId, alreadyIn: [old.FromMemberId, old.ToMemberId]);
            if (problems.Count > 0) return (Results.ValidationProblem(problems), old);
            var names = members.ToDictionary(m => m.Id, m => m.DisplayName);
            return (null, old with { FromMemberId = fromId, FromDisplayName = names[fromId], ToMemberId = toId, ToDisplayName = names[toId], Amount = amount });
        });
    }

    private static Task<IResult> Delete(Guid groupId, Guid repaymentId, VersionedRequest request, NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json) =>
        SetDeleted(groupId, repaymentId, request, delete: true, db, http, json);

    private static Task<IResult> Restore(Guid groupId, Guid repaymentId, VersionedRequest request, NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json) =>
        SetDeleted(groupId, repaymentId, request, delete: false, db, http, json);

    private static async Task<IResult> SetDeleted(Guid groupId, Guid repaymentId, VersionedRequest request, bool delete,
        NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json)
    {
        if (request.Validate() is { Count: > 0 } errors)
            return Results.ValidationProblem(errors);
        var version = request.Version!.Value;
        var payload = JsonSerializer.Serialize(new { groupId, repaymentId, version }, JsonSerializerOptions.Web);
        return await Change(groupId, repaymentId, request.OpId!.Value, version, delete ? "repayment.delete" : "repayment.restore", payload, expectDeleted: !delete, db, http, json,
            (old, _) => (null, old with { DeletedAt = delete ? OpLog.TruncateToMicroseconds(DateTimeOffset.UtcNow) : null }));
    }

    /// <summary>apply：從原本的還款算出新的內容（或回傳錯誤）；版本、已離開的人、寫入都在這裡處理。</summary>
    private static Task<IResult> Change(Guid groupId, Guid repaymentId, Guid opId, int version, string opType, string payload, bool expectDeleted,
        NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json,
        Func<RepaymentResponse, List<OpMember>, (IResult? Error, RepaymentResponse Updated)> apply) =>
        Run(db, http, opId, groupId, opType, payload, async (conn, tx) =>
        {
            var members = await LockMembers(conn, tx, groupId);
            // 先鎖再查：連著成員名稱一起 FOR UPDATE 的話，等鎖的期間有人換了付款人，那一列會因為對不上而消失
            await conn.ExecuteAsync("SELECT 1 FROM repayments WHERE id = @repaymentId FOR UPDATE", new { repaymentId }, tx);
            var row = await conn.QuerySingleOrDefaultAsync<RepaymentEndpoints.RepaymentRow>(
                $"{RepaymentEndpoints.RepaymentRow.Select} WHERE r.group_id = @groupId AND r.id = @repaymentId", new { groupId, repaymentId }, tx);
            if (row is null) return Outcome.Fail(Results.Problem(statusCode: 404, title: "找不到這筆還款"));
            var old = row.ToResponse(groupId);
            if (VersionProblem("還款", old.Version, old.DeletedAt is not null, version, expectDeleted) is { } problem)
                return Outcome.Conflict(problem);

            var (error, updated) = apply(old, members);
            if (error is not null) return Outcome.Fail(error);
            updated = updated with { Version = version + 1 };
            if (LeftMemberProblem(members, Effect(old), Effect(updated)) is { } left) return Outcome.Fail(left);

            await conn.ExecuteAsync(
                """
                UPDATE repayments SET from_member_id = @FromMemberId, to_member_id = @ToMemberId, amount = @Amount,
                                      version = @Version, deleted_at = @DeletedAt
                WHERE id = @Id
                """,
                new { updated.Id, updated.FromMemberId, updated.ToMemberId, updated.Amount, updated.Version, DeletedAt = updated.DeletedAt?.UtcDateTime }, tx);
            return Outcome.Ok(JsonSerializer.Serialize(updated, json.Value.SerializerOptions));
        });

    /// <summary>對淨額的影響：付款人加、收款人減。已刪除的沒有影響。</summary>
    private static Dictionary<Guid, long> Effect(RepaymentResponse r) =>
        r.DeletedAt is not null ? [] : new() { [r.FromMemberId] = r.Amount, [r.ToMemberId] = -r.Amount };
}
