'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// 本人側の復旧（WP05 PR④a）の実ブラウザー検査。SEM_FOCUSED_RECOVERY=1 で product-authentication-browser.cjs から呼ぶ。
// 合成認証ホスト（SEM_RECOVERY_FIXTURE=1。合成利用者・記録用メール送信器・製品UI配布物の静的配信）を別portで起動し、
// Chromiumの仮想認証器（CDP WebAuthn）で実際のattestation／assertionをIdentityに検証させる。実SMTP・実メール・実鍵は使わない。
// 管理者起点の復旧は、検査が管理者としてログインし実際の /api/admin/recovery/begin→start を呼んで始める（画面は後続のため直接APIを呼ぶ）。
// ホスト緊急復旧の準備は、運用者コマンドが内部で呼ぶ HostEmergencyOperator.IssueAsync を合成ホストの検査専用操作から呼ぶ
// （コマンド本体＝保全スナップショット・StorageLease・SMTPはブラウザー検査から呼べないため。docs/ui/ACCOUNT-RECOVERY-CONNECTION.ja.md）。
// 確認できること／できないことは docs/ui/ACCOUNT-RECOVERY-CONNECTION.ja.md に記す。
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), https = require('node:https'), http = require('node:http');

const PORT = (18800+PO);
const origin = `https://localhost:${PORT}`;
const addr = id => `${id}@example.invalid`;
const ADMIN = 'rc-admin';
const target = key => 'rc-user-' + key;
const host = key => 'rc-host-' + key;
const INVALID = '復旧リンクは無効、期限切れ、または使用済みです。';
const sleep = ms => new Promise(r => setTimeout(r, ms));

function getText(url) {
 return new Promise((resolve, reject) => {
  const lib = url.startsWith('https:') ? https : http;
  lib.get(url, { rejectUnauthorized: false, timeout: 5000 }, r => { let body = ''; r.setEncoding('utf8'); r.on('data', d => body += d); r.on('end', () => resolve({ status: r.statusCode, headers: r.headers, body })); }).on('error', reject);
 });
}
function postJson(url, method = 'POST') {
 return new Promise((resolve, reject) => {
  const lib = url.startsWith('https:') ? https : http;
  const q = lib.request(url, { method, rejectUnauthorized: false, timeout: 15000, headers: { 'Content-Length': 0 } }, r => { let body = ''; r.setEncoding('utf8'); r.on('data', d => body += d); r.on('end', () => { let json = null; try { json = JSON.parse(body); } catch { /* 本文なし */ } resolve({ status: r.statusCode, json }); }); });
  q.on('error', reject); q.end();
 });
}

