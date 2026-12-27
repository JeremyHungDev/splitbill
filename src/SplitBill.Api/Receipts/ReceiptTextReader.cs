using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SkiaSharp;
using SplitBill.Api.Currencies;

namespace SplitBill.Api.Receipts;

/// <summary>appsettings / 環境變數 Ollama__BaseUrl、Ollama__Model。BaseUrl 空白時停用照片文字辨識。</summary>
public sealed class OllamaOptions
{
    public string? BaseUrl { get; set; }
    public string Model { get; set; } = "qwen3-vl:8b-instruct-q8_0";
    /// <summary>第一次要把模型載入 GPU（約 30 秒），之後一張約 5–10 秒</summary>
    public int TimeoutSeconds { get; set; } = 180;
    /// <summary>送給模型前縮到的最長邊；收據文字在 1600 px 已經很清楚，再大只是變慢</summary>
    public int MaxImageSide { get; set; } = 1600;
}

/// <summary>一張發票（或收據、車票…）上印的文字（模型讀到的、檢查過格式的值）。讀不到或格式不對的欄位是 null。</summary>
/// <param name="IssuedAt">開立時間（當地時間，沒有時區），例如 2026-11-01T10:38:51；車票是乘車時間</param>
/// <param name="Currency">金額的幣別（ISO 4217），看不出來時為 null</param>
public sealed record ReceiptText(
    string? StoreName,
    string? InvoiceNumber,
    DateTime? IssuedAt,
    string? RandomCode,
    decimal? TotalAmount,
    string? SellerBan,
    string? Currency,
    IReadOnlyList<string> Warnings)
{
    /// <summary>至少讀到店名、發票號碼、總計或時間其中一個（模型偶爾會回一筆全空的）</summary>
    public bool HasContent => StoreName is not null || InvoiceNumber is not null || TotalAmount is not null || IssuedAt is not null;
}

/// <summary>一次照片文字辨識的結果：照片裡每張發票一筆（照片上由上到下、由左到右）。</summary>
public sealed record ReceiptTextRead(string Model, long ElapsedMs, IReadOnlyList<ReceiptText> Invoices);

public sealed class ReceiptTextReaderException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// 用本機 Ollama 的視覺模型讀收據照片上印的文字：店名、發票號碼、開立時間、總計、賣方統編。
/// 國外的收據、車票、門票也讀，另外看幣別（指示只提台灣發票時，模型會把車票整張略過）。
/// 店名和時分秒不在 QR Code 裡，只能從印刷文字讀；QR Code 讀不到時（褪色）也靠這裡補齊。
///
/// 只接受本機模型：名稱帶 cloud 的模型會把照片送到外部服務，直接拒絕。
/// 一次只跑一張（單張 GPU，同時跑只會一起變慢）。
/// </summary>
public sealed partial class ReceiptTextReader(HttpClient http, IOptions<OllamaOptions> options, ILogger<ReceiptTextReader> logger)
{
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    private const string Prompt =
        "這張照片裡有一張或多張消費憑證：台灣電子發票證明聯、收據、車票、門票、訂單畫面等，" +
        "可能是任何國家、任何語言。每一張各回傳一筆 invoices，" +
        "順序是照片上由上到下、同一列由左到右；同一張不要重複。\n" +
        "只讀照片上實際印出來的文字，不要猜，讀不到的欄位填 null。每一筆的欄位：\n" +
        "storeName：店名或營業人名稱（電子發票通常在「電子發票證明聯」上面一行）。" +
        "車票填票種和起訖站，例如「特急券 東京→京都」；門票填活動或場館名稱。\n" +
        "invoiceNumber：台灣電子發票的發票號碼，兩個英文字母加 8 位數字，不含減號；其他憑證填 null。\n" +
        "issuedAt：開立或消費的日期時間，格式 YYYY-MM-DD HH:mm:ss（民國年要換成西元年）。" +
        "車票填乘車日期和出發時間，年份看票上印的發售日期。\n" +
        "randomCode：台灣電子發票的隨機碼，4 位數字；其他憑證填 null。\n" +
        "totalAmount：總計金額（數字）。千分位可能是逗號、點或空格，都要去掉：" +
        "1,234.56、1.234,56、1 234,56 都是 1234.56；125.000 是 125000。金額被遮住（例如 ¥***）填 null。\n" +
        "sellerBan：台灣的賣方統一編號，8 位數字；其他憑證填 null。\n" +
        "currency：金額的幣別，三個英文字母，例如 TWD、JPY、USD、KRW；看符號、語言和地點判斷，看不出來填 null。";

