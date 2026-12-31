'use strict';
const waitUntil = require('./wait-helper.cjs');
// 管理者による登録の解除UI（WP16 PR④）の実ブラウザー検査。SEM_FOCUSED_EVENT_RELEASE=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST /api/ui/events/{id}/releases）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（イベント・曲・利用者の用意、別人による先取り・先の解除）は、合成DBへ node:sqlite と製品の公開APIだけで行う（製品コードに検査専用の経路を足さない）。
// 確認できること／できないことは docs/ui/EVENT-RELEASE-CONNECTION.ja.md の「UI接続（WP16 PR④）」に記す。
const NAME = '合成解除センチネル';
const ME = 'synthetic-user';
const REL = /\/api\/ui\/events\/[^/]+\/releases$/;
const REASON1 = '合成理由甲：登録者の希望により解除';
const REASON2 = '合成理由乙：重複申込みの整理';

async function run(args) {
 try { await body(args); } catch (e) {
  // 再実行で消える不安定さの形が分かるよう、失敗時の画面の状態（固定語だけ。利用者名・メールは含まれない合成データ）を出す。
  const { page } = args; const pick = async (sel, attr) => (await page.locator(sel).first().evaluate((el, a) => a ? el.getAttribute(a) : el.textContent, attr).catch(() => '(なし)')).toString().slice(0, 300);
  console.log('診断(登録の解除UI) 状態=' + await pick('#edit-status') + ' / 未保存=' + await pick('#dirty-label') + ' / 保存ボタン=' + await pick('#commit-edit') + ' / 解除欄=' + await pick('#release-panel') + ' / 通知=' + await pick('#release-note') + ' / モーダル開=' + await page.locator('#dialog').evaluate(d => d.open).catch(() => '?') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  throw e;
 }
}
async function body({ page, context, base, check, database, errors, readLimits }) {
 console.log('登録の解除UI: 演奏枠の解除・観覧申込みの削除（理由つき下書き→保存の連鎖。実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const report = check; check = (value, label) => { if (process.env.SEM_EVENT_RELEASE_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };

 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（書込み・解除の送信本文と応答・時刻・画面のログ） ----
 const writes = [], bodies = [], answers = [], stamps = [], ipStamps = [], logs = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { writes.push(r.method() + ' ' + u.pathname); if (u.pathname.startsWith('/api/ui/')) ipStamps.push(Date.now()); }
  if (r.method() === 'POST' && REL.test(u.pathname)) { bodies.push(r.postData()); stamps.push(Date.now()); }
 });
 context.on('response', async r => { const u = new URL(r.url()); if (u.origin === base && r.request().method() === 'POST' && REL.test(u.pathname)) { try { answers.push(await r.text()); } catch { answers.push(''); } } });
 page.on('console', m => logs.push(m.text()));
 const seqOf = from => writes.slice(from).filter(w => /^POST \/api\/ui\/events\//.test(w)).map(w => w.split('/').pop());
 const lastBody = () => JSON.parse(bodies[bodies.length - 1]);
 const dropped = () => { stamps.pop(); ipStamps.pop(); }; // 注入した応答・中断した要求はサーバーへ届かないので流量に数えない
 // 解除（利用者別30/分）・管理系（IP別60/分・作成10/分）の流量に触れないよう、直近61秒の送信が上限に近いときだけ待つ。
 const budget = async (n = 1) => { for (;;) { const now = Date.now(), a = stamps.filter(t => now - t < 61000), ip = ipStamps.filter(t => now - t < 61000); if (a.length + n <= 20 && ip.length + n <= 45) return; await sleep(1500); } };
 const mkStamps = [];
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, body) => { ipStamps.push(Date.now()); return context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body }); };
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 合成データの用意 ----
 const asAdmin = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 const asNormal = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 const me = get('SELECT * FROM AspNetUsers WHERE Id = ?', ME);
 const names = {};
 const addUser = (id, name) => { names[id] = name; const email = id + '@example.invalid', row = { ...me, Id: id, UserName: email, NormalizedUserName: email.toUpperCase(), Email: email, NormalizedEmail: email.toUpperCase(), DisplayName: name, IsAdmin: 0, Enabled: 1, EmailConfirmed: 1, SecurityStamp: crypto.randomUUID(), ConcurrencyStamp: crypto.randomUUID() }; const keys = Object.keys(row); sql.prepare('INSERT INTO AspNetUsers (' + keys.map(k => '"' + k + '"').join(',') + ') VALUES (' + keys.map(() => '?').join(',') + ')').run(...Object.values(row)); };
 for (const [id, name] of [['rel-u1', NAME + '登録者甲'], ['rel-u2', NAME + '登録者乙'], ['rel-u3', NAME + '登録者丙'], ['rel-w1', NAME + '観覧者甲'], ['rel-w2', NAME + '観覧者乙'], ['rel-adm', NAME + '担当管理者']]) addUser(id, name);
 const phaseSet = async (E, maxPicks) => {
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status() + ' ' + await r.text());
 };
 const mkEvent = async (title, { songs = ['A', 'B', 'C'], parts = ['Vo', 'Gt'] } = {}) => {
  for (;;) { const now = Date.now(); if (mkStamps.filter(t => now - t < 61000).length + 7 <= 40) break; await sleep(1500); }
  mkStamps.push(...Array(7).fill(Date.now()));
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: parts.map(n => ({ name: n, category: n === 'Vo' ? 'Sing' : 'Play' })) });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: songs.map((s, i) => ({ key: 'k' + i, kind: 'Song', title: s, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: parts.map(n => D[n]) })), deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status() + ' ' + await t.text());
  await phaseSet(E, 3);
  return E;
 };
 const slotMap = async E => { const d = await apiGet('/api/ui/events/' + E), m = {}; for (const s of d.slots) { const row = d.timetable.rows.find(r => r.songId === s.songId), def = d.definitions.find(x => x.id === s.definitionId); m[row.title + '/' + def.name] = s.id; } return { m, d }; };
 const assignTo = async (E, id, user) => sql.prepare('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = ?').run(user, user === null ? null : (await apiGet('/api/ui/events/' + E)).phaseId, id);
 const addSpectator = (E, user) => sql.prepare('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)').run(E, user, '2031-01-01T00:00:00.000Z', user);
 const owner = id => get('SELECT AssignedUserId AS u FROM SongParts WHERE Id = ?', id).u;
 const spec = E => rows('SELECT UserId FROM EventSpectators WHERE EventId = ? ORDER BY UserId', E).map(x => x.UserId);
 const ops = E => rows('SELECT Id, Kind, SubjectId, Reason, ActorId FROM RegistrationOperations WHERE EventId = ? AND Kind IN (\'Release\',\'RemoveSpectator\') ORDER BY Id', E);
 const guard = E => JSON.stringify([rows('SELECT Id, AssignedUserId, PhaseId, RowVersion FROM SongParts WHERE EventId = ? ORDER BY Id', E), spec(E), get('SELECT COUNT(*) AS c FROM RegistrationOperations WHERE EventId = ?', E).c, get('SELECT COUNT(*) AS c FROM Audits').c]);
 const setAdmins = (E, ids) => { sql.prepare('DELETE FROM EventAdmins WHERE EventId = ?').run(E); for (const u of ids) sql.prepare('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)').run(E, u, '2031-01-01T00:00:00.000Z'); };
 const mkSet = async (title, { admins = [ME] } = {}) => { // 3曲×2パートの合成イベント。Vo/Gt の A,B に登録者、観覧者2人。
  const E = await mkEvent(title), s = await slotMap(E);
  await assignTo(E, s.m['A/Vo'], 'rel-u1'); await assignTo(E, s.m['A/Gt'], 'rel-u2'); await assignTo(E, s.m['B/Vo'], 'rel-u1'); await assignTo(E, s.m['B/Gt'], 'rel-u3');
  addSpectator(E, 'rel-w1'); addSpectator(E, 'rel-w2'); setAdmins(E, admins); asNormal();
  return { E, m: s.m };
 };

 // ---- 画面操作 ----
 const enter = async (E, title) => { await page.goto(base + '/#/events/' + E); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title); await page.locator('#edit-event').click(); await page.waitForSelector('#release-panel'); await page.waitForSelector('#timetable-section .cell'); };
 const cell = id => page.locator('[data-slot="' + id + '"]');
 const released = id => page.locator('.cell.occupied.release[data-slot="' + id + '"]');
 const dialogOpen = () => page.locator('#dialog').evaluate(d => d.open);
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open);
 const modalError = () => page.locator('#modal-error').textContent();
 const reasonIs = async (text, button) => { await page.locator(button).click(); await page.waitForSelector('#dialog-body [name=reason]'); await page.locator('#dialog-body [name=reason]').fill(text); await page.locator('#modal-submit').click(); await closed(); };
 const dirtyText = () => page.locator('#dirty-label').textContent();
 const statusText = () => page.locator('#edit-status').textContent();
 const draftItems = () => page.locator('#release-draft li').allTextContents();
 const waitStatus = (...parts) => page.waitForFunction(p => { const t = document.querySelector('#edit-status')?.textContent || ''; return p.every(x => t.includes(x)); }, parts);
 // 保存ボタンを押し、要求が出て、保存中の表示が終わるまで待つ（結果不明の再送・形式違いの応答の検査用）。
 const attempt = async () => { const n = bodies.length; await page.locator('#commit-edit').click(); await waitUntil(() => bodies.length !== n, '保存の要求', 20000, 30); await page.waitForFunction(() => !document.querySelector('#dirty-label').textContent.includes('保存しています')); };

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 asNormal();

 // ================= 1. 担当管理者：選択・理由モーダル・下書き・取り消し・キャンセル（通信なし） =================
 const T1 = NAME + '１';
 const s1 = await mkSet(T1, { admins: [ME, 'rel-adm'] });
 await enter(s1.E, T1);
 const w1 = writes.length, g1 = guard(s1.E);
 check(await page.locator('.cell.occupied[data-slot]').count() === 4 && await page.locator('.cell.occupied[data-person]').count() === 0, '編集モード＋管理権限：登録済みの枠は選択用（data-slot）で、プロフィール表示用（data-person）ではない');
 check(await cell(s1.m['A/Vo']).getAttribute('aria-pressed') === 'false' && (await cell(s1.m['A/Vo']).getAttribute('aria-label')) === 'A / Vo' && !(await cell(s1.m['A/Vo']).getAttribute('aria-label')).includes(NAME), '枠は押下状態を持ち、名前は読み上げ名（曲 / パート）に含めない');
 check(await page.locator('#release-hint').count() === 1 && await page.locator('#unassign').count() === 0, '何も選んでいなければ「登録解除」ボタンは出さない');
 check(await page.locator('section.panel.spectator-management h2').textContent() === '観覧のみの申込み' && await page.locator('[data-remove-spectator]').count() === 2 && (await page.locator('section.spectator-management').textContent()).includes(NAME + '観覧者甲') && (await page.locator('section.spectator-management').textContent()).includes('最後の保存で確定します'), '観覧区画：観覧者ごとに「申込みを削除」（名前は名簿から。メールなし）');
 check(!(await page.locator('#app').innerHTML()).includes('@') && !(await page.locator('#app').innerHTML()).includes('example.invalid'), '画面にメールの文字列を出さない');
 await cell(s1.m['A/Vo']).click();
 check(await released(s1.m['A/Vo']).count() === 1 && await cell(s1.m['A/Vo']).getAttribute('aria-pressed') === 'true' && (await page.locator('#unassign').textContent()) === '選択した 1 枠を登録解除', '登録済みの枠を押すと .release になり「選択した 1 枠を登録解除」');
 await cell(s1.m['A/Gt']).click();
 check((await page.locator('#unassign').textContent()) === '選択した 2 枠を登録解除', '2枠目を選ぶと件数が増える');
 await cell(s1.m['A/Gt']).click();
 check((await page.locator('#unassign').textContent()) === '選択した 1 枠を登録解除' && await released(s1.m['A/Gt']).count() === 0, 'もう一度押すと選択を外せる');
 await cell(s1.m['A/Gt']).click();
 await page.locator('#unassign').click(); await page.waitForSelector('#dialog-body [name=reason]');
 check(await dialogOpen() && await page.locator('#dialog-title').textContent() === '選択枠を登録解除' && (await page.locator('#dialog-body').textContent()).includes('登録済みユーザーへの変更理由を入力してください。') && (await page.locator('#dialog-body label').textContent()).includes('理由（必須）') && await page.locator('#modal-submit').textContent() === '下書きに反映', '理由モーダル（mockの文言）を開く');
 await page.locator('#modal-submit').click();
 check(await dialogOpen() && await modalError() === '理由を入力してください。', '理由が空なら「理由を入力してください。」で閉じない');
 await page.locator('#dialog-body [name=reason]').fill(' \n\t '); await page.locator('#modal-submit').click();
 check(await dialogOpen() && await modalError() === '理由を入力してください。', '空白だけの理由も受け付けない');
 await page.locator('#dialog-body [name=reason]').fill('あ'.repeat(501)); await page.locator('#modal-submit').click();
 check(await dialogOpen() && (await modalError()).includes('500文字以内') && !(await modalError()).includes('あああ'), '501文字は固定文言で拒否（入力値をエコーしない）');
 await page.locator('#dialog-body [name=reason]').fill('理由\u0001'); await page.locator('#modal-submit').click();
 check(await dialogOpen() && (await modalError()).includes('使えない文字'), '制御文字は拒否');
 await page.locator('#dialog-body [name=reason]').fill('あ'.repeat(500)); await page.locator('#modal-submit').click(); await closed();
 check(await released(s1.m['A/Vo']).count() === 1 && await cell(s1.m['A/Vo']).isDisabled() && await cell(s1.m['A/Vo']).getAttribute('data-drafted') === 'true' && await page.locator('#unassign').count() === 0, '500文字ちょうどは受け付け、枠は下書き済み（押せない・選択ボタンは消える）');
 // 取り消して、普通の理由でやり直す
 check((await draftItems()).length === 1 && (await draftItems())[0].includes('A / Vo') && (await draftItems())[0].includes('A / Gt') && (await dirtyText()).includes('登録の解除に未保存の変更があります') && await page.locator('#commit-edit').isEnabled(), '下書きに「登録の解除」が入り、保存ボタンが有効になる');
 await page.locator('[data-release-undo="0"]').click();
 check(await page.locator('#release-draft').count() === 0 && await released(s1.m['A/Vo']).count() === 0 && (await dirtyText()).includes('変更はありません') && await page.locator('#commit-edit').isDisabled(), '「取り消す」で下書きと枠の表示が戻る');
 await cell(s1.m['A/Vo']).click(); await cell(s1.m['A/Gt']).click(); await reasonIs(REASON1, '#unassign');
 await reasonIs(REASON2, '[data-remove-spectator="rel-w1"]');
 check(!(await dialogOpen()) && (await draftItems()).length === 2 && (await draftItems())[1].includes('観覧のみの申込みの削除 1件') && (await page.locator('#release-draft').textContent()).includes(REASON1) && (await page.locator('#release-draft').textContent()).includes(REASON2), '観覧申込みの削除も同じ理由モーダルで下書きへ（まとまりごとに理由を保持）');
 check(await page.locator('[data-spectator-drafted="rel-w1"]').count() === 1 && await page.locator('[data-remove-spectator="rel-w1"]').count() === 0 && await page.locator('[data-remove-spectator="rel-w2"]').count() === 1, '観覧区画は削除予定を示す');
 check(seqOf(w1).length === 0 && guard(s1.E) === g1, '下書きの間は通信もDB変更もない');
 // キャンセルで下書きを破棄
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
 check(seqOf(w1).length === 0 && guard(s1.E) === g1 && await page.locator('#release-panel').count() === 0 && await page.locator('.spectator-management').count() === 0 && await page.locator('.cell.occupied[data-person]').count() === 4, 'キャンセルは下書きを捨て、通信しない（閲覧表示はプロフィール表示用に戻る）');
 await page.locator('#edit-event').click(); await page.waitForSelector('#release-panel');
 check(await page.locator('#release-draft').count() === 0 && await page.locator('[data-remove-spectator]').count() === 2, '編集モードを開き直しても下書きは残らない');

 // ================= 2. 保存の連鎖：概要→設問→登録の解除→担当管理者（別々の要求）・DB・監査・応答 =================
 await page.locator('#overview').click(); await page.waitForSelector('.overview-layout'); await page.locator('#dialog-body [name=Title]').fill(NAME + '１改');
 if (await page.locator('#dialog-body [name=Location]').inputValue() === '') await page.locator('#dialog-body [name=Location]').fill('合成会場');
 await page.locator('#modal-submit').click(); await closed();
 await page.locator('[data-event-tab=manage]').click(); await page.locator('#add-question').click(); await page.waitForSelector('#dialog-body [name=text]'); await page.locator('#dialog-body [name=text]').fill('合成設問'); await page.locator('#modal-submit').click(); await closed(); await page.locator('[data-event-tab=main]').click();
 await cell(s1.m['A/Vo']).click(); await cell(s1.m['A/Gt']).click(); await reasonIs(REASON1, '#unassign');
 await reasonIs(REASON2, '[data-remove-spectator="rel-w1"]');
 await page.locator('[data-event-tab=manage]').click(); await page.locator('[data-admin-remove="rel-adm"]').click(); await page.locator('[data-event-tab=main]').click();
 check((await dirtyText()).includes('概要') && (await dirtyText()).includes('設問') && (await dirtyText()).includes('登録の解除') && (await dirtyText()).includes('担当管理者') && (await statusText()).includes('設問→登録の解除→担当管理者'), '複数の未保存を表示し、保存順（設問→登録の解除→担当管理者）を案内する');
 const w2 = writes.length, a0 = answers.length;
 await budget(5);
 await page.locator('#commit-edit').dblclick();
 await waitStatus('登録の解除を保存しました', '担当管理者を保存しました');
 check(seqOf(w2).join(',') === 'overview,questions,releases,admins', '二重クリックでも各1回で、概要→設問→登録の解除→担当管理者の順に別の要求で送る（解除は担当管理者より前）');
 const b2 = lastBody();
 check(Object.keys(b2).sort().join() === 'batches,operationId' && b2.batches.length === 2 && b2.batches[0].reason === REASON1 && Object.keys(b2.batches[0].slots).sort().join() === [s1.m['A/Vo'], s1.m['A/Gt']].sort().join() && b2.batches[0].slots[s1.m['A/Vo']] === 'rel-u1' && b2.batches[0].slots[s1.m['A/Gt']] === 'rel-u2' && b2.batches[0].spectators.length === 0 && b2.batches[1].reason === REASON2 && Object.keys(b2.batches[1].slots).length === 0 && b2.batches[1].spectators.join() === 'rel-w1', '要求は {operationId, batches:[{reason, slots:{枠ID:画面が見ていた登録者}, spectators}]} で、理由ごとのまとまりを保つ');
 check(owner(s1.m['A/Vo']) === null && owner(s1.m['A/Gt']) === null && owner(s1.m['B/Vo']) === 'rel-u1' && owner(s1.m['B/Gt']) === 'rel-u3' && spec(s1.E).join() === 'rel-w2', 'DB：選んだ枠だけ空き・観覧者1人だけ削除（他は変わらない）');
 const o2 = ops(s1.E);
 check(o2.length === 3 && o2.filter(x => x.Kind === 'Release' && x.Reason === REASON1).map(x => x.SubjectId).sort().join() === 'rel-u1,rel-u2' && o2.filter(x => x.Kind === 'RemoveSpectator' && x.Reason === REASON2 && x.SubjectId === 'rel-w1').length === 1 && o2.every(x => x.ActorId === ME), '操作記録：対象者ごとに種類・理由・操作者を保存');
 const au2 = rows('SELECT Action, EntityId, ActorId FROM Audits WHERE Action IN (\'SongPartReleased\',\'SpectatorRemoved\') AND ActorId = ?', ME);
 check(au2.filter(x => x.Action === 'SongPartReleased').length === 2 && au2.filter(x => x.Action === 'SpectatorRemoved').length === 1 && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At FROM Audits')).includes('合成理由') && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At FROM Audits')).includes(NAME) && !JSON.stringify(rows("SELECT Detail FROM Audits WHERE Action IN ('SongPartReleased', 'SpectatorRemoved')")).includes(NAME) && rows("SELECT Detail FROM Audits WHERE Action IN ('SongPartReleased', 'SpectatorRemoved')").every(x => /^(枠の解除|観覧申込みの削除)：理由＝.+/.test(x.Detail || '') && x.Detail.length <= 140 && !/[\u0000-\u001f]/.test(x.Detail)) && !JSON.stringify(rows("SELECT * FROM Audits WHERE Action NOT IN ('SongPartReleased', 'SpectatorRemoved')")).includes('合成理由'), '監査：枠ごと・観覧者ごとに1件。Detailは対象の区別と理由だけで名前を書かず、Detail以外の列・他の操作の行に理由・名前を書かない（N04）');
 check((await statusText()).includes('枠の解除 2件・観覧申込みの削除 1件') && await page.locator('#release-draft').count() === 0 && await page.locator('#commit-edit').isDisabled(), '保存後は結果を件数で示し、下書きは空になる');
 await page.waitForSelector('.cell.empty[aria-label="A / Vo"]');
 await page.waitForFunction(() => document.querySelectorAll('[data-remove-spectator]').length === 1);
 check(await page.locator('.cell.empty[aria-label="A / Gt"]').count() === 1 && await page.locator('[data-remove-spectator]').count() === 1 && await page.locator('.cell.occupied[data-slot]').count() === 2 && (await page.locator('section.spectator-management').textContent()).includes(NAME + '観覧者乙') && !(await page.locator('section.spectator-management').textContent()).includes(NAME + '観覧者甲'), '保存後の画面は最新の取得に更新される（解除した枠は空き・観覧者は1人）');
 await sleep(300); const text2 = answers.slice(a0).join('') + bodies.join('');
 check(!/@|example\.invalid/.test(answers.slice(a0).filter(a => a.includes('operationId')).join('')) && !answers.slice(a0).some(a => a.includes(NAME) || a.includes('合成理由')), '応答に名前・理由・メールを含まない');
 check(JSON.parse(answers[answers.length - 1]).results.length === 3 && JSON.parse(answers[answers.length - 1]).released === 2 && JSON.parse(answers[answers.length - 1]).removed === 1, '応答は項目別の結果と件数だけ');
 check(!text2.includes('rel-u1@') && !bodies.join('').includes(NAME), '送信本文に名前・メールを含まない');

 // ================= 3. 別人が先に登録（assignmentChanged）・既に空いた枠（already）・再取得での下書き整理 =================
 const T3 = NAME + '３';
 const s3 = await mkSet(T3);
 asAdmin(); // 全体管理者としても同じ画面になる
 await enter(s3.E, T3);
 await cell(s3.m['A/Vo']).click(); await cell(s3.m['A/Gt']).click(); await cell(s3.m['B/Vo']).click(); await reasonIs(REASON1, '#unassign');
 await cell(s3.m['B/Gt']).click(); await reasonIs(REASON2, '#unassign');
 await reasonIs(REASON2, '[data-remove-spectator="rel-w2"]');
 await assignTo(s3.E, s3.m['A/Vo'], 'rel-u3'); // 画面が見ていた登録者(rel-u1)と違う（別人が先に登録）
 await assignTo(s3.E, s3.m['B/Gt'], null); // 既に空いた枠（再取得で下書きから外れる）
 const g3 = guard(s3.E), w3 = writes.length;
 await budget(2);
 await page.locator('#commit-edit').click(); await waitStatus('何も解除していません');
 const st3 = await statusText();
 check(seqOf(w3).join(',') === 'releases' && st3.includes('登録の状況が画面と変わっていた') && st3.includes('A / Vo') && st3.includes('登録の解除は未保存です'), '409 assignmentChanged：何も解除していないこと・登録者が変わった枠を示す');
 check(guard(s3.E) === g3 && owner(s3.m['A/Gt']) === 'rel-u2' && owner(s3.m['B/Vo']) === 'rel-u1' && owner(s3.m['A/Vo']) === 'rel-u3' && spec(s3.E).join() === 'rel-w1,rel-w2', '全件拒否：他の枠・観覧者も含めDBは変わらない');
 await page.waitForFunction(id => document.querySelector('[data-slot="' + id + '"]')?.textContent.includes('登録者丙'), s3.m['A/Vo']);
 check(await page.locator('#release-note').count() === 1 && (await page.locator('#release-note').textContent()).includes('B / Gt') && await released(s3.m['A/Vo']).count() === 0 && await released(s3.m['A/Gt']).count() === 1 && await released(s3.m['B/Vo']).count() === 1, '再取得で、変わった枠・既に空いた枠は下書きから外れ（理由を表示）、他の枠は残る');
 check((await draftItems()).length === 2 && (await draftItems())[0].includes('A / Gt') && !(await draftItems())[0].includes('A / Vo') && (await draftItems())[1].includes('観覧のみの申込みの削除 1件') && await page.locator('#commit-edit').isEnabled(), '残りの下書きは保持され、そのまま保存できる');
 const w3b = writes.length, a3 = answers.length;
 await budget(2);
 await page.locator('#commit-edit').click(); await waitStatus('登録の解除を保存しました');
 check(seqOf(w3b).join(',') === 'releases' && lastBody().operationId !== JSON.parse(bodies[bodies.length - 2]).operationId && owner(s3.m['A/Gt']) === null && owner(s3.m['B/Vo']) === null && owner(s3.m['A/Vo']) === 'rel-u3' && spec(s3.E).join() === 'rel-w1', '残りを新しい操作番号で保存でき、別人が登録した枠は触れない');
 // 画面を見た後に別の人が先に解除した枠は、エラーにせず「既に解除済み」と示す（サーバーの項目別 already）。
 const s3b = await mkSet(NAME + '３b');
 await enter(s3b.E, NAME + '３b');
 await cell(s3b.m['A/Vo']).click(); await cell(s3b.m['A/Gt']).click(); await reasonIs(REASON1, '#unassign');
 sql.prepare('UPDATE SongParts SET AssignedUserId = NULL, PhaseId = NULL WHERE Id = ?').run(s3b.m['A/Gt']); // 別の管理者が先に解除
 await budget(); await page.locator('#commit-edit').click(); await waitStatus('登録の解除を保存しました');
 check((await statusText()).includes('枠の解除 1件') && (await statusText()).includes('既に解除・削除済み 1件') && owner(s3b.m['A/Vo']) === null && ops(s3b.E).length === 1, '先に解除されていた枠は「既に解除・削除済み」と示し、二重に記録しない');
 asNormal();

 // ================= 4. 結果不明の再送・通信失敗・不正な成功応答・サーバーエラー表示 =================
 const T4 = NAME + '４';
 const s4 = await mkSet(T4);
 asAdmin();
 await enter(s4.E, T4);
 await cell(s4.m['A/Vo']).click(); await reasonIs(REASON1, '#unassign');
 const g4 = guard(s4.E), w4 = writes.length;
 await page.route('**/api/ui/events/*/releases', route => route.abort('failed'));
 await attempt(); const op1 = lastBody().operationId, body1 = bodies[bodies.length - 1]; dropped();
 check((await page.locator('#commit-edit').textContent()) === '保存結果を確認する' && (await statusText()).includes('下書きは保持しています') && !(await statusText()).includes('保存しました') && await page.locator('#release-draft').count() === 1 && guard(s4.E) === g4, '通信失敗：成功と断定せず「保存結果を確認する」に変わり、下書きとDBは変わらない');
 await page.unroute('**/api/ui/events/*/releases');
 await page.route('**/api/ui/events/*/releases', route => route.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"x"}' }));
 await attempt();
 const op2 = lastBody().operationId, body2 = bodies[bodies.length - 1]; dropped();
 check(op2 === op1 && body2 === body1, '500（結果不明）の再送は同じ operationId・同じ内容');
 await page.unroute('**/api/ui/events/*/releases');
 await page.route('**/api/ui/events/*/releases', route => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ operationId: op1, results: [], released: 1, removed: 0 }) }));
 await attempt(); dropped();
 check(lastBody().operationId === op1 && await page.locator('#release-draft').count() === 1 && guard(s4.E) === g4 && !(await statusText()).includes('保存しました'), '形式違いの200は成功と表示せず、下書きを残す');
 await page.unroute('**/api/ui/events/*/releases');
 // 内容を変えたら新しい operationId（まだサーバーへは届いていない）。
 await cell(s4.m['B/Vo']).click(); await reasonIs(REASON2, '#unassign');
 await page.route('**/api/ui/events/*/releases', route => route.abort('failed'));
 await attempt(); const op3 = lastBody().operationId; dropped();
 check(op3 !== op1, '内容を変えたら新しい operationId');
 await page.unroute('**/api/ui/events/*/releases');
 // 実際の再送：同じ内容なら同じ操作として成功する。
 await budget(); await page.locator('#commit-edit').click(); await waitStatus('登録の解除を保存しました');
 check(lastBody().operationId === op3 && owner(s4.m['A/Vo']) === null && owner(s4.m['B/Vo']) === null && ops(s4.E).length === 1 + 1 && (await page.locator('#commit-edit').textContent()) === '変更を保存', '結果不明の後の再送は同じ operationId で成功し、解除は1回だけ');
 // 「保存済みだが応答を失った」場合：同じ内容の再送は保存済みの結果を返し、二重に解除しない（別人が登録した後でも再解除しない）。
 const s4b = await mkSet(NAME + '４b');
 await enter(s4b.E, NAME + '４b');
 await cell(s4b.m['A/Vo']).click(); await reasonIs(REASON1, '#unassign');
 await page.route('**/api/ui/events/*/releases', async route => { await route.fetch(); await route.abort('failed'); }); // サーバーは処理したが、応答が届かない
 await budget(); await page.locator('#commit-edit').click(); await waitStatus('確認できませんでした');
 check(owner(s4b.m['A/Vo']) === null && (await page.locator('#commit-edit').textContent()) === '保存結果を確認する', '応答を失っても、サーバーでは保存済み（画面は成功と断定しない）');
 await page.unroute('**/api/ui/events/*/releases');
 await assignTo(s4b.E, s4b.m['A/Vo'], 'rel-u3'); // 解除後に別の人が登録
 await budget(); await page.locator('#commit-edit').click(); await waitStatus('登録の解除を保存しました');
 check(owner(s4b.m['A/Vo']) === 'rel-u3' && ops(s4b.E).length === 1, '同じ操作の再送は保存済みの結果を返し、後から登録した別人を再解除しない');
 asNormal();

 // ================= 4c. 連鎖の途中失敗：解除が失敗なら担当管理者は送らず、担当管理者が失敗なら解除は保存済みと明示 =================
 const T7 = NAME + '７';
 const s7 = await mkSet(T7, { admins: [ME, 'rel-adm'] });
 await enter(s7.E, T7);
 await cell(s7.m['A/Vo']).click(); await reasonIs(REASON1, '#unassign');
 await page.locator('[data-event-tab=manage]').click(); await page.locator('[data-admin-remove="rel-adm"]').click(); await page.locator('[data-event-tab=main]').click();
 const g7 = guard(s7.E), w7 = writes.length, adm7 = () => rows('SELECT UserId FROM EventAdmins WHERE EventId = ? ORDER BY UserId', s7.E).map(x => x.UserId).join();
 await page.route('**/api/ui/events/*/releases', route => route.fulfill({ status: 429, contentType: 'application/json', body: '{"error":"x"}' }));
 await attempt(); dropped();
 for (let i = readLimits.length - 1; i >= 0; i--) if (REL.test(readLimits[i])) readLimits.splice(i, 1); // 注入した429は製品の流量制限ではない
 check(seqOf(w7).join(',') === 'releases' && (await statusText()).includes('登録の解除は未保存です') && (await statusText()).includes('担当管理者は送信していません') && guard(s7.E) === g7 && adm7() === ['rel-adm', ME].sort().join(), '解除が失敗したら担当管理者は送らず、どれが未保存かを示す');
 await page.unroute('**/api/ui/events/*/releases');
 await page.route('**/api/ui/events/*/admins', route => route.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"x"}' }));
 await budget(); await page.locator('#commit-edit').click(); await waitStatus('登録の解除は保存済みです', '担当管理者は未保存です'); ipStamps.pop();
 check(owner(s7.m['A/Vo']) === null && adm7() === ['rel-adm', ME].sort().join() && ops(s7.E).length === 1 && await page.locator('#release-draft').count() === 0, '担当管理者が失敗しても、保存できた解除は保存済みと明示し、下書きから消える');
 await page.unroute('**/api/ui/events/*/admins');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');

 // ================= 5. 権限のない人・閲覧モード：UIを出さない・APIは404 =================
 const T5 = NAME + '５';
 const s5 = await mkSet(T5, { admins: ['rel-adm'] }); // ME は全体管理者でも担当管理者でもない
 await page.goto(base + '/#/events/' + s5.E); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), T5);
 const d5 = await apiGet('/api/ui/events/' + s5.E);
 check(await page.locator('#edit-event').count() === 0 && await page.locator('#release-panel').count() === 0 && await page.locator('.spectator-management,[data-remove-spectator],#unassign').count() === 0 && await page.locator('.cell.occupied[data-slot]').count() === 0 && await page.locator('.cell.occupied[data-person]').count() === 4 && d5.canManage === false && d5.managedSpectators === null, '権限のない人には編集モードも解除UIも出ず、観覧申込み一覧（managedSpectators）も返らない');
 const g5 = guard(s5.E);
 const r5 = await apiPost('/api/ui/events/' + s5.E + '/releases', { operationId: crypto.randomUUID(), batches: [{ reason: REASON1, slots: { [s5.m['A/Vo']]: 'rel-u1' }, spectators: [] }] });
 check(r5.status() === 404 && guard(s5.E) === g5, '権限のない人が直接APIを呼んでも404で何も変わらない');
 // 閲覧モード（編集していない担当管理者）では、登録済みの枠はプロフィール表示用のまま。
 setAdmins(s5.E, [ME]);
 await page.reload(); await page.waitForSelector('#edit-event');
 check(await page.locator('.cell.occupied[data-person]').count() === 4 && await page.locator('.cell.occupied[data-slot]').count() === 0 && await page.locator('#release-panel').count() === 0 && await page.locator('.spectator-management').count() === 0, '閲覧モードでは解除UIを出さない（編集モードに入ったときだけ）');
 await page.locator('#edit-event').click(); await page.waitForSelector('#release-panel');
 check(await page.locator('.cell.occupied[data-slot]').count() === 4, '担当管理者になると編集モードで解除UIが出る');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');

 // ================= 5b. 登録者がいる曲の理由付き削除（タイムテーブルの編集→保存の連鎖。解除は同じ保存要求の中でサーバーが行う） =================
 const rowOf = t => page.locator('.row-title-edit', { hasText: new RegExp('(^|\\s)' + t + '$') }).first();
 const songDraft = () => page.locator('[data-song-release]').allTextContents();
 const T8 = NAME + '８';
 const s8 = await mkSet(T8, { admins: [ME] });
 await enter(s8.E, T8);
 const w8 = writes.length, g8 = guard(s8.E), songs8 = () => rows('SELECT Title, DeletedAt FROM Songs WHERE EventId = ? ORDER BY Title', s8.E);
 await rowOf('A').click(); await page.waitForSelector('#delete-modal-row');
 check(await page.locator('#delete-modal-row').isEnabled() && (await page.locator('#dialog-body').textContent()).includes('理由を入力して削除します') && !(await page.locator('#dialog-body').textContent()).includes('未接続'), '登録者がいる曲の削除ボタンは有効で、理由を付けて削除すると案内する（未接続とは書かない）');
 await page.locator('#delete-modal-row').click(); await page.waitForSelector('#dialog-body [name=reason]');
 check(await dialogOpen() && await page.locator('#dialog-title').textContent() === '登録者のある曲を削除' && (await page.locator('#dialog-body').textContent()).includes('登録済みユーザーへの変更理由を入力してください。') && (await page.locator('#dialog-body label').textContent()).includes('理由（必須）'), '理由モーダルは採用mockの題・文言');
 await page.locator('#modal-submit').click();
 check(await dialogOpen() && await modalError() === '理由を入力してください。', '理由が空なら「理由を入力してください。」で閉じない');
 await page.locator('#dialog-body [name=reason]').fill('あ'.repeat(501)); await page.locator('#modal-submit').click();
 check(await dialogOpen() && (await modalError()).includes('500文字以内') && !(await modalError()).includes('あああ'), '501文字は固定文言で拒否（入力値をエコーしない）');
 await page.locator('#dialog-body [name=reason]').fill(REASON1); await page.locator('#modal-submit').click(); await closed();
 await page.waitForSelector('[data-song-release]');
 const draft8 = (await songDraft()).join('|');
 check((await songDraft()).length === 1 && draft8.includes('曲「A」の削除') && draft8.includes('登録解除 2枠') && draft8.includes(REASON1) && !draft8.includes(NAME) && await page.locator('#timetable-section .row-title-edit').count() === 2, '下書きに「曲Aの削除（登録解除2枠・理由）」を出し、行は一覧から外れる（名前は出さない）');
 check(writes.length === w8 && guard(s8.E) === g8 && (await dirtyText()).includes('タイムテーブルに未保存'), '下書きにしただけでは通信せず、保存もしない');
 // 取り消すと行が元の位置へ戻る。
 await page.locator('[data-song-release-undo]').click();
 check(await page.locator('[data-song-release]').count() === 0 && await page.locator('#timetable-section .row-title-edit').count() === 3 && (await page.locator('#timetable-section .row-title-edit').first().textContent()).trim().endsWith('A') && !(await dirtyText()).includes('タイムテーブルに未保存'), '取り消すと行が元の位置へ戻り、未保存でなくなる');
 await rowOf('A').click(); await page.waitForSelector('#delete-modal-row'); await page.locator('#delete-modal-row').click(); await page.waitForSelector('#dialog-body [name=reason]');
 await page.locator('#dialog-body [name=reason]').fill(REASON1); await page.locator('#modal-submit').click(); await closed(); await page.waitForSelector('[data-song-release]');
 await budget(2); await page.locator('#commit-edit').click();
 await page.waitForFunction(() => (document.querySelector('#edit-status')?.textContent || '').includes('タイムテーブルを保存しました') && document.querySelector('#commit-edit').disabled);
 await page.waitForFunction(() => document.querySelectorAll('.cell.occupied[data-slot]').length === 2 && !document.querySelector('[data-song-release]')); // 保存後の再取得（最新の登録）を待ってから数える
 const o8 = ops(s8.E);
 check(owner(s8.m['A/Vo']) === null && owner(s8.m['A/Gt']) === null && owner(s8.m['B/Vo']) === 'rel-u1' && owner(s8.m['B/Gt']) === 'rel-u3' && songs8().some(x => x.Title === 'A' && x.DeletedAt) && songs8().filter(x => !x.DeletedAt).length === 2, '保存で、曲Aの全パート枠が解除され曲が削除される（他の曲の登録は不変）');
 check(o8.length === 2 && o8.every(o => o.Kind === 'Release' && o.Reason === REASON1 && o.ActorId === ME) && o8.map(o => o.SubjectId).sort().join() === 'rel-u1,rel-u2', '解除の操作記録は対象者ごとに1件・理由つき');
 check(seqOf(w8).join() === 'timetable' && await page.locator('[data-song-release]').count() === 0 && await page.locator('.cell.occupied[data-slot]').count() === 2 && !(await statusText()).includes(NAME) && !(await statusText()).includes(REASON1), '送信は保存要求1本だけ（別の解除要求は出さない）。保存後は下書きが消え、最新の登録が表示される');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');

 // 登録者が画面と違う（別の人が先に登録し直した）：サーバーが全件拒否し、何も削除・解除しない。理由つきの下書きは破棄し、再取得を促す。
 const T9 = NAME + '９';
 const s9 = await mkSet(T9, { admins: [ME] });
 await enter(s9.E, T9);
 await assignTo(s9.E, s9.m['A/Vo'], 'rel-u3'); // 画面（rel-u1が登録者）の裏で、登録者が入れ替わる
 await rowOf('A').click(); await page.waitForSelector('#delete-modal-row'); await page.locator('#delete-modal-row').click(); await page.waitForSelector('#dialog-body [name=reason]');
 await page.locator('#dialog-body [name=reason]').fill(REASON2); await page.locator('#modal-submit').click(); await closed(); await page.waitForSelector('[data-song-release]');
 const g9 = guard(s9.E); await budget(2);
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => (document.querySelector('#edit-status')?.textContent || '').includes('何も削除・解除していません'));
 check(guard(s9.E) === g9 && owner(s9.m['A/Vo']) === 'rel-u3' && owner(s9.m['A/Gt']) === 'rel-u2' && rows('SELECT DeletedAt FROM Songs WHERE EventId = ? AND Title = \'A\'', s9.E)[0].DeletedAt === null, '登録者が画面と違えば全件拒否の409で、何も解除・削除しない（DB不変）');
 check(await page.locator('[data-song-release]').count() === 0 && (await dirtyText()).includes('タイムテーブルに未保存') && await page.locator('#timetable-reload').isVisible() && !(await statusText()).includes(REASON2), '理由つきの下書きは破棄し、削除の下書きは保ったまま再取得を促す（理由・名前を出さない）');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');

 // ================= 6. 画面・通信・端末ストレージ・未接続表示 =================
 const everything = bodies.join('\n') + answers.join('\n') + logs.join('\n');
 check(!everything.includes('example.invalid') && !/rel-u\d@|rel-w\d@/.test(everything) && !logs.join('\n').includes('合成理由') && !logs.join('\n').includes(NAME), '送信本文・応答・画面のログにメール・名前・理由を出さない');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), 'localStorage は使わず、sessionStorage は既存のタブ選択だけ（下書き・理由を端末へ保存しない）');
 check(await page.locator('#detail-scope').textContent().then(t => t.includes('演奏枠の解除と観覧申込みの削除（理由つき）') && t.includes('監査ログの閲覧まで接続済み') && t.includes('管理者による代理登録') && t.includes('登録者がいる曲の理由付き削除、イベント監査ログの閲覧まで接続済み') && !t.includes('代理登録・登録者がいる曲の理由付き削除') && t.includes('通知') && t.includes('まだ接続していません') && !t.includes('登録の解除・設問回答だけ')), '案内文は解除を接続済みへ移し、代理登録・登録者がいる曲の理由付き削除・通知・コメントのみ投稿を未接続と明示する');
 check(await page.locator('#entry-scope').textContent().then(t => !t.includes('未接続') && t.includes('代理登録は接続済み') && !t.includes('設問回答だけの更新') && !t.includes('コメントのみの投稿') && t.includes('代理登録') && !t.includes('登録の解除・')), '登録欄は代理登録の接続済みを示し、未接続の一覧を残さない');
 check(errors.length === 0, '登録の解除UIの検査中にクライアント例外なし');
}
module.exports = run;