module.exports = async function ({ browser, reference, base, check, appearanceReady, start, stop, ready, fixtureDll, webDll, productPage }) {
 console.log('本人側の復旧: 合成認証ホスト（仮想認証器）');
 const report = check; check = (value, label) => { if (process.env.SEM_RECOVERY_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };
 const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sem-recovery-')), state = path.join(root, 'state');
 const fixture = start(fixtureDll, {
  SEM_AUTH_FIXTURE_DIRECTORY: state, SEM_AUTH_FIXTURE_PORT: String(PORT), SEM_AUTH_FIXTURE_RESUME: '0', SEM_AUTH_FIXTURE_TRUST_LOOPBACK: '1',
  SEM_RECOVERY_FIXTURE: '1', SEM_JOIN_FIXTURE: '1', SEM_JOIN_FIXTURE_UI: path.dirname(webDll)
 });
 const clients = [], tokens = [], requestUrls = [];
 let nextClient = 1;
 try {
  await ready(origin, fixture);

  // ---- 補助 ----
  const fixtureJson = async p => JSON.parse((await getText(origin + p)).body);
  const stateOf = id => fixtureJson('/fixture/recovery-state?user=' + id);
  const mailOf = id => fixtureJson('/fixture/recovery-mail?to=' + encodeURIComponent(addr(id)));
  async function waitLink(id, previous = null) {
   for (let n = 0; n < 60; n++) {
    const m = await mailOf(id);
    if (m.link && m.link !== previous) { tokens.push(new URL(m.link).hash.split('token=')[1]); return m.link; }
    await sleep(100);
   }
   throw Error('復旧リンクの記録が増えません');
  }
  async function device(c, { uv = true } = {}) {
   const page = await c.context.newPage();
   page.setDefaultTimeout(10000);
   // 待ち条件の失敗時に原因を切り分けられる診断を付ける（#auth-status・URL・目印の有無・直近の応答）。待ち時間は変えない。
   const recent = [];
   page.on('response', r => { recent.push(r.status() + ' ' + new URL(r.url()).pathname); if (recent.length > 8) recent.shift(); });
   const waitForFunction = page.waitForFunction.bind(page);
   page.waitForFunction = async (...args) => {
    try { return await waitForFunction(...args); }
    catch (e) {
     let state = {};
     try { state = await page.evaluate(() => ({ url: location.pathname + location.hash.split('?')[0], auth: document.querySelector('#auth-status')?.textContent ?? null, status: (document.querySelector('#recovery-status') || document.querySelector('#setup-status'))?.textContent ?? null, state: (document.querySelector('#recovery-status') || document.querySelector('#setup-status'))?.dataset.state ?? null, hint: Object.keys(localStorage).includes('sem.passkey-hint') })); } catch { state = { unreadable: true }; }
     throw Error(String(e.message).split('\n')[0] + ' 診断=' + JSON.stringify({ ...state, recent: recent.join(',') }));
    }
   };
   page.on('console', m => c.logs.push(m.text()));
   page.on('pageerror', e => c.errors.push(e.message));
   page.on('request', r => requestUrls.push(r.url()));
   const cdp = await c.context.newCDPSession(page);
   await cdp.send('WebAuthn.enable');
   const authenticator = (await cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: uv, isUserVerified: uv, automaticPresenceSimulation: true } })).authenticatorId;
   return { page, cdp, authenticator };
  }
  async function client({ uv = true } = {}) {
   const id = nextClient++;
   const context = await browser.newContext({ ignoreHTTPSErrors: true, extraHTTPHeaders: { 'X-Forwarded-For': `203.0.116.${id}` } });
   const external = [];
   await context.route('**/*', route => { const u = new URL(route.request().url()); if (u.hostname !== 'localhost') { external.push(u.hostname); return route.abort(); } return route.continue(); });
   const c = { id, context, logs: [], errors: [], external };
   Object.assign(c, await device(c, { uv }));
   clients.push(c);
   return c;
  }
  const credentials = async d => (await d.cdp.send('WebAuthn.getCredentials', { authenticatorId: d.authenticator })).credentials;
  async function cloneKey(from, to) { for (const credential of await credentials(from)) await to.cdp.send('WebAuthn.addCredential', { authenticatorId: to.authenticator, credential }); }
  async function seedKey(d, userId) {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   const status = await d.page.evaluate(async user => {
    const token = (await (await fetch('/api/auth/csrf')).json()).token, headers = { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token };
    const options = await (await fetch(`/fixture/account-passkey/create-options?user=${user}`, { method: 'POST', headers, body: '{}' })).json();
    const credential = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options) });
    return (await fetch(`/fixture/account-passkey/create?user=${user}`, { method: 'POST', headers, body: JSON.stringify(credential.toJSON()) })).status;
   }, userId);
   assert.equal(status, 200, '最初の鍵の保存');
  }
  async function signedIn(page) {
   try { await page.waitForSelector('#signed-in-person', { timeout: 15000 }); }
   catch (e) { throw Error(`ログイン後の画面に到達しません: ${(await page.locator('#app').innerText()).slice(0, 300)}`); }
  }
  async function loginAs(d, id) {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   await d.page.fill('input[name=email]', addr(id));
   await d.page.click('#login-form button.primary');
   await signedIn(d.page);
  }
  // ログインに失敗する（画面のログインを試みても通常画面に入れない）。
  async function loginFails(d, id) {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   await require('./webauthn-no-match.cjs')(d); // 一致する鍵が無いgetは利用者が閉じた場合と同じNotAllowedErrorで終わらせる（保留に依存しない）
   await d.page.fill('input[name=email]', addr(id));
   await d.page.click('#login-form button.primary');
   await d.page.waitForFunction(() => { const s = document.querySelector('#auth-status'); return !!s && !s.hidden && s.textContent !== '端末で本人確認を行ってください。' && s.textContent !== ''; });
   return (await d.page.locator('#signed-in-person').count()) === 0 && (await apiStatus(d, '/api/auth/session')) === 401;
  }
  const apiStatus = (d, p) => d.page.evaluate(async p => (await fetch(p, { credentials: 'same-origin', cache: 'no-store' })).status, p);
  const waitState = (c, s) => c.page.waitForSelector(`#recovery-state[data-state=${s}]`);
  async function openLink(c, link, s = 'confirm') { await c.page.goto('about:blank'); await c.page.goto(link); await waitState(c, s); }
  async function confirm(c) { await c.page.click('#recovery-confirm'); await waitState(c, 'passkey'); }
  const statusText = c => c.page.locator('#recovery-status').textContent();
  const waitStatus = (c, kind) => c.page.waitForFunction(k => document.querySelector('#recovery-status')?.dataset.state === k, kind);
  const storageClean = c => c.page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1'));
  const cookieNames = async c => (await c.context.cookies()).map(x => x.name);

  // 管理者として実際の begin→start を呼ぶ（管理者本人のassertion・UV必須）。画面は後続のため直接APIを呼ぶ。
  const adminApi = (admin, targetId, reason = '検査のための復旧開始') => admin.page.evaluate(async ([targetId, reason]) => {
   const call = async (action, body) => {
    const token = (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
    const r = await fetch('/api/admin/recovery/' + action, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
    let json = null; try { json = await r.json(); } catch { /* 本文なし */ }
    return { status: r.status, json };
   };
   const begin = await call('begin', { targetId, reason });
   if (begin.status !== 200) return { step: 'begin', status: begin.status };
   const assertion = await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(begin.json.options) });
   const started = await call('start', { challengeId: begin.json.challengeId, targetId, reason, credential: JSON.stringify(assertion.toJSON()), confirm: true });
   return { step: 'start', status: started.status, mailAccepted: started.json?.mailAccepted, operation: started.json?.operation?.status };
  }, [targetId, reason]);
  async function adminStart(admin, key) {
   const r = await adminApi(admin, target(key));
   assert(r.step === 'start' && r.status === 200 && r.mailAccepted === true && r.operation === 'Pending', `管理者の復旧開始に失敗: ${JSON.stringify(r)}`);
   return waitLink(target(key));
  }
  const recoveryApi = (c, action, body) => c.page.evaluate(async ([action, body]) => {
   const token = (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
   const r = await fetch('/api/recovery/' + action, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
   let json = null; try { json = await r.json(); } catch { /* 本文なし */ }
   return { status: r.status, json };
  }, [action, body]);
  // 古い鍵（サーバーから削除済み）のassertionでログインを試みる。サーバー側が資格情報を拒否することを確かめる。
  async function oldKeyLogin(d, id) {
   const keys = await credentials(d);
   assert(keys.length >= 1, '古い鍵が認証器にある');
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   return d.page.evaluate(async ([email, ids]) => {
    const csrf = async () => (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
    const post = async (action, body) => fetch('/api/auth/' + action, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': await csrf() }, body: JSON.stringify(body) });
    const optionsResponse = await post('login-options', { email });
    const options = await optionsResponse.json().catch(() => ({}));
    // 停止中のアカウントでは、サーバーがそもそもログインの challenge を発行しない（旧キーを試す前に拒否）。
    if (!optionsResponse.ok || !options.challenge) return { loginStatus: optionsResponse.status, session: (await fetch('/api/auth/session', { cache: 'no-store' })).status, refusedEarly: true };
    options.allowCredentials = ids.map(id => ({ type: 'public-key', id }));
    const assertion = await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options) });
    const login = await post('login', { credential: JSON.stringify(assertion.toJSON()) });
    return { loginStatus: login.status, session: (await fetch('/api/auth/session', { cache: 'no-store' })).status };
   }, [addr(id), keys.map(k => k.credentialId.replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, ''))]);
  }

  // 管理者（全体管理者）を1人、全場面で共有する。
  const admin = await client();
  await seedKey(admin, ADMIN);
  await loginAs(admin, ADMIN);

  // ---- 0. 配布の許可リスト（製品ホストの実出力と比べる。demoでは復旧も新JSも有効にならない） ----
  {
   const product = await getText(base + '/'), asset = await getText(base + '/assets/recovery-view.js');
   const sources = html => [...html.matchAll(/<script src="([^"]+)">/g)].map(m => m[1]);
   const mine = await getText(origin + '/');
   check(asset.status === 200 && asset.headers['content-type'].startsWith('text/javascript') && /SemRecoveryView/.test(asset.body), '製品ホストは新JSを許可リスト経由で配布');
   check(sources(product.body).join() === sources(mine.body).join() && sources(product.body).includes('/assets/recovery-view.js') && sources(product.body).at(-1) === '/assets/authentication.js', '合成ホストのscript一覧が製品ホストの出力と一致');
   const demoOrigin = new URL(reference.url()).origin;
   check((await getText(demoOrigin + '/assets/recovery-view.js')).status === 404, 'demo配置では新JSを配らない');
   const demoStatus = (await getText(demoOrigin + '/api/recovery/status')).status;
   const demoConfirm = await new Promise((resolve, reject) => { const q = http.request(demoOrigin + '/api/recovery/confirm', { method: 'POST' }, r => { r.resume(); resolve(r.statusCode); }); q.on('error', reject); q.end(); });
   check([404, 405].includes(demoStatus) && [404, 405].includes(demoConfirm), 'demo配置では復旧APIが有効にならない');
   check((await getText(base + '/assets/other-view.js')).status === 404, '許可リスト外のjsは配らない');
   // 製品ホスト（SMTP未設定・復旧行なし）でも、トークンなしで開けば説明だけ（成功を装わない）。
   const fresh = await browser.newContext({ ignoreHTTPSErrors: true });
   try {
    const p = await fresh.newPage();
    await p.goto(`${base}/#/account/recovery`);
    await p.waitForSelector('#recovery-state[data-state=intro]');
    const t = await p.locator('#recovery-message').textContent();
    check(t.includes('復旧メールのリンクから開きます') && t.includes('運用者') && await p.locator('#recovery-confirm,#recovery-passkey').count() === 0, 'トークンなしで開いた場合は説明だけ（確認・登録の操作を出さない）');
   } finally { await fresh.close(); }
  }

  // ---- 1. 管理者起点の一連（実API→旧キー・旧セッション失効→メール→リンク→確認→実attestation→実ログイン） ----
  {
   const id = target('main');
   const T = await client(), oldDevice = await client();
   await seedKey(T, id);
   await loginAs(T, id);
   await cloneKey(T, oldDevice); // 旧キーを持つ別端末（署名カウンターは保存済みの値と同じ）
   const before = await stateOf(id);
   check(before.enabled && before.passkeys === 1 && before.invitations === 1 && !before.isAdmin, '開始前：有効・鍵1・業務データ（招待）1・一般利用者');
   check(await apiStatus(T, '/api/auth/session') === 200, '開始前：対象者は通常ログイン中（旧セッション）');

   const link = await adminStart(admin, 'main');
   const token = tokens.at(-1);
   const s1 = await stateOf(id);
   check(s1.enabled === false && s1.passkeys === 0 && s1.emailConfirmed === true && s1.stamp !== before.stamp, '開始で対象者の旧キーを全削除・アカウント停止・stamp更新（メール確認済みは保持）');
   check(s1.id === before.id && s1.isAdmin === false && s1.displayName === before.displayName && s1.invitations === 1 && s1.emailMatches, '開始してもID・役割・表示名・メール・業務データは保持');
   check(s1.operations.length === 1 && s1.operations[0].status === 'Pending' && s1.operations[0].mode === 'Administrator' && s1.operations[0].hasToken, '復旧行は Pending・管理者起点・トークンあり');
   check(await apiStatus(T, '/api/auth/session') === 401 && await apiStatus(T, '/api/ui/events') === 401, '旧セッションは開始で失効（次の要求で401）');
   check(await loginFails(T, id), '開始後は旧キーでも通常ログインできない（停止中）');
   check((await mailOf(id)).subjects.length === 1, '復旧リンクのメールは1通（合成の記録用送信器）');

   // リンクを開く：URLからトークンが消え、開いただけでは何も消費しない。
   const R = await client();
   await openLink(R, link);
   check(!R.page.url().includes(token) && R.page.url().endsWith('#/account/recovery'), '復旧リンクを開くとURLからトークンが消える');
   check(await R.page.evaluate(t => !document.documentElement.outerHTML.includes(t) && !location.href.includes(t) && !document.referrer.includes(t), token), 'DOM・URLにトークンを残さない');
   check(await R.page.locator('#recovery-confirm').isEnabled() && await R.page.locator('.flow-steps li.active').textContent() === '保存済みメール確認', '確認はボタン操作を待つ（段階：保存済みメール確認）');
   const s2 = await stateOf(id);
   check(s2.operations[0].status === 'Pending' && s2.operations[0].hasToken && !s2.operations[0].hasGrant, '開いただけではトークンを消費しない');
   check(await apiStatus(R, '/api/recovery/status') === 401, 'ボタンを押すまで限定セッションは発行されない');
   await R.page.reload();
   await waitState(R, 'intro');
   check(!(await R.page.locator('#recovery-message').textContent()).includes(token) && await R.page.locator('#recovery-confirm').count() === 0, '再読込ではトークンを復元しない（説明だけ）');
   await openLink(R, link);
   check(await R.page.locator('#recovery-confirm').isEnabled(), '読込だけではリンクを消費していない（もう一度開いて確認できる）');
   // 通信失敗・429では、リンクを失わず再試行できる。
   await R.page.route('**/api/recovery/confirm', r => r.abort());
   await R.page.click('#recovery-confirm');
   await waitStatus(R, 'error');
   check((await statusText(R)).includes('通信できませんでした') && await R.page.locator('#recovery-confirm').isEnabled(), '確認の通信失敗は区別して表示し、再試行できる');
   await R.page.unroute('**/api/recovery/confirm');
   await R.page.route('**/api/recovery/confirm', r => r.fulfill({ status: 429, contentType: 'application/json', body: JSON.stringify({ error: '時間をおいてお試しください。' }) }));
   await R.page.click('#recovery-confirm');
   await R.page.waitForFunction(() => document.querySelector('#recovery-status')?.textContent.includes('操作が多すぎます'));
   check(await R.page.locator('#recovery-confirm').isEnabled(), '429は操作過多として区別し、再試行できる');
   await R.page.unroute('**/api/recovery/confirm');
   check((await stateOf(id)).operations[0].hasToken, '失敗した試行ではリンクを消費していない');

   await confirm(R);
   check((await R.page.locator('#recovery-name').textContent()) === '合成 復旧対象 main' && await R.page.locator('.flow-steps li.active').textContent() === '新しいパスキー登録', '確認後は表示名と段階（新しいパスキー登録）を表示');
   check(await R.page.locator('#recovery-expires').textContent().then(t => /^登録の期限：\d{4}\/\d{2}\/\d{2} \d{2}:\d{2}$/.test(t)), '期限を表示');
   const s3 = await stateOf(id);
   check(s3.operations[0].status === 'EmailConfirmed' && !s3.operations[0].hasToken && s3.operations[0].hasGrant && s3.enabled === false, '確認でトークンを消費しグラントを発行。まだ有効化されない');
   const cookie = (await R.context.cookies()).find(x => x.name === '__Host-SEM-Recovery');
   check(cookie && cookie.httpOnly && cookie.secure && cookie.sameSite === 'Strict' && cookie.expires === -1, '限定Cookieは別名・HttpOnly・Secure・Strict・非永続');
   check(await R.page.evaluate(() => !document.cookie.includes('SEM-Recovery')), '限定CookieをJSから読めない');
   check(await apiStatus(R, '/api/auth/session') === 401 && await apiStatus(R, '/api/ui/events') === 401 && await apiStatus(R, '/api/admin/recovery/state') === 401 && await apiStatus(R, '/api/join/status') === 401 && await apiStatus(R, '/api/account/passkeys/state') === 401, '復旧中は通常セッション・業務API・管理者API・他フローに入れない');
   await R.page.goto(origin + '/#/');
   await R.page.waitForSelector('#login-form');
   check(await R.page.locator('#signed-in-person,tbody').count() === 0, '復旧中のまま業務画面（イベント一覧）を開くとログイン画面');
   await R.page.goto(origin + '/#/account/recovery');
   await waitState(R, 'passkey');
   check(await R.page.locator('#recovery-name').textContent() === '合成 復旧対象 main', 'リロード後も状態確認（status）だけで段階を復元する');
   // 別のメールアドレスでは完了できない（余分な項目は拒否され、状態は変わらない）。
   const extra = await recoveryApi(R, 'complete', { credential: 'x', email: 'other@example.invalid' });
   const s4 = await stateOf(id);
   check(extra.status === 400 && s4.enabled === false && s4.passkeys === 0 && s4.emailMatches && s4.operations[0].status === 'EmailConfirmed', '別のメールアドレスを添えた完了は拒否される（状態不変）');

   // 仮想認証器で実際に作成（attestationの署名・challenge・Origin・RP・UVをIdentityが検証する）。完了ではログインCookieを発行しない。
   await R.page.click('#recovery-passkey');
   await R.page.waitForSelector('#login-form');
   await R.page.waitForSelector('#login-notice');
   check((await R.page.locator('#login-notice').textContent()).includes('新しいパスキーでログインしてください') && await R.page.locator('#signed-in-person').count() === 0, '完了後は通常のログイン画面へ戻り、新しいパスキーでログインするよう案内');
   const names = await cookieNames(R);
   check(!names.includes('__Host-SEM-Recovery') && !names.includes('__Host-SEM-Auth') && await apiStatus(R, '/api/auth/session') === 401, '完了で限定Cookieを消し、ログインCookieは発行しない（セッション401）');
   check((await credentials(R)).length === 1, '仮想認証器に作成された資格情報は1件');
   const s5 = await stateOf(id);
   check(s5.enabled && s5.emailConfirmed && s5.passkeys === 1 && s5.id === before.id && s5.isAdmin === false && s5.displayName === before.displayName && s5.invitations === 1 && s5.emailMatches && s5.stamp !== s1.stamp, '復旧後：有効・鍵1・ID・役割・表示名・メール・業務データを保持・stamp再更新');
   check(s5.operations[0].status === 'Completed' && !s5.operations[0].hasToken && !s5.operations[0].hasGrant && !s5.operations[0].disabledForRecovery, '復旧行は Completed（トークン・グラントなし）');
   const actions = s5.audits.map(a => a.action);
   check(['RecoveryStarted', 'RecoveryEmailConfirmed', 'RecoveryCompleted'].every(a => actions.includes(a)), '開始・確認・完了の監査が記録される');
   // 実際のログイン：新しいパスキーのassertion署名をIdentityが検証する。
   await R.page.fill('input[name=email]', addr(id));
   await R.page.click('#login-form button.primary');
   await signedIn(R.page);
   check((await R.page.locator('#signed-in-person').textContent()).includes('合成 復旧対象 main'), '新しいパスキーで通常ログインできる（assertionの署名をIdentityが検証）');
   const session = await R.page.evaluate(async () => (await (await fetch('/api/auth/session', { cache: 'no-store' })).json()));
   check(session.id === id && session.isAdmin === false && await apiStatus(R, '/api/ui/events') === 200, '同じ利用者ID・役割のまま通常セッションで業務API（合成）に入れる');
   // 旧キーでは入れない：古い鍵のassertionをサーバーが拒否する。
   const old = await oldKeyLogin(oldDevice, id);
   check(old.loginStatus >= 400 && old.session === 401, '旧キーのassertionではログインできない（サーバーが拒否）');
   check(await loginFails(oldDevice, id), '旧キーだけを持つ端末では画面のログインもできない');
   // 使用済みリンクは再使用できない（理由は区別しない）。
   const again = await client();
   await openLink(again, link);
   await again.page.click('#recovery-confirm');
   await waitState(again, 'invalid');
   check((await again.page.locator('#recovery-message').textContent()) === INVALID && await apiStatus(again, '/api/recovery/status') === 401, '復旧リンクの二重使用は拒否され、限定セッションを得られない');
   check(await storageClean(R), 'localStorage／sessionStorageへ復旧情報を保存しない');
   // 管理者の状態表示でも完了済み。
   const adminState = await admin.page.evaluate(async () => (await (await fetch('/api/admin/recovery/state', { cache: 'no-store' })).json()));
   check(adminState.operations.some(o => o.targetId === id && o.status === 'Completed' && o.mode === 'Administrator'), '管理者の状態表示でも完了済み');
  }

  // ---- 2. UVなしの仮想認証器では作成も完了もできない ----
  {
   const id = target('nouv');
   const T = await client(); await seedKey(T, id);
   const link = await adminStart(admin, 'nouv');
   const R = await client({ uv: false });
   await openLink(R, link); await confirm(R);
   await R.page.click('#recovery-passkey');
   await waitStatus(R, 'error');
   const s = await stateOf(id);
   check((await credentials(R)).length === 0 && s.enabled === false && s.passkeys === 0 && await apiStatus(R, '/api/auth/session') === 401, 'UV必須のoptionsでUVなしの認証器は資格情報を作れず、復旧は完了しない');
   check(await R.page.locator('#recovery-passkey').isEnabled(), '失敗後は再試行できる');
   // optionsをUV不要へ書き換えてUVなしの資格情報を作らせても、サーバー側が拒否する。
   const id2 = target('nouv2');
   const T2 = await client(); await seedKey(T2, id2);
   const link2 = await adminStart(admin, 'nouv2');
   const R2 = await client({ uv: false });
   await openLink(R2, link2); await confirm(R2);
   let issuedAttempt = false, completeStatus = null;
   await R2.page.route('**/api/recovery/passkey-options', async route => {
    const response = await route.fetch(); const json = await response.json();
    json.authenticatorSelection = { ...(json.authenticatorSelection || {}), userVerification: 'discouraged' };
    issuedAttempt = response.headersArray().some(h => h.name.toLowerCase() === 'set-cookie' && h.value.includes('__Host-SEM-EnrollmentAttempt'));
    await route.fulfill({ response, json });
   });
   R2.page.on('response', r => { if (new URL(r.url()).pathname === '/api/recovery/complete') completeStatus = r.status(); });
   await R2.page.click('#recovery-passkey');
   await waitStatus(R2, 'error');
   const s2 = await stateOf(id2);
   check((await credentials(R2)).length === 1 && completeStatus === 400 && s2.enabled === false && s2.passkeys === 0 && s2.operations[0].status === 'EmailConfirmed', 'UVなしの資格情報はサーバーが拒否する（有効化されず、鍵も保存されない）');
   check(issuedAttempt, '400の前提：optionsでchallenge用Cookieは発行済み（challenge切れが原因ではない）');
   check(await apiStatus(R2, '/api/auth/session') === 401 && await R2.page.locator('#recovery-passkey').isEnabled(), '拒否後も通常セッションは発行されず、画面から再試行できる');
  }

  // ---- 3. 期限切れ・グラント切れ・メール変更／stamp更新後の確認 ----
  {
   // リンクの期限切れ：確認は拒否され、アカウントは停止のまま（管理者が再開始する）。
   let id = target('expire');
   await seedKey(await client(), id);
   let link = await adminStart(admin, 'expire');
   check((await postJson(`${origin}/fixture/recovery-expire?user=${id}&what=link`)).status === 200, '合成：復旧リンクの期限だけを過去へ');
   const E = await client();
   await openLink(E, link); await E.page.click('#recovery-confirm'); await waitState(E, 'invalid');
   let s = await stateOf(id);
   check((await E.page.locator('#recovery-message').textContent()) === INVALID && await apiStatus(E, '/api/recovery/status') === 401 && s.enabled === false, '期限切れの復旧リンクは拒否される（限定セッションなし・停止のまま）');
   check(await E.page.locator('#recovery-state a').count() === 1 && await E.page.locator('#recovery-state a[href="#/login"]').count() === 1, '無効表示ではログイン画面へ戻る導線だけを出す');
   // 確認後にグラントが切れた：登録に進めない。
   id = target('grant');
   await seedKey(await client(), id);
   link = await adminStart(admin, 'grant');
   const G = await client();
   await openLink(G, link); await confirm(G);
   await postJson(`${origin}/fixture/recovery-expire?user=${id}&what=grant`);
   await G.page.click('#recovery-passkey');
   await waitState(G, 'invalid');
   s = await stateOf(id);
   check(s.enabled === false && s.passkeys === 0 && (await G.page.locator('#recovery-message').textContent()).includes('復旧の手続きを続行できません'), '確認後にグラントが切れると新しいキーを登録できない（停止のまま）');
   // メール変更・stamp更新後の確認は拒否（誤り・期限切れ・使用済みと同じ固定文）。
   for (const [key, what] of [['tamperemail', 'email'], ['tamperstamp', 'stamp']]) {
    id = target(key);
    await seedKey(await client(), id);
    link = await adminStart(admin, key);
    check((await postJson(`${origin}/fixture/recovery-tamper?user=${id}&what=${what}`)).status === 200, `合成：開始後に${what === 'email' ? '保存済みメールの変更' : 'SecurityStampの更新'}`);
    const C = await client();
    await openLink(C, link); await C.page.click('#recovery-confirm'); await waitState(C, 'invalid');
    s = await stateOf(id);
    check((await C.page.locator('#recovery-message').textContent()) === INVALID && await apiStatus(C, '/api/recovery/status') === 401 && s.enabled === false && s.passkeys === 0, `${what === 'email' ? 'メール変更' : 'stamp更新'}後の確認は拒否され、理由は区別しない`);
   }
  }

  // ---- 4. 他用途のトークン・誤ったトークンは同じ拒否 ----
  {
   const C = await client();
   const email = 'rc-join-other@example.invalid';
   await C.page.goto(origin + '/#/login');
   await C.page.waitForSelector('#login-form');
   const started = await C.page.evaluate(async email => {
    const token = (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
    return (await fetch('/api/join/start', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify({ invite: 'join-ok-misc', name: '合成 他用途', reading: 'ごうせい', email }) })).status;
   }, email);
   assert.equal(started, 202, '招待登録の開始');
   let joinLink = null;
   for (let n = 0; n < 50 && !joinLink; n++) { joinLink = (await fixtureJson('/fixture/join-mail')).link; if (!joinLink) await sleep(100); }
   const joinToken = new URL(joinLink).hash.split('token=')[1];
   tokens.push(joinToken);
   const wrongToken = 'A'.repeat(43);
   const messages = [];
   for (const t of [joinToken, wrongToken]) {
    const P = await client();
    await openLink(P, `${origin}/#/account/recovery?token=${t}`);
    await P.page.click('#recovery-confirm');
    await waitState(P, 'invalid');
    messages.push(await P.page.locator('#recovery-message').textContent());
   }
   check(messages[0] === INVALID && messages[1] === INVALID, '他用途（招待登録）のトークンも誤ったトークンも同じ固定文で拒否し、理由を区別しない');
   const join = await fixtureJson(`/fixture/join-state?email=${encodeURIComponent(email)}`);
   check(join.exists && join.enabled === false && join.emailConfirmed === false, '復旧の確認に使われても招待登録のトークンは消費されない');
   const M = await client();
   await openLink(M, `${origin}/#/account/recovery?token=!!bad!!`, 'invalid');
   check((await M.page.locator('#recovery-message').textContent()).includes('復旧リンクが正しくありません') && await M.page.locator('#recovery-confirm').count() === 0, '形式不正のトークンは確認を出さず、URLからも消す');
   check(!M.page.url().includes('bad'), '形式不正のトークンもURLから消す');
  }

  // ---- 5. 取消・通信失敗・非対応・フロー中の再描画抑止 ----
  {
   const id = target('edge');
   await seedKey(await client(), id);
   const link = await adminStart(admin, 'edge');
   const E = await client();
   await openLink(E, link); await confirm(E);
   await E.page.evaluate(() => { navigator.credentials.create = () => Promise.reject(new DOMException('synthetic cancellation', 'NotAllowedError')); });
   await E.page.click('#recovery-passkey');
   await waitStatus(E, 'error');
   check((await statusText(E)).includes('中断') && await E.page.locator('#recovery-passkey').isEnabled(), 'ユーザー取消（NotAllowedError）は中断として区別し、再試行できる');
   await E.page.evaluate(() => { navigator.credentials.create = () => Promise.reject(new DOMException('synthetic duplicate', 'InvalidStateError')); });
   await E.page.click('#recovery-passkey');
   await E.page.waitForFunction(() => document.querySelector('#recovery-status')?.textContent.includes('すでに同じ登録'));
   check(await E.page.locator('#recovery-passkey').isEnabled(), 'InvalidStateError は取消と別の文言で表示し、再試行できる');
   await E.page.route('**/api/recovery/passkey-options', r => r.abort());
   await E.page.click('#recovery-passkey');
   await E.page.waitForFunction(() => document.querySelector('#recovery-status')?.textContent.includes('通信できませんでした'));
   check(await E.page.locator('#recovery-passkey').isEnabled(), '通信失敗は取消と別の文言で表示し、再試行できる');
   await E.page.unroute('**/api/recovery/passkey-options');
   await E.page.route('**/api/recovery/passkey-options', r => r.fulfill({ status: 429, contentType: 'application/json', body: JSON.stringify({ error: '時間をおいてお試しください。' }) }));
   await E.page.click('#recovery-passkey');
   await E.page.waitForFunction(() => document.querySelector('#recovery-status')?.textContent.includes('操作が多すぎます'));
   check(true, '429は操作過多として区別');
   await E.page.unroute('**/api/recovery/passkey-options');
   // 認証器のダイアログ中（create が未解決）にフォーカスが戻っても、画面を作り直さない。
   await E.page.evaluate(() => {
    document.querySelector('#recovery-passkey').dataset.mark = 'same';
    navigator.credentials.create = () => new Promise((_, reject) => { window.__reject = () => reject(new DOMException('synthetic cancellation', 'NotAllowedError')); });
   });
   await E.page.click('#recovery-passkey');
   await E.page.waitForFunction(() => !!window.__reject);
   await E.page.evaluate(() => { window.dispatchEvent(new Event('focus')); document.dispatchEvent(new Event('visibilitychange')); });
   await E.page.waitForTimeout(300);
   check(await E.page.evaluate(() => document.querySelector('#recovery-passkey')?.dataset.mark === 'same' && document.querySelector('#recovery-passkey').disabled), '認証器のダイアログ中はフォーカス復帰でも画面を作り直さない');
   await E.page.evaluate(() => window.__reject());
   await waitStatus(E, 'error');
   check(await E.page.locator('#recovery-passkey').isEnabled(), 'ダイアログを閉じた後は再試行できる');
   // 非対応ブラウザー。
   const hold = await E.context.newPage();
   await hold.addInitScript(() => Object.defineProperty(window, 'PublicKeyCredential', { value: undefined }));
   await hold.goto(`${origin}/#/account/recovery`);
   await hold.waitForSelector('#recovery-state[data-state=passkey]');
   check(await hold.locator('#recovery-passkey').isDisabled() && (await hold.locator('#recovery-status').textContent()).includes('この環境ではパスキーを登録できません'), '非対応ブラウザーでは登録ボタンを無効にして案内');
   await hold.close();
   const s = await stateOf(id);
   check(s.enabled === false && s.passkeys === 0 && s.operations[0].status === 'EmailConfirmed', '失敗・取消・非対応のどれでも有効化されない');
  }

  // ---- 6. ホスト緊急復旧（特権アカウント）：準備だけではアカウントは何も変わらず、確認で初めて失効 ----
  {
   const id = host('main');
   const H = await client(), oldDevice = await client();
   await seedKey(H, id);
   await loginAs(H, id);
   await cloneKey(H, oldDevice);
   const before = await stateOf(id);
   check(before.enabled && before.isAdmin && before.bootstrap && before.passkeys === 1, '開始前：特権アカウント（Bootstrap・全体管理者）が鍵1で通常ログイン中');
   const prepared = await postJson(`${origin}/fixture/recovery-host-prepare?user=${id}`);
   check(prepared.status === 200 && prepared.json.result === 'Prepared' && prepared.json.mailAccepted === true, '運用者の準備（HostEmergencyOperator.IssueAsync）が成功し、復旧リンクを記録用送信器へ送る');
   const link = await waitLink(id);
   const token = tokens.at(-1);
   const s1 = await stateOf(id);
   check(s1.operations.length === 1 && s1.operations[0].status === 'HostPrepared' && s1.operations[0].mode === 'HostEmergency' && s1.audits.some(a => a.action === 'RecoveryHostPrepared' && a.actorType === 'HostOperator'), '準備で復旧行（HostPrepared・HostEmergency）と監査を作る');
   check(s1.enabled === true && s1.passkeys === 1 && s1.stamp === before.stamp, '準備だけではアカウントは何も変わらない（有効・旧キー・stampそのまま）');
   check(await apiStatus(H, '/api/auth/session') === 200, '準備だけでは既存のセッションも失効しない');
   check(await oldKeyLogin(oldDevice, id).then(r => r.loginStatus === 200 && r.session === 200), '準備だけでは旧キーで通常ログインできる');
   // リンクを開いても確認前は何も失効しない。
   const R = await client();
   await openLink(R, link);
   check(!R.page.url().includes(token), '復旧リンクを開くとURLからトークンが消える');
   const s2 = await stateOf(id);
   check(s2.enabled === true && s2.passkeys === 1 && s2.operations[0].status === 'HostPrepared' && s2.operations[0].hasToken, 'リンクを開いただけでは何も失効せず、トークンも消費しない');
   check(await apiStatus(H, '/api/auth/session') === 200, 'リンクを開いただけでは既存のセッションは有効のまま');
   // 確認ボタンで初めて、旧キー全削除・無効化。
   await confirm(R);
   const s3 = await stateOf(id);
   check(s3.enabled === false && s3.passkeys === 0 && s3.stamp !== before.stamp && s3.emailConfirmed && s3.operations[0].status === 'EmailConfirmed' && s3.audits.some(a => a.action === 'RecoveryHostReset'), '確認で初めて旧キーを全削除・アカウントを停止（stamp更新・メール確認は保持）');
   check(await apiStatus(H, '/api/auth/session') === 401, '確認で既存のセッションが失効する');
   check(await apiStatus(R, '/api/auth/session') === 401 && await apiStatus(R, '/api/ui/events') === 401, '復旧中の利用者は通常セッション・業務APIに入れない');
   const old = await oldKeyLogin(oldDevice, id);
   check(old.loginStatus >= 400 && old.session === 401, '確認後は旧キーでログインできない');
   await R.page.click('#recovery-passkey');
   await R.page.waitForSelector('#login-form');
   await R.page.waitForSelector('#login-notice');
   check((await R.page.locator('#login-notice').textContent()).includes('新しいパスキーでログインしてください') && !(await cookieNames(R)).includes('__Host-SEM-Auth'), '完了後はログイン画面へ戻り案内（ログインCookieは発行しない）');
   const s4 = await stateOf(id);
   check(s4.enabled && s4.passkeys === 1 && s4.isAdmin && s4.bootstrap && s4.id === before.id && s4.invitations === 1 && s4.operations[0].status === 'Completed', '復旧後：有効・鍵1・ID・全体管理者・特権・業務データを保持');
   await R.page.fill('input[name=email]', addr(id));
   await R.page.click('#login-form button.primary');
   await signedIn(R.page);
   const session = await R.page.evaluate(async () => (await (await fetch('/api/auth/session', { cache: 'no-store' })).json()));
   check(session.id === id && session.isAdmin === true, '新しいパスキーで通常ログインできる（同じID・全体管理者のまま）');
   const again = await client();
   await openLink(again, link); await again.page.click('#recovery-confirm'); await waitState(again, 'invalid');
   check((await again.page.locator('#recovery-message').textContent()) === INVALID, 'ホスト起点のリンクも二重使用は拒否');
  }
  // 再発行：旧リンクは無効、新リンクだけが有効。期限切れ・stamp更新後の確認ではアカウントに何も起きない。
  {
   const id = host('reissue');
   const H = await client(); await seedKey(H, id);
   const first = (await postJson(`${origin}/fixture/recovery-host-prepare?user=${id}`)).json;
   const link1 = await waitLink(id);
   const again = (await postJson(`${origin}/fixture/recovery-host-prepare?user=${id}`)).json;
   const reissued = (await postJson(`${origin}/fixture/recovery-host-prepare?user=${id}&reissue=true`)).json;
   check(first.result === 'Prepared' && again.result === 'PendingExists' && reissued.result === 'Reissued', '進行中の緊急復旧は再実行を拒否し、明示の再発行だけが置き換える');
   const link2 = await waitLink(id, link1);
   const A = await client();
   await openLink(A, link1); await A.page.click('#recovery-confirm'); await waitState(A, 'invalid');
   check((await A.page.locator('#recovery-message').textContent()) === INVALID && (await stateOf(id)).enabled === true, '再発行された旧リンクは拒否され、アカウントには何も起きない');
   const B = await client();
   await openLink(B, link2);
   check(await B.page.locator('#recovery-confirm').isEnabled() && (await stateOf(id)).passkeys === 1, '新リンクは有効（開いただけでは何も起きない）');

   const idE = host('expire');
   await seedKey(await client(), idE);
   await postJson(`${origin}/fixture/recovery-host-prepare?user=${idE}`);
   const linkE = await waitLink(idE);
   await postJson(`${origin}/fixture/recovery-expire?user=${idE}&what=link`);
   const E = await client();
   await openLink(E, linkE); await E.page.click('#recovery-confirm'); await waitState(E, 'invalid');
   const sE = await stateOf(idE);
   check((await E.page.locator('#recovery-message').textContent()) === INVALID && sE.enabled === true && sE.passkeys === 1, 'ホスト起点の期限切れリンクの確認は拒否され、アカウントには何も起きない');

   const idS = host('stale');
   await seedKey(await client(), idS);
   await postJson(`${origin}/fixture/recovery-host-prepare?user=${idS}`);
   const linkS = await waitLink(idS);
   await postJson(`${origin}/fixture/recovery-tamper?user=${idS}&what=stamp`);
   const S = await client();
   await openLink(S, linkS); await S.page.click('#recovery-confirm'); await waitState(S, 'invalid');
   const sS = await stateOf(idS);
   check((await S.page.locator('#recovery-message').textContent()) === INVALID && sS.enabled === true && sS.passkeys === 1 && sS.operations[0].status === 'HostPrepared', 'stamp更新後の確認は拒否され、アカウントには何も起きない（旧キーのまま）');
  }

  // ---- 7. mock固定の見た目（確認段階＝mock段階2、登録段階＝mock段階3。4幅×明暗） ----
  {
   const id = target('layout');
   await seedKey(await client(), id);
   const link = await adminStart(admin, 'layout');
   const L = await client();
   await openLink(L, link);
   const refOrigin = new URL(reference.url()).origin;
   async function mockStage(stage) {
    await reference.goto(refOrigin + '/#/account/recovery');
    await reference.reload();
    await reference.waitForSelector('#try-recovery');
    await reference.click('#try-recovery');
    for (let i = 0; i < stage; i++) await reference.click('#flow-next');
    await reference.waitForFunction(n => [...document.querySelectorAll('.flow-steps li')].findIndex(l => l.classList.contains('active')) === n, stage);
   }
   const geometry = p => p.evaluate(() => {
    const st = (s, dims) => { const e = document.querySelector(s); if (!e) return null; const c = getComputedStyle(e); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.borderRadius, c.backgroundColor, c.color, c.display, dims ? Math.round(e.getBoundingClientRect().width) : '']; };
    return { panel: st('.preview-page .panel', true), h1: st('.preview-page h1'), crumb: st('.breadcrumb'), notice: st('.preview-notice'), steps: st('.flow-steps', true), step: st('.flow-steps li'), active: st('.flow-steps li.active'), tiny: st('.preview-page .tiny.muted'), button: st('.preview-page button.primary') };
   });
   check(await L.page.locator('.preview-page .breadcrumb,.flow-steps li,.preview-notice').count() === 5 && await L.page.locator('.flow-steps li').count() === 3, '固定mockと同じ breadcrumb／preview-notice／3段階 flow-steps の骨格');
   check(await L.page.locator('input[type=password],[name=pass],#flow-expired,#passkey-name').count() === 0 && await L.page.locator('button').allTextContents().then(t => !t.some(x => x.includes('デモ'))), 'mockの模擬ボタン・パスキー名入力・パスコード欄は移植していない');
   for (const [stage, label] of [[1, '確認段階'], [2, '登録段階']]) {
    if (stage === 2) await confirm(L);
    await mockStage(stage);
    for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
     for (const p of [reference, L.page]) await p.setViewportSize({ width, height: 900 });
     await appearanceReady(reference, scheme); await appearanceReady(L.page, scheme); await L.page.waitForTimeout(50);
     const mock = await geometry(reference), actual = await geometry(L.page);
     for (const key of Object.keys(mock)) if (JSON.stringify(mock[key]) !== JSON.stringify(actual[key])) console.error(`差分 ${key}（${label}・${width}px／${scheme}）\n mock=${JSON.stringify(mock[key])}\n 製品=${JSON.stringify(actual[key])}`);
     check(JSON.stringify(mock) === JSON.stringify(actual), `復旧画面（${label}）が固定mockと同じ寸法・字体・配色（${width}px／${scheme}）`);
     check(await L.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `復旧画面（${label}）の横はみ出しなし（${width}px／${scheme}）`);
    }
   }
  }

  // ---- 8. 秘密値の非残存・外部通信・例外 ----
  for (const c of clients) {
   const text = c.logs.join('\n');
   check(!tokens.some(t => text.includes(t)) && !/attestationObject|clientDataJSON|rawId|publicKey/.test(text), `consoleにトークン・credentialを出さない（client ${c.id}）`);
   check(c.errors.length === 0, `クライアント例外0（client ${c.id}）`);
   check(c.external.length === 0, `外部通信0（client ${c.id}）`);
  }
  check(tokens.length >= 12, `実メールの代わりに記録した復旧リンクを${tokens.length}件使用（合成宛先のみ）`);
  check(!requestUrls.some(u => tokens.some(t => u.includes(t))), 'トークンをクエリ・パスへ載せるリクエストは0');
  check(requestUrls.filter(u => new URL(u).pathname.startsWith('/api/recovery/')).every(u => !u.includes('?')), '復旧APIのリクエストURLにクエリを付けない');
  const finalPageHtml = (await Promise.all(clients.map(async c => c.page.isClosed() ? '' : await c.page.evaluate(() => document.documentElement.outerHTML)))).join('\n');
  check(!tokens.some(t => finalPageHtml.includes(t)), '各画面のDOMに復旧トークンが残らない');
  console.log('本人側の復旧: 仮想認証器による実暗号検証を含め完了（実機・実メール・運用者コマンド経由の準備は未確認）');
 } finally {
  for (const c of clients) await c.context.close().catch(() => {});
  await stop(fixture);
  fs.rmSync(root, { recursive: true, force: true });
 }
};
