using System.Text.Json;
using SplitBill.Api.Currencies;
using SplitBill.Api.Expenses;

namespace SplitBill.Api.Tests;

/// <summary>
/// opId 的「同內容」判斷靠 payload 的雜湊。新增選填欄位後，沒帶這些欄位的請求，
/// payload 必須和以前（用匿名型別序列化）逐字相同，否則舊 op 重送會變成 409。
/// </summary>
public class ExpensePayloadTests
{
    private static readonly Guid Group = Guid.Parse("01a26a32-2026-7f04-9acd-a301de3e8409");
    private static readonly Guid Payer = Guid.Parse("01a26a32-2026-7aaa-8000-000000000001");
    private static readonly Guid Other = Guid.Parse("01a26a32-2026-7aaa-8000-000000000002");
    private static readonly Guid Receipt = Guid.Parse("01a26a5d-d6da-7f67-89ce-fcad52ccb9c5");
    private static readonly DateTimeOffset At = new(2026, 11, 1, 10, 38, 51, TimeSpan.FromHours(8));

    // 加 receiptId / description 之前的寫法（照抄舊版）
    private static string Old(DateTimeOffset? occurredAt, string? occurredTz, Guid? receiptId)
    {
        var sorted = new[] { Other, Payer }.Select(p => p.ToString()).Order(StringComparer.Ordinal).ToList();
        object o = receiptId is null
            ? new { groupId = Group, payerId = Payer, amount = 250L, participantIds = sorted, occurredAt, occurredTz }
            : new { groupId = Group, payerId = Payer, amount = 250L, participantIds = sorted, occurredAt, occurredTz, receiptId };
        return JsonSerializer.Serialize(o, o.GetType(), JsonSerializerOptions.Web);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Payload_without_new_fields_is_byte_identical_to_before(bool withTime, bool withReceipt)
    {
        DateTimeOffset? at = withTime ? At : null;
        string? tz = withTime ? "Asia/Taipei" : null;
        Guid? receipt = withReceipt ? Receipt : null;

        var now = ExpenseEndpoints.BuildPayload(Group, Payer, 250, [Payer, Other], at, tz, receipt, description: null);

        Assert.Equal(Old(at, tz, receipt), now);
    }

    [Fact]
    public void Description_is_appended_last_and_changes_the_payload()
    {
        var without = ExpenseEndpoints.BuildPayload(Group, Payer, 250, [Payer, Other], At, "Asia/Taipei", Receipt, null);
        var with = ExpenseEndpoints.BuildPayload(Group, Payer, 250, [Payer, Other], At, "Asia/Taipei", Receipt, "大里德芳洗車坊");

        Assert.NotEqual(without, with);
        Assert.StartsWith(without[..^1], with);
        Assert.Equal("大里德芳洗車坊", JsonDocument.Parse(with).RootElement.GetProperty("description").GetString());
    }

    [Fact]
    public void InboxItemId_is_appended_last_and_changes_the_payload()
    {
        var without = ExpenseEndpoints.BuildPayload(Group, Payer, 250, [Payer, Other], At, "Asia/Taipei", null, "晚餐");
        var with = ExpenseEndpoints.BuildPayload(Group, Payer, 250, [Payer, Other], At, "Asia/Taipei", null, "晚餐", Other);

        Assert.StartsWith(without[..^1], with);
        Assert.Equal(Other, JsonDocument.Parse(with).RootElement.GetProperty("inboxItemId").GetGuid());
    }

    [Fact]
    public void Foreign_is_appended_last_and_ignores_trailing_zeros()
    {
        string With(decimal amount, decimal rate) => ExpenseEndpoints.BuildPayload(Group, Payer, 630, [Payer, Other], At, "Asia/Taipei", null, "拉麵",
            foreign: Foreign.Parse(new ForeignRequest("jpy", amount, rate), []));
        var without = ExpenseEndpoints.BuildPayload(Group, Payer, 630, [Payer, Other], At, "Asia/Taipei", null, "拉麵");

        Assert.Equal(without[..^1] + ",\"foreign\":{\"currency\":\"JPY\",\"amount\":3000,\"rate\":0.21}}", With(3000m, 0.21m));
        Assert.Equal(With(3000m, 0.21m), With(3000.00m, 0.2100m));
        Assert.NotEqual(With(3000m, 0.21m), With(3000m, 0.22m));
    }
}
