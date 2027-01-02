'use strict';
// 観覧のキャンセル待ちUIの実ブラウザー検査。SEM_FOCUSED_WAITLIST=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST /spectator・/my-waitlist-cancel・/waitlist-setting・/releases）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（イベント・曲・利用者の用意、上限・先着の観覧者の設定）は、合成DBへ node:sqlite と製品の公開APIだけで行う。
const NAME = '合成待ちセンチネル';
const ME = 'synthetic-user';
const OTHER = 'synthetic-member';

async function run(args) {
 try { await body(args); } catch (e) {
  console.log('失敗の元: ' + String(e && e.message).slice(0, 400));
  const { page } = args; const pick = async sel => (await page.locator(sel).first().textContent().catch(() => '(なし)') ?? '').toString().slice(0, 200);
  console.log('診断(キャンセル待ちUI) ボタン=' + await pick('#submit-entry') + ' / 本人=' + await pick('#waitlist-own-state') + ' / 結果=' + await pick('#entry-result') + ' / エラー=' + await pick('#entry-error'));
  throw e;
 }
}
async function body({ page, context, base, check, database }) {
 console.log('キャンセル待ちUI: 上限到達の表示・設定オフは申込み不可・キャンセル待ちの申込み・順番表示・取り下げ・管理者の解除での繰り上げと通知・管理者の設定欄');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); return route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();
 // ---- 合成データの用意 ----
 const asAdmin = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 const asNormal = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 const mkEvent = async title => {
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }, { name: 'Gt', category: 'Play' }] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: ['A', 'B', 'C'].map((s, i) => ({ key: 'k' + i, kind: 'Song', title: s, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo'], D['Gt']] })), deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 3, activateAt: null, deactivateAt: null }], deleted: [] });
  asNormal();
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  const d = await apiGet('/api/ui/events/' + E), m = {};
  for (const s of d.slots) { const row = d.timetable.rows.find(x => x.songId === s.songId), def = d.definitions.find(x => x.id === s.definitionId); m[row.title + '/' + def.name] = s.id; }
  return { E, m, phaseId: d.phaseId };
 };
 const open = async (E, title) => { await page.goto(base + '/#/events/' + E); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title);; await page.waitForLoadState('networkidle', { timeout: 5000 }).catch(() => {}); // 開いた直後は再描画が続けて走る（hashchangeと認証の再取得）。落ち着いてから操作する（CIで選択直後の再描画に当たり押せなくなる競合を防ぐ）
 };
 const dlg = page.locator('#dialog'), mSubmit = page.locator('#modal-submit'), mCancel = page.locator('#cancel');
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 asNormal();
 const ev = await mkEvent(NAME), E = ev.E;
 const waits = () => rows('SELECT UserId, Sequence FROM EventSpectatorWaits WHERE EventId = ? ORDER BY Sequence', E);
 const specs = () => rows('SELECT UserId FROM EventSpectators WHERE EventId = ? ORDER BY UserId', E).map(x => x.UserId);
 const { submit } = require('./entry-flow-helpers.cjs')(page);
 // キャンセル待ちになった旨はモーダルのお知らせで示す（閉じるまで残る）。
 const submitWait = async () => { await submit.click(); await page.waitForFunction(() => document.querySelector('#dialog')?.open && document.querySelector('#dialog-title')?.textContent === 'キャンセル待ちになりました'); noticeShown++; await page.locator('#dialog #modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 let noticeShown = 0;
 const sp = page.locator('#apply-spectator'), reason = async () => (await page.locator('.entry-reason').allTextContents()).join(' ');
 const settle = async () => { await page.waitForLoadState('networkidle', { timeout: 5000 }).catch(() => {}); await sleep(300); };

 // ================= 0. 上限に達していて、キャンセル待ちを受け入れない（既定）→ 申込めない =================
 sql.prepare('UPDATE SessionEvents SET Capacity = 1 WHERE Id = ?').run(E);
 sql.prepare("INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?, ?, '2031-01-01T00:00:00.000Z', ?)").run(E, OTHER, OTHER);
 await open(E, NAME);
 check((await reason()).includes('参加人数上限に達しています') && await sp.isDisabled() && await page.locator('#waitlist-own').count() === 0, '既定（受け入れない）：上限到達の表示で、申込みボタンは押せない');

 // ================= 1. 受け入れる設定 → キャンセル待ちで申し込む =================
 sql.prepare('UPDATE SessionEvents SET WaitlistEnabled = 1 WHERE Id = ?').run(E);
 await open(E, NAME);
 check(await sp.isEnabled() && (await sp.click().then(() => page.locator('#waitlist-note').textContent())).includes('キャンセル待ち') && (await page.locator('#entry-cancel').click().then(() => true)), '受け入れる設定：観覧のみの申込みを開くと「キャンセル待ちになる」旨を示す');
 await submitWait();
 await page.waitForFunction(() => document.querySelector('#waitlist-own-state')?.textContent.includes('1番目'));
 check(waits().length === 1 && waits()[0].UserId === ME && !specs().includes(ME), '申込み後：キャンセル待ちの行ができ、観覧の登録にはならない');
 await page.waitForFunction(() => document.querySelector('#waitlist-own-state')?.textContent.includes('1番目'));
 check((await reason()).includes('キャンセル待ち中です（1番目）') && await sp.isDisabled(), '順番の表示：「キャンセル待ち中です（1番目）」で、再申込みはできない');

 // ================= 2. 取り下げ =================
 await page.locator('[data-wl-cancel]').click();
 await page.waitForFunction(() => !document.querySelector('#waitlist-own'));
 check(waits().length === 0 && await sp.isEnabled(), '取り下げ：行が消え、再び申し込める');

 // ================= 2b. 応答だけが失われたキャンセル待ちの申込み：同じ operationId で再送しても二重に並ばない =================
 // サーバーは申込みを処理して保存するが、画面には500が届く（結果不明）。成功と表示せず、再送は同じ operationId・同じ内容で、キャンセル待ちの行・受信箱の通知は1件だけ。
 const SPEC = '**/api/ui/events/*/spectator';
 const waitMsgs = () => rows("SELECT Id FROM Messages WHERE UserId = ? AND Title LIKE '%キャンセル待ちを受け付け%'", ME).length, msgBefore = waitMsgs();
 const specOps = []; const onReq = r => { if (r.method() === 'POST' && /\/api\/ui\/events\/[^/]+\/spectator$/.test(r.url())) specOps.push(JSON.parse(r.postData() || '{}').operationId); };
 page.on('request', onReq);
 await page.route(SPEC, async route => { await route.fetch(); await route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ error: 'x' }) }); });
 await submit.click(); await page.waitForSelector('#entry-error');
 await page.unroute(SPEC);
 check((await page.locator('#entry-error').textContent()).includes('確認できません') && await page.locator('#dialog[open]').count() === 0 && waits().length === 1 && waits()[0].UserId === ME, '応答だけ失われた申込み：成功・キャンセル待ちのお知らせを出さず「確認できません」と示す（サーバーには1行だけ保存済み）');
 await submit.click(); await page.waitForFunction(() => document.querySelector('#dialog')?.open && document.querySelector('#dialog-title')?.textContent === 'キャンセル待ちになりました'); noticeShown++; await page.locator('#dialog #modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 page.off('request', onReq);
 await page.waitForFunction(() => document.querySelector('#waitlist-own-state')?.textContent.includes('1番目'));
 check(specOps.length === 2 && specOps[0] === specOps[1] && /^[0-9a-f-]{36}$/.test(specOps[0]), '再送は同じ operationId（GUID）を使う');
 check(waits().length === 1 && waits()[0].Sequence === 1 && !specs().includes(ME) && waitMsgs() === msgBefore + 1, '再送後も、キャンセル待ちの行は1件（順番1）・観覧には入らず、受信箱の通知は1件（二重に並ばない）');
 await page.locator('[data-wl-cancel]').click();
 await page.waitForFunction(() => !document.querySelector('#waitlist-own'));
 check(waits().length === 0 && await sp.isEnabled(), '検査の後始末：取り下げて元の状態へ戻す');

 // ================= 3. 再申込み → 管理者が先着の観覧者を解除すると繰り上がり、受信箱へ通知 =================
 await submitWait();
 await page.waitForFunction(() => document.querySelector('#waitlist-own-state')?.textContent.includes('1番目'));
 asAdmin();
 const rel = await apiPost('/api/ui/events/' + E + '/releases', { operationId: crypto.randomUUID(), batches: [{ reason: '検査', slots: {}, spectators: [OTHER] }] });
 check(rel.status() === 200 && specs().join() === ME && waits().length === 0, '管理者の解除で、先頭のキャンセル待ち（本人）が観覧へ繰り上がる');
 const msgs = rows("SELECT Title, Body FROM Messages WHERE UserId = ? AND Title LIKE '%繰り上がり%'", ME);
 check(msgs.length === 1 && msgs[0].Body.includes(NAME), '繰り上がりの通知が受信箱に1件');
 await open(E, NAME);

 // ================= 4. 管理者の設定欄 =================
 check(await page.locator('#waitlist-setting').count() === 1 && await page.locator('#waitlist-enabled').count() === 0 && (await page.locator('#waitlist-state').textContent()).includes('受け入れる') && (await page.locator('#waitlist-state').textContent()).includes('概要を編集'), '管理者：登録欄には現在の設定の表示だけを置き、変更は「概要を編集」へ案内する');
 sql.prepare("INSERT INTO EventSpectatorWaits (EventId, UserId, Sequence, RegisteredAt, RegisteredBy) VALUES (?, ?, 1, '2031-01-02T00:00:00.000Z', ?)").run(E, OTHER, OTHER);
 await open(E, NAME);
 check((await page.locator('#waitlist-setting h4').textContent()).includes('1人') && await page.locator('#waitlist-prompt').count() === 1 && (await page.locator('#waitlist-prompt').textContent()).includes('促す通知を送りますか'), '待ちの人がいると、一覧と「更新を促す通知」の提案が出る（自動では送らない）');
 // 設定は「概要を編集」の参加人数上限の隣。概要と同じ「変更を保存」で保存する。
 const editOverview = async (apply) => {
  await open(E, NAME);
  await page.locator('#edit-event').click(); await page.waitForSelector('#overview');
  await page.locator('#overview').click(); await page.waitForSelector('.overview-layout');
  await apply();
  await page.locator('#modal-submit').click();
  await page.waitForFunction(() => !document.querySelector('#dialog').open);
  await page.locator('#commit-edit').click();
 };
 await open(E, NAME);
 await page.locator('#edit-event').click(); await page.waitForSelector('#overview');
 await page.locator('#overview').click(); await page.waitForSelector('.overview-layout');
 check(await page.locator('[data-overview-row="waitlist"] [name=WaitlistEnabled]').count() === 1 && await page.locator('[data-overview-row="waitlist"] [name=WaitlistDeadline]').count() === 1 && (await page.locator('[name=WaitlistEnabled]').inputValue()) === 'true', '「概要を編集」に、キャンセル待ちの受け入れと期限がある（現在値が入っている）');
 await page.locator('#cancel').click().catch(() => {});
 await editOverview(async () => { await page.locator('[name=WaitlistEnabled]').selectOption('false'); });
 await page.waitForFunction(() => /止められません/.test(document.querySelector('#edit-status')?.textContent || ''));
 check(get('SELECT WaitlistEnabled AS w FROM SessionEvents WHERE Id = ?', E).w === 1, '待ちの人がいる間は受け入れを止められず、設定は変わらない（理由を表示）');
 sql.prepare('DELETE FROM EventSpectatorWaits WHERE EventId = ? AND UserId = ?').run(E, OTHER);
 await editOverview(async () => { await page.locator('[name=WaitlistDeadline]').fill('2031/05/01 12:00'); });
 await page.waitForFunction(() => document.querySelector('#dirty-label')?.textContent.includes('変更はありません'));
 check(Date.parse(get('SELECT WaitlistDeadline AS d FROM SessionEvents WHERE Id = ?', E).d) === Date.parse('2031-05-01T03:00:00Z'), '期限（日本時間）を保存するとUTCで保存される');
 check(get("SELECT COUNT(*) AS c FROM Audits WHERE EntityId = ? AND Action = 'EventWaitlistSettingChanged'", E).c >= 1, '設定の変更は監査に残る');
 const html = await page.content();
 const meRow = get('SELECT Email FROM AspNetUsers WHERE Id = ?', ME);
 check(!html.includes(meRow.Email), '画面にメールを出さない');
}
module.exports = run;
