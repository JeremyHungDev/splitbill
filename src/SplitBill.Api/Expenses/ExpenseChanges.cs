using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using SplitBill.Api.Currencies;
using SplitBill.Api.Ops;
using static SplitBill.Api.Ops.Changes;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace SplitBill.Api.Expenses;

/// <summary>修改、刪除、復原費用。群組裡的人都可以做，誰做的記在 ops。刪除只標記 deleted_at，分攤留著，復原時照原樣回來。</summary>
public static class ExpenseChanges
{
    public static IEndpointRouteBuilder MapExpenseChangeEndpoints(this IEndpointRouteBuilder app)
    {
        var expense = app.MapGroup("/groups/{groupId:guid}/expenses/{expenseId:guid}").WithTags("Expenses");
        expense.MapPut("/", Update).WithName("UpdateExpense");
        expense.MapPost("/delete", Delete).WithName("DeleteExpense");
        expense.MapPost("/restore", Restore).WithName("RestoreExpense");
        return app;
    }

    /// <summary>整筆換成新的內容（沒帶的選填欄位會清空），所以時間也要帶。</summary>
    private static async Task<IResult> Update(Guid groupId, Guid expenseId, UpdateExpenseRequest request,
        NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json)
    {
        var (input, errors) = ExpenseEndpoints.ValidateContent(new CreateExpenseRequest(request.OpId, request.PayerId, request.Amount,
            request.ParticipantIds, request.OccurredAt, request.OccurredTz, request.ReceiptId, request.Description, Foreign: request.Foreign));
        foreach (var (field, messages) in new VersionedRequest(request.OpId, request.Version).Validate()) errors[field] = messages;
        if (request.OccurredAt is null) errors["occurredAt"] = ["消費時間必填"];
        if (string.IsNullOrWhiteSpace(request.OccurredTz)) errors["occurredTz"] = ["occurredTz 必填"];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var version = request.Version!.Value;
        var payload = $$"""{"expenseId":"{{expenseId}}","version":{{version}},"content":{{input.ToPayload(groupId)}}}""";
        return await Run(db, http, input.OpId, groupId, "expense.update", payload, async (conn, tx) =>
        {
            var members = await LockMembers(conn, tx, groupId);
            var old = await Load(conn, tx, groupId, expenseId);
            if (old is null) return Outcome.Fail(NotFound());
            if (VersionProblem("費用", old.Version, old.DeletedAt is not null, version, expectDeleted: false) is { } problem)
                return Outcome.Conflict(problem);

            // 原本就在這筆費用裡的人，離開了也可以留著（只改說明時很常見）；金額有沒有變由下面的 LeftMemberProblem 檢查
            var alreadyIn = old.Splits.Select(s => s.MemberId).Append(old.PayerId).ToHashSet();
            var contentErrors = await ExpenseEndpoints.ValidateMembers(conn, tx, groupId, input, members, alreadyIn);
            if (ExpenseEndpoints.ForeignProblem(input, old.Currency) is { } foreignProblem) contentErrors["currency"] = [foreignProblem];
            if (contentErrors.Count > 0) return Outcome.Fail(Results.ValidationProblem(contentErrors));

            var updated = ExpenseEndpoints.WithContent(old, input, members) with { Version = version + 1 };
            if (LeftMemberProblem(members, Effect(old), Effect(updated)) is { } left) return Outcome.Fail(left);

            await conn.ExecuteAsync(
                """
                UPDATE expenses SET payer_id = @PayerId, amount = @Amount, version = @Version, occurred_at = @OccurredAt,
                                    occurred_tz = @OccurredTz, receipt_id = @ReceiptId, description = @Description,
                                    original_currency = @ForeignCurrency, original_amount = @ForeignAmount, exchange_rate = @ForeignRate
                WHERE id = @Id
                """,
                new
                {
                    updated.Id, updated.PayerId, updated.Amount, updated.Version, OccurredAt = updated.OccurredAt.UtcDateTime,
                    updated.OccurredTz, updated.ReceiptId, updated.Description,
                    ForeignCurrency = updated.Foreign?.Currency, ForeignAmount = updated.Foreign?.Amount, ForeignRate = updated.Foreign?.Rate,
                }, tx);
            await conn.ExecuteAsync("DELETE FROM expense_splits WHERE expense_id = @expenseId", new { expenseId }, tx);
            await ExpenseEndpoints.InsertSplits(conn, tx, updated);
            return Outcome.Ok(JsonSerializer.Serialize(updated, json.Value.SerializerOptions));
        });
    }

    private static Task<IResult> Delete(Guid groupId, Guid expenseId, VersionedRequest request, NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json) =>
        SetDeleted(groupId, expenseId, request, delete: true, db, http, json);

    private static Task<IResult> Restore(Guid groupId, Guid expenseId, VersionedRequest request, NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json) =>
        SetDeleted(groupId, expenseId, request, delete: false, db, http, json);

