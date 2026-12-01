'use strict';
// 全体管理者によるイベント作成（WP09 PR①）の実ブラウザー検査。
// SEM_FOCUSED_EVENT_ADMIN=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（/api/ui/event-creation/editor・POST /api/ui/events と同じ実装）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（全体管理者への昇格・プリセット版の更新）は、合成DBへ node:sqlite で直接行う（製品コード・合成認証ホストには検査専用の経路を足さない）。
// 確認できること／できないことは docs/ui/EVENT-CREATE-CONNECTION.ja.md に記す。
const NAME = '合成作成センチネル';
const ME = 'synthetic-user';
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

module.exports = async function ({ page, context, reference, base, check, appearanceReady, database, readLimits, errors, demoBase }) {
 console.log('イベント作成UI: 全体管理者の作成入口・モーダル・保存結果（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const report = check; check = (value, label) => { if (process.env.SEM_EVENT_ADMIN_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };

 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const count = table => get(`SELECT COUNT(*) AS c FROM "${table}"`).c;
 const eventsByTitle = title => rows('SELECT * FROM SessionEvents WHERE Title = ?', title);

 // ---- 記録（書込み・URL・console・CSRFトークン・送信本文） ----
 const writes = [], urls = [], logs = [], bodies = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  urls.push(r.url());
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) writes.push(r.method() + ' ' + u.pathname);
  if (r.method() === 'POST' && u.pathname === '/api/ui/events') bodies.push(r.postData());
 });
 page.on('console', m => logs.push(m.text()));
 const posts = () => writes.filter(w => w === 'POST /api/ui/events').length;
 const csrf = async () => (await (await context.request.get(base + '/api/auth/csrf')).json()).token;
 const apiPost = async body => context.request.post(base + '/api/ui/events', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body });
 const snapshot = () => JSON.stringify(['SessionEvents', 'Phases', 'EventPartDefinitions', 'Audits', 'EventAdmins'].map(count));
 const fillBasics = async (title, date = '2030/05/06 19:00', opens = '') => {
  await page.locator('#dialog-body input[name=title]').fill(title);
  await page.locator('#dialog-body input[name=date]').fill(date);
  await page.locator('#dialog-body input[name=OpensAt]').fill(opens);
 };
 const partNames = () => page.locator('#creation-parts label').evaluateAll(ls => ls.map(l => l.querySelector('.compact-caption').firstChild.textContent + ':' + l.querySelector('.field-help').dataset.extraText));
 const openCreate = async () => { await page.locator('#new-event').click(); await page.waitForSelector('#dialog-body input[name=title]'); };
 const home = async () => { await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); };
 const hashId = () => page.evaluate(() => location.hash.replace('#/events/', ''));
 const waitEventHash = () => page.waitForFunction(() => /^#\/events\/[0-9a-f-]{36}$/.test(location.hash));

 await home();

 // ---- 1. 全体管理者でなければ作成入口がない（一般・担当管理者）。APIも拒否する ----
 check(await page.locator('#new-event').count() === 0, '全体管理者でない利用者へ作成入口を出さない（担当管理者の合成利用者）');
 check(get('SELECT COUNT(*) AS c FROM EventAdmins WHERE UserId = ?', ME).c >= 1, '（前提）この利用者は担当管理者である');
 const before403 = snapshot();
 check((await context.request.get(base + '/api/ui/event-creation/editor')).status() === 403, '担当管理者の編集用読取は403');
 const forbidden = await apiPost({ operationId: crypto.randomUUID(), title: NAME, scheduledDate: '2030-05-06T19:00:00+09:00', opensAt: null, location: '', presetVersion: 0, presetIds: [], addedParts: [] });
 check(forbidden.status() === 403 && snapshot() === before403, '担当管理者の作成は403で何も書かない');

 // ---- 2. 全体管理者へ昇格（合成DBを直接更新）すると入口が有効になる ----
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 await page.reload(); await page.waitForSelector('#new-event');
 check(await page.locator('#new-event').isEnabled() && await page.locator('#new-event').getAttribute('disabled') === null, '全体管理者には作成入口が有効');
 check(await page.locator('#event-scope').textContent().then(t => t.includes('イベント作成を接続済み') || t.includes('全体管理者のイベント作成を接続済み')), '案内文は作成の接続済みを示し、その他の保存は未接続と明示');
 const editorBefore = urls.filter(u => u.endsWith('/api/ui/event-creation/editor')).length;
 await openCreate();
 check(urls.filter(u => u.endsWith('/api/ui/event-creation/editor')).length === editorBefore + 1, '開く直前に編集用読取を取得');
 check(await page.locator('#dialog-title').textContent() === '新規セッションイベント' && await page.locator('#modal-submit').textContent() === '作成する', '固定mockの作成モーダルの見出し・ボタン');
 check((await partNames()).join(',') === 'Vo:Sing,Cho:Sing,Gt:Play,Ba:Play,Dr:Play,Key:Play' && await page.locator('#creation-parts input:checked').count() === 6, 'プリセット6件を既定でON表示');
 check(await page.locator('#dialog-body input[name=date]').getAttribute('placeholder') === 'yyyy/MM/dd HH:mm' && await page.locator('#dialog-body input[name=location]').count() === 0, '日時入力は固定mockと同じ形式・場所の入力欄は固定mockどおり無い（開始日時・開場日時・イベント名・パート）');
 await page.locator('#dialog-body label', { hasText: 'イベント名' }).locator('.help-button').focus();
 await page.waitForSelector('#overview-field-help');
 check((await page.locator('#overview-field-help').textContent()).includes('イベント一覧とイベントページに表示する名前'), '入力説明を固定の外部日本語JSONから表示');
 await page.keyboard.press('Tab'); await page.locator('#dialog-body input[name=title]').focus();

 // ---- 3. クライアント側の検査（送信しない・入力値を出さない） ----
 const p0 = posts(), s0 = snapshot();
 await fillBasics(NAME, '2030/13/40 25:00');
 await page.locator('#modal-submit').click();
 check((await page.locator('#modal-error').textContent()).includes('開始日時は yyyy/MM/dd HH:mm') && posts() === p0, '存在しない日時は項目別の文言で拒否し送信しない');
 await page.locator('#dialog-body input[name=date]').fill('1999/12/31 23:00'); await page.locator('#modal-submit').click();
 check((await page.locator('#modal-error').textContent()).includes('2000〜2100年') && posts() === p0, '範囲外の年は拒否し送信しない');
 await page.locator('#dialog-body input[name=date]').fill('2030/05/06 19:00'); await page.locator('#dialog-body input[name=OpensAt]').fill('2030/05/06 19:01');
 await page.locator('#modal-submit').click();
 check((await page.locator('#modal-error').textContent()).includes('開場日時は、開始日時以前') && posts() === p0, '開始より後の開場日時は拒否し送信しない');
 await page.locator('#dialog-body input[name=OpensAt]').fill(''); await page.locator('#dialog-body input[name=title]').fill('   ');
 await page.locator('#modal-submit').click();
 check((await page.locator('#modal-error').textContent()).includes('イベント名は1〜200文字') && posts() === p0, '空白だけの題名は拒否し送信しない');
 await page.locator('#dialog-body input[name=title]').fill(NAME);
 await page.locator('#creation-part-name').fill('a|b'); await page.locator('#creation-part-add').click();
 check((await page.locator('#modal-error').textContent()).includes('パート名は1〜40文字') && await page.locator('#creation-parts label').count() === 6, '禁止文字のパート名は追加しない');
 await page.locator('#creation-part-name').fill('vo'); await page.locator('#creation-part-add').click();
 check((await page.locator('#modal-error').textContent()).includes('同じ名前のパート') && await page.locator('#creation-parts label').count() === 6, '重複名（大文字小文字違い）は追加しない');
 check(!(await page.locator('#modal-error').textContent()).includes(NAME) && snapshot() === s0 && posts() === p0, 'エラー文に入力値を含めず、DBは不変');

 // ---- 4. サーバー側の400（クライアント検査をすり抜けた不正入力）も項目別に表示し、DBは不変 ----
 await page.locator('#creation-part-name').fill('');
 await page.route('**/api/ui/events', async route => {
  if (route.request().method() !== 'POST') return route.fallback();
  const body = JSON.parse(route.request().postData()); body.title = '';
  await route.continue({ postData: JSON.stringify(body) });
 });
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('イベント名は1〜200文字'));
 check(posts() === p0 + 1 && snapshot() === s0, 'サーバーの400（title）を項目別に表示しDBは不変');
 check(await page.locator('#modal-submit').isEnabled() && await page.locator('#dialog-body input[name=title]').isEnabled(), '400の後は入力を修正して再送できる');
 await page.unroute('**/api/ui/events');

 // ---- 5. パート追加・OFF → 二重クリックでも1件だけ作る → 詳細へ移動 ----
 await page.locator('#dialog-body input[name=OpensAt]').fill('2030/05/06 18:30');
 await page.locator('#creation-part-name').fill('Sax'); await page.locator('#creation-part-category').selectOption('Play'); await page.locator('#creation-part-add').click();
 check((await partNames()).at(-1) === 'Sax:Play' && await page.locator('#creation-parts label').count() === 7 && await page.locator('#creation-parts input:checked').count() === 7, '追加パートがON状態で並ぶ');
 await page.locator('#creation-parts label', { hasText: 'Dr' }).locator('input').uncheck();
 const p1 = posts();
 await page.locator('#modal-submit').dblclick();
 await waitEventHash();
 const createdId = await hashId();
 check(UUID.test(createdId) && posts() === p1 + 1, '二重クリックでも送信は1回・サーバー生成のIDの詳細へ移動');
 const created = eventsByTitle(NAME);
 check(created.length === 1 && created[0].Id === createdId, 'DBへ1件だけ作成され、URLのIDと一致');
 const e = created[0];
 check(e.Location === '' && e.ScheduledDate === '2030-05-06T10:00:00.000Z' && e.OpensAt === '2030-05-06T09:30:00.000Z' && e.PhaseKind === 'Hidden' && e.ManualPhaseOverride === 0 && e.ImportHistoryKnown === 1 && e.RowVersion === 1, '保存値（開始・開場日時はAsia/TokyoからUTC・場所は空・初期は非表示・版1）');
 const phases = rows('SELECT Kind, IsActive FROM Phases WHERE EventId = ? ORDER BY SortOrder', createdId);
 check(JSON.stringify(phases) === JSON.stringify([{ Kind: 'Hidden', IsActive: 1 }, { Kind: 'View', IsActive: 0 }]), 'フェーズは非表示（有効）と閲覧だけ');
 const defs = rows('SELECT Name, Category, SourcePresetId FROM EventPartDefinitions WHERE EventId = ? ORDER BY SortOrder', createdId).map(d => d.Name + ':' + d.Category + ':' + (d.SourcePresetId ?? '-'));
 check(defs.join(',') === 'Vo:Sing:preset-vo,Cho:Sing:preset-cho,Gt:Play:preset-gt,Ba:Play:preset-ba,Key:Play:preset-key,Sax:Play:-', 'OFFのパートは作らず、追加パートを加える');
 const audit = rows('SELECT * FROM Audits WHERE EntityId = ?', createdId);
 check(audit.length === 1 && audit[0].Action === 'EventCreated' && audit[0].ActorId === ME && !JSON.stringify(audit).includes(NAME), '監査は作成の事実だけ（題名を書かない）');
 check(get('SELECT COUNT(*) AS c FROM EventAdmins WHERE EventId = ?', createdId).c === 0 && get('SELECT COUNT(*) AS c FROM EventThemePreferences WHERE EventId = ?', createdId).c === 0 && get('SELECT COUNT(*) AS c FROM EventHeaderImages WHERE EventId = ?', createdId).c === 0, '担当管理者・テーマ・画像は作らない');
 await page.waitForSelector('.hero h1');
 check(await page.locator('.hero h1').textContent().then(t => t.includes(NAME)) && await page.locator('#dialog').evaluate(d => !d.open), '作成したイベントの詳細へ移動しモーダルは閉じている');
 await page.locator('.breadcrumb a').click(); await page.waitForSelector('#signed-in-person');
 const row = page.locator('tbody tr', { hasText: NAME });
 check(await row.count() === 1 && (await row.textContent()).includes('2030/05/06 19:00') && (await row.locator('.badge').textContent()) === '非公開', '一覧へ戻ると再取得され、作成したイベントが非公開で現れる');

 // ---- 6. 結果不明：応答だけ失われても、同じoperationIdで再送して確認する（二重に作らない） ----
 await openCreate(); await fillBasics(NAME + '-不明');
 let first = true;
 await page.route('**/api/ui/events', async route => {
  if (route.request().method() !== 'POST') return route.fallback();
  if (first) { first = false; await route.fetch(); await route.abort('failed'); return; } // サーバーは作成済みだが応答がクライアントへ届かない
  await route.continue();
 });
 const p2 = posts();
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('通信に失敗しました'));
 check(eventsByTitle(NAME + '-不明').length === 1, '（前提）応答が届かなくてもサーバーでは作成済み');
 check(await page.locator('#modal-submit').textContent() === '結果を確認する' && await page.locator('#dialog-body input[name=title]').isDisabled() && !(await page.locator('#modal-error').textContent()).includes('作成しました'), '結果不明は成功と断定せず、入力を固定して確認操作へ切り替える');
 await page.locator('#modal-submit').click();
 await waitEventHash();
 const retryId = await hashId();
 const sent = bodies.slice(-2).map(b => JSON.parse(b));
 check(posts() === p2 + 2 && sent[0].operationId === sent[1].operationId && JSON.stringify(sent[0]) === JSON.stringify(sent[1]), '再送は同じoperationId・同じ内容');
 check(eventsByTitle(NAME + '-不明').length === 1 && eventsByTitle(NAME + '-不明')[0].Id === retryId, '再送の確認は元のイベントを返し、二重に作らない');
 await page.unroute('**/api/ui/events');

 // ---- 7. プリセットが更新されていた（409）：成功と断定せず開き直しを案内。DBは不変 ----
 await home(); await openCreate(); await fillBasics(NAME + '-版');
 sql.exec('UPDATE PartPresetStates SET RowVersion = RowVersion + 1');
 const s7 = snapshot(), p3 = posts();
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => document.querySelector('#modal-error').textContent.includes('プリセットが更新されました'));
 check(posts() === p3 + 1 && snapshot() === s7 && await page.locator('#modal-submit').isDisabled(), '409（プリセット更新）は開き直しを案内し、再送できず、DBは不変');
 await page.locator('#cancel').click();
 await openCreate(); await fillBasics(NAME + '-版');
 await page.locator('#modal-submit').click(); await waitEventHash();
 check(eventsByTitle(NAME + '-版').length === 1, '開き直して最新の版で作成できる');

 // ---- 8. 送信中は閉じられない（Escape）・完了後に移動する ----
 await home(); await openCreate(); await fillBasics(NAME + '-送信中');
 let held;
 await page.route('**/api/ui/events', route => { if (route.request().method() !== 'POST') return route.fallback(); held = route; });
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') === 'true');
 await page.keyboard.press('Escape');
 check(await page.locator('#dialog').evaluate(d => d.open) && await page.locator('#modal-submit').isDisabled() && await page.locator('#cancel').isDisabled(), '送信中はEscape・キャンセルでも閉じられず、送信ボタンは無効');
 for (let n = 0; !held && n < 100; n++) await page.waitForTimeout(50); // 要求がrouteへ届くまで待つ
 await held.continue(); await waitEventHash();
 check(eventsByTitle(NAME + '-送信中').length === 1, '完了後に作成結果へ移動');
 await page.unroute('**/api/ui/events');

 // ---- 9. 4幅のうち2幅で固定mockの作成モーダルと骨格・採用スタイルが一致 ----
 await home(); await openCreate();
 await reference.evaluate(() => { db.users = [{ Id: 'synthetic-user', DisplayName: '合成管理者', Email: 'synthetic@example.invalid', IsAdmin: true, Profile: {} }]; current = 'synthetic-user'; db.events = []; location.hash = '#/'; render(); });
 await reference.waitForSelector('#new-event'); await reference.locator('#new-event').click(); await reference.waitForSelector('#creation-parts');
 const modalStyle = p => p.evaluate(() => {
  const pick = s => { const el = document.querySelector(s); if (!el) return null; const c = getComputedStyle(el), r = el.getBoundingClientRect(); return [c.fontFamily, c.fontSize, c.padding, c.borderRadius, c.backgroundColor, c.color, c.display, Math.round(r.width), Math.round(r.height)]; };
  return ['#dialog', '#dialog-title', '#dialog-body > label:nth-of-type(1)', '#dialog-body > label:nth-of-type(1) input', '#dialog-body > label:nth-of-type(1) .compact-caption', '#dialog-body > label:nth-of-type(1) .help-button', '#dialog-body fieldset', '#dialog-body legend', '#creation-parts', '#creation-parts label', '#creation-parts label .compact-caption', '#creation-parts label input', '#creation-part-name', '#creation-part-category', '#creation-part-add', '#modal-submit', '#cancel'].map(pick);
 });
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450); // hover・focusの色遷移が終わってから測る
  { const a = await modalStyle(reference), b = await modalStyle(page); a.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b[i])) console.log('  差分', width, i, JSON.stringify(x), JSON.stringify(b[i])); }); }
  check(JSON.stringify(await modalStyle(reference)) === JSON.stringify(await modalStyle(page)) && (await modalStyle(page)).every(Boolean), `作成モーダル(${width}px)の寸法・字体・配色・骨格が固定mockと一致`);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `作成モーダル(${width}px)で横はみ出しなし`);
 }
 check(await reference.locator('#dialog-body').evaluate(b => b.querySelectorAll('label').length) === await page.locator('#dialog-body').evaluate(b => b.querySelectorAll('label').length), '入力項目・パート行の数がmockと同じ');
 await page.locator('#dialog-close').click();
 await reference.locator('#dialog-close').click();
 await page.setViewportSize({ width: 1280, height: 900 });

 // ---- 10. demoには製品APIも製品UIも存在しない ----
 check([404, 405].includes((await context.request.get(demoBase + '/api/ui/event-creation/editor')).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events', { data: {} })).status()), 'demoに作成API・編集用読取は存在しない');
 check(await reference.locator('script[src*="event-view"],script[src*="authentication"]').count() === 0, 'demoは製品UI（event-view／authentication）を読み込まない');

 // ---- 11. 画面・URL・console・保存領域に不要な情報を残さない ----
 const operationIds = bodies.map(b => JSON.parse(b).operationId);
 check(operationIds.length > 0 && operationIds.every(id => UUID.test(id)), '（前提）送信したoperationIdはUUID');
 const html = await page.content();
 check(!operationIds.some(id => html.includes(id)) && !(await page.locator('#dialog-body').innerHTML()).includes(NAME), 'DOMにoperationIdを残さず、閉じたモーダルに入力が残らない');
 check(!urls.some(u => u.includes(encodeURIComponent(NAME)) || u.includes(NAME) || operationIds.some(id => u.includes(id))) && !urls.some(u => new URL(u).pathname === '/api/ui/events' && new URL(u).search !== ''), 'URL・クエリへ入力値・operationIdを出さない');
 check(!logs.some(l => l.includes(NAME) || operationIds.some(id => l.includes(id))), 'consoleへ入力値・operationIdを出さない');
 check(await page.evaluate(() => localStorage.length === 0 && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), '作成の入力・IDをWeb Storageへ保存しない');


 // ---- 11b. 概要の保存（WP09 PR②）：担当管理者（または全体管理者）による概要・配色の下書き→保存→版競合 ----
 console.log('イベント概要の保存UI: 担当管理者の下書き・保存・版競合（実製品ホスト・合成DB）');
 const OV = 'SENT概要保存', OVEVT = 'managed';
 const ovRow = id => get('SELECT Title, ScheduledDate, OpensAt, Location, LocationUrl, Icon, Capacity, DescriptionFormat, Description, AnnouncementMessage, RowVersion, ManualPhaseOverride, PhaseKind FROM SessionEvents WHERE Id = ?', id);
 const ovTheme = id => get('SELECT ThemeId, Mode, RowVersion FROM EventThemePreferences WHERE EventId = ?', id);
 const ovGuard = id => JSON.stringify([rows('SELECT * FROM Phases WHERE EventId = ? ORDER BY Id', id), rows('SELECT * FROM EventAdmins WHERE EventId = ? ORDER BY UserId', id), count('EventHeaderImages'), count('EventSpectators'), count('SongParts'), count('EventPartDefinitions')]);
 const ovPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/overview$/.test(w)).length;
 const ovBodies = [];
 context.on('request', r => { if (r.method() === 'POST' && /\/api\/ui\/events\/[^/]+\/overview$/.test(new URL(r.url()).pathname)) ovBodies.push(r.postData()); });
 const ovStatus = () => page.locator('#edit-status').textContent();
 const ovEnter = async id => { await page.goto(base + '/#/events/' + id); await page.waitForFunction(() => document.querySelector('#edit-event,#overview')); if (await page.locator('#edit-event').count()) await page.locator('#edit-event').click(); await page.waitForSelector('#overview'); };
 const ovOpen = async () => { await page.locator('#overview').click(); await page.waitForSelector('.overview-layout'); };
 const ovApply = async () => { await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 const ovDirty = async () => (await page.locator('#dirty-label').textContent()).includes('未保存の変更があります');
 const ovFill = async (map) => { for (const [name, value] of Object.entries(map)) { const el = page.locator('#dialog-body [name=' + name + ']'); if (name === 'EventColor' || name === 'EventMode' || name === 'DescriptionFormat') await el.selectOption(value); else await el.fill(value); } };

 // 担当管理者（全体管理者ではない）として操作する。
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 await ovEnter(OVEVT);
 check(await page.locator('#commit-edit').isDisabled() && (await page.locator('#dirty-label').textContent()).includes('変更はありません'), '編集modeに入った直後は変更なし・「変更を保存」は無効');
 check((await ovStatus()).includes('概要と配色だけを保存') && (await ovStatus()).includes('ヘッダー画像は未接続'), '「変更を保存」は概要と配色だけで、他の管理領域は未接続と明記');
 const ov0 = JSON.stringify(ovRow(OVEVT)), ovTheme0 = ovTheme(OVEVT), guard0 = ovGuard(OVEVT), auditCount0 = count('Audits');
 await ovOpen();
 check(await page.locator('#modal-submit').isEnabled() && await page.locator('#modal-submit').textContent() === '下書きに反映', '概要モーダルの「下書きに反映」は有効');
 check(await page.locator('#header-upload').isDisabled() && await page.locator('#remove-image').isDisabled(), 'ヘッダー画像の操作は未接続のまま');

 // 1) 下書きへ反映（まだ保存されない）
 await ovFill({ Title: OV, Location: '保存会場', LocationUrl: 'https://example.invalid/venue', EventIcon: '🎸', DescriptionFormat: 'markdown', Description: '# 見出し\n本文', AnnouncementMessage: 'お知らせ保存', EventColor: 'rose', EventMode: 'dark' });
 await ovApply();
 check(await ovDirty() && await page.locator('#commit-edit').isEnabled() && JSON.stringify(ovRow(OVEVT)) === ov0 && ovPosts() === 0, '下書きへ反映しても保存されない（DB不変・POSTなし）で、編集barに未保存を表示');
 await ovOpen();
 check(await page.locator('#dialog-body [name=Title]').inputValue() === OV && await page.locator('#dialog-body [name=EventColor]').inputValue() === 'rose', '開き直すと下書きの内容を表示（メモリ内）');
 await page.keyboard.press('Escape');
 await page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
 check(await ovDirty(), 'モーダルを破棄しても反映済みの下書きは残る');

 // 2) キャンセルで未保存（下書きを捨てる）
 await page.locator('#cancel-edit').click();
 check(await page.locator('.edit-bar').count() === 0 && JSON.stringify(ovRow(OVEVT)) === ov0 && ovPosts() === 0, '編集barのキャンセルで下書きを破棄し、DBは不変');
 await page.locator('#edit-event').click(); await page.waitForSelector('#overview');
 check(!(await ovDirty()) && await page.locator('#commit-edit').isDisabled(), '再び編集modeに入っても下書きは残らない');

 // 3) 不正入力はクライアントで項目別に拒否（送信しない・入力値を出さない）
 await ovOpen();
 const ovBad = async (name, value, text, label) => {
  const original = await page.locator('#dialog-body [name=' + name + ']').inputValue();
  await page.locator('#dialog-body [name=' + name + ']').fill(value); await page.locator('#modal-submit').click();
  const message = await page.locator('#modal-error').textContent();
  check(message.includes(text) && !message.includes(value) && await page.locator('#dialog').evaluate(d => d.open) && await page.locator('#commit-edit').isDisabled() && ovPosts() === 0, label);
  await page.locator('#dialog-body [name=' + name + ']').fill(original);
 };
 await ovBad('Title', 'x'.repeat(201), 'イベント名は1〜200文字', '201字の題名は拒否（項目別の文言）');
 await ovBad('ScheduledDate', '2031/13/40 25:00', '開始日時は yyyy/MM/dd HH:mm', '存在しない開始日時は拒否');
 await ovBad('OpensAt', '2031/01/02 14:00', '開場日時は、開始日時以前', '開始より後の開場日時は拒否');
 await ovBad('LocationUrl', 'javascript:alert(1)', '場所URL', 'javascript: のURLは拒否');
 check(await page.locator('#dialog-body [name=EventIcon]').getAttribute('maxlength') === '20', 'アイコン入力は20字まで（入力欄の上限）');
 await ovBad('Capacity', '1000001', '参加人数上限', '100万を超える人数上限は拒否（負数・小数は入力欄のネイティブ検査が先に止める）');
 check(JSON.stringify(ovRow(OVEVT)) === ov0 && ovGuard(OVEVT) === guard0, '不正入力ではDBは不変');
 await page.keyboard.press('Escape');

 // 4) サーバー側の400（クライアント検査をすり抜けた入力）も項目別に表示し、下書きを保つ
 await page.locator('#overview').click(); await page.waitForSelector('.overview-layout');
 await ovFill({ Title: OV, Location: '保存会場', LocationUrl: 'https://example.invalid/venue', EventIcon: '🎸', DescriptionFormat: 'markdown', Description: '# 見出し\n本文', AnnouncementMessage: 'お知らせ保存', EventColor: 'rose', EventMode: 'dark' });
 await ovApply();
 await page.route('**/api/ui/events/*/overview', async route => {
  if (route.request().method() !== 'POST') return route.fallback();
  const body = JSON.parse(route.request().postData()); body.title = '';
  await route.continue({ postData: JSON.stringify(body) });
 });
 const sv0 = ovPosts();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('イベント名は1〜200文字'));
 check(ovPosts() === sv0 + 1 && JSON.stringify(ovRow(OVEVT)) === ov0 && await ovDirty() && await page.locator('#commit-edit').isEnabled() && await page.locator('#edit-status').getAttribute('role') === 'alert', 'サーバーの400（title）を項目別に表示し、下書きを保ち、DBは不変');
 await page.unroute('**/api/ui/events/*/overview');

 // 5) 保存：二重クリックでも1回だけ。概要と配色を一括保存し、詳細を再取得して反映する
 const sv1 = ovPosts();
 await page.locator('#commit-edit').dblclick();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました'));
 check(ovPosts() === sv1 + 1, '二重クリックでも送信は1回');
 const saved = ovRow(OVEVT);
 check(saved.Title === OV && saved.Location === '保存会場' && saved.LocationUrl === 'https://example.invalid/venue' && saved.Icon === '🎸' && saved.DescriptionFormat === 'markdown' && saved.Description === '# 見出し\n本文' && saved.AnnouncementMessage === 'お知らせ保存' && saved.RowVersion === 1, '概要の各列を保存し、概要の版は+1');
 check(saved.ScheduledDate === '2031-01-02T13:00:00+09:00' && saved.OpensAt === JSON.parse(ov0).OpensAt && saved.ManualPhaseOverride === 1 && saved.PhaseKind === JSON.parse(ov0).PhaseKind, '触れていない日時は保存済みの原文のまま・手動切替・フェーズ種別は不変');
 const th = ovTheme(OVEVT);
 check(!ovTheme0 && th && th.ThemeId === 'rose' && th.Mode === 2 && th.RowVersion === 1, '配色（イベント層）を同じ保存で作成（版1）');
 check(ovGuard(OVEVT) === guard0, 'フェーズ・担当管理者・画像・観覧者・パートは不変');
 const ovAudit = rows("SELECT * FROM Audits WHERE EntityId = ? AND Action = 'EventOverviewSaved'", OVEVT);
 check(count('Audits') === auditCount0 + 1 && ovAudit.length === 1 && ovAudit[0].ActorId === ME && !JSON.stringify(ovAudit).includes(OV), '監査は保存者・保存の事実だけ（内容を書かない）');
 await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t), OV);
 check(!(await ovDirty()) && await page.locator('#commit-edit').isDisabled(), '保存後は詳細を再取得して反映（題名が更新）し、未保存の表示と保存ボタンを戻す');
 await page.reload(); await page.waitForSelector('#edit-event');
 check(await page.locator('.hero h1').textContent().then(t => t.includes(OV)) && await page.locator('.edit-bar').count() === 0, '再読込後も保存内容を保持（編集modeは戻る）');
 await page.locator('#edit-event').click(); await ovOpen();
 check(await page.locator('#dialog-body [name=Title]').inputValue() === OV && await page.locator('#dialog-body [name=EventColor]').inputValue() === 'rose' && await page.locator('#dialog-body [name=EventMode]').inputValue() === 'dark' &&
  await page.locator('#dialog-body [name=Description]').inputValue() === '# 見出し\n本文' && await page.locator('#dialog-body [name=ScheduledDate]').inputValue() === '2031/01/02 13:00', '編集用読取にも保存値が反映（日時はAsia/Tokyo）');

 // 6) 日時を変えると固定幅のUTCで保存。配色を変えなければ配色の版は動かない
 await ovFill({ ScheduledDate: '2031/01/03 20:00', OpensAt: '2031/01/03 19:00' }); await ovApply();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました') && document.querySelector('#commit-edit').disabled);
 const dated = ovRow(OVEVT);
 check(dated.ScheduledDate === '2031-01-03T11:00:00.000Z' && dated.OpensAt === '2031-01-03T10:00:00.000Z' && dated.RowVersion === 2 && ovTheme(OVEVT).RowVersion === 1, '変更した日時は固定幅のUTCで保存・概要の版は+1・配色を変えない保存では配色の版が動かない');

 // 7) 別画面で版が進んだ場合の409：下書きを保ち、自動で上書きしない。開き直して確認し、保存し直せる
 await ovOpen(); await ovFill({ Title: 'ローカル下書き' }); await ovApply();
 sql.prepare("UPDATE SessionEvents SET RowVersion = RowVersion + 1, Title = '他の画面で更新', Location = '他の画面の会場' WHERE Id = ?").run(OVEVT);
 const sv2 = ovPosts();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('他の操作で更新されています'));
 const conflicted = ovRow(OVEVT);
 check(ovPosts() === sv2 + 1 && conflicted.Title === '他の画面で更新' && conflicted.RowVersion === 3 && await ovDirty() && await page.locator('#commit-edit').isEnabled(), '版が進んでいれば409：下書きは保たれ、他の更新を上書きしない');
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('他の操作で更新されています'));
 check(ovRow(OVEVT).Title === '他の画面で更新', '同じ古い版での再保存も自動では上書きしない');
 await ovOpen();
 check(await page.locator('#dialog-body [name=Title]').inputValue() === 'ローカル下書き' && await page.locator('#dialog-body [name=Location]').inputValue() === '他の画面の会場', '開き直すと最新の内容に下書きを重ねて表示（下書きの項目だけ上書き）');
 await ovApply(); await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました') && document.querySelector('#commit-edit').disabled);
 check(ovRow(OVEVT).Title === 'ローカル下書き' && ovRow(OVEVT).Location === '他の画面の会場' && ovRow(OVEVT).RowVersion === 4, '確認して反映し直した保存は成功（最新の版を基準・他の更新の項目は保たれる）');

 // 8) 結果不明（応答だけ失われる）：成功と断定せず、同じ内容を再送して確認する（二重に保存しない）
 await ovOpen(); await ovFill({ Title: 'ローカル不明確認' }); await ovApply();
 let lost = true;
 await page.route('**/api/ui/events/*/overview', async route => {
  if (route.request().method() !== 'POST') return route.fallback();
  if (lost) { lost = false; await route.fetch(); await route.abort('failed'); return; } // サーバーは保存済みだが応答が届かない
  await route.continue();
 });
 const sv3 = ovPosts();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('保存できたかどうかを確認できませんでした'));
 check(ovRow(OVEVT).Title === 'ローカル不明確認' && ovRow(OVEVT).RowVersion === 5, '（前提）応答が届かなくてもサーバーでは保存済み');
 check(await page.locator('#commit-edit').textContent() === '保存結果を確認する' && await ovDirty() && !(await ovStatus()).includes('概要を保存しました'), '結果不明は成功と断定せず、下書きを保ち確認操作へ切り替える');
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました'));
 const pair = ovBodies.slice(-2).map(b => JSON.parse(b));
 check(ovPosts() === sv3 + 2 && JSON.stringify(pair[0]) === JSON.stringify(pair[1]) && ovRow(OVEVT).RowVersion === 5, '再送は同じ内容・同じ版で、保存済みなら200（二重に保存せず版も進まない）');
 await page.unroute('**/api/ui/events/*/overview');

 // 9) 状態別の表示：403／404／422／429／5xx。いずれも下書きを保ち、DBは不変
 const ovRowBefore = JSON.stringify(ovRow(OVEVT));
 await ovOpen(); await ovFill({ Title: 'ローカル状態確認' }); await ovApply();
 for (const [status, text, label] of [[403, 'このログイン状態では使用できません', '403'], [404, '権限がなくなりました', '404'], [422, '保存済みのイベントを確認できないため', '422'], [429, '操作が多すぎます', '429'], [503, '保存できたかどうかを確認できませんでした', '5xx（結果不明）']]) {
  await page.route('**/api/ui/events/*/overview', route => route.request().method() === 'POST' ? route.fulfill({ status, contentType: 'application/json', body: '{"error":"x"}' }) : route.fallback());
  await page.locator('#commit-edit').click();
  await page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes(t), text);
  check(await ovDirty() && await page.locator('#commit-edit').isEnabled() && JSON.stringify(ovRow(OVEVT)) === ovRowBefore, label + ' は区別して表示し、下書きを保つ（DB不変）');
  await page.unroute('**/api/ui/events/*/overview');
 }

 // 上の429は検査が差し込んだ模擬応答（実サーバーの流量制限ではない）。読取制限の監視へ混ぜない。
 for (let i = readLimits.length - 1; i >= 0; i--) if (readLimits[i] === '/api/ui/events/' + OVEVT + '/overview') readLimits.splice(i, 1);

 // 10) 送信中は二重に送らず、モーダルを開けない・編集barのキャンセルもできない（送信は中断しない）
 let ovHeld;
 await page.route('**/api/ui/events/*/overview', route => { if (route.request().method() !== 'POST') return route.fallback(); ovHeld = route; });
 const sv4 = ovPosts();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#dirty-label').textContent.includes('保存しています'));
 check(await page.locator('#commit-edit').isDisabled() && await page.locator('#cancel-edit').isDisabled() && await page.locator('#overview').isDisabled(), '送信中は保存・キャンセル・概要入口が無効');
 for (let n = 0; !ovHeld && n < 100; n++) await page.waitForTimeout(50);
 await ovHeld.continue();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました') && document.querySelector('#commit-edit').disabled);
 check(ovPosts() === sv4 + 1 && ovRow(OVEVT).Title === 'ローカル状態確認', '送信は1回で、完了後に反映');
 await page.unroute('**/api/ui/events/*/overview');

 // 11) 移動で下書きと編集modeを破棄する
 await ovOpen(); await ovFill({ Title: 'ローカル破棄確認' }); await ovApply();
 check(await ovDirty(), '（前提）下書きあり');
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 await page.goto(base + '/#/events/' + OVEVT); await page.waitForSelector('#edit-event');
 check(await page.locator('#overview,.edit-bar').count() === 0 && ovRow(OVEVT).Title === 'ローカル状態確認', '移動すると下書きと編集modeを破棄し、DBは不変');

 // 12) 失効（401）：再ログインを案内し、私有表示と下書きを残さない
 await page.locator('#edit-event').click(); await page.waitForSelector('#overview'); await ovOpen(); await ovFill({ Title: 'ローカル失効確認' }); await ovApply();
 await page.route('**/api/ui/events/*/overview', route => route.request().method() === 'POST' ? route.fulfill({ status: 401, contentType: 'application/json', body: '{"error":"x"}' }) : route.fallback());
 await page.locator('#commit-edit').click();
 await page.waitForSelector('#login-form');
 check(await page.locator('.edit-bar,#overview,.hero').count() === 0 && !(await page.content()).includes('ローカル失効確認') && ovRow(OVEVT).Title === 'ローカル状態確認', '401は再ログインを案内し、下書き・私有表示を残さない（DB不変）');
 await page.unroute('**/api/ui/events/*/overview');
 await home();
 await page.goto(base + '/#/events/' + OVEVT); await page.waitForSelector('#edit-event');
 check(await page.locator('.edit-bar').count() === 0, '（再読込後）下書きは復活しない');

 // 13) 権限：担当でも全体管理者でもなければ編集入口が無く、APIは存在しない対象と同じ404
 const forbiddenBody = { expectedVersion: 0, expectedThemeVersion: 0, title: 'x', scheduledDate: '2031-01-02T13:00:00+09:00', opensAt: null, location: '', locationUrl: '', icon: '', capacity: null, descriptionFormat: 'text', description: '', announcementMessage: '', themeId: null, mode: null };
 const ovApiPost = async (id, body) => context.request.post(base + '/api/ui/events/' + id + '/overview', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body });
 await page.goto(base + '/#/events/public'); await page.waitForSelector('.hero');
 const guardAll = () => JSON.stringify([count('SessionEvents'), count('Audits'), count('EventThemePreferences'), ovRow('hidden'), ovRow('public')]);
 const g0 = guardAll();
 const nA = await ovApiPost('hidden', forbiddenBody), nB = await ovApiPost('no-such-event', forbiddenBody), nC = await ovApiPost('public', { ...forbiddenBody, title: '' });
 check(await page.locator('#edit-event,#overview,.edit-bar').count() === 0 && nA.status() === 404 && nB.status() === 404 && nC.status() === 404 && await nA.text() === await nB.text() && guardAll() === g0, '担当でない利用者に編集入口がなく、APIは不明な対象と同じ404（検査結果も返さず、何も書かない）');
 // 全体管理者は担当でなくても編集できる（作成直後のイベントは担当なし）
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 await ovEnter(createdId);
 const createdBefore = ovRow(createdId).RowVersion;
 await ovOpen(); await ovFill({ Title: NAME + '-全体管理者', Location: '全体管理者の会場' }); await ovApply(); await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました') && document.querySelector('#commit-edit').disabled);
 check(ovRow(createdId).Title === NAME + '-全体管理者' && ovRow(createdId).RowVersion === createdBefore + 1 && get('SELECT COUNT(*) AS c FROM EventAdmins WHERE EventId = ?', createdId).c === 0, '全体管理者は担当でなくても概要を保存できる（担当管理者は増えない）');
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);

 // 14) demoには保存APIも製品UIも無い・入力値を画面外へ漏らさない
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/overview', { data: {} })).status()), 'demoに概要の保存APIは存在しない');
 const ovHtml = await page.content();
 check(!ovBodies.some(b => /operationId/.test(b)) && ovBodies.every(b => ['expectedVersion', 'expectedThemeVersion', 'title', 'scheduledDate', 'opensAt', 'location', 'locationUrl', 'icon', 'capacity', 'descriptionFormat', 'description', 'announcementMessage', 'themeId', 'mode'].every(k => k in JSON.parse(b))), '送信本文は概要の項目と版だけ（操作番号なし）');
 check(!urls.some(u => u.includes(encodeURIComponent(OV)) || u.includes(OV) || /ローカル/.test(decodeURIComponent(u))) && !logs.some(l => l.includes(OV) || l.includes('ローカル')) && !ovHtml.includes('ローカル下書き'), 'URL・console・DOMへ入力値を出さない');
 check(await page.evaluate(() => localStorage.length === 0 && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1') && !JSON.stringify({ ...sessionStorage }).includes('ローカル')), '概要の下書きをWeb Storageへ保存しない');

 // ---- 12. 失効後の送信は401で再ログインを案内し、書き込まない ----
 await home(); await openCreate(); await fillBasics(NAME + '-失効');
 const s12 = snapshot();
 await context.clearCookies(); // セッション失効と同じ：サーバーは未認証として拒否する
 await page.locator('#modal-submit').click();
 await page.waitForSelector('#login-form');
 check(snapshot() === s12 && eventsByTitle(NAME + '-失効').length === 0, '未ログイン・失効後の送信は何も書かない');
 check((await page.locator('#auth-status').textContent()).includes('セッションが終了しました') && await page.locator('#dialog').evaluate(d => !d.open), '401は再ログインを案内しモーダルを閉じる');
 check(await page.locator('#signed-in-person,.stats,tbody,#new-event').count() === 0 && !(await page.content()).includes(NAME + '-失効'), '401後に私有表示・入力値を残さない');
 check((await context.request.get(base + '/api/ui/event-creation/editor')).status() === 401, '未ログインの編集用読取は401');

 check(readLimits.length === 0, '作成UIの操作で製品の読取制限（429）に当たらない');
 check(errors.length === 0, 'クライアント例外0');
 sql.close();
};
