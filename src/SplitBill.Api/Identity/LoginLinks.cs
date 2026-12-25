using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using ZXingCpp;

namespace SplitBill.Api.Identity;

public record MeResponse(bool SignedIn, string? DisplayName);
/// <param name="Url">對外網址（PublicUrl）的登入連結；沒設定對外網址時是 null，其他裝置連不到 localhost</param>
/// <param name="QrSvg">Url 的 QR Code，給手機掃</param>
public record LoginLinkResponse(string Token, DateTimeOffset ExpiresAt, string? Url, string? QrSvg);
public record LoginRequest(string? Token);

/// <summary>一次性登入連結：把同一個身分帶到另一台裝置（換手機、電腦和手機一起用）。</summary>
public static class LoginLinks
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    public static IEndpointRouteBuilder MapIdentityEndpoints(this IEndpointRouteBuilder app)
    {
        var identity = app.MapGroup("").WithTags("Identity");
        identity.MapGet("/me", GetMe).WithName("GetMe").AllowAnonymous();
        identity.MapPost("/me/login-links", CreateLoginLink).WithName("CreateLoginLink");
        identity.MapPost("/login", Login).WithName("Login").AllowAnonymous();
        return app;
    }

    /// <summary>displayName：最近加入的群組裡用的名字（建立新群組時預先填好）。</summary>
    private static async Task<IResult> GetMe(HttpContext http, NpgsqlDataSource db)
    {
        if (http.TryGetPerson() is not { } me) return Results.Ok(new MeResponse(false, null));
        await using var conn = await db.OpenConnectionAsync();
        return Results.Ok(new MeResponse(true, await conn.QueryFirstOrDefaultAsync<string>(
            "SELECT display_name FROM group_members WHERE person_id = @PersonId ORDER BY created_at DESC LIMIT 1", new { me.PersonId })));
    }

    /// <summary>只能產生自己的登入連結。</summary>
    private static async Task<IResult> CreateLoginLink(HttpContext http, NpgsqlDataSource db, IConfiguration config)
    {
        await using var conn = await db.OpenConnectionAsync();
        var (token, expiresAt) = await Create(conn, http.GetPerson().PersonId);
        var url = PublicLoginUrl(config["PublicUrl"], token);
        return Results.Ok(new LoginLinkResponse(token, expiresAt, url, url is null ? null : QrSvg(url)));
    }

    /// <summary>其他裝置打得開的登入連結；沒設定對外網址（或設成 localhost）時是 null。</summary>
    public static string? PublicLoginUrl(string? publicUrl, string token) =>
        Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) && !uri.IsLoopback
            ? $"{publicUrl.TrimEnd('/')}/?openExternalBrowser=1#/login/{token}"   // 參數的用途見 identity.js
            : null;

    public static string QrSvg(string text)
    {
        using var qr = new Barcode(text, new CreatorOptions(BarcodeFormat.QRCode));
        using var options = new WriterOptions { AddQuietZones = true };   // 四周要留白，相機才認得出來
        // 補上 viewBox，網頁才能放大
        return Regex.Replace(qr.ToSVG(options), "<svg width=\"(\\d+)\" height=\"(\\d+)\"", "$0 viewBox=\"0 0 $1 $2\"");
    }

    /// <summary>
    /// 這台裝置原本是另一個人（例如手機先用邀請連結加入過）時，手機自動輸入跟著換過去，
    /// 不然付款會一直送到沒有人看的那個身分。群組成員和帳目不動。
    /// 先改金鑰再改待確認：InboxEndpoints.Receive 會鎖住金鑰，所以正在寫入的那一筆也會一起帶走。
    /// </summary>
    private static Task MovePhones(NpgsqlConnection conn, NpgsqlTransaction tx, Guid from, Guid to) => conn.ExecuteAsync(
        """
        UPDATE phone_keys SET person_id = @to WHERE person_id = @from;
        UPDATE inbox_items SET person_id = @to WHERE person_id = @from;
        """,
        new { from, to }, tx);

    private static async Task<IResult> Login(LoginRequest request, HttpContext http, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // 一條 UPDATE 完成檢查和作廢：兩台裝置同時用同一個連結，只有一台會成功
        var personId = await conn.ExecuteScalarAsync<Guid?>(
            """
            UPDATE login_links SET used_at = now()
            WHERE token_hash = @hash AND used_at IS NULL AND expires_at > now()
            RETURNING person_id
            """,
            new { hash = Sessions.Hash(request.Token ?? "") }, tx);
        if (personId is null)
            return Results.Problem(statusCode: 404, title: "登入連結已經用過或過期，請重新產生一個");
        if (http.TryGetPerson() is { } before && before.PersonId != personId)
            await MovePhones(conn, tx, before.PersonId, personId.Value);
        var token = await Sessions.Start(conn, tx, http, personId.Value);
        await tx.CommitAsync();
        Sessions.SetCookie(http, token);
        return Results.NoContent();
    }

    private static async Task<(string Token, DateTimeOffset ExpiresAt)> Create(NpgsqlConnection conn, Guid personId)
    {
        var link = (Token: Sessions.NewToken(), ExpiresAt: DateTimeOffset.UtcNow + Lifetime);
        await conn.ExecuteAsync(
            """
            DELETE FROM login_links WHERE expires_at < now() - interval '1 day';
            INSERT INTO login_links (token_hash, person_id, expires_at) VALUES (@hash, @personId, @expiresAt)
            """,
            new { hash = Sessions.Hash(link.Token), personId, expiresAt = link.ExpiresAt.UtcDateTime });
        return link;
    }

    /// <summary>
    /// 指令：dotnet SplitBill.Api.dll login-link [成員 id]。在架站的電腦上執行，印出登入連結。
    /// 沒給成員 id：架站的人（第一次執行時建立）。給了：那位成員的身分，用在所有裝置都遺失的時候。
    /// </summary>
    public static async Task<int> RunCommand(string[] args, NpgsqlDataSource db, string publicUrl)
    {
        await using var conn = await db.OpenConnectionAsync();
        Guid? personId;
        if (args.Length > 1)
        {
            personId = Guid.TryParse(args[1], out var memberId)
                ? await conn.ExecuteScalarAsync<Guid?>("SELECT person_id FROM group_members WHERE id = @memberId", new { memberId })
                : null;
            if (personId is null)
            {
                Console.Error.WriteLine("找不到這位成員，或這位成員還沒有人用邀請連結加入");
                return 1;
            }
        }
        else
        {
            await conn.ExecuteAsync(
                "INSERT INTO people (id, is_site_owner) VALUES (@id, TRUE) ON CONFLICT (is_site_owner) WHERE is_site_owner DO NOTHING",
                new { id = Guid.CreateVersion7() });
            personId = await conn.ExecuteScalarAsync<Guid?>("SELECT id FROM people WHERE is_site_owner");
        }
        var link = await Create(conn, personId!.Value);
        Console.WriteLine($"{publicUrl.TrimEnd('/')}/#/login/{link.Token}");
        Console.Error.WriteLine($"只能用一次，{Lifetime.TotalMinutes:0} 分鐘內有效。");
        return 0;
    }
}
