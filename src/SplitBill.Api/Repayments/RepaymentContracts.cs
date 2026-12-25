namespace SplitBill.Api.Repayments;

/// <param name="FromMemberId">付錢的人</param>
/// <param name="ToMemberId">收錢的人</param>
public record CreateRepaymentRequest(Guid? OpId, Guid? FromMemberId, Guid? ToMemberId, long? Amount);

/// <summary>整筆換成新的內容。Version：使用者畫面上看到的版本。</summary>
public record UpdateRepaymentRequest(Guid? OpId, int? Version, Guid? FromMemberId, Guid? ToMemberId, long? Amount);

public record RepaymentResponse(
    Guid Id,
    Guid GroupId,
    Guid OpId,
    Guid FromMemberId, string FromDisplayName,
    Guid ToMemberId, string ToDisplayName,
    long Amount,
    string Currency,
    DateTimeOffset CreatedAt,
    int Version = 1,
    DateTimeOffset? DeletedAt = null);
