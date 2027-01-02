using Dapper;
using Microsoft.AspNetCore.Http;
using Npgsql;
using SplitBill.Api.Receipts;
using SkiaSharp;

namespace SplitBill.Api.Tests;

public class ReceiptCleanupTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private readonly Guid _group = Guid.NewGuid(), _member = Guid.NewGuid();

    [Fact]
    public async Task Deletes_a_photo_no_expense_ever_used_after_seven_days()
    {
        await CreateGroup();
        var receipt = await AddReceipt(daysAgo: 8);

        await ReceiptCleanup.DeleteUnused(database.Db, TestContext.Current.CancellationToken);

        Assert.False(await Exists(receipt));
    }

    [Fact]
    public async Task Keeps_a_photo_uploaded_within_seven_days()
    {
        await CreateGroup();
        var receipt = await AddReceipt(daysAgo: 6);

        await ReceiptCleanup.DeleteUnused(database.Db, TestContext.Current.CancellationToken);

        Assert.True(await Exists(receipt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // 已刪除的費用還可以復原
    public async Task Keeps_a_photo_an_expense_uses(bool expenseDeleted)
    {
        await CreateGroup();
        var receipt = await AddReceipt(daysAgo: 8);
        await AddExpense(receipt, "{}", expenseDeleted);

        await ReceiptCleanup.DeleteUnused(database.Db, TestContext.Current.CancellationToken);

        Assert.True(await Exists(receipt));
    }

    /// <summary>費用換過或拿掉照片：按「復原」會用回原本的照片。</summary>
    [Theory]
    [InlineData("""{"receiptId":"RECEIPT"}""")]
    [InlineData("""{"version":1,"content":{"receiptId":"RECEIPT"}}""")]
    public async Task Keeps_a_photo_an_expense_used_before_it_was_edited(string payload)
    {
        await CreateGroup();
        var receipt = await AddReceipt(daysAgo: 8);
        await AddExpense(receipt: null, payload.Replace("RECEIPT", receipt.ToString()));

        await ReceiptCleanup.DeleteUnused(database.Db, TestContext.Current.CancellationToken);

        Assert.True(await Exists(receipt));
    }

    /// <summary>同一張照片重傳會沿用舊的那筆；正在記帳時不能被清掉。</summary>
    [Fact]
    public async Task Uploading_the_same_photo_again_restarts_the_seven_days()
    {
        await CreateGroup();
        using var bitmap = new SKBitmap(40, 40);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        await Upload(png.ToArray());
        await using var conn = await database.Db.OpenConnectionAsync(TestContext.Current.CancellationToken);
        var receipt = await conn.ExecuteScalarAsync<Guid>(
            "UPDATE receipts SET uploaded_at = now() - interval '8 days' WHERE group_id = @_group RETURNING id", new { _group });

        await Upload(png.ToArray());
        await ReceiptCleanup.DeleteUnused(database.Db, TestContext.Current.CancellationToken);

        Assert.True(await Exists(receipt));
    }

    private Task<IResult> Upload(byte[] photo) =>
        ReceiptEndpoints.UploadReceipt(_group, new FormFile(new MemoryStream(photo), 0, photo.Length, "photo", "photo.png"), database.Db);

    private async Task CreateGroup() => await Execute(
        """
        INSERT INTO groups (id, name) VALUES (@_group, 'test');
        INSERT INTO group_members (id, group_id, display_name, sort_order) VALUES (@_member, @_group, 'A', 0);
        """, new { _group, _member });

    private async Task<Guid> AddReceipt(int daysAgo)
    {
        var id = Guid.NewGuid();
        await Execute(
            """
            INSERT INTO receipts (id, group_id, content_type, size_bytes, sha256, photo, width, height, uploaded_at)
            VALUES (@id, @_group, 'image/jpeg', 1, @sha256, '\x00', 1, 1, now() - make_interval(days => @daysAgo))
            """, new { id, _group, sha256 = $"{id:N}{id:N}", daysAgo });
        return id;
    }

    private async Task AddExpense(Guid? receipt, string payload, bool deleted = false) => await Execute(
        """
        INSERT INTO ops (op_id, group_id, op_type, schema_version, payload, payload_hash, result_status, result)
        VALUES (@op, @_group, 'expense.create', 1, CAST(@payload AS jsonb), repeat('0', 64), 201, '{}');
        INSERT INTO expenses (id, group_id, op_id, payer_id, amount, occurred_at, occurred_tz, received_at, receipt_id, deleted_at)
        VALUES (@op, @_group, @op, @_member, 100, now(), 'Asia/Taipei', now(), @receipt, CASE WHEN @deleted THEN now() END);
        """, new { op = Guid.NewGuid(), _group, _member, payload, receipt, deleted });

    private async Task<bool> Exists(Guid receipt)
    {
        await using var conn = await database.Db.OpenConnectionAsync(TestContext.Current.CancellationToken);
        return await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM receipts WHERE id = @receipt)", new { receipt });
    }

    private async Task Execute(string sql, object parameters)
    {
        await using var conn = await database.Db.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await conn.ExecuteAsync(sql, parameters);
    }
}
