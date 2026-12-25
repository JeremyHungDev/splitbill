# TODO

記錄已決定「之後再做」的項目。做完就刪掉那一行。

## 時間 / 時區
- [ ] 自動偵測使用者時區，取代 `occurredTz` 的固定預設值 `Asia/Taipei`（`ExpenseEndpoints.DefaultOccurredTz`）。
      可能的來源：客戶端送裝置時區（例如瀏覽器 `Intl.DateTimeFormat().resolvedOptions().timeZone`）、使用者設定、群組設定。

## M2：分攤模式（比照 Splitwise）
- [ ] 新增分攤模式：exact（指定金額）、percent（百分比）、shares（份數）、adjustment（平分後加減）。
- 儲存方式不變：`expense_splits` 仍然存「每位成員算好的金額」（BIGINT）。
  模式與原始輸入（百分比、份數…）放在 op 的 payload 裡；餘額 API 只讀 `expense_splits`，不需要知道是哪種模式。
- 每種模式都要定好餘數規則，並驗證 `SUM(share) = amount`。

## 使用者介面（wwwroot，目前用假資料 `js/mock-api.js`）
- [ ] 補 API：`GET /groups`（群組列表）、`GET /groups/{id}/expenses`（費用列表，新到舊）。
- [ ] 費用加 `description`（說明）欄位：資料表、`CreateExpenseRequest`、`ExpenseResponse`、op payload。
- [ ] 把 `mock-api.js` 換成呼叫真正 API 的版本（函式簽章已對齊，畫面不用改）。
- [ ] 記錄還款（settle up 的轉帳）：後端還沒有對應的 op，目前按鈕是停用的。

## 效能（數字見 docs/M1.md）
- [x] 大群組餘額：已在 compose 套用 `random_page_cost = 1.1`（大群組吞吐量約 6.3 倍，數字見 docs/M1.md）。還不夠時再考慮 `expense_splits.group_id` + 索引，最後才是預先計算餘額。
- [ ] 正式環境的 PostgreSQL 也要設 `random_page_cost`（並確認是 SSD）。
- [ ] 壓測改在另一台機器跑 k6，避免和 API / DB 搶 CPU。

## 其他
- [x] 收據：預填金額、店名、消費時間（QR Code + 本機 Ollama 讀印刷文字），真實發票照片測過（便利商店、洗車、加油站、門票）。
- [x] 收據：一張照片多張發票（依位置配對左右 QR、照片文字逐張對回 QR 發票），一張記一筆。
- [ ] 收據：費用目前只記 receiptId，沒有記是照片裡的哪一張發票；之後有費用明細頁時補上（例如存發票號碼），也可以用來擋同一張發票重複記帳。
- [ ] 收據：照片目前存在 DB（BYTEA），量大後改放物件儲存；上傳還沒有身分驗證 / CSRF 防護。
- [ ] 收據：褪色嚴重的發票 QR Code 讀不到（目前靠照片文字補）；需要的話接財政部電子發票 API 驗證真偽、查完整品項。
- [ ] 收據：外國收據（沒有 QR Code）的文字辨識提示詞；照片文字辨識改成背景工作（目前是前端上傳後再呼叫一次，同步等待）。
- [ ] 收據：用賣方統編查營業人登記名稱（財政部稅籍登記資料集，下載到本機查，不要每次連外）；店招名稱和登記名稱常不同，目前以照片上印的為準。
- [ ] 刪除 / 編輯費用的 API（`deleted_at`、`version` 欄位已預留）。fake data 目前直接設 `deleted_at`，沒有對應的 op。
- [ ] JSON 格式錯誤時，Development 環境回 `text/plain` 加 stack trace；改成一律回 `application/problem+json`。
- [x] 單元測試專案 `tests/SplitBill.Api.Tests`（`EvenSplit`、`SettleUp`、電子發票 QR 解析）。之後補需要資料庫的整合測試。
