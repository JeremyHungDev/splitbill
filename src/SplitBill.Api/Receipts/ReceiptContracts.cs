namespace SplitBill.Api.Receipts;

/// <param name="QrTexts">照片裡讀到的所有 QR Code 原文</param>
/// <param name="Invoices">
/// 照片裡的每一張發票（一張照片可以拍好幾張），照片上由上到下、由左到右。
/// 每張有 QR Code 解析結果、照片文字辨識結果和合併後的 summary（記帳用：QR Code 為主，店名和時間來自照片文字）。
/// 什麼都沒讀到時是空的。
/// </param>
/// <param name="TextRead">照片文字辨識用的模型和花的時間；還沒讀過（POST …/read-text）時為 null</param>
/// <param name="PhotoUrl">照片本身（GET）</param>
public record ReceiptResponse(
    Guid Id,
    Guid GroupId,
    string ContentType,
    int SizeBytes,
    int Width,
    int Height,
    DateTimeOffset UploadedAt,
    IReadOnlyList<string> QrTexts,
    IReadOnlyList<ReceiptInvoice> Invoices,
    ReceiptTextReadInfo? TextRead,
    string PhotoUrl);

public record ReceiptTextReadInfo(string Model, long ElapsedMs);

/// <summary>POST /einvoice/parse：直接貼 QR Code 文字解析（掃描器、測試用）</summary>
public record ParseEInvoiceRequest(string? Left, string? Right);
