// 假資料版 API。
// 函式名稱、參數、回傳格式都對齊後端（GroupResponse / ExpenseResponse / GroupBalanceResponse），
// 之後接真正的 API 時，只要把這個檔案換成 fetch 版本，畫面程式不用改。
//
// 和後端不同的地方（接 API 前要補）：
//   * listGroups()：後端還沒有 GET /groups
//   * listExpenses()：後端還沒有 GET /groups/{id}/expenses
//   * expense.description：後端的費用還沒有「說明」欄位
// 資料只存在記憶體，重新整理頁面就回到初始假資料。

const uuid = () => crypto.randomUUID();
const clone = (v) => structuredClone(v);
const respond = (v) => new Promise((resolve) => setTimeout(() => resolve(clone(v)), 80));

export class ApiError extends Error {
  constructor(status, title, errors = {}) {
    super(title);
    this.status = status;
    this.errors = errors;
  }
}

// ---- 分攤規則：和後端 EvenSplit 一致 ----
// 平均分攤；除不盡的餘數全部給付款人（有參與時），否則給 member_id 最小的參與者。
export function evenSplit(amount, participantIds, payerId) {
  const ordered = [...participantIds].sort();
  const n = ordered.length;
  const base = Math.floor(amount / n);
  const remainder = amount % n;
  const remainderTo = ordered.includes(payerId) ? payerId : ordered[0];
  return ordered.map((id) => ({ memberId: id, share: id === remainderTo ? base + remainder : base }));
}

// ---- 結算規則：和後端 SettleUp 一致 ----
function settleUp(balances) {
  const byAmountThenId = (a, b) => b.remaining - a.remaining || a.memberId.localeCompare(b.memberId);
  const debtors = balances.filter((b) => b.net < 0).map((b) => ({ memberId: b.memberId, remaining: -b.net })).sort(byAmountThenId);
  const creditors = balances.filter((b) => b.net > 0).map((b) => ({ memberId: b.memberId, remaining: b.net })).sort(byAmountThenId);
  const transfers = [];
  let i = 0, j = 0;
  while (i < debtors.length && j < creditors.length) {
    const amount = Math.min(debtors[i].remaining, creditors[j].remaining);
    transfers.push({ from: debtors[i].memberId, to: creditors[j].memberId, amount });
    debtors[i].remaining -= amount;
    creditors[j].remaining -= amount;
    if (debtors[i].remaining === 0) i++;
    if (creditors[j].remaining === 0) j++;
  }
  return transfers;
}

// ---- 初始假資料 ----
const db = { groups: [], expenses: [], ops: new Map() };

function seedGroup(name, currency, memberNames, createdAt, expenses) {
  const group = {
    id: uuid(),
    name,
    currency,
    createdAt,
    members: memberNames.map((displayName) => ({ id: uuid(), displayName })),
  };
  db.groups.push(group);
  const idOf = (displayName) => group.members.find((m) => m.displayName === displayName).id;
  for (const [occurredAt, description, payer, amount, participants] of expenses) {
    const participantIds = (participants ?? memberNames).map(idOf);
    insertExpense(group, { opId: uuid(), description, payerId: idOf(payer), amount, participantIds, occurredAt, occurredTz: 'Asia/Taipei' });
  }
}

function insertExpense(group, req) {
  const name = (id) => group.members.find((m) => m.id === id).displayName;
  const now = new Date().toISOString();
  const expense = {
    id: uuid(),
    groupId: group.id,
    opId: req.opId,
    description: req.description,
    payerId: req.payerId,
    amount: req.amount,
    currency: group.currency,
    version: 1,
    occurredAt: req.occurredAt ?? now,
    occurredTz: req.occurredTz ?? 'Asia/Taipei',
    receivedAt: now,
    splits: evenSplit(req.amount, req.participantIds, req.payerId).map((s) => ({ ...s, displayName: name(s.memberId) })),
  };
  db.expenses.push(expense);
  return expense;
}

seedGroup('沖繩五日遊', 'TWD', ['小明', '阿華', '佳佳', '小美'], '2026-11-02T10:00:00+08:00', [
  ['2026-11-20T09:30:00+08:00', '桃園→那霸 機票', '小明', 28400],
  ['2026-11-20T15:10:00+08:00', '租車 5 天', '阿華', 9800],
  ['2026-11-20T19:40:00+08:00', '燒肉晚餐', '佳佳', 4350],
  ['2026-11-21T11:00:00+08:00', '美麗海水族館門票', '小美', 2960],
  ['2026-11-21T20:15:00+08:00', '居酒屋', '小明', 3125, ['小明', '阿華', '佳佳']],
  ['2026-11-22T13:20:00+08:00', '國際通伴手禮', '佳佳', 1870, ['佳佳', '小美']],
  ['2026-11-23T08:30:00+08:00', '民宿 4 晚', '阿華', 16000],
]);

seedGroup('合租公寓 3F', 'TWD', ['志豪', '怡君', '冠宇'], '2026-09-01T09:00:00+08:00', [
  ['2026-10-05T21:00:00+08:00', '10 月房租', '志豪', 27000],
  ['2026-10-12T18:30:00+08:00', '電費（8–9 月）', '怡君', 2431],
  ['2026-10-30T22:10:00+08:00', '衛生紙、洗衣精', '冠宇', 689],
  ['2026-11-05T21:00:00+08:00', '11 月房租', '志豪', 27000],
  ['2026-11-18T19:45:00+08:00', '網路費', '怡君', 1199],
  ['2026-12-05T21:00:00+08:00', '12 月房租', '志豪', 27000],
  ['2026-12-08T20:00:00+08:00', '火鍋聚餐', '冠宇', 1530],
]);

