namespace SplitBill.Api.Balances;

/// <param name="Paid">這位成員付出去的總額</param>
/// <param name="Owed">這位成員應分攤的總額</param>
/// <param name="Repaid">這位成員還給別人的總額</param>
/// <param name="Received">這位成員收到別人還款的總額</param>
/// <param name="Net">Paid - Owed + Repaid - Received。正數：別人欠他；負數：他欠別人</param>
/// <param name="LeftAt">離開群組的時間；null = 還在群組裡。結清才能離開，所以離開的人 Net 是 0</param>
public record MemberBalanceResponse(Guid MemberId, string DisplayName, long Paid, long Owed, long Repaid, long Received, long Net, DateTimeOffset? LeftAt = null);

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
