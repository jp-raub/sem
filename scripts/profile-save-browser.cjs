'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// プロフィール編集モーダルの保存・画像の即時保存／削除（WP06 PR③）の実ブラウザー検査。
// SEM_FOCUSED_PROFILE_SAVE=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（PR①②の /api/ui/profile/* と同じ実装）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（停止設問の用意）は、合成DBへ node:sqlite で直接行う（製品コード・合成認証ホストには検査専用の経路を足さない）。
// プロフィールQRの発行・再発行と、QRから開く未ログイン閲覧（WP07 PR②）も同じ実製品ホストで確認する（本ファイル末尾近くの qrSection）。
// 確認できること／できないことは docs/ui/PROFILE-SAVE-CONNECTION.ja.md・PROFILE-QR-CONNECTION.ja.md に記す。
const fs = require('node:fs');

const sleep = ms => new Promise(r => setTimeout(r, ms));
const NAME = '合成保存センチネル';
const EMAIL = 'synthetic@example.invalid';
const ME = 'synthetic-user';

// ---- 合成画像（ブラウザーのcanvasで生成。実写真は使わない） ----
async function makeImage(page, type, width, height, color) {
 const base64 = await page.evaluate(async ({ type, width, height, color }) => {
  const canvas = document.createElement('canvas');
  canvas.width = width; canvas.height = height;
  const g = canvas.getContext('2d');
  g.fillStyle = color; g.fillRect(0, 0, width, height);
  g.fillStyle = '#ffffff'; g.fillRect(0, 0, Math.floor(width / 4), height); // 左の帯は白（中央の正方形切り出しの確認用）
  const blob = await new Promise(resolve => canvas.toBlob(resolve, type, 0.95));
  const bytes = new Uint8Array(await blob.arrayBuffer());
  let text = ''; for (const b of bytes) text += String.fromCharCode(b);
  return btoa(text);
 }, { type, width, height, color });
 return Buffer.from(base64, 'base64');
}
// JPEGの先頭にEXIF（APP1）を足す。保存後の画像にEXIFが残らないことの確認用（中身は合成の固定文字だけ）。
function withExif(jpeg) {
 const body = Buffer.concat([Buffer.from('Exif\0\0'), Buffer.from('SYNTHETIC-EXIF-SENTINEL')]);
 const header = Buffer.from([0xff, 0xe1, (body.length + 2) >> 8, (body.length + 2) & 255]);
 return Buffer.concat([jpeg.subarray(0, 2), header, body, jpeg.subarray(2)]);
}
function parsePng(buffer) {
 const signature = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
 if (buffer.length < 33 || !buffer.subarray(0, 8).equals(signature)) return null;
 const types = []; let offset = 8;
 while (offset + 8 <= buffer.length) { const length = buffer.readUInt32BE(offset); types.push(buffer.toString('latin1', offset + 4, offset + 8)); offset += 12 + length; }
 return { width: buffer.readUInt32BE(16), height: buffer.readUInt32BE(20), types, size: buffer.length };
}
const ALLOWED_CHUNKS = new Set(['IHDR', 'PLTE', 'tRNS', 'IDAT', 'IEND']);

