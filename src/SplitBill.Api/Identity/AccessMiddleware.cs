using Dapper;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace SplitBill.Api.Identity;

/// <summary>
/// 所有 API 的權限檢查，預設拒絕：
///   * 沒有身分 → 401（標了 AllowAnonymous 的除外）。
///   * 網址有 {groupId} 時，要是那個群組目前的成員，否則 404（不透露群組存不存在）。刪掉的群組對所有人都是 404。
/// 新的群組 API 只要路由參數叫 groupId 就自動受保護。只有建立者能做的事由各 API 自己檢查 IsOwner。
/// </summary>
public sealed class AccessMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, NpgsqlDataSource db)
    {
        if (http.GetEndpoint() is not { } endpoint)
        {
            await next(http);
            return;
        }

        Guid? groupId = Guid.TryParse(http.GetRouteValue("groupId")?.ToString(), out var id) ? id : null;
        var person = await Identify(http, db, groupId);
        http.Items[typeof(CurrentPerson)] = person;

        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null)
        {
            var denied = person is null ? Results.Problem(statusCode: 401, title: "請先用邀請連結加入")
                : groupId is not null && person.MemberId is null ? Results.Problem(statusCode: 404, title: "找不到群組")
                : null;
            if (denied is not null)
            {
                await denied.ExecuteAsync(http);
                return;
            }
        }
        await next(http);
    }

    private static async Task<CurrentPerson?> Identify(HttpContext http, NpgsqlDataSource db, Guid? groupId)
    {
        if (http.Request.Cookies[Sessions.CookieName] is not { Length: > 0 } token) return null;
        var hash = Sessions.Hash(token);

        await using var conn = await db.OpenConnectionAsync();
        var row = await conn.QuerySingleOrDefaultAsync<SessionRow>(
            """
            SELECT s.person_id AS PersonId, m.id AS MemberId, COALESCE(g.owner_person_id = s.person_id, FALSE) AS IsOwner,
                   p.is_site_owner AS IsSiteOwner, s.last_seen_at < now() - interval '1 day' AS NeedsRefresh
            FROM sessions s
            JOIN people p ON p.id = s.person_id
            LEFT JOIN groups g ON g.id = @groupId AND g.deleted_at IS NULL
            LEFT JOIN group_members m ON m.group_id = g.id AND m.person_id = s.person_id AND m.left_at IS NULL
            WHERE s.token_hash = @hash
            """,
            new { hash, groupId });
        if (row is null) return null;

        if (row.NeedsRefresh)   // 一天最多一次：延長 cookie，順便知道哪些裝置還在用
        {
            await conn.ExecuteAsync("UPDATE sessions SET last_seen_at = now() WHERE token_hash = @hash", new { hash });
            Sessions.SetCookie(http, token);
        }
        return new CurrentPerson(row.PersonId, row.MemberId, row.IsOwner, row.IsSiteOwner);
    }

    private sealed record SessionRow(Guid PersonId, Guid? MemberId, bool IsOwner, bool IsSiteOwner, bool NeedsRefresh);
}
