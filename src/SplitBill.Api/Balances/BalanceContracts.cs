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

/// <summary>群組用到（或訂過匯率）的其他幣別。</summary>
/// <param name="Rate">群組自己訂的匯率；null = 沒訂，新增費用時用市場匯率</param>
/// <param name="MinRate">已經記的費用裡最低的匯率；沒有費用時為 null</param>
public record CurrencyUsageResponse(string Currency, int ExpenseCount, decimal TotalAmount, decimal? Rate, decimal? MinRate, decimal? MaxRate);

/// <param name="SettledThrough">
/// 最近一次大家都結清的時間；這之前（含）記的費用和還款都已經結清。null = 還沒有結清過。
/// 用現在的內容重算：結清後又改了或刪了以前的紀錄，讓餘額不再是 0，就不算結清
/// </param>
public record GroupBalanceResponse(
    Guid GroupId,
    string Currency,
    int ExpenseCount,
    long TotalAmount,
    IReadOnlyList<MemberBalanceResponse> Members,
    IReadOnlyList<SettlementResponse> Settlements,
    IReadOnlyList<CurrencyUsageResponse> OtherCurrencies,
    DateTimeOffset? SettledThrough);
