import * as api from './api.js';
import { icon } from './icons.js';
import { $, esc, money, paidText, currencyName, currencyOptions, rateText, tzName, toLocalTime, avatar, activeMembers, dialog, openDialog, ICON_RECEIPT } from './ui.js';
import { openExpenseDialog } from './expense-dialog.js';
import { openRepayDialog } from './repay-dialog.js';
import { openRateDialog } from './rate-dialog.js';
import { sendOnce } from './send-once.js';
import { showNotice, showUndo } from './toast.js';
import { inboxHtml, inboxLabel, openGroupPicker, openPhoneDialog } from './inbox.js';
import { renderJoin, renderLogin, renderSignedOut, openLoginLinkDialog, inviteUrl, linkField, bindLinkField } from './identity.js';

const SIDEBAR_GROUPS = 20;
const DASHBOARD_GROUPS = 12;
const EXPENSES_PER_PAGE = 50;
const REPAYMENTS_SHOWN = 200;
const ACTIVITY_PER_PAGE = 50;

function dateParts(iso, timeZone) {
  const parts = new Intl.DateTimeFormat('zh-TW', { timeZone, year: 'numeric', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
    .formatToParts(new Date(iso));
  const get = (t) => parts.find((p) => p.type === t)?.value;
  return { year: get('year'), month: get('month'), day: get('day'), time: `${get('hour')}:${get('minute')}` };
}

// 2026-12-25，篩選用
const dateKey = (p) => `${p.year}-${p.month.padStart(2, '0')}-${p.day.padStart(2, '0')}`;

// 這筆紀錄之後大家結清過了：變灰
const isSettled = (recordedAt, { settledThrough }) => settledThrough !== null && Date.parse(recordedAt) <= Date.parse(settledThrough);

// 已結清的先鎖住，免得誤按讓帳又不平；按鎖頭才出現修改和刪除，重畫後會再鎖上
const unlockButton = (label, className) =>
  `<button type="button" class="icon-btn ${className}" data-unlock data-tip="已結清，按一下才能修改" aria-label="已結清，解鎖 ${esc(label)}">${icon('lock')}</button>`;

document.addEventListener('click', (ev) => {
  const lock = ev.target.closest('[data-unlock]');
  if (!lock) return;
  const actions = lock.closest('.row-actions');
  lock.remove();
  actions.classList.remove('is-locked');
  $('[data-edit]', actions).focus();   // 鎖頭不見了，鍵盤操作才接得下去
});

// 連點只算第一下：解鎖後垃圾桶就在鎖頭的位置，刪掉一筆後下一筆會移上來，第二下會按到別的按鈕
const ROW_ACTIONS = '[data-unlock], [data-edit], [data-delete], [data-restore], [data-confirm-delete]';
const DOUBLE_CLICK_MS = 500;
let lastRowAction = -Infinity;
document.addEventListener('click', (ev) => {
  if (!ev.target.closest(ROW_ACTIONS)) return;
  const tooFast = ev.timeStamp - lastRowAction < DOUBLE_CLICK_MS;
  lastRowAction = ev.timeStamp;
  if (!tooFast) return;
  ev.preventDefault();
  ev.stopPropagation();
}, true);

// ---------- 紀錄的月、日篩選 ----------

// 選了什麼：'' 全部、'2026-12' 某個月、'2026-12-25' 某一天。同一份清單重畫（例如改了一筆）時保留，換到別的清單就重來
let recordFilter = { list: '', on: '' };

/** 目前的篩選；那一天的紀錄都不在了就退回那個月，再退回全部。dates 新到舊 */
function currentFilter(list, dates) {
  if (recordFilter.list !== list) return '';
  return [recordFilter.on, recordFilter.on.slice(0, 7)].find((on) => dates.some((d) => d.startsWith(on))) ?? '';
}

/** 只列有紀錄的月份和日期；先選月份才能選日期 */
function showFilter(box, list, dates, on, onChange) {
  recordFilter = { list, on };
  box.hidden = dates.length === 0;
  const month = on.slice(0, 7);
  const option = (value, text, selected) => `<option value="${value}" ${value === selected ? 'selected' : ''}>${text}</option>`;
  const months = [...new Set(dates.map((d) => d.slice(0, 7)))];
  const days = [...new Set(dates.filter((d) => d.startsWith(month)))];
  box.innerHTML = `
    <select aria-label="月份">${option('', '全部月份', month)}${months.map((m) => option(m, `${m.slice(0, 4)} 年 ${Number(m.slice(5))} 月`, month)).join('')}</select>
    ${month ? `<select aria-label="日期">${option(month, '全部日期', on)}${days.map((d) => option(d, `${Number(d.slice(8))} 日`, on)).join('')}</select>` : ''}`;
  for (const select of box.children) {
    select.addEventListener('change', () => {
      const label = select.getAttribute('aria-label');
      showFilter(box, list, dates, select.value, onChange);
      $(`[aria-label="${label}"]`, box).focus();   // 選單重畫了，鍵盤操作才接得下去
      onChange(select.value);
    });
  }
}

function balanceLabel(net, currency) {
  if (net > 0) return `<span class="pos">應收 ${money(net, currency)}</span>`;
  if (net < 0) return `<span class="neg">應付 ${money(-net, currency)}</span>`;
  return '<span class="muted">已結清</span>';
}

// ---------- 路由 ----------
// #/                    總覽
// #/groups/{id}         群組：費用列表
// #/groups/{id}/settle  群組：結算
// #/groups/{id}/members 群組：成員
// #/groups/{id}/activity 群組：操作紀錄
// #/join/{token}        邀請連結
// #/login/{token}       登入連結（換裝置）

// 每次換頁加一。資料回來時如果已經換到別頁，就不要再畫（不然慢的回應會蓋掉新的畫面）
let visit = 0;
let openGroup = null;      // 目前畫面上的群組
let justRecorded = null;   // 剛記好或改好的費用：列表畫好後捲到那一筆並閃一下

async function route() {
  const current = ++visit;
  const isCurrent = () => current === visit;
  const link = location.hash.match(/^#\/(join|login)\/([\w-]+)$/);
  const m = (location.hash || '#/').match(/^#\/groups\/([\w-]+)(\/settle|\/members|\/activity)?$/);
  try {
    if (link) return await (link[1] === 'join' ? renderJoin : renderLogin)(link[2], isCurrent, route);
    const [groups, group, items] = await Promise.all([api.listGroups({ limit: SIDEBAR_GROUPS }), m && api.getGroup(m[1]), api.listInbox()]);
    if (!isCurrent()) return;
    openGroup = group;
    renderSidebar(groups, group);
    showInbox(items);
    if (!group) renderDashboard();
    else if (m[2] === '/settle') await renderSettle(group, isCurrent);
    else if (m[2] === '/members') await renderMembers(group, isCurrent);
    else if (m[2] === '/activity') await renderActivity(group, isCurrent);
    else await renderGroup(group, isCurrent);
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;
    if (!isCurrent()) return;
    if (err.status === 401) return renderSignedOut();
    $('#aside').innerHTML = '';
    $('#main').innerHTML = err.status === 404
      ? '<div class="empty"><h2>找不到這個群組</h2><p class="muted">群組不存在，或你不是它的成員。</p><p><a href="#/">回到總覽</a></p></div>'
      : `<div class="empty"><h2>載入失敗</h2><p class="muted">${esc(err.message)}</p><button class="btn btn-secondary btn-icon" data-action="reload" data-tip="重新載入" aria-label="重新載入">${icon('retry')}</button></div>`;
  }
}

window.addEventListener('hashchange', route);

// ---------- 側邊欄 ----------

function renderSidebar(groups, active) {
  // 目前的群組不在最近的清單裡（例如搜尋找到的舊群組）時，補在最前面
  const shown = active && !groups.some((g) => g.id === active.id) ? [active, ...groups] : groups;
  $('#sidebar').innerHTML = `
    <a class="nav-item ${active ? '' : 'active'}" href="#/">
      <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 11.5 12 5l8 6.5V20h-5.5v-5h-5v5H4z" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linejoin="round"/></svg>
      總覽<span class="tag" id="inbox-count" hidden></span>
    </a>
    <div class="nav-heading">
      <span>最近的群組</span>
      <button class="icon-btn icon-btn-sm tip-end" data-action="new-group" data-tip="新增群組" aria-label="新增群組">${icon('plus')}</button>
    </div>
    ${shown.map((g) => `
      <a class="nav-item ${g.id === active?.id ? 'active' : ''}" href="#/groups/${g.id}" title="${esc(g.name)}">
        <span class="nav-tag" aria-hidden="true">#</span><span class="nav-name">${esc(g.name)}</span>
      </a>`).join('')}
  `;
}

// ---------- 總覽 ----------

function renderDashboard() {
  document.title = 'SplitBill 分帳';
  $('#main').innerHTML = `
    <div class="page-head">
      <h1>總覽</h1>
      <div class="actions"><button class="btn btn-primary btn-icon tip-end" data-action="new-group" data-tip="建立群組" aria-label="建立群組">${icon('users-plus')}</button></div>
    </div>
    <section id="inbox">${inboxHtml(inboxItems)}</section>
    <div class="group-search"><input type="search" id="group-search" placeholder="搜尋群組名稱" aria-label="搜尋群組名稱" autocomplete="off"></div>
    <div id="group-results"></div>
  `;
  $('#aside').innerHTML = `
    <section class="panel">
      <h3>記一筆費用</h3>
      <p class="muted">進入群組後按 <span class="ico-inline" role="img" aria-label="加號">${icon('plus')}</span> 新增費用。拍收據會自動帶入金額、店名和時間，也可以自己填。</p>
    </section>
    <section class="panel">
      <h3>手機自動輸入</h3>
      <p class="muted">用 LINE Pay 付款後，自動帶入店名和金額，晚點再選群組。</p>
      <div class="panel-actions"><button class="btn btn-secondary btn-icon tip-end" data-action="phones" data-tip="設定手機" aria-label="設定手機">${icon('phone')}</button></div>
    </section>
    <section class="panel">
      <h3>在其他裝置使用</h3>
      <p class="muted">產生登入連結，在手機或另一台電腦打開，就能看到一樣的群組。換手機前也請先這樣做。</p>
      <div class="panel-actions"><button class="btn btn-secondary btn-icon tip-end" data-action="login-link" data-tip="產生登入連結" aria-label="產生登入連結">${icon('devices')}</button></div>
    </section>
  `;
  let timer;
  $('#group-search').addEventListener('input', (ev) => {
    clearTimeout(timer);
    timer = setTimeout(() => loadGroupCards(ev.target.value.trim()), 250);
  });
  return loadGroupCards('');
}

// ---------- 待確認 ----------

let inboxItems = [];

/** 更新側邊欄的數字；在總覽時也更新清單 */
function showInbox(items) {
  inboxItems = items;
  const count = $('#inbox-count');
  if (count) {
    count.hidden = items.length === 0;
    count.textContent = items.length;
    count.title = `${items.length} 筆待確認`;
  }
  const section = $('#inbox');
  if (section) section.innerHTML = inboxHtml(items);
}

async function refreshInbox() {
  try {
    showInbox(await api.listInbox());
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;   // 沒更新到就維持原樣，下次再試
  }
}

// 剛付完款切回這個畫面：不用重新整理就看得到新的
document.addEventListener('visibilitychange', () => {
  if (!document.hidden && $('#inbox-count')) refreshInbox();
});

document.addEventListener('click', async (ev) => {
  const button = ev.target.closest('[data-inbox] button');
  if (!button) return;
  const row = button.closest('[data-inbox]');
  const item = inboxItems.find((i) => i.id === row.dataset.inbox);
  const error = $('.field-error', row);
  error.textContent = '';
  button.disabled = true;
  try {
    if (button.matches('[data-skip]')) {
      await api.skipInboxItem(item.id);
      await refreshInbox();
      showUndo(`已略過 ${inboxLabel(item)}`, () => api.reopenInboxItem(item.id), refreshInbox);
    } else {
      openGroupPicker(item, await api.listGroups({ limit: 200 }), (id) => recordInboxItem(item, id));
    }
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;
    error.textContent = err.status === 0 || err.status >= 500 ? '沒有收到確認，請再按一次' : err.message;
    if (err.status === 409) refreshInbox();
  } finally {
    button.disabled = false;
  }
});

async function recordInboxItem(item, groupId) {
  let group;
  try {
    group = await api.getGroup(groupId);
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;
    return showNotice(`群組載入失敗：${err.message}`);
  }
  const recorded = [];
  openExpenseDialog(group, (expense) => {
    recorded.push(expense);
    route();   // 留在總覽，可以接著處理下一筆
    const text = recorded.length > 1 ? `${recorded.length} 筆費用` : expenseLabel(expense);
    offerUndo(group, 'Expense', `已記到「${group.name}」：${text}`, recorded, async () => {
      await api.reopenInboxItem(item.id);
      route();
    });
  }, { inboxItem: item, onStale: refreshInbox });
}

let cardsRequest = 0;
async function loadGroupCards(q) {
  const current = ++cardsRequest;
  const results = $('#group-results');
  let groups, balances;
  try {
    groups = await api.listGroups({ q, limit: DASHBOARD_GROUPS + 1 });   // 多拿一個，才知道後面還有沒有
    balances = await Promise.all(groups.slice(0, DASHBOARD_GROUPS).map((g) => api.getBalances(g.id)));
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;
    if (current === cardsRequest) results.innerHTML = `<div class="empty"><h2>載入失敗</h2><p class="muted">${esc(err.message)}</p></div>`;
    return;
  }
  if (current !== cardsRequest) return;   // 使用者又打了別的字
  if (groups.length === 0) {
    results.innerHTML = q
      ? '<div class="empty"><h2>找不到符合的群組</h2></div>'
      : '<div class="empty"><h2>還沒有任何群組</h2><p class="muted">按右上角的「建立群組」開始。</p></div>';
    return;
  }
  results.innerHTML = `
    <ul class="group-cards">
      ${balances.map((b, i) => `
        <li>
          <a class="group-card" href="#/groups/${b.groupId}">
            <div class="group-card-head">
              <h2>${esc(groups[i].name)}</h2>
              <span class="muted">${b.members.filter((m) => !m.leftAt).length} 位成員 · ${b.expenseCount} 筆</span>
            </div>
            <div class="avatars">${b.members.filter((m) => !m.leftAt).map((m) => avatar(m.displayName, 'sm')).join('')}</div>
            <div class="group-card-foot">
              <span>總支出 <strong>${money(b.totalAmount, b.currency)}</strong></span>
              ${b.settlements.length ? `<span class="neg">待結算</span>` : '<span class="pos">已結清</span>'}
            </div>
          </a>
        </li>`).join('')}
    </ul>
    ${groups.length > DASHBOARD_GROUPS ? `<p class="muted small list-note">只顯示最近建立的 ${DASHBOARD_GROUPS} 個，其他群組請用搜尋。</p>` : ''}
  `;
}

// ---------- 群組：費用列表 ----------

async function renderGroup(group, isCurrent) {
  const recorded = justRecorded?.groupId === group.id ? justRecorded : null;
  justRecorded = null;
  const filterKey = `${group.id}/expenses`;
  // 剛記好的不在篩選範圍裡就取消篩選，不然會看不到它
  if (recorded && !dateKey(dateParts(recorded.occurredAt, recorded.occurredTz)).startsWith(recordFilter.on)) recordFilter = { list: '', on: '' };

  const wanted = recordFilter.list === filterKey ? recordFilter.on : '';
  let [expenses, expenseDates, balances] = await Promise.all([
    api.listExpenses(group.id, { on: wanted, limit: EXPENSES_PER_PAGE }), api.listExpenseDates(group.id), api.getBalances(group.id)]);
  if (!isCurrent()) return;
  const dates = expenseDates.map((d) => d.date);
  let on = currentFilter(filterKey, dates);
  if (on !== wanted) {
    expenses = await api.listExpenses(group.id, { on, limit: EXPENSES_PER_PAGE });
    if (!isCurrent()) return;
  }
  document.title = `${group.name} · SplitBill`;

  $('#main').innerHTML = `
    ${groupHead(group, 'expenses')}
    ${recorded && !expenses.some((e) => e.id === recorded.id)
      ? `<p class="list-note status-ok">已${recorded.version > 1 ? '修改' : '記錄'} ${esc(recorded.description ?? '')} ${paidText(recorded)}。消費日期比較早，排在列表後面。</p>` : ''}
    <div class="record-filter" hidden></div>
    ${dates.length === 0 ? `
      <div class="empty">
        <h2>還沒有任何費用</h2>
        <p class="muted">按 <span class="ico-inline" role="img" aria-label="加號">${icon('plus')}</span> 記下第一筆，可以直接拍收據。</p>
      </div>` : ''}
    <div id="expense-list"></div>
    <div class="load-more" hidden><button class="btn btn-secondary btn-icon" data-tip="載入更早的費用" aria-label="載入更早的費用">${icon('chevron-down')}</button><p class="field-error"></p></div>
  `;

  $('#aside').innerHTML = `
    <section class="panel">
      <h3>群組餘額</h3>
      <ul class="balances">
        ${balances.members.filter((m) => !m.leftAt).map((m) => `
          <li>
            ${avatar(m.displayName)}
            <div>
              <div class="name">${esc(m.displayName)}</div>
              <div class="small">${balanceLabel(m.net, balances.currency)}</div>
            </div>
          </li>`).join('')}
      </ul>
      <div class="panel-actions"><a class="btn btn-secondary btn-icon tip-end" href="#/groups/${group.id}/settle" data-tip="查看結算方式" aria-label="查看結算方式">${icon('settle')}</a></div>
    </section>
    <section class="panel">
      <h3>統計</h3>
      <dl class="stats">
        <dt>總支出</dt><dd>${money(balances.totalAmount, balances.currency)}</dd>
        <dt>費用筆數</dt><dd>${balances.expenseCount}</dd>
        <dt>結算幣別</dt><dd>${esc(group.currency)}</dd>
      </dl>
    </section>
  `;

  const list = $('#expense-list');
  const more = $('.load-more');
  const shown = new Map();   // 畫面上的費用，id → 費用
  let lastMonth;
  let lastId;
  const append = (page) => {
    for (const e of page) {
      const p = dateParts(e.occurredAt, e.occurredTz);   // 依消費發生地的時區分月
      const month = `${p.year} 年 ${p.month} 月`;
      if (month !== lastMonth) {
        list.insertAdjacentHTML('beforeend', `<h3 class="month">${month}</h3><ul class="expenses"></ul>`);
        lastMonth = month;
      }
      list.lastElementChild.insertAdjacentHTML('beforeend', expenseRow(e, p, group, { highlight: e.id === recorded?.id, settled: isSettled(e.receivedAt, balances) }));
      lastId = e.id;
      shown.set(e.id, e);
    }
    more.hidden = page.length < EXPENSES_PER_PAGE;
  };
  // 縮圖載不到時換回收據圖示，照樣可以點
  list.addEventListener('error', (ev) => { if (ev.target.matches('.exp-thumb img')) ev.target.outerHTML = ICON_RECEIPT; }, true);
  append(expenses);

  let listRequest = 0;
  showFilter($('.record-filter'), filterKey, dates, on, async (value) => {
    const current = ++listRequest;
    const error = $('.field-error', more);
    error.textContent = '';
    let page;
    try {
      page = await api.listExpenses(group.id, { on: value, limit: EXPENSES_PER_PAGE });
    } catch (err) {
      if (!(err instanceof api.ApiError)) throw err;
      if (current !== listRequest) return;
      more.hidden = false;
      error.textContent = `載入失敗：${err.message}`;
      return;
    }
    if (current !== listRequest || !isCurrent()) return;   // 等的時候又換了篩選，或離開了
    on = value;
    list.replaceChildren();
    shown.clear();
    lastMonth = undefined;
    append(page);
  });

  list.addEventListener('click', (ev) => {
    const button = ev.target.closest('[data-edit], [data-delete]');
    if (!button) return;
    const expense = shown.get(button.closest('[data-expense]').dataset.expense);
    if (button.matches('[data-edit]')) editExpense(group, expense);
    else if (isSettled(expense.receivedAt, balances)) confirmRemove(group, 'Expense', expense, expenseLabel(expense), button, '刪除後要重新結算。');
    else remove(group, 'Expense', expense, expenseLabel(expense), button);
  });

  bindLoadMore(more, async () => {
    const current = listRequest;
    const page = await api.listExpenses(group.id, { before: lastId, on, limit: EXPENSES_PER_PAGE });
    if (current === listRequest) append(page);   // 等的時候換了篩選，這一頁就不要了
  });

  if (recorded) $(`[data-expense="${recorded.id}"]`)?.scrollIntoView({ block: 'center', behavior: 'smooth' });
}

function bindLoadMore(more, load) {
  const button = $('button', more);
  const error = $('.field-error', more);
  button.addEventListener('click', async () => {
    button.disabled = true;
    error.textContent = '';
    try {
      await load();
    } catch (err) {
      if (!(err instanceof api.ApiError)) throw err;
      error.textContent = `載入失敗：${err.message}`;
    } finally {
      button.disabled = false;
    }
  });
}

// 一行放不下時，整個名字換到下一行，不從中間斷開
const who = (name) => `<span class="who">${esc(name)}</span>`;

function groupHead(group, tab) {
  return `
    <div class="page-head">
      <div class="group-title">
        <span class="group-icon" aria-hidden="true">${esc([...group.name][0])}</span>
        <div>
          <h1>${esc(group.name)}</h1>
          <div class="muted small">${activeMembers(group).map((m) => who(m.displayName)).join('、')}</div>
        </div>
      </div>
      <div class="actions">
        <button class="btn btn-orange btn-icon btn-add tip-end" data-action="new-expense" data-tip="新增費用" aria-label="新增費用">${icon('plus')}</button>
      </div>
    </div>
    <div class="tabs" role="tablist">
      <a role="tab" href="#/groups/${group.id}" aria-selected="${tab === 'expenses'}">費用</a>
      <a role="tab" href="#/groups/${group.id}/settle" aria-selected="${tab === 'settle'}">結算</a>
      <a role="tab" href="#/groups/${group.id}/members" aria-selected="${tab === 'members'}">成員</a>
      <a role="tab" href="#/groups/${group.id}/activity" aria-selected="${tab === 'activity'}">操作紀錄</a>
    </div>
  `;
}

function expenseRow(e, p, group, { highlight, settled }) {
  const payer = group.members.find((m) => m.id === e.payerId).displayName;
  const n = e.splits.length;
  const base = Math.floor(e.amount / n);
  const hasRemainder = e.amount % n !== 0;
  return `
    <li class="${highlight ? 'flash' : ''} ${settled ? 'is-settled' : ''}" data-expense="${e.id}">
      <details>
        <summary>
          <span class="date"><span>${p.month}月</span><strong>${p.day}</strong></span>
          ${e.receiptId
            ? `<a class="exp-icon exp-thumb" href="/groups/${group.id}/receipts/${e.receiptId}/photo" data-photo aria-label="看收據照片"><img src="/groups/${group.id}/receipts/${e.receiptId}/thumbnail" alt="" loading="lazy"></a>`
            : `<span class="exp-icon">${ICON_RECEIPT}</span>`}
          <span class="exp-main">
            <span class="exp-desc">${e.description ? esc(e.description) : '<span class="muted">（沒有說明）</span>'}</span>
            <span class="muted small">${who(payer)} 付了 ${paidText(e)}</span>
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
            ${p.year}/${p.month}/${p.day} ${p.time}（${esc(tzName(e.occurredTz))}）
            ${settled ? '· 已結清' : ''}
            ${e.foreign ? `· 匯率 ${rateText(e.foreign.rate)}` : ''}
            ${e.receiptId ? `· <a href="/groups/${group.id}/receipts/${e.receiptId}/photo" data-photo>收據照片</a>` : ''}
          </p>
          <div class="row-actions ${settled ? 'is-locked' : ''}">
            ${settled ? unlockButton(expenseLabel(e), 'tip-start') : ''}
            <button type="button" class="icon-btn" data-edit data-tip="修改" aria-label="修改 ${esc(expenseLabel(e))}">${icon('pencil')}</button>
            <button type="button" class="icon-btn" data-delete data-tip="刪除" aria-label="刪除 ${esc(expenseLabel(e))}">${icon('trash')}</button>
            <span class="field-error" role="alert"></span>
          </div>
        </div>
      </details>
    </li>`;
}

// ---------- 群組：結算 ----------

async function renderSettle(group, isCurrent) {
  const [balances, repayments] = await Promise.all([api.getBalances(group.id), api.listRepayments(group.id, { limit: REPAYMENTS_SHOWN })]);
  if (!isCurrent()) return;
  document.title = `結算 · ${group.name} · SplitBill`;
  const c = balances.currency;

  $('#main').innerHTML = `
    ${groupHead(group, 'settle')}
    ${balances.settlements.length === 0 ? `
      <div class="empty"><h2>大家都結清了</h2><p class="muted">沒有需要轉帳的款項。</p></div>` : `
      <p class="muted lead">照下面的轉帳付清，所有人的餘額就會歸零。付了錢之後，按鈔票圖示記錄還款。</p>
      <ul class="settlements">
        ${balances.settlements.map((s, i) => `
          <li>
            <span class="party">${avatar(s.fromDisplayName)}<span>${esc(s.fromDisplayName)}</span></span>
            <span class="arrow">
              <span class="amount">${money(s.amount, c)}</span>
              <svg viewBox="0 0 80 12" preserveAspectRatio="none" aria-hidden="true"><path d="M0 6h76m-6-5 6 5-6 5" fill="none" stroke="currentColor" stroke-width="1.6"/></svg>
              <span class="sr-only">付給</span>
            </span>
            <span class="party">${avatar(s.toDisplayName)}<span>${esc(s.toDisplayName)}</span></span>
            <button class="btn btn-secondary btn-icon tip-end" data-repay="${i}" data-tip="記錄還款" aria-label="記錄還款：${esc(s.fromDisplayName)} 付給 ${esc(s.toDisplayName)}">${icon('banknote')}</button>
          </li>`).join('')}
      </ul>`}
    ${balances.otherCurrencies.length === 0 ? '' : `
      <h3 class="month">匯率</h3>
      <ul class="rates">
        ${balances.otherCurrencies.map((o) => `
          <li data-currency="${esc(o.currency)}">
            <div>
              <div class="name">1 ${esc(currencyName(o.currency))} = ${rateRange(o)} ${esc(currencyName(c))}</div>
              <div class="muted small">${o.rate !== null ? '群組訂的匯率' : '每筆消費當天的市場匯率，或自己填的'}${o.expenseCount ? ` · ${o.expenseCount} 筆，共 ${money(o.totalAmount, o.currency)}` : ''}</div>
              <span class="field-error" role="alert"></span>
            </div>
            <span class="row-actions">
              ${o.rate !== null ? `<button type="button" class="icon-btn icon-btn-sm tip-end" data-clear-rate data-tip="之後改用市場匯率" aria-label="${esc(currencyName(o.currency))}之後改用市場匯率">${icon('undo')}</button>` : ''}
              <button type="button" class="icon-btn icon-btn-sm tip-end" data-set-rate data-tip="自訂匯率" aria-label="自訂${esc(currencyName(o.currency))}匯率">${icon('pencil')}</button>
            </span>
          </li>`).join('')}
      </ul>`}
    <h3 class="month month-actions">還款紀錄${activeMembers(group).length > 1 ? `<button class="icon-btn icon-btn-sm tip-end" data-repay data-tip="記錄其他還款" aria-label="記錄其他還款">${icon('plus')}</button>` : ''}</h3>
    <div class="record-filter" hidden></div>
    ${repayments.length === 0 ? '<p class="muted small list-note repay-empty">還沒有還款紀錄。</p>' : `
      <ul class="repayments">
        ${repayments.map((r) => {
          const p = dateParts(r.createdAt);
          const settled = isSettled(r.createdAt, balances);
          return `
            <li class="${settled ? 'is-settled' : ''}" data-repayment="${r.id}" data-date="${dateKey(p)}">
              <span class="muted small">${p.year}/${p.month}/${p.day}</span>
              <span>${who(r.fromDisplayName)} 付給 ${who(r.toDisplayName)}</span>
              <span class="amount">${money(r.amount, c)}</span>
              <span class="row-actions ${settled ? 'is-locked' : ''}">
                ${settled ? unlockButton(repaymentLabel(r), 'icon-btn-sm tip-end') : ''}
                <button type="button" class="icon-btn icon-btn-sm tip-end" data-edit data-tip="修改" aria-label="修改 ${esc(repaymentLabel(r))}">${icon('pencil')}</button>
                <button type="button" class="icon-btn icon-btn-sm tip-end" data-delete data-tip="刪除" aria-label="刪除 ${esc(repaymentLabel(r))}">${icon('trash')}</button>
              </span>
              <span class="field-error" role="alert"></span>
            </li>`;
        }).join('')}
      </ul>
      ${repayments.length === REPAYMENTS_SHOWN ? `<p class="muted small list-note">只顯示最近 ${REPAYMENTS_SHOWN} 筆。</p>` : ''}`}
    <h3 class="month">每人明細</h3>
    <table class="table">
      <thead><tr><th>成員</th><th>付出</th><th>應分攤</th><th>還款</th><th>淨額</th></tr></thead>
      <tbody>
        ${balances.members.map((m) => `
          <tr>
            <td><span class="cell-name">${avatar(m.displayName, 'sm')}<span>${esc(m.displayName)}</span>${m.leftAt ? '<span class="muted small">已離開</span>' : ''}</span></td>
            <td data-label="付出">${money(m.paid, c)}</td>
            <td data-label="應分攤">${money(m.owed, c)}</td>
            <td data-label="還款">${repaidLabel(m, c)}</td>
            <td>${balanceLabel(m.net, c)}</td>
          </tr>`).join('')}
      </tbody>
    </table>
  `;
  $('#aside').innerHTML = `
    <section class="panel">
      <h3>怎麼算的？</h3>
      <p class="muted small">每人淨額 = 付出 − 應分攤 + 還給別人的 − 收到的還款。欠最多的人先付給被欠最多的人，一方歸零就換下一位。</p>
      <p class="muted small">全群組淨額加總一定是 0；不是 0 代表資料有問題，後端會直接報錯。</p>
      <p class="muted small">還款記錯了，可以在「還款紀錄」修改或刪除；已結清的要先按鎖頭。</p>
    </section>
  `;
  // 還款全部都在畫面上了，篩選只要藏起來
  const rows = [...document.querySelectorAll('[data-repayment]')];
  const repayDates = rows.map((row) => row.dataset.date);
  const filterRows = (on) => rows.forEach((row) => (row.hidden = !row.dataset.date.startsWith(on)));
  const repayOn = currentFilter(`${group.id}/repayments`, repayDates);
  showFilter($('.record-filter'), `${group.id}/repayments`, repayDates, repayOn, filterRows);
  filterRows(repayOn);

  for (const button of document.querySelectorAll('[data-repay]')) {
    button.addEventListener('click', () => openRepayDialog(group, balances.settlements[button.dataset.repay], (r) => {
      recordFilter = { list: '', on: '' };   // 剛記的要看得到
      refreshGroup(group);
      offerUndo(group, 'Repayment', `已記錄 ${repaymentLabel(r)}`, [r]);
    }));
  }
  $('.rates')?.addEventListener('click', (ev) => {
    const button = ev.target.closest('[data-set-rate], [data-clear-rate]');
    if (!button) return;
    const usage = balances.otherCurrencies.find((o) => o.currency === button.closest('[data-currency]').dataset.currency);
    if (button.matches('[data-set-rate]')) {
      openRateDialog(group, usage, ({ rate, recalculated }) => {
        showNotice(recalculated.length ? `已用匯率 ${rateText(rate)} 重算 ${recalculated.length} 筆${currencyName(usage.currency)}費用` : `已訂匯率 ${rateText(rate)}`);
        refreshGroup(group);
      });
    } else clearRate(group, usage.currency, button);
  });
  $('.repayments')?.addEventListener('click', (ev) => {
    const button = ev.target.closest('[data-edit], [data-delete]');
    if (!button) return;
    const repayment = repayments.find((r) => r.id === button.closest('[data-repayment]').dataset.repayment);
    if (button.matches('[data-edit]')) editRepayment(group, repayment);
    else confirmRemove(group, 'Repayment', repayment, repaymentLabel(repayment), button, '刪除後會變回未還款。');
  });
}

// 已經記的費用用過的匯率；有高有低時列出範圍
function rateRange({ rate, minRate, maxRate }) {
  if (minRate === null) return rateText(rate);
  return minRate === maxRate ? rateText(minRate) : `${rateText(minRate)}–${rateText(maxRate)}`;
}

const clearRateOnce = sendOnce('rate-clear');
async function clearRate(group, currency, button) {
  const error = $('.field-error', button.closest('li'));
  error.textContent = '';
  button.disabled = true;
  try {
    await clearRateOnce.send({ groupId: group.id, currency }, (opId) => api.setRate(group.id, currency, opId, null));
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;
    button.disabled = false;
    error.textContent = err.status === 0 || err.status >= 500 ? '沒有收到確認，請再按一次' : err.message;
    return;
  }
  showNotice(`之後新增的${currencyName(currency)}費用改用市場匯率，已經記的不變`);
  refreshGroup(group);
}

function repaidLabel(m, currency) {
  const parts = [m.repaid && `已還 ${money(m.repaid, currency)}`, m.received && `已收 ${money(m.received, currency)}`].filter(Boolean);
  return parts.join('<br>') || '—';
}

// ---------- 群組：成員 ----------

let showLeft = false;   // 「已離開」有沒有展開；預設收合，重畫時維持原樣

async function renderMembers(group, isCurrent) {
  const [balances, invite] = await Promise.all([api.getBalances(group.id), api.getInviteLink(group.id)]);
  if (!isCurrent()) return;
  document.title = `成員 · ${group.name} · SplitBill`;
  const active = balances.members.filter((m) => !m.leftAt);
  const left = balances.members.filter((m) => m.leftAt);
  const info = new Map(group.members.map((m) => [m.id, m]));
  const iAmOwner = info.get(group.myMemberId).isOwner;
  const tags = (id) => [id === group.myMemberId && '你', info.get(id).isOwner && '建立者', !info.get(id).hasJoined && '還沒加入']
    .filter(Boolean).map((t) => `<span class="tag">${t}</span>`).join('');

  $('#main').innerHTML = `
    ${groupHead(group, 'members')}
    <section class="invite">
      <h3>邀請朋友</h3>
      <p class="muted small">把連結傳給朋友，打開後選自己的名字就能加入。拿到連結的人都能加入這個群組。</p>
      ${linkField(inviteUrl(invite.token), '邀請連結')}
      ${iAmOwner ? `<p class="small invite-reset"><button type="button" class="link-btn" id="reset-invite">重設連結</button><span class="muted">舊的連結會失效，已經加入的人不受影響</span></p>` : ''}
      <p class="field-error" id="invite-error" role="alert"></p>
    </section>
    <form class="add-member" id="add-member">
      <input name="displayName" maxlength="50" placeholder="先把名字加進來（本人可以之後再加入）" aria-label="新成員名稱" autocomplete="off" required>
      <button type="submit" class="btn btn-primary btn-icon tip-end" data-tip="新增成員" aria-label="新增成員">${icon('user-plus')}</button>
      <p class="field-error" role="alert"></p>
    </form>
    <ul class="member-list">
      ${active.map((m) => `
        <li>
          ${avatar(m.displayName)}
          <div><div class="name">${esc(m.displayName)}${tags(m.memberId)}</div><div class="small">${balanceLabel(m.net, balances.currency)}</div></div>
          <span class="member-actions">
            ${iAmOwner && info.get(m.memberId).hasJoined && m.memberId !== group.myMemberId ? `<button class="icon-btn tip-end" data-release="${m.memberId}" data-tip="解除身分" aria-label="解除 ${esc(m.displayName)} 的身分">${icon('user-x')}</button>` : ''}
            ${iAmOwner || m.memberId === group.myMemberId ? `<button class="icon-btn tip-end" data-leave="${m.memberId}" data-tip="離開群組" aria-label="${esc(m.displayName)} 離開群組">${icon('user-minus')}</button>` : ''}
          </span>
        </li>`).join('')}
    </ul>
    ${left.length ? `
      <details class="left-members" ${showLeft ? 'open' : ''}>
      <summary class="month"><h3>已離開（${left.length}）</h3>${icon('chevron-down')}</summary>
      <ul class="member-list">
        ${left.map((m) => {
          const p = dateParts(m.leftAt);
          return `
          <li>
            ${avatar(m.displayName)}
            <div><div class="name">${esc(m.displayName)}</div><div class="muted small">${p.year}/${p.month}/${p.day} 離開</div></div>
            <button class="icon-btn tip-end" data-rejoin="${m.memberId}" data-tip="重新加入" aria-label="${esc(m.displayName)} 重新加入">${icon('user-plus')}</button>
          </li>`;
        }).join('')}
      </ul>
      <p class="field-error list-note" id="rejoin-error" role="alert"></p>
      </details>` : ''}
    ${group.canDelete ? `
      <p class="delete-group"><button type="button" class="btn btn-danger btn-icon tip-end tip-up" id="delete-group" data-tip="刪除群組" aria-label="刪除群組">${icon('trash')}</button></p>` : ''}
  `;
  $('#aside').innerHTML = `
    <section class="panel">
      <h3>成員變動</h3>
      <p class="muted small">新成員只分攤加入之後的費用，之前的帳不變。</p>
      <p class="muted small">結清後才能離開。離開的人不會出現在新費用裡，但舊的帳會保留；之後可以重新加入。</p>
      <p class="muted small">只有建立群組的人能移除別人、重設連結、解除身分。</p>
    </section>
  `;

  $('.left-members')?.addEventListener('toggle', (ev) => (showLeft = ev.target.open));
  bindLinkField($('.invite'));
  $('#delete-group')?.addEventListener('click', () => confirmDeleteGroup(group, balances));
  $('#reset-invite')?.addEventListener('click', async (ev) => {
    ev.currentTarget.disabled = true;
    try {
      await api.resetInviteLink(group.id);
      await route();
    } catch (err) {
      if (!(err instanceof api.ApiError)) throw err;
      $('#invite-error').textContent = err.message;
    }
  });
  for (const button of document.querySelectorAll('[data-release]')) {
    button.addEventListener('click', () => confirmRelease(group, info.get(button.dataset.release)));
  }

  const addForm = $('#add-member');
  addForm.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const button = $('button', addForm);
    const error = $('.field-error', addForm);
    button.disabled = true;
    error.textContent = '';
    try {
      await api.addMember(group.id, addForm.elements.displayName.value);
      await route();
      $('#add-member input')?.focus();   // 常常一次加好幾個人
    } catch (err) {
      if (!(err instanceof api.ApiError)) throw err;
      error.textContent = err.errors.displayName?.join('；') ?? err.message;
      button.disabled = false;
    }
  });
  for (const button of document.querySelectorAll('[data-leave]')) {
    button.addEventListener('click', () => confirmLeave(group, active.find((m) => m.memberId === button.dataset.leave), balances.currency));
  }
  for (const button of document.querySelectorAll('[data-rejoin]')) {
    button.addEventListener('click', async () => {
      button.disabled = true;
      try {
        await api.rejoinGroup(group.id, button.dataset.rejoin);
        await route();
      } catch (err) {
        if (!(err instanceof api.ApiError)) throw err;
        $('#rejoin-error').textContent = err.message;
        button.disabled = false;
      }
    });
  }
}

function confirmRelease(group, member) {
  openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>解除 ${esc(member.displayName)} 的身分</h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉">${icon('x')}</button></header>
      <p>選錯名字，或換了手機、原本的裝置不在手邊時使用。解除後請對方再打開一次邀請連結，重新選「${esc(member.displayName)}」。帳不會變。</p>
      <p class="muted small">在重新選好之前，對方原本的裝置會看不到這個群組。</p>
      <p class="field-error" data-error="_form" role="alert"></p>
      <footer class="dialog-foot">
        <button type="submit" class="btn btn-orange btn-icon tip-up tip-end" data-tip="確定解除" aria-label="確定解除">${icon('user-x')}</button>
      </footer>
    </form>`,
    async () => {
      await api.releaseMember(group.id, member.id);
      route();
    });
}

const DELETE_CONFIRMATION = '刪除群組';   // 和後端的 GroupEndpoints.DeleteConfirmation 一樣

function confirmDeleteGroup(group, { expenseCount, settlements }) {
  openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>刪除「${esc(group.name)}」</h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉" formnovalidate>${icon('x')}</button></header>
      <p>${activeMembers(group).length} 位成員都會看不到這個群組和裡面的 ${expenseCount} 筆費用，邀請連結也會失效。</p>
      ${settlements.length ? `<p class="warn-text">還有 ${settlements.length} 筆沒結清。</p>` : ''}
      <label>輸入「${DELETE_CONFIRMATION}」確認
        <input name="confirm" autocomplete="off" required>
        <span class="field-error" data-error="confirm"></span>
      </label>
      <p class="field-error" data-error="_form" role="alert"></p>
      <footer class="dialog-foot">
        <button type="submit" class="btn btn-danger btn-icon tip-up tip-end" data-tip="確定刪除" aria-label="確定刪除">${icon('trash')}</button>
      </footer>
    </form>`,
    async (form) => {
      await api.deleteGroup(group.id, form.elements.confirm.value).catch((err) => {
        if (err.status !== 404) throw err;   // 404：上次其實已經刪掉了，只是沒收到回應
      });
      location.hash = '#/';
      showNotice(`已刪除「${group.name}」`);
    },
    (form) => ($('.btn-danger', form).disabled = form.elements.confirm.value.trim() !== DELETE_CONFIRMATION));
}

function confirmLeave(group, member, currency) {
  const settled = member.net === 0;
  const isMe = member.memberId === group.myMemberId;
  const { isOwner, hasJoined } = group.members.find((m) => m.id === member.memberId);
  const effect = isMe
    ? `離開後你就看不到這個群組了，之前的帳會保留。之後可以請群組裡的人讓你重新加入。${isOwner ? '建立者會換成最早加入的人。' : ''}`
    : `離開後不會再出現在新費用裡，之前的帳會保留。之後可以重新加入。${hasJoined ? '對方會看不到這個群組，邀請連結也會一起重設。' : ''}`;
  openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>${esc(member.displayName)} 離開群組</h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉">${icon('x')}</button></header>
      ${settled
        ? `<p>${effect}</p>`
        : `<p>${esc(member.displayName)} 還${balanceLabel(member.net, currency)}，結清後才能離開。<a href="#/groups/${group.id}/settle">到結算頁記錄還款</a></p>`}
      <p class="field-error" data-error="_form" role="alert"></p>
      ${settled ? `<footer class="dialog-foot"><button type="submit" class="btn btn-orange btn-icon tip-up tip-end" data-tip="確定離開" aria-label="確定離開">${icon('user-minus')}</button></footer>` : ''}
    </form>`,
    async () => {
      await api.leaveGroup(group.id, member.memberId);
      if (isMe) location.hash = '#/';
      else route();
    });
  $('p a', dialog)?.addEventListener('click', () => dialog.close());
}

// ---------- 建立群組 ----------

async function openNewGroup() {
  const me = await api.getMe().catch(() => ({}));   // 只是用來預先填名字，拿不到就留空
  const memberRow = (value = '') => `
    <div class="member-row">
      <input name="member" maxlength="50" placeholder="成員名稱" value="${esc(value)}" aria-label="成員名稱">
      <button type="button" class="icon-btn tip-end" data-action="remove-member" data-tip="移除這位成員" aria-label="移除這位成員">${icon('x')}</button>
    </div>`;

  openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>建立群組</h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉" formnovalidate>${icon('x')}</button></header>
      <label>群組名稱
        <input name="name" maxlength="100" placeholder="例如：沖繩五日遊" required>
        <span class="field-error" data-error="name"></span>
      </label>
      <label>結算幣別
        <select name="currency">${currencyOptions('TWD')}</select>
        <span class="muted small">最後用這個幣別算清；記帳時每筆可以選別的幣別</span>
        <span class="field-error" data-error="currency"></span>
      </label>
      <fieldset>
        <legend>成員（第一位是你）</legend>
        <div class="members" id="member-list">
          <div class="member-row"><input name="member" maxlength="50" placeholder="你的名字" value="${esc(me.displayName ?? '')}" aria-label="你的名字" required></div>
          ${memberRow()}${memberRow()}
        </div>
        <div><button type="button" class="icon-btn icon-btn-sm tip-start" data-action="add-member" data-tip="再加一位成員" aria-label="再加一位成員">${icon('user-plus')}</button></div>
        <span class="field-error" data-error="members"></span>
      </fieldset>
      <p class="field-error" data-error="_form"></p>
      <footer class="dialog-foot">
        <button type="submit" class="btn btn-primary btn-icon tip-up tip-end" data-tip="建立" aria-label="建立">${icon('check')}</button>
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
      ev.target.closest('.member-row').remove();
    }
  };
}

// ---------- 新增費用 ----------

function openNewExpense() {
  const group = openGroup;
  const recorded = [];   // 一張照片多張發票會記好幾筆，復原時一起收回
  openExpenseDialog(group, (expense) => {
    recorded.push(expense);
    justRecorded = expense;
    const target = `#/groups/${group.id}`;
    if (location.hash === target) route();
    else location.hash = target;   // 從結算頁新增的：換到費用列表（hashchange 會重畫）
    offerUndo(group, 'Expense', recorded.length > 1 ? `已記錄 ${recorded.length} 筆費用` : `已記錄 ${expenseLabel(expense)}`, recorded);
  });
}

