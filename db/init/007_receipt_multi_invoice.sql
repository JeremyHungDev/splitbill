-- 一張照片可以拍好幾張發票：存每個 QR Code 的位置（配對左右 QR 用）和所有發票的解析結果
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/007_receipt_multi_invoice.sql

-- [{text, x, y, size, angle}]：座標是轉正後的照片座標。舊資料是 NULL（同一張照片重傳時會重讀照片補上）
ALTER TABLE receipts ADD COLUMN qr_codes JSONB NULL;
-- 照片裡所有電子發票的解析結果（照片上由上到下、由左到右）。
-- 舊的 einvoice 欄位（一張照片一張發票）只留著舊資料，程式不再讀寫；之後確定不需要再刪
ALTER TABLE receipts ADD COLUMN einvoices JSONB NOT NULL DEFAULT '[]';
UPDATE receipts SET einvoices = jsonb_build_array(einvoice) WHERE einvoice IS NOT NULL;
