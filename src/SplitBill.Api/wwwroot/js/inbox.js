// 待確認：手機送進來的付款（目前是 LINE Pay），選好群組才會記成費用。還有「手機自動輸入」的設定視窗。
import * as api from './api.js';
import { icon } from './icons.js';
import { $, esc, money, browserTz, toLocalTime, dialog, openDialog } from './ui.js';
import { macroFile, phoneBrowser } from './macrodroid.js';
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

const RESULTS = { added: '新增了一筆待確認', duplicate: '同一則通知送過了，沒有重複新增', ignored: '有連上，但不是付款完成的通知，沒有存下來', test: '測試成功' };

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
          ${keys.map((k) => `<li data-key="${k.id}">${keyRow(k)}</li>`).join('')}
        </ul>` : ''}
      <div class="add-row">
        <select name="kind" aria-label="手機種類"><option>Android</option><option ${/iPhone/.test(navigator.userAgent) ? 'selected' : ''}>iPhone</option></select>
        <input name="name" maxlength="50" placeholder="名稱，例如：我的手機" aria-label="手機名稱" autocomplete="off" required>
        <button type="submit" class="btn btn-primary btn-icon tip-end tip-up" data-tip="新增手機" aria-label="新增手機">${icon('plus')}</button>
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
    const button = ev.target.closest('[data-delete-key], [data-rename-key], [data-test-key]');
    if (!button) return;
    const row = button.closest('li');
    if (button.matches('[data-rename-key]')) return editKeyName(row, keys.find((k) => k.id === row.dataset.key));
    if (button.matches('[data-test-key]')) return testKey(row, keys.find((k) => k.id === row.dataset.key));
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

const lastResult = (k) => k.lastUsedAt ? `${shortTime(k.lastUsedAt)}：${RESULTS[k.lastResult]}` : '還沒收到任何通知';

const keyRow = (k) => `
  <div><div class="name">${esc(k.name)}</div><div class="muted small" data-last>${lastResult(k)}</div></div>
  <button type="button" class="icon-btn tip-end" data-test-key data-tip="測試" aria-label="測試 ${esc(k.name)}">${icon('signal')}</button>
  <button type="button" class="icon-btn tip-end" data-rename-key data-tip="改名稱" aria-label="改 ${esc(k.name)} 的名稱">${icon('pencil')}</button>
  <button type="button" class="icon-btn tip-end" data-delete-key data-tip="刪除，這支手機就不能再送" aria-label="刪除 ${esc(k.name)}">${icon('trash')}</button>`;

// 標題要有「LINE錢包」巨集才會送；內文的「SplitBill 測試」讓伺服器知道不是付款（PaymentNotice.IsTest）
const TEST_NOTICE = { title: 'LINE錢包', body: 'SplitBill 測試，不是真的付款' };

const IPHONE_TEST = '在「捷徑」App 打開收到 LINE 通知的那個自動化，按 ▶ 執行一次。';
const IPHONE_CHECKS = `<ol>
          <li>捷徑問能不能連線時，要選「永遠允許」。</li>
          <li>網址、POST、Authorization 的值要和設定步驟一樣，金鑰不能多空白。</li>
          <li>測試成功但付款沒進來：LINE 的通知要開啟「鎖定畫面」或「通知中心」，自動化要關掉「執行前先確認」。</li>
        </ol>`;

const canNotify = () => /Android/.test(navigator.userAgent) && 'Notification' in window && 'serviceWorker' in navigator;

/** 在手機上跳一則測試通知；回傳收掉它的函式。使用者不允許通知時回 null */
async function showTestNotice() {
  if (await Notification.requestPermission() !== 'granted') return null;
  await navigator.serviceWorker.register('/sw.js');
  const worker = await navigator.serviceWorker.ready;
  const tag = `splitbill-test-${Date.now()}`;   // 每次都不一樣，才會當成新的通知
  await worker.showNotification(TEST_NOTICE.title, { body: TEST_NOTICE.body, tag });
  return async () => (await worker.getNotifications({ tag })).forEach((n) => n.close());
}

/**
 * 測試手機有沒有接通。在手機上按：跳測試通知 → MacroDroid 讀到 → 送回伺服器，這裡等到金鑰有被使用就是通了。
 * 在電腦上按：伺服器沒辦法叫手機跳通知，請使用者到手機上按，這裡一樣會顯示結果。
 * iPhone 的捷徑只看 LINE 的通知，改成在捷徑裡手動執行一次。
 */
async function testKey(row, key) {
  $('.key-test', row)?.remove();
  const onPhone = canNotify();
  const iPhone = /iPhone/.test(navigator.userAgent);
  const browser = phoneBrowser().name;
  row.insertAdjacentHTML('beforeend', `
    <div class="key-test small">
      ${onPhone ? '' : iPhone ? `<p>${IPHONE_TEST}</p>` : `<p>Android：用這支手機打開 SplitBill，在這裡按同一個測試圖示。</p><p>iPhone：${IPHONE_TEST}</p>`}
      <p role="status"></p>
      <details>
        <summary>一直沒收到？</summary>
        ${iPhone ? IPHONE_CHECKS : `<ol>
          <li>MacroDroid 打開「SplitBill：LINE Pay 待確認」，點觸發條件的「通知」，應用程式除了 LINE 也要勾 <b>${onPhone ? browser : '手機的瀏覽器'}</b>。之前匯入的要自己加一次。</li>
          <li>手機設定裡，MacroDroid 要能讀取通知，電池用量設成不受限制。</li>
          <li>只想測網路和金鑰：在那個巨集的 ⋮ 選「測試動作」。</li>
        </ol>`}
      </details>
    </div>`);
  const panel = $('.key-test', row);
  const show = (text, className = 'muted') => {
    const status = $('[role=status]', panel);
    if (status.textContent !== text) status.textContent = text;   // 一樣就不重寫，螢幕閱讀器才不會一直念
    status.className = className;
  };
  // 關掉視窗、改名、再按一次測試，都會讓 panel 離開畫面，就不用再等了
  const waiting = () => panel.isConnected && dialog.open;
  const waitText = onPhone ? '已跳出測試通知，等手機送來…' : '等手機送來…';
  const seconds = onPhone ? 30 : 120;
  let closeNotice;
  try {
    show('準備測試…');
    const before = new Map((await api.listPhoneKeys()).map((k) => [k.id, k.lastUsedAt]));
    if (!waiting()) return;
    if (onPhone) {
      closeNotice = await showTestNotice().catch(() => null);
      if (!closeNotice) return show(`${browser} 不允許 SplitBill 跳通知。到瀏覽器的網站設定允許「通知」，再按一次測試。`, 'warn-text');
    }
    const until = Date.now() + seconds * 1000;
    show(waitText);
    while (waiting()) {
      try {
        const now = await api.listPhoneKeys();
        if (!waiting()) return;
        if (!now.some((k) => k.id === key.id)) return show('這支手機已經被刪除', 'warn-text');
        const used = now.filter((k) => before.has(k.id) && k.lastUsedAt !== before.get(k.id));
        for (const k of used) {
          if (k.id === key.id) Object.assign(key, k);   // 之後改名重畫這一列時用
          const usedRow = row.parentElement.querySelector(`[data-key="${k.id}"]`);
          if ($('[data-last]', usedRow)) $('[data-last]', usedRow).textContent = lastResult(k);
        }
        const mine = used.find((k) => k.id === key.id);
        if (mine) return show(['test', 'ignored'].includes(mine.lastResult) ? '✓ 收到了，手機有接通' : `✓ 收到了：${RESULTS[mine.lastResult]}`, 'ok-text');
        if (onPhone && used.length) return show(`✓ 收到了，不過這支手機用的是另一筆「${used[0].name}」（${lastResult(used[0])}）`, 'ok-text');
        show(waitText);
      } catch (err) {
        if (!(err instanceof api.ApiError)) throw err;
        show(`${err.message}，會再試…`, 'warn-text');
      }
      if (Date.now() > until) {
        $('details', panel).open = true;
        return show(`${seconds} 秒內沒有收到`, 'warn-text');
      }
      await new Promise((resolve) => setTimeout(resolve, 2000));
    }
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;
    show(`沒有開始測試：${err.message}`, 'warn-text');
  } finally {
    closeNotice?.();
  }
}

/** 名稱變成輸入框：Enter 或 ✓ 儲存，Esc 或 ✕ 取消 */
function editKeyName(row, key) {
  row.innerHTML = `
    <div><input maxlength="50" value="${esc(key.name)}" aria-label="手機名稱" autocomplete="off"><span class="field-error" role="alert"></span></div>
    <button type="button" class="icon-btn tip-end" data-save-name data-tip="儲存" aria-label="儲存名稱">${icon('check')}</button>
    <button type="button" class="icon-btn tip-end" data-cancel-name data-tip="取消" aria-label="取消改名">${icon('x')}</button>`;
  const input = $('input', row);
  const save = $('[data-save-name]', row);
  const close = () => {
    row.innerHTML = keyRow(key);
    $('[data-rename-key]', row).focus();
  };
  const submit = async () => {
    const name = input.value.trim();
    if (save.disabled) return;
    if (name === key.name) return close();
    save.disabled = true;
    try {
      await api.renamePhoneKey(key.id, name);
      key.name = name;
      close();
    } catch (err) {
      if (!(err instanceof api.ApiError)) throw err;
      save.disabled = false;
      $('.field-error', row).textContent = err.errors.name?.join('；') ?? `沒有儲存：${err.message}`;
      input.focus();
    }
  };
  save.addEventListener('click', submit);
  $('[data-cancel-name]', row).addEventListener('click', close);
  input.addEventListener('keydown', (ev) => {
    if (ev.isComposing || !['Enter', 'Escape'].includes(ev.key)) return;   // isComposing：注音選字時的 Enter
    ev.preventDefault();   // 不要送出新增手機的表單，也不要關掉整個視窗
    if (ev.key === 'Enter') submit(); else close();
  });
  input.focus();
  input.select();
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
    <li>用手機打開 SplitBill，到「手機自動輸入」按 <span class="ico-inline" role="img" aria-label="測試">${icon('signal')}</span>，看有沒有接通。</li>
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
