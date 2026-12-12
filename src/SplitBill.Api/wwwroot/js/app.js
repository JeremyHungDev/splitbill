import * as api from './mock-api.js';

// ---------- 小工具 ----------

const $ = (sel, root = document) => root.querySelector(sel);
const esc = (s) => String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);

const CURRENCY_SYMBOL = { TWD: 'NT$', JPY: '¥', USD: 'US$', EUR: '€', HKD: 'HK$', KRW: '₩' };
const money = (amount, currency) => `${CURRENCY_SYMBOL[currency] ?? currency + ' '}${amount.toLocaleString('zh-TW')}`;

const browserTz = Intl.DateTimeFormat().resolvedOptions().timeZone || 'Asia/Taipei';

function dateParts(iso, timeZone) {
  const parts = new Intl.DateTimeFormat('zh-TW', { timeZone, year: 'numeric', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
    .formatToParts(new Date(iso));
  const get = (t) => parts.find((p) => p.type === t)?.value;
  return { year: get('year'), month: get('month'), day: get('day'), time: `${get('hour')}:${get('minute')}` };
}

function todayIn(timeZone) {
  // en-CA 會輸出 YYYY-MM-DD，剛好是 <input type="date"> 要的格式
  return new Intl.DateTimeFormat('en-CA', { timeZone }).format(new Date());
}

// Solarized 的 8 個強調色
const AVATAR_COLORS = ['#b58900', '#cb4b16', '#dc322f', '#d33682', '#6c71c4', '#268bd2', '#2aa198', '#859900'];
function avatar(name, size = 'md') {
  let h = 0;
  for (const ch of name) h = (h * 31 + ch.codePointAt(0)) >>> 0;
  const initial = [...name][0].toUpperCase();
  return `<span class="avatar avatar-${size}" style="--c:${AVATAR_COLORS[h % AVATAR_COLORS.length]}" aria-hidden="true">${esc(initial)}</span>`;
}

const ICON_RECEIPT = '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M6 3h12v18l-2-1.3L14 21l-2-1.3L10 21l-2-1.3L6 21z" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round"/><path d="M9 8h6M9 12h6M9 16h3" stroke="currentColor" stroke-width="1.7" stroke-linecap="round"/></svg>';

function balanceLabel(net, currency) {
  if (net > 0) return `<span class="pos">應收 ${money(net, currency)}</span>`;
  if (net < 0) return `<span class="neg">應付 ${money(-net, currency)}</span>`;
  return '<span class="muted">已結清</span>';
}

// ---------- 路由 ----------
// #/                    總覽
// #/groups/{id}         群組：費用列表
// #/groups/{id}/settle  群組：結算

let groupsCache = [];

async function route() {
  const hash = location.hash || '#/';
  const m = hash.match(/^#\/groups\/([\w-]+)(\/settle)?$/);
  groupsCache = await api.listGroups();
  renderSidebar(m?.[1]);
  try {
    if (m && m[2]) await renderSettle(m[1]);
    else if (m) await renderGroup(m[1]);
    else await renderDashboard();
  } catch (err) {
    if (err instanceof api.ApiError && err.status === 404) {
      $('#main').innerHTML = `<div class="empty"><h2>找不到這個群組</h2><p><a href="#/">回到總覽</a></p></div>`;
      $('#aside').innerHTML = '';
    } else {
      throw err;
    }
  }
}

window.addEventListener('hashchange', route);

// ---------- 側邊欄 ----------

function renderSidebar(activeGroupId) {
  $('#sidebar').innerHTML = `
    <a class="nav-item ${activeGroupId ? '' : 'active'}" href="#/">
      <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 11.5 12 5l8 6.5V20h-5.5v-5h-5v5H4z" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linejoin="round"/></svg>
      總覽
    </a>
    <div class="nav-heading">
      <span>群組</span>
      <button class="link-btn" data-action="new-group">＋ 新增</button>
    </div>
    ${groupsCache.map((g) => `
      <a class="nav-item ${g.id === activeGroupId ? 'active' : ''}" href="#/groups/${g.id}">
        <span class="nav-tag" aria-hidden="true">#</span>${esc(g.name)}
      </a>`).join('')}
  `;
}

// ---------- 總覽 ----------

async function renderDashboard() {
  document.title = 'SplitBill 分帳';
  const balances = await Promise.all(groupsCache.map((g) => api.getBalances(g.id)));
  const open = balances.reduce((s, b) => s + b.settlements.length, 0);

  $('#main').innerHTML = `
    <div class="page-head">
      <h1>總覽</h1>
      <div class="actions"><button class="btn btn-primary" data-action="new-group">建立群組</button></div>
    </div>
    <div class="summary">
      <div><span class="label">群組數</span><strong>${groupsCache.length}</strong></div>
      <div><span class="label">費用筆數</span><strong>${balances.reduce((s, b) => s + b.expenseCount, 0)}</strong></div>
      <div><span class="label">待結算轉帳</span><strong class="${open ? 'neg' : ''}">${open} 筆</strong></div>
    </div>
    <ul class="group-cards">
      ${groupsCache.map((g, i) => {
        const b = balances[i];
        return `
        <li>
          <a class="group-card" href="#/groups/${g.id}">
            <div class="group-card-head">
              <h2>${esc(g.name)}</h2>
              <span class="muted">${g.members.length} 位成員 · ${b.expenseCount} 筆</span>
            </div>
            <div class="avatars">${g.members.map((m) => avatar(m.displayName, 'sm')).join('')}</div>
            <div class="group-card-foot">
              <span>總支出 <strong>${money(b.totalAmount, b.currency)}</strong></span>
              ${b.settlements.length ? `<span class="neg">${b.settlements.length} 筆待結算</span>` : '<span class="pos">已結清</span>'}
            </div>
          </a>
        </li>`;
      }).join('')}
    </ul>
  `;
  $('#aside').innerHTML = `
    <section class="panel">
      <h3>這是畫面原型</h3>
      <p class="muted">資料是假的，只存在瀏覽器記憶體，重新整理就會回到初始狀態。分攤與結算的算法和後端一致。</p>
      <p class="muted">API 文件與測試：<a href="/scalar">/scalar</a></p>
    </section>
  `;
}

// ---------- 群組：費用列表 ----------

async function renderGroup(groupId, highlightId) {
  const [group, expenses, balances] = await Promise.all([api.getGroup(groupId), api.listExpenses(groupId), api.getBalances(groupId)]);
  document.title = `${group.name} · SplitBill`;

  // 依消費發生地的時區分月
  const months = new Map();
  for (const e of expenses) {
    const p = dateParts(e.occurredAt, e.occurredTz);
    const key = `${p.year} 年 ${p.month} 月`;
    if (!months.has(key)) months.set(key, []);
    months.get(key).push({ e, p });
  }

  $('#main').innerHTML = `
    ${groupHead(group, 'expenses')}
    ${expenses.length === 0 ? `
      <div class="empty">
        <h2>還沒有任何費用</h2>
        <p class="muted">按「新增費用」記下第一筆。</p>
      </div>` : ''}
    ${[...months].map(([month, items]) => `
      <h3 class="month">${month}</h3>
      <ul class="expenses">
        ${items.map(({ e, p }) => expenseRow(e, p, group, e.id === highlightId)).join('')}
      </ul>`).join('')}
  `;

  $('#aside').innerHTML = `
    <section class="panel">
      <h3>群組餘額</h3>
      <ul class="balances">
        ${balances.members.map((m) => `
          <li>
            ${avatar(m.displayName)}
            <div>
              <div class="name">${esc(m.displayName)}</div>
              <div class="small">${balanceLabel(m.net, balances.currency)}</div>
            </div>
          </li>`).join('')}
      </ul>
      <a class="btn btn-block btn-secondary" href="#/groups/${group.id}/settle">查看結算方式</a>
    </section>
    <section class="panel">
      <h3>統計</h3>
      <dl class="stats">
        <dt>總支出</dt><dd>${money(balances.totalAmount, balances.currency)}</dd>
        <dt>費用筆數</dt><dd>${balances.expenseCount}</dd>
        <dt>幣別</dt><dd>${esc(group.currency)}</dd>
      </dl>
    </section>
  `;

  if (highlightId) $(`[data-expense="${highlightId}"]`)?.scrollIntoView({ block: 'center', behavior: 'smooth' });
}

function groupHead(group, tab) {
  return `
    <div class="page-head">
      <div class="group-title">
        <span class="group-icon" aria-hidden="true">${esc([...group.name][0])}</span>
        <div>
          <h1>${esc(group.name)}</h1>
          <div class="muted small">${group.members.map((m) => esc(m.displayName)).join('、')}</div>
        </div>
      </div>
      <div class="actions">
        <button class="btn btn-orange" data-action="new-expense" data-group="${group.id}">新增費用</button>
        <a class="btn btn-primary" href="#/groups/${group.id}/settle">結算</a>
      </div>
    </div>
    <div class="tabs" role="tablist">
      <a role="tab" href="#/groups/${group.id}" aria-selected="${tab === 'expenses'}">費用</a>
      <a role="tab" href="#/groups/${group.id}/settle" aria-selected="${tab === 'settle'}">結算</a>
    </div>
  `;
}

function expenseRow(e, p, group, highlight) {
  const payer = group.members.find((m) => m.id === e.payerId).displayName;
  const n = e.splits.length;
  const base = Math.floor(e.amount / n);
  const hasRemainder = e.amount % n !== 0;
  return `
    <li class="${highlight ? 'flash' : ''}" data-expense="${e.id}">
      <details>
        <summary>
          <span class="date"><span>${p.month}月</span><strong>${p.day}</strong></span>
          <span class="exp-icon">${ICON_RECEIPT}</span>
          <span class="exp-main">
            <span class="exp-desc">${esc(e.description)}</span>
            <span class="muted small">${esc(payer)} 付了 ${money(e.amount, e.currency)}</span>
          </span>
          <span class="exp-side">
            <span class="muted small">${n} 人分攤</span>
            <span>每人 ${money(base, e.currency)}${hasRemainder ? '<sup title="除不盡的餘數由一人負擔">*</sup>' : ''}</span>
          </span>
        </summary>
        <div class="exp-detail">
          <ul>
            ${e.splits.map((s) => `
              <li>${avatar(s.displayName, 'sm')}<span>${esc(s.displayName)}</span><span class="amount">${money(s.share, e.currency)}</span></li>`).join('')}
          </ul>
          <p class="muted small">
            ${p.year}/${p.month}/${p.day} ${p.time}（${esc(e.occurredTz)}）·
            opId <code>${esc(e.opId.slice(0, 8))}…</code>
          </p>
        </div>
      </details>
    </li>`;
}

// ---------- 群組：結算 ----------

async function renderSettle(groupId) {
  const [group, balances] = await Promise.all([api.getGroup(groupId), api.getBalances(groupId)]);
  document.title = `結算 · ${group.name} · SplitBill`;
  const c = balances.currency;

  $('#main').innerHTML = `
    ${groupHead(group, 'settle')}
    ${balances.settlements.length === 0 ? `
      <div class="empty"><h2>大家都結清了</h2><p class="muted">沒有需要轉帳的款項。</p></div>` : `
      <p class="muted lead">照下面的轉帳付清，所有人的餘額就會歸零（最多 ${group.members.length - 1} 筆）。</p>
      <ul class="settlements">
        ${balances.settlements.map((s) => `
          <li>
            <span class="party">${avatar(s.fromDisplayName)}<span>${esc(s.fromDisplayName)}</span></span>
            <span class="arrow">
              <span class="amount">${money(s.amount, c)}</span>
              <svg viewBox="0 0 80 12" preserveAspectRatio="none" aria-hidden="true"><path d="M0 6h76m-6-5 6 5-6 5" fill="none" stroke="currentColor" stroke-width="1.6"/></svg>
              <span class="sr-only">付給</span>
            </span>
            <span class="party">${avatar(s.toDisplayName)}<span>${esc(s.toDisplayName)}</span></span>
            <button class="btn btn-ghost btn-sm" disabled title="後端尚未支援記錄還款">記錄還款</button>
          </li>`).join('')}
      </ul>`}
    <h3 class="month">每人明細</h3>
    <table class="table">
      <thead><tr><th>成員</th><th>付出</th><th>應分攤</th><th>淨額</th></tr></thead>
      <tbody>
        ${balances.members.map((m) => `
          <tr>
            <td><span class="cell-name">${avatar(m.displayName, 'sm')}${esc(m.displayName)}</span></td>
            <td>${money(m.paid, c)}</td>
            <td>${money(m.owed, c)}</td>
            <td>${balanceLabel(m.net, c)}</td>
          </tr>`).join('')}
      </tbody>
    </table>
  `;
  $('#aside').innerHTML = `
    <section class="panel">
      <h3>怎麼算的？</h3>
      <p class="muted small">每人淨額 = 付出 − 應分攤。欠最多的人先付給被欠最多的人，一方歸零就換下一位。</p>
      <p class="muted small">全群組淨額加總一定是 0；不是 0 代表資料有問題，後端會直接報錯。</p>
    </section>
  `;
}

// ---------- 對話框 ----------

const dialog = $('#dialog');

function openDialog(html, onSubmit, onInput) {
  dialog.innerHTML = html;
  const form = $('form', dialog);
  form.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    if (ev.submitter?.value === 'cancel') return dialog.close();
    clearErrors(form);
    const submit = $('[type=submit]:not([value=cancel])', form);
    submit.disabled = true;
    try {
      await onSubmit(form);
      dialog.close();
    } catch (err) {
      if (!(err instanceof api.ApiError)) throw err;
      showErrors(form, err);
    } finally {
      submit.disabled = false;
    }
  });
  if (onInput) {
    form.addEventListener('input', () => onInput(form));
    form.addEventListener('change', () => onInput(form));
    onInput(form);
  }
  dialog.showModal();
  $('input:not([type=hidden]), select', form)?.focus();
}

function clearErrors(form) {
  form.querySelectorAll('.field-error').forEach((el) => (el.textContent = ''));
  form.querySelectorAll('[aria-invalid]').forEach((el) => el.removeAttribute('aria-invalid'));
}

function showErrors(form, err) {
  const fields = Object.keys(err.errors);
  if (fields.length === 0) $('[data-error="_form"]', form).textContent = err.message;
  for (const f of fields) {
    const slot = $(`[data-error="${f}"]`, form) ?? $('[data-error="_form"]', form);
    slot.textContent = err.errors[f].join('；');
    $(`[name="${f}"]`, form)?.setAttribute('aria-invalid', 'true');
  }
}

// 建立群組

function openNewGroup() {
  const memberRow = (value = '') => `
    <div class="member-row">
      <input name="member" maxlength="50" placeholder="成員名稱" value="${esc(value)}" aria-label="成員名稱">
      <button type="button" class="icon-btn" data-action="remove-member" aria-label="移除這位成員">×</button>
    </div>`;

  openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>建立群組</h2><button type="submit" value="cancel" class="icon-btn" aria-label="關閉" formnovalidate>×</button></header>
      <label>群組名稱
        <input name="name" maxlength="100" placeholder="例如：沖繩五日遊" required>
        <span class="field-error" data-error="name"></span>
      </label>
      <label>幣別
        <select name="currency">
          ${['TWD', 'JPY', 'USD', 'EUR', 'HKD', 'KRW'].map((c) => `<option>${c}</option>`).join('')}
        </select>
        <span class="field-error" data-error="currency"></span>
      </label>
      <fieldset>
        <legend>成員</legend>
        <div class="members" id="member-list">${memberRow()}${memberRow()}${memberRow()}</div>
        <button type="button" class="link-btn" data-action="add-member">＋ 再加一位</button>
        <span class="field-error" data-error="members"></span>
      </fieldset>
      <p class="field-error" data-error="_form"></p>
      <footer class="dialog-foot">
        <button type="submit" value="cancel" class="btn btn-ghost" formnovalidate>取消</button>
        <button type="submit" class="btn btn-primary">建立</button>
      </footer>
    </form>`,
    async (form) => {
      const data = new FormData(form);
      const members = data.getAll('member').map(String).filter((m) => m.trim() !== '');
      const group = await api.createGroup({ name: data.get('name'), currency: data.get('currency'), members });
      location.hash = `#/groups/${group.id}`;
    });

  dialog.onclick = (ev) => {
    const action = ev.target.closest('[data-action]')?.dataset.action;
    if (action === 'add-member') {
      $('#member-list', dialog).insertAdjacentHTML('beforeend', memberRow());
      $('#member-list .member-row:last-child input', dialog).focus();
    } else if (action === 'remove-member') {
      const rows = dialog.querySelectorAll('.member-row');
      if (rows.length > 1) ev.target.closest('.member-row').remove();
    }
  };
}