// ---------- 群組：操作紀錄 ----------

async function renderActivity(group, isCurrent) {
  const [first, balances] = await Promise.all([api.listActivity(group.id, { limit: ACTIVITY_PER_PAGE }), api.getBalances(group.id)]);
  if (!isCurrent()) return;
  document.title = `操作紀錄 · ${group.name} · SplitBill`;
  $('#main').innerHTML = `
    ${groupHead(group, 'activity')}
    ${first.length ? '<div id="activity-list"></div>' : '<div class="empty"><h2>還沒有任何操作紀錄</h2></div>'}
    <div class="load-more" hidden><button class="btn btn-secondary btn-icon" data-tip="載入更早的紀錄" aria-label="載入更早的紀錄">${icon('chevron-down')}</button><p class="field-error"></p></div>
  `;
  $('#aside').innerHTML = `
    <section class="panel">
      <h3>操作紀錄</h3>
      <p class="muted small">誰在什麼時候改了什麼，群組裡的人都看得到，不能修改。</p>
      <p class="muted small">刪掉的費用和還款，按那一列的 <span class="ico-inline" role="img" aria-label="復原">${icon('undo')}</span> 就能救回來。</p>
      <p class="muted small">變灰的是已經結清的。</p>
    </section>
  `;

  const list = $('#activity-list');
  const more = $('.load-more');
  const shown = new Map();   // opId → 紀錄
  let lastDay;
  const append = (page) => {
    for (const a of page) {
      const p = dateParts(a.at);
      const day = `${p.year} 年 ${p.month} 月 ${p.day} 日`;
      if (day !== lastDay) {
        list.insertAdjacentHTML('beforeend', `<h3 class="month">${day}</h3><ul class="activity"></ul>`);
        lastDay = day;
      }
      list.lastElementChild.insertAdjacentHTML('beforeend', activityRow(a, p.time, group, balances));
      shown.set(a.opId, a);
    }
    more.hidden = page.length < ACTIVITY_PER_PAGE;
  };
  append(first);
  bindLoadMore(more, async () => append(await api.listActivity(group.id, { before: [...shown.keys()].at(-1), limit: ACTIVITY_PER_PAGE })));

  list?.addEventListener('click', async (ev) => {
    const button = ev.target.closest('[data-restore]');
    if (!button) return;
    const { type, item: { id, version } } = shown.get(button.closest('[data-op]').dataset.op);
    const kind = type.startsWith('expense') ? 'Expense' : 'Repayment';
    const restored = await sendFromRow(group, button, () =>
      undoOnce.send({ action: `restore${kind}`, id, version }, (opId) => api[`restore${kind}`](group.id, id, opId, version)));
    if (restored) showNotice(`已復原 ${kind === 'Expense' ? expenseLabel(restored) : repaymentLabel(restored)}`);
  });
}

