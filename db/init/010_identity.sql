-- 身分與邀請：不用帳號密碼。開邀請連結選「我是誰」，裝置用 cookie 記住身分（people），只看得到自己的群組
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/010_identity.sql
-- 之前建立的群組沒有綁定任何人，所以不會顯示給任何人（資料都還在）

CREATE TABLE people (
    id             UUID         PRIMARY KEY,
    is_site_owner  BOOLEAN      NOT NULL DEFAULT FALSE,   -- 架站的人：login-link 指令沒指定成員時就是這個人
    created_at     TIMESTAMPTZ  NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX uq_people_site_owner ON people(is_site_owner) WHERE is_site_owner;

-- 一個裝置（瀏覽器）一列。只存雜湊，資料庫外流也拿不到能用的 cookie
CREATE TABLE sessions (
    token_hash    CHAR(64)     PRIMARY KEY,
    person_id     UUID         NOT NULL REFERENCES people(id) ON DELETE CASCADE,
    created_at    TIMESTAMPTZ  NOT NULL DEFAULT now(),
    last_seen_at  TIMESTAMPTZ  NOT NULL DEFAULT now()
);
CREATE INDEX ix_sessions_person_id ON sessions(person_id);

-- 一次性登入連結：把同一個身分帶到另一台裝置
CREATE TABLE login_links (
    token_hash  CHAR(64)     PRIMARY KEY,
    person_id   UUID         NOT NULL REFERENCES people(id) ON DELETE CASCADE,
    expires_at  TIMESTAMPTZ  NOT NULL,
    used_at     TIMESTAMPTZ  NULL
);

ALTER TABLE groups ADD COLUMN owner_person_id UUID NULL REFERENCES people(id);   -- 建立群組的人
ALTER TABLE groups ADD COLUMN invite_token VARCHAR(43) NULL;                     -- NULL = 還沒產生，或剛重設
CREATE UNIQUE INDEX uq_groups_invite_token ON groups(invite_token);

ALTER TABLE group_members ADD COLUMN person_id UUID NULL REFERENCES people(id);  -- NULL = 還沒有人用邀請連結選這個名字
CREATE UNIQUE INDEX uq_group_members_person ON group_members(group_id, person_id) WHERE person_id IS NOT NULL;
CREATE INDEX ix_group_members_person_id ON group_members(person_id) WHERE person_id IS NOT NULL;

ALTER TABLE ops ADD COLUMN person_id UUID NULL REFERENCES people(id);            -- 誰送出的；加這個欄位之前的是 NULL
