namespace SplitBill.Api.Expenses;

public record CreateExpenseRequest(
    Guid? OpId,
    Guid? PayerId,
    long? Amount,
    List<Guid>? ParticipantIds,
    DateTimeOffset? OccurredAt,
    string? OccurredTz);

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
    IReadOnlyList<ExpenseSplitResponse> Splits);
