-- M1：分帳群組與成員
-- 只在 PostgreSQL volume 第一次初始化時執行（docker-entrypoint-initdb.d）

CREATE TABLE groups (
    id          UUID         PRIMARY KEY,
    name        VARCHAR(100) NOT NULL,
    currency    CHAR(3)      NOT NULL DEFAULT 'TWD',
    created_at  TIMESTAMPTZ  NOT NULL DEFAULT now()
);

CREATE TABLE group_members (
    id            UUID         PRIMARY KEY,
    group_id      UUID         NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
    display_name  VARCHAR(50)  NOT NULL,
    sort_order    INT          NOT NULL,   -- 建立時的輸入順序
    created_at    TIMESTAMPTZ  NOT NULL DEFAULT now(),
    CONSTRAINT uq_group_members_name UNIQUE (group_id, display_name)
);

CREATE INDEX ix_group_members_group_id ON group_members(group_id);
