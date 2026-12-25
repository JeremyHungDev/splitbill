using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using SplitBill.Api.Expenses;
using SplitBill.Api.Ops;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace SplitBill.Api.Currencies;

/// <param name="Rate">1 單位這個幣別 = 多少結算幣別</param>
/// <param name="Source">group：群組自己訂的；market：市場匯率</param>
/// <param name="Date">市場匯率是哪一天的</param>
public record RateResponse(string Currency, decimal Rate, string Source, DateOnly? Date);

/// <param name="Rate">null = 不再用自己訂的，之後新增的費用改用市場匯率（已經記的不變）</param>
public record SetRateRequest(Guid? OpId, decimal? Rate);

public record RecalculatedExpense(Guid Id, int Version, decimal OldRate, long OldAmount, long Amount);

public record SetRateResponse(string Currency, decimal? Rate, IReadOnlyList<RecalculatedExpense> Recalculated);

public static class RateEndpoints
{
    public static IEndpointRouteBuilder MapRateEndpoints(this IEndpointRouteBuilder app)
    {
        var rates = app.MapGroup("/groups/{groupId:guid}/rates/{currency}").WithTags("Rates");
        rates.MapGet("/", GetRate).WithName("GetRate");
        rates.MapPut("/", SetRate).WithName("SetRate");
        return app;
    }

    /// <summary>記帳時要帶入的匯率：群組有訂就用群組的，否則用 date 那天的市場匯率。查不到回 503，讓使用者自己填。</summary>
    private static async Task<IResult> GetRate(Guid groupId, string currency, DateOnly? date, NpgsqlDataSource db, MarketRates market, CancellationToken ct)
    {
        string groupCurrency;
        decimal? custom;
        await using (var conn = await db.OpenConnectionAsync(ct))   // 先還連線再連外，不要占著等
        {
            groupCurrency = await GroupCurrency(conn, null, groupId);
            if (CurrencyProblem(currency, groupCurrency, out currency) is { } problem) return problem;
            custom = await conn.ExecuteScalarAsync<decimal?>(
                "SELECT rate FROM group_rates WHERE group_id = @groupId AND currency = @currency", new { groupId, currency });
        }
        if (custom is { } rate) return Results.Ok(new RateResponse(currency, Foreign.Trim(rate), "group", null));
        return await market.Find(currency, groupCurrency, date, ct) is { } found
            ? Results.Ok(new RateResponse(currency, found.Rate, "market", found.Date))
            : Results.Problem(statusCode: 503, title: "查不到匯率，請自己填");
    }

    /// <summary>訂群組的匯率：這個幣別的費用全部用它重算並重新分攤，之後新增的也預設用它。要嘛全部改好，要嘛都不改。</summary>
    private static async Task<IResult> SetRate(Guid groupId, string currency, SetRateRequest request,
        NpgsqlDataSource db, HttpContext http, IOptions<HttpJsonOptions> json)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.OpId is null || request.OpId == Guid.Empty) errors["opId"] = ["opId 必填（由客戶端產生的 UUID）"];
        if (request.Rate is not null && Foreign.RateProblem(request.Rate) is { } rateProblem) errors["rate"] = [rateProblem];
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        await using (var conn = await db.OpenConnectionAsync())
            if (CurrencyProblem(currency, await GroupCurrency(conn, null, groupId), out currency) is { } problem) return problem;

        decimal? rate = request.Rate is { } r ? Foreign.Trim(r) : null;
        var payload = JsonSerializer.Serialize(new { groupId, currency, rate }, JsonSerializerOptions.Web);
        return await Changes.Run(db, http, request.OpId!.Value, groupId, rate is null ? "rate.clear" : "rate.set", payload, async (conn, tx) =>
        {
            if (rate is not { } newRate)
            {
                await conn.ExecuteAsync("DELETE FROM group_rates WHERE group_id = @groupId AND currency = @currency", new { groupId, currency }, tx);
                return Changes.Outcome.Ok(JsonSerializer.Serialize(new SetRateResponse(currency, null, []), json.Value.SerializerOptions));
            }

            var members = await Changes.LockMembers(conn, tx, groupId);
            // 先寫這一列：兩個人同時訂同一個幣別時排隊，後到的重算後到的匯率
            await conn.ExecuteAsync(
                """
                INSERT INTO group_rates (group_id, currency, rate) VALUES (@groupId, @currency, @newRate)
                ON CONFLICT (group_id, currency) DO UPDATE SET rate = EXCLUDED.rate, updated_at = now()
                """,
                new { groupId, currency, newRate }, tx);

            var recalculated = await ExpenseChanges.Recalculate(conn, tx, groupId, currency, newRate, members);
            if (recalculated.Error is { } error) return Changes.Outcome.Fail(error);
            return Changes.Outcome.Ok(JsonSerializer.Serialize(new SetRateResponse(currency, newRate, recalculated.Expenses), json.Value.SerializerOptions));
        });
    }

    // AccessMiddleware 已經確認群組存在
    internal static async Task<string> GroupCurrency(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid groupId) =>
        (await conn.QuerySingleAsync<string>("SELECT currency FROM groups WHERE id = @groupId", new { groupId }, tx)).Trim();

    private static IResult? CurrencyProblem(string text, string groupCurrency, out string currency)
    {
        currency = Foreign.ParseCurrency(text) ?? "";
        var message = currency == "" ? Foreign.CurrencyMessage : currency == groupCurrency ? $"{currency} 就是這個群組的結算幣別，不用匯率" : null;
        return message is null ? null : Results.ValidationProblem(new Dictionary<string, string[]> { ["currency"] = [message] });
    }
}
