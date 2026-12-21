'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// 特権初期設定の確認リンクを開く画面（WP05 PR④c）の実ブラウザー検査。SEM_FOCUSED_SETUP=1 で product-authentication-browser.cjs から呼ぶ。
// 合成認証ホスト（SEM_SETUP_FIXTURE=1。まだ初期設定されていない環境＝利用者0人・SiteStatesの行なし。記録用メール送信器・製品UI配布物の静的配信）を別portで起動し、
// Chromiumの仮想認証器（CDP WebAuthn）で実際のattestation／assertionをIdentityに検証させる。実SMTP・実メール・実鍵は使わない。
// 運用者の発行（特権アカウントの作成・確認トークンの発行）は、運用者コマンドが内部で呼ぶ PrivilegedSetupOperator.IssueAsync を
// 合成ホストの検査専用操作（/fixture/setup-issue）から直接呼ぶ（コマンド本体＝アプリ停止・StorageLease・保全スナップショット・SMTPはブラウザー検査から呼べないため）。
// 確認できること／できないことは docs/ui/PRIVILEGED-SETUP-CONNECTION.ja.md に記す。
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), https = require('node:https'), http = require('node:http');

const PORT = (18820+PO);
const origin = `https://localhost:${PORT}`;
const OWNER = 'sx-owner@example.invalid';
const NAME = '合成 特権管理者';
const INVALID = '初期設定のリンクは無効、期限切れ、または使用済みです。';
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

