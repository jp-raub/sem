'use strict';
// 担当管理者によるタイムテーブル編集UI（WP12 PR③）の実ブラウザー検査。
// SEM_FOCUSED_EVENT_TIMETABLE=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET .../timetable/editor・POST .../timetable）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（全体管理者への昇格・担当管理者の追加・登録済みの枠の作成・別画面の保存の代わりのAPI保存）は、合成DBへ node:sqlite（読取と検査用の書込み）と製品の公開APIだけで行う（製品コードに検査専用の経路を足さない）。
// 確認できること／できないことは docs/ui/EVENT-TIMETABLE-CONNECTION.ja.md の「UI接続（WP12 PR③）」に記す。
const NAME = '合成タイムテーブルセンチネル';
const ME = 'synthetic-user';
const SECRET = 'SENT秘密曲名';

async function run({ page, context, reference, base, check, appearanceReady, database, readLimits, errors, demoBase }) {
 console.log('タイムテーブル編集UI: 担当管理者・全体管理者の編集・保存（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 // 固定mockとの色比較の前に、マウスを退避し、CSS transition／animation の完了を条件待ちする（固定時間のsleepに頼らない）。
 const settle = async (...ps) => { for (const p of ps) { await p.mouse.move(0, 0); await p.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' && a.playState !== 'pending')); } };
 const report = check; check = (value, label) => { if (process.env.SEM_EVENT_TIMETABLE_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };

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

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');

 // ================= 1. 編集モード：タイムテーブル編集の区画（担当管理者） =================
 const E1 = await mkEvent(NAME + 'A', '2031-06-01T19:00:00+09:00', '2031-06-01T18:30:00+09:00');
 const D1 = await defIds(E1);
 const seed = await ttApi(E1, (ed, b) => {
  b.settings = { ...ed.settings, plannedEndAt: null, defaultPrepSeconds: 120, roundStarts: true };
  b.rows = [tr('進行オープニング', 300), song('曲アルファ', 245, null, [D1.Vo, D1.Gt, D1.Ba, D1.Dr], { artist: '作者A' }), song('曲ベータ', 180, 0, [D1.Vo, D1.Gt]), tr('休憩', 600)];
 });
 check(seed.status === 200 && seed.body.rows.length === 4, '（前提）合成のタイムテーブル（進行・曲2・進行）を製品APIで作成');
 asAssigned(E1);
 const getsBefore = urls.length;
 await enter(E1);
 check(urls.slice(getsBefore).some(u => u.endsWith('/api/ui/events/' + E1 + '/timetable/editor')), '編集modeでタイムテーブルの編集用取得（GET .../timetable/editor）を使う');
 check(await page.locator('.event-layout > div > section').first().evaluate(s => s.querySelector('h2').textContent === 'タイムテーブル') && await page.locator('.manage-panel #phase-settings').count() === 1, 'フェーズ設定はイベント管理のタブへ、タイムテーブルの編集区画はタイムテーブルのタブに出る');
 check((await titles()).join(',') === '進行オープニング,曲アルファ,曲ベータ,休憩', '編集用取得の行（保存順）を描画する');

 await page.waitForFunction(() => !document.querySelector('#import-open').disabled);
 check(await page.locator('#timetable-section #import-open').isEnabled() && !(await page.locator('#timetable-section #import-open').getAttribute('title')).includes('未接続'), 'インポートはフェーズが非表示なら有効（WP21 PR③で接続。詳細は event-import-browser.cjs）');
 check(await page.locator('#timetable-section .opening-row').count() === 1 && await page.locator('#timetable-section .opening-row [data-row-edit],#timetable-section .opening-row [data-move]').count() === 0, '開場行は読取専用の先頭行（編集・並べ替えの入口がない）');
 check((await page.locator('#timetable-section thead th').allTextContents()).join(',') === '曲 / アーティスト,準備開始時刻,（演奏）開始時刻,所要時間,演奏終了時刻,Vo,Gt,Ba,Dr,編集', '表の見出し（固定mockの編集時の列）');
 check(await page.locator('#commit-edit').isDisabled() && (await dirtyText()).includes('変更はありません') && (await statusText()).includes('タイムテーブル') && (await statusText()).includes('ヘッダー画像は概要の編集画面で選ぶ・削除すると下書きになり'), '変更が無ければ「変更を保存」は無効（案内にタイムテーブルを含み、残りは未接続と明記）');
 check(await page.locator('#detail-scope,#timetable-scope').allTextContents().then(t => t.join('').includes('インポート') && t.join('').includes('未接続')), '未接続の範囲（インポート・登録／解除など）を画面に明記');
 const baseGuard = guard(E1), baseTimes = (await rowTimes()).join('|');

 // ================= 2. 下書き（保存しない） =================
 const P0 = ttPosts();
 await addSong({ Title: SECRET + 'ガンマ', Artist: 'SENTアーティスト', Duration: '3:07', Prep: '' }, { Ba: false, Dr: false });
 await addSong({ Title: SECRET + 'デルタ', Duration: '2:30', Prep: '0:00' }, { Gt: false, Ba: false, Dr: false });
 await addTr({ Title: SECRET + '進行', Duration: '1:30' });
 check((await titles()).join(',') === ['進行オープニング', '曲アルファ', '曲ベータ', '休憩', 'ガンマ', 'デルタ', '進行'].map((t, i) => i < 4 ? t : SECRET + t).join(','), '曲・進行行の追加は末尾へ下書きとして並ぶ');
 check((await dirtyText()).includes('タイムテーブルに未保存の変更があります') && await page.locator('#commit-edit').isEnabled() && ttPosts() === P0 && guard(E1) === baseGuard, '追加は下書きだけ（POSTなし・DB不変）で、編集barに未保存を表示');
 await rowRef('ガンマ').click(); await page.waitForSelector('#dialog-body [name=Title]');
 check(await page.locator('#dialog-body [name=Prep]').inputValue() === '' && await page.locator('#dialog-body [name=Prep]').getAttribute('placeholder') === '2:00' && await page.locator('#dialog-body [name=Duration]').inputValue() === '3:07' && await page.locator('#dialog-title').textContent() === 'タイムパート情報を編集', '準備「空欄」は既定を使う（placeholderに既定の準備時間）・曲長は m:ss');
 await page.keyboard.press('Escape'); await closed();
 await rowRef('デルタ').click(); await page.waitForSelector('#dialog-body [name=Prep]');
 check(await page.locator('#dialog-body [name=Prep]').inputValue() === '0:00' && await page.locator('#dialog-body .part-toggle input:checked').count() === 1, '準備 0:00 は「準備なし」として区別して保持（空欄とは別）');
 await page.keyboard.press('Escape'); await closed();
 // 編集：パートOFF・行のアイコン
 await rowRef('曲アルファ').click(); await page.waitForSelector('#dialog-body [name=RowIcon]');
 check(await page.locator('#dialog-body .part-toggle input:checked').count() === 4 && await page.locator('#dialog-body [name=Prep]').inputValue() === '' && await page.locator('#dialog-body #delete-modal-row').isEnabled(), '既存曲の編集モーダル：パートは4つON・準備は空欄（既定）・削除は有効');
 await part('Dr').click(); await fill({ RowIcon: '🎤' }); await apply();
 check(await page.locator('#timetable-section [data-row-edit]', { hasText: '曲アルファ' }).locator('.part-icon').textContent() === '🎤', '行ごとのアイコンを下書きへ反映');
 // 並べ替え：↑↓
 await rowTr('曲ベータ').locator('[data-move$=",-1"]').click();
 check((await titles()).slice(0, 3).join(',') === '進行オープニング,曲ベータ,曲アルファ', '↑で上へ移動する');
 await rowTr('進行オープニング').locator('[data-move$=",-1"]').isDisabled().then(v => check(v, '先頭の↑は無効'));
 // 並べ替え：ドラッグ（デルタをガンマの位置へ）
 await rowTr('デルタ').locator('.drag-handle').dragTo(rowTr('ガンマ'));
 check((await titles()).slice(-3).join(',') === [SECRET + 'デルタ', SECRET + 'ガンマ', SECRET + '進行'].join(','), 'ドラッグで並べ替える');
 // 削除（モーダル内）
 await rowRef('休憩').click(); await page.waitForSelector('#delete-modal-row'); await page.locator('#delete-modal-row').click(); await closed();
 check(!(await titles()).includes('休憩') && ttPosts() === P0 && guard(E1) === baseGuard, '削除は下書きで行を外す（POSTなし・DB不変）');
 const draftTimes = (await rowTimes()).join('|');

 // ---- 入力検査（クライアント。項目別の固定文言・入力値をエコーしない・下書きは増えない） ----
 const rowsBefore = (await titles()).length;
 const invalid = async (label, map, on, fragment, kind = 'song') => {
  await page.locator(kind === 'song' ? '#add-song' : '#add-transition').click(); await page.waitForSelector('#dialog-body [name=Title]');
  await fill({ Title: 'ok', Duration: '4:00', ...map }); if (on) for (const [n, v] of Object.entries(on)) { const box = part(n).locator('input'); if ((await box.isChecked()) !== v) await part(n).click(); }
  await page.locator('#modal-submit').click();
  const msg = await page.locator('#modal-error').textContent();
  const ok = msg.includes(fragment) && !msg.includes('SENT') && await page.locator('#dialog').evaluate(d => d.open) && (await titles()).length === rowsBefore;
  await page.keyboard.press('Escape'); await closed(); check(ok, label);
 };
 await invalid('曲名が空は項目別に拒否', { Title: '  ' }, null, '曲名・進行パート名は1〜200文字');
 await invalid('曲名に制御文字は拒否', { Title: 'a\tb' }, null, '曲名・進行パート名は1〜200文字');
 await invalid('曲名が201文字は拒否', { Title: 'あ'.repeat(201) }, null, '曲名・進行パート名は1〜200文字');
 await invalid('演奏時間0:00は拒否（曲は1秒以上）', { Duration: '0:00' }, null, '曲長は');
 await invalid('演奏時間の形式違い（1:60）は拒否', { Duration: '1:60' }, null, '曲長は');
 await invalid('準備時間の負・形式違いは拒否', { Prep: '-1:00' }, null, '準備時間は');
 await invalid('準備時間が24時間超は拒否', { Prep: '24:00:01' }, null, '準備時間は');
 await invalid('パートを1つもONにしない曲は拒否', {}, { Vo: false, Gt: false, Ba: false, Dr: false }, '演奏パートを1つ以上ONにしてください');
 await invalid('アーティストが201文字は拒否', { Artist: 'あ'.repeat(201) }, null, 'アーティストは200文字以内');
 await invalid('進行の所要時間の形式違いは拒否', { Duration: 'x' }, null, '所要時間は', 'transition');
 check(ttPosts() === P0 && guard(E1) === baseGuard, '不正入力ではPOSTせずDBも不変');

 // ---- 基本設定（終了予定・既定の準備・表示・繰り上げ・既定アイコン）は下書き ----
 await page.locator('#start-time').click(); await page.waitForSelector('#dialog-body [name=end]');
 check(await page.locator('#dialog-title').textContent() === 'タイムテーブル基本設定' && await page.locator('#dialog-body [name=prep]').inputValue() === '2:00' && await page.locator('#dialog-body [name=end]').inputValue() === '' && await page.locator('#dialog-body [name=RoundStarts]').isChecked() && await page.locator('#dialog-body [name=ClockFormat]').inputValue() === 'seconds', '基本設定モーダル：保存済みの値を表示（終了予定は空・既定準備2:00・繰り上げON・秒表示）');
 await fill({ end: '19:20:00', prep: '3:00', ClockFormat: 'minutes', DurationFormat: 'colon', RoundStarts: false, SongIcon: '💿' }); await apply();
 check(await page.locator('.timetable-summary').count() === 0 && await page.locator('.legend').count() === 0 && (await page.locator('#timetable-section tbody tr .time').first().textContent()).length > 0, '基本設定を下書きへ反映（時刻の表示形式。要約・凡例は表示しない）');
 check(await page.locator('#timetable-overrun').count() === 1 && (await page.locator('#timetable-overrun').textContent()).includes('超えています') && ttPosts() === P0 && guard(E1) === baseGuard, '終了予定を超えるとき警告を表示する（保存はまだしない・DB不変）');
 const preSaveTimes = (await rowTimes()).join('|');


 // ================= 3. 保存（タイムテーブルだけ）。超過は警告して確認を取る =================
 const ev0 = evt(E1), ph0 = JSON.stringify(phases(E1)), au0 = count('Audits'), P1 = ttPosts();
 onDialog = d => d.dismiss();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('保存を中止しました')); onDialog = d => d.accept();
 check(dialogs.length === 1 && dialogs[0].includes('終了予定を') && dialogs[0].includes('超過します') && ttPosts() === P1 && guard(E1) === baseGuard && await page.locator('#commit-edit').isEnabled(), '終了予定の超過は確認を取り、取り消せば送信せず下書きを保つ');
 await budget();
 await page.locator('#commit-edit').dblclick();
 await savedWait('タイムテーブルを保存しました');
 check(ttPosts() === P1 + 1 && ovPosts() === 0 && phPosts() === 0, '確認して保存すると送信は1回（二重クリックでも1回）で、概要・フェーズは送らない');
 const afterRows = tparts(E1), afterSongs = songs(E1), nameOf = tp => tp.Kind === 'Song' ? afterSongs.find(x => x.Id === tp.SongId).Title : tp.Name;
 check(afterRows.map(nameOf).join(',') === ['進行オープニング', '曲ベータ', '曲アルファ', SECRET + 'デルタ', SECRET + 'ガンマ', SECRET + '進行'].join(',') && afterRows.every((r, i) => r.SortOrder === i), 'TimePartsは保存後の並び順（SortOrder 0から連番）');
 const sg = t => afterSongs.find(x => x.Title === t);
 check(sg('曲ベータ').PrepSeconds === 0 && sg('曲アルファ').PrepSeconds === null && sg(SECRET + 'デルタ').PrepSeconds === 0 && sg(SECRET + 'ガンマ').PrepSeconds === null && sg(SECRET + 'ガンマ').PerformanceSeconds === 187 && sg(SECRET + 'ガンマ').Artist === 'SENTアーティスト' && sg(SECRET + 'デルタ').PerformanceSeconds === 150, '準備のnull（既定を使う）と0（準備なし）を区別して保存し、秒の入力値を保持');
 check(afterRows.find(r => r.SongId === sg('曲アルファ').Id).Icon === '🎤' && tparts(E1, true).find(r => r.Name === '休憩').DeletedAt !== null && songs(E1, true).length === afterSongs.length, '行のアイコンを保存し、削除は論理削除（行は残る）');
 const defName = Object.fromEntries(Object.entries(D1).map(([k, v]) => [v, k])), partsOf = t => sparts(E1).filter(p => p.SongId === sg(t).Id).map(p => defName[p.PartDefinitionId]).sort().join('/');
 check(partsOf('曲アルファ') === 'Ba/Gt/Vo' && partsOf(SECRET + 'ガンマ') === 'Gt/Vo' && partsOf(SECRET + 'デルタ') === 'Vo' && partsOf('曲ベータ') === 'Gt/Vo', '曲ごとのパートON/OFFを保存（OFFにした未登録の枠は外れる）');
 const evA = evt(E1);
 check(evA.PlannedEndAt === '2031-06-01T10:20:00.000Z' && evA.DefaultPrepSeconds === 180 && evA.ClockFormat === 'minutes' && evA.DurationFormat === 'colon' && evA.RoundStarts === 0 && evA.SongIcon === '💿', '基本設定（終了予定・既定準備・表示・繰り上げ・既定アイコン）を保存');
 check(evA.RowVersion === ev0.RowVersion && evA.Title === ev0.Title && evA.ScheduledDate === ev0.ScheduledDate && JSON.stringify(phases(E1)) === ph0, '概要の版（SessionEvent.RowVersion）・概要・フェーズは不変');
 const acts = auditActions();
 check(['TimetableSettingsUpdated', 'TimePartAdded', 'TimePartEdited', 'TimePartDeleted', 'SongPartsChanged'].every(a => acts.some(x => x.Action === a)) && count('Audits') > au0 && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At, Detail FROM Audits')).includes('SENT'), '監査の事実・要約（Detail）へ曲名・時間などの内容は書かない（操作前後の状態データだけに進行の名前・時間を残す）');
 check((await rowTimes()).join('|') === preSaveTimes && (await dirtyText()).includes('変更はありません'), '保存後の表示（サーバー計算済みの行）は、保存前の下書き表示（JS移植版）と一致');
 check((await statusText()).includes('タイムテーブルを保存しました') && !(await statusText()).includes('概要を保存しました'), '成功の表示は保存したタイムテーブルだけ');
 await page.reload(); await page.waitForSelector('.hero');
 check(await page.locator('.board tbody tr').count() === 7 && (await page.locator('.board').textContent()).includes(SECRET + 'ガンマ') && !(await page.locator('.board').textContent()).includes('休憩'), '再読込後も保存内容を保持（読取表示）');
 await page.locator('#edit-event').click(); await page.waitForSelector('#timetable-section #add-song');
 check((await titles()).join(',') === ['進行オープニング', '曲ベータ', '曲アルファ', SECRET + 'デルタ', SECRET + 'ガンマ', SECRET + '進行'].join(','), '再読込後の編集用取得も保存順');

 // ---- キャンセルで破棄 ----
 const postCancelGuard = guard(E1);
 await addSong({ Title: SECRET + '破棄', Duration: '1:00' }); await rowRef('曲ベータ').click(); await page.waitForSelector('#delete-modal-row'); await page.locator('#delete-modal-row').click(); await closed();
 check((await dirtyText()).includes('タイムテーブルに未保存') && (await titles()).length === 6, '（前提）追加と削除の下書きがある');
 await page.locator('#cancel-edit').click();
 check(await page.locator('.edit-bar,#timetable-section').count() === 0 && ttPosts() === P1 + 1 && guard(E1) === postCancelGuard, '編集barのキャンセルで下書きを破棄し、DBは不変（POSTなし）');
 await page.locator('#edit-event').click(); await page.waitForSelector('#timetable-section #add-song');
 check((await titles()).length === 6 && !(await titles()).some(t => t.includes('破棄')) && (await dirtyText()).includes('変更はありません'), '再び編集modeに入っても下書きは残らない');

 // ================= 4. JS移植版の連鎖計算がサーバー計算済みの行と一致する（保存済みの状態。繰り上げON/OFF・秒あり・日付跨ぎ） =================
 const E2 = await mkEvent(NAME + 'B', '2031-06-01T23:50:30+09:00', '2031-06-01T23:30:10+09:00'), D2 = await defIds(E2);
 const same = async () => page.evaluate(async id => {
  const dto = await (await fetch('/api/ui/events/' + id + '/timetable/editor', { cache: 'no-store', credentials: 'same-origin' })).json(), p = window.SemEventView.timetablePreview(dto);
  const a = dto.timetable.map(r => [r.id, r.kind, r.prepStart === null ? null : Date.parse(r.prepStart), Date.parse(r.start), Date.parse(r.end), r.lengthSeconds, r.prepSeconds]), b = p.rows.map(r => [r.id, r.kind, r.prepStart, r.start, r.end, r.lengthSeconds, r.prepSeconds]);
  const day = ms => new Date(ms + 9 * 3600000).toISOString().slice(0, 10), odd = dto.timetable.some(r => Date.parse(r.start) % 60000 !== 0 || Date.parse(r.end) % 60000 !== 0);
  return { same: JSON.stringify(a) === JSON.stringify(b), rows: a.length, end: Date.parse(dto.endsAt) === p.end, over: dto.overrunSeconds === p.overrunSeconds, overrun: dto.overrunSeconds, crossed: day(p.end) === '2031-06-02', odd };
 }, E2);
 const calcCase = async (label, settings, expectOver, expectOdd) => {
  const r = await ttApi(E2, (ed, b) => { b.settings = { ...ed.settings, ...settings }; if (!b.rows.length) b.rows = [song('跨ぎ曲1', 187, null, [D2.Vo]), song('跨ぎ曲2', 301, 45, [D2.Vo]), tr('進行', 1805), song('跨ぎ曲3', 3600, 0, [D2.Vo])]; });
  const x = await same();
  check(r.status === 200 && x.same && x.end && x.over && x.rows === 5 && x.crossed && (expectOver ? x.overrun > 0 : x.overrun === 0) && x.odd === expectOdd, label + '（JS移植版＝サーバー計算済みの行。開場行・日付跨ぎを含む）');
 };
 await calcCase('繰り上げON・既定準備90秒・終了予定を超過', { roundStarts: true, defaultPrepSeconds: 90, plannedEndAt: '2031-06-02T01:00:00+09:00' }, true, true);
 await calcCase('繰り上げOFF（秒をそのまま使用）・秒あり', { roundStarts: false, defaultPrepSeconds: 90, plannedEndAt: '2031-06-02T01:00:00+09:00' }, true, true);
 await calcCase('繰り上げON・終了予定なし（超過0）', { roundStarts: true, defaultPrepSeconds: 0, plannedEndAt: null }, false, true);
 check((await ttGet(E1)).rows.length === 6, '（前提）E1の保存済みでも編集用取得を計算し直せる');
 const sameE1 = await page.evaluate(async id => { const dto = await (await fetch('/api/ui/events/' + id + '/timetable/editor', { cache: 'no-store' })).json(), p = window.SemEventView.timetablePreview(dto); return JSON.stringify(dto.timetable.map(r => [Date.parse(r.start), Date.parse(r.end)])) === JSON.stringify(p.rows.map(r => [r.start, r.end])); }, E1);
 check(sameE1, '保存済みのE1（基本設定の変更後）もJS移植版とサーバー計算済みの行が一致');

 // ================= 5. サーバーの検証400（クライアントを迂回した要求）：項目別の固定文言・DB不変・下書きを保つ =================
 const tamper = async mutate => { await page.route('**/api/ui/events/*/timetable', route => { if (route.request().method() !== 'POST') return route.fallback(); const b = JSON.parse(route.request().postData()); mutate(b); return route.continue({ postData: JSON.stringify(b) }); }); };
 const untamper = () => page.unroute('**/api/ui/events/*/timetable');
 await enter(E1);
 await addSong({ Title: SECRET + '検証', Duration: '1:00' });
 const g400 = guard(E1);
 const bad = async (code, fragment, mutate) => {
  await budget(); const p = ttPosts(); await tamper(mutate);
  await page.locator('#commit-edit').click();
  await page.waitForFunction(f => document.querySelector('#edit-status').textContent.includes(f), fragment);
  const text = await statusText();
  check(ttPosts() === p + 1 && guard(E1) === g400 && text.includes('タイムテーブルは未保存です') && !text.includes('SENT') && (await dirtyText()).includes('タイムテーブルに未保存') && await page.locator('#commit-edit').isEnabled() && await page.locator('#edit-status').getAttribute('role') === 'alert', 'サーバーの400（' + code + '）を項目別に表示し、下書きを保ち、DBは不変');
  await untamper();
 };
 await bad('title', '曲名・進行パート名は1〜200文字', b => { b.rows.at(-1).title = ''; });
 await bad('prep', '準備時間は m:ss', b => { b.rows.at(-1).prepSeconds = -1; });
 await bad('parts', '演奏パートの指定を確認', b => { b.rows.at(-1).parts = []; });
 await bad('rows', 'タイムパートの一覧を確認', b => { for (let i = 0; i < 300; i++) b.rows.push({ key: 'x' + i, kind: 'Transition', title: 't', durationSeconds: 1 }); });
 await bad('settings', '基本設定の内容を確認', b => { b.settings.plannedEndAt = 'not-a-date'; });
 await page.locator('#cancel-edit').click();

 // 全体管理者は担当でなくても編集できる（E2は担当管理者を持たない）
 asGlobal(); await enter(E2);
 check(get('SELECT COUNT(*) AS c FROM EventAdmins WHERE EventId = ?', E2).c === 0 && (await titles()).length === 4, '全体管理者は担当でなくても編集用取得でタイムテーブルを編集できる');
 await addTr({ Title: SECRET + '全体管理者', Duration: '0:30' }); await budget(); await page.locator('#commit-edit').click(); await savedWait('タイムテーブルを保存しました');
 check(tparts(E2).some(r => r.Name === SECRET + '全体管理者') && get('SELECT COUNT(*) AS c FROM EventAdmins WHERE EventId = ?', E2).c === 0, '全体管理者の保存はできる（担当管理者は増えない）');
 await page.locator('#cancel-edit').click();

 // 300行を超える追加（クライアントでも拒否）
 const many = await ttApi(E2, (ed, b) => { b.rows = Array.from({ length: 300 }, (_, i) => tr('行' + i, 0)); b.deleted = ed.rows.map(r => r.id); });
 check(many.status === 200 && many.body.rows.length === 300, '（前提）300行のタイムテーブルを製品APIで作成');
 asAssigned(E2); await enter(E2);
 await page.locator('#add-transition').click(); await page.waitForSelector('#dialog-body [name=Title]'); await fill({ Title: SECRET + 'あふれ', Duration: '1:00' }); await page.locator('#modal-submit').click();
 check((await page.locator('#modal-error').textContent()).includes('合計300件まで') && (await titles()).length === 300 && await page.locator('#dialog').evaluate(d => d.open), '301行目の追加は項目別に拒否し、下書きは増えない');
 await page.keyboard.press('Escape'); await closed(); await page.locator('#cancel-edit').click();

 // ================= 6. 登録者がいる枠の保護（登録済みのパートはOFF不可・登録者がいる曲は削除不可） =================
 const alpha = songs(E1).find(x => x.Title === '曲アルファ'), voSlot = sparts(E1).find(p => p.SongId === alpha.Id && p.PartDefinitionId === D1.Vo);
 sql.prepare('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = ?').run(ME, phases(E1).find(p => p.Kind === 'View').Id, voSlot.Id);
 const rawEditor = await (await context.request.get(base + '/api/ui/events/' + E1 + '/timetable/editor')).text();
 check(!rawEditor.includes(ME) && !rawEditor.includes('合成管理者') && rawEditor.includes('"registered":true'), '編集用取得は登録済みの真偽だけを返し、登録者のID・名前を返さない');
 await enter(E1);
 check((await rowTr('曲アルファ').locator('.cell.occupied').allTextContents()).join() === '合成管理者' && await rowTr('曲アルファ').locator('.cell.occupied').getAttribute('aria-pressed') === 'false' && await rowTr('曲アルファ').locator('.cell.occupied[data-slot]').count() === 1, '登録済みの枠は編集モードでは解除の選択用（WP16 PR④。名前は詳細の公開表示と同じ。編集用取得は名前を返さない）');
 await rowRef('曲アルファ').click(); await page.waitForSelector('#delete-modal-row');
 check(await part('Vo').locator('input').isDisabled() && await part('Vo').locator('input').isChecked() && (await part('Vo').textContent()).includes('🔒') && await part('Gt').locator('input').isEnabled(), '登録済みのパートはOFFにできない（disabled・🔒）');
 check(await page.locator('#delete-modal-row').isEnabled() && (await page.locator('.row-delete-area').textContent()).includes('登録者がいる曲は、理由を入力して削除します'), '登録者がいる曲の削除ボタンは有効で、理由を入力して削除すると案内する（理由付き削除。PR 312）');
 await page.keyboard.press('Escape'); await closed();
 await addTr({ Title: SECRET + '保護検査', Duration: '0:30' });
 const gReg = guard(E1);
 const reject409 = async (code, fragment, mutate) => {
  await budget(); const p = ttPosts(); await tamper(mutate);
  await page.locator('#commit-edit').click();
  await page.waitForFunction(f => document.querySelector('#edit-status').textContent.includes(f), fragment);
  check(ttPosts() === p + 1 && guard(E1) === gReg && (await dirtyText()).includes('タイムテーブルに未保存') && await page.locator('#timetable-reload').isVisible() && !(await statusText()).includes('SENT'), 'クライアントを迂回した要求もサーバーが409（' + code + '）で拒否し、専用の説明を出して下書きを保つ（DB不変）');
  await untamper();
 };
 await reject409('registered-part', '登録者がいるパートはOFFにできません', b => { const r = b.rows.find(x => x.title === '曲アルファ'); r.parts = r.parts.filter(x => x !== D1.Vo); });
 await reject409('registered-song', '登録者がいる曲は、理由を付けないと削除できません', b => { const r = b.rows.find(x => x.title === '曲アルファ'); b.rows = b.rows.filter(x => x !== r); b.deleted.push(r.id); });
 const regPosts = ttPosts();
 await page.locator('#commit-edit').click(); await savedWait('タイムテーブルを保存しました');
 check(ttPosts() === regPosts + 1 && tparts(E1).some(r => r.Name === SECRET + '保護検査') && sparts(E1).some(p => p.Id === voSlot.Id && p.AssignedUserId === ME), '登録済みの枠を保ったまま、他の変更は保存できる（割当は不変）');
 await page.locator('#cancel-edit').click();

 // ================= 7. 別画面で版が進んだ場合：409・下書きを保つ・最新取得して重ねて再保存 =================
 await enter(E1);
 await addSong({ Title: SECRET + '競合', Duration: '2:00' });
 await rowRef('曲ベータ').click(); await page.waitForSelector('[name=Artist]'); await fill({ Artist: 'SENT重ね' }); await apply();
 const other = await ttApi(E1, (ed, b) => { b.rows.find(r => r.title === '曲アルファ').title = '他画面アルファ'; b.rows.find(r => r.title === '曲ベータ').title = '他画面ベータ'; });
 check(other.status === 200, '（前提）別画面の保存（製品API）で版を進める（同じ行のタイトルも別画面が変える）');
 const gConf = guard(E1), pc = ttPosts();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('他の操作で更新されています'));
 check(ttPosts() === pc + 1 && guard(E1) === gConf && !tparts(E1).some(r => (songs(E1).find(x => x.Id === r.SongId)?.Title || '') === SECRET + '競合') && (await dirtyText()).includes('タイムテーブルに未保存') && await page.locator('#timetable-reload').isVisible() && (await titles()).includes(SECRET + '競合'), '版が進んでいれば409：下書きは保たれ、他の更新を上書きしない（最新取得の入口を出す）');
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('他の操作で更新されています'));
 check(!songs(E1).some(x => x.Title === SECRET + '競合'), '同じ古い版での再保存も自動では上書きしない');
 await page.locator('#timetable-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 const merged = await titles();
 check(merged.includes('他画面アルファ') && merged.includes(SECRET + '競合') && !merged.includes('曲アルファ') && merged.includes('他画面ベータ') && !merged.includes('曲ベータ') && await page.locator('#timetable-reload').count() === 0 && (await dirtyText()).includes('タイムテーブルに未保存'), '最新を取得すると他画面の更新を表示し、下書き（追加・編集）だけを重ねる');
 await rowRef('他画面ベータ').click(); await page.waitForSelector('[name=Artist]');
 check(await page.locator('#dialog-body [name=Artist]').inputValue() === 'SENT重ね', '重ねた下書きの編集内容（アーティスト）を保持');
 await page.keyboard.press('Escape'); await closed();
 await budget(); await page.locator('#commit-edit').click(); await savedWait('タイムテーブルを保存しました');
 check(songs(E1).some(x => x.Title === SECRET + '競合') && songs(E1).some(x => x.Title === '他画面アルファ') && songs(E1).find(x => x.Title === '他画面ベータ')?.Artist === 'SENT重ね', '確認して保存し直すと成功（他画面の更新と下書きの両方が残る。同じ行でも、自分が変えていない項目は他画面の値のまま）');
 await page.locator('#cancel-edit').click();

 // 7b. ほかの人が行を削除していた場合：削除を優先し、反映しなかった編集の行の名前を知らせる（入力が黙って消えない）。
 await enter(E1);
 await rowRef('他画面ベータ').click(); await page.waitForSelector('[name=Artist]'); await fill({ Artist: 'SENT削除済み' }); await apply();
 const gone = await ttApi(E1, (ed, b) => { const r = b.rows.find(x => x.title === '他画面ベータ'); b.rows = b.rows.filter(x => x !== r); b.deleted = [r.id]; });
 check(gone.status === 200, '（前提）別画面が、自分の下書きで編集中の行を削除する');
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('他の操作で更新されています'));
 await page.locator('#timetable-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 check((await page.locator('#edit-status').textContent()).includes('ほかの人が削除した行への編集は反映していません：「他画面ベータ」') && !(await titles()).includes('他画面ベータ') && await page.locator('#edit-status').getAttribute('role') === 'alert', '削除された行への編集は反映せず、どの行かを知らせる');
 await page.locator('#cancel-edit').click();

 // ================= 8. 概要・フェーズ・タイムテーブルの3つを同時に変更して保存：順序・二重クリック・途中失敗の明示 =================
 const ovOpen = async () => { await page.locator('#overview').click(); await page.waitForSelector('.overview-layout'); };
 const ovSet = async map => { await ovOpen(); if (await page.locator('#dialog-body [name=Location]').inputValue() === '') await page.locator('#dialog-body [name=Location]').fill('合成会場'); for (const [name, value] of Object.entries(map)) await page.locator('#dialog-body [name=' + name + ']').fill(value); await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 const phNew = async (name, picks = '1') => { await page.locator('[data-event-tab=manage]').click(); await page.locator('#new-phase').click(); await page.waitForSelector('#dialog-body [name=Name]'); await page.locator('#dialog-body [name=Name]').fill(name); await page.locator('#dialog-body [name=MaxPicks]').fill(picks); await page.locator('#modal-submit').click(); await closed(); await page.locator('[data-event-tab=main]').click(); };
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); };
 const seqOf = from => writes.slice(from).filter(w => /\/(overview|phases|timetable)$/.test(w)).map(w => w.replace(/^POST \/api\/ui\/events\/[^/]+\//, ''));
 await enter(E1);
 await ovSet({ Title: SECRET + '概要併用' }); await phNew(SECRET + 'フェーズ併用'); await addTr({ Title: SECRET + '進行併用', Duration: '0:20' });
 check((await dirtyText()).includes('概要・フェーズ・タイムテーブルに未保存の変更があります') && (await statusText()).includes('概要→フェーズ→タイムテーブル'), '3つの未保存を表示し、保存の順序を案内');
 const w0 = writes.length, o0 = ovPosts(), ph0n = phPosts(), t0 = ttPosts(), ev3 = evt(E1);
 await budget(3);
 await page.locator('#commit-edit').dblclick();
 await waitStatus('概要を保存しました', 'フェーズを保存しました', 'タイムテーブルを保存しました');
 check(ovPosts() === o0 + 1 && phPosts() === ph0n + 1 && ttPosts() === t0 + 1 && seqOf(w0).join(',') === 'overview,phases,timetable', '二重クリックでも概要・フェーズ・タイムテーブルは各1回で、この順に別の要求で送る');
 check(evt(E1).Title === SECRET + '概要併用' && evt(E1).RowVersion === ev3.RowVersion + 1 && phases(E1).some(p => p.Name === SECRET + 'フェーズ併用' && p.DeletedAt === null) && tparts(E1).some(r => r.Name === SECRET + '進行併用'), '3つとも保存され、概要の版だけが進む（タイムテーブルは概要の版を動かさない）');

 // 例外規則：開始を終了予定（保存済み）より後ろへ動かし、終了予定も遅らせるとき、タイムテーブルを先に送る
 const E5 = await mkEvent(NAME + 'E', '2031-06-10T19:00:00+09:00'), D5 = await defIds(E5);
 await ttApi(E5, (ed, b) => { b.settings = { ...ed.settings, plannedEndAt: '2031-06-10T21:00:00+09:00' }; b.rows = [song('例外曲', 180, 60, [D5.Vo])]; });
 asAssigned(E5); await enter(E5);
 await ovSet({ ScheduledDate: '2031/06/11 19:00' });
 await page.locator('#start-time').click(); await page.waitForSelector('#dialog-body [name=end]'); await fill({ end: '21:00:00' }); await apply();
 const w1 = writes.length, evE0 = evt(E5);
 await budget(2); await page.locator('#commit-edit').click();
 await waitStatus('概要を保存しました', 'タイムテーブルを保存しました');
 check(seqOf(w1).join(',') === 'timetable,overview' && evt(E5).ScheduledDate === '2031-06-11T10:00:00.000Z' && evt(E5).PlannedEndAt === '2031-06-11T12:00:00.000Z' && evt(E5).RowVersion === evE0.RowVersion + 1, '開始と終了予定を同時に遅らせるときはタイムテーブルを先に送り、どちらも保存される（概要が先だと400になる組み合わせ）');
 // 通常の順序：開始が終了予定の範囲内なら概要が先
 await ovSet({ ScheduledDate: '2031/06/11 20:00' }); await addTr({ Title: '通常順序', Duration: '0:10' });
 const w2 = writes.length; await budget(2); await page.locator('#commit-edit').click();
 await waitStatus('概要を保存しました', 'タイムテーブルを保存しました');
 check(seqOf(w2).join(',') === 'overview,timetable', '開始が終了予定の範囲内なら概要→タイムテーブルの順');
 // 終了予定が開始日時より前になる組み合わせは送らない
 await ovSet({ ScheduledDate: '2031/06/11 22:00' }); await addTr({ Title: '送らない', Duration: '0:10' });
 const w3 = writes.length, gE = guardLoose(E5);
 await page.locator('#commit-edit').click();
 await waitStatus('終了予定が開始日時より前');
 check(writes.length === w3 && guardLoose(E5) === gE && await page.locator('#commit-edit').isEnabled(), '終了予定が開始日時より前になる下書きは送信せず、理由を表示して下書きを保つ');
 await page.locator('#cancel-edit').click();

 // 途中失敗：フェーズが失敗（429）すると、概要は保存済み・フェーズとタイムテーブルは未保存と明示する（成功を装わない）
 await enter(E1);
 await ovSet({ Title: SECRET + '概要併用2' }); await phNew(SECRET + 'フェーズ失敗'); await addTr({ Title: SECRET + '進行失敗', Duration: '0:20' });
 const w4 = writes.length, o4 = ovPosts(), g4 = guardLoose(E1);
 await page.route('**/api/ui/events/*/phases', route => route.request().method() === 'POST' ? route.fulfill({ status: 429, contentType: 'application/json', body: JSON.stringify({ error: 'x' }) }) : route.fallback());
 await budget(2); await page.locator('#commit-edit').click();
 await waitStatus('概要は保存済みです');
 const t4 = await statusText(), ttBefore = tparts(E1).length;
 check(t4.includes('概要は保存済みです。') && t4.includes('フェーズは未保存です。') && t4.includes('タイムテーブルは送信していません（未保存です）') && ovPosts() === o4 + 1 && seqOf(w4).join(',') === 'overview,phases' && evt(E1).Title === SECRET + '概要併用2' && !tparts(E1).some(r => r.Name === SECRET + '進行失敗'), '途中で止まったら、どれが保存済みでどれが未保存かを明示し、後続は送らない');
 check((await dirtyText()).includes('フェーズとタイムテーブルに未保存') && !(await dirtyText()).includes('概要') && await page.locator('#commit-edit').isEnabled() && await page.locator('#edit-status').getAttribute('role') === 'alert' && ttBefore === tparts(E1).length, '下書きは未保存側（フェーズ・タイムテーブル）だけ残る');
 await page.unroute('**/api/ui/events/*/phases'); forget(/\/phases$/); ipStamps.pop(); // 注入した429はサーバーへ届かない
 const w5 = writes.length; await budget(2); await page.locator('#commit-edit').click();
 await waitStatus('フェーズを保存しました', 'タイムテーブルを保存しました');
 check(seqOf(w5).join(',') === 'phases,timetable' && !(await statusText()).includes('概要を保存しました') && tparts(E1).some(r => r.Name === SECRET + '進行失敗'), '直してもう一度保存すると、未保存だった側だけを送る（保存済みの概要は再送しない）');
 await page.locator('#cancel-edit').click();

 // ================= 9. 結果不明（応答だけ喪失）：成功と断定せず、同じoperationId・同じ内容で再送して確認。保存は1回分 =================
 await enter(E1);
 await addTr({ Title: SECRET + '結果不明', Duration: '0:15' });
 let aborted = false;
 await page.route('**/api/ui/events/*/timetable', async route => { if (route.request().method() !== 'POST' || aborted) return route.fallback(); aborted = true; await route.fetch(); await route.abort('failed'); });
 await budget(2); const u0 = ttPosts(); await page.locator('#commit-edit').click();
 await waitStatus('保存できたかどうかを確認できませんでした');
 const auditsA = auditActions().filter(a => a.Action === 'TimePartAdded').length;
 check(await page.locator('#commit-edit').textContent() === '保存結果を確認する' && !(await statusText()).includes('タイムテーブルを保存しました') && (await dirtyText()).includes('タイムテーブルに未保存') && tparts(E1).filter(r => r.Name === SECRET + '結果不明').length === 1, '結果不明は成功と断定せず、下書きを保ち確認操作へ切り替える（サーバーでは保存済み）');
 await page.locator('#commit-edit').click(); await waitStatus('タイムテーブルを保存しました');
 const opIds = bodies.slice(-2).map(b => JSON.parse(b).operationId);
 check(ttPosts() === u0 + 2 && opIds[0] === opIds[1] && bodies.slice(-2)[0] === bodies.slice(-2)[1] && tparts(E1).filter(r => r.Name === SECRET + '結果不明').length === 1 && auditActions().filter(a => a.Action === 'TimePartAdded').length === auditsA, '同じoperationId・同じ内容で再送して確認でき、二重には保存されない（行・監査は1回分）');
 await page.unroute('**/api/ui/events/*/timetable');

 // 送信中は操作を無効化し、送信中に閉じても中断しない
 await addTr({ Title: SECRET + '送信中', Duration: '0:10' });
 let release; const held = new Promise(r => { release = r; });
 await page.route('**/api/ui/events/*/timetable', async route => { if (route.request().method() !== 'POST') return route.fallback(); await held; return route.continue(); });
 await budget(); await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#dirty-label').textContent.includes('保存しています'));
 check(await page.locator('#cancel-edit,#overview,#add-song,#add-transition,#start-time,#timetable-section [data-move]').evaluateAll(es => es.length > 5 && es.every(e => e.disabled)) && await page.locator('#commit-edit').isDisabled() && await page.locator('#phase-settings button,#phase-settings input').evaluateAll(es => es.every(e => e.disabled)), '送信中はタイムテーブル・概要・フェーズの操作・キャンセル・保存を無効にする');
 await page.locator('#timetable-section [data-row-edit]').first().click({ force: true }).catch(() => {});
 check(await page.locator('#dialog').evaluate(d => !d.open), '送信中は行の編集モーダルも開かない');
 release(); await waitStatus('タイムテーブルを保存しました');
 check(tparts(E1).some(r => r.Name === SECRET + '送信中'), '送信は中断されず保存される');
 await page.unroute('**/api/ui/events/*/timetable');

 // ================= 10. 401：再ログインを案内し、下書き・私有表示を残さない =================
 await addTr({ Title: SECRET + '失効', Duration: '0:10' });
 await page.route('**/api/ui/events/*/timetable', route => route.request().method() === 'POST' ? route.fulfill({ status: 401, contentType: 'application/json', body: JSON.stringify({ error: 'x' }) }) : route.fallback());
 const g401 = guardLoose(E1); await page.locator('#commit-edit').click(); await page.waitForSelector('#login-form'); stamps.pop(); ipStamps.pop(); // 注入した401はサーバーへ届かないので流量に数えない
 check(await page.locator('.edit-bar,#timetable-section,.hero').count() === 0 && !(await page.content()).includes(SECRET) && guardLoose(E1) === g401, '401は再ログインを案内し、下書き・私有表示を残さない（DB不変）');
 await page.unroute('**/api/ui/events/*/timetable'); forget(/\/timetable$/);
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');

 // ================= 11. 権限：担当でも全体管理者でもなければ編集入口が無く、APIは存在しない対象と同じ404 =================
 sql.prepare('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?').run(E1, ME); sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 await page.goto(base + '/#/events/' + E1); await page.reload(); await page.waitForFunction(() => document.querySelector('#app .hero, #app .panel h1'));
  await budget(2); const gPerm = guardLoose(E1), nA = await context.request.get(base + '/api/ui/events/' + E1 + '/timetable/editor'), nB = await context.request.get(base + '/api/ui/events/no-such-event/timetable/editor');
 const nC = await apiPost('/api/ui/events/' + E1 + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: '0'.repeat(64), settings: {}, rows: [], deleted: [] }), nD = await apiPost('/api/ui/events/no-such-event/timetable', { title: 1 });
 if (process.env.SEM_EVENT_TIMETABLE_VERBOSE === '1') console.log('  診断', await page.locator('#edit-event,.edit-bar,#timetable-section,#overview').count(), [nA, nB, nC, nD].map(r => r.status()), guardLoose(E1) === gPerm);
 check(await page.locator('#edit-event,.edit-bar,#timetable-section,#overview').count() === 0 && [nA, nB, nC, nD].every(r => r.status() === 404) && await nA.text() === await nB.text() && await nC.text() === await nD.text() && guardLoose(E1) === gPerm, '担当を外れた管理者・一般利用者に編集入口がなく、APIは不明な対象と同じ404（検査結果も返さず、何も書かない）');
 await page.goto(base + '/#/events/' + E5); await page.reload(); await page.waitForSelector('#edit-event');
 check(await page.locator('#edit-event').count() === 1, '別イベントの担当管理者は、担当するイベントにだけ入口がある');


 // ================= 11b. 状態別の表示（403・404・422・429・通信失敗・不正な成功応答は区別する）。下書きは保ち、DBは不変 =================
 await enter(E5); await addTr({ Title: SECRET + '状態別', Duration: '0:05' });
 const gStatus = guardLoose(E5);
 const statuses = [[403, 'このログイン状態では使用できません', false], [404, '権限がなくなりました', false], [422, '保存済みのタイムテーブルを確認できないため保存できません', false], [429, '操作が多すぎます', false], [503, '保存できたかどうかを確認できませんでした', true], [200, '保存できたかどうかを確認できませんでした', true]];
 for (const [code, fragment, unknown] of statuses) {
  await page.route('**/api/ui/events/*/timetable', route => route.request().method() === 'POST' ? route.fulfill({ status: code, contentType: 'application/json', body: code === 200 ? '{"x":1}' : JSON.stringify({ error: 'x' }) }) : route.fallback());
  await page.locator('#commit-edit').click(); await waitStatus(fragment);
  stamps.pop(); ipStamps.pop(); // 注入した応答はサーバーへ届かない
  const text = await statusText();
  check(text.includes('タイムテーブルは未保存です') && text.includes('下書きは保持しています') && !text.includes('タイムテーブルを保存しました') && (await dirtyText()).includes('タイムテーブルに未保存') && guardLoose(E5) === gStatus && (await page.locator('#commit-edit').textContent() === '保存結果を確認する') === unknown && await page.locator('#commit-edit').isEnabled(), (code === 200 ? '不正な成功応答' : code) + 'は他の失敗と区別して表示し、下書きを保つ（DB不変）' + (unknown ? '。結果不明は確認操作へ' : ''));
  await page.unroute('**/api/ui/events/*/timetable');
  if (unknown) { await page.locator('#timetable-section [data-move$=",1"]:not(:disabled)').first().click(); } // 下書きを変えると新しい操作として扱う（確認ボタンは通常の保存へ戻る）
 }
 forget(/\/timetable$/);
 check(await page.locator('#commit-edit').textContent() === '変更を保存', '下書きを変えると新しい操作として扱い、確認ボタンは通常の保存へ戻る');
 await page.locator('#cancel-edit').click();

 // ================= 12. 入力値の取り扱い：文字として表示・URL／console／Web Storageへ出さない・送信本文は固定項目だけ =================
 const LEAK = 'SENT漏えい確認';
 await enter(E5);
 await addSong({ Title: '<img src=x onerror="window.__ttExecuted=1">' + LEAK, Artist: '<b>SENT太字</b>', Duration: '1:00' });
 check(await page.locator('#timetable-section img,#timetable-section b').count() === 0 && (await page.evaluate(() => window.__ttExecuted === undefined)) && (await titles()).some(t => t.includes('<img src=x') && t.includes(LEAK)) && (await page.locator('#timetable-section .artist-right').allTextContents()).includes('<b>SENT太字</b>'), '曲名・アーティストは文字として表示し、HTMLとして実行しない');
 check(await page.evaluate(leak => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1') && !JSON.stringify({ ...sessionStorage }).includes(leak), LEAK) && !urls.some(u => u.includes(LEAK) || decodeURIComponent(u).includes(LEAK)) && !logs.some(l => l.includes(LEAK) || l.includes(SECRET)), '下書き・入力値をWeb Storage・URL・consoleへ出さない');
 await addTr({ Title: '比較用の進行', Duration: '1:00' });
 // 画面の見た目の骨格（下書きに曲を足した状態で、固定mockの編集時の区画と比較する）
 const ttStyle = p => p.evaluate(() => {
  const sec = [...document.querySelectorAll('.event-layout > div > section')].find(s => s.querySelector('h2')?.textContent === 'タイムテーブル');
  const pick = el => { if (!el) return null; const c = getComputedStyle(el); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, c.borderTopWidth, c.cursor]; };
  const q = s => sec.querySelector(s), box = el => Math.round(el.getBoundingClientRect().width), song = sec.querySelector('tbody tr:has(.artist-right)');
  return { index: [...sec.parentElement.children].indexOf(sec), shape: [...sec.children].filter(c => c.id !== 'timetable-scope' && c.id !== 'auto-refresh-bar').map(c => c.tagName + '.' + c.className).join('|'), toolbar: [...q('.toolbar .actions').children].map(c => c.id + ':' + c.textContent + ':' + c.disabled).join(','),
   heads: [...sec.querySelectorAll('thead th')].map(t => t.textContent).filter((t, i, a) => i < 5 || i === a.length - 1).join(','), cells: [...song.children].slice(0, 5).map(td => td.tagName + '.' + td.className + '[' + [...td.children].map(c => c.tagName + '.' + c.className).join('+') + ']').join('/'), last: [...song.lastElementChild.querySelectorAll('button')].map(b => b.textContent + ':' + b.disabled).join(','),
   style: [sec, q('h2'), q('.toolbar'), q('.toolbar .actions'), q('#add-song'), q('#add-transition'), q('#import-open'), q('#start-time'), q('h2'), q('p.mobile-hint'), q('.table-wrap'), q('table.board'), q('thead th'), song, song.querySelector('.drag-handle'), song.querySelector('.row-title-edit'), song.querySelector('.part-icon'), song.querySelector('.artist-right'), song.querySelector('td.time'), song.querySelector('td.duration'), song.querySelector('.cell.empty'), song.querySelector('[data-move]'), song.lastElementChild.querySelector('.actions'), q('h2'), q('.manual-order')].map(pick).map((x, i) => i === 20 && x ? x.slice(0, -1) : x), widths: [sec, q('.table-wrap')].map(box) }; // 空き枠のカーソルは、固定mockは登録操作が有効（pointer）・製品は登録が未接続で無効（not-allowed）のため比較しない
 });
 const ttModal = p => p.evaluate(() => {
  const pick = s => { const el = document.querySelector(s); if (!el) return null; const c = getComputedStyle(el), r = el.getBoundingClientRect(); return [c.fontFamily, c.fontSize, c.padding, s === '#dialog' ? '' : c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, Math.round(r.width)]; }; // 高さ・ダイアログの余白は、パートの数・説明文が異なる（製品は登録の解除が未接続である旨を書く）ため比較しない
  const label = n => 'label:has([name=' + n + '])';
  return { title: document.querySelector('#dialog-title').textContent, submit: document.querySelector('#modal-submit').textContent, captions: [...document.querySelectorAll('#dialog-body > label:not([hidden]) .compact-caption')].map(c => c.firstChild.textContent + ':' + c.lastElementChild.textContent).join(','), legend: document.querySelector('#dialog-body legend')?.textContent ?? null,
   style: ['#dialog', '#dialog-title', '#dialog-body ' + label('Title'), '#dialog-body ' + label('Title') + ' input', '#dialog-body ' + label('Title') + ' .compact-caption', '#dialog-body ' + label('Title') + ' .help-button', '#dialog-body ' + label('Duration') + ' input', '#dialog-body ' + label('Prep') + ' input', '#dialog-body .prep-inheritance-note', '#dialog-body fieldset', '#dialog-body legend', '#dialog-body .part-toggles', '#dialog-body .part-toggle', '#dialog-body .part-toggle span', '#dialog-body > p.tiny.muted', '.dialog-footer', '#cancel', '#modal-submit'].map(pick) };
 });
 await reference.evaluate(() => { localStorage.clear(); sessionStorage.clear(); }); await reference.reload(); await reference.waitForSelector('#login-form');
 await reference.evaluate(() => { const e = db.events.find(x => x.Id === 'e1'); e.active = 'hidden'; e.HasEverInteractive = false; e.ImportHistoryKnown = true; save(); current = 'u3'; location.hash = '#/events/e1'; render(); }); // 非表示フェーズ・履歴なし（取込の入口が有効。製品もフェーズが非表示なら有効）
 await reference.waitForSelector('#edit-table'); await reference.locator('#edit-table').click(); await reference.waitForSelector('#add-song');
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450);
  await settle(reference, page);
  await reference.addStyleTag({ content: 'p.timetable-summary,.legend{display:none!important}' }); // 製品側はタイムテーブルの要約と凡例を非表示にした（2026-12-29の修正事項に無いため）。mockの同じ要素も隠して比べる
  const a = await ttStyle(reference), b = await ttStyle(page);
  a.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.style[i])) console.log('  差分', width, i, JSON.stringify(x), JSON.stringify(b.style[i])); }); for (const k of ['index', 'shape', 'toolbar', 'heads', 'cells', 'last']) if (a[k] !== b[k]) console.log('  差分', width, k, a[k], b[k]); if (a.widths.join() !== b.widths.join()) console.log('  差分', width, a.widths, b.widths);
  check(a.style.every(Boolean) && b.style.every(Boolean) && JSON.stringify(a.style) === JSON.stringify(b.style) && a.index === b.index + 1 /* mockはフェーズ設定が先頭。製品はイベント管理のタブへ移した */ && a.shape.replace('|P.tiny muted timetable-summary', '').replace('|DIV.legend', '') === b.shape /* 製品は要約と凡例を削除した */ && a.toolbar.replace(/:false/g, '').replace(/:true/g, '!') === b.toolbar.replace(/:false/g, '').replace(/:true/g, '!') && a.heads === b.heads && a.cells === b.cells && a.widths.join() === b.widths.join(), `タイムテーブル編集区画(${width}px)の骨格・字体・配色・寸法が固定mockと一致`);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `タイムテーブル編集区画(${width}px)で横はみ出しなし`);
  await reference.locator('#add-song').click(); await reference.waitForSelector('#dialog-body [name=Title]');
  await page.locator('#add-song').click(); await page.waitForSelector('#dialog-body [name=Title]'); await page.waitForTimeout(450);
  await settle(reference, page);
  const c = await ttModal(reference), d = await ttModal(page);
  c.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(d.style[i])) console.log('  差分', width, 'modal', i, JSON.stringify(x), JSON.stringify(d.style[i])); }); for (const k of ['title', 'submit', 'captions', 'legend']) if (c[k] !== d[k]) console.log('  差分', width, k, c[k], d[k]);
  check(c.style.every(Boolean) && JSON.stringify(c.style) === JSON.stringify(d.style) && c.title === d.title && c.submit === d.submit && c.captions === d.captions && c.legend === d.legend, `曲パート追加モーダル(${width}px)の項目・字体・配色・寸法が固定mockと一致`);
  await reference.locator('#dialog-close').click(); await page.locator('#dialog-close').click(); await closed();
  if (width === 1440) {
   await reference.locator('#start-time').click(); await reference.waitForSelector('#dialog-body [name=prep]'); await page.locator('#start-time').click(); await page.waitForSelector('#dialog-body [name=prep]'); await page.waitForTimeout(450); await settle(reference, page);
   const st = p => p.evaluate(() => ({ title: document.querySelector('#dialog-title').textContent, captions: [...document.querySelectorAll('#dialog-body > label .compact-caption')].map(c => c.firstChild.textContent + ':' + c.lastElementChild.textContent).join(','), h3: document.querySelector('#dialog-body h3')?.textContent, style: ['#dialog-body > label:nth-of-type(1)', '#dialog-body [name=end]', '#dialog-body [name=prep]', '#dialog-body h3', '#dialog-body [name=ClockFormat]', '#dialog-body label.inline', '#dialog-body [name=RoundStarts]', '#dialog-body [name=SongIcon]', '#modal-submit'].map(s => { const el = document.querySelector(s), c = getComputedStyle(el), r = el.getBoundingClientRect(); return [c.fontFamily, c.fontSize, c.padding, c.margin, c.borderRadius, c.backgroundColor, c.display, Math.round(r.width), Math.round(r.height)]; }) }));
   const e1 = await st(reference), e2 = await st(page);
   e1.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(e2.style[i])) console.log('  差分 settings', i, JSON.stringify(x), JSON.stringify(e2.style[i])); }); if (e1.captions !== e2.captions) console.log('  差分 settings', e1.captions, e2.captions);
   check(JSON.stringify(e1) === JSON.stringify(e2), 'タイムテーブル基本設定モーダル(1440px)の項目・字体・配色・寸法が固定mockと一致');
   await reference.locator('#dialog-close').click(); await page.locator('#dialog-close').click(); await closed();
  }
 }
 await page.setViewportSize({ width: 1280, height: 900 });
 await page.locator('#cancel-edit').click(); await reference.locator('#cancel-edit').click();
 check(!(await page.content()).includes(LEAK) && await page.evaluate(leak => !JSON.stringify({ ...sessionStorage }).includes(leak) && Object.keys(localStorage).every(k => k === 'sem.passkey-hint'), LEAK), 'キャンセル後はDOM・Web Storageに入力値を残さない');
 check(bodies.length > 10 && bodies.every(b => { const j = JSON.parse(b); return Object.keys(j).sort().join(',') === 'deleted,expectedVersion,operationId,rows,settings' && !b.includes(ME) && !b.includes('eventId') && /^[0-9a-f]{64}$/.test(j.expectedVersion); }), '送信本文は固定項目（版・操作番号・設定・行・削除）だけで、利用者ID・イベントIDを含まない');
 check([404, 405].includes((await context.request.get(demoBase + '/api/ui/events/managed/timetable/editor')).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/timetable', { data: {} })).status()), 'demoにタイムテーブルの編集用取得・保存APIは存在しない');
 check(readLimits.length === 0 && errors.length === 0, 'この検査の読取429・例外は0（意図した注入の429を除く）');
 console.log('  （窓待ち合計 ' + Math.round(waited / 1000) + '秒・タイムテーブル保存要求 ' + stamps.length + '・書込み要求 ' + ipStamps.length + '）');
};

// 失敗時は呼び出し位置（スタック）を出す。入力値は合成データだけ。
module.exports = async args => { try { await run(args); } catch (e) { console.log(String(e.stack).split('\n').slice(0, 6).join('\n')); throw e; } };
