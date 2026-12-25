// 只用來跳「手機自動輸入」的測試通知（Android 的瀏覽器一定要透過 service worker 才能跳通知）。不快取任何東西
self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', (ev) => ev.waitUntil(self.clients.claim()));
self.addEventListener('notificationclick', (ev) => {
  ev.notification.close();
  ev.waitUntil(self.clients.matchAll({ type: 'window' }).then(([page]) => page?.focus()));
});