    private static async Task<IResult> SetDeleted(Guid groupId, Guid expenseId, VersionedRequest request, bool delete,
        NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json)
    {
        if (request.Validate() is { Count: > 0 } errors)
            return Results.ValidationProblem(errors);

        var version = request.Version!.Value;
        var payload = JsonSerializer.Serialize(new { groupId, expenseId, version }, JsonSerializerOptions.Web);
        return await Run(db, http, request.OpId!.Value, groupId, delete ? "expense.delete" : "expense.restore", payload, async (conn, tx) =>
        {
            var members = await LockMembers(conn, tx, groupId);
            var old = await Load(conn, tx, groupId, expenseId);
            if (old is null) return Outcome.Fail(NotFound());
            if (VersionProblem("費用", old.Version, old.DeletedAt is not null, version, expectDeleted: !delete) is { } problem)
                return Outcome.Conflict(problem);

            var updated = old with
            {
                Version = version + 1,
                DeletedAt = delete ? OpLog.TruncateToMicroseconds(DateTimeOffset.UtcNow) : null,
            };
            if (LeftMemberProblem(members, Effect(old), Effect(updated)) is { } left) return Outcome.Fail(left);

            await conn.ExecuteAsync("UPDATE expenses SET version = @Version, deleted_at = @DeletedAt WHERE id = @Id",
                new { updated.Id, updated.Version, DeletedAt = updated.DeletedAt?.UtcDateTime }, tx);
            return Outcome.Ok(JsonSerializer.Serialize(updated, json.Value.SerializerOptions));
        });
    }

    /// <summary>把群組裡這個幣別的費用都換成新的匯率並重新分攤。已刪除的不動，復原時照原本的匯率回來。</summary>
    internal static async Task<(IResult? Error, List<RecalculatedExpense> Expenses)> Recalculate(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid groupId, string currency, decimal rate, List<OpMember> members)
    {
        var rows = (await conn.QueryAsync<ExpenseEndpoints.ExpenseRow>(
            $"""
            {ExpenseEndpoints.ExpenseRow.Select}
            WHERE e.group_id = @groupId AND e.original_currency = @currency AND e.deleted_at IS NULL AND e.exchange_rate <> @rate
            ORDER BY e.id FOR UPDATE OF e
            """,
            new { groupId, currency, rate }, tx)).ToList();

        var done = new List<RecalculatedExpense>();
        Dictionary<Guid, long> before = [], after = [];
        foreach (var old in await ExpenseEndpoints.WithSplits(conn, tx, groupId, rows))
        {
            var foreign = old.Foreign! with { Rate = rate };
            if (foreign.Converted is <= 0 or > (long)Foreign.MaxAmount)
                return (Results.ValidationProblem(new Dictionary<string, string[]> { ["rate"] = ["用這個匯率，有費用換算後會不到 1 或太大，請確認"] }), []);
            var updated = old with
            {
                Version = old.Version + 1,
                Amount = foreign.Converted,
                Foreign = foreign,
                Splits = ExpenseEndpoints.Split(foreign.Converted, old.Splits.Select(s => s.MemberId), old.PayerId, members),
            };
            foreach (var (id, net) in Effect(old)) before[id] = before.GetValueOrDefault(id) + net;
            foreach (var (id, net) in Effect(updated)) after[id] = after.GetValueOrDefault(id) + net;

            await conn.ExecuteAsync("UPDATE expenses SET amount = @Amount, exchange_rate = @rate, version = @Version WHERE id = @Id",
                new { updated.Id, updated.Amount, rate, updated.Version }, tx);
            await conn.ExecuteAsync("DELETE FROM expense_splits WHERE expense_id = @Id", new { updated.Id }, tx);
            await ExpenseEndpoints.InsertSplits(conn, tx, updated);
            done.Add(new RecalculatedExpense(updated.Id, updated.Version, old.Foreign!.Rate, old.Amount, updated.Amount));
        }
        return (LeftMemberProblem(members, before, after), done);
    }

    /// <summary>這筆費用對每個人淨額的影響：付款人加上金額，每位參與者減去分攤。已刪除的沒有影響。</summary>
    public static Dictionary<Guid, long> Effect(ExpenseResponse expense)
    {
        var effect = new Dictionary<Guid, long>();
        if (expense.DeletedAt is not null) return effect;
        effect[expense.PayerId] = expense.Amount;
        foreach (var s in expense.Splits) effect[s.MemberId] = effect.GetValueOrDefault(s.MemberId) - s.Share;
        return effect;
    }

    // FOR UPDATE：同一筆費用的修改排隊執行，後到的會看到新的版本
    private static async Task<ExpenseResponse?> Load(NpgsqlConnection conn, NpgsqlTransaction tx, Guid groupId, Guid expenseId)
    {
        var rows = (await conn.QueryAsync<ExpenseEndpoints.ExpenseRow>(
            $"{ExpenseEndpoints.ExpenseRow.Select} WHERE e.group_id = @groupId AND e.id = @expenseId FOR UPDATE OF e",
            new { groupId, expenseId }, tx)).ToList();
        return (await ExpenseEndpoints.WithSplits(conn, tx, groupId, rows)).SingleOrDefault();
    }

    private static IResult NotFound() => Results.Problem(statusCode: 404, title: "找不到這筆費用");
}
