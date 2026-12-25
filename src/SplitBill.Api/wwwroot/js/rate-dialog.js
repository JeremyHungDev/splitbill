// 「自訂匯率」對話框：替整個群組訂某個幣別的匯率，這個幣別的費用會全部重算
import * as api from './api.js';
import { icon } from './icons.js';
import { sendOnce } from './send-once.js';
import { $, esc, currencyName, rateText, parseNumber, openDialog } from './ui.js';

/** usage：balances.otherCurrencies 的一筆。onSaved({ rate, recalculated }) */
export function openRateDialog(group, usage, onSaved) {
  const once = sendOnce('rate');
  const name = esc(currencyName(usage.currency));
  const current = usage.rate ?? (usage.minRate === usage.maxRate ? usage.minRate : null);

  openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>自訂匯率 <span class="muted small">· ${name}</span></h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉" formnovalidate>${icon('x')}</button></header>
      <div class="rate-row">
        <span>1 ${name} =</span><input name="rate" inputmode="decimal" pattern="[0-9,]*[.]?[0-9]*" autocomplete="off" aria-label="匯率" value="${current ? rateText(current) : ''}" required><span>${esc(currencyName(group.currency))}</span>
      </div>
      <span class="field-error" data-error="rate"></span>
      <p class="muted small">${usage.expenseCount ? `${usage.expenseCount} 筆${name}費用會全部用這個匯率重算，自己填過匯率的也會換掉。` : ''}之後新增的也預設用它。</p>
      <p class="field-error" data-error="_form" role="alert"></p>
      <footer class="dialog-foot">
        <button type="submit" value="cancel" class="btn btn-ghost btn-icon tip-up" formnovalidate data-tip="取消" aria-label="取消">${icon('x')}</button>
        <button type="submit" class="btn btn-orange btn-icon tip-up tip-end" data-tip="儲存" aria-label="儲存">${icon('check')}</button>
      </footer>
    </form>`, async (form) => {
    const rate = parseNumber($('[name=rate]', form).value);
    if (!(rate > 0)) throw new api.ApiError(400, '', { rate: ['請填匯率'] });
    onSaved(await once.send({ groupId: group.id, currency: usage.currency, rate }, (opId) => api.setRate(group.id, usage.currency, opId, rate)));
  });
}
