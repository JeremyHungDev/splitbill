// 呼叫後端 API。失敗一律丟 ApiError：
//   status = HTTP 狀態碼；0 = 連不到伺服器或沒收到回應
//   errors = 欄位名稱 → 訊息陣列（後端的 ValidationProblem）

export class ApiError extends Error {
  constructor(status, title, errors = {}) {
    super(title);
    this.status = status;
    this.errors = errors;
  }
}

async function request(path, options = {}) {
  let res, body;
  try {
    res = await fetch(path, { ...options, headers: { Accept: 'application/json', ...options.headers } });
    body = res.headers.get('content-type')?.includes('json') ? await res.json() : null;
  } catch {
    throw new ApiError(0, '連不到伺服器');
  }
  if (!res.ok) throw new ApiError(res.status, body?.title || `伺服器回應錯誤（HTTP ${res.status}）`, body?.errors);
  return { body, replayed: res.headers.get('Idempotent-Replayed') === 'true' };
}

const get = async (path) => (await request(path)).body;
const postJson = (path, data) => request(path, { method: 'POST', body: JSON.stringify(data), headers: { 'Content-Type': 'application/json' } });

/** { signedIn, displayName } */
export const getMe = () => get('/me');

/** 自己的一次性登入連結，{ token, expiresAt, url, qrSvg }；沒設定對外網址時 url 和 qrSvg 是 null */
export const createLoginLink = async () => (await request('/me/login-links', { method: 'POST' })).body;
export const login = (token) => postJson('/login', { token });

/** 邀請連結的內容（還沒加入也能看），{ groupId, groupName, myStatus, members } */
export const getInvite = (token) => get(`/invites/${token}`);
/** who：{ memberId } 選現有的名字，或 { displayName } 新成員 */
export const acceptInvite = async (token, who) => (await postJson(`/invites/${token}/accept`, who)).body;

export const getInviteLink = (groupId) => get(`/groups/${groupId}/invite`);
export const resetInviteLink = async (groupId) => (await request(`/groups/${groupId}/invite/reset`, { method: 'POST' })).body;
/** 解除「這個名字是誰」，本人可以用邀請連結重新選 */
export const releaseMember = (groupId, memberId) => request(`/groups/${groupId}/members/${memberId}/release`, { method: 'POST' });

/** 自己參加的群組，新建的在前（不含成員，只有 memberCount / expenseCount） */
export const listGroups = ({ q = '', limit = 50 } = {}) => get(`/groups?${new URLSearchParams({ limit, ...(q ? { q } : {}) })}`);

export const getGroup = (groupId) => get(`/groups/${groupId}`);

export const createGroup = async (group) => (await postJson('/groups', group)).body;

export const addMember = async (groupId, displayName) => (await postJson(`/groups/${groupId}/members`, { displayName })).body;

/** 只有架站的人可以（group.canDelete）；confirm 要是「刪除群組」 */
export const deleteGroup = (groupId, confirm) => postJson(`/groups/${groupId}/delete`, { confirm });

/** 離開群組；還沒結清時丟 ApiError(409) */
export const leaveGroup = async (groupId, memberId) => (await request(`/groups/${groupId}/members/${memberId}/leave`, { method: 'POST' })).body;

export const rejoinGroup = async (groupId, memberId) => (await request(`/groups/${groupId}/members/${memberId}/rejoin`, { method: 'POST' })).body;

/** 費用列表，新到舊。下一頁：before 帶上一頁最後一筆的 id。on：只要某個月（2026-12）或某一天（2026-12-25） */
export const listExpenses = (groupId, { before, on, limit = 50 } = {}) =>
  get(`/groups/${groupId}/expenses?${new URLSearchParams({ limit, ...(before ? { before } : {}), ...(on ? { on } : {}) })}`);

/** 有費用的日期，新到舊：[{ date: '2026-12-25', count }] */
export const listExpenseDates = (groupId) => get(`/groups/${groupId}/expenses/dates`);

/** 回傳 { expense, replayed }；replayed = 這個 opId 之前就記過了，這是第一次的結果 */
export async function createExpense(groupId, expense) {
  const { body, replayed } = await postJson(`/groups/${groupId}/expenses`, expense);
  return { expense: body, replayed };
}

