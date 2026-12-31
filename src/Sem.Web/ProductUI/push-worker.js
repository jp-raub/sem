'use strict';
// Push用のService Worker（WP24 PR④／T71 PR②）。notification-view.js が「通知を有効にする」を押したときだけ /push-worker を scope /sem-push/ で登録する。
// push を受けたら通知を必ず1つ表示する（userVisibleOnly）。本文（暗号化はブラウザーが復号済み）が設計どおりの形のときだけ、サーバーが作った件名・本文を表示する。
// 本文なし・JSONでない・形や長さが違う場合は、従来の固定の汎用文言を表示する（失敗で通知を出さない状態にしない）。通知のクリックでSEMを開く（URLは本文から取らず、固定の道筋だけ。管理者向けの通知は承認待ちボックス /#/admin/approvals〔本文の ref が厳密な形のときだけ、その申請のモーダルを開く /#/admin/approvals/<種類>/<Id>〕、それ以外は /）。
// キャッシュ・fetchの横取り・バックグラウンド同期は一切しない。本文は表示にだけ使い、保存・送信しない。秘密値（endpoint・鍵）は扱わない。
const FALLBACK = { title: 'SEM', body: 'SEMからの通知があります', tag: 'sem-push' };
const ADMIN_TAG = 'sem-push-admin'; // 管理者向けの通知（承認の依頼）のtag。クリック先の選択にだけ使う（URLは本文から取らない）
const ADMIN_REF = /^(deletion|recovery|invitation|selfRelease|partException)\/[A-Za-z0-9:-]{1,64}$/; // 本文の ref の形。承認待ちボックスの申請を指す固定の形だけ（URLは受け取らない）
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
  const ref = typeof message.ref === 'string' && ADMIN_REF.test(message.ref) ? message.ref : '';
  return { title, body, tag: message.kind === 'test' ? 'sem-push-test' : message.kind === 'admin' ? (ref ? ADMIN_TAG + ':' + ref : ADMIN_TAG) : 'sem-push' }; // テスト通知は本物の通知の表示を置き換えない別のtag。管理者向けは、クリックで承認待ちボックスを開くための別のtag
}
self.addEventListener('push', event => {
  let shown = FALLBACK;
  try { shown = readMessage(event.data.json()) || FALLBACK; } catch (e) { shown = FALLBACK; } // 本文なし（nullへのアクセス）・JSONでない場合もここで固定文へ戻す
  event.waitUntil(self.registration.showNotification(shown.title, { body: shown.body, tag: shown.tag }));
});
self.addEventListener('notificationclick', event => {
  event.notification.close();
  const tag = String(event.notification.tag), isAdmin = tag === ADMIN_TAG || tag.startsWith(ADMIN_TAG + ':'), ref = isAdmin ? tag.slice(ADMIN_TAG.length + 1) : '';
  const dest = isAdmin ? '/#/admin/approvals' + (ADMIN_REF.test(ref) ? '/' + ref : '') : '/'; // 固定の接頭辞＋厳密に検査した ref だけ（本文・dataからURLを取らない）
  event.waitUntil(self.clients.openWindow(dest));
});
