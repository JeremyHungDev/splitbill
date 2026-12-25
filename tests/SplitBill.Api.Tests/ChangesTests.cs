using SplitBill.Api.Ops;

namespace SplitBill.Api.Tests;

/// <summary>修改、刪除、復原之前的檢查。</summary>
public class ChangesTests
{
    private static readonly Guid Active = Guid.Parse("01a26a32-2026-7aaa-8000-000000000001");
    private static readonly Guid Left = Guid.Parse("01a26a32-2026-7aaa-8000-000000000002");
    private static readonly OpMember[] Members = [new(Active, "小明", false), new(Left, "阿華", true)];

    private static Dictionary<Guid, long> Net(long active, long left) => new() { [Active] = active, [Left] = left };

    [Theory]
    [InlineData(2, false, 2, false, null)]
    [InlineData(3, true, 3, true, null)]
    [InlineData(3, false, 2, false, "剛剛被改過")]
    [InlineData(3, true, 2, false, "已經被刪除")]    // 別人剛刪掉：說刪除，不是說改過
    [InlineData(4, false, 3, true, "已經復原")]
    [InlineData(4, true, 3, true, "剛剛被改過")]
    public void VersionProblem(int current, bool isDeleted, int expected, bool expectDeleted, string? message)
    {
        var problem = Changes.VersionProblem("費用", current, isDeleted, expected, expectDeleted);
        if (message is null) Assert.Null(problem);
        else Assert.Contains(message, problem);
    }

    [Fact]
    public void 已離開的人淨額不變就可以改() =>
        Assert.Null(Changes.LeftMemberProblem(Members, Net(50, -50), Net(80, -50)));

    [Fact]
    public void 已離開的人淨額會變就擋下() =>
        Assert.NotNull(Changes.LeftMemberProblem(Members, Net(50, -50), Net(60, -60)));

    [Fact]
    public void 刪除有已離開的人的項目也擋下() =>
        Assert.NotNull(Changes.LeftMemberProblem(Members, Net(50, -50), new Dictionary<Guid, long>()));

    [Fact]
    public void 影響是0和沒有列出來是一樣的() =>
        Assert.Null(Changes.LeftMemberProblem(Members, Net(50, 0), new Dictionary<Guid, long> { [Active] = 0 }));
}
