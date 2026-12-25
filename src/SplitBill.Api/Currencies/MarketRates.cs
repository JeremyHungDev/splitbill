using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace SplitBill.Api.Currencies;

public sealed record MarketRate(decimal Rate, DateOnly Date);

/// <summary>
/// 每天的市場匯率：github.com/fawazahmed0/exchange-api（免費、不用金鑰，有過去日期的）。
/// 只會送出幣別代碼和日期，沒有金額也沒有使用者資料。查不到就回 null，讓使用者自己填，不影響記帳。
/// </summary>
public sealed class MarketRates(HttpClient http, IMemoryCache cache, ILogger<MarketRates> logger)
{
    private static readonly DateOnly Earliest = new(2024, 3, 6);   // 再早的這個來源沒有
    private static readonly TimeSpan PerRequest = TimeSpan.FromSeconds(4);

    /// <summary>1 單位 from = 多少 to。date 是今天、未來或沒帶時用最新的；那天的查不到也用最新的。</summary>
    public async Task<MarketRate?> Find(string from, string to, DateOnly? date, CancellationToken ct)
    {
        var past = date >= Earliest && date < DateOnly.FromDateTime(DateTime.UtcNow) ? date : null;
        if (past is not null && await Load(from, to, past.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TimeSpan.FromDays(7), ct) is { } rate)
            return rate;
        return await Load(from, to, "latest", TimeSpan.FromHours(3), ct);
    }

    private async Task<MarketRate?> Load(string from, string to, string version, TimeSpan keep, CancellationToken ct)
    {
        var key = $"rate:{from}:{to}:{version}";
        if (cache.TryGetValue(key, out MarketRate? cached)) return cached;

        var file = $"v1/currencies/{from.ToLowerInvariant()}.min.json";
        // 第二個是作者提供的備援
        foreach (var url in new[] { $"https://cdn.jsdelivr.net/npm/@fawazahmed0/currency-api@{version}/{file}", $"https://{version}.currency-api.pages.dev/{file}" })
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(PerRequest);
            try
            {
                using var response = await http.GetAsync(url, timeout.Token);
                if (!response.IsSuccessStatusCode) continue;
                if (Parse(await response.Content.ReadAsStringAsync(timeout.Token), from, to) is not { } rate) continue;
                cache.Set(key, rate, keep);
                return rate;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogWarning("查匯率失敗 {Url}：{Message}", url, ex.Message);
            }
        }
        return null;
    }

    /// <summary>格式：{ "date": "2026-12-24", "jpy": { "twd": 0.20431878, … } }</summary>
    public static MarketRate? Parse(string json, string from, string to)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("date", out var dateText) || dateText.ValueKind != JsonValueKind.String
            || !DateOnly.TryParseExact(dateText.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || !root.TryGetProperty(from.ToLowerInvariant(), out var rates) || rates.ValueKind != JsonValueKind.Object
            || !rates.TryGetProperty(to.ToLowerInvariant(), out var value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDecimal(out var rate)) return null;
        rate = Round(rate);
        return rate is > 0 and <= Foreign.MaxRate ? new MarketRate(rate, date) : null;
    }

    /// <summary>留 5 位有效數字（0.20431878 → 0.20432），畫面上才好讀好改；差不到萬分之一。</summary>
    public static decimal Round(decimal rate)
    {
        if (rate <= 0) return 0;
        var decimals = 4 - (int)Math.Floor(Math.Log10((double)rate));
        return Foreign.Trim(decimal.Round(rate, Math.Clamp(decimals, 0, 10), MidpointRounding.AwayFromZero));
    }
}
