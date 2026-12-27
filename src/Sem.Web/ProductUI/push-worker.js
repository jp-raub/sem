'use strict';
// Push用のService Worker（WP24 PR④／T71 PR②）。notification-view.js が「通知を有効にする」を押したときだけ /push-worker を scope /sem-push/ で登録する。
// push を受けたら通知を必ず1つ表示する（userVisibleOnly）。本文（暗号化はブラウザーが復号済み）が設計どおりの形のときだけ、サーバーが作った件名・本文を表示する。
// 本文なし・JSONでない・形や長さが違う場合は、従来の固定の汎用文言を表示する（失敗で通知を出さない状態にしない）。通知のクリックでSEMを開く（URLは本文から取らず、固定の2つだけ。管理者向けの通知は承認待ちボックス /#/admin/approvals、それ以外は /）。
// キャッシュ・fetchの横取り・バックグラウンド同期は一切しない。本文は表示にだけ使い、保存・送信しない。秘密値（endpoint・鍵）は扱わない。
const FALLBACK = { title: 'SEM', body: 'SEMからの通知があります', tag: 'sem-push' };
const ADMIN_TAG = 'sem-push-admin'; // 管理者向けの通知（承認の依頼）のtag。クリック先の選択にだけ使う（URLは本文から取らない）
const MAX_TITLE = 40, MAX_BODY = 120; // 文字数（コードポイント）。サーバー側の固定文はこの範囲に収める
const KIND = /^[a-z][a-z0-9-]{0,19}$/;
const CONTROL = /[\p{Cc}\p{Cf}\p{Zl}\p{Zp}\p{Cs}]/u; // 制御・書式（双方向制御・ゼロ幅・BOM）・行／段落区切り・孤立サロゲートを含む文字列は表示しない
function text(v, max) {
  return typeof v === 'string' && !CONTROL.test(v) && v.trim().length > 0 && Array.from(v).length <= max ? v : null;
}
// 本文を表示用に検査する。形が正しいときだけ { title, body, tag }、それ以外は null。
function readMessage(message) {
  if (message === null || typeof message !== 'object' || Array.isArray(message)) return null;
  if (message.v !== 1 || typeof message.kind !== 'string' || !KIND.test(message.kind)) return null;
  const title = text(message.title, MAX_TITLE), body = text(message.body, MAX_BODY);
  if (title === null || body === null) return null;
  return { title, body, tag: message.kind === 'test' ? 'sem-push-test' : message.kind === 'admin' ? ADMIN_TAG : 'sem-push' }; // テスト通知は本物の通知の表示を置き換えない別のtag。管理者向けは、クリックで承認待ちボックスを開くための別のtag
}
self.addEventListener('push', event => {
  let shown = FALLBACK;
  try { shown = readMessage(event.data.json()) || FALLBACK; } catch (e) { shown = FALLBACK; } // 本文なし（nullへのアクセス）・JSONでない場合もここで固定文へ戻す
  event.waitUntil(self.registration.showNotification(shown.title, { body: shown.body, tag: shown.tag }));
});
self.addEventListener('notificationclick', event => {
  event.notification.close();
  const dest = event.notification.tag === ADMIN_TAG ? '/#/admin/approvals' : '/'; // 固定の2つだけ（本文・dataからURLを取らない）
  event.waitUntil(self.clients.openWindow(dest));
});
