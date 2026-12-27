// 各畫面共用的小工具和對話框
import { ApiError } from './api.js';
import { icon } from './icons.js';

export const $ = (sel, root = document) => root.querySelector(sel);
export const esc = (s) => String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);

// 可以選的幣別：代碼 → [名稱, 符號, 時區]。清單外的幣別（用 API 建立的）照樣能顯示，用代碼代替。
// 使用的地方有好幾個時區的（美元、歐元、澳幣、加幣、印尼盾）不寫時區
const CURRENCIES = {
  TWD: ['台幣', 'NT$', 'Asia/Taipei'], JPY: ['日圓', '¥', 'Asia/Tokyo'], KRW: ['韓元', '₩', 'Asia/Seoul'], USD: ['美元', 'US$'], EUR: ['歐元', '€'],
  HKD: ['港幣', 'HK$', 'Asia/Hong_Kong'], CNY: ['人民幣', 'CN¥', 'Asia/Shanghai'], THB: ['泰銖', '฿', 'Asia/Bangkok'], VND: ['越南盾', '₫', 'Asia/Ho_Chi_Minh'],
  SGD: ['新幣', 'S$', 'Asia/Singapore'], MYR: ['馬幣', 'RM', 'Asia/Kuala_Lumpur'], PHP: ['披索', '₱', 'Asia/Manila'], IDR: ['印尼盾', 'Rp'],
  GBP: ['英鎊', '£', 'Europe/London'], AUD: ['澳幣', 'A$'], CAD: ['加幣', 'C$'], CHF: ['瑞士法郎', 'CHF ', 'Europe/Zurich'],
};
export const currencyName = (currency) => CURRENCIES[currency]?.[0] ?? currency;
export const currencySymbol = (currency) => CURRENCIES[currency]?.[1] ?? currency + ' ';
export const money = (amount, currency) => `${currencySymbol(currency)}${amount.toLocaleString('zh-TW', { maximumFractionDigits: 2 })}`;
/** 一筆費用付了多少；用其他幣別付的，後面加上換算後的金額 */
export const paidText = (e) => e.foreign ? `${money(e.foreign.amount, e.foreign.currency)}（${money(e.amount, e.currency)}）` : money(e.amount, e.currency);

/** <option>；include：一定要列出來的（群組的幣別可能不在清單裡），排在最前面 */
export const currencyOptions = (selected, include = selected) => [...new Set([include, ...Object.keys(CURRENCIES), selected])]
  .map((c) => `<option value="${esc(c)}" ${c === selected ? 'selected' : ''}>${esc(c)}${CURRENCIES[c] ? ` ${CURRENCIES[c][0]}` : ''}</option>`).join('');

/** 匯率不用科學記號：0.0000395，不是 3.95e-5 */
export const rateText = (rate) => rate.toFixed(10).replace(/\.?0+$/, '');
/** 輸入框裡的數字，可以有千分位逗號；空白或不是數字回 NaN */
export const parseNumber = (text) => /\d/.test(text) ? Number(String(text).replace(/,/g, '')) : NaN;

export const browserTz = Intl.DateTimeFormat().resolvedOptions().timeZone || 'Asia/Taipei';
/** 收據上印的是哪個時區的時間：看幣別；看不出來時當成這台裝置的時區 */
export const currencyTz = (currency) => CURRENCIES[currency]?.[2] ?? browserTz;
/** 給人看的時區名稱：Asia/Tokyo → 日本時間 */
export function tzName(timeZone) {
  try {
    const parts = new Intl.DateTimeFormat('zh-TW', { timeZone, timeZoneName: 'longGeneric' }).formatToParts(new Date());
    return parts.find((p) => p.type === 'timeZoneName').value.replace('標準', '');
  } catch { return timeZone; }   // 舊瀏覽器沒有 longGeneric
}

/** 某個時區的當地時間，datetime-local 用的格式：2026-11-01T10:38:51 */
export function toLocalTime(iso, timeZone) {
  const parts = Object.fromEntries(new Intl.DateTimeFormat('en-US', {
    timeZone, year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23',
  }).formatToParts(new Date(iso)).map((p) => [p.type, p.value]));
  return `${parts.year}-${parts.month}-${parts.day}T${parts.hour}:${parts.minute}:${parts.second}`;
}