// 修改、刪除、復原：version 是畫面上看到的版本；別人剛改過時丟 ApiError(409)。都回傳改完的那一筆
const change = async (path, data, method = 'POST') =>
  (await request(path, { method, body: JSON.stringify(data), headers: { 'Content-Type': 'application/json' } })).body;
export const updateExpense = (groupId, id, expense) => change(`/groups/${groupId}/expenses/${id}`, expense, 'PUT');
export const deleteExpense = (groupId, id, opId, version) => change(`/groups/${groupId}/expenses/${id}/delete`, { opId, version });
export const restoreExpense = (groupId, id, opId, version) => change(`/groups/${groupId}/expenses/${id}/restore`, { opId, version });
export const updateRepayment = (groupId, id, repayment) => change(`/groups/${groupId}/repayments/${id}`, repayment, 'PUT');
export const deleteRepayment = (groupId, id, opId, version) => change(`/groups/${groupId}/repayments/${id}/delete`, { opId, version });
export const restoreRepayment = (groupId, id, opId, version) => change(`/groups/${groupId}/repayments/${id}/restore`, { opId, version });

// 待確認（手機送進來的付款）和手機金鑰，都只看得到自己的
export const listInbox = () => get('/me/inbox');
const act = async (path, method) => { await request(path, { method }); };
export const skipInboxItem = (id) => act(`/me/inbox/${id}/skip`, 'POST');
export const reopenInboxItem = (id) => act(`/me/inbox/${id}/reopen`, 'POST');
export const listPhoneKeys = () => get('/me/phone-keys');
/** 回傳 { id, name, token }；token 只有這一次拿得到 */
export const createPhoneKey = async (name) => (await postJson('/me/phone-keys', { name })).body;
export const renamePhoneKey = (id, name) => change(`/me/phone-keys/${id}`, { name }, 'PUT');
export const deletePhoneKey = (id) => act(`/me/phone-keys/${id}`, 'DELETE');

/** 還款紀錄，新到舊 */
export const listRepayments = (groupId, { limit = 50 } = {}) => get(`/groups/${groupId}/repayments?${new URLSearchParams({ limit })}`);

export const createRepayment = async (groupId, repayment) => (await postJson(`/groups/${groupId}/repayments`, repayment)).body;

/** 操作紀錄，新到舊。下一頁：before 帶目前最後一筆的 opId */
export const listActivity = (groupId, { before, limit = 50 } = {}) =>
  get(`/groups/${groupId}/activity?${new URLSearchParams({ limit, ...(before ? { before } : {}) })}`);

export const getBalances = (groupId) => get(`/groups/${groupId}/balances`);

/** 這個幣別換成結算幣別的匯率，{ rate, source: 'group' | 'market', date }。date：消費日期，空白 = 最新的。查不到丟 ApiError(503) */
export const getRate = (groupId, currency, date) => get(`/groups/${groupId}/rates/${currency}${date ? `?${new URLSearchParams({ date })}` : ''}`);
/** 訂群組的匯率並重算這個幣別的費用；rate = null：不再用自己訂的（已經記的不變） */
export const setRate = (groupId, currency, opId, rate) => change(`/groups/${groupId}/rates/${currency}`, { opId, rate }, 'PUT');

/** 上傳收據照片，伺服器會讀 QR Code。同一張照片重傳不會存成兩份 */
export async function uploadReceipt(groupId, file) {
  const form = new FormData();
  form.append('photo', file);   // 不要自己設 Content-Type：瀏覽器要帶 multipart 的 boundary
  return (await request(`/groups/${groupId}/receipts`, { method: 'POST', body: form })).body;
}

/** 用電腦上的 Ollama 讀照片上印的店名、時間（第一次要載入模型，30 秒到兩分鐘；之後一張發票約 5–10 秒） */
export const readReceiptText = async (groupId, receiptId) =>
  (await request(`/groups/${groupId}/receipts/${receiptId}/read-text`, { method: 'POST' })).body;
