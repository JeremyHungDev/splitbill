using System.Text;
using SkiaSharp;
using SplitBill.Api.Receipts;
using ZXing;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace SplitBill.Api.Tests;

/// <summary>
/// 用程式產生「發票」圖片（左右兩個 QR Code）再讀回來。
/// 內容是假的測試資料（字軌 AB12345678、品名「測試…」），不是真實發票。
/// 設定環境變數 SPLITBILL_SAMPLE_DIR 時，會把產生的圖片存到該資料夾，方便手動測 API。
/// </summary>
public class ReceiptQrDecoderTests
{
    private const string LeftUtf8 = EInvoiceQrTests.Header + ":**********:3:3:1:測試咖啡:1:55:測試三明治:1:35:測試蛋";
    private const string RightUtf8 = "**糕:1:15";

    static ReceiptQrDecoderTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [Fact]
    public void Reads_both_qr_codes_from_a_receipt_scan()
    {
        var jpeg = ReceiptImage(LeftUtf8, RightUtf8, "UTF-8", width: 1200, height: 1800, angle: 0, background: SKColors.White);
        Save("einvoice-scan.jpg", jpeg);

        var codes = ReceiptQrDecoder.Decode(jpeg)!;
        var texts = Texts(codes);
        var inv = EInvoiceQr.ParseAll(codes).Single();

        Assert.Contains(LeftUtf8, texts);
        Assert.Contains(RightUtf8, texts);
        Assert.Equal(105, inv.TotalAmount);
        Assert.Equal(["測試咖啡", "測試三明治", "測試蛋糕"], inv.Items.Select(i => i.Name));
        Assert.True(inv.ItemsComplete);
    }

    [Fact]
    public void Reads_a_large_rotated_phone_photo()
    {
        var jpeg = ReceiptImage(LeftUtf8, RightUtf8, "UTF-8", width: 4000, height: 3000, angle: 7, background: new SKColor(0x9a, 0x94, 0x88));
        Save("einvoice-phone.jpg", jpeg);

        var inv = EInvoiceQr.ParseAll(ReceiptQrDecoder.Decode(jpeg)!).Single();

        Assert.Equal("AB12345678", inv.InvoiceNumber);
        Assert.Equal(3, inv.Items.Count);
    }

    [Fact]
    public void Big5_invoice_without_eci_is_decoded_with_big5()
    {
        // 中文編碼參數 0 = Big5；發票機通常不加 ECI 標記，讀碼器得自己知道是 Big5
        var left = LeftUtf8.Replace(":3:3:1:", ":3:3:0:");
        var jpeg = ReceiptImage(left, RightUtf8, "Big5", width: 1200, height: 1800, angle: 0, background: SKColors.White);
        Save("einvoice-big5.jpg", jpeg);

        var inv = EInvoiceQr.ParseAll(ReceiptQrDecoder.Decode(jpeg)!).Single();

        Assert.Equal(0, inv.Encoding);
        Assert.Equal(["測試咖啡", "測試三明治", "測試蛋糕"], inv.Items.Select(i => i.Name));
    }

    // 照真實發票的版面做的假資料：字軌、隨機碼、統編、加密欄位都是假的
    private const string ThermalLeft =
        "XY87654321" + "1151101" + "0903" + "000000EE" + "000000FA" + "00000000" + "12345678" + "QUJDREVGR0hJSktMTU5PUFFS"
        + ":**********:1:1:1";      // 品項全部放在右 QR
    // 右 QR 結尾補滿空白（真實發票機的做法），所以兩個 QR 一樣大、一樣密
    private static readonly string ThermalRight = "**:洗車:1:250".PadRight(ThermalLeft.Length);

    [Theory]
    [InlineData(0.6f, 3f)]      // 輕微暈開，順時針轉 3°（新舊讀碼器都讀得到）
    [InlineData(1.5f, -4f)]     // 嚴重暈開，逆時針轉 4°：舊版 ZXing.Net 讀不到左 QR
    [InlineData(1.8f, -4f)]     // 更嚴重：舊版一樣讀不到左 QR
    public void Reads_small_thermal_printed_qr_codes_in_a_large_phone_photo(float bleed, float angle)
    {
        // 接近真實手機照片：4000×3000、QR 只佔畫面約 1/11 寬、上方有一維條碼和文字、
        // 熱感紙黑點暈開、輕微傾斜和透視、模糊、雜訊、JPEG 壓縮。
        // bleed 是熱點半徑超出點距一半的比例；1.5 以上時舊版（ZXing.Net）讀不到左 QR（實測），和真實照片一樣。
        var jpeg = ThermalReceiptPhoto(ThermalLeft, ThermalRight, bleed, angle);
        Save($"einvoice-thermal-{bleed:0.00}-{angle}.jpg", jpeg);

        var codes = ReceiptQrDecoder.Decode(jpeg)!;
        var texts = Texts(codes);
        var inv = EInvoiceQr.ParseAll(codes).Single();

        Assert.Contains(ThermalLeft, texts);
        Assert.Contains(ThermalRight, texts);
        Assert.Equal("XY87654321", inv.InvoiceNumber);
        Assert.Equal(new DateOnly(2026, 11, 1), inv.InvoiceDate);
        Assert.Equal(250, inv.TotalAmount);
        Assert.Equal("12345678", inv.SellerBan);
        Assert.Equal([new EInvoiceItem("洗車", 1, 250)], inv.Items);
    }