module.exports = async function ({ page, context, reference, base, check, appearanceReady, database, readLimits }) {
 console.log('プロフィール保存UI: 文面の保存・画像の即時保存／削除（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const report = check; check = (value, label) => { if (process.env.SEM_PROFILE_SAVE_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };

 // ---- 記録（書込み・URL・console・CSRFトークン） ----
 const writes = [], urls = [], logs = [], tokens = new Set(), uploaded = [];
 // 製品の流量制限（ユーザー別の固定窓：文面系30回／分、画像10回／分）に当たらないよう、窓の開始と回数を同じ規則で数える（1回分の余裕を残す）。
 const bucket = cap => ({ cap, start: 0, count: 0, total: 0, hit() { const now = Date.now(); if (now >= this.start + 61000) { this.start = now; this.count = 0; } this.count++; this.total++; } });
 const edits = bucket(29), images = bucket(9);
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  urls.push(r.url());
  const p = u.pathname, m = r.method();
  if (m !== 'GET' && m !== 'HEAD' && m !== 'OPTIONS') writes.push(m + ' ' + p);
 });
 // 製品の流量制限の数え方に合わせ、実サーバーへ届いた要求（応答にサーバーのアドレスがある、または送信後に中断した要求）だけを数える。routeで作った偽の応答は数えない。
 const counted = path => { if (path === '/api/ui/profile/editor' || path === '/api/ui/profile/text') edits.hit(); if (path === '/api/ui/profile/image') images.hit(); };
 context.on('requestfailed', r => { const u = new URL(r.url()); if (u.origin === base) counted(u.pathname); });
 context.on('response', async r => {
  try {
   const path = new URL(r.url()).pathname;
   if (new URL(r.url()).origin === base && await r.serverAddr()) counted(path);
   if (path === '/api/auth/csrf' && r.ok()) { const j = await r.json(); if (typeof j.token === 'string') tokens.add(j.token); }
   if (path === '/api/ui/profile/editor' && r.ok()) lastEditor = await r.json();
  } catch { /* 取得できない応答は記録しない */ }
 });
 page.on('console', m => logs.push(m.text()));
 let fake429 = 0; // route.fulfillで作った429（読取429の監視から除く）
 const count = (kind, path) => writes.filter(w => w === kind + ' ' + path).length;
 let waited = 0; // 流量制限を避けるために待った時間（ミリ秒）
 const pace = async (b, n = 1) => {
  const now = Date.now();
  if (now >= b.start + 61000 || b.count + n <= b.cap) return;
  const wait = b.start + 61000 - now;
  waited += wait;
  await sleep(wait);
 };
 const paceEdit = n => pace(edits, n);
 const paceImage = n => pace(images, n);

 // ---- 補助 ----
 let lastEditor = null; // 直近に取得した編集用取得（実サーバーの応答）
 const publicRead = async () => (await context.request.get(base + '/api/ui/profiles/' + ME)).json();
 const editorRead = async () => { await paceEdit(1); edits.hit(); const r = await context.request.get(base + '/api/ui/profile/editor'); const json = r.ok() ? await r.json() : null; if (json) lastEditor = json; return { status: r.status(), json }; };
 const csrf = async () => (await (await context.request.get(base + '/api/auth/csrf')).json()).token;
 async function apiText(editor, change) {
  await paceEdit(1); edits.hit();
  const body = { operationId: 'verify-' + Date.now(), expectedVersion: editor.textVersion, displayName: editor.displayName, reading: editor.reading, callName: editor.callName, icon: editor.icon, social: editor.social, answers: editor.answers.map(a => ({ id: a.id, value: a.value ?? '' })), ...change };
  const r = await context.request.post(base + '/api/ui/profile/text', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body });
  return r.status();
 }
 async function apiImage(version, buffer) {
  await paceImage(1); images.hit();
  const r = await context.request.post(base + '/api/ui/profile/image', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf(), 'Content-Type': 'application/octet-stream', 'X-Sem-Expected-Image-Version': String(version), 'X-Sem-Operation-Id': 'verify-' + Date.now() }, data: buffer });
  return r.status();
 }
 const storedImage = async () => { const r = await context.request.get(base + '/api/ui/profiles/' + ME + '/image'); return { status: r.status(), body: r.ok() ? await r.body() : null }; };
 const open = async () => {
  await paceEdit(1);
  await page.locator('#edit-profile').click();
  await page.waitForSelector('#dialog-body input[name=display]');
 };
 // 状態が変わっていない間の入力だけを見る検査では、直近の実応答をそのまま返して取得の流量を使わない（開いた後は実サーバーへ戻す）。
 const openCached = async () => {
  const body = JSON.stringify(lastEditor);
  await page.route('**/api/ui/profile/editor', route => route.fulfill({ status: 200, contentType: 'application/json', body }));
  await page.locator('#edit-profile').click();
  await page.waitForSelector('#dialog-body input[name=display]');
  await page.unroute('**/api/ui/profile/editor');
 };
 const close = async (method = 'cancel') => {
  if (method === 'escape') await page.keyboard.press('Escape');
  else if (method === 'backdrop') await page.mouse.click(2, 2);
  else await page.locator(method === 'cancel' ? '#cancel' : '#dialog-close').click();
  await page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.profileEditor);
 };
 const status = () => page.locator('#auth-status').textContent();
 const gotoProfile = async () => { await page.goto(base + '/#/profile'); await page.waitForSelector('#edit-profile'); };
 const modalError = () => page.locator('#modal-error').textContent();
 const note = () => page.locator('#profile-icon-note').textContent();
 const saveClick = () => page.locator('#modal-submit').click();
 async function waitSaved(text = 'プロフィールを保存しました') {
  await page.waitForFunction(t => !document.querySelector('#dialog').open && document.querySelector('#auth-status')?.textContent.includes(t) && !document.querySelector('#auth-status').hidden, text);
 }
 // プレビュー（または画面のアバター）中央の画素。読取APIの画像を実際に描画した結果を見る。
 const centerPixel = selector => page.evaluate(async sel => {
  const img = document.querySelector(sel);
  if (!img) return null;
  if (!img.complete) await new Promise(r => { img.onload = r; img.onerror = r; });
  if (!img.naturalWidth) return null;
  const canvas = document.createElement('canvas'); canvas.width = img.naturalWidth; canvas.height = img.naturalHeight;
  const g = canvas.getContext('2d'); g.drawImage(img, 0, 0);
  const d = g.getImageData(Math.floor(canvas.width * 0.75), Math.floor(canvas.height / 2), 1, 1).data;
  return { r: d[0], g: d[1], b: d[2], w: img.naturalWidth, h: img.naturalHeight };
 }, selector);
 // 条件が満たされるまで繰り返し取得する（固定時間の待ちにしない）。上限までに満たされなければ最後の値を返し、呼び出し側の check が失敗する。
 const poll = async (read, ok, limit = 15000) => { const end = Date.now() + limit; let value = await read(); while (!ok(value) && Date.now() < end) { await sleep(100); value = await read(); } return value; };
 const near = (p, rgb, tolerance = 14) => !!p && Math.abs(p.r - rgb[0]) <= tolerance && Math.abs(p.g - rgb[1]) <= tolerance && Math.abs(p.b - rgb[2]) <= tolerance;
 const hex = h => [1, 3, 5].map(i => parseInt(h.slice(i, i + 2), 16));
 const setFile = (name, mimeType, buffer) => page.locator('#profile-icon-file').setInputFiles({ name, mimeType, buffer });
 const waitNote = async text => { try { await page.waitForFunction(t => document.querySelector('#profile-icon-note')?.textContent.includes(t), text); } catch (e) { console.error('画像の通知が出ません 期待=' + text + ' 実際=' + (await page.locator('#profile-icon-note').textContent()).slice(0, 80)); throw e; } };

 // ---- プロフィールQR（WP07 PR②）：本人の発行・再発行と、QRから開く未ログイン閲覧 ----
 // 発行は実サーバーで3回だけ（ユーザー別の流量制限 5回／10分に収める）。失敗系の応答は route.fulfill／abort で作り、実サーバーへは届かない。
 // 期限切れ・停止中・メール未確認は、合成DBを node:sqlite で書き換えて再現する（製品コード・合成認証ホストに検査専用の経路は足さない）。
 async function qrSection() {
  const { DatabaseSync } = require('node:sqlite');
  const crypto = require('node:crypto');
  const qdb = new DatabaseSync(database);
  qdb.exec('PRAGMA busy_timeout=5000');
  const FIXED = 'このQRは使用できません。';
  const DENIED = '未ログイン閲覧には有効なQR専用リンクが必要です。リンクが不正または期限切れの場合は、再発行を依頼してください。';
  const PAST = '2000-01-01T00:00:00.000Z';
  const hashOf = t => crypto.createHash('sha256').update('profile-qr:' + t).digest('hex').toUpperCase();
  const tokenOf = url => { const m = new RegExp('^https://localhost:'+(19876+PO)+'/#/profile-qr\\?token=([A-Za-z0-9_-]{43})$').exec(url); return m ? m[1] : null; };
  // 実サーバーへ届いたQR発行（POST）の数。fulfill／abortで作った応答は数えない。
  const serverPosts = [];
  context.on('response', async r => { try { if (r.request().method() === 'POST' && new URL(r.url()).pathname === '/api/ui/profile/qr' && await r.serverAddr()) serverPosts.push(r.status()); } catch { /* 数えない */ } });
  const issuedBodies = []; // 発行応答（qrSvgの検査用）
  context.on('response', async r => { try { if (r.request().method() === 'POST' && new URL(r.url()).pathname === '/api/ui/profile/qr' && r.status() === 200) issuedBodies.push(await r.json()); } catch { /* 取れない応答は記録しない */ } });
  const issuedTokens = [];
  const qrPage = async () => { await page.goto(base + '/#/profile'); await page.reload(); await page.waitForSelector('#edit-profile'); await page.waitForFunction(() => document.querySelector('#issue-profile-qr') && !document.querySelector('#issue-profile-qr').disabled); };
  const aside = () => page.locator('aside.profile-qr').textContent();
  const status = () => page.locator('#auth-status').textContent();

  // 未ログインの別context（Cookieなし）。外部通信は遮断し、要求URL・console・保存領域を記録する。
  const guestCtx = await context.browser().newContext({ ignoreHTTPSErrors: true });
  const g = { urls: [], logs: [], resolves: [], external: [] };
  await guestCtx.route('**/*', route => { const u = new URL(route.request().url()); if (u.hostname !== 'localhost') { g.external.push(u.hostname); return route.abort(); } return route.continue().catch(e => { if (!/already handled/.test(String(e))) throw e; }); });
  guestCtx.on('request', r => { g.urls.push(r.url()); if (new URL(r.url()).pathname === '/api/ui/profile-qr/resolve') g.resolves.push(r.method() + ' ' + r.url()); });
  const settled = '.guest-profile .profile-card, .guest-profile .qr-denied';
  const openGuest = async hash => {
   const p = await guestCtx.newPage();
   p.on('console', m => g.logs.push(m.text())); p.on('pageerror', e => g.logs.push('pageerror ' + e.message));
   await p.goto(base + '/' + hash); await p.waitForSelector(settled);
   return p;
  };
  const guestCsrf = async () => (await (await guestCtx.request.get(base + '/api/auth/csrf')).json()).token;
  const resolveApi = async token => { const r = await guestCtx.request.post(base + '/api/ui/profile-qr/resolve', { headers: { Origin: base, 'X-CSRF-TOKEN': await guestCsrf() }, data: { token } }); return { status: r.status(), text: await r.text() }; };
  const notFoundBodies = [];

  // ---- 準備：公開される文面を検査用の値へ（HTMLを含む表示名・回答・SNS）。終わりに元へ戻す ----
  const original = (await editorRead()).json;
  const HTML_NAME = '<img src=x onerror=alert(1)>表示名';
  check(await apiText(original, { displayName: HTML_NAME, social: [{ service: '合成SNS', url: 'https://example.invalid/member?x=1&y=2' }, { service: '<b>危険</b>', url: 'https://example.invalid/<b>' }], answers: [{ id: 'profile-text', value: '<img src=x> 音楽\n一緒に演奏' }, { id: 'profile-no', value: 'NO' }, { id: 'profile-empty', value: '' }] }) === 200, 'QR検査の準備：HTMLを含む表示名・SNS・回答を保存');
  const prepared = (await editorRead()).json;

  // ---- 未発行：発行ボタンだけ。画像・URL欄・拡大は出さない ----
  await qrPage();
  const stateApi = await (await context.request.get(base + '/api/ui/profile/qr')).json();
  check(stateApi.issued === false && stateApi.version === 0 && !JSON.stringify(stateApi).includes('token') && !JSON.stringify(stateApi).includes('hash'), 'QR状態：未発行（版0）で、トークン・ハッシュを返さない');
  check((await page.locator('#issue-profile-qr').textContent()) === 'QR専用リンクを発行' && (await page.locator('.profile-qr strong').textContent()) === '未発行', '未発行：「QR専用リンクを発行」と未発行表示');
  check(await page.locator('.profile-qr img, .profile-qr svg, #profile-qr-url, #try-profile-qr').count() === 0 && await page.locator('#enlarge-profile-qr').isDisabled(), '未発行：ダミーQR・URL欄・確認リンクを出さず、拡大は無効');
  check(!(await aside()).includes('まだ接続していません') && !(await aside()).includes('ダミー'), '未発行：未接続・ダミーの表示を残さない');

  // ---- 発行（1回目）：URL欄とQR画像（data:image/svg+xml の<img>） ----
  const before = serverPosts.length;
  await page.locator('#issue-profile-qr').click();
  await page.waitForSelector('#profile-qr-url');
  const url1 = await page.locator('#profile-qr-url').inputValue(), t1 = tokenOf(url1);
  check(!!t1 && serverPosts.length === before + 1, '発行：実サーバーへ1回だけ送り、URLはフラグメントにトークンを持つ（#/profile-qr?token=…）');
  issuedTokens.push(t1);
  check(await page.locator('#profile-qr-url').getAttribute('readonly') !== null && (await page.locator('#profile-qr-url').evaluate(e => e.hasAttribute('value'))) === false, 'URL欄は読み取り専用で、トークンを属性（value属性）に出さない');
  const imgInfo = await page.locator('.profile-qr img.dummy-qr').evaluate(async img => { if (!img.complete) await new Promise(r => { img.onload = r; img.onerror = r; }); return { src: img.src.slice(0, 40), w: img.naturalWidth, count: document.querySelectorAll('.profile-qr img').length, inline: document.querySelectorAll('.profile-qr svg, .profile-qr script, .profile-qr object, .profile-qr embed, .profile-qr iframe').length, svgText: decodeURIComponent(img.src.slice(img.src.indexOf(',') + 1)) }; });
  check(imgInfo.src.startsWith('data:image/svg+xml') && imgInfo.count === 1 && imgInfo.inline === 0 && imgInfo.w > 0, 'QR画像：data:image/svg+xml の<img>1つ（インラインSVG・script等なし）で実際に描画される');
  check(imgInfo.svgText === issuedBodies.at(-1).qrSvg && !/<script|onload|onerror|href|<foreignObject/i.test(imgInfo.svgText) && !imgInfo.svgText.includes(t1), '表示するQR画像はサーバーのqrSvgそのもので、script・リンク属性・トークンの文字列を含まない');
  check((await page.locator('.profile-qr strong').textContent()) === '発行直後の表示です' && (await page.locator('#issue-profile-qr').textContent()) === 'QR専用リンクを再発行' && (await aside()).includes('有効期限：') && (await status()).includes('QR専用リンクを発行しました'), '発行直後：期限（時刻表示）と再発行ボタン、成功の通知');
  check(await page.locator('#enlarge-profile-qr').isEnabled() && await page.locator('#try-profile-qr').getAttribute('href') === '#/profile-qr', '発行直後：拡大が有効で、確認リンクのhrefにトークンを持たない');
  await page.locator('#enlarge-profile-qr').click();
  await page.waitForSelector('#dialog-body .profile-qr-large img');
  check(await page.locator('#dialog-body .profile-qr-large img').getAttribute('src') === await page.locator('.profile-qr img.dummy-qr').getAttribute('src') && await page.locator('#dialog-body .profile-qr-large img').count() === 1, '拡大モーダル：同じQR画像（<img>）と期限を表示');
  await page.locator('#modal-submit').click();
  await page.waitForFunction(() => !document.querySelector('#dialog').open);

  // ---- トークンを属性・URL・console・保存領域・要求URLへ出さない（発行直後・本人画面） ----
  const own1 = await page.evaluate(() => {
   const attrs = []; for (const el of document.querySelectorAll('*')) for (const a of el.attributes) attrs.push(a.value);
   /* マイアカウントのアカウント管理枠は、本人のメールアドレスを表示する（#account-email）。プロフィール側にメールが漏れないことを確かめるため、この枠は除いて調べる。 */const clone = document.documentElement.cloneNode(true); clone.querySelector('#my-account-slot')?.remove();
  return { html: clone.outerHTML, attrs: attrs.join('\n'), href: location.href, storage: JSON.stringify({ l: { ...localStorage }, s: { ...sessionStorage } }) };
  });
  check(!own1.attrs.includes(t1) && !own1.html.includes(t1) && !own1.href.includes(t1) && !own1.storage.includes(t1) && !urls.some(u => u.includes(t1)) && !logs.some(l => l.includes(t1)) && own1.storage === '{"l":{},"s":{}}', '本人画面：トークンをDOM属性・本文・URL・要求URL・console・localStorage／sessionStorageへ残さない');

  // ---- 別の未ログインcontext：発行URLを開く ----
  const g1 = await openGuest('#/profile-qr?token=' + t1);
  check(!g1.url().includes(t1) && g1.url() === base + '/#/profile-qr', '未ログイン閲覧：tokenをすぐURLから消す（location.href）');
  const cdp = await guestCtx.newCDPSession(g1);
  const hist = await cdp.send('Page.getNavigationHistory');
  check(!hist.entries.some(e => e.url.includes(t1)), '未ログイン閲覧：履歴の各エントリにもtokenがない');
  check((await g1.locator('.guest-profile h1').textContent()) === 'QRからのプロフィール閲覧' && (await g1.locator('.guest-profile').textContent()).includes('閲覧で期限は延長されません') && await g1.locator('.guest-profile a[href="#/login"]').count() === 1, '未ログイン閲覧：mockの見出し・期限の注記・ログイン導線');
  check((await g1.locator('.guest-profile .profile-card h2').textContent()) === HTML_NAME && await g1.locator('.guest-profile img, .guest-profile script, .guest-profile [onerror], .guest-profile b').count() === 0, '表示名のHTMLは文字として表示し、実行しない');
  const answersText = await g1.locator('.guest-profile .profile-answer').allTextContents();
  check(answersText.some(t => t.includes('好きな曲 <script>') && t.includes('<img src=x> 音楽') && t.includes('一緒に演奏')) && answersText.some(t => t.includes('経験あり') && t.includes('NO')) && answersText.some(t => t.includes('任意の自己紹介') && t.includes('未回答')) && await g1.locator('.guest-profile .profile-answer br').count() === 1, '設問・回答（HTMLを含む）を文字で表示し、改行だけを<br>にする');
  const links = await g1.locator('.guest-profile .profile-socials a').evaluateAll(a => a.map(x => ({ text: x.textContent, href: x.href, rel: x.rel, target: x.target })));
  check(links.length === 2 && links[0].text === '合成SNS ↗' && links[0].href === 'https://example.invalid/member?x=1&y=2' && links.every(l => l.rel === 'noopener noreferrer' && l.target === '_blank' && /^https?:/.test(l.href)), 'SNSリンクは安全なURLだけで rel="noopener noreferrer"・別タブ');
  const guestText = await g1.locator('#app').textContent(), guestHtml = await g1.content();
  check(![EMAIL, ME, 'PRIVATE_', '参加登録', '招待', '版'].some(w => guestText.includes(w)) && !guestHtml.includes(EMAIL) && !guestHtml.includes(ME) && await g1.locator('#app img, #app .profile-avatar, #app .profile-event, #app input, #app form, #app textarea').count() === 0, '最小公開だけ：メール・ID・画像・登録履歴・停止中設問・入力欄を出さない');
  check(g.resolves.length === 1 && g.resolves[0].startsWith('POST ') && !g.resolves[0].includes('?') && !g.urls.some(u => u.includes(t1)), '解決は本文POST 1回で、要求URLにクエリ・tokenを持たない');
  await g1.evaluate(() => { window.dispatchEvent(new Event('focus')); window.dispatchEvent(new PageTransitionEvent('pageshow')); });
  await g1.waitForTimeout(400);
  check(g.resolves.length === 1 && (await g1.locator('.guest-profile .profile-card h2').textContent()) === HTML_NAME, 'フォーカス復帰・再描画では解決を繰り返さず、メモリの結果を保つ');
  const gStore = await g1.evaluate(() => JSON.stringify({ l: { ...localStorage }, s: { ...sessionStorage } }));
  check(gStore === '{"l":{},"s":{}}' && !g.logs.some(l => l.includes(t1)) && !guestHtml.includes(t1), '未ログイン閲覧：tokenを保存領域・console・DOMへ残さない');
  await g1.reload(); await g1.waitForSelector(settled);
  check(g.resolves.length === 1 && await g1.locator('.guest-profile .profile-card').count() === 0 && (await g1.locator('.guest-profile').textContent()).includes('リンクを開き直してください') && await g1.locator('#app input, #app form, #app button').count() === 0, '再読込でtokenを復元しない：説明だけを表示（入力欄・フォームなし）して解決しない');
  // 4幅のうち2幅×明暗：固定mockの未ログイン閲覧と骨格・寸法・配色が一致（同じ合成値）
  const g2 = await openGuest('#/profile-qr?token=' + t1);
  const shown = (await (await context.request.get(base + '/api/ui/profile/editor')).json());
  await reference.goto('http://localhost:'+(19878+PO)+'/?qrProfile=ref#/profiles/' + ME);
  await reference.waitForSelector('#app');
  await reference.evaluate(v => {
   db.users = [{ Id: v.id, DisplayName: v.displayName, Email: 'synthetic@example.invalid', IsAdmin: false, Profile: { Reading: v.reading, CallName: v.callName, Icon: { Type: 'emoji', Value: v.icon }, Social: v.social.map(s => ({ Service: s.service, Url: s.url })), Answers: Object.fromEntries(v.answers.map(a => [a.id, a.value ?? ''])) } }];
   db.ProfileQuestions = v.answers.map((a, i) => ({ Id: a.id, Text: a.text, Type: a.type, Disabled: false, SortOrder: i }));
   db.QRProfileLinks = { [v.id]: { Token: 'ref', CreatedAt: new Date().toISOString(), ExpiresAt: new Date(Date.now() + 864e5).toISOString() } };
   current = null; localStorage.removeItem('session-room-appearance-v2'); render();
  }, shown);
  await reference.waitForSelector('.guest-profile .profile-card');
  const guestShape = p => p.evaluate(() => {
   const style = s => { const e = document.querySelector(s), c = getComputedStyle(e), r = e.getBoundingClientRect(); return [s, c.fontFamily, c.fontSize, c.padding, c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, Math.round(r.width)]; };
   return ['.guest-profile', '.guest-profile h1', '.guest-profile .profile-card', '.guest-profile .profile-card h2', '.guest-profile .profile-card h3', '.guest-profile .profile-socials', '.guest-profile .profile-answer', '.guest-profile .notice.tiny', '.guest-profile a[href="#/login"]'].map(style).concat([[...document.querySelectorAll('.guest-profile h1, .guest-profile h2, .guest-profile h3, .guest-profile .profile-answer strong')].map(e => e.tagName + ':' + e.textContent)]);
  });
  for (const width of [390, 1440]) for (const mode of ['light', 'dark']) {
   for (const p of [g2, reference]) { await p.setViewportSize({ width, height: 900 }); await appearanceReady(p, mode); }
   await g2.waitForTimeout(50);
   const a = await guestShape(g2), b = await guestShape(reference);
   if (JSON.stringify(a) !== JSON.stringify(b)) console.error('未ログイン閲覧の形状差 ' + JSON.stringify({ width, mode, a, b }));
   check(JSON.stringify(a) === JSON.stringify(b) && await g2.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `未ログイン閲覧：最終mockと骨格・字体・余白・色が一致し横はみ出しなし ${width}px ${mode}`);
  }
  await g2.close(); await g1.close();

  // ---- 本人の確認リンク（#try-profile-qr）：同じブラウザーで閲覧画面を開く（tokenはURLへ置かない） ----
  await page.locator('#try-profile-qr').click();
  await page.waitForSelector('.guest-profile .profile-card');
  check(page.url() === base + '/#/profile-qr' && (await page.locator('.guest-profile .profile-card h2').textContent()) === HTML_NAME && !(await page.content()).includes(t1), '専用リンクの確認：同じブラウザーで閲覧画面を開き、URL・DOMにtokenを置かない');
  check(await page.locator('#signed-in-person').count() === 0, 'ログイン済みで開いても同じ閲覧画面（ヘッダーは未ログイン表示。通常画面を混ぜない）');
  await page.goBack(); await page.waitForSelector('#edit-profile');
  await page.waitForFunction(() => document.querySelector('#issue-profile-qr') && !document.querySelector('#issue-profile-qr').disabled);
  check(await page.locator('#profile-qr-url').count() === 0 && await page.locator('.profile-qr img').count() === 0, 'ページを離れて戻ると平文のURL・QR画像を持たない');

  // ---- 再読込：平文を持たず「再発行で表示」 ----
  await qrPage();
  const info = await aside();
  check(await page.locator('#profile-qr-url').count() === 0 && await page.locator('.profile-qr img').count() === 0 && info.includes('表示するには再発行してください（旧リンクは失効します）') && info.includes('有効期限：') && (await page.locator('.profile-qr strong').textContent()) === '発行済み（QRは再表示できません）' && await page.locator('#enlarge-profile-qr').isDisabled() && (await page.locator('#issue-profile-qr').textContent()) === 'QR専用リンクを再発行', '再読込後：平文URL・画像を持たず、期限と「表示するには再発行（旧リンクは失効）」だけ');

  // ---- 再発行の確認：キャンセル（ボタン・Escape）では旧リンクが有効のまま、POSTも送らない ----
  const base2 = serverPosts.length;
  await page.locator('#issue-profile-qr').click();
  await page.waitForSelector('#dialog[open]');
  check((await page.locator('#dialog-title').textContent()) === 'プロフィールQRを再発行' && (await page.locator('#dialog-body').textContent()).includes('使えなくなります') && (await page.locator('#modal-submit').textContent()) === '再発行する' && await page.locator('#cancel').isVisible(), '再発行の確認：旧QR・旧リンクが使えなくなる旨を既存dialogで確認');
  await page.locator('#cancel').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
  await page.locator('#issue-profile-qr').click(); await page.waitForSelector('#dialog[open]');
  await page.keyboard.press('Escape'); await page.waitForFunction(() => !document.querySelector('#dialog').open);
  const stillOld = await resolveApi(t1);
  check(serverPosts.length === base2 && stillOld.status === 200 && (await page.locator('#issue-profile-qr').textContent()) === 'QR専用リンクを再発行' && await page.locator('#issue-profile-qr').isEnabled(), '再発行の確認でキャンセル：POSTを送らず、旧リンクは有効のまま');

  // ---- 再発行（2回目）：確認ボタンの二重クリックでもPOSTは1回。旧リンクは同じ404、新リンクは有効 ----
  await page.locator('#issue-profile-qr').click(); await page.waitForSelector('#dialog[open]');
  await page.locator('#modal-submit').dblclick({ delay: 10 });
  await page.waitForSelector('#profile-qr-url');
  await page.waitForFunction(() => !document.querySelector('#dialog').open);
  const url2 = await page.locator('#profile-qr-url').inputValue(), t2 = tokenOf(url2);
  issuedTokens.push(t2);
  check(!!t2 && t2 !== t1 && serverPosts.length === base2 + 1 && (await status()).includes('旧QR・旧リンクは使えなくなりました'), '再発行：二重クリックでもPOSTは1回で、新しいURLを表示（旧リンクの失効を通知）');
  const gOld = await openGuest('#/profile-qr?token=' + t1);
  const oldText = await gOld.locator('.guest-profile').textContent();
  check(oldText.includes(DENIED) && await gOld.locator('.profile-card').count() === 0 && !oldText.includes(HTML_NAME), '旧リンク：再発行後は同じ固定文言（無効・期限切れの区別なし）で何も表示しない');
  await gOld.close();
  const gNew = await openGuest('#/profile-qr?token=' + t2);
  check((await gNew.locator('.guest-profile .profile-card h2').textContent()) === HTML_NAME && !gNew.url().includes(t2), '新リンク：有効で、tokenをURLから消す');
  await gNew.close();
  for (const t of [t1, 'A'.repeat(43), 'abc']) { const r = await resolveApi(t); notFoundBodies.push(r.status + r.text); }

  // ---- 期限切れ：DBのExpiresAtを過去へ → 失効済み表示。再発行は確認なし（旧リンクは既に使えない） ----
  qdb.prepare('UPDATE ProfileQrCredentials SET IssuedAt=?, ExpiresAt=? WHERE UserId=?').run('1999-12-31T00:00:00.000Z', PAST, ME);
  await qrPage();
  check((await page.locator('.profile-qr strong').textContent()) === '失効済み' && (await aside()).includes('（失効済み）') && await page.locator('#profile-qr-url').count() === 0 && (await page.locator('#issue-profile-qr').textContent()) === 'QR専用リンクを再発行', '期限切れ：「失効済み」表示でURL・画像を出さない');
  const gExpired = await openGuest('#/profile-qr?token=' + t2);
  check((await gExpired.locator('.guest-profile').textContent()).includes(DENIED) && await gExpired.locator('.profile-card').count() === 0, '期限切れリンク：同じ固定文言で何も表示しない');
  await gExpired.close();
  notFoundBodies.push(...[await resolveApi(t2)].map(r => r.status + r.text));
  const base3 = serverPosts.length;
  await page.locator('#issue-profile-qr').click();
  await page.waitForSelector('#profile-qr-url');
  check(serverPosts.length === base3 + 1 && await page.locator('#dialog[open]').count() === 0, '失効済みからの再発行は確認なしで1回だけ送る');
  const url3 = await page.locator('#profile-qr-url').inputValue(), t3 = tokenOf(url3);
  issuedTokens.push(t3);
  check(!!t3 && (await resolveApi(t3)).status === 200, '失効後に再発行した新リンクは有効');

  // ---- 発行直後の見た目：固定mockと同じ骨格（同じ合成値、2幅×明暗） ----
  await reference.goto('http://localhost:'+(19878+PO)+'/#/profile');
  await reference.waitForSelector('#app');
  await reference.evaluate(({ v, url }) => {
   db.users = [{ Id: v.id, DisplayName: v.displayName, Email: 'synthetic@example.invalid', IsAdmin: false, Profile: { Reading: v.reading, CallName: v.callName, Icon: { Type: 'emoji', Value: v.icon }, Social: v.social.map(s => ({ Service: s.service, Url: s.url })), Answers: Object.fromEntries(v.answers.map(a => [a.id, a.value ?? ''])) } }];
   db.ProfileQuestions = v.answers.map((a, i) => ({ Id: a.id, Text: a.text, Type: a.type, Disabled: false, SortOrder: i }));
   db.QRProfileLinks = { [v.id]: { Token: url, CreatedAt: new Date().toISOString(), ExpiresAt: new Date(Date.now() + 864e5).toISOString() } };
   current = v.id; localStorage.removeItem('session-room-appearance-v2'); location.hash = '#/profile'; render();
  }, { v: shown, url: 'x'.repeat(43) });
  await reference.waitForSelector('#issue-profile-qr');
  const qrShape = p => p.evaluate(() => {
   const style = s => { const e = document.querySelector(s), c = getComputedStyle(e), r = e.getBoundingClientRect(); const textual = ['.profile-layout', '.profile-qr', '.profile-qr p.tiny.muted'].includes(s); // 文面の長さで変わる高さは比べない
    return [s, c.fontFamily, c.fontSize, c.padding, c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, Math.round(r.width), textual ? 0 : Math.round(r.height)]; };
   return ['.profile-layout', '.profile-qr', '.profile-qr h2', '.profile-qr .dummy-qr', '.profile-qr strong', '#enlarge-profile-qr', '.profile-qr p.tiny.muted', '#issue-profile-qr', '#profile-qr-url', '#try-profile-qr'].map(style).concat([[...document.querySelector('.profile-qr').children].map(e => (e.matches('img, svg') ? 'QR画像' : e.tagName) + (e.id ? '#' + e.id : ''))]);
  });
  for (const width of [390, 1440]) for (const mode of ['light', 'dark']) {
   for (const p of [page, reference]) { await p.setViewportSize({ width, height: 900 }); await appearanceReady(p, mode); }
   await page.waitForTimeout(50);
   // 本人のプロフィールはマイアカウント（#/account）の枠に入ったため、固定mockとの骨格の比較は外した（T62 PR-4。Q60=A）。製品だけの検査：要素が揃い、横はみ出しがなく、QR欄が画面内に収まる。
   check(await page.evaluate(() => ['.profile-layout', '.profile-qr', '.profile-qr h2', '.profile-qr .dummy-qr', '#enlarge-profile-qr', '#issue-profile-qr', '#profile-qr-url', '#try-profile-qr'].every(s => document.querySelector(s)) && document.documentElement.scrollWidth <= innerWidth && document.querySelector('.profile-qr').getBoundingClientRect().right <= innerWidth), `QR欄：要素が揃い、横はみ出しなし（本人のプロフィール） ${width}px ${mode}`);
  }
  await page.setViewportSize({ width: 390, height: 844 }); await appearanceReady(page, 'light');

  // ---- 期限が来たら再描画：時計を進めた状態で再描画すると、URL・画像を消して「失効済み」にする ----
  await page.evaluate(() => { const real = Date.now.bind(Date); Date.now = () => real() + 25 * 3600 * 1000; window.dispatchEvent(new Event('focus')); });
  await page.waitForFunction(() => (document.querySelector('.profile-qr strong')?.textContent || '') === '失効済み');
  check(await page.locator('#profile-qr-url').count() === 0 && await page.locator('.profile-qr img').count() === 0 && (await aside()).includes('（失効済み）'), '期限が来ると再描画：URL・QR画像を消して「失効済み」を表示（カウントダウンはしない）');

  // ---- 失敗系：409（他で更新）・403・429・500・通信失敗（結果不明）・401（実サーバーへは届かない） ----
  await qrPage();
  const attempt = async (handler) => {
   await page.route('**/api/ui/profile/qr', route => route.request().method() === 'POST' ? handler(route) : route.fallback());
   await page.locator('#issue-profile-qr').click(); await page.waitForSelector('#dialog[open]');
   await page.locator('#modal-submit').click();
  };
  const settle = async text => { await page.waitForFunction(t => document.querySelector('#auth-status') && !document.querySelector('#auth-status').hidden && document.querySelector('#auth-status').textContent.includes(t), text); await page.unroute('**/api/ui/profile/qr'); };
  const keepsState = async () => { await page.waitForFunction(() => document.querySelector('#issue-profile-qr') && !document.querySelector('#issue-profile-qr').disabled); return await page.locator('#profile-qr-url').count() === 0; };
  const posts = serverPosts.length;
  await attempt(r => r.fulfill({ status: 409, contentType: 'application/json', body: JSON.stringify({ error: 'x', currentVersion: 99 }) }));
  await settle('他の画面や操作で更新されています');
  check((await status()).includes('QRは発行していません') && !(await status()).includes('発行しました') && await keepsState(), '409：他で更新されたと案内し、成功と断定せず、最新の状態を取得し直す');
  await attempt(r => r.fulfill({ status: 403, contentType: 'application/json', body: '{"error":"x"}' }));
  await settle('ログインし直してください');
  check((await status()).includes('QRを発行できません') && await keepsState(), '403：再ログインを案内し、成功と表示しない');
  fake429++; // 作った429は、読取429の監視（readLimits）から除く
  await attempt(r => r.fulfill({ status: 429, contentType: 'application/json', body: '{"error":"x"}' }));
  await settle('操作が多すぎます');
  check((await status()).includes('QRは発行されていません') && await keepsState(), '429：流量制限として区別して表示');
  await attempt(r => r.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"x"}' }));
  await settle('QRを発行できませんでした');
  check(await keepsState(), '500：発行できなかったと表示');
  await attempt(r => r.abort('failed'));
  await settle('QRは発行されていません');
  check((await status()).includes('通信が途切れ') && await keepsState(), '通信失敗（結果不明）：状態を再取得して確認し、発行されていないことを伝える');
  await attempt(r => r.fulfill({ status: 401, contentType: 'application/json', body: '{"error":"x"}' }));
  await page.waitForFunction(() => document.querySelector('#login-form') && document.querySelector('#auth-status')?.textContent.includes('もう一度ログイン')); await page.unroute('**/api/ui/profile/qr');
  check(await page.locator('.profile-qr, #profile-qr-url, .profile-card').count() === 0 && serverPosts.length === posts && (await page.locator('#auth-status').textContent()).includes('もう一度ログイン'), '401：再ログインを案内し、QR・URLの表示を残さない（失敗系はいずれも実サーバーへ送らない）');

  // ---- 停止中・メール未確認の利用者のQRは同じ404 ----
  await qrPage();
  const MEMBER = 'synthetic-member', tm = 'M'.repeat(43);
  qdb.prepare('DELETE FROM ProfileQrCredentials WHERE UserId=?').run(MEMBER);
  qdb.prepare('INSERT INTO ProfileQrCredentials (UserId,TokenHash,IssuedAt,ExpiresAt,RowVersion) VALUES (?,?,?,?,1)').run(MEMBER, hashOf(tm), '2000-01-01T00:00:00.000Z', '2999-01-01T00:00:00.000Z');
  const okMember = await resolveApi(tm);
  qdb.prepare('UPDATE AspNetUsers SET Enabled=0 WHERE Id=?').run(MEMBER);
  const gDisabled = await openGuest('#/profile-qr?token=' + tm);
  const disabledText = await gDisabled.locator('.guest-profile').textContent();
  notFoundBodies.push(...[await resolveApi(tm)].map(r => r.status + r.text));
  qdb.prepare('UPDATE AspNetUsers SET Enabled=1, EmailConfirmed=0 WHERE Id=?').run(MEMBER);
  const gUnconfirmed = await openGuest('#/profile-qr?token=' + tm);
  const unconfirmedText = await gUnconfirmed.locator('.guest-profile').textContent();
  notFoundBodies.push(...[await resolveApi(tm)].map(r => r.status + r.text));
  qdb.prepare('UPDATE AspNetUsers SET EmailConfirmed=1 WHERE Id=?').run(MEMBER);
  qdb.prepare('DELETE FROM ProfileQrCredentials WHERE UserId=?').run(MEMBER);
  await gDisabled.close(); await gUnconfirmed.close();
  check(okMember.status === 200 && disabledText.includes(DENIED) && unconfirmedText.includes(DENIED) && !disabledText.includes('合成参加者') && !unconfirmedText.includes('合成参加者'), '停止中・メール未確認の利用者のQRは、有効な間は閲覧でき、停止／未確認で同じ固定文言（何も表示しない）');
  check(notFoundBodies.length >= 6 && new Set(notFoundBodies).size === 1 && notFoundBodies[0] === '404{"error":"' + FIXED + '"}', '無効・旧・期限切れ・形式不正・停止中・未確認の404応答は完全に同じ本文');

  // ---- tokenなし・形式不正 ----
  const gNone = await openGuest('#/profile-qr');
  check((await gNone.locator('.guest-profile').textContent()).includes('リンクを開き直してください') && await gNone.locator('#app input, #app form, #app textarea, #app button').count() === 0 && g.resolves.filter(r => r).length >= 1, 'tokenなしで開くと説明だけ（入力欄・フォームなし）');
  await gNone.close();
  const resolvesBefore = g.resolves.length;
  const gBad = await openGuest('#/profile-qr?token=abc');
  check((await gBad.locator('.guest-profile').textContent()).includes(DENIED) && g.resolves.length === resolvesBefore && gBad.url() === base + '/#/profile-qr', '形式不正のtokenは通信せず同じ固定文言、URLからも消す');
  await gBad.close();

  // ---- 他人のプロフィール・メンバー表示にQRの入口は出ない ----
  await page.goto(base + '/#/profiles/synthetic-member'); await page.waitForSelector('#profile-scope');
  check(await page.locator('.profile-qr, #issue-profile-qr, #profile-qr-url, #enlarge-profile-qr, #try-profile-qr').count() === 0, '他人のプロフィールにQRの発行入口を出さない');
  await page.goto(base + '/#/profiles/' + ME); await page.waitForSelector('#profile-scope');
  check(await page.locator('.profile-qr, #issue-profile-qr').count() === 0, '本人IDのメンバー表示（公開時の表示）にもQRの発行入口を出さない');

  // ---- demoには新ルート・APIがない ----
  const demoQr = await reference.evaluate(async () => {
   const probe = async (path, method) => { try { const r = await fetch(path, { method, body: method === 'GET' ? undefined : '{}', headers: { 'Content-Type': 'application/json' } }); return { status: r.status, type: r.headers.get('content-type') || '' }; } catch { return { status: 0, type: '' }; } };
   return { state: await probe('/api/ui/profile/qr', 'GET'), issue: await probe('/api/ui/profile/qr', 'POST'), resolve: await probe('/api/ui/profile-qr/resolve', 'POST') };
  });
  const gone = r => r.status === 404 || r.status === 405 || (r.status === 200 && r.type.includes('text/html'));
  check(gone(demoQr.state) && gone(demoQr.issue) && gone(demoQr.resolve), 'demoにはプロフィールQRのAPIが存在しない');

  // ---- 秘密：発行した全トークンを、本人・未ログインの両方のURL・console・保存領域・要求URLへ残していない ----
  await qrPage();
  const finalDom = await page.evaluate(() => { const attrs = []; for (const el of document.querySelectorAll('*')) for (const a of el.attributes) attrs.push(a.value); return { attrs: attrs.join('\n'), html: document.documentElement.outerHTML, href: location.href, storage: JSON.stringify({ l: { ...localStorage }, s: { ...sessionStorage } }) }; });
  const all = [...issuedTokens, tm];
  check(all.every(t => !finalDom.attrs.includes(t) && !finalDom.html.includes(t) && !finalDom.href.includes(t) && !finalDom.storage.includes(t) && !urls.some(u => u.includes(t)) && !logs.some(l => l.includes(t)) && !g.urls.some(u => u.includes(t)) && !g.logs.some(l => l.includes(t))), '全トークンをURL・要求URL・DOM・console・localStorage／sessionStorageへ残さない（本人・未ログイン両方）');
  check(!g.logs.some(l => /Content Security Policy|Refused/.test(l)) && !logs.some(l => /Content Security Policy|Refused/.test(l)) && g.external.length === 0, 'CSP違反・外部通信なし（data:の<img>はimg-srcの範囲）');
  check(g.logs.filter(l => !l.startsWith('Failed to load resource')).length === 0, '未ログイン閲覧はconsoleに何も出さない（ブラウザー自身の404通知を除く）');
  check(serverPosts.length === 3 && serverPosts.every(s => s === 200), '実サーバーへのQR発行は3回（成功）だけ');
  // 元の文面へ戻す
  check(await apiText(prepared, { displayName: original.displayName, social: original.social, answers: original.answers.map(a => ({ id: a.id, value: a.value ?? '' })) }) === 200, 'QR検査の準備を元の文面へ戻す');
  await guestCtx.close(); qdb.close();
 }

 await gotoProfile();
 const start = await editorRead();
 check(start.status === 200 && start.json.id === ME && Number.isSafeInteger(start.json.textVersion) && Number.isSafeInteger(start.json.imageVersion), '編集用取得から版と初期値を得る');
 const initialPublic = await publicRead();

 // ---- demoには新しいJS・APIが無い ----
 const demo = await reference.evaluate(async () => {
  const probe = async (path, method = 'GET') => { try { const r = await fetch(path, { method, body: method === 'GET' ? undefined : '{}' }); return { status: r.status, type: r.headers.get('content-type') || '' }; } catch { return { status: 0, type: '' }; } };
  return { editor: await probe('/api/ui/profile/editor'), text: await probe('/api/ui/profile/text', 'POST'), image: await probe('/api/ui/profile/image', 'POST'), imageDelete: await probe('/api/ui/profile/image', 'DELETE'), script: await probe('/assets/profile-view.js'), tags: document.querySelectorAll('script[src*="profile-view"]').length };
 });
 const absent = r => r.status === 404 || r.status === 405 || (r.status === 200 && r.type.includes('text/html'));
 check(absent(demo.editor) && absent(demo.text) && absent(demo.image) && absent(demo.imageDelete) && (demo.script.status !== 200 || demo.script.type.includes('text/html')), 'demoには新しい保存API・ProductUI scriptが存在しない');
 check(demo.tags === 0, 'demoのHTMLは製品のprofile-view.jsを読み込まない');

 // ---- 開く：編集用取得の値を入力へ、保存と画像選択は有効（QRの発行・再発行は別欄） ----
 await open();
 check(await page.locator('[name=display]').inputValue() === start.json.displayName && await page.locator('[name=reading]').inputValue() === start.json.reading && await page.locator('[name=call]').inputValue() === start.json.callName && await page.locator('#profile-icon-emoji').inputValue() === start.json.icon, '編集用取得（GET /api/ui/profile/editor）の値を初期入力にする');
 check(await page.locator('#modal-submit').isEnabled() && await page.locator('#profile-icon-file').isEnabled() && await page.locator('#reset-profile-icon').isEnabled(), '保存ボタンと画像の選択・削除を有効化');
 check(!(await page.locator('#dialog-body').textContent()).includes('保存は未接続') && (await page.locator('#profile-editor-note').textContent()).includes('「プロフィールを保存」を押したときだけ'), '「保存は未接続」を外し、保存の境界を説明');
 check((await page.locator('#profile-editor-note').textContent()).includes('QRの発行・再発行はプロフィール画面のQR欄から行い、この保存とは別です') && !(await page.locator('#profile-editor-note').textContent()).includes('未接続'), 'QRの発行・再発行は別欄で、この保存とは別と案内（未接続とは書かない）');
 check(await page.locator('#profile-icon-file').getAttribute('accept') === 'image/png,image/jpeg,image/gif,image/webp', '許可形式（JPEG・PNG・GIF・WebP）だけを選択対象にする');
 await close();
 await page.waitForFunction(() => document.querySelector('#issue-profile-qr') && !document.querySelector('#issue-profile-qr').disabled);
 check(await page.locator('#issue-profile-qr').isEnabled() && !(await page.locator('.profile-qr').textContent()).includes('まだ接続していません'), 'プロフィール画面のQR発行は接続済み（有効）で、未接続表示を残さない');

 // ---- 全項目を編集して保存 → 画面・読取API・再読込で一致 ----
 await open();
 const before = (await editorRead()).json;
 await page.locator('[name=display]').fill(NAME);
 await page.locator('[name=reading]').fill('テスト　カタカナ');
 await page.locator('[name=call]').fill('ホゲ');
 await page.locator('#profile-icon-emoji').fill('🎹');
 check(await page.locator('#icon-preview').textContent() === '🎹', '絵文字を未送信のままプレビュー');
 await page.locator('.social-editor-row button').first().click();
 await page.locator('#add-profile-social').click();
 await page.locator('.social-editor-row').last().locator('input').fill('https://example.invalid/x-one');
 await page.locator('#add-profile-social').click();
 await page.locator('.social-editor-row').last().locator('select').selectOption('YouTube');
 await page.locator('.social-editor-row').last().locator('input').fill('https://example.invalid/yt?a=1&b=2');
 check(await page.locator('.social-editor-row').count() === 2, '既存のSNS行を削除し、2行を追加');
 await page.locator('[name=profile-profile-text]').fill('テキスト回答\n二行目 <b>太字</b>');
 await page.locator('[name=profile-profile-no]').selectOption('YES');
 await page.locator('[name=profile-profile-empty]').fill('ひとこと');
 const postsBefore = count('POST', '/api/ui/profile/text');
 // 保存前に何も送っていない（入力・追加・削除では保存要求なし）。
 check(postsBefore === 0, '入力・SNS追加削除・絵文字では保存要求を送らない');
 await saveClick();
 await waitSaved();
 check(count('POST', '/api/ui/profile/text') === 1, '保存ボタンで保存要求を1回だけ送る');
 const saved = await publicRead();
 check(saved.displayName === NAME && saved.reading === 'てすと かたかな', '読み（カタカナ）は保存時にひらがなへ正規化され、読取APIへ反映');
 check(saved.callName === 'ホゲ' && saved.icon === '🎹', '対面呼称・絵文字を読取APIへ反映');
 check(saved.social.length === 2 && saved.social[0].service === 'X' && saved.social[1].service === 'YouTube' && saved.social[1].url === 'https://example.invalid/yt?a=1&b=2', 'SNSの追加・削除を読取APIへ反映');
 const valueOf = (view, id) => view.answers.find(a => a.id === id)?.value;
 check(valueOf(saved, 'profile-text') === 'テキスト回答\n二行目 <b>太字</b>' && valueOf(saved, 'profile-no') === 'YES' && valueOf(saved, 'profile-empty') === 'ひとこと', '設問のText・YES/NOを読取APIへ反映（HTMLは文字のまま）');
 if (process.env.SEM_PROFILE_SAVE_VERBOSE === '1') console.log(JSON.stringify([await page.locator('#app h1').allTextContents(), await page.locator('#app .profile-card .muted').allTextContents()]));
 check((await page.locator('#app .profile-card > h1').textContent()) === NAME && (await page.locator('#app .profile-card .muted').first().textContent()) === 'てすと かたかな', '保存後のプロフィール画面に名前・読み（ひらがな）を表示');
 check((await page.locator('#app .profile-card strong').first().textContent()) === 'ホゲ' && await page.locator('.profile-socials a').count() === 2 && (await page.locator('.profile-socials a').nth(1).textContent()).startsWith('YouTube'), '保存後の画面に対面呼称・SNSを表示');
 check((await page.locator('#app .profile-answer').nth(0).innerText()).includes('二行目') && await page.locator('#app .profile-answer b').count() === 0, '保存後の画面で設問回答をHTMLにしない');
 check(await page.locator('#app .profile-avatar').first().textContent() === '🎹', '保存後の画面アバターに絵文字');
 const after = (await editorRead()).json;
 check(after.textVersion === before.textVersion + 1 && after.imageVersion === before.imageVersion, '保存で文面の版が+1、画像の版は不変');
 check(after.displayName === saved.displayName && after.reading === saved.reading && after.callName === saved.callName && JSON.stringify(after.social) === JSON.stringify(saved.social), '編集用取得と読取APIが一致');
 await page.reload(); await page.waitForSelector('#edit-profile');
 const reloaded = await publicRead();
 check((await page.locator('#app .profile-card > h1').textContent()) === reloaded.displayName && reloaded.displayName === NAME && reloaded.callName === 'ホゲ', '再読込後も保存値を保持');
 check(await page.locator('#auth-status').isHidden(), '再読込後は保存完了の通知を残さない');

 // ---- キャンセルは保存しない（4方式）。入力を破棄して現在の保存値から開き直す ----
 for (const method of ['cancel', 'close', 'escape', 'backdrop']) {
  const posts = count('POST', '/api/ui/profile/text');
  await openCached();
  check(await page.locator('[name=display]').inputValue() === NAME, '開き直しで未保存の入力を持ち越さない ' + method);
  await page.locator('[name=display]').fill('取消される名前');
  await page.locator('[name=profile-profile-no]').selectOption('NO');
  await close(method);
  check(count('POST', '/api/ui/profile/text') === posts && (await publicRead()).displayName === NAME, 'キャンセルでは保存要求を送らず保存値も不変 ' + method);
 }

 // ---- 不正入力：項目別の固定メッセージ・入力保持・サーバー状態不変 ----
 await open();
 const stateBefore = JSON.stringify(await publicRead());
 const versionBefore = (await editorRead()).json.textVersion;
 const invalid = [
  { label: '表示名の制御文字', apply: async () => page.locator('[name=display]').fill('名前\u0007'), message: '表示名を確認してください', focus: '[name=display]', restore: () => page.locator('[name=display]').fill(NAME) },
  { label: '表示名が長すぎる', apply: async () => page.locator('[name=display]').evaluate(e => { e.value = 'あ'.repeat(61); }), // maxlengthを超える値はプログラムから入れる（画面の入力では入らない）
    message: '表示名を確認してください', focus: '[name=display]', restore: () => page.locator('[name=display]').fill(NAME) },
  { label: '読みに漢字', apply: async () => page.locator('[name=reading]').fill('漢字'), message: '表示名の読みを確認してください', focus: '[name=reading]', restore: () => page.locator('[name=reading]').fill('てすと') },
  { label: '呼称に漢字', apply: async () => page.locator('[name=call]').fill('漢字'), message: '対面での呼びを確認してください', focus: '[name=call]', restore: () => page.locator('[name=call]').fill('ホゲ') },
  { label: '絵文字でない文字', apply: async () => page.locator('#profile-icon-emoji').fill('abc'), message: '絵文字を確認してください', focus: '#profile-icon-emoji', restore: () => page.locator('#profile-icon-emoji').fill('🎹') },
  { label: 'SNSのhttp(s)以外', apply: async () => page.locator('.social-editor-row').first().locator('input').fill('javascript:alert(1)'), message: 'SNSアカウントを確認してください', focus: '.social-editor-row input', restore: () => page.locator('.social-editor-row').first().locator('input').fill('https://example.invalid/x-one') },
  { label: 'SNSの重複', apply: async () => page.locator('.social-editor-row').nth(1).locator('input').fill('https://example.invalid/x-one'), message: 'SNSアカウントを確認してください', focus: '.social-editor-row input', restore: () => page.locator('.social-editor-row').nth(1).locator('input').fill('https://example.invalid/yt?a=1&b=2') },
  { label: '回答の制御文字', apply: async () => page.locator('[name=profile-profile-empty]').fill('回答\u0007'), message: '設問の回答を確認してください', focus: '#profile-service-questions textarea', // サーバーは設問を特定しないため、先頭の回答欄を示す
    restore: () => page.locator('[name=profile-profile-empty]').fill('ひとこと') }
 ];
 for (const item of invalid) {
  await item.apply();
  await paceEdit(1);
  await saveClick();
  await page.waitForFunction(() => document.querySelector('#modal-error').textContent.length > 0 && !document.querySelector('#modal-submit').disabled);
  const message = await modalError();
  check(message.includes(item.message), '項目別の固定メッセージ：' + item.label);
  check(await page.locator('#dialog').evaluate(d => d.open) && (await page.locator('[aria-invalid=true]').count()) === 1 && await page.evaluate(sel => document.activeElement?.matches(sel), item.focus), '該当欄を示しフォーカス・入力を保持：' + item.label);
  check(!message.includes('\u0007') && !message.includes('漢字') && !message.includes('javascript'), '入力値をエコーしない：' + item.label);
  await item.restore();
  await page.locator('#modal-error').evaluate(e => { e.textContent = ''; });
 }
 // 65件目のSNS（画面は64件で追加を止めるため、送信本文を差し替えてサーバーの上限を確認）
 await page.route('**/api/ui/profile/text', async route => {
  const body = JSON.parse(route.request().postData());
  body.social = Array.from({ length: 65 }, (_, i) => ({ service: 'X', url: 'https://example.invalid/limit/' + i }));
  await route.continue({ postData: JSON.stringify(body) });
 });
 await paceEdit(1); await saveClick();
 await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('SNSアカウントを確認してください'));
 await page.unroute('**/api/ui/profile/text');
 check(true, 'SNS65件目はサーバーが400（social）で拒否し、項目別に表示');
 // 画面の追加は64件で止まる
 for (let n = 0; n < 70; n++) await page.locator('#add-profile-social').evaluate(b => b.click());
 check(await page.locator('.social-editor-row').count() === 64, 'SNS行の追加は64件で止まる');
 await close();
 check(JSON.stringify(await publicRead()) === stateBefore && (await editorRead()).json.textVersion === versionBefore, '不正入力の後もサーバー状態（値・版）は不変');

 // ---- 空のSNS行はURL入力を求め、送信しない ----
 await openCached();
 const postsBlank = count('POST', '/api/ui/profile/text');
 await page.locator('#add-profile-social').click();
 await saveClick();
 check((await modalError()).includes('SNSアカウントのURL') && count('POST', '/api/ui/profile/text') === postsBlank && await page.evaluate(() => document.activeElement?.matches('.social-editor-row:last-child input')), 'URL未入力のSNS行は送信せず入力を求める');
 await close();

 // ---- Enterで暗黙保存しない ----
 await openCached();
 const postsEnter = count('POST', '/api/ui/profile/text');
 await page.locator('[name=display]').press('Enter');
 await page.locator('[name=call]').press('Enter');
 check(await page.locator('#dialog').evaluate(d => d.open) && count('POST', '/api/ui/profile/text') === postsEnter, 'Enterでは保存要求を送らずモーダルも閉じない');
 await close();

 // ---- 他の画面での更新（409）：入力は保持し上書きしない ----
 await openCached();
 const stale = lastEditor;
 check(await apiText(stale, { displayName: '別タブで更新' }) === 200, '別タブ相当のAPI保存（版を進める）');
 await page.locator('[name=display]').fill('古い画面の入力');
 await paceEdit(1); await saveClick();
 await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('他の画面や操作で更新'));
 check(await page.locator('[name=display]').inputValue() === '古い画面の入力' && await page.locator('#dialog').evaluate(d => d.open) && await page.locator('#modal-submit').isEnabled(), '409：モーダルと入力を保持し、再保存できる状態に戻す');
 check((await modalError()).includes('開き直す') && (await publicRead()).displayName === '別タブで更新', '409：再取得（開き直し）を案内し、他の更新を上書きしない');
 await close();
 await open();
 check(await page.locator('[name=display]').inputValue() === '別タブで更新', '開き直すと現在値を再取得する');
 await close();

 // ---- 二重送信防止・保存中の定期読取／フォーカス・閉じても中断しない ----
 await open();
 await page.locator('[name=display]').fill('二重送信の検査');
 // 保留するのは送信（POST）だけ。画像の表示や定期の読取（GET）まで保留すると、保留の変数が後の要求で上書きされ、先の要求が処理されないまま残る。
 let held = null; const heldReady = new Promise(resolve => { page.route('**/api/ui/profile/text', route => { if (route.request().method() !== 'POST') return route.fallback(); held = route; resolve(); }); });
 const posts = count('POST', '/api/ui/profile/text');
 await paceEdit(1); await saveClick(); await heldReady;
 check(await page.locator('#modal-submit').isDisabled(), '送信中は保存ボタンを無効化');
 await page.evaluate(() => document.querySelector('#modal-form').requestSubmit());
 await page.locator('#modal-submit').click({ force: true, timeout: 1000 }).catch(() => {});
 await page.locator('[name=display]').press('Enter');
 await page.evaluate(() => { dispatchEvent(new Event('focus')); document.dispatchEvent(new Event('visibilitychange')); });
 await sleep(8200); // 定期読取（7.5秒）をまたぐ
 check(count('POST', '/api/ui/profile/text') === posts + 1, '二重送信しても保存要求は1回');
 check(await page.locator('[name=display]').inputValue() === '二重送信の検査' && await page.locator('#dialog').evaluate(d => d.open), '送信中の定期読取・フォーカス復帰が入力を上書きしない');
 await page.locator('#cancel').click(); // 送信後に閉じても中断しない
 await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await sleep(8200); // 閉じた後の定期読取をまたいでも通知が消えない
 await held.continue(); await page.unroute('**/api/ui/profile/text');
 await waitSaved();
 check((await publicRead()).displayName === '二重送信の検査', '閉じた後も送信は中断されず、保存され、結果を画面へ通知');
 check((await status()).includes('プロフィールを保存しました'), '閉じた後の結果を通知（#auth-status）');

 // ---- 失敗の表示：403・413・429・500（入力保持・再保存可能） ----
 await open();
 await page.locator('[name=display]').fill('失敗系の入力');
 const failures = [
  [403, '{"error":"x"}', 'ログインし直して'],
  [413, '{"error":"x"}', '大きすぎる'],
  [429, '{"error":"x"}', '操作が多すぎます'],
  [500, '{"error":"x"}', '変更は保存されていません']
 ];
 for (const [code, body, expected] of failures) {
  await page.route('**/api/ui/profile/text', route => route.fulfill({ status: code, contentType: 'application/json', body }));
  if (code === 429) fake429++;
  await saveClick();
  await page.waitForFunction(e => document.querySelector('#modal-error').textContent.includes(e), expected);
  await page.unroute('**/api/ui/profile/text');
  check(await page.locator('[name=display]').inputValue() === '失敗系の入力' && await page.locator('#modal-submit').isEnabled() && await page.locator('#dialog').evaluate(d => d.open), code + 'の表示：入力を保持し再保存できる');
  await page.locator('#modal-error').evaluate(e => { e.textContent = ''; });
 }
 check((await publicRead()).displayName === '二重送信の検査', '失敗表示のあともサーバー状態は不変');

 // ---- 結果不明（通信失敗）：再取得して確認し、成功と断定しない ----
 await page.route('**/api/ui/profile/text', route => route.abort('failed'));
 await paceEdit(2); await saveClick();
 await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('保存はされていません'));
 await page.unroute('**/api/ui/profile/text');
 check(await page.locator('[name=display]').inputValue() === '失敗系の入力' && await page.locator('#dialog').evaluate(d => d.open) && (await publicRead()).displayName === '二重送信の検査', '通信失敗：再取得して未保存を確認し、入力を保持（成功と断定しない）');
 // サーバーは処理したが応答が届かない場合：再取得で保存を確認できたときだけ成功扱い
 await page.route('**/api/ui/profile/text', async route => { await route.fetch(); await route.abort('failed'); });
 await paceEdit(3); await saveClick();
 await waitSaved('再取得して、保存されていることを確認しました');
 await page.unroute('**/api/ui/profile/text');
 check((await publicRead()).displayName === '失敗系の入力', '応答喪失：再取得して保存を確認した場合だけ成功を表示');

 // ---- 停止中の設問は保存されず、skippedQuestionsを表示 ----
 await gotoProfile();
 await open();
 const { DatabaseSync } = require('node:sqlite');
 const db = new DatabaseSync(database);
 db.exec('PRAGMA busy_timeout=5000');
 db.prepare("UPDATE ProfileQuestions SET Enabled=0 WHERE Id='profile-empty'").run();
 await page.locator('[name=profile-profile-empty]').fill('停止後に入力した回答');
 await paceEdit(1); await saveClick();
 await waitSaved('停止中の設問1件は保存されませんでした');
 const kept = db.prepare("SELECT Value FROM ProfileAnswers WHERE UserId=? AND QuestionId='profile-empty'").get(ME);
 check(kept?.Value === 'ひとこと', '停止中の設問は保存済みの値を変えず、skippedQuestionsを画面へ表示');
 db.prepare("UPDATE ProfileQuestions SET Enabled=1 WHERE Id='profile-empty'").run();
 db.close();

 // ---- 画像：選択で即時保存。プレビューは読取APIの画像 ----
 await gotoProfile();
 await open();
 const e0 = (await editorRead()).json;
 check(await page.locator('#icon-preview img').count() === 0 && e0.imageVersion === 0, '画像が無い状態はプレースホルダー（絵文字）');
 await page.locator('[name=display]').fill('画像操作中の未送信入力');
 const textVersionBeforeImage = e0.textVersion;
 const colors = { png: '#cc3333', jpeg: '#3366cc', webp: '#33aa33' };
 const png = await makeImage(page, 'image/png', 600, 400, colors.png);
 const jpeg = withExif(await makeImage(page, 'image/jpeg', 480, 480, colors.jpeg));
 const webp = await makeImage(page, 'image/webp', 300, 700, colors.webp);
 uploaded.push(png, jpeg, webp);
 const sequence = [['PNG', 'image.png', 'image/png', png, colors.png], ['JPEG（EXIF付き）', 'image.jpg', 'image/jpeg', jpeg, colors.jpeg], ['WebP', 'image.webp', 'image/webp', webp, colors.webp]];
 let lastVersion = 0;
 for (const [label, name, type, buffer, color] of sequence) {
  await paceImage(1);
  const requests = count('POST', '/api/ui/profile/image');
  await setFile(name, type, buffer);
  await waitNote('画像を保存しました');
  const pixel = await (async () => { await page.waitForSelector('#icon-preview img'); return poll(() => centerPixel('#icon-preview img'), p => near(p, hex(color))); })();
  const stored = await storedImage();
  const info = stored.body && parsePng(stored.body);
  check(count('POST', '/api/ui/profile/image') === requests + 1, label + '：選択の時点で画像を1回だけ送信');
  check(!!info && info.width <= 512 && info.height <= 512 && info.width === info.height && info.size <= 1048576 && info.types.every(t => ALLOWED_CHUNKS.has(t)), label + '：読取APIの画像は正方形・512px以下・1MiB以下のPNGで補助チャンク（EXIF等）なし');
  check(!!stored.body && !stored.body.includes(Buffer.from('SYNTHETIC-EXIF-SENTINEL')) && !stored.body.includes(Buffer.from('Exif')), label + '：保存画像にEXIFを残さない');
  check(near(pixel, hex(color)), label + '：プレビューは読取APIの画像（直前の画像のキャッシュではない）');
  check(pixel && pixel.w === info.width && pixel.h === info.height, label + '：プレビューの寸法は保存した画像と一致');
  lastVersion++;
  check(await page.locator('[name=display]').inputValue() === '画像操作中の未送信入力', label + '：画像の保存は文面の未送信入力に影響しない');
  check(await page.locator('#profile-icon-file').isEnabled(), label + '：完了後に画像選択を再び有効化');
 }
 const afterImages = (await editorRead()).json;
 check(afterImages.imageVersion === 3 && lastVersion === 3 && afterImages.textVersion === textVersionBeforeImage, '画像3回の保存で画像の版だけが+3、文面の版は不変');
 check((await storedImage()).status === 200 && (await publicRead()).hasImage === true, '読取APIの画像有無が一致');
 // 中央の正方形切り出し（600x400 → 400x400）の確認は最初のPNGで済み。画像の保存は文面を保存しない。
 await close();
 check((await publicRead()).displayName !== '画像操作中の未送信入力' && (await storedImage()).status === 200, '文面のキャンセルは保存済みの画像に影響しない（画像は即時保存済み）');
 await page.waitForFunction(() => document.querySelector('#app .profile-avatar img'));
 check(near(await centerPixel('#app .profile-avatar img'), hex(colors.webp)), 'モーダルを閉じるとプロフィール画面のアバターが保存画像へ更新される');

 // ---- 画像の事前拒否（送信なし） ----
 await openCached();
 const imageRequests = count('POST', '/api/ui/profile/image');
 const rejectCases = [
  ['SVG（拡張子偽装）', 'x.png', 'image/png', Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"><rect width="10" height="10"/></svg>'), '使えません'],
  ['BMP', 'x.bmp', 'image/bmp', Buffer.concat([Buffer.from('BM'), Buffer.alloc(120)]), '使えません'],
  ['PDF', 'x.pdf', 'application/pdf', Buffer.from('%PDF-1.4\n' + 'x'.repeat(64)), '使えません'],
  ['テキスト', 'x.png', 'image/png', Buffer.from('これは画像ではありません。'.repeat(4)), '使えません'],
  ['空', 'x.png', 'image/png', Buffer.alloc(0), '読み取れませんでした'],
  ['10MiB超', 'big.png', 'image/png', Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), Buffer.alloc(10 * 1024 * 1024)]), '10MiB以下']
 ];
 for (const [label, name, type, buffer, expected] of rejectCases) {
  await page.locator('#profile-icon-note').evaluate(e => { e.textContent = ''; });
  await setFile(name, type, buffer);
  await waitNote(expected);
  await sleep(150);
  check(count('POST', '/api/ui/profile/image') === imageRequests, label + 'は送る前に案内し、画像を送信しない');
 }
 check((await storedImage()).status === 200 && (await editorRead()).json.imageVersion === lastVersion, '事前拒否の後も保存済みの画像・版は不変');
 await close();

 // ---- 画像の失敗表示（サーバーの固定コード）と結果不明 ----
 await openCached();
 const imageFailures = [
  [413, '{"error":"x"}', '大きすぎます'],
  [415, '{"error":"x","code":"format"}', '使えません'],
  [403, '{"error":"x"}', 'ログインし直して'],
  [429, '{"error":"x"}', '操作が多すぎます'],
  [500, '{"error":"x"}', '変更されていません'],
  [400, '{"error":"x","code":"decode"}', '読み取れませんでした'],
  [400, '{"error":"x","code":"dimensions"}', '縦横が大きすぎます'],
  [400, '{"error":"x","code":"output"}', '1MiB以下に変換できません']
 ];
 const smallPng = await makeImage(page, 'image/png', 64, 64, '#888888');
 for (const [code, body, expected] of imageFailures) {
  await page.route('**/api/ui/profile/image', route => route.fulfill({ status: code, contentType: 'application/json', body }));
  if (code === 429) fake429++;
  await page.locator('#profile-icon-note').evaluate(e => { e.textContent = ''; });
  await setFile('s.png', 'image/png', smallPng);
  await waitNote(expected);
  await page.unroute('**/api/ui/profile/image');
  check(await page.locator('#profile-icon-file').isEnabled() && await page.locator('#reset-profile-icon').isEnabled(), '画像' + code + (code === 400 ? '（' + JSON.parse(body).code + '）' : '') + 'の表示：再操作できる');
 }
 // 通信失敗：保存されたか再取得して確認する
 await page.route('**/api/ui/profile/image', route => route.abort('failed'));
 await paceEdit(1); await setFile('s.png', 'image/png', smallPng);
 await waitNote('画像は保存されていません');
 await page.unroute('**/api/ui/profile/image');
 check((await editorRead()).json.imageVersion === lastVersion, '画像の通信失敗：再取得して未保存を確認（成功と断定しない）');
 await page.route('**/api/ui/profile/image', async route => { await route.fetch(); await route.abort('failed'); });
 await paceImage(1); await paceEdit(1);
 await setFile('s.png', 'image/png', smallPng);
 await waitNote('保存された可能性があるため');
 await page.unroute('**/api/ui/profile/image');
 const afterLost = (await editorRead()).json;
 check(afterLost.imageVersion === lastVersion + 1, '画像の応答喪失：保存された可能性として再取得し、成功と断定しない');
 lastVersion = afterLost.imageVersion;
 // 送信中は選択・削除を無効化
 let heldImage = null; const heldImageReady = new Promise(resolve => { page.route('**/api/ui/profile/image', route => { if (route.request().method() !== 'POST') return route.fallback(); heldImage = route; resolve(); }); });
 await setFile('s.png', 'image/png', smallPng);
 await heldImageReady;
 check(await page.locator('#profile-icon-file').isDisabled() && await page.locator('#reset-profile-icon').isDisabled(), '画像の送信中は選択・削除を無効化');
 check(await page.locator('#modal-submit').isEnabled(), '画像の送信中でも文面の保存ボタンは独立（有効）');
 await heldImage.fulfill({ status: 429, contentType: 'application/json', body: '{"error":"x"}' }); fake429++;
 await page.unroute('**/api/ui/profile/image');
 await waitNote('操作が多すぎます');
 // 別画面での画像更新（409）：最新の画像を表示し、再操作を案内
 const imageVersionNow = (await editorRead()).json.imageVersion;
 const other = await makeImage(page, 'image/png', 200, 200, '#aa22aa'); uploaded.push(other);
 check(await apiImage(imageVersionNow, other) === 200, '別タブ相当のAPI画像保存（版を進める）');
 await paceImage(1);
 await setFile('s.png', 'image/png', smallPng);
 await waitNote('他の画面や操作で更新');
 await page.waitForSelector('#icon-preview img');
 check(near(await poll(() => centerPixel('#icon-preview img'), p => near(p, [170, 34, 170], 20)), [170, 34, 170], 20), '画像409：最新の画像（読取API）を表示し、選択した画像で上書きしない');
 // 画像の削除（既定アイコンへ）：即時に削除し、絵文字（文面）は保存しない
 const beforeDelete = (await editorRead()).json, versionBeforeDelete = beforeDelete.imageVersion;
 await paceImage(1);
 const deletes = count('DELETE', '/api/ui/profile/image');
 await page.locator('[name=display]').fill('削除操作中の未送信入力');
 await page.locator('#reset-profile-icon').click();
 await waitNote('画像を削除しました');
 check(count('DELETE', '/api/ui/profile/image') === deletes + 1, '「既定アイコンに戻す」でDELETEを1回送信');
 check(await page.locator('#icon-preview img').count() === 0 && await page.locator('#icon-preview').textContent() === '♬' && await page.locator('#profile-icon-emoji').inputValue() === '♬', '削除後のプレビューはプレースホルダー（既定アイコン）');
 check((await storedImage()).status === 404 && (await publicRead()).hasImage === false, '削除後は読取APIの画像が無い（有無が一致）');
 const afterDelete = (await editorRead()).json;
 check(afterDelete.imageVersion === versionBeforeDelete + 1 && afterDelete.textVersion === beforeDelete.textVersion, '削除で画像の版だけが進む');
 check(await page.locator('[name=display]').inputValue() === '削除操作中の未送信入力' && (await publicRead()).displayName !== '削除操作中の未送信入力', '削除は文面の未送信入力に影響せず、絵文字（♬）は文面の保存まで保存しない');
 const deletesAgain = count('DELETE', '/api/ui/profile/image');
 await page.locator('#reset-profile-icon').click();
 check(count('DELETE', '/api/ui/profile/image') === deletesAgain, '画像が無いときの「既定アイコンに戻す」は削除要求を送らない');
 // 画像の保存後でも文面の保存は独立して成功し、画像を変えない
 await page.locator('[name=display]').fill('文面だけの保存');
 await page.locator('[name=profile-profile-no]').selectOption('');
 await paceEdit(1); await saveClick();
 await waitSaved();
 const finalView = await publicRead();
 check(finalView.displayName === '文面だけの保存' && valueOf(finalView, 'profile-no') === null && finalView.icon === '♬', '文面の保存：未回答はNOと区別して保存し、絵文字（♬）も保存');
 check(finalView.hasImage === false && (await editorRead()).json.imageVersion === afterDelete.imageVersion, '文面の保存は画像の版・状態に影響しない');

 // ---- 他人のプロフィールに編集入口が出ない ----
 await page.goto(base + '/#/profiles/synthetic-member'); await page.waitForSelector('#profile-scope');
 check(await page.locator('#edit-profile').count() === 0, '別人プロフィールに編集入口を出さない');
 await page.waitForFunction(() => document.querySelector('#app .profile-avatar img')?.complete);
 check(await page.locator('#app .profile-avatar img').evaluate(e => e.naturalWidth === 1), '別人プロフィールの画像表示は従来どおり');

 // ---- 4幅×明暗：固定mockとモーダルの寸法・骨格 ----
 await gotoProfile();
 const layoutView = (await editorRead()).json;
 await reference.evaluate(v => {
  db.users = [{ Id: v.id, DisplayName: v.displayName, Email: 'synthetic@example.invalid', IsAdmin: false, Profile: { Reading: v.reading, CallName: v.callName, Icon: { Type: 'emoji', Value: v.icon }, Social: v.social.map(s => ({ Service: s.service, Url: s.url })), Answers: Object.fromEntries(v.answers.map(a => [a.id, a.value ?? ''])) } }];
  db.ProfileQuestions = v.answers.map((a, i) => ({ Id: a.id, Text: a.text, Type: a.type, Disabled: false, SortOrder: i }));
  current = v.id; db.events = []; db.SiteTheme = {}; localStorage.removeItem('session-room-appearance-v2'); location.hash = '#/profile'; render();
 }, layoutView);
 // 寸法の比較では取得の流量を使わないよう、保存済みの実応答をそのまま返す（応答の内容は上で実サーバーから得た値）。
 await page.route('**/api/ui/profile/editor', route => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(layoutView) }));
 const compare = p => p.evaluate(() => {
  const selectors = ['#dialog', '#dialog-title', '#dialog-body .icon-editor', '#dialog-body .icon-editor legend', '#dialog-body [name=display]', '#dialog-body [name=reading]', '#dialog-body [name=call]', '#profile-social-editor', '.social-editor-row', '#profile-service-questions', '#profile-service-questions textarea', '#profile-service-questions select', '#dialog .dialog-footer', '#modal-submit', '#cancel', '#icon-preview'];
  return selectors.map(s => { const e = document.querySelector(s), c = getComputedStyle(e), r = e.getBoundingClientRect(); return [s, c.fontFamily, c.fontSize, c.padding, c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, c.gap, Math.round(r.width), Math.round(r.left)]; });
 });
 for (const width of [320, 390, 768, 1440]) for (const mode of ['light', 'dark']) {
  for (const p of [page, reference]) { await p.setViewportSize({ width, height: 900 }); await p.emulateMedia({ colorScheme: mode }); await p.waitForFunction(m => document.documentElement.dataset.mode === m, mode); }
  await page.locator('#edit-profile').click(); await page.waitForSelector('#dialog-body input[name=display]');
  await page.waitForFunction(() => document.querySelector('#dialog-body [data-help-key="profile.display"] .help-text')?.textContent.length > 0);
  await reference.locator('#edit-profile').click();
  await reference.waitForFunction(() => document.querySelector('#dialog-body [data-help-key="profile.display"] .help-text')?.textContent.length > 0);
  const a = await compare(page), b = await compare(reference);
  if (JSON.stringify(a) !== JSON.stringify(b)) console.error('プロフィール編集の形状差 ' + JSON.stringify({ width, mode, a, b }));
  check(JSON.stringify(a) === JSON.stringify(b), `最終mockとモーダルの字体・余白・色・幅が一致 ${width}px ${mode}`);
  const labels = p2 => p2.locator('#dialog-body .compact-caption').allTextContents();
  check(JSON.stringify(await labels(page)) === JSON.stringify(await labels(reference)), `項目名・必須／任意の順序が最終mockと一致 ${width}px ${mode}`);
  check(await page.evaluate(() => { const r = document.querySelector('#dialog').getBoundingClientRect(); return document.documentElement.scrollWidth <= innerWidth && r.left >= 0 && r.right <= innerWidth && r.height <= innerHeight && Math.abs((r.left + r.right) / 2 - innerWidth / 2) < 2 && [...document.querySelectorAll('#dialog input,#dialog textarea,#dialog select')].every(e => e.getBoundingClientRect().right <= r.right + 1); }), `横はみ出しなし・中央配置 ${width}px ${mode}`);
  await close(); await reference.locator('#dialog-close').click();
 }
 await page.unroute('**/api/ui/profile/editor');
 await page.setViewportSize({ width: 390, height: 844 }); await page.emulateMedia({ colorScheme: 'light' });

 // ---- 秘密・画像バイト・メール・表示名を、URL・console・DOM属性・保存領域へ残さない ----
 await gotoProfile();
 await openCached();
 const dom = await page.evaluate(() => {
  const attrs = []; for (const el of document.querySelectorAll('*')) for (const a of el.attributes) { if ((el.tagName === 'INPUT' || el.tagName === 'TEXTAREA') && a.name === 'value') continue; attrs.push(a.value); }
  /* マイアカウントのアカウント管理枠は、本人のメールアドレスを表示する（#account-email）。プロフィール側にメールが漏れないことを確かめるため、この枠は除いて調べる。 */const clone = document.documentElement.cloneNode(true); clone.querySelector('#my-account-slot')?.remove();
  return { html: clone.outerHTML, attrs: attrs.join('\n'), href: location.href, storage: JSON.stringify({ l: { ...localStorage }, s: { ...sessionStorage } }) };
 });
 const secrets = [...tokens, EMAIL, ...uploaded.map(b => b.toString('base64').slice(0, 48))];
 check(tokens.size > 0 && secrets.every(s => !dom.html.includes(s)), 'DOMにCSRFトークン・メール・画像バイトを残さない');
 check(![NAME, '文面だけの保存', '二重送信の検査', '失敗系の入力'].some(n => dom.attrs.includes(n) || dom.href.includes(n) || dom.storage.includes(n) || urls.some(u => decodeURIComponent(u).includes(n)) || logs.some(l => l.includes(n))), '表示名をURL・console・DOM属性・localStorage／sessionStorageへ残さない');
 check(!dom.html.includes('data:image') && !dom.html.includes('blob:') && dom.storage === '{"l":{},"s":{}}', '画像をdata/blob URLや保存領域へ残さない');
 check(secrets.every(s => !dom.href.includes(s) && !dom.storage.includes(s) && !urls.some(u => u.includes(s)) && !logs.some(l => l.includes(s))), 'トークン・メール・画像バイトをURL・console・保存領域へ出さない');
 check(logs.filter(l => !l.startsWith('Failed to load resource')).length === 0, 'アプリはconsoleに何も出さない（ブラウザー自身の404通知を除く）');
 await close();

 await qrSection();

 // ---- 失効後の保存は401（再ログイン案内）。入力・旧画面を残さない ----
 await openCached();
 await page.locator('[name=display]').fill('失効後の入力');
 const cookies = await context.cookies();
 await context.request.post(base + '/api/auth/logout', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf(), 'Content-Type': 'application/json' }, data: {} });
 await context.addCookies(cookies); // 失効済みのセッションCookieを送る
 await paceEdit(1);
 // 定期読取が先に失効を検知してdialogを閉じた場合は、保存を押せない（その場合も終わりの状態は下で同じ条件で確認する）。
 const dialogOpen = () => page.locator('#dialog').evaluate(d => d.open);
 if (await dialogOpen()) { try { await saveClick(); } catch (e) { if (await dialogOpen()) throw e; } }
 // #login-form だけを待たない：定期読取（soft refresh）の401が先に着くと、保存の401処理（dialogを閉じ・案内を出す）より前にログイン画面が出る。終わりの状態を条件で待つ。
 await page.waitForFunction(() => document.querySelector('#login-form') && !document.querySelector('#dialog').open && document.querySelectorAll('#dialog-body input').length === 0 && document.querySelector('#auth-status')?.textContent.includes('もう一度ログイン'));
 check(await page.locator('#dialog').evaluate(d => !d.open) && await page.locator('#dialog-body input').count() === 0 && (await page.locator('#auth-status').textContent()).includes('もう一度ログイン'), '失効後の保存は401：再ログインを案内し、入力と旧画面を残さない');
 check((await publicRead().catch(() => null))?.displayName !== '失効後の入力', '失効後の保存は反映されない');
 // 未ログインでの画像・文面の送信も401（API）
 await context.clearCookies();
 const unauth = await context.request.post(base + '/api/ui/profile/text', { headers: { Origin: base, 'X-CSRF-TOKEN': 'x', 'Content-Type': 'application/json' }, data: {} });
 check(unauth.status() === 401 || unauth.status() === 400, '未ログインの保存は拒否');

 // 429（fulfillで作った読取制限扱いの応答）は監視から除き、それ以外の読取429は失敗にする。
 for (let n = 0; n < fake429; n++) { const i = readLimits.findIndex(p => p.startsWith('/api/ui/profile/')); if (i >= 0) readLimits.splice(i, 1); }
 check(readLimits.length === 0, '実サーバーの流量制限（429）に当たらない');
 console.log(`  （製品の流量制限を避けた待ち ${Math.round(waited / 1000)}秒・文面系${edits.total}回・画像${images.total}回の要求を含む）`);
};
