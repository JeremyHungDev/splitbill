// 「記錄還款」對話框。從結算建議打開時會先填好雙方和金額，都可以改（例如只還一部分）。
import * as api from './api.js';
import { icon, setIcon } from './icons.js';
import { sendOnce } from './send-once.js';
import { $, esc, money, currencySymbol, activeMembers, openDialog } from './ui.js';

const once = sendOnce('repayment');

/** suggestion：{ fromMemberId, toMemberId, amount }，沒有就是空白表單。onRecorded：記好後呼叫 */
export function openRepayDialog(group, suggestion, onRecorded) {
  const members = activeMembers(group);
  const from = suggestion?.fromMemberId ?? group.myMemberId;
  const to = suggestion?.toMemberId ?? members.find((m) => m.id !== from)?.id;
  const options = (selected) => members.map((m) => `<option value="${m.id}" ${m.id === selected ? 'selected' : ''}>${esc(m.displayName)}</option>`).join('');

  const form = openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>記錄還款</h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉" formnovalidate>${icon('x')}</button></header>
      <div class="row">
        <label>付款人
          <select name="fromMemberId">${options(from)}</select>
          <span class="field-error" data-error="fromMemberId"></span>
        </label>
        <label>收款人
          <select name="toMemberId">${options(to)}</select>
          <span class="field-error" data-error="toMemberId"></span>
        </label>
      </div>
      <div class="hero-fields">
        <div class="money-input"><span>${esc(currencySymbol(group.currency).trim())}</span><input name="amount" inputmode="numeric" pattern="[0-9,]*" autocomplete="off" placeholder="0" aria-label="金額" value="${suggestion?.amount ?? ''}" required></div>
        <span class="field-error" data-error="amount"></span>
      </div>
      <p class="muted small" data-note></p>
      <p class="field-error" data-error="_form" role="alert"></p>
      <footer class="dialog-foot">
        <span class="muted small" data-op-info></span>
        <button type="submit" value="cancel" class="btn btn-ghost btn-icon tip-up" formnovalidate data-tip="取消" aria-label="取消">${icon('x')}</button>
        <button type="submit" class="btn btn-orange btn-icon tip-up tip-end" data-submit data-icon="check" data-tip="儲存" aria-label="儲存">${icon('check')}</button>
      </footer>
    </form>`, submit);
  form.addEventListener('input', refresh);
  refresh();

  function read() {
    const data = new FormData(form);
    return {
      fromMemberId: String(data.get('fromMemberId')),
      toMemberId: String(data.get('toMemberId')),
      amount: Number(String(data.get('amount')).replace(/,/g, '')),
    };
  }

  function refresh() {
    const { fromMemberId, toMemberId, amount } = read();
    const samePair = suggestion && fromMemberId === suggestion.fromMemberId && toMemberId === suggestion.toMemberId;
    const rest = samePair && amount > 0 ? suggestion.amount - amount : 0;
    $('[data-note]', form).textContent = rest > 0 ? `還剩 ${money(rest, group.currency)} 沒還`
      : rest < 0 ? `比結算建議多 ${money(-rest, group.currency)}，多付的部分會算進之後的結算`
      : '只記錄你們已經付了錢，不會真的轉帳';
    const isRetry = once.isRetry({ groupId: group.id, ...read() });
    $('[data-op-info]', form).textContent = isRetry ? '上次沒有收到確認，重送不會記成兩筆' : '';
    const button = $('[data-submit]', form);
    const want = isRetry ? 'retry' : 'check';
    if (button.dataset.icon !== want) setIcon(button, want, isRetry ? '重送' : '儲存');
  }

  async function submit() {
    const repayment = read();
    if (!Number.isInteger(repayment.amount) || repayment.amount <= 0) throw new api.ApiError(400, '', { amount: ['請輸入正整數金額'] });
    try {
      await once.send({ groupId: group.id, ...repayment }, (opId) => api.createRepayment(group.id, { opId, ...repayment }));
    } catch (err) {
      refresh();
      throw err;
    }
    onRecorded();
  }
}
