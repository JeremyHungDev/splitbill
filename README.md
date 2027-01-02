# SplitBill（分帳）— M1

## M1 範圍
- Docker Compose：ASP.NET Core (.NET 11) + PostgreSQL 17
- 資料表：`groups`、`group_members`（`db/init/001_create_groups.sql`）
- 資料表：`ops`、`expenses`、`expense_splits`（`db/init/002_create_expenses.sql`）、`repayments`（`009_create_repayments.sql`，修改和刪除用的欄位在 `011_edit_and_delete.sql`，操作紀錄用的索引在 `015_ops_item_index.sql`）、`phone_keys` / `inbox_items`（`012_inbox.sql`）、`people` / `sessions` / `login_links`（`010_identity.sql`）
- 身分：不用帳號密碼，見下面「登入與邀請朋友」。除了邀請和登入連結，所有 API 都要有身分，而且只能存取自己參加的群組（不是成員一律回 404）
- API：`POST /groups`（`members` 第一位是建立者本人）、`GET /groups`（自己的群組，列表 / 搜尋）、`GET /groups/{id}`、`POST /groups/{id}/delete`（`confirm` 要是「刪除群組」；只有架站的人可以，也就是用 `login-link` 指令登入的人。只做標記，救回來的方法在 `014_delete_group.sql`）
- API：`GET /groups/{id}/invite`、`POST /groups/{id}/invite/reset`、`GET /invites/{token}`、`POST /invites/{token}/accept`、`POST /groups/{id}/members/{mid}/release`、`GET /me`、`POST /me/login-links`、`POST /login`
- API：`POST /groups/{id}/members`（新增成員）、`POST …/members/{mid}/leave`（離開，淨額為 0 才可以，否則 409）、`POST …/members/{mid}/rejoin`（重新加入）
- API：`POST /groups/{id}/expenses`（平均分攤；用 `opId` 做冪等，同 opId 同內容回第一次結果，不同內容回 409）、`GET /groups/{id}/expenses`（費用列表，新到舊；`limit` 預設 50，下一頁用 `before` 帶上一頁最後一筆的 id；`on=2026-12` 或 `on=2026-12-25` 只看那個月、那一天）、`GET /groups/{id}/expenses/dates`（哪幾天有費用）
- API：`GET /groups/{id}/balances`（每人付出 / 應分攤 / 還款 / 淨額，加上結算清單；淨額總和必為 0。`settledThrough` 是最近一次大家都結清的時間，之前的紀錄在畫面上變灰）
- API：`GET /groups/{id}/rates/{幣別}?date=`（換成結算幣別的匯率：群組有訂就用群組的，否則是那天的市場匯率，查不到回 503）、`PUT /groups/{id}/rates/{幣別}`（訂群組的匯率，這個幣別的費用全部重算；`rate: null` 改回市場匯率，已經記的不變）
- API：`POST /groups/{id}/repayments`（記錄還款，和費用一樣用 `opId` 做冪等；只影響淨額，不算進總支出）、`GET /groups/{id}/repayments`（新到舊）
- API：`PUT /groups/{id}/expenses/{eid}`（整筆換掉，沒帶的選填欄位會清空）、`POST …/expenses/{eid}/delete`、`POST …/expenses/{eid}/restore`；`repayments` 也有同樣三個。要帶 `opId` 和目前看到的 `version`：別人先改過了回 409，不會互相覆蓋。刪除只是標記，資料和操作紀錄（`ops`）都還在。會動到已離開成員的淨額時也回 409
- API：`GET /groups/{id}/activity`（操作紀錄：誰在什麼時候新增、修改、刪除、復原了費用和還款，改了匯率，以及成員變動，新到舊；直接讀 `ops`。下一頁用 `before` 帶最後一筆的 `opId`）
- API：`POST /inbox`（手機把付款通知送進來，變成「待確認」：`Authorization: Bearer 手機金鑰`，內容是通知的純文字，或 JSON `{ title, text }`，`?at=` 帶通知時間的毫秒數；同一則送兩次只會有一筆，不是「付款完成」的通知不會存；測試通知和空的內容只回 `test`）、`GET /me/inbox`、`POST /me/inbox/{iid}/skip`、`POST /me/inbox/{iid}/reopen`、`GET` / `POST /me/phone-keys`、`PUT`（改名稱）/ `DELETE /me/phone-keys/{kid}`。記成費用時在 `POST /groups/{id}/expenses` 帶 `inboxItemId`。Android 用 [MacroDroid](https://www.macrodroid.com/) 送：總覽的「手機自動輸入」新增手機後，可以下載填好網址和金鑰的巨集檔（`wwwroot/js/macrodroid.js`）；iPhone 用內建的「捷徑」（iOS 27 以上的通知自動化），照畫面上的步驟設定
- API：`POST /groups/{id}/receipts`（上傳收據照片，自動讀電子發票 QR Code；一張照片可以拍好幾張發票，回應的 `invoices` 每張一筆）、`GET …/receipts/{rid}`、`GET …/receipts/{rid}/photo`、`GET …/receipts/{rid}/thumbnail`（費用列表的縮圖，從原圖現縮）、`POST …/receipts/{rid}/read-text`（用本機 Ollama 讀照片上的店名、開立時間；國外的收據、車票也讀金額和幣別，時間照幣別的時區記；活動門票的 `issuedAt` 是購票日期，活動日期另外放 `eventOn`）、`POST /einvoice/parse`（直接貼 QR 文字）
- 收據文字辨識需要電腦上開著 [Ollama](https://ollama.com) 並下載本機視覺模型：`ollama pull qwen3-vl:8b-instruct-q8_0`（約 10 GB，建議有 GPU）。容器透過 `host.docker.internal:11434` 連過去，設定在 docker-compose.yml 的 `Ollama__BaseUrl` / `Ollama__Model`；名稱帶 `cloud` 的模型會把照片送出這台電腦，程式會拒絕。沒開 Ollama 時一樣能記帳，只是店名和時間要自己填。
- 沒用到的收據照片會自動清掉：上傳超過 7 天、從來沒有連到任何費用的永久刪除（啟動時和之後每 24 小時各一次，`ReceiptCleanup`）。已刪除的費用、修改前用過的照片都會保留，復原時照片還在
- 費用可帶選填的 `description`（店家 / 說明）和 `occurredAt`；首頁的「新增費用」上傳收據後會自動帶入金額、店名、消費時間；照片裡有好幾張發票時一張記一筆，送出後自動換下一張
- 多幣別（`013_multi_currency.sql`）：群組有一個結算幣別，建立後不能改；每筆費用可以改帶 `foreign: { currency, amount, rate }`（這時不帶 `amount`），伺服器換算成結算幣別的整數後才分攤，所以餘額和結算都只有一種幣別。匯率存在每一筆，市場匯率變動不影響舊帳。市場匯率來自 [exchange-api](https://github.com/fawazahmed0/exchange-api)，只送出幣別代碼和日期
- 假資料：`db/seed/seed.sql`（預設 1000 組），不變量檢查：`db/seed/verify.sql`
- 壓測：`loadtest/`（k6，用 Docker image 執行）

M1 的設計決策、壓測數字、待決事項：見 [`docs/M1.md`](docs/M1.md)。

## 啟動
```bash
docker compose up -d --build
# 使用者介面: http://localhost:8090（進入群組 → 新增費用，可以拍收據自動帶入）
```
用 VS Code 打開 `src/SplitBill.Api/SplitBill.Api.http` 就能直接送請求（REST Client 會記住登入的 cookie）。

## 登入與邀請朋友
第一次使用（或自己的裝置都認不得時），在這台電腦執行，會印出只能用一次的登入連結，15 分鐘內有效：
```bash
docker compose exec api dotnet SplitBill.Api.dll login-link
```
- 建立群組後，到「成員」分頁複製邀請連結傳給朋友。朋友打開後選自己的名字（或輸入新名字）就加入，那台裝置會記住身分。
- 拿到邀請連結的人都能加入。建立者可以重設連結；移除已經加入的人時會自動重設。
- 換手機或多一台裝置：在原本的裝置到「總覽」產生登入連結，用新裝置的相機掃 QR code。**不要用邀請連結**，那會變成另一個人；已經這樣做的，再用登入連結登入一次就好，手機自動輸入的設定和待確認會一起帶過去，群組和帳目不會合併。原本的裝置不在手邊時，請建立者在「成員」分頁解除身分，再用邀請連結重新選名字。
- 建立者離開時，由最早加入的成員接手。
- 連結裡的網址用 `PUBLIC_URL` 設定，寫在 `.env`（不進版控），例如 `PUBLIC_URL=http://192.168.1.10:8090`。`localhost` 和網路位址對瀏覽器是兩個網站，要分別登入；要邀請別人就用網路位址登入。
- 讓外面的網路也能連：用 [Tailscale Funnel](https://tailscale.com/kb/1223/funnel)（免費、https、朋友不用安裝）。安裝並登入 Tailscale 後執行 `tailscale funnel --bg 8090`，再把 `PUBLIC_URL` 改成它印出的網址，執行 `docker compose up -d`。關閉：`tailscale funnel --https=443 off`。沒有 https 時只在家裡的網路使用。
- 加入身分功能之前建立的群組沒有綁定任何人，不會顯示，資料都還在。

## 備份
每天 21:30 自動把整個資料庫（含收據照片）加密後放到備份資料夾，只留最近 14 份。需要 Windows、PowerShell 7.4 以上、Git for Windows（附 gpg）、Google Drive 電腦版。
```powershell
# 1. 在 .env 加上備份資料夾，例如 BACKUP_DIR=G:\我的雲端硬碟\SplitBill
# 2. 設定密碼、建立排程、馬上備份一次。換密碼也是執行這個
pwsh backup/setup.ps1
# 隨時多備份一次
pwsh backup/backup.ps1
```
- 密碼要另外存在這台電腦以外的地方，忘記就解不開。
- 時間到了電腦要開著、已登入 Windows，Docker 和 Google Drive 都在執行。錯過時間會在下次登入後補做；失敗會跳通知，紀錄在 `~/.splitbill/backup.log`。
- 檔案是標準的 GnuPG 格式（AES-256），不靠這裡的程式也能解：`gpg -o splitbill.dump -d 檔名.dump.gpg`，解開後是 `pg_restore` 用的格式。

還原（新電腦）：裝好 Docker 和 Git，下載專案，然後
```powershell
docker compose up -d
pwsh backup/restore.ps1 -File "備份檔路徑"
```
只會還原到還沒有群組的資料庫，不會蓋掉現有的帳。想確認備份能不能用，加上 `-Database restore_test`，會還原到另一個資料庫；看完用 `docker compose exec db dropdb -U splitbill restore_test` 刪掉。

## 假資料
```bash
# 預設 1000 組（3–8 人；一般群組 10–100 筆費用，約 5% 大群組 1000–2000 筆），約 15 秒
docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/seed/seed.sql
# 調整大小：加 -v groups=200；重複執行會接續編號再加一批
# 檢查不變量（每一列 bad 都應該是 0）
docker compose exec -T db psql -U splitbill -d splitbill < db/seed/verify.sql
```
seed 群組名稱是 `seed-00001` 起。seed 產生的 ops 不能拿來重播（說明見 seed.sql 開頭）。

未完成項目見 `TODO.md`。

單元測試：`dotnet test --solution SplitBill.slnx`（`global.json` 指定用 Microsoft.Testing.Platform）。需要資料庫的測試會在 `docker compose` 的資料庫伺服器上建一個臨時的資料庫，跑完就刪，不碰真的帳；資料庫沒開時跳過。

本機除錯：`docker compose up -d db` 之後 `dotnet run --project src/SplitBill.Api`（連 localhost:5433，和 compose 是同一個資料庫）。這樣執行才有 API 測試頁：http://localhost:5101/scalar 、OpenAPI：http://localhost:5101/openapi/v1.json 。Docker 裡跑的是 Production，沒有測試頁。

## 注意
- `db/init` 只會在 volume 第一次建立時執行。改了 schema 要 `docker compose down -v` 重建（資料會清掉），或對既有 DB 手動執行新檔：`docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/002_create_expenses.sql`（003 以後同理，依檔名順序執行）。之後再導入正式 migration 工具。
- `nuget.config` 只放 nuget.org，避免機器上的內網來源讓 restore 卡住。
