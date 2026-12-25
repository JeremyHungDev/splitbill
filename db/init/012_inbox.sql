-- 待確認：手機把付款通知送進來，本人選好群組和分攤的人才會變成費用
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/012_inbox.sql

-- 手機金鑰：只能用來新增待確認，不能看帳、改帳。只存雜湊；刪掉這一列就作廢
CREATE TABLE phone_keys (
    id            UUID         PRIMARY KEY,
    person_id     UUID         NOT NULL REFERENCES people(id) ON DELETE CASCADE,
    name          VARCHAR(50)  NOT NULL,                  -- 例如「Android 手機」
    token_hash    CHAR(64)     NOT NULL UNIQUE,
    created_at    TIMESTAMPTZ  NOT NULL DEFAULT now(),
    last_used_at  TIMESTAMPTZ  NULL,
    last_result   VARCHAR(20)  NULL                       -- added / duplicate / ignored，設定手機時看有沒有接通
);
CREATE INDEX ix_phone_keys_person_id ON phone_keys(person_id);

CREATE TABLE inbox_items (
    id           UUID          PRIMARY KEY,
    person_id    UUID          NOT NULL REFERENCES people(id) ON DELETE CASCADE,   -- 只有本人看得到
    status       VARCHAR(10)   NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'recorded', 'skipped')),
    merchant     VARCHAR(100)  NULL,                      -- 通知裡沒寫就是 NULL
    amount       BIGINT        NULL CHECK (amount > 0),   -- 新台幣；通知裡沒寫或看不懂就是 NULL
    occurred_at  TIMESTAMPTZ   NOT NULL,
    raw_text     TEXT          NULL,                      -- 通知原文，處理完就清掉
    dedupe_key   CHAR(64)      NOT NULL,                  -- 店名 + 金額（都沒有時用原文）的雜湊，擋同一則通知送兩次
    expense_id   UUID          NULL REFERENCES expenses(id) ON DELETE CASCADE,     -- 記成哪一筆費用
    created_at   TIMESTAMPTZ   NOT NULL DEFAULT now(),
    CHECK (status = 'pending' OR raw_text IS NULL),
    CHECK ((status = 'recorded') = (expense_id IS NOT NULL))
);
CREATE INDEX ix_inbox_items_person ON inbox_items(person_id, occurred_at DESC);
CREATE INDEX ix_inbox_items_expense_id ON inbox_items(expense_id) WHERE expense_id IS NOT NULL;
