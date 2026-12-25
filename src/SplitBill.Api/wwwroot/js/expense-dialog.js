// 「新增費用」對話框：拍收據（或選照片）自動帶入，也可以直接手動填。
//
// 收據：上傳後伺服器先讀電子發票 QR Code（金額、日期），再用電腦上的 Ollama 讀店名和時間補上。
// 一張照片可以有好幾張發票，一張記一筆：送出後對話框留著，自動換下一張。
//
// opId 規則：
//   * 第一次送出時由瀏覽器產生。
//   * 沒有成功（網路錯誤、伺服器 5xx、沒收到回應）時，內容沒改就沿用同一個 opId 重送；
//     伺服器會回第一次的結果，不會記成兩筆。
//   * 內容改了就換新的 opId（同 opId 不同內容，伺服器會回 409）。
//   * 存在 sessionStorage，重新整理頁面後填一樣的內容重送也是同一個 opId。
import * as api from './api.js';
import { icon, setIcon } from './icons.js';
import { $, esc, money, currencySymbol, avatar, activeMembers, browserTz, dialog, openDialog } from './ui.js';

const PENDING_KEY = 'splitbill.pendingOp';
const RECEIPT_TZ = 'Asia/Taipei';      // 電子發票上印的是台灣時間；台灣沒有日光節約時間，固定 +08:00
const RECEIPT_OFFSET = '+08:00';
const RECEIPT_CURRENCY = 'TWD';
const MAX_PHOTO_BYTES = 10 * 1024 * 1024;
const RECEIPT_HINT = '自動帶入金額、店名、時間；一張照片可以拍好幾張發票';
const READING = '正在讀店名和時間（電腦上的 AI，第一次可能要一兩分鐘）…';

