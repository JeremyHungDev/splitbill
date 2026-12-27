using SplitBill.Api.Receipts;

namespace SplitBill.Api.Tests;

/// <summary>照片文字辨識結果的檢查與合併（不需要 Ollama）。統編都是公開的營業人統編或假資料。</summary>
public class ReceiptTextTests
{
    [Theory]
    [InlineData("95412002", true)]
    [InlineData("13747184", true)]
    [InlineData("89145269", true)]
    [InlineData("12345675", true)]
    [InlineData("95412003", false)]    // 讀錯一個數字
    [InlineData("1234567", false)]
    [InlineData("1234567A", false)]
    public void Validates_ban_checksum(string ban, bool expected)
    {
        Assert.Equal(expected, ReceiptTextReader.IsValidBan(ban));
    }

    [Fact]
    public void Ban_with_seven_in_the_seventh_digit_accepts_either_rule()
    {
        // 第 7 位是 7：乘積 28 → 2+8 = 10，可以算成 1 或 0
        Assert.True(ReceiptTextReader.IsValidBan("10458574"));
    }

    [Theory]
    [InlineData("qwen3-vl:8b-instruct-q8_0", false)]
    [InlineData("glm-5.3-flash:cloud", true)]
    [InlineData("gpt-oss:120b-cloud", true)]
    public void Detects_cloud_models(string model, bool expected)
    {
        Assert.Equal(expected, ReceiptTextReader.IsCloudModel(model));
    }

    [Fact]
    public void Normalizes_model_output()
    {
        var text = ReceiptTextReader.Normalize(
            new RawReceiptText(" 測試洗車坊 ", "xy-87654321", "2026/11/01 10:38:51", "0903", 250, "1234 5675", "twd"));

        Assert.Equal("測試洗車坊", text.StoreName);
        Assert.Equal("XY87654321", text.InvoiceNumber);
        Assert.Equal(new DateTime(2026, 11, 1, 10, 38, 51), text.IssuedAt);
        Assert.Equal("0903", text.RandomCode);
        Assert.Equal(250, text.TotalAmount);
        Assert.Equal("12345675", text.SellerBan);
        Assert.Equal("TWD", text.Currency);
        Assert.Empty(text.Warnings);
    }

    [Fact]
    public void Drops_values_with_wrong_format_instead_of_guessing()
    {
        var text = ReceiptTextReader.Normalize(
            new RawReceiptText("電子發票證明聯", "X87654321", "去年", "12", -5, "12345678", "日圓"));

        Assert.Null(text.StoreName);
        Assert.Null(text.InvoiceNumber);
        Assert.Null(text.IssuedAt);
        Assert.Null(text.RandomCode);
        Assert.Null(text.TotalAmount);
        Assert.Null(text.SellerBan);
        Assert.Null(text.Currency);
        Assert.Contains(text.Warnings, w => w.Contains("檢查碼"));
    }

    private static EInvoice Qr(string number = "XY87654321", long total = 250, string seller = "12345675") =>
        new(number, new DateOnly(2026, 11, 1), "0903", 238, total, null, seller, 1, 1, 1, true, [], []);

    private static ReceiptText Text(string? store = "測試洗車坊", string? number = "XY87654321", DateTime? at = null,
        long? total = 250, string? seller = "12345675") =>
        new(store, number, at ?? new DateTime(2026, 11, 1, 10, 38, 51), "0903", total, seller, null, []);

    [Fact]
    public void Summary_takes_amounts_from_qr_and_store_and_time_from_text()
    {
        var s = ReceiptSummary.Build(Qr(), Text());

        Assert.Equal("qr+text", s.Source);
        Assert.Equal("測試洗車坊", s.MerchantName);
        Assert.Equal("XY87654321", s.InvoiceNumber);
        Assert.Equal(250, s.TotalAmount);
        Assert.Equal("12345675", s.SellerBan);
        Assert.Equal(new DateOnly(2026, 11, 1), s.IssuedOn);
        Assert.Equal(new DateTime(2026, 11, 1, 10, 38, 51), s.IssuedAt);
        Assert.Empty(s.Warnings);
    }

    [Fact]
    public void Summary_prefers_qr_and_warns_when_text_disagrees()
    {
        var s = ReceiptSummary.Build(Qr(), Text(number: "XY87654320", total: 260, at: new DateTime(2026, 11, 2, 9, 0, 0)));

        Assert.Equal("XY87654321", s.InvoiceNumber);
        Assert.Equal(250, s.TotalAmount);
        Assert.Equal(new DateOnly(2026, 11, 1), s.IssuedOn);
        Assert.Null(s.IssuedAt);       // 日期對不上，時間不帶
        Assert.Equal(3, s.Warnings.Count);
    }

