'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// サービス管理 #/admin/users のアカウント表（閲覧専用）と、管理者が復旧を始める画面（WP05 PR④b）の実ブラウザー検査。
// SEM_FOCUSED_ADMIN_USERS=1 で product-authentication-browser.cjs から呼ぶ。
// 合成認証ホスト（SEM_ADMIN_USERS_FIXTURE=1。合成利用者・記録用メール送信器・製品の読み取り投影 AdminUsersReader と同じソース・製品UI配布物の静的配信）を別portで起動し、
// Chromiumの仮想認証器（CDP WebAuthn）で、管理者の再認証（assertion）と対象の新しいパスキー登録を実際にIdentityへ検証させる。実SMTP・実メール・実鍵は使わない。
// 確認できること／できないことは docs/ui/ADMIN-USERS-CONNECTION.ja.md に記す。
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), https = require('node:https'), http = require('node:http');

const PORT = (18810+PO);
const origin = `https://localhost:${PORT}`;
const addr = id => `${id}@example.invalid`;
const ADMIN = 'au-admin';
const target = key => 'au-user-' + key;
const sleep = ms => new Promise(r => setTimeout(r, ms));

function getText(url) {
 return new Promise((resolve, reject) => {
  const lib = url.startsWith('https:') ? https : http;
  lib.get(url, { rejectUnauthorized: false, timeout: 5000 }, r => { let body = ''; r.setEncoding('utf8'); r.on('data', d => body += d); r.on('end', () => resolve({ status: r.statusCode, headers: r.headers, body })); }).on('error', reject);
 });
}
function request(url, method) {
 return new Promise((resolve, reject) => {
  const lib = url.startsWith('https:') ? https : http;
  const q = lib.request(url, { method, rejectUnauthorized: false, timeout: 5000, headers: { 'Content-Length': 0 } }, r => { r.resume(); resolve(r.statusCode); });
  q.on('error', reject); q.end();
 });
}

