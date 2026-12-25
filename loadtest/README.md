# 壓測（k6）

本機沒有安裝 k6，所以用官方 Docker image `grafana/k6`，並讓它加入 compose 的網路，直接連 `api:8080`（不經過主機的 port 轉發）。

## 步驟

```bash
# 0. API 和 DB 要先起來，並灌過假資料
docker compose up -d --build
docker compose exec -T db psql -U splitbill -d splitbill -v ON_ERROR_STOP=1 < db/seed/seed.sql

# 1. 匯出 seed 群組給 k6，並建立壓測用的身分（產生 loadtest/k6/groups.json、session.json，都不進版控）
bash loadtest/export-groups.sh

# 2. 執行（Git Bash 要加 MSYS_NO_PATHCONV=1，不然 /scripts 會被改成 Windows 路徑）
export MSYS_NO_PATHCONV=1
R="$(pwd -W)/loadtest"     # macOS / Linux 用 "$(pwd)/loadtest"
docker run --rm --network splitbill_default \
  -v "$R/k6:/scripts:ro" -v "$R/results:/results" -w /scripts \
  -e MODE=mixed grafana/k6:latest run --quiet expenses-balances.js
# 吞吐量上限：把 MODE 改成 capacity
```

結果寫到 `loadtest/results/<MODE>.json`（可以用 `-e OUT=/results/<名稱>.json` 改檔名）。

只跑部分情境：`-e ONLY=balance_normal,balance_heavy`（不寫入資料，適合在同一份資料上比較設定前後）。

## 兩種模式

| MODE | 做什麼 | 看什麼 |
|---|---|---|
| `mixed` | 固定到達率 60 秒：新增費用 50/s、一般群組餘額 100/s、大群組餘額 10/s | 正常流量下的延遲 |
| `capacity` | 三個端點**依序**各自用 32 個 VU 全速跑 30 秒 | 單一端點的吞吐量上限 |

- 新增費用每次都用新的 `opId`、隨機群組、隨機付款人，每位成員約 70% 機率參與。
- 新增費用的請求中有 5% 會重送上一筆（相同 opId、相同內容），用來測冪等重播；這些請求另外列在 `replay`。
- check：新增費用回 201；重送回 201 且帶 `Idempotent-Replayed: true`；餘額回 200 且淨額總和為 0。
- PostgreSQL 在 compose 裡設了 `random_page_cost=1.1`（理由和前後數字見 `docs/M1.md`）。
- **注意**：每跑一次都會寫入新的費用（capacity 模式約 10 萬筆），資料庫會越來越大，前後兩次的結果不能直接比較。要從乾淨的狀態重測，請 `docker compose down -v` 後重新灌假資料。
