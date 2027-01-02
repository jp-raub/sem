'use strict';
// 初回設定のWeb化 PR⑤（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 7・8章）と、メール設定を先に行う順序（FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md 4章）。
// 初期化待ちホストだけが /assets/first-setup-view.js として配る。段階（code→storage→mail→mail-sent-verify→admin→通常起動）に応じて first-setup.html の区画を切り替える。
// サーバーの本文は表示せず、応答の固定語を日本語へ対応づけて textContent だけで描く。
// コード・SMTPの入力・宛先・確認トークンは端末ストレージ・console へ書かず、メモリと入力欄だけで持つ（確認メールのリンクのトークンは、読み取ってすぐURLから消す）。
(() => {
 const $ = id => document.getElementById(id);
 const main = document.querySelector('main'), live = $('fs-live'), errorLine = $('fs-error');
 const PANELS = ['code', 'busy-elsewhere', 'storage', 'applying', 'failed', 'stopped', 'mail', 'mail-sent-verify', 'mail-confirm', 'admin', 'mail-sent', 'handoff'];
 const STEPS = { 'create-database': 'データベースの作成', migrate: 'データベースの初期化', 'generate-keys': '暗号鍵の作成', verify: '作成結果の検証', place: '配置', unknown: '不明' };
 // 状態を読み直す間隔。確認待ちは別のタブでの確認をすぐ映し、入力中の段階は無操作の期限（15分）で切れないようにする。
 const POLL = { applying: 1500, 'mail-sent-verify': 5000, mail: 60000, admin: 60000 };
 // 限定セッションが必要な段階（ここから code に戻るのは期限切れ・再起動）。
 const SESSION_STAGES = ['storage', 'applying', 'failed', 'stopped', 'mail', 'mail-sent-verify', 'admin'];
 const hex32 = () => Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join('');
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const UNREACHABLE = 'サーバーに接続できません。自動で確認し直します。';
 const SESSION_LOST = '確認の期限が切れました。コードの入力からやり直してください。「新しいコードを発行」を押すと、起動ログに新しいコードが表示されます。';
 const INVALID_LINK = 'このリンクは使えません（期限切れ・使用済み、または新しい確認メールを送った後の古いリンクです）。新しい確認メールのリンクを開いてください。';
 const BAD_LINK = '確認メールのリンクを読み取れませんでした（文字が余分に付いたか、欠けています）。メールのリンク全体をコピーして、初期設定を始めたブラウザーのアドレス欄に貼り付けてください。';
 let csrf = null, busy = false, offline = false, pollTimer = null, sequence = 0;
 let serverStage = null; // 最後に読んだサーバーの段階語（表示中の区画 main.dataset.state とは別。「やり直し」で違うことがある）
 let mailToken = null, badLink = false, recipient = '', prefilled = '', sentHere = false;

 function say(message) { live.textContent = message; }
 function fail(message, field) {
  errorLine.textContent = message;
  for (const input of document.querySelectorAll('input,select')) input.removeAttribute('aria-invalid');
  if (field) { field.setAttribute('aria-invalid', 'true'); field.focus(); }
 }
 function clearError() { errorLine.textContent = ''; for (const input of document.querySelectorAll('input,select')) input.removeAttribute('aria-invalid'); }
 // 区画の切替。区画が変わるときだけ見出し（なければ最初の入力）へフォーカスを移す（入力中の読み直しでフォーカスを奪わない）。読み上げは live で伝える。
 function show(name, message, { focus = true } = {}) {
  const changed = main.dataset.state !== name;
  main.dataset.state = name;
  for (const p of PANELS) document.querySelector(`[data-panel="${p}"]`).hidden = p !== name;
  say(message ?? '');
  $('fs-mail-back').hidden = $('fs-wait-back').hidden = serverStage !== 'admin';
  if (!focus || !changed) return;
  const panel = document.querySelector(`[data-panel="${name}"]`);
  const target = panel.querySelector('h2,input,button') ?? panel;
  if (target === panel) panel.tabIndex = -1;
  target.focus({ preventScroll: false });
 }
 // 操作中は状態の読み直しの結果を使わない（操作より前に出した読み取りが、操作の結果を上書きしないようにする）。
 function setBusy(on, ...buttons) { busy = on; if (on) sequence++; for (const b of buttons) b.disabled = on; }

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
  if (r.status !== 200 || typeof r.json?.token !== 'string') { csrf = null; return r; }
  csrf = r.json.token; return null;
 }
 // 操作の POST。CSRF トークンを取り、失敗（csrf）なら取り直して1回だけ再送する。
 async function post(path, body) {
  if (!csrf) { const failed = await token(); if (failed) return failed.status === 403 ? failed : { status: 0, json: null }; }
  let r = await api('POST', path, body);
  if (r.status === 400 && r.json?.code === 'csrf' && !await token()) r = await api('POST', path, body);
  return r;
 }
 const sessionGone = r => r.status === 403 && r.json?.code === 'session';

 // ---- 段階の取得と表示 ----
 // poll：時間で読み直したとき。段階が変わらなければ何も描き直さない（入力とフォーカスを保つ）。
 async function refresh({ focus = true, poll = false } = {}) {
  clearTimeout(pollTimer);
  const seq = poll ? sequence : ++sequence;
  const r = await api('GET', '/api/first-setup/state');
  if (seq !== sequence || poll && busy) { schedule(); return; }
  // 接続できない・起動し直しの途中（プロキシの 502 など）：いまの画面と入力を残して読み直す。
  if (r.status === 0 || r.status >= 502 && r.status <= 504) {
   offline = true; fail(UNREACHABLE);
   clearTimeout(pollTimer); pollTimer = setTimeout(() => busy ? schedule() : refresh({ focus: false, poll: true }), 5000);
   return;
  }
  if (r.status === 404 || typeof r.json?.stage !== 'string') { await finished(poll); return; }
  const stage = r.json.stage, previous = serverStage;
  if (offline) { offline = false; if (errorLine.textContent === UNREACHABLE) clearError(); }
  if (poll && stage === previous) { schedule(); return; }
  serverStage = stage;
  clearError();
  render(r.json, previous, focus, poll);
  // 壊れたリンクの案内は、期限切れなど他の案内が無いときに出す。
  if (badLink && !errorLine.textContent) fail(BAD_LINK);
  badLink = false;
  schedule();
 }
 function render(state, previous, focus, poll) {
  const stage = state.stage;
  // 限定セッションが終わった・他へ移った：このタブが持つ秘密と確認トークンを捨てる。
  if (stage === 'code' || stage === 'busy-elsewhere') {
   const lost = SESSION_STAGES.includes(previous) || stage === 'code' && mailToken !== null;
   const link = mailToken !== null;
   forget();
   if (stage === 'code') { show('code', 'コードの入力を待っています。', { focus }); if (lost) fail(SESSION_LOST); }
   else { if (link) $('fs-busy-link').hidden = false; show('busy-elsewhere', '別のブラウザーで初期設定が進行中です。', { focus }); }
   return;
  }
  $('fs-busy-link').hidden = true;
  // 確認メールのリンクを開いたタブ。時間の読み直しで admin になったのは、別のタブで確認が済んだということ。
  if (mailToken !== null) {
   if (stage === 'mail-sent-verify' || stage === 'admin' && !poll) { show('mail-confirm', '確認メールのリンクを開きました。', { focus }); return; }
   mailToken = null;
   if (stage === 'mail') { showMail({ focus }); fail(INVALID_LINK); return; }
  }
  if (stage === 'storage') show('storage', 'データベースと暗号鍵を作成できます。', { focus });
  else if (stage === 'applying') show('applying', '作成しています。画面を閉じずにお待ちください。', { focus });
  else if (stage === 'failed') showFailed(state.step, state.retryLeft);
  else if (stage === 'stopped') show('stopped', '作成を完了できませんでした。', { focus });
  else if (stage === 'mail') { showMail({ focus }); if (previous === 'mail-sent-verify') fail('確認メールのリンクは使えなくなりました（期限切れ、または送り直し）。もう一度送ってください。'); }
  else if (stage === 'mail-sent-verify') showWaiting({ focus });
  else if (stage === 'admin') showAdmin({ focus });
  else if (stage === 'mail-sent') { forget(); show('mail-sent', '確認メールを送りました。', { focus }); }
  else fail('状態を確認できませんでした。再読み込みしてください。');
 }
 function schedule() {
  clearTimeout(pollTimer);
  const ms = POLL[serverStage];
  if (ms) pollTimer = setTimeout(() => busy ? schedule() : refresh({ focus: false, poll: true }), ms);
 }
 // 裏のタブはタイマーが間引かれるので、戻ってきたらすぐ読み直す。
 document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible' && !busy && POLL[serverStage]) refresh({ focus: false, poll: true }); });
 function forget() {
  mailToken = null; recipient = ''; sentHere = false;
  $('fs-mail-password').value = '';
 }
 // 初期化待ちが終わった（このホストの API が無い）：通常起動の準備ができるまで待つ。準備できるまでは成功と表示しない。
 // passive（時間の読み直しで気付いた＝別のタブなどで進んだ）なら、勝手に移動せず次の操作を示す。
 async function finished(passive) {
  serverStage = null; clearTimeout(pollTimer); clearError(); forget();
  $('fs-handoff-link').hidden = true;
  $('fs-handoff-text').textContent = 'サーバーを通常の状態で起動し直しています…';
  show('handoff', 'サーバーが通常の状態で起動するのを待っています…', { focus: false });
  if (!await untilNormal()) return;
  if (!passive) { location.replace('/'); return; }
  $('fs-handoff-text').textContent = '初期設定はこの画面の外で進みました。確認メールを送っていた場合は、届いたメールのリンクを開いて最初のパスキーを登録してください。';
  $('fs-handoff-link').hidden = false;
  say('サーバーは通常の状態で起動しました。');
 }
 async function untilNormal() {
  for (let n = 0; n < 300; n++) {
   try { const r = await fetch('/health/ready', { cache: 'no-store', credentials: 'same-origin' }); if (r.status === 200) return true; } catch { /* 起動し直しの間は接続できない */ }
   await sleep(1000);
  }
  fail('サーバーが起動するのを確認できませんでした。時間をおいて再読み込みしてください。');
  return false;
 }
 function showFailed(step, retryLeft) {
  const where = STEPS[step] ?? STEPS.unknown;
  const left = Number.isInteger(retryLeft) && retryLeft > 0 ? retryLeft : 0;
  $('fs-failed-text').textContent = `作成に失敗しました（段階：${where}）。作りかけのものは取り消しました。もう一度試せます（残り${left}回）。`;
  $('fs-storage-retry').disabled = left === 0;
  show('failed', '作成に失敗しました。');
 }
 function showMail(options) { show('mail', 'メール送信の設定を入力してください。', options); }
 function showWaiting(options) {
  $('fs-wait-text').textContent = (recipient ? recipient + 'に' : '') + '確認メールを送りました。届いたメールのリンクをこのブラウザーで開いてください（30分以内）。';
  $('fs-mail-resend').hidden = !sentHere; // このタブに入力が残っていなければ再送できない（「入力をやり直す」から）
  // 状態が admin のまま残る場合の「やり直し」：自動では進まないので、次の操作を言い分ける。
  $('fs-wait-next').textContent = serverStage === 'admin' ? '開いた画面で「受信を確認して設定する」を押した後は、その画面で登録を続けてください。' : '開いた画面で「受信を確認して設定する」を押すと、この画面は自動で管理者の登録へ進みます。';
  show('mail-sent-verify', '確認メールのリンクを待っています。', options);
 }
 function showAdmin(options) {
  $('fs-mail-password').value = ''; sentHere = false;
  const email = $('fs-email');
  if (recipient && (email.value === '' || email.value === prefilled)) email.value = prefilled = recipient;
  show('admin', 'サービス名と、最初の管理者の登録情報を入力してください。', options);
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
  if (r.status === 204) { csrf = null; await refresh(); return; }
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
 };
 async function createStorage(button) {
  if (busy) return;
  clearError(); setBusy(true, button);
  show('applying', '作成しています。画面を閉じずにお待ちください。');
  const r = await post('/api/first-setup/storage', { operationId: hex32() });
  setBusy(false, button);
  if (r.status === 200) { await refresh(); return; }
  if (r.status === 500 && r.json?.stage === 'failed') { serverStage = 'failed'; showFailed(r.json.step, r.json.retryLeft); return; }
  if (r.status === 500 && r.json?.stage === 'stopped') { serverStage = 'stopped'; show('stopped', '作成を完了できませんでした。'); return; }
  const code = r.json?.code;
  if (r.status === 0) { await refresh({ focus: false }); fail('サーバーとの接続が切れました。現在の状態を表示しています。'); return; }
  if (r.status === 409 && code === 'database-present') { await finished(false); return; }
  await refresh();
  if (sessionGone(r)) fail(SESSION_LOST);
  else fail(STORAGE_ERRORS[code] ?? '作成を開始できませんでした。サーバーの運用者がログの SEM_SETUP_STORAGE の行を確認してください。');
 }
 $('fs-storage-run').addEventListener('click', e => createStorage(e.currentTarget));
 $('fs-storage-retry').addEventListener('click', e => createStorage(e.currentTarget));

 // ---- ③ メール設定の保存・確認メール・受信確認 ----
 // 結果コード（管理画面の mail-settings-view.js と同じ文言。宛先はこの画面で入力した送り先）。
 const TEST = {
  'address-rejected': '送信先（入力した送り先）がSMTPサーバーに拒否されたか、接続先として許可されないアドレス（社内・ループバック等の内部ネットワークなど）です。ホスト名と、公開のSMTPサーバーであることを確認してください。',
  'connect-failed': 'SMTPサーバーへ接続できませんでした。ホスト・ポート・ネットワークを確認してください。',
  'tls-failed': '暗号化接続（TLS）を確立できませんでした。接続方式・ポート・サーバー証明書を確認してください。',
  'auth-failed': 'SMTPサーバーの認証に失敗しました。ユーザー名とパスワードを確認してください。',
  rejected: 'SMTPサーバーに送信を拒否されました。差出人のアドレス等を確認してください。',
  timeout: '時間内に完了しませんでした。ホスト・ポートを確認してください。',
 };
 const FIELDS = {
  host: ['fs-mail-host', 'ホスト名を確認してください（ASCIIのDNS名。IPアドレスは使えません）。'],
  port: ['fs-mail-port', 'ポートは 587・465・2525 から選んでください。'],
  security: ['fs-mail-security', '接続方式を選んでください。'],
  username: ['fs-mail-username', 'ユーザー名を確認してください（256字以内）。'],
  password: ['fs-mail-password', 'パスワードを確認してください（ユーザー名を入力した場合は必須。ユーザー名が空欄ならパスワードも空欄。1024字以内）。'],
  fromAddress: ['fs-mail-from', '差出人のアドレスを確認してください（表示名を含まないアドレス）。'],
  fromDisplayName: ['fs-mail-from-name', '差出人名を確認してください（1〜64字。改行・制御文字は使えません）。'],
  recipient: ['fs-mail-recipient', '確認メールの送り先のアドレスを確認してください。'],
 };
 const RATE = '送信は1分に1回までです。少し待ってから送ってください。';
 const LIMIT = '送信の上限（起動してから10回）に達しました。待っても送れません。サーバーを再起動してコードの入力からやり直すか、SEM_SETUP_WEB=disabled にしてコマンドで初期設定してください（docs/auth/INIT-STORAGE-DEPLOY.ja.md）。';
 async function sendMail(button) {
  if (busy) return;
  const value = id => $(id).value;
  const to = value('fs-mail-recipient').trim();
  const body = {
   operationId: hex32(), // 保存のたびに新しい番号（直前の結果を返させない）
   host: value('fs-mail-host').trim(), port: Number(value('fs-mail-port')), security: value('fs-mail-security'),
   username: value('fs-mail-username').trim(), password: value('fs-mail-password'),
   fromAddress: value('fs-mail-from').trim(), fromDisplayName: value('fs-mail-from-name').trim(), recipient: to,
  };
  clearError(); setBusy(true, button); say('確認メールを送っています。画面を閉じずにお待ちください。');
  const r = await post('/api/first-setup/mail', body);
  // 送信後の段階はサーバーに聞く。読み直しで画面を移さないために覚える。
  const after = r.status === 200 ? (await api('GET', '/api/first-setup/state')).json?.stage : null;
  setBusy(false, button);
  if (r.status === 200 && typeof r.json?.result === 'string') {
   mailToken = null;
   serverStage = after === 'admin' ? 'admin' : r.json.stage;
   if (r.json.stage === 'mail-sent-verify') { recipient = to; sentHere = true; showWaiting(); say('確認メールを送りました。'); }
   else {
    showMail();
    fail((TEST[r.json.result] ?? '送信できませんでした。') + ' 確認メールは送れていません。入力を直して、もう一度送ってください（次の送信は1分後から）。');
   }
   schedule(); return;
  }
  say('');
  const code = r.json?.code;
  if (r.status === 400 && code === 'invalid-input') {
   const [id, message] = FIELDS[r.json.field] ?? [null, '入力内容を確認してください。'];
   show('mail'); fail(message, id ? $(id) : null); schedule(); return;
  }
  if (r.status === 429) { fail(code === 'send-limit' ? LIMIT : RATE); schedule(); return; }
  if (r.status === 503) { fail('確認メールを送る準備ができませんでした（サーバーの暗号鍵を読めません）。サーバーの運用者に連絡してください。'); schedule(); return; }
  if (r.status === 0 || r.status === 502 || r.status === 504) { await refresh({ focus: false }); fail('サーバーとの接続が切れました。現在の状態を表示しています。確認メールが届かない場合は、1分たってから送り直してください。'); return; }
  if (r.status === 409 || sessionGone(r)) {
   await refresh();
   fail(sessionGone(r) ? SESSION_LOST : code === 'busy' ? '別の送信・登録が実行中です。少し待ってから、もう一度送ってください。' : '送信できる状態ではありません。状態を確認し直しました。');
   return;
  }
  fail('送信できませんでした。入力内容を確認してください。'); schedule();
 }
 $('fs-mail-form').addEventListener('submit', e => { e.preventDefault(); sendMail($('fs-mail-submit')); });
 $('fs-mail-resend').addEventListener('click', e => sendMail(e.currentTarget));
 const toMail = () => { clearError(); showMail(); };
 $('fs-mail-edit').addEventListener('click', toMail);
 $('fs-mail-redo').addEventListener('click', toMail);
 const toAdmin = () => { clearError(); showAdmin(); };
 $('fs-mail-back').addEventListener('click', toAdmin);
 $('fs-wait-back').addEventListener('click', toAdmin);
 $('fs-mail-verify').addEventListener('click', async e => {
  const button = e.currentTarget;
  if (busy || mailToken === null) return;
  clearError(); setBusy(true, button); say('受信を確認しています…');
  const r = await post('/api/first-setup/mail/verify', { token: mailToken });
  setBusy(false, button);
  if (r.status === 200) { mailToken = null; await refresh(); say('受信を確認しました。サービス名と、最初の管理者の登録情報を入力してください。'); return; }
  say('');
  if (r.status === 400 && r.json?.code === 'verification') {
   mailToken = null; await refresh();
   fail(INVALID_LINK + (serverStage === 'admin' ? ' 受信の確認が済んでいる場合は、そのまま登録を続けてください。' : ''));
   return;
  }
  if (sessionGone(r)) { await refresh(); fail(SESSION_LOST); return; }
  fail('確認できませんでした。接続を確かめて、もう一度ボタンを押してください。');
 });

 // ---- ④ 初期管理者 ----
 const ADMIN_ERRORS = {
  'invalid-input': 'メールアドレスまたは表示名の形式が正しくありません（表示名は1〜60文字）。',
  'mail-required': 'メール送信の確認が済んでいません。メール設定からやり直してください。',
  'mail-failed': '確認メールを送れませんでした。作成したリンクは無効にしました。時間をおいて、もう一度「登録を始める」を押してください。続けて失敗する場合は「メール設定をやり直す」で設定を直してください。',
  'pending-exists': '確認待ちの登録が既にあります。サーバーの運用者に連絡してください。',
  'email-in-use': 'このメールアドレスは既に使われています。別のアドレスを入力してください。',
  busy: '別の操作が実行中です。しばらくお待ちください。',
  state: '登録できる状態ではありません。状態を確認し直しました。',
 };
 $('fs-admin-form').addEventListener('submit', async e => {
  e.preventDefault();
  if (busy) return;
  const service = $('fs-service'), email = $('fs-email'), name = $('fs-name'), submit = $('fs-admin-submit'), redo = $('fs-mail-redo');
  clearError();
  if (!service.value.trim()) { fail('サービス名を入力してください。', service); return; }
  if (!email.value.trim()) { fail('メールアドレスを入力してください。', email); return; }
  if (!name.value.trim()) { fail('表示名を入力してください。', name); return; }
  setBusy(true, submit, redo); say('登録しています。画面を閉じずにお待ちください。');
  const r = await post('/api/first-setup/admin', { operationId: hex32(), email: email.value.trim(), displayName: name.value.trim(), serviceName: service.value.trim() });
  setBusy(false, submit, redo);
  if (r.status === 200 && r.json?.stage === 'mail-sent') {
   serverStage = 'mail-sent'; clearTimeout(pollTimer); forget(); service.value = ''; email.value = ''; name.value = '';
   show('mail-sent', '確認メールを送りました。'); return;
  }
  say('');
  if (r.status === 0) { await refresh({ focus: false }); fail('サーバーとの接続が切れました。現在の状態を表示しています。'); return; }
  const code = r.json?.code;
  if (r.status === 409 && (code === 'already-initialized' || code === 'admin-exists')) { await finished(false); return; }
  if (sessionGone(r)) { await refresh(); fail(SESSION_LOST); return; }
  if (code === 'mail-required' || code === 'state') { await refresh(); fail(ADMIN_ERRORS[code]); return; }
  if (code === 'invalid-input' && r.json.field === 'serviceName') { fail('サービス名を確認してください（1〜60文字。制御文字・URL・{{ }}は使えません）。', service); schedule(); return; }
  fail(ADMIN_ERRORS[code] ?? '登録できませんでした。サーバーの運用者がログの SEM_SETUP_ADMIN の行を確認してください。', code === 'invalid-input' ? email : null);
  schedule();
 });

 // 確認メールのリンク（#mail-verify=…）：トークンはメモリへ移してすぐURLから消す。同じタブへ貼り付けた場合（ハッシュだけの移動）も受け取る。
 function takeToken() {
  if (!location.hash.startsWith('#mail-verify=')) return false;
  const match = /^#mail-verify=([A-Za-z0-9_-]{43})$/.exec(location.hash);
  if (match) mailToken = match[1]; else badLink = true; // 形が違う値は使わないが、黙って無視もしない
  history.replaceState(null, '', location.pathname);
  return true;
 }
 addEventListener('hashchange', () => { if (takeToken() && !busy) refresh(); });

 takeToken();
 refresh();
})();
