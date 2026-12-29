'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// 招待登録（WP02 PR②）の実ブラウザー検査。SEM_FOCUSED_JOIN=1 で product-authentication-browser.cjs から呼ぶ。
// 合成認証ホスト（SEM_JOIN_FIXTURE=1。合成招待・記録用メール送信器・製品UI配布物の静的配信）を別portで起動し、
// Chromiumの仮想認証器（CDP WebAuthn）で実際のattestation・assertionをIdentityに検証させる。実SMTP・実メール・実鍵は使わない。
// 確認できること／できないことは docs/ui/REGISTRATION-CONNECTION.ja.md に記す。
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), https = require('node:https'), http = require('node:http');

const ACCEPTED = '受け付けました。届かない場合は時間をおいて再試行してください。';
const PORT = (18780+PO);
const origin = `https://localhost:${PORT}`;

function getText(url) {
 return new Promise((resolve, reject) => {
  const lib = url.startsWith('https:') ? https : http;
  lib.get(url, { rejectUnauthorized: false, timeout: 3000 }, r => { let body = ''; r.setEncoding('utf8'); r.on('data', d => body += d); r.on('end', () => resolve({ status: r.statusCode, headers: r.headers, body })); }).on('error', reject);
 });
}
function post(url) {
 return new Promise((resolve, reject) => {
  const q = https.request(url, { method: 'POST', rejectUnauthorized: false, headers: { 'Content-Length': 0 } }, r => { r.resume(); r.on('end', () => resolve(r.statusCode)); });
  q.on('error', reject); q.end();
 });
}
const sleep = ms => new Promise(r => setTimeout(r, ms));

