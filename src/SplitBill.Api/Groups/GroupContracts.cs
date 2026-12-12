namespace SplitBill.Api.Groups;

public record CreateGroupRequest(string? Name, string? Currency, List<string>? Members);

public record GroupMemberResponse(Guid Id, string DisplayName);

public record GroupResponse(
    Guid Id,
    string Name,
    string Currency,
    DateTimeOffset CreatedAt,
    IReadOnlyList<GroupMemberResponse> Members);
