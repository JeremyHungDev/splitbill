// 「新增費用」對話框：拍收據（或選照片）自動帶入，也可以直接手動填。「修改費用」用同一個表單，但不能換收據。
//
// 收據：上傳後伺服器先讀電子發票 QR Code（金額、日期），再用電腦上的 Ollama 讀店名和時間補上。
// 一張照片可以有好幾張發票，一張記一筆：送出後對話框留著，自動換下一張。
import * as api from './api.js';
import { icon, setIcon } from './icons.js';
import { sendOnce } from './send-once.js';
import { INBOX_CURRENCY } from './inbox.js';
import { $, esc, money, paidText, currencyName, currencyOptions, rateText, parseNumber, avatar, activeMembers, browserTz, currencyTz, tzName, toLocalTime, fromLocalTime, dialog, openDialog } from './ui.js';

const MAX_PHOTO_BYTES = 10 * 1024 * 1024;
const RECEIPT_HINT = '自動帶入金額、店名、時間；一張照片可以拍好幾張發票';
const READING = '正在讀店名和時間（電腦上的 AI，第一次可能要一兩分鐘）…';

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

/**
 * onRecorded(expense)：每記好一筆呼叫一次（一張照片多張發票時會呼叫好幾次）。
 * existing：要修改的費用，沒有就是新增。onStale：別人先改過了（或待確認已經處理過了），畫面要更新
 * inboxItem：由待確認記帳，先帶入店名、金額、時間；都可以改，也可以再加收據
 */
