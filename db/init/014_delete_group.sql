-- 刪除群組：只標記，資料都留著（ops 本來就不能刪）。只有架站的人（people.is_site_owner）能刪
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/014_delete_group.sql
-- 刪錯了要救回來：UPDATE groups SET deleted_at = NULL, deleted_by_person_id = NULL WHERE id = '群組 id';

ALTER TABLE groups ADD COLUMN deleted_at TIMESTAMPTZ NULL;                                   -- NULL 表示有效
ALTER TABLE groups ADD COLUMN deleted_by_person_id UUID NULL REFERENCES people(id);          -- 誰刪的
