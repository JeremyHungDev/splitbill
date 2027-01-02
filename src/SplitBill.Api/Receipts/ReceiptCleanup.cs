using Dapper;
using Npgsql;

namespace SplitBill.Api.Receipts;

/// <summary>
/// 每天清掉沒用到的收據照片：上傳超過 7 天，而且從來沒有連到任何費用（選好照片就會上傳，費用不一定有送出）。
/// 啟動時也清一次。失敗只記錄，隔天再試。
/// </summary>
public sealed class ReceiptCleanup(NpgsqlDataSource db, ILogger<ReceiptCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        do
        {
            try
            {
                var deleted = await DeleteUnused(db, stoppingToken);
                logger.LogInformation("清掉 {Count} 張沒用到的收據照片", deleted);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "清理沒用到的收據照片失敗，明天再試");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>
    /// 已刪除的費用還留著 receipt_id，照片會保留。費用換過照片時，原本那張只剩 ops 裡有，
    /// 按「復原」會再用到，所以 ops 提過的也保留（不管放在 payload 的哪一層）。
    /// </summary>
    public static async Task<int> DeleteUnused(NpgsqlDataSource db, CancellationToken cancellationToken = default)
    {
        await using var conn = await db.OpenConnectionAsync(cancellationToken);
        return await conn.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM receipts r
            WHERE r.uploaded_at < now() - interval '7 days'
              AND NOT EXISTS (SELECT 1 FROM expenses e WHERE e.receipt_id = r.id)
              AND NOT EXISTS (SELECT 1 FROM ops o WHERE o.group_id = r.group_id AND strpos(o.payload::text, r.id::text) > 0)
            """, cancellationToken: cancellationToken));
    }
}