export function openExpenseDialog(group, onRecorded, { existing, onStale, inboxItem } = {}) {
  const once = sendOnce(existing ? 'expense-edit' : 'expense');
  const form = openDialog(formHtml(group, existing), submit);
  const field = (name) => form.elements.namedItem(name);
  const receiptInputs = [...form.querySelectorAll('.receipt-pick input')];

  // receipt：上傳後的收據；invoiceKey：目前這筆對應照片裡的哪張發票；doneKeys：這張照片已經記好的發票
  // autofill：自動帶入的欄位值（欄位名稱 → 值）。使用者改過的欄位不再覆蓋，拿掉收據時只清自動帶入的值
  let receipt = null;
  let receiptView = {};
  let invoiceKey = null;
  let doneKeys = new Set();
  let autofilled = {};
  let filledRate = null;             // 自動帶入的匯率；使用者改過就不再覆蓋
  let rateDate = null;               // 帶入的是哪一天的匯率，消費日期改了要重查
  let rateRequest = 0;
  let inboxItemId = inboxItem?.id;   // 記好一筆就清掉：同一張照片接著記的其他發票和它無關

  for (const input of receiptInputs) {
    input.addEventListener('change', () => { if (input.files[0]) upload(input.files[0]); });
  }
  if (inboxItem) {
    autofillAmount(inboxItem.amount, INBOX_CURRENCY);
    autofill('description', inboxItem.merchant);
    autofill('occurredAt', toLocalTime(inboxItem.occurredAt, browserTz));
    $('[data-time-hint]', form).textContent = '已帶入付款時間';
  }
  field('currency').addEventListener('change', currencyChanged);
  form.addEventListener('input', refresh);
  const unchangedTime = existing && field('occurredAt').value;   // 瀏覽器正規化後的值，用來判斷時間有沒有改
  const original = existing && JSON.stringify(readForm());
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
    const time = existing ? editedTime(local) : { occurredAt: local && toInstant(local, timeZone()), occurredTz: timeZone() };
    if (!local && !existing) delete time.occurredAt;
    return {
      payerId: String(data.get('payerId')),
      ...(isForeign()
        ? { foreign: { currency: field('currency').value, amount: parseNumber(data.get('amount')), rate: parseNumber(data.get('rate')) } }
        : { amount: parseNumber(data.get('amount')) }),
      participantIds: data.getAll('participantIds').map(String).sort(),
      ...time,
      ...(description ? { description } : {}),
      ...(receipt || existing?.receiptId ? { receiptId: receipt?.id ?? existing.receiptId } : {}),
      ...(inboxItemId ? { inboxItemId } : {}),
    };
  }

  // 消費時間是哪個時區的：修改時維持原本的；收據看幣別（日圓 → 日本時間）；其他是這台裝置的
  function timeZone() {
    if (existing) return existing.occurredTz;
    const index = receipt ? currentIndex() : -1;
    return index >= 0 ? currencyTz(receipt.invoices[index].summary.currency) : browserTz;
  }

  function toInstant(local, tz) { return fromLocalTime(local.length === 16 ? `${local}:00` : local, tz); }

  // 沒動過就照原樣送回去（畫面只到秒，重新換算會少掉零頭）；時區一律維持原本的
  function editedTime(local) {
    const occurredAt = local === unchangedTime ? existing.occurredAt
      : local && toInstant(local, existing.occurredTz);
    return { occurredAt, occurredTz: existing.occurredTz };
  }

  function content(expense) {
    return { groupId: group.id, ...expense, ...(existing ? { id: existing.id, version: existing.version } : {}) };
  }

  // 每次內容有變就更新：每人分攤預覽、送出按鈕是「儲存」還是「重送」
  function refresh() {
    if (isForeign() && filledRate !== null && field('rate').value === filledRate && field('occurredAt').value.slice(0, 10) !== rateDate) loadRate();
    const amount = convertedAmount();
    $('[data-converted]', form).textContent = isForeign() && amount > 0 ? `= ${money(amount, group.currency)}` : '';
    if (filledRate !== null && field('rate').value !== filledRate) $('[data-rate-hint]', form).textContent = '自己填的匯率，只用在這一筆';
    updateSplitPreview(form, group, amount);
    const isRetry = once.isRetry(content(readForm()));
    $('[data-op-info]', form).textContent = isRetry ? '上次沒有收到確認，重送不會記成兩筆' : '';
    const tz = $('[data-tz]', form);
    tz.textContent = tzName(timeZone());
    tz.classList.toggle('is-other', tz.textContent !== tzName(browserTz));   // 和這台裝置不同時比較顯眼
    const button = $('[data-submit]', form);
    const want = isRetry ? 'retry' : 'check';
    if (button.dataset.icon !== want) setIcon(button, want, isRetry ? '重送' : '儲存');
  }

  async function submit() {
    setStatus('');
    const expense = readForm();
    if (expense.foreign) {
      const { amount, rate } = expense.foreign;
      if (!(amount > 0)) throw new api.ApiError(400, '', { amount: ['請輸入金額'] });
      if (!(rate > 0)) throw new api.ApiError(400, '', { rate: ['請填匯率'] });
    } else if (!Number.isInteger(expense.amount) || expense.amount <= 0) {
      throw new api.ApiError(400, '', { amount: ['請輸入正整數金額'] });
    }
    if (expense.participantIds.length === 0) throw new api.ApiError(400, '', { participantIds: ['至少選一位參與者'] });

    if (existing && JSON.stringify(expense) === original && !once.isRetry(content(expense))) return true;   // 什麼都沒改

    let recorded;
    try {
      recorded = await once.send(content(expense), async (opId) => existing
        ? api.updateExpense(group.id, existing.id, { opId, version: existing.version, ...expense })
        : (await api.createExpense(group.id, { opId, ...expense })).expense);
    } catch (err) {
      refresh();
      if (err.status === 409) onStale?.();
      throw err;
    }
    onRecorded(recorded);
    if (!existing) rememberCurrency(group, field('currency').value);
    inboxItemId = undefined;

    const next = receipt ? markCurrentInvoiceDone() : -1;
    if (next < 0) return true;
    // 同一張照片還有沒記的發票：留著照片，換下一張（付款人、參與者不變）
    selectInvoice(next);
    setStatus(`已記錄 ${paidText(recorded)}。接著記第 ${next + 1} 張發票（共 ${receipt.invoices.length} 張），確認後再儲存。`);
    form.scrollIntoView({ block: 'start' });
    return false;
  }

  function setStatus(text) { $('[data-status]', form).textContent = text; }

  // ---------- 幣別和匯率 ----------

  function isForeign() { return field('currency').value !== group.currency; }

  // 換算成結算幣別（預覽用，實際以伺服器算的為準）；toPrecision 先去掉浮點數的零頭
  function convertedAmount() {
    const amount = parseNumber(field('amount').value);
    return isForeign() ? Math.round(Number((amount * parseNumber(field('rate').value)).toPrecision(14))) : amount;
  }

  function showCurrency() {
    const foreign = isForeign();
    $('.rate-row', form).hidden = !foreign;
    $('[data-rate-unit]', form).textContent = `1 ${currencyName(field('currency').value)} =`;
    const amount = field('amount');
    amount.inputMode = foreign ? 'decimal' : 'numeric';   // 結算幣別只記整數，其他幣別可以有兩位小數
    amount.pattern = foreign ? '[0-9,]*[.]?[0-9]{0,2}' : '[0-9,]*';
  }

  function currencyChanged() {
    showCurrency();
    filledRate = null;
    field('rate').value = '';
    $('[data-rate-hint]', form).textContent = '';
    $('[data-error="rate"]', form).textContent = '';
    rateRequest++;
    if (existing?.foreign?.currency === field('currency').value) field('rate').value = rateText(existing.foreign.rate);
    else if (isForeign()) loadRate();
    if (receipt) renderReceipt();
    refresh();
  }

  async function loadRate() {
    const mine = ++rateRequest;
    const currency = field('currency').value;
    const hint = $('[data-rate-hint]', form);
    rateDate = field('occurredAt').value.slice(0, 10);
    hint.textContent = '查匯率…';
    let text;
    let rate = null;
    try {
      const found = await api.getRate(group.id, currency, rateDate);
      rate = rateText(found.rate);
      text = found.source === 'group' ? '群組訂的匯率，可以改' : `${found.date.slice(5).replace('-', '/')} 的市場匯率，可以改`;
    } catch (err) {
      if (!(err instanceof api.ApiError)) throw err;
      text = '查不到匯率，請自己填';
    }
    if (mine !== rateRequest) return;   // 等的時候又換了幣別或日期
    const input = field('rate');
    if (input.value !== '' && input.value !== filledRate) return;   // 等的時候使用者自己填了
    input.value = rate ?? '';
    filledRate = rate;
    hint.textContent = text;
    refresh();
  }

  // ---------- 自動帶入 ----------

  // 結算幣別只能記整數：12.50 美元在美元群組裡不自動帶入，免得記成別的金額
  function fits(amount, currency) { return currency !== group.currency || amount == null || Number.isInteger(amount); }

  // 金額和它的幣別一起帶入：使用者已經自己填了金額，就都不動
  function autofillAmount(amount, currency, force) {
    const input = field('amount');
    if (!fits(amount, currency)) amount = null;
    const keep = !force && input.value !== '' && (amount == null || input.value !== autofilled.amount);
    if (keep) return;
    autofill('amount', amount?.toString(), force);
    if (!currency || field('currency').value === currency) return;   // 沒讀到金額也先換好幣別，自己填時才不會填成別的幣別
    field('currency').value = currency;
    currencyChanged();
  }

  // 欄位是空的、或還是上次自動帶入的值，才覆蓋（使用者自己改過就不動）。
  // force：換到另一張發票，整組換成那張的值（沒有的欄位清空）
  function autofill(name, value, force) {
    const input = field(name);
    if (!force && (value == null || value === '' || (input.value !== '' && input.value !== autofilled[name]))) return;
    input.value = value ?? '';
    autofilled[name] = input.value;   // 存瀏覽器正規化後的值（datetime-local 可能把 :00 秒省略）
  }

  /** 說明：店名；活動門票再加上活動日期，因為費用的日期是購票那天 */
  function describe({ merchantName, eventOn }) {
    if (!eventOn) return merchantName;
    const [, month, day] = eventOn.split('-').map(Number);
    const event = `${month}/${day} 活動`;
    return merchantName ? `${merchantName}（${event}）` : event;
  }

  function fillFromInvoice(force) {
    const index = currentIndex();
    const s = index >= 0 ? receipt.invoices[index].summary : null;
    autofill('description', s && describe(s), force);
    const hint = $('[data-time-hint]', form);
    if (s?.issuedAt) {
      autofill('occurredAt', s.issuedAt.slice(0, 19), force);
      hint.textContent = '已帶入收據上的時間';
    } else if (s?.issuedOn) {
      autofill('occurredAt', `${s.issuedOn}T12:00:00`, force);
      hint.textContent = receiptView.reading ? '先帶入發票日期，時間讀好後會更新' : '收據上沒讀到時間，先填 12:00，請自己調整';
    } else if (s?.eventOn) {
      autofill('occurredAt', toLocalTime(new Date().toISOString(), timeZone()), force);
      hint.textContent = '票上沒有購票日期，先用今天，請確認';
    } else {
      autofill('occurredAt', null, force);
      hint.textContent = TIME_HINT;
    }
    autofillAmount(s?.totalAmount, s && currencyOf(receipt.invoices[index]), force);   // 在時間後面：匯率要查那一天的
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
      if (uploaded.textRead && uploaded.invoices.length) showReceipt(uploaded);
      else readText(uploaded);   // 不等它：店名和時間讀好再補上。以前什麼都沒讀到的也再讀一次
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
  // 看不出幣別、或不在選單裡的，當成目前選的幣別
  function currencyOf({ summary }) {
    const select = field('currency');
    return [...select.options].some((o) => o.value === summary.currency) ? summary.currency : select.value;
  }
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
      // 還沒選、或選的那張不見了（照片文字讀完後重新排過）：選第一張還沒記的，有金額的優先（有些車票不印金額）
      const open = (inv, i) => !doneKeys.has(keyOf(inv, i));
      const priced = receipt.invoices.findIndex((inv, i) => open(inv, i) && inv.summary.totalAmount != null);
      const first = priced >= 0 ? priced : receipt.invoices.findIndex(open);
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
          el('span', { className: 'amt', textContent: s.totalAmount != null ? money(s.totalAmount, currencyOf(inv)) : '' }));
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
      ['活動日期', s.eventOn],
      [s.eventOn ? '購票日期' : '開立時間', s.issuedAt ? s.issuedAt.slice(0, 19).split('T') : s.issuedOn],
      ['賣方統編', s.sellerBan],
      ['總計', s.totalAmount != null ? money(s.totalAmount, currencyOf(invoices[index])) : null],
    ].filter(([, value]) => value);
    if (facts.length) {
      info.append(el('dl', { className: 'receipt-facts' }, ...facts.flatMap(([label, value]) => [
        el('dt', { textContent: label }),
        el('dd', {}, ...[value].flat().flatMap((part, i) => [...(i ? [' '] : []), el('span', { textContent: part })])),
      ])));
    }
    if (s.totalAmount == null && !reading) line('沒讀到金額（可能沒印），請自己填', 'warn');
    const amountFits = fits(s.totalAmount, currencyOf(invoices[index]));
    if (!amountFits) line('這個群組的金額只能記整數，請自己填', 'warn');
    if (s.source === 'text') line('以上是照片文字辨識的結果，請核對', 'warn');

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

    const filled = [s.totalAmount != null && amountFits && '金額', s.merchantName && '店名', (s.issuedAt || s.issuedOn || s.eventOn) && '時間'].filter(Boolean);
    if (filled.length) line(`已帶入${filled.join('、')}，可以再修改`, 'muted');
  }

  showCurrency();
  if (isForeign() && !existing) loadRate();
  refresh();
}

