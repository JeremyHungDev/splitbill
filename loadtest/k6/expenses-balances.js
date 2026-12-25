// M1 壓測：新增費用（每次新的 opId）+ 群組餘額（一般群組 / 大群組）
//
// 執行方式見 loadtest/README.md。環境變數：
//   BASE_URL  API 位址（預設 http://api:8080，也就是在 compose 網路裡跑）
//   MODE      mixed    = 固定到達率的混合流量，看延遲（預設）
//             capacity = 三個端點依序各自全速跑，看吞吐量上限
//   DURATION  每個情境的時間（預設 mixed 60s、capacity 30s）
//   VUS       capacity 模式的併發數（預設 32）
//   ONLY      只跑這些情境，逗號分隔（create,balance_normal,balance_heavy）。例：ONLY=balance_normal,balance_heavy
//             不寫入資料，用來在「同一份資料」上比較設定前後
//   OUT       summary JSON 輸出路徑（預設 /results/<MODE>.json）
import http from "k6/http";
import { check } from "k6";
import exec from "k6/execution";

const BASE_URL = __ENV.BASE_URL || "http://api:8080";
const MODE = __ENV.MODE || "mixed";
const VUS = Number(__ENV.VUS || 32);
const groups = JSON.parse(open("./groups.json"));
const { cookie } = JSON.parse(open("./session.json"));   // 壓測用的身分，由 export-groups.sh 產生
const normal = groups.filter(g => !g.heavy);
const heavy = groups.filter(g => g.heavy);
const ACTIVE = (__ENV.ONLY || "create,balance_normal,balance_heavy").split(",").map(x => x.trim());

function scenarios() {
  if (MODE === "mixed") {
    const d = __ENV.DURATION || "60s";
    const rate = (exec, r) => ({
      executor: "constant-arrival-rate", exec, rate: r, timeUnit: "1s", duration: d,
      preAllocatedVUs: 20, maxVUs: 200,
    });
    const all = {
      create: rate("createExpense", 50),
      balance_normal: rate("balanceNormal", 100),
      balance_heavy: rate("balanceHeavy", 10),
    };
    return Object.fromEntries(Object.entries(all).filter(([name]) => ACTIVE.includes(name)));
  }
  // capacity：一次只跑一個端點，前後隔 5 秒
  const d = __ENV.DURATION || "30s";
  const secs = parseInt(d, 10);
  const closed = (exec, i) => ({
    executor: "constant-vus", exec, vus: VUS, duration: d, startTime: `${i * (secs + 5)}s`,
  });
  // 依 ONLY 篩選後重新排 startTime，中間不留空檔
  return Object.fromEntries(
    [["create", "createExpense"], ["balance_normal", "balanceNormal"], ["balance_heavy", "balanceHeavy"]]
      .filter(([name]) => ACTIVE.includes(name))
      .map(([name, fn], i) => [name, closed(fn, i)]));
}

// 每個情境 / 請求種類各自一組 threshold，k6 才會在 summary 裡分開列出（門檻值只是寬鬆的保險）
const tagged = {};
for (const s of ACTIVE) {
  tagged[`http_req_duration{scenario:${s}}`] = ["p(99)<5000"];
  tagged[`http_reqs{scenario:${s}}`] = ["count>0"];
}
if (ACTIVE.includes("create")) {
  tagged["http_req_duration{name:create}"] = ["p(99)<5000"];
  tagged["http_reqs{name:create}"] = ["count>0"];
  tagged["http_req_duration{name:replay}"] = ["p(99)<5000"];
  tagged["http_reqs{name:replay}"] = ["count>=0"];
}

export const options = {
  scenarios: scenarios(),
  thresholds: { http_req_failed: ["rate<0.01"], checks: ["rate>0.99"], ...tagged },
  summaryTrendStats: ["avg", "min", "med", "p(90)", "p(95)", "p(99)", "max"],
  discardResponseBodies: false,
};

const pick = a => a[Math.floor(Math.random() * a.length)];

