using System.Text.Json.Serialization;

namespace SplitBill.Api.Currencies;

/// <summary>用其他幣別付的：原幣金額和匯率（1 單位原幣 = 多少結算幣別）。</summary>
public record ForeignRequest(string? Currency, decimal? Amount, decimal? Rate);

public sealed record Foreign(string Currency, decimal Amount, decimal Rate)
{
    public const decimal MaxAmount = 1_000_000_000_000m;
    public const decimal MaxRate = 1_000_000m;
    private const int AmountDecimals = 2;
    private const int RateDecimals = 10;

    /// <summary>換算成結算幣別的整數，四捨五入。和資料庫的 ck_expenses_foreign 規則相同。</summary>
    [JsonIgnore]
    public long Converted => Convert(Amount, Rate);

    public static long Convert(decimal amount, decimal rate) => (long)decimal.Round(amount * rate, 0, MidpointRounding.AwayFromZero);

    /// <summary>檢查格式並正規化（幣別大寫、去掉小數尾端的 0，3000.50 和 3000.5 視為同內容）。有錯誤時回 null。</summary>
    public static Foreign? Parse(ForeignRequest request, Dictionary<string, string[]> errors)
    {
        var before = errors.Count;
        var currency = ParseCurrency(request.Currency);
        if (currency is null) errors["currency"] = [CurrencyMessage];
        if (request.Amount is not (> 0 and <= MaxAmount) || decimal.Round(request.Amount.Value, AmountDecimals) != request.Amount)
            errors["amount"] = [$"金額要大於 0，最多 {AmountDecimals} 位小數"];
        if (RateProblem(request.Rate) is { } problem) errors["rate"] = [problem];
        if (errors.Count > before) return null;

        var foreign = new Foreign(currency!, Trim(request.Amount!.Value), Trim(request.Rate!.Value));
        if (foreign.Converted is > 0 and <= (long)MaxAmount) return foreign;
        errors["amount"] = [foreign.Converted <= 0 ? "換算後不到 1，請確認金額和匯率" : "換算後的金額太大，請確認匯率"];
        return null;
    }

    public const string CurrencyMessage = "幣別須為 3 碼英文字母（ISO 4217），例如 JPY";

    public static string? ParseCurrency(string? currency) =>
        currency?.Trim().ToUpperInvariant() is { Length: 3 } c && c.All(char.IsAsciiLetter) ? c : null;

    public static string? RateProblem(decimal? rate) =>
        rate is not (> 0 and <= MaxRate) ? "請填匯率（大於 0）"
        : decimal.Round(rate.Value, RateDecimals) != rate ? $"匯率最多 {RateDecimals} 位小數"
        : null;

    /// <summary>去掉小數尾端的 0：資料庫的 NUMERIC 會補滿位數，0.2100000000 → 0.21。</summary>
    public static decimal Trim(decimal value) => value / 1.0000000000000000000000000000m;
}
