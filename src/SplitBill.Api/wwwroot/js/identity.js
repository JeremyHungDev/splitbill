// 身分：邀請連結、登入連結、還沒加入時的畫面。
// 連結的 token 放在 # 後面，不會送到伺服器的 log；要按下按鈕才會生效，通訊軟體預先抓連結也不會用掉它。
import * as api from './api.js';
import { icon } from './icons.js';
import { $, esc, openDialog } from './ui.js';

const linkTo = (query, hash) => `${location.origin}${location.pathname}${query}${hash}`;
// openExternalBrowser：LINE 會改用手機的瀏覽器開。身分存在瀏覽器裡，用 LINE 內建的開，之後在 Safari / Chrome 就認不得
export const inviteUrl = (token) => linkTo('?openExternalBrowser=1', `#/join/${token}`);
const loginUrl = (token) => linkTo('?openExternalBrowser=1', `#/login/${token}`);
const onlyThisComputer = (url) => ['localhost', '127.0.0.1', '[::1]'].includes(new URL(url).hostname);

/** 換到別的頁面，順便拿掉網址上的連結參數和 token */
function goTo(hash, route) {
  history.replaceState(null, '', location.pathname + hash);
  return route();
}

// ---------- 連結欄位（複製 / 分享） ----------

/** 唯讀的一段文字加上複製按鈕（不能分享，例如金鑰） */
export const copyField = (value, label, copyTip = '複製', extra = '') => `
  <div class="link-field">
    <input readonly value="${esc(value)}" aria-label="${label}">
    <button type="button" class="btn btn-secondary btn-icon ${extra ? '' : 'tip-end'}" data-copy data-tip="${copyTip}" aria-label="${copyTip}">${icon('copy')}</button>
    ${extra}
    <span class="small status-text" role="status"></span>
  </div>`;

export const linkField = (url, label) => `
  ${copyField(url, label, '複製連結', navigator.share ? `<button type="button" class="btn btn-secondary btn-icon tip-end" data-share-link data-tip="分享" aria-label="分享">${icon('share')}</button>` : '')}
  ${onlyThisComputer(url) ? `<p class="small warn-text">你現在用 ${esc(location.hostname)} 開啟，這個連結只有這台電腦打得開。要在其他裝置打開，請改用這台電腦的網路位址登入，再從那裡複製。</p>` : ''}`;

export function bindLinkField(root) {
  const input = $('.link-field input', root);
  const status = $('.link-field .status-text', root);
  input.addEventListener('focus', () => input.select());
  $('[data-copy]', root).addEventListener('click', async () => {
    let copied = true;
    try {
      await navigator.clipboard.writeText(input.value);
    } catch {
      // navigator.clipboard 只在 https / localhost 才有；手機用 http://區網IP 開時改用舊的方法
      input.select();
      copied = document.execCommand('copy');
    }
    status.textContent = copied ? '已複製' : '請長按連結自己複製';
  });
  $('[data-share-link]', root)?.addEventListener('click', () => navigator.share({ url: input.value }).catch(() => {}));   // 使用者取消分享也會丟例外
}

// ---------- 頁面 ----------

function page(title, body) {
  document.title = `${title} · SplitBill`;
  $('#sidebar').innerHTML = '';
  $('#aside').innerHTML = '';
  $('#main').innerHTML = `<div class="identity-page"><h1>${esc(title)}</h1>${body}<p class="field-error" id="identity-error" role="alert"></p></div>`;
}

const showError = (err) => {
  if (!(err instanceof api.ApiError)) throw err;
  $('#identity-error').textContent = err.errors.displayName?.join('；') ?? err.message;
};

export function renderSignedOut() {
  page('需要邀請連結', `
    <p>請打開朋友傳給你的邀請連結，選好你的名字就能開始用。</p>
    <p class="muted">之前用過、但這台裝置認不得你：在原本的裝置打開 SplitBill，到「總覽」產生登入連結。原本的裝置不在手邊時，請建立群組的人幫你解除身分，再用邀請連結重新選名字。</p>`);
}