seedGroup('週五羽球團', 'TWD', ['Kevin', 'Amy', '阿傑', 'Tina', '大雄', '小芳'], '2026-10-01T20:00:00+08:00', [
  ['2026-11-07T20:00:00+08:00', '場地費 11/7', 'Kevin', 1200],
  ['2026-11-14T20:00:00+08:00', '場地費 11/14', 'Amy', 1200, ['Kevin', 'Amy', '阿傑', 'Tina', '大雄']],
  ['2026-11-14T22:30:00+08:00', '羽球一打', '阿傑', 650],
  ['2026-11-21T20:00:00+08:00', '場地費 11/21', 'Tina', 1200],
  ['2026-12-05T22:40:00+08:00', '宵夜鹹酥雞', '大雄', 545, ['Kevin', '阿傑', '大雄', '小芳']],
]);

// ---- API ----

function findGroup(groupId) {
  const group = db.groups.find((g) => g.id === groupId);
  if (!group) throw new ApiError(404, '找不到群組');
  return group;
}

/** 後端尚無此 API（GET /groups） */
export async function listGroups() {
  return respond(db.groups.map((g) => ({ ...g, expenseCount: db.expenses.filter((e) => e.groupId === g.id).length })));
}

/** GET /groups/{id} */
export async function getGroup(groupId) {
  return respond(findGroup(groupId));
}

/** POST /groups */
export async function createGroup({ name, currency, members }) {
  name = name?.trim() ?? '';
  currency = (currency?.trim() || 'TWD').toUpperCase();
  members = (members ?? []).map((m) => m?.trim() ?? '');
  const errors = {};
  if (name.length === 0 || name.length > 100) errors.name = ['群組名稱必填，且不可超過 100 字'];
  if (!/^[A-Z]{3}$/.test(currency)) errors.currency = ['幣別須為 3 碼英文字母（ISO 4217），例如 TWD'];
  if (members.length === 0) errors.members = ['至少需要一位成員'];
  else if (members.some((m) => m.length === 0 || m.length > 50)) errors.members = ['成員名稱必填，且不可超過 50 字'];
  else if (new Set(members).size !== members.length) errors.members = ['同一群組內成員名稱不可重複'];
  if (Object.keys(errors).length) throw new ApiError(400, '輸入有誤', errors);

  const group = { id: uuid(), name, currency, createdAt: new Date().toISOString(), members: members.map((displayName) => ({ id: uuid(), displayName })) };
  db.groups.push(group);
  return respond(group);
}

/** 後端尚無此 API（GET /groups/{id}/expenses）。新到舊排序，不含已刪除的費用。 */
export async function listExpenses(groupId) {
  findGroup(groupId);
  return respond(
    db.expenses
      .filter((e) => e.groupId === groupId)
      .sort((a, b) => b.occurredAt.localeCompare(a.occurredAt)),
  );
}

/** POST /groups/{id}/expenses（description 欄位後端尚未支援） */
export async function createExpense(groupId, req) {
  const group = findGroup(groupId);
  const memberIds = new Set(group.members.map((m) => m.id));
  const participantIds = req.participantIds ?? [];
  const errors = {};
  if (!req.opId) errors.opId = ['opId 必填（由客戶端產生的 UUID）'];
  if (!Number.isInteger(req.amount) || req.amount <= 0) errors.amount = ['金額必須是正整數'];
  if (!memberIds.has(req.payerId)) errors.payerId = ['付款人不是這個群組的成員'];
  if (participantIds.length === 0) errors.participantIds = ['至少需要一位參與者'];
  else if (participantIds.some((p) => !memberIds.has(p))) errors.participantIds = ['有參與者不是這個群組的成員'];
  if (!req.description?.trim()) errors.description = ['請輸入說明'];
  if (Object.keys(errors).length) throw new ApiError(400, '輸入有誤', errors);

  // 冪等：同 opId 回第一次的結果（假資料版不比對內容）
  if (db.ops.has(req.opId)) return respond(db.ops.get(req.opId));
  const expense = insertExpense(group, { ...req, description: req.description.trim() });
  db.ops.set(req.opId, expense);
  return respond(expense);
}

/** GET /groups/{id}/balances */
export async function getBalances(groupId) {
  const group = findGroup(groupId);
  const live = db.expenses.filter((e) => e.groupId === groupId);
  const members = group.members.map((m) => {
    const paid = live.filter((e) => e.payerId === m.id).reduce((s, e) => s + e.amount, 0);
    const owed = live.flatMap((e) => e.splits).filter((s) => s.memberId === m.id).reduce((s, x) => s + x.share, 0);
    return { memberId: m.id, displayName: m.displayName, paid, owed, net: paid - owed };
  });
  const name = (id) => group.members.find((m) => m.id === id).displayName;
  const settlements = settleUp(members).map((t) => ({
    fromMemberId: t.from, fromDisplayName: name(t.from),
    toMemberId: t.to, toDisplayName: name(t.to),
    amount: t.amount,
  }));
  return respond({
    groupId,
    currency: group.currency,
    expenseCount: live.length,
    totalAmount: live.reduce((s, e) => s + e.amount, 0),
    members,
    settlements,
  });
}