function activityRow(a, time, group, balances) {
  const { text, subject, details = [] } = activityText(a, group);
  // 費用和還款看那筆帳記下的時間，和「費用」「結算」裡同一筆的顏色才會一樣；成員、匯率這些看操作的時間
  const settled = isSettled(a.item.receivedAt ?? a.item.createdAt ?? a.at, balances);
  return `
    <li class="${settled ? 'is-settled' : ''}" data-op="${a.opId}">
      ${avatar(a.byDisplayName ?? '?')}
      <div>
        <div><strong>${esc(a.byDisplayName ?? '不確定是誰')}</strong> ${esc(text)}</div>
        ${subject ? `<div>${esc(subject)}</div>` : ''}
        ${details.map((d) => `<div class="muted small">${esc(d)}</div>`).join('')}
        <span class="field-error" role="alert"></span>
      </div>
      <span class="muted small">${time}</span>
      ${a.canRestore ? `<button type="button" class="icon-btn tip-end" data-restore data-tip="復原" aria-label="復原 ${esc(subject)}">${icon('undo')}</button>` : ''}
    </li>`;
}

const ACTIVITY_VERBS = { create: '新增了', update: '修改了', delete: '刪除了', restore: '復原了' };

/** text：接在操作人名字後面的一句話；subject：是哪一筆，另起一行，操作人和付款人的名字才不會連在一起；details：下面的小字 */
function activityText({ type, item, before }, group) {
  const [what, action] = type.split('.');
  switch (what) {
    case 'expense':
      return {
        text: `${ACTIVITY_VERBS[action]}一筆費用`, subject: expenseLabel(item),
        details: before ? expenseChanges(before, item, group) : [`${memberName(group, item.payerId)} 付款，${splitNames(item)} 分攤`],
      };
    case 'repayment':
      return { text: `${ACTIVITY_VERBS[action]}一筆還款`, subject: repaymentLabel(item), details: before ? repaymentChanges(before, item) : [] };
    case 'rate':
      return action === 'clear'
        ? { text: `把${currencyName(item.currency)}改回市場匯率`, details: ['已經記的費用不變'] }
        : { text: `把${currencyName(item.currency)}匯率訂為 ${rateText(item.rate)}`, details: item.recalculated ? [`${item.recalculated} 筆費用重新換算`] : [] };
    case 'member':
      return { text: {
        add: `新增了成員 ${item.displayName}`, join: '加入了群組', leave: '離開了群組', remove: `把 ${item.displayName} 移出群組`,
        rejoin: `讓 ${item.displayName} 重新加入`, release: `解除了 ${item.displayName} 的身分`,
      }[action] ?? type };
    case 'group': return { text: '建立了群組' };
    default: return { text: type };   // 後端比這個頁面新
  }
}

