-- 成員離開群組：標記時間，不刪除（舊費用還要用到）。NULL = 還在群組裡
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/008_member_leave.sql

ALTER TABLE group_members ADD COLUMN left_at TIMESTAMPTZ NULL;