module.exports = async function ({ browser, reference, base, check, appearanceReady, start, stop, ready, fixtureDll, webDll, productPage }) {
 console.log('サービス管理のアカウント表と復旧の開始: 合成認証ホスト（仮想認証器）');
 const report = check; check = (value, label) => { if (process.env.SEM_ADMIN_USERS_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };
 const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sem-admin-users-')), state = path.join(root, 'state');
 const fixture = start(fixtureDll, {
  SEM_AUTH_FIXTURE_DIRECTORY: state, SEM_AUTH_FIXTURE_PORT: String(PORT), SEM_AUTH_FIXTURE_RESUME: '0', SEM_AUTH_FIXTURE_TRUST_LOOPBACK: '1',
  SEM_ADMIN_USERS_FIXTURE: '1', SEM_JOIN_FIXTURE: '1', SEM_JOIN_FIXTURE_UI: path.dirname(webDll)
 });
 const clients = [], tokens = [], requestUrls = [], writes = [], bodies = [];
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
   page.on('console', m => c.logs.push(m.text()));
   page.on('pageerror', e => c.errors.push(e.message));
   page.on('request', r => { requestUrls.push(r.url()); if (!['GET', 'HEAD'].includes(r.method())) writes.push(`${r.method()} ${new URL(r.url()).pathname}`); });
   page.on('response', async r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/ui/admin/users') || p.startsWith('/api/admin/recovery/')) { try { bodies.push(await r.text()); } catch { /* 遷移で本文が取れない応答は対象外 */ } } });
   const cdp = await c.context.newCDPSession(page);
   await cdp.send('WebAuthn.enable');
   const authenticator = (await cdp.send('WebAuthn.addVirtualAuthenticator', { options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: uv, isUserVerified: uv, automaticPresenceSimulation: true } })).authenticatorId;
   return { page, cdp, authenticator };
  }
  async function client({ uv = true } = {}) {
   const id = nextClient++;
   const context = await browser.newContext({ ignoreHTTPSErrors: true, extraHTTPHeaders: { 'X-Forwarded-For': `203.0.117.${id}` } });
   await context.addInitScript(() => { const f = () => { if (document.documentElement) document.documentElement.dataset.showUnlisted = ''; }; f(); document.addEventListener('DOMContentLoaded', f); }); // 修正事項にない部品（復旧モード開始）は既定で非表示。機能の検査のためだけに表示する
   await context.addInitScript(() => { try { const g0 = Storage.prototype.getItem; Storage.prototype.getItem = function (k) { return k === 'sem.layout-mode' ? 'mobile' : g0.call(this, k); }; } catch {} }); // 既存の検査はハンバーガー前提（PC表示は menu-browser で確かめる）
   const external = [];
   await context.route('**/*', route => { const u = new URL(route.request().url()); if (u.hostname !== 'localhost') { external.push(u.hostname); return route.abort(); } return route.continue(); });
   const c = { id, context, logs: [], errors: [], external };
   Object.assign(c, await device(c, { uv }));
   clients.push(c);
   return c;
  }
  const credentials = async d => (await d.cdp.send('WebAuthn.getCredentials', { authenticatorId: d.authenticator })).credentials;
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
  const apiStatus = (d, p) => d.page.evaluate(async p => (await fetch(p, { credentials: 'same-origin', cache: 'no-store' })).status, p);
  async function openUsers(c) {
   await c.page.goto(origin + '/#/admin/accounts');
   await c.page.waitForSelector('#admin-accounts-slot table.account-table');
  }
  const rowOf = (c, id) => c.page.locator(`[data-account-row="${id}"]`);
  const openModal = async (c, id) => { await c.page.click(`#account-open-${id}`); await c.page.waitForSelector('#admin-users-recovery-state'); };
  const closeModal = async c => { await c.page.click('#dialog-close'); await c.page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').innerHTML === ''); };
  async function startReset(c, reason = '検査のための認証リセット') {
   await c.page.click('#account-start-recovery');
   await c.page.waitForSelector('#dialog-body [name=Reason]');
   await c.page.fill('#dialog-body [name=Reason]', reason);
   await c.page.check('#dialog-body [name=Confirmed]');
  }
  const submitReset = c => c.page.click('#modal-submit');
  async function waitResult(c) {
   try { await c.page.waitForSelector('#admin-users-result'); }
   catch (e) { throw Error('復旧の結果が表示されません: ' + (await c.page.locator('#dialog').innerText()).replace(/\s+/g, ' ').slice(0, 400)); }
  }
  const errorText = c => c.page.locator('#modal-error').textContent();
  const waitError = (c, text) => c.page.waitForFunction(t => document.querySelector('#modal-error')?.textContent.includes(t), text);
  const storageClean = c => c.page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1'));
  const recoveryCalls = [];
  const watchCalls = c => c.page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/admin/recovery/')) recoveryCalls.push(p.split('/').pop()); });
  const adminApi = (c, action, body) => c.page.evaluate(async ([action, body]) => {
   const token = (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
   const r = await fetch('/api/admin/recovery/' + action, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
   let json = null; try { json = await r.json(); } catch { /* 本文なし */ }
   return { status: r.status, json };
  }, [action, body]);
  async function apiStart(c, targetId, reason = '検査のための復旧開始') {
   return c.page.evaluate(async ([targetId, reason]) => {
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
    return { step: 'start', status: started.status, mailAccepted: started.json?.mailAccepted };
   }, [targetId, reason]);
  }

  // 管理者（全体管理者）を、全場面で共有する。
  const admin = await client();
  watchCalls(admin);
  await seedKey(admin, ADMIN);
  await loginAs(admin, ADMIN);

  // ---- 0. 配布の許可リスト・demoでは有効にならない ----
  {
   const product = await getText(base + '/'), asset = await getText(base + '/assets/admin-users-view.js');
   const sources = html => [...html.matchAll(/<script src="([^"]+)">/g)].map(m => m[1]);
   const mine = await getText(origin + '/');
   check(asset.status === 200 && asset.headers['content-type'].startsWith('text/javascript') && /SemAdminUsers/.test(asset.body), '製品ホストは新JSを許可リスト経由で配布');
   check(sources(product.body).join() === sources(mine.body).join() && sources(product.body)[0] === '/assets/admin-users-view.js' && sources(product.body).at(-1) === '/assets/authentication.js', '合成ホストのscript一覧が製品ホストの出力と一致');
   const demoOrigin = new URL(reference.url()).origin;
   check((await getText(demoOrigin + '/assets/admin-users-view.js')).status === 404, 'demo配置では新JSを配らない');
   check([404, 405].includes((await getText(demoOrigin + '/api/ui/admin/users')).status), 'demo配置では読み取り投影が有効にならない');
   check((await getText(base + '/assets/other-view.js')).status === 404, '許可リスト外のjsは配らない');
   check((await getText(base + '/api/ui/admin/users')).status === 401, '製品ホストでも未認証は401');
   check(!/localStorage|sessionStorage|console\./.test(asset.body.replace(/localStorage／sessionStorage/g, '')), '新JSは保存領域・consoleを使わない');
  }

  // ---- 1. 全体管理者以外・未ログインには表も読み取りAPIも出ない ----
  for (const [id, label] of [['au-plain', '一般利用者'], ['au-event', 'イベント管理者']]) {
   const U = await client(); await seedKey(U, id); await loginAs(U, id);
   check(await apiStatus(U, '/api/ui/admin/users') === 403 && await apiStatus(U, '/api/ui/admin/users/page/1') === 403 && await apiStatus(U, '/api/admin/recovery/state') === 403, `${label}は読み取りAPI・復旧状態APIとも403`);
   await U.page.goto(origin + '/#/admin/users');
   await U.page.waitForFunction(() => document.querySelector('#app h1')?.textContent === 'サービス管理を表示できません');
   check(await U.page.locator('#admin-users,table,[data-account-id]').count() === 0 && await U.page.locator('#header-drawer a[href="#/admin/service"]').count() === 0, `${label}にはアカウント表もメニュー項目も出ない`);
  }
  {
   const A = await client();
   await A.page.goto(origin + '/#/login'); await A.page.waitForSelector('#login-form');
   check(await apiStatus(A, '/api/ui/admin/users') === 401, '未ログインは401');
   await A.page.goto(origin + '/#/admin/users'); await A.page.waitForSelector('#login-form');
   check(await A.page.locator('#admin-users,table').count() === 0, '未ログインで #/admin/users を開いてもログイン画面だけ');
  }
  {
   const status = path => admin.page.evaluate(async ([p, method]) => (await fetch(p, { method, credentials: 'same-origin', cache: 'no-store', headers: method === 'POST' ? { 'X-CSRF-TOKEN': (await (await fetch('/api/auth/csrf')).json()).token } : {} })).status, path);
   check(await status(['/api/ui/admin/users', 'POST']) === 405 && await status(['/api/ui/admin/users?x=1', 'GET']) === 400 && await status(['/api/ui/admin/users/page/-1', 'GET']) === 400, '読み取りAPIはPOST拒否・query拒否・不正ページ拒否');
  }

  // ---- 1b. 新ルート #/admin/accounts（ユーザー一覧） ----
  for (const [id, label] of [['au-plain', '一般利用者'], ['au-event', 'イベント管理者']]) {
   const U = await client(); await seedKey(U, id); await loginAs(U, id);
   await U.page.goto(origin + '/#/admin/accounts');
   await U.page.waitForFunction(() => document.querySelector('#app h1')?.textContent === 'ユーザー一覧を表示できません');
   check(await U.page.locator('#admin-accounts-slot,#admin-users,table').count() === 0, `${label}には新ルートでもアカウント表が出ない`);
  }
  {
   const A = await client();
   await A.page.goto(origin + '/#/login'); await A.page.waitForSelector('#login-form');
   await A.page.goto(origin + '/#/admin/accounts'); await A.page.waitForSelector('#login-form');
   check(await A.page.locator('#admin-accounts-slot,table').count() === 0, '未ログインで #/admin/accounts を開いてもログイン画面だけ');
  }
  await admin.page.goto(origin + '/#/admin/accounts');
  await admin.page.waitForSelector('#admin-accounts-slot table.account-table');
  {
   const h1 = await admin.page.locator('#app h1').first().textContent();
   check(h1.trim() === 'ユーザー管理' && await admin.page.locator('#admin-accounts-slot tbody tr').count() === 100 && await admin.page.locator('#admin-users-next').isEnabled(), '全体管理者には新ルートで100件ずつの表が出る');
   await admin.page.click('#admin-users-next');
   await admin.page.waitForFunction(() => document.querySelectorAll('#admin-accounts-slot tbody tr').length > 0 && document.querySelector('#admin-users-prev:not([disabled])'));
   await admin.page.click('#admin-users-prev');
   await admin.page.waitForSelector('#admin-users-next:not([disabled])');
   await openModal(admin, 'au-plain');
   check(await admin.page.locator('#account-start-recovery').count() === 1, '新ルートの行から詳細と認証リセット開始が開ける');
   await closeModal(admin);
  }
  // 権限の編集モード（このページだけの下書き。サービス管理の編集モードとは別）
  {
   const pg = admin.page, posts = [];
   const watch = r => { if (r.method() === 'POST' && new URL(r.url()).pathname === '/api/ui/admin/users/roles') posts.push(r.postData()); };
   pg.on('request', watch);
   check(await pg.locator('#acct-roles-edit').count() === 1 && await pg.locator('[data-acct-role]').count() === 0, '編集モードに入る前は権限のチェックが出ない');
   await pg.click('#acct-roles-edit');
   await pg.waitForSelector('#acct-roles-save');
   check(await pg.locator('#acct-roles-save').isDisabled() && await pg.locator('#admin-users-next').isDisabled() && await pg.locator('[data-acct-role]').count() === 100, '編集中は変更がなければ保存できず、ページ送りは止まる');
   check(await pg.locator('[data-acct-role="au-priv"]').isDisabled() && await pg.locator('[data-acct-role="au-priv"]').evaluate(n => n.closest('td').textContent.includes('特権アカウントは全体管理権限')), '特権アカウントは権限を変更できず、理由を示す');
   await pg.locator('[data-acct-role="au-plain"]').check();
   check((await pg.locator('#acct-roles-state').textContent()).includes('権限の下書き 1件') && await pg.locator(`[data-account-row="au-plain"] [data-role-draft="grant"]`).count() === 1 && await pg.locator('#acct-roles-save').isEnabled() && posts.length === 0, '付与を下書きにしても、保存するまで送らない');
   await pg.click('#acct-roles-cancel');
   await pg.waitForSelector('#acct-roles-edit');
   check(await pg.locator('[data-acct-role],.acct-role').count() === 0 && (await rowOf(admin, 'au-plain').locator('td').nth(1).innerText()).replace(/\s+/g, ' ').trim() === 'ユーザー' && posts.length === 0, '取消で下書きを捨て、何も送らない');
   pg.off('request', watch);
  }

  // ---- 2. 全体管理者のアカウント表（閲覧専用） ----
  await openUsers(admin);
  {
   const heads = await admin.page.locator('#admin-users th').allTextContents();
   check(heads.join('|') === '表示名|権限|登録日時|最終ログイン日時' && await admin.page.locator('#admin-users h2').textContent() === 'ユーザー一覧', '4列（表示名・権限・登録日時・最終ログイン日時）');
   const rows = await admin.page.locator('#admin-users tbody tr').count();
   check(rows === 100 && await admin.page.locator('#admin-users-next').isEnabled() && await admin.page.locator('#admin-users-prev').isDisabled(), '100件ずつ表示し、次のページがある');
   const row = id => rowOf(admin, id);
   const cells = async id => (await row(id).locator('td').allTextContents()).map(s => s.replace(/\s+/g, ' ').trim());
   check((await cells(ADMIN))[1] === '全体管理者 ユーザー' && (await cells(ADMIN))[3] !== '不明' && (await cells(ADMIN))[3] !== '', '全体管理者のタグと、ログインした本人の最終ログイン（記録した日時）');
   { const t = (await cells('au-priv'))[1]; check(t === '特権アカウント 全体管理者 ユーザー', '特権アカウントのタグ ' + t); }
   check((await cells('au-event'))[1] === 'イベント管理者 ユーザー' && (await cells('au-plain'))[1] === 'ユーザー', 'イベント管理者・一般利用者のタグ');
   { const others = await admin.page.evaluate(id => [...document.querySelectorAll('#admin-users tbody tr')].filter(r => r.dataset.accountRow !== id && r.querySelector('td:nth-child(4)').textContent.trim() !== '不明').map(r => r.dataset.accountRow), ADMIN); check(others.every(x => ['au-event', 'au-plain'].includes(x)) && (await cells('au-priv'))[3] === '不明', 'このテストでログインした人（au-event・au-plain）だけが日時を持ち、一度もログインしていない人（特権など）は「不明」（作成日時などの推測で補わない） ' + others.join(',')); }
   const evil = row('au-evil');
   check(await evil.locator('.account-name').textContent() === '合成 <img src=x onerror=alert(1)> "evil"' && await admin.page.locator('#admin-users img').count() === 0, '表示名のHTMLは実行せず文字として表示');
   check(!(await admin.page.locator('#admin-users').innerHTML()).includes('@example.invalid') && await admin.page.locator('#admin-users button:not(#acct-roles-edit)').count() === 100 + 2, '表にメールを出さず、操作は表示名ボタン・前後ページ・権限の編集の入口だけ');
   // 次のページ（合成の一括行）と戻る。
   await admin.page.click('#admin-users-next');
   await admin.page.waitForFunction(() => document.querySelector('#admin-users tbody tr')?.dataset.accountRow?.startsWith('au-bulk-') || document.querySelectorAll('#admin-users tbody tr').length < 100);
   check(await admin.page.locator('#admin-users tbody tr').count() === 20 && await admin.page.locator('#admin-users-next').isDisabled() && await admin.page.locator('#admin-users-prev').isEnabled(), '2ページ目は残りだけで続きなし');
   await admin.page.click('#admin-users-prev');
   await admin.page.waitForSelector(`[data-account-row="${ADMIN}"]`);
   check(await admin.page.locator('#admin-users tbody tr').count() === 100, '前のページへ戻れる');
   // サービス管理は6つのページへ分かれた。旧ルート（#/admin/users）はサービス管理のページへ移り、設定項目はそれぞれのページに出る。
   await admin.page.goto(origin + '/#/admin/users'); await admin.page.waitForFunction(() => location.hash === '#/admin/common?f=site');
   check(await admin.page.locator('#admin-service-links,#admin-users table,[data-account-id],.invitation-admin-ledger').count() === 0, '旧ルートは共通設定の最初の項目へ移り、アカウント表・台帳は出さない');
   await admin.page.goto(origin + '/#/admin/accounts'); await admin.page.waitForSelector('.invitation-admin-ledger');
   check(await admin.page.locator('#admin-users-moved').count() === 0 && await admin.page.locator('.invitation-admin-ledger').count() === 1, 'ユーザー管理のページに招待リンク一覧（台帳）が出る');
   // 合成認証ホストにはプリセットのAPIが無いため、プリセット区画は0件ではなく読込失敗として示し、編集入口を出さない（実製品ホストでの動作は event-admin-browser.cjs で確認）。
   await admin.page.goto(origin + '/#/admin/presets'); try { await admin.page.waitForSelector('#admin-presets #retry-admin-presets'); } catch (e) { throw Error('プリセットページの描画: ' + (await admin.page.locator('#app').innerText()).replace(/\s+/g, ' ').slice(0, 1000)); }
   check(await admin.page.locator('#admin-presets #retry-admin-presets').count() === 1 && (await admin.page.locator('#admin-presets [role=alert]').textContent()).includes('0件という意味ではありません') && await admin.page.locator('#begin-site').count() === 0, 'プリセット区画は取得失敗を0件と偽らず、編集入口を出さない（合成ホストにAPIなし）');
   // プロフィールの追加設問も同様（共通設定のページ。合成認証ホストにAPIが無い）。読取失敗は区画だけの失敗表示で、他の区画を消さない。
   await admin.page.goto(origin + '/#/admin/common'); await admin.page.waitForSelector('#admin-profile-questions #retry-admin-profile-questions');
   check(await admin.page.locator('#admin-profile-questions #retry-admin-profile-questions').count() === 1 && (await admin.page.locator('#admin-profile-questions [role=alert]').textContent()).includes('0件という意味ではありません') && await admin.page.locator('#admin-profile-questions article,#add-profile-question').count() === 0 && await admin.page.locator('#admin-site-settings').count() === 1, 'プロフィールの追加設問区画は取得失敗を0件と偽らず、編集入口を出さず、他の区画を消さない（合成ホストにAPIなし）');
  }

  // ---- 3. 復旧が不可能な対象の入口は無効（特権・自分自身・停止中・メール未確認） ----
  {
   await openUsers(admin);
   const cases = [['au-priv', '運用者', '特権アカウント'], [ADMIN, '自分自身', '自分自身'], ['au-disabled', '復旧の再開始の対象ではありません', '停止中'], ['au-unconfirmed', 'メールアドレスが未確認', 'メール未確認']];
   for (const [id, text, label] of cases) {
    await openModal(admin, id);
    check(await admin.page.locator('#account-start-recovery').isDisabled() && (await admin.page.locator('#admin-users-recovery-reason').textContent()).includes(text), `${label}は復旧ボタンが無効で、理由の案内を出す`);
    if (id === ADMIN) check(!(await admin.page.locator('#dialog-body input[name=IsAdmin]').isDisabled()) && await admin.page.locator('#admin-role-save').isDisabled() && (await admin.page.locator('#admin-users-role-note').textContent()).includes('「承認待ちボックス」で承認して行います'), `${label}：権限は解除できる（変更するまで保存は無効。解除には確認が要る）`);
    else check(await admin.page.locator('#dialog-body input[name=IsAdmin]').isDisabled() && (await admin.page.locator('#admin-users-role-note').textContent()).includes('「承認待ちボックス」で承認して行います') && (await admin.page.locator('#admin-users-role-reason').textContent()).length > 0, `${label}：権限チェックは無効で理由を示し、アカウントの削除は承認待ちボックスの承認で行うと明示`);
    await closeModal(admin);
   }
   { // モーダルからの権限の付与・解除（一覧の「✎ 権限を編集」と同じ保存APIへ送る。合成認証ホストには権限APIが無いため、応答だけを差し替えて画面の送信内容と結果表示を確認する。実際の保存は製品ホストの検査が担当）
    const rolePosts = []; let mode = 'ok';
    await admin.page.route('**/api/ui/admin/users/roles', async route => {
     const body = JSON.parse(route.request().postData()); rolePosts.push(body);
     if (mode === 'ok') await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ users: body.changes.map(c => ({ id: c.userId, isAdmin: c.isAdmin })) }) });
     else await route.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
    });
    await openModal(admin, 'au-plain');
    const box = admin.page.locator('#dialog-body input[name=IsAdmin]');
    check(!(await box.isDisabled()) && !(await box.isChecked()) && await admin.page.locator('#admin-role-save').isDisabled() && await admin.page.locator('#admin-profile-page').count() === 1, 'モーダル：プロフィールへのリンクと権限の付与の入口がある（変更するまで保存は無効）');
    mode = 'ng'; await box.check(); await admin.page.click('#admin-role-save');
    await admin.page.waitForFunction(() => document.querySelector('#modal-error').textContent.length > 0);
    check(rolePosts.length === 1 && await admin.page.locator('#dialog').evaluate(d => d.open) && !(await admin.page.locator('#admin-role-save').isDisabled()), '保存に失敗したらモーダルを閉じず、理由を示して再試行できる');
    mode = 'ok'; await admin.page.click('#admin-role-save');
    await admin.page.waitForFunction(() => !document.querySelector('#dialog').open);
    check(rolePosts.length === 2 && rolePosts[1].changes.length === 1 && rolePosts[1].changes[0].userId === 'au-plain' && rolePosts[1].changes[0].expectedIsAdmin === false && rolePosts[1].changes[0].isAdmin === true && /権限を付与しました/.test(await admin.page.locator('#admin-users-notice').textContent()), 'モーダルの保存は1件の変更だけを送り、結果を一覧の通知に出す');
    await admin.page.unroute('**/api/ui/admin/users/roles');
   }
   await openModal(admin, 'au-priv');
   check((await admin.page.locator('#admin-users-role-reason').textContent()).includes('全体管理権限の解除・付与ができません') && (await admin.page.locator('#admin-users-role-note').textContent()).includes('「承認待ちボックス」で承認して行います'), '特権アカウントは権限の解除・付与ができず、アカウントの削除は承認待ちボックスの承認で行うと明示');
   await closeModal(admin);
   const before = recoveryCalls.length;
   // 無効なボタンを強制的に押しても、復旧APIを呼ばない。
   await openModal(admin, 'au-priv');
   await admin.page.evaluate(() => document.querySelector('#account-start-recovery').click());
   check(await admin.page.locator('#dialog-body [name=Reason]').count() === 0 && recoveryCalls.length === before, '無効ボタンの強制クリックでも確認画面へ進まず、復旧APIを呼ばない');
   await closeModal(admin);
  }

  // ---- 4. 理由・確認の入力検査（送信前。復旧APIを呼ばない） ----
  {
   await openModal(admin, target('layout'));
   check(await admin.page.locator('#account-start-recovery').isEnabled() && (await admin.page.locator('#admin-users-recovery-state').textContent()).includes('有効'), '対象にできる利用者は復旧ボタンが有効');
   check(await admin.page.locator('#admin-profile-page').isEnabled(), 'プロフィールは閲覧専用のページ入口だけ（編集機能なし）');
   const before = recoveryCalls.length;
   await admin.page.click('#account-start-recovery');
   await admin.page.waitForSelector('#dialog-body [name=Reason]');
   check(await admin.page.locator('#dialog-title').textContent() === '認証リセットの追加確認' && await admin.page.locator('#cancel').isVisible(), '固定mockと同じ追加確認の見出しとキャンセル');
   await admin.page.fill('#dialog-body [name=Reason]', 'ab');
   await admin.page.evaluate(() => document.querySelector('#modal-form').requestSubmit?.() ?? document.querySelector('#modal-submit').click());
   check(recoveryCalls.length === before, '理由が短すぎても復旧APIを呼ばない');
   await admin.page.fill('#dialog-body [name=Reason]', '検査のための理由');
   await admin.page.evaluate(() => { const f = document.querySelector('#modal-form'); f.onsubmit(new Event('submit', { cancelable: true })); });
   check((await errorText(admin)).includes('確認のチェック') && recoveryCalls.length === before, '確認チェックが無ければ復旧APIを呼ばない');
   // 入力中（フロー中）は、定期読取・フォーカス復帰で画面を作り直さない（入力と表の要素を保持）。
   await admin.page.fill('#dialog-body [name=Reason]', '入力中の理由');
   await admin.page.evaluate(() => { document.querySelector('#admin-users').dataset.marker = 'kept'; window.dispatchEvent(new Event('focus')); });
   await admin.page.waitForTimeout(8200);
   check(await admin.page.locator('#dialog-body [name=Reason]').inputValue() === '入力中の理由' && await admin.page.locator('#admin-users[data-marker=kept]').count() === 1 && await admin.page.locator('#dialog').evaluate(d => d.open), '入力中は定期読取・フォーカス復帰で入力も表も作り直さない');
   // 取消・Escape・背景・×は未送信の理由を破棄し、何も変更しない。
   for (const how of ['cancel', 'escape', 'backdrop', 'x']) {
    if (how !== 'cancel') { await openModal(admin, target('layout')); await admin.page.click('#account-start-recovery'); await admin.page.waitForSelector('#dialog-body [name=Reason]'); }
    await admin.page.fill('#dialog-body [name=Reason]', '未送信の理由');
    if (how === 'cancel') await admin.page.click('#cancel');
    else if (how === 'escape') await admin.page.keyboard.press('Escape');
    else if (how === 'backdrop') await admin.page.evaluate(() => { const d = document.querySelector('#dialog'); d.dispatchEvent(new MouseEvent('click', { bubbles: true })); });
    else await admin.page.click('#dialog-close');
    await admin.page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').innerHTML === '');
    check(recoveryCalls.length === before && (await stateOf(target('layout'))).operations.length === 0 && await admin.page.locator('#dialog-body').innerHTML() === '', `取消方式（${how}）：未送信の理由を破棄し、復旧APIを呼ばず、何も変更しない`);
   }
   check((await stateOf(target('layout'))).enabled === true, '入力だけでは対象の状態が変わらない');
  }

  // ---- 5. 復旧の開始（管理者の実assertion）→ 旧キー・旧セッションの失効 → メール → 状態 → 再送 → 取消 → 再開始 ----
  {
   const id = target('main');
   const T = await client(), oldDevice = await client();
   await seedKey(T, id); await loginAs(T, id);
   for (const c of await credentials(T)) await oldDevice.cdp.send('WebAuthn.addCredential', { authenticatorId: oldDevice.authenticator, credential: c });
   const before = await stateOf(id);
   check(before.enabled && before.passkeys === 1 && before.invitations === 0 && await apiStatus(T, '/api/auth/session') === 200, '開始前：有効・鍵1・対象者は通常ログイン中');
   await openUsers(admin);
   await openModal(admin, id);
   const writesBefore = writes.length;
   await startReset(admin, '検査のための認証リセット');
   check(await admin.page.locator('#modal-submit').textContent() === '認証をリセットして即時実行', '実行ボタン');
   await submitReset(admin);
   await waitResult(admin);
   const done = await admin.page.locator('#dialog-body').textContent();
   check(done.includes('復旧を開始しました。対象の保存済みメールへ復旧リンクを送りました（到達は確認できません）。') && done.includes('旧パスキーはすべて削除され') && done.includes('取り消しても旧パスキーやログインは戻りません'), '成功は断定しすぎず、旧キー・ログインの失効と取消しても戻らないことを説明');
   const link = await waitLink(id);
   const s1 = await stateOf(id);
   check(s1.enabled === false && s1.passkeys === 0 && s1.emailConfirmed === true && s1.stamp !== before.stamp && s1.operations.length === 1 && s1.operations[0].status === 'Pending' && s1.operations[0].mode === 'Administrator', '開始：旧キー全削除・アカウント停止・stamp更新・復旧行 Pending');
   check(s1.id === before.id && s1.isAdmin === false && s1.displayName === before.displayName && s1.emailMatches, 'ID・役割・表示名・メールは保持');
   check(await apiStatus(T, '/api/auth/session') === 401 && await apiStatus(T, '/api/ui/events') === 401, '対象の旧セッションは失効（次の要求で401）');
   check((await mailOf(id)).subjects.length === 1 && new URL(link).hash.startsWith('#/account/recovery?token='), '復旧リンクのメールは対象宛に1通（合成の記録用送信器）');
   check(writes.slice(writesBefore).every(w => w.startsWith('POST /api/admin/recovery/') || w === 'POST /api/auth/csrf'), '書込みは復旧APIのPOSTだけ（他の設定・下書きに触れない）');
   check(await admin.page.evaluate(t => !document.documentElement.outerHTML.includes(t) && !location.href.includes(t), tokens.at(-1)) && !(await admin.page.locator('#dialog-body').textContent()).includes(addr(id)), '画面・URLにトークンもメールも出ない');
   // 旧キーだけでは入れない（実assertionをサーバーが拒否／停止中）。
   await oldDevice.page.goto(origin + '/#/login'); await oldDevice.page.waitForSelector('#login-form');
   // メール指定のoptionsは宛先の状態を示さない（停止中でも200）。拒否は最終のloginだけ：旧キーのassertionを送ってもセッションは出ない。
   const oldKeyIds = (await credentials(oldDevice)).map(k => k.credentialId.replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, ''));
   check(oldKeyIds.length >= 1, '旧キーが認証器にある');
   const oldLogin = await oldDevice.page.evaluate(async ([email, ids]) => {
    const csrf = async () => (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
    const post = async (action, body) => fetch('/api/auth/' + action, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': await csrf() }, body: JSON.stringify(body) });
    const r = await post('login-options', { email });
    const options = await r.json().catch(() => ({}));
    if (!r.ok || !options.challenge) return { options: r.status };
    options.allowCredentials = ids.map(id => ({ type: 'public-key', id }));
    const assertion = await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options) });
    const login = await post('login', { credential: JSON.stringify(assertion.toJSON()) });
    return { options: r.status, login: login.status, session: (await fetch('/api/auth/session', { cache: 'no-store' })).status };
   }, [addr(id), oldKeyIds]);
   check(oldLogin.options === 200 && oldLogin.login >= 400 && oldLogin.session === 401, '停止中の対象は、旧キーを持つ端末でもloginで拒否され、optionsは有無を示さない: ' + JSON.stringify(oldLogin));

   // 閉じると一覧が更新され、再読込しても復旧は取り消されない。
   await admin.page.click('#modal-submit');
   await admin.page.waitForFunction(() => !document.querySelector('#dialog').open);
   await admin.page.reload(); await admin.page.waitForSelector('#admin-users table.account-table');
   check((await stateOf(id)).operations[0].status === 'Pending', '再読込しても復旧は取り消されない（即時操作）');
   await openModal(admin, id);
   const stateLine = await admin.page.locator('#admin-users-recovery-state').textContent();
   check(stateLine.includes('復旧リンク送信済み・本人の確認待ち') && stateLine.includes('停止中') && await admin.page.locator('#account-start-recovery').isDisabled() && await admin.page.locator('#account-recovery-resend').isEnabled() && await admin.page.locator('#account-recovery-cancel').isEnabled(), '進行中の復旧の状態を表示し、再開始は不可・再送と取消を提供');
   const apiState = (await admin.page.evaluate(async () => (await (await fetch('/api/admin/recovery/state', { cache: 'no-store' })).json()))).operations.find(o => o.targetId === id);
   // 再送：管理者の再認証→トークンだけ入れ替え、期限は延ばさない。
   await sleep(1500); // 送信の最短間隔（検査用に1秒へ緩めている）を過ぎてから行う。
   await admin.page.click('#account-recovery-resend');
   await admin.page.waitForFunction(() => document.querySelector('#admin-users-dialog-status')?.textContent.includes('再送しました'));
   const link2 = await waitLink(id, link);
   const apiState2 = (await admin.page.evaluate(async () => (await (await fetch('/api/admin/recovery/state', { cache: 'no-store' })).json()))).operations.find(o => o.targetId === id);
   check(link2 !== link && apiState2.expiresAt === apiState.expiresAt && (await mailOf(id)).subjects.length === 2, '再送：リンクは入れ替わり（旧リンクは無効）、期限は延びない、メールは2通目');
   check((await admin.page.locator('#admin-users-dialog-status').textContent()).includes('期限は延びていません'), '再送の結果に「期限は延びない」を明示');
   // 取消：取り消しても旧キーは戻らず、アカウントは停止のまま。
   await admin.page.click('#account-recovery-cancel');
   await admin.page.waitForSelector('#dialog-title:text("復旧の取り消し")');
   check((await admin.page.locator('#dialog-body').textContent()).includes('旧パスキーとログインは戻らず、アカウントは停止のままです'), '取消の前に、取り消しても旧キーは戻らないことを明示');
   await admin.page.click('#modal-submit');
   await admin.page.waitForFunction(() => document.querySelector('#admin-users-recovery-state')?.textContent.includes('復旧は取り消されました'));
   const s2 = await stateOf(id);
   check(s2.operations[0].status === 'Cancelled' && s2.enabled === false && s2.passkeys === 0 && !s2.operations[0].hasToken, '取消：旧キーは戻らず、アカウントは停止のまま、トークンは無効');
   check(await admin.page.locator('#account-start-recovery').isEnabled() && await admin.page.locator('#account-recovery-resend').count() === 0, '取消後は再開始できる（再送・取消は出ない）');
   // 再開始（同じ行を更新）。送信の最短間隔（検査用に1秒へ緩めている）を過ぎてから行う。
   await sleep(1500);
   await startReset(admin, '取消後の再開始');
   await submitReset(admin);
   await waitResult(admin);
   const link3 = await waitLink(id, link2);
   const s3 = await stateOf(id);
   check(link3 !== link2 && s3.operations.length === 1 && s3.operations[0].status === 'Pending' && s3.enabled === false, '取消後の再開始：新しいリンク・同じ行・Pending');
   await admin.page.click('#modal-submit');
   await admin.page.waitForFunction(() => !document.querySelector('#dialog').open);
  }

  // ---- 6. 失敗の区別（通信失敗・429・503・認証器の中断・UVなし・対象にできない） ----
  {
   const id = target('resend');
   await openUsers(admin);
   const reqFor = (pattern, handler) => admin.page.route(pattern, handler);
   const json = (status, body) => route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
   const attempt = async (setup, text, label, { dismiss = true } = {}) => {
    await openModal(admin, id);
    await startReset(admin, '検査のための失敗確認');
    await setup();
    await submitReset(admin);
    await waitError(admin, text);
    check(await admin.page.locator('#modal-submit').isEnabled() && await admin.page.locator('#dialog-body [name=Reason]').inputValue() === '検査のための失敗確認' && (await stateOf(id)).enabled === true, `${label}：区別して表示し、入力を保ったまま再試行できる（対象は変更されない）`);
    if (dismiss) await closeModal(admin);
   };
   await attempt(() => reqFor('**/api/admin/recovery/begin', r => r.abort()), '通信できませんでした', '通信失敗（begin）');
   await admin.page.unroute('**/api/admin/recovery/begin');
   await attempt(() => reqFor('**/api/admin/recovery/begin', json(429, { error: 'x' })), '操作が多すぎます', '429');
   await admin.page.unroute('**/api/admin/recovery/begin');
   await attempt(() => reqFor('**/api/admin/recovery/begin', json(503, { error: 'x' })), 'メール送信が未設定', '503（メール未設定）');
   await admin.page.unroute('**/api/admin/recovery/begin');
   // 認証器の中断（UV失敗＝NotAllowedError）。管理者のUV失敗はサーバーに届かず、復旧は始まらない。
   await attempt(async () => { await admin.cdp.send('WebAuthn.setUserVerified', { authenticatorId: admin.authenticator, isUserVerified: false }); }, '本人確認を中断しました', '認証器の取消（NotAllowedError）');
   await admin.cdp.send('WebAuthn.setUserVerified', { authenticatorId: admin.authenticator, isUserVerified: true });
   // UVなしのassertion（optionsをUV不要へ書き換え、UV不可の認証器）はサーバーが拒否する。
   await attempt(async () => {
    await admin.page.route('**/api/admin/recovery/begin', async route => { const r = await route.fetch(); const j = await r.json(); j.options.userVerification = 'discouraged'; await route.fulfill({ response: r, json: j }); });
    await admin.cdp.send('WebAuthn.setUserVerified', { authenticatorId: admin.authenticator, isUserVerified: false });
   }, '再認証が通らなかった', 'UVなしのassertion（サーバーが拒否。理由は区別しない）');
   await admin.page.unroute('**/api/admin/recovery/begin');
   await admin.cdp.send('WebAuthn.setUserVerified', { authenticatorId: admin.authenticator, isUserVerified: true });
   check((await stateOf(id)).operations.length === 0 && (await stateOf(id)).passkeys === 0, '失敗した試行ではどれも復旧行を作らない');
   // startの通信失敗は「結果が不明」として、復旧が始まっている可能性を示す（成功にも失敗にも断定しない）。
   await openModal(admin, target('nouv'));
   await startReset(admin);
   await admin.page.route('**/api/admin/recovery/start', r => r.abort());
   await submitReset(admin);
   await waitError(admin, '結果を確認できませんでした');
   check((await errorText(admin)).includes('復旧が始まっている可能性'), '確定要求の通信失敗は、結果不明（始まっている可能性）として示す');
   await admin.page.unroute('**/api/admin/recovery/start');
   await closeModal(admin);
   // 開いた後に対象が復旧中になった（同じ拒否）：UIは対象にできない旨を示す。
   const racer = target('cancel');
   await openModal(admin, racer);
   await startReset(admin);
   const r = await apiStart(admin, racer);
   check(r.step === 'start' && r.status === 200, '競合の準備：別経路で同じ対象の復旧を先に開始');
   await submitReset(admin);
   await waitError(admin, '復旧の対象にできません');
   check((await stateOf(racer)).operations.length === 1, '対象にできない（理由を区別しない同一の拒否）旨を示し、二重に開始しない');
   await closeModal(admin);
  }

  // ---- 7. 開始された復旧を、④aの本人側画面で完了し、新しいパスキーでログインする ----
  {
   const id = target('complete');
   const T = await client(); await seedKey(T, id);
   await openUsers(admin);
   await openModal(admin, id);
   await startReset(admin, '本人側の画面で完了するための開始');
   await submitReset(admin);
   await waitResult(admin);
   const link = await waitLink(id);
   await closeModal(admin);
   const R = await client();
   await R.page.goto('about:blank'); await R.page.goto(link);
   await R.page.waitForSelector('#recovery-state[data-state=confirm]');
   // 復旧中の限定セッション（confirm後）では、管理者の読み取り投影に入れない。
   await R.page.click('#recovery-confirm');
   await R.page.waitForSelector('#recovery-state[data-state=passkey]');
   check(await apiStatus(R, '/api/ui/admin/users') === 401 && await apiStatus(R, '/api/admin/recovery/state') === 401, '復旧用の限定セッションでは、アカウント表のAPIにも復旧管理APIにも入れない');
   await R.page.click('#recovery-passkey');
   await R.page.waitForSelector('#login-notice');
   await R.page.fill('input[name=email]', addr(id));
   await R.page.click('#login-form button.primary');
   await signedIn(R.page);
   const done = await stateOf(id);
   check((await R.page.locator('#signed-in-person').textContent()).includes('合成 対象 complete') && done.enabled && done.passkeys === 1 && done.operations[0].status === 'Completed', '開始した復旧を本人側の画面で完了し、新しいパスキーで実際にログインできる');
   check(await apiStatus(R, '/api/ui/admin/users') === 403, '復旧後の本人は一般利用者のまま（アカウント表のAPIは403）');
   // 完了後の一覧では、対象は有効に戻っている。
   await openUsers(admin);
   await openModal(admin, id);
   check((await admin.page.locator('#admin-users-recovery-state').textContent()).startsWith('状態：有効') && await admin.page.locator('#account-start-recovery').isEnabled(), '完了後は有効に戻り、復旧の記録（Completed）は進行中として表示しない');
   await closeModal(admin);
  }

  // ---- 8. 固定mockとの見た目（4幅×明暗）：アカウント表・閲覧モーダル・追加確認モーダル ----
  {
   await openUsers(admin);
   const refOrigin = new URL(reference.url()).origin;
   await reference.goto(refOrigin + '/#/'); await reference.reload();
   await reference.evaluate(() => { login('u3'); location.hash = '#/admin/users'; render(); });
   await reference.waitForSelector('[data-account-id]');
   const geometry = (p, dialogStage) => p.evaluate(stage => {
    const st = (e, dims) => { if (!e) return null; const c = getComputedStyle(e); return [c.fontFamily, c.fontSize, c.fontWeight, c.lineHeight, c.padding, c.margin, c.borderRadius, c.borderTopWidth, c.backgroundColor, c.color, c.display, dims ? Math.round(e.getBoundingClientRect().width) : '']; };
    const q = (root, s, dims) => st(root.querySelector(s), dims);
    if (stage === 'table') {
     const panel = document.querySelector('#admin-users') || [...document.querySelectorAll('#app > section')].find(s => s.querySelector('h2')?.textContent === 'ユーザーアカウント');
     return { panel: st(panel, true), h2: q(panel, 'h2'), note: q(panel, 'p.tiny.muted'), wrap: q(panel, '.table-wrap', true), table: q(panel, 'table.account-table'), th: q(panel, 'th'), td: q(panel, 'td'), name: q(panel, '.account-name'), tags: q(panel, '.role-tags'), badge: q(panel, '.badge') };
    }
    const d = document.querySelector('#dialog');
    const common = { dialog: st(d, true).filter((_, i) => i !== 5) /* 縦位置のautoマージンは内容の高さに依存するため除く */, title: q(d, '#dialog-title'), close: q(d, '#dialog-close'), submit: q(d, '#modal-submit'), error: q(d, '#modal-error') };
    if (stage === 'view') return { ...common, fieldset: q(d, 'fieldset', true), legend: q(d, 'legend'), h3: q(d, 'fieldset h3'), tags: q(d, '.role-tags'), badge: q(d, '.badge'), profile: q(d, '#admin-profile-page'), start: q(d, '#account-start-recovery'), tiny: q(d, '.tiny.muted'), label: q(d, 'label.inline'), checkbox: q(d, 'input[type=checkbox]') };
    return { ...common, notice: q(d, '.notice'), caption: q(d, '.compact-caption'), required: q(d, '.field-status.required'), textarea: q(d, 'textarea', true), cancel: q(d, '#cancel'), inline: q(d, 'label.inline'), tiny: q(d, '.tiny.muted') };
   }, dialogStage);
   const compare = async (stage, label, width, scheme) => {
    if (stage === 'table') { // Q60=A：ユーザー一覧は権限の編集の操作列を持ち、固定mockと食い違ってよい。製品だけの検査（はみ出し・表が画面内）に置き換える
     check(await admin.page.evaluate(() => { const t = document.querySelector('#admin-users table.account-table'), r = t.closest('.table-wrap').getBoundingClientRect(); return !!t && r.left >= 0 && r.right <= innerWidth + 1; }), `${label}の表が画面内に収まる（${width}px／${scheme}）`);
     check(await admin.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${label}の横はみ出しなし（${width}px／${scheme}）`);
     return;
    }
    const mock = await geometry(reference, stage), actual = await geometry(admin.page, stage);
    for (const key of Object.keys(mock)) if (JSON.stringify(mock[key]) !== JSON.stringify(actual[key])) console.error(`差分 ${key}（${label}・${width}px／${scheme}）\n mock=${JSON.stringify(mock[key])}\n 製品=${JSON.stringify(actual[key])}`);
    check(JSON.stringify(mock) === JSON.stringify(actual), `${label}が固定mockと同じ寸法・字体・配色（${width}px／${scheme}）`);
    check(await admin.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${label}の横はみ出しなし（${width}px／${scheme}）`);
   };
   // 同じ位置づけの対象（一般利用者・有効）をmockと製品で開く。
   for (const [stage, label] of [['table', 'アカウント表'], ['view', '閲覧モーダル（プロフィール／権限／復旧）'], ['reset', '認証リセットの追加確認']]) {
    if (stage !== 'table') {
     await admin.page.click(`#account-open-${target('layout')}`); await admin.page.waitForSelector('#admin-users-recovery-state');
     await reference.evaluate(() => document.querySelector('[data-account-id=u1]').click());
     if (stage === 'reset') { await admin.page.click('#account-start-recovery'); await reference.click('#account-start-recovery'); await admin.page.waitForSelector('#dialog-body [name=Reason]'); }
    }
    for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
     for (const p of [reference, admin.page]) await p.setViewportSize({ width, height: 900 });
     await appearanceReady(reference, scheme); await appearanceReady(admin.page, scheme); await admin.page.mouse.move(1, 1); await reference.mouse.move(1, 1); await admin.page.waitForTimeout(stage === 'table' ? 50 : 400);
     for (const p of [admin.page, reference]) await p.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' && a.playState !== 'pending')); // 色遷移の完了を条件待ち
     await compare(stage, label, width, scheme);
    }
    if (stage !== 'table') { await closeModal(admin); await reference.evaluate(() => document.querySelector('#dialog').close()); }
   }
   for (const p of [reference, admin.page]) await p.setViewportSize({ width: 1280, height: 900 });
   await appearanceReady(admin.page, 'light'); await appearanceReady(reference, 'light');
  }

  // ---- 9. 秘密値の非残存・外部通信・例外 ----
  check(await storageClean(admin), 'localStorage／sessionStorageへ何も保存しない');
  const allBodies = bodies.join('\n');
  check(!allBodies.includes('@example.invalid') && !tokens.some(t => allBodies.includes(t)) && !/passwordHash|securityStamp|credentialId|publicKey|tokenHash/i.test(allBodies), '読み取り投影・復旧状態の応答にメール・トークン・ハッシュ・鍵情報が含まれない');
  for (const c of clients) {
   const text = c.logs.join('\n');
   check(!tokens.some(t => text.includes(t)) && !text.includes('@example.invalid') && !/attestationObject|clientDataJSON|rawId|publicKey|authenticatorData/.test(text), `consoleにトークン・メール・credentialを出さない（client ${c.id}）`);
   check(c.errors.length === 0, `クライアント例外0（client ${c.id}）`);
   check(c.external.length === 0, `外部通信0（client ${c.id}）`);
  }
  check(tokens.length >= 4, `実メールの代わりに記録した復旧リンクを${tokens.length}件使用（合成宛先のみ）`);
  check(!requestUrls.some(u => tokens.some(t => u.includes(t))), 'トークンをクエリ・パスへ載せるリクエストは0');
  check(requestUrls.filter(u => new URL(u).pathname.startsWith('/api/admin/recovery/') || new URL(u).pathname.startsWith('/api/ui/admin/')).every(u => !u.includes('?') || u.endsWith('?x=1')), '復旧API・読み取り投影のリクエストURLにクエリを付けない（検査自身の拒否確認用の1件だけを除く）');
  console.log('サービス管理のアカウント表と復旧の開始: 仮想認証器による実暗号検証を含め完了（実機・実メール・実SMTPは未確認）');
 } finally {
  for (const c of clients) await c.context.close().catch(() => {});
  await stop(fixture);
  fs.rmSync(root, { recursive: true, force: true });
 }
};
