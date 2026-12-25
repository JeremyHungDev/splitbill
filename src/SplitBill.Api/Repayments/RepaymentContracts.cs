namespace SplitBill.Api.Repayments;

/// <param name="FromMemberId">付錢的人</param>
/// <param name="ToMemberId">收錢的人</param>
public record CreateRepaymentRequest(Guid? OpId, Guid? FromMemberId, Guid? ToMemberId, long? Amount);

public record RepaymentResponse(
    Guid Id,
    Guid GroupId,
    Guid OpId,
    Guid FromMemberId, string FromDisplayName,
    Guid ToMemberId, string ToDisplayName,
    long Amount,
    string Currency,
    DateTimeOffset CreatedAt);