const memberName = (group, id) => group.members.find((m) => m.id === id)?.displayName ?? '?';
const splitNames = (e) => e.splits.map((s) => s.displayName).join('、');

function expenseChanges(before, after, group) {
  const time = (e) => toLocalTime(e.occurredAt, e.occurredTz).replaceAll('-', '/').replace('T', ' ');
  const rate = (e) => e.foreign ? rateText(e.foreign.rate) : '（沒有）';
  return listChanges([
    ['說明', before.description ?? '（沒有）', after.description ?? '（沒有）'],
    ['金額', paidText(before), paidText(after)],
    ['匯率', rate(before), rate(after)],
    ['付款人', memberName(group, before.payerId), memberName(group, after.payerId)],
    ['分攤', splitNames(before), splitNames(after)],
    ['時間', time(before), time(after)],
    ['收據照片', before.receiptId ? '有' : '沒有', after.receiptId ? '有' : '沒有'],
  ]);
}

function repaymentChanges(before, after) {
  return listChanges([
    ['付款人', before.fromDisplayName, after.fromDisplayName],
    ['收款人', before.toDisplayName, after.toDisplayName],
    ['金額', money(before.amount, before.currency), money(after.amount, after.currency)],
  ]);
}

const listChanges = (fields) => fields.filter(([, from, to]) => from !== to).map(([name, from, to]) => `${name}：${from} → ${to}`);

