'use strict';
// 代理登録UIの第1段（イベント詳細の運営タブ「代理登録」：対象者の検索と現状の表示。PR⑥）の実ブラウザー検査。SEM_FOCUSED_PROXY_UI=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。検索・現状読取は実サーバー・合成DBへ本当に送って確かめ、
// 設問・枠つきの現状や各エラー（401以外の403／404／422／429／500・通信失敗・形式違いの200）は page.route で応答を差し替えて画面の扱いを確かめる。
// 役割（全体管理者／担当管理者／一般）と対象者は合成DBへ node:sqlite だけで直接作る（製品コードにも Fixture にも検査専用の経路を足さない）。登録・削除・回答の更新の操作は本PRに無く、置かれていないことも確かめる。
// 確認できること／できないことは docs/ui/PROXY-UI-SEARCH-CONNECTION.ja.md に記す。実機・実メール・公開環境・人の受入はここでは確認しない。
const crypto = require('node:crypto');
const NAME = '合成代理登録センチネル';
const ME = 'synthetic-user';
const TAB = '[data-ops-tab="proxy"]', PANE = '[data-ops-pane="proxy"]';
const ANSWER_SECRET = '合成の私的回答センチネル<img src=x onerror=window.__pxXss=1>';

async function body({ page, context, base, check, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('代理登録UI（検索・現状表示）: 役割別のタブ・検索（実サーバー）・現状の表示（実サーバー＋差し替え）・各エラー・古い応答の破棄・読取回数・demo（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const all = (q, ...a) => sql.prepare(q).all(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);

 // ---- 記録 ----
 const calls = { search: [], subject: [], other: 0 };
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (/\/proxy\/subjects\/search$/.test(u.pathname)) calls.search.push({ url: r.url(), body: r.postData() || '' });
  else if (/\/proxy\/subject$/.test(u.pathname)) calls.subject.push({ url: r.url(), body: r.postData() || '' });
  else if (/\/proxy\//.test(u.pathname)) calls.other++;
 });
 const logs = []; page.on('console', m => logs.push(m.text()));
 await page.addInitScript(() => { window.__pxXss = 0; });
 const readStamps = []; context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now()); });
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const rbudget = async (n = 10) => { for (;;) { const t = Date.now(); if (readStamps.filter(x => t - x < 61000).length + n <= 150) return; await sleep(1500); } };
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 const reset = () => { calls.search.length = 0; calls.subject.length = 0; calls.other = 0; };
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 応答の差し替え。キューの先頭から1回ずつ消費し、空なら実サーバーへ通す ----
 const answer = (route, a) => route.fulfill({ status: a.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof a.body === 'string' ? a.body : JSON.stringify(a.body ?? { error: 'x' }) });
 const searchPlan = [], subjectPlan = [];
 const handler = plan => async route => {
  const a = plan.shift();
  if (a === 'abort') return route.abort('failed');
  if (typeof a === 'function') return a(route);
  if (a && a !== 'pass') return answer(route, a);
  return route.fallback();
 };
 await page.route('**/api/ui/events/*/proxy/subjects/search', handler(searchPlan));
 await page.route(u => /\/proxy\/subject$/.test(u.pathname), handler(subjectPlan));

 // ---- 合成データ ----
 const mkEvent = async title => {
  run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const song = (key, t) => ({ key, kind: 'Song', title: t, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo']] });
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [song('k0', 'A')], deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  return E;
 };
 const me = get('SELECT * FROM AspNetUsers WHERE Id = ?', ME);
 const addUser = (id, name, over = {}) => { const email = id + '@example.invalid', row = { ...me, Id: id, UserName: email, NormalizedUserName: email.toUpperCase(), Email: email, NormalizedEmail: email.toUpperCase(), DisplayName: name, IsAdmin: 0, Enabled: 1, EmailConfirmed: 1, SecurityStamp: crypto.randomUUID(), ConcurrencyStamp: crypto.randomUUID(), ...over }; const keys = Object.keys(row); sql.prepare('INSERT INTO AspNetUsers (' + keys.map(k => '"' + k + '"').join(',') + ') VALUES (' + keys.map(() => '?').join(',') + ')').run(...Object.values(row)); return email; };
 const asGlobal = () => { run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };
 const asEventAdmin = E => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)', E, ME, '2031-01-01T00:00:00.000Z'); };
 const asGeneral = () => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };

 // ---- 画面操作 ----
 const open = async E => { await rbudget(); if (page.url().endsWith('#/events/' + E)) await page.reload(); else await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(300); };
 const openTab = async () => { await page.locator(TAB).click(); await page.waitForSelector(PANE + ':not([hidden])'); };
 const text = sel => page.locator(sel).first().evaluate(e => e.textContent.replace(/\s+/g, ' ').trim());
 const paneText = () => page.locator(PANE).evaluate(e => e.innerText.replace(/\s+/g, ' ').trim());
 const search = async q => { await page.locator('#proxy-query').fill(q); await page.locator('#proxy-search').click(); };
 const settled = () => page.waitForFunction(() => { const b = document.querySelector('#proxy-search'); return b && b.textContent === '検索' && !document.querySelector('#proxy-subject-status'); });
 const candNames = () => page.locator('#proxy-candidates button').evaluateAll(bs => bs.map(b => b.textContent));
 const pick = async id => { await page.locator('[data-proxy-user="' + id + '"]').click(); };

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const E = await mkEvent(NAME);
 const emailPerf = addUser('px-aaaa', '代理テスト山田');
 addUser('px-bbbb', '代理テスト佐藤');
 addUser('px-cccc', '代理テスト鈴木');
 addUser('px-off', '代理テスト停止中', { Enabled: 0 });
 addUser('px-unc', '代理テスト未確認', { EmailConfirmed: 0 });
 run('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)', E, 'px-bbbb', '2031-01-01T00:00:00.000Z', 'px-bbbb');
 const ownName = me.DisplayName;
 lap('準備');

 // ---- 1 一般の利用者：タブを出さず、代理登録のAPIも呼ばない ----
 asGeneral(); reset();
 await open(E); await page.waitForTimeout(800);
 check(await page.locator(TAB + ',' + PANE + ',#proxy-query').count() === 0 && calls.search.length === 0 && calls.subject.length === 0, '一般の利用者には代理登録のタブ・パネルを作らず、検索・現状読取のAPIも呼ばない');
 const direct = await apiPost('/api/ui/events/' + E + '/proxy/subjects/search', { query: '代理テスト' });
 check(direct.status() === 404, '一般の利用者が直接APIを呼んでも404（権限がAPI側で守られている）');
 lap('一般');

 // ---- 2 担当管理者：タブ（末尾・mock規約）・開くだけでは何も読まない ----
 asEventAdmin(E); reset();
 await open(E);
 const meta = await page.evaluate(() => { const t = document.querySelector('[data-ops-tab="proxy"]'), p = document.querySelector('[data-ops-pane="proxy"]'); return { text: t.textContent, role: t.getAttribute('role'), sel: t.getAttribute('aria-selected'), ctl: document.getElementById(t.getAttribute('aria-controls')) === p, label: p.getAttribute('aria-labelledby') === t.id, hidden: p.hidden && p.getAttribute('aria-hidden') === 'true', role2: p.getAttribute('role'), cls: p.className, tag: t.tagName + p.tagName, last: t.parentElement.lastElementChild === t, nav: t.parentElement.className }; });
 check(meta.text === '代理登録' && meta.role === 'tab' && meta.sel === 'false' && meta.ctl && meta.label && meta.hidden && meta.role2 === 'tabpanel' && meta.cls === 'panel operations-pane' && meta.tag === 'BUTTONSECTION' && meta.last && /event-tabs/.test(meta.nav), '担当管理者にだけ「代理登録」タブが出る。タブ列の末尾で、mock の運営タブ規約（button[role=tab][data-ops-tab]／section.panel.operations-pane[data-ops-pane]）のまま');
 check(calls.search.length === 0 && calls.subject.length === 0, '詳細を開いても検索・現状読取は呼ばない');
 await openTab();
 let pane = await paneText();
 check(calls.search.length === 0 && calls.subject.length === 0 && /設問への回答の更新ができます/.test(pane) && /閲覧が監査に記録されます/.test(pane) && /メールアドレスは表示しません/.test(pane), 'タブを開いても読まない。読み取り専用であること・閲覧が監査に記録されること・メールを表示しないことを示す');
 check(await page.locator(PANE + ' button').evaluateAll(bs => JSON.stringify(bs.map(b => b.textContent)) === JSON.stringify(['検索'])), 'この段階の操作は「検索」だけ（登録・削除・回答の更新の操作を置かない）');
 await page.locator('[data-event-tab="main"]').click(); await page.locator(TAB).click(); await page.waitForTimeout(200);
 check(calls.search.length === 0 && calls.subject.length === 0, 'タブの切替・再選択でも読まない');
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForSelector('.stats, #new-event, table'); await page.evaluate(e => { location.hash = '#/events/' + e; }, E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(300);
 check(await page.locator(TAB).count() === 1 && calls.search.length === 0 && calls.subject.length === 0, 'イベント詳細を開き直しても検索・現状読取を増やさない（イベント系の読取の窓を使わない）');
 // キーボード（矢印・Home・End）で代理登録タブへ届く
 await page.locator('[data-event-tab="main"]').focus(); await page.keyboard.press('End');
 check(await page.evaluate(() => document.activeElement?.dataset?.opsTab === 'proxy') && await page.locator(TAB).getAttribute('aria-selected') === 'true', 'End キーでタブ列の末尾（代理登録）が選ばれる');
 await page.keyboard.press('Home'); check(await page.evaluate(() => document.activeElement?.dataset?.eventTab === 'main'), 'Home キーで先頭へ戻り、選択は常に1つ');
 check(await page.locator('[role=tab][aria-selected=true]').count() === 1, '選択中のタブは1つだけ');
 lap('担当管理者');

 // ---- 3 検索（実サーバー・合成DB） ----
 await openTab(); reset();
 await search('山'); await page.waitForTimeout(300);
 check(calls.search.length === 0 && /検索語は2〜50文字/.test(await text('#proxy-search-status')) && await page.locator('#proxy-search-status').getAttribute('role') === 'alert', '2文字未満は送信せず、理由を表示する');
 await search('   '); await page.waitForTimeout(200);
 check(calls.search.length === 0, '空白だけは送信しない');
 await search('代理テスト'); await settled();
 const names = await candNames();
 check(calls.search.length === 1 && JSON.parse(calls.search[0].body).query === '代理テスト' && !/\?/.test(calls.search[0].url), '検索語はPOST本文だけで送る（URLにクエリなし）');
 check(JSON.stringify(names) === JSON.stringify(['代理テスト佐藤（観覧のみ）', '代理テスト山田（未参加）', '代理テスト鈴木（未参加）']), '候補は有効・メール確認済みの参加者だけ（停止中・未確認・自分自身を含まない）。当該イベントでの参加状態を添える（実サーバー）');
 pane = await paneText();
 check(!pane.includes('@') && !pane.includes('example.invalid') && !pane.includes('px-aaaa'), '候補にメールもユーザーIDも出さない');
 check(/3件見つかりました/.test(await text('#proxy-search-status')), '件数を示す');
 await search(emailPerf); await settled();
 check(JSON.stringify(await candNames()) === JSON.stringify(['代理テスト山田（未参加）']) && !(await paneText()).includes('example.invalid'), 'メールアドレスの完全一致でも探せる。結果にメールは出さない');
 await search('該当なしセンチネル'); await settled();
 check((await candNames()).length === 0 && /該当する参加者はいません/.test(await text('#proxy-search-status')) && await page.locator('#proxy-search-status').getAttribute('role') === 'status', '0件は「いません」と示す（失敗とは別）');
 await search(ownName.length >= 2 ? ownName : '合成'); await settled();
 check(!(await candNames()).some(n => n.startsWith(ownName)), '操作者本人は候補に出ない');
 lap('検索');

 // ---- 4 現状の表示（実サーバー：未参加・観覧のみ） ----
 await search('代理テスト'); await settled(); reset();
 await pick('px-aaaa'); await page.waitForSelector('#proxy-subject-name');
 check(calls.subject.length === 1 && JSON.parse(calls.subject[0].body).userId === 'px-aaaa' && !calls.subject[0].url.includes('px-aaaa'), '候補を選ぶと現状を1回読む。対象者IDはPOST本文だけ（URLに出さない）');
 check(await text('#proxy-subject-name') === '代理テスト山田 さんの現在の状況' && /参加状態：未参加/.test(await text('#proxy-subject-self')) && await page.locator('#proxy-slots-empty').count() === 1 && await page.locator('#proxy-questions-empty').count() === 1, '未参加の対象者：登録なし・設問なしを実サーバーの応答どおりに表示する');
 check(await page.locator('[data-proxy-user="px-aaaa"]').getAttribute('aria-pressed') === 'true', '選択中の候補を示す');
 await pick('px-bbbb'); await page.waitForFunction(() => document.querySelector('#proxy-subject-name')?.textContent.includes('佐藤'));
 check(/参加状態：観覧のみ/.test(await text('#proxy-subject-self')) && calls.subject.length === 2, '観覧のみの対象者を実サーバーの応答で表示する');
 const audits = all("SELECT Id FROM Audits WHERE Action = 'ProxySubjectViewed'");
 check(audits.length === 2, 'サーバーが閲覧を監査へ記録している（対象者ごとに1行）');
 await page.locator('#proxy-subject-reload').click(); await page.waitForTimeout(500);
 check(calls.subject.length === 3 && all("SELECT Id FROM Audits WHERE Action = 'ProxySubjectViewed'").length === 2, '「最新を取得」は読み直す（10分以内の同じ対象者の監査は増やさない＝サーバー側の規則）');
 lap('現状（実）');

 // ---- 5 現状の表示（差し替え：枠・設問・私的回答） ----
 const songId = (await apiGet('/api/ui/events/' + E)).timetable.rows.find(r => r.kind === 'Song').songId;
 const rich = { userId: 'px-aaaa', displayName: '代理テスト山田', selfState: 'performer', phaseId: 'p', ownPhaseSongs: 1, maxPicks: 2, slots: [{ slotId: 's1', songId, partName: 'Vo' }], questions: [{ id: 'q1', text: '経験年数', type: 'Text', required: true, value: ANSWER_SECRET, updatedAt: '2031-01-01T00:00:00.0000000Z' }, { id: 'q2', text: '参加希望', type: 'YesNo', required: false, value: '', updatedAt: '' }, { id: 'q3', text: '懇親会', type: 'YesNo', required: false, value: 'YES', updatedAt: '2031-01-01T00:00:00.0000000Z' }] };
 subjectPlan.push({ status: 200, body: rich });
 await pick('px-aaaa'); await page.waitForSelector('#proxy-slots');
 pane = await text('#proxy-subject');
 check(/参加状態：演奏参加/.test(pane) && /1曲（選べる曲数の上限：2曲）/.test(pane) && /A \/ Vo/.test(pane), '登録パート（曲名／パート名）と曲数・上限を表示する');
 check(pane.includes(ANSWER_SECRET) && await page.evaluate(() => window.__pxXss === 0 && !document.querySelector('#proxy-subject img')), '回答は plain text で挿入する（HTMLとして解釈しない）');
 const ans = await page.locator('#proxy-questions li').evaluateAll(ls => ls.map(l => l.textContent.replace(/\s+/g, ' ').trim()));
 check(/経験年数（必須）.*センチネル/.test(ans[0]) && /参加希望（任意） ?未回答/.test(ans[1]) && /懇親会（任意） ?YES/.test(ans[2]), '設問・必須／任意・回答（未回答は「未回答」）を表示する');
 check(await page.evaluate(s => !JSON.stringify({ ...localStorage, ...sessionStorage }).includes(s), '合成の私的回答センチネル'), '回答を端末ストレージへ保存しない');
 check(await page.locator(PANE + ' button').evaluateAll(bs => bs.every(b => ['検索', '最新を取得', '＋ パートを代理登録', '削除', '回答を変更'].includes(b.textContent) || b.dataset.proxyUser)), '操作は検索・最新取得・代理登録・削除・回答を変更だけ（登録・削除は proxy-ui-register-browser.cjs、回答の更新は proxy-ui-answers-browser.cjs で確認）');
 lap('現状（差し替え）');

 // ---- 6 エラー：成功・「なし」に見せない ----
 const failSearch = async (a, re, label) => { reset(); searchPlan.push(a); await search('代理テスト'); await page.waitForFunction(() => document.querySelector('#proxy-search')?.textContent === '検索'); const t = await text('#proxy-search-status'); check(re.test(t) && (await candNames()).length === 0 && !/見つかりました|いません/.test(t) && await page.locator('#proxy-search-status').getAttribute('role') === 'alert', label + '：' + t.slice(0, 30)); };
 await failSearch({ status: 429, body: { error: 'x' } }, /時間をおいて/, '検索429は待つよう示し、候補を空にする'); forget(/proxy/);
 await failSearch({ status: 500, body: { error: 'x' } }, /検索できませんでした。該当する参加者がいないとは限りません/, '検索500は失敗として示す（「いません」にしない）');
 await failSearch('abort', /検索できませんでした/, '検索の通信失敗は失敗として示す');
 await failSearch({ status: 200, body: { candidates: [{ userId: 'x', displayName: 'y', participation: 'bogus' }] } }, /サーバーの応答を確認できませんでした/, '検索の形式違いの200（未知の参加状態）は失敗として示す');
 await failSearch({ status: 200, body: { candidates: [], extra: 1 } }, /サーバーの応答を確認できませんでした/, '検索の形式違いの200（余分な項目）は失敗として示す');
 await failSearch({ status: 200, body: '{' }, /サーバーの応答を確認できませんでした/, '検索の壊れたJSONの200は失敗として示す');
 await failSearch({ status: 403, body: { error: 'x' } }, /権限を確認できませんでした/, '検索403は権限の問題として示す');
 await failSearch({ status: 400, body: { error: 'x', code: 'query' } }, /検索語は2〜50文字/, '検索400は検索語の誤りとして示す');
 await search('代理テスト'); await settled();
 check((await candNames()).length === 3, '失敗の後の再検索は正常に動く');
 const failSubject = async (a, re, label) => { subjectPlan.push(a); await pick('px-cccc'); await page.waitForFunction(() => document.querySelector('#proxy-subject-error,#proxy-subject-name,#proxy-subject-empty.error')); const t = await text('#proxy-subject'); check(re.test(t) && await page.locator('#proxy-subject-name').count() === 0 && !/登録しているパートはありません|未回答/.test(t), label); };
 await failSubject({ status: 429, body: { error: 'x' } }, /時間をおいて/, '現状読取429は待つよう示し、現状を出さない'); forget(/proxy/);
 await failSubject({ status: 500, body: { error: 'x' } }, /登録・回答がないとは限りません/, '現状読取500は失敗として示す（登録なし・未回答にしない）');
 await failSubject('abort', /読み込めませんでした/, '現状読取の通信失敗は失敗として示す');
 await failSubject({ status: 422, body: { error: 'x' } }, /判定できませんでした/, '現状読取422（保存データを判定できない）は判定できないと示す');
 await failSubject({ status: 200, body: { ...rich, userId: 'px-cccc', extra: 1 } }, /サーバーの応答を確認できませんでした/, '現状読取の形式違いの200（余分な項目）は失敗として示す');
 await failSubject({ status: 200, body: { ...rich, userId: 'px-other' } }, /サーバーの応答を確認できませんでした/, '現状読取の別の対象者の応答は採用しない');
 await failSubject({ status: 200, body: { ...rich, userId: 'px-cccc', questions: [{ ...rich.questions[1], value: 'MAYBE' }] } }, /サーバーの応答を確認できませんでした/, '現状読取のYES／NO以外の値は採用しない');
 await failSubject({ status: 400, body: { error: 'x', code: 'subjectId' } }, /選び直してください/, '現状読取400（対象者が不適格）は選び直しを促す');
 check(await page.locator('[data-proxy-user][aria-pressed="true"]').count() === 0, '不適格の400では選択を外す');
 await search('代理テスト'); await settled(); await pick('px-cccc'); await page.waitForSelector('#proxy-subject-name');
 check(await text('#proxy-subject-name') === '代理テスト鈴木 さんの現在の状況', '失敗の後の再選択は正常に動く（実サーバー）');
 lap('エラー');

 // ---- 7 遅延した古い応答を新しい対象者へ適用しない ----
 let release;
 const gate = new Promise(r => { release = r; });
 subjectPlan.push(async route => { await gate; await answer(route, { status: 200, body: { ...rich, userId: 'px-aaaa' } }); });
 await pick('px-aaaa'); await page.waitForSelector('#proxy-subject-status');
 await pick('px-cccc'); await page.waitForFunction(() => document.querySelector('#proxy-subject-name')?.textContent.includes('鈴木'));
 release(); await page.waitForTimeout(600);
 check(await text('#proxy-subject-name') === '代理テスト鈴木 さんの現在の状況' && !(await text('#proxy-subject')).includes(ANSWER_SECRET), '遅延した古い応答（先に選んだ対象者）は、後から選んだ対象者の表示へ適用しない');
 let release2; const gate2 = new Promise(r => { release2 = r; });
 searchPlan.push(async route => { await gate2; await answer(route, { status: 200, body: { candidates: [{ userId: 'px-aaaa', displayName: '古い検索結果センチネル', participation: 'none' }] } }); });
 await page.locator('#proxy-query').fill('代理テスト'); await page.locator('#proxy-search').click(); await page.waitForSelector('#proxy-search:disabled');
 check(await page.locator('#proxy-search').isDisabled(), '検索中は検索ボタンを無効にする（二重送信しない）');
 release2(); await settled();
 check((await candNames()).join('|') === '古い検索結果センチネル（未参加）', '検索の応答を表示する');
 lap('古い応答');

 // ---- 8 編集mode中は使えない・権限を失ったらタブを閉じる ----
 await search('代理テスト'); await settled();
 await page.locator('[data-event-tab="main"]').click();
 await page.locator('#edit-event').click(); await page.waitForSelector('#cancel-edit');
 check(await page.locator(TAB).isDisabled() && (await page.locator(TAB).getAttribute('title')) === '編集中は使用できません', '編集mode中は代理登録タブを無効にして理由を示す');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
 check(await page.locator(TAB).isEnabled(), '編集modeを終えると使える');
 await openTab(); reset();
 searchPlan.push({ status: 404, body: { error: 'x' } });
 await search('代理テスト'); await page.waitForFunction(() => !document.querySelector('[data-ops-tab="proxy"]'));
 check(await page.locator(TAB + ',' + PANE).count() === 0 && await page.locator('[data-event-tab="main"][aria-selected="true"]').count() === 1, '検索が404（イベントなし・権限なし）ならタブを閉じてイベントの画面へ戻す');
 lap('編集・権限');

 // ---- 9 全体管理者・読取の窓 ----
 asGlobal(); reset();
 await open(E);
 check(await page.locator(TAB).count() === 1, '全体管理者にもタブが出る（担当でないイベントでも使える）');
 await openTab(); await search('代理テスト鈴木'); await settled(); await pick('px-cccc'); await page.waitForSelector('#proxy-subject-name');
 check(calls.search.length === 1 && calls.subject.length === 1, '全体管理者でも、読むのは検索1回・現状1回だけ');
 forget(/proxy/);
 check(readLimits.filter(p => !/proxy/.test(p)).length === 0, 'この検査の間、イベント系の読取に429は起きていない（専用の窓を使い、共有の読取の窓を使い切らない）');
 lap('全体管理者');

 // ---- 10 見た目：幅・明暗 ----
 for (const w of [320, 390, 768, 1440]) {
  await page.setViewportSize({ width: w, height: 900 });
  for (const mode of ['light', 'dark']) {
   await page.emulateMedia({ colorScheme: mode }); await page.waitForTimeout(100);
   const m = await page.evaluate(() => { const p = document.querySelector('[data-ops-pane="proxy"]'), r = p.getBoundingClientRect(); const bad = [...p.querySelectorAll('*')].filter(e => e.getBoundingClientRect().right > innerWidth + 1).length; return { overflow: document.documentElement.scrollWidth > innerWidth + 1, bad, vis: r.width > 0 }; });
   check(!m.overflow && m.bad === 0 && m.vis, '幅' + w + '・' + mode + '：横スクロールなし・はみ出す要素なし');
  }
 }
 await page.setViewportSize({ width: 1280, height: 800 });
 lap('見た目');

 // ---- 11 demo：タブもAPIも無い ----
 await page.goto(demoBase + '/#/events/managed'); await page.waitForSelector('.event-tabs, .hero', { timeout: 15000 }).catch(() => {});
 check(await page.locator(TAB + ',' + PANE).count() === 0, 'demo（固定mockの別ホスト）には代理登録のタブがない');
 check(errors.length === 0, 'ページ例外なし');
 check(!logs.some(l => /px-aaaa|px-bbbb|px-cccc|example\.invalid/.test(l)), 'コンソールに対象者のIDやメールを出さない');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(代理登録UI) タブ=' + await page.locator(TAB).count().catch(() => '?') + ' / 検索状態=' + await pick('#proxy-search-status') + ' / 現状=' + await pick('#proxy-subject'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
