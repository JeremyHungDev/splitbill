-- 費用的店家 / 說明（選填；上傳收據時自動帶入店名）
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/006_expense_description.sql

ALTER TABLE expenses ADD COLUMN description VARCHAR(100) NULL;
