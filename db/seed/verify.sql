-- 檢查整個資料庫的不變量（對 seed 和 API 寫入的資料都適用）。每一列 bad 都應該是 0。
--   docker compose exec -T db psql -U splitbill -d splitbill < db/seed/verify.sql

-- 1. 每筆費用的分攤總和 = 金額
SELECT 'expense: SUM(share) <> amount' AS check, COUNT(*) AS bad
FROM expenses e
LEFT JOIN (SELECT expense_id, SUM(share) AS s FROM expense_splits GROUP BY expense_id) x ON x.expense_id = e.id
WHERE x.s IS DISTINCT FROM e.amount

UNION ALL
-- 2. 每個群組的淨額總和 = 0（不含已軟刪除的費用）
SELECT 'group: SUM(net) <> 0', COUNT(*)
FROM (
    SELECT g.id,
           COALESCE((SELECT SUM(amount) FROM expenses e WHERE e.group_id = g.id AND e.deleted_at IS NULL), 0)
         - COALESCE((SELECT SUM(s.share) FROM expense_splits s JOIN expenses e ON e.id = s.expense_id
                     WHERE e.group_id = g.id AND e.deleted_at IS NULL), 0) AS net_sum
    FROM groups g
) t
WHERE net_sum <> 0

UNION ALL
-- 3. 付款人和參與者都屬於同一個群組
SELECT 'member outside group', COUNT(*)
FROM expenses e
LEFT JOIN group_members pm ON pm.id = e.payer_id AND pm.group_id = e.group_id
WHERE pm.id IS NULL
UNION ALL
SELECT 'split member outside group', COUNT(*)
FROM expense_splits s
JOIN expenses e ON e.id = s.expense_id
LEFT JOIN group_members m ON m.id = s.member_id AND m.group_id = e.group_id
WHERE m.id IS NULL

UNION ALL
-- 4. 每筆費用都有對應的 op
SELECT 'expense without op', COUNT(*)
FROM expenses e LEFT JOIN ops o ON o.op_id = e.op_id
WHERE o.op_id IS NULL;
