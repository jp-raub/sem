'use strict';
// Push用のService Worker（WP24 PR④）。notification-view.js が「通知を有効にする」を押したときだけ /push-worker を scope /sem-push/ で登録する。
// 最小限：push を受けたら固定の汎用文言を表示する（payload は解釈しない。通知の中身の設計・送信はWP25）。通知のクリックでSEMを開く。
// キャッシュ・fetchの横取り・バックグラウンド同期は一切しない。秘密値（endpoint・鍵）は扱わない。
self.addEventListener('push', event => {
  event.waitUntil(self.registration.showNotification('SEM', { body: 'SEMからの通知があります', tag: 'sem-push' }));
});
self.addEventListener('notificationclick', event => {
  event.notification.close();
  event.waitUntil(self.clients.openWindow('/'));
});