// crypto.randomUUID 只在 secure context（https 或 localhost）才有；手機用 http://區網IP 開時是 undefined。
// getRandomValues 沒有這個限制，用它組 UUID v4（RFC 9562）。
function newUuid() {
  if (crypto.randomUUID) return crypto.randomUUID();
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = (b[6] & 0x0f) | 0x40;   // version 4
  b[8] = (b[8] & 0x3f) | 0x80;   // variant 10
  const h = [...b].map((x) => x.toString(16).padStart(2, '0')).join('');
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

const pendingOp = {
  load() { try { return JSON.parse(sessionStorage.getItem(PENDING_KEY)); } catch { return null; } },
  save(op) { sessionStorage.setItem(PENDING_KEY, JSON.stringify(op)); },
  clear() { sessionStorage.removeItem(PENDING_KEY); },
};

// 預覽用，規則和後端 EvenSplit 相同：除不盡的餘數給付款人（有參與時），否則給 member_id 最小的參與者。
// 小寫 UUID 字串的排序和 PostgreSQL 的 uuid 排序一致。
function evenSplit(amount, participantIds, payerId) {
  const ordered = [...participantIds].sort();
  const base = Math.floor(amount / ordered.length);
  const remainderTo = ordered.includes(payerId) ? payerId : ordered[0];
  return ordered.map((id) => ({ memberId: id, share: id === remainderTo ? base + (amount % ordered.length) : base }));
}

const el = (tag, props = {}, ...children) => {
  const node = Object.assign(document.createElement(tag), props);
  node.append(...children);
  return node;
};

/** onRecorded(expense)：每記好一筆呼叫一次（一張照片多張發票時會呼叫好幾次）。 */
export function openExpenseDialog(group, onRecorded) {
  const form = openDialog(formHtml(group), submit);
  const field = (name) => form.elements.namedItem(name);
  const receiptInputs = [...form.querySelectorAll('.receipt-pick input')];

  // receipt：上傳後的收據；invoiceKey：目前這筆對應照片裡的哪張發票；doneKeys：這張照片已經記好的發票
  // autofill：自動帶入的欄位值（欄位名稱 → 值）。使用者改過的欄位不再覆蓋，拿掉收據時只清自動帶入的值
  let receipt = null;
  let receiptView = {};
  let invoiceKey = null;
  let doneKeys = new Set();
  let autofilled = {};

  for (const input of receiptInputs) {
    input.addEventListener('change', () => { if (input.files[0]) upload(input.files[0]); });
  }
  form.addEventListener('input', refresh);
  dialog.onclick = (ev) => {
    const action = ev.target.closest('[data-action]')?.dataset.action;
    if (action === 'toggle-all') {
      const boxes = [...form.querySelectorAll('[name=participantIds]')];
      const allOn = boxes.every((b) => b.checked);
      boxes.forEach((b) => (b.checked = !allOn));
      refresh();
    } else if (action === 'remove-receipt') {
      removeReceipt();
    }
  };

  // ---------- 表單 ----------

  function readForm() {
    const data = new FormData(form);
    const description = String(data.get('description')).trim();
    const local = String(data.get('occurredAt'));   // 2026-11-01T10:38 或 2026-11-01T10:38:51，留空 = 送出的時間
    const time = receipt
      ? { occurredAt: (local.length === 16 ? `${local}:00` : local) + RECEIPT_OFFSET, occurredTz: RECEIPT_TZ }
      : { occurredAt: local && new Date(local).toISOString(), occurredTz: browserTz };
    if (!local) delete time.occurredAt;
    return {
      payerId: String(data.get('payerId')),
      amount: Number(String(data.get('amount')).replace(/,/g, '')),
      participantIds: data.getAll('participantIds').map(String).sort(),
      ...time,
      ...(description ? { description } : {}),
      ...(receipt ? { receiptId: receipt.id } : {}),
    };
  }

  const contentKey = (expense) => JSON.stringify({ groupId: group.id, ...expense });

  // 每次內容有變就更新：每人分攤預覽、送出按鈕是「儲存」還是「重送」
  function refresh() {
    updateSplitPreview(form, group);
    const pending = pendingOp.load();
    const isRetry = !!pending && pending.key === contentKey(readForm());
    $('[data-op-info]', form).textContent = isRetry ? '上次沒有收到確認，重送不會記成兩筆' : `時區 ${receipt ? RECEIPT_TZ : browserTz}`;
    const button = $('[data-submit]', form);
    const want = isRetry ? 'retry' : 'check';
    if (button.dataset.icon !== want) setIcon(button, want, isRetry ? '重送' : '儲存');
  }

  async function submit() {
    setStatus('');
    const expense = readForm();
    if (!Number.isInteger(expense.amount) || expense.amount <= 0) throw new api.ApiError(400, '', { amount: ['請輸入正整數金額'] });
    if (expense.participantIds.length === 0) throw new api.ApiError(400, '', { participantIds: ['至少選一位參與者'] });

    const key = contentKey(expense);
    const pending = pendingOp.load();
    const opId = pending?.key === key ? pending.opId : newUuid();
    pendingOp.save({ opId, key });

    let recorded;
    try {
      recorded = (await api.createExpense(group.id, { opId, ...expense })).expense;
    } catch (err) {
      if (err.status === 409) {
        pendingOp.clear();   // 正常流程不會發生：同 opId 已用在別的內容上
        throw new api.ApiError(409, '這個操作編號已經用在別的內容上，請再按一次儲存。');
      }
      if (err.status === 0 || err.status >= 500) {
        // 不知道伺服器有沒有記錄，保留 opId 讓使用者重送
        refresh();
        throw new api.ApiError(err.status, `沒有收到確認（${err.message}），不確定有沒有記錄成功。請按「重送」，不會記成兩筆。`);
      }
      throw err;
    }
    pendingOp.clear();
    onRecorded(recorded);

    const next = receipt ? markCurrentInvoiceDone() : -1;
    if (next < 0) return true;
    // 同一張照片還有沒記的發票：留著照片，換下一張（付款人、參與者不變）
    selectInvoice(next);
    setStatus(`已記錄 ${money(recorded.amount, recorded.currency)}。接著記第 ${next + 1} 張發票（共 ${receipt.invoices.length} 張），確認後再儲存。`);
    form.scrollIntoView({ block: 'start' });
    return false;
  }

  function setStatus(text) { $('[data-status]', form).textContent = text; }

  // ---------- 自動帶入 ----------

  // 欄位是空的、或還是上次自動帶入的值，才覆蓋（使用者自己改過就不動）。
  // force：換到另一張發票，整組換成那張的值（沒有的欄位清空）
  function autofill(name, value, force) {
    const input = field(name);
    if (!force && (value == null || value === '' || (input.value !== '' && input.value !== autofilled[name]))) return;
    input.value = value ?? '';
    autofilled[name] = input.value;   // 存瀏覽器正規化後的值（datetime-local 可能把 :00 秒省略）
  }

  function fillFromInvoice(force) {
    const index = currentIndex();
    const s = index >= 0 ? receipt.invoices[index].summary : null;
    const sameCurrency = group.currency === RECEIPT_CURRENCY;
    autofill('amount', sameCurrency ? s?.totalAmount?.toString() : null, force);
    autofill('description', s?.merchantName, force);
    const hint = $('[data-time-hint]', form);
    if (s?.issuedAt) {
      autofill('occurredAt', s.issuedAt.slice(0, 19), force);
      hint.textContent = '已帶入收據上的時間';
    } else if (s?.issuedOn) {
      autofill('occurredAt', `${s.issuedOn}T12:00:00`, force);
      hint.textContent = receiptView.reading ? '先帶入發票日期，時間讀好後會更新' : '收據上沒讀到時間，先填 12:00，請自己調整';
    } else {
      autofill('occurredAt', null, force);
      hint.textContent = TIME_HINT;
    }
    refresh();
  }

  function clearAutofilled() {
    for (const [name, value] of Object.entries(autofilled)) if (field(name).value === value) field(name).value = '';
    autofilled = {};
  }

  function removeReceipt() {
    clearAutofilled();
    receipt = null;
    receiptView = {};
    invoiceKey = null;
    doneKeys = new Set();
    $('.receipt-card', form).hidden = true;
    $('[data-error="receiptId"]', form).textContent = '';
    $('[data-time-hint]', form).textContent = TIME_HINT;
    setStatus('');
    refresh();
  }

  // ---------- 上傳收據 ----------

  function setUploading(uploading) {
    for (const input of receiptInputs) {
      input.disabled = uploading;
      input.closest('label').classList.toggle('is-disabled', uploading);
      if (!uploading) input.value = '';   // 讓同一個檔案可以再選一次
    }
    $('[data-submit]', form).disabled = uploading;   // 還沒傳完就送出，收據會漏掉
    $('[data-receipt-hint]', form).textContent = uploading ? '上傳中，正在讀 QR Code…' : RECEIPT_HINT;
  }

  async function upload(file) {
    const error = $('[data-error="receiptId"]', form);
    setStatus('');
    error.textContent = '';
    // 有些 Android 相簿會直接給 HEIC；iPhone 上傳時會自己轉 JPEG
    if (/^image\/hei[cf]/i.test(file.type) || /\.hei[cf]$/i.test(file.name)) {
      error.textContent = '不支援 HEIC 照片，請改用「拍照」，或在相機設定改存 JPEG';
      return;
    }
    if (file.size > MAX_PHOTO_BYTES) {
      error.textContent = '照片不能超過 10 MB';
      return;
    }
    setUploading(true);
    try {
      const uploaded = await api.uploadReceipt(group.id, file);
      if (uploaded.textRead) showReceipt(uploaded);
      else readText(uploaded);   // 不等它：店名和時間讀好再補上
    } catch (err) {
      const retryHint = err.status === 0 ? '（可以直接再選一次同一張照片，不會存成兩份）' : '';
      error.textContent = `上傳失敗：${err.message}${retryHint}`;
    } finally {
      setUploading(false);
    }
  }

  async function readText(uploaded) {
    showReceipt(uploaded, { reading: true });
    try {
      const updated = await api.readReceiptText(group.id, uploaded.id);
      if (receipt?.id === uploaded.id) showReceipt(updated);
    } catch (err) {
      if (receipt?.id === uploaded.id) showReceipt(receipt, { textError: err.message });
    }
  }

  // ---------- 照片裡的發票 ----------

  // 發票的識別：發票號碼；文字和 QR 都沒讀到號碼時用位置
  function keyOf(invoice, i) { return invoice.summary.invoiceNumber ?? `#${i}`; }
  function currentIndex() { return receipt.invoices.findIndex((inv, i) => keyOf(inv, i) === invoiceKey); }

  // 收到（或更新了）收據：同一張照片時保留目前選的發票和已記好的；換照片就從頭來
  function showReceipt(next, view = {}) {
    if (receipt?.id !== next.id) {
      clearAutofilled();   // 上一張照片帶入的值不能留下來
      doneKeys = new Set();
      invoiceKey = null;
    }
    receipt = next;
    receiptView = view;
    if (currentIndex() < 0) {
      // 還沒選、或選的那張不見了（照片文字讀完後重新排過）：選第一張還沒記的
      const first = receipt.invoices.findIndex((inv, i) => !doneKeys.has(keyOf(inv, i)));
      invoiceKey = first >= 0 ? keyOf(receipt.invoices[first], first) : null;
    }
    renderReceipt();
    fillFromInvoice(false);
  }

  function selectInvoice(index) {
    invoiceKey = keyOf(receipt.invoices[index], index);
    renderReceipt();
    fillFromInvoice(true);
  }

  // 回傳下一張還沒記的發票位置（從目前這張往後找，再從頭找），沒有了回 -1
  function markCurrentInvoiceDone() {
    if (invoiceKey) doneKeys.add(invoiceKey);
    const positions = [...receipt.invoices.keys()];
    const after = currentIndex() + 1;
    return [...positions.slice(after), ...positions.slice(0, after)]
      .find((i) => !doneKeys.has(keyOf(receipt.invoices[i], i))) ?? -1;
  }

  // 一律用文字節點，不用 innerHTML：店名、品項來自照片
  function renderReceipt() {
    const { reading = false, textError = null } = receiptView;
    $('.receipt-card', form).hidden = false;
    $('.receipt-card img', form).src = receipt.photoUrl;
    $('.receipt-card a', form).href = receipt.photoUrl;

    const info = $('.receipt-info', form);
    info.replaceChildren();
    const line = (text, className = '', tag = 'span') => info.append(el(tag, { textContent: text, className }));
    const showTextError = () => { if (textError) line(`照片文字辨識失敗：${textError}`, 'warn'); };

    const { invoices } = receipt;
    const index = currentIndex();
    const several = invoices.length > 1;

    // 好幾張：先列出全部（一張一行），點了切換；下面是目前這張的明細
    if (several) {
      const done = invoices.filter((inv, i) => doneKeys.has(keyOf(inv, i))).length;
      line(`這張照片有 ${invoices.length} 張發票，一張記一筆${done ? `（已記 ${done} 張）` : ''}`, '', 'strong');
      info.append(el('ul', { className: 'invoice-list' }, ...invoices.map((inv, i) => {
        const s = inv.summary;
        const button = el('button', { type: 'button' },
          el('span', { textContent: `${i + 1}.` }),
          el('span', { className: 'name', textContent: s.merchantName ?? (s.sellerBan ? `統編 ${s.sellerBan}` : s.invoiceNumber ?? '（沒讀到）') }),
          el('span', { className: 'amt', textContent: s.totalAmount != null ? money(s.totalAmount, RECEIPT_CURRENCY) : '' }));
        button.setAttribute('aria-current', String(i === index));
        button.classList.toggle('is-done', doneKeys.has(keyOf(inv, i)));
        button.addEventListener('click', () => { setStatus(''); selectInvoice(i); });
        return el('li', {}, button);
      })));
      if (reading) line(READING, 'reading');
      showTextError();
      if (index >= 0) line(`第 ${index + 1} 張：`, 'muted');
    }

    if (index < 0) {
      if (several) return;
      if (reading) line(READING, 'reading');
      else line('沒有讀到發票資訊，請手動輸入。照片仍會附在這筆費用上。', 'muted');
      showTextError();
      return;
    }

    const { eInvoice, summary: s } = invoices[index];

    // 店名：QR Code 裡沒有，來自照片文字；讀不到就顯示統編讓使用者自己填
    if (s.merchantName) line(s.merchantName, '', 'strong');
    else if (!reading) line(`店名沒讀到，請自己填${s.sellerBan ? `（賣方統編 ${s.sellerBan}）` : ''}`, '', 'strong');
    else if (!several) line(READING, 'reading');
    if (!several) showTextError();

    // 日期和時間各自不換行；畫面太窄時時間整段換到下一行（不會從日期的「-」中間斷開）
    const facts = [
      ['發票號碼', s.invoiceNumber],
      ['開立時間', s.issuedAt ? s.issuedAt.slice(0, 19).split('T') : s.issuedOn],
      ['賣方統編', s.sellerBan],
      ['總計', s.totalAmount != null ? money(s.totalAmount, RECEIPT_CURRENCY) : null],
    ].filter(([, value]) => value);
    if (facts.length) {
      info.append(el('dl', { className: 'receipt-facts' }, ...facts.flatMap(([label, value]) => [
        el('dt', { textContent: label }),
        el('dd', {}, ...[value].flat().flatMap((part, i) => [...(i ? [' '] : []), el('span', { textContent: part })])),
      ])));
    }
    if (s.source === 'text') line('QR Code 讀不到，以上是照片文字辨識的結果，請核對', 'warn');

    if (eInvoice) {
      if (eInvoice.items.length) {
        info.append(el('ul', {}, ...eInvoice.items.map((it) =>
          el('li', { textContent: `${it.name} × ${it.quantity}　${it.unitPrice.toLocaleString('zh-TW')}` }))));
        if (!eInvoice.itemsComplete) line('品項可能不完整（QR Code 只放得下部分品項）', 'muted');
      }
      for (const w of eInvoice.warnings) line(w, 'warn');
    }
    for (const w of s.warnings) line(w, 'warn');
    if (doneKeys.has(invoiceKey)) line('這張已經記過了；再儲存會多記一筆', 'warn');

    const sameCurrency = group.currency === RECEIPT_CURRENCY;
    if (s.totalAmount != null && !sameCurrency) line(`發票金額是台幣，這個群組用 ${group.currency}，請自己換算後填金額`, 'warn');
    const filled = [s.totalAmount != null && sameCurrency && '金額', s.merchantName && '店名', (s.issuedAt || s.issuedOn) && '時間'].filter(Boolean);
    if (filled.length) line(`已帶入${filled.join('、')}，可以再修改`, 'muted');
  }

  refresh();
}

const TIME_HINT = '留空 = 儲存的時間';

function formHtml(group) {
  const members = activeMembers(group);
  // 檔案 input 包在 label 裡、用 sr-only 藏起來（不是 display:none），手機瀏覽器才一定會開選擇器
  return `
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>新增費用 <span class="muted small">· ${esc(group.name)}</span></h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉" formnovalidate>${icon('x')}</button></header>
      <p class="status-ok" data-status role="status"></p>
      <fieldset>
        <legend>收據（選填）</legend>
        <div class="receipt-pick">
          <label class="btn btn-secondary btn-icon tip-start" data-tip="拍照">${icon('camera')}<input class="sr-only" type="file" accept="image/*" capture="environment" aria-label="拍照"></label>
          <label class="btn btn-secondary btn-icon" data-tip="選照片">${icon('image')}<input class="sr-only" type="file" accept="image/*" aria-label="選照片"></label>
          <span class="muted small" data-receipt-hint>${RECEIPT_HINT}</span>
        </div>
        <div class="receipt-card" hidden>
          <a data-photo><img alt="放大收據照片"></a>
          <div class="receipt-info"></div>
          <button type="button" class="icon-btn tip-end" data-action="remove-receipt" data-tip="不用這張收據" aria-label="不用這張收據">${icon('x')}</button>
        </div>
        <span class="field-error" data-error="receiptId"></span>
      </fieldset>
      <div class="hero-fields">
        <input name="description" maxlength="100" autocomplete="off" placeholder="說明，例如：晚餐（選填）" aria-label="說明">
        <span class="field-error" data-error="description"></span>
        <div class="money-input"><span>${esc(currencySymbol(group.currency).trim())}</span><input name="amount" inputmode="numeric" pattern="[0-9,]*" autocomplete="off" placeholder="0" aria-label="金額" required></div>
        <span class="field-error" data-error="amount"></span>
      </div>
      <div class="row">
        <label>付款人
          <select name="payerId">${members.map((m) => `<option value="${m.id}">${esc(m.displayName)}</option>`).join('')}</select>
          <span class="field-error" data-error="payerId"></span>
        </label>
        <label>消費時間
          <input type="datetime-local" name="occurredAt" step="1">
          <span class="muted small" data-time-hint>${TIME_HINT}</span>
          <span class="field-error" data-error="occurredAt"></span>
        </label>
      </div>
      <fieldset>
        <legend>平均分攤給 <button type="button" class="icon-btn icon-btn-sm" data-action="toggle-all" data-tip="全選 / 全不選" aria-label="全選 / 全不選">${icon('list-checks')}</button></legend>
        <div class="participants">
          ${members.map((m) => `
            <label class="check"><input type="checkbox" name="participantIds" value="${m.id}" checked>${avatar(m.displayName, 'sm')}<span>${esc(m.displayName)}</span><span class="share" data-share="${m.id}"></span></label>`).join('')}
        </div>
        <span class="field-error" data-error="participantIds"></span>
      </fieldset>
      <p class="split-note muted small" data-split-note></p>
      <p class="field-error" data-error="_form" role="alert"></p>
      <footer class="dialog-foot">
        <span class="muted small" data-op-info></span>
        <button type="submit" value="cancel" class="btn btn-ghost btn-icon tip-up" formnovalidate data-tip="取消" aria-label="取消">${icon('x')}</button>
        <button type="submit" class="btn btn-orange btn-icon tip-up tip-end" data-submit data-icon="check" data-tip="儲存" aria-label="儲存">${icon('check')}</button>
      </footer>
    </form>`;
}

function updateSplitPreview(form, group) {
  const data = new FormData(form);
  const amount = Number(String(data.get('amount') ?? '').replace(/,/g, ''));
  const payerId = String(data.get('payerId'));
  const ids = data.getAll('participantIds').map(String);
  form.querySelectorAll('[data-share]').forEach((node) => (node.textContent = ''));
  const note = $('[data-split-note]', form);

  if (!Number.isInteger(amount) || amount <= 0 || ids.length === 0) {
    note.textContent = ids.length === 0 ? '至少要選一位參與者。' : '輸入金額後會顯示每人分攤。';
    return;
  }
  const shares = evenSplit(amount, ids, payerId);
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
