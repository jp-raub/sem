'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// 初回設定のWeb化 PR⑤（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 7・8章）の集中検査。SEM_FOCUSED_FIRST_SETUP=1 のときだけ実行する。
// 1. 実製品ホスト（SEM_PRODUCT_DLL）を、合成の空の一時配置・明示の実認証モード・メール未設定で起動し、標準エラーの SEM_SETUP_CODE 行から合成コードを取る（実DB・実鍵・実volumeには触れない）。
//    流れ：誤りコード・試行制限→正しいコード→別ブラウザー（busy-elsewhere）→DB・鍵の作成（注入した失敗・停止の表示→実際の作成）→③メール設定（接続先の拒否。確認前の④は 409 mail-required）。
// 2. 合成ホスト（SEM_HOSTING_CHECKS_DLL --first-setup-mail-host。製品と同じ初期化待ちホストを偽SMTP・記録用の送信器で起動）で、③の保存・確認メール・再送・受信確認（別ブラウザー・新しいタブ・古いリンク）→④→通常起動、
//    セッションの期限切れ・再起動からのやり直し、環境変数でメール設定済みの配置（③を飛ばす）を確かめる。時計は合成ホストの clock-offset で進める。
// 公開Origin（https://localhost:19876）は合成の自己署名HTTPSのリバースプロキシ（信頼プロキシ1段）で与える。
// 確認できないこと：実SMTP・実メール・パスキー登録とログイン（通常起動後の画面は別の集中検査）・実機・公開環境・人の受入。
// SEM_FIRST_SETUP_SHOTS=<dir> を与えると、各段階の画面（390／1440 × ライト／ダーク）をそこへ保存する（リポジトリへは入れない）。
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), http = require('node:http'), https = require('node:https');
const { spawn, execFileSync } = require('node:child_process');
const { chromium } = require('playwright');

if (process.env.SEM_FOCUSED_FIRST_SETUP !== '1') { console.log('初回設定の画面の集中検査: 対象外（SEM_FOCUSED_FIRST_SETUP=1 のときだけ実行）'); process.exit(0); }
const web = process.env.SEM_PRODUCT_DLL;
assert(web && path.basename(web) === 'Sem.Web.dll', 'SEM_PRODUCT_DLL（Sem.Web.dll）が必要です');
const checksDll = process.env.SEM_HOSTING_CHECKS_DLL;
assert(checksDll && path.basename(checksDll) === 'Sem.Hosting.Checks.dll', 'SEM_HOSTING_CHECKS_DLL（Sem.Hosting.Checks.dll）が必要です');
const dotnet = process.env.DOTNET_COMMAND || 'dotnet', base = 'https://localhost:'+(19876+PO)+'', upstreamPort = (19877+PO);
const shots = process.env.SEM_FIRST_SETUP_SHOTS || '';
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sem-first-setup-'));
const asRoot = process.getuid && process.getuid() === 0;
const children = new Set();
let browser, proxy, checks = 0, lastCheck = '', host;
const check = (value, label) => { assert(value, label); lastCheck = label; checks++; };
const sleep = ms => new Promise(r => setTimeout(r, ms));
const lines = s => s.split('\n').map(x => x.trim()).filter(Boolean);
const EMAIL = 'first-admin@example.invalid', NAME = '合成 初期管理者';
const RECIPIENT = 'recipient@example.invalid', FROM = 'sender@example.invalid', SMTP_USER = 'synthetic-user', SMTP_PASSWORD = 'synthetic-pass-7q';
const UNREACHABLE = 'サーバーに接続できません';
const hosts = [], secrets = [SMTP_PASSWORD];

// root で実行すると製品は作成を拒否する（root-not-allowed）。root のときだけ権限を落として起動する（CI は非root）。
function start(env, dll = web, extra = []) {
 const cmd = asRoot && dll === web ? 'setpriv' : dotnet;
 const args = asRoot && dll === web ? ['--reuid=65534', '--regid=65534', '--clear-groups', dotnet, dll] : [dll, ...extra];
 const p = spawn(cmd, args, { cwd: path.dirname(dll), stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, DOTNET_CLI_HOME: root, HOME: root, ASPNETCORE_URLS: 'http://127.0.0.1:' + upstreamPort, ...env } });
 p.out = ''; p.err = ''; p.stdout.setEncoding('utf8'); p.stderr.setEncoding('utf8');
 p.stdout.on('data', c => { p.out += c; }); p.stderr.on('data', c => { p.err += c; });
 p.exited = new Promise(resolve => p.once('exit', (code, signal) => resolve({ code, signal }))); children.add(p);
 return p;
}
async function stop(p) { if (!p || p.exitCode !== null || p.signalCode !== null) return; const t = setTimeout(() => p.kill('SIGKILL'), 5000); p.kill('SIGTERM'); await p.exited; clearTimeout(t); children.delete(p); }
function get(pathname) {
 return new Promise((resolve, reject) => {
  const q = https.get(base + pathname, { rejectUnauthorized: false, timeout: 3000 }, r => { let s = ''; r.setEncoding('utf8'); r.on('data', c => { s += c; }); r.on('end', () => resolve({ status: r.statusCode, headers: r.headers, body: s })); });
  q.on('timeout', () => q.destroy(Error('timeout'))); q.on('error', reject);
 });
}
async function until(fn, label, limit = 300) { for (let n = 0; n < limit; n++) { if (await fn()) return; await sleep(200); } throw Error('待ち上限: ' + label); }
const codeOf = () => { const m = [...host.err.matchAll(/SEM_SETUP_CODE code=([0-9A-Z-]{19}) /g)]; return m.length ? m[m.length - 1][1] : null; };

