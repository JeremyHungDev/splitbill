using System.Text;
using SplitBill.Api.Receipts;

namespace SplitBill.Api.Tests;

public class EInvoiceQrTests
{
    // 測試用的假發票：字軌 AB12345678、民國 113/12/12、隨機碼 1234、
    // 未稅 0x64 = 100、含稅 0x69 = 105、沒有買方統編、賣方統編 12345678
    internal const string Header =
        "AB12345678" + "1131212" + "1234" + "00000064" + "00000069" + "00000000" + "12345678" + "TESTTESTTESTTESTTESTTEST";

    [Fact]
    public void Parses_fixed_header_fields()
    {
        var inv = EInvoiceQr.TryParse(Header + ":**********:1:1:1:測試咖啡:1:105", "**", out var error);

        Assert.Null(error);
        Assert.NotNull(inv);
        Assert.Equal("AB12345678", inv.InvoiceNumber);
        Assert.Equal(new DateOnly(2024, 12, 12), inv.InvoiceDate);
        Assert.Equal("1234", inv.RandomCode);
        Assert.Equal(100, inv.SalesAmount);
        Assert.Equal(105, inv.TotalAmount);
        Assert.Null(inv.BuyerBan);
        Assert.Equal("12345678", inv.SellerBan);
        Assert.Equal(1, inv.Encoding);
        Assert.True(inv.ItemsComplete);
        Assert.Equal([new EInvoiceItem("測試咖啡", 1, 105)], inv.Items);
        Assert.Empty(inv.Warnings);
    }

    [Fact]
    public void Joins_items_split_mid_field_across_left_and_right()
    {
        // 右 QR 從「測試蛋|糕」中間接續
        var left = Header + ":**********:2:2:1:測試咖啡:1:60:測試蛋";
        var right = "**糕:1:45";

        var inv = EInvoiceQr.TryParse(left, right, out _)!;

        Assert.Equal([new EInvoiceItem("測試咖啡", 1, 60), new EInvoiceItem("測試蛋糕", 1, 45)], inv.Items);
        Assert.True(inv.ItemsComplete);
        Assert.Empty(inv.Warnings);
    }

    [Fact]
    public void Finds_left_and_right_in_any_order_and_ignores_other_qr_codes()
    {
        DecodedQr[] codes =
        [
            new("**:測試蛋糕:1:45", 280, 300, 100, 0),
            new("https://example.com/not-an-invoice", 600, 900, 100, 0),
            new(Header + ":**********:2:2:1:測試咖啡:1:60", 100, 300, 100, 0),
        ];

        var inv = EInvoiceQr.ParseAll(codes).Single();

        Assert.Equal(2, inv.Items.Count);
        Assert.Equal("測試蛋糕", inv.Items[1].Name);
    }

    [Fact]
    public void Missing_right_qr_gives_partial_items_and_a_warning()
    {
        var inv = EInvoiceQr.TryParse(Header + ":**********:2:2:1:測試咖啡:1:60:測試蛋", null, out _)!;

        Assert.Single(inv.Items);
        Assert.False(inv.ItemsComplete);
        Assert.Contains(inv.Warnings, w => w.Contains("不是 3 的倍數"));
        Assert.Contains(inv.Warnings, w => w.Contains("沒有右 QR Code"));
    }

    [Fact]
    public void Buyer_ban_and_decimal_quantities()
    {
        var header = Header[..37] + "87654321" + Header[45..];
        var inv = EInvoiceQr.TryParse(header + ":**********:1:1:1:測試散裝米:1.5:70", "**", out _)!;

        Assert.Equal("87654321", inv.BuyerBan);
        Assert.Equal(1.5m, inv.Items[0].Quantity);
        Assert.Empty(inv.Warnings);   // 1.5 × 70 = 105 = 總額
    }

