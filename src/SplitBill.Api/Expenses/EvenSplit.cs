namespace SplitBill.Api.Expenses;

public static class EvenSplit
{
    /// <summary>
    /// 平均分攤。除不盡的餘數全部給同一個人：
    /// 付款人有參與就給付款人，否則給 member_id 最小的參與者。
    /// </summary>
    /// <param name="participantIdsOrdered">
    /// 已依 member_id 由小到大排好的參與者（排序交給 PostgreSQL 的 ORDER BY id，
    /// 確保「最小」的定義和資料庫一致）。
    /// </param>
    public static IReadOnlyList<(Guid MemberId, long Share)> Split(
        long amount, IReadOnlyList<Guid> participantIdsOrdered, Guid payerId)
    {
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));
        if (participantIdsOrdered.Count == 0) throw new ArgumentException("至少需要一位參與者", nameof(participantIdsOrdered));

        long n = participantIdsOrdered.Count;
        var baseShare = amount / n;
        var remainder = amount % n;
        var remainderTo = participantIdsOrdered.Contains(payerId) ? payerId : participantIdsOrdered[0];

        var shares = participantIdsOrdered
            .Select(id => (id, id == remainderTo ? baseShare + remainder : baseShare))
            .ToList();

        var sum = shares.Sum(s => s.Item2);
        if (sum != amount)
            throw new InvalidOperationException($"分攤總和 {sum} 不等於金額 {amount}");

        return shares;
    }
}
