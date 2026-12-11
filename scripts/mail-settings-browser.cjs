'use strict';
// メール送信設定の管理画面 #/admin/mail（MAIL-SETTINGS-WEB-DESIGN 10章④）の実ブラウザー検査。
// SEM_FOCUSED_MAIL_SETTINGS=1 で product-authentication-browser.cjs から呼ぶ。
// 合成認証ホスト（SEM_MAIL_SETTINGS_FIXTURE=1。合成の全体管理者2人・一般1人、loopbackの偽SMTP 3台、合成の名前解決表、テスト送信の差し込み口、製品UI配布物の静的配信）を別portで起動し、
// Chromiumの仮想認証器（CDP WebAuthn）で、候補保存・切替・巻き戻しの再認証（UV）を実際にIdentityへ検証させる。製品の /api/admin/mail-settings/* をそのまま通る。
// 実SMTP・実メール・実DNS・TLS経路・実鍵は使わない（偽SMTPは平文。TLS・実メールの到達は利用者作業）。確認できること／できないことは docs/ui/MAIL-SETTINGS-CONNECTION.ja.md に記す。
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), https = require('node:https'), http = require('node:http');

const PORT = 18811;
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
   await c.page.waitForFunction(() => document.querySelector('#mail-current')?.dataset.state !== 'loading');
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
  async function saveDraft(c, v) {
   await fillForm(c, v);
   await c.page.click('#mail-save');
   await waitStatus(c, 'ok', '候補を保存しました');
  }
  async function sendTest(c) {
   await c.page.click('#mail-test-send');
   await c.page.waitForSelector('#mail-test-result');
   await waitIdle(c);
  }
  async function verifyViaLink(c, link) {
   await c.page.goto(link);
   await c.page.waitForSelector('#mail-verify-box');
   await c.page.waitForFunction(() => document.querySelector('#mail-current')?.dataset.state !== 'loading');
  }

  // ---- 0. 配布の許可リスト・demoでは有効にならない・未ログインは401 ----
  {
   const product = await getText(base + '/'), asset = await getText(base + '/assets/mail-settings-view.js'), mine = await getText(origin + '/');
   const sources = html => [...html.matchAll(/<script src="([^"]+)">/g)].map(m => m[1]);
   check(asset.status === 200 && asset.headers['content-type'].startsWith('text/javascript') && /SemMailSettingsView/.test(asset.body) && asset.body.includes('/api/admin/mail-settings/'), '製品ホストは新JSを許可リスト経由で配布');
   check(sources(product.body).join() === sources(mine.body).join() && sources(product.body).at(-2) === '/assets/mail-settings-view.js' && sources(product.body).at(-1) === '/assets/authentication.js', '合成ホストのscript一覧が製品ホストの出力と一致');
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
   await plain.page.waitForSelector('#mail-forbidden');
   check((await text(plain, '#mail-forbidden')).includes('全体管理者') && await plain.page.locator('#mail-form').count() === 0, '一般利用者には権限の案内だけで、フォームを出さない');
   check(requestUrls.filter(u => u.includes('/api/admin/mail-settings/')).length === before, '一般利用者の画面はメール設定APIを呼ばない');
   check(await plain.page.evaluate(async () => (await fetch('/api/admin/mail-settings/state', { credentials: 'same-origin' })).status) === 404, '一般利用者がAPIを直接呼んでも404');
   // 入口（QMAIL11）：一般利用者のメニューには項を出さない（4幅×ライト／ダーク）
   for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
    await plain.page.setViewportSize({ width, height: 900 }); await appearanceReady(plain.page, scheme);
    await plain.page.goto(origin + '/#/'); await plain.page.waitForSelector('#menu');
    check(await plain.page.locator('#header-drawer a[href="#/admin/mail"]').count() === 0 && await plain.page.locator('#header-drawer a[href="#/admin/users"]').count() === 0, `一般利用者のメニューにメール送信設定の項を出さない ${width}px ${scheme}`);
   }
  }

  // ---- 2. 管理者：初期（未設定）の表示 ----
  const admin = await client();
  await seedKey(admin, ADMIN);
  await loginAs(admin, ADMIN);
  // 入口（QMAIL11）：全体管理者にだけサービス管理の直後へ項が出て、クリックで #/admin/mail が開く（4幅×ライト／ダーク）
  for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
   await admin.page.setViewportSize({ width, height: 900 }); await appearanceReady(admin.page, scheme);
   await admin.page.goto(origin + '/#/'); await admin.page.waitForSelector('#menu');
   await admin.page.locator('#menu').click();
   const labels = await admin.page.locator('#header-drawer > a[data-management-menu]').allTextContents();
   check(labels.indexOf('メール送信設定') === labels.indexOf('サービス管理') + 1 && labels.filter(t => t === 'メール送信設定').length === 1, `全体管理者のメニューにサービス管理の直後へ項が1つ出る ${width}px ${scheme}`);
   const inside = await admin.page.evaluate(() => { const r = document.querySelector('#header-drawer a[href="#/admin/mail"]').getBoundingClientRect(); return r.left >= 0 && r.right <= innerWidth && document.documentElement.scrollWidth <= innerWidth; });
   check(inside, `項が画面内に収まり横スクロールしない ${width}px ${scheme}`);
   await admin.page.locator('#header-drawer a[href="#/admin/mail"]').click();
   await admin.page.waitForSelector('#mail-settings');
   check(await admin.page.evaluate(() => location.hash === '#/admin/mail' && document.querySelector('#header-drawer').hidden), `項のクリックで #/admin/mail が開きメニューが閉じる ${width}px ${scheme}`);
  }
  await admin.page.setViewportSize({ width: 1280, height: 900 }); await appearanceReady(admin.page, 'light');
  await open(admin);
  check(await stateOf(admin, '#mail-current') === 'unset' && (await text(admin, '#mail-current')).includes('メール送信設定がありません'), '未設定は「設定がありません」と表示（成功・有効に見せない）');
  {
   // 10章⑥：環境変数（SEM_MAIL_*）の設定で動作中なら、DB設定へ置き換えられることを案内する（値は出さない）。
   check(await admin.page.locator('#mail-env-warning').count() === 0, '環境変数の設定が無ければ環境変数の警告は出ない');
   assert.equal(await post(origin + '/fixture/mail-settings/environment?on=true'), 200);
   await open(admin);
   check(await stateOf(admin, '#mail-current') === 'env' && await stateOf(admin, '#mail-env-warning') === 'in-use' && (await text(admin, '#mail-env-warning')).includes('DB設定に置き換えられます') && !(await text(admin, '#mail-current')).includes('env-smtp'),
    '環境変数だけで動作中は「環境変数の設定が使われています／DB設定に置き換えられます」を表示（値は出さない）');
   assert.equal(await post(origin + '/fixture/mail-settings/environment?on=false'), 200);
   await open(admin);
   check(await stateOf(admin, '#mail-current') === 'unset' && await admin.page.locator('#mail-env-warning').count() === 0, '環境変数を外せば「設定なし」に戻り、警告も消える');
  }
  check(await stateOf(admin, '#mail-candidate') === 'none' && await stateOf(admin, '#mail-switch') === 'blocked' && await stateOf(admin, '#mail-rollback') === 'none', '候補・切替・巻き戻しは未設定では使えない');
  check(!(await enabled(admin, '#mail-activate')) && await admin.page.locator('#mail-rollback-open').count() === 0, '切替は無効・巻き戻しの入口なし');
  check(await admin.page.locator('input#mail-password').getAttribute('type') === 'password' && await admin.page.locator('#mail-password').inputValue() === '', 'パスワード欄はtype=passwordで常に空');

  // ---- 3. 入力の拒否：画面側の必須検査・サーバー側のIPリテラル拒否（再認証は消費しない） ----
  {
   await fillForm(admin, { host: '', fromAddress: '', fromDisplayName: '' });
   await admin.page.click('#mail-save');
   await waitStatus(admin, 'error', '入力してください');
   check(apiPosts('reauth-options').length === 0, '必須が空なら再認証も送信も始めない');
   await fillForm(admin, { host: '192.0.2.10', username: USER, password: PASSWORD });
   await admin.page.click('#mail-save');
   await waitStatus(admin, 'error', 'IPアドレスは使えません');
   check(await stateOf(admin, '#mail-candidate') === 'none', 'IPリテラルのホストは拒否され候補にならない（成功表示なし）');
   check(await admin.page.locator('#mail-password').inputValue() === PASSWORD, '拒否時は入力を保ち、再入力を求めすぎない');
  }

  // ---- 4. 候補A（smtp-a:587）の保存（パスキー再認証）と、未検証の切替拒否 ----
  const draftsBefore = apiPosts('draft').length;
  await saveDraft(admin, { host: 'smtp-a.example.test', port: 587, security: 'starttls', username: USER, password: PASSWORD });
  check(apiPosts('draft').length === draftsBefore + 1 && JSON.parse(apiPosts('draft').at(-1).body).credential.length > 100, '候補の保存は再認証のassertion付きで1回送る');
  check(await stateOf(admin, '#mail-candidate') === 'draft' && (await text(admin, '#mail-candidate')).includes('未確認') && await stateOf(admin, '#mail-current') === 'unset', '保存した候補は未確認で、有効設定は変わらない');
  check(await admin.page.locator('#mail-password').inputValue() === '' && !(await whole(admin)).includes(PASSWORD), '保存後はパスワード欄を空にし、画面に残さない');
  check((await text(admin, '#mail-candidate')).includes('パスワード：設定済み（表示しません）') && (await text(admin, '#mail-candidate')).includes('****1234'), '候補はパスワードの有無とユーザー名の伏せ字だけを表示');
  check(!(await enabled(admin, '#mail-activate')) && await stateOf(admin, '#mail-switch') === 'blocked', '未検証の候補は切り替えられない');
  const opId = JSON.parse(apiPosts('draft').at(-1).body).operationId;
  check(/^[0-9a-f-]{36}$/.test(opId), '候補の保存は operationId（GUID）を付ける');

  // ---- 5. テスト送信（二重クリックでPOST1回・宛先は本人だけ・結果の表示） ----
  {
   check((await text(admin, '#mail-test-send')).includes('m***@example.invalid') || (await text(admin, '#mail-test-send')).includes('***@example.invalid'), 'テスト送信の宛先は伏せた本人のアドレスで、入力欄はない');
   check(await admin.page.locator('#mail-candidate input, #mail-candidate textarea').count() === 0, 'テスト送信に宛先の入力欄がない');
   const sendsBefore = apiPosts('test-send').length;
   await admin.page.dblclick('#mail-test-send');
   await admin.page.waitForSelector('#mail-test-result');
   await waitIdle(admin);
   check(apiPosts('test-send').length === sendsBefore + 1, 'テスト送信の二重クリックでもPOSTは1回');
   check(await stateOf(admin, '#mail-test-result') === 'sent' && await stateOf(admin, '#mail-candidate') === 'sent' && (await text(admin, '#mail-candidate')).includes('確認待ち'), '受理されたら「確認待ち」（確認済みとは表示しない）');
   check(Object.keys(JSON.parse(apiPosts('test-send').at(-1).body)).sort().join() === 'operationId,revisionId', 'テスト送信の本文は宛先を含まない（operationId・revisionIdだけ）');
   const mail = await waitMail('a', 1);
   check(mail.to === addr(ADMIN), '偽SMTPが受け取った宛先は操作者本人だけ');
   const auth = await fixtureJson(`/fixture/mail-settings/auth?server=a&expectUser=${USER}&expectPassword=${PASSWORD}`);
   check(auth.userMatches && auth.passwordMatches, '入力したユーザー名・パスワードで偽SMTPへ認証（保存・復号経路）');
   check(!(await enabled(admin, '#mail-activate')), '確認前はまだ切り替えられない');
   await admin.page.reload();
   await admin.page.waitForSelector('#mail-settings');
   await admin.page.waitForFunction(() => document.querySelector('#mail-current')?.dataset.state !== 'loading');
   check(await stateOf(admin, '#mail-candidate') === 'sent', '再読込しても候補は確認待ちのまま（サーバーの状態を表示）');
  }

  // ---- 6. 検証リンク：他の管理者は確認できない・リンクを開いただけでは確認されない・URLからトークンを消す ----
  const link1 = (await waitMail('a', 1)).link;
  const token1 = new URL(link1).hash.split('verify=')[1];
  secrets.push(token1);
  const peer = await client();
  await seedKey(peer, PEER);
  await loginAs(peer, PEER);
  {
   await verifyViaLink(peer, link1);
   check(!(await peer.page.evaluate(() => location.href)).includes(token1) && await peer.page.evaluate(() => location.hash) === '#/admin/mail', '検証リンクのトークンは受け取った時点でURLから消す');
   check((await text(peer, '#mail-verify-box')).includes('リンクを開いただけでは確認されません') && !(await whole(peer)).includes(token1), '開いただけでは確認せず、ボタンで確認する旨を表示（トークンはDOMにも出さない）');
   check(apiPosts('verify').length === 0, 'リンクを開いただけではverifyを呼ばない');
   await peer.page.click('#mail-verify');
   await waitStatus(peer, 'error', 'テスト送信した本人');
   check(await peer.page.locator('#mail-verify-box').count() === 0 && await stateOf(peer, '#mail-candidate') !== 'verified', '別の管理者の確認は拒否され、確認済みにならない（リンクは画面から消える）');
  }
  {
   await verifyViaLink(admin, link1);
   check(await admin.page.evaluate(() => location.hash) === '#/admin/mail' && !(await whole(admin)).includes(token1), '本人のブラウザーでもURL・DOMにトークンを残さない');
   const state1 = await admin.page.evaluate(async () => (await (await fetch('/api/admin/mail-settings/state')).json()).candidate.revision.state);
   check(state1 === 'draft', 'リンクを開いただけでは候補は確認済みにならない');
   await admin.page.dblclick('#mail-verify');
   await waitStatus(admin, 'ok', '確認しました');
   check(apiPosts('verify').filter(x => x.client === admin.id).length === 1, '確認ボタンの二重クリックでもPOSTは1回');
   check(await stateOf(admin, '#mail-candidate') === 'verified' && await stateOf(admin, '#mail-switch') === 'ready' && await enabled(admin, '#mail-activate'), '確認後は「確認済み」になり、切替が有効になる');
   check(await admin.page.locator('#mail-verify-box').count() === 0, '確認後は確認ボタンを出さない');
   // 同じリンクは一回限り。
   await admin.page.goto(link1.replace('#/admin/mail', '#/admin/mail'));
   await admin.page.waitForSelector('#mail-verify-box');
   await admin.page.click('#mail-verify');
   await waitStatus(admin, 'error', '使用済み');
  }

  // ---- 7. 切替A（再認証・expectedEpoch・二重クリック1回） ----
  {
   await open(admin);
   const epoch0 = await admin.page.evaluate(async () => (await (await fetch('/api/admin/mail-settings/state')).json()).epoch);
   await admin.page.dblclick('#mail-activate');
   await waitStatus(admin, 'ok', '設定を切り替えました');
   const act = apiPosts('activate');
   const body = JSON.parse(act.at(-1).body);
   check(act.length === 1 && body.expectedEpoch === epoch0 && /^[0-9a-f-]{36}$/.test(body.operationId) && body.credential.length > 100, '切替は再認証のassertion・operationId・expectedEpoch付きでPOST1回');
   check(await stateOf(admin, '#mail-current') === 'active' && (await text(admin, '#mail-current')).includes('smtp-a.example.test') && (await text(admin, '#mail-current')).includes('****1234') && (await text(admin, '#mail-current')).includes('設定済み（表示しません）'), '有効設定にホスト・伏せたユーザー名・パスワードは「設定済み」だけを表示');
   check(!(await whole(admin)).includes(PASSWORD) && await stateOf(admin, '#mail-candidate') === 'none' && await stateOf(admin, '#mail-rollback') === 'none', '切替後は候補が空・履歴なし・パスワードは画面のどこにも無い');
   check((await text(admin, '#mail-current')).includes('epoch）：' + (epoch0 + 1)), '設定の版（epoch）が1進む');
  }

  // ---- 8. 候補B（smtp-b:2525）：ユーザー名だけ入れ直してパスワードは引き継ぐ → 検証 → 切替 ----
  {
   await saveDraft(admin, { host: 'smtp-b.example.test', port: 2525, security: 'starttls', username: USER, password: '' });
   check(JSON.parse(apiPosts('draft').at(-1).body).password === '', 'パスワード空欄は「引き継ぐ」として空のまま送る');
   check(await stateOf(admin, '#mail-candidate') === 'draft', '候補Bは未確認');
   await sendTest(admin);
   const mailB = await waitMail('b', 1);
   const authB = await fixtureJson(`/fixture/mail-settings/auth?server=b&expectUser=${USER}&expectPassword=${PASSWORD}`);
   check(authB.userMatches && authB.passwordMatches, '引き継いだパスワードで偽SMTP Bへ認証（平文を再入力・再表示していない）');
   secrets.push(new URL(mailB.link).hash.split('verify=')[1]);
   await verifyViaLink(admin, mailB.link);
   await admin.page.click('#mail-verify');
   await waitStatus(admin, 'ok', '確認しました');
   await admin.page.click('#mail-activate');
   await waitStatus(admin, 'ok', '設定を切り替えました');
   check((await text(admin, '#mail-current')).includes('smtp-b.example.test') && await stateOf(admin, '#mail-rollback') === 'ready', 'Bが有効になり、履歴に直前の設定（A）が出る');
   check((await text(admin, '#mail-current')).includes('直前の設定（履歴）') && (await text(admin, '#mail-current')).includes('smtp-a.example.test'), '現在の設定の下に履歴（直前＝A）を表示');
  }

  // ---- 9. 競合：他の管理者が先に巻き戻すと、古い画面の巻き戻しは409（expectedEpoch）で止まり最新を表示 ----
  {
   await open(peer);
   await peer.page.click('#mail-rollback-open');
   await peer.page.waitForSelector('#mail-rollback-confirm');
   check(await stateOf(peer, '#mail-rollback') === 'confirm' && (await text(peer, '#mail-rollback-confirm')).includes('次の設定を有効に戻します'), '巻き戻しは確認ダイアログ相当の確認表示を挟む');
   // 巻き戻し演習：切替先Bを止めてから、管理者がAへ戻す。
   assert.equal(await post(origin + '/fixture/mail-settings/stop?server=b'), 200);
   await open(admin);
   await admin.page.click('#mail-rollback-open');
   await admin.page.click('#mail-rollback-cancel');
   check(await stateOf(admin, '#mail-rollback') === 'ready' && apiPosts('rollback').length === 0, '確認で「やめる」を選ぶと何も送らない');
   await admin.page.click('#mail-rollback-open');
   await admin.page.dblclick('#mail-rollback-run');
   await waitStatus(admin, 'ok', '直前の設定へ戻しました');
   check(apiPosts('rollback').filter(x => x.client === admin.id).length === 1, '巻き戻しの二重クリックでもPOSTは1回');
   check((await text(admin, '#mail-current')).split('直前の設定（履歴）')[0].includes('smtp-a.example.test') && (await text(admin, '#mail-current')).split('直前の設定（履歴）')[1].includes('smtp-b.example.test'), '巻き戻し後はAが有効・Bが直前（Bを停止していても戻せる）');
   // 古い画面（epochが古い）の巻き戻し。
   await peer.page.click('#mail-rollback-run');
   await waitStatus(peer, 'error', '他の操作で更新されています');
   check((await text(peer, '#mail-current')).split('直前の設定（履歴）')[0].includes('smtp-a.example.test') && await stateOf(peer, '#mail-rollback') === 'ready', '409のあとは最新の状態（Aが有効）を表示し直し、確認表示は閉じる');
   const epochNow = await peer.page.evaluate(async () => (await (await fetch('/api/admin/mail-settings/state')).json()).epoch);
   check(JSON.parse(apiPosts('rollback').at(-1).body).expectedEpoch < epochNow, '古い画面は古い expectedEpoch を送り、サーバーが拒否した');
  }

  // ---- 10. テスト送信の結果コード：宛先拒否・内部ネットワークの拒否は成功にしない ----
  {
   await open(admin);
   await saveDraft(admin, { host: 'smtp-c.example.test', port: 465, security: 'ssl', username: '', password: '' });
   await sendTest(admin);
   check(await stateOf(admin, '#mail-test-result') === 'error' && (await text(admin, '#mail-test-result')).includes('拒否されました') && (await text(admin, '#mail-test-result')).includes('確認メールは送られていない'), 'SMTPサーバーの拒否は固定の結果コードを日本語で、確認できない旨を表示');
   check(await stateOf(admin, '#mail-candidate') === 'draft' && !(await enabled(admin, '#mail-activate')), '失敗した候補は「未確認」のままで切り替えられない');
   await saveDraft(admin, { host: 'smtp-private.example.test', port: 587, security: 'starttls', username: '', password: '' });
   await sendTest(admin);
   check(await stateOf(admin, '#mail-test-result') === 'error' && (await text(admin, '#mail-test-result')).includes('許可されないアドレス') && (await lastMail('c')).count === 0, '内部ネットワークのアドレスは接続を許可せず、固定の結果コードで失敗を表示（偽SMTPへは届かない）');
   const raw = bodies.join('\n');
   check(!raw.includes('10.0.0.5') && !raw.includes('fake.invalid') && !raw.includes('no such user'), 'テスト送信の応答にSMTPの応答本文・解決したIPを含まない');
  }

  // ---- 11. 結果不明の再送：同じ operationId・同じ本文で送り直し、二重には反映しない ----
  {
   await saveDraft(admin, { host: 'smtp-a.example.test', port: 587, security: 'starttls', username: USER, password: PASSWORD });
   let aborted = 0;
   await admin.page.route('**/api/admin/mail-settings/test-send', route => { if (aborted++ === 0) return route.abort('failed'); return route.continue(); });
   const mailsBefore = (await lastMail('a')).count;
   await admin.page.click('#mail-test-send');
   await waitStatus(admin, 'error', '結果を確認できませんでした');
   check(await admin.page.locator('#mail-retry').isVisible() && apiPosts('test-send').at(-1).body !== undefined, '通信失敗は成功にせず、「同じ操作をもう一度送る」を出す');
   const first = JSON.parse(apiPosts('test-send').at(-1).body);
   await admin.page.click('#mail-retry');
   await admin.page.waitForSelector('#mail-test-result');
   await waitIdle(admin);
   const second = JSON.parse(apiPosts('test-send').at(-1).body);
   check(first.operationId === second.operationId && first.revisionId === second.revisionId && await stateOf(admin, '#mail-test-result') === 'sent', '再送は同じoperationId・同じ本文で、結果を表示');
   check((await lastMail('a')).count === mailsBefore + 1, '偽SMTPへのメールは1通だけ');
   await admin.page.unroute('**/api/admin/mail-settings/test-send');
  }

  // ---- 12. 形式違いの応答は成功にしない ----
  {
   await admin.page.route('**/api/admin/mail-settings/state', route => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ status: 'active', epoch: 1 }) }));
   await admin.page.goto(origin + '/#/admin/mail');
   await admin.page.reload();
   await admin.page.waitForSelector('#mail-settings');
   await admin.page.waitForFunction(() => document.querySelector('#mail-current')?.dataset.state === 'error');
   check((await text(admin, '#mail-current')).includes('何も設定されていないという意味ではありません') && !(await text(admin, '#mail-current')).includes('有効') && await stateOf(admin, '#mail-status') === 'error', '形式が違う応答は「有効」にも「未設定」にも見せず、確認できない旨を表示');
   await admin.page.unroute('**/api/admin/mail-settings/state');
   await admin.page.click('#mail-reload');
   await waitStatus(admin, 'ok', '最新の状態を表示しました');
   check(await stateOf(admin, '#mail-current') === 'active', '更新ボタンで正しい状態を取り直せる');
  }

  // ---- 12b. DBの有効設定があり環境変数も残っている：使われていない旨の警告（10章⑥） ----
  {
   assert.equal(await post(origin + '/fixture/mail-settings/environment?on=true'), 200);
   await open(admin);
   check(await stateOf(admin, '#mail-current') === 'active' && await stateOf(admin, '#mail-env-warning') === 'ignored' && (await text(admin, '#mail-env-warning')).includes('使われていません') && (await text(admin, '#mail-env-warning')).includes('削除'),
    'DBの有効設定があり環境変数も残っていれば「使われていません。削除してください」を表示');
   check(!(await text(admin, '#mail-current')).includes('env-smtp') && !(await text(admin, '#mail-current')).includes('env-sender'), '警告に環境変数の値（ホスト・差出人）を出さない');
   assert.equal(await post(origin + '/fixture/mail-settings/environment?on=false'), 200);
   await open(admin);
   check(await stateOf(admin, '#mail-current') === 'active' && await admin.page.locator('#mail-env-warning').count() === 0, '環境変数が無ければ警告は出ない');
  }

  // ---- 13. 見た目：幅320〜1440×明暗で横はみ出しなし（履歴・確認表示を開いた状態） ----
  {
   await open(admin);
   await admin.page.click('#mail-rollback-open');
   await admin.page.waitForSelector('#mail-rollback-confirm');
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
   const PORT2 = 18815, origin2 = `https://localhost:${PORT2}`, BOOT = 'sx-boot@example.invalid';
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
    await s.page.waitForFunction(() => document.querySelector('#mail-current')?.dataset.state !== 'loading');
    check(await stateOf(s, '#setup-state') === 'mail' && await stateOf(s, '#mail-current') === 'unset' && await attr(s, '#mail-settings', 'data-mode') === 'setup', '確認後はメール送信設定の段階になり、未設定の状態を表示');
    check(await s.page.locator('#mail-rollback').count() === 0 && await s.page.locator('#setup-passkey').count() === 0, '初期設定の段階には巻き戻しの区画もキー登録のボタンも無い');

    // 限定セッションで許さない操作（再認証・巻き戻し・キー登録の先行・他の管理画面）
    const outOfScope = await s.page.evaluate(async () => {
     const token = (await (await fetch('/api/auth/csrf')).json()).token, headers = { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token };
     const p = async (u, b) => (await fetch(u, { method: 'POST', headers, body: JSON.stringify(b) })).status;
     return {
      reauth: await p('/api/admin/mail-settings/reauth-options', { purpose: 'draft' }),
      rollback: await p('/api/admin/mail-settings/rollback', { operationId: crypto.randomUUID(), expectedEpoch: 0 }),
      passkey: await p('/api/setup/passkey-options', {}),
      users: (await fetch('/api/admin/users')).status
     };
    });
    check(outOfScope.reauth === 403 && outOfScope.rollback === 403, '限定セッションでは再認証・巻き戻しは403');
    check(outOfScope.passkey === 409, 'メール送信設定が有効になるまで最初のキー登録は始められない（409）');
    check(outOfScope.users !== 200, '限定セッションで他の管理画面のAPIは使えない');

    await fillForm(s, { host: 'smtp-a.example.test', port: 587, username: USER, password: PASSWORD, fromAddress: 'noreply@example.invalid', fromDisplayName: 'SEM 合成' });
    const reauthBefore = setupPosts().filter(x => x.path === '/api/admin/mail-settings/reauth-options').length; // 上の範囲外の検査で1回送っている
    check(await text(s, '#mail-save') === '候補として保存', '初期設定の保存ボタンにパスキー確認の表記が無い');
    await s.page.click('#mail-save');
    await waitStatus(s, 'ok', '候補を保存しました');
    const drafts = setupPosts().filter(x => x.path === '/api/admin/mail-settings/draft');
    check(drafts.length === 1 && !JSON.parse(drafts[0].body).hasOwnProperty('credential'), '初期設定の候補保存は再認証なし（本文に credential が無い）で1回だけ送る');
    check(setupPosts().filter(x => x.path === '/api/admin/mail-settings/reauth-options').length === reauthBefore, '初期設定の画面は再認証の要求を送らない');

    await sendTest(s);
    let mail = null;
    for (let n = 0; n < 60 && !(mail && mail.link); n++) { mail = await last2(); if (!mail.link) await sleep(100); }
    check(mail.count === 1 && mail.to === BOOT && mail.link.startsWith(origin2 + '/#/account/setup?revision='), 'テストメールは初期設定中のアカウントの宛先へ届き、リンクは初期設定の画面へ戻る');
    const verifyToken = new URL(mail.link.replace('#/account/setup?', '?')).searchParams.get('verify');
    secrets.push(verifyToken);
    await s.page.goto(mail.link);
    await s.page.waitForSelector('#setup-mail #mail-verify-box');
    check(await s.page.evaluate(() => location.hash) === '#/account/setup' && !(await whole(s)).includes(verifyToken), '確認リンクのトークンはURL・DOMから消える');
    await s.page.click('#mail-verify');
    await waitStatus(s, 'ok', '確認しました');
    check(await enabled(s, '#mail-activate') && await text(s, '#mail-activate') === 'この候補を有効にする', '確認済みの候補を再認証なしで有効にできる');
    await s.page.click('#mail-activate');
    await s.page.waitForSelector('#setup-passkey');
    check(await stateOf(s, '#setup-state') === 'passkey' && await s.page.locator('#mail-settings').count() === 0, '有効にすると、最初のキー登録の段階へ進む');
    const after = await s.page.evaluate(async () => {
     const token = (await (await fetch('/api/auth/csrf')).json()).token;
     return { state: (await fetch('/api/admin/mail-settings/state')).status, draft: (await fetch('/api/admin/mail-settings/draft', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: '{}' })).status };
    });
    check(after.state === 403 && after.draft === 403, 'メール送信設定が有効になったあとは、限定セッションのメール設定操作も403（例外は無効）');

    await s.page.click('#setup-passkey');
    await s.page.waitForSelector('#login-form');
    await s.page.fill('input[name=email]', BOOT);
    await s.page.click('#login-form button.primary');
    await s.page.waitForSelector('#signed-in-person', { timeout: 15000 });
    await s.page.goto(origin2 + '/#/admin/mail'); await s.page.reload();
    await s.page.waitForSelector('#mail-settings');
    await s.page.waitForFunction(() => document.querySelector('#mail-current')?.dataset.state !== 'loading');
    check(await stateOf(s, '#mail-current') === 'active' && await s.page.locator('#mail-rollback').count() === 1, '最初のパスキーでログインし、通常の管理画面で有効な設定を確認できる');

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
  check(!everything.includes(PASSWORD) && !/protectedPassword|passwordHash|"password"/i.test(everything), 'メール設定APIの応答にパスワード（値・保護済みの値）を含まない');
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
