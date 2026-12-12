namespace SplitBill.Api.Balances;

public static class SettleUp
{
    public readonly record struct Transfer(Guid From, Guid To, long Amount);

    /// <summary>
    /// 由淨額算出「誰付給誰多少」。貪婪法：欠最多的人先付給被欠最多的人，
    /// 金額取兩者較小值，一方歸零就換下一位。轉帳筆數最多 n-1 筆。
    /// （找「筆數最少」的解是 NP-hard，這裡不追求。）
    /// 同金額時依 member_id 字串排序，讓同一份資料每次算出相同結果。
    /// </summary>
    public static IReadOnlyList<Transfer> Compute(IReadOnlyCollection<(Guid MemberId, long Net)> balances)
    {
        if (balances.Sum(b => b.Net) != 0)
            throw new ArgumentException("淨額總和必須為 0", nameof(balances));

        var debtors = Ordered(balances.Where(b => b.Net < 0).Select(b => (b.MemberId, Remaining: -b.Net)));
        var creditors = Ordered(balances.Where(b => b.Net > 0).Select(b => (b.MemberId, Remaining: b.Net)));

        var transfers = new List<Transfer>();
        int i = 0, j = 0;
        while (i < debtors.Count && j < creditors.Count)
        {
            var amount = Math.Min(debtors[i].Remaining, creditors[j].Remaining);
            transfers.Add(new Transfer(debtors[i].MemberId, creditors[j].MemberId, amount));
            debtors[i] = debtors[i] with { Remaining = debtors[i].Remaining - amount };
            creditors[j] = creditors[j] with { Remaining = creditors[j].Remaining - amount };
            if (debtors[i].Remaining == 0) i++;
            if (creditors[j].Remaining == 0) j++;
        }

        // 驗證：照轉帳清單付完，每個人都要歸零
        var after = balances.ToDictionary(b => b.MemberId, b => b.Net);
        foreach (var t in transfers)
        {
            after[t.From] += t.Amount;
            after[t.To] -= t.Amount;
        }
        if (after.Values.Any(v => v != 0))
            throw new InvalidOperationException("結算清單無法讓所有人歸零");

        return transfers;
    }

    private static List<(Guid MemberId, long Remaining)> Ordered(IEnumerable<(Guid MemberId, long Remaining)> items) =>
        items
            .OrderByDescending(x => x.Remaining)
            .ThenBy(x => x.MemberId.ToString(), StringComparer.Ordinal)
            .ToList();
}
