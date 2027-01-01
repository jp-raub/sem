'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// メールアドレス変更（WP04 PR②）の実ブラウザー検査。SEM_FOCUSED_ACCOUNT_EMAIL=1 で product-authentication-browser.cjs から呼ぶ。
// 合成認証ホスト（SEM_ACCOUNT_EMAIL_FIXTURE=1。合成利用者・記録用メール送信器・製品UI配布物の静的配信）を別portで起動し、
// Chromiumの仮想認証器（CDP WebAuthn）で実際のassertionをIdentityに検証させる。実SMTP・実メール・実鍵は使わない。
// 「同じログインの別端末」は同じcontextの別page、「別のログイン」は別context（鍵は仮想認証器へ複製）で表す。
// 確認できること／できないことは docs/ui/ACCOUNT-EMAIL-CONNECTION.ja.md に記す。
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), https = require('node:https'), http = require('node:http');

const PORT = (18792+PO);
const origin = `https://localhost:${PORT}`;
const email = key => `ae-${key}@example.invalid`;
const newEmail = key => `ae-${key}-new@example.invalid`;
const HOLDER = 'ae-holder@example.invalid';
const sleep = ms => new Promise(r => setTimeout(r, ms));

function getText(url) {
 return new Promise((resolve, reject) => {
  const lib = url.startsWith('https:') ? https : http;
  lib.get(url, { rejectUnauthorized: false, timeout: 3000 }, r => { let body = ''; r.setEncoding('utf8'); r.on('data', d => body += d); r.on('end', () => resolve({ status: r.statusCode, headers: r.headers, body })); }).on('error', reject);
 });
}
function postStatus(url) {
 return new Promise((resolve, reject) => {
  const lib = url.startsWith('https:') ? https : http;
  const q = lib.request(url, { method: 'POST', rejectUnauthorized: false, headers: { 'Content-Length': 0 } }, r => { r.resume(); r.on('end', () => resolve(r.statusCode)); });
  q.on('error', reject); q.end();
 });
}