    private static readonly object Schema = new
    {
        type = "object",
        properties = new
        {
            invoices = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        storeName = new { type = new[] { "string", "null" } },
                        invoiceNumber = new { type = new[] { "string", "null" } },
                        issuedAt = new { type = new[] { "string", "null" } },
                        randomCode = new { type = new[] { "string", "null" } },
                        totalAmount = new { type = new[] { "number", "null" } },
                        sellerBan = new { type = new[] { "string", "null" } },
                        currency = new { type = new[] { "string", "null" } },
                    },
                    required = new[] { "storeName", "invoiceNumber", "issuedAt", "randomCode", "totalAmount", "sellerBan", "currency" },
                },
            },
        },
        required = new[] { "invoices" },
    };

    private OllamaOptions Options => options.Value;

    /// <summary>設定了本機模型才算可用；不可用時回傳原因。</summary>
    public string? UnavailableReason =>
        string.IsNullOrWhiteSpace(Options.BaseUrl) ? "沒有設定 Ollama（Ollama__BaseUrl），無法讀照片上的文字"
        : IsCloudModel(Options.Model) ? $"設定的模型 {Options.Model} 是雲端模型，照片會傳出這台電腦，已停用；請改用本機模型"
        : null;

    public static bool IsCloudModel(string model) =>
        model.Contains(":cloud", StringComparison.OrdinalIgnoreCase) || model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);

    public async Task<ReceiptTextRead> ReadAsync(byte[] photo, CancellationToken cancellationToken)
    {
        if (UnavailableReason is { } reason) throw new ReceiptTextReaderException(reason, 503);
        var jpeg = PrepareImage(photo, Options.MaxImageSide)
            ?? throw new ReceiptTextReaderException("照片無法解碼", 415);

        await OneAtATime.WaitAsync(cancellationToken);
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Options.TimeoutSeconds));

            HttpResponseMessage response;
            try
            {
                response = await http.PostAsJsonAsync(new Uri(new Uri(Options.BaseUrl!), "/api/generate"), new
                {
                    model = Options.Model,
                    prompt = Prompt,
                    images = new[] { Convert.ToBase64String(jpeg) },
                    format = Schema,
                    stream = false,
                    options = new { temperature = 0 },
                }, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ReceiptTextReaderException($"Ollama 超過 {Options.TimeoutSeconds} 秒沒有回應", 504);
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Ollama 連線失敗：{BaseUrl}", Options.BaseUrl);
                throw new ReceiptTextReaderException("連不到 Ollama（電腦上的 Ollama 有開嗎？）", 502);
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    logger.LogWarning("Ollama 回 {Status}：{Body}", (int)response.StatusCode, body);
                    throw new ReceiptTextReaderException($"Ollama 回應錯誤（{(int)response.StatusCode}）", 502);
                }
                var generated = await response.Content.ReadFromJsonAsync<GenerateResponse>(cancellationToken);
                var raw = TryDeserialize(generated?.Response)
                    ?? throw new ReceiptTextReaderException("Ollama 的回應不是預期的 JSON", 502);
                var invoices = (raw.Invoices ?? []).Select(Normalize).Where(t => t.HasContent).ToList();
                return new ReceiptTextRead(Options.Model, started.ElapsedMilliseconds, invoices);
            }
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    /// <summary>檢查模型給的值；格式不對就丟掉（寧可空白讓使用者填，也不要填錯）。</summary>
    public static ReceiptText Normalize(RawReceiptText raw)
    {
        var warnings = new List<string>();

        var store = raw.StoreName?.Trim();
        if (string.IsNullOrEmpty(store) || store.Contains("電子發票證明聯") || store.Length > 60) store = null;

        var invoice = raw.InvoiceNumber is null ? null : NonAlnum().Replace(raw.InvoiceNumber, "").ToUpperInvariant();
        if (invoice is not null && !InvoicePattern().IsMatch(invoice)) invoice = null;

        var random = raw.RandomCode?.Trim();
        if (random is not null && !FourDigits().IsMatch(random)) random = null;

        var ban = raw.SellerBan is null ? null : NonDigit().Replace(raw.SellerBan, "");
        if (ban is not null && !IsValidBan(ban))
        {
            if (ban.Length == 8) warnings.Add($"照片上讀到的賣方統編 {ban} 檢查碼不對，可能讀錯了");
            ban = null;
        }

        var currency = Foreign.ParseCurrency(raw.Currency);
        // 沒有小數的幣別卻讀到小數，多半是把千分位看成小數點
        var decimals = invoice is not null || currency is "TWD" or "JPY" or "KRW" or "VND" ? 0 : 2;
        decimal? total = raw.TotalAmount is >= 0 and < 100_000_000 ? decimal.Round((decimal)raw.TotalAmount, 6) : null;   // 先去掉浮點數的零頭
        total = total is { } t && decimal.Round(t, decimals) == t ? Foreign.Trim(t) : null;

        DateTime? issuedAt = null;
        if (raw.IssuedAt is { } s && DateTime.TryParseExact(s.Trim().Replace('/', '-'),
                ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            && parsed.Year is >= 2000 and <= 2100)
            issuedAt = parsed;

        return new ReceiptText(store, invoice, issuedAt, random, total, ban, currency, warnings);
    }

    /// <summary>
    /// 統一編號檢查碼：8 位數字乘上權數 1,2,1,2,1,2,4,1，各乘積的十位數加個位數再加總，能被 5 整除才有效
    /// （第 7 位是 7 時，乘積 28 → 10 可以算成 1 或 0，兩種有一種能整除就有效）。
    /// </summary>
    public static bool IsValidBan(string ban)
    {
        if (ban.Length != 8 || !ban.All(char.IsAsciiDigit)) return false;
        int[] weights = [1, 2, 1, 2, 1, 2, 4, 1];
        var sum = 0;
        for (var i = 0; i < 8; i++)
        {
            var product = (ban[i] - '0') * weights[i];
            sum += product / 10 + product % 10;
        }
        return sum % 5 == 0 || (ban[6] == '7' && (sum + 1) % 5 == 0);
    }

    /// <summary>套用 EXIF 方向（模型看到的要是正的）、縮小、轉 JPEG。</summary>
    private static byte[]? PrepareImage(byte[] photo, int maxSide)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(photo));
        if (codec is null) return null;
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null) return null;

        var origin = codec.EncodedOrigin;
        var (w, h) = ReceiptQrDecoder.SwapsAxes(origin) ? (bitmap.Height, bitmap.Width) : (bitmap.Width, bitmap.Height);
        var scale = Math.Min(1.0, (double)maxSide / Math.Max(w, h));
        var (outW, outH) = ((int)Math.Round(w * scale), (int)Math.Round(h * scale));

        using var surface = SKSurface.Create(new SKImageInfo(outW, outH));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.Scale((float)scale);
        canvas.Concat(ReceiptQrDecoder.OrientationMatrix(origin, bitmap.Width, bitmap.Height));
        using var image = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, 85);
        return data.ToArray();
    }

    private static RawReceiptTextRead? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<RawReceiptTextRead>(json, JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    private sealed record GenerateResponse([property: JsonPropertyName("response")] string? Response);

    [GeneratedRegex(@"^[A-Z]{2}\d{8}$")] private static partial Regex InvoicePattern();
    [GeneratedRegex(@"^\d{4}$")] private static partial Regex FourDigits();
    [GeneratedRegex(@"[^A-Za-z0-9]")] private static partial Regex NonAlnum();
    [GeneratedRegex(@"\D")] private static partial Regex NonDigit();
}

/// <summary>模型原始輸出（還沒檢查格式）。</summary>
public sealed record RawReceiptTextRead(IReadOnlyList<RawReceiptText>? Invoices);

public sealed record RawReceiptText(
    string? StoreName, string? InvoiceNumber, string? IssuedAt, string? RandomCode, double? TotalAmount, string? SellerBan, string? Currency);
