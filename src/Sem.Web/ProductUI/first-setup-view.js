'use strict';
// 初回設定のWeb化 PR⑤（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 7・8章）。初期化待ちホストだけが /assets/first-setup-view.js として配る。
// 段階（code→storage→admin→引き継ぎ）に応じて first-setup.html の区画を切り替える。サーバーの本文は表示せず、応答の固定語を日本語へ対応づけて textContent だけで描く。
// コード・メールアドレス・確認トークンは端末ストレージ・URL（引き継ぎの最後の遷移を除く）・console へ書かず、メモリだけで持つ。
(() => {
 const $ = id => document.getElementById(id);
 const main = document.querySelector('main'), live = $('fs-live'), errorLine = $('fs-error');
 const PANELS = ['code', 'busy-elsewhere', 'storage', 'applying', 'failed', 'stopped', 'admin', 'mail-sent', 'handoff'];
 const STEPS = { 'create-database': 'データベースの作成', migrate: 'データベースの初期化', 'generate-keys': '暗号鍵の作成', verify: '作成結果の検証', place: '配置', unknown: '不明' };
 const hex32 = () => Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join('');
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 let csrf = null, busy = false, pollTimer = null;

 function say(message) { live.textContent = message; }
 function fail(message, field) {
  errorLine.textContent = message;
  for (const input of document.querySelectorAll('input')) input.removeAttribute('aria-invalid');
  if (field) { field.setAttribute('aria-invalid', 'true'); field.focus(); }
 }
 function clearError() { errorLine.textContent = ''; for (const input of document.querySelectorAll('input')) input.removeAttribute('aria-invalid'); }
 // 区画の切替。見出し（なければ区画）へフォーカスを移し、読み上げは live で伝える。
 function show(name, message, { focus = true } = {}) {
  main.dataset.state = name;
  for (const p of PANELS) document.querySelector(`[data-panel="${p}"]`).hidden = p !== name;
  say(message ?? '');
  if (!focus) return;
  const panel = document.querySelector(`[data-panel="${name}"]`);
  const target = panel.querySelector('h2,input,button') ?? panel;
  if (target === panel) panel.tabIndex = -1;
  target.focus({ preventScroll: false });
 }
 function setBusy(on, ...buttons) { busy = on; for (const b of buttons) b.disabled = on; }

 async function api(method, path, body) {
  const headers = {};
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  if (csrf && method !== 'GET') headers['X-CSRF-TOKEN'] = csrf;
  try {
   const r = await fetch(path, { method, headers, credentials: 'same-origin', cache: 'no-store', body: body === undefined ? undefined : JSON.stringify(body) });
   let json = null;
   try { json = await r.json(); } catch { /* 本文なし */ }
   return { status: r.status, json };
  } catch { return { status: 0, json: null }; }
 }
 async function token() {
  const r = await api('GET', '/api/first-setup/csrf');
  if (r.status !== 200 || typeof r.json?.token !== 'string') { csrf = null; return false; }
  csrf = r.json.token; return true;
 }
 // 操作の POST。CSRF トークンを取り、失敗（csrf）なら取り直して1回だけ再送する。
 async function post(path, body) {
  if (!csrf && !await token()) return { status: 403, json: { code: 'session' } };
  let r = await api('POST', path, body);
  if (r.status === 400 && r.json?.code === 'csrf' && await token()) r = await api('POST', path, body);
  return r;
 }

 // ---- 段階の取得と表示 ----
 async function refresh({ focus = true } = {}) {
  clearTimeout(pollTimer);
  const r = await api('GET', '/api/first-setup/state');
  if (r.status === 0) { show('applying', 'サーバーに接続できません。しばらくしてから再読み込みしてください。', { focus: false }); fail('サーバーに接続できません。'); pollSoon(); return; }
  if (r.status === 404 || typeof r.json?.stage !== 'string') { await finished(); return; }
  clearError();
  const stage = r.json.stage;
  if (stage === 'code') show('code', 'コードの入力を待っています。', { focus });
  else if (stage === 'busy-elsewhere') show('busy-elsewhere', '別のブラウザーで初期設定が進行中です。', { focus });
  else if (stage === 'storage') show('storage', 'データベースと暗号鍵を作成できます。', { focus });
  else if (stage === 'applying') { show('applying', '作成しています。画面を閉じずにお待ちください。', { focus }); pollSoon(); }
  else if (stage === 'failed') showFailed(r.json.step, r.json.retryLeft);
  else if (stage === 'stopped') show('stopped', '作成を完了できませんでした。', { focus });
  else if (stage === 'admin') show('admin', '最初の管理者の登録情報を入力してください。', { focus });
  else if (stage === 'mail-sent') show('mail-sent', '確認メールを送りました。', { focus });
  else if (stage === 'handoff') { show('handoff', 'サーバーを通常の状態で起動し直しています…', { focus }); }
  else { fail('状態を確認できませんでした。再読み込みしてください。'); }
 }
 function pollSoon() { clearTimeout(pollTimer); pollTimer = setTimeout(() => { if (!busy) refresh({ focus: false }); else pollSoon(); }, 1500); }
 // 初期化待ちが終わった（このホストの API が無い）：通常起動の準備ができるまで待ち、できたら通常の入口へ。準備できるまでは成功と表示しない。
 async function finished() {
  show('handoff', 'サーバーが通常の状態で起動するのを待っています…', { focus: false });
  try { await untilNormal(); } catch { return; }
  location.replace('/');
 }
 async function untilNormal() {
  for (let n = 0; n < 300; n++) {
   try { const r = await fetch('/health/ready', { cache: 'no-store', credentials: 'same-origin' }); if (r.status === 200) return; } catch { /* 起動し直しの間は接続できない */ }
   await sleep(1000);
  }
  fail('サーバーが起動するのを確認できませんでした。時間をおいて再読み込みしてください。');
  throw new Error('timeout');
 }
 function showFailed(step, retryLeft) {
  const where = STEPS[step] ?? STEPS.unknown;
  const left = Number.isInteger(retryLeft) && retryLeft > 0 ? retryLeft : 0;
  $('fs-failed-text').textContent = `作成に失敗しました（段階：${where}）。作りかけのものは取り消しました。もう一度試せます（残り${left}回）。`;
  $('fs-storage-retry').disabled = left === 0;
  show('failed', '作成に失敗しました。');
 }

 // ---- ① コード ----
 const CODE_ERRORS = {
  'invalid-code': 'コードが正しくないか、有効期限が切れています。',
  'rate-limited': '試行回数が多すぎます。しばらくしてからやり直してください。',
 };
 $('fs-code-form').addEventListener('submit', async e => {
  e.preventDefault();
  if (busy) return;
  const field = $('fs-code'), submit = $('fs-code-submit'), renew = $('fs-renew');
  clearError();
  const code = field.value.trim();
  if (!code) { fail('初期設定コードを入力してください。', field); return; }
  setBusy(true, submit, renew); say('コードを確認しています…');
  const r = await api('POST', '/api/first-setup/code', { code });
  field.value = ''; // コードは送信したら画面に残さない
  setBusy(false, submit, renew);
  if (r.status === 204) { await token(); await refresh(); return; }
  say('');
  fail(r.status === 0 ? 'サーバーに接続できません。' : CODE_ERRORS[r.json?.code] ?? 'コードを確認できませんでした。ページを再読み込みしてやり直してください。', field);
 });
 $('fs-renew').addEventListener('click', async () => {
  if (busy) return;
  const submit = $('fs-code-submit'), renew = $('fs-renew');
  clearError(); setBusy(true, submit, renew);
  const r = await api('POST', '/api/first-setup/code/renew', {});
  setBusy(false, submit, renew);
  if (r.status === 202) say('新しいコードの発行を依頼しました。発行された場合は、起動ログに新しいコードが表示されます。');
  else fail(r.status === 0 ? 'サーバーに接続できません。' : '新しいコードを依頼できませんでした。ページを再読み込みしてやり直してください。');
 });
 $('fs-recheck').addEventListener('click', () => refresh());

 // ---- ② DB・鍵の作成 ----
 const STORAGE_ERRORS = {
  busy: '別の作成が実行中です。しばらくお待ちください。',
  state: '作成できる状態ではありません。状態を確認し直しました。',
  session: '確認の有効期限が切れました。コードの入力からやり直してください。',
 };
 async function createStorage(button) {
  if (busy) return;
  clearError(); setBusy(true, button);
  show('applying', '作成しています。画面を閉じずにお待ちください。');
  const r = await post('/api/first-setup/storage', { operationId: hex32() });
  setBusy(false, button);
  if (r.status === 200 && r.json?.stage === 'admin') { await refresh(); return; }
  if (r.status === 500 && r.json?.stage === 'failed') { showFailed(r.json.step, r.json.retryLeft); return; }
  if (r.status === 500 && r.json?.stage === 'stopped') { show('stopped', '作成を完了できませんでした。'); return; }
  const code = r.json?.code;
  if (r.status === 0) { await refresh({ focus: false }); fail('サーバーとの接続が切れました。現在の状態を表示しています。'); return; }
  if (r.status === 409 && code === 'database-present') { show('handoff', 'データベースが既に作成されています。サーバーが起動し直すのを待っています…', { focus: false }); await finished(); return; }
  await refresh();
  fail(STORAGE_ERRORS[code] ?? '作成を開始できませんでした。サーバーの運用者がログの SEM_SETUP_STORAGE の行を確認してください。');
 }
 $('fs-storage-run').addEventListener('click', e => createStorage(e.currentTarget));
 $('fs-storage-retry').addEventListener('click', e => createStorage(e.currentTarget));

 // ---- ③④ 初期管理者 ----
 const ADMIN_ERRORS = {
  'invalid-input': 'メールアドレスまたは表示名の形式が正しくありません（表示名は1〜60文字）。',
  'mail-failed': '確認メールを送れませんでした。作成したリンクは無効にしました。時間をおいて、もう一度「登録を始める」を押してください。',
  'pending-exists': '確認待ちの登録が既にあります。サーバーの運用者に連絡してください。',
  'email-in-use': 'このメールアドレスは既に使われています。',
  busy: '別の操作が実行中です。しばらくお待ちください。',
  state: '登録できる状態ではありません。状態を確認し直しました。',
  session: '確認の有効期限が切れました。コードの入力からやり直してください。',
 };
 $('fs-admin-form').addEventListener('submit', async e => {
  e.preventDefault();
  if (busy) return;
  const email = $('fs-email'), name = $('fs-name'), submit = $('fs-admin-submit');
  clearError();
  if (!email.value.trim()) { fail('メールアドレスを入力してください。', email); return; }
  if (!name.value.trim()) { fail('表示名を入力してください。', name); return; }
  setBusy(true, submit); say('登録しています。画面を閉じずにお待ちください。');
  const r = await post('/api/first-setup/admin', { operationId: hex32(), email: email.value.trim(), displayName: name.value.trim() });
  setBusy(false, submit);
  const done = r.status === 200 ? r.json : null;
  if (done?.stage === 'mail-sent') { email.value = ''; name.value = ''; show('mail-sent', '確認メールを送りました。'); return; }
  if (done?.stage === 'handoff' && typeof done.token === 'string') { email.value = ''; name.value = ''; handoff(done.token); return; }
  say('');
  if (r.status === 0) { await refresh({ focus: false }); fail('サーバーとの接続が切れました。現在の状態を表示しています。'); return; }
  const code = r.json?.code;
  if (r.status === 409 && (code === 'already-initialized' || code === 'admin-exists')) { await finished(); return; }
  fail(ADMIN_ERRORS[code] ?? '登録できませんでした。サーバーの運用者がログの SEM_SETUP_ADMIN の行を確認してください。', code === 'invalid-input' ? email : null);
 });

 // メールなしの経路：確認トークンはメモリだけで持ち、通常起動の準備ができたら既存の #/account/setup（setup-view.js）へ渡す（受け取った側がURLから消す）。
 async function handoff(tokenValue) {
  show('handoff', 'サーバーを通常の状態で起動し直しています…');
  try { await untilNormal(); } catch { return; }
  say('準備ができました。パスキーの登録へ移動します。');
  // いま見ている画面が '/' のときは、同じ文書内のハッシュ移動になって初期設定の画面が残るので、移動したあと読み込み直して通常の画面へ切り替える。
  const here = location.pathname === '/' && !location.search;
  location.replace('/#/account/setup?mode=terminal&token=' + encodeURIComponent(tokenValue));
  if (here) location.reload();
 }

 refresh();
})();
