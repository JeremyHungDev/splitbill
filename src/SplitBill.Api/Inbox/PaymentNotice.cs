using System.Text;
using System.Text.RegularExpressions;

namespace SplitBill.Api.Inbox;

/// <summary>
/// 從付款通知的文字找出店名和金額。LINE Pay 的格式：
///   LINE錢包 / 付款完成 / 商店：○○商店 / 金額：NT$ 100（可能分行，也可能擠在同一行）
/// </summary>
/// <param name="Merchant">沒寫就是 null</param>
/// <param name="Amount">新台幣整數；沒寫、外幣或有小數就是 null，讓使用者自己填</param>
public sealed partial record PaymentNotice(string? Merchant, long? Amount)
{
    public const int MaxMerchantLength = 100;   // 會帶進費用的說明，和它的上限一樣

    /// <summary>不是「付款完成」的通知（聊天訊息、付款失敗、退款…）回 null。</summary>
    public static PaymentNotice? Parse(string text)
    {
        text = Clean(text);
        if (!Paid().IsMatch(text) || NotPaid().IsMatch(text)) return null;
        return new PaymentNotice(FindMerchant(text), FindAmount(text));
    }

    /// <summary>
    /// 測試有沒有接通。兩種：SplitBill 在手機上跳的測試通知（文字在 inbox.js 的 TEST_NOTICE），
    /// 或在 MacroDroid 手動執行巨集（沒有通知，變數是空的或原樣留著 {not_title}）。
    /// </summary>
    public static bool IsTest(string text) => Clean(text) is var cleaned && (cleaned.Length == 0 || cleaned.Contains("SplitBill 測試"));

    /// <summary>
    /// 全形轉半形、換行統一、拿掉控制字元（PostgreSQL 的文字不能有 \0）和每行前後的空白。
    /// 手機會把短的和展開後的內文都送來，所以重複的行只留一次；手機沒換掉的變數（{not_text_big}）也拿掉。
    /// </summary>
    public static string Clean(string text)
    {
        text = text.Normalize(NormalizationForm.FormKC).ReplaceLineEndings("\n");
        text = string.Concat(text.Where(c => c == '\n' || !char.IsControl(c)));
        return string.Join('\n', text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && !Placeholder().IsMatch(line)).Distinct());
    }

    private static string? FindMerchant(string text)
    {
        var name = Merchants().Match(text).Groups[1].Value.Trim();
        if (name.Length > MaxMerchantLength)
            name = name[..(char.IsHighSurrogate(name[MaxMerchantLength - 1]) ? MaxMerchantLength - 1 : MaxMerchantLength)];
        return name.Length == 0 ? null : name;
    }

    // 有折抵時會有好幾個金額：先找實際付的，再找「金額」，最後才是任何一個 NT$
    private static long? FindAmount(string text)
    {
        foreach (var pattern in new[] { PaidAmount(), LabelledAmount(), AnyAmount() })
        {
            var match = pattern.Match(text);
            if (match.Success) return ToAmount(match.Groups[1].Value);
        }
        return null;
    }

    private static long? ToAmount(string digits) =>
        decimal.TryParse(digits.Replace(",", ""), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var value)
        && value > 0 && value == decimal.Truncate(value) && value <= 999_999_999 ? (long)value : null;

    [GeneratedRegex(@"^\{\w+\}$")]
    private static partial Regex Placeholder();

    private const string Twd = @"(?:(?:NT\$?|TWD|新台幣|新臺幣|\$)\s*)?";
    private const string Number = @"(\d[\d,]*(?:\.\d+)?)";

    [GeneratedRegex("付款(?:已)?完成|付款成功|完成付款|已付款")]
    private static partial Regex Paid();

    // 只認明確的說法：正常的付款通知也可能寫「如需取消或退款請洽商店」
    [GeneratedRegex("(?:未|無法)(?:付款|完成付款)|付款(?:失敗|未完成|已?取消)|已?取消付款|退款(?:完成|成功)|已退款")]
    private static partial Regex NotPaid();

    // 店名到行尾，或到同一行的下一個「欄位：」為止（店名本身可能有「時間」「金額」這些字，所以一定要有冒號才算）
    [GeneratedRegex(@"(?:商店名稱|商店|商家|店家|店名)\s*:[^\S\n]*([^\n]+?)(?=\s+[^\s:]{2,8}\s*:|\n|$)")]
    private static partial Regex Merchants();

    [GeneratedRegex(@"(?:實付金額|實際付款金額|付款金額)\s*:?\s*" + Twd + Number, RegexOptions.IgnoreCase)]
    private static partial Regex PaidAmount();

    [GeneratedRegex(@"金額\s*:?\s*" + Twd + Number, RegexOptions.IgnoreCase)]
    private static partial Regex LabelledAmount();

    [GeneratedRegex(@"(?:NT\$?|TWD|新台幣|新臺幣|(?<![A-Za-z])\$)\s*" + Number, RegexOptions.IgnoreCase)]
    private static partial Regex AnyAmount();
}
