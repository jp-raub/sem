'use strict';
const waitUntil = require('./wait-helper.cjs');
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// 本人の「自分のチェックインQR」UI（WP19 PR⑥）の実ブラウザー検査。SEM_FOCUSED_RECEPTION_QR=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET／POST /api/ui/events/{id}/checkin-qr）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機・実カメラは使わない。
// 検査専用の状態操作（イベント・参加者・受付済みの用意）は、合成DBへ node:sqlite と製品の公開APIだけで行う（製品コードに検査専用の経路を足さない）。
// 失敗の注入（409／401／404／429／500・通信失敗・形式違いの200）は page.route で応答を差し替える。発行の流量制限（ユーザー別5回/10分）を超えないよう、本物の発行・再発行は3回だけ。
// 確認できること／できないことは docs/ui/RECEPTION-CONNECTION.ja.md の「UI接続（WP19 PR⑥）」に記す。
const NAME = '合成受付QRセンチネル';
const ME = 'synthetic-user';
const OTHER = 'synthetic-member';

async function body({ page, context, reference, base, check, appearanceReady, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), waited = { read: 0, qr: 0, make: 0 }, lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒。流量待ち 読取' + Math.round(waited.read / 1000) + '・QR' + Math.round(waited.qr / 1000) + '・用意' + Math.round(waited.make / 1000) + '秒）');
 console.log('本人の受付QR UI: 表示条件・発行／再表示／再発行・各エラー・結果不明の確定・秘密の非残留・mock骨格（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const nodeCrypto = require('node:crypto');
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const hashOf = token => nodeCrypto.createHash('sha256').update('event-checkin-qr:' + token).digest('hex').toUpperCase();

 // ---- 記録（全要求・受付QRのGET／POST・詳細の取り直し・画面のログ・CSP違反） ----
 const allRequests = [], qrGets = [], qrPosts = [], readStamps = [], mkStamps = [], ipStamps = [], logs = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  allRequests.push(r.method() + ' ' + u.pathname + u.search + ' ' + (r.postData() || ''));
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { if (u.pathname.startsWith('/api/ui/')) ipStamps.push(Date.now()); }
  else if (r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now());
  if (/\/checkin-qr$/.test(u.pathname)) { if (r.method() === 'GET') qrGets.push(Date.now()); else qrPosts.push(JSON.parse(r.postData())); }
 });
 page.on('console', m => logs.push(m.text()));
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 let detailGets = 0;
 context.on('response', r => { const u = new URL(r.url()); if (u.origin === base && r.request().method() === 'GET' && /^\/api\/ui\/events\/[^/]+$/.test(u.pathname)) detailGets++; });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => { ipStamps.push(Date.now()); return context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data }); };
 const apiGet = async path => { readStamps.push(Date.now()); return (await context.request.get(base + path)).json(); };
 // 読取（IP別・固定窓180回/分）と受付QRの状態取得（IP別60回/分）を使い切って後続を偽の通信障害にしないよう、直近61秒の件数が上限に近いときだけ待つ。
 const rbudget = async (n = 12) => { for (;;) { const now = Date.now(); if (readStamps.filter(x => now - x < 61000).length + n <= 160) return; waited.read += 1500; await sleep(1500); } };
 const qbudget = async (n = 4) => { for (;;) { const now = Date.now(); if (qrGets.filter(x => now - x < 61000).length + n <= 50) return; waited.qr += 1500; await sleep(1500); } };

 // ---- 合成データの用意 ----
 const asAdmin = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 const asNormal = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 const mkEntry = async title => {
  for (;;) { const now = Date.now(); if (mkStamps.filter(t => now - t < 61000).length + 8 <= 48) break; waited.make += 1500; await sleep(1500); }
  mkStamps.push(...Array(8).fill(Date.now()));
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [{ key: 'k0', kind: 'Song', title: 'A', artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo']] }], deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status() + ' ' + await t.text());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  asNormal();
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status() + ' ' + await r.text());
  return { E };
 };
 const assignMe = async E => sql.prepare('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = (SELECT Id FROM SongParts WHERE EventId = ? ORDER BY Id LIMIT 1)').run(ME, (await apiGet('/api/ui/events/' + E)).phaseId, E);
 const addSpectator = (E, user) => sql.prepare('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)').run(E, user, '2031-01-01T00:00:00.000Z', user);
 const qrRow = E => get('SELECT RowVersion, TokenHash, length(ProtectedToken) AS Protected FROM EventParticipantQrs WHERE EventId = ? AND UserId = ?', E, ME);
 const issuedAudits = E => rows("SELECT Action, EntityId, ActorId FROM Audits WHERE EntityId = ? AND Action = 'CheckinQrIssued'", E).length;
 const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
 const QR = '**/api/ui/events/*/checkin-qr';
 const URLRE = new RegExp('^https://localhost:'+(19876+PO)+'/#/checkin\\?token=([A-Za-z0-9_-]{43})$');

 // ---- 画面操作 ----
 const open = async (E, title, block = true) => { await rbudget(); await qbudget(); await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title); await page.locator('[data-event-tab="checkin"]').click(); if (block) await page.waitForSelector('#my-checkin-qr'); };
 const reload = async (title, block = true) => { await rbudget(8); await qbudget(); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title); await page.locator('[data-event-tab="checkin"]').click(); if (block) await page.waitForSelector('#my-checkin-qr'); };
 const dlg = page.locator('#dialog'), mSubmit = page.locator('#modal-submit'), mCancel = page.locator('#cancel'), body = page.locator('#dialog-body');
 const mErr = async () => (await page.locator('#modal-error').textContent()).trim();
 const bodyText = async () => (await body.textContent()).trim();
 const settled = () => page.waitForFunction(() => { const d = document.querySelector('#dialog'); return d.open && d.dataset.checkinQr && !document.querySelector('#dialog-body').textContent.includes('読み込んでいます') && document.querySelector('#modal-form').getAttribute('aria-busy') !== 'true'; });
 const openQr = async () => { await qbudget(); await page.locator('#my-checkin-qr').click(); await settled(); };
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.checkinQr);
 const closeQr = async () => { await mSubmit.click(); await closed(); };
 const stub = (method, status, data) => page.route(QR, route => route.request().method() === method ? route.fulfill({ status, contentType: 'application/json', body: typeof data === 'string' ? data : JSON.stringify(data ?? { error: 'x' }) }) : route.fallback());
 const unstub = () => page.unroute(QR);
 const getsNow = () => qrGets.length, postsNow = () => qrPosts.length;
 const link = () => page.locator('#checkin-link').inputValue();
 const tokenOf = url => URLRE.exec(url)[1];

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 asNormal();
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const eP = await mkEntry(NAME + 'P'), eS = await mkEntry(NAME + 'S'), eN = await mkEntry(NAME + 'N');
 await assignMe(eP.E); addSpectator(eS.E, ME);
 lap('準備');

 // ---- 1 表示条件：参加者（演奏者・観覧者）の本人だけ。非参加者は取得もしない ----
 let g0 = getsNow();
 await open(eN.E, NAME + 'N', false); await page.waitForTimeout(700);
 check(await page.locator('#my-checkin-qr, [data-checkin-block]').count() === 0 && getsNow() === g0, '非参加者：ボタン・受付状態を出さず、受付QRのGETも送らない');
 check((await context.request.get(base + '/api/ui/events/' + eN.E + '/checkin-qr')).status() === 404, '非参加者の直接GETは404');
 await open(eS.E, NAME + 'S');
 const sideKids = () => page.evaluate(() => [...document.querySelector('#checkin-self').children].map(e => e.tagName + ':' + (e.id || '') + ':' + e.textContent.trim()));
 check(JSON.stringify(await sideKids()) === JSON.stringify(['BUTTON:my-checkin-qr:自分のチェックインQR', 'P::受付状態：未受付']), '観覧者：チェックインのタブにボタン・受付状態（未受付）');
 await open(eP.E, NAME + 'P');
 check(JSON.stringify(await sideKids()) === JSON.stringify(['BUTTON:my-checkin-qr:自分のチェックインQR', 'P::受付状態：未受付']) && await page.locator('#my-checkin-qr').evaluate(b => b.tagName === 'BUTTON' && !b.disabled), '演奏者：同じ骨格で表示');
 // 受付済み（取消されていない受付行がある）／取消済みの表示。受付状態はサーバーの値だけを表示する。
 sql.prepare("INSERT INTO EventReceptions (Id, EventId, UserId, At, ActorId, Method, Note, ReadId, CancelledAt, CancelledBy) VALUES (?,?,?,?,?,'Manual','',NULL,NULL,NULL)").run('rq-rcp-s', eS.E, ME, '2031-06-01T10:00:00.000Z', OTHER);
 await open(eS.E, NAME + 'S');
 check((await sideKids())[1] === 'P::受付状態：チェックイン済み', '受付済みなら「受付状態：チェックイン済み」');
 sql.prepare("UPDATE EventReceptions SET CancelledAt = ?, CancelledBy = ? WHERE Id = 'rq-rcp-s'").run('2031-06-01T11:00:00.000Z', OTHER);
 await reload(NAME + 'S');
 check((await sideKids())[1] === 'P::受付状態：未受付', '受付が取消されていれば未受付に戻る');
 // 取得の失敗・404・401・形式違い：偽の「未受付」「受付済み」を出さない。
 await stub('GET', 404, { error: 'x' }); await reload(NAME + 'S', false); await page.waitForTimeout(500);
 check(await page.locator('#my-checkin-qr, [data-checkin-block]').count() === 0, 'GETが404ならボタン・受付状態を出さない');
 await unstub(); await stub('GET', 500, { error: 'x' }); await reload(NAME + 'S', false); await page.waitForSelector('[data-checkin-block][role=status]');
 check(await page.locator('#my-checkin-qr').count() === 0 && (await page.locator('[data-checkin-block][role=status]').textContent()).includes('取得できませんでした') && !(await page.locator('#checkin-self').textContent()).includes('受付状態'), 'GETが500：取得失敗の案内だけ（受付状態は出さない）');
 await unstub(); await stub('GET', 200, '{"issued":false}'); await reload(NAME + 'S', false); await page.waitForSelector('[data-checkin-block][role=status]');
 check(await page.locator('#my-checkin-qr').count() === 0, 'GETが形式違いの200：成功扱いにせず取得失敗の案内');
 await unstub(); await stub('GET', 401, { error: 'x' }); await rbudget(8); await page.reload(); await page.waitForSelector('#login-form');
 check(await page.locator('#my-checkin-qr, #checkin-link').count() === 0 && await dlg.evaluate(d => !d.open), 'GETが401：ログイン画面へ（受付QRを残さない）');
 await unstub(); await open(eP.E, NAME + 'P');
 lap('表示条件');

 // ---- 2 編集mode中は押せない（管理者である参加者）。自動再取得の保留 ----
 asAdmin(); await reload(NAME + 'P');
 await page.locator('#edit-event').click(); await page.waitForSelector('#cancel-edit');
 check(await page.locator('#my-checkin-qr').isDisabled(), '編集mode中はボタンを無効にする（mock準拠）');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
 check(await page.locator('#my-checkin-qr').isEnabled(), '編集modeを抜けると押せる');
 asNormal(); await reload(NAME + 'P');

 // ---- 3 未発行 → 発行（二重クリックでも要求は1回） ----
 g0 = getsNow(); let p0 = postsNow();
 await openQr();
 check(getsNow() === g0 + 1 && await page.locator('#dialog-title').textContent() === 'イベント用チェックインQR', 'モーダルを開くと状態を1回GETする。題名から「（画面デモ）」を外している');
 check((await bodyText()).includes('ユーザー×イベントの受付用です。プロフィールQRとは別です。') && (await bodyText()).includes('まだ発行していません') && await page.locator('#issue-checkin').textContent() === 'QRを発行' && await page.locator('#reissue-checkin, #checkin-link, .checkin-dummy').count() === 0, '未発行：発行を促す（「QRを発行」）。リンク・QRは出さない');
 check(!(await bodyText()).includes('模擬') && !(await bodyText()).includes('ダミー') && !(await dlg.textContent()).includes('画面デモ'), '模擬・ダミー・画面デモの文言を出さない');
 await page.route(QR, async route => { if (route.request().method() === 'POST') await sleep(500); await route.continue(); });
 await page.locator('#issue-checkin').dblclick();
 await page.waitForFunction(() => document.querySelector('#checkin-link'));
 await page.unroute(QR);
 check(postsNow() === p0 + 1 && JSON.stringify(qrPosts[qrPosts.length - 1]) === '{"expectedVersion":0}', '二重クリックでも発行のPOSTは1回（{expectedVersion:0}）');
 const url1 = await link(), tok1 = tokenOf(url1);
 check(URLRE.test(url1) && await page.locator('#checkin-link').evaluate(i => i.readOnly && i.type === 'text') && (await page.locator('label:has(#checkin-link) .compact-caption').textContent()) === '受付リンク', '受付リンク：readonly の #checkin-link（ラベル「受付リンク」）。形式は {公開オリジン}/#/checkin?token=<43文字>');
 const src1 = await page.locator('.checkin-dummy img').getAttribute('src');
 check(src1.startsWith('data:image/svg+xml;charset=utf-8,') && await page.locator('.checkin-dummy img').evaluate(i => i.complete && i.naturalWidth > 0), 'QRは data:image/svg+xml の <img> で実描画（SVGを文書へ埋め込まない）');
 const svg1 = decodeURIComponent(src1.slice('data:image/svg+xml;charset=utf-8,'.length));
 check(svg1.startsWith('<svg ') && !svg1.includes(tok1) && !/<script|<foreignObject|<image|<use|<style|href|on[a-z]+=/i.test(svg1), 'SVGは固定構造で、トークンの文字列・スクリプト・リンクを含まない');
 check((await bodyText()).includes('QRを発行しました。') && (await bodyText()).includes('期限：2031/06/01 23:59') && (await bodyText()).includes('再発行すると旧リンクは使えなくなります') && await page.locator('#reissue-checkin').textContent() === 'QRを再発行（旧リンク無効）', '期限（開催日の終わり・日本時間）・案内・再発行ボタンの文言');
 const row1 = qrRow(eP.E);
 check(row1.RowVersion === 1 && row1.TokenHash === hashOf(tok1) && row1.TokenHash !== tok1 && row1.Protected > 0 && issuedAudits(eP.E) === 1, '保存：版1・ハッシュだけがトークンと対応・保護済みトークン・監査1件');
 check((await context.request.get(base + '/api/ui/events/' + eP.E + '/checkin-qr')).status() === 200, '本人は同じAPIで状態を取得できる');

 // ---- 4 mockとの骨格一致（390／1440 × 明暗）。表示中のモーダルと .side を最終mockと比べる ----
 await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1]'); await reference.evaluate(() => login('u4'));
 await reference.goto(demoBase + '/#/events/e1'); await reference.waitForSelector('#my-checkin-qr');
 const demoCalls = []; reference.on('request', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/')) demoCalls.push(r.method() + ' ' + u.pathname); });
 const stSrc = `(el, skip) => { const c = getComputedStyle(el), r = el.getBoundingClientRect(); return [el.tagName, c.fontFamily, c.fontSize, c.fontWeight, c.lineHeight, c.padding, (skip === 'm' ? '' : c.margin), c.borderTopWidth + c.borderTopStyle + c.borderTopColor, c.borderRadius, c.backgroundColor, c.color, c.display, c.textAlign, skip === 'wh' ? 0 : Math.round(r.width), skip ? 0 : Math.round(r.height)]; }`;
 const sideGeo = p => p.evaluate(`(() => { const st = ${stSrc}; return [...document.querySelector('aside.side').children].slice(-3).map(e => st(e)); })()`);
 const dlgGeo = p => p.evaluate(`(() => { const st = ${stSrc}; const q = s => document.querySelector(s); return [['#dialog', 'm'], ['#dialog-title', 'wh'], ['.checkin-dummy'], ['#dialog-body > p:not([role])'], ['#dialog-body label .compact-caption', 'wh'], ['#checkin-link'], ['#reissue-checkin'], ['#modal-submit']].map(([s, k]) => q(s) ? st(q(s), k) : 'なし:' + s); })()`);
 await reference.locator('#my-checkin-qr').click(); await reference.waitForSelector('#reissue-checkin');
 const mockTitle = await reference.locator('#dialog-title').textContent();
 check(mockTitle.replace('（画面デモ）', '') === 'イベント用チェックインQR' && (await reference.locator('#dialog-body > p').first().textContent()) === 'ユーザー×イベントの受付用です。プロフィールQRとは別です。' && (await reference.locator('#reissue-checkin').textContent()) === 'QRを再発行（旧リンク無効）' && (await reference.locator('#my-checkin-qr').textContent()) === '自分のチェックインQR', 'mockの文言（題名・説明・再発行ボタン・ボタン）と製品が一致（模擬・画面デモの語だけ除く）');
 for (const width of [390, 1440]) for (const colorScheme of ['light', 'dark']) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 }); await appearanceReady(reference, colorScheme); await appearanceReady(page, colorScheme); await page.waitForTimeout(80);
  const a = JSON.stringify(await dlgGeo(reference)), b = JSON.stringify(await dlgGeo(page));
  if (a !== b) console.log('  差分(モーダル ' + width + ' ' + colorScheme + ')\n   mock=' + a + '\n   製品=' + b);
  check(a === b && !a.includes('なし:'), 'mockと受付QRモーダルの骨格・字体・余白・色が一致 ' + width + 'px ' + colorScheme);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), '横はみ出しなし ' + width + 'px ' + colorScheme);
 }
 await mSubmit.click(); await closed(); await reference.locator('#modal-submit').click();
 // 自分のチェックインQRの置き場所は、mock の .side 末尾からイベントの「チェックイン」タブへ移した（mockは更新しない方針。製品側の配置はここでは骨格比較しない）。
 await page.setViewportSize({ width: 1440, height: 900 }); await appearanceReady(page, 'light'); await appearanceReady(reference, 'light');
 lap('骨格');

 // ---- 5 再表示（閉じて開き直すと同じQR・同じリンク）。自動再取得は開いている間は保留、閉じた後の再描画は状態を取り直さない ----
 g0 = getsNow(); p0 = postsNow(); let d0 = detailGets;
 await openQr();
 check(await link() === url1 && getsNow() === g0 + 1 && postsNow() === p0, '開き直すと同じ受付リンクを再表示する（GET1回・POSTなし）');
 await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange'))); await page.waitForTimeout(500);
 check(detailGets === d0 && await page.locator('#checkin-link').count() === 1, 'モーダルを開いている間は自動再取得を保留する');
 await closeQr(); g0 = getsNow();
 await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange'))); await waitUntil(() => detailGets > d0, '詳細の再取得（表示の復帰）', 20000); await sleep(400);
 check(detailGets === d0 + 1 && getsNow() === g0 && await page.locator('#my-checkin-qr').count() === 1 && await page.locator('#checkin-link').count() === 0, '閉じた後の再取得は詳細だけ。30秒以内は状態を取り直さず、リンクはDOMに残らない');
 check(await page.evaluate(() => { const i = document.querySelector('#my-checkin-qr-image'); return !!i && i.closest('#checkin-self') !== null && i.src.startsWith('data:image/svg+xml') && i.alt.includes('QR') && !!document.querySelector('#checkin-self').textContent.includes('受付担当者にこのQRを見せてください'); }), 'タブを開くだけで、自分の受付QRの画像が直接見える（モーダルを開かなくてよい。リンク文字列は出さない）');
 check(await page.evaluate(() => { const c = document.querySelector('#my-checkin-code'); return !!c && c.closest('#checkin-self') !== null && /^[0-9]{4} [0-9]{4}$/.test(c.textContent.replace('受付コード：', '').trim()); }), 'タブを開くと、QRの下に受付コード（4桁＋4桁）も見える');

 // ---- 6 再発行：確認→キャンセルでは送らない→確認で1回だけ（二重クリック）→旧リンク無効 ----
 await openQr(); p0 = postsNow();
 await page.locator('#reissue-checkin').click();
 check((await bodyText()).includes('再発行すると、いまのQRと受付リンクは（期限内でも）すぐに使えなくなります') && await mSubmit.textContent() === '再発行する' && await mCancel.isVisible() && await dlg.evaluate(d => d.dataset.checkinQr === 'confirm') && await page.locator('#checkin-link').count() === 0, '再発行は確認を挟む（旧リンクが使えなくなることを明示。確認中はリンクを出さない）');
 await mCancel.click(); await settled();
 check(postsNow() === p0 && await link() === url1 && await mCancel.isHidden(), '確認のキャンセルでは何も送らず、元の表示へ戻る');
 await page.locator('#reissue-checkin').click();
 await page.route(QR, async route => { if (route.request().method() === 'POST') await sleep(500); await route.continue(); });
 await mSubmit.dblclick();
 await page.waitForFunction(() => document.querySelector('#checkin-link')?.value && document.querySelector('#dialog').dataset.checkinQr === 'view' && document.querySelector('#dialog-body').textContent.includes('再発行しました'));
 await page.unroute(QR);
 const url2 = await link(), tok2 = tokenOf(url2);
 check(postsNow() === p0 + 1 && JSON.stringify(qrPosts[qrPosts.length - 1]) === '{"expectedVersion":1}', '二重クリックでも再発行のPOSTは1回（{expectedVersion:1}）');
 check(url2 !== url1 && (await bodyText()).includes('QRを再発行しました。旧QR・旧リンクは使えなくなりました。'), '新しいリンクを表示し、旧リンクが使えなくなったことを伝える');
 const row2 = qrRow(eP.E);
 check(row2.RowVersion === 2 && row2.TokenHash === hashOf(tok2) && rows('SELECT 1 FROM EventParticipantQrs WHERE TokenHash = ?', hashOf(tok1)).length === 0 && issuedAudits(eP.E) === 2, '保存：版2・旧ハッシュは残らない（旧QRは即無効）・監査2件');
 await closeQr();
 lap('発行・再発行');

 // ---- 7 秘密の非残留：URL・DOM属性・console・storage・要求 ----
 await openQr(); const live = await link(), liveToken = tokenOf(live); await closeQr();
 const scan = await page.evaluate(t => ({ href: location.href, html: document.documentElement.outerHTML.includes(t), local: JSON.stringify(Object.entries(localStorage)).includes(t), session: JSON.stringify(Object.entries(sessionStorage)).includes(t), keys: Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1'), cookie: document.cookie.includes(t) }), liveToken);
 check(!scan.href.includes(liveToken) && !scan.html && !scan.local && !scan.session && scan.keys && !scan.cookie, 'トークンはURL・DOM（閉じた後）・localStorage／sessionStorage・Cookieに残らない（端末ストレージは未使用）');
 await openQr();
 check(await page.evaluate(t => !document.documentElement.outerHTML.includes(t) && ![...document.querySelectorAll('*')].some(e => [...e.attributes].some(a => a.value.includes(t))), liveToken), '表示中でもDOM属性にトークンは無い（入力欄の値はプロパティだけ）');
 await page.evaluate(() => window.dispatchEvent(new Event('pagehide')));
 check(await page.locator('#checkin-link').count() === 0 && await dlg.evaluate(d => !d.open) && await page.evaluate(t => !document.documentElement.outerHTML.includes(t), liveToken), 'pagehideでモーダル・リンク・QRを破棄する');
 await reload(NAME + 'P');
 check(!logs.some(l => l.includes(tok1) || l.includes(tok2) || l.includes('/#/checkin') || /expectedVersion/.test(l)), 'consoleへトークン・URL・要求の内容を出さない');
 check(!allRequests.some(r => r.includes(tok1) || r.includes(tok2) || r.includes('#/checkin')), '要求のURL・本文へトークンを載せない（本文は {expectedVersion} だけ）');
 check(await page.evaluate(() => window.__csp.length === 0) && !logs.some(l => /Content Security Policy|Refused/.test(l)), 'CSP違反なし（data:の<img>はimg-srcで許可済み）');
 lap('秘密');

 // ---- 8 displayable:false・期限切れ・SVG異常の表示（GETの差し替え） ----
 const iso = '2031-06-01T14:59:59.999Z';
 await stub('GET', 200, { issued: true, version: 2, expiresAt: iso, expired: false, displayable: false, reception: 'none' });
 await qbudget(); await page.locator('#my-checkin-qr').click(); await settled();
 check((await bodyText()).includes('受付用QRを表示できません。「QRを再発行」で新しいQRを発行してください') && await page.locator('#reissue-checkin').count() === 1 && await page.locator('#checkin-link, .checkin-dummy').count() === 0, '発行済みだが表示できない：再発行を案内（リンク・QRは出さない）');
 await closeQr(); await unstub();
 await stub('GET', 200, { issued: true, version: 2, expiresAt: '2020-01-01T00:00:00.000Z', expired: true, displayable: false, reception: 'none' });
 await qbudget(); await page.locator('#my-checkin-qr').click(); await settled();
 check((await bodyText()).includes('期限（2020/01/01 09:00）を過ぎています') && (await bodyText()).includes('手動での受付を依頼') && await page.locator('#reissue-checkin, #checkin-link').count() === 0, '期限切れ：再発行はサーバーが拒否するため、手動受付の依頼を案内（再発行ボタンは出さない）');
 await closeQr(); await unstub();
 const fake = 'A'.repeat(43);
 await stub('GET', 200, { issued: true, version: 2, expiresAt: iso, expired: false, displayable: true, url: 'https://localhost:'+(19876+PO)+'/#/checkin?token=' + fake, qrSvg: '<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>', code: null, reception: 'none' });
 await qbudget(); await page.locator('#my-checkin-qr').click(); await settled();
 check(await page.locator('#dialog-body img').count() === 0 && (await bodyText()).includes('QR画像を表示できませんでした') && await link() === 'https://localhost:'+(19876+PO)+'/#/checkin?token=' + fake, '異常なSVG（<script>）は画像にせず、受付リンクだけ表示する');
 await closeQr(); await unstub();
 for (const bad of [{ issued: true, version: 2, expiresAt: iso, expired: false, displayable: true, url: 'https://localhost:'+(19876+PO)+'/#/checkin?token=short', qrSvg: '<svg></svg>', reception: 'none' }, { issued: false, version: 3, expiresAt: iso, expired: false, displayable: false, reception: 'none' }, { issued: true, version: 2, expiresAt: iso, expired: false, displayable: true, reception: 'none' }]) {
  await stub('GET', 200, bad); await qbudget(); await page.locator('#my-checkin-qr').click(); await page.waitForSelector('#retry-checkin-qr');
  check(await page.locator('#checkin-link, #issue-checkin, #reissue-checkin').count() === 0 && (await bodyText()).includes('受付QRを読み込めませんでした'), '形式違いのGET応答（URLのトークン長・未発行なのに版あり・必須項目欠落）は表示せず再読込を案内');
  await mSubmit.click(); await closed(); await unstub();
 }
 lap('表示の異常');

 // ---- 9 再発行の失敗の注入 ----
 // 409 versionChanged／expired・401・404・429・500・通信失敗・形式違いの200。確認画面から押す。本物のPOSTは送らない（差し替え）か、送っても結果を捨てる。
 const toConfirm = async () => { await openQr(); await page.locator('#reissue-checkin').click(); };
 const confirmNow = async () => { await mSubmit.click(); await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') !== 'true' && !document.querySelector('#modal-submit').disabled || document.querySelector('#dialog').dataset.checkinQr === 'view'); };
 const waitText = t => page.waitForFunction(x => document.querySelector('#modal-error').textContent.includes(x) || document.querySelector('#dialog-body').textContent.includes(x), t);
 await toConfirm(); p0 = postsNow(); const cur = qrRow(eP.E).RowVersion;
 await stub('POST', 409, { error: 'x', code: 'versionChanged', currentVersion: 9 }); g0 = getsNow(); await mSubmit.click(); await waitText('他の画面や操作でQRが更新されています');
 await settled();
 check((await mErr()).includes('再発行していません') && await link() === live && getsNow() === g0 + 1 && await dlg.evaluate(d => d.dataset.checkinQr === 'view'), '409 versionChanged：再発行していないと表示し、最新の状態を取り直して表示へ戻る');
 await unstub();
 await page.locator('#reissue-checkin').click(); await stub('POST', 409, { error: 'x', code: 'expired' }); await mSubmit.click(); await waitText('期限を過ぎているため、再発行していません');
 check((await bodyText()).includes('を過ぎています。このイベントでは再発行できません') && await page.locator('#reissue-checkin').count() === 0, '409 expired：期限切れを表示し、再発行の入口を出さない');
 await closeQr(); await unstub();
 await toConfirm(); await stub('POST', 429, { error: 'x' }); await mSubmit.click(); await waitText('操作が多すぎます');
 check((await mErr()).includes('再発行していません') && await link() === live, '429：操作が多いと表示（再発行していない・元のQRを表示）');
 forget(/checkin-qr$/);
 await unstub(); await closeQr();
 await toConfirm(); await stub('POST', 403, { error: 'x' }); await mSubmit.click(); await waitText('権限がありません');
 check((await mErr()).includes('再発行していません'), '403：権限がないと表示');
 await unstub(); await closeQr();
 await toConfirm(); await stub('POST', 404, { error: 'x' }); await mSubmit.click(); await waitText('参加者ではなくなったか');
 check((await mErr()).includes('QRは再発行していません') && await page.locator('#reissue-checkin, #checkin-link').count() === 0 && await mSubmit.textContent() === '閉じる', '404：参加者ではなくなったと表示（以後の操作を出さない）');
 d0 = detailGets; await unstub(); await closeQr(); await waitUntil(() => detailGets > d0, '詳細の再取得（QRを閉じたあと）', 20000); await sleep(300);
 check(await page.locator('#my-checkin-qr').count() === 1, '404のモーダルを閉じると画面を更新する（本物のAPIは参加者のまま）');
 // 500・通信失敗・形式違い：結果不明。再取得で版を確かめ、更新されていないと分かれば明示する。
 for (const [label, mode, lead] of [['500', () => stub('POST', 500, { error: 'x' }), 'サーバーでエラーが発生しました。'], ['通信失敗', () => page.route(QR, route => route.request().method() === 'POST' ? route.abort('failed') : route.fallback()), '通信できませんでした。'], ['形式違いの200', () => stub('POST', 200, { version: 99 }), 'サーバーの応答を確認できませんでした。']]) {
  await toConfirm(); await mode(); g0 = getsNow(); p0 = postsNow(); await mSubmit.click(); await waitText('QRは更新されていません'); await settled();
  check((await mErr()).includes(lead) && await link() === live && getsNow() === g0 + 1 && qrRow(eP.E).RowVersion === cur, label + '：結果不明として再取得で確かめ、「QRは更新されていません」と表示（元のQRのまま）');
  await unstub(); await closeQr();
 }
 // 確認の再取得も失敗：「結果を確認する」で確かめるまで再発行を送らない。
 await toConfirm(); p0 = postsNow();
 await page.route(QR, route => route.abort('failed')); await mSubmit.click(); await waitText('確認できませんでした');
 check(await mSubmit.textContent() === '結果を確認する' && (await bodyText()).includes('確かめるまで再発行は送りません') && await dlg.evaluate(d => d.dataset.checkinQr === 'confirm'), '結果不明＋確認の再取得も失敗：「結果を確認する」を促す');
 const pAbort = postsNow(); await mSubmit.click(); await page.waitForTimeout(400);
 check(postsNow() === pAbort && await mSubmit.textContent() === '結果を確認する', '確認できないあいだは同じ操作（POST）を再送しない');
 await unstub(); await mSubmit.click(); await settled();
 check((await mErr()).includes('QRは更新されていません') && await link() === live && qrRow(eP.E).RowVersion === cur, '再取得で確定してから通常の操作へ戻る');
 await closeQr();
 // 実際には再発行されたが応答が届かなかった（本物のPOST・3回目）。再取得で更新を確定し、新しいQRを表示する。
 await toConfirm(); p0 = postsNow();
 await page.route(QR, async route => { if (route.request().method() === 'POST') { await route.fetch(); await route.abort('failed'); } else await route.fallback(); });
 await mSubmit.click(); await waitText('QRは更新されていました'); await settled(); await unstub();
 const url3 = await link();
 check(postsNow() === p0 + 1 && qrRow(eP.E).RowVersion === cur + 1 && url3 !== live && tokenOf(url3) !== liveToken && qrRow(eP.E).TokenHash === hashOf(tokenOf(url3)), '応答が届かなかった再発行：再取得で更新を確定し、新しいQRを表示する（二重に再発行しない）');
 await closeQr();
 // 401：ログイン画面へ（本物のセッションは有効なままなので、再読込で戻る）
 await toConfirm(); await stub('POST', 401, { error: 'x' }); await mSubmit.click(); await page.waitForSelector('#login-form');
 check(await page.locator('#checkin-link').count() === 0 && await dlg.evaluate(d => !d.open && !d.dataset.checkinQr), '401：ログイン画面へ戻し、受付QR・リンクを残さない');
 await unstub(); await reload(NAME + 'P');
 check(qrPosts.filter(b => Object.keys(b).join() === 'expectedVersion').length === qrPosts.length && qrPosts.length >= 6, '送った本文は {expectedVersion} だけ');
 lap('失敗の注入');

 // ---- 10 参加の解除・非公開：再描画でボタンが消え、取得しない ----
 sql.prepare('UPDATE SongParts SET AssignedUserId = NULL, PhaseId = NULL WHERE EventId = ?').run(eP.E);
 g0 = getsNow(); await reload(NAME + 'P', false); await page.waitForTimeout(500);
 check(await page.locator('#my-checkin-qr, [data-checkin-block]').count() === 0 && getsNow() === g0 && (await context.request.get(base + '/api/ui/events/' + eP.E + '/checkin-qr')).status() === 404, '参加を解除すると、ボタンを出さずGETも送らない（直接GETも404）');

 // ---- 11 demo：製品APIを呼ばない・従来のmock動作 ----
 await reference.goto(demoBase + '/#/events/e1'); await reference.waitForSelector('#my-checkin-qr'); await reference.locator('#my-checkin-qr').click(); await reference.waitForSelector('#checkin-link');
 check((await reference.locator('#dialog-title').textContent()).includes('画面デモ') && (await reference.locator('#checkin-link').inputValue()).includes('?checkin=') && demoCalls.length === 0, 'demoは従来のmock動作（模擬リンク）で、製品API（/api/）を呼ばない');
 await reference.locator('#reissue-checkin').click();
 check(demoCalls.length === 0 && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events/e1/checkin-qr', { data: {} })).status()) && [404, 405].includes((await context.request.get(demoBase + '/api/ui/events/e1/checkin-qr')).status()), 'demoに受付QRのAPIは存在せず、mockの再発行もAPIを呼ばない');
 await reference.locator('#modal-submit').click();

 check(await page.evaluate(() => window.__csp.length === 0) && !logs.some(l => /Content Security Policy|Refused/.test(l)), 'CSP違反なし（全体）');
 check(!secret.some(x => allRequests.some(r => r.includes(encodeURIComponent(x)) && /checkin-qr/.test(r))) && !logs.some(l => secret.some(x => l.includes(x))), '受付QRの要求・consoleへ表示名・メールを載せない');
 check(readLimits.length === 0 && errors.length === 0, 'この検査の読取429・例外は0');
 lap('完了');
 console.log('  （受付QRのGET ' + qrGets.length + '・POST ' + qrPosts.length + '・うち本物の発行・再発行 3）');
}

// 失敗時は呼び出し位置（スタック）と画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async (sel, attr) => String(await page.locator(sel).first().evaluate((el, a) => a ? el.getAttribute(a) : el.textContent, attr).catch(() => '(なし)')).slice(0, 300);
  console.log('診断(受付QR UI) モード=' + await pick('#dialog', 'data-checkin-qr') + ' / モーダルのエラー=' + await pick('#modal-error') + ' / 本文=' + await pick('#dialog-body') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