    // 第二張：另一個字軌、金額 0x96 = 150、另一個統編；右 QR 和第一張一模一樣（同一家洗車、同一個品項時就是這樣）
    private const string ThermalLeft2 =
        "XY87654322" + "1151101" + "4410" + "0000008F" + "00000096" + "00000000" + "87654321" + "UVJTVFVWV1hZWmFiY2RlZmdo"
        + ":**********:1:1:1";

    [Fact]
    public void Reads_two_receipts_lying_side_by_side_in_one_photo()
    {
        // 兩張發票緊貼著並排：第一張的右 QR 和第二張的左 QR 距離，和它跟自己左 QR 的距離差不多。
        // 兩張的右 QR 內容完全相同，要靠位置分成兩個、各自配給自己的左 QR。
        var jpeg = ThermalReceiptsPhoto(
            new Paper(ThermalLeft, ThermalRight, 1350, 1500, 2f, 0.8f),
            new Paper(ThermalLeft2, ThermalRight, 2652, 1520, -1.5f, 0.8f));
        Save("einvoice-thermal-two.jpg", jpeg);

        var codes = ReceiptQrDecoder.Decode(jpeg)!;
        var invoices = EInvoiceQr.ParseAll(codes);

        Assert.Equal(2, codes.Count(c => c.Text == ThermalRight));
        Assert.Equal(["XY87654321", "XY87654322"], invoices.Select(i => i.InvoiceNumber));   // 照片上由左到右
        Assert.Equal([250L, 150L], invoices.Select(i => i.TotalAmount));
        Assert.Equal(["12345678", "87654321"], invoices.Select(i => i.SellerBan));
        Assert.All(invoices, i => Assert.Equal([new EInvoiceItem("洗車", 1, 250)], i.Items));
    }

    [Fact]
    public void Reads_two_receipts_when_one_is_upside_down()
    {
        // 第二張倒著放：它的「右邊」QR 在照片上是在左邊，要看 QR 自己的方向配對
        var jpeg = ThermalReceiptsPhoto(
            new Paper(ThermalLeft, ThermalRight, 1350, 1500, 1f, 0.8f),
            new Paper(ThermalLeft2, ThermalRight.Replace("250", "150"), 2652, 1500, 181f, 0.8f));
        Save("einvoice-thermal-upside-down.jpg", jpeg);

        var invoices = EInvoiceQr.ParseAll(ReceiptQrDecoder.Decode(jpeg)!);

        Assert.Equal(2, invoices.Count);
        Assert.Equal([new EInvoiceItem("洗車", 1, 250)], invoices.Single(i => i.InvoiceNumber == "XY87654321").Items);
        Assert.Equal([new EInvoiceItem("洗車", 1, 150)], invoices.Single(i => i.InvoiceNumber == "XY87654322").Items);
    }

    [Fact]
    public void Reads_a_small_receipt_next_to_a_bigger_one()
    {
        // 一大一小兩張（小的那張 QR 只有 0.7 倍）都要讀到。
        // 真實照片的失敗情形（大的 QR 讓讀碼器漏掉小的、每次只讀到其中幾個，靠切塊和補讀才補齊）
        // 合成圖重現不出來：合成圖的模糊是整張一起套的，小的 QR 模糊到怎麼放大都讀不到，或是清楚到一次就讀到。
        // 那個情形是用真實照片驗證的（照片不放進 repo）。
        var jpeg = ThermalReceiptsPhoto(
            new Paper(ThermalLeft2, ThermalRight.Replace("250", "150"), 1250, 1500, 1f, 0.8f),
            new Paper(ThermalLeft, ThermalRight, 2900, 1700, -2f, 0.6f, Scale: 0.7f));
        Save("einvoice-thermal-small-and-big.jpg", jpeg);

        var invoices = EInvoiceQr.ParseAll(ReceiptQrDecoder.Decode(jpeg)!);

        Assert.Equal(["XY87654322", "XY87654321"], invoices.Select(i => i.InvoiceNumber));
        Assert.All(invoices, i => Assert.Single(i.Items));
    }