function uuid() {
  if (globalThis.crypto && crypto.randomUUID) return crypto.randomUUID();
  return "xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx".replace(/[xy]/g, c => {
    const r = (Math.random() * 16) | 0;
    return (c === "x" ? r : (r & 0x3) | 0x8).toString(16);
  });
}

let lastBody = null; // 每個 VU 記住上一筆，用來偶爾重送（測冪等重播路徑）

export function createExpense() {
  // 5% 的請求重送上一筆（同 opId 同內容），應該回 201 + Idempotent-Replayed
  if (lastBody && Math.random() < 0.05) {
    const r = post(lastBody.groupId, lastBody.body, "replay");
    check(r, {
      "replay 201": x => x.status === 201,
      "replay header": x => x.headers["Idempotent-Replayed"] === "true",
    });
    return;
  }
  const g = pick(groups);
  const participants = g.members.filter(() => Math.random() < 0.7);
  if (participants.length === 0) participants.push(pick(g.members));
  const body = JSON.stringify({
    opId: uuid(),
    payerId: pick(g.members),
    amount: 50 + Math.floor(Math.random() * 19951),
    participantIds: participants,
    occurredTz: "Asia/Taipei",
  });
  const r = post(g.id, body, "create");
  check(r, { "create 201": x => x.status === 201 });
  lastBody = { groupId: g.id, body };
}

function post(groupId, body, name) {
  return http.post(`${BASE_URL}/groups/${groupId}/expenses`, body, {
    headers: { "Content-Type": "application/json", Cookie: cookie },
    tags: { name },
  });
}

function balance(g, name) {
  const r = http.get(`${BASE_URL}/groups/${g.id}/balances`, { headers: { Cookie: cookie }, tags: { name } });
  check(r, {
    "balance 200": x => x.status === 200,
    "net sum 0": x => x.status === 200 && x.json("members").reduce((a, m) => a + m.net, 0) === 0,
  });
}

export function balanceNormal() { balance(pick(normal), "balance_normal"); }
export function balanceHeavy() { balance(pick(heavy), "balance_heavy"); }

export function handleSummary(data) {
  const out = __ENV.OUT || `/results/${MODE}.json`;
  const m = data.metrics;
  const row = key => {
    const d = m[`http_req_duration{${key}}`], c = m[`http_reqs{${key}}`];
    if (!d || !c) return null;
    const v = d.values;
    return {
      requests: c.values.count, rps: +c.values.rate.toFixed(1),
      p50: +v.med.toFixed(2), p95: +v["p(95)"].toFixed(2), p99: +v["p(99)"].toFixed(2), max: +v.max.toFixed(2),
    };
  };
  const report = {
    mode: MODE, baseUrl: BASE_URL,
    failedRate: m.http_req_failed.values.rate, checksRate: m.checks.values.rate,
    // create 只算新的 opId；重送另外列在 replay
    create: row("name:create"), replay: row("name:replay"),
    balance_normal: row("scenario:balance_normal"), balance_heavy: row("scenario:balance_heavy"),
  };
  // capacity 模式各情境是依序跑的，rate 是除以整段測試時間；改用情境自己的時間算吞吐量
  if (MODE === "capacity") {
    const secs = parseInt(__ENV.DURATION || "30s", 10);
    for (const k of ["create", "replay", "balance_normal", "balance_heavy"])
      if (report[k]) report[k].rps = +(report[k].requests / secs).toFixed(1);
  }
  const text = [`MODE=${MODE}  failed=${(report.failedRate * 100).toFixed(3)}%  checks=${(report.checksRate * 100).toFixed(3)}%`]
    .concat(["create", "replay", "balance_normal", "balance_heavy"].filter(k => report[k]).map(k => {
      const r = report[k];
      return `${k.padEnd(15)} n=${String(r.requests).padStart(7)}  rps=${String(r.rps ?? "-").padStart(7)}  p50=${r.p50}ms  p95=${r.p95}ms  p99=${r.p99}ms  max=${r.max}ms`;
    })).join("\n");
  return { [out]: JSON.stringify(report, null, 2), stdout: text + "\n" };
}
