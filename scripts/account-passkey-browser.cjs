'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// パスキー追加・削除（WP03 PR②）の実ブラウザー検査。SEM_FOCUSED_ACCOUNT_PASSKEY=1 で product-authentication-browser.cjs から呼ぶ。
// 合成認証ホスト（SEM_ACCOUNT_PASSKEY_FIXTURE=1。合成利用者・記録用メール送信器・製品UI配布物の静的配信）を別portで起動し、
// Chromiumの仮想認証器（CDP WebAuthn）で実際のattestation・assertionをIdentityに検証させる。実SMTP・実メール・実鍵は使わない。
// 「端末A（既存の鍵を持つ）」と「端末B（新しい鍵を作る）」は、同じcontext（同じログイン）の別pageと別の仮想認証器で表す。
// 標準のoptionsは既存の鍵を除外対象に含めるため、同じ認証器には2本目を作れない（これも検査する）。
// 確認できること／できないことは docs/ui/ACCOUNT-PASSKEY-CONNECTION.ja.md に記す。
const clickLogout = require('./logout-helper.cjs');
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), https = require('node:https'), http = require('node:http');

const PORT = (18790+PO);
const origin = `https://localhost:${PORT}`;
const email = key => `ap-${key}@example.invalid`;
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
 console.log('パスキー追加・削除: 合成認証ホスト（仮想認証器）');
 const report = check; check = (value, label) => { if (process.env.SEM_ACCOUNT_PASSKEY_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };
 const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sem-account-passkey-')), state = path.join(root, 'state');
 const fixture = start(fixtureDll, {
  SEM_AUTH_FIXTURE_DIRECTORY: state, SEM_AUTH_FIXTURE_PORT: String(PORT), SEM_AUTH_FIXTURE_RESUME: '0', SEM_AUTH_FIXTURE_TRUST_LOOPBACK: '1',
  SEM_ACCOUNT_PASSKEY_FIXTURE: '1', SEM_JOIN_FIXTURE_UI: path.dirname(webDll)
 });
 const clients = [], tokens = [], requestUrls = [];
 let nextClient = 1;
 try {
  await ready(origin, fixture);

  // ---- 補助 ----
  const fixtureJson = async p => JSON.parse((await getText(origin + p)).body);
  const mailOf = async user => fixtureJson(`/fixture/account-passkey-mail?user=ap-${user}`);
  const dbState = async user => fixtureJson(`/fixture/account-passkey-state?user=ap-${user}`);
  async function waitLink(user, previous = null) {
   for (let n = 0; n < 50; n++) { const m = await mailOf(user); if (m.link && m.link !== previous) { tokens.push(new URL(m.link).hash.split('addition=')[1]); return m.link; } await sleep(100); }
   throw Error('確認リンクの記録が増えません');
  }
  // 端末（page＋仮想認証器）を作る。同じcontext＝同じログインに別の端末を足せる。
  async function device(c, { uv = true, capable = uv } = {}) {
   const page = await c.context.newPage();
   page.setDefaultTimeout(10000);
   page.on('console', m => c.logs.push(m.text()));
   page.on('pageerror', e => c.errors.push(e.message));
   page.on('request', r => requestUrls.push(r.url()));
   // 不定失敗の原因切り分け用：アカウント系APIの応答（時刻・状態・URL）と画面遷移を、失敗時の診断に残す。
   const trace = []; const t0 = Date.now();
   page.on('response', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/account/') || u.pathname.startsWith('/api/ui/account') || u.pathname === '/api/auth/csrf') trace.push(`+${Date.now() - t0}ms ${r.request().method()} ${u.pathname} ${r.status()}`); });
   page.on('requestfailed', r => trace.push(`+${Date.now() - t0}ms FAILED ${r.method()} ${new URL(r.url()).pathname} ${r.failure()?.errorText}`));
   page.on('framenavigated', f => { if (f === page.mainFrame()) trace.push(`+${Date.now() - t0}ms navigated ${new URL(f.url()).hash.replace(/addition=[^&]*/, 'addition=…')}`); });
   const cdp = await c.context.newCDPSession(page);
   await cdp.send('WebAuthn.enable');
   const authenticator = (await cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: capable, isUserVerified: uv, automaticPresenceSimulation: true } })).authenticatorId;
   return { page, cdp, authenticator, trace };
  }
  async function client({ uv = true } = {}) {
   const id = nextClient++;
   const context = await browser.newContext({ ignoreHTTPSErrors: true, extraHTTPHeaders: { 'X-Forwarded-For': `203.0.114.${id}` } });
   await context.addInitScript(() => { try { const g0 = Storage.prototype.getItem; Storage.prototype.getItem = function (k) { return k === 'sem.layout-mode' ? 'mobile' : g0.call(this, k); }; } catch {} }); // 既存の検査はハンバーガー前提（PC表示は menu-browser で確かめる）
   const external = [];
   await context.route('**/*', route => { const u = new URL(route.request().url()); if (u.hostname !== 'localhost') { external.push(u.hostname); return route.abort(); } return route.continue(); });
   const c = { id, context, logs: [], errors: [], external };
   Object.assign(c, await device(c, { uv }));
   clients.push(c);
   return c;
  }
  const credentials = async d => (await d.cdp.send('WebAuthn.getCredentials', { authenticatorId: d.authenticator })).credentials.length;
  const setUv = (d, value) => d.cdp.send('WebAuthn.setUserVerified', { authenticatorId: d.authenticator, isUserVerified: value });
  // 検査用の最初の鍵（標準のattestation検証で保存）。
  async function seedKey(d, user) {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   const status = await d.page.evaluate(async user => {
    const token = (await (await fetch('/api/auth/csrf')).json()).token, headers = { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token };
    const options = await (await fetch(`/fixture/account-passkey/create-options?user=ap-${user}`, { method: 'POST', headers, body: '{}' })).json();
    const credential = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options) });
    return (await fetch(`/fixture/account-passkey/create?user=ap-${user}`, { method: 'POST', headers, body: JSON.stringify(credential.toJSON()) })).status;
   }, user);
   assert.equal(status, 200, '最初の鍵の保存');
  }
  async function signedIn(page) {
   try { await page.waitForSelector('#signed-in-person', { timeout: 15000 }); }
   catch (e) { throw Error(`ログイン後の画面に到達しません: ${(await page.locator('#app').innerText()).slice(0, 300)}`); }
  }
  async function login(d, user) {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   await d.page.fill('input[name=email]', email(user));
   await d.page.click('#login-form button.primary');
   await signedIn(d.page);
  }
  async function prepared(c, user) { await seedKey(c, user); await login(c, user); }
  async function openList(d, hash = '#/account/passkeys') {
   await d.page.goto(origin + '/' + hash);
   await d.page.reload(); // 同じURLでも作り直し、残っている追加フローの画面を持ち越さない
   await d.page.waitForSelector('#add-passkey');
  }
  // 追加の入口を開く。背景の読み込み中（profilePending）に押した操作は製品側が無視するため、押しても #flow-next が出ない場合は押し直す（検査は外さず、待ちだけ頑丈にする）。
  async function openFlow(page, attempts = 4) {
   for (let i = 1; ; i++) {
    await page.click('#add-passkey');
    try { await page.waitForSelector('#flow-next', { timeout: 5000 }); return; }
    catch (e) { if (i >= attempts) throw e; console.log(`  [再試行] #add-passkey を押しても #flow-next が出ない（${i}回目）。押し直す`); }
   }
  }
  const api = (page, action, body) => page.evaluate(async ([action, body]) => {
   const token = (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
   const r = await fetch('/api/account/passkeys/' + action, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
   let json = null; try { json = await r.json(); } catch { /* 本文なし */ }
   return { status: r.status, json };
  }, [action, body]);
  const stateApi = page => page.evaluate(async () => { const r = await fetch('/api/account/passkeys/state', { cache: 'no-store' }); return { status: r.status, json: r.ok ? await r.json() : null }; });
  const assertionFor = (page, options) => page.evaluate(async o => JSON.stringify((await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(o) })).toJSON()), options);
  const statusText = page => page.locator('#account-flow-status').textContent();
  const waitStatus = async (page, includes) => {
   try { await page.waitForFunction(t => (document.querySelector('#account-flow-status')?.textContent || '').includes(t), includes); }
   catch { throw Error(`状態表示に「${includes}」が出ません: 実際=「${await page.locator('#account-flow-status').textContent().catch(() => '(なし)')}」`); }
  };
  // 確認メール待ち（#flow-resend）まで待つ。10秒で出ないときは、画面の状態とAPI応答の履歴を付けて失敗させる（原因を次回のログで読めるように）。
  async function waitResend(d, label = '') {
   try { await d.page.waitForSelector('#flow-resend'); }
   catch (e) {
    const dom = await d.page.evaluate(() => ({ hash: location.hash.replace(/addition=[^&]*/, 'addition=…'), step: document.querySelector('.flow-steps .active')?.textContent ?? null, status: document.querySelector('#account-flow-status')?.textContent ?? null, buttons: [...document.querySelectorAll('#app button')].map(b => `${b.id}${b.disabled ? '(disabled)' : ''}`), dialogOpen: document.querySelector('#dialog')?.open ?? null, app: (document.querySelector('#app')?.innerText ?? '').slice(0, 200) })).catch(x => ({ evaluateFailed: String(x) }));
    throw Error(`#flow-resend が出ません${label ? '（' + label + '）' : ''}: DOM=${JSON.stringify(dom)} API履歴=${JSON.stringify(d.trace.slice(-15))}`, { cause: e });
   }
  }
  // 追加の入口：端末Aで再認証し、確認メールの記録（リンク）を得る。
  async function startAddition(d, user, previousLink = null) {
   await openList(d);
   await openFlow(d.page);
   await d.page.click('#flow-next');
   await waitResend(d);
   return waitLink(user, previousLink);
  }
  const waitDialog = async (page, includes) => {
   try { await page.waitForFunction(t => (document.querySelector('#account-dialog-status')?.textContent || '').includes(t), includes); }
   catch { throw Error(`確認ダイアログの状態表示に「${includes}」が出ません: 実際=「${await page.locator('#dialog-body').textContent().catch(() => '(なし)')}」`); }
  };
  const storageClean = page => page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1'));
  const noSent = text => !/送信しました|送信済み|届きました/.test(text);

  // ---- 0. 配布の許可リスト・demoでは有効にならない ----
  {
   const product = await getText(base + '/'), mine = await getText(origin + '/'), asset = await getText(base + '/assets/account-view.js');
   const sources = html => [...html.matchAll(/<script src="([^"]+)">/g)].map(m => m[1]);
   check(asset.status === 200 && asset.headers['content-type'].startsWith('text/javascript') && asset.body.includes('/api/account/passkeys/') && /SemAccountView/.test(asset.body), '製品ホストは接続したaccount-view.jsを許可リスト経由で配布');
   check(sources(product.body).join() === sources(mine.body).join() && sources(mine.body).at(-1) === '/assets/authentication.js', '合成ホストのscript一覧が製品ホストの出力と一致（新しいJSファイルを増やさない）');
   check((await getText(base + '/api/account/passkeys/state')).status === 401, '製品ホスト（実認証）の鍵一覧は未ログインで401');
   const demoOrigin = new URL(reference.url()).origin;
   check((await getText(demoOrigin + '/assets/account-view.js')).status === 404 && (await getText(demoOrigin + '/assets/authentication.js')).status === 404, 'demo配置では製品UIのJS（account-view.js等）を配らない');
   check((await getText(demoOrigin + '/api/account/passkeys/state')).status === 404 && await postStatus(demoOrigin + '/api/account/passkeys/add-begin') === 404, 'demo配置ではパスキー追加・削除APIが有効にならない');
  }

  // ---- 1. 製品ホスト（SMTP未設定）：メール送信が使えない配置は503を「未設定」と表示し、保存も認証器要求もしない ----
  if (productPage) {
   const p = productPage;
   let begins = 0, gets = 0;
   const watch = r => { if (new URL(r.url()).pathname === '/api/account/passkeys/add-begin' && r.method() === 'POST') begins++; };
   p.on('request', watch);
   await p.addInitScript(() => { const orig = navigator.credentials.get.bind(navigator.credentials); navigator.credentials.get = (...a) => { console.log('SEM_ACCOUNT_PASSKEY_GET'); return orig(...a); }; });
   p.on('console', m => { if (m.text() === 'SEM_ACCOUNT_PASSKEY_GET') gets++; });
   await p.goto(base + '/#/account/passkeys');
   await p.waitForSelector('#add-passkey');
   await p.reload(); await p.waitForSelector('#add-passkey');
   await openFlow(p);
   await p.click('#flow-next');
   await p.waitForFunction(() => (document.querySelector('#account-flow-status')?.dataset.state) === 'error');
   const text = await statusText(p);
   check(text.includes('メール送信が未設定') && begins === 1 && gets === 0 && await p.locator('#flow-next').isEnabled(), '製品ホスト（SMTP未設定）の503はメール未設定と表示し、認証器を要求しない（再試行は可能）');
   check(await p.locator('.flow-steps .active').textContent() === '既存パスキー再認証' && await p.locator('#flow-resend,#passkey-name').count() === 0, '503では次の段階へ進めない');
   p.off('request', watch);
   await p.click('#cancel-account-flow'); await p.waitForSelector('#add-passkey');
  }

  // ---- 2. 正常系：端末Aで再認証→メール→リンク（端末B）→ボタンでconfirm→名前→作成→一覧→削除→最後の1本は削除不可 ----
  const mockAccount = async (me, key, stage) => {
   await reference.reload(); await reference.waitForFunction(() => typeof render === 'function' && typeof db === 'object');
   await reference.evaluate(a => { db.users = [{ Id: a.id, DisplayName: a.displayName, Email: a.email, IsAdmin: false, Profile: {} }]; current = a.id; db.SiteTheme = {}; db.MockSecurity ??= {}; db.MockSecurity[a.id] = { Recovery: false, Keys: [{ Id: 'key1', Name: '最初の鍵', CreatedAt: '2030-11-14T03:00:00Z' }] }; location.hash = '#/account/manage'; render(); }, { ...me, email: email(key) });
   await reference.waitForSelector('#add-passkey');
   await reference.click('#add-passkey'); await reference.waitForSelector('.flow-steps');
   for (let i = 0; i < stage; i++) { await reference.click('#flow-next'); await reference.waitForFunction(n => document.querySelectorAll('.flow-steps li')[n]?.classList.contains('active'), i + 1); }
  };
  const styles = (p, selectors, noWidth) => p.evaluate(([selectors, noWidth]) => selectors.map(s => { const e = document.querySelector(s); if (!e) return null; const c = getComputedStyle(e); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.borderRadius, c.backgroundColor, c.color, c.display, noWidth.includes(s) ? '' : Math.round(e.getBoundingClientRect().width)]; }), [selectors, noWidth || []]);
  // 実行中のproduct pageを、同じ段階のmock（demo）と4幅×明暗で比べる。
  async function compareFlow(p, label, selectors, noWidth) {
   for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
    for (const q of [reference, p]) await q.setViewportSize({ width, height: 900 });
    await appearanceReady(reference, scheme); await appearanceReady(p, scheme); await p.waitForTimeout(30);
    const mock = await styles(reference, selectors, noWidth), actual = await styles(p, selectors, noWidth);
    if (JSON.stringify(mock) !== JSON.stringify(actual)) console.error(`差分 ${label}（${width}px／${scheme}）\n mock=${JSON.stringify(mock)}\n 製品=${JSON.stringify(actual)}`);
    check(JSON.stringify(mock) === JSON.stringify(actual), `${label}が固定mockと同じ寸法・字体・配色（${width}px／${scheme}）`);
    check(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${label}の横はみ出しなし（${width}px／${scheme}）`);
   }
  }
  const common = ['.preview-page', '#app .panel', '#app h1', '.flow-steps', '.flow-steps li.active'];
  {
   const a = await client();
   await prepared(a, 'main');
   const me = await a.page.evaluate(async () => (await (await fetch('/api/auth/session', { cache: 'no-store' })).json()));
   await openList(a);
   check(JSON.stringify(await a.page.locator('#app tbody tr td:first-child').allTextContents()) === JSON.stringify(['最初の鍵']) && await a.page.locator('#account-delete-0').isDisabled(), '一覧は /api/account/passkeys/state のキー（名前・登録日時）から描画し、最後の1本は削除不可');
   check((await a.page.locator('#account-scope').textContent()) === 'パスキーの追加・削除とメールアドレスの変更には、パスキーでの本人確認とメールの確認が必要です。', 'マイアカウントの冒頭の説明は短く、利用者に要ること（パスキーでの本人確認とメールの確認）だけを示す');
   // ⑧ 古い入口（#/account/manage・トークンなしの #/account/passkeys）はマイアカウント（#/account）へ置き換わる（T62 PR-4）。
   //   一覧そのものの固定mockとの見た目比較は、統合画面になったため外した（Q60=A）。製品だけの検査（置き換え・幅・明暗・はみ出し・パスキー表）を行う。
   for (const hash of ['#/account/manage', '#/account/passkeys']) {
    await openList(a, hash);
    check(a.page.url().endsWith('/#/account') && await a.page.locator('#my-account-security #add-passkey').count() === 1 && await a.page.locator('#my-account-security table').count() === 1, `古い入口 ${hash} はマイアカウントへ置き換わり、パスキー表と追加がある`);
    for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
     await a.page.setViewportSize({ width, height: 900 }); await appearanceReady(a.page, scheme);
     check(await a.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `マイアカウントのパスキー表の横はみ出しなし（${hash}から。${width}px／${scheme}）`);
    }
   }
   await a.page.setViewportSize({ width: 1440, height: 900 });
   await openList(a);
   const before = await dbState('main');
   check(before.passkeys === 1 && before.additions.length === 0, '開始前：鍵1本・追加手続きなし');

   // 段階1（既存パスキー再認証）。mockの同じ段階と比べる。
   await openFlow(a.page);
   check(await a.page.locator('.flow-steps li').allTextContents().then(t => JSON.stringify(t) === JSON.stringify(['既存パスキー再認証', '保存済みメール再確認', '追加パスキー登録'])) && await a.page.locator('#flow-next').isEnabled() && await a.page.locator('#flow-expired,#passkey-name').count() === 0, '採用3段階の最初：実際に押せる再認証ボタン（デモの期限切れボタン・名前欄はなし）');
   await mockAccount(me, 'main', 0);
   await compareFlow(a.page, '追加フロー段階1', [...common, '#flow-next'], ['#flow-next']);
   await a.page.setViewportSize({ width: 1440, height: 900 });

   // 再認証（仮想認証器の実assertion）→メール確認待ち。成功と断定せず、再送で期限が延びない旨を出す。
   const tokensBefore = tokens.length;
   await a.page.click('#flow-next');
   await waitResend(a);
   const link1 = await waitLink('main');
   check(tokens.length === tokensBefore + 1 && new URL(link1).origin === origin && new URL(link1).hash.startsWith('#/account/passkeys?addition='), '再認証後に記録メールのリンク（公開Origin＋#/account/passkeys?addition=）');
   const waiting = await a.page.locator('#app').innerText();
   check(noSent(waiting) && waiting.includes('メールの到達はこの画面では確認できません') && waiting.includes('再送しても期限は延びません') && waiting.includes('リンクを開いただけでは確認されません'), '待機画面は送信成功を断定せず、再送で期限が延びない旨を表示');
   check(await a.page.locator('.flow-steps .active').textContent() === '保存済みメール再確認', '段階2（保存済みメール再確認）');
   await mockAccount(me, 'main', 1);
   await compareFlow(a.page, '追加フロー段階2', common, []);
   await a.page.setViewportSize({ width: 1440, height: 900 });
   const mid = await dbState('main');
   check(mid.additions.length === 1 && mid.additions[0].reauthenticated && !mid.additions[0].emailVerified && !mid.additions[0].completed, '再認証済み・メール未確認');
   // ③ メール確認前は作成できない（options・complete）
   const early = await api(a.page, 'add-options', {});
   check(early.status === 400 && (await dbState('main')).passkeys === 1, 'メール確認なしでは作成optionsを得られない');

   // 端末B：メールのリンクを開く。ここでは消費せず、URLからトークンを消す。ボタン操作でだけconfirm。
   const b = await device(a);
   await b.page.goto(link1);
   await b.page.waitForSelector('#flow-confirm');
   const token1 = tokens.at(-1);
   check(b.page.url() === origin + '/#/account/passkeys' && !b.page.url().includes(token1), 'リンクを開くとURLからトークンが消える（history.replaceState）');
   check(await b.page.evaluate(t => !document.documentElement.outerHTML.includes(t) && !location.href.includes(t) && !document.referrer.includes(t), token1), 'DOM・URL・referrerにトークンを残さない');
   check((await dbState('main')).additions[0].emailVerified === false && await b.page.locator('#flow-confirm').isEnabled(), 'リンクを開いただけでは確認しない（ボタンを待つ）');
   await b.page.reload();
   await b.page.waitForSelector('#add-passkey');
   check(await b.page.locator('#flow-confirm').count() === 0, '再読込ではトークンを復元しない');
   await b.page.goto(link1);
   await b.page.waitForSelector('#flow-confirm');
   check((await dbState('main')).additions[0].emailVerified === false, '読込だけではリンクを消費していない（もう一度開いて確認できる）');
   // 通信失敗ではリンクを失わず再試行できる
   await b.page.route('**/api/account/passkeys/add-confirm', r => r.abort());
   await b.page.click('#flow-confirm');
   await waitStatus(b.page, '通信できませんでした');
   check(await b.page.locator('#flow-confirm').isEnabled(), '確認の通信失敗は区別して表示し、再試行できる');
   await b.page.unroute('**/api/account/passkeys/add-confirm');
   await b.page.click('#flow-confirm');
   await b.page.waitForSelector('#passkey-name');
   check((await dbState('main')).additions[0].emailVerified === true && await b.page.locator('.flow-steps .active').textContent() === '追加パスキー登録', 'ボタン操作でメール確認（段階3へ）');
   check(await b.page.locator('#passkey-name').evaluate(e => e.maxLength === 60 && e.value === ''), '名前欄はmockと同じ（maxlength 60）で、デモ用の既定名を入れない');
   await mockAccount(me, 'main', 2);
   await compareFlow(b.page, '追加フロー段階3', [...common, '#flow-next', '#passkey-name', 'label:has(#passkey-name)'], ['#flow-next']);
   await b.page.setViewportSize({ width: 1440, height: 900 });
   // 名前が空では認証器を呼ばない
   await b.page.fill('#passkey-name', '   ');
   await b.page.click('#flow-next');
   await waitStatus(b.page, '1〜60文字');
   check(await credentials(b) === 0 && (await dbState('main')).passkeys === 1, '空の名前では認証器を要求せず保存もしない');
   // 作成（端末Bの仮想認証器の実attestation）
   const name = '合成ノートPC <b>B</b>';
   await b.page.fill('#passkey-name', name);
   await b.page.click('#flow-next');
   await b.page.waitForSelector('#account-notice');
   check(await b.page.locator('#app tbody tr').count() === 2, '作成後に一覧が2本になる');
   check(await b.page.locator('#app tbody tr:nth-child(2) td:first-child').textContent() === name && await b.page.locator('#app tbody tr b').count() === 0, '名前付きで一覧に出る（HTMLとして実行しない）');
   check(await b.page.locator('#app tbody tr:nth-child(2) td:nth-child(2)').textContent().then(t => /^\d{4}\/\d{2}\/\d{2} \d{2}:\d{2}$/.test(t)), '登録日時を表示');
   const noticeText = await b.page.locator('#account-notice').textContent();
   check(noSent(noticeText) && noticeText.includes('到達はこの画面では確認できません'), '完了の通知メールは「送信済み」と断定しない');
   check(await credentials(b) === 1 && await credentials(a) === 1 && (await dbState('main')).passkeys === 2, '端末Bに新しい資格情報1件・端末Aは1件・保存は2本');
   check((await dbState('main')).additions.some(x => x.completed), '追加手続きは完了済み');
   // ⑦ 追加の通知メール（記録）
   const mailAfterAdd = await mailOf('main');
   check(mailAfterAdd.subjects.filter(s => s === 'SEM パスキー追加の確認').length === 1 && mailAfterAdd.subjects.includes('SEM パスキーが追加されました'), '確認メールと追加の通知メールが記録される（宛先は合成アドレスのみ）');
   // 同じ認証器には作成できない（標準optionsの除外リスト）。端末Aは別のリンクでも作れない。
   // 端末A（元のページ）は待機のまま：手続きは進んでいるので再送は拒否され「最初から」へ案内する。
   await a.page.click('#flow-resend');
   await a.page.waitForSelector('#flow-restart');
   check((await statusText(a.page)).includes('最初からやり直してください'), '別の端末で完了済みの手続きは、元の画面の再送で無効と案内する');
   await a.page.click('#cancel-account-flow'); await a.page.waitForSelector('#add-passkey');
   await a.page.reload(); await a.page.waitForSelector('#add-passkey');
   check(await a.page.locator('#app tbody tr').count() === 2, '元の画面も再読込で最新の2本を表示');

   // 実暗号：追加した鍵でログインできる（端末Bでログアウト→ログイン）
   await clickLogout(b.page); await b.page.waitForSelector('#login-form');
   await b.page.fill('input[name=email]', email('main'));
   await b.page.click('#login-form button.primary');
   await signedIn(b.page);
   check((await b.page.locator('#signed-in-person').textContent()).includes('合成 追加者 main'), '追加した鍵（端末B）でパスキーログインできる（assertionの署名をIdentityが検証）');

   // 削除：端末A（鍵1）で本人確認し、紛失した扱いの新しい鍵（鍵2）を削除する。確認ダイアログ→delete-begin→assertion→delete-complete。
   await a.page.click('#account-delete-1');
   await a.page.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'パスキーを削除');
   const dialogText = await a.page.locator('#dialog-body').textContent();
   check(dialogText.includes(name) && await a.page.locator('#dialog-body b').count() === 0 && await a.page.locator('#modal-submit').isEnabled(), '削除確認は対象名を文字表示し、実際に押せる');
   check(noSent(dialogText) && dialogText.includes('到達はこの画面では確認できません') && !dialogText.includes('未接続'), '削除確認は実際の動作（本人確認→削除）を示し、送信済みと断定しない');
   await a.page.click('#cancel');
   await a.page.waitForFunction(() => !document.querySelector('#dialog').open);
   check((await dbState('main')).passkeys === 2, '確認を閉じただけでは削除しない');
   await a.page.click('#account-delete-1');
   await a.page.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'パスキーを削除');
   await a.page.click('#modal-submit');
   // 1段目：確認メールが送られ、メールのリンクでの確認が済むまで削除は完了しない
   await a.page.waitForFunction(() => document.querySelector('#modal-submit')?.textContent === '確認した、続けて本人確認');
   const delMail = await mailOf('main');
   check(!!delMail.deletionLink && delMail.subjects.includes('SEM パスキー削除の確認') && new URL(delMail.deletionLink).hash.startsWith('#/account/passkeys?deletion='), '削除を始めると確認メールが記録される（リンクは削除用）');
   check((await dbState('main')).passkeys === 2 && (await a.page.locator('#account-dialog-status').textContent()).includes('到達はこの画面では確認できません'), '確認前は鍵を消さず、到達を断定しない');
   await a.page.click('#modal-submit');
   await a.page.waitForFunction(() => (document.querySelector('#account-dialog-status')?.textContent || '').includes('まだ完了していません'));
   check((await dbState('main')).passkeys === 2 && await a.page.locator('#modal-submit').isEnabled(), 'メールのリンクを確認する前に続けると、まだ完了していないと表示して削除しない（412）');
   // メールのリンクは同じログインの別タブで開き、ボタンを押すまで確認しない
   const linkPage = await a.page.context().newPage();
   await linkPage.goto(delMail.deletionLink);
   await linkPage.waitForSelector('#flow-dconfirm');
   check(!(linkPage.url().includes('deletion=')) && (await linkPage.locator('#flow-text').textContent()).includes('ボタンを押すまで確認は行いません'), 'リンクを開いただけでは確認せず、トークンをURLから消す');
   check((await dbState('main')).passkeys === 2, 'リンクを開いただけでは削除されない');
   await linkPage.click('#flow-dconfirm');
   await linkPage.waitForSelector('#flow-dback');
   check((await linkPage.locator('#flow-text').textContent()).includes('まだ削除されていません'), '確認後は元の画面へ戻るよう案内し、ここでは削除しない');
   await linkPage.close();
   await a.page.click('#modal-submit');
   await a.page.waitForFunction(() => !document.querySelector('#dialog').open);
   await a.page.waitForFunction(() => document.querySelectorAll('#app tbody tr').length === 1);
   check((await dbState('main')).passkeys === 1 && await a.page.locator('#app tbody tr td:first-child').textContent() === '最初の鍵', '削除後に一覧が1本（鍵1）になり、保存も1本');
   check((await a.page.locator('#account-notice').textContent()).includes('削除しました'), '削除の完了を表示');
   check((await mailOf('main')).subjects.includes('SEM パスキーが削除されました'), '削除の通知メールが記録される');
   // 最後の1本：UIは無効、サーバーも拒否（409）
   check(await a.page.locator('#account-delete-0').isDisabled(), '最後の1本は削除ボタンが無効');
   const last = (await stateApi(a.page)).json.keys[0];
   const begun = await api(a.page, 'delete-begin', { ref: last.ref });
   const lastMail = await mailOf('main');
   const confirmed = await api(a.page, 'delete-confirm', { token: new URL(lastMail.deletionLink).hash.split('deletion=')[1] });
   check(confirmed.status === 200, '最後の1本でも、メールのリンクの確認までは進められる');
   const proof = await assertionFor(a.page, begun.json.options);
   const refused = await api(a.page, 'delete-complete', { proofId: begun.json.proofId, credential: proof });
   check(begun.status === 200 && refused.status === 409 && (await dbState('main')).passkeys === 1, '最後の1本はサーバーも削除を拒否する（409。本人確認の後でも）');
   // 削除済みの鍵（端末B）ではログインできない
   await clickLogout(b.page); await b.page.waitForSelector('#login-form');
   await b.page.fill('input[name=email]', email('main'));
   await b.page.click('#login-form button.primary');
   await b.page.waitForFunction(() => document.querySelector('#auth-status') && !document.querySelector('#auth-status').hidden && document.querySelector('#auth-status').textContent.length > 0);
   check(await b.page.locator('#signed-in-person').count() === 0, '削除した鍵（端末B）ではログインできない');
   check(await storageClean(a.page) && await storageClean(b.page), 'localStorage／sessionStorageへ追加・削除の情報を保存しない');
   // ログアウトでcontext共通のログインが終わったため、端末Aで入り直す
   await login(a, 'main'); await openList(a);
   // 一覧の定期読取（7.5秒）中でも、追加フローの入力を壊さない（フロー中は読取で再描画しない）
   await openFlow(a.page);
   const marker = await a.page.evaluate(() => { const e = document.querySelector('#flow-next'); e.dataset.marker = 'kept'; return true; });
   await a.page.waitForTimeout(8500);
   check(marker && await a.page.locator('#flow-next[data-marker=kept]').count() === 1, '追加フロー中は定期読取で画面を作り直さない');
   await a.page.click('#cancel-account-flow'); await a.page.waitForSelector('#add-passkey');
   check(await a.page.locator('#flow-next').count() === 0, '戻る操作でアカウント管理へ戻り、追加しない');
  }

  // ---- 3. UV必須：UVなしの認証器では再認証も作成も完了できない（サーバー側もUVなしを拒否） ----
  {
   const a = await client();
   await prepared(a, 'nouv');
   const mailsBefore = (await mailOf('nouv')).count;
   // 3-1 再認証：UVなし
   await setUv(a, false);
   await openList(a);
   await openFlow(a.page);
   await a.page.click('#flow-next');
   await waitStatus(a.page, '中断');
   check(await a.page.locator('#flow-next').isEnabled() && (await dbState('nouv')).additions.every(x => !x.reauthenticated) && (await mailOf('nouv')).count === mailsBefore, 'UVなしの認証器では再認証できず、メールも送らない（再試行は可能）');
   // optionsをUV不要へ書き換えてUVなしのassertionを作らせても、サーバーが拒否する
   await a.page.route('**/api/account/passkeys/add-begin', async route => { const response = await route.fetch(); const json = await response.json(); json.options.userVerification = 'discouraged'; await route.fulfill({ response, json }); });
   let reauthStatus = null;
   a.page.on('response', r => { if (new URL(r.url()).pathname === '/api/account/passkeys/add-reauth') reauthStatus = r.status(); });
   await a.page.click('#flow-next');
   await a.page.waitForSelector('#flow-restart');
   check(reauthStatus === 400 && (await dbState('nouv')).additions.every(x => !x.reauthenticated) && (await mailOf('nouv')).count === mailsBefore, 'UVなしのassertionはサーバーが拒否する（メールも送らない・手続きは無効）');
   await a.page.unroute('**/api/account/passkeys/add-begin');
   // 3-2 作成：UVありで再認証→リンク→端末B（UVなしへ切替）
   await setUv(a, true);
   await a.page.click('#flow-restart'); await a.page.waitForSelector('#flow-next');
   await a.page.click('#flow-next'); await waitResend(a);
   const link = await waitLink('nouv');
   const b = await device(a);
   await b.page.goto(link); await b.page.waitForSelector('#flow-confirm'); await b.page.click('#flow-confirm'); await b.page.waitForSelector('#passkey-name');
   await setUv(b, false);
   await b.page.fill('#passkey-name', 'UVなし端末');
   await b.page.click('#flow-next');
   await waitStatus(b.page, '中断');
   check(await credentials(b) === 0 && (await dbState('nouv')).passkeys === 1 && await b.page.locator('#flow-next').isEnabled(), 'UV必須のoptionsでUVなしの認証器は資格情報を作れず、保存されない（再試行は可能）');
   check(!(await mailOf('nouv')).subjects.includes('SEM パスキーが追加されました'), '拒否・失敗した追加では完了メールを記録しない');
   // 3-3 optionsをUV不要へ書き換え、UV機能の無い認証器で資格情報を作らせても、サーバーが拒否する（UV必須はサーバー側でも検査）
   const link2 = await startAddition(a, 'nouv', link);
   const c2 = await device(a, { uv: false, capable: false });
   await c2.page.goto(link2); await c2.page.waitForSelector('#flow-confirm'); await c2.page.click('#flow-confirm'); await c2.page.waitForSelector('#passkey-name');
   await c2.page.route('**/api/account/passkeys/add-options', async route => { const response = await route.fetch(); const json = await response.json(); json.authenticatorSelection = { ...(json.authenticatorSelection || {}), userVerification: 'discouraged' }; await route.fulfill({ response, json }); });
   let completeStatus = null;
   c2.page.on('response', r => { if (new URL(r.url()).pathname === '/api/account/passkeys/add-complete') completeStatus = r.status(); });
   await c2.page.fill('#passkey-name', 'UV機能なしの認証器');
   await c2.page.click('#flow-next');
   await waitStatus(c2.page, '登録を完了できませんでした');
   check(await credentials(c2) === 1 && completeStatus === 400 && (await dbState('nouv')).passkeys === 1, 'UVなしの資格情報はサーバーが拒否する（保存は1本のまま）');
   check(!(await mailOf('nouv')).subjects.includes('SEM パスキーが追加されました'), '拒否された追加では完了メールを記録しない');
  }

  // ---- 4. 再認証なし・メール確認なし・他人のトークンでは追加できない ----
  {
   const g = await client(), m = await client();
   await prepared(g, 'gate'); await prepared(m, 'misc');
   await openList(g);
   const begun = await api(g.page, 'add-begin', {});
   check(begun.status === 200 && (await dbState('gate')).additions[0].reauthenticated === false, '開始しただけ（再認証なし）');
   const junk = 'A'.repeat(43);
   const r1 = await api(g.page, 'add-options', {}), r2 = await api(g.page, 'add-confirm', { token: junk }), r3 = await api(g.page, 'add-complete', { credential: '{}', name: '合成' });
   check(r1.status === 400 && r2.status === 400 && r3.status === 400 && (await dbState('gate')).passkeys === 1, '再認証なしでは確認・作成options・完了のどれも通らない');
   const link = await startAddition(g, 'gate');
   const other = await api(m.page, 'add-confirm', { token: tokens.at(-1) });
   check(other.status === 400 && !(await dbState('gate')).additions.some(x => x.emailVerified), '他人のログインでは確認トークンを使えない');
   const early = await api(g.page, 'add-options', {});
   check(early.status === 400, '再認証済みでもメール確認なしでは作成optionsを得られない');
   await g.page.goto(link); await g.page.waitForSelector('#flow-confirm'); await g.page.click('#flow-confirm'); await g.page.waitForSelector('#passkey-name');
   check((await dbState('gate')).additions.some(x => x.emailVerified), '他人の試行で本人の確認リンクは失効しない（本人はボタンで確認できる）');
   // 通常セッション以外（未ログイン）では入れない
   const anon = await browser.newContext({ ignoreHTTPSErrors: true });
   try {
    const p = await anon.newPage(); await p.goto(origin + '/#/login'); await p.waitForSelector('#login-form');
    check((await api(p, 'add-begin', {})).status === 401 && (await stateApi(p)).status === 401, '未ログインではパスキー追加・一覧に入れない（401）');
   } finally { await anon.close(); }
  }

  // ---- 5. 確認リンクの二重使用・期限切れ・作成時間切れ ----
  {
   const a = await client();
   await prepared(a, 'reuse');
   const link = await startAddition(a, 'reuse');
   const b = await device(a);
   await b.page.goto(link); await b.page.waitForSelector('#flow-confirm'); await b.page.click('#flow-confirm'); await b.page.waitForSelector('#passkey-name');
   await b.page.goto(link); await b.page.waitForSelector('#flow-confirm');
   await b.page.click('#flow-confirm');
   await b.page.waitForSelector('#flow-restart');
   check((await statusText(b.page)).includes('使用済み') && (await dbState('reuse')).passkeys === 1, '確認リンクの二重使用は拒否され、「最初からやり直す」へ案内する');
   check(await b.page.locator('#flow-next,#passkey-name').count() === 0, '二重使用では作成へ進めない');
  }
  {
   const a = await client();
   await prepared(a, 'expire');
   const link = await startAddition(a, 'expire');
   const expired = await postStatus(`${origin}/fixture/account-passkey-expire?user=ap-expire&what=link`);
   check(expired === 200, '合成：追加手続き全体の期限だけを過去へ');
   const b = await device(a);
   await b.page.goto(link); await b.page.waitForSelector('#flow-confirm'); await b.page.click('#flow-confirm');
   await b.page.waitForSelector('#flow-restart');
   check((await statusText(b.page)).includes('期限切れ') && (await dbState('expire')).additions.every(x => !x.emailVerified), '期限切れの確認リンクは拒否される（確認済みにならない）');
   // 最初からやり直し→確認後に「作成できる時間」を過ぎる
   await b.page.click('#flow-restart'); await b.page.waitForSelector('#flow-next');
   const link2 = await startAddition(a, 'expire', link);
   await b.page.goto(link2); await b.page.waitForSelector('#flow-confirm'); await b.page.click('#flow-confirm'); await b.page.waitForSelector('#passkey-name');
   check(await postStatus(`${origin}/fixture/account-passkey-expire?user=ap-expire&what=registration`) === 200, '合成：作成できる時間だけを過去へ');
   await b.page.fill('#passkey-name', '期限切れの端末');
   await b.page.click('#flow-next');
   await b.page.waitForSelector('#flow-restart');
   check(await credentials(b) === 0 && (await statusText(b.page)).includes('期限切れ') && (await dbState('expire')).passkeys === 1, '作成できる時間を過ぎると認証器を呼ばず拒否される（保存されない）');
  }

  // ---- 6. 再送：全体期限が延びない・古いリンクは無効・回数上限 ----
  {
   const a = await client();
   await prepared(a, 'resend');
   const first = await startAddition(a, 'resend');
   const st1 = (await stateApi(a.page)).json.addition;
   check(st1.stage === 'email' && typeof st1.expiresAt === 'string', 'メール確認待ちの期限（expiresAt）');
   const expiresText = await a.page.locator('#flow-expires').textContent();
   let previous = first;
   for (let n = 1; n <= 3; n++) {
    await sleep(1150);
    await a.page.click('#flow-resend');
    previous = await waitLink('resend', previous);
    await waitStatus(a.page, '再送を依頼しました');
   }
   const st2 = (await stateApi(a.page)).json.addition;
   check(st2.expiresAt === st1.expiresAt && await a.page.locator('#flow-expires').textContent() === expiresText, '再送しても全体期限（expiresAt）が延びない');
   check((await statusText(a.page)).includes('期限は延びません') && noSent(await statusText(a.page)), '再送の表示は期限が延びないこと・到達が確認できないことを示す');
   check((await mailOf('resend')).subjects.filter(s => s === 'SEM パスキー追加の確認').length === 4, '最初の1通＋再送3回＝確認メール4通が記録される');
   await sleep(1150);
   await a.page.click('#flow-resend');
   await waitStatus(a.page, '再送の回数または間隔の上限');
   check((await mailOf('resend')).subjects.filter(s => s === 'SEM パスキー追加の確認').length === 4 && await a.page.locator('#flow-resend').isEnabled(), '再送の上限（3回）を超えると429を区別して表示し、メールを増やさない');
   const oldToken = new URL(first).hash.split('addition=')[1];
   const oldRejected = await api(a.page, 'add-confirm', { token: oldToken });
   check(oldRejected.status === 400 && !(await dbState('resend')).additions.some(x => x.emailVerified), '再送で古いリンクは無効になる');
   const b = await device(a);
   await b.page.goto(previous); await b.page.waitForSelector('#flow-confirm'); await b.page.click('#flow-confirm'); await b.page.waitForSelector('#passkey-name');
   check((await dbState('resend')).additions.some(x => x.emailVerified), '最新のリンクだけが確認できる');
  }

  // ---- 7. 失敗・取消・非対応の区別／重複する認証器 ----
  {
   const a = await client();
   await prepared(a, 'ui');
   await openList(a);
   await openFlow(a.page);
   // 取消（NotAllowedError）
   await a.page.evaluate(() => { window.__get = navigator.credentials.get.bind(navigator.credentials); navigator.credentials.get = () => Promise.reject(new DOMException('synthetic cancellation', 'NotAllowedError')); });
   await a.page.click('#flow-next');
   await waitStatus(a.page, '中断');
   check(await a.page.locator('#flow-next').isEnabled() && await a.page.locator('#flow-resend').count() === 0, '利用者の取消（NotAllowedError）は中断として区別し、再試行できる');
   await a.page.evaluate(() => { navigator.credentials.get = window.__get; });
   // 通信失敗
   await a.page.route('**/api/account/passkeys/add-begin', r => r.abort());
   await a.page.click('#flow-next');
   await waitStatus(a.page, '通信できませんでした');
   check(await a.page.locator('#flow-next').isEnabled(), '通信失敗は取消と別の文言で表示し、再試行できる');
   await a.page.unroute('**/api/account/passkeys/add-begin');
   // 非対応ブラウザー（同じログインの別page）
   const unsupported = await a.context.newPage();
   await unsupported.addInitScript(() => Object.defineProperty(window, 'PublicKeyCredential', { value: undefined }));
   await unsupported.goto(origin + '/#/account/passkeys');
   await unsupported.waitForSelector('#add-passkey');
   await openFlow(unsupported);
   check(await unsupported.locator('#flow-next').isDisabled() && (await statusText(unsupported)).includes('この環境ではパスキーを使えません'), '非対応ブラウザーでは再認証ボタンを無効にして案内する');
   await unsupported.close();
   // 同じ認証器（既に鍵を持つ端末A）には2本目を作れない（標準optionsの除外リスト）
   await a.page.click('#flow-next'); await waitResend(a);
   const link = await waitLink('ui');
   await a.page.goto(link); await a.page.waitForSelector('#flow-confirm'); await a.page.click('#flow-confirm'); await a.page.waitForSelector('#passkey-name');
   await a.page.fill('#passkey-name', '同じ端末');
   await a.page.click('#flow-next');
   await waitStatus(a.page, 'すでに登録されています');
   check(await credentials(a) === 1 && (await dbState('ui')).passkeys === 1 && await a.page.locator('#flow-next').isEnabled(), '既に鍵のある認証器には作成できず（InvalidStateError）、別の端末を案内する');
  }

  // ---- 8. 削除：一覧が古いとき（対象が既に無い／最後の1本）のサーバーの拒否を区別して表示 ----
  {
   const a = await client();
   await prepared(a, 'stale');
   await a.page.route('**/api/account/passkeys/state', async route => {
    const response = await route.fetch(); const json = await response.json();
    json.keys.push({ ref: 'f'.repeat(64), name: '存在しない鍵', createdAt: '2030-11-14T03:00:00+00:00' });
    await route.fulfill({ response, json });
   });
   await openList(a);
   check(await a.page.locator('#app tbody tr').count() === 2 && await a.page.locator('#account-delete-0').isEnabled(), '合成：一覧だけ2本（実際は1本）にした古い状態');
   await a.page.click('#account-delete-1');
   await a.page.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'パスキーを削除');
   await a.page.click('#modal-submit');
   await waitDialog(a.page, '見つかりません');
   check(await a.page.locator('#modal-submit').isDisabled() && (await dbState('stale')).passkeys === 1, '存在しない対象の削除はサーバーが404で拒否し、画面も区別して表示する');
   await a.page.keyboard.press('Escape');
   await a.page.waitForFunction(() => !document.querySelector('#dialog').open);
   await a.page.waitForTimeout(300);
   await a.page.click('#account-delete-0');
   await a.page.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'パスキーを削除');
   await a.page.click('#modal-submit');
   await a.page.waitForFunction(() => document.querySelector('#modal-submit')?.textContent === '確認した、続けて本人確認');
   const staleMail = await mailOf('stale');
   check((await api(a.page, 'delete-confirm', { token: new URL(staleMail.deletionLink).hash.split('deletion=')[1] })).status === 200, '合成：メールのリンクの確認まで進める');
   await a.page.click('#modal-submit');
   await waitDialog(a.page, '最後のパスキーは削除できません');
   check((await dbState('stale')).passkeys === 1 && await a.page.locator('#modal-submit').isDisabled(), '古い一覧から最後の1本を削除しようとしても、サーバーの409を区別して表示し削除しない');
   await a.page.unroute('**/api/account/passkeys/state');
   await a.page.keyboard.press('Escape');
   await a.page.waitForFunction(() => !document.querySelector('#dialog').open);
   await a.page.waitForFunction(() => document.querySelectorAll('#app tbody tr').length === 1);
   check(await a.page.locator('#account-delete-0').isDisabled(), '閉じると最新の一覧（1本・削除無効）へ更新する');
  }

  // ---- 9. 秘密値の非残存・外部通信・例外 ----
  for (const c of clients) {
   const text = c.logs.join('\n');
   check(!tokens.some(t => text.includes(t)) && !/attestationObject|clientDataJSON|rawId|publicKey|authenticatorData/.test(text), `consoleにトークン・credentialを出さない（client ${c.id}）`);
   check(c.errors.length === 0, `クライアント例外0（client ${c.id}）`);
   check(c.external.length === 0, `外部通信0（client ${c.id}）`);
  }
  check(!requestUrls.some(u => tokens.some(t => u.includes(t))), 'トークンをクエリ・パスへ載せるリクエストは0（本文だけ）');
  check(tokens.length >= 8, `実メールの代わりに記録した確認リンクを${tokens.length}件使用（合成宛先のみ）`);
  const finalHtml = (await Promise.all(clients.flatMap(c => c.context.pages()).map(async p => p.isClosed() ? '' : await p.evaluate(() => document.documentElement.outerHTML).catch(() => '')))).join('\n');
  check(!tokens.some(t => finalHtml.includes(t)), '各画面のDOMに確認トークンが残らない');
  console.log('パスキー追加・削除: 仮想認証器による実暗号検証を含め完了（実機・実メール・実SMTPは未確認）');
 } finally {
  for (const c of clients) await c.context.close().catch(() => {});
  await stop(fixture);
  fs.rmSync(root, { recursive: true, force: true });
 }
};
