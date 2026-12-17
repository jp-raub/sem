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
  // 「保存して確認メールを送る」1回で draft→test-send まで進む。
  async function saveAndSend(c, v) {
   await fillForm(c, v);
   await c.page.click('#mail-save');
   await waitStatus(c, 'ok', '確認メールを送りました');
  }
  // 送信に失敗する（または通知がエラーになる）保存。
  async function saveFailing(c, v, t) {
   await fillForm(c, v);
   await c.page.click('#mail-save');
   await waitStatus(c, 'error', t);
  }
  // 「確認メールを再送」。
  async function resendMail(c) {
   const before = apiPosts('test-send', c.id).length;
   await c.page.click('#mail-test-send');
   for (let n = 0; n < 60 && apiPosts('test-send', c.id).length === before; n++) await sleep(100);
   await waitIdle(c);
  }
  // 操作1回で出たメール設定APIの呼び出し順（GET の state を含む）。
  const apiSequence = from => requestUrls.slice(from).map(u => new URL(u).pathname).filter(p => p.startsWith('/api/admin/mail-settings/')).map(p => p.slice('/api/admin/mail-settings/'.length)).join();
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
  check((await text(admin, '#mail-settings .preview-notice')).includes('保存すると') && (await text(admin, '#mail-settings .preview-notice')).includes('受信を確認すると、パスキーで本人確認のうえ切り替わります'), '画面上部の説明は「保存で確認メール→受信の確認で切替（パスキー）」');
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

  // ---- 4. 候補A（smtp-a:587）：保存1回でパスキー再認証→候補保存→確認メール送信（二重クリックでも各1回） ----
  const before = { d: apiPosts('draft').length, t: apiPosts('test-send').length, r: apiPosts('reauth-options').length };
  check(before.t === 0, '保存が拒否されたときは確認メールを送らない');
  check(await text(admin, '#mail-save') === '保存して確認メールを送る（パスキーで確認）', '保存ボタンは確認メールを送ることを示す');
  await fillForm(admin, { host: 'smtp-a.example.test', port: 587, security: 'starttls', username: USER, password: PASSWORD });
  await admin.page.dblclick('#mail-save');
  await waitStatus(admin, 'ok', '確認メールを送りました');
  check(apiPosts('draft').length === before.d + 1 && apiPosts('test-send').length === before.t + 1, '保存1回で draft→test-send を1回ずつ（二重クリックでも各1回）');
  check(apiPosts('reauth-options').length === before.r + 1 && JSON.parse(apiPosts('draft').at(-1).body).credential.length > 100, '保存と送信で再認証は1回（保存にassertionを付ける）');
  check((await text(admin, '#mail-status')).includes('「受信を確認して有効にする」'), '成功の通知は次の操作（受信を確認して有効にする）を示す');
  check(await stateOf(admin, '#mail-candidate') === 'sent' && (await text(admin, '#mail-candidate')).includes('確認待ち') && await stateOf(admin, '#mail-test-result') === 'sent' && await stateOf(admin, '#mail-current') === 'unset', '受理されたら「確認待ち」（確認済みとは表示しない）で、有効設定は変わらない');
  check(await admin.page.locator('#mail-password').inputValue() === '' && !(await whole(admin)).includes(PASSWORD), '保存後はパスワード欄を空にし、画面に残さない');
  check((await text(admin, '#mail-candidate')).includes('パスワード：設定済み（表示しません）') && (await text(admin, '#mail-candidate')).includes('****1234'), '候補はパスワードの有無とユーザー名の伏せ字だけを表示');
  check(!(await enabled(admin, '#mail-activate')) && await stateOf(admin, '#mail-switch') === 'blocked', '未検証の候補は切り替えられない');
  check(/^[0-9a-f-]{36}$/.test(JSON.parse(apiPosts('draft').at(-1).body).operationId), '候補の保存は operationId（GUID）を付ける');
  check(Object.keys(JSON.parse(apiPosts('test-send').at(-1).body)).sort().join() === 'operationId,revisionId', 'テスト送信の本文は宛先を含まない（operationId・revisionIdだけ）');
  {
   const mail = await waitMail('a', 1);
   check(mail.to === addr(ADMIN), '偽SMTPが受け取った宛先は操作者本人だけ');
   const auth = await fixtureJson(`/fixture/mail-settings/auth?server=a&expectUser=${USER}&expectPassword=${PASSWORD}`);
   check(auth.userMatches && auth.passwordMatches, '入力したユーザー名・パスワードで偽SMTPへ認証（保存・復号経路）');
  }

  // ---- 5. 確認メールの再送（二重クリックでPOST1回・宛先は本人だけ）・再送の上限 ----
  {
   const label = await text(admin, '#mail-test-send');
   check(label.startsWith('確認メールを再送（') && label.includes('***@example.invalid') && label.endsWith(' 宛）'), '再送ボタンの宛先は伏せた本人のアドレス');
   check(await admin.page.locator('#mail-candidate input, #mail-candidate textarea').count() === 0, '再送に宛先の入力欄がない');
   const sendsBefore = apiPosts('test-send').length;
   await admin.page.dblclick('#mail-test-send');
   await waitStatus(admin, 'ok', '確認メールを送りました');
   await waitMail('a', 2);
   check(apiPosts('test-send').length === sendsBefore + 1 && (await lastMail('a')).count === 2, '再送の二重クリックでもPOSTは1回・メールは1通');
   await admin.page.route('**/api/admin/mail-settings/test-send', route => route.fulfill({ status: 429, contentType: 'application/json', body: '{}' }));
   await admin.page.click('#mail-test-send');
   await waitStatus(admin, 'error', 'テスト送信の上限（1時間に5回）に達しました');
   await admin.page.unroute('**/api/admin/mail-settings/test-send');
   check(await stateOf(admin, '#mail-candidate') === 'sent' && (await lastMail('a')).count === 2, '上限の表示では候補はそのままで、メールは増えない');
   await admin.page.reload();
   await admin.page.waitForSelector('#mail-settings');
   await admin.page.waitForFunction(() => document.querySelector('#mail-current')?.dataset.state !== 'loading');
   check(await stateOf(admin, '#mail-candidate') === 'sent', '再読込しても候補は確認待ちのまま（サーバーの状態を表示）');
  }

  // ---- 6. 検証リンク：他の管理者は確認できない・開いただけでは確認されない・本人はボタン1回で確認と有効化 ----
  const link1 = (await waitMail('a', 2)).link;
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
   check(apiPosts('activate').length === 0 && apiPosts('reauth-options', peer.id).length === 0, '確認に失敗したら再認証も有効化も始めない');
  }
  {
   await verifyViaLink(admin, link1);
   check(await admin.page.evaluate(() => location.hash) === '#/admin/mail' && !(await whole(admin)).includes(token1), '本人のブラウザーでもURL・DOMにトークンを残さない');
   const state1 = await admin.page.evaluate(async () => (await (await fetch('/api/admin/mail-settings/state')).json()));
   check(state1.candidate.revision.state === 'draft', 'リンクを開いただけでは候補は確認済みにならない');
   check(await text(admin, '#mail-verify') === '受信を確認して有効にする（パスキーで確認）', '確認ボタンは有効化まで行うことを示す');
   const from = requestUrls.length;
   await admin.page.dblclick('#mail-verify');
   await waitStatus(admin, 'ok', '設定を切り替えました');
   check(apiSequence(from) === 'verify,state,reauth-options,activate', '確認ボタン1回で verify→state→reauth-options→activate の順（二重クリックでも各1回）');
   check(JSON.parse(apiPosts('reauth-options', admin.id).at(-1).body).purpose === 'activate', '有効化の再認証は activate の用途');
   const act = apiPosts('activate'), body = JSON.parse(act.at(-1).body);
   check(act.length === 1 && body.expectedEpoch === state1.epoch && /^[0-9a-f-]{36}$/.test(body.operationId) && body.credential.length > 100, '有効化は再認証のassertion・operationId・expectedEpoch付きでPOST1回');
   check(await stateOf(admin, '#mail-current') === 'active' && (await text(admin, '#mail-current')).includes('smtp-a.example.test') && (await text(admin, '#mail-current')).includes('****1234') && (await text(admin, '#mail-current')).includes('設定済み（表示しません）'), '有効設定にホスト・伏せたユーザー名・パスワードは「設定済み」だけを表示');
   check(!(await whole(admin)).includes(PASSWORD) && await stateOf(admin, '#mail-candidate') === 'none' && await stateOf(admin, '#mail-rollback') === 'none', '切替後は候補が空・履歴なし・パスワードは画面のどこにも無い');
   check((await text(admin, '#mail-current')).includes('epoch）：' + (state1.epoch + 1)), '設定の版（epoch）が1進む');
   check(await admin.page.locator('#mail-verify-box').count() === 0, '確認後は確認ボタンを出さない');
   // 同じリンクは一回限り。
   await admin.page.goto(link1);
   await admin.page.waitForSelector('#mail-verify-box');
   await admin.page.click('#mail-verify');
   await waitStatus(admin, 'error', '使用済み');
  }

  // ---- 8. 候補B（smtp-b:2525）：別ホストのためパスワードも入力する（空欄の引き継ぎは接続先が同じときだけ。T61 12章） → 確認後の再認証の取消 → 「この候補を有効にする」でやり直す ----
  {
   await open(admin);
   await saveAndSend(admin, { host: 'smtp-b.example.test', port: 2525, security: 'starttls', username: USER, password: PASSWORD });
   check(JSON.parse(apiPosts('draft').at(-1).body).password === PASSWORD, '別ホストはパスワードを空にせず入力して送る（引き継ぎは接続先が同じときだけ）');
   const mailB = await waitMail('b', 1);
   const authB = await fixtureJson(`/fixture/mail-settings/auth?server=b&expectUser=${USER}&expectPassword=${PASSWORD}`);
   check(authB.userMatches && authB.passwordMatches, '入力したパスワードで偽SMTP Bへ認証（画面に平文を再表示していない）');
   secrets.push(new URL(mailB.link).hash.split('verify=')[1]);
   await verifyViaLink(admin, mailB.link);
   await admin.page.evaluate(() => { navigator.credentials.get = () => Promise.reject(new DOMException('cancelled', 'NotAllowedError')); });
   const activations = apiPosts('activate').length;
   await admin.page.click('#mail-verify');
   await waitStatus(admin, 'error', '受信は確認済みです');
   check(await stateOf(admin, '#mail-candidate') === 'verified' && await stateOf(admin, '#mail-switch') === 'ready' && await enabled(admin, '#mail-activate'), '再認証を取り消しても候補は「確認済み」のままで、後から有効にできる');
   check(apiPosts('activate').length === activations && (await text(admin, '#mail-current')).includes('smtp-a.example.test'), '取り消したときは有効化を送らず、現在の設定は変わらない');
   await admin.page.reload(); // 差し替えた navigator.credentials.get を戻す
   await admin.page.waitForSelector('#mail-settings');
   await admin.page.waitForFunction(() => document.querySelector('#mail-current')?.dataset.state !== 'loading');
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

  // ---- 9b. 切替の競合：確認の後、有効化の前に別の管理者が切り替えると409で反映せず、候補は確認済みのまま ----
  {
   await open(admin);
   const count = (await lastMail('a')).count;
   await saveAndSend(admin, { host: 'smtp-a.example.test', port: 587, security: 'starttls', username: USER, password: PASSWORD, fromDisplayName: 'SEM 競合' });
   const mail = await waitMail('a', count + 1);
   secrets.push(new URL(mail.link).hash.split('verify=')[1]);
   await verifyViaLink(admin, mail.link);
   let interrupted = false;
   await admin.page.route('**/api/admin/mail-settings/activate', async route => {
    if (!interrupted) {
     interrupted = true;
     await open(peer);
     await peer.page.click('#mail-rollback-open');
     await peer.page.click('#mail-rollback-run');
     await waitStatus(peer, 'ok', '直前の設定へ戻しました');
    }
    return route.continue();
   });
   await admin.page.click('#mail-verify');
   await waitStatus(admin, 'error', '他の操作で更新されています');
   await admin.page.unroute('**/api/admin/mail-settings/activate');
   check(interrupted && await stateOf(admin, '#mail-candidate') === 'verified' && await enabled(admin, '#mail-activate'), '409のあとは最新の状態を表示し、候補は「確認済み」のまま');
   check((await text(admin, '#mail-current')).split('直前の設定（履歴）')[0].includes('smtp-b.example.test'), '別の管理者が戻した設定（B）が有効のままで、候補は反映していない');
  }

  // ---- 10. テスト送信の結果コード：宛先拒否・内部ネットワークの拒否は成功にしない ----
  {
   await open(admin);
   await saveFailing(admin, { host: 'smtp-c.example.test', port: 465, security: 'ssl', username: '', password: '' }, '候補は保存しました。「確認メールを再送」で送り直せます。');
   check((await text(admin, '#mail-status')).includes('拒否されました'), '送信失敗の通知は固定の結果コードの日本語');
   check(await stateOf(admin, '#mail-test-result') === 'error' && (await text(admin, '#mail-test-result')).includes('拒否されました') && (await text(admin, '#mail-test-result')).includes('確認メールは送られていない'), 'SMTPサーバーの拒否は固定の結果コードを日本語で、確認できない旨を表示');
   check(await stateOf(admin, '#mail-candidate') === 'draft' && !(await enabled(admin, '#mail-activate')), '失敗した候補は「未確認」のままで切り替えられない');
   check((await text(admin, '#mail-test-send')).startsWith('確認メールを再送') && await enabled(admin, '#mail-test-send'), '失敗した候補は「確認メールを再送」で送り直せる');
   const sends = apiPosts('test-send').length;
   await resendMail(admin);
   check(apiPosts('test-send').length === sends + 1 && await stateOf(admin, '#mail-test-result') === 'error', '再送の失敗も成功にしない');
   await saveFailing(admin, { host: 'smtp-private.example.test', port: 587, security: 'starttls', username: '', password: '' }, '許可されないアドレス');
   check(await stateOf(admin, '#mail-test-result') === 'error' && (await text(admin, '#mail-test-result')).includes('許可されないアドレス') && (await lastMail('c')).count === 0, '内部ネットワークのアドレスは接続を許可せず、固定の結果コードで失敗を表示（偽SMTPへは届かない）');
   const raw = bodies.join('\n');
   check(!raw.includes('10.0.0.5') && !raw.includes('fake.invalid') && !raw.includes('no such user'), 'テスト送信の応答にSMTPの応答本文・解決したIPを含まない');
  }

  // ---- 11. 結果不明の再送：同じ operationId・同じ本文で送り直し、続きの操作まで進む。二重には反映しない ----
  {
   const abortOnce = async action => { let aborted = 0; await admin.page.route('**/api/admin/mail-settings/' + action, route => aborted++ === 0 ? route.abort('failed') : route.continue()); };
   const unrouteAll = action => admin.page.unroute('**/api/admin/mail-settings/' + action);
   // 候補保存の通信断 → 再送で保存し、続けて確認メールを1回送る。
   await abortOnce('draft');
   let sends = apiPosts('test-send').length, mails = (await lastMail('a')).count;
   await saveFailing(admin, { host: 'smtp-a.example.test', port: 587, security: 'starttls', username: USER, password: PASSWORD }, '結果を確認できませんでした');
   check(apiPosts('test-send').length === sends && await admin.page.locator('#mail-retry').isVisible(), '保存の結果が不明なら確認メールを送らず、「同じ操作をもう一度送る」を出す');
   const firstDraft = JSON.parse(apiPosts('draft').at(-1).body), reauths = apiPosts('reauth-options').length;
   await admin.page.click('#mail-retry');
   await waitStatus(admin, 'ok', '確認メールを送りました');
   await unrouteAll('draft');
   check(JSON.stringify(JSON.parse(apiPosts('draft').at(-1).body)) === JSON.stringify(firstDraft) && apiPosts('reauth-options').length === reauths, '保存の再送は同じ本文（同じoperationId）で、再認証を重ねない');
   check(apiPosts('test-send').length === sends + 1 && (await waitMail('a', mails + 1)).count === mails + 1, '再送の後に確認メールを1回だけ送る');
   // 確認メール送信の通信断 → 再送は同じ operationId。
   await abortOnce('test-send');
   mails = (await lastMail('a')).count;
   await admin.page.click('#mail-test-send');
   await waitStatus(admin, 'error', '結果を確認できませんでした');
   check(await admin.page.locator('#mail-retry').isVisible(), '通信失敗は成功にせず、「同じ操作をもう一度送る」を出す');
   const first = JSON.parse(apiPosts('test-send').at(-1).body);
   await admin.page.click('#mail-retry');
   await waitStatus(admin, 'ok', '確認メールを送りました');
   await unrouteAll('test-send');
   const second = JSON.parse(apiPosts('test-send').at(-1).body);
   check(first.operationId === second.operationId && first.revisionId === second.revisionId && await stateOf(admin, '#mail-test-result') === 'sent', '再送は同じoperationId・同じ本文で、結果を表示');
   const mail = await waitMail('a', mails + 1);
   check(mail.count === mails + 1, '偽SMTPへのメールは1通だけ');
   // 確認の通信断 → 再送の後に有効化へ続く。
   secrets.push(new URL(mail.link).hash.split('verify=')[1]);
   await verifyViaLink(admin, mail.link);
   await abortOnce('verify');
   await admin.page.click('#mail-verify');
   await waitStatus(admin, 'error', '結果を確認できませんでした');
   const firstVerify = apiPosts('verify').at(-1).body, activations = apiPosts('activate').length;
   await admin.page.click('#mail-retry');
   await waitStatus(admin, 'ok', '設定を切り替えました');
   await unrouteAll('verify');
   check(apiPosts('verify').at(-1).body === firstVerify && apiPosts('activate').length === activations + 1 && await stateOf(admin, '#mail-candidate') === 'none', '確認の再送は同じ本文で、続けて有効化する');
  }

  // ---- 11b. 確認の後で続きが止まる場合：受信は確認済みと示し、自動では有効にせず、後から有効にできる ----
  {
   // CSRFトークンの取得はIP別に1分60回まで（製品の上限）。この節は通信が多いので、候補ごとに合成の接続元を分ける。
   let source = 0;
   const candidate = async name => {
    await admin.context.setExtraHTTPHeaders({ 'X-Forwarded-For': `203.0.119.${++source}` });
    await open(admin);
    const count = (await lastMail('a')).count;
    await saveAndSend(admin, { host: 'smtp-a.example.test', port: 587, security: 'starttls', username: USER, password: PASSWORD, fromDisplayName: name });
    const mail = await waitMail('a', count + 1);
    secrets.push(new URL(mail.link).hash.split('verify=')[1]);
    await verifyViaLink(admin, mail.link);
   };
   const confirmed = async label => check(await stateOf(admin, '#mail-candidate') === 'verified' && await enabled(admin, '#mail-activate'), label);
   const activateLater = async label => {
    await admin.page.click('#mail-activate');
    await waitStatus(admin, 'ok', '設定を切り替えました');
    check(await stateOf(admin, '#mail-candidate') === 'none', label);
   };

   // サーバーは確認を処理したが応答が失われた → 再送は一回限りのトークンで400 → 状態を読み直して確認済みと示す。
   await candidate('SEM 応答消失');
   let lost = 0;
   await admin.page.route('**/api/admin/mail-settings/verify', async route => {
    if (lost++ > 0) return route.continue();
    await route.fetch();
    return route.abort('failed');
   });
   await admin.page.click('#mail-verify');
   await waitStatus(admin, 'error', '結果を確認できませんでした');
   const activations = apiPosts('activate').length, reauths = apiPosts('reauth-options').length;
   await admin.page.click('#mail-retry');
   await waitStatus(admin, 'error', '受信は確認済みです');
   await admin.page.unroute('**/api/admin/mail-settings/verify');
   await confirmed('確認の応答が失われても、再送の400の後に状態を読み直して「確認済み」を表示し、有効にできる');
   check(apiPosts('activate').length === activations && apiPosts('reauth-options').length === reauths && !(await text(admin, '#mail-status')).includes('テスト送信からやり直'), '自動では有効化せず、やり直しを求めない');
   await activateLater('「この候補を有効にする」で切り替えられる');

   // 再認証の失敗（取消以外）：options の500と通信断。
   for (const [name, label, handler, reason] of [
    ['SEM 再認証500', 'reauth-optionsの500', route => route.fulfill({ status: 500, contentType: 'application/json', body: '{}' }), '時間をおいて'],
    ['SEM 再認証断', 'reauth-optionsの通信断', route => route.abort('failed'), '通信できませんでした']
   ]) {
    await candidate(name);
    await admin.page.route('**/api/admin/mail-settings/reauth-options', handler);
    const before = apiPosts('activate').length;
    await admin.page.click('#mail-verify');
    await waitStatus(admin, 'error', '受信は確認済みです');
    await admin.page.unroute('**/api/admin/mail-settings/reauth-options');
    check((await text(admin, '#mail-status')).includes(reason) && (await text(admin, '#mail-status')).includes('この候補を有効にする'), `${label}でも、確認済みで後から有効にできることと理由を表示`);
    await confirmed(`${label}の後も候補は「確認済み」のまま`);
    check(apiPosts('activate').length === before, `${label}では有効化を送らない`);
    await activateLater(`${label}の後、後から有効にできる`);
   }

   // 確認は成功したが、状態の読み直しに失敗。
   await candidate('SEM 読み直し失敗');
   await admin.page.route('**/api/admin/mail-settings/state', route => route.abort('failed'));
   const before = apiPosts('activate').length;
   await admin.page.click('#mail-verify');
   await waitStatus(admin, 'error', '受信は確認済みですが、最新の状態を読み込めませんでした');
   check(apiPosts('activate').length === before, '状態を読み直せなければ有効化を送らない');
   await admin.page.unroute('**/api/admin/mail-settings/state');
   await admin.page.click('#mail-reload');
   await waitStatus(admin, 'ok', '最新の状態を表示しました');
   await confirmed('更新すると候補は「確認済み」');
   await activateLater('更新の後、後から有効にできる');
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
    check((await text(s, '#mail-settings .notice')).includes('保存すると') && (await text(s, '#mail-settings .notice')).includes('受信を確認すると、設定が切り替わります') && !(await text(s, '#mail-settings .notice')).includes('パスキー'), '初期設定の説明も新しい流れ（パスキー確認は書かない）');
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
    check(await text(s, '#mail-save') === '保存して確認メールを送る', '初期設定の保存ボタンにパスキー確認の表記が無い');
    await s.page.click('#mail-save');
    await waitStatus(s, 'ok', '確認メールを送りました');
    const drafts = setupPosts().filter(x => x.path === '/api/admin/mail-settings/draft');
    check(drafts.length === 1 && !JSON.parse(drafts[0].body).hasOwnProperty('credential'), '初期設定の候補保存は再認証なし（本文に credential が無い）で1回だけ送る');
    check(setupPosts().filter(x => x.path === '/api/admin/mail-settings/test-send').length === 1, '保存に続けて確認メールを1回送る');

    let mail = null;
    for (let n = 0; n < 60 && !(mail && mail.link); n++) { mail = await last2(); if (!mail.link) await sleep(100); }
    check(mail.count === 1 && mail.to === BOOT && mail.link.startsWith(origin2 + '/#/account/setup?revision='), 'テストメールは初期設定中のアカウントの宛先へ届き、リンクは初期設定の画面へ戻る');
    const verifyToken = new URL(mail.link.replace('#/account/setup?', '?')).searchParams.get('verify');
    secrets.push(verifyToken);
    await s.page.goto(mail.link);
    await s.page.waitForSelector('#setup-mail #mail-verify-box');
    check(await s.page.evaluate(() => location.hash) === '#/account/setup' && !(await whole(s)).includes(verifyToken), '確認リンクのトークンはURL・DOMから消える');
    check(await text(s, '#mail-verify') === '受信を確認して有効にする', '初期設定の確認ボタンにパスキー確認の表記が無い');
    const from = setupPosts().length;
    await s.page.click('#mail-verify');
    await s.page.waitForSelector('#setup-passkey');
    check(setupPosts().slice(from).filter(x => x.path.startsWith('/api/admin/mail-settings/')).map(x => x.path.split('/').at(-1)).join() === 'verify,activate' && setupPosts().filter(x => x.path === '/api/admin/mail-settings/reauth-options').length === reauthBefore, '確認ボタン1回で verify→activate（再認証なし）');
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
