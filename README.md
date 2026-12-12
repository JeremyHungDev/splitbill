# SplitBill（分帳）— M1

## M1 範圍
- Docker Compose：ASP.NET Core (.NET 11) + PostgreSQL 17
- 資料表：`groups`、`group_members`（`db/init/001_create_groups.sql`）
- API：`POST /groups`、`GET /groups/{id}`

## 啟動
```bash
docker compose up -d --build
# API: http://localhost:8080   OpenAPI: http://localhost:8080/openapi/v1.json
```
用 VS Code 打開 `src/SplitBill.Api/SplitBill.Api.http` 就能直接送請求（需要 REST Client 或 C# Dev Kit）。

本機除錯：`docker compose up -d db` 之後 `dotnet run --project src/SplitBill.Api`（連 localhost:5432）。

## 注意
- `db/init` 只會在 volume 第一次建立時執行。改了 schema 要 `docker compose down -v` 重建（資料會清掉）。之後再導入正式 migration 工具。
- `nuget.config` 只放 nuget.org，避免機器上的內網來源讓 restore 卡住。
