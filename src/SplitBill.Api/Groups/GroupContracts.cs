namespace SplitBill.Api.Groups;

public record CreateGroupRequest(string? Name, string? Currency, List<string>? Members);

public record AddMemberRequest(string? DisplayName);

/// <param name="LeftAt">離開群組的時間；null = 還在群組裡。離開的人仍會列出來，因為舊費用還會用到</param>
public record GroupMemberResponse(Guid Id, string DisplayName, DateTimeOffset? LeftAt = null);

/// <summary>group_members 的一列（timestamptz 經 Npgsql 讀出來是 UTC 的 DateTime）</summary>
internal sealed record MemberRow(Guid Id, string DisplayName, DateTime? LeftAt)
{
    public GroupMemberResponse ToResponse() => new(Id, DisplayName, LeftAt);
}

public record GroupResponse(
    Guid Id,
    string Name,
    string Currency,
    DateTimeOffset CreatedAt,
    IReadOnlyList<GroupMemberResponse> Members);

/// <summary>GET /groups 的列表項目（不含成員；要成員請呼叫 GET /groups/{id}）。MemberCount 不含已離開的</summary>
public record GroupSummaryResponse(
    Guid Id,
    string Name,
    string Currency,
    DateTimeOffset CreatedAt,
    int MemberCount,
    int ExpenseCount);
