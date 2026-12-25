namespace SplitBill.Api.Groups;

public record CreateGroupRequest(string? Name, string? Currency, List<string>? Members);

public record GroupMemberResponse(Guid Id, string DisplayName);

public record GroupResponse(
    Guid Id,
    string Name,
    string Currency,
    DateTimeOffset CreatedAt,
    IReadOnlyList<GroupMemberResponse> Members);

/// <summary>GET /groups 的列表項目（不含成員；要成員請呼叫 GET /groups/{id}）</summary>
public record GroupSummaryResponse(
    Guid Id,
    string Name,
    string Currency,
    DateTimeOffset CreatedAt,
    int MemberCount,
    int ExpenseCount);
