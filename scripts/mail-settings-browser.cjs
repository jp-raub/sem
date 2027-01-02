'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// メール送信設定の管理画面 #/admin/mail（MAIL-SETTINGS-REWORK-DESIGN 2.8・4章。T61 PR-2：保存→接続確認→確認メール→理由を書いて承認）の実ブラウザー検査。
// SEM_FOCUSED_MAIL_SETTINGS=1 で product-authentication-browser.cjs から呼ぶ。
// 合成認証ホスト（SEM_MAIL_SETTINGS_FIXTURE=1。合成の全体管理者2人・一般1人、loopbackの偽SMTP 3台、合成の名前解決表、テスト送信の差し込み口、製品UI配布物の静的配信）を別portで起動し、
// Chromiumの仮想認証器（CDP WebAuthn）で、保存（submit）・承認（approve）の再認証（UV）を実際にIdentityへ検証させる。製品の /api/admin/mail-settings/* をそのまま通る。
// 実SMTP・実メール・実DNS・TLS経路・実鍵は使わない（偽SMTPは平文。TLS・実メールの到達は利用者作業）。確認できること／できないことは docs/ui/MAIL-SETTINGS-CONNECTION.ja.md に記す。
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), https = require('node:https'), http = require('node:http');

const PORT = (18811+PO);
const origin = `https://localhost:${PORT}`;
const ADMIN = 'ms-admin', PEER = 'ms-peer', PLAIN = 'ms-plain';
const addr = id => `${id}@example.invalid`;
const sleep = ms => new Promise(r => setTimeout(r, ms));
// 合成の秘密値（検査のためだけの値）。画面・URL・console・応答・保存領域に出てはならない。
const PASSWORD = 'Synthetic-Pa55-Alpha', USER = 'mailer-user-1234';

function getText(url) {
 return new Promise((resolve, reject) => {
  const lib = url.startsWith('https:') ? https : http;
  lib.get(url, { rejectUnauthorized: false, timeout: 5000 }, r => { let body = ''; r.setEncoding('utf8'); r.on('data', d => body += d); r.on('end', () => resolve({ status: r.statusCode, headers: r.headers, body })); }).on('error', reject);
 });
}
function post(url) {
 return new Promise((resolve, reject) => {
  const lib = url.startsWith('https:') ? https : http;
  const q = lib.request(url, { method: 'POST', rejectUnauthorized: false, timeout: 5000, headers: { 'Content-Length': 0 } }, r => { r.resume(); resolve(r.statusCode); });
  q.on('error', reject); q.end();
 });
}

