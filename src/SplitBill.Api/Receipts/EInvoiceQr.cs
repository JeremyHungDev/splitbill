using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SplitBill.Api.Receipts;

public sealed record EInvoiceItem(string Name, decimal Quantity, decimal UnitPrice);

/// <param name="SalesAmount">銷售額（未稅），整數元</param>
/// <param name="TotalAmount">總計額（含稅），整數元；記帳用這個</param>
/// <param name="BuyerBan">買方統編；一般消費者（00000000）為 null</param>
/// <param name="ItemsComplete">QR Code 裡的品項是否就是整張發票的全部品項</param>
public sealed record EInvoice(
    string InvoiceNumber,
    DateOnly InvoiceDate,
    string RandomCode,
    long SalesAmount,
    long TotalAmount,
    string? BuyerBan,
    string SellerBan,
    int? ItemCountInQr,
    int? ItemCountTotal,
    int? Encoding,
    bool ItemsComplete,
    IReadOnlyList<EInvoiceItem> Items,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 台灣電子發票證明聯的 QR Code 解析（財政部規格：左邊一個、右邊一個）。
///
/// 左 QR：前 77 字元是固定欄位
///   [0,10)  發票字軌號碼        AB12345678
///   [10,17) 開立日期（民國）    1131212 = 2024-12-12
///   [17,21) 隨機碼              4 位數字
///   [21,29) 銷售額（未稅）      8 位 16 進位
///   [29,37) 總計額（含稅）      8 位 16 進位
///   [37,45) 買方統編            沒有時是 00000000
///   [45,53) 賣方統編
///   [53,77) 加密驗證資訊        24 字元
/// 之後以「:」分隔：營業人自行使用區（10 碼）、QR 記載的品目筆數、交易品目總筆數、
/// 中文編碼參數（0 = Big5、1 = UTF-8、2 = Base64），然後是重複的「品名:數量:單價」。
///
/// 右 QR：以「**」開頭，後面直接接續左 QR 沒寫完的品項文字（可能從任何位置切開），
/// 所以要先把兩段字串接起來再用「:」切。
///
/// 實際發票的格式偏差（都容錯處理）：
///   - 有些店家（例：全家）在中文編碼參數後面漏了「:」，變成「…:2:0:1茉香綠茶:1:49」。
///   - 右 QR 結尾會補一串空白，或控制字元（例：0x14）。
///   - 交易品目總筆數可能填 0，QR 裡的品項單價也不含折扣。
///
/// 這裡只解析格式，不向財政部驗證真偽（加密驗證資訊需要營業人的金鑰才能驗）。
/// Big5 的解碼在讀 QR 的那一層處理（需要原始位元組），這裡收到的已經是字串。
/// </summary>
public static partial class EInvoiceQr
{
    public const int HeaderLength = 77;

    [GeneratedRegex(@"^[A-Z]{2}\d{8}\d{7}\d{4}[0-9A-Fa-f]{16}\d{16}")]
    private static partial Regex HeaderPattern();

    /// <summary>看起來像左 QR（發票的固定欄位）。</summary>
    public static bool IsLeft(string? text) =>
        text is { Length: >= HeaderLength } && HeaderPattern().IsMatch(text);

    /// <summary>右 QR 一律以「**」開頭。</summary>
    public static bool IsRight(string? text) => text is not null && text.StartsWith("**", StringComparison.Ordinal);

    /// <summary>左 QR 的中文編碼參數（0 = Big5、1 = UTF-8、2 = Base64）；讀不到時回 null。讀 QR 那一層用它決定要不要用 Big5 重讀。</summary>
    public static int? EncodingFlag(string left)
    {
        if (!IsLeft(left)) return null;
        var tail = left[HeaderLength..];
        if (tail.Length == 0 || tail[0] != ':') return null;
        return SplitEncodingField(tail[1..].Split(':').ElementAtOrDefault(3)).Encoding;
    }

    /// <summary>
    /// 一張照片裡的所有電子發票（照片上由上到下、由左到右）。同一個發票號碼只算一次。
    /// 右 QR 裡沒有發票號碼，只能看位置配給左 QR，見 <see cref="Pair"/>。
    /// </summary>
    public static IReadOnlyList<EInvoice> ParseAll(IReadOnlyList<DecodedQr> codes) =>
        Pair(codes)
            .Select(p => TryParse(p.Left.Text, p.Right?.Text, out _))
            .OfType<EInvoice>()
            .DistinctBy(i => i.InvoiceNumber)
            .ToList();

    /// <summary>
    /// 把右 QR 配給同一張發票的左 QR。規則：以左 QR 自己的方向為準（照片歪了、倒了都一樣），
    /// 右 QR 要在它的右邊 0.6–3.5 個 QR 寬、上下偏移不到 1 個 QR 寬；有多個候選時先配最近的。
    /// 方向很重要：兩張發票左右並排時，第一張的右 QR 和第二張的左 QR 可能差不多近，但它在第二張左 QR 的「左邊」。
    /// 只有一個左 QR 和一個右 QR 時，位置不合也照舊配在一起（和以前一張照片一張發票的行為一樣）。
    /// 回傳順序：照片上由上到下、同一列由左到右。
    /// </summary>
    public static IReadOnlyList<(DecodedQr Left, DecodedQr? Right)> Pair(IReadOnlyList<DecodedQr> codes)
    {
        var lefts = codes.Where(c => IsLeft(c.Text)).ToList();
        var rights = codes.Where(c => IsRight(c.Text)).ToList();

        var candidates = new List<(int L, int R, double Score)>();
        for (var l = 0; l < lefts.Count; l++)
        for (var r = 0; r < rights.Count; r++)
            if (PairScore(lefts[l], rights[r]) is { } score) candidates.Add((l, r, score));
        if (lefts.Count == 1 && rights.Count == 1 && candidates.Count == 0) candidates.Add((0, 0, 0));

        var rightOf = new DecodedQr?[lefts.Count];
        var used = new bool[rights.Count];
        foreach (var (l, r, _) in candidates.OrderBy(c => c.Score))
        {
            if (rightOf[l] is not null || used[r]) continue;
            rightOf[l] = rights[r];
            used[r] = true;
        }

        return ReadingOrder(lefts.Select((left, i) => (left, rightOf[i])).ToList());
    }

    /// <summary>至少有一張發票，而且每個左 QR、右 QR 都有配到對（讀碼可以停了）。</summary>
    public static bool AllPaired(IReadOnlyList<DecodedQr> codes)
    {
        var pairs = Pair(codes);
        return pairs.Count > 0 && pairs.All(p => p.Right is not null) && pairs.Count == codes.Count(c => IsRight(c.Text));
    }

    // 越小越像同一張發票；不可能是同一張時回 null
    private static double? PairScore(DecodedQr left, DecodedQr right)
    {
        var size = (left.Size + right.Size) / 2;
        if (size <= 0) return null;
        var rad = left.Angle * Math.PI / 180;
        var (dx, dy) = (right.X - left.X, right.Y - left.Y);
        var along = (dx * Math.Cos(rad) + dy * Math.Sin(rad)) / size;      // 往左 QR 的右方
        var across = (-dx * Math.Sin(rad) + dy * Math.Cos(rad)) / size;    // 往左 QR 的下方
        if (along is < 0.6 or > 3.5 || Math.Abs(across) > 1.0) return null;
        return along + 2 * Math.Abs(across);
    }

    // 先依 Y 分列（同一列：和該列第一張的 Y 差不到 1.5 個 QR 寬），每列再依 X 排
    private static List<(DecodedQr Left, DecodedQr? Right)> ReadingOrder(List<(DecodedQr Left, DecodedQr? Right)> pairs)
    {
        var rows = new List<List<(DecodedQr Left, DecodedQr? Right)>>();
        foreach (var pair in pairs.OrderBy(p => p.Left.Y))
        {
            var row = rows.LastOrDefault();
            if (row is not null && pair.Left.Y - row[0].Left.Y < row[0].Left.Size * 1.5) row.Add(pair);
            else rows.Add([pair]);
        }
        return rows.SelectMany(row => row.OrderBy(p => p.Left.X)).ToList();
    }

    public static EInvoice? TryParse(string left, string? right, out string? error)
    {
        error = null;
        if (!IsLeft(left))
        {
            error = "不是電子發票的左 QR Code（前 77 字元格式不符）";
            return null;
        }

        var warnings = new List<string>();
        var invoiceNumber = left[..10];

        if (!TryParseRocDate(left[10..17], out var date))
        {
            error = $"開立日期格式錯誤：{left[10..17]}";
            return null;
        }

        var randomCode = left[17..21];
        var salesAmount = long.Parse(left[21..29], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var totalAmount = long.Parse(left[29..37], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var buyerBan = left[37..45] == "00000000" ? null : left[37..45];
        var sellerBan = left[45..53];

        if (right is not null && !IsRight(right))
        {
            warnings.Add("右 QR Code 不是以 ** 開頭，已忽略");
            right = null;
        }

        // 左 QR 第 77 字元之後的部分接上右 QR（去掉 **）；結尾補的空白 / 控制字元去掉
        var tail = TrimPadding(left[HeaderLength..]) + (right is null ? "" : TrimPadding(right[2..]));
        int? countInQr = null, countTotal = null, encoding = null;
        var items = new List<EInvoiceItem>();

        if (tail.Length == 0)
        {
            warnings.Add("QR Code 沒有品項資訊");
        }
        else if (tail[0] != ':')
        {
            warnings.Add("第 77 字元之後不是「:」，品項資訊無法解析");
        }
        else
        {
            var fields = tail[1..].Split(':');
            // fields[0] = 營業人自行使用區
            countInQr = ParseIntOrNull(fields.ElementAtOrDefault(1));
            countTotal = ParseIntOrNull(fields.ElementAtOrDefault(2));
            var (encodingFlag, gluedName) = SplitEncodingField(fields.ElementAtOrDefault(3));
            encoding = encodingFlag;

            var itemFields = fields.Skip(4).ToList();
            if (gluedName is not null) itemFields.Insert(0, gluedName);   // 漏掉「:」時黏在編碼參數後面的第一個品名
            if (encoding == 2 && itemFields.Count > 0)
            {
                // Base64：品項區整段是 Base64 編碼的 UTF-8 文字
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(string.Join(':', itemFields)));
                    itemFields = decoded.Split(':').ToList();
                }
                catch (FormatException)
                {
                    warnings.Add("品項標示為 Base64，但內容不是有效的 Base64");
                    itemFields = [];
                }
            }

            // 結尾多出來的「:」會產生空字串，去掉
            while (itemFields.Count > 0 && itemFields[^1].Length == 0) itemFields.RemoveAt(itemFields.Count - 1);

            if (itemFields.Count % 3 != 0)
                warnings.Add($"品項欄位數 {itemFields.Count} 不是 3 的倍數，最後一筆不完整（可能少了右 QR Code）");

            for (var i = 0; i + 2 < itemFields.Count; i += 3)
            {
                var name = itemFields[i].Trim();
                if (decimal.TryParse(itemFields[i + 1], NumberStyles.Number, CultureInfo.InvariantCulture, out var qty)
                    && decimal.TryParse(itemFields[i + 2], NumberStyles.Number, CultureInfo.InvariantCulture, out var price))
                    items.Add(new EInvoiceItem(name, qty, price));
                else
                    warnings.Add($"品項「{name}」的數量或單價不是數字");
            }

            if (countInQr is { } n && n != items.Count)
                warnings.Add($"QR Code 標示 {n} 筆品項，實際解析出 {items.Count} 筆" + (right is null ? "（沒有右 QR Code）" : ""));
        }

        // 品項完整時，順便核對金額（只當提醒，不擋）
        var complete = countTotal is { } total && total == items.Count && items.Count > 0;
        if (complete)
        {
            var sum = items.Sum(i => i.Quantity * i.UnitPrice);
            if (sum != totalAmount && sum != salesAmount)
                warnings.Add($"品項小計 {sum} 和發票總額 {totalAmount} 不一致（可能有折扣或捨入）");
        }
        else if (items.Count > 0)
        {
            // 品項不完整時只能檢查「比總額還多」：QR 的單價不含折扣，發票總額才是實付
            var sum = items.Sum(i => i.Quantity * i.UnitPrice);
            if (sum > totalAmount)
                warnings.Add($"品項小計 {sum} 比發票總額 {totalAmount} 多，可能有折扣（QR Code 沒有折扣明細），金額以發票總額為準");
        }

        return new EInvoice(invoiceNumber, date, randomCode, salesAmount, totalAmount, buyerBan, sellerBan,
            countInQr, countTotal, encoding, complete, items, warnings);
    }

    /// <summary>民國年 3 碼 + 月日 4 碼，例如 1131212 → 2024-12-12。</summary>
    public static bool TryParseRocDate(string s, out DateOnly date)
    {
        date = default;
        if (s.Length != 7 || !int.TryParse(s[..3], out var rocYear) || !int.TryParse(s[3..5], out var month)
            || !int.TryParse(s[5..7], out var day))
            return false;
        var year = rocYear + 1911;
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        date = new DateOnly(year, month, day);
        return true;
    }

    // 「1」→ (1, null)；「1茉香綠茶」（漏了「:」）→ (1, "茉香綠茶")；其他 → (null, null)
    private static (int? Encoding, string? GluedName) SplitEncodingField(string? field)
    {
        if (ParseIntOrNull(field) is { } flag) return (flag, null);
        if (field is { Length: > 1 } && field[0] is >= '0' and <= '2') return (field[0] - '0', field[1..]);
        return (null, null);
    }

    private static string TrimPadding(string s)
    {
        var end = s.Length;
        while (end > 0 && (char.IsWhiteSpace(s[end - 1]) || char.IsControl(s[end - 1]))) end--;
        return s[..end];
    }

    private static int? ParseIntOrNull(string? s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}