    [Fact]
    public void Summary_uses_text_only_when_qr_is_unreadable()
    {
        var s = ReceiptSummary.Build(null, Text());

        Assert.Equal("text", s.Source);
        Assert.Equal("XY87654321", s.InvoiceNumber);
        Assert.Equal(250, s.TotalAmount);
        Assert.Equal(new DateTime(2026, 11, 1, 10, 38, 51), s.IssuedAt);
    }

    [Fact]
    public void Summary_from_qr_only_has_seller_ban_but_no_store_name()
    {
        var s = ReceiptSummary.Build(Qr(), null);

        Assert.Equal("qr", s.Source);
        Assert.Null(s.MerchantName);   // 介面上顯示統編，讓使用者自己填店名
        Assert.Equal("12345675", s.SellerBan);
        Assert.Null(s.IssuedAt);
    }

    [Fact]
    public void Foreign_ticket_keeps_its_currency_and_a_hidden_price_stays_empty()
    {
        // 日本新幹線：乘車券的金額印成 ¥***，特急券有印
        var invoices = ReceiptInvoice.Match([], [
            ReceiptTextReader.Normalize(new RawReceiptText("乗車券 東京山手線内→越後湯沢", null, "2025-04-04 06:14:00", null, null, null, "JPY")),
            ReceiptTextReader.Normalize(new RawReceiptText("新幹線特急券 上野→越後湯沢", null, "2025-04-04 06:14:00", null, 3370, null, "JPY")),
        ]);

        Assert.Equal(new decimal?[] { null, 3370m }, invoices.Select(i => i.Summary.TotalAmount));
        Assert.All(invoices, i => Assert.Equal("JPY", i.Summary.Currency));
        Assert.Equal(new DateTime(2025, 4, 4, 6, 14, 0), invoices[1].Summary.IssuedAt);
    }

    [Theory]
    [InlineData("2026-11-06 19:30:00", null)]                       // 沒印購票日期，模型填了活動日期
    [InlineData("2026-12-01", null)]                                // 比活動還晚，不可能是購票日期
    [InlineData("2026-09-01 12:00:00", "2026-09-01T12:00:00")]
    [InlineData(null, null)]
    public void Event_ticket_date_is_not_the_purchase_date(string? issuedAt, string? expected)
    {
        var summary = ReceiptSummary.Build(null, ReceiptTextReader.Normalize(
            new RawReceiptText("某某演唱會", null, issuedAt, null, 1950, null, "TWD", "2026-11-06 19:30:00")));

        Assert.Equal(new DateOnly(2026, 11, 6), summary.EventOn);
        Assert.Equal(expected is null ? null : DateTime.Parse(expected), summary.IssuedAt);
        Assert.Equal(expected is null ? null : DateOnly.FromDateTime(DateTime.Parse(expected)), summary.IssuedOn);
    }

    [Fact]
    public void Taiwan_invoice_never_has_an_event_date()
    {
        var text = ReceiptTextReader.Normalize(
            new RawReceiptText("便利商店", "XY87654321", "2026-11-01 10:38:51", null, 250, null, "TWD", "2026-11-01 10:38:51"));

        Assert.Null(text.EventAt);
        Assert.NotNull(text.IssuedAt);
    }