module.exports = async function ({ browser, reference, base, check, appearanceReady, start, stop, ready, fixtureDll, webDll }) {
 console.log('特権初期設定の確認リンク画面: 合成認証ホスト（仮想認証器）');
 const report = check; check = (value, label) => { if (process.env.SEM_SETUP_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };
 const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sem-setup-')), state = path.join(root, 'state');
 const fixture = start(fixtureDll, {
  SEM_AUTH_FIXTURE_DIRECTORY: state, SEM_AUTH_FIXTURE_PORT: String(PORT), SEM_AUTH_FIXTURE_RESUME: '0', SEM_AUTH_FIXTURE_TRUST_LOOPBACK: '1',
  SEM_SETUP_FIXTURE: '1', SEM_JOIN_FIXTURE_UI: path.dirname(webDll)
 });
 const clients = [], tokens = [], requestUrls = [];
 let nextClient = 1;
 try {
  await ready(origin, fixture);

  // ---- 補助 ----
  const fixtureJson = async p => JSON.parse((await getText(origin + p)).body);
  const stateOf = () => fixtureJson('/fixture/setup-state');
  // 運用者の発行（PrivilegedSetupOperator.IssueAsync）。結果コード（Created／Reissued／拒否）と記録メールの受理を返す。
  const issueRaw = (reissue = false, email = OWNER) => postJson(`${origin}/fixture/setup-issue?email=${encodeURIComponent(email)}&name=${encodeURIComponent(NAME)}${reissue ? '&reissue=true' : ''}`);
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
   const context = await browser.newContext({ ignoreHTTPSErrors: true, extraHTTPHeaders: { 'X-Forwarded-For': `203.0.117.${id}` } });
   const external = [];
   await context.route('**/*', route => { const u = new URL(route.request().url()); if (u.hostname !== 'localhost') { external.push(u.hostname); return route.abort(); } return route.continue(); });
   const c = { id, context, logs: [], errors: [], external };
   Object.assign(c, await device(c, { uv }));
   clients.push(c);
   return c;
  }
  const credentials = async d => (await d.cdp.send('WebAuthn.getCredentials', { authenticatorId: d.authenticator })).credentials;
  async function signedIn(page) {
   try { await page.waitForSelector('#signed-in-person', { timeout: 15000 }); }
   catch (e) { throw Error(`ログイン後の画面に到達しません: ${(await page.locator('#app').innerText()).slice(0, 300)}`); }
  }
  const apiStatus = (d, p) => d.page.evaluate(async p => (await fetch(p, { credentials: 'same-origin', cache: 'no-store' })).status, p);
  const postStatus = (d, p, body) => d.page.evaluate(async ([p, body]) => {
   const token = (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
   const r = await fetch(p, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
   return r.status;
  }, [p, body]);
  // ログインに失敗する（画面のログインを試みても通常画面に入れない）。
  async function loginFails(d, email = OWNER) {
   await d.page.goto(origin + '/#/login');
   await d.page.waitForSelector('#login-form');
   await require('./webauthn-no-match.cjs')(d); // 一致する鍵が無いgetは利用者が閉じた場合と同じNotAllowedErrorで終わらせる（保留に依存しない）
   await d.page.fill('input[name=email]', email);
   await d.page.click('#login-form button.primary');
   await d.page.waitForFunction(() => { const s = document.querySelector('#auth-status'); return !!s && !s.hidden && s.textContent !== '端末で本人確認を行ってください。' && s.textContent !== ''; });
   return (await d.page.locator('#signed-in-person').count()) === 0 && (await apiStatus(d, '/api/auth/session')) === 401;
  }
  const waitState = (c, s) => c.page.waitForSelector(`#setup-state[data-state=${s}]`);
  async function openLink(c, link, s = 'confirm') { await c.page.goto('about:blank'); await c.page.goto(link); await waitState(c, s); }
  async function confirm(c) { await c.page.click('#setup-confirm'); await waitState(c, 'passkey'); }
  const statusText = c => c.page.locator('#setup-status').textContent();
  const waitStatus = (c, kind) => c.page.waitForFunction(k => document.querySelector('#setup-status')?.dataset.state === k, kind);
  const storageClean = c => c.page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1'));
  const cookieNames = async c => (await c.context.cookies()).map(x => x.name);
  const setupApi = (c, action, body) => c.page.evaluate(async ([action, body]) => {
   const token = (await (await fetch('/api/auth/csrf', { cache: 'no-store' })).json()).token;
   const r = await fetch('/api/setup/' + action, { method: 'POST', cache: 'no-store', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
   let json = null; try { json = await r.json(); } catch { /* 本文なし */ }
   return { status: r.status, json };
  }, [action, body]);
  // 確認を押して拒否（400）され、無効表示になること。メッセージを返す。
  async function rejectedMessage(link) {
   const c = await client();
   await openLink(c, link);
   await c.page.click('#setup-confirm');
   await waitState(c, 'invalid');
   const message = await c.page.locator('#setup-message').textContent();
   assert.equal(await apiStatus(c, '/api/setup/status'), 401, '拒否された確認は限定セッションを発行しない');
   return message;
  }
  // 完了前に通常利用できないこと（通常ログイン・通常API・管理API・他フロー）。限定Cookieを持つクライアントでも確認する。
  async function notUsable(c, label) {
   const gets = ['/api/auth/session', '/api/ui/events', '/api/ui/appearance', '/api/ui/account', '/api/ui/admin/users', '/api/admin/recovery/state', '/api/join/status', '/api/recovery/status', '/api/account/passkeys/state'];
   const results = [];
   for (const p of gets) results.push([p, await apiStatus(c, p)]);
   const bad = results.filter(([, s]) => s !== 401);
   check(bad.length === 0, `${label}：通常セッション・業務API・管理者API・招待登録・復旧・パスキー追加に入れない${bad.length ? ' ' + JSON.stringify(bad) : ''}`);
   const posts = [['/api/account/email/begin', {}], ['/api/admin/recovery/begin', {}], ['/api/join/passkey-options', {}], ['/api/recovery/passkey-options', {}], ['/api/account/passkeys/add-begin', {}], ['/api/account/passkeys/delete-begin', {}]];
   const badPosts = [];
   for (const [p, body] of posts) { const s = await postStatus(c, p, body); if (![401, 403].includes(s)) badPosts.push([p, s]); }
   check(badPosts.length === 0, `${label}：メール変更・復旧開始・登録・パスキー追加のAPIも拒否${badPosts.length ? ' ' + JSON.stringify(badPosts) : ''}`);
  }

  // ---- 0. 配布の許可リスト・demoでは有効にならない・トークンなしでは説明だけ ----
  {
   const product = await getText(base + '/'), asset = await getText(base + '/assets/setup-view.js');
   const sources = html => [...html.matchAll(/<script src="([^"]+)">/g)].map(m => m[1]);
   const mine = await getText(origin + '/');
   check(asset.status === 200 && asset.headers['content-type'].startsWith('text/javascript') && /SemSetupView/.test(asset.body), '製品ホストは新JSを許可リスト経由で配布');
   check(sources(product.body).join() === sources(mine.body).join() && sources(product.body).includes('/assets/setup-view.js') && sources(product.body).at(-1) === '/assets/authentication.js', '合成ホストのscript一覧が製品ホストの出力と一致');
   // 新JSが叩くAPIは確認・状態・options・完了だけ。作成・発行・開始の呼び出しを持たない。
   const calls = [...asset.body.matchAll(/post\('([a-z-]+)'/g)].map(m => m[1]).sort().join();
   check(calls === 'complete,confirm,passkey-options' && !/\/api\/setup\/(create|issue|start|begin|reissue)/.test(asset.body) && !/localStorage|sessionStorage\b/.test(asset.body.replace(/localStorage／sessionStorage/g, '')), '新JSは確認・options・完了の呼び出しだけ（作成・発行・開始なし。保存領域を使わない）');
   const demoOrigin = new URL(reference.url()).origin;
   check((await getText(demoOrigin + '/assets/setup-view.js')).status === 404, 'demo配置では新JSを配らない');
   const demoStatus = (await getText(demoOrigin + '/api/setup/status')).status;
   const demoConfirm = await new Promise((resolve, reject) => { const q = http.request(demoOrigin + '/api/setup/confirm', { method: 'POST' }, r => { r.resume(); resolve(r.statusCode); }); q.on('error', reject); q.end(); });
   check([404, 405].includes(demoStatus) && [404, 405].includes(demoConfirm), 'demo配置では初期設定APIが有効にならない');
   // 製品ホスト（SMTP未設定・初期設定の発行なし）でも、トークンなしで開けば説明だけ（成功を装わない）。誤ったトークンは同一の固定文で拒否。
   const fresh = await browser.newContext({ ignoreHTTPSErrors: true });
   try {
    const p = await fresh.newPage();
    await p.goto(`${base}/#/account/setup`);
    await p.waitForSelector('#setup-state[data-state=intro]');
    const t = await p.locator('#setup-message').textContent();
    check(t.includes('運用者') && t.includes('始める操作は、この画面にはありません') && await p.locator('#setup-state input,#setup-state form,#setup-state button').count() === 0, 'トークンなしで開いた場合は説明だけ（初期設定を始める操作・入力・確認登録の操作を出さない）');
    check(await p.locator('#setup-state a').evaluateAll(a => a.map(x => x.getAttribute('href')).join()) === '#/login', '説明の中のリンクはログイン画面への導線だけ');
    await p.goto(`${base}/#/account/setup?token=${'B'.repeat(43)}`);
    await p.waitForSelector('#setup-state[data-state=confirm]');
    check(!p.url().includes('BBBB') && p.url().endsWith('#/account/setup'), '製品ホストでも確認リンクのトークンはURLから即消える');
    await p.click('#setup-confirm');
    await p.waitForSelector('#setup-state[data-state=invalid]');
    check((await p.locator('#setup-message').textContent()) === INVALID, '製品ホストでも誤ったトークンは固定文で拒否');
   } finally { await fresh.close(); }
  }

  // ---- 1. 初期状態：未初期設定・通常ログインできる利用者なし・公開APIに作成・発行の経路が無い ----
  const U = await client();
  await U.page.goto(origin + '/#/login');
  await U.page.waitForSelector('#login-form');
  {
   const s = await stateOf();
   check(s.users.length === 0 && s.admins === 0 && s.privileged === 0 && s.site === null && s.tickets.unused === 0, '初期状態：利用者0人・管理者なし・特権アカウントなし・確認トークンなし（SiteStatesの行もなし＝未初期設定）');
   check(await loginFails(U), '初期状態では通常ログインできる利用者がいない');
   // 公開APIに作成・発行の経路は無い（未知の操作は404。何も作られない）。
   const probes = [];
   for (const action of ['create', 'issue', 'start', 'begin', 'reissue', 'bootstrap', 'setup', '']) {
    const r = await setupApi(U, action, { email: OWNER, displayName: NAME, token: 'x' });
    probes.push([action, r.status]);
   }
   const wrong = probes.filter(([a, s]) => !(s === 404 || (a === '' && [404, 405].includes(s))));
   check(wrong.length === 0, `/api/setup に作成・発行・開始の経路が無い（未知の操作は404）${wrong.length ? JSON.stringify(wrong) : ''}`);
   const get = await apiStatus(U, '/api/setup/create');
   check(get === 404, 'GETでも作成・発行の経路が無い');
   const after = await stateOf();
   check(after.users.length === 0 && after.site === null && after.tickets.unused === 0 && after.privileged === 0, '作成・発行を試みても何も作られない（運用者の発行だけが作成できる）');
   // トークンなし・未確認のstatus／options／completeはどれも401（限定セッションなし）。
   const st = await apiStatus(U, '/api/setup/status');
   const op = await setupApi(U, 'passkey-options', {});
   const cp = await setupApi(U, 'complete', { credential: 'x' });
   const cf = await setupApi(U, 'confirm', { token: 'A'.repeat(43) });
   check(st === 401 && op.status === 401 && cp.status === 401 && cf.status === 400, '限定セッションなしでは status／options／complete は401、誤った確認は400');
   // 既存の通常利用者と同じメールでは特権アカウントを作れない（昇格しない）。
   await postJson(`${origin}/fixture/setup-seed-user?key=owner`);
   const taken = await issueRaw(false);
   const s2 = await stateOf();
   check(taken.status === 200 && taken.json.result === 'EmailInUse' && s2.privileged === 0 && s2.admins === 0 && s2.users.length === 1 && s2.site === null, '既存の利用者と同じメールでは特権アカウントを作らない（昇格もしない）');
   // 既存の通常利用者を除き、初期状態へ戻す（以降の検査は未初期設定のまま進める）。
   const other = await issueRaw(false, 'sx-other@example.invalid');
   check(other.json.result === 'Created', '運用者の発行（別のメール宛）が成功し、特権アカウントを1つ作る');
  }
  // 以降の宛先は sx-other。既存利用者 sx-owner はそのままで、特権アカウントの宛先を OWNER に直すため再発行（メール訂正）。
  // （再発行は他の利用者のメールには変えられない＝sx-owner は既存の利用者なので拒否される。）
  {
   const r = await issueRaw(true, OWNER);
   check(r.json.result === 'EmailInUse', '再発行でも他の利用者のメールへは変えられない');
  }
  // 宛先を sx-other に統一して以降を進める（OWNERは既存利用者の別人）。
  const TARGET = 'sx-other@example.invalid';
  const mailOfTarget = () => fixtureJson('/fixture/setup-mail?to=' + encodeURIComponent(TARGET));
  async function waitTargetLink(previous = null) {
   for (let n = 0; n < 60; n++) {
    const m = await mailOfTarget();
    if (m.link && m.link !== previous) { tokens.push(new URL(m.link).hash.split('token=')[1]); return m.link; }
    await sleep(100);
   }
   throw Error('確認リンクの記録が増えません');
  }
  const reissue = async previous => { const r = await issueRaw(true, TARGET); assert(r.json.result === 'Reissued' && r.json.mailAccepted === true, '再発行に失敗: ' + JSON.stringify(r)); return waitTargetLink(previous); };
  let link = await waitTargetLink();
  let token = tokens.at(-1);
  {
   const s = await stateOf();
   const boot = s.users.find(u => u.bootstrap);
   check(s.site && s.site.initialized === false && s.site.pending === true && s.privileged === 1 && s.admins === 0 && boot && !boot.enabled && !boot.emailConfirmed && !boot.isAdmin && boot.passkeys === 0 && s.tickets.unused === 1, '発行後：特権アカウント（Bootstrap・無効・メール未確認・鍵なし）1つ・待機中・確認トークンは未使用1件');
   check((await mailOfTarget()).count === 1, '確認リンクのメールは1通（合成の記録用送信器）');
   check(await loginFails(U, TARGET), '発行後・確認前は、その特権アカウントでも通常ログインできない（鍵がなく無効）');
   await notUsable(U, '確認前（限定セッションなし）');
  }

  // ---- 2. リンクを開く：URLからトークンが消え、開いただけでは何も消費しない ----
  {
   const R = await client();
   await openLink(R, link);
   check(!R.page.url().includes(token) && R.page.url().endsWith('#/account/setup'), '確認リンクを開くとURLからトークンが消える');
   check(await R.page.evaluate(t => !document.documentElement.outerHTML.includes(t) && !location.href.includes(t) && !document.referrer.includes(t) && !history.state, token), 'DOM・URL・履歴にトークンを残さない');
   check(await R.page.locator('#setup-confirm').isEnabled() && await R.page.locator('.flow-steps li.active').textContent() === 'メール確認' && await R.page.locator('.flow-steps li').count() === 3, '確認はボタン操作を待つ（段階：メール確認）');
   const s = await stateOf();
   check(s.tickets.unused === 1 && s.tickets.used === 0 && s.users.find(u => u.bootstrap).enabled === false, '開いただけではトークンを消費せず、アカウントも有効化されない');
   check(await apiStatus(R, '/api/setup/status') === 401, 'ボタンを押すまで限定セッションは発行されない');
   await R.page.reload();
   await waitState(R, 'intro');
   check(!(await R.page.locator('#setup-message').textContent()).includes(token) && await R.page.locator('#setup-confirm').count() === 0, '再読込ではトークンを復元しない（説明だけ）');
   await openLink(R, link);
   check(await R.page.locator('#setup-confirm').isEnabled(), '読込だけではリンクを消費していない（もう一度開いて確認できる）');
   // 通信失敗・429では、リンクを失わず再試行できる。
   await R.page.route('**/api/setup/confirm', r => r.abort());
   await R.page.click('#setup-confirm');
   await waitStatus(R, 'error');
   check((await statusText(R)).includes('通信できませんでした') && await R.page.locator('#setup-confirm').isEnabled(), '確認の通信失敗は区別して表示し、再試行できる');
   await R.page.unroute('**/api/setup/confirm');
   await R.page.route('**/api/setup/confirm', r => r.fulfill({ status: 429, contentType: 'application/json', body: JSON.stringify({ error: '時間をおいてお試しください。' }) }));
   await R.page.click('#setup-confirm');
   await R.page.waitForFunction(() => document.querySelector('#setup-status')?.textContent.includes('操作が多すぎます'));
   check(await R.page.locator('#setup-confirm').isEnabled(), '429は操作過多として区別し、再試行できる');
   await R.page.unroute('**/api/setup/confirm');
   check((await stateOf()).tickets.unused === 1, '失敗した試行ではリンクを消費していない');
  }

  // ---- 3. 拒否：他用途のトークン・誤ったトークン・形式不正は同じ固定文。期限切れ。再発行で旧リンクが無効 ----
  {
   const messages = [];
   for (const purpose of ['join-email', 'enrollment', 'recovery', 'passkey-add', 'email-change', 'grant']) {
    const t = (await postJson(`${origin}/fixture/setup-foreign-token?purpose=${purpose}`)).json.token;
    tokens.push(t);
    messages.push(await rejectedMessage(`${origin}/#/account/setup?token=${t}`));
   }
   messages.push(await rejectedMessage(`${origin}/#/account/setup?token=${'A'.repeat(43)}`));
   check(messages.length === 7 && messages.every(m => m === INVALID), '他用途（招待登録・復旧・パスキー追加・メール変更・グラント）・誤ったトークンは、同じ固定文で拒否し理由を区別しない');
   const s = await stateOf();
   check(s.tickets.unused === 7 && s.tickets.used === 0 && s.users.find(u => u.bootstrap).enabled === false && s.site.pending === true, '他用途のトークンを確認に使っても、どのトークンも消費されず、アカウントは有効化されない');
   const M = await client();
   await openLink(M, `${origin}/#/account/setup?token=!!bad!!`, 'invalid');
   check((await M.page.locator('#setup-message').textContent()).includes('初期設定のリンクが正しくありません') && await M.page.locator('#setup-confirm').count() === 0 && !M.page.url().includes('bad'), '形式不正のトークンは確認を出さず、URLからも消す');
   check(await M.page.locator('#setup-state a').count() === 1 && await M.page.locator('#setup-state a[href="#/login"]').count() === 1, '無効表示ではログイン画面へ戻る導線だけを出す');
   // 期限切れ（時計を進めずに、未使用の確認トークンの期限だけを過去へ）。
   check((await postJson(`${origin}/fixture/setup-expire`)).status === 200, '合成：未使用の確認トークンの期限を過去へ');
   const expired = await rejectedMessage(link);
   check(expired === INVALID && (await stateOf()).users.find(u => u.bootstrap).enabled === false, '期限切れのリンクは同じ固定文で拒否され、アカウントは有効化されない');
   // 運用者の再発行：新しいリンクだけが有効。旧リンクは無効（期限切れと区別しない）。
   const prev = link;
   link = await reissue(prev);
   token = tokens.at(-1);
   check(link !== prev && (await stateOf()).tickets.unused === 1, '運用者の再発行で新しいリンクだけが未使用になる');
   check(await rejectedMessage(prev) === INVALID, '再発行された旧リンクは拒否される');
  }

  // ---- 4. 確認後・完了前：限定セッション・他の経路に入れない・別のメールで完了できない・グラント切れ ----
  {
   const R = await client();
   await openLink(R, link); await confirm(R);
   check((await R.page.locator('#setup-name').textContent()) === NAME && await R.page.locator('.flow-steps li.active').textContent() === '最初のパスキー登録', '確認後は表示名と段階（最初のパスキー登録）を表示');
   check(await R.page.locator('#setup-expires').textContent().then(t => /^登録の期限：\d{4}\/\d{2}\/\d{2} \d{2}:\d{2}$/.test(t)), '期限を表示');
   const s = await stateOf();
   const u = s.users.find(x => x.bootstrap);
   check(s.tickets.used >= 1 && s.tickets.unused === 1 && u.enabled === false && u.emailConfirmed === false && u.isAdmin === false && s.site.initialized === false, '確認でトークンを消費しグラント（未使用1件）を発行。まだ有効化・初期化されない');
   const cookie = (await R.context.cookies()).find(x => x.name === '__Host-SEM-Setup');
   check(cookie && cookie.httpOnly && cookie.secure && cookie.sameSite === 'Strict' && cookie.expires === -1, '限定Cookieは別名・HttpOnly・Secure・Strict・非永続');
   check(await R.page.evaluate(() => !document.cookie.includes('SEM-Setup')), '限定CookieをJSから読めない');
   await notUsable(R, '確認後・完了前（限定セッションあり）');
   await R.page.goto(origin + '/#/');
   await R.page.waitForSelector('#login-form');
   check(await R.page.locator('#signed-in-person,tbody').count() === 0, '確認後のまま業務画面（イベント一覧）を開くとログイン画面');
   await R.page.goto(origin + '/#/account/setup');
   await waitState(R, 'passkey');
   check(await R.page.locator('#setup-name').textContent() === NAME, 'リロード後も状態確認（status）だけで段階を復元する');
   // 別のメールアドレスでは完了できない（余分な項目は拒否され、状態は変わらない）。
   const before = await stateOf();
   const extra = await setupApi(R, 'complete', { credential: 'x', email: 'other@example.invalid' });
   const extraConfirm = await setupApi(R, 'confirm', { token: 'x', email: 'other@example.invalid' });
   const after = await stateOf();
   check(extra.status === 400 && extraConfirm.status === 400 && JSON.stringify(before) === JSON.stringify(after), '別のメールアドレスを添えた完了・確認は拒否される（状態不変）');
   // グラントが切れた：登録に進めない（無効表示。アカウントは有効化されない）。
   await postJson(`${origin}/fixture/setup-expire`);
   await R.page.click('#setup-passkey');
   await waitState(R, 'invalid');
   const s2 = await stateOf();
   check((await R.page.locator('#setup-message').textContent()).includes('初期設定の手続きを続行できません') && s2.users.find(x => x.bootstrap).enabled === false && s2.users.find(x => x.bootstrap).passkeys === 0 && s2.site.initialized === false, '確認後にグラントが切れると最初のキーを登録できない（有効化・初期化されない）');
   check((await credentials(R)).length === 0, 'グラント切れでは仮想認証器に資格情報も作られない');
   link = await reissue(link);
  }
  // 再発行でSecurityStampを更新したため、残る旧限定Cookieは無効（別のクライアントで確認済みの旧セッションを使えない）。
  {
   const old = clients.at(-1);
   check(await apiStatus(old, '/api/setup/status') === 401, '運用者の再発行は残る旧限定セッションを無効にする');
  }

  // ---- 5. UVなしの仮想認証器では作成も完了もできない ----
  {
   const R = await client({ uv: false });
   await openLink(R, link); await confirm(R);
   await R.page.click('#setup-passkey');
   await waitStatus(R, 'error');
   const s = await stateOf();
   check((await credentials(R)).length === 0 && s.users.find(u => u.bootstrap).enabled === false && s.site.initialized === false && await apiStatus(R, '/api/auth/session') === 401, 'UV必須のoptionsでUVなしの認証器は資格情報を作れず、初期設定は完了しない');
   check(await R.page.locator('#setup-passkey').isEnabled(), '失敗後は再試行できる');
   // optionsをUV不要へ書き換えてUVなしの資格情報を作らせても、サーバー側が拒否する。
   link = await reissue(link);
   const R2 = await client({ uv: false });
   await openLink(R2, link); await confirm(R2);
   let issuedAttempt = false, completeStatus = null;
   await R2.page.route('**/api/setup/passkey-options', async route => {
    const response = await route.fetch(); const json = await response.json();
    json.authenticatorSelection = { ...(json.authenticatorSelection || {}), userVerification: 'discouraged' };
    issuedAttempt = response.headersArray().some(h => h.name.toLowerCase() === 'set-cookie' && h.value.includes('__Host-SEM-EnrollmentAttempt'));
    await route.fulfill({ response, json });
   });
   R2.page.on('response', r => { if (new URL(r.url()).pathname === '/api/setup/complete') completeStatus = r.status(); });
   await R2.page.click('#setup-passkey');
   await waitStatus(R2, 'error');
   const s2 = await stateOf();
   const u2 = s2.users.find(u => u.bootstrap);
   check((await credentials(R2)).length === 1 && completeStatus === 400 && !u2.enabled && !u2.isAdmin && u2.passkeys === 0 && s2.site.initialized === false && s2.admins === 0, 'UVなしの資格情報はサーバーが拒否する（有効化・初期化されず、鍵も保存されない）');
   check(issuedAttempt, '400の前提：optionsでchallenge用Cookieは発行済み（challenge切れが原因ではない）');
   check(await apiStatus(R2, '/api/auth/session') === 401 && await R2.page.locator('#setup-passkey').isEnabled(), '拒否後も通常セッションは発行されず、画面から再試行できる');
   link = await reissue(link);
  }

  // ---- 6. 取消・通信失敗・429・非対応・フロー中の再描画抑止 ----
  {
   const E = await client();
   await openLink(E, link); await confirm(E);
   await E.page.evaluate(() => { navigator.credentials.create = () => Promise.reject(new DOMException('synthetic cancellation', 'NotAllowedError')); });
   await E.page.click('#setup-passkey');
   await waitStatus(E, 'error');
   check((await statusText(E)).includes('中断') && await E.page.locator('#setup-passkey').isEnabled(), 'ユーザー取消（NotAllowedError）は中断として区別し、再試行できる');
   await E.page.evaluate(() => { navigator.credentials.create = () => Promise.reject(new DOMException('synthetic duplicate', 'InvalidStateError')); });
   await E.page.click('#setup-passkey');
   await E.page.waitForFunction(() => document.querySelector('#setup-status')?.textContent.includes('すでに同じ登録'));
   check(await E.page.locator('#setup-passkey').isEnabled(), 'InvalidStateError は取消と別の文言で表示し、再試行できる');
   await E.page.route('**/api/setup/passkey-options', r => r.abort());
   await E.page.click('#setup-passkey');
   await E.page.waitForFunction(() => document.querySelector('#setup-status')?.textContent.includes('通信できませんでした'));
   check(await E.page.locator('#setup-passkey').isEnabled(), '通信失敗は取消と別の文言で表示し、再試行できる');
   await E.page.unroute('**/api/setup/passkey-options');
   await E.page.route('**/api/setup/passkey-options', r => r.fulfill({ status: 429, contentType: 'application/json', body: JSON.stringify({ error: '時間をおいてお試しください。' }) }));
   await E.page.click('#setup-passkey');
   await E.page.waitForFunction(() => document.querySelector('#setup-status')?.textContent.includes('操作が多すぎます'));
   check(await E.page.locator('#setup-passkey').isEnabled(), '429は操作過多として区別し、再試行できる');
   await E.page.unroute('**/api/setup/passkey-options');
   // 認証器のダイアログ中（create が未解決）にフォーカスが戻っても、画面を作り直さない。
   await E.page.evaluate(() => {
    document.querySelector('#setup-passkey').dataset.mark = 'same';
    navigator.credentials.create = () => new Promise((_, reject) => { window.__reject = () => reject(new DOMException('synthetic cancellation', 'NotAllowedError')); });
   });
   await E.page.click('#setup-passkey');
   await E.page.waitForFunction(() => !!window.__reject);
   await E.page.evaluate(() => { window.dispatchEvent(new Event('focus')); document.dispatchEvent(new Event('visibilitychange')); });
   await E.page.waitForTimeout(300);
   check(await E.page.evaluate(() => document.querySelector('#setup-passkey')?.dataset.mark === 'same' && document.querySelector('#setup-passkey').disabled), '認証器のダイアログ中はフォーカス復帰でも画面を作り直さない');
   await E.page.evaluate(() => window.__reject());
   await waitStatus(E, 'error');
   check(await E.page.locator('#setup-passkey').isEnabled(), 'ダイアログを閉じた後は再試行できる');
   // 非対応ブラウザー。
   const hold = await E.context.newPage();
   await hold.addInitScript(() => Object.defineProperty(window, 'PublicKeyCredential', { value: undefined }));
   await hold.goto(`${origin}/#/account/setup`);
   await hold.waitForSelector('#setup-state[data-state=passkey]');
   check(await hold.locator('#setup-passkey').isDisabled() && (await hold.locator('#setup-status').textContent()).includes('この環境ではパスキーを登録できません'), '非対応ブラウザーでは登録ボタンを無効にして案内');
   await hold.close();
   const s = await stateOf();
   const u = s.users.find(x => x.bootstrap);
   check(!u.enabled && !u.isAdmin && u.passkeys === 0 && !s.site.initialized && s.admins === 0, '失敗・取消・非対応のどれでも有効化・初期化されない');
   link = await reissue(link);
  }

  // ---- 7. mock固定の見た目（確認段階＝mock段階2、登録段階＝mock段階3。招待登録の画面とも整合。4幅×明暗） ----
  {
   const L = await client();
   await openLink(L, link);
   const P2 = await L.context.newPage(); // 招待登録（メール確認・初回パスキー登録）の同じDOM
   await P2.goto(`${origin}/#/account/enrollment`);
   await P2.waitForSelector('#enrollment-state');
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
   const common = ['panel', 'h1', 'crumb', 'notice', 'steps', 'step', 'active'];
   check(await L.page.locator('.preview-page .breadcrumb,.flow-steps li,.preview-notice').count() === 5 && await L.page.locator('.flow-steps li').count() === 3, '固定mockと同じ breadcrumb／preview-notice／3段階 flow-steps の骨格');
   check(await L.page.locator('.preview-page input,.preview-page form,.preview-page #flow-expired,.preview-page #passkey-name').count() === 0 && await L.page.locator('button').allTextContents().then(t => !t.some(x => x.includes('デモ'))), 'mockの模擬ボタン・入力欄・パスコード欄・デモ表記は移植していない（入力欄そのものが無い）');
   for (const [stage, label] of [[1, '確認段階'], [2, '登録段階']]) {
    if (stage === 2) await confirm(L);
    await mockStage(stage);
    for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
     for (const p of [reference, L.page, P2]) await p.setViewportSize({ width, height: 900 });
     await appearanceReady(reference, scheme); await appearanceReady(L.page, scheme); await appearanceReady(P2, scheme); await L.page.waitForTimeout(50);
     const mock = await geometry(reference), actual = await geometry(L.page), enrollment = await geometry(P2);
     for (const key of Object.keys(mock)) if (JSON.stringify(mock[key]) !== JSON.stringify(actual[key])) console.error(`差分 ${key}（${label}・${width}px／${scheme}）\n mock=${JSON.stringify(mock[key])}\n 製品=${JSON.stringify(actual[key])}`);
     check(JSON.stringify(mock) === JSON.stringify(actual), `初期設定画面（${label}）が固定mockと同じ寸法・字体・配色（${width}px／${scheme}）`);
     check(common.every(k => JSON.stringify(enrollment[k]) === JSON.stringify(actual[k])), `初期設定画面（${label}）が招待登録の画面と同じ寸法・字体・配色（${width}px／${scheme}）`);
     check(await L.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `初期設定画面（${label}）の横はみ出しなし（${width}px／${scheme}）`);
    }
   }
   await P2.close();
   link = await reissue(link);
  }

  // ---- 8. 一連：確認→実attestation→完了（ログインCookieなし）→新しいパスキーで実ログイン→全体管理者として #/admin/users ----
  const R = await client();
  let credentialJson = null, setupCookie = null;
  {
   token = tokens.at(-1);
   R.page.on('request', r => { if (new URL(r.url()).pathname === '/api/setup/complete') credentialJson = JSON.parse(r.postData()).credential; });
   await openLink(R, link);
   await confirm(R);
   setupCookie = (await R.context.cookies()).find(x => x.name === '__Host-SEM-Setup');
   const before = await stateOf();
   const ub = before.users.find(u => u.bootstrap);
   check(!ub.enabled && !ub.isAdmin && ub.passkeys === 0 && before.site.initialized === false && before.admins === 0, '完了前：特権アカウントは無効・管理者でなく・鍵なし・未初期化');
   // 仮想認証器で実際に作成（attestationの署名・challenge・Origin・RP・UVをIdentityが検証する）。完了ではログインCookieを発行しない。
   await R.page.click('#setup-passkey');
   await R.page.waitForSelector('#login-form');
   await R.page.waitForSelector('#login-notice');
   check((await R.page.locator('#login-notice').textContent()).includes('初期設定が完了しました。新しいパスキーでログインしてください。') && await R.page.locator('#signed-in-person').count() === 0, '完了後は通常のログイン画面へ戻り、新しいパスキーでログインするよう案内');
   const names = await cookieNames(R);
   check(!names.includes('__Host-SEM-Setup') && !names.includes('__Host-SEM-Auth') && await apiStatus(R, '/api/auth/session') === 401 && await apiStatus(R, '/api/ui/events') === 401, '完了で限定Cookieを消し、ログインCookieは発行しない（セッション・業務APIは401）');
   check((await credentials(R)).length === 1, '仮想認証器に作成された資格情報は1件');
   const after = await stateOf();
   const ua = after.users.find(u => u.bootstrap);
   check(after.site.initialized === true && after.site.pending === false && after.site.pendingUntil === 0, '完了で SiteStates.Initialized=1・待機状態をクリア');
   check(ua.enabled && ua.emailConfirmed && ua.isAdmin && ua.bootstrap && ua.passkeys === 1 && ua.stamp !== ub.stamp && after.admins === 1 && after.privileged === 1, '完了で有効・メール確認済み・全体管理者になり、Bootstrap（特権アカウント）のまま・鍵1・stamp更新');
   check(after.tickets.unused === 0, '未使用の確認トークン・グラントは残らない');
   // 実際のログイン：新しいパスキーのassertion署名をIdentityが検証する。ログイン前に取得したCSRFはログイン後に使えないが、画面は取り直す。
   await R.page.fill('input[name=email]', TARGET);
   await R.page.click('#login-form button.primary');
   await signedIn(R.page);
   check((await R.page.locator('#signed-in-person').textContent()).includes(NAME), '新しいパスキーで通常ログインできる（assertionの署名をIdentityが検証）');
   const session = await R.page.evaluate(async () => (await (await fetch('/api/auth/session', { cache: 'no-store' })).json()));
   check(session.isAdmin === true && session.id === ub_id(after) && await apiStatus(R, '/api/ui/events') === 200, '通常セッションで全体管理者として業務API（合成）に入れる');
   await R.page.goto(origin + '/#/admin/accounts');
   await R.page.waitForSelector('#admin-accounts-slot table.account-table');
   const rowText = await R.page.locator('#admin-users table.account-table').innerText();
   check(rowText.includes(NAME) && rowText.includes('特権'), '全体管理者として #/admin/users（サービス管理）が開け、特権アカウントとして表示される');
   check(await apiStatus(R, '/api/ui/admin/users') === 200, '管理者の読み取り投影（アカウント表）が200');
   check(await storageClean(R), 'localStorage／sessionStorageへ初期設定の情報を保存しない');
  }
  function ub_id(s) { return s.users.find(u => u.bootstrap).id; }

  // ---- 9. 一回限り：完了後の同じリンク・2回目のcomplete・2人目の特権作成は拒否（拒否は無効と同じ表示） ----
  {
   const done = await stateOf();
   const again = await rejectedMessage(link);
   check(again === INVALID, '完了後の同じリンクの再使用は拒否され、無効と同じ表示');
   const foreign = (await postJson(`${origin}/fixture/setup-foreign-token?purpose=enrollment`)).json.token;
   tokens.push(foreign);
   check(await rejectedMessage(`${origin}/#/account/setup?token=${foreign}`) === INVALID, '初期設定済みの環境では、他用途のトークンも同じ無効表示');
   // 2回目のcomplete：完了時の限定Cookieと同じcredentialを別のクライアントで再送しても、限定セッションが失効済みで拒否される。
   const Z = await client();
   await Z.context.addCookies([{ name: setupCookie.name, value: setupCookie.value, url: origin }]);
   await Z.page.goto(origin + '/#/login');
   await Z.page.waitForSelector('#login-form');
   const replay = await setupApi(Z, 'complete', { credential: credentialJson });
   const status = await apiStatus(Z, '/api/setup/status');
   const options = await setupApi(Z, 'passkey-options', {});
   check(replay.status === 401 && status === 401 && options.status === 401, '完了済みの限定セッション・同じcredentialでの2回目のcompleteは拒否される（401）');
   // 運用者の2人目の特権作成・再発行は拒否（Initialized=1）。
   const second = await issueRaw(false, 'sx-second@example.invalid');
   const reissued = await issueRaw(true, TARGET);
   const final = await stateOf();
   check(second.json.result === 'AlreadyInitialized' && reissued.json.result === 'AlreadyInitialized', '2人目の特権アカウントの作成・再発行は拒否される（Initialized=1）');
   check(final.privileged === 1 && final.admins === 1 && JSON.stringify(final.site) === JSON.stringify(done.site) && final.users.length === done.users.length && final.tickets.unused === 1, '拒否の後も、特権アカウント・管理者は1人のまま、状態は変わらない（未使用は検査が足した他用途のトークン1件だけ）');
   // 完了後の通常セッションは、再び通常利用できる（管理者のまま）。ログイン後のUIから初期設定の画面を開いても何も開始できない。
   await R.page.goto(origin + '/#/account/setup');
   await waitState(R, 'logout');
   check(await R.page.locator('#setup-state input,#setup-state form,#setup-state button').count() === 0 && (await R.page.locator('#setup-message').textContent()).includes('ログアウトしてから'), '通常ログイン中に画面を開いても確認・登録の操作はなく、ログアウトの案内だけ（初期設定を始める操作はない）');
   await R.page.goto(origin + '/#/account/setup?token=' + 'C'.repeat(43));
   await waitState(R, 'confirm');
   await R.page.click('#setup-confirm');
   await R.page.waitForFunction(() => document.querySelector('#setup-status')?.dataset.state === 'error');
   check((await statusText(R)).includes('ログアウトしてから') && await apiStatus(R, '/api/auth/session') === 200 && (await stateOf()).site.initialized === true, '通常ログイン中の確認はサーバーが403で拒否し、ログイン状態・初期化状態を変えない');
  }

  // ---- 10. 秘密値の非残存・外部通信・例外 ----
  for (const c of clients) {
   const text = c.logs.join('\n');
   check(!tokens.some(t => text.includes(t)) && !/attestationObject|clientDataJSON|rawId|publicKey/.test(text), `consoleにトークン・credentialを出さない（client ${c.id}）`);
   check(c.errors.length === 0, `クライアント例外0（client ${c.id}）`);
   check(c.external.length === 0, `外部通信0（client ${c.id}）`);
  }
  check(tokens.length >= 12, `実メールの代わりに記録した確認リンク・合成トークンを${tokens.length}件使用（合成宛先のみ）`);
  check(!requestUrls.some(u => tokens.some(t => u.includes(t))), 'トークンをクエリ・パスへ載せるリクエストは0');
  check(requestUrls.filter(u => new URL(u).pathname.startsWith('/api/setup/')).every(u => !u.includes('?')), '初期設定APIのリクエストURLにクエリを付けない');
  const finalPageHtml = (await Promise.all(clients.map(async c => c.page.isClosed() ? '' : await c.page.evaluate(() => document.documentElement.outerHTML)))).join('\n');
  check(!tokens.some(t => finalPageHtml.includes(t)), '各画面のDOMに確認トークンが残らない');
  console.log('特権初期設定の確認リンク画面: 仮想認証器による実暗号検証を含め完了（実機・実メール・運用者コマンド本体の実行は未確認）');
 } finally {
  for (const c of clients) await c.context.close().catch(() => {});
  await stop(fixture);
  fs.rmSync(root, { recursive: true, force: true });
 }
};