export async function renderJoin(token, isCurrent, route) {
  const [me, invite] = await Promise.all([api.getMe(), api.getInvite(token).catch((err) => {
    if (err.status !== 404) throw err;
    return null;
  })]);
  if (!isCurrent()) return;
  if (!invite) return page('邀請連結無效', '<p>連結不完整，或已經重設。請朋友再傳一次。</p><p><a href="#/">回到總覽</a></p>');
  if (invite.myStatus === 'active') return goTo(`#/groups/${invite.groupId}`, route);
  if (invite.myStatus === 'left') return page(invite.groupName, '<p>你離開過這個群組。請群組裡的人到「成員」按重新加入，你就能再看到它。</p><p><a href="#/">回到總覽</a></p>');

  page(`加入「${invite.groupName}」`, `
    ${me.signedIn ? '' : `
      <details class="used-before">
        <summary>我在別的裝置用過</summary>
        <p>先不要在這裡加入，不然會變成另一個人。</p>
        <p>在用過的裝置打開 SplitBill，到「總覽」的「在其他裝置使用」按 <span class="ico-inline" role="img" aria-label="產生登入連結">${icon('devices')}</span>，再用這台裝置的相機掃 QR code。</p>
      </details>`}
    ${invite.members.length ? `
      <p>你是誰？</p>
      <div class="name-choices">${invite.members.map((m) => `<button type="button" class="btn btn-secondary" data-member="${m.id}">${esc(m.displayName)}</button>`).join('')}</div>
      <p class="muted">上面沒有你的名字：</p>` : '<p>輸入你的名字：</p>'}
    <form class="add-member" id="join-form">
      <input name="displayName" maxlength="50" placeholder="你的名字" aria-label="你的名字" autocomplete="off" required>
      <button type="submit" class="btn btn-primary btn-icon tip-end" data-tip="加入" aria-label="加入">${icon('check')}</button>
    </form>
    <p class="muted small">這台裝置會記住你是誰，之後直接打開網站就可以。</p>`);

  const buttons = [...document.querySelectorAll('.identity-page button')];
  const accept = async (who) => {
    buttons.forEach((b) => (b.disabled = true));
    $('#identity-error').textContent = '';
    try {
      const { groupId } = await api.acceptInvite(token, who);
      await goTo(`#/groups/${groupId}`, route);
    } catch (err) {
      buttons.forEach((b) => (b.disabled = false));
      showError(err);
    }
  };
  for (const button of document.querySelectorAll('[data-member]')) button.addEventListener('click', () => accept({ memberId: button.dataset.member }));
  $('#join-form').addEventListener('submit', (ev) => {
    ev.preventDefault();
    accept({ displayName: ev.target.elements.displayName.value });
  });
}

export async function renderLogin(token, isCurrent, route) {
  const me = await api.getMe();
  const hasPhone = me.signedIn && (await Promise.all([api.listPhoneKeys(), api.listInbox()])).some((list) => list.length);
  if (!isCurrent()) return;
  page('在這台裝置登入', `
    <p>登入後，這台裝置會看到同一個人的所有群組。</p>
    ${me.signedIn ? `<p class="warn-text">這台裝置已經有身分${me.displayName ? `（${esc(me.displayName)}）` : ''}，登入後會換掉。如果那是另一個身分，它的群組在這台裝置上就看不到了。</p>` : ''}
    ${hasPhone ? '<p>LINE Pay 自動輸入和待確認的付款會一起帶過去，不用重新設定。</p>' : ''}
    <p><button type="button" class="btn btn-primary" id="login">${icon('check')}登入</button></p>`);
  $('#login').addEventListener('click', async (ev) => {
    ev.currentTarget.disabled = true;
    try {
      await api.login(token);
      await goTo('#/', route);
    } catch (err) {
      showError(err);   // 連結只能用一次，失敗就要重新產生，所以按鈕不用恢復
    }
  });
}

/** 總覽的「在其他裝置使用」 */
export async function openLoginLinkDialog() {
  let body;
  try {
    const link = await api.createLoginLink();
    body = `
      <p>${link.qrSvg ? '用另一台裝置的相機掃，或打開下面的連結' : '在另一台裝置打開這個連結'}，就會是同一個你。只能用一次，15 分鐘內有效。</p>
      ${link.qrSvg ? `<img class="qr" src="data:image/svg+xml,${encodeURIComponent(link.qrSvg)}" alt="登入連結的 QR code">` : ''}
      ${linkField(link.url ?? loginUrl(link.token), '登入連結')}
      <p class="small warn-text">不要傳給別人：拿到的人會看到你所有的群組。</p>`;
  } catch (err) {
    if (!(err instanceof api.ApiError)) throw err;
    body = `<p class="field-error">沒有產生成功：${esc(err.message)}</p>`;
  }
  const form = openDialog(`
    <form method="dialog" class="form">
      <header class="dialog-head"><h2>在其他裝置使用</h2><button type="submit" value="cancel" class="icon-btn tip-end" data-tip="關閉" aria-label="關閉">${icon('x')}</button></header>
      ${body}
    </form>`, () => true);
  if ($('.link-field', form)) bindLinkField(form);
}
