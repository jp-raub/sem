'use strict';
// 特権初期設定の確認リンク（#/account/setup?token=…）を開く画面。固定mockに専用画面は無いため、mockの認証復旧・招待登録と同じ
// 既存DOM（breadcrumb、preview-notice、flow-steps、panel）だけで構成し、製品の /api/setup/*（運用者が発行したトークンを消費するだけの公開API）へ接続する。
// 初期設定（特権アカウントの作成・確認リンクの発行）はサーバーの運用者コマンドだけで始められる。この画面からは何も開始できない。
// mockの模擬の段階送り・デモ表記・localStorage／sessionStorageは使わない。
// 確認リンクのトークンと登録用credentialはこのクロージャのメモリだけで扱い、DOM・URL・console・保存領域へ残さない。
// 初期設定の完了ではログインCookieは発行されない。完了したら通常のログイン画面へ戻し、新しいパスキーでログインしてもらう。
(() => {
 const TOKEN = /^[A-Za-z0-9_-]{1,128}$/;
 const FAIL = '通信できませんでした。接続を確認して、もう一度お試しください。';
 const TOO_MANY = '操作が多すぎます。しばらく待ってからお試しください。';
 const DONE = '初期設定が完了しました。新しいパスキーでログインしてください。';
 let generation = 0, controller = null, busy = false, token = null;

 const route = hash => /^#\/account\/setup(?:\?|$)/.test(hash);
 const supported = () => isSecureContext && !!window.PublicKeyCredential && typeof PublicKeyCredential.parseCreationOptionsFromJSON === 'function';
 const query = hash => new URLSearchParams(hash.includes('?') ? hash.slice(hash.indexOf('?') + 1) : '');

 function reset() { generation++; controller?.abort(); controller = null; busy = false; token = null; }

 async function post(action, value, signal) {
  const response = await fetch('/api/auth/csrf', { cache: 'no-store', credentials: 'same-origin', signal });
  if (!response.ok) throw Error('csrf');
  const csrf = await response.json();
  if (typeof csrf.token !== 'string') throw Error('csrf');
  return fetch('/api/setup/' + action, {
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

 // mockの3段階。リンクを開いた時点で運用者による準備は済んでいるため、確認前は2番目、登録は3番目が現在の段階。
 const labels = ['運用者による準備済み', 'メール確認', '最初のパスキー登録'];
 const steps = active => `<ol class="flow-steps">${labels.map((l, i) => `<li${i === active ? ' class="active"' : ''}>${l}</li>`).join('')}</ol>`;
 const notice = '<div class="notice preview-notice">サーバーの運用者が始めた初期設定の確認メールのリンクから、保存済みのメールアドレスを確認し、最初のパスキーを登録します。初期設定をこの画面から始めることはできません。メールの到達は配置のメール設定に依存し、この画面では保証しません。</div>';
 const TITLE = 'サービスの初期設定';
 function frame(app, active, body, state) {
  app.innerHTML = `<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / ${TITLE}</div><section class="panel">${notice}<h1>${TITLE}</h1>${steps(active)}<div id="setup-state" data-state="${state}">${body}</div></section></div>`;
 }
 function setStatus(kindName, text) {
  const p = document.querySelector('#setup-status');
  if (!p) return;
  p.className = kindName === 'error' ? 'error' : 'tiny muted';
  p.setAttribute('role', kindName === 'error' ? 'alert' : 'status');
  p.dataset.state = kindName;
  p.textContent = text;
  p.hidden = !text;
 }
 const statusLine = '<p id="setup-status" class="tiny muted" role="status" aria-live="polite" hidden></p>';

 // リンクが使えない（誤り・期限切れ・使用済み・他用途・初期設定済み・取消のどれでも同じ表示。理由は区別しない）。
 const invalidBody = '<p role="alert" id="setup-message"></p><p class="tiny muted">初期設定は、サーバーの運用者が始めた場合にだけ進められます。心当たりがない場合は、何もせずにこのページを閉じてください。</p><p><a href="#/login">ログイン画面へ</a></p>';
 function showInvalid(app, message) {
  frame(app, 1, invalidBody, 'invalid');
  document.querySelector('#setup-message').textContent = message;
 }
 // トークンも限定セッションも無い（直接開いた・再読込・リンクの消費後に戻った）場合の説明。成功も失敗も示さない。初期設定を始める操作は出さない。
 function showIntro(app) {
  frame(app, 0,
   `<p id="setup-message">この画面は、サーバーの運用者が初期設定を始めたときに届く確認メールのリンクから開きます。初期設定を始める操作は、この画面にはありません（運用者だけがサーバー上で行います）。メールのリンクを開き直してください。</p>
<p class="tiny muted">リンクを開いただけでは何も変更されません。ここでは通常ログインしていません。</p><p><a href="#/login">ログイン画面へ</a></p>`, 'intro');
 }
 function showConfirm(app) {
  frame(app, 1,
   `<p>初期設定のリンクから開きました。下のボタンを押すと、保存済みのメールアドレスの確認を完了します。ボタンを押すまで確認は行いません。</p>
<p class="tiny muted">メールの確認と最初のパスキーの登録が終わるまで、このアカウントは通常の利用に入れません。</p>
<button id="setup-confirm" class="primary" type="button">保存済みのメールアドレスを確認する</button>${statusLine}
<p class="tiny muted">確認リンクは一回限りで、期限があります。別のメールアドレスへ変更して進めることはできません。</p>`, 'confirm');
  const button = document.querySelector('#setup-confirm');
  button.onclick = async () => {
   if (busy || !token) return;
   const g = generation, c = new AbortController(), sent = token;
   controller = c; busy = true; button.disabled = true; setStatus('info', '確認しています。');
   try {
    const response = await post('confirm', { token: sent }, c.signal);
    if (g !== generation) return;
    if (response.ok) { token = null; busy = false; controller = null; await showSetup(app, g); return; }
    if (response.status === 400) {
     // 固定文の拒否（理由は区別しない）。リンクは再利用できない。
     token = null;
     showInvalid(app, await serverMessage(response, '初期設定のリンクは無効、期限切れ、または使用済みです。'));
     return;
    }
    // 403（通常ログイン中等）・429・その他は、リンクを消費していないので再試行できる。
    setStatus('error', response.status === 429 ? TOO_MANY : response.status === 403 ? await serverMessage(response, 'ログアウトしてから操作してください。') : '確認できませんでした。時間をおいてお試しください。');
   } catch (error) {
    if (g === generation) setStatus('error', error.name === 'AbortError' ? '' : FAIL);
   } finally {
    if (g === generation) { busy = false; controller = null; if (button.isConnected) button.disabled = false; }
   }
  };
 }
 function showPasskey(app, ctx, value) {
  frame(app, 2,
   `<p>対象：<span id="setup-name"></span></p>
<p>保存済みのメールアドレスは確認済みです。次は最初のパスキーの登録だけを許可する状態です。登録するまで通常のログインにはなりません。</p>
<p class="tiny muted" id="setup-expires"></p>
<button id="setup-passkey" class="primary" type="button">最初のパスキーを登録する</button>${statusLine}
<p class="tiny muted">端末の本人確認（生体認証・PIN等）が求められます。登録が終わると通常のログイン画面に戻るので、新しいパスキーでログインしてください。</p>`, 'passkey');
  document.querySelector('#setup-name').textContent = value.displayName;
  const expires = Date.parse(value.expiresAt);
  document.querySelector('#setup-expires').textContent = Number.isFinite(expires) ? '登録の期限：' + ctx.dateText(expires) : '';
  const button = document.querySelector('#setup-passkey');
  if (!supported()) { button.disabled = true; setStatus('error', 'この環境ではパスキーを登録できません。対応するブラウザー・端末で、メールのリンクを開き直してください。'); return; }
  button.onclick = async () => {
   if (busy) return;
   const g = generation, c = new AbortController();
   controller = c; busy = true; button.disabled = true; setStatus('info', '端末で本人確認を行ってください。');
   try {
    const options = await post('passkey-options', {}, c.signal);
    if (g !== generation) return;
    if (options.status === 401) { showInvalid(app, await serverMessage(options, '初期設定の手続きを続行できません。運用者が送った確認メールのリンクからやり直してください。')); return; }
    if (!options.ok) { setStatus('error', options.status === 429 ? TOO_MANY : '登録を開始できませんでした。時間をおいてお試しください。'); return; }
    const created = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(await options.json()), signal: c.signal });
    if (g !== generation) return;
    if (!created) { setStatus('error', 'パスキーを作成できませんでした。'); return; }
    const response = await post('complete', { credential: JSON.stringify(created.toJSON()) }, c.signal);
    if (g !== generation) return;
    if (response.ok) { busy = false; controller = null; ctx.done(DONE); return; }
    if (response.status === 401) showInvalid(app, await serverMessage(response, '初期設定の手続きを続行できません。運用者が送った確認メールのリンクからやり直してください。'));
    else setStatus('error', response.status === 429 ? TOO_MANY : response.status === 400 ? await serverMessage(response, '初期設定を完了できませんでした。運用者へ連絡し、確認メールの再発行を依頼してください。') : '初期設定を完了できませんでした。時間をおいてお試しください。');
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
 async function showSetup(app, g, ctx = last) {
  const c = new AbortController(); controller = c;
  frame(app, 1, '<p role="status">初期設定の状態を確認しています。</p>', 'loading');
  try {
   const response = await fetch('/api/setup/status', { cache: 'no-store', credentials: 'same-origin', signal: c.signal });
   if (g !== generation) return;
   if (response.status === 401) { showIntro(app); return; }
   // 通常ログイン中は使えない（サーバーが403と固定文を返す）。初期設定の操作は出さず、案内だけを表示する。
   if (response.status === 403) {
    frame(app, 0, '<p id="setup-message"></p><p class="tiny muted">初期設定の確認リンクは、ログアウトした状態で開いてください。</p><p><a href="#/">イベント一覧へ</a></p>', 'logout');
    document.querySelector('#setup-message').textContent = await serverMessage(response, 'ログアウトしてから操作してください。');
    return;
   }
   if (!response.ok) throw Error('status');
   const text = await response.text();
   const value = text.length <= 4096 ? JSON.parse(text) : null;
   if (!value || typeof value.displayName !== 'string' || value.stage !== 'passkey-pending' || typeof value.expiresAt !== 'string') throw Error('status');
   showPasskey(app, ctx, value);
  } catch (error) {
   if (g !== generation || error.name === 'AbortError') return;
   frame(app, 1, '<p role="alert">初期設定の状態を確認できませんでした。</p><button id="setup-retry" type="button">再確認</button>', 'error');
   document.querySelector('#setup-retry').onclick = () => showSetup(app, g, ctx);
  } finally {
   if (controller === c) controller = null;
  }
 }

 let last = null;
 window.SemSetupView = {
  route,
  busy: () => busy,
  reset,
  // ctx: { dateText, done(message) }。画面を作り直しても、フロー中（busy）でなければトークンは破棄しない（クロージャのメモリだけ）。
  render(app, hash, ctx) {
   generation++; controller?.abort(); controller = null; busy = false; last = ctx;
   const supplied = query(hash).get('token');
   if (supplied !== null) {
    // 受け取ったらすぐURLから消す（履歴・共有・Referer・再読込への残存を避ける）。ここでは消費しない。
    try { history.replaceState(history.state, '', location.pathname + location.search + '#/account/setup'); } catch { /* 消せない環境でもトークンは表示しない */ }
    token = TOKEN.test(supplied) ? supplied : null;
    if (!token) { showInvalid(app, '初期設定のリンクが正しくありません。メールのリンクを開き直してください。'); return; }
   }
   if (token) showConfirm(app); else showSetup(app, generation, ctx);
  }
 };
})();
