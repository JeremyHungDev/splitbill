using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;
using Npgsql;
using SplitBill.Api.Currencies;
using SplitBill.Api.Identity;
using SplitBill.Api.Inbox;
using SplitBill.Api.Ops;

namespace SplitBill.Api.Expenses;

public static class ExpenseEndpoints
{
    private const string OpType = "expense.create";
    private const int SchemaVersion = 1;

    // 沒傳 occurredTz 時的預設值。之後改成自動偵測使用者時區（見 TODO.md）
    private const string DefaultOccurredTz = "Asia/Taipei";

    public static IEndpointRouteBuilder MapExpenseEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/groups/{groupId:guid}/expenses", CreateExpense)
            .WithTags("Expenses")
            .WithName("CreateExpense");
        app.MapGet("/groups/{groupId:guid}/expenses", ListExpenses)
            .WithTags("Expenses")
            .WithName("ListExpenses");
        app.MapGet("/groups/{groupId:guid}/expenses/dates", ListExpenseDates)
            .WithTags("Expenses")
            .WithName("ListExpenseDates");
        return app;
    }

    public const int MaxDescriptionLength = 100;

    /// <summary>
    /// 正規化後的請求內容（算雜湊用）。新加的選填欄位（receiptId、description、inboxItemId、foreign）只有帶了才放進去、
    /// 一律接在最後：沒帶時序列化結果必須和加這些欄位之前一模一樣，
    /// 不然舊 op 的雜湊全部對不上，重送會從「重播」變成 409。
    /// 不能用 JsonNode 組：日期字串經過 JsonNode 再輸出時，「+08:00」的 + 會被跳脫成 +，位元組就不同了。
    /// </summary>
    public static string BuildPayload(Guid groupId, Guid payerId, long amount, IEnumerable<Guid> participantIds,
        DateTimeOffset? occurredAt, string? occurredTz, Guid? receiptId, string? description, Guid? inboxItemId = null,
        Foreign? foreign = null)
    {
        var options = JsonSerializerOptions.Web;
        var sortedParticipants = participantIds.Select(p => p.ToString()).Order(StringComparer.Ordinal).ToList();
        var json = new StringBuilder(JsonSerializer.Serialize(
            new { groupId, payerId, amount, participantIds = sortedParticipants, occurredAt, occurredTz }, options));
        json.Length--;   // 拿掉結尾的 }，把選填欄位接在後面
        if (receiptId is not null) json.Append(",\"receiptId\":").Append(JsonSerializer.Serialize(receiptId.Value, options));
        if (description is not null) json.Append(",\"description\":").Append(JsonSerializer.Serialize(description, options));
        if (inboxItemId is not null) json.Append(",\"inboxItemId\":").Append(JsonSerializer.Serialize(inboxItemId.Value, options));
        if (foreign is not null) json.Append(",\"foreign\":").Append(JsonSerializer.Serialize(new { foreign.Currency, foreign.Amount, foreign.Rate }, options));
        return json.Append('}').ToString();
    }

    private static async Task<IResult> CreateExpense(
        Guid groupId, CreateExpenseRequest request, NpgsqlDataSource db, HttpContext http,
        IOptions<HttpJsonOptions> jsonOptions)
    {
        // 1. 不需要查資料庫的格式驗證
        var (input, errors) = ValidateContent(request);
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        // 2. 正規化請求內容並算出雜湊，用來判斷重送的是不是同內容
        var opId = input.OpId;
        var payload = input.ToPayload(groupId);
        var payloadHash = OpLog.Hash(payload);

        await using var conn = await db.OpenConnectionAsync();

        // 3. 快速路徑：這個 op_id 已經處理過了
        var existing = await OpLog.FindOp(conn, opId);
        if (existing is not null)
            return OpLog.ReplayOrConflict(existing, payloadHash, http);

        // 4. 一個 op 一個交易
        await using var tx = await conn.BeginTransactionAsync();

        var currency = await conn.QuerySingleOrDefaultAsync<string>(
            "SELECT currency FROM groups WHERE id = @groupId", new { groupId }, tx);
        if (currency is null)
            return Results.Problem(statusCode: 404, title: "找不到群組");

        var members = await Changes.LockMembers(conn, tx, groupId);
        errors = await ValidateMembers(conn, tx, groupId, input, members, alreadyIn: []);
        if (ForeignProblem(input, currency.Trim()) is { } foreignProblem) errors["currency"] = [foreignProblem];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        // 5. 先在記憶體組好完整回應，連同請求一起寫進 ops（ops 只新增、不回頭更新）
        var receivedAt = OpLog.TruncateToMicroseconds(DateTimeOffset.UtcNow);
        var expense = WithContent(new ExpenseResponse(
            Id: Guid.CreateVersion7(), GroupId: groupId, OpId: opId, PayerId: input.PayerId, Amount: input.Amount,
            Currency: currency.Trim(), Version: 1, OccurredAt: receivedAt, OccurredTz: DefaultOccurredTz, ReceivedAt: receivedAt,
            Splits: []), input, members);
        // 用 ASP.NET 自己的 JSON 設定，輸出格式和其他 API 一致（例如中文不跳脫成 \uXXXX）
        var resultJson = JsonSerializer.Serialize(expense, jsonOptions.Value.SerializerOptions);

        if (!await OpLog.TryInsert(conn, tx, opId, groupId, OpType, SchemaVersion, payload, resultJson, http.GetPerson().PersonId))
        {
            // 併發：步驟 3 之後，另一個同 op_id 的請求先寫進去了。
            // ON CONFLICT 會等對方交易結束才回來，所以現在一定讀得到它的結果。
            await tx.RollbackAsync();
            var winner = await OpLog.FindOp(conn, opId)
                ?? throw new InvalidOperationException("op 衝突後卻讀不到既有紀錄");
            return OpLog.ReplayOrConflict(winner, payloadHash, http);
        }

        await conn.ExecuteAsync(
            """
            INSERT INTO expenses (id, group_id, op_id, payer_id, amount, version, occurred_at, occurred_tz, received_at, receipt_id, description,
                                  original_currency, original_amount, exchange_rate)
            VALUES (@Id, @GroupId, @OpId, @PayerId, @Amount, @Version, @OccurredAt, @OccurredTz, @ReceivedAt, @ReceiptId, @Description,
                    @ForeignCurrency, @ForeignAmount, @ForeignRate)
            """,
            new
            {
                expense.Id, expense.GroupId, expense.OpId, expense.PayerId, expense.Amount, expense.Version,
                OccurredAt = expense.OccurredAt.UtcDateTime, expense.OccurredTz, ReceivedAt = expense.ReceivedAt.UtcDateTime,
                expense.ReceiptId, expense.Description,
                ForeignCurrency = expense.Foreign?.Currency, ForeignAmount = expense.Foreign?.Amount, ForeignRate = expense.Foreign?.Rate,
            },
            tx);

        await InsertSplits(conn, tx, expense);
        if (input.InboxItemId is { } itemId && !await InboxEndpoints.MarkRecorded(conn, tx, itemId, http.GetPerson().PersonId, expense.Id))
        {
            await tx.RollbackAsync();
            return Results.Problem(statusCode: 409, title: "這筆待確認已經處理過了，沒有重複記帳");
        }
        await tx.CommitAsync();

        return Results.Text(resultJson, "application/json; charset=utf-8", Encoding.UTF8, 201);
    }

    /// <summary>
    /// 驗證過格式的費用內容。「同內容」的定義在 ToPayload：參與者排序後比較（順序不同視為同內容）、
    /// 時間換成 UTC、預設值還沒套用前的樣子。
    /// </summary>
    internal sealed record Content(Guid OpId, Guid PayerId, long Amount, List<Guid> ParticipantIds,
        DateTimeOffset? OccurredAt, string? OccurredTz, Guid? ReceiptId, string? Description, Guid? InboxItemId, Foreign? Foreign)
    {
        public string ToPayload(Guid groupId) =>
            BuildPayload(groupId, PayerId, Amount, ParticipantIds, OccurredAt, OccurredTz, ReceiptId, Description, InboxItemId, Foreign);
    }

    /// <summary>不需要查資料庫的格式驗證。有錯誤時 Content 的內容不能用。</summary>
    internal static (Content Content, Dictionary<string, string[]> Errors) ValidateContent(CreateExpenseRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        var occurredTz = request.OccurredTz?.Trim();
        var description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        var participantIds = request.ParticipantIds ?? [];

        if (request.OpId is null || request.OpId == Guid.Empty)
            errors["opId"] = ["opId 必填（由客戶端產生的 UUID）"];
        if (request.PayerId is null || request.PayerId == Guid.Empty)
            errors["payerId"] = ["payerId 必填"];
        var foreign = request.Foreign is null ? null : Foreign.Parse(request.Foreign, errors);
        if (request.Foreign is not null && request.Amount is not null)
            errors["amount"] = ["有 foreign 時不要帶 amount，由伺服器換算"];
        if (request.Foreign is null && request.Amount is null or <= 0)
            errors["amount"] = ["amount 必須是正整數（結算幣別的最小單位）"];
        if (participantIds.Count == 0)
            errors["participantIds"] = ["至少需要一位參與者"];
        else if (participantIds.Distinct().Count() != participantIds.Count)
            errors["participantIds"] = ["參與者不可重複"];
        if (request.ReceiptId == Guid.Empty)
            errors["receiptId"] = ["receiptId 不可為空 UUID；沒有收據請省略這個欄位"];
        if (description is { Length: > MaxDescriptionLength })
            errors["description"] = [$"說明最多 {MaxDescriptionLength} 字"];
        if (occurredTz is not null && !TimeZoneInfo.TryFindSystemTimeZoneById(occurredTz, out _))
            errors["occurredTz"] = ["occurredTz 必須是有效的 IANA 時區，例如 Asia/Taipei"];

        return (new Content(request.OpId.GetValueOrDefault(), request.PayerId.GetValueOrDefault(), foreign?.Converted ?? request.Amount.GetValueOrDefault(), participantIds,
            request.OccurredAt is { } at ? OpLog.TruncateToMicroseconds(at) : null, occurredTz, request.ReceiptId, description, request.InboxItemId, foreign), errors);
    }

    internal static string? ForeignProblem(Content input, string groupCurrency) =>
        input.Foreign?.Currency == groupCurrency ? $"{groupCurrency} 就是這個群組的結算幣別，請直接填 amount" : null;

    /// <summary>付款人、參與者、收據都要屬於這個群組，而且人還沒離開。alreadyIn：修改時原本就在這筆費用裡的人，離開了也可以留著。</summary>
    internal static async Task<Dictionary<string, string[]>> ValidateMembers(NpgsqlConnection conn, NpgsqlTransaction tx, Guid groupId,
        Content input, List<OpMember> members, HashSet<Guid> alreadyIn)
    {
        var errors = new Dictionary<string, string[]>();
        var memberIds = members.Select(m => m.Id).ToHashSet();
        var gone = members.Where(m => m.HasLeft && !alreadyIn.Contains(m.Id)).ToList();

        if (!memberIds.Contains(input.PayerId))
            errors["payerId"] = ["付款人不是這個群組的成員"];
        if (input.ParticipantIds.Any(p => !memberIds.Contains(p)))
            errors["participantIds"] = ["有參與者不是這個群組的成員"];
        if (gone.FirstOrDefault(m => m.Id == input.PayerId) is { } leftPayer)
            errors["payerId"] = [$"{leftPayer.DisplayName} 已經離開群組"];
        if (gone.Where(m => input.ParticipantIds.Contains(m.Id)).Select(m => m.DisplayName).ToList() is { Count: > 0 } left)
            errors["participantIds"] = [$"{string.Join("、", left)} 已經離開群組"];
        if (input.ReceiptId is { } receiptId && !await conn.ExecuteScalarAsync<bool>(
                "SELECT EXISTS (SELECT 1 FROM receipts WHERE id = @receiptId AND group_id = @groupId)", new { receiptId, groupId }, tx))
            errors["receiptId"] = ["找不到這張收據，或收據不屬於這個群組"];
        return errors;
    }

    /// <summary>換上新的內容並重新平均分攤。沒帶時間、時區時保留 expense 原本的。</summary>
    internal static ExpenseResponse WithContent(ExpenseResponse expense, Content input, List<OpMember> members)
    {
        return expense with
        {
            PayerId = input.PayerId,
            Amount = input.Amount,
            OccurredAt = input.OccurredAt ?? expense.OccurredAt,
            OccurredTz = input.OccurredTz ?? expense.OccurredTz,
            Splits = Split(input.Amount, input.ParticipantIds, input.PayerId, members),
            ReceiptId = input.ReceiptId,
            Description = input.Description,
            Foreign = input.Foreign,
        };
    }

    internal static List<ExpenseSplitResponse> Split(long amount, IEnumerable<Guid> participantIds, Guid payerId, List<OpMember> members)
    {
        var names = members.ToDictionary(m => m.Id, m => m.DisplayName);
        var participants = participantIds.ToHashSet();
        return EvenSplit.Split(amount, members.Where(m => participants.Contains(m.Id)).Select(m => m.Id).ToList(), payerId)
            .Select(s => new ExpenseSplitResponse(s.MemberId, names[s.MemberId], s.Share)).ToList();
    }

    /// <summary>寫入分攤，再從資料庫實際寫入的資料驗一次總和；不相等就丟例外，交易整個回滾。</summary>
    internal static async Task InsertSplits(NpgsqlConnection conn, NpgsqlTransaction tx, ExpenseResponse expense)
    {
        await conn.ExecuteAsync(
            "INSERT INTO expense_splits (expense_id, member_id, share) VALUES (@ExpenseId, @MemberId, @Share)",
            expense.Splits.Select(s => new { ExpenseId = expense.Id, s.MemberId, s.Share }), tx);
        var storedSum = await conn.ExecuteScalarAsync<long>(
            "SELECT COALESCE(SUM(share), 0) FROM expense_splits WHERE expense_id = @Id", new { expense.Id }, tx);
        if (storedSum != expense.Amount)
            throw new InvalidOperationException($"分攤總和 {storedSum} 不等於金額 {expense.Amount}，交易回滾");
    }

    /// <summary>
    /// 群組的費用，依消費時間新到舊（同時間依 id），不含已刪除的。limit：1–200，預設 50。
    /// 下一頁：before 帶這一頁最後一筆的 id；回來的筆數少於 limit 就是最後一頁。
    /// 用「從哪一筆之後」而不是第幾頁：翻頁途中有人新增費用，也不會重複或漏掉。
    /// on：只要某個月（2026-12）或某一天（2026-12-25）的，依消費發生地的日期。
    /// </summary>
    private static async Task<IResult> ListExpenses(Guid groupId, Guid? before, int? limit, string? on, NpgsqlDataSource db)
    {
        if (!string.IsNullOrEmpty(on) && !IsMonthOrDate(on))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["on"] = ["on 須為月份（2026-12）或日期（2026-12-25）"] });
        var take = Math.Clamp(limit ?? 50, 1, 200);

        await using var conn = await db.OpenConnectionAsync();
        // 費用和分攤分兩次查，要看到同一份快照：不然中間有人改了金額，會拿到舊的金額配新的分攤
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead);

        // 游標那一筆就算已經被刪除也照樣能用（列還在，只是有 deleted_at）
        if (before is not null && !await conn.ExecuteScalarAsync<bool>(
                "SELECT EXISTS (SELECT 1 FROM expenses WHERE id = @before AND group_id = @groupId)", new { before, groupId }, tx))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["before"] = ["這個群組沒有這筆費用"] });

        var ids = string.IsNullOrEmpty(on) ? null
            : (await LocalDates(conn, tx, groupId)).Where(e => $"{e.Date:yyyy-MM-dd}".StartsWith(on, StringComparison.Ordinal)).Select(e => e.Id).ToArray();

        var rows = (await conn.QueryAsync<ExpenseRow>(
            $"""
            {ExpenseRow.Select}
            WHERE e.group_id = @groupId AND e.deleted_at IS NULL
              AND (@ids::uuid[] IS NULL OR e.id = ANY(@ids))
              AND (@before::uuid IS NULL
                   OR (e.occurred_at, e.id) < (SELECT b.occurred_at, b.id FROM expenses b WHERE b.id = @before))
            ORDER BY e.occurred_at DESC, e.id DESC
            LIMIT @take
            """,
            new { groupId, before, take, ids }, tx)).ToList();
        return Results.Ok(await WithSplits(conn, tx, groupId, rows));
    }

    /// <summary>有費用的日期，新到舊（篩選的選單用）。</summary>
    private static async Task<IResult> ListExpenseDates(Guid groupId, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        return Results.Ok((await LocalDates(conn, null, groupId))
            .GroupBy(e => e.Date).OrderByDescending(g => g.Key).Select(g => new ExpenseDateResponse(g.Key, g.Count())));
    }

    /// <summary>
    /// 每筆費用在消費發生地的日期。在這裡換算、不用 SQL 的 AT TIME ZONE：
    /// 時區是用 .NET 檢查的，PostgreSQL 不一定每個都認得，遇到一筆就會整個查詢失敗。
    /// </summary>
    private static async Task<List<(Guid Id, DateOnly Date)>> LocalDates(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid groupId) =>
        (await conn.QueryAsync<(Guid Id, DateTime At, string Tz)>(
            "SELECT id, occurred_at, occurred_tz FROM expenses WHERE group_id = @groupId AND deleted_at IS NULL", new { groupId }, tx))
        .Select(e => (e.Id, LocalDate(e.At, e.Tz))).ToList();

    public static DateOnly LocalDate(DateTime utc, string timeZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(timeZone)));

    public static bool IsMonthOrDate(string on) =>
        DateOnly.TryParseExact(on.Length == 7 ? on + "-01" : on, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>補上每筆費用的分攤和幣別。</summary>
    internal static async Task<List<ExpenseResponse>> WithSplits(NpgsqlConnection conn, NpgsqlTransaction tx, Guid groupId, List<ExpenseRow> rows)
    {
        var currency = await conn.QuerySingleAsync<string>("SELECT currency FROM groups WHERE id = @groupId", new { groupId }, tx);
        // 分攤一次查完，不要每筆費用查一次；順序和新增費用的回應一樣（member_id 由小到大）
        var splits = (await conn.QueryAsync<SplitRow>(
            """
            SELECT s.expense_id AS ExpenseId, s.member_id AS MemberId, m.display_name AS DisplayName, s.share
            FROM expense_splits s JOIN group_members m ON m.id = s.member_id
            WHERE s.expense_id = ANY(@ids)
            ORDER BY s.member_id
            """,
            new { ids = rows.Select(r => r.Id).ToArray() }, tx))
            .ToLookup(s => s.ExpenseId, s => new ExpenseSplitResponse(s.MemberId, s.DisplayName, s.Share));

        return rows.Select(r => new ExpenseResponse(
            r.Id, groupId, r.OpId, r.PayerId, r.Amount, currency.Trim(), r.Version,
            r.OccurredAt, r.OccurredTz, r.ReceivedAt, splits[r.Id].ToList(), r.ReceiptId, r.Description, r.DeletedAt,
            r.ForeignCurrency is null ? null : new Foreign(r.ForeignCurrency, Foreign.Trim(r.ForeignAmount!.Value), Foreign.Trim(r.ForeignRate!.Value)))).ToList();
    }

    internal sealed record ExpenseRow(
        Guid Id, Guid OpId, Guid PayerId, long Amount, int Version,
        DateTime OccurredAt, string OccurredTz, DateTime ReceivedAt, Guid? ReceiptId, string? Description, DateTime? DeletedAt,
        string? ForeignCurrency, decimal? ForeignAmount, decimal? ForeignRate)
    {
        public const string Select =
            """
            SELECT e.id, e.op_id AS OpId, e.payer_id AS PayerId, e.amount, e.version,
                   e.occurred_at AS OccurredAt, e.occurred_tz AS OccurredTz, e.received_at AS ReceivedAt,
                   e.receipt_id AS ReceiptId, e.description, e.deleted_at AS DeletedAt,
                   e.original_currency AS ForeignCurrency, e.original_amount AS ForeignAmount, e.exchange_rate AS ForeignRate
            FROM expenses e
            """;
    }

    private sealed record SplitRow(Guid ExpenseId, Guid MemberId, string DisplayName, long Share);
}