    [Fact]
    public void Oriented_size_swaps_width_and_height_only_for_rotated_exif()
    {
        using var surface = SKSurface.Create(new SKImageInfo(400, 300));
        surface.Canvas.Clear(SKColors.White);
        Assert.Equal((400, 300), ReceiptQrDecoder.OrientedSize(Encode(surface)));
        Assert.Null(ReceiptQrDecoder.OrientedSize("not an image"u8.ToArray()));
    }

    [Fact]
    public void Photo_without_qr_codes_gives_empty_list()
    {
        using var surface = SKSurface.Create(new SKImageInfo(800, 600));
        surface.Canvas.Clear(SKColors.White);
        var jpeg = Encode(surface);

        Assert.Empty(ReceiptQrDecoder.Decode(jpeg)!);
        Assert.Empty(EInvoiceQr.ParseAll([]));
    }

    [Fact]
    public void Non_image_bytes_return_null()
    {
        Assert.Null(ReceiptQrDecoder.Decode("not an image"u8.ToArray()));
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "image/jpeg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "image/png")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38 }, null)]   // GIF 不接受
    public void Sniffs_image_type_from_magic_bytes(byte[] head, string? expected)
    {
        Assert.Equal(expected, ReceiptEndpoints.SniffImageType(head));
    }

    // ---------- 產生測試圖片 ----------

    private static byte[] ReceiptImage(string left, string right, string charset, int width, int height, float angle, SKColor background)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(background);

        // 收據紙：佔畫面約 1/3 寬，置中，可旋轉
        var paperW = Math.Min(width, height) * 0.55f;
        var paperH = paperW * 1.5f;
        canvas.Save();
        canvas.Translate(width / 2f, height / 2f);
        canvas.RotateDegrees(angle);
        canvas.Translate(-paperW / 2, -paperH / 2);
        using var paint = new SKPaint { Color = SKColors.White };
        canvas.DrawRect(0, 0, paperW, paperH, paint);

        // 假裝有文字：灰色橫條
        using var ink = new SKPaint { Color = new SKColor(60, 60, 60) };
        for (var i = 0; i < 8; i++) canvas.DrawRect(paperW * 0.1f, paperH * (0.08f + i * 0.05f), paperW * (0.4f + i % 3 * 0.15f), paperH * 0.02f, ink);

        // 兩個 QR Code 並排在下半部
        var qrSize = (int)(paperW * 0.4f);
        using var leftQr = Qr(left, charset, qrSize);
        using var rightQr = Qr(right, charset, qrSize);
        using var leftImg = SKImage.FromBitmap(leftQr);
        using var rightImg = SKImage.FromBitmap(rightQr);
        var nearest = new SKSamplingOptions(SKFilterMode.Nearest);
        canvas.DrawImage(leftImg, paperW * 0.07f, paperH * 0.55f, nearest);
        canvas.DrawImage(rightImg, paperW * 0.53f, paperH * 0.55f, nearest);
        canvas.Restore();

        return Encode(surface);
    }

    private static byte[] ThermalReceiptPhoto(string left, string right, float bleed, float angle) =>
        ThermalReceiptsPhoto(new Paper(left, right, 1500, 1500, angle, bleed));

    /// <summary>一張收據紙：中心點 (Cx, Cy)、旋轉角度、熱點暈開程度、大小（1 = 寬 1300 px、QR 360 px）。</summary>
    private sealed record Paper(string Left, string Right, float Cx, float Cy, float Angle, float Bleed, float Scale = 1);