module.exports = async function ({ browser, reference, base, check, appearanceReady, start, stop, ready, fixtureDll, webDll }) {
 console.log('招待登録: 合成認証ホスト（仮想認証器）');
 const report = check; check = (value, label) => { if (process.env.SEM_JOIN_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };
 const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sem-join-')), state = path.join(root, 'state');
 const fixture = start(fixtureDll, {
  SEM_AUTH_FIXTURE_DIRECTORY: state, SEM_AUTH_FIXTURE_PORT: String(PORT), SEM_AUTH_FIXTURE_RESUME: '0', SEM_AUTH_FIXTURE_TRUST_LOOPBACK: '1',
  SEM_JOIN_FIXTURE: '1', SEM_JOIN_FIXTURE_UI: path.dirname(webDll)
 });
 const clients = [], tokens = [];
 let nextClient = 1;
 try {
  await ready(origin, fixture);

  // ---- 補助 ----
  const mail = async () => JSON.parse((await getText(origin + '/fixture/join-mail')).body);
  const stateOf = async (email, invite) => JSON.parse((await getText(`${origin}/fixture/join-state?email=${encodeURIComponent(email)}${invite ? '&invite=' + invite : ''}`)).body);
  async function waitMail(previous) {
   for (let n = 0; n < 40; n++) { const m = await mail(); if (m.count > previous) return m; await sleep(100); }
   throw Error('確認メールの記録が増えません');
  }
  async function client({ uv = true } = {}) {
   const id = nextClient++;
   const context = await browser.newContext({ ignoreHTTPSErrors: true, extraHTTPHeaders: { 'X-Forwarded-For': `203.0.113.${id}` } });
   await context.addInitScript(() => { try { const g0 = Storage.prototype.getItem; Storage.prototype.getItem = function (k) { return k === 'sem.layout-mode' ? 'mobile' : g0.call(this, k); }; } catch {} }); // 既存の検査はハンバーガー前提（PC表示は menu-browser で確かめる）
   const page = await context.newPage();
   const external = [];
   await context.route('**/*', route => { const u = new URL(route.request().url()); if (u.hostname !== 'localhost') { external.push(u.hostname); return route.abort(); } return route.continue(); });
   const c = { id, context, page, logs: [], errors: [], external };
   page.on('console', m => c.logs.push(m.text()));
   page.on('pageerror', e => c.errors.push(e.message));
   c.cdp = await context.newCDPSession(page);
   await c.cdp.send('WebAuthn.enable');
   c.authenticator = (await c.cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: uv, isUserVerified: uv, automaticPresenceSimulation: true } })).authenticatorId;
   clients.push(c);
   return c;
  }
  const credentials = async c => (await c.cdp.send('WebAuthn.getCredentials', { authenticatorId: c.authenticator })).credentials.length;
  async function submitStart(c, { invite, email, name = '合成 太郎', reading = 'ごうせい たろう' }) {
   const page = c.page;
   await page.goto(`${origin}/#/register?invite=${encodeURIComponent(invite)}`);
   if (await page.locator('#register-form .sent-guide').count()) await page.reload(); // 直前の受付で案内に切り替わっていれば、入力欄を出し直す（同じURLだと再描画されない）
   await page.waitForSelector('#register-form');
   await page.fill('#register-form [name=code]', invite);
   await page.fill('#register-form [name=name]', name);
   await page.fill('#register-form [name=reading]', reading);
   await page.fill('#register-form [name=email]', email);
   await page.click('#register-form button.primary');
   await page.waitForFunction(() => { const s = document.querySelector('#registration-status'); return !!s && !s.hidden && ['accepted', 'error'].includes(s.dataset.state); });
   return page.locator('#registration-status').evaluate(e => ({ state: e.dataset.state, text: e.textContent }));
  }
  async function registerWithMail(c, invite, email, more = {}) {
   const before = (await mail()).count;
   const result = await submitStart(c, { invite, email, ...more });
   assert.equal(result.state, 'accepted', '受付表示: ' + result.text);
   const m = await waitMail(before);
   assert(m.link && m.to === email, '確認リンクを記録');
   tokens.push(new URL(m.link).hash.split('token=')[1]);
   return { link: m.link, result };
  }
  // 失敗時は画面の文言とconsoleだけを出す（トークン・credentialは出さない）。
  async function signedIn(c) {
   try { await c.page.waitForSelector('#signed-in-person', { timeout: 15000 }); }
   catch (e) { throw Error(`ログイン後の画面に到達しません: ${(await c.page.locator('#app').innerText()).slice(0, 300)} / console=${c.logs.slice(-5).join(' | ').slice(0, 400)}`); }
  }
  const waitState = (c, s) => c.page.waitForSelector(`#enrollment-state[data-state=${s}]`);
  async function openLink(c, link, s = 'confirm') { await c.page.goto(link); await waitState(c, s); }
  async function confirm(c) { await c.page.click('#enrollment-confirm'); await waitState(c, 'passkey'); }
  const apiStatus = (c, p) => c.page.evaluate(async p => (await fetch(p, { credentials: 'same-origin', cache: 'no-store' })).status, p);
  const storageClean = async c => c.page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1'));

  // ---- 0. 配布の許可リスト（製品ホストの実出力と比べる。demoでは登録も新JSも有効にならない） ----
  {
   const product = await getText(base + '/'), asset = await getText(base + '/assets/registration-view.js');
   const sources = html => [...html.matchAll(/<script src="([^"]+)">/g)].map(m => m[1]);
   const mine = await getText(origin + '/');
   check(asset.status === 200 && asset.headers['content-type'].startsWith('text/javascript') && /SemRegistrationView/.test(asset.body), '製品ホストは新JSを許可リスト経由で配布');
   check(sources(product.body).join() === sources(mine.body).join() && sources(product.body).includes('/assets/registration-view.js') && sources(product.body).at(-1) === '/assets/authentication.js', '合成ホストのscript一覧が製品ホストの出力と一致');
   const demoOrigin = new URL(reference.url()).origin;
   check((await getText(demoOrigin + '/assets/registration-view.js')).status === 404, 'demo配置では新JSを配らない');
   const demoJoin = await new Promise((resolve, reject) => { const q = http.request(demoOrigin + '/api/join/start', { method: 'POST' }, r => { r.resume(); resolve(r.statusCode); }); q.on('error', reject); q.end(); });
   check(demoJoin === 404 || demoJoin === 405, 'demo配置では登録APIが有効にならない');
   check((await getText(base + '/assets/other-view.js')).status === 404, '許可リスト外のjsは配らない');
  }

  // ---- 1. mock固定の見た目（register：狭幅／通常幅×明暗） ----
  {
   const c = await client();
   await c.page.goto(`${origin}/#/register?invite=join-ok-main`);
   await c.page.waitForSelector('#register-form');
   await reference.evaluate(() => { location.hash = '#/register?invite=join-ok-main'; });
   await reference.waitForSelector('#register-form');
   const geometry = p => p.evaluate(() => {
    const st = (s, dims) => { const e = document.querySelector(s); if (!e) return null; const c = getComputedStyle(e); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.borderRadius, c.backgroundColor, c.color, c.display, dims ? Math.round(e.getBoundingClientRect().width) : '']; };
    return { panel: st('.preview-page .panel', true), h1: st('.preview-page h1'), crumb: st('.breadcrumb'), notice: st('.preview-notice'), steps: st('.flow-steps', true), step: st('.flow-steps li'), active: st('.flow-steps li.active'), caption: st('#register-form .compact-caption'), help: st('#register-form .help-button'), input: st('#register-form input[name=email]', true), button: st('#register-form button.primary') };
   });
   check(await c.page.locator('.preview-page .breadcrumb,.flow-steps li,#register-form label,.field-help').count() > 9 && await c.page.locator('.flow-steps li').count() === 4, '固定mockと同じ breadcrumb／flow-steps／#register-form／field-help の骨格');
   check(await c.page.locator('#register-form [name=code],#register-form [name=name],#register-form [name=reading],#register-form [name=email]').count() === 4 && await c.page.locator('input[type=password],[name=pass]').count() === 0, '入力はmockの4項目だけでパスコード欄なし');
   for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
    for (const p of [reference, c.page]) await p.setViewportSize({ width, height: 900 });
    await appearanceReady(reference, scheme); await appearanceReady(c.page, scheme); await c.page.waitForTimeout(50);
    const mock = await geometry(reference), actual = await geometry(c.page);
    for (const key of Object.keys(mock)) if (JSON.stringify(mock[key]) !== JSON.stringify(actual[key])) console.error(`差分 ${key}（${width}px／${scheme}）\n mock=${JSON.stringify(mock[key])}\n 製品=${JSON.stringify(actual[key])}`);
    check(JSON.stringify(mock) === JSON.stringify(actual), `register画面が固定mockと同じ寸法・字体・配色（${width}px／${scheme}）`);
    check(await c.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `register画面の横はみ出しなし（${width}px／${scheme}）`);
   }
  }

  // ---- 2. 受付表示は常に同一／招待・入力の拒否／メール未設定 ----
  {
   const c = await client();
   const a = await registerWithMail(c, 'join-ok-misc', 'join-same-a@example.invalid');
   check(a.result.text === ACCEPTED, 'startは受付だけを表示（送信成功とは断定しない）');
   const mailsAfterFirst = (await mail()).count;
   const resume = await submitStart(c, { invite: 'join-ok-misc', email: 'join-same-a@example.invalid' });
   const other = await submitStart(c, { invite: 'join-ok-misc', email: 'join-same-b@example.invalid' });
   check(resume.state === 'accepted' && other.state === 'accepted' && resume.text === ACCEPTED && other.text === ACCEPTED, '再開・別アドレスでも同一の受付表示');
   await waitMail(mailsAfterFirst + 1);
   const before = (await mail()).count;
   for (const invite of ['join-expired', 'join-full', 'join-disabled', 'join-unknown-code']) {
    const r = await submitStart(c, { invite, email: `join-bad-${invite}@example.invalid` });
    check(r.state === 'error' && r.text.includes('招待') && !r.text.includes('受け付けました'), `使えない招待（${invite}）は受付と区別して拒否`);
   }
   check((await mail()).count === before, '使えない招待ではメールを送らない');
   check(!(await stateOf('join-bad-join-full@example.invalid')).exists, '使えない招待ではユーザーを作らない');
   const bad = await c.page.evaluate(() => { const f = document.querySelector('#register-form'); f.elements.email.value = 'not-an-email'; f.querySelector('button.primary').click(); return new Promise(r => setTimeout(() => r(document.querySelector('#registration-status').dataset.state), 150)); });
   check(bad === 'error' && (await mail()).count === before, '形式不良の入力は送信せず案内');
   // メール未設定の配置（製品ホストはSMTP設定なし）は503を「メール送信が未設定」として区別する。
   const fresh = await browser.newContext({ ignoreHTTPSErrors: true });
   try {
    const p = await fresh.newPage();
    await p.goto(`${base}/#/register?invite=join-ok-misc`);
    await p.waitForSelector('#register-form');
    await p.fill('[name=code]', 'join-ok-misc'); await p.fill('[name=name]', '合成 太郎'); await p.fill('[name=reading]', 'ごうせい'); await p.fill('[name=email]', 'join-503@example.invalid');
    await p.click('#register-form button.primary');
    await p.waitForFunction(() => document.querySelector('#registration-status')?.dataset.state === 'error');
    const t = await p.locator('#registration-status').textContent();
    check(t.includes('メール送信が未設定') && !t.includes('受け付けました'), '503はメール送信未設定として区別し、受付と表示しない');
    check(await p.locator('#app').textContent().then(x => !x.includes('招待コードが')), '503の表示は400の招待案内と別');
   } finally { await fresh.close(); }
  }

  // ---- 3. 正常系：start→メール→リンク→ボタン操作でconfirm→仮想認証器でパスキー登録→有効化→通常セッション ----
  let mainEmail = 'join-main@example.invalid', mainLink;
  {
   const c = await client();
   const { link } = await registerWithMail(c, 'join-ok-main', mainEmail);
   mainLink = link;
   const token = tokens.at(-1);
   const u0 = await stateOf(mainEmail, 'join-ok-main');
   check(u0.exists && u0.enabled === false && u0.emailConfirmed === false && u0.passkeys === 0 && u0.inviteUses === 0, 'start直後は登録途中（無効・未確認・パスキー0・人数未消費）');
   // リンクを開いただけでは消費しない。URLからトークンが消え、メモリだけが保持する。
   await openLink(c, link);
   check(!c.page.url().includes(token) && c.page.url().endsWith('#/account/enrollment'), '確認リンクを開くとURLからトークンが消える');
   check(await c.page.evaluate(t => !document.documentElement.outerHTML.includes(t) && !location.href.includes(t) && !document.referrer.includes(t), token), 'DOM・URLにトークンを残さない');
   check(await c.page.locator('#enrollment-confirm').isEnabled(), '確認はボタン操作を待つ');
   check(await apiStatus(c, '/api/join/status') === 401 && await apiStatus(c, '/api/auth/session') === 401, 'ボタンを押すまで登録用セッションは発行されない');
   await c.page.reload();
   await waitState(c, 'invalid');
   check((await c.page.locator('#enrollment-message').textContent()).includes('メールの確認リンクから開いてください'), '再読込ではトークンを復元しない（URLに残さないため）');
   await openLink(c, link);
   check(await c.page.locator('#enrollment-confirm').isEnabled(), '読込だけではリンクを消費していない（もう一度開いて確認できる）');
   // 通信失敗ではリンクを失わず、再試行できる。
   await c.page.route('**/api/join/confirm', r => r.abort());
   await c.page.click('#enrollment-confirm');
   await c.page.waitForFunction(() => document.querySelector('#registration-status')?.dataset.state === 'error');
   check((await c.page.locator('#registration-status').textContent()).includes('通信できませんでした') && await c.page.locator('#enrollment-confirm').isEnabled(), '確認の通信失敗は区別して表示し、再試行できる');
   await c.page.unroute('**/api/join/confirm');
   await confirm(c);
   check((await c.page.locator('#enrollment-name').textContent()) === '合成 太郎 さん' && await c.page.locator('.flow-steps li.active').textContent() === 'パスキー登録', '確認後は表示名と段階（パスキー登録）を表示');
   check(await c.page.locator('#enrollment-expires').textContent().then(t => /^登録の期限：\d{4}\/\d{2}\/\d{2} \d{2}:\d{2}$/.test(t)), '期限を表示');
   // 登録途中のCookieだけでは通常画面にも業務APIにも入れない。
   const cookie = (await c.context.cookies()).find(x => x.name === '__Host-SEM-Enrollment');
   check(cookie && cookie.httpOnly && cookie.secure && cookie.sameSite === 'Strict' && cookie.expires === -1, '登録用Cookieは別名・HttpOnly・Secure・Strict・非永続');
   check(await c.page.evaluate(() => !document.cookie.includes('SEM-Enrollment')), '登録用CookieをJSから読めない');
   check(await apiStatus(c, '/api/auth/session') === 401 && await apiStatus(c, '/api/ui/events') === 401, '登録途中は通常セッション・業務APIに入れない');
   check((await stateOf(mainEmail)).enabled === false, 'confirm後もまだ有効化されない');
   await c.page.goto(`${origin}/#/`);
   await c.page.waitForSelector('#login-form');
   check(await c.page.locator('#signed-in-person,tbody').count() === 0, '登録途中のまま業務画面（イベント一覧）を開くとログイン画面');
   await c.page.goto(`${origin}/#/account/enrollment`);
   await waitState(c, 'passkey');
   check(await c.page.locator('#enrollment-name').textContent() === '合成 太郎 さん', 'リロード後も状態確認（status）だけで段階を復元する');
   // 仮想認証器で実際に登録（attestationの署名・challenge・Origin・RP・UVをIdentityが検証する）。
   await c.page.click('#enrollment-passkey');
   await signedIn(c);
   check((await c.page.locator('#signed-in-person').textContent()).includes('合成 太郎'), '登録完了で通常セッション（表示名）');
   const session = await c.page.evaluate(async () => (await (await fetch('/api/auth/session', { cache: 'no-store' })).json()));
   check(session.displayName === '合成 太郎' && session.isAdmin === false && Object.keys(session).sort().join() === 'displayName,id,isAdmin,managesEvents', '/api/auth/session が新しい利用者を返す（管理者ではない）');
   const u1 = await stateOf(mainEmail, 'join-ok-main');
   check(u1.enabled === true && u1.emailConfirmed === true && u1.passkeys === 1 && u1.inviteUses === 1, '有効化・メール確認済み・パスキー1件・招待人数を1消費');
   check(await credentials(c) === 1, '仮想認証器に作成された資格情報は1件');
   check(await apiStatus(c, '/api/join/status') === 401 && (await c.context.cookies()).every(x => x.name !== '__Host-SEM-Enrollment'), '完了後は登録用Cookieを消す');
   check(await apiStatus(c, '/api/ui/events') === 200, '通常セッションで業務API（合成）に入れる');
   // 実際の署名検証：ログアウトして、同じ仮想認証器の資格情報で通常のパスキーログインをする。
   if (!(await c.page.locator('#logout').isVisible())) await c.page.click('#menu'); await c.page.click('#logout'); await c.page.waitForSelector('#login-form');
   check(await apiStatus(c, '/api/auth/session') === 401, 'ログアウト後は401');
   await c.page.fill('input[name=email]', mainEmail);
   await c.page.click('#login-form button.primary');
   await signedIn(c);
   check((await c.page.locator('#signed-in-person').textContent()).includes('合成 太郎'), '登録したパスキーで通常ログインできる（assertionの署名をIdentityが検証）');
   // 使用済みの確認リンクは再使用できない。
   const again = await client();
   await openLink(again, mainLink);
   await again.page.click('#enrollment-confirm');
   await waitState(again, 'invalid');
   check((await again.page.locator('#enrollment-message').textContent()).includes('使用済み') && await apiStatus(again, '/api/join/status') === 401, '確認リンクの二重使用は拒否され、登録用セッションを得られない');
   check(await storageClean(c), 'localStorage／sessionStorageへ登録情報を保存しない');
  }

  // ---- 4. 期限切れの確認リンク ----
  {
   const c = await client();
   const email = 'join-expire@example.invalid';
   const { link } = await registerWithMail(c, 'join-ok-expire', email);
   check(await post(`${origin}/fixture/join-expire?email=${encodeURIComponent(email)}`) === 200, '合成：確認トークンの期限だけを過去へ');
   await openLink(c, link);
   await c.page.click('#enrollment-confirm');
   await waitState(c, 'invalid');
   check((await c.page.locator('#enrollment-message').textContent()).includes('期限切れ') && await apiStatus(c, '/api/join/status') === 401 && (await stateOf(email)).enabled === false, '期限切れの確認リンクは拒否される（有効化されない）');
   check(await c.page.locator('a[href="#/register"]').count() === 1, '期限切れでは招待登録からやり直す導線を出す');
  }

  // ---- 5. UVなしの仮想認証器では完了できない ----
  {
   const c = await client({ uv: false });
   const email = 'join-nouv-a@example.invalid';
   const { link } = await registerWithMail(c, 'join-ok-nouv', email);
   await openLink(c, link); await confirm(c);
   await c.page.click('#enrollment-passkey');
   await c.page.waitForFunction(() => document.querySelector('#registration-status')?.dataset.state === 'error');
   const u = await stateOf(email, 'join-ok-nouv');
   check(await credentials(c) === 0 && u.enabled === false && u.passkeys === 0 && await apiStatus(c, '/api/auth/session') === 401, 'UV必須のoptionsでUVなしの認証器は資格情報を作れず、有効化されない');
   check(await c.page.locator('#enrollment-passkey').isEnabled(), '失敗後は再試行できる');
   // optionsをUV不要へ書き換えてUVなしの資格情報を作らせても、サーバー側が拒否する。
   const email2 = 'join-nouv-b@example.invalid';
   const c2 = await client({ uv: false });
   const { link: link2 } = await registerWithMail(c2, 'join-ok-nouv', email2);
   await openLink(c2, link2); await confirm(c2);
   let issuedAttempt = false;
   await c2.page.route('**/api/join/passkey-options', async route => {
    const response = await route.fetch(); const json = await response.json();
    json.authenticatorSelection = { ...(json.authenticatorSelection || {}), userVerification: 'discouraged' };
    issuedAttempt = response.headersArray().some(h => h.name.toLowerCase() === 'set-cookie' && h.value.includes('__Host-SEM-EnrollmentAttempt'));
    await route.fulfill({ response, json });
   });
   let completeStatus = null;
   c2.page.on('response', r => { if (new URL(r.url()).pathname === '/api/join/complete') completeStatus = r.status(); });
   await c2.page.click('#enrollment-passkey');
   await c2.page.waitForFunction(() => document.querySelector('#registration-status')?.dataset.state === 'error');
   const u2 = await stateOf(email2, 'join-ok-nouv');
   check(await credentials(c2) === 1 && completeStatus === 400 && u2.enabled === false && u2.passkeys === 0 && u2.inviteUses === 0, 'UVなしの資格情報はサーバーが拒否する（有効化・人数消費なし）');
   check(issuedAttempt, '400の前提：optionsでchallenge用Cookieは発行済み（challenge切れが原因ではない）');
   check(await apiStatus(c2, '/api/auth/session') === 401, '拒否後も通常セッションは発行されない');
  }

  // ---- 6. 満員：容量1の招待へ2人が到達 ----
  {
   const x = await client(), y = await client();
   const emailX = 'join-cap-x@example.invalid', emailY = 'join-cap-y@example.invalid';
   const lx = (await registerWithMail(x, 'join-ok-cap1', emailX)).link;
   const ly = (await registerWithMail(y, 'join-ok-cap1', emailY)).link;
   await openLink(x, lx); await confirm(x);
   await openLink(y, ly); await confirm(y);
   await x.page.click('#enrollment-passkey');
   await signedIn(x);
   check((await stateOf(emailX, 'join-ok-cap1')).inviteUses === 1, '先に完了した1人が容量1を消費');
   await y.page.click('#enrollment-passkey');
   // 満員になった時点で登録用セッション自体が無効（options段階の401＝invalid）か、完了段階の拒否（error）のどちらかで止まる。
   await y.page.waitForFunction(() => document.querySelector('#enrollment-state')?.dataset.state === 'invalid' || document.querySelector('#registration-status')?.dataset.state === 'error');
   const uy = await stateOf(emailY, 'join-ok-cap1');
   check(uy.enabled === false && uy.passkeys === 0 && uy.inviteUses === 1 && await apiStatus(y, '/api/auth/session') === 401, '満員になった招待では後の1人は有効化されない（人数も増えない）');
   // 満員になった招待で新しく始めることもできない。
   const z = await client();
   const r = await submitStart(z, { invite: 'join-ok-cap1', email: 'join-cap-z@example.invalid' });
   check(r.state === 'error' && r.text.includes('招待'), '満員の招待では新しく始められない');
  }

  // ---- 7. 失敗・取消・非対応の区別（登録途中のまま） ----
  {
   const c = await client();
   const email = 'join-edge@example.invalid';
   const { link } = await registerWithMail(c, 'join-ok-misc', email);
   await openLink(c, link); await confirm(c);
   await c.page.evaluate(() => { navigator.credentials.create = () => Promise.reject(new DOMException('synthetic cancellation', 'NotAllowedError')); });
   await c.page.click('#enrollment-passkey');
   await c.page.waitForFunction(() => document.querySelector('#registration-status')?.dataset.state === 'error');
   check((await c.page.locator('#registration-status').textContent()).includes('中断') && await c.page.locator('#enrollment-passkey').isEnabled(), 'ユーザー取消（NotAllowedError）は中断として区別し、再試行できる');
   await c.page.route('**/api/join/passkey-options', r => r.abort());
   await c.page.click('#enrollment-passkey');
   await c.page.waitForFunction(() => document.querySelector('#registration-status')?.textContent.includes('通信できませんでした'));
   check(true, '通信失敗は取消と別の文言で表示');
   await c.page.unroute('**/api/join/passkey-options');
   const hold = await c.context.newPage();
   await hold.addInitScript(() => Object.defineProperty(window, 'PublicKeyCredential', { value: undefined }));
   await hold.goto(`${origin}/#/account/enrollment`);
   await hold.waitForSelector('#enrollment-state[data-state=passkey]');
   check(await hold.locator('#enrollment-passkey').isDisabled() && (await hold.locator('#registration-status').textContent()).includes('この環境ではパスキーを登録できません'), '非対応ブラウザーでは登録ボタンを無効にして案内');
   await hold.close();
   check((await stateOf(email)).enabled === false, '失敗・取消・非対応のどれでも有効化されない');
   // 登録途中のまま、通常画面（イベント一覧・詳細）を開こうとするとログイン画面。
   for (const hash of ['#/', '#/events/anything', '#/messages']) {
    await c.page.goto(`${origin}/${hash}`);
    await c.page.waitForSelector('#login-form');
    check(await c.page.locator('#signed-in-person,.hero,.board,tbody').count() === 0, `登録途中は ${hash} でも通常画面に入れない`);
   }
  }

  // ---- 8. 秘密値の非残存・外部通信・例外 ----
  for (const c of clients) {
   const text = c.logs.join('\n');
   check(!tokens.some(t => text.includes(t)) && !/attestationObject|clientDataJSON|rawId|publicKey/.test(text), `consoleにトークン・credentialを出さない（client ${c.id}）`);
   check(c.errors.length === 0, `クライアント例外0（client ${c.id}）`);
   check(c.external.length === 0, `外部通信0（client ${c.id}）`);
  }
  check(tokens.length >= 8, `実メールの代わりに記録した確認リンクを${tokens.length}件使用（合成宛先のみ）`);
  const finalPageHtml = (await Promise.all(clients.map(async c => c.page.isClosed() ? '' : await c.page.evaluate(() => document.documentElement.outerHTML)))).join('\n');
  check(!tokens.some(t => finalPageHtml.includes(t)), '各画面のDOMに確認トークンが残らない');
  console.log('招待登録: 仮想認証器による実暗号検証を含め完了（実機・実メールは未確認）');
 } finally {
  for (const c of clients) await c.context.close().catch(() => {});
  await stop(fixture);
  fs.rmSync(root, { recursive: true, force: true });
 }
};
