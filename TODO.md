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

## 其他
- [ ] 刪除 / 編輯費用的 API（`deleted_at`、`version` 欄位已預留）。fake data 目前直接設 `deleted_at`，沒有對應的 op。
- [ ] JSON 格式錯誤時，Development 環境回 `text/plain` 加 stack trace；改成一律回 `application/problem+json`。
- [ ] 加單元測試專案（`EvenSplit`、`SettleUp` 是純函式，最適合先測）。