// ---------- 修改、刪除、復原 ----------
// kind：'Expense' 或 'Repayment'，對應 api 的 deleteExpense / deleteRepayment…

const undoOnce = sendOnce('undo');
const deleteOnce = sendOnce('delete');
const expenseLabel = (e) => `${e.description ?? '費用'} ${paidText(e)}`;
const repaymentLabel = (r) => `${r.fromDisplayName} 付給 ${r.toDisplayName} ${money(r.amount, r.currency)}`;

/** 還在這個群組的畫面上才重畫（復原時使用者可能已經換到別頁） */
function refreshGroup(group) {
  if (openGroup?.id === group.id) route();
}

/** 剛新增的可以收回（刪除）。after：都刪掉之後還要做的事。items 一筆一筆來，成功的先拿掉，中途失敗再按一次時只會處理剩下的 */
function offerUndo(group, kind, text, items, after) {
  const left = [...items];
  showUndo(text, async () => {
    while (left.length) {
      const { id, version } = left.at(-1);
      await undoOnce.send({ action: `delete${kind}`, id, version }, (opId) => api[`delete${kind}`](group.id, id, opId, version));
      left.pop();
    }
    await after?.();
  }, () => refreshGroup(group));
}

/** 按列表裡某一列的按鈕（刪除、復原）。成功回傳改完的那一筆；失敗時訊息寫在那一列，回傳 null */
async function sendFromRow(group, button, send) {
  const error = $('.field-error', button.closest('li'));
  error.textContent = '';
  button.disabled = true;
  try {
    const result = await send();
    refreshGroup(group);
    return result;
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;
    button.disabled = false;
    error.textContent = err.status === 0 || err.status >= 500 ? `沒有收到確認，請再按一次${button.dataset.tip}` : err.message;
    if (err.status === 409) {
      showNotice(err.message);
      refreshGroup(group);
    }
    return null;
  }
}

