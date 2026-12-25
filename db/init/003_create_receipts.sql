-- 收據照片 + 電子發票 QR Code 解析結果
-- 既有 volume：docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/003_create_receipts.sql

CREATE TABLE receipts (
    id            UUID         PRIMARY KEY,
    group_id      UUID         NOT NULL REFERENCES groups(id),
    content_type  VARCHAR(30)  NOT NULL,                              -- image/jpeg、image/png、image/webp
    size_bytes    INT          NOT NULL CHECK (size_bytes > 0),
    sha256        CHAR(64)     NOT NULL,                              -- 照片內容的雜湊
    photo         BYTEA        NOT NULL,                              -- 先放資料庫；量大再搬到物件儲存
    width         INT          NOT NULL,
    height        INT          NOT NULL,
    qr_texts      TEXT[]       NOT NULL DEFAULT '{}',                 -- 照片裡讀到的所有 QR Code 原文
    einvoice      JSONB        NULL,                                  -- 電子發票解析結果；不是電子發票就是 NULL
    uploaded_at   TIMESTAMPTZ  NOT NULL DEFAULT now(),
    -- 同一張照片在同一個群組只存一次：重傳（網路斷線重送）直接回傳既有的那筆
    CONSTRAINT uq_receipts_group_sha256 UNIQUE (group_id, sha256)
);