// 新增費用

async function openNewExpense(groupId) {
  const group = await api.getGroup(groupId);
  // opId 在打開表單時就產生：同一張表單重送（例如網路斷線後再按一次）會帶同一個 opId，後端只記一次
  const opId = crypto.randomUUID();
  const symbol = CURRENCY_SYMBOL[group.currency] ?? group.currency;

  openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>新增費用 <span class="muted small">· ${esc(group.name)}</span></h2><button type="submit" value="cancel" class="icon-btn" aria-label="關閉" formnovalidate>×</button></header>
      <div class="expense-hero">
        <span class="exp-icon big">${ICON_RECEIPT}</span>
        <div class="hero-fields">
          <input name="description" maxlength="100" placeholder="說明，例如：晚餐" aria-label="說明" required>
          <span class="field-error" data-error="description"></span>
          <div class="money-input"><span>${esc(symbol)}</span><input name="amount" inputmode="numeric" pattern="[0-9]*" placeholder="0" aria-label="金額" required></div>
          <span class="field-error" data-error="amount"></span>
        </div>
      </div>
      <div class="row">
        <label>付款人
          <select name="payerId">${group.members.map((m) => `<option value="${m.id}">${esc(m.displayName)}</option>`).join('')}</select>
          <span class="field-error" data-error="payerId"></span>
        </label>
        <label>日期
          <input type="date" name="date" value="${todayIn(browserTz)}" max="${todayIn(browserTz)}">
        </label>
      </div>
      <fieldset>
        <legend>平均分攤給 <button type="button" class="link-btn" data-action="toggle-all">全選 / 全不選</button></legend>
        <div class="participants">
          ${group.members.map((m) => `
            <label class="check"><input type="checkbox" name="participantIds" value="${m.id}" checked>${avatar(m.displayName, 'sm')}<span>${esc(m.displayName)}</span><span class="share" data-share="${m.id}"></span></label>`).join('')}
        </div>
        <span class="field-error" data-error="participantIds"></span>
      </fieldset>
      <p class="split-note muted small" id="split-note"></p>
      <p class="field-error" data-error="_form"></p>
      <footer class="dialog-foot">
        <span class="muted small">時區 ${esc(browserTz)}</span>
        <button type="submit" value="cancel" class="btn btn-ghost" formnovalidate>取消</button>
        <button type="submit" class="btn btn-orange">儲存</button>
      </footer>
    </form>`,
    async (form) => {
      const data = new FormData(form);
      const date = String(data.get('date'));
      const expense = await api.createExpense(groupId, {
        opId,
        description: String(data.get('description')),
        amount: Number(String(data.get('amount')).replace(/,/g, '')),
        payerId: String(data.get('payerId')),
        participantIds: data.getAll('participantIds').map(String),
        // 今天就用現在時間；選了過去的日期就記那天中午（瀏覽器時區）
        occurredAt: date === todayIn(browserTz) ? new Date().toISOString() : new Date(`${date}T12:00:00`).toISOString(),
        occurredTz: browserTz,
      });
      location.hash = `#/groups/${groupId}`;
      await renderGroup(groupId, expense.id);
    },
    (form) => updateSplitPreview(form, group));

  dialog.onclick = (ev) => {
    if (ev.target.closest('[data-action="toggle-all"]')) {
      const boxes = [...dialog.querySelectorAll('[name=participantIds]')];
      const allOn = boxes.every((b) => b.checked);
      boxes.forEach((b) => (b.checked = !allOn));
      updateSplitPreview($('form', dialog), group);
    }
  };
}