/** toLocalTime 的反向。先當成 UTC，再用那個時區的時差修正；做兩次，剛好碰到日光節約時間切換也對 */
export function fromLocalTime(local, timeZone) {
  const wanted = Date.parse(`${local}Z`);
  let utc = wanted;
  for (let i = 0; i < 2; i++) utc += wanted - Date.parse(`${toLocalTime(new Date(utc).toISOString(), timeZone)}Z`);
  return new Date(utc).toISOString();
}

/** 還在群組裡的成員（group.members 也包含已離開的，舊費用要用） */
export const activeMembers = (group) => group.members.filter((m) => !m.leftAt);

// Solarized 的 8 個強調色
const AVATAR_COLORS = ['#b58900', '#cb4b16', '#dc322f', '#d33682', '#6c71c4', '#268bd2', '#2aa198', '#859900'];
export function avatar(name, size = 'md') {
  let h = 0;
  for (const ch of name) h = (h * 31 + ch.codePointAt(0)) >>> 0;
  const initial = [...name][0].toUpperCase();
  return `<span class="avatar avatar-${size}" style="--c:${AVATAR_COLORS[h % AVATAR_COLORS.length]}" aria-hidden="true">${esc(initial)}</span>`;
}

export const ICON_RECEIPT = '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M6 3h12v18l-2-1.3L14 21l-2-1.3L10 21l-2-1.3L6 21z" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round"/><path d="M9 8h6M9 12h6M9 16h3" stroke="currentColor" stroke-width="1.7" stroke-linecap="round"/></svg>';

// ---------- 對話框 ----------

export const dialog = $('#dialog');
dialog.addEventListener('close', () => (dialog.onclick = null));

/** onSubmit 成功後關閉對話框；回傳 false 表示還沒結束，留著（例如接著記下一張發票）。 */
export function openDialog(html, onSubmit, onInput) {
  dialog.innerHTML = html;
  const form = $('form', dialog);
  form.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    if (ev.submitter?.value === 'cancel') return dialog.close();
    clearErrors(form);
    const submit = $('[type=submit]:not([value=cancel])', form);
    submit.disabled = true;
    try {
      const done = await onSubmit(form);
      // 等待期間使用者可能已經關掉、又開了另一個對話框，不要關錯
      if (done !== false && form.isConnected) dialog.close();
    } catch (err) {
      if (!(err instanceof ApiError)) throw err;
      showErrors(form, err);
    } finally {
      submit.disabled = false;
    }
  });
  // 瀏覽器按 Enter 會觸發第一個 submit 按鈕，也就是標題的關閉；改成送出
  form.addEventListener('keydown', (ev) => {
    if (ev.key !== 'Enter' || ev.isComposing || ev.defaultPrevented || !ev.target.matches('input:not([type=file], [type=checkbox], [type=radio])')) return;
    ev.preventDefault();
    $('[type=submit]:not([value=cancel])', form)?.click();
  });
  if (onInput) {
    form.addEventListener('input', () => onInput(form));
    form.addEventListener('change', () => onInput(form));
    onInput(form);
  }
  dialog.showModal();
  $('input:not([type=hidden]), select', form)?.focus();
  return form;
}

// ---------- 看照片 ----------

// <a data-photo href="照片網址">：在同一頁疊一層顯示，不開新分頁（Ctrl / ⌘ + 點還是可以開新分頁）。
// 疊在「新增費用」上面時，關掉照片會回到填到一半的表單。
// 點照片放大 / 縮回，點旁邊、× 或按 Esc 關閉
const viewer = $('#photo-viewer');
document.addEventListener('click', (ev) => {
  const link = ev.target.closest('a[data-photo]');
  if (!link || ev.ctrlKey || ev.metaKey || ev.shiftKey) return;
  ev.preventDefault();
  viewer.innerHTML = `
    <div class="photo-scroll"><img src="${esc(link.href)}" alt="收據照片"></div>
    <button type="button" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉">${icon('x')}</button>`;
  viewer.showModal();
});
viewer.addEventListener('click', (ev) => {
  if (ev.target.matches('img')) viewer.classList.toggle('is-zoomed');
  else viewer.close();
});
viewer.addEventListener('close', () => {
  viewer.classList.remove('is-zoomed');
  viewer.replaceChildren();
});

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