    private static byte[] ThermalReceiptsPhoto(params Paper[] papers)
    {
        const int width = 4000, height = 3000;
        var random = new Random(42);
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;

        // 桌面：淺灰、由左上到右下的漸層（模擬室內光線不均）
        using (var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, height),
                   [new SKColor(0xe8, 0xe6, 0xe1), new SKColor(0xb9, 0xb6, 0xb0)], SKShaderTileMode.Clamp))
        using (var bg = new SKPaint { Shader = shader })
            canvas.DrawRect(0, 0, width, height, bg);

        using var ink = new SKPaint { Color = new SKColor(0x3a, 0x38, 0x36), IsAntialias = true };   // 熱感紙的黑不是全黑
        using var font = new SKFont(SKTypeface.Default, 90);
        using var small = new SKFont(SKTypeface.Default, 60);
        foreach (var p in papers)
        {
            // 收據紙：寬 1300 px，輕微旋轉 + 透視（手機沒有正對著拍）
            const float paperW = 1300, paperH = 2300;
            canvas.Save();
            var matrix = SKMatrix.CreateScale(p.Scale, p.Scale)
                .PostConcat(SKMatrix.CreateTranslation(p.Cx, p.Cy))
                .PostConcat(SKMatrix.CreateRotationDegrees(p.Angle, p.Cx, p.Cy))
                .PostConcat(new SKMatrix(1, 0.02f, 0, 0, 1, 0, 0.00002f, 0.00001f, 1));
            canvas.SetMatrix(matrix);
            canvas.Translate(-paperW / 2, -paperH / 2);
            using (var paper = new SKPaint { Color = new SKColor(0xf7, 0xf6, 0xf2) }) canvas.DrawRect(0, 0, paperW, paperH, paper);

            canvas.DrawText($"{p.Left[..2]}-{p.Left[2..10]}", 250, 400, SKTextAlign.Left, font, ink);
            canvas.DrawText("2026/11/01 10:38:51", 150, 560, SKTextAlign.Left, small, ink);
            canvas.DrawText($"{p.Left[17..21]}      {Convert.ToInt64(p.Left[29..37], 16)}", 150, 650, SKTextAlign.Left, small, ink);
            canvas.DrawText(p.Left[45..53], 150, 740, SKTextAlign.Left, small, ink);

            // 一維條碼（干擾 QR 偵測）
            var x = 150f;
            while (x < paperW - 200)
            {
                var bar = random.Next(3, 12);
                if (random.Next(2) == 0) canvas.DrawRect(x, 820, bar, 160, ink);
                x += bar;
            }

            // 兩個 QR：每邊約 360 px，黑點往外暈開 bleed 倍
            DrawThermalQr(canvas, p.Left, 150, 1100, 360, p.Bleed, ink);
            DrawThermalQr(canvas, p.Right, 790, 1100, 360, p.Bleed, ink);
            canvas.Restore();
        }

        // 對焦不準 + 感光雜訊
        using var snapshot = surface.Snapshot();
        using var blurred = SKSurface.Create(new SKImageInfo(width, height));
        using (var blur = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(2.2f, 2.2f) })
            blurred.Canvas.DrawImage(snapshot, 0, 0, SKSamplingOptions.Default, blur);
        using var noise = new SKPaint();
        for (var i = 0; i < 60000; i++)
        {
            var v = (byte)random.Next(0, 256);
            noise.Color = new SKColor(v, v, v, 40);
            blurred.Canvas.DrawRect(random.Next(width), random.Next(height), 2, 2, noise);
        }
        using var image = blurred.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 72);
        return data.ToArray();
    }

    private static void DrawThermalQr(SKCanvas canvas, string text, float left, float top, float size, float bleed, SKPaint ink)
    {
        var matrix = new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, 0, 0, new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.CHARACTER_SET] = "UTF-8",
            [EncodeHintType.DISABLE_ECI] = true,
            [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.L,
            [EncodeHintType.MARGIN] = 0,
        });
        // 熱感印表機：每個模組由 3×3 顆熱點組成，點會往外暈開（半徑大於點距的一半），
        // 相鄰的黑模組黏在一起、白縫變窄；偶爾少印幾顆點
        var module = size / matrix.Width;
        var pitch = module / 3;
        var random = new Random(text.Length);
        for (var y = 0; y < matrix.Height; y++)
        for (var x = 0; x < matrix.Width; x++)
        {
            if (!matrix[x, y]) continue;
            for (var dy = 0; dy < 3; dy++)
            for (var dx = 0; dx < 3; dx++)
            {
                if (random.NextDouble() < 0.04) continue;
                var radius = pitch / 2 * (1 + bleed) * (float)(0.9 + random.NextDouble() * 0.25);
                canvas.DrawCircle(left + x * module + (dx + 0.5f) * pitch, top + y * module + (dy + 0.5f) * pitch, radius, ink);
            }
        }
    }

    private static SKBitmap Qr(string text, string charset, int size)
    {
        var writer = new ZXing.SkiaSharp.BarcodeWriter
        {
            Format = BarcodeFormat.QR_CODE,
            Options = new QrCodeEncodingOptions
            {
                CharacterSet = charset,
                DisableECI = true,                  // 模擬沒有 ECI 標記的發票機
                ErrorCorrection = ErrorCorrectionLevel.L,
                Width = size,
                Height = size,
                Margin = 2,
            },
        };
        return writer.Write(text);
    }

    private static List<string> Texts(IEnumerable<DecodedQr> codes) => codes.Select(c => c.Text).ToList();

    private static byte[] Encode(SKSurface surface)
    {
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        return data.ToArray();
    }

    private static void Save(string name, byte[] bytes)
    {
        var dir = Environment.GetEnvironmentVariable("SPLITBILL_SAMPLE_DIR");
        if (!string.IsNullOrEmpty(dir)) File.WriteAllBytes(Path.Combine(dir, name), bytes);
    }
}