async function client(n) {
 const context = await browser.newContext({ ignoreHTTPSErrors: true, extraHTTPHeaders: { 'x-test-client': '203.0.117.' + n } });
 const external = [], logs = [], errors = [], urls = [];
 await context.route('**/*', route => { const u = new URL(route.request().url()); if (u.hostname !== 'localhost') { external.push(u.hostname); return route.abort(); } return route.continue(); });
 const page = await context.newPage(); page.setDefaultTimeout(10000);
 page.on('console', m => logs.push(m.text())); page.on('pageerror', e => errors.push(e.message)); page.on('request', r => urls.push(r.url()));
 return { context, page, external, logs, errors, urls };
}
const stateOf = page => page.locator('main').getAttribute('data-state');
// 状態の到達を待つ（時間ではなく状態）。「作成する」はDB作成と全migrationの適用を含み、CPUが混む（同じジョブの背景レーン実行中など）と10秒を超えるため、待ちの上限は60秒にする。
async function waitState(page, name) { await page.waitForFunction(n => document.querySelector('main')?.dataset.state === n, name, { timeout: 60000 }); }
async function shoot(page, name) {
 if (!shots) return;
 fs.mkdirSync(shots, { recursive: true });
 for (const width of [390, 1440]) for (const scheme of ['light', 'dark']) {
  await page.setViewportSize({ width, height: 900 }); await page.emulateMedia({ colorScheme: scheme });
  await page.screenshot({ path: path.join(shots, `${name}-${width}-${scheme}.png`), fullPage: true });
 }
 await page.emulateMedia({ colorScheme: null }); await page.setViewportSize({ width: 1280, height: 800 });
}
async function layoutOk(page, label) {
 for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
  await page.setViewportSize({ width, height: 844 }); await page.emulateMedia({ colorScheme: scheme });
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${label}：幅${width}・${scheme}で横はみ出しなし`);
 }
 await page.emulateMedia({ colorScheme: null }); await page.setViewportSize({ width: 1280, height: 800 });
}
const alertText = page => page.locator('#fs-error').innerText();
const stored = page => page.evaluate(() => JSON.stringify({ l: { ...localStorage }, s: { ...sessionStorage } }));
const hasError = (page, part) => page.waitForFunction(t => document.querySelector('#fs-error').textContent.includes(t), part);
const wake = page => page.evaluate(() => document.dispatchEvent(new Event('visibilitychange'))); // 裏から戻ったときの読み直し（定期読取を待たない）
async function fillMail(page, over = {}) {
 const v = { host: 'smtp.example.invalid', username: SMTP_USER, password: SMTP_PASSWORD, from: FROM, name: 'SEM 合成', recipient: RECIPIENT, ...over };
 await page.locator('#fs-mail-host').fill(v.host); await page.locator('#fs-mail-username').fill(v.username); await page.locator('#fs-mail-password').fill(v.password);
 await page.locator('#fs-mail-from').fill(v.from); await page.locator('#fs-mail-from-name').fill(v.name); await page.locator('#fs-mail-recipient').fill(v.recipient);
}
const sendButton = page => page.getByRole('button', { name: '保存して確認メールを送る' });
const count = (c, pathname) => c.urls.filter(u => new URL(u).pathname === pathname).length;

// ---- 合成ホスト ----
async function synthetic(mode, name) {
 const dir = path.join(root, name);
 const p = start({ SEM_FIRST_SETUP_MAIL_DIRECTORY: dir, ASPNETCORE_URLS: 'http://127.0.0.1:' + upstreamPort }, checksDll, ['--first-setup-mail-host', mode]);
 p.dir = dir; host = p; hosts.push(p);
 await until(() => { if (p.exitCode !== null) throw Error('合成ホストが終了しました: ' + lines(p.err).slice(-5).join('|')); return codeOf() && /SEM_SETUP_WAITING stage=/.test(p.err); }, '合成ホストの起動');
 return p;
}
const advance = (p, seconds) => { p.offset = (p.offset ?? 0) + seconds; fs.writeFileSync(path.join(p.dir, 'clock-offset'), String(p.offset)); };
const read = (p, file) => fs.readFileSync(path.join(p.dir, file), 'utf8');
async function mailToken(p, n) {
 await until(() => fs.existsSync(path.join(p.dir, `mail-${n}.txt`)), `確認メール${n}通目`, 50);
 const m = new RegExp('https://localhost:'+(19876+PO)+'/#mail-verify=([A-Za-z0-9_-]{43})\\n').exec(read(p, `mail-${n}.txt`));
 assert(m, '確認メールにリンクがありません');
 secrets.push(m[1]); return m[1];
}
async function enterCode(page) {
 await page.getByLabel('初期設定コード').fill(codeOf());
 await page.getByRole('button', { name: '確認する' }).click();
}

(async () => {
 try {
  const cert = path.join(root, 'proxy.crt'), key = path.join(root, 'proxy.key');
  execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', key, '-out', cert, '-days', '1', '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost'], { stdio: 'ignore' }); fs.chmodSync(key, 0o600);
  proxy = https.createServer({ cert: fs.readFileSync(cert), key: fs.readFileSync(key) }, (req, res) => {
   const headers = { ...req.headers, 'x-forwarded-proto': 'https', 'x-forwarded-for': req.headers['x-test-client'] || '127.0.0.1' }; delete headers['x-test-client'];
   const q = http.request({ hostname: '127.0.0.1', port: upstreamPort, path: req.url, method: req.method, headers }, up => { res.writeHead(up.statusCode, up.headers); up.pipe(res); });
   q.on('error', () => { res.writeHead(502); res.end(); }); req.pipe(q);
  });
  await new Promise(resolve => proxy.listen((19876+PO), '127.0.0.1', resolve));
  browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined, args: ['--no-sandbox'] });

  // ---- 空の配置で製品ホストを起動（段階A：DBなし）----
  const dir = path.join(root, 'layout'); fs.mkdirSync(dir); fs.chmodSync(root, 0o777); fs.chmodSync(dir, 0o777);
  const db = path.join(dir, 'data', 'sem.sqlite'), keys = path.join(dir, 'data', 'keys');
  host = start({ SEM_APPLICATION_MODE: 'authenticated', SEM_AUTH_ORIGIN: base, SEM_AUTH_DATABASE: db, SEM_AUTH_KEYS_DIRECTORY: keys, SEM_AUTH_BACKUP_DIRECTORY: path.join(dir, 'startup'), SEM_BACKUP_DIRECTORY: path.join(dir, 'backup'), SEM_AUTH_TRUSTED_PROXIES: '127.0.0.1' });
  await until(() => { if (host.exitCode !== null) throw Error('起動できません: ' + lines(host.err).slice(-5).join('|')); return codeOf() && /SEM_SETUP_WAITING stage=/.test(host.err); }, '初期化待ちとコード');
  check(/SEM_SETUP_WAITING stage=storage/.test(host.err) && !fs.existsSync(db), '空の配置：初期化待ち（段階A）で待機し、DBを作らない');
  const code = codeOf();

  // ---- 画面の配信 ----
  const page0 = await get('/');
  check(page0.status === 503 && /^text\/html/.test(page0.headers['content-type']) && page0.headers['retry-after'] && /no-store/.test(page0.headers['cache-control']) && /script-src 'self'/.test(page0.headers['content-security-policy']) && page0.body.includes('SEM の初期設定'), '画面：GET / は初期設定の画面（503・Retry-After・no-store・CSP）');
  check(!page0.body.includes(code) && !/Exception|   at /.test(page0.body), '画面：HTMLにコード・例外本文を含まない');
  const script0 = await get('/assets/first-setup-view.js');
  check(script0.status === 200 && /^text\/javascript/.test(script0.headers['content-type']) && !/innerHTML|outerHTML|insertAdjacentHTML|document\.write|eval\(|new Function|localStorage|sessionStorage|https?:\/\//.test(script0.body), '画面：scriptは200・textContentだけ・端末ストレージ・外部通信なし');
  check(JSON.stringify(JSON.parse((await get('/api/first-setup/state')).body)) === '{"stage":"code"}', 'API：セッション前の状態は code だけ');

  // ---- ① コード（誤り・試行制限）----
  const a = await client(1);
  await a.page.goto(base + '/');
  await waitState(a.page, 'code');
  check((await a.page.title()) === '初期設定 — SEM' && await a.page.locator('h1').innerText() === 'SEM の初期設定', 'コード：画面の見出し・タイトル');
  check(await a.page.getByLabel('初期設定コード').getAttribute('autocomplete') === 'one-time-code', 'コード：入力欄にラベル（初期設定コード）と autocomplete=one-time-code');
  check(await a.page.locator('[data-panel=code]').isVisible() && await a.page.locator('[data-panel=storage]').isHidden() && await a.page.locator('[data-panel=admin]').isHidden(), 'コード：コード入力だけを表示');
  await shoot(a.page, '1-code');
  await layoutOk(a.page, 'コード');
  await a.page.getByLabel('初期設定コード').fill('');
  await a.page.getByRole('button', { name: '確認する' }).click();
  check((await alertText(a.page)).includes('入力してください') && await a.page.getByLabel('初期設定コード').getAttribute('aria-invalid') === 'true', 'コード：空欄はエラー通知（role=alert）と aria-invalid');
  await a.page.getByLabel('初期設定コード').fill('AAAA-AAAA-AAAA-AAAA');
  await a.page.getByRole('button', { name: '確認する' }).click();
  await a.page.waitForFunction(() => document.querySelector('#fs-error').textContent.includes('正しくない'));
  check(await alertText(a.page) === 'コードが正しくないか、有効期限が切れています。' && await a.page.locator('#fs-error').getAttribute('role') === 'alert', 'コード：誤りは「正しくないか、有効期限が切れています」（role=alert）');
  check(await a.page.getByLabel('初期設定コード').inputValue() === '' && await stateOf(a.page) === 'code', 'コード：送信後は入力欄を空にして段階は code のまま（成功表示にしない）');
  await shoot(a.page, '1b-code-error');
  // 期限切れは誤りと同じ固定語（応答の注入。実際の30分待ちは行わない）。
  await a.page.route('**/api/first-setup/code', r => r.fulfill({ status: 400, contentType: 'application/json', body: '{"code":"invalid-code"}' }), { times: 1 });
  await a.page.getByLabel('初期設定コード').fill(code);
  await a.page.getByRole('button', { name: '確認する' }).click();
  await a.page.waitForFunction(() => document.querySelector('#fs-error').textContent.includes('有効期限'));
  check(await stateOf(a.page) === 'code', 'コード：期限切れ相当（注入した 400 invalid-code）でも次へ進まない');
  // 新しいコードの発行（常に 202 の依頼として表示。発行・抑止を区別しない）。
  await a.page.getByRole('button', { name: '新しいコードを発行' }).click();
  await a.page.waitForFunction(() => document.querySelector('#fs-live').textContent.includes('新しいコードの発行を依頼'));
  check(!(await a.page.locator('main').innerText()).includes(code), '新しいコード：依頼の表示だけでコードを画面へ出さない');
  // 試行制限：別の接続元（429 rate-limited）。
  const b = await client(2);
  await b.page.goto(base + '/'); await waitState(b.page, 'code');
  let limited = false;
  for (let n = 0; n < 8 && !limited; n++) {
   await b.page.getByLabel('初期設定コード').fill('BBBB-BBBB-BBBB-BBB' + n);
   await b.page.getByRole('button', { name: '確認する' }).click();
   await b.page.waitForFunction(() => document.querySelector('#fs-error').textContent !== '' && !document.querySelector('#fs-code-submit').disabled);
   limited = (await alertText(b.page)).includes('試行回数が多すぎます');
  }
  check(limited && await stateOf(b.page) === 'code', 'コード：誤りを重ねると「試行回数が多すぎます」（429）');

  // ---- ① 正しいコード → ②（別ブラウザーは busy-elsewhere）----
  const latest = codeOf();
  await a.page.getByLabel('初期設定コード').fill(latest);
  await a.page.getByRole('button', { name: '確認する' }).click();
  await waitState(a.page, 'storage');
  check(/SEM_SETUP_CODE_ACCEPTED/.test(host.err), '正しいコード：受理（ログに SEM_SETUP_CODE_ACCEPTED）');
  check(await a.page.locator('h2:visible').innerText() === 'データベースと暗号鍵の作成' && (await a.page.locator('[data-panel=storage]').innerText()).includes('作成先はサーバーの設定で決まっています'), '作成：段階Aの案内（作成先は変更できない旨）');
  await shoot(a.page, '2-storage');
  await layoutOk(a.page, '作成');
  const other = await client(3);
  await other.page.goto(base + '/'); await waitState(other.page, 'busy-elsewhere');
  check((await other.page.locator('[data-panel=busy-elsewhere]').innerText()).includes('別のブラウザーで初期設定が進行中です'), '別のブラウザー：busy-elsewhere の案内（操作は出さない）');
  check(await other.page.locator('[data-panel=storage] button:visible, [data-panel=admin] button:visible').count() === 0, '別のブラウザー：作成・管理者の操作を出さない');
  await shoot(other.page, '2b-busy-elsewhere');
  await other.context.close();

  // ---- ② 失敗・停止の表示（応答の注入。製品は作成の失敗を起こせないため）→ 実際の作成 ----
  await a.page.route('**/api/first-setup/storage', r => r.fulfill({ status: 500, contentType: 'application/json', body: '{"stage":"failed","step":"migrate","retryLeft":2}' }), { times: 1 });
  await a.page.getByRole('button', { name: '作成する' }).click();
  await waitState(a.page, 'failed');
  const failedText = await a.page.locator('#fs-failed-text').innerText();
  check(failedText === '作成に失敗しました（段階：データベースの初期化）。作りかけのものは取り消しました。もう一度試せます（残り2回）。', '作成の失敗：段階の日本語名・取り消し済み・残り回数（注入）');
  await shoot(a.page, '3-failed');
  await a.page.route('**/api/first-setup/storage', r => r.fulfill({ status: 500, contentType: 'application/json', body: '{"stage":"stopped"}' }), { times: 1 });
  await a.page.getByRole('button', { name: 'もう一度試す' }).click();
  await waitState(a.page, 'stopped');
  check((await a.page.locator('[data-panel=stopped]').innerText()).includes('SEM_SETUP_STORAGE') && await a.page.locator('button:visible').count() === 0, '作成の停止：運用者への案内だけで操作を出さない（注入）');
  await shoot(a.page, '3b-stopped');
  check(!fs.existsSync(db), '注入した失敗・停止の間は実際のDBを作っていない');
  await a.page.reload(); await waitState(a.page, 'storage');
  check(fs.existsSync(path.join(dir, 'data')), '再読込：サーバーの状態（storage）を取り直す');
  await a.page.getByRole('button', { name: '作成する' }).click();
  await waitState(a.page, 'applying').catch(() => {});
  await waitState(a.page, 'mail');
  check(fs.existsSync(db) && fs.existsSync(keys) && /SEM_SETUP_STORAGE result=initialized/.test(host.err), '作成：実際にDB・鍵を一時配置へ作る（SEM_SETUP_STORAGE result=initialized）');
  check(await a.page.locator('[data-panel=mail]').isVisible() && await a.page.locator('[data-panel=admin]').isHidden(), '順番：作成の次はメール送信の設定で、管理者の入力は出さない');
  check(await a.page.locator('#fs-mail-password').getAttribute('autocomplete') === 'new-password' && (await a.page.locator('#fs-mail-port option').allInnerTexts()).join() === '587,465,2525', '③：パスワードは new-password・ポートは587／465／2525');
  const mailText = await a.page.locator('[data-panel=mail]').innerText();
  check(mailText.includes('SEM_SETUP_WEB=disabled') && mailText.includes('docs/auth/INIT-STORAGE-DEPLOY.ja.md') && mailText.includes('SMTPは必要'), '③：画面で設定できない場合の次の操作（コマンド。SMTPは同じく必要）');
  await fillMail(a.page, { host: 'localhost' });
  await sendButton(a.page).click();
  await hasError(a.page, '内部ネットワーク');
  check(await stateOf(a.page) === 'mail' && (await alertText(a.page)).includes('入力した送り先') && (await alertText(a.page)).includes('もう一度送ってください'), '③：実製品は localhost を address-rejected にし、mail のまま次の操作を示す');
  check(/SEM_SETUP_MAIL result=address-rejected/.test(host.err), '③：ログは固定語だけ');
  const direct = await a.page.evaluate(async () => {
   const t = (await (await fetch('/api/first-setup/csrf', { credentials: 'same-origin' })).json()).token;
   const r = await fetch('/api/first-setup/admin', { method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': t }, body: JSON.stringify({ operationId: 'a'.repeat(32), email: 'first-admin@example.invalid', displayName: '合成' }) });
   return [r.status, await r.text()];
  });
  check(direct[0] === 409 && direct[1] === '{"code":"mail-required"}' && !/SEM_SETUP_ADMIN/.test(host.err), '④：確認前に直接送っても 409 mail-required（作成しない）');
  await stop(host);
  const realOutput = host.out + host.err;
  check(realOutput.split('\n').filter(l => l.includes(latest)).length === 1 && !realOutput.includes(RECIPIENT) && !realOutput.includes(SMTP_PASSWORD) && !realOutput.includes(root + '/layout/data/keys/'), '実製品ホストの出力：コードは起動ログの1行だけ・宛先・パスワード・鍵のパスを出さない');

  // ---- 合成ホスト（段階A）：③の送信→別ブラウザー・新しいタブ・古いリンク→④→通常起動 ----
  const main = await synthetic('stage-a', 'stage-a');
  const s1 = await client(11);
  await s1.page.goto(base + '/'); await waitState(s1.page, 'code');
  await enterCode(s1.page); await waitState(s1.page, 'storage');
  await s1.page.getByRole('button', { name: '作成する' }).click(); await waitState(s1.page, 'mail');
  await shoot(s1.page, '4-mail');
  await layoutOk(s1.page, 'メール設定');

  // 無操作で限定セッションが切れた：コードからやり直せる。
  advance(main, 16 * 60); await wake(s1.page); await waitState(s1.page, 'code');
  check((await alertText(s1.page)).startsWith('確認の期限が切れました。コードの入力からやり直してください。') && (await alertText(s1.page)).includes('新しいコードを発行'), '期限切れ：コードの画面と次の操作');
  await s1.page.getByRole('button', { name: '新しいコードを発行' }).click();
  await until(() => (main.err.match(/SEM_SETUP_CODE code=/g) ?? []).length === 2, '再発行したコード');
  await enterCode(s1.page); await waitState(s1.page, 'mail');
  check(await s1.page.locator('#fs-mail-password').inputValue() === '', '期限切れ：パスワードの入力は捨てる');

  // 入力の誤り→接続先の誤り→直して送る（送信は1分に1回）。
  await fillMail(s1.page, { password: '' });
  await sendButton(s1.page).click(); await hasError(s1.page, 'パスワードを確認してください');
  check(await s1.page.locator('#fs-mail-password').getAttribute('aria-invalid') === 'true' && await stateOf(s1.page) === 'mail', '③：invalid-input は該当の欄に aria-invalid');
  await fillMail(s1.page, { host: 'wrong.example.invalid' });
  await sendButton(s1.page).click(); await hasError(s1.page, '内部ネットワーク');
  check(await stateOf(s1.page) === 'mail' && await s1.page.locator('#fs-mail-password').inputValue() === SMTP_PASSWORD, '③：送信の失敗は mail のまま・入力を残す');
  await s1.page.locator('#fs-mail-host').fill('smtp.example.invalid');
  await sendButton(s1.page).click(); await hasError(s1.page, '送信は1分に1回まで');
  check(await alertText(s1.page) === '送信は1分に1回までです。少し待ってから送ってください。' && await stateOf(s1.page) === 'mail', '③：1分以内の送り直しは待つように示す');
  await s1.page.route('**/api/first-setup/mail', r => r.fulfill({ status: 429, contentType: 'application/json', body: '{"code":"send-limit"}' }), { times: 1 });
  await sendButton(s1.page).click(); await hasError(s1.page, '上限');
  const limit = await alertText(s1.page);
  check(limit.includes('待っても送れません') && limit.includes('再起動') && limit.includes('SEM_SETUP_WEB=disabled') && !limit.includes('少し待って'), '③：上限（send-limit。応答の注入）は待っても送れないことと次の操作を示す');
  advance(main, 61);
  const posts = count(s1, '/api/first-setup/mail');
  await sendButton(s1.page).dblclick(); await waitState(s1.page, 'mail-sent-verify');
  check(count(s1, '/api/first-setup/mail') === posts + 1, '③：二重クリックでも POST は1回');
  check((await s1.page.locator('#fs-wait-text').innerText()) === RECIPIENT + 'に確認メールを送りました。届いたメールのリンクをこのブラウザーで開いてください（30分以内）。', '確認待ち：送り先と次の操作');
  check(await s1.page.getByRole('button', { name: '確認メールを再送' }).isVisible() && await s1.page.getByRole('button', { name: '入力をやり直す' }).isVisible(), '確認待ち：再送・やり直し');
  await shoot(s1.page, '5-waiting');
  await layoutOk(s1.page, '確認待ち');
  const oldToken = await mailToken(main, 1);

  // 再送：同じ入力を新しい operationId で送り、前のリンクは使えなくなる。
  advance(main, 61);
  await s1.page.getByRole('button', { name: '確認メールを再送' }).click();
  const token = await mailToken(main, 2);
  await waitState(s1.page, 'mail-sent-verify');
  check(token !== oldToken, '再送：新しいリンク');
  const stale = await s1.context.newPage(); stale.setDefaultTimeout(10000);
  await stale.goto(base + '/#mail-verify=' + oldToken); await waitState(stale, 'mail-confirm');
  await stale.getByRole('button', { name: '受信を確認して設定する' }).click();
  await hasError(stale, 'このリンクは使えません');
  check(await stateOf(stale) === 'mail-sent-verify' && (await alertText(stale)) === 'このリンクは使えません（期限切れ・使用済み、または新しい確認メールを送った後の古いリンクです）。新しい確認メールのリンクを開いてください。' && !/SEM_SETUP_MAIL_VERIFIED/.test(main.err), '古いリンク：400 の文言で、確認済みにしない');
  check(await stale.getByRole('button', { name: '確認メールを再送' }).isHidden() && await stale.getByRole('button', { name: '入力をやり直す' }).isVisible(), '入力の無いタブ：再送は出さず、入力のやり直しを出す');
  await stale.close();

  // メールソフトが文字を足した・欠けたリンク：黙って無視せず、URLから消して次の操作を示す。
  for (const [fragment, label] of [[token + '.', '余分な文字'], [token.slice(0, 20), '欠け']]) {
   const broken = await s1.context.newPage(); broken.setDefaultTimeout(10000);
   await broken.goto(base + '/#mail-verify=' + fragment); await waitState(broken, 'mail-sent-verify');
   await hasError(broken, 'リンクを読み取れませんでした');
   check(broken.url() === base + '/' && (await alertText(broken)).includes('リンク全体をコピー') && !/SEM_SETUP_MAIL_VERIFIED/.test(main.err), `壊れたリンク（${label}）：URLから消し、貼り直しを示し、確認しない`);
   await broken.close();
  }

  // 別のブラウザーで開く：案内だけで、トークンは送らない。
  const elsewhere = await client(12);
  await elsewhere.page.goto(base + '/#mail-verify=' + token); await waitState(elsewhere.page, 'busy-elsewhere');
  check((await elsewhere.page.locator('[data-panel=busy-elsewhere]').innerText()).includes('初期設定を始めたブラウザーでこのリンクを開いてください。'), '別のブラウザー：始めたブラウザーで開くように示す');
  check(!elsewhere.page.url().includes('mail-verify') && count(elsewhere, '/api/first-setup/mail/verify') === 0 && await stateOf(s1.page) === 'mail-sent-verify', '別のブラウザー：URLから消し、トークンを送らず、元のタブは変わらない');
  await shoot(elsewhere.page, '6-link-elsewhere');
  await layoutOk(elsewhere.page, '別のブラウザー');
  await elsewhere.context.close();

  // 同じブラウザーの新しいタブで開く→受信を確認→元のタブは定期読取で④へ。
  const tab = await s1.context.newPage(); tab.setDefaultTimeout(10000);
  await tab.goto(base + '/#mail-verify=' + token); await waitState(tab, 'mail-confirm');
  check(tab.url() === base + '/', 'リンク：トークンはURLから消える');
  await shoot(tab, '7-confirm');
  await layoutOk(tab, '受信の確認');
  await tab.getByRole('button', { name: '受信を確認して設定する' }).click(); await waitState(tab, 'admin');
  check(/SEM_SETUP_MAIL_VERIFIED/.test(main.err), '受信確認：SEM_SETUP_MAIL_VERIFIED');
  await waitState(s1.page, 'admin');
  check(await s1.page.getByLabel('メールアドレス').inputValue() === RECIPIENT && await tab.getByLabel('メールアドレス').inputValue() === '', '④：送ったタブの初期値は③の送り先');
  check((await s1.page.locator('#fs-admin-hint').innerText()) === 'このアドレスに確認メールを送ります。メールのリンクから最初のパスキーを登録します。', '④：案内文');
  await shoot(s1.page, '8-admin');
  await layoutOk(s1.page, '管理者入力');

  // ④から③へ戻って、また戻れる。
  await s1.page.getByRole('button', { name: 'メール設定をやり直す' }).click(); await waitState(s1.page, 'mail');
  check(await s1.page.locator('#fs-mail-host').inputValue() === 'smtp.example.invalid' && await s1.page.locator('#fs-mail-password').inputValue() === '', 'やり直し：入力は残り、パスワードは消えている');
  await s1.page.getByRole('button', { name: '管理者の登録へ戻る' }).click(); await waitState(s1.page, 'admin');

  await s1.page.getByLabel('メールアドレス').fill('not-an-email'); await s1.page.getByLabel('表示名').fill(NAME);
  await s1.page.getByRole('button', { name: '登録を始める' }).click(); await hasError(s1.page, '形式が正しくありません');
  check(await stateOf(s1.page) === 'admin' && await s1.page.getByLabel('メールアドレス').getAttribute('aria-invalid') === 'true', '④：形式の誤りは admin のまま');
  await s1.page.getByLabel('メールアドレス').fill(EMAIL);
  await s1.page.getByRole('button', { name: '登録を始める' }).click(); await waitState(s1.page, 'mail-sent');
  check(await s1.page.locator('[data-panel=mail-sent]').innerText().then(t => t.includes('最初のパスキーを登録') && t.includes('届かない場合')), '④：確認メールの次の操作と、届かない場合の操作');
  await until(() => main.exitCode !== null, '合成ホストの終了', 100);
  check(main.exitCode === 0 && /SEM_SETUP_ADMIN result=pending mail=sent/.test(main.err) && /SEM_SETUP_DONE/.test(main.err), '④：mail-sent→SEM_SETUP_DONE・終了コード0');
  const adminMail = read(main, 'admin-mail.txt'), setupToken = /\/#\/account\/setup\?token=([A-Za-z0-9_-]{43})\n/.exec(adminMail);
  check(!!setupToken && !adminMail.includes('mode=terminal'), '④のメール：/#/account/setup?token=（mode=terminal なし）');
  secrets.push(setupToken[1]);
  // 残ったタブ：つながらない間は画面を残して読み直し、通常起動していれば次の操作を示す（勝手に移動しない）。
  await wake(tab); await hasError(tab, UNREACHABLE);
  check(await stateOf(tab) === 'admin', '接続できない間：画面と入力を残す');
  await tab.route('**/api/first-setup/state', r => r.fulfill({ status: 404, body: '' }));
  await tab.route('**/health/ready', r => r.fulfill({ status: 200, contentType: 'application/json', body: '{"status":"ready"}' }));
  await wake(tab); await tab.waitForSelector('#fs-handoff-link:not([hidden])');
  check(await stateOf(tab) === 'handoff' && (await tab.locator('#fs-handoff-text').innerText()).includes('届いたメールのリンクを開いて'), '別のタブで完了：通常起動の後に次の操作を示す');
  const firstStorage = await stored(s1.page);

  // ---- 合成ホスト：確認待ちの間の再起動（コンテナの作り直し）→コードからやり直せる ----
  let again = await synthetic('stage-a', 'restart');
  const s2 = await client(13);
  await s2.page.goto(base + '/'); await waitState(s2.page, 'code');
  await enterCode(s2.page); await waitState(s2.page, 'storage');
  await s2.page.getByRole('button', { name: '作成する' }).click(); await waitState(s2.page, 'mail');
  await fillMail(s2.page); await sendButton(s2.page).click(); await waitState(s2.page, 'mail-sent-verify');
  const lost = await mailToken(again, 1);
  await stop(again);
  await wake(s2.page); await hasError(s2.page, UNREACHABLE);
  check(await stateOf(s2.page) === 'mail-sent-verify', '再起動の途中：画面を残す');
  again = await synthetic('stage-a', 'restart');
  await wake(s2.page); await waitState(s2.page, 'code');
  check((await alertText(s2.page)).startsWith('確認の期限が切れました。'), '再起動の後：コードの入力からやり直すと示す');
  // 同じタブへ古いリンクを貼り付けても（ハッシュだけの移動）、URLから消して同じ案内。
  await s2.page.evaluate(t => { location.hash = 'mail-verify=' + t; }, lost);
  await s2.page.waitForFunction(() => location.hash === '');
  await hasError(s2.page, '確認の期限が切れました');
  await enterCode(s2.page); await waitState(s2.page, 'mail');
  check(await s2.page.locator('#fs-mail-host').inputValue() === 'smtp.example.invalid', '再起動の後：③からやり直せる（入力は残る）');
  await stop(again);

  // ---- 合成ホスト：環境変数でメール設定済み（③を飛ばす）----
  const env = await synthetic('env-mail', 'env-mail');
  const s3 = await client(14);
  await s3.page.goto(base + '/'); await waitState(s3.page, 'code');
  await enterCode(s3.page); await waitState(s3.page, 'admin');
  check(await s3.page.locator('[data-panel=mail]').isHidden(), 'SEM_MAIL_* あり：②を飛ばした段階Bで admin が直接出る');
  await s3.page.getByRole('button', { name: 'メール設定をやり直す' }).click(); await waitState(s3.page, 'mail');
  await s3.page.getByRole('button', { name: '管理者の登録へ戻る' }).click(); await waitState(s3.page, 'admin');
  // 環境変数の設定で送れない場合に備え、この配置でも画面から設定し直して確認できる（段階は admin のまま）。
  await s3.page.getByRole('button', { name: 'メール設定をやり直す' }).click(); await waitState(s3.page, 'mail');
  await fillMail(s3.page); await sendButton(s3.page).click(); await waitState(s3.page, 'mail-sent-verify');
  const envToken = await mailToken(env, 1);
  await wake(s3.page); await s3.page.waitForTimeout(500);
  check(await stateOf(s3.page) === 'mail-sent-verify' && await s3.page.getByRole('button', { name: '管理者の登録へ戻る' }).isVisible() && (await s3.page.locator('#fs-wait-next').innerText()).includes('その画面で登録を続けて'), 'SEM_MAIL_* あり：確認待ちは読み直しで消えず、戻る操作と続け方を示す');
  const envTab = await s3.context.newPage(); envTab.setDefaultTimeout(10000);
  await envTab.goto(base + '/#mail-verify=' + envToken); await waitState(envTab, 'mail-confirm');
  await envTab.getByRole('button', { name: '受信を確認して設定する' }).click(); await waitState(envTab, 'admin');
  check(/SEM_SETUP_MAIL_VERIFIED/.test(env.err), 'SEM_MAIL_* あり：受信を確認できる');
  await s3.page.getByRole('button', { name: '管理者の登録へ戻る' }).click(); await waitState(s3.page, 'admin');
  await s3.page.getByLabel('メールアドレス').fill(EMAIL); await s3.page.getByLabel('表示名').fill(NAME);
  await s3.page.getByRole('button', { name: '登録を始める' }).click(); await waitState(s3.page, 'mail-sent');
  await until(() => env.exitCode !== null, '合成ホストの終了', 100);
  check(env.exitCode === 0 && fs.existsSync(path.join(env.dir, 'admin-mail.txt')), 'SEM_MAIL_* あり：そのまま登録できる');

  // ---- 漏えいの確認 ----
  const codes = hosts.flatMap(p => [...p.err.matchAll(/SEM_SETUP_CODE code=([0-9A-Z-]{19}) /g)].map(m => m[1])).concat(code, latest);
  for (const [name, c] of [['A', a], ['B', b], ['S1', s1], ['S2', s2], ['S3', s3]]) {
   check(c.errors.length === 0, `${name}：ページ例外0`);
   check(c.external.length === 0, `${name}：外部通信0`);
   const values = [...codes, ...secrets, EMAIL, RECIPIENT];
   check(!c.logs.some(t => values.some(v => t.includes(v))), `${name}：console にコード・パスワード・宛先・トークンを出さない`);
   // 検査がリンクを開くときのページ移動はトークンを含み得る（ハッシュはサーバーへ送られない）。API と資産の要求には含めない。
   check(!c.urls.filter(u => new URL(u).pathname !== '/').some(u => values.some(v => u.includes(v) || u.includes(encodeURIComponent(v)))), `${name}：要求先にコード・パスワード・宛先・トークンを含めない`);
  }
  const dumps = [firstStorage, await stored(s2.page), await stored(s3.page), await stored(a.page)].join();
  check(![...codes, ...secrets, RECIPIENT, 'example.invalid'].some(v => dumps.includes(v)), '端末ストレージにコード・パスワード・宛先・トークンを書かない');
  const outputs = hosts.map(p => p.out + p.err).join('\n');
  check(![...secrets, EMAIL, RECIPIENT, SMTP_USER].some(v => outputs.includes(v)), '合成ホストの出力：パスワード・宛先・ユーザー名・トークンを出さない');

  console.log(`初回設定の画面の集中検査 ${checks}検査: 成功（合成の一時配置・合成コード・合成HTTPS・偽SMTP。実DB・実鍵・実volume・実SMTP・実メール・パスキー登録・実機・人の受入は未確認）`);
 } catch (e) {
  console.error('診断: 直前に成功した検査=' + lastCheck);
  if (host) console.error('診断: ホスト exit=' + host.exitCode + ' 標準エラー（末尾・コード行は伏せる）\n  ' + lines(host.err).slice(-8).map(l => l.replace(/code=[0-9A-Z-]+/, 'code=***')).join('\n  '));
  console.error(e); process.exitCode = 1;
 } finally {
  for (const p of [...children]) await stop(p);
  if (browser) await browser.close();
  if (proxy) proxy.close();
  fs.rmSync(root, { recursive: true, force: true });
 }
})();
