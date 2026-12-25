using SplitBill.Api.Inbox;

namespace SplitBill.Api.Tests;

/// <summary>手機送來的付款通知（店名和金額都是假的）。</summary>
public class PaymentNoticeTests
{
    [Theory]
    [InlineData("LINE錢包\n付款完成\n商店：測試商店\n金額：NT$ 100", "測試商店", 100L)]
    [InlineData("LINE錢包 付款完成 商店：測試商店 金額：NT$ 100", "測試商店", 100L)]            // 擠在同一行
    [InlineData("LINE錢包\r\n付款完成\r\n商店: 測試 咖啡 \r\n金額: NT$1,234\r\n", "測試 咖啡", 1234L)]
    [InlineData("付款完成\n商店：時間咖啡 金額控\n金額：NT$ 55", "時間咖啡 金額控", 55L)]       // 店名裡有欄位的字
    [InlineData("付款完成\n金額：NT$ 100\n商店：測試商店", "測試商店", 100L)]
    [InlineData("付款完成\n商店：７－ＥＬＥＶＥＮ\n金額：ＮＴ＄　３０", "7-ELEVEN", 30L)]        // 全形
    [InlineData("付款完成\n商店：測試商店\n訂單金額：NT$ 100\nLINE POINTS折抵：10\n付款金額：NT$ 90", "測試商店", 90L)]
    [InlineData("付款完成\n商店：測試商店\n如需取消或退款請洽商店\n金額：NT$ 100", "測試商店", 100L)]
    [InlineData("LINE錢包\n付款完成", null, null)]                                               // 通知可能只有這樣
    [InlineData("LINE錢包\n付款完成 NT$ 100", null, 100L)]
    [InlineData("付款完成\n商店：\n金額：NT$ 100", null, 100L)]
    public void 付款完成(string text, string? merchant, long? amount) =>
        Assert.Equal(new PaymentNotice(merchant, amount), PaymentNotice.Parse(text));

    [Theory]
    [InlineData("付款完成\n商店：東京商店\n金額：JPY 1,000")]
    [InlineData("付款完成\n商店：東京商店\n金額：¥1,000")]
    [InlineData("付款完成\n商店：美國商店\n金額：US$ 12")]
    [InlineData("付款完成\n商店：測試商店\n金額：NT$ 10.5")]
    [InlineData("付款完成\n商店：測試商店\n金額：NT$ 0")]
    [InlineData("付款完成\n商店：測試商店\n金額：NT$ 99999999999999999999999999999999999")]
    public void 看不懂或不是台幣的金額留空(string text) => Assert.Null(PaymentNotice.Parse(text)!.Amount);

    [Theory]
    [InlineData("")]
    [InlineData("小明\n晚餐吃什麼？")]
    [InlineData("LINE錢包\n付款失敗\n商店：測試商店\n金額：NT$ 100")]
    [InlineData("LINE錢包\n退款完成\n商店：測試商店\n金額：NT$ 100\n原交易付款完成")]
    [InlineData("LINE錢包\n您有一筆尚未付款完成的訂單")]
    public void 不是付款完成就不收(string text) => Assert.Null(PaymentNotice.Parse(text));

    [Fact]
    public void 店名太長會截短而且不會切壞表情符號()
    {
        var name = PaymentNotice.Parse($"付款完成\n商店：{new string('店', 99)}🍜🍜\n金額：NT$ 1")!.Merchant!;
        Assert.Equal(new string('店', 99), name);
    }

    [Fact]
    public void 控制字元會拿掉() => Assert.Equal("付款完成\n商店:A\"B", PaymentNotice.Clean("付款完成\0\n\n  商店：A\"B\u0007 "));

    [Theory]
    [InlineData("{\"title\":\"LINE錢包\",\"text\":\"付款完成\\n商店：\\\"A\\\"\"}", "LINE錢包\n付款完成\n商店：\"A\"")]
    [InlineData("{\"text\":\"付款完成\",\"title\":\"\"}", "付款完成")]
    [InlineData("{\"title\":null,\"text\":5}", "")]
    [InlineData("{}", "")]
    [InlineData("", null)]
    [InlineData("付款完成", null)]
    [InlineData("[\"付款完成\"]", null)]
    [InlineData("{\"text\":\"\\ud800\"}", null)]
    public void iPhone送來的JSON(string body, string? text) => Assert.Equal(text, InboxEndpoints.TextFromJson(body));

    [Theory]
    [InlineData("LINE錢包\nSplitBill 測試，不是真的付款\nSplitBill 測試，不是真的付款", true)]   // inbox.js 的 TEST_NOTICE
    [InlineData("{not_title}\n{notification}\n{not_text_big}", true)]                          // 在 MacroDroid 手動執行
    [InlineData("\n\n", true)]
    [InlineData("LINE錢包\n優惠券來囉", false)]
    [InlineData("LINE錢包\n付款完成\n商店：A", false)]
    public void 測試通知(string text, bool isTest)
    {
        Assert.Equal(isTest, PaymentNotice.IsTest(text));
        if (isTest) Assert.Null(PaymentNotice.Parse(text));
    }

    [Fact]
    public void 重複的行和手機沒換掉的變數會拿掉() =>
        Assert.Equal("LINE錢包\n付款完成\n商店:A", PaymentNotice.Clean("LINE錢包\n付款完成\n付款完成\n商店：A\n{not_text_big}"));

    [Theory]
    [InlineData("1798189200000", 1798189200000)]    // 正常
    [InlineData("1797757200000", 1797757200000)]    // 5 天前重送
    [InlineData("1700000000000", 1798189260000)]    // 太久以前
    [InlineData("1899999999999", 1798189260000)]    // 未來
    [InlineData("[system_time_ms]", 1798189260000)] // 手機沒把變數換掉
    [InlineData(null, 1798189260000)]
    [InlineData("99999999999999999999999", 1798189260000)]
    public void 通知時間不合理就用現在(string? at, long expected) =>
        Assert.Equal(expected, InboxEndpoints.OccurredAt(at, DateTimeOffset.FromUnixTimeMilliseconds(1798189260000)).ToUnixTimeMilliseconds());
}
