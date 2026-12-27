using SplitBill.Api.Currencies;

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
    Guid? InboxItemId = null,     // 選填：由哪一筆待確認記的（GET /me/inbox），記好後它就不再是待確認
    ForeignRequest? Foreign = null);   // 選填：用其他幣別付的。帶了就不要帶 amount，由伺服器換算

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
    string? Description = null,
    ForeignRequest? Foreign = null);

/// <summary>哪一天有幾筆費用（消費發生地的日期）</summary>
public record ExpenseDateResponse(DateOnly Date, int Count);

public record ExpenseSplitResponse(Guid MemberId, string DisplayName, long Share);

/// <param name="Amount">結算幣別的整數；用其他幣別付的就是換算後的金額</param>
/// <param name="Foreign">用其他幣別付的：原幣金額和匯率。null = 直接用結算幣別付的</param>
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
    DateTimeOffset? DeletedAt = null,
    Foreign? Foreign = null);
