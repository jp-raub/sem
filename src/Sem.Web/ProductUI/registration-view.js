'use strict';
// 固定mockの #/register（招待からアカウント登録）と #/account/enrollment のDOM・文言（breadcrumb、flow-steps、
// #register-form、field-help）を採用し、製品の /api/join/* へ接続する。
// mockの模擬登録・パスコード欄・段階送りボタン・localStorage／sessionStorageは使わない。
// 確認トークンと登録用credentialはこのクロージャのメモリだけで扱い、DOM・URL・console・保存領域へ残さない。
(() => {
 const ACCEPTED = '受け付けました。届かない場合は時間をおいて再試行してください。';
 const TOKEN = /^[A-Za-z0-9_-]{1,128}$/;
 const FAIL = '通信できませんでした。接続を確認して、もう一度お試しください。';
 let generation = 0, controller = null, busy = false, token = null;

 const kind = hash => /^#\/register(?:\?|$)/.test(hash) ? 'register' : /^#\/account\/enrollment(?:\?|$)/.test(hash) ? 'enrollment' : null;
 const supported = () => isSecureContext && !!window.PublicKeyCredential && typeof PublicKeyCredential.parseCreationOptionsFromJSON === 'function';
 const query = hash => new URLSearchParams(hash.includes('?') ? hash.slice(hash.indexOf('?') + 1) : '');

 function reset() { generation++; controller?.abort(); controller = null; busy = false; token = null; }

 async function post(action, value, signal) {
  const response = await fetch('/api/auth/csrf', { cache: 'no-store', credentials: 'same-origin', signal });
  if (!response.ok) throw Error('csrf');
  const csrf = await response.json();
  if (typeof csrf.token !== 'string') throw Error('csrf');
  return fetch('/api/join/' + action, {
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

 const steps = (labels, active) => `<ol class="flow-steps">${labels.map((l, i) => `<li${i === active ? ' class="active"' : ''}>${l}</li>`).join('')}</ol>`;
 const notice = '<div class="notice preview-notice">確認メールのリンクから、このアカウントの初回パスキーを登録します。メールの到達は配置のメール設定に依存し、この画面では保証しません。</div>';
 function frame(app, title, crumb, stepsHtml, body) {
  app.innerHTML = `<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / ${crumb}</div><section class="panel">${notice}<h1>${title}</h1>${stepsHtml}${body}</section></div>`;
 }
 function setStatus(kindName, text) {
  const p = document.querySelector('#registration-status');
  if (!p) return;
  p.className = kindName === 'error' ? 'error' : 'tiny muted';
  p.setAttribute('role', kindName === 'error' ? 'alert' : 'status');
  p.dataset.state = kindName;
  p.textContent = text;
  p.hidden = !text;
 }
 const statusLine = '<p id="registration-status" class="tiny muted" role="status" aria-live="polite" hidden></p>';

 // ---- #/register ----
 function renderRegister(app, hash) {
  const invite = query(hash).get('invite') || '';
  const labels = ['招待・情報入力', 'メール確認', 'パスキー登録', '利用開始'];
  const help = (key, text) => `<span class="field-help" data-help-key="${key}"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip">${text}</span></span>`;
  const caption = text => `<span class="compact-caption">${text}<span class="field-status required">必須</span></span>`;
  frame(app, '招待からアカウント登録', '招待からアカウント登録', steps(labels, 0),
   `<form id="register-form" novalidate>
<label>${caption('招待コード')}${help('invitation.code', '新規アカウント登録を許可する招待コードです。無効化したコードは新規登録に使えません。')}<input name="code" required maxlength="128" autocomplete="off"></label>
<label>${caption('表示名')}${help('profile.display', 'プロフィールや参加枠に表示する名前です。')}<input name="name" required maxlength="60"></label>
<label>${caption('表示名の読み方')}${help('profile.reading', '表示名の読み方です。初対面の参加者が名前を読みやすくするために使います。')}<input name="reading" required maxlength="80"></label>
<label>${caption('メールアドレス')}${help('account.email', 'ログインや管理者候補の識別に使うメールアドレスです。公開プロフィールには表示しません。')}<input type="email" name="email" required maxlength="254" autocomplete="email"></label>
<p class="tiny muted">メール確認後に初回パスキーを登録します。途中ではイベントへの登録はできません。メールだけではログインできません。</p>
<button class="primary" type="submit">確認メールを送る</button>
${statusLine}</form>`);
  const form = document.querySelector('#register-form');
  form.elements.code.value = invite;
  form.onsubmit = async event => {
   event.preventDefault();
   if (busy) return;
   const values = { invite: form.elements.code.value.trim(), name: form.elements.name.value.trim(), reading: form.elements.reading.value.trim(), email: form.elements.email.value.trim() };
   if (!values.invite || !values.name || !values.reading || !values.email || !form.elements.email.checkValidity()) {
    setStatus('error', '招待コード・表示名・読み方・メールアドレスを正しく入力してください。');
    return;
   }
   const g = generation, c = new AbortController(), button = form.querySelector('button.primary');
   controller = c; busy = true; button.disabled = true; form.setAttribute('aria-busy', 'true'); setStatus('info', '送信しています。');
   try {
    const response = await post('start', values, c.signal);
    if (g !== generation) return;
    if (response.status === 202) {
     // どの場合も同じ表示。送信できたとも、アカウントが存在するとも言わない。
     document.querySelector('.flow-steps li.active')?.classList.remove('active');
     document.querySelectorAll('.flow-steps li')[1]?.classList.add('active');
     // 入力欄を隠し、メールを確認する案内に切り替える（受付表示 #registration-status はそのまま残す）。
     form.querySelectorAll(':scope > *:not(#registration-status)').forEach(node => { node.hidden = true; });
     const guide = document.createElement('div');
     guide.className = 'sent-guide';
     const heading = document.createElement('h2');
     heading.tabIndex = -1;
     heading.textContent = 'メールをご確認ください';
     const lead = document.createElement('p');
     lead.textContent = '登録できる場合は、確認メールをお送りします。届いたメールのリンクを開き、メールアドレスの確認と初回パスキーの登録に進んでください。';
     const hint = document.createElement('p');
     hint.className = 'tiny muted';
     hint.textContent = 'メールが届かないときは、迷惑メールフォルダーを確認してください。時間をおいても届かない場合は、招待した管理者へ連絡してください。';
     guide.append(heading, lead, hint);
     form.insertBefore(guide, document.querySelector('#registration-status'));
     heading.focus();
     setStatus('accepted', ACCEPTED);
    } else if (response.status === 503) setStatus('error', 'メール送信が未設定のため、登録を開始できません。管理者へ連絡してください。');
    else if (response.status === 400) setStatus('error', await serverMessage(response, '入力内容または招待を確認してください。'));
    else if (response.status === 429) setStatus('error', '操作が多すぎます。しばらく待ってからお試しください。');
    else if (response.status === 403) setStatus('error', await serverMessage(response, 'この操作は現在できません。'));
    else setStatus('error', '登録を開始できませんでした。時間をおいてお試しください。');
   } catch (error) {
    if (g === generation) setStatus('error', error.name === 'AbortError' ? '' : FAIL);
   } finally {
    if (g === generation) { busy = false; controller = null; button.disabled = false; form.removeAttribute('aria-busy'); }
   }
  };
 }

 // ---- #/account/enrollment ----
 const enrollmentLabels = ['招待確認済み', 'メール確認', 'パスキー登録', '利用開始'];
 function enrollment(app, title, active, body, state) {
  frame(app, title, 'メール確認・初回パスキー登録', steps(enrollmentLabels, active), `<div id="enrollment-state" data-state="${state}">${body}</div>`);
 }
 const invalidBody = '<p role="alert" id="enrollment-message"></p><p><a href="#/register">招待登録へ</a></p>';
 function showInvalid(app, message) {
  enrollment(app, 'メール確認・初回パスキー登録', 1, invalidBody, 'invalid');
  document.querySelector('#enrollment-message').textContent = message;
 }
 function showConfirm(app, ctx) {
  enrollment(app, 'メール確認待ち', 1,
   `<p>確認リンクから開きました。下のボタンを押すと、メールアドレスの確認を完了します。ボタンを押すまで確認は行いません。</p>
<div class="actions"><button id="enrollment-confirm" class="primary" type="button">メールアドレスを確認する</button></div>${statusLine}
<p class="tiny muted">ここでは通常ログインしていません。確認リンクは一回限りで、期限があります。</p>`, 'confirm');
  document.querySelector('#enrollment-confirm').onclick = async event => {
   if (busy || !token) return;
   const g = generation, c = new AbortController(), button = event.currentTarget, sent = token;
   controller = c; busy = true; button.disabled = true; setStatus('info', '確認しています。');
   try {
    const response = await post('confirm', { token: sent }, c.signal);
    if (g !== generation) return;
    if (response.ok) { token = null; busy = false; controller = null; await showEnrollment(app, ctx, g, true); return; }
    if (response.status === 400 || response.status === 403) {
     token = null;
     showInvalid(app, await serverMessage(response, '確認リンクは無効、期限切れ、または使用済みです。'));
     return;
    }
    setStatus('error', response.status === 429 ? '操作が多すぎます。しばらく待ってからお試しください。' : '確認できませんでした。時間をおいてお試しください。');
   } catch (error) {
    if (g === generation) setStatus('error', error.name === 'AbortError' ? '' : FAIL);
   } finally {
    if (g === generation) { busy = false; controller = null; if (button.isConnected) button.disabled = false; }
   }
  };
 }
 function showPasskey(app, ctx, value) {
  enrollment(app, '初回パスキー登録', 2,
   `<p id="enrollment-name"></p>
<p>メールアドレスは確認済みです。次はこのアカウントの初回パスキー登録だけを許可する状態です。登録するまで通常のログインにはなりません。</p>
<p class="tiny muted" id="enrollment-expires"></p>
<div class="actions"><button id="enrollment-passkey" class="primary" type="button">パスキーを登録する</button></div>${statusLine}
<p class="tiny muted">端末の本人確認（生体認証・PIN等）が求められます。</p>`, 'passkey');
  document.querySelector('#enrollment-name').textContent = value.displayName + ' さん';
  const expires = Date.parse(value.expiresAt);
  document.querySelector('#enrollment-expires').textContent = Number.isFinite(expires) ? '登録の期限：' + ctx.dateText(expires) : '';
  const button = document.querySelector('#enrollment-passkey');
  if (!supported()) { button.disabled = true; setStatus('error', 'この環境ではパスキーを登録できません。対応するブラウザー・端末で、メールのリンクを開き直してください。'); return; }
  button.onclick = async () => {
   if (busy) return;
   const g = generation, c = new AbortController();
   controller = c; busy = true; button.disabled = true; setStatus('info', '端末で本人確認を行ってください。');
   try {
    const options = await post('passkey-options', {}, c.signal);
    if (g !== generation) return;
    if (options.status === 401) { showInvalid(app, await serverMessage(options, '登録の手続きを続行できません。招待メールのリンクからやり直してください。')); return; }
    if (!options.ok) { setStatus('error', options.status === 429 ? '操作が多すぎます。しばらく待ってからお試しください。' : '登録を開始できませんでした。時間をおいてお試しください。'); return; }
    const created = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(await options.json()), signal: c.signal });
    if (g !== generation) return;
    if (!created) { setStatus('error', 'パスキーを作成できませんでした。'); return; }
    const response = await post('complete', { credential: JSON.stringify(created.toJSON()) }, c.signal);
    if (g !== generation) return;
    if (response.ok) { busy = false; controller = null; ctx.done(); return; }
    if (response.status === 401) showInvalid(app, await serverMessage(response, '登録の手続きを続行できません。招待メールのリンクからやり直してください。'));
    else if (response.status === 500) setStatus('error', await serverMessage(response, '登録は完了しました。ログイン画面からログインしてください。'));
    else setStatus('error', response.status === 429 ? '操作が多すぎます。しばらく待ってからお試しください。' : await serverMessage(response, '登録を完了できませんでした。'));
   } catch (error) {
    if (g !== generation) return;
    setStatus('error', error.name === 'NotAllowedError' || error.name === 'AbortError' ? '本人確認を中断しました。もう一度お試しください。' : FAIL);
   } finally {
    if (g === generation) { busy = false; controller = null; if (button.isConnected) button.disabled = !supported(); }
   }
  };
 }
 async function showEnrollment(app, ctx, g, afterConfirm = false) {
  const c = new AbortController(); controller = c;
  enrollment(app, 'メール確認・初回パスキー登録', 1, '<p role="status">登録状態を確認しています。</p>', 'loading');
  try {
   const response = await fetch('/api/join/status', { cache: 'no-store', credentials: 'same-origin', signal: c.signal });
   if (g !== generation) return;
   if (response.status === 401) {
    showInvalid(app, afterConfirm ? '登録の手続きを続行できません。招待メールのリンクからやり直してください。' : 'メールの確認リンクから開いてください。リンクが無効、期限切れ、または使用済みの場合は、招待登録からやり直してください。');
    return;
   }
   if (!response.ok) throw Error('status');
   const text = await response.text();
   const value = text.length <= 4096 ? JSON.parse(text) : null;
   if (!value || typeof value.displayName !== 'string' || value.stage !== 'passkey-pending' || value.emailConfirmed !== true || typeof value.expiresAt !== 'string') throw Error('status');
   showPasskey(app, ctx, value);
  } catch (error) {
   if (g !== generation) return;
   enrollment(app, 'メール確認・初回パスキー登録', 1, `<p role="alert">登録状態を確認できませんでした。</p><div class="actions"><button id="enrollment-retry" type="button">再確認</button></div>`, 'error');
   document.querySelector('#enrollment-retry').onclick = () => showEnrollment(app, ctx, g);
  } finally {
   if (controller === c) controller = null;
  }
 }
 function renderEnrollment(app, ctx) {
  const supplied = query(location.hash).get('token');
  if (supplied !== null) {
   // 受け取ったらすぐURLから消す（履歴・共有・Referer・再読込への残存を避ける）。ここでは消費しない。
   try { history.replaceState(history.state, '', location.pathname + location.search + '#/account/enrollment'); } catch { /* 消せない環境でもトークンは表示しない */ }
   token = TOKEN.test(supplied) ? supplied : null;
   if (!token) { showInvalid(app, '確認リンクが正しくありません。メールのリンクを開き直してください。'); return; }
  }
  if (token) showConfirm(app, ctx); else showEnrollment(app, ctx, generation);
 }

 window.SemRegistrationView = {
  route: kind,
  busy: () => busy,
  reset,
  // ctx: { dateText, done }
  render(app, hash, ctx) {
   generation++; controller?.abort(); controller = null; busy = false;
   if (kind(hash) === 'register') renderRegister(app, hash); else renderEnrollment(app, ctx);
  }
 };
})();
