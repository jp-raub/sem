'use strict';
// 起動ログの一回限りコードの入力欄（maintenance.html と、管理者向けの画面の一部）。同じ出所の POST /api/maintenance/code と /renew だけを呼ぶ。
// 表示は固定文だけを textContent で描く。コードは端末へ保存せず、URLにも載せない。通ったら読み直して、サーバーが選ぶ画面を表示する。
(() => {
 const MSG = {
  empty: 'コードを入力してください。',
  invalid: 'コードが違うか、期限切れです。',
  throttled: '試行回数が多すぎます。しばらく待ってからお試しください。',
  failed: '確認できませんでした。',
  busy: '別の操作を処理中です。時間をおいて再読み込みしてください。',
  renewed: '新しいコードを発行しました（有効なコードやセッションがある間は発行されません）。サーバーの起動ログを確認してください。',
 };
 const $ = id => document.getElementById(id);
 const form = $('mc-form'), input = $('mc-code'), submit = $('mc-submit'), renew = $('mc-renew');
 let busy = false;

 function show(error, live = '') {
  $('mc-error').textContent = error;
  $('mc-live').textContent = live;
 }
 function lock(value) { busy = value; submit.disabled = renew.disabled = value; }
 async function post(path, body) {
  try { return (await fetch(path, { method: 'POST', cache: 'no-store', credentials: 'same-origin', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })).status; }
  catch { return 0; }
 }
 function reject(message) {
  show(message);
  input.setAttribute('aria-invalid', 'true');
  input.focus();
 }

 form.addEventListener('submit', async event => {
  event.preventDefault();
  if (busy) return;
  if (!input.value.trim()) return reject(MSG.empty);
  lock(true); show('');
  const status = await post('/api/maintenance/code', { code: input.value });
  if (status === 204) return location.reload(); // 読み直すまで送信中のまま
  lock(false);
  if (status === 400) return reject(MSG.invalid);
  show(status === 409 ? MSG.busy : status === 429 ? MSG.throttled : MSG.failed);
 });
 renew.addEventListener('click', async () => {
  if (busy) return;
  lock(true); show('');
  const status = await post('/api/maintenance/code/renew', {});
  lock(false);
  if (status === 202) show('', MSG.renewed);
  else show(status === 429 ? MSG.throttled : MSG.failed);
 });
 input.addEventListener('input', () => input.removeAttribute('aria-invalid'));
})();
