-- 收據照片上印的文字（本機 Ollama 視覺模型讀的：店名、開立時間…），讀過才有值
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/005_receipt_text.sql

ALTER TABLE receipts ADD COLUMN text_read JSONB NULL;
