-- 測試 / 壓測用的假資料（M1 part 3）
--
-- 用法（預設 1000 個群組）：
--   docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/seed/seed.sql
-- 調整大小：在 psql 加 -v groups=200 -v heavy_pct=0.05 -v seed=0.42
-- 重複執行會再加一批（編號接續），不會覆蓋。整個腳本是一個交易，失敗就全部回滾。
-- seed 只影響 random() 的分布；UUID 每次都不同。
--
-- 產生的資料：
--   * 群組名稱 seed-00001 …，幣別 TWD，每組 3–8 位成員
--   * 一般群組 10–100 筆費用；heavy_pct（預設 5%）的群組 1000–2000 筆，用來壓測大群組的餘額查詢
--   * 金額 50–20000；每位成員約 70% 機率參與；約 2% 的費用已軟刪除（deleted_at），餘額要排除
--   * 分攤照 API 的規則算：平均分攤，餘數給付款人（有參與時），否則給 member_id 最小的參與者
--   * 每筆費用都有對應的 ops 列（expense.create）
--
-- 限制：ops.payload_hash 是 SQL 對 payload 文字算的 SHA-256，和 API 的算法不同。
--       所以用 seed 的 op_id 重送 POST 會得到 409，不會重播。壓測請用新的 opId。
-- 清除：ops 是 append-only，不能 DELETE；最簡單是 docker compose down -v 重建。

\if :{?groups}
\else
  \set groups 1000
\endif
\if :{?heavy_pct}
\else
  \set heavy_pct 0.05
\endif
\if :{?seed}
\else
  \set seed 0.42
\endif

\timing on
SELECT setseed(:seed);

BEGIN;

-- 可以重複執行：每次接著現有 seed 群組的編號，再加 :groups 組
SELECT COALESCE(MAX(substring(name FROM 6)::int), 0) AS seed_offset
FROM groups WHERE name ~ '^seed-[0-9]+$' \gset

-- 群組
CREATE TEMP TABLE s_groups ON COMMIT DROP AS
SELECT gen_random_uuid()                                  AS id,
       'seed-' || lpad((:seed_offset + g)::text, 5, '0')  AS name,
       3 + floor(random() * 6)::int                       AS member_count,   -- 3..8
       CASE WHEN random() < :heavy_pct
            THEN 1000 + floor(random() * 1001)::int                          -- 1000..2000
            ELSE 10 + floor(random() * 91)::int                              -- 10..100
       END                                                AS expense_count
FROM generate_series(1, :groups) AS g;

INSERT INTO groups (id, name, currency, created_at)
SELECT id, name, 'TWD', now() - interval '120 days' FROM s_groups;

-- 成員
CREATE TEMP TABLE s_members ON COMMIT DROP AS
SELECT gen_random_uuid() AS id,
       g.id              AS group_id,
       m                 AS idx,
       (ARRAY['小明','小華','阿美','大雄','靜香','胖虎','小夫','阿凱'])[m] AS display_name
FROM s_groups g, generate_series(1, g.member_count) AS m;

INSERT INTO group_members (id, group_id, display_name, sort_order, created_at)
SELECT id, group_id, display_name, idx - 1, now() - interval '120 days' FROM s_members;

-- 費用
CREATE TEMP TABLE s_expenses ON COMMIT DROP AS
WITH base AS (
    SELECT gen_random_uuid()                              AS id,
           gen_random_uuid()                              AS op_id,
           g.id                                           AS group_id,
           1 + floor(random() * g.member_count)::int      AS payer_idx,
           (50 + floor(random() * 19951))::bigint         AS amount,          -- 50..20000
           now() - random() * interval '90 days'          AS occurred_at,
           random() < 0.02                                AS is_deleted
    FROM s_groups g, generate_series(1, g.expense_count)
)
SELECT b.*, m.id AS payer_id,
       b.occurred_at + random() * interval '10 minutes' AS received_at
FROM base b
JOIN s_members m ON m.group_id = b.group_id AND m.idx = b.payer_idx;

-- 參與者：每位成員約 70% 機率參與；一個都沒抽到就只有付款人
CREATE TEMP TABLE s_participants ON COMMIT DROP AS
SELECT e.id AS expense_id, m.id AS member_id, m.display_name
FROM s_expenses e
JOIN s_members m ON m.group_id = e.group_id
WHERE random() < 0.7;

