# SplitBill（分帳）— M1

## M1 範圍
- Docker Compose：ASP.NET Core (.NET 11) + PostgreSQL 17
- 資料表：`groups`、`group_members`（`db/init/001_create_groups.sql`）
- 資料表：`ops`、`expenses`、`expense_splits`（`db/init/002_create_expenses.sql`）
- API：`POST /groups`、`GET /groups/{id}`
- API：`POST /groups/{id}/expenses`（平均分攤；用 `opId` 做冪等，同 opId 同內容回第一次結果，不同內容回 409）
- API：`GET /groups/{id}/balances`（每人付出 / 應分攤 / 淨額，加上結算清單；淨額總和必為 0）
- 假資料：`db/seed/seed.sql`（預設 1000 組），不變量檢查：`db/seed/verify.sql`
- 壓測：`loadtest/`（k6，用 Docker image 執行）

M1 的設計決策、壓測數字、待決事項：見 [`docs/M1.md`](docs/M1.md)。

## 啟動
```bash
docker compose up -d --build
# 畫面原型（假資料）: http://localhost:8080
# API 測試頁（Scalar）: http://localhost:8080/scalar   OpenAPI: http://localhost:8080/openapi/v1.json
```
用 VS Code 打開 `src/SplitBill.Api/SplitBill.Api.http` 就能直接送請求（需要 REST Client 或 C# Dev Kit）。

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

本機除錯：`docker compose up -d db` 之後 `dotnet run --project src/SplitBill.Api`（連 localhost:5432）。

## 注意
- `db/init` 只會在 volume 第一次建立時執行。改了 schema 要 `docker compose down -v` 重建（資料會清掉），或對既有 DB 手動執行新檔：`docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/002_create_expenses.sql`。之後再導入正式 migration 工具。
- `nuget.config` 只放 nuget.org，避免機器上的內網來源讓 restore 卡住。
