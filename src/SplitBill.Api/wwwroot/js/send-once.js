// 送出一次：網路不穩時重送，也不會記成兩筆。新增費用和還款共用。
//
//   * 第一次送出時由瀏覽器產生 opId。
//   * 沒有成功（網路錯誤、伺服器 5xx、沒收到回應）時，內容沒改就沿用同一個 opId 重送；
//     伺服器會回第一次的結果。
//   * 內容改了就換新的 opId（同 opId 不同內容，伺服器會回 409）。
//   * 存在 sessionStorage，重新整理頁面後填一樣的內容重送也是同一個 opId。
import { ApiError } from './api.js';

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

/** kind：操作種類，各自記一筆還沒確認的（費用和還款不會互相蓋掉）。content：要送出的內容，用來判斷有沒有改過。 */
export function sendOnce(kind) {
  const storageKey = `splitbill.pending.${kind}`;
  const load = () => { try { return JSON.parse(sessionStorage.getItem(storageKey)); } catch { return null; } };
  const clear = () => sessionStorage.removeItem(storageKey);

  return {
    /** 這個內容上次送出後沒有收到確認，再送就是重送 */
    isRetry: (content) => load()?.key === JSON.stringify(content),

    /** request(opId) 送出請求並回傳結果 */
    async send(content, request) {
      const key = JSON.stringify(content);
      const pending = load();
      const opId = pending?.key === key ? pending.opId : newUuid();
      sessionStorage.setItem(storageKey, JSON.stringify({ opId, key }));
      try {
        const result = await request(opId);
        clear();
        return result;
      } catch (err) {
        if (err instanceof ApiError && (err.status === 0 || err.status >= 500)) {
          // 不知道伺服器有沒有記錄，保留 opId 讓使用者重送
          throw new ApiError(err.status, `沒有收到確認（${err.message}），不確定有沒有記錄成功。請按「重送」，不會記成兩筆。`);
        }
        clear();   // 伺服器明確拒絕，沒有寫入
        if (err.status === 409) throw new ApiError(409, '這個操作編號已經用在別的內容上，請再按一次儲存。');   // 正常流程不會發生
        throw err;
      }
    },
  };
}
