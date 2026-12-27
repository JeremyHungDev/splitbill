using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace SplitBill.Api.Identity;

/// <summary>目前這個請求是誰。MemberId / IsOwner：網址裡那個群組的（不是群組的網址時是 null / false）。IsSiteOwner：架站的人。</summary>
public sealed record CurrentPerson(Guid PersonId, Guid? MemberId, bool IsOwner, bool IsSiteOwner);

/// <summary>裝置的登入狀態：cookie 存隨機字串，資料庫只存它的雜湊。</summary>
public static class Sessions
{
    public const string CookieName = "splitbill_session";
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(400);   // Chrome 允許的上限；有在用就會一直延長

    public static string NewToken(int bytes = 32) => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(bytes));

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static CurrentPerson? TryGetPerson(this HttpContext http) => http.Items[typeof(CurrentPerson)] as CurrentPerson;

    /// <summary>需要身分的 API 用；AccessMiddleware 已經擋掉沒有身分的請求。</summary>
    public static CurrentPerson GetPerson(this HttpContext http) =>
        http.TryGetPerson() ?? throw new InvalidOperationException("這個 API 沒有經過 AccessMiddleware 檢查");

    /// <summary>這台裝置改用 personId 的身分。原本的登入狀態作廢。交易完成後再呼叫 SetCookie。</summary>
    public static async Task<string> Start(NpgsqlConnection conn, NpgsqlTransaction tx, HttpContext http, Guid personId)
    {
        if (http.Request.Cookies[CookieName] is { Length: > 0 } old)
            await conn.ExecuteAsync("DELETE FROM sessions WHERE token_hash = @hash", new { hash = Hash(old) }, tx);
        var token = NewToken();
        await conn.ExecuteAsync("INSERT INTO sessions (token_hash, person_id) VALUES (@hash, @personId)", new { hash = Hash(token), personId }, tx);
        return token;
    }

    // SameSite=Lax：別的網站發出的 POST 不會帶上 cookie，所以不需要另外的 CSRF token
    public static void SetCookie(HttpContext http, string token) =>
        http.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = http.Request.IsHttps,
            MaxAge = CookieLifetime,
            Path = "/",
        });
}
