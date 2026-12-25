#!/usr/bin/env bash
# 匯出 seed 群組（id、成員 id、是否為大群組）給 k6 使用 → loadtest/k6/groups.json
# 另外建立壓測用的身分（綁在每個 seed 群組的第一位成員）→ loadtest/k6/session.json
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
# API 只讓群組成員存取。資料庫只存 token 的雜湊，token 本身寫進檔案給 k6 帶 cookie
token=$(node -e 'process.stdout.write(require("crypto").randomBytes(32).toString("base64url"))')
hash=$(printf %s "$token" | sha256sum | cut -d' ' -f1)
docker compose exec -T db psql -U splitbill -d splitbill -q -v ON_ERROR_STOP=1 -v hash="$hash" <<'SQL'
BEGIN;
CREATE TEMP TABLE firsts ON COMMIT DROP AS
SELECT DISTINCT ON (m.group_id) m.id, m.person_id
FROM group_members m JOIN groups g ON g.id = m.group_id
WHERE g.name ~ '^seed-[0-9]+$' ORDER BY m.group_id, m.sort_order;
-- 重跑時沿用上次的身分
CREATE TEMP TABLE me ON COMMIT DROP AS
SELECT COALESCE((SELECT person_id FROM firsts WHERE person_id IS NOT NULL LIMIT 1), gen_random_uuid()) AS id;
INSERT INTO people (id) SELECT id FROM me ON CONFLICT DO NOTHING;
UPDATE group_members m SET person_id = me.id FROM firsts, me WHERE m.id = firsts.id AND firsts.person_id IS NULL;
INSERT INTO sessions (token_hash, person_id) SELECT :'hash', id FROM me;
COMMIT;
SQL
printf '{"cookie":"splitbill_session=%s"}\n' "$token" > loadtest/k6/session.json
node -e 'const g=require("./loadtest/k6/groups.json");console.log(`groups.json：${g.length} 組，大群組 ${g.filter(x=>x.heavy).length} 組`)'
