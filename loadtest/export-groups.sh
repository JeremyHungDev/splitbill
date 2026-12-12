#!/usr/bin/env bash
# 匯出 seed 群組（id、成員 id、是否為大群組）給 k6 使用 → loadtest/k6/groups.json
# 先跑過 db/seed/seed.sql。大群組 = 有效費用 >= 1000 筆。
set -euo pipefail
cd "$(dirname "$0")/.."
docker compose exec -T db psql -U splitbill -d splitbill -At -c "
SELECT json_agg(json_build_object(
         'id', g.id,
         'heavy', (SELECT COUNT(*) FROM expenses e WHERE e.group_id = g.id AND e.deleted_at IS NULL) >= 1000,
         'members', (SELECT json_agg(m.id ORDER BY m.sort_order) FROM group_members m WHERE m.group_id = g.id))
       ORDER BY g.name)
FROM groups g WHERE g.name ~ '^seed-[0-9]+$';" > loadtest/k6/groups.json
node -e 'const g=require("./loadtest/k6/groups.json");console.log(`groups.json：${g.length} 組，大群組 ${g.filter(x=>x.heavy).length} 組`)'