module.exports = async function ({ browser, reference, base, check, appearanceReady, start, stop, ready, fixtureDll, webDll, productPage }) {
 console.log('メールアドレス変更: 合成認証ホスト（仮想認証器）');
 const report = check; check = (value, label) => { if (process.env.SEM_ACCOUNT_EMAIL_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };
 const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sem-account-email-')), state = path.join(root, 'state');
 const fixture = start(fixtureDll, {
  SEM_AUTH_FIXTURE_DIRECTORY: state, SEM_AUTH_FIXTURE_PORT: String(PORT), SEM_AUTH_FIXTURE_RESUME: '0', SEM_AUTH_FIXTURE_TRUST_LOOPBACK: '1',
  SEM_ACCOUNT_EMAIL_FIXTURE: '1', SEM_JOIN_FIXTURE_UI: path.dirname(webDll)
 });
 const clients = [], tokens = [], requestUrls = [];
 let nextClient = 1;
 try {
  await ready(origin, fixture);

  // ---- 補助 ----
  const fixtureJson = async p => JSON.parse((await getText(origin + p)).body);
  const mailTo = async (to, contains) => fixtureJson(`/fixture/email-change-mail?to=${encodeURIComponent(to)}${contains ? '&contains=' + encodeURIComponent(contains) : ''}`);
  const dbState = async user => fixtureJson(`/fixture/email-change-state?user=ae-${user}`);
  async function waitLink(to, previous = null) {
   for (let n = 0; n < 50; n++) { const m = await mailTo(to); if (m.link && m.link !== previous) { tokens.push(new URL(m.link).hash.split('change=')[1]); return m.link; } await sleep(100); }
   throw Error('確認リンクの記録が増えません');
  }
  async function device(c, { uv = true, capable = uv } = {}) {
   const page = await c.context.newPage();
   page.setDefaultTimeout(10000);
   page.on('console', m => c.logs.push(m.text()));
   page.on('pageerror', e => c.errors.push(e.message));
   page.on('request', r => requestUrls.push(r.url()));
   const cdp = await c.context.newCDPSession(page);
   await cdp.send('WebAuthn.enable');
   const authenticator = (await cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: capable, isUserVerified: uv, automaticPresenceSimulation: true } })).authenticatorId;
   return { page, cdp, authenticator };
  }
  async function client({ uv = true } = {}) {
   const id = nextClient++;
   const context = await browser.newContext({ ignoreHTTPSErrors: true, extraHTTPHeaders: { 'X-Forwarded-For': `203.0.115.${id}` } });
   const external = [];
   await context.route('**/*', route => { const u = new URL(route.request().url()); if (u.hostname !== 'localhost') { external.push(u.hostname); return route.abort(); } return route.continue(); });
   const c = { id, context, logs: [], errors: [], external };
   Object.assign(c, await device(c, { uv }));
   clients.push(c);
   return c;
  }
  const credentials = async d => (await d.cdp.send('WebAuthn.getCredentials', { authenticatorId: d.authenticator })).credentials.length;
  const setUv = (d, value) => d.cdp.send('WebAuthn.setUserVerified', { authenticatorId: d.authenticator, isUserVerified: value });
  // 同じ利用者の別端末（同期された鍵）を表すため、鍵を別の仮想認証器へ複製する。
  async function cloneKey(from, to) {
   const { credentials: list } = await from.cdp.send('WebAuthn.getCredentials', { authenticatorId: from.authenticator });
   for (const credential of list) await to.cdp.send('WebAuthn.addCredential', { authenticatorId: to.authenticator, credential });
  }
  async function seedKey(d, user) {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   const status = await d.page.evaluate(async user => {
    const token = (await (await fetch('/api/auth/csrf')).json()).token, headers = { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token };
    const options = await (await fetch(`/fixture/account-passkey/create-options?user=ae-${user}`, { method: 'POST', headers, body: '{}' })).json();
    const credential = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options) });
    return (await fetch(`/fixture/account-passkey/create?user=ae-${user}`, { method: 'POST', headers, body: JSON.stringify(credential.toJSON()) })).status;
   }, user);
   assert.equal(status, 200, '最初の鍵の保存');
  }
  async function signedIn(page) {
   try { await page.waitForSelector('#signed-in-person', { timeout: 15000 }); }
   catch (e) {
    const s = await page.evaluate(() => ({ url: location.origin + location.hash.slice(0, 40), emailLen: document.querySelector('#login-form input[name=email]')?.value.length ?? null, btnDisabled: document.querySelector('#login-form button.primary')?.disabled ?? null, busy: document.querySelector('#login-form')?.getAttribute('aria-busy') ?? null, auth: (document.querySelector('#auth-status')?.textContent || '').slice(0, 80), hint: (() => { try { return localStorage.getItem('sem.passkey-hint'); } catch { return 'n/a'; } })() })).catch(x => ({ error: String(x.message).slice(0, 80) }));
    throw Error(`ログイン後の画面に到達しません: ${(await page.locator('#app').innerText()).slice(0, 300)} 状態=${JSON.stringify(s)}`);
   }
  }
  async function loginAs(d, address) {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   await d.page.fill('input[name=email]', address);
   await d.page.click('#login-form button.primary');
   await signedIn(d.page);
  }
  const login = (d, user) => loginAs(d, email(user));
  async function prepared(c, user) { await seedKey(c, user); await login(c, user); }
  async function openEmail(d) {
   await d.page.goto(origin + '/#/account/email');
   await d.page.reload(); // 同じURLでも作り直し、残っているフローの画面を持ち越さない
   await d.page.waitForSelector('#new-email');
  }
  const api = (page, action, body) => page.evaluate(async ([action, body]) => {
   const token = (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
   const r = await fetch('/api/account/email/' + action, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
   let json = null; try { json = await r.json(); } catch { /* 本文なし */ }
   return { status: r.status, json };
  }, [action, body]);
  const passkeyApi = (page, action, body) => page.evaluate(async ([action, body]) => {
   const token = (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
   const r = await fetch('/api/account/passkeys/' + action, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
   let json = null; try { json = await r.json(); } catch { /* 本文なし */ }
   return { status: r.status, json };
  }, [action, body]);
  const stateApi = page => page.evaluate(async () => { const r = await fetch('/api/account/email/state', { cache: 'no-store' }); return { status: r.status, json: r.ok ? await r.json() : null }; });
  const assertionFor = (page, options) => page.evaluate(async o => JSON.stringify((await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(o) })).toJSON()), options);
  const statusText = page => page.locator('#account-flow-status').textContent();
  const waitStatus = async (page, includes) => {
   try { await page.waitForFunction(t => (document.querySelector('#account-flow-status')?.textContent || '').includes(t), includes); }
   catch { throw Error(`状態表示に「${includes}」が出ません: 実際=「${await page.locator('#account-flow-status').textContent().catch(() => '(なし)')}」`); }
  };
  const waitDialog = async (page, includes) => {
   try { await page.waitForFunction(t => (document.querySelector('#account-dialog-status')?.textContent || '').includes(t), includes); }
   catch { throw Error(`確認ダイアログの状態表示に「${includes}」が出ません: 実際=「${await page.locator('#dialog-body').textContent().catch(() => '(なし)')}」`); }
  };
  // 確認待ち画面（#email-resend）を待つ。出ないときは、ダイアログ・状態表示の文言を失敗理由として残す。
  const waitResend = async page => {
   try { await page.waitForSelector('#email-resend', { timeout: 20000 }); }
   catch (e) {
    const dlg = await page.locator('#account-dialog-status').textContent().catch(() => '(なし)');
    const flow = await page.locator('#account-flow-status').textContent().catch(() => '(なし)');
    throw Error(`確認待ち画面が出ません: ダイアログ状態=「${dlg}」 フロー状態=「${flow}」 元=${String(e.message).split('\n')[0]}`);
   }
  };
  const storageClean = page => page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1'));
  const noSent = text => !/送信しました|送信済み|届きました/.test(text);
  async function openDialog(d, address) {
   await d.page.fill('#new-email', address);
   await d.page.click('#email-preview');
   await d.page.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'メール変更の再認証');
  }
  // 入口：新しいアドレスを入れ→確認ダイアログ→再認証→確認メール待ち。記録メールのリンク（新アドレス宛）を返す。
  async function startChange(d, address, previousLink = null) {
   await openEmail(d);
   await openDialog(d, address);
   await d.page.click('#modal-submit');
   await waitResend(d.page);
   return waitLink(address, previousLink);
  }
  // リンクを開き、ボタンでconfirm。確定すると全セッションが失効してログイン画面になる。
  async function openLink(d, link) {
   await d.page.goto(link);
   await d.page.waitForSelector('#email-confirm');
  }
  async function confirmAndLogout(d) {
   await d.page.click('#email-confirm');
   await d.page.waitForSelector('#login-form');
   await d.page.waitForFunction(() => (document.querySelector('#auth-status')?.textContent || '').includes('新しいアドレスでログインし直してください'));
  }
  const loginFails = async (d, address) => {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   await require('./webauthn-no-match.cjs')(d); // 一致する鍵が無いgetは利用者が閉じた場合と同じNotAllowedErrorで終わらせる（保留に依存しない）
   await d.page.fill('input[name=email]', address);
   await d.page.click('#login-form button.primary');
   await d.page.waitForFunction(() => { const s = document.querySelector('#auth-status'); return s && !s.hidden && s.textContent.length > 0; });
   return await d.page.locator('#signed-in-person').count() === 0;
  };

  // ---- mockとの比較 ----
  const mockAccount = async (me, key, stage) => {
   await reference.reload(); await reference.waitForFunction(() => typeof render === 'function' && typeof db === 'object');
   await reference.evaluate(a => { db.users = [{ Id: a.id, DisplayName: a.displayName, Email: a.email, IsAdmin: false, Profile: {} }]; current = a.id; db.SiteTheme = {}; db.MockSecurity ??= {}; db.MockSecurity[a.id] = { Recovery: false, Keys: [{ Id: 'key1', Name: '最初の鍵', CreatedAt: '2030-11-14T03:00:00Z' }] }; location.hash = '#/account/manage'; render(); }, { ...me, email: email(key) });
   await reference.waitForSelector('#add-passkey');
   await reference.click('#add-passkey'); await reference.waitForSelector('.flow-steps');
   for (let i = 0; i < stage; i++) { await reference.click('#flow-next'); await reference.waitForFunction(n => document.querySelectorAll('.flow-steps li')[n]?.classList.contains('active'), i + 1); }
  };
  const mockEmail = async (me, key) => {
   await reference.reload(); await reference.waitForFunction(() => typeof render === 'function' && typeof db === 'object');
   await reference.evaluate(a => { db.users = [{ Id: a.id, DisplayName: a.displayName, Email: a.email, IsAdmin: false, Profile: {} }]; current = a.id; db.SiteTheme = {}; db.MockSecurity ??= {}; db.MockSecurity[a.id] = { Recovery: false, Keys: [{ Id: 'key1', Name: '最初の鍵', CreatedAt: '2030-11-14T03:00:00Z' }] }; location.hash = '#/account/email'; render(); }, { ...me, email: email(key) });
   await reference.waitForSelector('#new-email');
  };
  const styles = (p, selectors, noWidth) => p.evaluate(([selectors, noWidth]) => selectors.map(s => { const e = document.querySelector(s); if (!e) return null; const c = getComputedStyle(e); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.borderRadius, c.backgroundColor, c.color, c.display, noWidth.includes(s) ? '' : Math.round(e.getBoundingClientRect().width)]; }), [selectors, noWidth || []]);
  async function compare(p, label, selectors, noWidth) {
   for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
    for (const q of [reference, p]) await q.setViewportSize({ width, height: 900 });
    await appearanceReady(reference, scheme); await appearanceReady(p, scheme); await p.waitForTimeout(30);
    const mock = await styles(reference, selectors, noWidth), actual = await styles(p, selectors, noWidth);
    if (JSON.stringify(mock) !== JSON.stringify(actual)) console.error(`差分 ${label}（${width}px／${scheme}）\n mock=${JSON.stringify(mock)}\n 製品=${JSON.stringify(actual)}`);
    check(JSON.stringify(mock) === JSON.stringify(actual), `${label}が固定mockと同じ寸法・字体・配色（${width}px／${scheme}）`);
    check(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${label}の横はみ出しなし（${width}px／${scheme}）`);
   }
  }
  // 段階名の文言はメール変更用（mockはパスキー追加の段階名）。有効な段階の幅は文言に依存するため寸法比較から除く。
  const NOWIDTH = ['.flow-steps li.active'];
  const common = ['.preview-page', '#app .panel', '#app h1', '.flow-steps', '.flow-steps li.active'];

  // ---- 0. 配布の許可リスト・demoでは有効にならない ----
  {
   const product = await getText(base + '/'), mine = await getText(origin + '/'), asset = await getText(base + '/assets/account-view.js');
   const sources = html => [...html.matchAll(/<script src="([^"]+)">/g)].map(m => m[1]);
   check(asset.status === 200 && asset.headers['content-type'].startsWith('text/javascript') && asset.body.includes('/api/account/email') && /SemAccountView/.test(asset.body), '製品ホストは接続したaccount-view.jsを許可リスト経由で配布');
   check(sources(product.body).join() === sources(mine.body).join() && sources(mine.body).at(-1) === '/assets/authentication.js', '合成ホストのscript一覧が製品ホストの出力と一致（新しいJSファイルを増やさない）');
   check((await getText(base + '/api/account/email/state')).status === 401, '製品ホスト（実認証）のメール変更の状態は未ログインで401');
   const demoOrigin = new URL(reference.url()).origin;
   check((await getText(demoOrigin + '/assets/account-view.js')).status === 404 && (await getText(demoOrigin + '/assets/authentication.js')).status === 404, 'demo配置では製品UIのJS（account-view.js等）を配らない');
   check((await getText(demoOrigin + '/api/account/email/state')).status === 404 && await postStatus(demoOrigin + '/api/account/email/begin') === 404 && await postStatus(demoOrigin + '/api/account/email/confirm') === 404, 'demo配置ではメール変更APIが有効にならない');
  }

  // ---- 1. 製品ホスト（SMTP未設定）：503は「未設定」と表示し、認証器を要求しない ----
  if (productPage) {
   const p = productPage;
   let begins = 0, gets = 0;
   const watch = r => { if (new URL(r.url()).pathname === '/api/account/email/begin' && r.method() === 'POST') begins++; };
   p.on('request', watch);
   await p.addInitScript(() => { const orig = navigator.credentials.get.bind(navigator.credentials); navigator.credentials.get = (...a) => { console.log('SEM_ACCOUNT_EMAIL_GET'); return orig(...a); }; });
   const countGet = m => { if (m.text() === 'SEM_ACCOUNT_EMAIL_GET') gets++; };
   p.on('console', countGet);
   await p.goto(base + '/#/account/email');
   await p.waitForSelector('#new-email');
   await p.reload(); await p.waitForSelector('#new-email');
   await p.fill('#new-email', 'ae-product-new@example.invalid');
   await p.click('#email-preview');
   await p.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'メール変更の再認証');
   check(begins === 0 && gets === 0, '確認ダイアログを開いただけではAPI・認証器を呼ばない');
   await p.click('#modal-submit');
   await waitDialog(p, 'メール送信が未設定');
   check(begins === 1 && gets === 0 && await p.locator('#modal-submit').isEnabled(), '製品ホスト（SMTP未設定）の503はメール未設定と表示し、認証器を要求しない（再試行は可能）');
   await p.click('#cancel'); await p.waitForFunction(() => !document.querySelector('#dialog').open);
   check(await p.locator('#email-flow-message,#email-resend').count() === 0 && await p.locator('#new-email').inputValue() === 'ae-product-new@example.invalid', '503では次の段階へ進めず、入力は残る');
   p.off('request', watch); p.off('console', countGet);
   await p.goto(base + '/#/');
   await p.waitForSelector('#signed-in-person');
  }

  // ---- 1b. ログイン画面で入力中にウィンドウが再フォーカスされても入力は消えない（CIの散発失敗：fill直後のfocusでセッション確認が走り、空欄のclickが送信されなかった） ----
  {
   const a = await client();
   await a.page.goto(origin + '/#/login');
   await a.page.waitForSelector('#login-form');
   await a.page.fill('input[name=email]', email('focus'));
   await a.page.evaluate(() => window.dispatchEvent(new Event('focus')));
   await a.page.waitForTimeout(300);
   check(await a.page.locator('input[name=email]').inputValue() === email('focus') && await a.page.locator('#login-form button.primary').isEnabled(), 'ログイン画面で入力後にウィンドウが再フォーカスされても、入力は消えず画面は作り直されない');
   await a.page.fill('input[name=email]', '');
   await a.page.evaluate(() => window.dispatchEvent(new Event('focus')));
   await a.page.waitForSelector('#login-form');
   check(await a.page.locator('input[name=email]').count() === 1, '入力が空のログイン画面は、再フォーカスで従来どおりセッションを取り直せる');
  }

  // ---- 2. 正常系：入力→再認証→確認メール（新アドレス）→リンク→ボタンでconfirm→全セッション失効→新アドレスでログイン ----
  const mainNew = newEmail('main');
  let mainLink;
  {
   const a = await client();
   await prepared(a, 'main');
   const me = await a.page.evaluate(async () => (await (await fetch('/api/auth/session', { cache: 'no-store' })).json()));
   const before = await dbState('main');
   check(before.id === 'ae-main' && before.email === email('main') && before.passkeys === 1 && before.operations.length === 0, '開始前：旧アドレス・鍵1本・手続きなし');
   await openEmail(a);
   const scope = await a.page.locator('#account-scope').textContent();
   check(scope === 'メールアドレスの変更には、パスキーでの本人確認と、新しいアドレスに届くメールの確認が必要です。' && !scope.includes('確定操作はまだ接続していません') && await a.page.locator('#email-preview').isEnabled(), '画面の説明は短く、利用者に要ること（パスキーでの本人確認と新アドレスのメール確認）だけを示し、入口を押せる');
   // ⑩ 入口ページとmock
   await mockEmail(me, 'main');
   await compare(a.page, 'メール変更の入口', ['.preview-page', '#app .panel', '#app h1', 'label[data-field-extra]', '#new-email', '#email-preview'], ['#email-preview']);
   await a.page.setViewportSize({ width: 1440, height: 900 });

   // 入力・不正入力・確認ダイアログの開閉ではAPI・認証器を呼ばない。確定ボタンを押したときだけ呼ぶ。
   const posts = [];
   const watch = r => { if (r.method() === 'POST' && new URL(r.url()).pathname.startsWith('/api/account/email/')) posts.push(new URL(r.url()).pathname); };
   a.page.on('request', watch);
   await a.page.evaluate(() => { const orig = navigator.credentials.get.bind(navigator.credentials); window.__gets = 0; navigator.credentials.get = (...x) => { window.__gets++; return orig(...x); }; });
   for (const value of ['', 'invalid-address', email('main'), email('main').toUpperCase()]) {
    await a.page.fill('#new-email', value);
    await a.page.click('#email-preview');
    check(!await a.page.locator('#dialog').evaluate(d => d.open), `空・不正・現在と同じアドレスでは確認へ進まない（${value ? '入力あり' : '空'}）`);
   }
   await a.page.fill('#new-email', mainNew);
   for (const close of ['#cancel', '#dialog-close', 'background', 'escape']) {
    await a.page.click('#email-preview');
    await a.page.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'メール変更の再認証');
    if (close === 'background') await a.page.mouse.click(2, 2); else if (close === 'escape') await a.page.keyboard.press('Escape'); else await a.page.click(close);
    await a.page.waitForFunction(() => !document.querySelector('#dialog').open);
    check(await a.page.locator('#new-email').inputValue() === mainNew, `確認の閉鎖で入力を保持し、自動確定しない（${close}）`);
   }
   check(posts.length === 0 && await a.page.evaluate(() => window.__gets) === 0, '入力・不正入力・確認の開閉・取消ではPOST 0件・認証器要求0');
   await a.page.click('#email-preview');
   await a.page.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'メール変更の再認証');
   const dialogText = await a.page.locator('#dialog-body').textContent();
   check(dialogText.includes(mainNew) && noSent(dialogText) && !dialogText.includes('未接続') && await a.page.locator('#modal-submit').isEnabled(), '確認ダイアログは新アドレスを文字表示し、実際に押せる（未接続・送信済みと示さない）');
   check(await a.page.locator('#modal-submit').textContent() === 'パスキーで本人確認', '確定ボタンは本人確認の操作を示す');
   // 確定ボタン：begin → 仮想認証器の実assertion → reauth
   await a.page.click('#modal-submit');
   await waitResend(a.page);
   check(posts.join() === '/api/account/email/begin,/api/account/email/reauth' && await a.page.evaluate(() => window.__gets) === 1 && !await a.page.locator('#dialog').evaluate(d => d.open), '確定ボタンを押したときだけ begin→認証器→reauth を呼ぶ');
   a.page.off('request', watch);
   mainLink = await waitLink(mainNew);
   check(new URL(mainLink).origin === origin && new URL(mainLink).hash.startsWith('#/account/email?change='), '再認証後に記録メールのリンク（公開Origin＋#/account/email?change=）');
   const waiting = await a.page.locator('#app').innerText();
   check(noSent(waiting) && waiting.includes('メールの到達はこの画面では確認できません') && waiting.includes('再送しても期限は延びません') && waiting.includes('リンクを開いただけでは確定しません') && waiting.includes(mainNew), '待機画面は送信成功を断定せず、到達が確認できない・再送で期限が延びない旨と変更先を表示');
   check(await a.page.locator('.flow-steps .active').textContent() === '新アドレス確認' && (await mailTo(email('main'))).count === 0, '確認待ち（新アドレス確認）。旧アドレスへはまだ通知しない');
   const mid = await dbState('main');
   check(mid.email === email('main') && mid.operations.length === 1 && mid.operations[0].reauthenticated && mid.operations[0].hasToken && mid.operations[0].status === 'Pending', '再認証済み・確認待ち。アドレスはまだ変わらない');
   // ⑩ 確認待ちページとmock
   await mockAccount(me, 'main', 1);
   await compare(a.page, 'メール変更の確認待ち', common, NOWIDTH);
   await a.page.setViewportSize({ width: 1440, height: 900 });
   // フロー中は定期読取（7.5秒）で画面を作り直さない
   await a.page.evaluate(() => { document.querySelector('#email-resend').dataset.marker = 'kept'; });
   await a.page.waitForTimeout(8500);
   check(await a.page.locator('#email-resend[data-marker=kept]').count() === 1, 'メール変更フロー中は定期読取で画面を作り直さない');

   // 同じログインの別端末：リンクを開く。ここでは消費せず、URLからトークンを消す。ボタン操作でだけconfirm。
   const b = await device(a);
   await b.page.goto(mainLink);
   await b.page.waitForSelector('#email-confirm');
   const token = tokens.at(-1);
   check(b.page.url() === origin + '/#/account/email' && !b.page.url().includes(token), 'リンクを開くとURLからトークンが消える（history.replaceState）');
   check(await b.page.evaluate(t => !document.documentElement.outerHTML.includes(t) && !location.href.includes(t) && !document.referrer.includes(t), token), 'DOM・URL・referrerにトークンを残さない');
   const opened = await dbState('main');
   check(opened.email === email('main') && opened.operations[0].status === 'Pending' && await b.page.locator('#email-confirm').isEnabled(), 'リンクを開いただけでは確定しない（ボタンを待つ）');
   const confirmText = await b.page.locator('#app').innerText();
   check(confirmText.includes('すべてのログインが失効') && confirmText.includes('新しいアドレスでログインし直してください'), '確定前に、全ログイン失効と新しいアドレスでのログインを案内する');
   await compare(b.page, 'メール変更の確認（リンクから）', common, NOWIDTH);
   await b.page.setViewportSize({ width: 1440, height: 900 });
   await b.page.reload();
   await b.page.waitForSelector('#new-email');
   check(await b.page.locator('#email-confirm').count() === 0, '再読込ではトークンを復元しない');
   await b.page.goto(mainLink);
   await b.page.waitForSelector('#email-confirm');
   check((await dbState('main')).email === email('main'), '読込だけではリンクを消費していない（もう一度開いて確定できる）');
   // 通信失敗ではトークンを失わず再試行できる
   await b.page.route('**/api/account/email/confirm', r => r.abort());
   await b.page.click('#email-confirm');
   await waitStatus(b.page, '通信できませんでした');
   check(await b.page.locator('#email-confirm').isEnabled(), '確定の通信失敗は区別して表示し、再試行できる');
   await b.page.unroute('**/api/account/email/confirm');
   // 確定（全セッション失効）
   await confirmAndLogout(b);
   check(await b.page.locator('#signed-in-person').count() === 0 && await b.page.locator('#email-confirm,#new-email').count() === 0, '確定後は全セッション失効としてログイン画面へ戻り、本人情報・フローを残さない');
   const after = await dbState('main');
   check(after.id === 'ae-main' && after.email === mainNew && after.userName === mainNew && after.emailConfirmed && after.passkeys === 1, '確定後：アドレスが新しくなり、内部ユーザーID・鍵は不変');
   check(after.operations.length === 1 && after.operations[0].status === 'Completed' && !after.operations[0].hasToken, '手続きは完了済み・トークンは消去');
   check((await b.page.evaluate(async () => (await fetch('/api/ui/account', { cache: 'no-store' })).status)) === 401 && (await a.page.evaluate(async () => (await fetch('/api/account/email/state', { cache: 'no-store' })).status)) === 401, '確定前に存在した別端末のセッションも失効している（401）');
   // 旧アドレスへの通知（新アドレスは書かない）・新アドレスの記録
   const oldMail = await mailTo(email('main'), mainNew);
   check(oldMail.subjects.filter(s => s === 'SEM メールアドレスが変更されました').length === 1 && oldMail.containing === 0 && oldMail.link === null, '旧アドレスへ通知が記録される（新アドレスもリンクも本文に書かない）');
   const newMail = await mailTo(mainNew);
   check(newMail.subjects.length === 1 && newMail.subjects[0] === 'SEM メールアドレス変更の確認', '新アドレスへは確認メールだけ（1通）');
   // 実暗号：新しいアドレスでログインできる（assertionの署名をIdentityが検証）・旧アドレスではログインできない
   // 鍵を持つ端末（a）でログインし直す（b は鍵を持たない別page）
   check(await loginFails(a, email('main')), '旧アドレスではログインできない');
   await loginAs(a, mainNew);
   check((await a.page.locator('#signed-in-person').textContent()).includes('合成 変更者 main'), '新しいアドレスでパスキーログインできる（内部ユーザーは同じ）');
   await a.page.goto(origin + '/#/account/manage');
   await a.page.waitForSelector('#account-email');
   check(await a.page.locator('#account-email').textContent() === mainNew, 'アカウント画面は新しいアドレスを表示');
   check(await a.page.evaluate(() => fetch('/api/account/email/state', { cache: 'no-store' }).then(r => r.json())).then(j => j.change === null), '完了後は進行中の手続きがない（state=null）');
   check(await storageClean(a.page) && await storageClean(b.page), 'localStorage／sessionStorageへメール変更の情報を保存しない');
  }

  // ---- 3. UV必須：UVなしの認証器では再認証を完了できない（サーバー側もUVなしを拒否） ----
  {
   const a = await client();
   await prepared(a, 'nouv');
   const target = newEmail('nouv');
   const before = (await mailTo(target)).count;
   await setUv(a, false);
   await openEmail(a);
   await openDialog(a, target);
   await a.page.click('#modal-submit');
   await waitDialog(a.page, '中断');
   check(await a.page.locator('#modal-submit').isEnabled() && (await dbState('nouv')).operations.every(o => !o.reauthenticated) && (await mailTo(target)).count === before, 'UVなしの認証器では再認証できず、確認メールも送らない（再試行は可能）');
   // optionsをUV不要へ書き換えてUVなしのassertionを作らせても、サーバーが拒否する
   await a.page.route('**/api/account/email/begin', async route => { const response = await route.fetch(); const json = await response.json(); json.options.userVerification = 'discouraged'; await route.fulfill({ response, json }); });
   let reauthStatus = null;
   a.page.on('response', r => { if (new URL(r.url()).pathname === '/api/account/email/reauth') reauthStatus = r.status(); });
   await a.page.click('#modal-submit');
   await waitDialog(a.page, '本人確認を完了できませんでした');
   check(reauthStatus === 400 && (await dbState('nouv')).operations.every(o => !o.reauthenticated && !o.hasToken) && (await mailTo(target)).count === before && (await dbState('nouv')).email === email('nouv'), 'UVなしのassertionはサーバーが拒否する（確認メールも送らない・アドレスも変わらない）');
   await a.page.unroute('**/api/account/email/begin');
   await a.page.keyboard.press('Escape');
   await a.page.waitForFunction(() => !document.querySelector('#dialog').open);
   check(await a.page.locator('#email-resend').count() === 0, 'UVなしでは確認待ちへ進めない');
  }

  // ---- 4. 再認証なし・他人のログインでは確認できない／未ログインでは入れない ----
  {
   const g = await client(), f = await client();
   await prepared(g, 'gate'); await prepared(f, 'free');
   await openEmail(g);
   const begun = await api(g.page, 'begin', { email: newEmail('gate') });
   const junk = 'A'.repeat(43);
   check(begun.status === 200 && typeof begun.json.id === 'string' && (await dbState('gate')).operations[0].reauthenticated === false, '開始しただけ（再認証なし）');
   const r1 = await api(g.page, 'confirm', { token: junk }), r2 = await api(g.page, 'resend', { id: begun.json.id });
   check(r1.status === 400 && r2.status === 400 && (await dbState('gate')).email === email('gate') && !(await dbState('gate')).operations[0].hasToken, '再認証なしでは確認も再送も通らない（確認用のトークン自体が無い）');
   // 本人（free）が確認待ちを作り、別人（gate）のログインではそのトークンを使えない
   const freeLink = await startChange(f, newEmail('free'));
   const freeToken = tokens.at(-1);
   const other = await api(g.page, 'confirm', { token: freeToken });
   check(other.status === 400 && (await dbState('free')).email === email('free') && (await dbState('gate')).email === email('gate'), '他人のログインでは確認トークンを使えない');
   await openLink(f, freeLink);
   check(await f.page.locator('#email-confirm').isEnabled() && (await dbState('free')).operations[0].status === 'Pending', '他人の試行で本人の確認リンクは失効しない（本人はボタンで確定できる）');
   // 未ログイン
   const anon = await browser.newContext({ ignoreHTTPSErrors: true });
   try {
    const p = await anon.newPage(); await p.goto(origin + '/#/login'); await p.waitForSelector('#login-form');
    check((await api(p, 'begin', { email: newEmail('anon') })).status === 401 && (await api(p, 'confirm', { token: junk })).status === 401 && (await stateApi(p)).status === 401, '未ログインではメール変更に入れない（401）');
   } finally { await anon.close(); }
  }

  // ---- 5. 確認リンクの二重使用・期限切れ・再認証の猶予切れ ----
  {
   const a = await client();
   await prepared(a, 'reuse');
   const target = newEmail('reuse');
   const link = await startChange(a, target);
   const b = await device(a);
   await openLink(b, link);
   await confirmAndLogout(b);
   await loginAs(a, target);
   await b.page.goto(link);
   await b.page.waitForSelector('#email-confirm');
   await b.page.click('#email-confirm');
   await b.page.waitForSelector('#email-restart');
   const t = await statusText(b.page);
   check(t.includes('使用済み') && t.includes('別のログイン') && (await dbState('reuse')).email === target, '確認リンクの二重使用は拒否され、「最初からやり直す」へ案内する（理由は区別しない1つの文言）');
   check(await b.page.locator('#email-confirm').count() === 0, '二重使用では確定へ進めない');
   await b.page.click('#email-restart');
   await b.page.waitForSelector('#new-email');
  }
  {
   const a = await client();
   await prepared(a, 'expire');
   const target = newEmail('expire');
   const link = await startChange(a, target);
   check(await postStatus(`${origin}/fixture/email-change-expire?user=ae-expire&what=link`) === 200, '合成：確認期限だけを過去へ');
   const b = await device(a);
   await openLink(b, link);
   await b.page.click('#email-confirm');
   await b.page.waitForSelector('#email-restart');
   check((await statusText(b.page)).includes('期限切れ') && (await dbState('expire')).email === email('expire') && await a.page.evaluate(async () => (await fetch('/api/account/email/state', { cache: 'no-store' }).then(r => r.json())).change) === null, '期限切れの確認リンクは拒否される（アドレスは変わらず、state=null）');
   // 再認証の猶予（challenge）が切れたら、assertionを作っても拒否される
   await openEmail(a);
   await sleep(1200); // 送信の最短間隔（検査用に1秒）を過ぎてから次の手続きを始める
   const begun = await api(a.page, 'begin', { email: newEmail('expire2') });
   check(begun.status === 200, '開始（API）');
   const proof = await assertionFor(a.page, begun.json.options);
   check(await postStatus(`${origin}/fixture/email-change-expire?user=ae-expire&what=challenge`) === 200, '合成：再認証の猶予だけを過去へ');
   const late = await api(a.page, 'reauth', { id: begun.json.id, credential: proof });
   check(late.status === 400 && (await mailTo(newEmail('expire2'))).count === 0, '再認証の猶予を過ぎるとassertionがあっても拒否され、確認メールも送らない');
  }

  // ---- 6. 再送：期限が延びない・古いリンクは無効 ----
  {
   const a = await client();
   await prepared(a, 'resend');
   const target = newEmail('resend');
   const first = await startChange(a, target);
   const st1 = (await stateApi(a.page)).json.change;
   check(st1.stage === 'email' && typeof st1.expiresAt === 'string', 'メール確認待ちの期限（expiresAt）');
   const expiresText = await a.page.locator('#email-expires').textContent();
   let previous = first;
   for (let n = 1; n <= 2; n++) {
    await sleep(1150);
    await a.page.click('#email-resend');
    previous = await waitLink(target, previous);
    await waitStatus(a.page, '再送を依頼しました');
   }
   const st2 = (await stateApi(a.page)).json.change;
   check(st2.expiresAt === st1.expiresAt && await a.page.locator('#email-expires').textContent() === expiresText, '再送しても全体期限（expiresAt）が延びない');
   check((await statusText(a.page)).includes('期限は延びません') && noSent(await statusText(a.page)), '再送の表示は期限が延びないこと・到達が確認できないことを示す');
   check((await mailTo(target)).subjects.filter(s => s === 'SEM メールアドレス変更の確認').length === 3, '最初の1通＋再送2回＝確認メール3通が記録される');
   // 429（再送の上限）は区別して表示する
   await a.page.route('**/api/account/email/resend', r => r.fulfill({ status: 429, contentType: 'application/json', body: '{"error":"x"}' }));
   await sleep(1150);
   await a.page.click('#email-resend');
   await waitStatus(a.page, '再送の回数または間隔の上限');
   check(await a.page.locator('#email-resend').isEnabled(), '再送の上限（429）を区別して表示し、再試行できる');
   await a.page.unroute('**/api/account/email/resend');
   const oldRejected = await api(a.page, 'confirm', { token: new URL(first).hash.split('change=')[1] });
   check(oldRejected.status === 400 && (await dbState('resend')).email === email('resend'), '再送で古いリンクは無効になる');
   const b = await device(a);
   await openLink(b, previous);
   await confirmAndLogout(b);
   check((await dbState('resend')).email === target, '最新のリンクだけで確定できる');
  }

  // ---- 7. 別のログインでリンクを開くと拒否される（確認は同じログインセッションに束縛） ----
  {
   const a = await client();
   await prepared(a, 'other');
   const target = newEmail('other');
   const link = await startChange(a, target);
   // 別のログイン（別context・同じ利用者の鍵を複製した別の端末）
   const c = await client();
   await cloneKey(a, c);
   check(await credentials(c) === 1, '別の端末へ同じ利用者の鍵を複製（同期パスキーを表す）');
   // 未ログインでリンクを開くとログイン画面（URLにはトークンが残る）。ログインするとアプリは先頭の画面へ移り、トークンはURLから消える
   await c.page.goto(link);
   await c.page.waitForSelector('#login-form');
   await c.page.fill('input[name=email]', email('other'));
   await c.page.click('#login-form button.primary');
   await signedIn(c.page);
   check(!c.page.url().includes(tokens.at(-1)) && (await dbState('other')).email === email('other') && await c.page.locator('#email-confirm').count() === 0, '未ログインで開いたリンクは、ログイン後にURLから消え、読込だけでは確定しない（ログイン後にもう一度リンクを開く）');
   await openLink(c, link);
   await c.page.click('#email-confirm');
   await c.page.waitForSelector('#email-restart');
   const t = await statusText(c.page);
   check(t.includes('別のログイン') && (await dbState('other')).email === email('other'), '別のログインで開くと拒否され、「別のログインで開かれた可能性」を案内する（アドレスは変わらない）');
   // 元のログインではまだ確定できる（拒否でリンクは消費されていない）
   const b = await device(a);
   await openLink(b, link);
   await confirmAndLogout(b);
   check((await dbState('other')).email === target, '別のログインの拒否で本人のリンクは失効しない（元のログインで確定できる）');
  }

  // ---- 8. 使用中のアドレスへ変更しようとしても、表示・応答が空きの場合と同じで、確認リンクは届かない ----
  {
   const t = await client(), f = await client();
   await prepared(t, 'taken'); await prepared(f, 'open');
   const takenResponses = [], freeResponses = [];
   const watch = list => async r => { if (new URL(r.url()).pathname === '/api/account/email/reauth' && r.request().method() === 'POST') list.push({ status: r.status(), json: await r.json() }); };
   const wt = watch(takenResponses), wf = watch(freeResponses);
   t.page.on('response', wt); f.page.on('response', wf);
   const freeTarget = newEmail('open');
   const holderBefore = (await mailTo(HOLDER)).count;
   await openEmail(t); await openDialog(t, HOLDER); await t.page.click('#modal-submit'); await waitResend(t.page);
   await openEmail(f); await openDialog(f, freeTarget); await f.page.click('#modal-submit'); await waitResend(f.page);
   const freeLink = await waitLink(freeTarget);
   // 画面の表示：入力アドレスと期限（時刻）以外は同じ
   const normalize = (text, address, key) => text.split(address).join('<ADDR>').split(email(key)).join('<OWN>').split('合成 変更者 ' + key).join('<NAME>').replace(/この手続きの期限：[^。<]*/, 'この手続きの期限：<T>');
   const takenText = normalize(await t.page.locator('#app').innerText(), HOLDER, 'taken'), freeText = normalize(await f.page.locator('#app').innerText(), freeTarget, 'open');
   check(takenText === freeText && noSent(takenText), '使用中アドレスへの変更でも、確認待ちの画面表示は空きの場合と同じ（存在を示さない）');
   check(normalize(await t.page.locator('#app').innerHTML(), HOLDER, 'taken') === normalize(await f.page.locator('#app').innerHTML(), freeTarget, 'open'), '画面のDOM構造も同じ');
   // 応答：HTTP・項目・段階・mailAccepted が同じ
   const shape = x => JSON.stringify({ status: x.status, keys: Object.keys(x.json).sort(), change: Object.keys(x.json.change).sort(), stage: x.json.change.stage, mailAccepted: x.json.mailAccepted });
   check(takenResponses.length === 1 && freeResponses.length === 1 && shape(takenResponses[0]) === shape(freeResponses[0]) && takenResponses[0].json.mailAccepted === true, '再認証の応答（HTTP・項目・段階・mailAccepted）は空きの場合と同じ');
   // 確認リンクは持ち主のアドレスへ届かず、リンク無しの通知だけが記録される
   const holder = await mailTo(HOLDER);
   check(holder.link === null && holder.count === holderBefore + 1 && holder.subjects.at(-1) === 'SEM メールアドレス変更について' && !holder.subjects.includes('SEM メールアドレス変更の確認'), '使用中アドレスには確認リンクを送らず、リンク無しの通知だけが記録される');
   check((await mailTo(freeTarget)).subjects.join() === 'SEM メールアドレス変更の確認' && freeLink.includes('#/account/email?change='), '空きアドレスには確認リンクが届く');
   const tState = await dbState('taken'), fState = await dbState('open');
   check(tState.operations[0].reauthenticated && !tState.operations[0].hasToken && fState.operations[0].hasToken, '使用中の場合は確認トークンが作られない（確認できない）');
   // 再送でも同じ表示・リンク無し
   await sleep(1150);
   await t.page.click('#email-resend'); await waitStatus(t.page, '再送を依頼しました');
   await f.page.click('#email-resend'); await waitStatus(f.page, '再送を依頼しました');
   check((await statusText(t.page)) === (await statusText(f.page)) && (await mailTo(HOLDER)).link === null, '再送の表示も同じで、使用中アドレスへリンクは届かない');
   t.page.off('response', wt); f.page.off('response', wf);
   check((await dbState('taken')).email === email('taken') && (await fixtureJson(`/fixture/email-change-state?user=ae-holder`)).email === HOLDER, 'どちらのアドレスも変わらない（持ち主のアカウントも不変）');
  }

  // ---- 9. 確定で、進行中のパスキー追加手続きが失効する ----
  {
   const a = await client();
   await prepared(a, 'passkey');
   await openEmail(a);
   const begun = await passkeyApi(a.page, 'add-begin', {});
   const proof = await assertionFor(a.page, begun.json.options);
   const reauth = await passkeyApi(a.page, 'add-reauth', { id: begun.json.id, credential: proof });
   const s0 = await dbState('passkey');
   check(begun.status === 200 && reauth.status === 200 && s0.additions.length === 1 && !s0.additions[0].cancelled && !s0.additions[0].completed, '進行中のパスキー追加手続き（再認証済み）を用意');
   const link = await startChange(a, newEmail('passkey'));
   const b = await device(a);
   await openLink(b, link);
   await confirmAndLogout(b);
   const s1 = await dbState('passkey');
   check(s1.email === newEmail('passkey') && s1.additions.length === 1 && s1.additions[0].cancelled && !s1.additions[0].completed && s1.passkeys === 1, 'メール変更の確定で進行中のパスキー追加手続きは取り消され、鍵は増えない');
  }

  // ---- 10. 失敗・取消・非対応の区別と、押すまで呼ばない ----
  {
   const a = await client();
   await prepared(a, 'ui');
   const target = newEmail('ui');
   await openEmail(a);
   await openDialog(a, target);
   // 取消（NotAllowedError）
   await a.page.evaluate(() => { window.__get = navigator.credentials.get.bind(navigator.credentials); navigator.credentials.get = () => Promise.reject(new DOMException('synthetic cancellation', 'NotAllowedError')); });
   await a.page.click('#modal-submit');
   await waitDialog(a.page, '中断');
   check(await a.page.locator('#modal-submit').isEnabled() && (await mailTo(target)).count === 0, '利用者の取消（NotAllowedError）は中断として区別し、確認メールを送らず再試行できる');
   await a.page.evaluate(() => { navigator.credentials.get = window.__get; });
   // 通信失敗
   await a.page.route('**/api/account/email/begin', r => r.abort());
   await a.page.click('#modal-submit');
   await waitDialog(a.page, '通信できませんでした');
   check(await a.page.locator('#modal-submit').isEnabled(), '通信失敗は取消と別の文言で表示し、再試行できる');
   // 503（メール未設定）・429・400
   for (const [status, text] of [[503, 'メール送信が未設定'], [429, '操作が多すぎます'], [400, '変更できません']]) {
    await a.page.unroute('**/api/account/email/begin');
    await a.page.route('**/api/account/email/begin', r => r.fulfill({ status, contentType: 'application/json', body: '{"error":"x"}' }));
    await a.page.click('#modal-submit');
    await waitDialog(a.page, text);
    check(await a.page.locator('#modal-submit').isEnabled() && await credentials(a) === 1, `begin の ${status} を区別して表示し、認証器を呼ばない`);
   }
   await a.page.unroute('**/api/account/email/begin');
   await a.page.keyboard.press('Escape');
   await a.page.waitForFunction(() => !document.querySelector('#dialog').open);
   // 非対応ブラウザー（同じログインの別page）
   const unsupported = await a.context.newPage();
   await unsupported.addInitScript(() => Object.defineProperty(window, 'PublicKeyCredential', { value: undefined }));
   await unsupported.goto(origin + '/#/account/email');
   await unsupported.waitForSelector('#new-email');
   await unsupported.fill('#new-email', target);
   await unsupported.click('#email-preview');
   await unsupported.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'メール変更の再認証');
   check(await unsupported.locator('#modal-submit').isDisabled() && (await unsupported.locator('#dialog-body').textContent()).includes('この環境ではパスキーを使えません'), '非対応ブラウザーでは確定ボタンを無効にして案内する');
   await unsupported.close();
   // 実際の再認証→待機。取消は「取り消しました」と確認できたときだけ表示する
   await a.page.click('#email-preview');
   await a.page.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'メール変更の再認証');
   await a.page.click('#modal-submit');
   await a.page.waitForSelector('#email-cancel');
   await a.page.route('**/api/account/email/cancel', r => r.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"x"}' }));
   await a.page.click('#email-cancel');
   await waitStatus(a.page, '取り消しできませんでした');
   check(await a.page.locator('#email-resend').count() === 1 && (await dbState('ui')).operations[0].status === 'Pending', '取消に失敗したときは取り消したと表示せず、待機を続ける');
   await a.page.unroute('**/api/account/email/cancel');
   await a.page.click('#email-cancel');
   await a.page.waitForSelector('#new-email');
   check((await a.page.locator('#account-notice').textContent()).includes('取り消しました') && (await dbState('ui')).operations[0].status === 'Cancelled' && (await dbState('ui')).email === email('ui'), '取消はサーバーで取り消せたときだけ「取り消しました」と表示し、アドレスは変わらない');
   // 取り消したリンクは使えない
   const link = await waitLink(target);
   const rejected = await api(a.page, 'confirm', { token: new URL(link).hash.split('change=')[1] });
   check(rejected.status === 400, '取り消した手続きの確認リンクは使えない');
   // 不正なリンク（トークンの形が違う）
   await a.page.goto(origin + '/#/account/email?change=%3Cb%3Ebad');
   await a.page.waitForSelector('#email-restart');
   check((await statusText(a.page)).includes('確認リンクが正しくありません') && a.page.url() === origin + '/#/account/email' && await a.page.locator('#email-confirm').count() === 0, '形の違うリンクは確定へ進めず、URLからも消す');
  }

  // ---- 11. 画面の見た目（4幅×ライト／ダーク）：入口・確認待ち・確認 ----
  {
   const a = await client();
   await prepared(a, 'layout');
   const me = await a.page.evaluate(async () => (await (await fetch('/api/auth/session', { cache: 'no-store' })).json()));
   const link = await startChange(a, newEmail('layout'));
   await mockAccount(me, 'layout', 1);
   await compare(a.page, '確認待ち（本人の画面）', common, NOWIDTH);
   const b = await device(a);
   await b.page.goto(link); await b.page.waitForSelector('#email-confirm');
   await compare(b.page, '確認（リンクから）', common, NOWIDTH);
   // 無効の画面
   await b.page.route('**/api/account/email/confirm', r => r.fulfill({ status: 400, contentType: 'application/json', body: '{"error":"x"}' }));
   await b.page.click('#email-confirm'); await b.page.waitForSelector('#email-restart');
   await compare(b.page, '無効（最初からやり直す）', ['.preview-page', '#app .panel', '#app h1', '.flow-steps'], NOWIDTH);
  }

  // ---- 12. 秘密値の非残存・外部通信・例外 ----
  for (const c of clients) {
   const text = c.logs.join('\n');
   check(!tokens.some(t => text.includes(t)) && !/attestationObject|clientDataJSON|rawId|publicKey|authenticatorData/.test(text), `consoleにトークン・credentialを出さない（client ${c.id}）`);
   check(c.errors.length === 0, `クライアント例外0（client ${c.id}）`);
   check(c.external.length === 0, `外部通信0（client ${c.id}）`);
  }
  check(!requestUrls.some(u => tokens.some(t => u.includes(t))), 'トークンをクエリ・パスへ載せるリクエストは0（本文だけ）');
  check(tokens.length >= 10, `実メールの代わりに記録した確認リンクを${tokens.length}件使用（合成宛先のみ）`);
  const finalHtml = (await Promise.all(clients.flatMap(c => c.context.pages()).map(async p => p.isClosed() ? '' : await p.evaluate(() => document.documentElement.outerHTML).catch(() => '')))).join('\n');
  check(!tokens.some(t => finalHtml.includes(t)), '各画面のDOMに確認トークンが残らない');
  console.log('メールアドレス変更: 仮想認証器による実暗号検証を含め完了（実機・実メール・実SMTPは未確認）');
 } finally {
  for (const c of clients) await c.context.close().catch(() => {});
  await stop(fixture);
  fs.rmSync(root, { recursive: true, force: true });
 }
};
