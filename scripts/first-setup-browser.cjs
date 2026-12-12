'use strict';
// 初回設定のWeb化 PR⑤（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 7・8章）の集中検査。SEM_FOCUSED_FIRST_SETUP=1 のときだけ実行する。
// 実製品ホスト（SEM_PRODUCT_DLL）を、合成の空の一時配置・明示の実認証モード・メール未設定で起動し、標準エラーの SEM_SETUP_CODE 行から合成コードを取る（実DB・実鍵・実volumeには触れない）。
// 公開Origin（https://localhost:19876）は合成の自己署名HTTPSのリバースプロキシ（信頼プロキシ1段）で与える。
// 流れ：誤りコード・試行制限→正しいコード→別ブラウザー（busy-elsewhere）→DB・鍵の作成（注入した失敗・停止の表示→実際の作成）→管理者の入力（形式誤り→メール未設定の経路）→
// 同じプロセスで通常起動へ→既存の #/account/setup へ引き継ぎ（トークンは遷移後に URL から消える）→確認→メール送信設定の段階まで。
// 確認できないこと：メール送信設定（SMTP）を伴う最初のパスキー登録とログイン（既存の集中検査 SEM_FOCUSED_MAIL_SETTINGS・SEM_SETUP が担う）・実機・実メール・公開環境・人の受入。
// SEM_FIRST_SETUP_SHOTS=<dir> を与えると、各段階の画面（390／1440 × ライト／ダーク）をそこへ保存する（リポジトリへは入れない）。
const assert = require('node:assert/strict'), fs = require('node:fs'), os = require('node:os'), path = require('node:path'), http = require('node:http'), https = require('node:https');
const { spawn, execFileSync } = require('node:child_process');
const { chromium } = require('playwright');

if (process.env.SEM_FOCUSED_FIRST_SETUP !== '1') { console.log('初回設定の画面の集中検査: 対象外（SEM_FOCUSED_FIRST_SETUP=1 のときだけ実行）'); process.exit(0); }
const web = process.env.SEM_PRODUCT_DLL;
assert(web && path.basename(web) === 'Sem.Web.dll', 'SEM_PRODUCT_DLL（Sem.Web.dll）が必要です');
const dotnet = process.env.DOTNET_COMMAND || 'dotnet', base = 'https://localhost:19876', upstreamPort = 19877;
const shots = process.env.SEM_FIRST_SETUP_SHOTS || '';
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sem-first-setup-'));
const asRoot = process.getuid && process.getuid() === 0;
const children = new Set();
let browser, proxy, checks = 0, lastCheck = '', host;
const check = (value, label) => { assert(value, label); lastCheck = label; checks++; };
const sleep = ms => new Promise(r => setTimeout(r, ms));
const lines = s => s.split('\n').map(x => x.trim()).filter(Boolean);
const EMAIL = 'first-admin@example.invalid', NAME = '合成 初期管理者';

// root で実行すると製品は作成を拒否する（root-not-allowed）。root のときだけ権限を落として起動する（CI は非root）。
function start(env) {
 const cmd = asRoot ? 'setpriv' : dotnet;
 const args = asRoot ? ['--reuid=65534', '--regid=65534', '--clear-groups', dotnet, web] : [web];
 const p = spawn(cmd, args, { cwd: path.dirname(web), stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, DOTNET_CLI_HOME: root, HOME: root, ASPNETCORE_URLS: 'http://127.0.0.1:' + upstreamPort, ...env } });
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
async function waitState(page, name) { await page.waitForFunction(n => document.querySelector('main')?.dataset.state === n, name); }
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