module.exports = async function ({ browser, reference, base, check, appearanceReady, start, stop, ready, fixtureDll, webDll }) {
 console.log('メール送信設定の管理画面: 合成認証ホスト（仮想認証器・偽SMTP）');
 const report = check; check = (value, label) => { if (process.env.SEM_MAIL_SETTINGS_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };
 const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sem-mail-settings-')), state = path.join(root, 'state');
 const fixture = start(fixtureDll, {
  SEM_AUTH_FIXTURE_DIRECTORY: state, SEM_AUTH_FIXTURE_PORT: String(PORT), SEM_AUTH_FIXTURE_RESUME: '0', SEM_AUTH_FIXTURE_TRUST_LOOPBACK: '1',
  SEM_MAIL_SETTINGS_FIXTURE: '1', SEM_JOIN_FIXTURE: '1', SEM_JOIN_FIXTURE_UI: path.dirname(webDll)
 });
 const clients = [], requestUrls = [], posts = [], bodies = [], secrets = [PASSWORD];
 let nextClient = 1;
 try {
  await ready(origin, fixture);

  // ---- 補助 ----
  const fixtureJson = async p => JSON.parse((await getText(origin + p)).body);
  const lastMail = server => fixtureJson('/fixture/mail-settings/last?server=' + server);
  async function waitMail(server, count) {
   for (let n = 0; n < 60; n++) { const m = await lastMail(server); if (m.count >= count && m.link) return m; await sleep(100); }
   throw Error('偽SMTPのメールが増えません: ' + server);
  }
  async function device(c) {
   const page = await c.context.newPage();
   page.setDefaultTimeout(10000);
   page.on('console', m => c.logs.push(m.text()));
   page.on('pageerror', e => c.errors.push(e.message));
   page.on('request', r => {
    requestUrls.push(r.url());
    if (!['GET', 'HEAD'].includes(r.method())) posts.push({ client: c.id, path: new URL(r.url()).pathname, body: r.postData() });
   });
   page.on('response', async r => { if (new URL(r.url()).pathname.startsWith('/api/admin/mail-settings/')) { try { bodies.push(await r.text()); } catch { /* 遷移で本文が取れない応答は対象外 */ } } });
   const cdp = await c.context.newCDPSession(page);
   await cdp.send('WebAuthn.enable');
   const authenticator = (await cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true } })).authenticatorId;
   return { page, cdp, authenticator };
  }
  async function client() {
   const id = nextClient++;
   const context = await browser.newContext({ ignoreHTTPSErrors: true, extraHTTPHeaders: { 'X-Forwarded-For': `203.0.118.${id}` } });
   await context.addInitScript(() => { try { const g0 = Storage.prototype.getItem; Storage.prototype.getItem = function (k) { return k === 'sem.layout-mode' ? 'mobile' : g0.call(this, k); }; } catch {} }); // 既存の検査はハンバーガー前提（PC表示は menu-browser で確かめる）
   const external = [];
   await context.route('**/*', route => { const u = new URL(route.request().url()); if (u.hostname !== 'localhost') { external.push(u.hostname); return route.abort(); } return route.continue(); });
   const c = { id, context, logs: [], errors: [], external };
   Object.assign(c, await device(c));
   clients.push(c);
   return c;
  }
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
  async function loginAs(d, id) {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   await d.page.fill('input[name=email]', addr(id));
   await d.page.click('#login-form button.primary');
   try { await d.page.waitForSelector('#signed-in-person', { timeout: 15000 }); }
   catch (e) { throw Error(`ログイン後の画面に到達しません: ${(await d.page.locator('#app').innerText()).slice(0, 300)}`); }
  }
  async function open(c, hash = '#/admin/mail') {
   await c.page.goto(origin + '/' + hash);
   await c.page.reload(); // 同じURLへの goto では再描画されないので、読み直して最新の状態を表示する
   await c.page.waitForSelector('#mail-settings');
   await c.page.waitForFunction(() => document.querySelector('#mail-summary')?.dataset.state !== 'loading');
  }
  const attr = (c, sel, name) => c.page.locator(sel).getAttribute(name);
  const stateOf = (c, sel) => attr(c, sel, 'data-state');
  const text = (c, sel) => c.page.locator(sel).innerText();
  const enabled = (c, sel) => c.page.locator(sel).isEnabled();
  const waitText = (c, sel, t) => c.page.waitForFunction(([s, t]) => document.querySelector(s)?.textContent.includes(t), [sel, t]);
  const waitIdle = c => c.page.waitForFunction(() => document.querySelector('#mail-settings')?.dataset.busy === 'false');
  async function waitStatus(c, kind, t) {
   try { await c.page.waitForFunction(([kind, t]) => { const p = document.querySelector('#mail-status'); return p && !p.hidden && p.dataset.state === kind && p.textContent.includes(t) && document.querySelector('#mail-settings').dataset.busy === 'false'; }, [kind, t]); }
   catch (e) { throw Error(`状態表示に「${t}」(${kind})が出ません: 実際=「${await text(c, '#mail-status').catch(() => '(なし)')}」/${await stateOf(c, '#mail-status').catch(() => '')}`); }
  }
  async function fillForm(c, v) {
   const p = c.page;
   await p.fill('#mail-host', v.host ?? ''); await p.selectOption('#mail-port', String(v.port ?? 587)); await p.selectOption('#mail-security', v.security ?? 'starttls');
   await p.fill('#mail-username', v.username ?? ''); await p.fill('#mail-password', v.password ?? '');
   await p.fill('#mail-from-address', v.fromAddress ?? 'noreply@example.invalid'); await p.fill('#mail-from-name', v.fromDisplayName ?? 'SEM 合成');
  }
  const apiPosts = (action, client) => posts.filter(x => x.path === '/api/admin/mail-settings/' + action && (client === undefined || x.client === client));
  const whole = c => c.page.evaluate(() => document.documentElement.outerHTML + '\n' + location.href + '\n' + document.title);
  const storageClean = c => c.page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1'));
  // 設定画面の最終表示を待つ（状態と承認待ちの読込が済んだ）。
  const loaded = c => c.page.waitForFunction(() => document.querySelector('#mail-summary')?.dataset.state !== 'loading' && document.querySelector('#mail-pending')?.dataset.state !== 'loading');
  // 承認待ちの結果（接続確認→確認メール）を待つ。
  const waitPending = (c, st) => c.page.waitForFunction(s => document.querySelector('#mail-pending')?.dataset.state === s && document.querySelector('#mail-settings').dataset.busy === 'false', st);
  const purposes = client => apiPosts('reauth-options', client).map(x => JSON.parse(x.body).purpose);
  // 旧操作は画面から1回も呼ばれない（API側には残っているが、この画面は使わない）。
  const oldCalls = () => ['draft', 'test-send', 'verify', 'activate', 'rollback'].reduce((n, a) => n + apiPosts(a).length, 0);
  // 保存（submit）：保存1回で再認証→接続確認→確認メールまで進む。
  async function submit(c, v, expect = 'awaiting') {
   await fillForm(c, v);
   await c.page.click('#mail-save');
   await waitPending(c, expect);
  }
  // 承認リンクを開く（トークンはURLから消える。ここでは承認しない）。
  async function openLink(c, link) {
   await c.page.goto(link);
   await c.page.waitForSelector('#mail-approve-panel:not([hidden])');
   await c.page.waitForFunction(() => document.querySelector('#mail-approve')?.dataset.state !== 'loading' && document.querySelector('#mail-approve')?.dataset.state !== 'none');
  }
  // 承認の理由を入れる。同じ画面でハッシュだけが変わるリンクを開くと、直後の再描画で入力が消えることがある。値が保たれていることを確かめてから押す。
  async function fillReason(c, value) {
   for (let i = 0; i < 6; i++) {
    await c.page.fill('#mail-approve-reason', value);
    await c.page.waitForTimeout(250);
    if (await c.page.inputValue('#mail-approve-reason') === value) return;
   }
   throw new Error('承認の理由の入力が保たれません');
  }
  const tokenOf = link => new URL(link.replace('#/admin/mail?', '?')).searchParams.get('approve');
  // ---- 0. 配布の許可リスト・demoでは有効にならない・未ログインは401 ----
  {
   const product = await getText(base + '/'), asset = await getText(base + '/assets/mail-settings-view.js'), mine = await getText(origin + '/');
   const sources = html => [...html.matchAll(/<script src="([^"]+)">/g)].map(m => m[1]);
   check(asset.status === 200 && asset.headers['content-type'].startsWith('text/javascript') && /SemMailSettingsView/.test(asset.body) && asset.body.includes('/api/admin/mail-settings/'), '製品ホストは新JSを許可リスト経由で配布');
   check(sources(product.body).join() === sources(mine.body).join() && sources(product.body).at(-3) === '/assets/mail-settings-view.js' && sources(product.body).at(-2) === '/assets/mail-template-view.js' && sources(product.body).at(-1) === '/assets/authentication.js', '合成ホストのscript一覧が製品ホストの出力と一致');
   const demoOrigin = new URL(reference.url()).origin;
   check((await getText(demoOrigin + '/assets/mail-settings-view.js')).status === 404, 'demo配置では新JSを配らない');
   check([404, 405].includes((await getText(demoOrigin + '/api/admin/mail-settings/state')).status) && [404, 405].includes(await post(demoOrigin + '/api/admin/mail-settings/draft')), 'demo配置ではメール設定APIが有効にならない');
   await reference.goto(demoOrigin + '/#/admin/mail');
   await reference.waitForSelector('#app');
   check(await reference.locator('#mail-settings').count() === 0, 'demoの画面に #/admin/mail の設定画面は出ない');
   check((await getText(base + '/api/admin/mail-settings/state')).status === 401, '製品ホスト（実認証）のメール設定は未ログインで401');
   check((await getText(base + '/assets/other-view.js')).status === 404, '許可リスト外のjsは配らない');
  }

  // ---- 1. 権限：一般・未ログインには設定画面もAPI呼出しも出ない ----
  const plain = await client();
  await seedKey(plain, PLAIN);
  {
   await plain.page.goto(origin + '/#/admin/mail');
   await plain.page.waitForSelector('#login-form');
   check(await plain.page.locator('#mail-settings').count() === 0 && apiPosts('draft').length === 0, '未ログインでは設定画面を出さずログインへ');
   await loginAs(plain, PLAIN);
   const before = requestUrls.filter(u => u.includes('/api/admin/mail-settings/')).length;
   await plain.page.goto(origin + '/#/admin/mail');
   await plain.page.waitForSelector('#app [role=alert]');
   check((await text(plain, '#app [role=alert]')).includes('全体管理者') && await plain.page.locator('#mail-form').count() === 0, '一般利用者には権限の案内だけで、フォームを出さない');
   check(requestUrls.filter(u => u.includes('/api/admin/mail-settings/')).length === before, '一般利用者の画面はメール設定APIを呼ばない');
   check(await plain.page.evaluate(async () => (await fetch('/api/admin/mail-settings/state', { credentials: 'same-origin' })).status) === 404, '一般利用者がAPIを直接呼んでも404');
   // 入口（QMAIL11）：一般利用者のメニューには項を出さない（4幅×ライト／ダーク）
   for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
    await plain.page.setViewportSize({ width, height: 900 }); await appearanceReady(plain.page, scheme);
    await plain.page.goto(origin + '/#/'); await plain.page.waitForSelector('#menu');
    check(await plain.page.locator('#header-drawer a[href="#/admin/mail"]').count() === 0 && await plain.page.locator('#header-drawer a[href="#/admin/service"]').count() === 0, `一般利用者のメニューにメール送信設定の項を出さない ${width}px ${scheme}`);
   }
  }

  // ---- 2. 管理者：初期（未設定）の表示 ----
  const admin = await client();
  await seedKey(admin, ADMIN);
  await loginAs(admin, ADMIN);
  // 入口（QMAIL11）：全体管理者にだけサービス管理の直後へ項が出て、クリックで #/admin/mail が開く（4幅×ライト／ダーク）
  for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
   await admin.page.setViewportSize({ width, height: 900 }); await appearanceReady(admin.page, scheme);
   await admin.page.goto(origin + '/#/admin/notifications'); await admin.page.waitForSelector('#mail-settings');
   await admin.page.waitForSelector('#menu'); if (await admin.page.locator('#header-drawer').isHidden()) await admin.page.locator('#menu').click();
   await admin.page.waitForFunction(() => [...document.querySelectorAll('#header-drawer a.menu-l3')].some(a => a.textContent === 'メールの送信サーバー'));
   const labels = await admin.page.locator('#header-drawer a[data-management-menu]').allTextContents();
   check(labels.includes('ユーザー管理') && (await admin.page.locator('#header-drawer a.menu-l3').allTextContents()).filter(t => t === 'メールの送信サーバー').length === 1, `通知設定のページでメニューにメールの送信サーバーが1つ出る ${width}px ${scheme}`);
   const inside = await admin.page.evaluate(() => { const r = [...document.querySelectorAll('#header-drawer a.menu-l3')].find(a => a.textContent === 'メールの送信サーバー').getBoundingClientRect(); return r.left >= 0 && r.right <= innerWidth && document.documentElement.scrollWidth <= innerWidth; });
   check(inside, `項が画面内に収まり横スクロールしない ${width}px ${scheme}`);
   await admin.page.locator('#header-drawer a.menu-l3', { hasText: 'メールの送信サーバー' }).click();
   await admin.page.waitForSelector('#mail-settings');
   check(await admin.page.evaluate(() => location.hash === '#/admin/notifications?f=mail-server' && (document.querySelector('#header-drawer').hidden || document.body.classList.contains('sem-pc'))), `項のクリックで通知設定のメール送信設定の枠へ移る（モバイルはメニューが閉じる） ${width}px ${scheme}`);
  }
  await admin.page.setViewportSize({ width: 1280, height: 900 }); await appearanceReady(admin.page, 'light');
  await open(admin);
  await loaded(admin);
  {
   check(await admin.page.locator('#mail-settings .preview-notice').count() === 0 && await admin.page.locator('#mail-summary-panel').isHidden() && await admin.page.locator('#mail-pending-panel').isHidden(), '冒頭の説明・状態・承認待ちの区画は常設しない（2026-12-30 指示）');
   check(await stateOf(admin, '#mail-summary') === 'unset' && (await text(admin, '#mail-summary')).includes('メール送信設定がありません'), '未設定は「設定がありません」と表示（成功・有効に見せない）');
   check(await stateOf(admin, '#mail-pending') === 'none' && await admin.page.locator('#mail-approve-panel').isHidden(), '承認待ちは無く、承認の区画は承認リンクを開くまで出ない');
   // T60：旧画面の区画（現在値・履歴・テスト送信・切替・巻き戻し）は存在しない
   check((await admin.page.locator('#mail-current, #mail-candidate, #mail-switch, #mail-rollback, #mail-activate, #mail-verify, #mail-test-send, #mail-rollback-open').count()) === 0, '現在値・候補・切替・巻き戻し・テスト送信の区画と操作は画面に無い');
   const help = await text(admin, '#mail-form-help');
   check(help.includes('ホスト名・ポート・暗号化方式・ユーザー名のどれかを変えるときは、パスワードも必ず入力してください') && help.includes('この4つがすべて現在の設定と同じで、パスワードを空欄にしたときだけ') && !help.includes('ユーザー名を入れてパスワードを空にすると'), '説明文は引き継ぎの規則（4項目すべて同じときだけ）に合っている');
   // T31 段2：環境変数（SEM_MAIL_*）は読まないので、環境変数の案内・警告は画面に無い。
   check(await admin.page.locator('#mail-env-warning').count() === 0, '環境変数の案内・警告は画面に無い（SEM_MAIL_* は読まない）');
  }

  // ---- 3. 入力の拒否：画面側の必須検査・サーバー側のIPリテラル拒否・パスワード引き継ぎの規則（再認証が要る拒否はあとで） ----
  {
   await fillForm(admin, { host: '', fromAddress: '', fromDisplayName: '' });
   await admin.page.click('#mail-save');
   await waitStatus(admin, 'error', '入力してください');
   check(apiPosts('reauth-options').length === 0 && apiPosts('submit').length === 0, '必須が空なら再認証も送信も始めない');
   await fillForm(admin, { host: 'smtp-a.example.test', username: '', password: PASSWORD });
   await admin.page.click('#mail-save');
   await waitStatus(admin, 'error', 'ユーザー名も入力してください');
   check(apiPosts('reauth-options').length === 0, 'ユーザー名なしのパスワードは画面側で止める（再認証しない）');
   await fillForm(admin, { host: '192.0.2.10', username: USER, password: PASSWORD });
   await admin.page.click('#mail-save');
   await waitStatus(admin, 'error', 'IPアドレスは使えません');
   check(await stateOf(admin, '#mail-pending') === 'none' && apiPosts('submit').length === 1, 'IPリテラルのホストは拒否され承認待ちにならない（成功表示なし）');
   check(await admin.page.locator('#mail-password').inputValue() === PASSWORD, '拒否時は入力を保ち、再入力を求めすぎない');
  }

  // ---- 4. 保存A（smtp-a:587）：保存1回でパスキー再認証（用途 submit）→submit 1回（接続確認→確認メール）。二重クリックでも1回 ----
  const beforeSave = { r: apiPosts('reauth-options').length, s: apiPosts('submit').length };
  check(await text(admin, '#mail-save') === '保存して接続を確認する（パスキーで確認）', '保存ボタンは接続確認とパスキー確認を示す');
  await fillForm(admin, { host: 'smtp-a.example.test', port: 587, security: 'starttls', username: USER, password: PASSWORD });
  await admin.page.dblclick('#mail-save');
  await waitPending(admin, 'awaiting');
  await waitStatus(admin, 'ok', '確認メールを送りました');
  check(apiPosts('submit').length === beforeSave.s + 1 && apiPosts('resend').length === 0 && oldCalls() === 0, '保存1回で submit を1回だけ送る（二重クリックでも1回。旧操作は呼ばない）');
  check(apiPosts('reauth-options').length === beforeSave.r + 1 && purposes(admin.id).at(-1) === 'submit' && JSON.parse(apiPosts('submit').at(-1).body).credential.length > 100, '再認証は1回（用途 submit）で、assertionを submit に付ける');
  {
   const body = JSON.parse(apiPosts('submit').at(-1).body);
   check(Object.keys(body).sort().join() === 'credential,fromAddress,fromDisplayName,host,operationId,password,port,security,username' && /^[0-9a-f-]{36}$/.test(body.operationId), 'submit の本文は定められた項目（operationId・credential・接続と差出人）だけ');
  }
  check((await text(admin, '#mail-status')).includes('理由を書いて承認してください') && (await text(admin, '#mail-status')).includes('今の設定のまま'), '成功の通知は次の操作（承認）を示し、承認前は今の設定のままと伝える');
  check(await stateOf(admin, '#mail-pending') === 'awaiting' && (await text(admin, '#mail-pending')).includes('承認待ち') && await admin.page.locator('#mail-pending-expires').count() === 1 && await stateOf(admin, '#mail-summary') === 'unset', '承認待ちを表示（有効とは表示せず、状態は未設定のまま）');
  check(await admin.page.locator('#mail-password').inputValue() === '' && !(await whole(admin)).includes(PASSWORD), '保存後はパスワード欄を空にし、画面に残さない');
  check(await admin.page.locator('#mail-approve-panel').isHidden() && await admin.page.locator('#mail-approve-run').count() === 0, '承認リンクを開くまで承認の操作は出ない（画面から承認を始められない）');
  const mailA = await waitMail('a', 1);
  check(mailA.to === addr(ADMIN) && mailA.link.startsWith(origin + '/#/admin/mail?revision=') && mailA.link.includes('&approve=') && !mailA.link.includes('verify='), '偽SMTPが受け取った宛先は本人だけで、リンクは変更承認（approve）');
  {
   const auth = await fixtureJson(`/fixture/mail-settings/auth?server=a&expectUser=${USER}&expectPassword=${PASSWORD}`);
   check(auth.userMatches && auth.passwordMatches, '入力したユーザー名・パスワードで偽SMTPへ認証（保存・復号経路）');
  }
  secrets.push(tokenOf(mailA.link));

  // ---- 5. 別の管理者：承認待ちは「別の管理者が変更中」だけ。要約も承認も出ない ----
  const peer = await client();
  await seedKey(peer, PEER);
  await loginAs(peer, PEER);
  {
   await open(peer);
   await loaded(peer);
   check(await stateOf(peer, '#mail-pending') === 'other' && (await text(peer, '#mail-pending')).includes('別の管理者が変更を進めています') && await peer.page.locator('#mail-resend').count() === 0, '他の管理者の承認待ちは「別の管理者が変更中」だけで、やり直しの操作も出ない');
   const raw = await peer.page.evaluate(async () => (await fetch('/api/admin/mail-settings/pending')).text());
   check(!raw.includes('smtp-a') && !raw.includes('noreply@') && JSON.parse(raw).pending.summary === null && JSON.parse(raw).pending.revisionId === null, '他の管理者には要約・改訂IDを返さない');
   await peer.page.goto(mailA.link);
   await peer.page.waitForSelector('#mail-approve-panel:not([hidden])');
   await peer.page.waitForFunction(() => document.querySelector('#mail-approve')?.dataset.state === 'rejected');
   check(await peer.page.locator('#mail-approve-run').count() === 0 && (await text(peer, '#mail-approve')).includes('保存した管理者') && !(await whole(peer)).includes(tokenOf(mailA.link)), '他の管理者が承認リンクを開いても承認の操作は出ず、トークンはURL・DOMから消える');
  }

  // ---- 6. 承認画面：開いただけでは承認しない・要約はパスワード/ユーザー名なし・理由は必須 → 承認1回（用途 approve・理由・expectedEpoch）で有効 ----
  {
   const approvesBefore = apiPosts('approve').length;
   await openLink(admin, mailA.link);
   check(await admin.page.evaluate(() => location.hash) === '#/admin/notifications' && !(await whole(admin)).includes(tokenOf(mailA.link)) && !requestUrls.slice(-20).some(u => u.includes(tokenOf(mailA.link))), '承認リンクのトークンはURL・DOMから消え、URLへ載せるリクエストも無い');
   check(await stateOf(admin, '#mail-approve') === 'ready' && apiPosts('approve').length === approvesBefore, 'リンクを開いただけでは承認しない（ボタン操作まで approve を送らない）');
   const summary = await text(admin, '#mail-approve-summary');
   check(summary.includes('smtp-a.example.test') && summary.includes('587') && summary.includes('noreply@example.invalid') && summary.includes('SEM 合成') && !summary.includes(USER) && !summary.includes('1234') && !(await text(admin, '#mail-approve')).includes(PASSWORD), '承認画面は保存した本人にだけ変更内容の要約を出す（パスワード・ユーザー名は出さない）');
   check((await text(admin, '#mail-approve-reason-help')).includes('監査記録に残り') && await admin.page.locator('#mail-approve-reason').getAttribute('maxlength') === '500', '理由は監査に残る旨の注意と500字の上限を表示');
   const reauths = apiPosts('reauth-options').length;
   await admin.page.click('#mail-approve-run');
   await waitStatus(admin, 'error', '理由を入力してください');
   check(apiPosts('reauth-options').length === reauths && apiPosts('approve').length === approvesBefore, '理由なしは再認証も承認も始めない');
   await fillReason(admin, '   ');
   await admin.page.click('#mail-approve-run');
   await waitStatus(admin, 'error', '理由を入力してください');
   check(apiPosts('approve').length === approvesBefore, '空白だけの理由も受け付けない');
   await fillReason(admin, '合成の検査：送信元を切り替える');
   await admin.page.dblclick('#mail-approve-run');
   await waitStatus(admin, 'ok', '変更を承認しました');
   check(apiPosts('approve').length === approvesBefore + 1 && purposes(admin.id).at(-1) === 'approve' && oldCalls() === 0, '承認は1回（二重クリックでも1回）で、再認証の用途は approve。旧操作は呼ばない');
   const body = JSON.parse(apiPosts('approve').at(-1).body);
   check(Object.keys(body).sort().join() === 'credential,expectedEpoch,operationId,reason,revisionId,token' && body.reason === '合成の検査：送信元を切り替える' && Number.isSafeInteger(body.expectedEpoch) && body.credential.length > 100 && body.revisionId === new URL(mailA.link.replace('#/admin/mail?', '?')).searchParams.get('revision'), 'approve の本文は改訂ID・トークン・理由・expectedEpoch・credential（定められた項目だけ）');
   check(await stateOf(admin, '#mail-approve') === 'done' && await stateOf(admin, '#mail-summary') === 'active' && await stateOf(admin, '#mail-pending') === 'none', '承認後は「有効」と表示し、承認待ちは消える');
   const done = await text(admin, '#mail-summary');
   check(done.includes('設定されています') && done.includes('最終確認（承認）：') && !done.includes('smtp-a') && !done.includes('noreply@') && !done.includes('****') && !done.includes('epoch') && !done.includes('操作者') && !done.includes('直前'), '状態は「設定あり」と最終確認日時だけ（ホスト・差出人・ユーザー名・epoch・操作者・履歴を出さない）');
   check(await admin.page.locator('#mail-summary').evaluate(e => !/パスワード|設定済み/.test(e.textContent)), '状態にパスワードの有無も出さない');
  }
  // 同じリンクの再利用は使えない（一回限り）。
  {
   await openLink(admin, mailA.link);
   check(await stateOf(admin, '#mail-approve') === 'rejected' && await admin.page.locator('#mail-approve-run').count() === 0 && (await text(admin, '#mail-approve')).includes('承認できません'), '使用済みの承認リンクは承認できない（承認の操作を出さない）');
  }

  // ---- 7. 入力欄の初期値（Q47=C）とパスワード引き継ぎの規則（12.1） ----
  {
   await open(admin);
   await loaded(admin);
   const v = async s => admin.page.locator(s).inputValue();
   check(await v('#mail-host') === 'smtp-a.example.test' && await v('#mail-port') === '587' && await v('#mail-security') === 'starttls' && await v('#mail-from-address') === 'noreply@example.invalid' && await v('#mail-from-name') === 'SEM 合成', '入力欄には秘密でない現在値（ホスト・ポート・方式・差出人）が入っている');
   check(await v('#mail-password') === '' && await v('#mail-username') === '', 'パスワードは空欄。ユーザー名は伏せ字しか返らないため入れず、入れ直しを案内する');
   check((await admin.page.locator('#mail-settings').innerText()).includes('保存済みのユーザー名は表示できないため、認証を使うときは入れ直してください'), 'ユーザー名を入れ直す案内を表示');
   // ホストだけ変えて空パスワード：4項目が揃わないので引き継がれず 400 password（接続しない・メールなし）
   const mails = (await lastMail('b')).count;
   await fillForm(admin, { host: 'smtp-b.example.test', port: 2525, security: 'starttls', username: USER, password: '' });
   await admin.page.click('#mail-save');
   await waitStatus(admin, 'error', 'パスワードを入力してください');
   const text400 = await text(admin, '#mail-status');
   check(text400.includes('どれかが現在の設定と違うとき') && text400.includes('引き継げません') && await stateOf(admin, '#mail-pending') === 'none' && (await lastMail('b')).count === mails, 'ホストを変えて空パスワードは 400 password。規則を説明し、接続もメールもしない（承認待ちにならない）');
   check(await stateOf(admin, '#mail-summary') === 'active', '拒否されても今の設定は変わらない');
  }

  // ---- 8. 保存B（smtp-b:2525。パスワードあり）→承認待ち → やり直し（resend：再認証なし・前のリンクは無効）→ 新しいリンクで承認 ----
  let mailB1;
  {
   await fillForm(admin, { host: 'smtp-b.example.test', port: 2525, security: 'starttls', username: USER, password: PASSWORD });
   await admin.page.click('#mail-save');
   await waitPending(admin, 'awaiting');
   mailB1 = await waitMail('b', 1);
   secrets.push(tokenOf(mailB1.link));
   const reauths = apiPosts('reauth-options').length;
   check(await admin.page.locator('#mail-resend').isVisible() && await text(admin, '#mail-resend') === '接続確認と確認メールをやり直す', '承認待ちには「接続確認と確認メールをやり直す」がある');
   await admin.page.dblclick('#mail-resend');
   const mailB2 = await waitMail('b', 2);
   await waitPending(admin, 'awaiting');
   check(apiPosts('resend').length === 1 && apiPosts('reauth-options').length === reauths && Object.keys(JSON.parse(apiPosts('resend').at(-1).body)).sort().join() === 'operationId,revisionId', 'やり直しは再認証なし・本文は operationId と revisionId だけ・二重クリックでも1回');
   check(mailB2.count === 2 && mailB2.to === addr(ADMIN) && tokenOf(mailB2.link) !== tokenOf(mailB1.link), 'やり直しで新しい確認メール（新しいトークン）を本人へ送る');
   secrets.push(tokenOf(mailB2.link));
   // 前のリンクは使えない：画面は承認待ちと見えるが、承認は拒否される（approval）。承認しても有効にならない。
   await openLink(admin, mailB1.link);
   await fillReason(admin, '古いリンクの確認');
   await admin.page.click('#mail-approve-run');
   await waitStatus(admin, 'error', '承認リンクが無効・期限切れ・使用済み');
   check(await stateOf(admin, '#mail-approve') === 'rejected' && await admin.page.locator('#mail-approve-run').count() === 0 && await stateOf(admin, '#mail-summary') === 'active', 'やり直し前のリンクは承認できず、承認の操作を閉じる。今の設定は変わらない');
   await openLink(admin, mailB2.link);
   await fillReason(admin, '合成の検査：送信元をBへ切り替える');
   await admin.page.click('#mail-approve-run');
   await waitStatus(admin, 'ok', '変更を承認しました');
   check(await stateOf(admin, '#mail-summary') === 'active' && await stateOf(admin, '#mail-approve') === 'done', '新しいリンクで承認すると有効になる');
   // 承認後の業務メールは新しい設定（B）で送られる：確認メール（次の保存）がBへ届くことで確かめる（実際の業務メールは別の検査）。
   check(oldCalls() === 0, '承認までの流れで旧操作（draft・test-send・verify・activate・rollback）は1回も呼ばれない');
  }

  // ---- 9. 接続確認の失敗（メールなし・有効設定不変）と確認メール送信の失敗 ----
  {
   const counts = async () => [(await lastMail('a')).count, (await lastMail('b')).count, (await lastMail('c')).count].join();
   const before = await counts();
   await open(admin);
   await loaded(admin);
   await fillForm(admin, { host: 'smtp-private.example.test', port: 587, security: 'starttls', username: '', password: '' });
   await admin.page.click('#mail-save');
   await waitPending(admin, 'check-failed');
   check((await text(admin, '#mail-pending-result')).includes('接続先として許可されない') && (await text(admin, '#mail-pending-result')).includes('確認メールは送っていません') , '接続確認の失敗は理由を示し、確認メールは送っていないと伝える');
   check((await text(admin, '#mail-pending')).includes('接続確認に失敗') && await stateOf(admin, '#mail-summary') === 'active' && await counts() === before, '接続確認に失敗しても確認メールは送らず、今の設定のまま（成功に見せない）');
   check(await stateOf(admin, '#mail-approve') !== 'ready' && await admin.page.locator('#mail-approve-run').count() === 0, '接続確認に失敗した候補は承認できない');
   await admin.page.reload();
   await admin.page.waitForSelector('#mail-settings');
   await loaded(admin);
   check(await stateOf(admin, '#mail-pending') === 'none' && (await text(admin, '#mail-pending')).includes('承認待ちの変更はありません'), '再読込後は承認待ちなし（失敗の詳細は応答でだけ表示。2.2）');
   // 接続確認は通るが、確認メールの送信が宛先拒否（C：550）
   await fillForm(admin, { host: 'smtp-c.example.test', port: 465, security: 'ssl', username: '', password: '' });
   await admin.page.click('#mail-save');
   await waitPending(admin, 'send-failed');
   check((await text(admin, '#mail-pending-result')).includes('SMTPサーバーに送信を拒否されました') && (await text(admin, '#mail-pending-result')).includes('承認できる状態ではありません') && await stateOf(admin, '#mail-summary') === 'active', '確認メールの送信に失敗したら承認できず、今の設定のまま');
   check(await admin.page.locator('#mail-resend').count() === 1 && await stateOf(admin, '#mail-pending') !== 'awaiting', 'やり直しの操作はあるが、承認待ちとは表示しない');
  }

  // ---- 10. 候補が置き換わった：同じ画面から保存し直すと、古い承認リンクは承認できない（画面は承認の操作を閉じる） ----
  {
   await fillForm(admin, { host: 'smtp-a.example.test', port: 587, security: 'starttls', username: USER, password: PASSWORD });
   await admin.page.click('#mail-save');
   await waitPending(admin, 'awaiting');
   const stale = await waitMail('a', 2);
   secrets.push(tokenOf(stale.link));
   await openLink(admin, stale.link);
   check(await stateOf(admin, '#mail-approve') === 'ready', '最新の候補のリンクは承認できる状態');
   await fillForm(admin, { host: 'smtp-b.example.test', port: 2525, security: 'starttls', username: USER, password: PASSWORD });
   await admin.page.click('#mail-save');
   await waitPending(admin, 'awaiting');
   await admin.page.waitForFunction(() => document.querySelector('#mail-approve')?.dataset.state === 'rejected');
   check(await admin.page.locator('#mail-approve-run').count() === 0 && await stateOf(admin, '#mail-summary') === 'active', '別の保存で置き換わった候補の古いリンクは承認の操作を出さず、今の設定は変わらない');
  }

  // ---- 11. 結果不明の再送：応答を失った submit は同じ operationId・同じ本文で送り直し、二重には反映しない ----
  {
   await open(admin);
   await loaded(admin);
   const mails = (await lastMail('b')).count;
   let aborted = 0;
   await admin.page.route('**/api/admin/mail-settings/submit', async route => { if (aborted++ === 0) { await route.fetch(); await route.abort('failed'); } else await route.continue(); });
   await fillForm(admin, { host: 'smtp-b.example.test', port: 2525, security: 'starttls', username: USER, password: PASSWORD });
   await admin.page.click('#mail-save');
   await waitStatus(admin, 'error', '結果を確認できませんでした');
   check(await admin.page.locator('#mail-retry').isVisible(), '通信失敗は成功にせず、「同じ操作をもう一度送る」を出す');
   const first = apiPosts('submit').at(-1).body, reauths = apiPosts('reauth-options').length;
   await admin.page.click('#mail-retry');
   await waitPending(admin, 'awaiting');
   await admin.page.unroute('**/api/admin/mail-settings/submit');
   check(apiPosts('submit').at(-1).body === first && apiPosts('reauth-options').length === reauths && JSON.parse(first).operationId === JSON.parse(apiPosts('submit').at(-1).body).operationId, '再送は同じ本文（同じoperationId）で、再認証を重ねない');
   const mail = await waitMail('b', mails + 1);
   await sleep(500);
   check((await lastMail('b')).count === mails + 1, '再送しても偽SMTPへのメールは1通だけ（二重に反映しない）');
   secrets.push(tokenOf(mail.link));
   await admin.page.route('**/api/admin/mail-settings/resend', route => route.abort('failed'));
   await admin.page.click('#mail-resend');
   await waitStatus(admin, 'error', '結果を確認できませんでした');
   check(await admin.page.locator('#mail-retry').isVisible() && await stateOf(admin, '#mail-pending') === 'awaiting', 'やり直しの通信失敗も成功にせず、再送を出す');
   await admin.page.unroute('**/api/admin/mail-settings/resend');
   // サーバーが保存したあとの処理で500を返す場合もあり得る。反映済みかもしれないので、通信失敗と同じく失敗と断定せず、同じ操作の再送を出す。
   await admin.page.route('**/api/admin/mail-settings/resend', route => route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ error: 'x' }) }));
   await admin.page.click('#mail-resend');
   await waitStatus(admin, 'error', '結果を確認できませんでした');
   check(await admin.page.locator('#mail-retry').isVisible() && await stateOf(admin, '#mail-pending') === 'awaiting' && (await lastMail('b')).count === mails + 1, '500（保存後の失敗かもしれない）も、失敗と断定せず「同じ操作をもう一度送る」を出す（承認待ちは変わらず、メールは増えない）');
   await admin.page.unroute('**/api/admin/mail-settings/resend');
   await admin.page.route('**/api/admin/mail-settings/resend', route => route.fulfill({ status: 429, contentType: 'application/json', body: '{}' }));
   await admin.page.click('#mail-resend');
   await waitStatus(admin, 'error', '接続確認・確認メールの上限（1時間に5回）に達しました');
   await admin.page.unroute('**/api/admin/mail-settings/resend');
   check(await stateOf(admin, '#mail-pending') === 'awaiting' && (await lastMail('b')).count === mails + 1, '上限の表示では承認待ちはそのままで、メールは増えない');
   // 承認待ち（確認メールのリンクを未アクセス）のときだけ出る区画に、変更を取りやめて元に戻すボタンがある（QUI3）
   check(await admin.page.locator('#mail-pending-panel').isVisible() && await admin.page.locator('#mail-cancel').count() === 1, '承認待ちの区画が出て、取りやめるボタンがある');
   const flat = async () => (await text(admin, '#mail-summary')).replace(/\s+/g, ''), sumBefore = await flat(), cancels = apiPosts('cancel').length, mailsBefore = (await lastMail('b')).count;
   await admin.page.click('#mail-cancel');
   await waitStatus(admin, 'ok', '変更を取りやめました');
   check(apiPosts('cancel').length === cancels + 1 && await stateOf(admin, '#mail-pending') === 'none' && await admin.page.locator('#mail-pending-panel').isHidden() && await flat() === sumBefore && await stateOf(admin, '#mail-summary') === 'active' && (await lastMail('b')).count === mailsBefore, '取りやめると承認待ちが消えて区画も隠れ、今の設定は変わらず、メールも増えない');
  }

  // ---- 12. 形式違いの応答は成功にしない（state・pending・submit） ----
  {
   await admin.page.route('**/api/admin/mail-settings/state', route => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ status: 'active', epoch: 1 }) }));
   await admin.page.goto(origin + '/#/admin/mail');
   await admin.page.reload();
   await admin.page.waitForSelector('#mail-settings');
   await admin.page.waitForFunction(() => document.querySelector('#mail-summary')?.dataset.state === 'error');
   check((await text(admin, '#mail-summary')).includes('何も設定されていないという意味ではありません') && !(await text(admin, '#mail-summary')).includes('設定されています') && await stateOf(admin, '#mail-status') === 'error', '形式が違う状態の応答は「設定あり」にも「未設定」にも見せず、確認できない旨を表示');
   await admin.page.unroute('**/api/admin/mail-settings/state');
   await admin.page.route('**/api/admin/mail-settings/pending', route => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ pending: { state: 'awaiting' } }) }));
   await admin.page.click('#mail-reload');
   await admin.page.waitForFunction(() => document.querySelector('#mail-pending')?.dataset.state === 'error');
   check((await text(admin, '#mail-pending')).includes('承認待ちが無いという意味ではありません') && await admin.page.locator('#mail-resend').count() === 0 && await stateOf(admin, '#mail-approve') !== 'ready', '形式が違う承認待ちの応答は「承認待ちなし」にも「承認できる」にも見せない');
   await admin.page.unroute('**/api/admin/mail-settings/pending');
   await admin.page.route('**/api/admin/mail-settings/submit', route => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ revisionId: 'x', stage: 'send', result: 'accepted' }) }));
   await fillForm(admin, { host: 'smtp-b.example.test', port: 2525, security: 'starttls', username: USER, password: PASSWORD });
   await admin.page.click('#mail-save');
   await waitStatus(admin, 'error', '応答の形式を確認できませんでした');
   await admin.page.unroute('**/api/admin/mail-settings/submit');
   await admin.page.click('#mail-reload');
   await waitStatus(admin, 'ok', '最新の状態を表示しました');
   check(await stateOf(admin, '#mail-summary') === 'active', '更新ボタンで正しい状態を取り直せる');
  }

  // ---- 12b. DBの有効設定がある：環境変数の警告は出さない（T31 段2。環境変数は読まないので、有無を画面に出さない） ----
  {
   await open(admin);
   await loaded(admin);
   check(await stateOf(admin, '#mail-summary') === 'active' && await admin.page.locator('#mail-env-warning').count() === 0, 'DBの有効設定があれば「設定されています」だけで、環境変数の警告は出ない');
  }

  // ---- 13. 見た目：幅320〜1440×明暗で横はみ出しなし（承認待ち・承認画面を開いた状態） ----
  {
   await open(admin);
   await loaded(admin);
   const link = (await lastMail('b')).link;
   await openLink(admin, link);
   for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
    await admin.page.setViewportSize({ width, height: 900 });
    await appearanceReady(admin.page, scheme);
    await admin.page.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' && a.playState !== 'pending'));
    check(await admin.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `メール送信設定の横はみ出しなし（${width}px／${scheme}）`);
    check(await admin.page.evaluate(() => [...document.querySelectorAll('#mail-settings button, #mail-settings input, #mail-settings select')].every(e => e.getBoundingClientRect().right <= innerWidth + 1)), `操作部品が画面幅に収まる（${width}px／${scheme}）`);
   }
   const colors = [];
   for (const scheme of ['light', 'dark']) { await appearanceReady(admin.page, scheme); colors.push(await admin.page.evaluate(() => getComputedStyle(document.querySelector('#mail-settings .panel')).backgroundColor)); }
   check(colors[0] !== colors[1], '明暗で画面の配色が切り替わる');
   await admin.page.setViewportSize({ width: 1280, height: 900 }); await appearanceReady(admin.page, 'light');
  }

  // ---- 15. 初期設定の中のメール送信設定（10章⑤・QMAIL1 案A） ----
  // 利用者0人・メール未設定の別ホスト（SEM_SETUP_FIXTURE＋SEM_MAIL_SETTINGS_FIXTURE）。運用者コマンドの --link-to-terminal は端末へリンクを出すだけなので、
  // その発行（PrivilegedSetupOperator.IssueAsync(terminal)）を検査専用の操作で呼び、返ったリンクを開く。TTY判定・コマンド本体は tests/Sem.PrivilegedSetup.Checks で確かめる。
  {
   const PORT2 = (18815+PO), origin2 = `https://localhost:${PORT2}`, BOOT = 'sx-boot@example.invalid';
   const fixture2 = start(fixtureDll, {
    SEM_AUTH_FIXTURE_DIRECTORY: path.join(root, 'setup-state'), SEM_AUTH_FIXTURE_PORT: String(PORT2), SEM_AUTH_FIXTURE_RESUME: '0', SEM_AUTH_FIXTURE_TRUST_LOOPBACK: '1',
    SEM_SETUP_FIXTURE: '1', SEM_MAIL_SETTINGS_FIXTURE: '1', SEM_JOIN_FIXTURE: '1', SEM_JOIN_FIXTURE_UI: path.dirname(webDll)
   });
   try {
    await ready(origin2, fixture2);
    const postJson = async p => new Promise((resolve, reject) => {
     const q = https.request(origin2 + p, { method: 'POST', rejectUnauthorized: false, timeout: 5000, headers: { 'Content-Length': 0 } }, r => { let b = ''; r.setEncoding('utf8'); r.on('data', d => b += d); r.on('end', () => resolve(JSON.parse(b))); });
     q.on('error', reject); q.end();
    });
    const last2 = async () => JSON.parse((await getText(origin2 + '/fixture/mail-settings/last?server=a')).body);
    const issued = await postJson('/fixture/setup-issue-terminal?email=' + encodeURIComponent(BOOT));
    check(issued.result === 'Created' && typeof issued.link === 'string' && issued.link.includes('#/account/setup?mode=terminal&token='), '端末表示の発行でリンクができる（メールは送らない）');
    const setupToken = new URL(issued.link.replace('#/account/setup?', '?')).searchParams.get('token');
    secrets.push(setupToken);
    const again = await postJson('/fixture/setup-issue-terminal?email=' + encodeURIComponent(BOOT) + '&reissue=true');
    check(again.result === 'TerminalLinkActive' && again.link === null, '有効な端末表示のリンクがある間は、2回目の表示を拒否する');
    check((await last2()).count === 0, '端末表示の発行ではメールを送らない');

    const s = await client();
    const setupPosts = () => posts.filter(x => x.client === s.id);
    await s.page.goto(issued.link);
    await s.page.waitForSelector('#setup-confirm');
    check(await s.page.evaluate(() => location.hash) === '#/account/setup' && !(await whole(s)).includes(setupToken), '端末表示のリンクのトークンはURL・DOMから消える');
    check((await s.page.locator('.flow-steps li').allInnerTexts()).join('|') === '運用者による準備済み|リンクの確認|メール送信設定|最初のパスキー登録', '端末表示から始めた初期設定は4段階（メール送信設定の段階を含む）');
    await s.page.click('#setup-confirm');
    await s.page.waitForSelector('#setup-mail #mail-settings');
    await s.page.waitForFunction(() => document.querySelector('#mail-summary')?.dataset.state !== 'loading');
    check(await stateOf(s, '#setup-state') === 'mail' && await stateOf(s, '#mail-summary') === 'unset' && await attr(s, '#mail-settings', 'data-mode') === 'setup', '確認後はメール送信設定の段階になり、未設定の状態を表示');
    check((await text(s, '#mail-settings .notice')).includes('SMTP接続を確認し（メールは送りません）') && (await text(s, '#mail-settings .notice')).includes('ボタンで承認すると、設定が切り替わります') && !(await text(s, '#mail-settings .notice')).includes('パスキー'), '初期設定の説明も新しい流れ（パスキー確認は書かない）');
    check(await s.page.locator('#mail-rollback, #mail-current, #mail-candidate, #mail-switch').count() === 0 && await s.page.locator('#setup-passkey').count() === 0, '初期設定の段階には巻き戻し・現在値・切替の区画もキー登録のボタンも無い');

    // 限定セッションで許さない操作（再認証・撤去した旧操作・キー登録の先行・他の管理画面）
    const outOfScope = await s.page.evaluate(async () => {
     const token = (await (await fetch('/api/auth/csrf')).json()).token, headers = { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token };
     const p = async (u, b) => (await fetch(u, { method: 'POST', headers, body: JSON.stringify(b) })).status;
     return {
      reauth: await p('/api/admin/mail-settings/reauth-options', { purpose: 'submit' }),
      removed: await Promise.all(['draft', 'test-send', 'verify', 'activate', 'rollback'].map(a => p('/api/admin/mail-settings/' + a, { operationId: crypto.randomUUID(), expectedEpoch: 0 }))),
      passkey: await p('/api/setup/passkey-options', {}),
      users: (await fetch('/api/admin/users')).status
     };
    });
    check(outOfScope.reauth === 403 && outOfScope.removed.every(x => x === 404), '限定セッションでは再認証は403、撤去した旧操作（draft・test-send・verify・activate・rollback）は404（T61 PR-3）');
    check(outOfScope.passkey === 409, 'メール送信設定が有効になるまで最初のキー登録は始められない（409）');
    check(outOfScope.users !== 200, '限定セッションで他の管理画面のAPIは使えない');

    await fillForm(s, { host: 'smtp-a.example.test', port: 587, username: USER, password: PASSWORD, fromAddress: 'noreply@example.invalid', fromDisplayName: 'SEM 合成' });
    const reauthBefore = setupPosts().filter(x => x.path === '/api/admin/mail-settings/reauth-options').length; // 上の範囲外の検査で1回送っている
    check(await text(s, '#mail-save') === '保存して接続を確認する', '初期設定の保存ボタンにパスキー確認の表記が無い');
    const savedFrom = setupPosts().length; // 範囲外の検査で自分が送った撤去済み旧操作のPOSTは数えない（保存ボタン以降だけを見る）
    await s.page.click('#mail-save');
    await waitPending(s, 'awaiting');
    const submits = setupPosts().slice(savedFrom).filter(x => x.path === '/api/admin/mail-settings/submit');
    check(submits.length === 1 && !JSON.parse(submits[0].body).hasOwnProperty('credential') && setupPosts().slice(savedFrom).filter(x => /\/(draft|test-send|verify|activate|rollback)$/.test(x.path)).length === 0, '初期設定の保存は再認証なし（本文に credential が無い）で submit を1回だけ送る（旧操作は呼ばない）');

    let mail = null;
    for (let n = 0; n < 60 && !(mail && mail.link); n++) { mail = await last2(); if (!mail.link) await sleep(100); }
    check(mail.count === 1 && mail.to === BOOT && mail.link.startsWith(origin2 + '/#/account/setup?revision=') && mail.link.includes('&approve='), '確認メールは初期設定中のアカウントの宛先へ届き、リンクは初期設定の画面（承認用）へ戻る');
    const verifyToken = tokenOf(mail.link.replace('#/account/setup?', '#/admin/mail?'));
    secrets.push(verifyToken);
    await s.page.goto(mail.link);
    await s.page.waitForSelector('#setup-mail #mail-approve[data-state="ready"]');
    check(await s.page.evaluate(() => location.hash) === '#/account/setup' && !(await whole(s)).includes(verifyToken), '承認リンクのトークンはURL・DOMから消える');
    check(await text(s, '#mail-approve-run') === '変更を承認して有効にする' && await s.page.locator('#mail-approve-reason').count() === 0 && (await text(s, '#mail-approve-intro')).includes('「初期設定」として記録されます'), '初期設定の承認ボタンにパスキー確認の表記が無く、理由は固定語（入力欄なし）');
    const from = setupPosts().length;
    await s.page.click('#mail-approve-run');
    await s.page.waitForSelector('#setup-passkey');
    const approvePosts = setupPosts().filter(x => x.path === '/api/admin/mail-settings/approve');
    check(setupPosts().slice(from).filter(x => x.path.startsWith('/api/admin/mail-settings/')).map(x => x.path.split('/').at(-1)).filter(a => a !== 'state' && a !== 'pending').join() === 'approve' && setupPosts().filter(x => x.path === '/api/admin/mail-settings/reauth-options').length === reauthBefore && approvePosts.length === 1 && Object.keys(JSON.parse(approvePosts[0].body)).sort().join() === 'expectedEpoch,operationId,revisionId,token', '承認ボタン1回で approve だけ（再認証なし・本文に credential と reason が無い）');
    check(await stateOf(s, '#setup-state') === 'passkey' && await s.page.locator('#mail-settings').count() === 0, '有効にすると、最初のキー登録の段階へ進む');
    const after = await s.page.evaluate(async () => {
     const token = (await (await fetch('/api/auth/csrf')).json()).token;
     return { state: (await fetch('/api/admin/mail-settings/state')).status, draft: (await fetch('/api/admin/mail-settings/submit', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: '{}' })).status };
    });
    check(after.state === 403 && after.draft === 403, 'メール送信設定が有効になったあとは、限定セッションのメール設定操作も403（例外は無効）');

    await s.page.click('#setup-passkey');
    await s.page.waitForSelector('#login-form');
    await s.page.fill('input[name=email]', BOOT);
    await s.page.click('#login-form button.primary');
    await s.page.waitForSelector('#signed-in-person', { timeout: 15000 });
    await s.page.goto(origin2 + '/#/admin/mail'); await s.page.reload();
    await s.page.waitForSelector('#mail-settings');
    await s.page.waitForFunction(() => document.querySelector('#mail-summary')?.dataset.state !== 'loading');
    check(await stateOf(s, '#mail-summary') === 'active' && (await text(s, '#mail-summary')).includes('最終確認（承認）：'), '最初のパスキーでログインし、通常の管理画面で有効な設定を確認できる');

    // 使い回し：使用済みのリンクは無効。既に設定済みなら端末表示はできない（運用者コマンドの拒否は Sem.PrivilegedSetup.Checks）。
    const r = await client();
    await r.page.goto(issued.link);
    await r.page.waitForSelector('#setup-confirm');
    await r.page.click('#setup-confirm');
    await r.page.waitForSelector('#setup-state[data-state="invalid"]');
    check(true, '使用済みの端末表示のリンクは使えない');
    check(await storageClean(s), '初期設定の画面も localStorage／sessionStorage へ何も保存しない');
    const html = await whole(s);
    check(!secrets.some(x => html.includes(x)), '初期設定の最終のDOM・URLにパスワード・トークンが無い');
   } finally {
    await stop(fixture2);
   }
  }

  // ---- 14. 秘密値の非残存・外部通信・例外 ----
  check(await storageClean(admin) && await storageClean(peer), 'localStorage／sessionStorageへ何も保存しない');
  const everything = bodies.join('\n');
  check(!everything.includes(PASSWORD) && !/protectedPassword|passwordHash|"password"\s*:/i.test(everything), 'メール設定APIの応答にパスワード（値・保護済みの値）を含まない');
  check(!everything.includes(USER), 'メール設定APIの応答にユーザー名の全体を含まない（伏せ字だけ）');
  check(!requestUrls.some(u => secrets.some(s => u.includes(s))), 'パスワード・検証トークンをURL（クエリ・パス）へ載せるリクエストは0');
  check(requestUrls.filter(u => new URL(u).pathname.startsWith('/api/admin/mail-settings/')).every(u => !u.includes('?')), 'メール設定APIのURLにクエリを付けない');
  for (const c of clients) {
   const logs = c.logs.join('\n');
   check(!secrets.some(s => logs.includes(s)) && !/attestationObject|clientDataJSON|rawId|authenticatorData/.test(logs), `consoleにパスワード・トークン・credentialを出さない（client ${c.id}）`);
   check(c.errors.length === 0, `クライアント例外0（client ${c.id}）`);
   check(c.external.length === 0, `外部通信0（client ${c.id}）`);
  }
  for (const c of [admin, peer]) { const html = await whole(c); check(!secrets.some(s => html.includes(s)), `最終のDOM・URLにパスワード・トークンが無い（client ${c.id}）`); }
  console.log('メール送信設定の管理画面: 仮想認証器による実暗号検証・偽SMTPを含め完了（実SMTP・実メール・TLS経路・実機・人の受入は未確認）');
 } finally {
  for (const c of clients) await c.context.close().catch(() => {});
  await stop(fixture);
  fs.rmSync(root, { recursive: true, force: true });
 }
};
