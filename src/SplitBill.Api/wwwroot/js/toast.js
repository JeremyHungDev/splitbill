// 畫面下方的提示。記錄、修改、刪除之後用它提供「復原」，所以刪除不用先跳確認視窗。
import { ApiError } from './api.js';
import { icon } from './icons.js';
import { $, dialog } from './ui.js';

const SHOW_MS = 10_000;
const toast = $('#toast');
let timer;

function hide() {
  clearTimeout(timer);
  toast.hidden = true;
  toast.replaceChildren();
}

// 滑鼠停在上面、鍵盤聚焦、或對話框還開著（會蓋住提示）時先不要消失
function hideLater(ms) {
  clearTimeout(timer);
  timer = setTimeout(() => (toast.matches(':hover, :focus-within') || dialog.open ? hideLater(2000) : hide()), ms);
}

export function showNotice(text) {
  toast.innerHTML = '<span></span>';
  toast.firstElementChild.textContent = text;
  toast.hidden = false;
  hideLater(5000);
}

/** undo：真的去復原的非同步函式。沒收到回應時可以再按一次（opId 相同，不會重複）。onUndone：復原好後呼叫 */
export function showUndo(text, undo, onUndone) {
  showNotice(text);
  toast.insertAdjacentHTML('beforeend', `<button type="button" class="icon-btn tip-up tip-end" data-tip="復原" aria-label="復原">${icon('undo')}</button>`);
  const message = toast.firstElementChild;
  const button = toast.lastElementChild;
  button.addEventListener('click', async () => {
    clearTimeout(timer);
    button.disabled = true;
    try {
      await undo();
    } catch (err) {
      if (!(err instanceof ApiError)) throw err;
      if (!button.isConnected) return;   // 等待期間已經換成別的提示
      const unsure = err.status === 0 || err.status >= 500;
      message.textContent = unsure ? '沒有收到確認，請再按一次復原' : `沒有復原：${err.message}`;
      button.disabled = false;
      if (!unsure) button.remove();
      hideLater(SHOW_MS);
      return;
    }
    if (button.isConnected) showNotice('已復原');
    onUndone();
  });
  hideLater(SHOW_MS);
}
