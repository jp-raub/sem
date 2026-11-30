'use strict';
// 固定mockの #/account/recovery（認証復旧・パスキー再登録：管理者承認済み→保存済みメール確認→新しいパスキー登録）の
// DOM・文言（breadcrumb、preview-notice、flow-steps）を採用し、製品の /api/recovery/*（本人側の完了API）へ接続する。
// mockの模擬の段階送り・期限切れ表示ボタン・パスキー名入力・localStorage／sessionStorageは使わない。
// 復旧リンクのトークンと登録用credentialはこのクロージャのメモリだけで扱い、DOM・URL・console・保存領域へ残さない。
// 復旧の完了ではログインCookieは発行されない。完了したら通常のログイン画面へ戻し、新しいパスキーでログインしてもらう。
// 管理者が復旧を開始する画面（#/admin/users）・特権初期設定の画面はここに含めない（未接続）。
(() => {
 const TOKEN = /^[A-Za-z0-9_-]{1,128}$/;
 const FAIL = '通信できませんでした。接続を確認して、もう一度お試しください。';
 const TOO_MANY = '操作が多すぎます。しばらく待ってからお試しください。';
 const DONE = '復旧が完了しました。新しいパスキーでログインしてください。';
 let generation = 0, controller = null, busy = false, token = null;

 const route = hash => /^#\/account\/recovery(?:\?|$)/.test(hash);
 const supported = () => isSecureContext && !!window.PublicKeyCredential && typeof PublicKeyCredential.parseCreationOptionsFromJSON === 'function';
 const query = hash => new URLSearchParams(hash.includes('?') ? hash.slice(hash.indexOf('?') + 1) : '');

 function reset() { generation++; controller?.abort(); controller = null; busy = false; token = null; }

 async function post(action, value, signal) {
  const response = await fetch('/api/auth/csrf', { cache: 'no-store', credentials: 'same-origin', signal });
  if (!response.ok) throw Error('csrf');
  const csrf = await response.json();
  if (typeof csrf.token !== 'string') throw Error('csrf');
  return fetch('/api/recovery/' + action, {
   method: 'POST', cache: 'no-store', credentials: 'same-origin', signal,
   headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrf.token }, body: JSON.stringify(value)
  });
 }
 // サーバーの固定日本語メッセージだけを使う。形式が違えば既定文言。
 async function serverMessage(response, fallback) {
  try {
   const text = await response.text();
   if (text.length > 4096) return fallback;
   const value = JSON.parse(text);
   return value && typeof value.error === 'string' && value.error.length > 0 && value.error.length <= 200 ? value.error : fallback;
  } catch { return fallback; }
 }

 // 固定mockの3段階。リンクを開いた時点で管理者（または運用者）の承認は済んでいるため、確認前は2番目、登録は3番目が現在の段階。
 const labels = ['管理者承認済み', '保存済みメール確認', '新しいパスキー登録'];
 const steps = active => `<ol class="flow-steps">${labels.map((l, i) => `<li${i === active ? ' class="active"' : ''}>${l}</li>`).join('')}</ol>`;
 const notice = '<div class="notice preview-notice">復旧メールのリンクから、保存済みのメールアドレスを確認し、新しいパスキーを登録します。メールの到達は配置のメール設定に依存し、この画面では保証しません。</div>';
 function frame(app, title, active, body, state) {
  app.innerHTML = `<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / ${title}</div><section class="panel">${notice}<h1>${title}</h1>${steps(active)}<div id="recovery-state" data-state="${state}">${body}</div></section></div>`;
 }
 function setStatus(kindName, text) {
  const p = document.querySelector('#recovery-status');
  if (!p) return;
  p.className = kindName === 'error' ? 'error' : 'tiny muted';
  p.setAttribute('role', kindName === 'error' ? 'alert' : 'status');
  p.dataset.state = kindName;
  p.textContent = text;
  p.hidden = !text;
 }
 const statusLine = '<p id="recovery-status" class="tiny muted" role="status" aria-live="polite" hidden></p>';
 const TITLE = '認証復旧・パスキー再登録';

 // リンクが使えない（誤り・期限切れ・使用済み・他用途・取消のどれでも同じ表示。理由は区別しない）。
 const invalidBody = '<p role="alert" id="recovery-message"></p><p class="tiny muted">復旧は、サービス管理者またはサーバーの運用者が始めた場合にだけ進められます。心当たりがない場合は、何もせずにこのページを閉じてください。</p><p><a href="#/login">ログイン画面へ</a></p>';
 function showInvalid(app, message) {
  frame(app, TITLE, 1, invalidBody, 'invalid');
  document.querySelector('#recovery-message').textContent = message;
 }
 // トークンもセッションも無い（直接開いた・再読込・リンクの消費後に戻った）場合の説明。成功も失敗も示さない。
 function showIntro(app) {
  frame(app, TITLE, 0,
   `<p id="recovery-message">この画面は、復旧メールのリンクから開きます。復旧は、サービス管理者、またはサーバーの運用者が始めた場合にだけ進められます。メールのリンクを開き直してください。</p>
<p class="tiny muted">リンクを開いただけでは何も変更されません。ここでは通常ログインしていません。</p><p><a href="#/login">ログイン画面へ</a></p>`, 'intro');
 }
 function showConfirm(app) {
  frame(app, TITLE, 1,
   `<p>復旧リンクから開きました。下のボタンを押すと、保存済みのメールアドレスの確認を完了します。ボタンを押すまで確認は行いません。</p>
<p class="tiny muted">確認すると、これまでのパスキーはすべて使えなくなり、新しいパスキーを登録するまでアカウントは停止します（管理者が始めた復旧では、すでに停止している場合があります）。</p>
<button id="recovery-confirm" class="primary" type="button">保存済みのメールアドレスを確認する</button>${statusLine}
<p class="tiny muted">復旧リンクは一回限りで、期限があります。別のメールアドレスへ変更して復旧することはできません。</p>`, 'confirm');
  const button = document.querySelector('#recovery-confirm');
  button.onclick = async () => {
   if (busy || !token) return;
   const g = generation, c = new AbortController(), sent = token;
   controller = c; busy = true; button.disabled = true; setStatus('info', '確認しています。');
   try {
    const response = await post('confirm', { token: sent }, c.signal);
    if (g !== generation) return;
    if (response.ok) { token = null; busy = false; controller = null; await showRecovery(app, g); return; }
    if (response.status === 400) {
     // 固定文の拒否（理由は区別しない）。リンクは再利用できない。
     token = null;
     showInvalid(app, await serverMessage(response, '復旧リンクは無効、期限切れ、または使用済みです。'));
     return;
    }
    // 403（通常ログイン中）・429・その他は、リンクを消費していないので再試行できる。
    setStatus('error', response.status === 429 ? TOO_MANY : response.status === 403 ? await serverMessage(response, 'ログアウトしてから操作してください。') : '確認できませんでした。時間をおいてお試しください。');
   } catch (error) {
    if (g === generation) setStatus('error', error.name === 'AbortError' ? '' : FAIL);
   } finally {
    if (g === generation) { busy = false; controller = null; if (button.isConnected) button.disabled = false; }
   }
  };
 }
 function showPasskey(app, ctx, value) {
  frame(app, TITLE, 2,
   `<p>対象：<span id="recovery-name"></span></p>
<p>保存済みのメールアドレスは確認済みです。次は新しいパスキーの登録だけを許可する状態です。登録するまで通常のログインにはなりません。</p>
<p class="tiny muted" id="recovery-expires"></p>
<button id="recovery-passkey" class="primary" type="button">新しいパスキーを登録する</button>${statusLine}
<p class="tiny muted">端末の本人確認（生体認証・PIN等）が求められます。登録が終わると通常のログイン画面に戻るので、新しいパスキーでログインしてください。</p>`, 'passkey');
  document.querySelector('#recovery-name').textContent = value.displayName;
  const expires = Date.parse(value.expiresAt);
  document.querySelector('#recovery-expires').textContent = Number.isFinite(expires) ? '登録の期限：' + ctx.dateText(expires) : '';
  const button = document.querySelector('#recovery-passkey');
  if (!supported()) { button.disabled = true; setStatus('error', 'この環境ではパスキーを登録できません。対応するブラウザー・端末で、メールのリンクを開き直してください。'); return; }
  button.onclick = async () => {
   if (busy) return;
   const g = generation, c = new AbortController();
   controller = c; busy = true; button.disabled = true; setStatus('info', '端末で本人確認を行ってください。');
   try {
    const options = await post('passkey-options', {}, c.signal);
    if (g !== generation) return;
    if (options.status === 401) { showInvalid(app, await serverMessage(options, '復旧の手続きを続行できません。復旧メールのリンクからやり直してください。')); return; }
    if (!options.ok) { setStatus('error', options.status === 429 ? TOO_MANY : '登録を開始できませんでした。時間をおいてお試しください。'); return; }
    const created = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(await options.json()), signal: c.signal });
    if (g !== generation) return;
    if (!created) { setStatus('error', 'パスキーを作成できませんでした。'); return; }
    const response = await post('complete', { credential: JSON.stringify(created.toJSON()) }, c.signal);
    if (g !== generation) return;
    if (response.ok) { busy = false; controller = null; ctx.done(DONE); return; }
    if (response.status === 401) showInvalid(app, await serverMessage(response, '復旧の手続きを続行できません。復旧メールのリンクからやり直してください。'));
    else setStatus('error', response.status === 429 ? TOO_MANY : response.status === 400 ? await serverMessage(response, '復旧を完了できませんでした。復旧メールのリンクからやり直してください。') : '復旧を完了できませんでした。時間をおいてお試しください。');
   } catch (error) {
    if (g !== generation) return;
    if (error.name === 'NotAllowedError' || error.name === 'AbortError') setStatus('error', '本人確認を中断しました。もう一度お試しください。');
    else if (error.name === 'InvalidStateError') setStatus('error', 'この認証器には、すでに同じ登録があるため作成できませんでした。別の認証器でもう一度お試しください。');
    else if (error.name === 'TypeError') setStatus('error', FAIL);
    else setStatus('error', 'パスキーを作成できませんでした。別の端末・認証器でもう一度お試しください。');
   } finally {
    if (g === generation) { busy = false; controller = null; if (button.isConnected) button.disabled = !supported(); }
   }
  };
 }
 // 確認済みの限定セッションから段階・表示名・期限を読む。Cookieが無い・失効は説明だけ（成功を装わない）。
 async function showRecovery(app, g, ctx = last) {
  const c = new AbortController(); controller = c;
  frame(app, TITLE, 1, '<p role="status">復旧の状態を確認しています。</p>', 'loading');
  try {
   const response = await fetch('/api/recovery/status', { cache: 'no-store', credentials: 'same-origin', signal: c.signal });
   if (g !== generation) return;
   if (response.status === 401) { showIntro(app); return; }
   if (!response.ok) throw Error('status');
   const text = await response.text();
   const value = text.length <= 4096 ? JSON.parse(text) : null;
   if (!value || typeof value.displayName !== 'string' || value.stage !== 'passkey-pending' || typeof value.expiresAt !== 'string') throw Error('status');
   showPasskey(app, ctx, value);
  } catch (error) {
   if (g !== generation || error.name === 'AbortError') return;
   frame(app, TITLE, 1, '<p role="alert">復旧の状態を確認できませんでした。</p><button id="recovery-retry" type="button">再確認</button>', 'error');
   document.querySelector('#recovery-retry').onclick = () => showRecovery(app, g, ctx);
  } finally {
   if (controller === c) controller = null;
  }
 }

 let last = null;
 window.SemRecoveryView = {
  route,
  busy: () => busy,
  reset,
  // ctx: { dateText, done(message) }。画面を作り直しても、フロー中（busy）でなければトークンは破棄しない（クロージャのメモリだけ）。
  render(app, hash, ctx) {
   generation++; controller?.abort(); controller = null; busy = false; last = ctx;
   const supplied = query(hash).get('token');
   if (supplied !== null) {
    // 受け取ったらすぐURLから消す（履歴・共有・Referer・再読込への残存を避ける）。ここでは消費しない。
    try { history.replaceState(history.state, '', location.pathname + location.search + '#/account/recovery'); } catch { /* 消せない環境でもトークンは表示しない */ }
    token = TOKEN.test(supplied) ? supplied : null;
    if (!token) { showInvalid(app, '復旧リンクが正しくありません。メールのリンクを開き直してください。'); return; }
   }
   if (token) showConfirm(app); else showRecovery(app, generation, ctx);
  }
 };
})();
