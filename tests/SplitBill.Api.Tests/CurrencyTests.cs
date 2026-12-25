using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using SplitBill.Api.Currencies;

namespace SplitBill.Api.Tests;

public class CurrencyTests
{
    [Theory]
    [InlineData("3000", "0.21", 630)]
    [InlineData("12.5", "32.4", 405)]
    [InlineData("50", "0.21", 11)]       // 10.5：四捨五入，不是銀行家捨入
    [InlineData("1000000", "0.0012345", 1235)]
    public void 換算成整數(string amount, string rate, long expected) =>
        Assert.Equal(expected, Foreign.Convert(decimal.Parse(amount), decimal.Parse(rate)));

    [Theory]
    [InlineData("JP", "100", "0.2", "currency")]
    [InlineData("日圓幣", "100", "0.2", "currency")]
    [InlineData("JPY", "0", "0.2", "amount")]
    [InlineData("JPY", "-5", "0.2", "amount")]
    [InlineData("USD", "1.234", "30", "amount")]
    [InlineData("JPY", "100", "0", "rate")]
    [InlineData("JPY", "100", "2000000", "rate")]
    [InlineData("JPY", "100", "0.00000000001", "rate")]
    [InlineData("JPY", "1", "0.2", "amount")]              // 換算後是 0
    [InlineData("USD", "1000000000000", "30", "amount")]   // 換算後太大
    public void 不合理的內容會擋下(string currency, string amount, string rate, string field)
    {
        var errors = new Dictionary<string, string[]>();
        Assert.Null(Foreign.Parse(new ForeignRequest(currency, decimal.Parse(amount), decimal.Parse(rate)), errors));
        Assert.Equal([field], errors.Keys);
    }

    [Fact]
    public void 沒帶欄位也會擋下()
    {
        var errors = new Dictionary<string, string[]>();
        Assert.Null(Foreign.Parse(new ForeignRequest(null, null, null), errors));
        Assert.Equal(3, errors.Count);
    }

    [Theory]
    [InlineData("0.20431878", "0.20432")]
    [InlineData("32.41789", "32.418")]
    [InlineData("0.000037923456", "0.000037923")]
    [InlineData("26153.42", "26153")]
    [InlineData("1", "1")]
    public void 市場匯率留5位有效數字(string rate, string expected) => Assert.Equal(expected, MarketRates.Round(decimal.Parse(rate)).ToString());

    private const string Json = """{"date":"2026-12-20","jpy":{"twd":0.20473915,"btc":1e-7}}""";

    [Fact]
    public void 讀得懂匯率來源的格式()
    {
        Assert.Equal(new MarketRate(0.20474m, new DateOnly(2026, 12, 20)), MarketRates.Parse(Json, "JPY", "TWD"));
        Assert.Null(MarketRates.Parse(Json, "JPY", "USD"));
        Assert.Null(MarketRates.Parse("[]", "JPY", "TWD"));
        Assert.Null(MarketRates.Parse("""{"date":"x","jpy":{"twd":"0.2"}}""", "JPY", "TWD"));
    }

    private sealed class Source(Func<string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(reply(Asked[^1]));
        }
    }

    private static MarketRates Rates(Source source) => new(new HttpClient(source), new MemoryCache(new MemoryCacheOptions()), NullLogger<MarketRates>.Instance);
    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    [Fact]
    public async Task 過去的日期查那天的而且會記住()
    {
        var source = new Source(_ => Ok(Json));
        var rates = Rates(source);
        for (var i = 0; i < 2; i++) Assert.NotNull(await rates.Find("JPY", "TWD", new DateOnly(2025, 1, 2), TestContext.Current.CancellationToken));
        Assert.Contains("@2025-01-02/", Assert.Single(source.Asked));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2099-01-01")]
    [InlineData("0002-01-01")]   // 日期打到一半
    public async Task 沒有日期或日期不合理時用最新的(string? date)
    {
        var source = new Source(_ => Ok(Json));
        Assert.NotNull(await Rates(source).Find("JPY", "TWD", date is null ? null : DateOnly.Parse(date), TestContext.Current.CancellationToken));
        Assert.Contains("@latest/", Assert.Single(source.Asked));
    }

    [Fact]
    public async Task 第一個來源壞掉就用備援()
    {
        var source = new Source(url => url.Contains("jsdelivr") ? throw new HttpRequestException("斷線") : Ok(Json));
        Assert.NotNull(await Rates(source).Find("JPY", "TWD", null, TestContext.Current.CancellationToken));
        Assert.Equal(2, source.Asked.Count);
    }

    [Fact]
    public async Task 都查不到就回null() =>
        Assert.Null(await Rates(new Source(url => url.Contains("latest") ? Ok("不是 JSON") : new(HttpStatusCode.NotFound))).Find("JPY", "TWD", new DateOnly(2025, 1, 2), TestContext.Current.CancellationToken));
}