    [Theory]
    [InlineData(12.5, "USD", null, "12.5")]
    [InlineData(1234.56, "EUR", null, "1234.56")]
    [InlineData(12.5, null, null, "12.5")]              // 看不出幣別：照票面，由使用者選
    [InlineData(12.505, "USD", null, null)]             // 最多兩位小數
    [InlineData(12.5, "TWD", null, null)]               // 台幣沒有小數：讀錯了，留空
    [InlineData(12.5, null, "XY87654321", null)]        // 台灣發票
    [InlineData(1.5, "JPY", null, null)]
    [InlineData(3370, "JPY", null, "3370")]
    [InlineData(1e30, "USD", null, null)]
    public void Keeps_cents_only_for_currencies_that_have_them(double amount, string? currency, string? invoice, string? expected)
    {
        var text = ReceiptTextReader.Normalize(new RawReceiptText("Cafe", invoice, null, null, amount, null, currency));

        Assert.Equal(expected, text.TotalAmount?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Taiwan_invoice_is_always_twd()
    {
        Assert.Equal("TWD", ReceiptSummary.Build(Qr(), null).Currency);
        Assert.Equal("TWD", ReceiptSummary.Build(Qr(), Text() with { Currency = "JPY" }).Currency);
        Assert.Equal("TWD", ReceiptSummary.Build(null, Text()).Currency);                    // 有發票號碼
        Assert.Null(ReceiptSummary.Build(null, Text(number: null)).Currency);                // 看不出來：由使用者選
    }

    // ---------- 一張照片多張發票：文字結果對到 QR 發票 ----------

    [Fact]
    public void Matches_text_to_qr_invoices_by_invoice_number_regardless_of_order()
    {
        var invoices = ReceiptInvoice.Match(
            [Qr("XY87654321", 250), Qr("XY87654322", 150)],
            [Text("第二家", "XY87654322", total: 150), Text("第一家", "XY87654321")]);

        Assert.Equal(["第一家", "第二家"], invoices.Select(i => i.Summary.MerchantName));
        Assert.All(invoices, i => Assert.Equal("qr+text", i.Summary.Source));
    }

    [Fact]
    public void Matches_by_unique_total_when_invoice_number_was_misread()
    {
        var invoices = ReceiptInvoice.Match(
            [Qr("XY87654321", 250), Qr("XY87654322", 150)],
            [Text("第二家", "XY87654399", total: 150), Text("第一家", number: null)]);

        Assert.Equal(["第一家", "第二家"], invoices.Select(i => i.Summary.MerchantName));
        Assert.Equal("XY87654322", invoices[1].Summary.InvoiceNumber);     // 以 QR 為準
        Assert.Contains(invoices[1].Summary.Warnings, w => w.Contains("XY87654399"));
    }

    [Fact]
    public void Text_without_a_matching_qr_invoice_becomes_its_own_invoice()
    {
        // 第二張的 QR 褪色讀不到：只有照片文字
        var invoices = ReceiptInvoice.Match(
            [Qr("XY87654321", 250)],
            [Text("第一家"), Text("加油站", "XY11112222", total: 131, seller: "13747184"), Text(null, null, total: null) with { IssuedAt = null }]);

        Assert.Equal(2, invoices.Count);                         // 全空的那筆丟掉
        Assert.Equal("qr+text", invoices[0].Summary.Source);
        Assert.Equal("text", invoices[1].Summary.Source);
        Assert.Null(invoices[1].EInvoice);
        Assert.Equal(131, invoices[1].Summary.TotalAmount);
    }

    [Fact]
    public void Text_only_invoice_keeps_its_place_in_the_photo()
    {
        // 照片上：洗車、加油站（QR 讀不到）、門票
        var invoices = ReceiptInvoice.Match(
            [Qr("XY87654321", 250), Qr("XY87654322", 290)],
            [Text("洗車坊"), Text("加油站", "XY11112222", total: 131), Text("門票", "XY87654322", total: 290)]);

        Assert.Equal(["洗車坊", "加油站", "門票"], invoices.Select(i => i.Summary.MerchantName));
        Assert.Equal(["qr+text", "text", "qr+text"], invoices.Select(i => i.Summary.Source));
    }

    [Fact]
    public void Same_count_falls_back_to_order_and_lonely_qr_keeps_qr_only()
    {
        var byOrder = ReceiptInvoice.Match([Qr("XY87654321", 250)], [Text("洗車坊", "XY00000000", total: 999)]);
        Assert.Equal("洗車坊", byOrder.Single().Summary.MerchantName);   // 一張對一張：和以前一樣合併，加提醒

        var qrOnly = ReceiptInvoice.Match([Qr("XY87654321", 250), Qr("XY87654322", 150)], [Text("第一家")]);
        Assert.Equal(["第一家", null], qrOnly.Select(i => i.Summary.MerchantName));
        Assert.Equal("qr", qrOnly[1].Summary.Source);
    }

    [Fact]
    public void Reads_legacy_single_invoice_text_read_column()
    {
        const string legacy = """
            {"storeName":"測試洗車坊","invoiceNumber":"XY87654321","issuedAt":"2026-11-01T10:38:51","randomCode":"0903",
             "totalAmount":250,"sellerBan":"12345675","model":"qwen3-vl:8b-instruct-q8_0","elapsedMs":4200,"warnings":[]}
            """;
        var read = ReceiptEndpoints.ParseTextRead(legacy)!;

        Assert.Equal("qwen3-vl:8b-instruct-q8_0", read.Model);
        Assert.Equal(4200, read.ElapsedMs);
        Assert.Equal("測試洗車坊", read.Invoices.Single().StoreName);

        var current = ReceiptEndpoints.ParseTextRead("""{"model":"m","elapsedMs":1,"invoices":[]}""")!;
        Assert.Empty(current.Invoices);
    }
}
