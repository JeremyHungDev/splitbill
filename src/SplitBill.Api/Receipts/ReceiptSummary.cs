namespace SplitBill.Api.Receipts;

/// <summary>
/// 記帳要用的收據資訊：合併 QR Code（電子發票）和照片文字辨識的結果。
/// 規則：QR Code 有的欄位以 QR 為準（機器可讀、不會讀錯）；店名和時分秒 QR 裡沒有，用照片文字；
/// QR 讀不到時全部用照片文字。兩邊不一致時加一筆提醒。
/// </summary>
/// <param name="IssuedOn">開立日期</param>
/// <param name="IssuedAt">開立時間（當地時間）；只有日期、沒讀到時分秒時為 null</param>
/// <param name="Currency">金額的幣別：台灣電子發票（有 QR Code 或發票號碼）一定是 TWD，其他看照片文字；看不出來時為 null</param>
/// <param name="EventOn">活動門票的活動日期（不是消費日期，記在說明裡）；其他憑證是 null</param>
/// <param name="Source">qr、text、qr+text 或 none</param>
public sealed record ReceiptSummary(
    string? InvoiceNumber,
    string? MerchantName,
    string? SellerBan,
    decimal? TotalAmount,
    DateOnly? IssuedOn,
    DateTime? IssuedAt,
    string? Currency,
    string Source,
    IReadOnlyList<string> Warnings,
    DateOnly? EventOn = null)
{
    public static ReceiptSummary Build(EInvoice? qr, ReceiptText? text)
    {
        var warnings = new List<string>();
        if (text is not null) warnings.AddRange(text.Warnings);

        if (qr is not null && text is not null)
        {
            if (text.InvoiceNumber is not null && text.InvoiceNumber != qr.InvoiceNumber)
                warnings.Add($"照片文字讀到的發票號碼 {text.InvoiceNumber} 和 QR Code（{qr.InvoiceNumber}）不同，以 QR Code 為準");
            if (text.TotalAmount is not null && text.TotalAmount != qr.TotalAmount)
                warnings.Add($"照片文字讀到的總計 {text.TotalAmount} 和 QR Code（{qr.TotalAmount}）不同，以 QR Code 為準");
            if (text.SellerBan is not null && text.SellerBan != qr.SellerBan)
                warnings.Add($"照片文字讀到的賣方統編 {text.SellerBan} 和 QR Code（{qr.SellerBan}）不同，以 QR Code 為準");
        }

        var issuedOn = qr?.InvoiceDate ?? (text?.IssuedAt is { } t ? DateOnly.FromDateTime(t) : null);
        DateTime? issuedAt = null;
        if (text?.IssuedAt is { } at && text.IssuedAt.Value.TimeOfDay != TimeSpan.Zero)
        {
            if (issuedOn is null || DateOnly.FromDateTime(at) == issuedOn) issuedAt = at;
            else warnings.Add($"照片文字讀到的日期 {at:yyyy-MM-dd} 和 QR Code（{issuedOn:yyyy-MM-dd}）不同，時間沒有帶入");
        }

        var source = (qr, text) switch
        {
            (not null, not null) => "qr+text",
            (not null, null) => "qr",
            (null, not null) => "text",
            _ => "none",
        };

        return new ReceiptSummary(
            qr?.InvoiceNumber ?? text?.InvoiceNumber,
            text?.StoreName,
            qr?.SellerBan ?? text?.SellerBan,
            qr?.TotalAmount ?? text?.TotalAmount,
            issuedOn,
            issuedAt,
            qr is not null || text?.InvoiceNumber is not null ? "TWD" : text?.Currency,
            source,
            warnings,
            qr is null && text?.EventAt is { } e ? DateOnly.FromDateTime(e) : null);
    }
}

/// <summary>照片裡的一張發票：QR Code 解析結果、照片文字辨識結果（兩者可能只有一個）和合併後的記帳資訊。</summary>
public sealed record ReceiptInvoice(EInvoice? EInvoice, ReceiptText? Text, ReceiptSummary Summary)
{
    /// <summary>
    /// 把照片文字辨識的每一筆對到 QR Code 讀到的發票：
    ///   1. 發票號碼相同；
    ///   2. 總計相同，而且兩邊都只有這一筆是這個金額；
    ///   3. 剩下的筆數一樣時照順序對（兩邊都是照片上由上到下、由左到右）。
    /// 對不到的 QR 發票只有 QR 資料；對不到的文字結果另外成一張（QR 讀不到的發票，例如褪色）。
    /// </summary>
    public static IReadOnlyList<ReceiptInvoice> Match(IReadOnlyList<EInvoice> qr, IReadOnlyList<ReceiptText> text)
    {
        var texts = text.Where(t => t.HasContent).ToList();
        var matched = new ReceiptText?[qr.Count];

        void Take(int i, ReceiptText t) { matched[i] = t; texts.Remove(t); }

        for (var i = 0; i < qr.Count; i++)
            if (texts.FirstOrDefault(t => t.InvoiceNumber == qr[i].InvoiceNumber) is { } byNumber) Take(i, byNumber);

        for (var i = 0; i < qr.Count; i++)
        {
            if (matched[i] is not null) continue;
            var total = qr[i].TotalAmount;
            var sameTotal = texts.Where(t => t.TotalAmount == total).ToList();
            var qrSameTotal = Enumerable.Range(0, qr.Count).Count(j => matched[j] is null && qr[j].TotalAmount == total);
            if (sameTotal.Count == 1 && qrSameTotal == 1) Take(i, sameTotal[0]);
        }

        var unmatched = Enumerable.Range(0, qr.Count).Where(i => matched[i] is null).ToList();
        if (unmatched.Count == texts.Count)
            foreach (var i in unmatched) Take(i, texts[0]);

        var result = qr.Select((inv, i) => new ReceiptInvoice(inv, matched[i], ReceiptSummary.Build(inv, matched[i]))).ToList();

        // 只有文字的發票照模型給的順序插回去：放在它前一筆（有對到 QR 的）後面，維持照片上的順序
        var all = text.Where(t => t.HasContent).ToList();
        var insertAt = 0;
        foreach (var t in all)
        {
            if (texts.Any(x => ReferenceEquals(x, t)))
                result.Insert(insertAt++, new ReceiptInvoice(null, t, ReceiptSummary.Build(null, t)));
            else
                insertAt = result.FindIndex(r => ReferenceEquals(r.Text, t)) + 1;
        }
        return result;
    }
}
