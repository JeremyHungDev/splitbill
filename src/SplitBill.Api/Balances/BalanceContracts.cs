namespace SplitBill.Api.Balances;

/// <param name="Paid">這位成員付出去的總額</param>
/// <param name="Owed">這位成員應分攤的總額</param>
/// <param name="Net">Paid - Owed。正數：別人欠他；負數：他欠別人</param>
public record MemberBalanceResponse(Guid MemberId, string DisplayName, long Paid, long Owed, long Net);

public record SettlementResponse(
    Guid FromMemberId, string FromDisplayName,
    Guid ToMemberId, string ToDisplayName,
    long Amount);

public record GroupBalanceResponse(
    Guid GroupId,
    string Currency,
    int ExpenseCount,
    long TotalAmount,
    IReadOnlyList<MemberBalanceResponse> Members,
    IReadOnlyList<SettlementResponse> Settlements);