// 上次在這個群組用的幣別（旅行時會連續記好幾筆同樣的幣別），只記在這個瀏覽器
const currencyKey = (group) => `splitbill.currency.${group.id}`;
function rememberCurrency(group, currency) {
  try { localStorage.setItem(currencyKey(group), currency); } catch { /* 不能存就每次從結算幣別開始 */ }
}
function lastCurrency(group) {
  try { return localStorage.getItem(currencyKey(group)) ?? group.currency; } catch { return group.currency; }
}

const TIME_HINT = '留空 = 儲存的時間';

function formHtml(group, existing) {
  const payerId = existing?.payerId ?? group.myMemberId;
  const isParticipant = (m) => !existing || existing.splits.some((s) => s.memberId === m.id);
  // 已離開的人不能選，只留在他原本的位置（付款人或分攤），不然一打開就會被換成別人
  const payers = group.members.filter((m) => !m.leftAt || m.id === payerId);
  const participants = group.members.filter((m) => !m.leftAt || (existing && isParticipant(m)));
  const name = (m) => esc(m.displayName) + (m.leftAt ? '（已離開）' : '');
  // 檔案 input 包在 label 裡、用 sr-only 藏起來（不是 display:none），手機瀏覽器才一定會開選擇器
  return `
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>${existing ? '修改費用' : '新增費用'} <span class="muted small">· ${esc(group.name)}</span></h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉" formnovalidate>${icon('x')}</button></header>
      <p class="status-ok" data-status role="status"></p>
      ${existing ? '' : `<fieldset>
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
      </fieldset>`}
      <div class="hero-fields">
        <input name="description" maxlength="100" autocomplete="off" placeholder="說明，例如：晚餐（選填）" aria-label="說明" value="${esc(existing?.description ?? '')}">
        <span class="field-error" data-error="description"></span>
        <div class="money-input"><select name="currency" aria-label="幣別">${currencyOptions(existing ? existing.foreign?.currency ?? group.currency : lastCurrency(group), group.currency)}</select><input name="amount" autocomplete="off" placeholder="0" aria-label="金額" value="${existing?.foreign?.amount ?? existing?.amount ?? ''}" required></div>
        <span class="field-error" data-error="amount"></span>
        <span class="field-error" data-error="currency"></span>
        <div class="rate-row" hidden>
          <span data-rate-unit></span><input name="rate" inputmode="decimal" pattern="[0-9,]*[.]?[0-9]*" autocomplete="off" aria-label="匯率" value="${existing?.foreign ? rateText(existing.foreign.rate) : ''}"><span>${esc(currencyName(group.currency))}</span>
          <strong data-converted></strong>
          <span class="muted small" data-rate-hint></span>
        </div>
        <span class="field-error" data-error="rate"></span>
      </div>
      <div class="row">
        <label>付款人
          <select name="payerId">${payers.map((m) => `<option value="${m.id}" ${m.id === payerId ? 'selected' : ''}>${name(m)}</option>`).join('')}</select>
          <span class="field-error" data-error="payerId"></span>
        </label>
        <label><span>消費時間 <span class="tz" data-tz></span></span>
          <input type="datetime-local" name="occurredAt" step="1" ${existing ? `value="${toLocalTime(existing.occurredAt, existing.occurredTz)}" required` : ''}>
          <span class="muted small" data-time-hint>${existing ? '' : TIME_HINT}</span>
          <span class="field-error" data-error="occurredAt"></span>
        </label>
      </div>
      <fieldset>
        <legend>平均分攤給 <button type="button" class="icon-btn icon-btn-sm" data-action="toggle-all" data-tip="全選 / 全不選" aria-label="全選 / 全不選">${icon('list-checks')}</button></legend>
        <div class="participants">
          ${participants.map((m) => `
            <label class="check"><input type="checkbox" name="participantIds" value="${m.id}" ${isParticipant(m) ? 'checked' : ''}>${avatar(m.displayName, 'sm')}<span>${name(m)}</span><span class="share" data-share="${m.id}"></span></label>`).join('')}
        </div>
        <span class="field-error" data-error="participantIds"></span>
      </fieldset>
      <p class="split-note muted small" data-split-note></p>
      <p class="field-error" data-error="_form" role="alert"></p>
      <footer class="dialog-foot">
        <span class="muted small" data-op-info></span>
        <button type="submit" class="btn btn-orange btn-icon tip-up tip-end" data-submit data-icon="check" data-tip="儲存" aria-label="儲存">${icon('check')}</button>
      </footer>
    </form>`;
}

// amount：換算成結算幣別後的金額
function updateSplitPreview(form, group, amount) {
  const data = new FormData(form);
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