INSERT INTO s_participants
SELECT e.id, m.id, m.display_name
FROM s_expenses e
JOIN s_members m ON m.id = e.payer_id
WHERE NOT EXISTS (SELECT 1 FROM s_participants p WHERE p.expense_id = e.id);

-- 分攤（和 EvenSplit.Split 同一套規則）
CREATE TEMP TABLE s_splits ON COMMIT DROP AS
WITH c AS (
    SELECT p.expense_id,
           COUNT(*)                                        AS n,
           bool_or(p.member_id = e.payer_id)               AS payer_in,
           (array_agg(p.member_id ORDER BY p.member_id))[1] AS min_member
    FROM s_participants p
    JOIN s_expenses e ON e.id = p.expense_id
    GROUP BY p.expense_id
)
SELECT p.expense_id, p.member_id, p.display_name,
       e.amount / c.n
       + CASE WHEN p.member_id = CASE WHEN c.payer_in THEN e.payer_id ELSE c.min_member END
              THEN e.amount % c.n ELSE 0 END AS share
FROM s_participants p
JOIN c ON c.expense_id = p.expense_id
JOIN s_expenses e ON e.id = p.expense_id;

-- ops：一筆費用一列，payload / result 的欄位和 API 相同
-- 注意：暫存表沒有索引。不要寫成「每筆費用 LATERAL 去 s_splits 找自己的分攤」，
-- 那會變成 費用數 × 分攤數 的巢狀迴圈（12 萬 × 50 萬，跑 10 分鐘以上）。
-- 先 GROUP BY 一次彙總，再用 hash join 接回來。
ANALYZE s_expenses;
ANALYZE s_splits;

INSERT INTO ops (op_id, group_id, op_type, schema_version, payload, payload_hash, result_status, result, created_at)
WITH agg AS (
    SELECT expense_id,
           jsonb_agg(member_id::text ORDER BY member_id::text) AS participant_ids,
           json_agg(json_build_object('memberId', member_id, 'displayName', display_name, 'share', share)
                    ORDER BY member_id) AS splits
    FROM s_splits
    GROUP BY expense_id
),
p AS (
    SELECT e.*, a.splits,
           jsonb_build_object(
               'groupId', e.group_id, 'payerId', e.payer_id, 'amount', e.amount,
               'participantIds', a.participant_ids,
               'occurredAt', e.occurred_at, 'occurredTz', 'Asia/Taipei') AS payload
    FROM s_expenses e
    JOIN agg a ON a.expense_id = e.id
)
SELECT op_id, group_id, 'expense.create', 1,
       payload,
       encode(sha256(convert_to(payload::text, 'UTF8')), 'hex'),
       201,
       json_build_object(
           'id', id, 'groupId', group_id, 'opId', op_id, 'payerId', payer_id,
           'amount', amount, 'currency', 'TWD', 'version', 1,
           'occurredAt', occurred_at, 'occurredTz', 'Asia/Taipei', 'receivedAt', received_at,
           'splits', splits),
       received_at
FROM p;

INSERT INTO expenses (id, group_id, op_id, payer_id, amount, version, occurred_at, occurred_tz, received_at, deleted_at)
SELECT id, group_id, op_id, payer_id, amount, 1, occurred_at, 'Asia/Taipei', received_at,
       CASE WHEN is_deleted THEN received_at + interval '1 day' END
FROM s_expenses;

INSERT INTO expense_splits (expense_id, member_id, share)
SELECT expense_id, member_id, share FROM s_splits;

COMMIT;

ANALYZE groups; ANALYZE group_members; ANALYZE ops; ANALYZE expenses; ANALYZE expense_splits;

SELECT (SELECT COUNT(*) FROM groups WHERE name LIKE 'seed-%')                       AS seed_groups,
       (SELECT COUNT(*) FROM group_members m JOIN groups g ON g.id = m.group_id
         WHERE g.name LIKE 'seed-%')                                                AS seed_members,
       (SELECT COUNT(*) FROM expenses e JOIN groups g ON g.id = e.group_id
         WHERE g.name LIKE 'seed-%')                                                AS seed_expenses,
       (SELECT COUNT(*) FROM expense_splits)                                        AS all_splits;