async function remove(group, kind, item, label, button) {
  const deleted = await sendFromRow(group, button, () =>
    deleteOnce.send({ kind, id: item.id, version: item.version }, (opId) => api[`delete${kind}`](group.id, item.id, opId, item.version)));
  if (!deleted) return;
  const { id, version } = deleted;
  showUndo(`已刪除 ${label}`,
    () => undoOnce.send({ action: `restore${kind}`, id, version }, (opId) => api[`restore${kind}`](group.id, id, opId, version)),
    () => refreshGroup(group));
}

/** 還款和已結清的費用：刪掉會讓人重新變成有欠款，先確認。送出和錯誤訊息都在原本那一列 */
function confirmRemove(group, kind, item, label, button, warning) {
  openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>刪除${kind === 'Expense' ? '費用' : '還款'}</h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉">${icon('x')}</button></header>
      <p><strong>${esc(label)}</strong></p>
      <p class="warn-text">${warning}</p>
      <p class="muted small">可到「操作紀錄」復原。</p>
      <footer class="dialog-foot">
        <button type="submit" class="btn btn-danger btn-icon tip-up tip-end" data-confirm-delete data-tip="確定刪除" aria-label="確定刪除">${icon('trash')}</button>
      </footer>
    </form>`,
    () => { remove(group, kind, item, label, button); });
}

function editExpense(group, before) {
  openExpenseDialog(group, (after) => {
    justRecorded = after;
    refreshGroup(group);
    const { payerId, amount, foreign, occurredAt, occurredTz, receiptId, description } = before;
    const content = { version: after.version, payerId, ...(foreign ? { foreign } : { amount }), participantIds: before.splits.map((s) => s.memberId), occurredAt, occurredTz, receiptId, description };
    showUndo(`已修改 ${expenseLabel(after)}`,
      () => undoOnce.send({ id: after.id, ...content }, (opId) => api.updateExpense(group.id, after.id, { opId, ...content })),
      () => refreshGroup(group));
  }, { existing: before, onStale: () => refreshGroup(group) });
}

function editRepayment(group, before) {
  openRepayDialog(group, null, (after) => {
    refreshGroup(group);
    const { fromMemberId, toMemberId, amount } = before;
    const content = { version: after.version, fromMemberId, toMemberId, amount };
    showUndo(`已修改 ${repaymentLabel(after)}`,
      () => undoOnce.send({ id: after.id, ...content }, (opId) => api.updateRepayment(group.id, after.id, { opId, ...content })),
      () => refreshGroup(group));
  }, before, () => refreshGroup(group));
}

// ---------- 全域按鈕 ----------

document.addEventListener('click', (ev) => {
  const btn = ev.target.closest('[data-action]');
  if (!btn || dialog.contains(btn)) return;
  if (btn.dataset.action === 'new-group') openNewGroup();
  if (btn.dataset.action === 'new-expense') openNewExpense();
  if (btn.dataset.action === 'login-link') openLoginLinkDialog();
  if (btn.dataset.action === 'phones') openPhoneDialog();
  if (btn.dataset.action === 'reload') route();
});

route();
