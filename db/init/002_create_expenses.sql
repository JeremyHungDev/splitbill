-- M1 part 2：費用、分攤、操作紀錄（ops）
-- 新環境：docker-entrypoint-initdb.d 會依檔名順序在 001 之後執行。
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/002_create_expenses.sql

-- 操作紀錄：每個寫入操作（op）一列，只新增不修改。
-- op_id 由客戶端產生；UNIQUE 是冪等性的最後防線。
CREATE TABLE ops (
    seq             BIGINT       GENERATED ALWAYS AS IDENTITY PRIMARY KEY,  -- 寫入順序
    op_id           UUID         NOT NULL,
    group_id        UUID         NOT NULL REFERENCES groups(id),
    op_type         VARCHAR(50)  NOT NULL,          -- 例如 'expense.create'
    schema_version  INT          NOT NULL,          -- payload 格式版本
    payload         JSONB        NOT NULL,          -- 正規化後的請求內容
    payload_hash    CHAR(64)     NOT NULL,          -- payload 的 SHA-256（hex），用來判斷「同 op_id 是否同內容」
    result_status   INT          NOT NULL,          -- 第一次處理時回的 HTTP 狀態碼
    result          JSON         NOT NULL,          -- 第一次處理時回的 body；用 JSON 不用 JSONB，保留原始文字
    created_at      TIMESTAMPTZ  NOT NULL DEFAULT now(),
    CONSTRAINT uq_ops_op_id UNIQUE (op_id)
);

CREATE INDEX ix_ops_group_id_seq ON ops(group_id, seq);

-- 在資料庫層擋掉 UPDATE / DELETE，讓 append-only 不只是約定
CREATE FUNCTION ops_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'ops 是 append-only，不允許 %', TG_OP;
END;
$$;

CREATE TRIGGER trg_ops_append_only
    BEFORE UPDATE OR DELETE ON ops
    FOR EACH ROW EXECUTE FUNCTION ops_append_only();

-- 費用
CREATE TABLE expenses (
    id           UUID         PRIMARY KEY,
    group_id     UUID         NOT NULL REFERENCES groups(id),
    op_id        UUID         NOT NULL REFERENCES ops(op_id),  -- 建立這筆費用的 op
    payer_id     UUID         NOT NULL REFERENCES group_members(id),
    amount       BIGINT       NOT NULL CHECK (amount > 0),     -- 群組幣別的最小記帳單位（整數，不用浮點數）
    version      INT          NOT NULL DEFAULT 1,              -- 樂觀鎖；之後編輯時每次 +1
    occurred_at  TIMESTAMPTZ  NOT NULL,                        -- 消費發生的時間點（UTC 儲存）
    occurred_tz  VARCHAR(64)  NOT NULL,                        -- 消費發生地的 IANA 時區，例如 Asia/Taipei
    received_at  TIMESTAMPTZ  NOT NULL,                        -- 伺服器收到請求的時間
    deleted_at   TIMESTAMPTZ  NULL,                            -- 軟刪除；NULL 表示有效
    CONSTRAINT uq_expenses_op_id UNIQUE (op_id)
);

CREATE INDEX ix_expenses_group_id ON expenses(group_id) WHERE deleted_at IS NULL;

-- 分攤：每位參與者一列
CREATE TABLE expense_splits (
    expense_id  UUID    NOT NULL REFERENCES expenses(id) ON DELETE CASCADE,
    member_id   UUID    NOT NULL REFERENCES group_members(id),
    share       BIGINT  NOT NULL CHECK (share >= 0),
    PRIMARY KEY (expense_id, member_id)
);

CREATE INDEX ix_expense_splits_member_id ON expense_splits(member_id);
