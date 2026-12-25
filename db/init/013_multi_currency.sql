-- 費用可以用群組結算幣別以外的幣別記帳。expenses.amount 仍然是換算成結算幣別的整數，分攤、餘額、結算都只看它
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/013_multi_currency.sql

ALTER TABLE expenses
    ADD COLUMN original_currency CHAR(3)         NULL,   -- 實際付的幣別；NULL = 就是群組的結算幣別
    ADD COLUMN original_amount   NUMERIC(16, 2)  NULL,   -- 實際付的金額，可以有小數（例如美金 12.50）
    ADD COLUMN exchange_rate     NUMERIC(20, 10) NULL,   -- 1 單位原幣 = 多少結算幣別；每筆各自存，市場匯率變動不影響舊帳
    ADD CONSTRAINT ck_expenses_foreign CHECK (
        (original_currency IS NULL AND original_amount IS NULL AND exchange_rate IS NULL)
        OR (original_currency IS NOT NULL AND original_amount > 0 AND exchange_rate > 0
            AND original_amount IS NOT NULL AND exchange_rate IS NOT NULL
            AND amount = round(original_amount * exchange_rate)));   -- numeric 的 round 是四捨五入，和 Foreign.Convert 相同

-- 群組自己訂的匯率（例如換錢時的匯率）。有訂就用它，沒訂才查市場匯率
CREATE TABLE group_rates (
    group_id    UUID             NOT NULL REFERENCES groups(id),
    currency    CHAR(3)          NOT NULL,
    rate        NUMERIC(20, 10)  NOT NULL CHECK (rate > 0),
    updated_at  TIMESTAMPTZ      NOT NULL DEFAULT now(),
    PRIMARY KEY (group_id, currency)
);
