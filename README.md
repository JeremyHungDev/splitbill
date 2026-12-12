# SplitBill（分帳）— M1

## M1 範圍
- Docker Compose：ASP.NET Core (.NET 11) + PostgreSQL 17
- 資料表：`groups`、`group_members`（`db/init/001_create_groups.sql`）
- 資料表：`ops`、`expenses`、`expense_splits`（`db/init/002_create_expenses.sql`）
- API：`POST /groups`、`GET /groups/{id}`
- API：`POST /groups/{id}/expenses`（平均分攤；用 `opId` 做冪等，同 opId 同內容回第一次結果，不同內容回 409）

## 啟動
```bash
docker compose up -d --build
# API: http://localhost:8080   OpenAPI: http://localhost:8080/openapi/v1.json
```
用 VS Code 打開 `src/SplitBill.Api/SplitBill.Api.http` 就能直接送請求（需要 REST Client 或 C# Dev Kit）。

本機除錯：`docker compose up -d db` 之後 `dotnet run --project src/SplitBill.Api`（連 localhost:5432）。

## 注意
- `db/init` 只會在 volume 第一次建立時執行。改了 schema 要 `docker compose down -v` 重建（資料會清掉），或對既有 DB 手動執行新檔：`docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/init/002_create_expenses.sql`。之後再導入正式 migration 工具。
- `nuget.config` 只放 nuget.org，避免機器上的內網來源讓 restore 卡住。