(async () => {
 try {
  const cert = path.join(root, 'proxy.crt'), key = path.join(root, 'proxy.key');
  execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', key, '-out', cert, '-days', '1', '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost'], { stdio: 'ignore' }); fs.chmodSync(key, 0o600);
  proxy = https.createServer({ cert: fs.readFileSync(cert), key: fs.readFileSync(key) }, (req, res) => {
   const headers = { ...req.headers, 'x-forwarded-proto': 'https', 'x-forwarded-for': req.headers['x-test-client'] || '127.0.0.1' }; delete headers['x-test-client'];
   const q = http.request({ hostname: '127.0.0.1', port: upstreamPort, path: req.url, method: req.method, headers }, up => { res.writeHead(up.statusCode, up.headers); up.pipe(res); });
   q.on('error', () => { res.writeHead(502); res.end(); }); req.pipe(q);
  });
  await new Promise(resolve => proxy.listen(19876, '127.0.0.1', resolve));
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
  await waitState(a.page, 'admin');
  check(fs.existsSync(db) && fs.existsSync(keys) && /SEM_SETUP_STORAGE result=initialized/.test(host.err), '作成：実際にDB・鍵を一時配置へ作る（SEM_SETUP_STORAGE result=initialized）');
  await shoot(a.page, '4-admin');
  await layoutOk(a.page, '管理者入力');
  check(await a.page.getByLabel('メールアドレス').getAttribute('type') === 'email' && await a.page.getByLabel('表示名').isVisible(), '管理者：メールアドレス・表示名の入力欄（ラベル付き）');

  // ---- ③④ 管理者（形式誤り→メール未設定の経路）----
  await a.page.getByLabel('メールアドレス').fill('not-an-email'); await a.page.getByLabel('表示名').fill(NAME);
  await a.page.getByRole('button', { name: '登録を始める' }).click();
  await a.page.waitForFunction(() => document.querySelector('#fs-error').textContent.includes('形式が正しくありません'));
  check(await stateOf(a.page) === 'admin' && await a.page.getByLabel('メールアドレス').getAttribute('aria-invalid') === 'true', '管理者：形式の誤りは role=alert のエラーで admin のまま');
  await shoot(a.page, '4b-admin-error');
  await a.page.getByLabel('メールアドレス').fill(EMAIL);
  const waitingBefore = a.urls.length;
  await a.page.getByRole('button', { name: '登録を始める' }).click();
  // メール未設定：応答のトークンをメモリだけで持ち、通常起動後に既存の #/account/setup へ location.replace で渡す。
  await a.page.waitForURL(/\/#\/account\/setup/, { timeout: 60000 });
  await until(() => /SEM_SETUP_DONE/.test(host.err), '通常起動への移行');
  check(/SEM_SETUP_ADMIN result=pending mail=browser/.test(host.err) && host.exitCode === null, '管理者：メール未設定の経路（mail=browser）で作成し、同じプロセスのまま通常起動へ移る');
  check((await get('/health/ready')).status === 200 && JSON.parse((await get('/health/ready')).body).status === 'mock-ui-ready', '通常起動：/health/ready は 200（初期化待ちは終了）');
  check((await get('/api/first-setup/state')).status !== 200, '通常起動：初期化待ちのAPIは存在しない');
  // 既存の setup-view.js が受け取ったトークンを URL から消し、確認の画面を出す。
  await a.page.waitForSelector('#setup-confirm', { timeout: 30000 });
  check(!/token=/.test(a.page.url()) && /#\/account\/setup$/.test(a.page.url()), '引き継ぎ：既存の #/account/setup へ移り、トークンはURLから消える');
  check((await a.page.locator('#setup-state').innerText()).includes('運用者の端末に表示された初期設定のリンクから開きました') && await a.page.locator('.flow-steps li').count() === 4, '引き継ぎ：既存の確認画面（メール送信設定を含む4段階）');
  await a.page.locator('#setup-confirm').click();
  await a.page.waitForFunction(() => document.querySelector('.flow-steps li.active')?.textContent === 'メール送信設定', null, { timeout: 30000 });
  check(true, '引き継ぎ：確認後は既存のメール送信設定の段階へ進む（以降の既存画面は別の集中検査）');

  // ---- 漏えいの確認 ----
  for (const [name, c] of [['A', a], ['B', b]]) {
   check(c.errors.length === 0, `${name}：ページ例外0`);
   check(c.external.length === 0, `${name}：外部通信0`);
   check(!c.logs.some(t => t.includes(code) || t.includes(latest) || t.includes(EMAIL)), `${name}：console にコード・メールアドレスを出さない`);
   check(!c.urls.some(u => u.includes(code) || u.includes(latest) || u.includes(encodeURIComponent(EMAIL)) || u.includes(EMAIL)), `${name}：URL・要求先にコード・メールアドレスを含めない`);
  }
  const storageDump = await a.page.evaluate(() => JSON.stringify({ l: { ...localStorage }, s: { ...sessionStorage } }));
  check(!storageDump.includes(code) && !storageDump.includes(latest) && !storageDump.includes('example.invalid'), '端末ストレージにコード・メールアドレスを書かない');
  const all = host.out + host.err;
  check(all.split('\n').filter(l => l.includes(latest)).length === 1 && !all.includes(EMAIL) && !all.includes(root + '/layout/data/keys/'), 'ホストの出力：コードは起動ログの1行だけ・メールアドレス・鍵のパスを出さない');
  void waitingBefore;

  console.log(`初回設定の画面の集中検査 ${checks}検査: 成功（合成の一時配置・合成コード・合成HTTPS。実DB・実鍵・実volume・SMTPを伴うパスキー登録・実機・人の受入は未確認）`);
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
