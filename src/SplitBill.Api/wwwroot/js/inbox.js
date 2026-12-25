// 待確認：手機送進來的付款（目前是 LINE Pay），選好群組才會記成費用。還有「手機自動輸入」的設定視窗。
import * as api from './api.js';
import { icon } from './icons.js';
import { $, esc, money, browserTz, toLocalTime, dialog, openDialog } from './ui.js';
import { macroFile } from './macrodroid.js';
import { copyField, bindLinkField } from './identity.js';

export const INBOX_CURRENCY = 'TWD';

const shortTime = (iso) => toLocalTime(iso, browserTz).slice(0, 16).replace('T', ' ').replaceAll('-', '/');
export const inboxLabel = (item) => `${item.merchant ?? '（沒有店名）'}${item.amount ? ` ${money(item.amount, INBOX_CURRENCY)}` : ''}`;

/** 總覽最上面的清單。沒有待確認時是空的 */
export const inboxHtml = (items) => items.length === 0 ? '' : `
  <h2 class="month">待確認（${items.length}）</h2>
  <ul class="inbox">
    ${items.map((item) => `
      <li data-inbox="${item.id}">
        <span class="line-pay-icon tip-start" data-tip="LINE Pay 自動偵測">${icon('line-pay')}</span>
        <div>
          <div class="name">${esc(item.merchant ?? '（沒有店名）')}</div>
          <div class="muted small">${shortTime(item.occurredAt).slice(5)} · LINE Pay</div>
          ${item.rawText && !(item.merchant && item.amount) ? `<div class="muted small inbox-raw">${esc(item.rawText)}</div>` : ''}
          <span class="field-error" role="alert"></span>
        </div>
        <span class="amount">${item.amount ? money(item.amount, INBOX_CURRENCY) : '<span class="muted small">沒有金額</span>'}</span>
        <span class="row-actions">
          <button type="button" class="icon-btn" data-record data-tip="記到群組" aria-label="記到群組：${esc(inboxLabel(item))}">${icon('plus')}</button>
          <button type="button" class="icon-btn tip-end" data-skip data-tip="不用分帳" aria-label="不用分帳：${esc(inboxLabel(item))}">${icon('x')}</button>
        </span>
      </li>`).join('')}
  </ul>`;

/** 目前的對話框關好之後再做（接著開另一個）。close 事件會清掉 dialog.onclick，所以要等它發生完 */
function afterClose(next) {
  dialog.addEventListener('close', next, { once: true });
  dialog.close();
}

