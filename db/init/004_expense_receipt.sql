-- 費用可以連結一張收據（選填）。同一張收據可以被多筆費用引用（例如一張發票拆成兩筆記帳）。
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/004_expense_receipt.sql

ALTER TABLE expenses ADD COLUMN receipt_id UUID NULL REFERENCES receipts(id);
CREATE INDEX ix_expenses_receipt_id ON expenses(receipt_id) WHERE receipt_id IS NOT NULL;
