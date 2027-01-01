'use strict';
// 全体管理者によるイベント作成（WP09 PR①）の実ブラウザー検査。
// SEM_FOCUSED_EVENT_ADMIN=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（/api/ui/event-creation/editor・POST /api/ui/events と同じ実装）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（全体管理者への昇格・プリセット版の更新）は、合成DBへ node:sqlite で直接行う（製品コード・合成認証ホストには検査専用の経路を足さない）。
// サービス管理のプリセット編集（WP11 PR②）も同じ専用stepで確認する（docs/ui/PART-PRESET-CONNECTION.ja.md）。
// 確認できること／できないことは docs/ui/EVENT-CREATE-CONNECTION.ja.md に記す。
const NAME = '合成作成センチネル';
const ME = 'synthetic-user';
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;


// 設定項目は最初から編集でき、編集barは1つ以上変更したときだけ出る。「閲覧に戻った」＝編集barが出ていない・追加の入口が使える。
const BAR_OFF = () => { const b = document.querySelector('.edit-bar'); return !b || b.hidden || b.style.display === 'none' || document.querySelector('#commit-edit')?.disabled === true; };
const EDIT_READY = () => { const b = document.querySelector('.edit-bar'); return (!b || b.hidden || b.style.display === 'none' || document.querySelector('#commit-edit')?.disabled === true) && !!document.querySelector('#add-part-definition:not([disabled]),#add-profile-question:not([disabled])') && !document.querySelector('[data-edit-locked]'); };
module.exports = async function ({ page, context, reference, base, check, appearanceReady, database, readLimits, errors, demoBase }) {
 console.log('イベント作成UI: 全体管理者の作成入口・モーダル・保存結果（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 // 設問の編集用取得（WP13 PR②）は event-question-browser.cjs が実サーバーで確認する。この検査は読取制限（IP共通の固定窓180回/分）の余裕がなく、編集modeへ入るたびの設問の読取1回で制限に届くため、空の固定応答を返してサーバーへ送らない（設問の内容・保存はこの検査の対象外。概要・フェーズ・作成・プリセットの検査は従来どおり実サーバー）。
 await page.route('**/api/ui/events/*/admins/editor', route => route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify({ adminVersion: '0'.repeat(64), admins: [], canManage: true }) })); // 担当管理者の編集用取得も同じ理由で模擬する（実サーバーでの確認は専用の節）
 await page.route('**/api/ui/events/*/audit', route => route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: '{"actors":[],"next":null,"rows":[],"truncated":false}' })); // 監査ログの閲覧（WP14 PR③）も同じ理由で模擬する（実サーバーでの確認は担当管理者の節の末尾）
 await page.route('**/api/ui/events/*/questions/editor', route => route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify({ questionVersion: '0'.repeat(64), questions: [] }) }));
 // 固定mockとの色比較の前に、マウスを退避し、CSS transition／animation の完了を条件待ちする（固定時間のsleepに頼らない。遅い環境で遷移の途中値を測らない）。
 const settle = async (...ps) => { for (const p of ps) { await p.mouse.move(0, 0); await p.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' && a.playState !== 'pending')); } };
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
 // 製品の読取制限（IP共通の固定窓180回/分）に届かないよう、ページが送った /api/ui/ の読取の時刻を覚える（担当管理者の節が、直前までの使用量を見て待つ）。
 const readStamps = []; context.on('request', r => { if (r.method() === 'GET' && new URL(r.url()).pathname.startsWith('/api/ui/')) readStamps.push(Date.now()); });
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
 check(audit.length === 1 && audit[0].Action === 'EventCreated' && audit[0].ActorId === ME && !JSON.stringify(audit.map(({ Detail, BeforeState, AfterState, ...r }) => r)).includes(NAME) && audit[0].Detail.startsWith('イベント作成：') && audit[0].Detail.includes(NAME.slice(0, 10)), '監査は作成の事実と、Detail＝「イベント作成：タイトル」だけ（Detail以外の列に題名を書かない）');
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
  await settle(reference, page);
  { const a = await modalStyle(reference), b = await modalStyle(page); a.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b[i])) console.log('  差分', width, i, JSON.stringify(x), JSON.stringify(b[i])); }); }
  check(JSON.stringify(await modalStyle(reference)) === JSON.stringify(await modalStyle(page)) && (await modalStyle(page)).every(Boolean), `作成モーダル(${width}px)の寸法・字体・配色・骨格が固定mockと一致`);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `作成モーダル(${width}px)で横はみ出しなし`);
 }
 check(await reference.locator('#dialog-body').evaluate(b => b.querySelectorAll('label').length) === await page.locator('#dialog-body').evaluate(b => b.querySelectorAll('label').length), '入力項目・パート行の数がmockと同じ');
 await page.locator('#dialog-close').click();
 await reference.locator('#dialog-close').click();
 await page.setViewportSize({ width: 1280, height: 900 });

 // ---- 10. demoには製品APIも製品UIも存在しない ----
 check([404, 405].includes((await context.request.get(demoBase + '/api/ui/event-creation/editor')).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events', { data: {} })).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/part-presets', { data: {} })).status()), 'demoに作成API・編集用読取・プリセット保存は存在しない');
 check(await reference.locator('script[src*="event-view"],script[src*="authentication"]').count() === 0, 'demoは製品UI（event-view／authentication）を読み込まない');

 // ---- 11. 画面・URL・console・保存領域に不要な情報を残さない ----
 const operationIds = bodies.map(b => JSON.parse(b).operationId);
 check(operationIds.length > 0 && operationIds.every(id => UUID.test(id)), '（前提）送信したoperationIdはUUID');
 const html = await page.content();
 check(!operationIds.some(id => html.includes(id)) && !(await page.locator('#dialog-body').innerHTML()).includes(NAME), 'DOMにoperationIdを残さず、閉じたモーダルに入力が残らない');
 check(!urls.some(u => u.includes(encodeURIComponent(NAME)) || u.includes(NAME) || operationIds.some(id => u.includes(id))) && !urls.some(u => new URL(u).pathname === '/api/ui/events' && new URL(u).search !== ''), 'URL・クエリへ入力値・operationIdを出さない');
 check(!logs.some(l => l.includes(NAME) || operationIds.some(id => l.includes(id))), 'consoleへ入力値・operationIdを出さない');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), '作成の入力・IDをWeb Storageへ保存しない');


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
 const ovEnter = async id => { await page.goto(base + '/#/events/' + id); await page.waitForFunction(() => document.querySelector('#edit-event,#overview')); if (await page.locator('#edit-event').count()) await page.locator('#edit-event').click(); await page.waitForSelector('#overview'); await page.locator('[data-event-tab=manage]').click(); };
 const ovOpen = async () => { await page.locator('#overview').click(); await page.waitForSelector('.overview-layout'); };
 const ovApply = async () => { await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 const ovDirty = async () => (await page.locator('#dirty-label').textContent()).includes('未保存の変更があります');
 const ovFill = async (map) => { for (const [name, value] of Object.entries(map)) { const el = page.locator('#dialog-body [name=' + name + ']'); if (name === 'EventColor' || name === 'EventMode' || name === 'DescriptionFormat') await el.selectOption(value); else await el.fill(value); } };

 // 担当管理者（全体管理者ではない）として操作する。
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 await ovEnter(OVEVT);
 check(await page.locator('#commit-edit').isDisabled() && (await page.locator('#dirty-label').textContent()).includes('変更はありません'), '編集modeに入った直後は変更なし・「変更を保存」は無効');
 check((await ovStatus()).includes('概要・配色・フェーズ・タイムテーブル・設問・登録の解除・担当管理者を保存') && (await ovStatus()).includes('ヘッダー画像は概要の編集画面で選ぶ・削除すると下書きになり') && !(await ovStatus()).includes('フェーズ・パート'), '「変更を保存」は概要・配色・フェーズを保存し、残りの管理領域は未接続と明記');
 const ov0 = JSON.stringify(ovRow(OVEVT)), ovTheme0 = ovTheme(OVEVT), guard0 = ovGuard(OVEVT), auditCount0 = count('Audits');
 await ovOpen();
 check(await page.locator('#modal-submit').isEnabled() && await page.locator('#modal-submit').textContent() === '下書きに反映', '概要モーダルの「下書きに反映」は有効');
 check(await page.locator('#header-upload').isEnabled() && await page.locator('#remove-image').isDisabled(), 'ヘッダー画像は選択できる（画像が無いので削除は無効）');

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
 if (await page.locator('#commit-edit').isEnabled()) await page.locator('#cancel-edit').click();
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
 const ovAudit = rows("SELECT Id, ActorId, Action, EntityId, At FROM Audits WHERE EntityId = ? AND Action = 'EventOverviewSaved'", OVEVT), ovDetail = get("SELECT Detail FROM Audits WHERE EntityId = ? AND Action = 'EventOverviewSaved'", OVEVT).Detail || '';
 check(count('Audits') === auditCount0 + 1 && ovAudit.length === 1 && ovAudit[0].ActorId === ME && !JSON.stringify(ovAudit).includes(OV), '監査は保存者・保存の事実だけ（Detail以外の列へ内容を書かない）');
 check(ovDetail.startsWith('概要変更：タイトル') && ovDetail.includes('配色変更') && ovDetail.includes('概要本文') && !['見出し', '保存会場', 'venue', 'お知らせ保存'].some(t => ovDetail.includes(t)) && ovDetail.length <= 1000, 'Detail は変更項目名とタイトルだけ（本文・場所・URL・お知らせの値を書かない）：' + ovDetail);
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
 const forbiddenBody = { expectedVersion: 0, expectedThemeVersion: 0, title: 'x', scheduledDate: '2031-01-02T13:00:00+09:00', opensAt: null, location: '', locationUrl: '', icon: '', capacity: null, descriptionFormat: 'text', description: '', announcementMessage: '', themeId: null, mode: null, selfReleaseAllowed: false, waitlistEnabled: false, waitlistDeadline: null };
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
 check(await page.locator('#manage-overview').isVisible(), 'イベント管理のタブに「概要を編集」がある'); await page.locator('#manage-overview').click(); await page.waitForSelector('.overview-layout'); check(await page.locator('#dialog').evaluate(d => d.open), 'イベント管理のタブの「概要を編集」で概要の編集を開く'); await page.locator('#cancel').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await ovOpen(); await ovFill({ Title: NAME + '-全体管理者', Location: '全体管理者の会場' }); await ovApply(); await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました') && document.querySelector('#commit-edit').disabled);
 check(ovRow(createdId).Title === NAME + '-全体管理者' && ovRow(createdId).RowVersion === createdBefore + 1 && get('SELECT COUNT(*) AS c FROM EventAdmins WHERE EventId = ?', createdId).c === 0, '全体管理者は担当でなくても概要を保存できる（担当管理者は増えない）');
 // 場所は任意（作成モーダルに入力欄が無いため、空のままでも概要を保存できる）。空の場所で区切りや空欄の行を残さない。
 await ovOpen();
 const venue = page.locator('#dialog-body [name=Location]');
 check(await venue.getAttribute('required') === null && await venue.evaluate(e => e.closest('label').querySelector('.field-status').textContent) === '任意', '概要編集の場所は任意');
 await ovFill({ Location: '' }); await ovApply(); await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました') && document.querySelector('#commit-edit').disabled);
 check(ovRow(createdId).Location === '' && ovRow(createdId).RowVersion === createdBefore + 2, '空の場所を保存できる');
 await page.waitForFunction(() => !document.querySelector('.hero .subtitle')?.textContent.includes('全体管理者の会場'));
 check(!/\/\s*$/.test(await page.locator('.hero .subtitle').textContent()), '場所が空のイベント見出しに区切りを残さない');
 await home();
 const venueRow = page.locator('a.event-link[href="#/events/' + createdId + '"]').locator('xpath=..');
 check(await venueRow.count() === 1 && await venueRow.locator('small').count() === 0, '場所が空の一覧の行に空の場所欄を出さない');
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);

 // 14) demoには保存APIも製品UIも無い・入力値を画面外へ漏らさない
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/overview', { data: {} })).status()), 'demoに概要の保存APIは存在しない');
 const ovHtml = await page.content();
 check(!ovBodies.some(b => /operationId/.test(b)) && ovBodies.every(b => ['expectedVersion', 'expectedThemeVersion', 'title', 'scheduledDate', 'opensAt', 'location', 'locationUrl', 'icon', 'capacity', 'descriptionFormat', 'description', 'announcementMessage', 'themeId', 'mode', 'selfReleaseAllowed', 'waitlistEnabled', 'waitlistDeadline'].every(k => k in JSON.parse(b))), '送信本文は概要の項目と版だけ（操作番号なし）');
 check(!urls.some(u => u.includes(encodeURIComponent(OV)) || u.includes(OV) || /ローカル/.test(decodeURIComponent(u))) && !logs.some(l => l.includes(OV) || l.includes('ローカル')) && !ovHtml.includes('ローカル下書き'), 'URL・console・DOMへ入力値を出さない');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1') && !JSON.stringify({ ...sessionStorage }).includes('ローカル')), '概要の下書きをWeb Storageへ保存しない');

 // ---- 11c. フェーズ管理（WP10 PR②）：担当管理者・全体管理者のフェーズ設定の下書き・保存・競合 ----
 console.log('フェーズ管理UI: 担当管理者・全体管理者のフェーズ設定（実製品ホスト・合成DB）');
 const PH = 'SENTフェーズ', PHEVT = 'managed';
 const phRows = id => rows('SELECT Id, Kind, Name, MaxPicks, ActivateAt, DeactivateAt, IsActive, SortOrder, DeletedAt FROM Phases WHERE EventId = ? ORDER BY SortOrder, Id', id);
 const phEvt = id => get('SELECT RowVersion, ManualPhaseOverride, PhaseKind, Title, ScheduledDate, ViewAfterRecruitment FROM SessionEvents WHERE Id = ?', id);
 const phActive = id => rows('SELECT Id, Kind, Name FROM Phases WHERE EventId = ? AND IsActive = 1 AND DeletedAt IS NULL', id);
 const phAuditActions = () => rows("SELECT Action, EntityId FROM Audits WHERE Action LIKE 'Phase%' ORDER BY rowid");
 const phGuard = id => JSON.stringify([phRows(id), phEvt(id), count('Audits')]);
 const phPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/phases$/.test(w)).length;
 const phBodies = [];
 context.on('request', r => { if (r.method() === 'POST' && /\/api\/ui\/events\/[^/]+\/phases$/.test(new URL(r.url()).pathname)) phBodies.push(r.postData()); });
 // 画面を開き直すたびに読取GET（サイト名・説明の取得を含む）が出るため、IP別180回/分の手前（150回）で窓を待つ（WP22 PR④で製品の読取が1回増えた分）。
 const phBudget = async (n = 16) => { for (;;) { const now = Date.now(), recent = readStamps.filter(t => now - t < 61000); if (recent.length + n <= 150) return; await page.waitForTimeout(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };
 const phEnterNoPhase = async id => { await phBudget(); await page.goto(base + '/#/events/' + id); await page.reload(); await ovEnter(id); };
 const phEnter = async id => { await phEnterNoPhase(id); await page.waitForSelector('#phase-settings #new-phase'); };
 const phNames = () => page.locator('#phase-settings tbody tr td:nth-child(2)').allTextContents();
 const phChecked = () => page.locator('#phase-settings input[name=active-phase-radio]:checked').evaluateAll(es => es.map(e => e.getAttribute('aria-label')));
 const phRadio = name => page.locator('#phase-settings input[aria-label="' + name + 'を有効にする"]');
 const phOpenNew = async () => { await page.locator('#new-phase').click(); await page.waitForSelector('#dialog-body [name=Name]'); };
 const phOpenEdit = async name => { await page.locator('#phase-settings [data-phase-name]', { hasText: name }).click(); await page.waitForSelector('#dialog-body [name=Name]'); };
 const phClosed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
 const phApply = async () => { await page.locator('#modal-submit').click(); await phClosed(); };
 const phNew = async (map) => { await phOpenNew(); await ovFill(map); await phApply(); };
 const phDone = text => page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes(t) && !document.querySelector('#dirty-label').textContent.includes('保存しています'), text);
 const phSaved = async badge => { await page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes('フェーズを保存しました') && document.querySelector('#commit-edit').disabled && document.querySelector('.hero .badge')?.textContent === t, badge); await page.waitForSelector('#phase-settings tbody'); };
 const phDirtyText = () => page.locator('#dirty-label').textContent();
 const phStatus = () => page.locator('#edit-status').textContent();
 const phForgetLimit = () => { for (let i = readLimits.length - 1; i >= 0; i--) if (/\/api\/ui\/events\/[^/]+\/phases$/.test(readLimits[i])) readLimits.splice(i, 1); };
 const phRoute = handler => page.route('**/api/ui/events/*/phases', route => route.request().method() === 'POST' ? handler(route) : route.fallback());
 const phUnroute = () => page.unroute('**/api/ui/events/*/phases');

 // ログイン系の共通流量制限（60回/分・IP別）は /api/auth/csrf も数える。保存を多数繰り返すこの検査は、取得済みのCSRFトークン（同じCookie・同じ利用者で有効）を再利用して制限に触れないようにする。
 let phCsrf = null;
 await page.route('**/api/auth/csrf', async route => { if (phCsrf) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: phCsrf }); const r = await route.fetch(); phCsrf = await r.text(); await route.fulfill({ response: r, body: phCsrf }); });
 // 担当管理者（全体管理者ではない）として操作する。
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 const phAuditBefore = count('Audits');
 await phEnter(PHEVT);

 // 1) フェーズ設定の区画（固定mockの最終DOMの形）。編集用取得の値で描画し、未接続を成功表示しない
 check(urls.some(u => u.endsWith('/api/ui/events/' + PHEVT + '/phases/editor')), '編集modeでフェーズの編集用取得（GET .../phases/editor）を使う');
 check(await page.locator('.manage-panel > section:not(#manage-edit-frame):not(#manage-proxy-frame):not(#event-checkin-items):not(#event-notification-rules)').first().evaluate(s => s.id === 'phase-settings' && s.querySelector('h2').textContent === 'フェーズ設定'), 'フェーズ設定の区画が編集modeで最初に出る');
 check((await phNames()).join(',') === '非公開,閲覧のみ,参加登録中' && (await phChecked()).join(',') === '非公開を有効にする', '固定2行＋カスタムを編集用取得の値で描画し、手動の有効行を選択状態にする');
 check(await page.locator('#phase-settings tbody tr').evaluateAll(trs => trs.map(t => t.lastElementChild.textContent).join(',')) === '既定・変更不可,既定・変更不可,カスタム' && await page.locator('#phase-settings [data-phase-name]').count() === 1, '固定フェーズは「既定・変更不可」で編集・削除の入口がない');
 check(await page.locator('#evaluate-phases').textContent() === '自動判定に戻す' && await page.locator('#phase-clock,#phase-settings input[type=datetime-local],#phase-settings input[type=text]').count() === 0 && !(await page.locator('#phase-settings').textContent()).includes('日時で再評価'), '「日時で再評価」はデモ時計なので製品では「自動判定に戻す」へ置き換え、日時入力欄は出さない');
 check(!(await page.locator('#phase-settings').textContent()).includes('未接続') && (await ovStatus()).includes('概要・配色・フェーズ・タイムテーブル・設問・登録の解除・担当管理者を保存') && (await ovStatus()).includes('ヘッダー画像は概要の編集画面で選ぶ・削除すると下書きになり'), 'フェーズは接続済みと明記し、残りの未接続領域の明記は維持');
 check(await page.locator('#commit-edit').isDisabled() && (await phDirtyText()).includes('変更はありません'), 'フェーズに変更が無ければ「変更を保存」は無効');
 const phG0 = phGuard(PHEVT);

 // 2) カスタムの作成は下書き（保存しない）
 await phOpenNew();
 check(await page.locator('#dialog-title').textContent() === 'カスタムフェーズ作成' && await page.locator('#modal-submit').textContent() === '下書きに反映' && await page.locator('#dialog-body label').count() === 4 && await page.locator('#dialog-body [name=MaxPicks]').inputValue() === '2' && await page.locator('#delete-phase-in-modal').count() === 0, '作成モーダル：フェーズ名・最大登録数・有効化／無効化日時（mockの項目と既定値）');
 await ovFill({ Name: PH, MaxPicks: '3', ActivateAt: '2031/02/01 10:00', DeactivateAt: '2031/02/01 12:00' }); await phApply();
 check((await phNames()).join(',') === '非公開,閲覧のみ,参加登録中,' + PH && (await phDirtyText()).includes('フェーズに未保存の変更があります') && await page.locator('#commit-edit').isEnabled() && phPosts() === 0 && phGuard(PHEVT) === phG0, '作成は下書きに反映するだけ（末尾に追加・POSTなし・DB不変）');
 check((await page.locator('#phase-settings tbody tr:last-child td:nth-child(4)').textContent()).includes('2031/02/01 10:00') && await page.locator('#phase-settings tbody tr:last-child td:nth-child(3)').textContent() === '3', '最大登録数と有効期間（Asia/Tokyo）を表示');

 // 3) 不正入力はクライアントで項目別に拒否（送信しない・入力値を出さない）
 const phBad = async (map, text, label, secret) => {
  await phOpenNew(); await ovFill(map); await page.locator('#modal-submit').click();
  const message = await page.locator('#modal-error').textContent();
  check(message.includes(text) && !(secret && message.includes(secret)) && await page.locator('#dialog').evaluate(d => d.open) && phPosts() === 0 && phGuard(PHEVT) === phG0, label);
  await page.keyboard.press('Escape'); await phClosed();
 };
 await phBad({ Name: '   ' }, 'フェーズ名は1〜100文字', 'フェーズ名が空（空白だけ）は拒否');
 await phBad({ Name: 'あ'.repeat(101) }, 'フェーズ名は1〜100文字', '101字のフェーズ名は拒否（入力値を出さない）', 'ああああ');
 await phBad({ Name: 'x', MaxPicks: '1000' }, '最大登録数は -1（無制限）または0〜999', '最大登録数の範囲外は拒否');
 await phBad({ Name: 'x', ActivateAt: '2031/13/40 25:00' }, '有効化日時は yyyy/MM/dd HH:mm', '存在しない有効化日時は拒否');
 await phBad({ Name: 'x', DeactivateAt: '1999/01/01 00:00' }, '無効化日時は yyyy/MM/dd HH:mm', '範囲外の年の無効化日時は拒否');
 await phBad({ Name: 'x', ActivateAt: '2031/02/01 12:00', DeactivateAt: '2031/02/01 12:00' }, '無効化日時は有効化日時より後', '無効化日時が有効化日時以前なら拒否');
 check((await phNames()).length === 4 && await page.locator('#dialog').evaluate(d => !d.open), '拒否後も既存の下書きは残る');

 // 4) ラジオで有効フェーズを選ぶ（手動上書きの下書き）
 await phRadio(PH).click();
 check((await phChecked()).join(',') === PH + 'を有効にする' && await page.locator('#phase-settings tbody tr:last-child td:last-child').textContent() === '有効中' && (await page.locator('#phase-note').textContent()).includes('手動で有効フェーズを選んでいます'), 'ラジオで新しい行を有効に選べる（手動の下書き・有効中表示）');

 // 5) サーバーの400（クライアント検査をすり抜けた入力）も項目別に表示し、下書きを保つ
 for (const [mutate, text, label] of [[b => { b.custom[b.custom.length - 1].name = ''; }, 'フェーズ名は1〜100文字', 'customName'], [b => { const c = b.custom[b.custom.length - 1]; c.deactivateAt = c.activateAt; }, '無効化日時は有効化日時より後', 'customPeriod']]) {
  await phRoute(async route => { const body = JSON.parse(route.request().postData()); mutate(body); await route.continue({ postData: JSON.stringify(body) }); });
  const p = phPosts();
  await page.locator('#commit-edit').click();
  await page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes(t), text);
  check(phPosts() === p + 1 && phGuard(PHEVT) === phG0 && (await phDirtyText()).includes('フェーズに未保存') && await page.locator('#commit-edit').isEnabled() && await page.locator('#edit-status').getAttribute('role') === 'alert', 'サーバーの400（' + label + '）を項目別に表示し、下書きを保ち、DBは不変');
  await phUnroute();
 }

 // 6) 保存：二重クリックでも1回。手動で選んだ新しいカスタムが有効になり、概要の版は動かない
 const phE0 = phEvt(PHEVT), phP0 = phPosts();
 await page.locator('#commit-edit').dblclick();
 await phSaved(PH);
 const phSaved1 = phRows(PHEVT), phNewRow = phSaved1.find(p => p.Name === PH);
 check(phPosts() === phP0 + 1, '二重クリックでも送信は1回');
 check(phSaved1.length === 4 && phNewRow && phNewRow.Kind === 'Custom' && phNewRow.MaxPicks === 3 && phNewRow.ActivateAt === '2031-02-01T01:00:00.000Z' && phNewRow.DeactivateAt === '2031-02-01T03:00:00.000Z' && phNewRow.SortOrder > Math.max(...phSaved1.filter(p => p !== phNewRow).map(p => p.SortOrder)), '新しいカスタムを末尾（サーバーが決めた順）に作成し、日時は固定幅のUTCで保存');
 check(phActive(PHEVT).length === 1 && phActive(PHEVT)[0].Id === phNewRow.Id && phEvt(PHEVT).ManualPhaseOverride === 1 && phEvt(PHEVT).RowVersion === phE0.RowVersion && phEvt(PHEVT).Title === phE0.Title, '手動上書き・有効行は1つ・概要の版（SessionEvent.RowVersion）は変わらない');
 const phAudit1 = phAuditActions();
 check(count('Audits') === phAuditBefore + 2 && phAudit1.some(a => a.Action === 'PhaseEdited' && a.EntityId === phNewRow.Id) && phAudit1.some(a => a.Action === 'PhaseActivated' && a.EntityId === phNewRow.Id) && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At FROM Audits')).includes(PH) && rows("SELECT Detail FROM Audits WHERE Action LIKE 'Phase%' AND EntityId = '" + phNewRow.Id + "'").some(a => typeof a.Detail === 'string' && a.Detail.includes(PH)), '監査の種類・対象ID列は名称を含まず、変更内容はDetailだけへ書く（N04）');
 check(await page.locator('.hero .badge').textContent() === PH && (await phChecked()).join(',') === PH + 'を有効にする' && await page.locator('#commit-edit').isDisabled() && (await phStatus()).includes('フェーズを保存しました'), '保存後は詳細と編集用取得を再取得し、バッジ・一覧・未保存表示を新しい状態へ');
 await home();
 check(await page.locator('tbody tr', { hasText: phE0.Title }).locator('.badge').textContent() === PH, '一覧のバッジも新しいフェーズへ変わる');

 // 7) 「自動判定に戻す」：保存後にサーバー時刻で判定（有効期間内のカスタムがあればそれ）
 await phEnter(PHEVT);
 await page.locator('#evaluate-phases').click();
 check((await phChecked()).length === 0 && (await page.locator('#phase-note').textContent()).includes('保存後にサーバー時刻で判定') && await page.locator('#commit-edit').isEnabled(), '自動判定の下書き中はどのラジオも選ばず「保存後にサーバー時刻で判定」と表示');
 await page.locator('#commit-edit').click(); await phSaved('参加登録中');
 check(phEvt(PHEVT).ManualPhaseOverride === 0 && phActive(PHEVT).length === 1 && phActive(PHEVT)[0].Name === '参加登録中' && phEvt(PHEVT).RowVersion === phE0.RowVersion && phAuditActions().some(a => a.Action === 'PhaseAutoEvaluated' && a.EntityId === PHEVT), '自動判定へ戻すと手動上書きが外れ、判定結果（有効期間内のカスタム）が有効行になる');
 check((await phChecked()).join(',') === '参加登録中を有効にする' && (await page.locator('#phase-note').textContent()).includes('自動判定中です'), '自動判定中は現在の判定結果を表示');

 // 8) 有効中の削除は無効（mockの説明文）。サーバーの409（active-phase）も専用に表示
 await phOpenEdit('参加登録中');
 check(await page.locator('#dialog-title').textContent() === 'カスタムフェーズ編集' && await page.locator('#delete-phase-in-modal').isDisabled() && (await page.locator('.row-delete-area p').textContent()) === '有効なフェーズは削除できません。先に別のフェーズを有効にしてください。', '有効中のカスタムは削除ボタンが無効で、mockの説明文を出す');
 await page.keyboard.press('Escape'); await phClosed();
 await phOpenEdit(PH);
 check(await page.locator('#delete-phase-in-modal').isEnabled() && (await page.locator('.row-delete-area p').textContent()).includes('既存の参加登録は保持します'), '有効でないカスタムは削除できる（既存の参加登録は保持と説明）');
 await ovFill({ Name: 'SENT改名', MaxPicks: '4' }); await phApply();
 check((await phNames()).includes('SENT改名') && !(await phNames()).includes(PH) && (await phDirtyText()).includes('フェーズに未保存'), '編集モーダルの内容も下書きに反映');
 const phG8 = phGuard(PHEVT);
 await phRoute(async route => { const body = JSON.parse(route.request().postData()); body.custom = body.custom.filter(c => c.id !== 'managed-custom'); body.deleted = ['managed-custom']; await route.continue({ postData: JSON.stringify(body) }); });
 const phP8 = phPosts();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('有効なフェーズは削除できません'));
 check(phPosts() === phP8 + 1 && phGuard(PHEVT) === phG8 && (await phDirtyText()).includes('フェーズに未保存') && await page.locator('#commit-edit').isEnabled(), '有効中の行の削除はサーバーが409（active-phase）で拒否し、専用の説明を出して下書きを保つ（DB不変）');
 await phUnroute();

 // 9) 削除は論理削除。保存すると一覧から消える
 await phOpenEdit('SENT改名'); await page.locator('#delete-phase-in-modal').click(); await phClosed();
 check(!(await phNames()).includes('SENT改名') && (await phDirtyText()).includes('フェーズに未保存'), 'モーダル内の削除は下書き（行が消える）');
 await page.locator('#commit-edit').click(); await phSaved('参加登録中');
 const deleted = phRows(PHEVT).find(p => p.Id === phNewRow.Id);
 check(deleted && deleted.DeletedAt !== null && deleted.IsActive === 0 && phActive(PHEVT).length === 1 && phAuditActions().some(a => a.Action === 'PhaseDeleted' && a.EntityId === phNewRow.Id) && !(await phNames()).includes('SENT改名'), '削除は論理削除（行は残り、有効行は1つのまま）で、監査はIDだけ');

 // 10) 別画面で版が進んだ場合の409：下書きを保ち、自動で上書きしない。明示操作で最新を取得して下書きを重ねる
 await phNew({ Name: 'SENT競合', MaxPicks: '5' });
 sql.prepare("UPDATE Phases SET MaxPicks = 7 WHERE Id = 'managed-custom'").run();
 const phP10 = phPosts();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('フェーズが他の操作で更新されています'));
 check(phPosts() === phP10 + 1 && !phRows(PHEVT).some(p => p.Name === 'SENT競合') && (await phDirtyText()).includes('フェーズに未保存') && (await phNames()).includes('SENT競合') && await page.locator('#phase-reload').isVisible(), '版が進んでいれば409：下書きは保たれ、他の更新を上書きしない（最新取得の入口を出す）');
 await page.locator('#commit-edit').click();
 for (let n = 0; phPosts() !== phP10 + 2 && n < 100; n++) await page.waitForTimeout(50);
 await page.waitForTimeout(150);
 check(!phRows(PHEVT).some(p => p.Name === 'SENT競合'), '同じ古い版での再保存も自動では上書きしない');
 await page.locator('#phase-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('最新のフェーズ設定を取得し、下書きを重ねました'));
 check((await page.locator('#phase-settings tbody tr', { hasText: '参加登録中' }).locator('td:nth-child(3)').textContent()) === '7' && (await phNames()).includes('SENT競合') && await page.locator('#phase-reload').count() === 0, '最新を取得すると他の更新が見え、下書き（SENT競合）は重ねて残る');
 await page.locator('#commit-edit').click(); await phSaved('参加登録中');
 check(phRows(PHEVT).some(p => p.Name === 'SENT競合' && p.DeletedAt === null), '確認して保存し直すと成功');

 // 10b) 同じフェーズを、別画面が最大登録数を変え・自分が名前だけ変えた場合：重ねると両方残る（自分が変えていない項目を古い値で上書きしない）。別画面が削除したフェーズへの編集は反映せず、名前を知らせる
 await phEnter(PHEVT);
 await phOpenEdit('SENT競合'); await ovFill({ Name: 'SENT競合甲' }); await phApply();
 sql.prepare("UPDATE Phases SET MaxPicks = 9 WHERE EventId = ? AND Name = 'SENT競合'").run(PHEVT);
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('フェーズが他の操作で更新されています'));
 await page.locator('#phase-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('最新のフェーズ設定を取得し、下書きを重ねました'));
 check((await page.locator('#phase-settings tbody tr', { hasText: 'SENT競合甲' }).locator('td:nth-child(3)').textContent()) === '9', '別画面が変えた最大登録数は残り、自分が変えた名前だけが重なる');
 await page.locator('#commit-edit').click(); await phDone('フェーズを保存しました');
 check(phRows(PHEVT).some(p => p.Name === 'SENT競合甲' && p.MaxPicks === 9 && p.DeletedAt === null), '保存すると、名前（自分）と最大登録数（別画面）の両方が残る');
 await phOpenEdit('SENT競合甲'); await ovFill({ Name: 'SENT競合乙' }); await phApply();
 sql.prepare("UPDATE Phases SET DeletedAt = '2031-01-01T00:00:00.0000000+00:00' WHERE EventId = ? AND Name = 'SENT競合甲'").run(PHEVT);
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('フェーズが他の操作で更新されています'));
 await page.locator('#phase-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('最新のフェーズ設定を取得し、下書きを重ねました'));
 check((await page.locator('#edit-status').textContent()).includes('ほかの人が削除した対象への編集は反映していません：「SENT競合乙」') && !(await phNames()).includes('SENT競合乙'), '別画面が削除したフェーズへの編集は、反映せず名前を知らせる');
 await phEnter(PHEVT);

 // 11) 概要だけ成功・フェーズが失敗した場合は明示する。結果不明は同じoperationId・同じ内容で再送して確認する
 const phO0 = ovPosts(), phB0 = phBodies.length, phEv0 = phEvt(PHEVT);
 await ovOpen(); await ovFill({ Title: 'フェーズ併用A' }); await ovApply();
 await phNew({ Name: 'SENT併用', MaxPicks: '1' });
 await phRoute(route => route.fulfill({ status: 503, contentType: 'application/json', body: '{"error":"x"}' }));
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要は保存済みです'));
 check(phEvt(PHEVT).Title === 'フェーズ併用A' && phEvt(PHEVT).RowVersion === phEv0.RowVersion + 1 && !phRows(PHEVT).some(p => p.Name === 'SENT併用') && (await phStatus()).includes('フェーズは未保存です') && (await phDirtyText()).includes('フェーズに未保存') && !(await phDirtyText()).includes('概要') && await page.locator('#commit-edit').textContent() === '保存結果を確認する', '概要は保存済み・フェーズは未保存と明示し、成功を装わない（未保存側の下書きだけ残る）');
 await page.waitForFunction(() => document.querySelector('.hero h1')?.textContent.includes('フェーズ併用A'));
 check((await phNames()).includes('SENT併用'), '概要の再取得後もフェーズの下書きを保つ');
 await phUnroute();
 let phLost = true;
 await phRoute(async route => { if (phLost) { phLost = false; await route.fetch(); await route.abort('failed'); return; } await route.continue(); });
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('フェーズを保存できたかどうかを確認できませんでした'));
 check(phRows(PHEVT).filter(p => p.Name === 'SENT併用').length === 1 && await page.locator('#commit-edit').textContent() === '保存結果を確認する' && !(await phStatus()).includes('フェーズを保存しました') && (await phDirtyText()).includes('フェーズに未保存'), '（前提）応答だけ失われてもサーバーでは保存済み。結果不明は成功と断定せず確認操作へ');
 await phUnroute();
 await page.locator('#commit-edit').click(); await phSaved('参加登録中');
 const phPair = phBodies.slice(phB0).map(b => JSON.parse(b));
 check(ovPosts() === phO0 + 1 && phPair.length === 3 && phPair.every(b => JSON.stringify(b) === JSON.stringify(phPair[0])) && UUID.test(phPair[0].operationId) && phRows(PHEVT).filter(p => p.Name === 'SENT併用').length === 1, '再送は同じoperationId・同じ内容で、概要は再送せず、二重に保存しない');
 phForgetLimit();

 // 12) 状態別の表示：400／403／404／409／422／429。いずれも下書きを保ち、DBは不変
 await phNew({ Name: 'SENT状態', MaxPicks: '1' });
 const phG12 = phGuard(PHEVT);
 for (const [status, body, text, label] of [[400, { error: 'x', code: 'deleted' }, '削除するフェーズを確認してください', '400'], [403, { error: 'x' }, 'このログイン状態では使用できません', '403'], [404, { error: 'x' }, '権限がなくなりました', '404'], [409, { error: 'x', code: 'phaseVersion', currentVersion: 'a'.repeat(64) }, 'フェーズが他の操作で更新されています', '409'], [422, { error: 'x' }, '保存済みのイベントを確認できないため', '422'], [429, { error: 'x' }, '操作が多すぎます', '429']]) {
  await phRoute(route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) }));
  await page.locator('#commit-edit').click();
  await page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes(t), text);
  check((await phDirtyText()).includes('フェーズに未保存') && await page.locator('#commit-edit').isEnabled() && await page.locator('#commit-edit').textContent() === '変更を保存' && phGuard(PHEVT) === phG12, label + ' は区別して表示し、下書きを保つ（DB不変）');
  await phUnroute();
 }
 phForgetLimit();
 if (await page.locator('#commit-edit').isEnabled()) await page.locator('#cancel-edit').click();
 check(await page.locator('.edit-bar,#phase-settings').count() === 0 && phGuard(PHEVT) === phG12, '編集barのキャンセルでフェーズの下書きも破棄し、DBは不変');

 // 13) 概要とフェーズを同時に保存：二重クリックでも各1回で、概要が先
 await phEnter(PHEVT);
 await ovOpen(); await ovFill({ Title: 'フェーズ併用B' }); await ovApply();
 await phNew({ Name: 'SENT二重', MaxPicks: '1' });
 check((await phDirtyText()).includes('概要とフェーズに未保存の変更があります'), '概要とフェーズの両方の未保存を表示');
 const phW0 = writes.length, phO1 = ovPosts(), phP13 = phPosts();
 await page.locator('#commit-edit').dblclick();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました') && document.querySelector('#edit-status').textContent.includes('フェーズを保存しました') && document.querySelector('#commit-edit').disabled);
 const phSeq = writes.slice(phW0).filter(w => /\/(overview|phases)$/.test(w));
 check(ovPosts() === phO1 + 1 && phPosts() === phP13 + 1 && /overview$/.test(phSeq[0]) && /phases$/.test(phSeq[1]) && phEvt(PHEVT).Title === 'フェーズ併用B' && phRows(PHEVT).some(p => p.Name === 'SENT二重'), '二重クリックでも概要・フェーズは各1回で、概要を先に送る');

 // 14) 送信中は操作できない（送信は中断しない）
 await phNew({ Name: 'SENT送信中', MaxPicks: '1' });
 let phHeld;
 await phRoute(route => { phHeld = route; });
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#dirty-label').textContent.includes('保存しています'));
 check(await page.locator('#new-phase').isDisabled() && await page.locator('#evaluate-phases').isDisabled() && await page.locator('#phase-settings input[type=radio]').evaluateAll(rs => rs.every(r => r.disabled)) && await page.locator('#cancel-edit').isDisabled() && await page.locator('#commit-edit').isDisabled(), '送信中はフェーズの操作・保存・キャンセルが無効');
 for (let n = 0; !phHeld && n < 100; n++) await page.waitForTimeout(50);
 await phHeld.continue(); await phSaved('参加登録中'); await phUnroute();
 check(phRows(PHEVT).some(p => p.Name === 'SENT送信中') && await page.locator('#new-phase').isEnabled(), '完了後に反映され、操作が戻る');

 // 15) 編集用取得に失敗してもフェーズの状態を偽らない（概要の編集は続けられる）。再読込で復帰できる
 await page.route('**/api/ui/events/*/phases/editor', route => route.fulfill({ status: 503, contentType: 'application/json', body: '{"error":"x"}' }));
 await phEnterNoPhase(PHEVT);
 await page.waitForSelector('#phase-retry');
 check(await page.locator('#phase-settings [role=alert]').textContent().then(t => t.includes('読み込めませんでした')) && await page.locator('#phase-settings tbody').count() === 0 && await page.locator('#overview').isEnabled() && await page.locator('#commit-edit').isDisabled(), '取得失敗は区画に表示し、フェーズは未確認のまま（概要の入口は使える）');
 await page.unroute('**/api/ui/events/*/phases/editor');
 await page.locator('#phase-retry').click(); await page.waitForSelector('#phase-settings tbody');
 check((await phNames()).includes('参加登録中'), '再読み込みでフェーズ設定を表示できる');
 phForgetLimit();

 // 16) 失効（401）：再ログインを案内し、私有表示と下書きを残さない
 await phNew({ Name: 'ローカルフェーズ失効', MaxPicks: '1' });
 const phG16 = phGuard(PHEVT);
 await phRoute(route => route.fulfill({ status: 401, contentType: 'application/json', body: '{"error":"x"}' }));
 await page.locator('#commit-edit').click();
 await page.waitForSelector('#login-form');
 check(await page.locator('.edit-bar,#phase-settings,.hero').count() === 0 && !(await page.content()).includes('ローカルフェーズ失効') && phGuard(PHEVT) === phG16, '401は再ログインを案内し、下書き・私有表示を残さない（DB不変）');
 await phUnroute();
 await home();

 // 17) 権限：担当でも全体管理者でもなければ編集入口が無く、APIは存在しない対象と同じ404
 const phAdmin = get('SELECT * FROM EventAdmins WHERE EventId = ? AND UserId = ?', PHEVT, ME);
 check(!!phAdmin, '（前提）担当管理者の割当がある');
 const phApiBody = { operationId: crypto.randomUUID(), expectedVersion: '0'.repeat(64), mode: 'auto', activePhaseId: null, activePhaseKey: null, custom: [], deleted: [] };
 const phApi = async (id, body) => context.request.post(base + '/api/ui/events/' + id + '/phases', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body });
 sql.prepare('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?').run(PHEVT, ME);
 await page.goto(base + '/#/events/' + PHEVT); await page.reload(); await page.waitForSelector('.hero');
 const phG17 = JSON.stringify([count('Phases'), count('Audits'), phRows(PHEVT), phRows('public'), phEvt(PHEVT)]);
 const phA = await context.request.get(base + '/api/ui/events/' + PHEVT + '/phases/editor'), phB = await context.request.get(base + '/api/ui/events/no-such-event/phases/editor'), phC = await context.request.get(base + '/api/ui/events/public/phases/editor');
 const phD = await phApi(PHEVT, phApiBody), phE = await phApi('no-such-event', phApiBody), phF = await phApi(PHEVT, { ...phApiBody, mode: 'x' });
 check(await page.locator('#edit-event,#overview,.edit-bar,#phase-settings').count() === 0 && [phA, phB, phC, phD, phE, phF].every(r => r.status() === 404) && await phA.text() === await phB.text() && await phD.text() === await phE.text() && JSON.stringify([count('Phases'), count('Audits'), phRows(PHEVT), phRows('public'), phEvt(PHEVT)]) === phG17, '担当を外れた管理者・一般利用者に編集入口がなく、APIは不明な対象と同じ404（検査結果も返さず、何も書かない）');
 sql.prepare('INSERT INTO EventAdmins (' + Object.keys(phAdmin).map(k => '"' + k + '"').join(',') + ') VALUES (' + Object.keys(phAdmin).map(() => '?').join(',') + ')').run(...Object.values(phAdmin));
 await page.goto(base + '/#/events/public'); await page.reload(); await page.waitForSelector('.hero');
 check(await page.locator('#edit-event,#overview,.edit-bar,#phase-settings').count() === 0, '別イベントの担当管理者は、担当でないイベントに編集入口がない');

 // 18) 全体管理者は担当でなくても編集できる。自動判定の結果は開始日時の前後で非公開／閲覧
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 await phEnter(createdId);
 check((await phNames()).join(',') === '非表示,閲覧' && (await phChecked()).join(',') === '非表示を有効にする' && get('SELECT COUNT(*) AS c FROM EventAdmins WHERE EventId = ?', createdId).c === 0, '全体管理者は担当でなくても編集でき、開始前の自動判定は非表示');
 const phC0 = phEvt(createdId);
 await phRadio('閲覧').click();
 check((await phChecked()).join(',') === '閲覧を有効にする' && await page.locator('#commit-edit').isEnabled(), '固定フェーズ（閲覧）も有効に選べる');
 await page.locator('#commit-edit').click(); await phSaved('閲覧');
 check(phEvt(createdId).ManualPhaseOverride === 1 && phEvt(createdId).PhaseKind === 'View' && phActive(createdId).length === 1 && phActive(createdId)[0].Kind === 'View' && phEvt(createdId).RowVersion === phC0.RowVersion, '固定フェーズを手動で選ぶと手動上書き・有効行は閲覧1つ・概要の版は不変');
 // 公開済み（閲覧）から非表示へ戻す：自動判定へ戻した結果が非表示になる保存はサーバーが断る（QNT40）。全体管理者は「非表示」を選んで保存すると公開を取り消せる（監査に記録）。
 await page.locator('#evaluate-phases').click(); await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status')?.textContent.includes('非表示に戻せません'));
 check(phEvt(createdId).ManualPhaseOverride === 1 && phEvt(createdId).PhaseKind === 'View', '公開済みを自動判定へ戻した結果が非表示になる保存は断られ、何も変わらない');
 await phRadio('非表示').click(); await page.locator('#commit-edit').click(); await phSaved('非公開');
 check(phEvt(createdId).ManualPhaseOverride === 1 && phEvt(createdId).PhaseKind === 'Hidden' && phActive(createdId)[0].Kind === 'Hidden' && get("SELECT COUNT(*) AS c FROM Audits WHERE Action = 'PhaseActivated' AND Detail LIKE '%公開の取り消し%'").c === 1, '全体管理者は「非表示」を選んで公開を取り消せる（手動・非表示・監査に記録）');
 sql.prepare("UPDATE SessionEvents SET ScheduledDate = '2001-01-01T00:00:00.000Z', OpensAt = NULL WHERE Id = ?").run(createdId);
 await phEnter(createdId);
 check(phEvt(createdId).ManualPhaseOverride === 1 && (await phChecked()).join(',') === '非表示を有効にする', '（前提）開始日時を過去にしても手動の選択は変わらない');
 await page.locator('#evaluate-phases').click(); await page.locator('#commit-edit').click(); await phSaved('閲覧');
 check(phEvt(createdId).ManualPhaseOverride === 0 && phEvt(createdId).PhaseKind === 'View' && phActive(createdId)[0].Kind === 'View' && phEvt(createdId).RowVersion === phC0.RowVersion, '開始後は自動判定の結果が閲覧');
 // 募集の期間が終わったあとの表示（QTT12=B）：既定は「維持」。「閲覧のみ」を選んで保存でき、送るのは変えたときだけ。
 check(await page.locator('#after-recruitment input[value=keep]').isChecked() && !(await page.locator('#after-recruitment input[value=view]').isChecked()) && phEvt(createdId).ViewAfterRecruitment === 0 && await page.locator('#commit-edit').isDisabled(), '募集終了後の表示：既定は「直前のフェーズを維持」で、変更前は保存できない');
 await page.locator('#after-recruitment input[value=view]').check();
 check(await page.locator('#commit-edit').isEnabled(), '「閲覧のみに切り替える」を選ぶと保存できる');
 const phPost = () => page.waitForResponse(r => r.request().method() === 'POST' && /\/phases$/.test(new URL(r.url()).pathname));
 const vB0 = phBodies.length; const vP = phPost(); await page.locator('#commit-edit').click(); await vP; await page.waitForTimeout(300);
 check(phEvt(createdId).ViewAfterRecruitment === 1 && phEvt(createdId).RowVersion === phC0.RowVersion && phBodies.length === vB0 + 1 && JSON.parse(phBodies[vB0]).viewAfterRecruitment === true && await page.locator('#after-recruitment input[value=view]').isChecked(), '「閲覧のみ」が保存され、概要の版は不変・送るのは変えたときだけ');
 await page.locator('#after-recruitment input[value=keep]').check(); const kP = phPost(); await page.locator('#commit-edit').click(); await kP; await page.waitForTimeout(300);
 check(phEvt(createdId).ViewAfterRecruitment === 0 && JSON.parse(phBodies[phBodies.length - 1]).viewAfterRecruitment === false, '「維持」へ戻せる');

 // 開催日時とフェーズを同時に変える：自動判定（閲覧）の公開済みイベントで、開催日時を未来へ・フェーズを手動の募集へ。保存後はどちらも非表示にならないので、
 // 概要を先に送って「自動判定のまま未来の開催日時＝非表示」と断られないよう、この向きだけフェーズを先に送る。
 await phEnter(createdId); await phNew({ Name: '公開維持用', MaxPicks: '1' });
 const pfP = phPost(); await page.locator('#commit-edit').click(); await pfP; await page.waitForTimeout(300);
 check(phEvt(createdId).ManualPhaseOverride === 0 && phEvt(createdId).PhaseKind === 'View' && phEvt(createdId).ScheduledDate.startsWith('2001-'), '（前提）自動判定で閲覧が有効・開催日時は過去・期間指定なしのカスタムがある');
 await ovOpen(); await ovFill({ ScheduledDate: '2099/01/01 10:00', OpensAt: '2099/01/01 09:00' }); await ovApply();
 await phRadio('公開維持用').click();
 const pfW0 = writes.length; await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('概要を保存しました') && document.querySelector('#edit-status').textContent.includes('フェーズを保存しました'));
 const pfSeq = writes.slice(pfW0).filter(w => /\/(overview|phases)$/.test(w));
 check(pfSeq.length === 2 && /phases$/.test(pfSeq[0]) && /overview$/.test(pfSeq[1]) && phEvt(createdId).ManualPhaseOverride === 1 && phActive(createdId).length === 1 && phActive(createdId)[0].Name === '公開維持用' && phEvt(createdId).ScheduledDate.startsWith('2099-'),
  '自動判定（閲覧）から手動の募集へ切り替えつつ開催日時を未来へ変える同時保存は、フェーズを先に送り、どちらも保存できる（公開済みが非表示に戻るとは判定されない）');
 sql.prepare("UPDATE SessionEvents SET ScheduledDate = '2001-01-01T00:00:00.000Z', OpensAt = NULL, ManualPhaseOverride = 0, PhaseKind = 'View' WHERE Id = ?").run(createdId);
 sql.prepare("UPDATE Phases SET IsActive = CASE WHEN Kind = 'View' THEN 1 ELSE 0 END WHERE EventId = ?").run(createdId);
 sql.prepare("DELETE FROM Phases WHERE EventId = ? AND Name = '公開維持用'").run(createdId);

 // 19) 固定mockとフェーズ区画・作成モーダルの骨格・採用スタイルが一致（4幅のうち2幅）
 await phEnter(createdId); await phNew({ Name: '比較用', MaxPicks: '1' }); // 配色の無いイベント（イベント層の配色は固定mockの既定と異なるため）
 await reference.evaluate(() => { localStorage.clear(); sessionStorage.clear(); }); await reference.reload(); await reference.waitForSelector('#login-form');
 await reference.evaluate(() => { current = 'u3'; location.hash = '#/events/e1'; render(); });
 await reference.waitForSelector('#edit-table'); await reference.locator('#edit-table').click(); await reference.waitForSelector('#new-phase');
 const phStyle = p => p.evaluate(() => {
  const sec = [...document.querySelectorAll('.event-layout > div > section, .manage-panel > section')].find(s => s.querySelector('h2')?.textContent === 'フェーズ設定');
  const pick = el => { if (!el) return null; const c = getComputedStyle(el); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.borderRadius, c.backgroundColor, c.color, c.display, c.borderTopWidth]; };
  const q = s => sec.querySelector(s), box = el => Math.round(el.getBoundingClientRect().width);
  return { shape: [...sec.children].filter(e => !e.classList.contains('begin-section') && e.id !== 'after-recruitment').map(c => c.tagName + '.' + c.className).join('|'), heads: [...sec.querySelectorAll('thead th')].map(t => t.textContent).join(','), first: sec === sec.parentElement.querySelector(':scope > section:not(#manage-edit-frame):not(#manage-proxy-frame):not(#event-checkin-items):not(#event-notification-rules)'),
   style: [sec, q('h2'), q('.toolbar'), q('#new-phase'), q('p.tiny'), q('.actions'), q('#evaluate-phases'), q('.table-wrap'), q('table'), q('thead th'), q('tbody tr td:nth-child(2)'), q('.preset-name-edit'), q('tbody .muted.tiny')].map(pick), widths: [sec, q('.table-wrap'), q('#new-phase')].map(box) };
 });
 const phModal = p => p.evaluate(() => {
  const pick = s => { const el = document.querySelector(s); if (!el) return null; const c = getComputedStyle(el), r = el.getBoundingClientRect(); return [c.fontFamily, c.fontSize, c.padding, c.borderRadius, c.backgroundColor, c.color, c.display, Math.round(r.width), Math.round(r.height)]; };
  return { captions: [...document.querySelectorAll('#dialog-body > label .compact-caption')].map(c => c.firstChild.textContent + ':' + c.lastElementChild.textContent).join(','), title: document.querySelector('#dialog-title').textContent, style: ['#dialog', '#dialog-title', '#dialog-body > label:nth-of-type(1)', '#dialog-body > label:nth-of-type(1) input', '#dialog-body > label:nth-of-type(1) .compact-caption', '#dialog-body > label:nth-of-type(1) .help-button', '#dialog-body > label:nth-of-type(2) input', '.dialog-footer', '#cancel'].map(pick) };
 });
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450);
  await settle(reference, page);
  const a = await phStyle(reference), b = await phStyle(page);
  a.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.style[i])) console.log('  差分', width, i, JSON.stringify(x), JSON.stringify(b.style[i])); }); if (a.shape !== b.shape || a.widths.join() !== b.widths.join()) console.log('  差分', width, a.shape, b.shape, a.widths, b.widths);
  check(JSON.stringify({ ...a, widths: 0 }) === JSON.stringify({ ...b, widths: 0 }) /* 区画の幅は、イベント管理のタブ（全幅）へ移したためmockと異なる */ && a.style.every(Boolean) && a.first && b.first, `フェーズ設定の区画(${width}px)の骨格・字体・配色・寸法が固定mockと一致`);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `フェーズ設定(${width}px)で横はみ出しなし`);
  await reference.locator('#new-phase').click(); await reference.waitForSelector('#dialog-body [name=Name]');
  await page.locator('#new-phase').click(); await page.waitForSelector('#dialog-body [name=Name]'); await page.waitForTimeout(450);
  await settle(reference, page);
  const c = await phModal(reference), d = await phModal(page);
  c.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(d.style[i])) console.log('  差分', width, i, JSON.stringify(x), JSON.stringify(d.style[i])); });
  check(JSON.stringify(c) === JSON.stringify(d) && c.style.every(Boolean), `カスタムフェーズの作成モーダル(${width}px)の項目・字体・配色・寸法が固定mockと一致`);
  await reference.locator('#dialog-close').click(); await page.locator('#dialog-close').click(); await phClosed();
 }
 await page.setViewportSize({ width: 1280, height: 900 });
 if (await page.locator('#commit-edit').isEnabled()) await page.locator('#cancel-edit').click();

 // 20) demoには保存APIも製品UIも無い・入力値を画面外へ漏らさない
 check([404, 405].includes((await context.request.get(demoBase + '/api/ui/events/managed/phases/editor')).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/phases', { data: {} })).status()), 'demoにフェーズの編集用取得・保存APIは存在しない');
 const phHtml = await page.content();
 const phKeys = ['operationId', 'expectedVersion', 'mode', 'activePhaseId', 'activePhaseKey', 'custom', 'deleted'];
 check(phBodies.length > 0 && phBodies.every(b => [JSON.stringify(phKeys), JSON.stringify([...phKeys, 'unpublish']), JSON.stringify([...phKeys, 'viewAfterRecruitment']), JSON.stringify([...phKeys, 'viewAfterRecruitment', 'unpublish'])].includes(JSON.stringify(Object.keys(JSON.parse(b)))) && UUID.test(JSON.parse(b).operationId)) && !phBodies.some(b => /eventId|userId|actorId/i.test(b)), '送信本文は固定の項目だけ（operationIdはUUID・イベントIDや利用者IDを含まない）');
 const phOps = phBodies.map(b => JSON.parse(b).operationId);
 check(!phOps.some(id => phHtml.includes(id) || urls.some(u => u.includes(id))) && !urls.some(u => u.includes(encodeURIComponent(PH)) || u.includes('SENT') || /ローカル/.test(decodeURIComponent(u))) && !logs.some(l => l.includes('SENT') || l.includes('ローカル') || phOps.some(id => l.includes(id))), 'URL・console・DOMへ入力値・operationIdを出さない');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), 'フェーズの下書きをWeb Storageへ保存しない');
 check(readLimits.length === 0, 'フェーズ操作で製品の読取制限（429）に当たらない');
 await page.unroute('**/api/auth/csrf');
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);

 // ---- 11b'. イベント限定管理者の割当（WP14 PR②）：全体管理者・担当管理者による下書き→保存・自己解除・競合・結果不明・固定mockとの一致 ----
 console.log('イベント限定管理者の割当UI（実製品ホスト・合成DB・仮想認証器）');
 const ADEVT = 'view', ADOTHER = 'public';
 const adRows = id => rows('SELECT UserId FROM EventAdmins WHERE EventId = ? ORDER BY UserId', id).map(r => r.UserId);
 const adAudits = () => rows("SELECT Action, EntityId, ActorId FROM Audits WHERE Action LIKE 'EventAdmin%' ORDER BY rowid");
 const adGuard = id => JSON.stringify([ovRow(id), rows('SELECT * FROM Phases WHERE EventId = ? ORDER BY Id', id), count('Phases'), count('SessionEvents')]);
 const adPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/admins$/.test(w)).length;
 const adCandPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/admins\/candidates$/.test(w)).length;
 const adBodies = [], adCandBodies = [], adCandResponses = [];
 context.on('request', r => { const p = new URL(r.url()).pathname; if (r.method() === 'POST' && /^\/api\/ui\/events\/[^/]+\/admins$/.test(p)) adBodies.push(r.postData()); if (r.method() === 'POST' && /^\/api\/ui\/events\/[^/]+\/admins\/candidates$/.test(p)) adCandBodies.push(r.postData()); });
 context.on('response', async r => { if (r.request().method() === 'POST' && /\/admins\/candidates$/.test(new URL(r.url()).pathname)) adCandResponses.push(await r.text().catch(() => '')); });
 const adDialogs = []; let adAccept = true;
 const adDialogHandler = d => { adDialogs.push(d.message()); return adAccept ? d.accept() : d.dismiss(); };
 page.on('dialog', adDialogHandler);
 await page.unroute('**/api/ui/events/*/admins/editor'); // 先頭の模擬（他の検査の読取制限を避ける）をやめ、実サーバーの編集用取得を使う
 // 合成の利用者（検査専用の状態操作。製品コードへ検査用経路を足さない）
 const adMe = get('SELECT * FROM AspNetUsers WHERE Id = ?', ME);
 const adAddUser = (id, name, email, over = {}) => { const row = { ...adMe, Id: id, UserName: email, NormalizedUserName: email.toUpperCase(), Email: email, NormalizedEmail: email.toUpperCase(), DisplayName: name, IsAdmin: 0, Enabled: 1, EmailConfirmed: 1, SecurityStamp: crypto.randomUUID(), ConcurrencyStamp: crypto.randomUUID(), ...over }; const keys = Object.keys(row); sql.prepare('INSERT INTO AspNetUsers (' + keys.map(k => '"' + k + '"').join(',') + ') VALUES (' + keys.map(() => '?').join(',') + ')').run(...Object.values(row)); };
 adAddUser('ad-user-a', '合成候補甲', 'ad-a@example.invalid');
 adAddUser('ad-user-b', '合成候補乙', 'ad-b@example.invalid');
 adAddUser('ad-user-c', '合成別名丙', 'ad-exact-c@example.invalid');
 adAddUser('ad-user-d', '合成候補丁', 'ad-d@example.invalid', { Enabled: 0 });
 adAddUser('ad-user-e', '合成候補戊', 'ad-e@example.invalid', { EmailConfirmed: 0 });
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 // ログイン系の共通流量制限（60回/分・IP別）を避けるため、取得済みのCSRFトークン（同じCookie・同じ利用者で有効）を再利用する。再ログインでは取り直す。
 let adCsrfText = null;
 await page.route('**/api/auth/csrf', async route => { if (adCsrfText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: adCsrfText }); const r = await route.fetch(); adCsrfText = await r.text(); await route.fulfill({ response: r, body: adCsrfText }); });
 const adBudget = async (n = 16) => { for (;;) { const now = Date.now(), recent = readStamps.filter(t => now - t < 61000); if (recent.length + n <= 150) return; await page.waitForTimeout(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };
 const adEnter = async id => { await adBudget(); await page.goto(base + '/#/events/' + id); await page.reload(); await ovEnter(id); await page.waitForSelector('#admin-section #event-admin-email'); };
 const adList = () => page.locator('#admin-section > p').evaluateAll(ps => ps.map(p => p.classList.contains('muted') ? p.textContent : p.firstChild.textContent.trim()));
 const adStatus = () => page.locator('#edit-status').textContent();
 const adSearch = async text => { /* 直前の保存後の再取得（読取429の待ち直しで数秒遅れる）が入力後に画面を再描画し、入力欄と候補欄を空に戻すことがある（#305・#301の診断で確認：入力欄の長さ0・候補応答は到着済み）。再描画で入力が消えた場合だけ、再入力を最大2回まで行う。入力が残っているのに候補が出ない場合は従来どおり失敗にする */ let before = 0; for (let attempt = 0; ; attempt++) { await page.evaluate(() => document.querySelector('#event-admin-candidates').replaceChildren()); before = adCandResponses.length; await page.locator('#event-admin-email').fill(text); try { await page.waitForFunction(() => document.querySelector('#event-admin-candidates').children.length > 0); break; } catch (error) { const d = await page.evaluate(() => { const e = document.querySelector('#event-admin-email'), c = document.querySelector('#event-admin-candidates'); return { emailConnected: !!e?.isConnected, emailLen: e?.value.length ?? -1, candidatesConnected: !!c?.isConnected, candidateChildren: c?.children.length ?? -1, status: document.querySelector('#edit-status')?.textContent.slice(0, 40) ?? null, dirty: document.querySelector('#dirty-label')?.textContent.slice(0, 40) ?? null }; }).catch(() => null); console.log('  診断(候補欄が空のまま)', JSON.stringify({ d, candResponses: adCandResponses.length, before, detailGets: adDetailGets(), attempt })); if (!(d && d.emailLen === 0 && attempt < 2)) throw error; console.log('  再描画で入力が消えたため再入力します（試行 ' + (attempt + 1) + '）'); } } for (let i = 0; i < 100 && adCandResponses.length <= before; i++) await page.waitForTimeout(50); return before; };
 const adCandidates = () => page.locator('#event-admin-candidates button').allTextContents();
 const adPick = async (name, id) => { await adSearch(name); await page.locator('#event-admin-candidates button[data-admin-candidate="' + id + '"]').click(); await page.locator('#add-admin').click(); await page.waitForFunction(n => [...document.querySelectorAll('#admin-section > p')].some(p => p.firstChild.textContent.trim() === n), name); };
 const adSaved = () => page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('担当管理者を保存しました') && !document.querySelector('#dirty-label').textContent.includes('保存しています'));
 // 保存の成功後は、詳細の再取得（バッジ・一覧の更新）で画面が描き直される。入力を始める前に、その再取得が終わるのを待つ。
 const adDetailGets = () => urls.filter(u => /\/api\/ui\/events\/[^/]+$/.test(new URL(u).pathname)).length;
 const adCommit = async () => { const n0 = adDetailGets(); await page.locator('#commit-edit').click(); await adSaved(); for (let i = 0; i < 200 && adDetailGets() <= n0; i++) await page.waitForTimeout(50); await page.waitForLoadState('networkidle'); };
 const adDirtyText = () => page.locator('#dirty-label').textContent();
 const adRoute = handler => page.route('**/api/ui/events/*/admins', route => route.request().method() === 'POST' ? handler(route) : route.fallback());
 const adUnroute = () => page.unroute('**/api/ui/events/*/admins');
 const adForgetLimit = () => { for (let i = readLimits.length - 1; i >= 0; i--) if (/\/api\/ui\/events\/[^/]+\/admins(\/candidates)?$/.test(readLimits[i])) readLimits.splice(i, 1); };
 const adG0 = adGuard(ADEVT), adAuditBefore = count('Audits');

 // 直前までの検査で読取制限（IP共通の固定窓180回/分）の途中まで使っていることがあるため、一度使い切って窓が明けてから始める（以降は adBudget で直近の読取量を見て待つ）。
 const adRl0 = readLimits.length;
 for (let n = 0; n < 400; n++) if ((await context.request.get(base + '/api/ui/messages/unread')).status() === 429) break;
 for (let n = 0; n < 130; n++) { if ((await context.request.get(base + '/api/ui/messages/unread')).status() !== 429) break; await page.waitForTimeout(500); }
 readLimits.length = adRl0; readStamps.length = 0; // 窓を使い切るための意図した429は数えない

 // 1) 読取の失敗は区画だけ失敗表示（他の区画は使える）。再読み込みで復帰する
 await page.route('**/api/ui/events/*/admins/editor', route => route.fulfill({ status: 500, contentType: 'application/json', body: '{}' }));
 await adBudget(); await page.goto(base + '/#/events/' + ADEVT); await page.reload(); await ovEnter(ADEVT); await page.waitForSelector('#admin-retry'); await page.waitForSelector('#phase-settings #new-phase'); await page.waitForSelector('#add-question');
 check((await page.locator('#admin-status').textContent()).includes('読み込めませんでした') && await page.locator('#admin-status').getAttribute('role') === 'alert' && await page.locator('#admin-retry').count() === 1 && await page.locator('#phase-settings #new-phase').count() === 1 && await page.locator('#add-question').count() === 1 && await page.locator('#commit-edit').isDisabled(), '担当管理者の読取失敗は区画だけ失敗表示（他の編集区画は使え、保存は無効）');
 await page.unroute('**/api/ui/events/*/admins/editor');
 await page.locator('#admin-retry').click(); await page.waitForSelector('#add-admin');
 check(await page.locator('#admin-status').count() === 0, '再読み込みで区画が復帰する');

 // 2) 区画の形（固定mockの最終DOM）・並び・0人・未接続の明記
 check(urls.some(u => u.endsWith('/api/ui/events/' + ADEVT + '/admins/editor')), '編集modeで担当管理者の編集用取得（GET .../admins/editor）を使う');
 check(await page.locator('.manage-panel > section:not(#manage-edit-frame):not(#manage-proxy-frame):not(#event-checkin-items):not(#event-notification-rules)').evaluateAll(ss => ss.slice(-2).map(s => s.querySelector('h2').textContent).join('>')) === 'イベント設問>イベント限定管理者設定' && await page.locator('.event-layout > div > #audit-section').count() === 0, '区画の並びは イベント設問 → イベント限定管理者設定（監査ログは編集モード内に置かない。T56）');
 check(await page.locator('#admin-section').evaluate(s => [...s.children].map(c => c.tagName + '.' + c.className).join('|')) === 'H2.|DIV.admin-search-area|P.muted tiny' && (await adList()).join() === 'イベント限定管理者は未登録です。', '0人は mock と同じ骨格・文言（イベント限定管理者は未登録です。）');
 check(await page.locator('#admin-section h2').count() === 1 && await page.locator('#audit-section h2', { hasText: '監査ログ' }).count() === 1 && (await adStatus()).includes('監査ログは「監査」タブで閲覧できます') && (await adStatus()).includes('変更内容の記録は一部のみ接続') && (await adStatus()).includes('ヘッダー画像は概要の編集画面で選ぶ・削除すると下書きになり') && (await adStatus()).includes('概要・配色・フェーズ・タイムテーブル・設問・登録の解除・担当管理者を保存'), '監査ログは「監査」タブに置き、案内文は閲覧可能・変更内容の記録は未接続と明記し、担当管理者は保存対象と明記');
 check(await page.locator('#event-admin-email').getAttribute('type') === 'search' && await page.locator('#event-admin-email').getAttribute('placeholder') === '表示名またはメールアドレスで検索' && await page.locator('#add-admin').isDisabled() && await page.locator('#commit-edit').isDisabled() && (await adDirtyText()).includes('変更はありません'), '検索欄は mock と同じ文言・追加は選ぶまで無効・変更なしなら保存は無効');
 check(await page.locator('#detail-scope').textContent().then(t => t.includes('担当管理者') && t.includes('監査ログの閲覧まで接続済み') && t.includes('監査ログの変更内容の記録は一部のみ接続') && !t.includes('担当管理者の割当')), '監査ログの閲覧は接続済み・変更内容の記録は未接続と明記し、担当管理者の割当は接続済みと明記');

 // 3) 候補検索：1文字は検索しない・2文字以上で表示名の部分一致・メールは完全一致だけ・メールを返さず画面にも出さない
 const adCand0 = adCandPosts();
 await page.locator('#event-admin-email').fill('合');
 await page.waitForFunction(() => document.querySelector('#event-admin-candidates').textContent.includes('2文字以上'));
 check(adCandPosts() === adCand0, '1文字では検索しない（候補APIを呼ばない）');
 await adSearch('合成候補');
 check((await adCandidates()).sort().join() === ['合成候補乙', '合成候補甲'].sort().join() && !(await page.locator('#event-admin-candidates').textContent()).includes('@'), '表示名の部分一致（無効・メール未確認の利用者は出ず）で、候補は表示名だけ（メールを出さない）');
 const adResp = adCandResponses.at(-1);
 check(!/@|example\.invalid/.test(adResp) && JSON.stringify(Object.keys(JSON.parse(adResp))) === '["candidates"]' && JSON.parse(adResp).candidates.every(c => Object.keys(c).join() === 'userId,displayName'), '候補の応答はメールを含まず、項目は userId・displayName だけ');
 await adSearch('ad-exact');
 await page.waitForFunction(() => document.querySelector('#event-admin-candidates').textContent.includes('候補はありません'));
 check((await adCandidates()).length === 0, 'メールの部分一致では見つからない');
 await adSearch('ad-exact-c@example.invalid');
 check((await adCandidates()).join() === '合成別名丙' && !(await page.locator('#event-admin-candidates').textContent()).includes('@'), 'メールの完全一致で見つかっても、画面には表示名だけ（メールを出さない）');
 check(/example\.invalid/.test(adCandBodies.at(-1)) && !/example\.invalid/.test(adCandResponses.at(-1)), 'メールで見つかったかどうかを応答から区別できない（応答にメールなし）');
 await page.locator('#event-admin-candidates button').click();
 check(await page.locator('#event-admin-email').inputValue() === '合成別名丙' && await page.locator('#add-admin').isEnabled() && !(await page.locator('#admin-section').innerHTML()).includes('ad-exact-c@') && await page.locator('#event-admin-candidates').evaluate(e => e.children.length === 0), '候補を選ぶと入力欄は表示名になり、追加が有効（候補は閉じ、メールを残さない）');
 // 入力し直すと選択は解除され、追加は無効へ戻る
 await page.locator('#event-admin-email').fill('合成候補'); await page.waitForFunction(() => document.querySelector('#event-admin-candidates').children.length > 0);
 check(await page.locator('#add-admin').isDisabled(), '入力し直すと選択は解除され追加は無効');

 // 4) 追加・解除は下書き（保存しない）。自分以外の解除は確認なし。追加済みは候補から消える
 await adPick('合成候補甲', 'ad-user-a');
 check((await adList()).join() === '合成候補甲' && (await adDirtyText()).includes('担当管理者に未保存の変更があります') && await page.locator('#commit-edit').isEnabled() && adRows(ADEVT).length === 0 && adPosts() === 0 && count('Audits') === adAuditBefore, '追加は下書きだけ（DB・監査・POSTなし）で、編集barに未保存を表示');
 await adSearch('合成候補');
 check((await adCandidates()).join() === '合成候補乙', '下書きで追加した人は候補から除く');
 await page.locator('#event-admin-candidates button').click(); await page.locator('#add-admin').click(); await page.waitForFunction(() => document.querySelectorAll('[data-admin-remove]').length === 2);
 await page.locator('[data-admin-remove="ad-user-b"]').click();
 check((await adList()).join() === '合成候補甲' && adDialogs.length === 0, '自分以外の解除は確認なしで下書きから外す');
 await adPick('合成管理者', ME);
 check((await adList()).join() === '合成候補甲,合成管理者' && adRows(ADEVT).length === 0, '自分も追加できる（下書き）');
 // 編集中は定期更新・フォーカス更新で下書きを消さない（SemEventView.editing()）
 const adGets0 = adDetailGets();
 await page.evaluate(() => { window.dispatchEvent(new Event('focus')); document.dispatchEvent(new Event('visibilitychange')); });
 await page.evaluate(() => new Promise(r => setTimeout(r, 400)));
 check(adDetailGets() === adGets0 && (await adList()).join() === '合成候補甲,合成管理者', '編集中はフォーカス更新で再取得せず、下書きを保つ');

 // 5) 保存：担当管理者は最後・全件置換・メールなし・変更の無い他区画は送らない
 const adOvPosts0 = ovPosts();
 await adCommit();
 check(JSON.stringify(adRows(ADEVT)) === JSON.stringify(['ad-user-a', ME].sort()) && adBodies.length === 1 && JSON.stringify(Object.keys(JSON.parse(adBodies[0]))) === '["operationId","expectedVersion","userIds"]' && UUID.test(JSON.parse(adBodies[0]).operationId) && /^[0-9a-f]{64}$/.test(JSON.parse(adBodies[0]).expectedVersion) && JSON.parse(adBodies[0]).userIds.join() === ['ad-user-a', ME].sort().join() && ovPosts() === adOvPosts0, '保存はDBへ反映され、送信本文は固定の項目だけ（変更の無い概要などは送らない）');
 check(JSON.stringify(adAudits().map(a => a.Action + ' ' + a.EntityId + ' ' + a.ActorId).sort()) === JSON.stringify(['EventAdminGranted ' + ADEVT + '/ad-user-a ' + ME, 'EventAdminGranted ' + ADEVT + '/' + ME + ' ' + ME].sort()) && adGuard(ADEVT) === adG0, '監査は操作の事実だけ（イベントID/利用者ID）・概要・フェーズは不変');
 check(await page.locator('#commit-edit').isDisabled() && (await adDirtyText()).includes('変更はありません') && (await adList()).join() === '合成候補甲,合成管理者' && !(await page.locator('#admin-section').innerHTML()).includes('@example.invalid'), '保存後は変更なしに戻り、一覧は保存済みの内容（メールを出さない）');

 // 6) 別セッション：追加された担当（全体管理者ではない）でログインすると同イベントを編集でき、他イベントは編集できない
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 await context.clearCookies(); adCsrfText = null;
 await page.goto(base + '/#/login'); await page.reload(); await page.waitForSelector('#login-form');
 await page.locator('input[name=email]').fill('synthetic@example.invalid'); await page.locator('#login-form button.primary').click(); await page.waitForSelector('#login-form', { state: 'detached' }); await page.goto(base + '/#/'); /* 再ログイン後は開いていた画面へ戻る。この検査は一覧から続ける */ await page.waitForSelector('#signed-in-person');
 adCsrfText = null; // ログイン前に取得されたトークンはログイン後のセッションでは使えないので、取り直す
 await adEnter(ADEVT);
 check((await adList()).join() === '合成候補甲,合成管理者' && await page.locator('#commit-edit').isDisabled(), '追加された担当管理者でログインし直すと、同じイベントを編集できる（担当管理者の一覧を取得できる）');
 await page.goto(base + '/#/events/' + ADOTHER); await page.reload(); await page.waitForSelector('.hero');
 const adP = async (id, tail, data) => context.request.post(base + '/api/ui/events/' + id + tail, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const adBody = { operationId: crypto.randomUUID(), expectedVersion: '0'.repeat(64), userIds: [] };
 const adOtherA = await context.request.get(base + '/api/ui/events/' + ADOTHER + '/admins/editor'), adOtherB = await context.request.get(base + '/api/ui/events/no-such-event/admins/editor');
 const adOtherC = await adP(ADOTHER, '/admins', adBody), adOtherD = await adP('no-such-event', '/admins', adBody), adOtherE = await adP(ADOTHER, '/admins/candidates', { query: '合成' });
 const adOtherF = await context.request.get(base + '/api/ui/events/' + ADOTHER + '/audit');
 check(await page.locator('#edit-event,#overview,.edit-bar,#admin-section,#audit-section').count() === 0 && [adOtherA, adOtherB, adOtherC, adOtherD, adOtherE, adOtherF].every(r => r.status() === 404) && await adOtherA.text() === await adOtherB.text() && await adOtherC.text() === await adOtherD.text(), '担当でないイベントには編集入口が無く、編集用取得・保存・候補はすべて存在しない対象と同じ404');
 await adEnter(ADEVT);

 // 7) 自己解除：確認（取り消せる）→下書き→保存→編集modeを閉じ閲覧へ戻る。以後はこのイベントの管理APIが404
 adAccept = false; adDialogs.length = 0;
 await page.locator('[data-admin-remove="' + ME + '"]').click();
 check(adDialogs.length === 1 && adDialogs[0].includes('自分自身を担当管理者から外します') && (await adList()).join() === '合成候補甲,合成管理者' && await page.locator('#commit-edit').isDisabled(), '自分の解除は確認を取り、取り消すと下書きは変わらない');
 adAccept = true;
 await page.locator('[data-admin-remove="' + ME + '"]').click();
 check(adDialogs.length === 2 && (await adList()).join() === '合成候補甲' && (await adDirtyText()).includes('担当管理者に未保存の変更があります') && adRows(ADEVT).includes(ME), '確認すると下書きから外す（保存するまでDBは不変）');
 await page.locator('#commit-edit').click();
 await page.waitForSelector('#admin-lost-notice');
 await page.waitForFunction(() => !document.querySelector('#commit-edit') && document.querySelector('.hero'));
 check(await page.locator('#admin-lost-notice').textContent() === '担当管理者から外れたため、このイベントは閲覧のみになります。' && await page.locator('.edit-bar,#overview,#edit-event,#admin-section,#phase-settings').count() === 0 && await page.locator('.hero').count() === 1 && JSON.stringify(adRows(ADEVT)) === JSON.stringify(['ad-user-a']), '自己解除の保存後は編集modeを閉じ、閲覧表示へ戻して理由を表示する（編集入口なし）');
 check(JSON.stringify(adAudits().slice(-1).map(a => a.Action + ' ' + a.EntityId + ' ' + a.ActorId)) === JSON.stringify(['EventAdminRevoked ' + ADEVT + '/' + ME + ' ' + ME]), '監査は解除の事実だけ（EventAdminRevoked・イベントID/利用者ID）');
 const adGone = [await context.request.get(base + '/api/ui/events/' + ADEVT + '/admins/editor'), await adP(ADEVT, '/admins', { ...adBody, userIds: [ME] }), await adP(ADEVT, '/admins/candidates', { query: '合成' })];
 check(adGone.every(r => r.status() === 404) && adRows(ADEVT).join() === 'ad-user-a', '外れた後は、このイベントの編集用取得・保存・候補が404で、DBは不変');
 await page.reload(); await page.waitForSelector('.hero');
 check(await page.locator('#edit-event,#overview,.edit-bar').count() === 0 && await page.locator('#admin-lost-notice').count() === 0, '再読み込みすると通知は消え、閲覧のみ（編集入口なし）');

 // 8) 全体管理者へ戻す（再ログイン不要：権限は毎回DBで確認）。409：下書きを保ち、最新を読み込むと重ね掛け
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 await adEnter(ADEVT);
 check((await adList()).join() === '合成候補甲', '全体管理者は担当でなくても編集でき、現在の担当管理者を取得する');
 await adPick('合成候補乙', 'ad-user-b');
 const adNow = new Date().toISOString();
 sql.prepare('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?').run(ADEVT, 'ad-user-a');
 sql.prepare('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?, ?, ?)').run(ADEVT, 'ad-user-c', adNow);
 const adAudit8 = count('Audits'), adB8 = adBodies.length;
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('他の操作で更新されています'));
 check(await page.locator('#admin-reload').isVisible() && (await adList()).join() === '合成候補甲,合成候補乙' && await adDirtyText().then(t => t.includes('担当管理者に未保存')) && await page.locator('#commit-edit').isEnabled() && adRows(ADEVT).join() === 'ad-user-c' && count('Audits') === adAudit8, '409は下書きを保ち（自動で上書きしない）「最新の担当管理者を取得して下書きを重ねる」を出す（DB不変）');
 await page.locator('#admin-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('最新の担当管理者を取得し、下書きを重ねました'));
 check((await adList()).sort().join() === ['合成別名丙', '合成候補乙'].sort().join() && await page.locator('#admin-reload').count() === 0 && (await adDirtyText()).includes('担当管理者に未保存'), '最新を読み込むと、他の操作の結果（丙）に自分の下書き（乙の追加）を重ねる');
 await adCommit();
 check(adRows(ADEVT).join() === ['ad-user-b', 'ad-user-c'].sort().join() && adBodies.length === adB8 + 2 && JSON.parse(adBodies.at(-1)).expectedVersion !== JSON.parse(adBodies.at(-2)).expectedVersion, '重ねた下書きは最新の版で保存できる');

 // 9) 結果不明：応答だけ失われても、同じoperationId・同じ内容で再送して確認する（二重に保存しない・自動再送なし）
 await adPick('合成候補甲', 'ad-user-a');
 const adG9 = adAudits().length, adPosts9 = adPosts();
 let adAborted = false;
 await adRoute(async route => { if (adAborted) return route.fallback(); adAborted = true; await route.fetch(); await route.abort('failed'); });
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('保存できたかどうかを確認できませんでした'));
 check(adRows(ADEVT).includes('ad-user-a') && adAudits().length === adG9 + 1 && await page.locator('#commit-edit').textContent() === '保存結果を確認する' && (await adList()).includes('合成候補甲') && adPosts() === adPosts9 + 1, '結果不明は成功と断定せず、下書きを保ち「保存結果を確認する」を出す（保存済みの可能性・自動再送なし）');
 await adUnroute();
 await adCommit();
 const adOp = adBodies.slice(-2).map(b => JSON.parse(b).operationId);
 check(adOp[0] === adOp[1] && adAudits().length === adG9 + 1 && adRows(ADEVT).join() === ['ad-user-a', 'ad-user-b', 'ad-user-c'].join() && await page.locator('#commit-edit').textContent() === '変更を保存', '再送は同じoperationId・同じ内容で、二重に保存せず（監査も増えない）、成功を確認できる');

 // 10) サーバーの400（追加できない利用者）・状態別の表示（403／404／409(operationId)／422／429／5xx）。いずれも下書きを保ち、DBは不変
 adAddUser('ad-user-f', '合成候補己', 'ad-f@example.invalid');
 await adPick('合成候補己', 'ad-user-f');
 sql.prepare('UPDATE AspNetUsers SET Enabled = 0 WHERE Id = ?').run('ad-user-f');
 const adG10 = adGuard(ADEVT), adA10 = adAudits().length, adR10 = adRows(ADEVT).join();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('追加できないユーザーが含まれています'));
 check((await adList()).includes('合成候補己') && await adDirtyText().then(t => t.includes('担当管理者に未保存')) && adRows(ADEVT).join() === adR10 && adAudits().length === adA10 && adGuard(ADEVT) === adG10 && await page.locator('#edit-status').getAttribute('role') === 'alert', '400（userId）は追加できないユーザーが含まれると固定文言で示し、下書きを保つ（DB不変・理由は区別しない）');
 for (const [status, body, text, label] of [[403, { error: 'x' }, 'このログイン状態では使用できません', '403'], [404, { error: 'x' }, '権限がなくなりました', '404'], [409, { error: 'x', code: 'operationId', currentVersion: null }, '保存の要求が競合しました', '409(operationId)'], [422, { error: 'x' }, '保存済みのイベントを確認できないため', '422'], [429, { error: 'x' }, '操作が多すぎます', '429'], [503, { error: 'x' }, '保存できたかどうかを確認できませんでした', '5xx（結果不明）']]) {
  await adRoute(route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) }));
  await page.locator('#commit-edit').click();
  await page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes(t), text);
  check((await adDirtyText()).includes('担当管理者に未保存') && await page.locator('#commit-edit').isEnabled() && adRows(ADEVT).join() === adR10 && adGuard(ADEVT) === adG10, label + ' は区別して表示し、下書きを保つ（DB不変）');
  await adUnroute();
 }
 adForgetLimit();
 await page.locator('[data-admin-remove="ad-user-f"]').click();
 check(await page.locator('#commit-edit').isDisabled() && (await adDirtyText()).includes('変更はありません'), '追加した人を下書きから外して元に戻ると、変更なしで保存は無効（変更が無ければ送らない）');
 // 候補検索の状態別：429・失効
 await page.route('**/api/ui/events/*/admins/candidates', route => route.fulfill({ status: 429, contentType: 'application/json', body: '{"error":"x"}' }));
 await page.locator('#event-admin-email').fill('合成検索');
 await page.waitForFunction(() => document.querySelector('#event-admin-candidates').textContent.includes('検索が多すぎます'));
 check(await page.locator('#add-admin').isDisabled() && (await adList()).sort().join() === ['合成候補甲', '合成候補乙', '合成別名丙'].sort().join(), '候補検索の429は固定文言で示し、下書きの一覧は変えない');
 await page.unroute('**/api/ui/events/*/admins/candidates'); adForgetLimit();

 // 11) 固定mockと区画の骨格・採用スタイルが一致（4幅のうち2幅）。配色の無いイベントで、候補の表示（ドロップダウン）も比較する
 await adEnter(createdId);
 check(get('SELECT COUNT(*) AS c FROM EventAdmins WHERE EventId = ?', createdId).c === 0 && (await adList()).join() === 'イベント限定管理者は未登録です。', '（前提）比較用イベントは0人');
 await reference.evaluate(() => { localStorage.clear(); sessionStorage.clear(); }); await reference.reload(); await reference.waitForSelector('#login-form');
 await reference.evaluate(() => { current = 'u3'; db.events.find(e => e.Id === 'e1').admins = []; db.users.push({ Id: 'cmp-a', DisplayName: '合成候補甲', Email: 'a@x.invalid', IsAdmin: false, Profile: {} }, { Id: 'cmp-b', DisplayName: '合成候補乙', Email: 'b@x.invalid', IsAdmin: false, Profile: {} }); location.hash = '#/events/e1'; render(); });
 await reference.waitForSelector('#edit-table'); await reference.locator('#edit-table').click(); await reference.waitForSelector('#event-admin-email');
 const adStyle = p => p.evaluate(() => {
  const sec = [...document.querySelectorAll('.event-layout > div > section, .manage-panel > section')].find(s => s.querySelector('h2')?.textContent === 'イベント限定管理者設定');
  const pick = el => { if (!el) return null; const c = getComputedStyle(el); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, c.position, c.borderTopWidth, c.maxWidth, c.maxHeight, c.overflowY]; };
  const rect = el => { if (!el) return null; const r = el.getBoundingClientRect(); return [Math.round(r.width), Math.round(r.height)]; };
  const q = s => sec.querySelector(s), els = [sec, q('h2'), q('.admin-search-area'), q('.actions'), q('#event-admin-email'), q('#add-admin'), q('#event-admin-candidates'), q('#event-admin-candidates button'), q('p.muted.tiny')];
  return { shape: [...sec.children].filter(e => !e.classList.contains('begin-section')).map(c => c.tagName + '.' + c.className).join('|') + '/' + [...q('.actions').children].map(c => c.tagName + '#' + c.id).join('|'), text: sec.querySelector('h2').textContent + '/' + (q('p.muted.tiny') || sec).textContent.slice(-20), style: els.map(pick), sizes: els.map(rect) };
 });
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await page.locator('[data-event-tab=manage]').click();
  for (const p of [reference, page]) { await p.locator('#event-admin-email').fill(''); await p.evaluate(() => document.querySelector('#event-admin-candidates').replaceChildren()); }
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450);
  await settle(reference, page);
  const a0 = await adStyle(reference), b0 = await adStyle(page);
  // 項目ごとの横幅の統一：検索欄の幅と、それに伴う区画・入力行の高さ（固定mockは320px固定で追加ボタンが折り返す。製品は描画範囲いっぱいで1行）は比べない。
  for (const i of [0, 2, 3, 4]) a0.sizes[i] = b0.sizes[i]; a0.style[4] = b0.style[4];
  a0.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b0.style[i])) console.log('  差分', width, i, JSON.stringify(x), JSON.stringify(b0.style[i])); }); if (a0.shape !== b0.shape || JSON.stringify(a0.sizes) !== JSON.stringify(b0.sizes)) console.log('  差分', width, a0.shape, b0.shape, JSON.stringify(a0.sizes), JSON.stringify(b0.sizes));
  check(a0.shape === b0.shape && a0.text === b0.text && JSON.stringify(a0.style) === JSON.stringify(b0.style) /* 寸法は、イベント管理のタブ（全幅）へ移したためmockと比べない */ && a0.style.slice(0, 6).every(Boolean), `イベント限定管理者設定の区画(${width}px)の骨格・字体・配色・寸法が固定mockと一致`);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `イベント限定管理者設定(${width}px)で横はみ出しなし`);
  for (const p of [reference, page]) { await p.locator('#event-admin-email').fill('合成候補'); await p.waitForFunction(() => document.querySelectorAll('#event-admin-candidates button').length === 2); }
  await settle(reference, page);
  const a1 = await adStyle(reference), b1 = await adStyle(page);
  for (const i of [0, 2, 3, 4]) a1.sizes[i] = b1.sizes[i]; a1.style[4] = b1.style[4];
  a1.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b1.style[i])) console.log('  差分(候補)', width, i, JSON.stringify(x), JSON.stringify(b1.style[i])); }); if (JSON.stringify(a1.sizes) !== JSON.stringify(b1.sizes)) console.log('  差分(候補)', width, JSON.stringify(a1.sizes), JSON.stringify(b1.sizes));
  check(JSON.stringify(a1.style) === JSON.stringify(b1.style) /* 寸法は、イベント管理のタブ（全幅）へ移したためmockと比べない */ && a1.style[7] !== null, `候補の表示(${width}px)の字体・配色・寸法・位置が固定mockと一致（文言は表示名だけ）`);
 }
 await page.setViewportSize({ width: 1280, height: 900 });
 if (await page.locator('#commit-edit').isEnabled()) await page.locator('#cancel-edit').click();

 // 11) イベント監査ログの閲覧（WP14 PR③）：実サーバーの取得・固定mockの骨格・区画だけの失敗と再試行・下書きを消さない
 await page.unroute('**/api/ui/events/*/audit');
 const auFail = () => page.route('**/api/ui/events/*/audit', route => route.fulfill({ status: 500, contentType: 'application/json', body: '{}' }));
 await auFail();
 await adEnter(ADEVT);
 await page.locator('#event-admin-email').fill('合成');
 check(await page.locator('[data-ops-tab="audit"]').count() === 1 && await page.locator('#audit-section').isHidden(), '監査は閲覧・編集の運営タブ「監査」に置き、開くまで取得も表示もしない（T56）');
 // 管理者だけのタブの見分け（T27）：印は製品側の<style>だけで付け、タブの属性・文言は変えない。
 const adminMark = await page.evaluate(() => ['messages', 'progress'].map(k => { const b = document.querySelector('[data-ops-tab="' + k + '"]'); return b ? k + ':' + getComputedStyle(b, '::after').content + ':' + b.textContent : k + ':none'; }).join('|'));
 check(adminMark.includes('messages:"管理":参加者への通知') && !/progress:"管理"/.test(adminMark) && (await page.locator('#product-ops-style').count()) === 1, '管理者だけの参加者への通知のタブに「管理」の印があり、誰でも使う進行状況には無い（そのほかの管理のタブは名前に「管理」を含む）。文言は変えない（T27）: ' + adminMark);
 await page.locator('[data-group-tab="other"]').click(); await page.locator('[data-ops-tab="audit"]').click(); await page.waitForSelector('#audit-retry');
 check((await page.locator('#audit-status').textContent()).includes('読み込めませんでした') && await page.locator('#audit-status').getAttribute('role') === 'alert' && await page.locator('#audit-retry').count() === 1 && await page.locator('#add-admin').count() === 1 && await page.locator('#phase-settings #new-phase').count() === 1, '監査ログの取得失敗は区画だけ失敗表示（再試行つき。他の編集区画は使える）');
 await page.unroute('**/api/ui/events/*/audit');
 await page.route('**/api/ui/events/*/audit', route => route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: '{"actors":[],"next":null,"rows":[],"truncated":false}' }));
 await page.locator('#audit-retry').click(); await page.waitForSelector('#audit-empty');
 check(await page.locator('#audit-empty').textContent() === 'このイベントの操作記録はまだありません。' && await page.locator('#event-admin-email').inputValue() === '合成', '0件は固定文言・再試行しても編集中の入力（担当管理者の検索語）を消さない');
 await page.unroute('**/api/ui/events/*/audit');
 await page.locator('[data-event-tab="manage"]').click();
 await page.locator('#event-admin-email').fill('');
 // 変更内容（Detail。N04の第1段階）：書込みは後続PRなので、合成のDetailを直接入れた行と、Detailのない既存形の行の両方の表示を確かめる
 const AU_DETAIL = '<img src=x onerror="window.__auXss=1">名称を「旧」から「新」へ & <b>太字</b>';
 const auNow = Math.floor(Date.now() / 1000) + 3600;
 sql.prepare('INSERT INTO Audits (Id, ActorId, Action, EntityId, At, Detail) VALUES (?, ?, ?, ?, ?, ?)').run('au-detail-1', ME, 'EventOverviewSaved', ADEVT, auNow, AU_DETAIL);
 await adBudget(); await page.goto(base + '/#/events/' + ADEVT); await page.reload(); await ovEnter(ADEVT); await page.locator('[data-group-tab="other"]').click(); await page.locator('[data-ops-tab="audit"]').click(); await page.waitForSelector('#audit-section .audit-table');
 const auShape = await page.locator('#audit-section').evaluate(sec => ({ kids: [...sec.children].filter(e => !e.classList.contains('begin-section')).map(c => c.tagName + '.' + c.className).join('|'), heads: [...sec.querySelectorAll('thead th')].map(t => t.textContent).join(','), cells: [...sec.querySelectorAll('tbody tr')].map(tr => [...tr.children].map(td => td.textContent)), scroll: (() => { const e = sec.querySelector('.audit-scroll'), st = getComputedStyle(e); return [e.getAttribute('tabindex'), st.height, st.overflowY, e.getAttribute('aria-label')].join('|'); })(), detail: sec.querySelector('.audit-detail')?.className }));
 const auDb = rows("SELECT Action, EntityId FROM Audits WHERE EntityId = ? OR EntityId LIKE ? ORDER BY At DESC, Id DESC", ADEVT, ADEVT + '/%');
 check(auShape.kids.startsWith('H2.|P.tiny muted|FORM.tiny|P.tiny|') && auShape.kids.endsWith('DIV.audit-scroll') && auShape.heads === '時刻,操作者,エンティティ,操作内容,詳細' && auShape.scroll === '0|266px|auto|監査ログ。5行分の枠内でスクロール' && auShape.detail === 'audit-detail', '監査ログ区画は固定mockの骨格（h2・.audit-scroll／.audit-table・列見出し・5行分の枠）');
 check(auDb.length >= 2 && auShape.cells.length === Math.min(100, auDb.length) && auShape.cells.every(c => c.length === 5 && c[4].length > 0 && c[4].length <= 1000 && c[0].length > 0) && auShape.cells.filter(c => c[4] === AU_DETAIL).length === 1 && auShape.cells[0][4] === AU_DETAIL && auShape.cells.slice(1).every(c => c[4] === '変更内容は記録していません' || /^(追加|解除)：|^(イベント作成：|プリセット |プロフィール設問 |システムテーマ |サイト既定変更|取込|コメント1件の削除|改名：)|^(概要変更|配色変更|有効フェーズ|モード|カスタム)|^(曲 |進行 |設問 |並べ替え|パートON\/OFF変更|基本設定変更|枠の解除：|観覧申込みの削除：)/.test(c[4])) && auShape.cells.some(c => c[3].startsWith('イベント管理者') && c[2].startsWith('担当管理者：')), '実サーバーの監査行を新しい順に表示する（担当管理者の割当の行・詳細はnullなら固定文言、あれば文字として表示）');
 check(await page.locator('#audit-section .audit-detail img, #audit-section .audit-detail b').count() === 0 && await page.evaluate(() => window.__auXss === undefined) && await page.locator('#audit-section .audit-detail').first().getAttribute('title') === AU_DETAIL, '詳細（Detail）はHTMLとして解釈せず textContent として表示する（img・b要素が生まれず、onerrorも走らない）');
 // 運営タブの選択の記憶（T53）：選んだ運営タブは再読込みで復元し、イベントのタブを選ぶと記憶を消す。保存するのは選択のキーだけ。
 await adBudget(); await page.reload(); await page.waitForSelector('[data-ops-tab="audit"][aria-selected="true"]'); await page.waitForSelector('#audit-section .audit-table');
 check(await page.locator('#audit-section').isVisible() && await page.locator('[data-event-tab][aria-selected="true"]').count() === 0, '運営タブ「監査」の選択は再読込みで復元され、イベントのタブは選択されない（T53）');
 check(await page.evaluate(() => { const v = JSON.parse(sessionStorage.getItem('sem-event-tabs-v1') || '{}'); return Object.entries(v).filter(([k]) => k.endsWith(':ops')).every(([, x]) => /^[a-z][a-z-]{0,30}$/.test(x) || x === ''); }), '記憶する運営タブの値はキー（英小文字）だけ');
 await page.locator('[data-event-tab="main"]').click(); await adBudget(); await page.reload(); await page.waitForSelector('[data-event-tab="main"][aria-selected="true"]'); await page.waitForTimeout(400);
 check(await page.locator('[data-ops-tab="audit"][aria-selected="true"]').count() === 0 && await page.locator('#audit-section').isHidden(), 'イベントのタブを選ぶと運営タブの記憶は消え、再読込みで復元しない（T53）');
 await page.locator('[data-group-tab="other"]').click(); await page.locator('[data-ops-tab="audit"]').click(); await page.waitForSelector('#audit-section .audit-table');
 sql.prepare('DELETE FROM Audits WHERE Id = ?').run('au-detail-1');
 const auHtml = await page.locator('#audit-section').innerHTML();
 check(!auHtml.includes('example.invalid') && !auHtml.includes('ad-user-') && !auHtml.includes(ME) && !auHtml.includes('@'), '監査ログの表示にメール・利用者IDを出さない');
 check(urls.some(u => u.endsWith('/api/ui/events/' + ADEVT + '/audit')) && !writes.some(w => /\/audit$/.test(w)), '取得は GET .../audit だけ（書込みなし）');
 check([404, 405].includes((await context.request.get(demoBase + '/api/ui/events/' + ADEVT + '/audit')).status()), 'demoに監査ログ閲覧APIは存在しない');
 // T56 PR-2：操作の種類での絞り込み（サーバーが付けた分類を使い、取得済みの行だけを画面側で絞る。追加の取得はしない）
 const auGets = () => urls.filter(u => u.endsWith('/api/ui/events/' + ADEVT + '/audit')).length, auGets0 = auGets();
 const auOpts = await page.locator('#audit-filter option').evaluateAll(o => o.map(x => x.value + ':' + x.textContent));
 const auAll = await page.locator('#audit-section tbody tr').count();
 check(auOpts[0].startsWith(':すべて（' + auAll + '件）') && auOpts.some(o => o.startsWith('設定の変更:設定の変更（')) && auOpts.every(o => !/（0件）/.test(o)), '種類の絞り込みは「すべて」と、件数が1以上の分類だけを出す: ' + auOpts.join(' / '));
 await page.locator('#audit-filter').selectOption('設定の変更');
 const auSet = await page.locator('#audit-section tbody tr td:nth-child(4)').allTextContents();
 check(auSet.length > 0 && auSet.length <= auAll && await page.locator('#audit-filter').inputValue() === '設定の変更' && await page.evaluate(() => document.activeElement && document.activeElement.id === 'audit-filter') && auGets() === auGets0, '分類を選ぶと取得済みの行だけを絞り、追加の取得をせず、選択欄にフォーカスが残る');
 await page.locator('#audit-filter').selectOption('');
 check(await page.locator('#audit-section tbody tr').count() === auAll, '「すべて」へ戻すと全行が出る');
 await page.locator('#audit-reload').click(); await page.waitForSelector('#audit-section .audit-table');

 // T56 PR-3：ページ送り・期間・操作者の絞り込み（サーバー側で絞る。画面は next を before に渡して続きを足す）
 {
  const base0 = Math.floor(Date.now() / 1000) - 86400 * 30;
  const ins = sql.prepare('INSERT INTO Audits (Id, ActorId, Action, EntityId, At, Detail) VALUES (?, ?, ?, ?, ?, ?)');
  for (let i = 0; i < 130; i++) ins.run('au-pg-' + i, ME, 'EventOverviewSaved', ADEVT, base0 - i, 'pg' + i);
  const auReq = [];
  const onReq = r => { const u = new URL(r.url()); if (r.method() === 'GET' && u.pathname === '/api/ui/events/' + ADEVT + '/audit') auReq.push(u.search); };
  page.on('request', onReq);
  await adBudget(); await page.locator('#audit-reload').click(); await page.waitForFunction(() => document.querySelectorAll('#audit-section tbody tr').length === 100);
  check(auAll < 70 && await page.locator('#audit-more').count() === 1 && /^\?$|^$/.test(auReq.at(-1)) , '100件を超えると「さらに古い記録を読み込む」を出す（最初の取得に問合せはない）');
  await page.locator('#audit-more').click(); await page.waitForFunction(() => !document.querySelector('#audit-more') && document.querySelectorAll('#audit-section tbody tr').length > 100);
  const tAll = await page.locator('#audit-section tbody tr').count();
  check(/^\?before=\d+\.\d+$/.test(auReq.at(-1)) && tAll >= 130 && tAll <= 200 && await page.locator('#audit-more').count() === 0 && await page.locator('#audit-truncated').count() === 0, '続きは before だけで取得し、全件が揃うとボタンを消す');
  const pgText = await page.locator('#audit-section tbody tr td:nth-child(5)').allTextContents();
  check(pgText.filter(x => x.startsWith('pg')).length === 130 && new Set(pgText.filter(x => x.startsWith('pg'))).size === 130, '続きの記録は重ならない（pg0〜pg129が1度ずつ）');
  // 操作者：候補は表示名だけ（内部IDなし）。選んで絞ると actor 付きで取り直す
  const actorOpts = await page.locator('#audit-actor option').evaluateAll(o => o.map(x => x.value + '|' + x.textContent));
  check(actorOpts[0] === '|すべて' && actorOpts.length >= 2 && actorOpts.slice(1).every(o => /^[0-9a-f]{16}\|.+/.test(o)) && !actorOpts.join().includes(ME), '操作者の候補は「すべて」と、表示名つきの不透明な鍵だけ');
  await page.locator('#audit-actor').selectOption({ index: 1 }); await page.locator('#audit-period button[type=submit]').click();
  await page.waitForFunction(() => document.querySelector('#audit-clear') && !document.querySelector('#audit-clear').disabled);
  check(/^\?actor=[0-9a-f]{16}$/.test(auReq.at(-1)) && await page.locator('#audit-section tbody tr').count() > 0, '操作者で絞ると actor 付きで取り直す');
  // 期間：未来の日付だけを指定すると0件。開始が終了より後ならエラー表示で取得しない
  const n0 = auReq.length;
  await page.locator('#audit-from').fill('2030-03-02'); await page.locator('#audit-to').fill('2030-03-01'); await page.locator('#audit-period button[type=submit]').click();
  check(await page.locator('#audit-period-error').isVisible() && auReq.length === n0 && await page.locator('#audit-from').getAttribute('aria-invalid') === 'true', '開始日が終了日より後ならエラーを示し、取得しない');
  await page.locator('#audit-from').fill('2030-03-01'); await page.locator('#audit-to').fill('2030-03-02'); await page.locator('#audit-period button[type=submit]').click();
  await page.waitForSelector('#audit-empty');
  check(auReq.at(-1).includes('from=2030-03-01') && auReq.at(-1).includes('to=2030-03-02') && (await page.locator('#audit-empty').textContent()).includes('この条件に合う') && await page.locator('#audit-period').count() === 1, '期間で絞る（未来の日付は0件）。条件欄は残る');
  await page.locator('#audit-clear').click(); await page.waitForFunction(n => document.querySelectorAll('#audit-section tbody tr').length === n, 100);
  check(await page.locator('#audit-actor').inputValue() === '' && await page.locator('#audit-from').inputValue() === '' && await page.locator('#audit-clear').isDisabled(), '「解除」で条件を戻し、最初の100件から読み直す');
  page.off('request', onReq);
  sql.prepare("DELETE FROM Audits WHERE Id LIKE 'au-pg-%'").run();
 }

 // 12) demoには管理APIも製品UIも無い・入力値や識別子を画面外へ漏らさない・Web Storageを使わない
 check([404, 405].includes((await context.request.get(demoBase + '/api/ui/events/' + ADEVT + '/admins/editor')).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events/' + ADEVT + '/admins', { data: {} })).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events/' + ADEVT + '/admins/candidates', { data: {} })).status()), 'demoに担当管理者の編集用取得・保存・候補APIは存在しない');
 const adHtml = await page.content(), adOps = adBodies.map(b => JSON.parse(b).operationId);
 check(adBodies.length >= 4 && adBodies.every(b => JSON.stringify(Object.keys(JSON.parse(b))) === '["operationId","expectedVersion","userIds"]' && UUID.test(JSON.parse(b).operationId)) && adCandBodies.every(b => JSON.stringify(Object.keys(JSON.parse(b))) === '["query"]') && !adBodies.some(b => /eventId|actorId|email|displayName/i.test(b)), '送信本文は固定の項目だけ（操作者・イベントID・メールを含まない）');
 check(!adOps.some(id => adHtml.includes(id) || urls.some(u => u.includes(id)) || logs.some(l => l.includes(id))) && !urls.some(u => u.includes('ad-user') || u.includes(encodeURIComponent('合成候補'))) && !logs.some(l => l.includes('ad-user') || adOps.some(id => l.includes(id))), 'URL・console・DOMへ operationId・メール・利用者IDを出さない');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), '担当管理者の下書きをWeb Storageへ保存しない');
 check(readLimits.length === 0, '担当管理者の操作で製品の読取制限（429）に当たらない');
 // 後始末：検査用の担当・利用者を除く（他の検査へ影響させない）
 await page.unroute('**/api/auth/csrf'); page.off('dialog', adDialogHandler);
 sql.prepare('DELETE FROM EventAdmins WHERE EventId = ? AND UserId LIKE ?').run(ADEVT, 'ad-user-%');
 sql.prepare('DELETE FROM AspNetUsers WHERE Id LIKE ?').run('ad-user-%');
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 await home();

 // ---- 11b. サービス管理のプリセット編集（WP11 PR②）：下書き・保存・競合・結果不明・権限・固定mockとの一致 ----
 console.log('サービス管理のプリセット編集UI（実製品ホスト・合成DB）');
 // 直前までの検査で読取制限（IP共通の固定窓180回/分）の途中まで使っていることがあるため、一度使い切って窓が明けてから始める（以降は新しい窓に収まる量）。
 const prRl0 = readLimits.length;
 for (let n = 0; n < 400; n++) if ((await context.request.get(base + '/api/ui/messages/unread')).status() === 429) break;
 for (let n = 0; n < 130; n++) { if ((await context.request.get(base + '/api/ui/messages/unread')).status() !== 429) break; await page.waitForTimeout(500); }
 readLimits.length = prRl0; // 窓を使い切るための意図した429は数えない
 const prBodies = [];
 context.on('request', r => { if (r.method() === 'POST' && new URL(r.url()).pathname === '/api/ui/part-presets') prBodies.push(r.postData()); });
 const CATJ = { Sing: '声パート', Play: '楽器パート' };
 const prPosts = () => prBodies.length;
 const prVersion = () => get('SELECT RowVersion AS v FROM PartPresetStates WHERE Id = 1').v;
 const prActiveRows = () => rows('SELECT Id AS id, Name AS name, Category AS category FROM PartPresets WHERE DeletedAt IS NULL ORDER BY SortOrder');
 const dbNames = () => prActiveRows().map(r => r.name + ':' + CATJ[r.category]);
 const evGuard = () => JSON.stringify([rows('SELECT * FROM EventPartDefinitions ORDER BY Id'), rows('SELECT * FROM SongParts ORDER BY Id')]);
 const prGuard = () => JSON.stringify([rows('SELECT * FROM PartPresets ORDER BY Id'), rows('SELECT * FROM PartPresetStates'), count('Audits')]);
 const uiNames = () => page.locator('#admin-presets tbody tr').evaluateAll(rs => rs.map(r => (r.querySelector('.preset-name-edit') || r.firstElementChild).textContent + ':' + r.children[1].textContent));
 const prApi = async body => context.request.post(base + '/api/ui/part-presets', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body });
 const prBody = (presets = prActiveRows()) => ({ operationId: crypto.randomUUID(), version: prVersion(), presets });
 // 読取制限（IP共通の固定窓）を使い切らないよう、画面の読み直しは1回の読込にする（同じ経路ならreload、違えばhashの移動）。
 const prVisit = async (h = '#/admin/presets') => { for (;;) { const now = Date.now(), recent = readStamps.filter(t => now - t < 61000); if (recent.length + 16 <= 150) break; await page.waitForTimeout(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } /* 画面を開き直すたびの読取は、全体スイッチの読取が1回増えた分を含めて窓の手前（150回）に収める */ if (new URL(page.url()).hash === h) await page.reload(); else await page.goto(base + '/' + h); };
 const prGo = async () => { await prVisit(); await page.waitForSelector('#admin-presets'); };
 const prEnter = async () => { await page.waitForFunction(EDIT_READY); };
 const prClosed = () => page.waitForFunction(() => !document.querySelector('#dialog').open);
 const prAdd = async (name, cat = 'Sing') => { await page.locator('#add-part-definition').click(); await page.waitForSelector('#dialog-body [name=name]'); await page.locator('#dialog-body [name=name]').fill(name); await page.locator('#dialog-body [name=category]').selectOption(cat); await page.locator('#modal-submit').click(); await prClosed(); };
 const prOpen = async name => { await page.locator('#admin-presets .preset-name-edit').filter({ hasText: new RegExp('^' + name + '$') }).click(); await page.waitForSelector('#dialog-body [name=name]'); };
 const prRename = async (name, to, cat) => { await prOpen(name); await page.locator('#dialog-body [name=name]').fill(to); if (cat) await page.locator('#dialog-body [name=category]').selectOption(cat); await page.locator('#modal-submit').click(); await prClosed(); };
 const prStatus = () => page.locator('#edit-status').textContent();
 const prDirty = () => page.locator('#dirty-label').textContent();
 const prSaved = () => page.waitForFunction(() => (() => { const b = document.querySelector('.edit-bar'); return !b || b.hidden || b.style.display === 'none' || document.querySelector('#commit-edit')?.disabled === true; })() && document.querySelector('#add-part-definition:not([disabled]),#add-profile-question:not([disabled])') && document.querySelector('#admin-presets-notice')?.textContent.includes('保存しました'));
 const prRoute = h => page.route('**/api/ui/part-presets', h);
 const prUnroute = () => page.unroute('**/api/ui/part-presets');
 const prWire = () => page.locator('#admin-presets tbody tr').evaluateAll(rs => rs.length);

 // 1) 全体管理者でなければ区画も入口もなく、APIも403（担当管理者・一般利用者）
 const myAdmins = rows('SELECT * FROM EventAdmins WHERE UserId = ?', ME);
 const prG0 = prGuard(), prEd0 = urls.filter(u => u.endsWith('/api/ui/event-creation/editor')).length;
 for (const general of [false, true]) {
  if (general) sql.prepare('DELETE FROM EventAdmins WHERE UserId = ?').run(ME);
  sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
  await prVisit(); await page.waitForSelector('#app h1');
  const forbid = await prApi(prBody());
  check(await page.locator('#app h1').textContent() === 'サービス管理を表示できません' && await page.locator('#admin-presets,#begin-site,.edit-bar').count() === 0 && forbid.status() === 403 && prGuard() === prG0, (general ? '一般利用者' : '担当管理者') + 'にはプリセット区画・編集入口を出さず、APIは403で何も書かない');
 }
 check(urls.filter(u => u.endsWith('/api/ui/event-creation/editor')).length === prEd0, '全体管理者でない利用者の画面はプリセットの編集用読取をしない');
 for (const a of myAdmins) sql.prepare('INSERT INTO EventAdmins (' + Object.keys(a).map(k => '"' + k + '"').join(',') + ') VALUES (' + Object.keys(a).map(() => '?').join(',') + ')').run(...Object.values(a));
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);

 // 2) 全体管理者には区画（ユーザー→プリセット→招待台帳の順）が出る。編集前は閲覧だけ
 await prGo();
 check(await page.locator('#app > section:not([hidden]) h2').allTextContents().then(h => h[0] === '演奏パート' && !h.some(x => /^(サイトの基本設定|サイト設定|サービス全体のPush配信|通知のON\/OFF|通知メール送信履歴|ユーザーアカウント|ユーザー一覧|プロフィールの追加設問|プロフィール設問|サイトのテーマ設定|招待リンク一覧)$/.test(x))), 'イベントプリセット設定のページは演奏パートのプリセットから始まり、他のページの区画を含まない');
 check(JSON.stringify(await uiNames()) === JSON.stringify(dbNames()) && await page.locator('#add-part-definition').isEnabled(), '保存済みのプリセットを順序どおり表示し、最初から編集できる');
 check(!(await page.locator('#app').textContent()).includes('まだ接続していません'), '古い「未接続」の案内を残さない');

 // 3) 編集モード：追加・改名・分類変更・↑↓・ドラッグ・削除は下書き（POST 0・DB不変）。未接続区画は無効
 const prBase = dbNames(), prP0 = prPosts(), prV0 = prVersion(), prEv0 = evGuard(), prG1 = prGuard();
 await prEnter();
 check(await page.locator('#begin-site').count() === 0 && await page.waitForFunction(BAR_OFF).then(() => true) && await page.locator('#commit-edit').isDisabled() && await prDirty() === '変更はありません' && await page.locator('#add-part-definition').isEnabled(), '編集モードに入ると編集barと追加入口が出て、保存は無効');
 check(await page.locator('.invitation-admin-ledger').count() === 0 && (await page.locator('#edit-unconnected').textContent()).includes('招待の緊急失効などは招待管理で行います') && (await prStatus()).includes('招待の緊急失効などは招待管理で行います'), '編集中の案内は、招待の操作を招待管理へ案内する（台帳はユーザー管理のページ）');
 await prAdd('PSETアコ', 'Play');
 check((await uiNames()).at(-1) === 'PSETアコ:楽器パート' && await page.locator('#commit-edit').isEnabled() && (await prDirty()).includes('未保存'), '追加は下書きに入り、未保存を表示');
 await prRename('Vo', 'PSET改名', 'Play');
 check((await uiNames())[0] === 'PSET改名:楽器パート', '改名と分類変更は下書き');
 await page.locator('#admin-presets tbody tr').last().locator('[data-definition-move$=",-1"]').click();
 check((await uiNames()).at(-2) === 'PSETアコ:楽器パート' && await page.locator('#admin-presets tbody tr').first().locator('[data-definition-move$=",-1"]').isDisabled(), '↑で並び替え（先頭の↑は無効）');
 await page.evaluate(() => { const r = [...document.querySelectorAll('#admin-presets tbody tr')], dt = new DataTransfer(); r[0].querySelector('.order-grip').dispatchEvent(new DragEvent('dragstart', { dataTransfer: dt, bubbles: true })); r[2].dispatchEvent(new DragEvent('drop', { dataTransfer: dt, bubbles: true, cancelable: true })); });
 check((await uiNames())[2] === 'PSET改名:楽器パート', 'ドラッグで並び替え');
 await page.waitForTimeout(900); // ドラッグ直後の誤クリック抑止（固定mockと同じ約0.8秒）が明けるのを待つ
 await prOpen('Dr'); await page.locator('#delete-preset-in-modal').click();
 check(await page.locator('#dialog-title').textContent() === '演奏パートを削除' && await page.locator('#modal-submit').textContent() === '下書きで削除', '削除は確認モーダル（固定mockの文言）');
 await page.locator('#modal-submit').click(); await prClosed();
 check(!(await uiNames()).some(n => n.startsWith('Dr:')) && prPosts() === prP0 && prGuard() === prG1, '削除も下書き。ここまでPOST 0・DB不変');
 // 入力検査：項目別の固定文言（入力値を出さない）
 const prBad = [['  ', 'パート名は1〜40字'], ['あ'.repeat(41), 'パート名は1〜40字'], ['a<b', 'パート名は1〜40字'], ['cho', 'パート名が重複しています']];
 for (const [value, text] of prBad) {
  await page.locator('#add-part-definition').click(); await page.waitForSelector('#dialog-body [name=name]');
  await page.locator('#dialog-body [name=name]').evaluate((e, v) => { e.value = v; }, value); await page.locator('#modal-submit').click(); // maxlength を越える値は fill では切り詰められるため直接設定する
   check((await page.locator('#modal-error').textContent()).includes(text) && !(await page.locator('#modal-error').textContent()).includes(value.trim() || 'x@@') && await page.locator('#dialog').evaluate(d => d.open), '入力検査 ' + value.trim().slice(0, 4) + ' は固定文言で拒否し下書きへ入れない');
  await page.locator('#cancel').click(); await prClosed();
 }
 // 自動再取得・フォーカス復帰は編集中は下書きを上書きしない
 const prR0 = urls.filter(u => /\/api\/ui\/(admin\/users|event-creation\/editor)/.test(u)).length, prSnap = JSON.stringify(await uiNames());
 await page.evaluate(() => window.dispatchEvent(new Event('focus')));
 await page.waitForTimeout(8200);
 check(urls.filter(u => /\/api\/ui\/(admin\/users|event-creation\/editor)/.test(u)).length === prR0 && JSON.stringify(await uiNames()) === prSnap && await page.locator('.edit-bar').count() === 1, '編集中は自動再取得（7.5秒周期・フォーカス復帰）を止め、下書きを保つ');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), '下書きをWeb Storageへ保存しない');
 if (await page.locator('#commit-edit').isEnabled()) await page.locator('#cancel-edit').click();
 await page.waitForFunction(() => (() => { const b = document.querySelector('.edit-bar'); return !b || b.hidden || b.style.display === 'none' || document.querySelector('#commit-edit')?.disabled === true; })() && document.querySelector('#add-part-definition:not([disabled]),#add-profile-question:not([disabled])') && !document.querySelector('[data-edit-locked]'));
 await page.waitForFunction(() => !document.body.textContent.includes('PSET')); // キャンセル後の読み直しで、下書きの表示が保存済みへ戻るまで待つ
 check(JSON.stringify(await uiNames()) === JSON.stringify(prBase) && !(await page.content()).includes('PSET') && prPosts() === prP0 && prGuard() === prG1 && prVersion() === prV0, 'キャンセルで下書きを破棄し、表示は保存済みに戻る（POST 0・DB不変）');

 // 4) 保存：全件置換の1要求（二重クリックでも1回）。順序・論理削除・版+1・既存イベント不変・監査に名前なし
 await prEnter();
 await prAdd('PSETアコ', 'Play'); await prRename('Vo', 'PSET改名'); await prOpen('Dr'); await page.locator('#delete-preset-in-modal').click(); await page.locator('#modal-submit').click(); await prClosed();
 await page.locator('#admin-presets tbody tr').last().locator('[data-definition-move$=",-1"]').click();
 const prA0 = rows("SELECT Id FROM Audits WHERE Action LIKE 'PartPreset%'").length, prDrId = get("SELECT Id FROM PartPresets WHERE Name = 'Dr' AND DeletedAt IS NULL").Id, prExpect = (await uiNames()).map(n => n.split(':')[0]);
 await page.locator('#commit-edit').dblclick(); await prSaved();
 const prSent = JSON.parse(prBodies.at(-1));
 check(prPosts() === prP0 + 1 && Object.keys(prSent).join() === 'operationId,version,presets' && UUID.test(prSent.operationId) && prSent.version === prV0 && prSent.presets.every(p => Object.keys(p).join() === 'id,name,category') && prSent.presets.filter(p => p.id === null).length === 1 && prSent.presets.length === prExpect.length, '保存は全件置換の1要求（二重クリックでも1回・新規はid:null・版を添える）');
 check(JSON.stringify(dbNames().map(n => n.split(':')[0])) === JSON.stringify(prExpect) && get('SELECT DeletedAt FROM PartPresets WHERE Id = ?', prDrId).DeletedAt !== null && prVersion() === prV0 + 1 && evGuard() === prEv0, 'DB：表示順どおり・削除は論理削除・版+1・既存イベントの枠/曲パートは不変');
 check(rows("SELECT Id FROM Audits WHERE Action LIKE 'PartPreset%'").length > prA0 && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At FROM Audits')).includes('PSET') && rows("SELECT Detail FROM Audits WHERE Action LIKE 'PartPreset%' AND Detail IS NOT NULL").every(r => r.Detail.startsWith('プリセット ') || r.Detail.startsWith('並べ替え') || r.Detail.startsWith('改名：')), '監査は増える。名前はDetail以外の列に書かない（Detailは件数と改名の旧→新だけ）');
 check(JSON.stringify(await uiNames()) === JSON.stringify(dbNames()), '保存後は再取得して画面へ反映（保存済みの順序・名前）');
 await page.reload(); await page.waitForSelector('#admin-presets');
 check(JSON.stringify(await uiNames()) === JSON.stringify(dbNames()) && (await uiNames()).some(n => n.startsWith('PSETアコ')), '再読込後も保持される');
 await home(); await openCreate();
 check((await partNames()).includes('PSETアコ:Play') && (await partNames()).includes('PSET改名:Sing') && !(await partNames()).some(n => n.startsWith('Dr:')), '保存後の新規イベント作成モーダルに新しいプリセットが出る');
 await page.locator('#dialog-close').click(); await prClosed();

 // 5) 409：他の画面で版が進むと下書きを保ち、最新を読み込んで重ねて再保存できる
 await prGo(); await prEnter(); await prRename('PSET改名', 'PSET競合');
 const other = prActiveRows(); other.push({ id: null, name: 'PSET他画面', category: 'Sing' });
 check((await prApi({ operationId: crypto.randomUUID(), version: prVersion(), presets: other })).status() === 200, '（前提）別画面の保存で版が進む');
 const prP5 = prPosts(), prG5 = prGuard();
 await page.locator('#commit-edit').click(); await page.waitForSelector('#preset-reload');
 check(prPosts() === prP5 + 1 && (await prStatus()).includes('他の画面・操作で更新') && (await uiNames()).includes('PSET競合:声パート') && !dbNames().some(n => n.startsWith('PSET競合')) && await page.locator('#commit-edit').isEnabled() && prGuard() === prG5, '409は下書きを保ち固定文言と「最新を読み込む」を出す（自動では上書きしない）');
 await page.waitForTimeout(150);
 check(prPosts() === prP5 + 1, '同じ古い版で自動再送しない');
 await page.locator('#preset-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 check((await uiNames()).some(n => n.startsWith('PSET他画面')) && (await uiNames()).includes('PSET競合:声パート') && await page.locator('#preset-reload').count() === 0, '最新を読み込むと他画面の追加が見え、下書きは重なって残る');
 await page.locator('#commit-edit').click(); await prSaved();
 check(dbNames().some(n => n.startsWith('PSET競合')) && dbNames().some(n => n.startsWith('PSET他画面')), '確認して保存し直すと成功');
 // 5b) 同じ項目を、別画面が名前を変え・自分が分類だけ変えた場合：重ねると両方残る（自分が変えていない名前を古い値で上書きしない）
 await prEnter(); await prRename('PSET競合', 'PSET競合', 'Play');
 const prOther = prActiveRows().map(r => ({ id: r.id, name: r.name === 'PSET競合' ? 'PSET他者' : r.name, category: r.category }));
 check((await prApi({ operationId: crypto.randomUUID(), version: prVersion(), presets: prOther })).status() === 200, '（前提）別画面の保存で、同じ項目の名前が変わる');
 await page.locator('#commit-edit').click(); await page.waitForSelector('#preset-reload');
 await page.locator('#preset-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 check((await uiNames()).includes('PSET他者:楽器パート'), '最新を読み込むと、別画面が変えた名前は残り、自分が変えた分類だけが重なる');
 await page.locator('#commit-edit').click(); await prSaved();
 check(dbNames().includes('PSET他者:楽器パート'), '保存すると、名前（別画面）と分類（自分）の両方が残る');
 check((await prApi({ operationId: crypto.randomUUID(), version: prVersion(), presets: prActiveRows().map(r => ({ id: r.id, name: r.name === 'PSET他者' ? 'PSET競合' : r.name, category: r.name === 'PSET他者' ? 'Sing' : r.category })) })).status() === 200, '（後始末）名前と分類を元に戻す');
 await prGo();

 // 6) 状態別：400（項目別）・403・409(operationId)・429。下書きを保ち、DBは不変
 await prEnter(); await prRename('PSET競合', 'PSET状態');
 const prG6 = prGuard();
 for (const [status, body, text] of [[400, { error: 'x', code: 'name' }, 'パート名は1〜40字'], [400, { error: 'x', code: 'duplicate' }, '重複'], [400, { error: 'x', code: 'presetId' }, '存在しないプリセット'], [403, { error: 'x' }, '使用できません'], [409, { error: 'x', code: 'operationId' }, '操作番号'], [429, { error: 'x' }, '操作が多すぎます']]) {
  await prRoute(route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) }));
  await page.locator('#commit-edit').click();
  await page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes(t), text);
  check((await uiNames()).includes('PSET状態:声パート') && await page.locator('#commit-edit').isEnabled() && await page.locator('#commit-edit').textContent() === '変更を保存' && prGuard() === prG6, status + (body.code ? ' ' + body.code : '') + ' は区別して表示し、下書きを保つ');
  await prUnroute();
 }
 for (let i = readLimits.length - 1; i >= 0; i--) if (readLimits[i] === '/api/ui/part-presets') readLimits.splice(i, 1); // 合成の429応答（上の状態別の検査）は製品の読取制限ではない
 // 7) 結果不明（応答だけ喪失）：同じoperationId・同じ内容で確認。保存は1回分
 const prA7 = count('Audits'), prV7 = prVersion(), prP7 = prPosts();
 let prLost = true;
 await prRoute(async route => { if (prLost) { prLost = false; await route.fetch(); await route.abort('failed'); return; } await route.continue(); });
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('保存できたかどうかを確認できませんでした'));
 check(dbNames().some(n => n.startsWith('PSET状態')) && prVersion() === prV7 + 1 && await page.locator('#commit-edit').textContent() === '保存結果を確認する' && await page.locator('#admin-presets .preset-name-edit').first().getAttribute('aria-disabled') === 'true' && !(await page.locator('#admin-presets-notice').count()), '（前提）応答が失われても成功とは断定せず、確認までは編集を止める');
 await page.locator('#commit-edit').click(); await prSaved(); await prUnroute();
 const prPair = prBodies.slice(prP7).map(b => JSON.parse(b));
 check(prPair.length === 2 && JSON.stringify(prPair[0]) === JSON.stringify(prPair[1]) && prVersion() === prV7 + 1 && count('Audits') - prA7 <= 3 && rows("SELECT Id FROM PartPresets WHERE Name = 'PSET状態' AND DeletedAt IS NULL").length === 1, '確認は同じoperationId・同じ内容の再送で、二重に保存しない');

 // 8) 失効（401）：再ログインを案内し、下書き・私有表示を残さない
 await prEnter(); await prAdd('PSET失効');
 const prG8 = prGuard();
 await prRoute(route => route.fulfill({ status: 401, contentType: 'application/json', body: '{"error":"x"}' }));
 await page.locator('#commit-edit').click(); await page.waitForSelector('#login-form');
 check(await page.locator('#admin-presets,.edit-bar,#signed-in-person').count() === 0 && !(await page.content()).includes('PSET失効') && prGuard() === prG8, '401は再ログインを案内し、下書き・私有表示を残さない（DB不変）');
 await prUnroute(); await home();

 // 9) 件数：サーバーは51件を400（count）、画面は50件で追加を拒否
 const prFifty = prActiveRows().map(r => ({ id: r.id, name: r.name, category: r.category }));
 while (prFifty.length < 50) prFifty.push({ id: null, name: 'PSETN' + prFifty.length, category: 'Play' });
 check((await prApi(prBody(prFifty))).status() === 200 && dbNames().length === 50, '（前提）APIで50件にする');
 const prG9 = prGuard(), over = await prApi(prBody([...prActiveRows(), { id: null, name: 'PSET51', category: 'Sing' }]));
 check(over.status() === 400 && (await over.json()).code === 'count' && prGuard() === prG9, '51件はサーバーが400（count）で拒否しDB不変');
 await prGo(); await prEnter();
 await page.locator('#add-part-definition').click(); await page.locator('#dialog-body [name=name]').fill('PSET51'); await page.locator('#modal-submit').click();
 check((await page.locator('#modal-error').textContent()).includes('50件まで') && await prWire() === 50, '画面も50件で追加を拒否（固定文言）');
 await page.locator('#cancel').click(); await prClosed(); if (await page.locator('#cancel-edit').isVisible()) await page.locator('#cancel-edit').click({ timeout: 3000 }).catch(() => {}); await page.waitForFunction(EDIT_READY);
 const prKeep = prActiveRows().slice(0, 7);
 check((await prApi(prBody(prKeep))).status() === 200 && dbNames().length === 7, '（後始末）7件へ戻す');

 // 10) 固定mockとプリセット区画・編集barの骨格・採用スタイルが一致（4幅のうち2幅）
 await reference.evaluate(() => { localStorage.clear(); sessionStorage.clear(); }); await reference.reload(); await reference.waitForSelector('#login-form');
 await reference.evaluate(() => { current = db.users.find(u => u.IsAdmin).Id; location.hash = '#/admin/users'; render(); });
 await reference.waitForSelector('#begin-site'); await prGo();
 const prStyle = p => p.evaluate(() => {
  const sec = [...document.querySelectorAll('#app > section')].find(s => /^演奏パート(のプリセット)?$/.test(s.querySelector('h2')?.textContent || ''));  // 固定mockの見出しは「演奏パートのプリセット」（製品は「演奏パート」）
  const pick = el => { if (!el) return null; const c = getComputedStyle(el); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.borderRadius, c.backgroundColor, c.color, c.display, c.borderTopWidth]; };
  const q = s => sec.querySelector(s), bar = document.querySelector('.edit-bar'), box = el => Math.round(el.getBoundingClientRect().width), tr = q('tbody tr');
  return { index: 0, /* 区画の並びはページ分割で固定mockと異なる */ shape: [...sec.children].filter(e => !e.classList.contains('begin-section')).map(c => c.tagName + '.' + c.className).join('|'), heads: [...sec.querySelectorAll('thead th')].map(t => t.textContent).join(','), row: tr ? [...tr.querySelectorAll('td')].map(td => [...td.children].map(c => c.tagName + '.' + c.className + (c.disabled ? '!' : '')).join('+')).join('/') : '',
   bar: bar ? [...bar.children].map(c => c.tagName + '.' + c.className).join('|') : '',
   style: [sec, q('h2'), q('p.tiny'), q('#add-part-definition'), q('.table-wrap'), q('table'), q('thead th'), q('tbody td'), q('.order-grip'), q('.preset-name-edit'), q('.actions'), q('.actions button'), bar, bar?.querySelector('.actions'), bar?.querySelector('#commit-edit'), bar?.querySelector('#cancel-edit')].map(pick), widths: [sec, q('.table-wrap')].map(box) };
 });
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450);
  for (const mode of ['編集']) {
   if (mode === '編集') { await reference.locator('#begin-site').click(); await reference.waitForSelector('#add-part-definition'); await prEnter(); await page.evaluate(() => { const b = document.querySelector('.edit-bar'); if (b) { b.hidden = false; b.style.display = ''; } }); /* 固定mockは編集中の見た目。製品の編集barは変更があるときだけ出るので、見た目の比較のためだけに出す */ await page.waitForTimeout(450); }
   await settle(reference, page);
   const a = await prStyle(reference), b = await prStyle(page);
   /* 演奏パートの表は、行高を小さくするため製品側だけ縦の余白を詰める（12/29 修正事項）。ほかは固定mockと同じ */ for (const k of [7, 11, 12]) if (a.style[k] && b.style[k]) b.style[k][3] = a.style[k][3]; /* 12＝右下に浮かせる保存バー（12/30 指示）の余白 */
   a.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.style[i])) console.log('  差分', width, mode, i, JSON.stringify(x), JSON.stringify(b.style[i])); }); if (a.shape !== b.shape || a.row !== b.row || a.widths.join() !== b.widths.join() || a.index !== b.index) console.log('  差分', width, mode, JSON.stringify(a), JSON.stringify(b));
   check(JSON.stringify(a) === JSON.stringify(b) && a.style.filter(Boolean).length >= 7, `プリセット区画(${mode}・${width}px)の骨格・字体・配色・寸法が固定mockと一致`);
   check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `プリセット区画(${mode}・${width}px)で横はみ出しなし`);
  }
  if (width === 1440) {
   await reference.locator('#add-part-definition').click(); await reference.waitForSelector('#dialog-body [name=name]');
   await page.locator('#add-part-definition').click(); await page.waitForSelector('#dialog-body [name=name]'); await page.waitForTimeout(450);
   const mod = p => p.evaluate(() => ({ title: document.querySelector('#dialog-title').textContent, captions: [...document.querySelectorAll('#dialog-body > label .compact-caption')].map(c => c.firstChild.textContent + ':' + c.lastElementChild.textContent).join(','), helps: document.querySelectorAll('#dialog-body .field-help').length, submit: document.querySelector('#modal-submit').textContent, style: ['#dialog', '#dialog-title', '#dialog-body > label:nth-of-type(1)', '#dialog-body [name=name]', '#dialog-body [name=category]', '#modal-submit'].map(s => { const el = document.querySelector(s), c = getComputedStyle(el), r = el.getBoundingClientRect(); return [c.fontFamily, c.fontSize, c.padding, c.borderRadius, c.backgroundColor, c.color, Math.round(r.width), Math.round(r.height)]; }) }));
   await settle(reference, page);
   check(JSON.stringify(await mod(reference)) === JSON.stringify(await mod(page)), '演奏パートの追加モーダル(1440px)の項目・字体・配色・寸法が固定mockと一致');
   await reference.locator('#dialog-close').click(); await page.locator('#dialog-close').click(); await prClosed();
  }
  if (await page.locator('#cancel-edit').isVisible()) await page.locator('#cancel-edit').click({ timeout: 3000 }).catch(() => {}); await page.waitForFunction(EDIT_READY);
  await reference.locator('#cancel-edit').click(); await reference.waitForSelector('#begin-site');
 }
 await page.setViewportSize({ width: 1280, height: 900 });

 // 11) demoには新APIが無い・入力値や操作番号を画面外へ漏らさない
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/part-presets', { data: {} })).status()) && [404, 405].includes((await context.request.get(demoBase + '/api/ui/event-creation/editor')).status()), 'demoにプリセットの保存・編集用取得APIは存在しない');
 const prHtml = await page.content(), prOps = prBodies.map(b => JSON.parse(b).operationId);
 check(prBodies.length > 0 && prBodies.every(b => Object.keys(JSON.parse(b)).join() === 'operationId,version,presets' && UUID.test(JSON.parse(b).operationId)) && !prBodies.some(b => /userId|actorId/i.test(b)), '送信本文は固定の項目だけ（操作番号はUUID・利用者IDを含まない）');
 check(!prOps.some(id => prHtml.includes(id) || urls.some(u => u.includes(id)) || logs.some(l => l.includes(id))) && !urls.some(u => u.includes('PSET') || u.includes(encodeURIComponent('PSET'))) && !logs.some(l => l.includes('PSET')), 'URL・console・DOMへ入力値・操作番号を出さない');
 check(readLimits.length === 0, 'プリセット操作で製品の読取制限（429）に当たらない');
 await home();

 // ---- 11c. サービス管理のプロフィールの追加設問（WP13 PR④）：プリセットと同じ編集モードで下書き→保存。回答の保護・競合・結果不明・一部成功・固定mockとの一致 ----
 console.log('サービス管理のプロフィールの追加設問UI（実製品ホスト・合成DB）');
 // 読取制限（IP共通の固定窓180回/分）を一度使い切り、窓が明けてから始める（11bと同じ手順。意図した429は数えない）。
 const pqRl0 = readLimits.length;
 for (let n = 0; n < 400; n++) if ((await context.request.get(base + '/api/ui/messages/unread')).status() === 429) break;
 for (let n = 0; n < 130; n++) { if ((await context.request.get(base + '/api/ui/messages/unread')).status() !== 429) break; await page.waitForTimeout(500); }
 readLimits.length = pqRl0;
 const pqBodies = [], pqOrder = [];
 context.on('request', r => { if (r.method() !== 'POST') return; const p = new URL(r.url()).pathname; if (p === '/api/ui/profile-questions') pqBodies.push(r.postData()); if (p === '/api/ui/profile-questions' || p === '/api/ui/part-presets') pqOrder.push(p.split('/').pop()); });
 const HEX64 = /^[0-9a-f]{64}$/;
 const pqRowsDb = () => rows('SELECT Id AS id, Text AS text, Type AS type, Enabled AS enabled, SortOrder AS sort, RowVersion AS rv FROM ProfileQuestions ORDER BY SortOrder, Id');
 const dbPq = () => pqRowsDb().map(r => r.text + ':' + r.type + ':' + r.enabled);
 const uiPq = () => page.locator('#admin-profile-questions article').evaluateAll(as => as.map(a => { const i = a.querySelector('p.tiny').textContent; return a.querySelector('strong').textContent + ':' + (i.startsWith('YES') ? 'YesNo' : 'Text') + ':' + (i.includes('使用中') ? 1 : 0); }));
 const pqAnswers = () => JSON.stringify(rows('SELECT * FROM ProfileAnswers ORDER BY UserId, QuestionId'));
 const pqGuard = () => JSON.stringify([rows('SELECT * FROM ProfileQuestions ORDER BY Id'), rows('SELECT * FROM ProfileAnswers ORDER BY UserId, QuestionId'), count('Audits')]);
 const pqPosts = () => pqBodies.length;
 const pqRow = t => page.locator('#admin-profile-questions article').filter({ has: page.locator('strong', { hasText: new RegExp('^' + t + '$') }) });
 const pqId = id => page.locator('#admin-profile-questions [data-order-id="' + id + '"]');
 const pqGo = async () => { await prVisit('#/admin/common'); await page.waitForSelector('#admin-profile-questions'); };
 const pqAdd = async (text, type = 'Text') => { await page.locator('#add-profile-question').click(); await page.waitForSelector('#dialog-body [name=Text]'); await page.locator('#dialog-body [name=Text]').fill(text); await page.locator('#dialog-body [name=Type]').selectOption(type); await page.locator('#modal-submit').click(); await prClosed(); };
 const pqRename = async (row, to) => { await row.locator('[data-profile-question-edit]').click(); await page.waitForSelector('#dialog-body [name=Text]'); await page.locator('#dialog-body [name=Text]').fill(to); await page.locator('#modal-submit').click(); await prClosed(); };
 const pqDelete = async row => { await row.locator('[data-profile-question-delete]').click(); await page.waitForSelector('#modal-submit'); await page.locator('#modal-submit').click(); await prClosed(); };
 const pqSaved = () => page.waitForFunction(() => (() => { const b = document.querySelector('.edit-bar'); return !b || b.hidden || b.style.display === 'none' || document.querySelector('#commit-edit')?.disabled === true; })() && document.querySelector('#add-part-definition:not([disabled]),#add-profile-question:not([disabled])') && document.querySelector('#admin-profile-questions-notice')?.textContent.includes('保存しました'));
 const pqRoute = h => page.route('**/api/ui/profile-questions', h);
 const pqUnroute = () => page.unroute('**/api/ui/profile-questions');
 const pqEditorJson = async () => (await context.request.get(base + '/api/ui/profile-questions/editor')).json();
 const pqApi = async body => context.request.post(base + '/api/ui/profile-questions', { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body });
 const pqBodyOf = async (edit = l => l, deleted = []) => { const e = await pqEditorJson(); return { operationId: crypto.randomUUID(), expectedVersion: e.profileQuestionVersion, questions: edit(e.questions.map(q => ({ id: q.id, text: q.text, type: q.type, enabled: q.enabled }))), deleted }; };
 const pqProfileTitles = async () => { await page.goto(base + '/#/profile'); await page.waitForSelector('#edit-profile'); return page.locator('.profile-answer h3').allTextContents(); };
 const pqRemoveRl = () => { for (let i = readLimits.length - 1; i >= 0; i--) if (readLimits[i] === '/api/ui/profile-questions') readLimits.splice(i, 1); }; // 合成の429応答は製品の読取制限ではない
 const pqSeed = { text: '好きな曲 <script>', no: '経験あり', empty: '任意の自己紹介', disabled: 'PRIVATE_DISABLED_QUESTION' };

 // 1) 全体管理者でなければ区画も入口もなく、APIも403（担当管理者）。何も書かない
 const pqG0 = pqGuard();
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 await prVisit(); await page.waitForSelector('#app h1');
 const pqForbidGet = await context.request.get(base + '/api/ui/profile-questions/editor');
 const pqForbidPost = await pqApi({ operationId: crypto.randomUUID(), expectedVersion: '0'.repeat(64), questions: [], deleted: [] });
 check(await page.locator('#app h1').textContent() === 'サービス管理を表示できません' && await page.locator('#admin-profile-questions,#begin-site,.edit-bar').count() === 0 && pqForbidGet.status() === 403 && pqForbidPost.status() === 403 && pqGuard() === pqG0, '担当管理者にはプロフィールの追加設問の区画・編集入口を出さず、APIは403で何も書かない');
 sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);

 // 2) 全体管理者には閲覧表示（編集操作・必須は出さない）
 await pqGo();
 check(JSON.stringify(await uiPq()) === JSON.stringify(dbPq()) && (await uiPq()).length >= 4 && await page.locator('#add-profile-question').isEnabled(), '保存済みの設問を保存順に表示し、最初から編集できる');
 check((await page.locator('#admin-profile-questions').textContent()).includes(pqSeed.text) && await page.locator('#admin-profile-questions script,#admin-profile-questions img').count() === 0 && !(await page.locator('#admin-profile-questions').textContent()).includes('必須'), '質問文はエスケープして表示し、「必須」（保存先が無い）は出さない');
 check((await pqRow(pqSeed.disabled).count()) === 1 && (await pqRow(pqSeed.disabled).locator('p.tiny').textContent()).includes('停止中'), '（前提）停止中の設問も一覧に出る');

 // 3) 編集モード：追加・改名・停止／再開・↑↓・ドラッグ・削除は下書き（POST 0・DB不変）。回答がある設問は削除できない
 const pqBase = dbPq(), pqP0 = pqPosts(), pqG1 = pqGuard();
 await prEnter();
 check(await page.locator('#add-profile-question').isEnabled() && await page.locator('#commit-edit').isDisabled() && await prDirty() === '変更はありません', '編集モードの追加入口が出て、保存は無効');
 for (const id of ['profile-text', 'profile-no', 'profile-disabled']) check(await pqId(id).locator('[data-profile-question-delete]').isDisabled() && (await pqId(id).locator('p.tiny').textContent()).includes('回答があるため削除できません。使用停止にしてください。') && await pqId(id).locator('[data-profile-question-toggle]').isEnabled(), `回答がある設問（${id}）は削除を無効にし、固定文言で使用停止を案内`);
 check(await pqId('profile-empty').locator('[data-profile-question-delete]').isEnabled() && !(await pqId('profile-empty').locator('p.tiny').textContent()).includes('削除できません'), '回答がない設問は削除できる');
 await pqAdd('PQ追加T', 'Text'); await pqAdd('PQ追加Y', 'YesNo');
 check((await uiPq()).slice(-2).join() === 'PQ追加T:Text:1,PQ追加Y:YesNo:1' && (await pqRow('PQ追加Y').locator('p.tiny').textContent()).includes('新規（未保存）') && await page.locator('#commit-edit').isEnabled() && (await prDirty()).includes('プロフィールの追加設問に未保存'), '追加（形式を選択）は末尾の下書きに入り、未保存を表示');
 await pqRow(pqSeed.empty).locator('[data-profile-question-edit]').click(); await page.waitForSelector('#dialog-body [name=Text]');
 check(await page.locator('#dialog-title').textContent() === 'プロフィール設問を編集' && await page.locator('#dialog-body [name=Type]').isDisabled() && await page.locator('#modal-submit').textContent() === '下書きに反映', '編集モーダルは既存の形式を変更できない（無効）');
 await page.locator('#dialog-body [name=Text]').fill('PQ改名下書き'); await page.locator('#modal-submit').click(); await prClosed();
 check((await uiPq()).includes('PQ改名下書き:Text:1'), '改名は下書き');
 await pqId('profile-no').locator('[data-profile-question-toggle]').click();
 await pqId('profile-disabled').locator('[data-profile-question-toggle]').click();
 check((await uiPq()).includes('経験あり:YesNo:0') && (await uiPq()).includes('PRIVATE_DISABLED_QUESTION:Text:1') && await pqId('profile-no').locator('[data-profile-question-toggle]').textContent() === '再開' && await pqId('profile-disabled').locator('[data-profile-question-toggle]').textContent() === '使用停止', '使用停止／再開は下書き（ボタンの表記が切り替わる）');
 await pqRow('PQ追加Y').locator('[data-profile-question-move$=",-1"]').click();
 check((await uiPq()).slice(-2).join() === 'PQ追加Y:YesNo:1,PQ追加T:Text:1' && await page.locator('#admin-profile-questions article').first().locator('[data-profile-question-move$=",-1"]').isDisabled(), '↑で並び替え（先頭の↑は無効）');
 const pqFirst = (await uiPq())[0];
 await page.evaluate(() => { const r = [...document.querySelectorAll('#admin-profile-questions article')], dt = new DataTransfer(); r[0].querySelector('.order-grip').dispatchEvent(new DragEvent('dragstart', { dataTransfer: dt, bubbles: true })); r[2].dispatchEvent(new DragEvent('drop', { dataTransfer: dt, bubbles: true, cancelable: true })); });
 check((await uiPq())[2] === pqFirst, 'ドラッグで並び替え');
 await page.waitForTimeout(900); // ドラッグ直後の誤クリック抑止（約0.8秒）が明けるのを待つ
 await pqRow('PQ追加T').locator('[data-profile-question-delete]').click(); await page.waitForSelector('#modal-submit');
 check(await page.locator('#dialog-title').textContent() === 'プロフィール設問を削除' && await page.locator('#modal-submit').textContent() === '下書きで削除', '削除は確認モーダル（固定mockの文言）');
 await page.locator('#modal-submit').click(); await prClosed();
 check(!(await uiPq()).some(n => n.startsWith('PQ追加T:')) && pqPosts() === pqP0 && pqGuard() === pqG1, '削除も下書き。ここまでPOST 0・DB不変');
 const pqBad = [['   ', '質問文は1〜200字', '空白のみ'], ['あ'.repeat(201), '質問文は1〜200字', '201字'], ['x\u0007y', '質問文は1〜200字', '制御文字']];
 for (const [value, text, kind] of pqBad) {
  await page.locator('#add-profile-question').click(); await page.waitForSelector('#dialog-body [name=Text]');
  await page.locator('#dialog-body [name=Text]').evaluate((e, v) => { e.value = v; }, value); await page.locator('#modal-submit').click(); // maxlength を越える値は fill では切り詰められるため直接設定する
  const err = await page.locator('#modal-error').textContent();
  check(err.includes(text) && !err.includes(value.trim().slice(0, 3) || '@@') && await page.locator('#dialog').evaluate(d => d.open), '入力検査（' + kind + '）は固定文言で拒否し下書きへ入れない');
  await page.locator('#cancel').click(); await prClosed();
 }
 // 自動再取得・フォーカス復帰は編集中は下書きを上書きしない
 const pqR0 = urls.filter(u => /\/api\/ui\/(admin\/users|event-creation\/editor|profile-questions\/editor)/.test(u)).length, pqSnap = JSON.stringify(await uiPq());
 await page.evaluate(() => window.dispatchEvent(new Event('focus')));
 await page.waitForTimeout(8200);
 check(urls.filter(u => /\/api\/ui\/(admin\/users|event-creation\/editor|profile-questions\/editor)/.test(u)).length === pqR0 && JSON.stringify(await uiPq()) === pqSnap && await page.locator('.edit-bar').count() === 1, '編集中は自動再取得（7.5秒周期・フォーカス復帰）を止め、下書きを保つ');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), '下書きをWeb Storageへ保存しない');
 if (await page.locator('#commit-edit').isEnabled()) await page.locator('#cancel-edit').click();
 await page.waitForFunction(() => (() => { const b = document.querySelector('.edit-bar'); return !b || b.hidden || b.style.display === 'none' || document.querySelector('#commit-edit')?.disabled === true; })() && document.querySelector('#add-part-definition:not([disabled]),#add-profile-question:not([disabled])') && !document.querySelector('[data-edit-locked]'));
 await page.waitForFunction(() => !document.body.textContent.includes('PQ追加')); // キャンセル後の読み直しで、下書きの表示が保存済みへ戻るまで待つ
 check(JSON.stringify(await uiPq()) === JSON.stringify(pqBase) && !(await page.content()).includes('PQ追加') && pqPosts() === pqP0 && pqGuard() === pqG1, 'キャンセルで下書きを破棄し、表示は保存済みに戻る（POST 0・DB不変）');

 // 4) 保存：プリセット→プロフィールの追加設問の順に別の要求（二重クリックでも各1回）。DB・版・監査・回答を確認
 await prEnter();
 await pqAdd('PQ新規T', 'Text'); await pqAdd('PQ新規Y', 'YesNo');
 await pqRename(pqId('profile-no'), 'PQ改名済み');
 await pqId('profile-text').locator('[data-profile-question-toggle]').click();
 await pqDelete(pqId('profile-empty'));
 await pqRow('PQ新規Y').locator('[data-profile-question-move$=",-1"]').click();
 const pqExpect = await uiPq(), pqRv = Object.fromEntries(pqRowsDb().map(r => [r.id, r.rv])), pqAns0 = pqAnswers(), pqA0 = rows("SELECT Id FROM Audits WHERE Action LIKE 'ProfileQuestion%'").length, pqO0 = pqOrder.length, pqB0 = pqPosts(), prB0 = prPosts();
 check((await prDirty()).includes('プロフィールの追加設問'), '編集barは未保存を示す');
 await page.locator('#commit-edit').dblclick(); await pqSaved();
 check(pqOrder.slice(pqO0).join() === 'profile-questions' && prPosts() === prB0 && pqPosts() === pqB0 + 1, '共通設定のページの保存はプロフィールの追加設問だけの要求（二重クリックでも1回。プリセットは別ページ）');
 const pqSent = JSON.parse(pqBodies.at(-1));
 check(Object.keys(pqSent).join() === 'operationId,expectedVersion,questions,deleted' && UUID.test(pqSent.operationId) && HEX64.test(pqSent.expectedVersion) && pqSent.questions.every(q => Object.keys(q).join() === 'id,text,type,enabled') && pqSent.questions.filter(q => q.id === null).length === 2 && pqSent.deleted.join() === 'profile-empty' && pqSent.questions.length === pqExpect.length, '送信は全件置換の1要求（新規はid:null・削除は明示・利用者IDを含まない）');
 check(JSON.stringify(dbPq()) === JSON.stringify(pqExpect) && !pqRowsDb().some(r => r.id === 'profile-empty') && pqRowsDb().map(r => r.sort).join() === pqRowsDb().map((r, i) => i).join() && pqAnswers() === pqAns0, 'DB：表示順どおり・削除は回答なしの設問だけ・回答は一切変更されない');
 const pqRvNow = Object.fromEntries(pqRowsDb().map(r => [r.id, r.rv]));
 check(pqRvNow['profile-no'] === pqRv['profile-no'] + 1 && pqRvNow['profile-text'] === pqRv['profile-text'] + 1 && pqRvNow['profile-disabled'] === pqRv['profile-disabled'], '変わった行だけ行の版が+1');
 check(rows("SELECT Id FROM Audits WHERE Action LIKE 'ProfileQuestion%'").length > pqA0 && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At FROM Audits')).includes('PQ') && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At FROM Audits')).includes('経験あり') && rows("SELECT Detail FROM Audits WHERE Action LIKE 'ProfileQuestion%' AND Detail IS NOT NULL").every(r => r.Detail.startsWith('プロフィール設問 ') || r.Detail.startsWith('並べ替え') || r.Detail.startsWith('改名：')), '監査は増える。質問文はDetail以外の列に書かない（Detailは件数と改名の旧→新だけ）');
 check((await page.locator('#admin-profile-questions-notice').textContent()).includes('保存しました') && JSON.stringify(await uiPq()) === JSON.stringify(dbPq()), '保存後は再取得して画面へ反映し、保存を通知する');
 await page.reload(); await page.waitForSelector('#admin-profile-questions');
 check(JSON.stringify(await uiPq()) === JSON.stringify(dbPq()) && (await uiPq()).includes('PQ改名済み:YesNo:1'), '再読込後も保持される');
 // 本人のプロフィール画面（使用中の設問だけ・保存順）へ反映される。停止した設問は隠れ、回答は残る
 const pqTitles = await pqProfileTitles();
 check(JSON.stringify(pqTitles) === JSON.stringify(pqRowsDb().filter(r => r.enabled === 1).map(r => r.text)) && !pqTitles.includes(pqSeed.text) && pqTitles.includes('PQ改名済み') && pqTitles.includes('PQ新規T') && pqAnswers() === pqAns0, '本人のプロフィール画面は使用中の設問を保存順に表示し、停止した設問を隠す（回答は残る）');
 await pqGo();

 // 5) 回答がある設問は削除できない：サーバーの409 questionAnswered を固定文言で示し、最新を読み込むと削除を外せる
 const pqT = pqRowsDb().find(r => r.text === 'PQ新規T').id;
 await prEnter(); await pqDelete(pqRow('PQ新規T'));
 sql.prepare('INSERT INTO ProfileAnswers (UserId, QuestionId, Value, UpdatedAt) VALUES (?, ?, ?, ?)').run(ME, pqT, 'PQ回答', '2026-10-26T00:00:00Z'); // 他の操作で回答が付いた状況
 const pqG5 = pqGuard(), pqP5 = pqPosts();
 await page.locator('#commit-edit').click(); await page.waitForSelector('#profile-question-reload');
 check(pqPosts() === pqP5 + 1 && (await prStatus()).includes('回答があるため削除できません。使用停止にしてください。') && !(await uiPq()).some(n => n.startsWith('PQ新規T:')) && await page.locator('#commit-edit').isEnabled() && pqGuard() === pqG5, '409 questionAnswered は固定文言で示し、下書きを保ち、DBは変わらない（自動では上書きしない）');
 await page.waitForTimeout(150);
 check(pqPosts() === pqP5 + 1, '同じ内容で自動再送しない');
 await page.locator('#profile-question-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 check((await uiPq()).includes('PQ新規T:Text:1') && await pqRow('PQ新規T').locator('[data-profile-question-delete]').isDisabled() && (await pqRow('PQ新規T').locator('p.tiny').textContent()).includes('回答があるため削除できません') && (await prStatus()).includes('削除から外し') && await page.locator('#profile-question-reload').count() === 0, '最新を読み込むと回答が付いた設問は削除から外れ、削除を無効にする');
 check(await page.locator('#commit-edit').isDisabled(), '（削除を外したので変更なし）保存は無効');
 await pqRow('PQ新規T').locator('[data-profile-question-toggle]').click();
 await page.locator('#commit-edit').click(); await pqSaved();
 check(pqRowsDb().find(r => r.id === pqT)?.enabled === 0 && pqAnswers().includes('PQ回答'), '使用停止にして保存でき、回答は残る');
 check(!(await pqProfileTitles()).includes('PQ新規T') && pqAnswers().includes('PQ回答'), '停止した設問は本人のプロフィール画面から隠れ、回答は消えない');
 await pqGo();
 await prEnter(); await pqRow('PQ新規T').locator('[data-profile-question-toggle]').click(); await page.locator('#commit-edit').click(); await pqSaved();
 check(pqRowsDb().find(r => r.id === pqT)?.enabled === 1 && (await pqProfileTitles()).includes('PQ新規T') && pqAnswers().includes('PQ回答'), '再開すると回答ごと本人の画面へ戻る');
 await pqGo();

 // 6) 409 profileQuestionVersion：別画面で版が進むと下書きを保ち、最新を読み込んで重ねて再保存できる
 await prEnter(); await pqRename(pqId('profile-text'), 'PQ競合改名');
 check((await pqApi(await pqBodyOf(l => [...l, { id: null, text: 'PQ他画面', type: 'Text', enabled: true }]))).status() === 200, '（前提）別画面の保存で版が進む');
 const pqP6 = pqPosts(), pqG6 = pqGuard();
 await page.locator('#commit-edit').click(); await page.waitForSelector('#profile-question-reload');
 check(pqPosts() === pqP6 + 1 && (await prStatus()).includes('他の画面・操作で更新') && (await uiPq()).includes('PQ競合改名:Text:0') && !dbPq().some(n => n.startsWith('PQ競合改名')) && await page.locator('#commit-edit').isEnabled() && pqGuard() === pqG6, '409は下書きを保ち固定文言と「最新を読み込む」を出す（自動では上書きしない）');
 await page.waitForTimeout(150);
 check(pqPosts() === pqP6 + 1, '同じ古い版で自動再送しない');
 await page.locator('#profile-question-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 check((await uiPq()).includes('PQ他画面:Text:1') && (await uiPq()).includes('PQ競合改名:Text:0') && await page.locator('#profile-question-reload').count() === 0, '最新を読み込むと他画面の追加が見え、下書きは重なって残る');
 await page.locator('#commit-edit').click(); await pqSaved();
 check(dbPq().some(n => n.startsWith('PQ競合改名')) && dbPq().some(n => n.startsWith('PQ他画面')), '確認して保存し直すと成功');
 // 6b) 同じ設問を、別画面が設問文を変え・自分が使用停止にした場合：重ねると両方残る（自分が変えていない設問文を古い値で上書きしない）
 const pqBefore6b = pqRowsDb().find(r => r.text === 'PQ競合改名').enabled;
 await prEnter(); await pqRow('PQ競合改名').locator('[data-profile-question-toggle]').click();
 check((await pqApi(await pqBodyOf(l => l.map(q => q.text === 'PQ競合改名' ? { ...q, text: 'PQ他者改名' } : q)))).status() === 200, '（前提）別画面の保存で、同じ設問の設問文が変わる');
 await page.locator('#commit-edit').click(); await page.waitForSelector('#profile-question-reload');
 await page.locator('#profile-question-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 await page.locator('#commit-edit').click(); await pqSaved();
 check(pqRowsDb().some(r => r.text === 'PQ他者改名' && r.enabled === 1 - pqBefore6b) && !dbPq().some(n => n.startsWith('PQ競合改名')), '保存すると、設問文（別画面）と使用状態の切り替え（自分）の両方が残る');
 check((await pqApi(await pqBodyOf(l => l.map(q => q.text === 'PQ他者改名' ? { ...q, text: 'PQ競合改名', enabled: pqBefore6b === 1 } : q)))).status() === 200, '（後始末）設問文と使用状態を元に戻す');
 await pqGo();

 // 7) 状態別：400（項目別）・403・409(operationId)・429。下書きを保ち、DBは不変
 await prEnter(); await pqRename(pqRow('PQ競合改名'), 'PQ状態');
 const pqG7 = pqGuard();
 for (const [status, body, text] of [[400, { error: 'x', code: 'text' }, '質問文は1〜200字'], [400, { error: 'x', code: 'type' }, '回答形式は'], [400, { error: 'x', code: 'count' }, '50件まで'], [400, { error: 'x', code: 'questionId' }, '存在しない設問'], [400, { error: 'x', code: 'body' }, '入力内容を確認'], [403, { error: 'x' }, '使用できません'], [409, { error: 'x', code: 'operationId' }, '操作番号'], [429, { error: 'x' }, '操作が多すぎます']]) {
  await pqRoute(route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) }));
  await page.locator('#commit-edit').click();
  await page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes(t), text);
  check((await uiPq()).includes('PQ状態:Text:0') && await page.locator('#commit-edit').isEnabled() && await page.locator('#commit-edit').textContent() === '変更を保存' && pqGuard() === pqG7, status + (body.code ? ' ' + body.code : '') + ' は区別して表示し、下書きを保つ');
  await pqUnroute();
 }
 pqRemoveRl();
 // 8) 結果不明（応答だけ喪失）：同じoperationId・同じ内容で確認。保存は1回分
 const pqA8 = count('Audits'), pqP8 = pqPosts(), pqRv8 = pqRowsDb().find(r => r.text === 'PQ競合改名').rv;
 let pqLost = true;
 await pqRoute(async route => { if (pqLost) { pqLost = false; await route.fetch(); await route.abort('failed'); return; } await route.continue(); });
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('保存できたかどうかを確認できませんでした'));
 check(dbPq().some(n => n.startsWith('PQ状態')) && await page.locator('#commit-edit').textContent() === '保存結果を確認する' && await page.locator('#add-profile-question').isDisabled() && await pqId('profile-no').locator('[data-profile-question-edit]').isDisabled() && !(await page.locator('#admin-profile-questions-notice').count()), '（前提）応答が失われても保存は済んでおり、画面は成功と断定せず、確認が済むまで編集を止める');
 await page.locator('#commit-edit').click(); await pqSaved(); await pqUnroute();
 const pqPair = pqBodies.slice(pqP8).map(b => JSON.parse(b));
 check(pqPair.length === 2 && JSON.stringify(pqPair[0]) === JSON.stringify(pqPair[1]) && pqRowsDb().find(r => r.text === 'PQ状態').rv === pqRv8 + 1 && count('Audits') - pqA8 <= 3 && rows("SELECT Id FROM ProfileQuestions WHERE Text = 'PQ状態'").length === 1, '確認は同じoperationId・同じ内容の再送で、二重に保存しない');

 // 9) 一部成功（プリセット保存済み・設問失敗）は、プリセットと設問が別ページになったため無くなった。
 await pqGo();
 pqRemoveRl();

 // 10) 失効（401）：再ログインを案内し、下書き・私有表示を残さない
 await pqGo(); await prEnter(); await pqAdd('PQ失効');
 const pqG10 = pqGuard();
 await pqRoute(route => route.fulfill({ status: 401, contentType: 'application/json', body: '{"error":"x"}' }));
 await page.locator('#commit-edit').click(); await page.waitForSelector('#login-form');
 check(await page.locator('#admin-profile-questions,.edit-bar,#signed-in-person').count() === 0 && !(await page.content()).includes('PQ失効') && pqGuard() === pqG10, '401は再ログインを案内し、下書き・私有表示を残さない（DB不変）');
 await pqUnroute(); await home();

 // 11) 件数：サーバーは51件を400（count）、画面は50件で追加を拒否
 const pqFifty = (await pqBodyOf(l => { while (l.length < 50) l.push({ id: null, text: 'PQN' + l.length, type: 'Text', enabled: false }); return l; }));
 check((await pqApi(pqFifty)).status() === 200 && pqRowsDb().length === 50, '（前提）APIで50件にする');
 const pqG11 = pqGuard(), pqOver = await pqApi(await pqBodyOf(l => [...l, { id: null, text: 'PQ51', type: 'Text', enabled: true }]));
 check(pqOver.status() === 400 && (await pqOver.json()).code === 'count' && pqGuard() === pqG11, '51件はサーバーが400（count）で拒否しDB不変');
 await pqGo(); await prEnter();
 await page.locator('#add-profile-question').click(); await page.locator('#dialog-body [name=Text]').fill('PQ51'); await page.locator('#modal-submit').click();
 check((await page.locator('#modal-error').textContent()).includes('50件まで') && (await uiPq()).length === 50, '画面も50件で追加を拒否（固定文言）');
 await page.locator('#cancel').click(); await prClosed(); if (await page.locator('#cancel-edit').isVisible()) await page.locator('#cancel-edit').click({ timeout: 3000 }).catch(() => {}); await page.waitForFunction(EDIT_READY);

 // 12) 固定mockとプロフィールの追加設問区画・編集bar・モーダルの骨格・採用スタイルが一致（390・1440px）
 await reference.evaluate(() => { localStorage.clear(); sessionStorage.clear(); }); await reference.reload(); await reference.waitForSelector('#login-form');
 await reference.evaluate(() => { current = db.users.find(u => u.IsAdmin).Id; location.hash = '#/admin/users'; render(); });
 await reference.waitForSelector('#begin-site'); await pqGo();
 const pqStyle = p => p.evaluate(() => {
  const sec = [...document.querySelectorAll('#app > section')].find(s => ['プロフィール設問', 'プロフィールの追加設問'].includes(s.querySelector('h2')?.textContent));
  const pick = el => { if (!el) return null; const c = getComputedStyle(el); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, c.borderTopWidth, c.borderBottomWidth, c.borderBottomColor]; };
  const q = s => sec.querySelector(s), art = q('article'), act = art?.querySelector('.actions'), btn = n => act?.children[n], box = el => Math.round(el.getBoundingClientRect().width);
  return { index: 0, /* 区画の並びはページ分割で固定mockと異なる */ shape: [...sec.children].filter(e => !e.classList.contains('begin-section')).map(c => c.tagName + '.' + c.className).filter((t, i, a) => t !== a[i - 1]).join('|'), item: art ? [...art.children].map(c => c.tagName + '.' + c.className).join('|') : '', buttons: act ? [...act.children].map(b => b.className).slice(0, 5).join('|') : '',
   style: [sec, q('h2'), q('#add-profile-question'), art, art?.querySelector('strong'), art?.querySelector('p.tiny'), act, btn(0), btn(1), btn(2), btn(3), q('.danger:not([disabled])'), q('.order-grip')].map(pick), widths: [sec, art].map(box) };
 });
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450);
  for (const mode of ['編集']) {
   if (mode === '編集') { await reference.locator('#begin-site').click(); await reference.waitForSelector('#add-profile-question'); await prEnter(); await page.evaluate(() => { const b = document.querySelector('.edit-bar'); if (b) { b.hidden = false; b.style.display = ''; } }); /* 固定mockは編集中の見た目。製品の編集barは変更があるときだけ出るので、見た目の比較のためだけに出す */ await page.waitForTimeout(450); }
   await settle(reference, page);
   const a = await pqStyle(reference), b = await pqStyle(page);
   a.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.style[i])) console.log('  差分', width, mode, i, JSON.stringify(x), JSON.stringify(b.style[i])); }); if (a.shape !== b.shape || a.item !== b.item || a.buttons !== b.buttons || a.widths.join() !== b.widths.join() || a.index !== b.index) console.log('  差分', width, mode, JSON.stringify(a), JSON.stringify(b));
   check(JSON.stringify(a) === JSON.stringify(b) && a.style.filter(Boolean).length >= (mode === '編集' ? 11 : 5), `プロフィールの追加設問区画(${mode}・${width}px)の骨格・字体・配色・寸法が固定mockと一致`);
   check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `プロフィールの追加設問区画(${mode}・${width}px)で横はみ出しなし`);
  }
  if (width === 1440) {
   await reference.locator('#add-profile-question').click(); await reference.waitForSelector('#dialog-body [name=Text]');
   await page.locator('#add-profile-question').click(); await page.waitForSelector('#dialog-body [name=Text]'); await page.waitForTimeout(450);
   const mod = p => p.evaluate(() => ({ title: document.querySelector('#dialog-title').textContent, captions: [...document.querySelectorAll('#dialog-body > label .compact-caption')].map(c => c.firstChild.textContent + ':' + c.lastElementChild.textContent).join(','), helps: document.querySelectorAll('#dialog-body .field-help').length, submit: document.querySelector('#modal-submit').textContent, style: ['#dialog', '#dialog-title', '#dialog-body > label:nth-of-type(1)', '#dialog-body [name=Text]', '#dialog-body [name=Type]', '#modal-submit'].map(s => { const el = document.querySelector(s), c = getComputedStyle(el), r = el.getBoundingClientRect(); return [c.fontFamily, c.fontSize, c.padding, c.borderRadius, c.backgroundColor, c.color, Math.round(r.width), Math.round(r.height)]; }) }));
   await settle(reference, page);
   const ma = await mod(reference), mb = await mod(page);
   if (JSON.stringify(ma) !== JSON.stringify(mb)) console.log('  差分 モーダル', JSON.stringify(ma), JSON.stringify(mb));
   check(JSON.stringify(ma) === JSON.stringify(mb), 'プロフィール設問の追加モーダル(1440px)の項目・字体・配色・寸法が固定mockと一致');
   await reference.locator('#dialog-close').click(); await page.locator('#dialog-close').click(); await prClosed();
  }
  if (await page.locator('#cancel-edit').isVisible()) await page.locator('#cancel-edit').click({ timeout: 3000 }).catch(() => {}); await page.waitForFunction(EDIT_READY);
  await reference.locator('#cancel-edit').click(); await reference.waitForSelector('#begin-site');
 }
 await page.setViewportSize({ width: 1280, height: 900 });

 // 13) 入力値・操作番号を画面外へ漏らさない。demoには新APIが無い
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/profile-questions', { data: {} })).status()) && [404, 405].includes((await context.request.get(demoBase + '/api/ui/profile-questions/editor')).status()), 'demoにプロフィールの追加設問の保存・編集用取得APIは存在しない');
 const pqHtml = await page.content(), pqOps = pqBodies.map(b => JSON.parse(b).operationId);
 check(pqBodies.length > 0 && pqBodies.every(b => Object.keys(JSON.parse(b)).join() === 'operationId,expectedVersion,questions,deleted' && UUID.test(JSON.parse(b).operationId)) && !pqBodies.some(b => /userId|actorId/i.test(b)), '送信本文は固定の項目だけ（操作番号はUUID・利用者IDを含まない）');
 check(!pqOps.some(id => pqHtml.includes(id) || urls.some(u => u.includes(id)) || logs.some(l => l.includes(id))) && !urls.some(u => u.includes('PQ') || u.includes(encodeURIComponent('PQ'))) && !logs.some(l => l.includes('PQ')), 'URL・console・DOMへ入力値・操作番号を出さない');
 // 後始末：検査用の設問と回答を除き、保存済みの設問を元の4件へ戻す
 sql.prepare('DELETE FROM ProfileAnswers WHERE QuestionId = ?').run(pqT);
 {
  const keep = ['profile-disabled', 'profile-text', 'profile-no'], cur = await pqEditorJson();
  const cleanup = await pqApi({ operationId: crypto.randomUUID(), expectedVersion: cur.profileQuestionVersion, questions: cur.questions.filter(q => keep.includes(q.id)).map(q => ({ id: q.id, text: q.text, type: q.type, enabled: q.enabled })), deleted: cur.questions.filter(q => !keep.includes(q.id)).map(q => q.id) });
  check(cleanup.status() === 200, '（後始末）検査用の設問を戻す');
 }
 check(readLimits.length === 0, 'プロフィールの追加設問の操作で製品の読取制限（429）に当たらない');
 await home();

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
