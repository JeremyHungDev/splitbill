-- 還款：一位成員付錢給另一位成員。不是消費，所以不放進 expenses（總支出、應分攤都不受影響），只影響淨額
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/009_create_repayments.sql

CREATE TABLE repayments (
    id              UUID         PRIMARY KEY,
    group_id        UUID         NOT NULL REFERENCES groups(id),
    op_id           UUID         NOT NULL REFERENCES ops(op_id),
    from_member_id  UUID         NOT NULL REFERENCES group_members(id),
    to_member_id    UUID         NOT NULL REFERENCES group_members(id),
    amount          BIGINT       NOT NULL CHECK (amount > 0),     -- 群組幣別的最小記帳單位
    created_at      TIMESTAMPTZ  NOT NULL,
    CONSTRAINT uq_repayments_op_id UNIQUE (op_id),
    CONSTRAINT ck_repayments_two_members CHECK (from_member_id <> to_member_id)
);

CREATE INDEX ix_repayments_group_id ON repayments(group_id, created_at DESC, id DESC);
