// 按鈕用的圖示（24×24、線條風格，自己畫的路徑）。
// 按鈕只放圖示，文字放在 data-tip（滑鼠移上去或鍵盤聚焦時顯示，見 app.css 的 [data-tip]）和 aria-label（螢幕閱讀器）。
//   用法：`${icon('plus')}`

const PATHS = {
  plus: '<path d="M12 5v14M5 12h14"/>',
  x: '<path d="M6 6l12 12M18 6 6 18"/>',
  check: '<path d="m5 12.5 4.5 4.5L19 7"/>',
  camera: '<path d="M3.5 8.5A1.5 1.5 0 0 1 5 7h2.2l1.6-2.2h6.4L16.8 7H19a1.5 1.5 0 0 1 1.5 1.5v9A1.5 1.5 0 0 1 19 19H5a1.5 1.5 0 0 1-1.5-1.5z"/><circle cx="12" cy="12.8" r="3.3"/>',
  image: '<rect x="3.5" y="4.5" width="17" height="15" rx="2"/><circle cx="9" cy="9.5" r="1.6"/><path d="m20.5 15.5-4.8-4.8-8.7 8.8"/>',
  'chevron-down': '<path d="m6 9.5 6 6 6-6"/>',
  retry: '<path d="M4 4.5v5h5"/><path d="M5.1 14.5A7.5 7.5 0 1 0 6.6 7L4 9.5"/>',
  'list-checks': '<path d="m3.5 6 1.6 1.6L8 4.7M3.5 12l1.6 1.6L8 10.7M3.5 18l1.6 1.6L8 16.7M11.5 6h9M11.5 12h9M11.5 18h9"/>',
  'user-plus': '<circle cx="9.5" cy="8.5" r="3.5"/><path d="M3 20c.7-3.4 3.2-5.5 6.5-5.5s5.8 2.1 6.5 5.5M19 8v6M16 11h6"/>',
  'user-minus': '<circle cx="9.5" cy="8.5" r="3.5"/><path d="M3 20c.7-3.4 3.2-5.5 6.5-5.5s5.8 2.1 6.5 5.5M16 11h6"/>',
  'user-x': '<circle cx="9.5" cy="8.5" r="3.5"/><path d="M3 20c.7-3.4 3.2-5.5 6.5-5.5s5.8 2.1 6.5 5.5M16.5 8.5l4.5 4.5M21 8.5 16.5 13"/>',
  copy: '<rect x="8.5" y="8.5" width="12" height="12" rx="2"/><path d="M15.5 8.5v-3a2 2 0 0 0-2-2h-8a2 2 0 0 0-2 2v8a2 2 0 0 0 2 2h3"/>',
  share: '<path d="M12 15V3.5M8 7l4-4 4 4M5.5 12v6.5a2 2 0 0 0 2 2h9a2 2 0 0 0 2-2V12"/>',
  devices: '<rect x="2.5" y="4.5" width="14" height="10" rx="1.5"/><path d="M5 18.5h6"/><rect x="14.5" y="9.5" width="7" height="11" rx="1.5"/>',
  phone: '<rect x="6.5" y="2.5" width="11" height="19" rx="2"/><path d="M10.5 18.5h3"/>',
  signal: '<path d="M4 10.5a11.5 11.5 0 0 1 16 0M7.3 14a6.8 6.8 0 0 1 9.4 0"/><circle cx="12" cy="18" r="1.4"/>',
  download: '<path d="M12 3.5V15M8 11l4 4 4-4M5 16.5v2a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2v-2"/>',
  'line-pay': '<path d="M12 3.5c5 0 9 3.1 9 7s-4 7-9 7c-.7 0-1.3-.1-2-.2L6 20.5v-4.4c-1.9-1.3-3-3.3-3-5.6 0-3.9 4-7 9-7z"/><path d="M14.2 8.6c-.4-.7-1.2-1.1-2.2-1.1-1.3 0-2.2.6-2.2 1.5 0 2.1 4.5.9 4.5 3 0 .9-1 1.5-2.3 1.5-1.1 0-2-.4-2.3-1.2M12 6.5v8"/>',   // 自己畫的對話泡泡加 $，不是官方商標
  lock: '<rect x="5" y="10.5" width="14" height="9.5" rx="1.8"/><path d="M8 10.5V7.5a4 4 0 0 1 8 0v3M12 14.2v2.2"/>',
  pencil: '<path d="M4 20l.9-4.2L16.4 4.3a1.8 1.8 0 0 1 2.6 0l.7.7a1.8 1.8 0 0 1 0 2.6L8.2 19.1z"/><path d="m14.5 6.2 3.3 3.3"/>',
  trash: '<path d="M4.5 6.5h15M9.5 6V4h5v2M6.5 6.5l.9 13.5h9.2l.9-13.5M10 10.5v5.5M14 10.5v5.5"/>',
  undo: '<path d="M8.5 5 4 9.5 8.5 14"/><path d="M4 9.5h10a5.5 5.5 0 0 1 0 11h-3"/>',
  'users-plus': '<circle cx="8.5" cy="9" r="3"/><path d="M3 19.5c.6-3 2.7-4.8 5.5-4.8s4.9 1.8 5.5 4.8"/><path d="M14.2 6.8a2.6 2.6 0 0 1 1.3 4.9M16.2 14.9c1.9.6 3.3 2.2 3.8 4.6"/><path d="M19.5 3v4.5M17.2 5.2h4.6"/>',
  // 錢幣＋打勾：這筆錢付完了
  settled: '<path d="M19.3 11.2A8 8 0 1 0 11 19"/><path d="M13.6 8.6c-.5-.7-1.4-1.1-2.4-1.1-1.4 0-2.4.7-2.4 1.8 0 2.6 4.9 1.1 4.9 3.7 0 1.1-1.1 1.8-2.5 1.8-1.1 0-2-.4-2.5-1.1M11.2 6v1.5M11.2 14.8v1.4"/><path d="m14 17.7 2.6 2.6 5-5.3"/>',
};

export function icon(name) {
  return `<svg class="ico" viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round">${PATHS[name] ?? ''}</svg>`;
}

/** 換掉按鈕的圖示和說明文字（例如「送出」變成「重送」）。 */
export function setIcon(el, name, tip) {
  el.querySelector(':scope > svg.ico')?.remove();
  el.insertAdjacentHTML('afterbegin', icon(name));
  el.dataset.icon = name;
  el.dataset.tip = tip;
  el.setAttribute('aria-label', tip);
}