function updateSplitPreview(form, group) {
  const data = new FormData(form);
  const amount = Number(String(data.get('amount') ?? '').replace(/,/g, ''));
  const payerId = String(data.get('payerId'));
  const ids = data.getAll('participantIds').map(String);
  form.querySelectorAll('[data-share]').forEach((el) => (el.textContent = ''));
  const note = $('#split-note', form);

  if (!Number.isInteger(amount) || amount <= 0 || ids.length === 0) {
    note.textContent = ids.length === 0 ? '至少要選一位參與者。' : '輸入金額後會顯示每人分攤。';
    return;
  }
  const shares = api.evenSplit(amount, ids, payerId);
  for (const s of shares) $(`[data-share="${s.memberId}"]`, form).textContent = money(s.share, group.currency);
  const remainder = amount % ids.length;
  if (remainder === 0) {
    note.textContent = `${ids.length} 人平分，每人 ${money(amount / ids.length, group.currency)}。`;
  } else {
    const who = shares.find((s) => s.share !== Math.floor(amount / ids.length)).memberId;
    const name = group.members.find((m) => m.id === who).displayName;
    note.textContent = `除不盡，餘數 ${money(remainder, group.currency)} 由 ${name} 負擔（${ids.includes(payerId) ? '付款人有參與，餘數給付款人' : '付款人沒參與，給 ID 最小的參與者'}）。`;
  }
}

// ---------- 全域按鈕 ----------

document.addEventListener('click', (ev) => {
  const btn = ev.target.closest('[data-action]');
  if (!btn || dialog.contains(btn)) return;
  if (btn.dataset.action === 'new-group') openNewGroup();
  if (btn.dataset.action === 'new-expense') openNewExpense(btn.dataset.group);
});

dialog.addEventListener('close', () => (dialog.onclick = null));

route();