    [Fact]
    public void Base64_encoded_items()
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("測試咖啡:1:105"));
        var inv = EInvoiceQr.TryParse(Header + ":**********:1:1:2:" + b64, "**", out _)!;

        Assert.Equal(2, inv.Encoding);
        Assert.Equal([new EInvoiceItem("測試咖啡", 1, 105)], inv.Items);
    }

    [Fact]
    public void Item_total_mismatch_is_a_warning_not_an_error()
    {
        var inv = EInvoiceQr.TryParse(Header + ":**********:1:1:1:測試咖啡:1:999", "**", out var error)!;

        Assert.Null(error);
        Assert.Contains(inv.Warnings, w => w.Contains("不一致"));
    }

    [Theory]
    [InlineData("not an invoice")]
    [InlineData("**:測試:1:1")]
    public void Not_a_left_qr_returns_null(string text)
    {
        Assert.Null(EInvoiceQr.TryParse(text, null, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Invalid_date_is_an_error()
    {
        var bad = Header[..10] + "1131332" + Header[17..];   // 13 月 32 日
        Assert.Null(EInvoiceQr.TryParse(bad, null, out var error));
        Assert.Contains("日期", error);
    }

    [Theory]
    [InlineData("1131212", 2024, 12, 12)]
    [InlineData("0890101", 2000, 1, 1)]
    [InlineData("1130229", 2024, 2, 29)]
    public void Roc_dates(string s, int y, int m, int d)
    {
        Assert.True(EInvoiceQr.TryParseRocDate(s, out var date));
        Assert.Equal(new DateOnly(y, m, d), date);
    }

    [Fact]
    public void Roc_date_rejects_non_leap_feb_29()
    {
        Assert.False(EInvoiceQr.TryParseRocDate("1120229", out _));
    }
    // 照真實便利商店發票的格式做的假資料（字軌、隨機碼、加密欄位、品名都換掉）：
    // 未稅填 0、總筆數填 0、編碼參數「1」後面漏了「:」、右 QR 結尾補空白、單價不含折扣（2 × 49 但總計 58）
    private const string ConvenienceStoreHeader =
        "ZZ00000001" + "1151126" + "0000" + "00000000" + "0000003a" + "00000000" + "12345678" + "FAKEFAKEFAKEFAKEFAKEFAK=";

    [Fact]
    public void Tolerates_missing_colon_after_encoding_flag_and_padded_right_qr()
    {
        var left = ConvenienceStoreHeader + ":**********:2:0:1測試雪糕:1:49";
        var right = "**:測試雪糕:1:49" + new string(' ', 120);

        var inv = EInvoiceQr.TryParse(left, right, out var error);

        Assert.Null(error);
        Assert.NotNull(inv);
        Assert.Equal(new DateOnly(2026, 11, 26), inv.InvoiceDate);
        Assert.Equal(0, inv.SalesAmount);
        Assert.Equal(58, inv.TotalAmount);
        Assert.Equal(1, inv.Encoding);
        Assert.Equal(2, inv.ItemCountInQr);
        Assert.Equal(0, inv.ItemCountTotal);
        Assert.False(inv.ItemsComplete);
        Assert.Equal([new EInvoiceItem("測試雪糕", 1, 49), new EInvoiceItem("測試雪糕", 1, 49)], inv.Items);
        var warning = Assert.Single(inv.Warnings);
        Assert.Contains("可能有折扣", warning);
    }

    [Fact]
    public void Right_qr_padded_with_control_characters()
    {
        // 有些發票機用控制字元 0x14 補滿右 QR，不是空白
        var inv = EInvoiceQr.TryParse(ConvenienceStoreHeader + ":**********:1:1:1", "**:洗車:1:250" + new string((char)0x14, 80), out _);

        Assert.NotNull(inv);
        Assert.Equal([new EInvoiceItem("洗車", 1, 250)], inv.Items);
        Assert.True(inv.ItemsComplete);
        Assert.DoesNotContain(inv.Warnings, w => w.Contains("不是數字"));   // 0x14 沒去掉時，單價會變成「250…」
    }

    [Theory]
    [InlineData(":**********:1:1:0:咖啡:1:50", 0)]
    [InlineData(":**********:1:1:0咖啡:1:50", 0)]     // 漏了「:」也要認得是 Big5，才會用 Big5 重讀
    [InlineData(":**********:1:1:2:5ZKW5ZWh:1:50", 2)]
    [InlineData(":**********:1:1:X:咖啡:1:50", null)]
    [InlineData("", null)]
    public void Encoding_flag(string tail, int? expected)
    {
        Assert.Equal(expected, EInvoiceQr.EncodingFlag(ConvenienceStoreHeader + tail));
    }

    // ---------- 一張照片多張發票：左右 QR 配對（座標是假的，QR 邊長 100） ----------

    private static DecodedQr L(string number, double x, double y, double angle = 0) =>
        new(number + Header[10..] + ":**********:1:1:1", x, y, 100, angle);
    private static DecodedQr R(string item, double x, double y, double angle = 0) =>
        new($"**:{item}:1:50", x, y, 100, angle);

    [Fact]
    public void Pairs_side_by_side_receipts_by_direction_not_just_distance()
    {
        // 兩張發票緊貼：第一張右 QR（x=280）離第二張左 QR（x=440）比離自己的左 QR（x=100）還近，但它在第二張的左邊
        var pairs = EInvoiceQr.Pair([R("乙", 620, 300), L("AB00000002", 440, 300), R("甲", 280, 300), L("AB00000001", 100, 300)]);

        Assert.Equal(["AB00000001", "AB00000002"], pairs.Select(p => p.Left.Text[..10]));
        Assert.Equal(["**:甲:1:50", "**:乙:1:50"], pairs.Select(p => p.Right!.Text));
    }

    [Fact]
    public void Pairs_stacked_and_rotated_receipts_and_orders_them_top_to_bottom()
    {
        var pairs = EInvoiceQr.Pair([
            L("AB00000002", 900, 1500, angle: 180), R("乙", 720, 1500, angle: 180),    // 倒著放：右 QR 在照片的左邊
            L("AB00000001", 100, 300), R("甲", 280, 310),
            L("AB00000003", 300, 2600, angle: 90), R("丙", 300, 2780, angle: 90),      // 轉 90°：右 QR 在下面
        ]);

        Assert.Equal(["AB00000001", "AB00000002", "AB00000003"], pairs.Select(p => p.Left.Text[..10]));
        Assert.Equal(["**:甲:1:50", "**:乙:1:50", "**:丙:1:50"], pairs.Select(p => p.Right!.Text));
    }

    [Fact]
    public void Receipts_in_one_row_are_ordered_left_to_right()
    {
        var pairs = EInvoiceQr.Pair([L("AB00000002", 900, 330), L("AB00000001", 100, 300)]);
        Assert.Equal(["AB00000001", "AB00000002"], pairs.Select(p => p.Left.Text[..10]));
    }

    [Fact]
    public void Unpaired_codes_are_reported_and_a_single_pair_is_kept_like_before()
    {
        // 右 QR 離太遠（另一張發票的，它的左 QR 沒讀到）：不硬配
        var lonely = EInvoiceQr.Pair([L("AB00000001", 100, 300), R("甲", 280, 300), R("乙", 2000, 300)]);
        Assert.Equal("**:甲:1:50", lonely.Single().Right!.Text);
        Assert.False(EInvoiceQr.AllPaired([L("AB00000001", 100, 300), R("甲", 280, 300), R("乙", 2000, 300)]));
        Assert.True(EInvoiceQr.AllPaired([L("AB00000001", 100, 300), R("甲", 280, 300)]));

        // 只有一組時位置不合也配（版面特殊的發票，和以前的行為一樣）
        var single = EInvoiceQr.Pair([L("AB00000001", 100, 300), R("甲", 100, 700)]);
        Assert.NotNull(single.Single().Right);
    }

    [Fact]
    public void Parse_all_returns_each_invoice_once()
    {
        var invoices = EInvoiceQr.ParseAll([L("AB00000001", 100, 300), R("甲", 280, 300), L("AB00000002", 440, 300), R("乙", 620, 300)]);

        Assert.Equal(["AB00000001", "AB00000002"], invoices.Select(i => i.InvoiceNumber));
        Assert.Equal(["甲", "乙"], invoices.Select(i => i.Items.Single().Name));
    }
}
