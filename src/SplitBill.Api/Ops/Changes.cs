using Dapper;
using Npgsql;
using SplitBill.Api.Identity;

namespace SplitBill.Api.Ops;

/// <summary>刪除、復原費用或還款。Version：使用者畫面上看到的版本，和資料庫不同就回 409，不會蓋掉別人剛改的。</summary>
public record VersionedRequest(Guid? OpId, int? Version)
{
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (OpId is null || OpId == Guid.Empty) errors["opId"] = ["opId 必填（由客戶端產生的 UUID）"];
        if (Version is null or <= 0) errors["version"] = ["version 必填（目前看到的版本）"];
        return errors;
    }
}

/// <summary>成員，以及他目前是不是已經離開。</summary>
public sealed record OpMember(Guid Id, string DisplayName, bool HasLeft);

/// <summary>修改既有的費用或還款：冪等、版本檢查，以及「已離開的人淨額一定是 0」。</summary>
public static class Changes
{
    /// <summary>change 的結果：Error 不是 null 就回滾並回傳它，否則 ResultJson 是要回給客戶端、也存進 ops 的內容。</summary>
    public readonly record struct Outcome(IResult? Error, string ResultJson)
    {
        public static Outcome Fail(IResult error) => new(error, "");
        public static Outcome Conflict(string title) => Fail(Results.Problem(statusCode: 409, title: title));
        public static Outcome Ok(string resultJson) => new(null, resultJson);
    }

    /// <summary>一個 op 一個交易。change 在交易裡檢查並寫入資料；成功後寫入 ops 才提交。</summary>
    public static async Task<IResult> Run(NpgsqlDataSource db, HttpContext http, Guid opId, Guid groupId, string opType, string payload,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<Outcome>> change)
    {
        var payloadHash = OpLog.Hash(payload);
        await using var conn = await db.OpenConnectionAsync();
        if (await OpLog.FindOp(conn, opId) is { } existing)
            return OpLog.ReplayOrConflict(existing, payloadHash, http);

        await using var tx = await conn.BeginTransactionAsync();
        var outcome = await change(conn, tx);
        if (outcome.Error is null &&
            await OpLog.TryInsert(conn, tx, opId, groupId, opType, schemaVersion: 1, payload, outcome.ResultJson, http.GetPerson().PersonId, 200))
        {
            await tx.CommitAsync();
            return Results.Text(outcome.ResultJson, "application/json; charset=utf-8");
        }

        // 同一個 opId 的另一個請求可能剛好先做完（這時 change 會看到版本已經變了），那就回它的結果
        await tx.RollbackAsync();
        return await OpLog.FindOp(conn, opId) is { } winner
            ? OpLog.ReplayOrConflict(winner, payloadHash, http)
            : outcome.Error ?? throw new InvalidOperationException("op 衝突後卻讀不到既有紀錄");
    }

    /// <summary>
    /// 群組所有成員，依 id 排序（餘數規則的「member_id 最小」以資料庫的 uuid 排序為準）。
    /// FOR KEY SHARE：到交易結束前成員不能離開（見 MemberEndpoints.Leave）；多筆同時寫入不會互相擋。
    /// </summary>
    public static async Task<List<OpMember>> LockMembers(NpgsqlConnection conn, NpgsqlTransaction tx, Guid groupId) =>
        (await conn.QueryAsync<OpMember>(
            "SELECT id, display_name AS DisplayName, left_at IS NOT NULL AS HasLeft FROM group_members WHERE group_id = @groupId ORDER BY id FOR KEY SHARE",
            new { groupId }, tx)).ToList();

    /// <summary>
    /// 已離開的人是結清才走的，之後的修改不能讓他的淨額不再是 0。
    /// before / after：這筆費用或還款改之前、改之後對每個人淨額的影響（刪除後就是空的）。
    /// </summary>
    public static IResult? LeftMemberProblem(IEnumerable<OpMember> members, IReadOnlyDictionary<Guid, long> before, IReadOnlyDictionary<Guid, long> after)
    {
        var affected = members
            .Where(m => m.HasLeft && before.GetValueOrDefault(m.Id) != after.GetValueOrDefault(m.Id))
            .Select(m => m.DisplayName).ToList();
        return affected.Count == 0 ? null : Results.Problem(statusCode: 409,
            title: $"{string.Join("、", affected)} 已經結清離開，這樣改會動到他的帳。請先到「成員」讓他重新加入");
    }

    /// <summary>檢查版本和刪除狀態；沒問題回 null。what：費用 / 還款。</summary>
    public static string? VersionProblem(string what, int currentVersion, bool isDeleted, int expectedVersion, bool expectDeleted) =>
        isDeleted && !expectDeleted ? $"這筆{what}已經被刪除了"
        : !isDeleted && expectDeleted ? $"這筆{what}已經復原了"
        : currentVersion != expectedVersion ? $"這筆{what}剛剛被改過，請看過最新的內容再改一次"
        : null;
}
