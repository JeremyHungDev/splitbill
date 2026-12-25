using SplitBill.Api.Balances;
using SplitBill.Api.Expenses;

namespace SplitBill.Api.Tests;

public class SplitRulesTests
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid C = Guid.Parse("00000000-0000-0000-0000-00000000000c");

    [Fact]
    public void Even_split_remainder_goes_to_participating_payer()
    {
        var shares = EvenSplit.Split(1000, [A, B, C], payerId: C);
        Assert.Equal([(A, 333L), (B, 333L), (C, 334L)], shares);
    }

    [Fact]
    public void Even_split_remainder_goes_to_smallest_id_when_payer_does_not_participate()
    {
        var shares = EvenSplit.Split(1001, [B, C], payerId: A);
        Assert.Equal([(B, 501L), (C, 500L)], shares);
    }

    [Fact]
    public void Even_split_allows_zero_shares_when_amount_is_smaller_than_participants()
    {
        var shares = EvenSplit.Split(2, [A, B, C], payerId: B);
        Assert.Equal([(A, 0L), (B, 2L), (C, 0L)], shares);
    }

    [Fact]
    public void Settle_up_zeroes_everyone_with_at_most_n_minus_1_transfers()
    {
        var transfers = SettleUp.Compute([(A, 1268), (B, -1133), (C, -135)]);
        Assert.Equal([new SettleUp.Transfer(B, A, 1133), new SettleUp.Transfer(C, A, 135)], transfers);
    }

    [Fact]
    public void Settle_up_rejects_nets_that_do_not_sum_to_zero()
    {
        Assert.Throws<ArgumentException>(() => SettleUp.Compute([(A, 10), (B, -9)]));
    }

    [Fact]
    public void Settle_up_with_all_zero_is_empty()
    {
        Assert.Empty(SettleUp.Compute([(A, 0), (B, 0)]));
    }
}
