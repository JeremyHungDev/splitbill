namespace SplitBill.Api.Expenses;

public record CreateExpenseRequest(
    Guid? OpId,
    Guid? PayerId,
    long? Amount,
    List<Guid>? ParticipantIds,
    DateTimeOffset? OccurredAt,
    string? OccurredTz,
    Guid? ReceiptId = null,    // 選填：連結 POST /groups/{id}/receipts 上傳的收據
    string? Description = null,   // 選填：店家 / 說明，最多 100 字
    Guid? InboxItemId = null);    // 選填：由哪一筆待確認記的（GET /me/inbox），記好後它就不再是待確認

/// <summary>整筆換成新的內容。Version：使用者畫面上看到的版本。</summary>
public record UpdateExpenseRequest(
    Guid? OpId,
    int? Version,
    Guid? PayerId,
    long? Amount,
    List<Guid>? ParticipantIds,
    DateTimeOffset? OccurredAt,
    string? OccurredTz,
    Guid? ReceiptId = null,
    string? Description = null);

public record ExpenseSplitResponse(Guid MemberId, string DisplayName, long Share);

public record ExpenseResponse(
    Guid Id,
    Guid GroupId,
    Guid OpId,
    Guid PayerId,
    long Amount,
    string Currency,
    int Version,
    DateTimeOffset OccurredAt,
    string OccurredTz,
    DateTimeOffset ReceivedAt,
    IReadOnlyList<ExpenseSplitResponse> Splits,
    Guid? ReceiptId = null,
    string? Description = null,
    DateTimeOffset? DeletedAt = null);
