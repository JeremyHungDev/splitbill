namespace SplitBill.Api.Groups;

/// <param name="Members">第一位是建立群組的人自己</param>
public record CreateGroupRequest(string? Name, string? Currency, List<string>? Members);

/// <param name="Confirm">要和 <see cref="GroupEndpoints.DeleteConfirmation"/> 一樣，避免誤刪</param>
public record DeleteGroupRequest(string? Confirm);

public record AddMemberRequest(string? DisplayName);

/// <param name="LeftAt">離開群組的時間；null = 還在群組裡。離開的人仍會列出來，因為舊費用還會用到</param>
/// <param name="HasJoined">已經有人用邀請連結選了這個名字</param>
/// <param name="IsOwner">建立群組的人</param>
public record GroupMemberResponse(Guid Id, string DisplayName, DateTimeOffset? LeftAt, bool HasJoined, bool IsOwner);

/// <summary>group_members 的一列（timestamptz 經 Npgsql 讀出來是 UTC 的 DateTime）</summary>
internal sealed record MemberRow(Guid Id, string DisplayName, DateTime? LeftAt, bool HasJoined, bool IsOwner)
{
    public const string Select =
        """
        SELECT m.id, m.display_name AS DisplayName, m.left_at AS LeftAt, m.person_id IS NOT NULL AS HasJoined,
               COALESCE(m.person_id = g.owner_person_id, FALSE) AS IsOwner
        FROM group_members m JOIN groups g ON g.id = m.group_id
        """;

    public GroupMemberResponse ToResponse() => new(Id, DisplayName, LeftAt, HasJoined, IsOwner);
}

/// <param name="MyMemberId">目前這個人在群組裡是哪一位成員</param>
/// <param name="CanDelete">能不能刪除這個群組（只有架站的人可以）</param>
public record GroupResponse(
    Guid Id,
    string Name,
    string Currency,
    DateTimeOffset CreatedAt,
    IReadOnlyList<GroupMemberResponse> Members,
    Guid MyMemberId,
    bool CanDelete);

/// <summary>GET /groups 的列表項目（不含成員；要成員請呼叫 GET /groups/{id}）。MemberCount 不含已離開的</summary>
public record GroupSummaryResponse(
    Guid Id,
    string Name,
    string Currency,
    DateTimeOffset CreatedAt,
    int MemberCount,
    int ExpenseCount);
