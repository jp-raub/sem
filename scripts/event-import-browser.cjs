'use strict';
// タイムテーブル取込のUI接続（WP21 PR③・CSV）の実ブラウザー検査。
// SEM_FOCUSED_EVENT_IMPORT=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST .../timetable/import/preview と既存の POST .../timetable）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（全体管理者への昇格・担当管理者の追加・履歴フラグ・別画面のフェーズ切替の代わりのAPI保存）は、合成DBへ node:sqlite と製品の公開APIだけで行う。
// 確認できること／できないことは docs/ui/EVENT-IMPORT-CONNECTION.ja.md の「PR③」に記す。公開Spreadsheet URL取込（T42）はサーバーが取得する。合成ホストは既定（無効）で、成功・取得失敗は注入で確かめ、実際のGoogleへは接続しない（未確認）。
const NAME = '合成取込センチネル';
const ME = 'synthetic-user';

async function run({ page, context, reference, base, check, appearanceReady, database, readLimits, errors, demoBase }) {
 console.log('タイムテーブル取込UI: CSVの検証・プレビュー・下書きへ追加・保存（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 // 固定mockとの色比較の前に、マウスを退避し、CSS transition／animation の完了を条件待ちする（固定時間のsleepに頼らない）。
 const settle = async (...ps) => { for (const p of ps) { await p.mouse.move(0, 0); await p.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' && a.playState !== 'pending')); } };
 const report = check; check = (value, label) => { if (process.env.SEM_EVENT_IMPORT_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };

 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const count = table => get(`SELECT COUNT(*) AS c FROM "${table}"`).c;
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（書込み・URL・console・送信本文） ----
 const writes = [], urls = [], logs = [], bodies = [], stamps = [], ipStamps = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  urls.push(r.url());
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { writes.push(r.method() + ' ' + u.pathname); if (u.pathname.startsWith('/api/ui/')) ipStamps.push(Date.now()); }
  if (r.method() === 'POST' && /\/api\/ui\/events\/[^/]+\/timetable$/.test(u.pathname)) { bodies.push(r.postData()); stamps.push(Date.now()); }
 });
 page.on('console', m => logs.push(m.text()));
 // 超過の確認（window.confirm）。既定は承認し、取り消しを確かめる検査だけ onDialog を差し替える。
 const dialogs = []; let onDialog = d => d.accept(); page.on('dialog', d => { dialogs.push(d.message()); return onDialog(d); });
 const ttPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/timetable$/.test(w)).length;
 const ovPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/overview$/.test(w)).length;
 const phPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/phases$/.test(w)).length;
 // 書込みの流量制限（IP別60/分・タイムテーブル保存は利用者別30/分）に触れないよう、直近61秒の送信が上限に近いときだけ待つ（明示の窓待ち。429は意図した注入以外では出さない）。
 let waited = 0;
 const budget = async (n = 1) => { for (;;) { const now = Date.now(), tt1 = stamps.filter(t => now - t < 61000), ip = ipStamps.filter(t => now - t < 61000); if (tt1.length + n <= 29 && ip.length + n <= 57) return; const oldest = Math.min(...(tt1.length + n > 29 ? tt1 : ip)); const wait = Math.max(500, 61000 - (now - oldest) + 200); waited += wait; await sleep(wait); } };
 // 共通の流量制限（CSRF取得もIP別に数える）を避けるため、取得済みのCSRFトークン（同じCookie・同じ利用者で有効）を再利用する。
 let tokenText = null;
 // 監査ログの閲覧（WP14 PR③）は event-admin-browser.cjs が実サーバーで確認する。この検査は読取制限（IP共通の固定窓180回/分）の余裕が小さく、編集modeへ入るたびの読取が1回増えると届くため、空の固定応答を返してサーバーへ送らない。
 // 「あなたへの通知」タブ（T65 PR-4）の取得も、イベントを開くたびの読取を増やすため同じ理由で固定応答（旧方式）にする。タブの検査は event-notification-tab-browser.cjs が実サーバーで行う。
 await page.route('**/api/ui/events/*/notification-settings', route => route.request().method() === 'GET' ? route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: '{"mode":"legacy"}' }) : route.fallback());
 // 取込モーダルは公開Spreadsheet URLの欄を出すかを import/options で読む（QRQ17）。読取の窓を食わないよう固定応答（有効）にし、無効（欄を隠す）は下の7cで確かめる。
 let sheetOptionEnabled = true;
 await page.route('**/api/ui/events/*/timetable/import/options', route => route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify({ sheetImportEnabled: sheetOptionEnabled }) }));
 await page.route('**/api/ui/events/*/audit', route => route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: '{"actors":[],"next":null,"rows":[],"truncated":false}' }));
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, body) => { ipStamps.push(Date.now()); if (path.endsWith('/timetable')) stamps.push(Date.now()); return context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body }); };
 const ttGet = async id => (await context.request.get(base + '/api/ui/events/' + id + '/timetable/editor')).json();
 const rowIn = r => r.kind === 'Song' ? { id: r.id, kind: 'Song', title: r.title, artist: r.artist, performanceSeconds: r.performanceSeconds, prepSeconds: r.prepSeconds, icon: r.icon, parts: r.parts.map(p => p.definitionId) } : { id: r.id, kind: 'Transition', title: r.title, durationSeconds: r.durationSeconds };
 // 別画面・別の管理者の保存の代わり（製品の公開APIだけを使う）。edit(ed, body) で本文を書き換える。
 const ttApi = async (id, edit) => { await budget(); const ed = await ttGet(id), body = { operationId: crypto.randomUUID(), expectedVersion: ed.timetableVersion, settings: ed.settings, rows: ed.rows.map(rowIn), deleted: [] }; edit?.(ed, body); const r = await apiPost('/api/ui/events/' + id + '/timetable', body); return { status: r.status(), body: await r.json().catch(() => null), sent: body }; };
 const defIds = async id => Object.fromEntries((await ttGet(id)).definitions.map(d => [d.name, d.id]));
 const song = (title, sec, prep, defs, extra = {}) => ({ key: 'k' + Math.random().toString(36).slice(2, 10), kind: 'Song', title, artist: '', performanceSeconds: sec, prepSeconds: prep, icon: null, parts: defs, ...extra });
 const tr = (title, sec) => ({ key: 'k' + Math.random().toString(36).slice(2, 10), kind: 'Transition', title, durationSeconds: sec });
 const mkEvent = async (title, date = '2031-06-01T19:00:00+09:00', opens = null) => {
  sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
  const editor = await (await context.request.get(base + '/api/ui/event-creation/editor')).json();
  const r = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: date, opensAt: opens, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }, { name: 'Gt', category: 'Play' }, { name: 'Ba', category: 'Play' }, { name: 'Dr', category: 'Play' }] });
  if (r.status() >= 300) throw Error('イベントの作成に失敗 ' + r.status() + ' ' + (await r.text()).slice(0, 200)); // 本文なしの429などを「Unexpected end of JSON input」にしない
  return (await r.json()).id;
 };
 const asAssigned = id => { sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME); if (!get('SELECT 1 AS x FROM EventAdmins WHERE EventId = ? AND UserId = ?', id, ME)) { const template = get('SELECT * FROM EventAdmins LIMIT 1'); const row = { ...template, EventId: id, UserId: ME }; sql.prepare('INSERT INTO EventAdmins (' + Object.keys(row).map(k => '"' + k + '"').join(',') + ') VALUES (' + Object.keys(row).map(() => '?').join(',') + ')').run(...Object.values(row)); } };
 const asGlobal = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);

 // ---- DB読取 ----
 const evt = id => get('SELECT RowVersion, Title, ScheduledDate, OpensAt, PlannedEndAt, DefaultPrepSeconds, ClockFormat, DurationFormat, RoundStarts, SongIcon, ManualPhaseOverride, PhaseKind FROM SessionEvents WHERE Id = ?', id);
 const tparts = (id, all = false) => rows('SELECT Id, Kind, SongId, Name, DurationSeconds, Icon, SortOrder, DeletedAt FROM TimeParts WHERE EventId = ?' + (all ? '' : ' AND DeletedAt IS NULL') + ' ORDER BY SortOrder, Id', id);
 const songs = (id, all = false) => rows('SELECT Id, Title, Artist, PerformanceSeconds, PrepSeconds, SortOrder, DeletedAt FROM Songs WHERE EventId = ?' + (all ? '' : ' AND DeletedAt IS NULL') + ' ORDER BY SortOrder, Id', id);
 const sparts = id => rows('SELECT Id, SongId, PartDefinitionId, AssignedUserId, PhaseId FROM SongParts WHERE EventId = ? ORDER BY Id', id);
 const phases = id => rows('SELECT * FROM Phases WHERE EventId = ? ORDER BY Id', id);
 const auditActions = () => rows("SELECT Action, EntityId FROM Audits WHERE Action LIKE 'TimePart%' OR Action LIKE 'Timetable%' OR Action = 'SongPartsChanged' ORDER BY rowid");
 const guard = id => JSON.stringify([tparts(id, true), songs(id, true), sparts(id), evt(id), phases(id), count('Audits')]);
 const guardLoose = id => JSON.stringify([tparts(id, true), songs(id, true), sparts(id), evt(id), count('Audits')]);

 // ---- 画面操作 ----
 const enter = async id => { await page.goto(base + '/#/events/' + id); await page.reload(); await page.waitForFunction(() => document.querySelector('#edit-event,.hero')); await page.locator('#edit-event').click(); await page.waitForSelector('#timetable-section #add-song'); };
 const titles = () => page.locator('#timetable-section tbody tr [data-row-edit]').evaluateAll(es => es.map(e => e.textContent.trim().replace(/^\S+\s/, '')));
 const rowTr = title => page.locator('#timetable-section tbody tr', { hasText: title });
 const rowRef = title => page.locator('#timetable-section [data-row-edit]', { hasText: title });
 const dirtyText = () => page.locator('#dirty-label').textContent();
 const statusText = () => page.locator('#edit-status').textContent();
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
 const fill = async map => { for (const [name, value] of Object.entries(map)) { const el = page.locator('#dialog-body [name=' + name + ']'); if (el.evaluate) { const tag = await el.evaluate(e => e.tagName + ':' + e.type); if (tag.startsWith('SELECT')) await el.selectOption(value); else if (tag.endsWith('checkbox')) await (value ? el.check() : el.uncheck()); else await el.fill(value); } } };
 const apply = async () => { await page.locator('#modal-submit').click(); await closed(); };
 const part = name => page.locator('#dialog-body .part-toggle', { hasText: name });
 const addSong = async (map, on) => { await page.locator('#add-song').click(); await page.waitForSelector('#dialog-body [name=Title]'); await fill(map); if (on) for (const [n, v] of Object.entries(on)) { const box = part(n).locator('input'); if ((await box.isChecked()) !== v) await part(n).click(); } await apply(); };
 const addTr = async map => { await page.locator('#add-transition').click(); await page.waitForSelector('#dialog-body [name=Title]'); await fill(map); await apply(); };
 const rowTimes = () => page.locator('#timetable-section tbody tr').evaluateAll(trs => trs.map(t => [...t.querySelectorAll('td.time, td.duration')].map(x => x.textContent.trim()).join(' ')));
 // 保存の結果表示を待つ。失敗時は現在の表示を出して診断できるようにする（入力値は合成データだけ）。
 const waitStatus = async (...fragments) => { try { await page.waitForFunction(fs => { const t = document.querySelector('#edit-status').textContent; return fs.every(f => t.includes(f)) && !document.querySelector('#dirty-label').textContent.includes('保存しています'); }, fragments); } catch (e) { console.log('  現在の表示: ' + (await statusText()) + ' / ' + (await dirtyText())); throw e; } };
 const savedWait = text => page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes(t) && document.querySelector('#commit-edit').disabled, text);

 // ---- インポート固有の記録・補助 ----
 const SENT = 'SENT取込機密';
 const pvStamps = [], pvBodies = [], pvPaths = new Set();
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base || r.method() !== 'POST') return;
  if (/\/api\/ui\/events\/[^/]+\/timetable\/import\/preview$/.test(u.pathname)) { pvStamps.push(Date.now()); pvBodies.push(r.postData()); }
  if (u.pathname.startsWith('/api/ui/events/')) pvPaths.add(u.pathname.replace(/\/api\/ui\/events\/[^/]+\//, ''));
 });
 const pvPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/timetable\/import\/preview$/.test(w)).length;
 // プレビューは利用者別20/分。直近61秒が17件を超えるなら窓を待つ（明示の窓待ち）。
 const pvBudget = async () => { for (;;) { const now = Date.now(), pv = pvStamps.filter(t => now - t < 61000); if (pv.length < 17 && ipStamps.filter(t => now - t < 61000).length < 55) return; const wait = Math.max(500, 61000 - (now - Math.min(...pv)) + 200); waited += wait; await sleep(wait); } };
 const importOpen = async () => { await page.locator('#import-open').click(); await page.waitForSelector('#import-text'); };
 const enterImport = async id => { await enter(id); await page.waitForFunction(() => { const b = document.querySelector('#import-open'); return b && !b.disabled; }); };
 const preview = async csv => {
  if (csv !== undefined) await page.locator('#import-text').fill(csv);
  await pvBudget(); await page.locator('#parse-import').click();
  await page.waitForFunction(() => !document.querySelector('#parse-import').disabled && (document.querySelector('#import-preview table') || document.querySelector('#modal-error').textContent !== ''));
 };
 const pvRows = () => page.locator('#import-preview tbody tr').evaluateAll(trs => trs.map(t => [...t.children].map(c => c.textContent).join('|')));
 const modalError = () => page.locator('#modal-error').textContent();
 const submitOn = () => page.locator('#modal-submit').isEnabled();
 const modalOpen = () => page.locator('#dialog').evaluate(d => d.open);
 const closeModal = async () => { await page.keyboard.press('Escape'); await closed(); };
 const imported = () => page.locator('#timetable-section tbody tr [data-row-edit]').evaluateAll(es => es.map(e => e.textContent.trim().replace(/^\S+\s/, '')).filter(t => t.startsWith('IMP')));
 const lastBody = () => JSON.parse(bodies.at(-1));
 const csv = (...lines) => ['Kind,Title,Artist,Duration,Prep,Parts', ...lines].join('\n');
 const csvOk = csv('Song,IMP新曲A,' + SENT + ',4:30,0:30,Vo|Gt', 'Song,IMP新曲B,,3:00,,Vo|Gt|Ba|Dr', 'Transition,IMP進行,,10:00,,', 'Song,曲アルファ,作者A,4:05,,Vo');
 const csvBad = csv('Song,IMP不正1,,x,,Vo', 'Foo,IMP不正2,,1:00,,', 'Song,IMP不正3,,3:00,,NoSuchPart', 'Song,IMP有効,,3:00,,Vo');
 const csvAssignee = 'Kind,Title,Artist,Duration,Prep,Parts,Assigned\nSong,IMP担当あり,,3:00,,Vo,someone\nSong,IMP新規,,2:00,,Gt,\n';
 // 注入（サーバーへ届かない応答）。流量の窓には数えない。
 const injectPreview = async (handler, action) => {
  await page.route('**/api/ui/events/*/timetable/import/preview', handler);
  await action();
  await page.unroute('**/api/ui/events/*/timetable/import/preview');
  for (let i = readLimits.length - 1; i >= 0; i--) if (/import\/preview$/.test(readLimits[i])) readLimits.splice(i, 1); // 注入した429はサーバーの制限ではない
 pvStamps.pop(); ipStamps.pop(); const i = writes.lastIndexOf(writes.findLast(w => /import\/preview$/.test(w))); if (i >= 0) writes.splice(i, 1);
 };
 const json = (status, body) => route => route.fulfill({ status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify(body) });
 const asNone = id => { sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME); sql.prepare('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?').run(id, ME); };

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');

 // ================= 1. 入口の有効／無効（編集mode・フェーズが保存済み・下書きともに非表示） =================
 const E1 = await mkEvent(NAME + 'A', '2031-06-01T19:00:00+09:00', '2031-06-01T18:30:00+09:00');
 const D1 = await defIds(E1);
 const seed = await ttApi(E1, (ed, b) => { b.settings = { ...ed.settings, plannedEndAt: null, defaultPrepSeconds: 120, roundStarts: true }; b.rows = [tr('進行オープニング', 300), song('曲アルファ', 245, null, [D1.Vo, D1.Gt, D1.Ba, D1.Dr], { artist: '作者A' }), song('曲ベータ', 180, 0, [D1.Vo, D1.Gt]), tr('休憩', 600)]; });
 check(seed.status === 200 && seed.body.rows.length === 4, '（前提）合成のタイムテーブル（進行・曲2・進行）を製品APIで作成');
 asAssigned(E1);
 // 閲覧modeには入口がない
 await page.goto(base + '/#/events/' + E1); await page.reload(); await page.waitForFunction(() => document.querySelector('#edit-event,.hero'));
 check(await page.locator('#import-open').count() === 0, '閲覧modeにはインポートの入口がない');
 await enterImport(E1);
 check((await page.locator('#import-open').textContent()) === '↓ インポート' && (await page.locator('#import-open').getAttribute('title')).includes('取込可') && !(await page.locator('#import-open').getAttribute('title')).includes('未接続'), '編集modeでフェーズが非表示なら「↓ インポート」が有効（未接続とは表示しない）');
 check((await page.locator('#timetable-scope').textContent()).includes('公開Spreadsheet URLも同じ入口から取り込めます'), '区画の注記でURL取込は同じ入口（サーバーで有効なときだけ）と案内');
 const viewId = phases(E1).find(p => p.Kind === 'View').Id, hiddenId = phases(E1).find(p => p.Kind === 'Hidden').Id;
 await page.locator('[data-event-tab=manage]').click(); await page.locator('input[name=active-phase-radio][value="id:' + viewId + '"]').click(); await page.locator('[data-event-tab=main]').click();
 check(await page.locator('#import-open').isDisabled() && (await page.locator('#import-open').getAttribute('title')).includes('非表示のときだけ'), 'フェーズの下書きを非表示以外にすると入口は無効（理由を表示）');
 await page.locator('[data-event-tab=manage]').click(); await page.locator('input[name=active-phase-radio][value="id:' + hiddenId + '"]').click(); await page.locator('[data-event-tab=main]').click();
 check(await page.locator('#import-open').isEnabled(), 'フェーズの下書きを手動の非表示へすれば入口は有効');
 await page.locator('#cancel-edit').click();
 await enterImport(E1);
 const baseGuard = guard(E1), P0 = ttPosts(), V0 = pvPosts();

 // ================= 2. モーダルの骨格（固定mockとの一致。390／1440） =================
 const skeleton = p => p.evaluate(() => {
  const pick = el => { if (!el) return null; const c = getComputedStyle(el); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, el.id === 'dialog' ? '' : c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, Math.round(el.getBoundingClientRect().width)]; }; // ダイアログの縦の余白は中身の高さ（URL取込のdetails）で変わるため比較しない
  const b = document.querySelector('#dialog-body'), ps = [...b.querySelectorAll(':scope > p')];
  const sel = ['#dialog', '#dialog-title', '#dialog-body a.sample-csv', '#dialog-body label:has(#import-file)', '#dialog-body #import-file', '#dialog-body label:has(#import-text)', '#dialog-body #import-text', '#dialog-body #parse-import', '#dialog-body #import-preview', '#modal-submit', '#cancel'];
  return { title: document.querySelector('#dialog-title').textContent, submit: document.querySelector('#modal-submit').textContent, cancelHidden: document.querySelector('#cancel').hidden, submitDisabled: document.querySelector('#modal-submit').disabled,
   kids: [...b.children].filter(c => c.tagName !== 'DETAILS').map(c => c.tagName + (c.id ? '#' + c.id : '')).join(','), texts: ps.map(x => x.textContent).join('|'), labels: [...b.querySelectorAll('label')].filter(l => !l.querySelector('#sheet-url')).map(l => [l.querySelector('.compact-caption')?.textContent, l.querySelector('.field-help')?.dataset.helpKey, l.querySelector('.field-help')?.dataset.extraText].join(':')).join('|'), placeholder: b.querySelector('#import-text')?.placeholder, accept: b.querySelector('#import-file')?.accept, parse: b.querySelector('#parse-import')?.textContent, linkText: b.querySelector('a.sample-csv')?.textContent, download: b.querySelector('a.sample-csv')?.getAttribute('download'),
   details: b.querySelectorAll('details,#sheet-url,#fetch-sheet').length, style: sel.map(s => pick(document.querySelector(s))).concat([pick(ps[0]), pick(ps.at(-1)), pick(ps.at(-2))]) };
 });
 const skCsv = csv('Song,合成比較曲A,合成者,4:30,0:30,Vo|Gt', 'Transition,合成比較休憩,,10:00,,', 'Foo,合成比較エラー,,1:00,,');
 await reference.evaluate(() => { localStorage.clear(); sessionStorage.clear(); }); await reference.reload(); await reference.waitForSelector('#login-form');
 await reference.evaluate(() => { const e = db.events.find(x => x.Id === 'e1'); e.active = 'hidden'; e.HasEverInteractive = false; e.ImportHistoryKnown = true; save(); current = 'u3'; location.hash = '#/events/e1'; render(); }); // 固定mockの取込は非表示フェーズ・履歴なしのイベントだけ使える
 await reference.waitForSelector('#edit-table'); await reference.locator('#edit-table').click(); await reference.waitForSelector('#import-open');
 await page.locator('#add-song').isEnabled();
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.locator('#import-open').click(); await reference.waitForSelector('#import-text'); await page.locator('#import-open').click(); await page.waitForSelector('#import-text');
  await page.mouse.move(0, 0); await reference.mouse.move(0, 0); await page.waitForTimeout(450); await settle(reference, page);
  const a = await skeleton(reference), b = await skeleton(page);
  a.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.style[i])) console.log('  差分', width, i, JSON.stringify(x), JSON.stringify(b.style[i])); }); for (const k of ['title', 'submit', 'cancelHidden', 'submitDisabled', 'kids', 'texts', 'labels', 'placeholder', 'accept', 'parse', 'linkText', 'download']) if (a[k] !== b[k]) console.log('  差分', width, k, a[k], b[k]);
  check(a.style.every(Boolean) && JSON.stringify(a.style) === JSON.stringify(b.style) && ['title', 'submit', 'cancelHidden', 'submitDisabled', 'texts', 'labels', 'placeholder', 'accept', 'parse', 'linkText', 'download'].every(k => a[k] === b[k]) && a.kids.replace(',DIV#sheet-import', '') === b.kids.replace(',DIV#sheet-import', '') && a.details === 1 + 2 && b.details === 2, `インポートのモーダル(${width}px)の項目・文言・字体・配色・寸法が固定mockと一致（URL取込は折りたたまない製品側の見出しに変えたため、その1か所だけ異なる）`);
  // 同じCSVの検証・プレビュー（表の見出し・結果欄の書式）
  await reference.locator('#import-text').fill(skCsv); await reference.locator('#parse-import').click(); await reference.waitForSelector('#import-preview table');
  await pvBudget(); await page.locator('#import-text').fill(skCsv); await page.locator('#parse-import').click(); await page.waitForFunction(() => document.querySelector('#import-preview table') || document.querySelector('#modal-error').textContent !== ''); if (!(await page.locator('#import-preview table').count())) console.log('  プレビューが出ない: ' + (await modalError())); await settle(reference, page);
  const pv = p => p.evaluate(() => { const pick = el => { const c = getComputedStyle(el); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.backgroundColor, c.color, c.textAlign, c.borderBottomWidth, Math.round(el.getBoundingClientRect().width)]; }; return { heads: [...document.querySelectorAll('#import-preview th')].map(t => t.textContent).join(','), rows: [...document.querySelectorAll('#import-preview tbody tr')].map(t => { const c = [...t.children].map(x => x.textContent); if (c[2].startsWith('エラー')) c[1] = ''; return c.join('|'); }).join(';') /* 製品は検証できない行の値を返さない・表示しないため、エラー行の名前欄は比較しない */, style: ['#import-preview .table-wrap', '#import-preview table', '#import-preview th', '#import-preview td'].map((s, i) => { const x = pick(document.querySelector(s)); return i > 1 ? x.slice(0, -1) : x; }) /* 列の幅は、エラー行の名前欄の有無（製品は値を返さない）で変わるため、見出し・セルの幅は比較しない */, submitDisabled: document.querySelector('#modal-submit').disabled }; });
  const c = await pv(reference), d = await pv(page);
  c.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(d.style[i])) console.log('  差分 preview', width, i, JSON.stringify(x), JSON.stringify(d.style[i])); }); if (c.rows !== d.rows) console.log('  差分 rows', c.rows, d.rows);
  check(c.heads === '行,曲・進行名,結果' && c.heads === d.heads && c.rows === d.rows && JSON.stringify(c.style) === JSON.stringify(d.style) && c.submitDisabled && d.submitDisabled, `検証・プレビューの表(${width}px)の見出し・結果文言・書式が固定mockと一致し、エラー行があれば送信は無効`);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `インポートのモーダル(${width}px)で横はみ出しなし`);
  await reference.locator('#dialog-close').click(); await page.locator('#dialog-close').click(); await closed();
 }
 await page.setViewportSize({ width: 1280, height: 900 });
 check(ttPosts() === P0 && guard(E1) === baseGuard, 'プレビューだけではタイムテーブルを保存せず、DBも不変');

 // ================= 3. 貼付け・ファイル選択・プレビュー =================
 const V3 = pvPosts();
 await importOpen();
 check(await page.locator('#dialog-title').textContent() === '未登録データを追加インポート' && await page.locator('#modal-submit').textContent() === '下書きへ追加' && await page.locator('#modal-submit').isDisabled() && await page.locator('a.sample-csv').getAttribute('href') === '/sample-import.csv', 'モーダルの初期状態（見出し・送信は無効・サンプルCSVは既存の /sample-import.csv）');
 check((await context.request.get(base + '/sample-import.csv')).status() === 200, 'サンプルCSVのリンク先（既存資産）が取得できる');
 await preview(csvOk);
 check((await pvRows()).join(';') === '2|IMP新曲A|追加;3|IMP新曲B|追加;4|IMP進行|追加;5|曲アルファ|スキップ：既存・重複' && await submitOn() && (await page.locator('#import-summary').textContent()) === '追加 3件・スキップ 1件・エラー 0件', '貼付けたCSVのプレビュー（追加・既存重複のスキップ）と送信の有効化');
 check(pvPosts() === V3 + 1 && JSON.parse(pvBodies.at(-1)) && Object.keys(JSON.parse(pvBodies.at(-1))).join() === 'csv' && ttPosts() === P0 && guard(E1) === baseGuard, 'プレビューは csv だけを送り、タイムテーブルを保存せずDBも不変');
 await page.locator('#import-text').fill(csvOk + '\n');
 check(!(await submitOn()) && await page.locator('#import-preview table').count() === 0, '入力を変えるとプレビュー結果を無効化し、送信も無効');
 await preview(csvBad);
 const bad = await pvRows();
 check(bad.length === 4 && bad[0].includes('エラー：Duration') && bad[1].includes('エラー：KindはSong/Transition') && bad[2].includes('エラー：Parts') && bad[3].endsWith('|追加') && !(await submitOn()) && (await modalError()).includes('エラーを修正'), 'エラー行が1件でもあれば送信は無効（行ごとのエラー理由を表示）');
 await preview(csvAssignee);
 check((await pvRows()).join(';') === '2|IMP担当あり|スキップ：担当者情報あり;3|IMP新規|追加' && await submitOn(), '担当者列に値のある行はスキップ');
 await preview(csv('Song,曲アルファ,作者A,4:05,,Vo'));
 check(!(await submitOn()) && (await modalError()).includes('追加できる行がありません'), '追加が0件のときは送信が無効');
 // 二重クリックでもプレビューは1回
 const v1 = pvPosts(); await pvBudget(); await page.locator('#parse-import').dblclick(); await page.waitForFunction(() => !document.querySelector('#parse-import').disabled);
 check(pvPosts() === v1 + 1, '「検証・プレビュー」の二重クリックでもPOSTは1回');
 // ファイル選択（UTF-8）
 await page.locator('#import-file').setInputFiles({ name: 'a.csv', mimeType: 'text/csv', buffer: Buffer.from(csvOk, 'utf8') });
 await page.waitForFunction(() => document.querySelector('#import-text').value.includes('IMP新曲A'));
 check(await page.locator('#import-text').inputValue() === csvOk && !(await submitOn()), 'UTF-8のCSVファイルは貼付け欄へ読み込み、プレビュー前は送信が無効');
 await page.locator('#import-file').setInputFiles({ name: 'sjis.csv', mimeType: 'text/csv', buffer: Buffer.from([0x4b, 0x69, 0x6e, 0x64, 0x2c, 0x83, 0x65, 0x83, 0x58, 0x83, 0x67, 0x0a]) });
 await page.waitForFunction(() => document.querySelector('#modal-error').textContent !== '');
 check(await modalError() === 'CSV UTF-8 形式で保存し直してください' && !(await submitOn()), 'UTF-8でないファイルは「CSV UTF-8 形式で保存し直してください」');
 await page.locator('#import-file').setInputFiles({ name: 'big.csv', mimeType: 'text/csv', buffer: Buffer.alloc(1048577, 0x61) });
 await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('1MB以下'));
 check(!(await submitOn()) && await page.locator('#import-preview table').count() === 0, '1MiBを超えるファイルはエラー（サーバーへ送らない）');
 const big = 'Kind,Title,Duration\n' + 'Transition,' + 'あ'.repeat(400000) + ',1:00\n'; await page.locator('#import-text').fill(big); await page.locator('#parse-import').click();
 check((await modalError()).includes('1MB以下') && pvPosts() === v1 + 1, '貼付けでもUTF-8で1MiBを超えれば送らない');

 // ================= 4. 下書きへ追加（POSTなし・DB不変）→ 重複の見直し → 保存 =================
 await preview(csvOk); await page.locator('#modal-submit').click(); await closed();
 check((await imported()).join(',') === 'IMP新曲A,IMP新曲B,IMP進行' && ttPosts() === P0 && guard(E1) === baseGuard && (await dirtyText()).includes('タイムテーブルに未保存') && (await statusText()).includes('3件を下書きへ追加しました'), '「下書きへ追加」は下書きの末尾へ新規行を足すだけ（POSTなし・DB不変・未保存を表示）');
 const rowA = await page.locator('#timetable-section tr', { hasText: 'IMP新曲A' }).locator('.cell.empty').count();
 check(rowA === 2 && (await page.locator('#timetable-section tr', { hasText: 'IMP新曲A' }).locator('.artist-right').textContent()) === SENT, '取込んだ曲のパート（Vo・Gt）とアーティストを下書きに反映');
 await importOpen(); await preview(csvOk);
 check((await pvRows()).join(';') === '2|IMP新曲A|スキップ：既存・重複;3|IMP新曲B|スキップ：既存・重複;4|IMP進行|スキップ：既存・重複;5|曲アルファ|スキップ：既存・重複' && !(await submitOn()), '下書きにある行とも重複を見直す（再取込は全行スキップ・送信は無効）');
 await preview(csvAssignee); await page.locator('#modal-submit').click(); await closed();
 check((await imported()).join(',') === 'IMP新曲A,IMP新曲B,IMP進行,IMP新規', '2回目の取込（別のCSV）も下書きへ追加する');
 await rowRef('IMP進行').click(); await page.waitForSelector('#delete-modal-row'); await page.locator('#delete-modal-row').click(); await closed();
 check((await imported()).join(',') === 'IMP新曲A,IMP新曲B,IMP新規', '取込行は下書きから削除できる');
 await rowRef('IMP新規').click(); await page.waitForSelector('[name=Title]'); await fill({ Title: 'IMP新規改' }); await apply();
 const ev0 = evt(E1), au0 = count('Audits'), pS = ttPosts();
 await budget(); await page.locator('#commit-edit').dblclick(); await savedWait('タイムテーブルを保存しました');
 const body1 = lastBody(), newKeys = body1.rows.filter(r => r.key).map(r => r.key);
 check(ttPosts() === pS + 1 && body1.import && Object.keys(body1.import).join() === 'keys' && body1.import.keys.length === 3 && body1.import.keys.every(k => /^imp-[0-9a-f-]{36}$/.test(k) && newKeys.includes(k)) && newKeys.length === 3 && Object.keys(body1).sort().join() === 'deleted,expectedVersion,import,operationId,rows,settings', '保存本文に import.keys（取込行のkeyだけ・削除した行は含まない）を付けて1回だけ送る');
 const tps = tparts(E1), sgs = songs(E1), sg = t => sgs.find(x => x.Title === t), dn = Object.fromEntries(Object.entries(D1).map(([k, v]) => [v, k])), pf = t => sparts(E1).filter(p => p.SongId === sg(t).Id).map(p => dn[p.PartDefinitionId]).sort().join('/');
 check(tps.length === 7 && sgs.length === 5 && sg('IMP新曲A').PerformanceSeconds === 270 && sg('IMP新曲A').PrepSeconds === 30 && sg('IMP新曲B').PrepSeconds === null && sg('IMP新規改').PerformanceSeconds === 120 && sg('IMP新曲A').Artist === SENT && pf('IMP新曲A') === 'Gt/Vo' && pf('IMP新曲B') === 'Ba/Dr/Gt/Vo' && pf('IMP新規改') === 'Gt' && tps.every((r, i) => r.SortOrder === i), '取込行はTimeParts／Songs／SongPartsへ保存（準備は空欄＝既定継承・0:30は30秒）');
 check(!tps.some(r => r.Name === 'IMP進行') && ['進行オープニング', '曲アルファ', '曲ベータ', '休憩'].every(t => tps.some(r => (r.Kind === 'Song' ? sgs.find(x => x.Id === r.SongId).Title : r.Name) === t)), '削除した取込行は保存されず、既存の4行は残る');
 const imp = rows("SELECT Action, EntityId FROM Audits WHERE Action = 'TimePartsImported'");
 check(imp.length === 1 && imp[0].EntityId === E1 && auditActions().filter(a => a.Action === 'TimePartAdded').length >= 3 && count('Audits') > au0 && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At, Detail FROM Audits')).includes('IMP') && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At, Detail FROM Audits')).includes(SENT) && rows("SELECT Detail FROM Audits WHERE Detail LIKE '取込3件%'").length === 1, '監査は TimePartAdded と TimePartsImported を1行（曲名・keyなどの内容は書かない。Detailは「取込N件」を含む件数の要約だけ）');
 check(evt(E1).RowVersion === ev0.RowVersion && (await dirtyText()).includes('変更はありません') && (await imported()).length === 3 && (await statusText()).includes('タイムテーブルを保存しました'), '保存後は下書きなし（概要の版は不変）で、表示はサーバーの保存結果');
 await addTr({ Title: 'IMP通常', Duration: '1:00' }); await budget(); await page.locator('#commit-edit').click(); await savedWait('タイムテーブルを保存しました');
 check(!('import' in lastBody()) && Object.keys(lastBody()).sort().join() === 'deleted,expectedVersion,operationId,rows,settings', '保存後の通常の保存には import を付けない（取込済みの印は残らない）');

 // ---- 取込行を全部消すと import を送らない・キャンセルでkeysも消える ----
 const E5 = await mkEvent(NAME + 'E', '2031-06-02T19:00:00+09:00'), D5 = await defIds(E5);
 await ttApi(E5, (ed, b) => { b.rows = [tr('E5進行', 60)]; }); asAssigned(E5);
 await enterImport(E5); await importOpen(); await preview(csv('Song,IMP単独,,3:00,,Vo')); await page.locator('#modal-submit').click(); await closed();
 await rowRef('IMP単独').click(); await page.waitForSelector('#delete-modal-row'); await page.locator('#delete-modal-row').click(); await closed();
 await addTr({ Title: 'E5通常', Duration: '0:30' }); await budget(); await page.locator('#commit-edit').click(); await savedWait('タイムテーブルを保存しました');
 check(!('import' in lastBody()) && count('Audits') > 0 && rows("SELECT 1 FROM Audits WHERE Action = 'TimePartsImported' AND EntityId = ?", E5).length === 0 && tparts(E5).length === 2, '取込行を全部削除すれば keys が空になり import を送らない（TimePartsImported も記録しない）');
 await importOpen(); await preview(csv('Song,IMPキャンセル,,3:00,,Vo')); await page.locator('#modal-submit').click(); await closed();
 const gE5 = guard(E5); await page.locator('#cancel-edit').click(); await enterImport(E5);
 check((await imported()).length === 0 && guard(E5) === gE5 && (await dirtyText()).includes('変更はありません'), '編集のキャンセルで取込行（と keys）は破棄され、DBは不変');
 await page.locator('#cancel-edit').click();

 // ================= 5. 保存前の確認：非表示以外のフェーズ下書きでは送らない =================
 await enterImport(E1); await importOpen(); await preview(csv('Song,IMPフェーズ確認,,3:00,,Vo')); await page.locator('#modal-submit').click(); await closed();
 await page.locator('[data-event-tab=manage]').click(); await page.locator('input[name=active-phase-radio][value="id:' + viewId + '"]').click(); await page.locator('[data-event-tab=main]').click();
 const pB = ttPosts(), phB = phPosts(), gB = guardLoose(E1), wB = writes.length;
 await page.locator('#commit-edit').click(); await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('非表示フェーズで保存してください'));
 check(writes.length === wB && ttPosts() === pB && phPosts() === phB && guardLoose(E1) === gB && await page.locator('#edit-status').getAttribute('role') === 'alert' && (await statusText()).includes('インポートを含む編集は非表示フェーズで保存してください') && (await imported()).includes('IMPフェーズ確認') && await page.locator('#commit-edit').isEnabled(), '取込行を含み、フェーズ下書きが非表示以外なら、何も送らず理由を表示して下書きを保つ');
 await page.locator('#cancel-edit').click();

 // ================= 6. 資格の409（実サーバー）：phase／history =================
 const flipPhase = async id => { const ed = await (await context.request.get(base + '/api/ui/events/' + id + '/phases/editor')).json(); const view = ed.phases.find(p => p.kind === 'View'); ipStamps.push(Date.now()); return context.request.post(base + '/api/ui/events/' + id + '/phases', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: view.id, activePhaseKey: null, custom: [], deleted: [] } }); };
 const E2 = await mkEvent(NAME + 'P', '2031-06-03T19:00:00+09:00'); const D2 = await defIds(E2);
 await ttApi(E2, (ed, b) => { b.rows = [tr('E2進行', 60)]; }); asAssigned(E2);
 await enterImport(E2); await importOpen(); await preview(csv('Song,IMP資格,,3:00,,Vo')); await page.locator('#modal-submit').click(); await closed();
 const f2 = await flipPhase(E2); check(f2.status() === 200 && evt(E2).PhaseKind !== undefined, '（前提）別画面でフェーズを非表示以外へ切り替える（製品API）');
 const gP = guardLoose(E2), pP = ttPosts(); await budget(); await page.locator('#commit-edit').click(); await waitStatus('インポート');
 check(ttPosts() === pP + 1 && guardLoose(E2) === gP && (await statusText()).includes('非表示フェーズのときだけ') && (await statusText()).includes('下書きは保持しています') && (await imported()).includes('IMP資格') && await page.locator('#commit-edit').isEnabled(), '保存時のサーバー判定（409 importNotAllowed・phase）を理由つきで表示し、下書きを保つ（DB不変）');
 await importOpen(); await preview(csv('Song,IMP資格2,,3:00,,Vo'));
 check((await modalError()).includes('非表示フェーズのときだけ使えます') && !(await submitOn()) && await page.locator('#import-preview table').count() === 0 && await modalOpen(), 'プレビューでの409 importNotAllowed（phase）は理由を表示し、送信は無効');
 await closeModal(); await page.locator('#cancel-edit').click();
 const E3 = await mkEvent(NAME + 'H', '2031-06-04T19:00:00+09:00');
 await ttApi(E3, (ed, b) => { b.rows = [tr('E3進行', 60)]; }); asAssigned(E3);
 await enterImport(E3); await importOpen(); await preview(csv('Song,IMP履歴,,3:00,,Vo')); await page.locator('#modal-submit').click(); await closed();
 sql.prepare('UPDATE SessionEvents SET HasEverRegistrationPhase = 1 WHERE Id = ?').run(E3);
 const gH = guardLoose(E3), pH = ttPosts(); await budget(); await page.locator('#commit-edit').click(); await waitStatus('インポート');
 check(ttPosts() === pH + 1 && guardLoose(E3) === gH && (await statusText()).includes('受付に入った履歴があるため') && (await imported()).includes('IMP履歴') && await page.locator('#commit-edit').isEnabled(), '保存時の409 importNotAllowed（history）を理由つきで表示し、下書きを保つ（DB不変）');
 await rowRef('IMP履歴').click(); await page.waitForSelector('#delete-modal-row'); await page.locator('#delete-modal-row').click(); await closed(); await addTr({ Title: 'E3通常', Duration: '0:10' }); await budget(); await page.locator('#commit-edit').click(); await savedWait('タイムテーブルを保存しました');
 check(tparts(E3).some(r => r.Name === 'E3通常') && !('import' in lastBody()), '取込行を消せば、履歴があるイベントでも通常の保存はできる');
 await importOpen(); await preview(csv('Song,IMP履歴2,,3:00,,Vo'));
 check((await modalError()).includes('受付に入った履歴があるため') && !(await submitOn()), 'プレビューでの409 importNotAllowed（history）は理由を表示し、送信は無効');
 await closeModal(); await page.locator('#cancel-edit').click();

 // ================= 7. エラー注入（プレビュー） =================
 await enterImport(E1); await importOpen();
 const expectErr = async (label, handler, fragment, sample = csv('Song,IMP注入,,3:00,,Vo')) => {
  await page.locator('#import-text').fill(sample);
  await injectPreview(handler, async () => { await page.locator('#parse-import').click(); await page.waitForFunction(() => !document.querySelector('#parse-import').disabled && document.querySelector('#modal-error').textContent !== ''); });
  const t = await modalError();
  check(t.includes(fragment) && !t.includes('IMP注入') && !(await submitOn()) && await page.locator('#import-preview table').count() === 0 && await modalOpen() && !(await page.locator('#parse-import').isDisabled()), label);
 };
 for (const [code, fragment] of [['csv', '引用符'], ['header', 'ヘッダー行'], ['rows', '上限'], ['size', '1MB以下'], ['encoding', 'UTF-8形式で保存し直して'], ['body', 'CSVを受け付けられませんでした']]) await expectErr('プレビュー400（' + code + '）は専用の文言で、プレビューも送信も出さない', json(400, { error: 'x', code }), fragment);
 await expectErr('プレビュー403は権限の案内', json(403, { error: 'x' }), 'ログイン状態では使用できません');
 await expectErr('プレビュー404は権限なし・イベントなしの案内', json(404, { error: 'x' }), '権限がなくなりました');
 await expectErr('プレビュー409 progressStarted は当日進行開始の案内', json(409, { error: 'x', code: 'progressStarted' }), '当日進行が始まっている');
 await expectErr('プレビュー422は保存済みタイムテーブルの案内', json(422, { error: 'x' }), '保存済みのタイムテーブルを確認できない');
 await expectErr('プレビュー429は待つ案内', json(429, { error: 'x' }), 'しばらく待って');
 await expectErr('プレビュー500は通信・応答の不正として再試行を案内', json(500, { error: 'x' }), '取込の確認ができませんでした');
 await expectErr('通信失敗（応答なし）も再試行を案内', route => route.abort('failed'), '取込の確認ができませんでした');
 await expectErr('形式違いの200は成功にしない', json(200, { ok: true }), '取込の確認ができませんでした');
 await expectErr('パートIDが不明な200（形式違い）は成功にしない', json(200, { timetableVersion: 'a'.repeat(64), applicable: true, summary: { add: 1, skip: 0, error: 0 }, rows: [{ line: 2, kind: 'Song', title: 'X', status: 'add', add: { kind: 'Song', title: 'X', artist: '', performanceSeconds: 60, prepSeconds: null, parts: ['unknown'] } }] }), '取込の確認ができませんでした');

 // ---- 7b. 公開Spreadsheet URL取込（T42）。ブラウザーはGoogleへ接続せず、URLだけをサーバーへ送る。合成ホストは取得口が既定（無効）のため、実サーバーの応答は409 sheetUnavailable。成功・取得失敗は注入で確かめる。
 const SHEET = 'https://docs.google.com/spreadsheets/d/1AbCdEfGhIjKlMnOpQrStUvWxYz0123456789/edit#gid=0';
 const sheetBodies = []; page.on('request', r => { if (/import\/sheet-preview$/.test(r.url())) sheetBodies.push(r.postData()); });
 const injectSheet = async (handler, action) => {
  await page.route('**/api/ui/events/*/timetable/import/sheet-preview', handler); await action(); await page.unroute('**/api/ui/events/*/timetable/import/sheet-preview');
  ipStamps.pop(); const i = writes.lastIndexOf(writes.findLast(w => /import\/sheet-preview$/.test(w))); if (i >= 0) writes.splice(i, 1);
 };
 const sheetClick = async () => { await page.locator('#fetch-sheet').click(); await page.waitForFunction(() => !document.querySelector('#fetch-sheet').disabled && (document.querySelector('#modal-error').textContent !== '' || document.querySelector('#import-preview table'))); };
 check(await page.locator('#sheet-url').isVisible() && await page.locator('#fetch-sheet').isVisible(), 'URL取込の入力欄と取得ボタンが開ける');
 await page.locator('#sheet-url').fill('https://evil.example/spreadsheets/d/1AbCdEfGhIjKlMnOpQrStUvWxYz0123456789'); const sb0 = sheetBodies.length; await page.locator('#fetch-sheet').click();
 check((await modalError()).includes('共有URL') && sheetBodies.length === sb0 && !(await submitOn()), 'docs.google.com以外のURLはサーバーへも送らず案内する');
 await page.locator('#sheet-url').fill(SHEET); await page.locator('#fetch-sheet').click(); await page.waitForFunction(() => !document.querySelector('#fetch-sheet').disabled && document.querySelector('#modal-error').textContent.includes('有効になっていません'));
 check(sheetBodies.length === sb0 + 1 && sheetBodies.at(-1) === JSON.stringify({ url: SHEET }) && !(await submitOn()), '実サーバー：無効のとき409 sheetUnavailable を案内する（送るのはurlだけ）');
 for (const [reason, fragment] of [['notPublic', '閲覧可'], ['tooLarge', '1MB以下'], ['notCsv', 'CSVとして読み取れません'], ['unreachable', '接続できませんでした']])
  await injectSheet(json(502, { error: 'x', code: 'sheetFetch', reason }), async () => { await sheetClick(); check((await modalError()).includes(fragment) && !(await submitOn()) && await page.locator('#import-preview table').count() === 0, '取得失敗（' + reason + '）は専用の文言で、プレビューも送信も出さない'); });
 await injectSheet(json(400, { error: 'x', code: 'url' }), async () => { await sheetClick(); check((await modalError()).includes('共有URL'), 'サーバーの400 urlも案内する'); });
 await injectSheet(json(200, { ok: true }), async () => { await sheetClick(); check((await modalError()).includes('取込の確認ができませんでした') && !(await submitOn()), '形式違いの200は成功にしない'); });
 await pvBudget();
 await injectSheet(async route => { const r = await context.request.post(base + '/api/ui/events/' + E1 + '/timetable/import/preview', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: { csv: csv('Song,IMPシート曲,,3:00,,Vo', 'Transition,IMPシート進行,,1:00,,') } }); await route.fulfill({ status: r.status(), contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: await r.text() }); },
  async () => { await sheetClick(); check(await page.locator('#import-preview table').count() === 1 && (await page.locator('#import-preview').textContent()).includes('IMPシート曲') && await submitOn(), 'URL取込の成功はCSVと同じプレビューを出し、下書きへ追加できる'); });
 check(!urls.some(u => u.includes('docs.google.com') || u.includes('1AbCdEfGhIjKlMnOpQrStUvWxYz0123456789')) && !logs.some(l => l.includes('1AbCdEf')), 'ブラウザーはGoogleへ接続せず、URLはリクエストURL・consoleに出ない');
 await page.locator('#sheet-url').fill(SHEET + 'x'); check(!(await submitOn()) && await page.locator('#import-preview table').count() === 0, 'URLを変えるとプレビュー結果を無効化して送信を無効にする');
 await page.locator('#import-text').fill(csv('Song,IMP注入,,3:00,,Vo'));
 // 版が違う（他の操作で更新済み）
 await page.locator('#import-text').fill(csv('Song,IMP版違い,,3:00,,Vo'));
 await injectPreview(async route => { const r = await route.fetch(); const j = await r.json(); j.timetableVersion = '0'.repeat(64); await route.fulfill({ response: r, body: JSON.stringify(j) }); }, async () => { await page.locator('#parse-import').click(); await page.waitForFunction(() => !document.querySelector('#parse-import').disabled && document.querySelector('#modal-error').textContent !== ''); });
 check((await modalError()).includes('他の操作で更新されています') && !(await submitOn()) && await page.locator('#import-preview table').count() === 0, '編集中の版と違う（他の操作で更新済み）プレビューは採用せず、取り直しを案内');
 await closeModal();
 // ---- 7c. 取込が無効（運用者が有効にしていない）のとき、公開Spreadsheet URLの欄を隠す（QRQ17）。CSVの欄は使える。
 sheetOptionEnabled = false; await importOpen(); await page.waitForFunction(() => document.querySelector('#sheet-import')?.hidden === true);
 check(!(await page.locator('#sheet-url').isVisible()) && !(await page.locator('#fetch-sheet').isVisible()) && await page.locator('#import-text').isVisible() && await page.locator('#parse-import').isVisible(), '取込が無効のときは公開Spreadsheet URLの欄を隠し、CSVの欄は使える');
 await closeModal(); sheetOptionEnabled = true;
 // 401：再ログインを案内
 await importOpen(); await page.locator('#import-text').fill(csv('Song,IMP401,,3:00,,Vo'));
 await injectPreview(json(401, { error: 'x' }), async () => { await page.locator('#parse-import').click(); await page.waitForSelector('#login-form'); });
 check(await page.locator('.edit-bar,#timetable-section,.hero').count() === 0 && !(await page.content()).includes('IMP401'), '401は再ログインを案内し、下書き・入力値を残さない');
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');

 // ================= 8. エラー注入（保存）・結果不明の再送 =================
 await enterImport(E1); await importOpen(); await preview(csv('Song,IMP保存注入,,3:00,,Vo')); await page.locator('#modal-submit').click(); await closed();
 const saveInject = async (status, body, fragment, label) => {
  await page.route('**/api/ui/events/*/timetable', route => route.request().method() === 'POST' ? json(status, body)(route) : route.fallback());
  const g = guardLoose(E1); await page.locator('#commit-edit').click(); await waitStatus(fragment);
  await page.unroute('**/api/ui/events/*/timetable'); stamps.pop(); ipStamps.pop();
  check(guardLoose(E1) === g && (await statusText()).includes('下書きは保持しています') && (await imported()).includes('IMP保存注入') && await page.locator('#commit-edit').isEnabled() && !(await statusText()).includes('保存しました'), label);
 };
 await saveInject(400, { error: 'x', code: 'import' }, 'インポートした行の内容を確認', '保存400（import）は専用の文言で、下書きを保つ');
 await saveInject(400, { error: 'x', code: 'import-duplicate' }, '重複しています', '保存400（import-duplicate）は専用の文言で、下書きを保つ');
 await saveInject(409, { error: 'x', code: 'importNotAllowed', reason: 'history' }, '受付に入った履歴', '保存409（importNotAllowed・history）の理由');
 await saveInject(409, { error: 'x', code: 'importNotAllowed', reason: 'phase' }, '非表示フェーズのときだけ', '保存409（importNotAllowed・phase）の理由');
 await saveInject(409, { error: 'x', code: 'progressStarted' }, '当日進行が始まっている', '保存409（progressStarted）は当日進行開始の案内');
 let aborted = false;
 await page.route('**/api/ui/events/*/timetable', async route => { if (route.request().method() !== 'POST' || aborted) return route.fallback(); aborted = true; await route.fetch(); await route.abort('failed'); });
 await budget(2); const u0 = ttPosts(); await page.locator('#commit-edit').click(); await waitStatus('保存できたかどうかを確認できませんでした');
 check(await page.locator('#commit-edit').textContent() === '保存結果を確認する' && !(await statusText()).includes('タイムテーブルを保存しました') && songs(E1).filter(x => x.Title === 'IMP保存注入').length === 1, '結果不明は成功と断定せず、確認操作へ切り替える（サーバーでは保存済み）');
 await page.locator('#commit-edit').click(); await waitStatus('タイムテーブルを保存しました'); await page.unroute('**/api/ui/events/*/timetable');
 const two = bodies.slice(-2).map(b => JSON.parse(b));
 check(ttPosts() === u0 + 2 && two[0].operationId === two[1].operationId && bodies.slice(-2)[0] === bodies.slice(-2)[1] && two[1].import.keys.length === 1 && songs(E1).filter(x => x.Title === 'IMP保存注入').length === 1 && rows("SELECT 1 FROM Audits WHERE Action = 'TimePartsImported' AND EntityId = ?", E1).length === 2, '同じoperationId・同じ内容（import.keys含む）で再送して確認でき、二重には保存されない');
 await page.locator('#cancel-edit').click();

 // ================= 9. 300行の上限 =================
 const E7 = await mkEvent(NAME + 'M', '2031-06-05T19:00:00+09:00'); const D7 = await defIds(E7);
 await ttApi(E7, (ed, b) => { b.rows = Array.from({ length: 299 }, (_, i) => tr('M' + i, 0)); }); asAssigned(E7);
 await enterImport(E7); await importOpen(); await preview(csv('Song,IMP上限1,,3:00,,Vo', 'Song,IMP上限2,,3:00,,Vo'));
 check((await pvRows()).length === 2 && !(await submitOn()) && (await modalError()).includes('300件'), '取込後の合計が300行を超える取込は送信できない（applicable=false）');
 await preview(csv('Song,IMP上限1,,3:00,,Vo')); await page.locator('#modal-submit').click(); await closed();
 await importOpen(); await preview(csv('Song,IMP上限2,,3:00,,Vo'));
 check(!(await submitOn()) && (await modalError()).includes('300件') && (await imported()).length === 1, '下書きを含めて300行を超える追加も送信できない');
 await closeModal(); await page.locator('#cancel-edit').click();

 // ================= 10. 入力値の取り扱い・権限・demo =================
 const E6 = await mkEvent(NAME + 'L', '2031-06-06T19:00:00+09:00'); await ttApi(E6, (ed, b) => { b.rows = [tr('E6進行', 60)]; }); asAssigned(E6);
 await enterImport(E6); await importOpen();
 await preview(csv('Song,"<img src=x onerror=""window.__imExecuted=1"">",' + SENT + ',3:00,,Vo'));
 check((await pvRows())[0].includes('<img src=x') && await page.locator('#import-preview img').count() === 0, 'プレビューの表は曲名を文字として表示し、HTMLとして実行しない');
 await page.locator('#modal-submit').click(); await closed();
 check(await page.locator('#timetable-section img').count() === 0 && (await page.evaluate(() => window.__imExecuted === undefined)) && (await page.locator('#timetable-section .artist-right').allTextContents()).includes(SENT), '下書きの行も文字として表示し、HTMLとして実行しない');
 check(await page.evaluate(leak => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1') && !JSON.stringify({ ...sessionStorage }).includes(leak), SENT) && !urls.some(u => u.includes(SENT) || decodeURIComponent(u).includes(SENT)) && !logs.some(l => l.includes(SENT) || l.includes('IMP新曲') || l.includes('IMP注入')), '入力値をWeb Storage・URL・consoleへ出さない');
 await page.locator('#cancel-edit').click();
 check(!(await page.content()).includes(SENT) && await page.evaluate(leak => !JSON.stringify({ ...sessionStorage }).includes(leak) && Object.keys(localStorage).every(k => k === 'sem.passkey-hint'), SENT), 'キャンセル後はDOM・Web Storageに入力値を残さない');
 // 送信先は preview と既存の保存だけ
 const paths = [...pvPaths].filter(p => p.startsWith('timetable')).sort();
 check(paths.join(',') === 'timetable,timetable/import/preview,timetable/import/sheet-preview', 'インポート操作で使う書込み先は preview・sheet-preview（URL取込）と既存のタイムテーブル保存の3つだけ');
 check(pvBodies.every(b => { const j = JSON.parse(b); return Object.keys(j).join() === 'csv' && typeof j.csv === 'string'; }), 'プレビューの送信本文は csv だけ（利用者ID・イベントIDを含まない）');
 // 担当を外れた管理者・一般利用者には入口がなく、APIは404
 asNone(E1); await page.goto(base + '/#/events/' + E1); await page.reload(); await page.waitForFunction(() => document.querySelector('#app .hero, #app .panel h1'));
 const np = await apiPost('/api/ui/events/' + E1 + '/timetable/import/preview', { csv: csvOk }), g0 = guardLoose(E1);
 check(await page.locator('#edit-event,#import-open,.edit-bar').count() === 0 && np.status() === 404 && guardLoose(E1) === g0, '担当を外れた管理者・一般利用者にはインポートの入口がなく、APIは404（DB不変）');
 asAssigned(E1);
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/timetable/import/preview', { data: { csv: 'x' } })).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/timetable', { data: {} })).status()), 'demoにインポートのプレビュー・保存APIは存在しない');
 check(readLimits.length === 0 && errors.length === 0, 'この検査の読取429・例外は0（意図した注入の429を除く）');
 console.log('  （窓待ち合計 ' + Math.round(waited / 1000) + '秒・プレビュー ' + pvStamps.length + '・タイムテーブル保存要求 ' + stamps.length + '・書込み要求 ' + ipStamps.length + '）');
};

// 失敗時は呼び出し位置（スタック）を出す。入力値は合成データだけ。
module.exports = async args => { try { await run(args); } catch (e) { console.log(String(e.stack).split('\n').slice(0, 6).join('\n')); throw e; } };
