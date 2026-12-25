# 測試用圖片

- `einvoice-sample.jpg`：由 `ReceiptQrDecoderTests` 用程式產生的**假**電子發票（字軌 AB12345678、品名「測試咖啡 / 測試三明治 / 測試蛋糕」、總計 105 元），不是真實發票。`SplitBill.Api.http` 上傳收據的範例會用到。
  重新產生：`SPLITBILL_SAMPLE_DIR=<資料夾> dotnet test --solution SplitBill.slnx`，取 `einvoice-scan.jpg`。
