-- 操作紀錄：由某一次修改找同一筆費用（或還款）的上一個 op，才能列出「改之前 → 改之後」
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/015_ops_item_index.sql

CREATE INDEX ix_ops_item_seq ON ops ((result->>'id'), seq);
