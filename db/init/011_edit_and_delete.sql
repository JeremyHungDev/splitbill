-- 還款可以修改、刪除（費用在 002 就留好了 version 和 deleted_at）
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/011_edit_and_delete.sql

ALTER TABLE repayments ADD COLUMN version INT NOT NULL DEFAULT 1;     -- 樂觀鎖；修改、刪除、復原每次 +1
ALTER TABLE repayments ADD COLUMN deleted_at TIMESTAMPTZ NULL;        -- 軟刪除；NULL 表示有效