/** 選要記到哪個群組 */
export function openGroupPicker(item, groups, onPick) {
  const form = openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>記到哪個群組？ <span class="muted small">· ${esc(inboxLabel(item))}</span></h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉">${icon('x')}</button></header>
      ${groups.length ? `<div class="pick-list">${groups.map((g) => `<button type="button" class="nav-item" data-group="${g.id}"><span class="nav-tag" aria-hidden="true">#</span><span class="nav-name">${esc(g.name)}</span></button>`).join('')}</div>`
      : '<p>還沒有群組。先建立一個，這筆會留在待確認。</p>'}
    </form>`, () => true);
  form.addEventListener('click', (ev) => {
    const id = ev.target.closest('[data-group]')?.dataset.group;
    if (id) afterClose(() => onPick(id));
  });
}

// ---------- 手機自動輸入 ----------

const RESULTS = { added: '新增了一筆待確認', duplicate: '同一則通知送過了，沒有重複新增', ignored: '有連上，但不是付款完成的通知，沒有存下來' };

/** 列出自己的手機，新增一支會產生金鑰。金鑰只顯示這一次 */
export async function openPhoneDialog() {
  let keys;
  try {
    keys = await api.listPhoneKeys();
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;
    openDialog(`<form method="dialog" class="form">${head('手機自動輸入')}<p class="field-error">載入失敗：${esc(err.message)}</p></form>`, () => true);
    return;
  }
  const form = openDialog(`
    <form method="dialog" class="form">
      ${head('手機自動輸入')}
      <p>用 LINE Pay 付款後，手機把付款通知送來這裡，變成只有你看得到的「待確認」。你選好群組才會記帳。</p>
      ${keys.length ? `
        <ul class="phone-keys">
          ${keys.map((k) => `
            <li data-key="${k.id}">
              <div><div class="name">${esc(k.name)}</div><div class="muted small">${k.lastUsedAt ? `${shortTime(k.lastUsedAt)}：${RESULTS[k.lastResult]}` : '還沒收到任何通知'}</div></div>
              <button type="button" class="icon-btn tip-end" data-delete-key data-tip="刪除，這支手機就不能再送" aria-label="刪除 ${esc(k.name)}">${icon('trash')}</button>
            </li>`).join('')}
        </ul>` : ''}
      <div class="add-row">
        <select name="kind" aria-label="手機種類"><option>Android</option><option ${/iPhone/.test(navigator.userAgent) ? 'selected' : ''}>iPhone</option></select>
        <input name="name" maxlength="50" placeholder="名稱，例如：我的手機" aria-label="手機名稱" autocomplete="off" required>
        <button type="submit" class="btn btn-primary btn-icon tip-end" data-tip="新增手機" aria-label="新增手機">${icon('plus')}</button>
      </div>
      <span class="field-error" data-error="name"></span>
      <p class="field-error" data-error="_form" role="alert"></p>
    </form>`, async () => {
    const kind = form.elements.kind.value;
    const key = await api.createPhoneKey(form.elements.name.value);
    if (form.isConnected && dialog.open) afterClose(() => showNewKey(key, kind));
    return false;
  });
  form.addEventListener('click', async (ev) => {
    const button = ev.target.closest('[data-delete-key]');
    if (!button) return;
    const row = button.closest('li');
    button.disabled = true;
    try {
      await api.deletePhoneKey(row.dataset.key);
      row.remove();
    } catch (err) {
      if (!(err instanceof api.ApiError)) throw err;
      button.disabled = false;
      $('[data-error="_form"]', form).textContent = `沒有刪除：${err.message}`;
    }
  });
}

const head = (title) => `<header class="dialog-head"><h2>${title}</h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉" formnovalidate>${icon('x')}</button></header>`;

function showNewKey(key, kind) {
  const url = key.inboxUrl;
  const iPhone = kind === 'iPhone';
  const form = openDialog(`
    <form method="dialog" class="form">
      ${head(`設定「${esc(key.name)}」`)}
      ${/\/\/(localhost|127\.)/.test(url) ? '<p class="small warn-text">這台伺服器還沒設定對外網址（PUBLIC_URL），手機連不到 localhost。</p>' : ''}
      ${iPhone ? iPhoneSteps(url, key.token) : androidSteps(url, key.token)}
      <p class="small"><strong>金鑰只顯示這一次</strong>，設定好再關掉；忘了就刪掉這支手機再新增。不要傳給別人（拿到的人能新增你的待確認，但看不到也改不了任何帳）。</p>
    </form>`, () => true);
  form.querySelectorAll('section').forEach(bindLinkField);
  if (iPhone) return;
  const file = URL.createObjectURL(new Blob([macroFile(url, key.token)], { type: 'application/octet-stream' }));
  $('[data-macro]', form).href = file;
  dialog.addEventListener('close', () => setTimeout(() => URL.revokeObjectURL(file), 60_000), { once: true });   // 下載可能還在進行
}

const urlField = (url) => `<section>${copyField(url, '網址')}</section>`;
const keyField = (token) => `<section>${copyField(`Bearer ${token}`, 'Authorization 的值')}</section>`;

const androidSteps = (url, token) => `
  <ol class="steps">
    <li>在 Android 手機安裝 <a href="https://play.google.com/store/apps/details?id=com.arlosoft.macrodroid" target="_blank" rel="noopener">MacroDroid</a>。</li>
    <li>下載設定檔，網址和金鑰都填好了：
      <a class="btn btn-primary btn-icon tip-end" data-macro download="SplitBill.macro" data-tip="下載設定檔" aria-label="下載設定檔">${icon('download')}</a></li>
    <li>打開 MacroDroid → 首頁的「匯出/匯入」→ 匯入的「儲存空間」→ 選「下載」裡的 SplitBill.macro，按 ✓ 儲存。不要直接點檔案，手機可能會用別的 App 開。</li>
    <li>照它的提示允許讀取通知。</li>
  </ol>
  <details>
    <summary class="small muted">匯入不成功？自己填</summary>
    <p class="small muted">觸發：收到 LINE 的通知，內容包含「LINE錢包」。動作：HTTP 請求，POST，內容類型 text/plain，內容依序放通知標題、通知文字，中間換行。標頭名稱是 Authorization。</p>
    ${urlField(url)}${keyField(token)}
  </details>`;

// iPhone 沒辦法給填好的檔案：捷徑檔要由 Apple 的裝置簽署才能匯入
const iPhoneSteps = (url, token) => `
  <p class="small muted">需要 iOS 27 以上。各版本的選單名稱可能略有不同。</p>
  <ol class="steps">
    <li>「捷徑」App → 新增自動化 → <b>收到通知</b> → App 選 <b>LINE</b> → 加入過濾條件：<b>標題</b>包含 <b>LINE錢包</b>。</li>
    <li>加入動作「<b>取得 URL 內容</b>」，URL 貼上：${urlField(url)}</li>
    <li>展開那個動作，方法選 <b>POST</b>，加一個標頭，名稱 <b>Authorization</b>，值貼上：${keyField(token)}</li>
    <li>要求內文選 <b>JSON</b>，加兩個「文字」欄位：<b>title</b> 放「通知」的標題，<b>text</b> 放「通知」的內文。</li>
    <li>關掉「執行前先確認」，並允許鎖定時執行。</li>
    <li>按 ▶ 試跑一次，問能不能連線時選「永遠允許」。</li>
  </ol>
  <p class="small muted">LINE 的通知要開啟「鎖定畫面」或「通知中心」，只開橫幅不會觸發。</p>`;
