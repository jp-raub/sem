'use strict';
// 保留時の Web（docs/runtime/MIGRATION-WEB-CONNECTION.ja.md・設計 MIGRATION-AUTOMATION-DESIGN 4章）。メンテナンスホストが特権管理者・全体管理者と、起動ログのコードを確認したブラウザーにだけ返す
// 保留画面（migration-view.html）のスクリプト。管理者用API（GET /api/maintenance/migrations・GET /api/maintenance/csrf・POST /api/maintenance/migrations/runs）だけを呼ぶ。
// 表示は固定文と応答の固定語・migration ID・件数・バックアップ名・UTC時刻だけで、textContent でだけ描く（HTML文字列として挿入しない）。端末へ何も保存しない。
// 実行は確認語の入力だけで受け付け（QMIG7）、202 の後は数秒おきに状態を読み、段階（固定語）→成功で再読み込みの案内／失敗の固定文を出す。
(() => {
 const STAGES = [['backup', '適用前バックアップの作成'], ['prepare', '作業コピーの準備'], ['apply', '作業コピーへの適用'], ['verify', '検証'], ['swap', '入れ替え'], ['post-verify', '起動時の検証']];
 const STAGE_LABEL = Object.fromEntries([['precheck', '事前確認'], ...STAGES, ['done', '後片付け']]);
 const STATE = { held: '保留中', applying: '適用中', failed: '前回の適用が失敗', refused: '適用できない状態' };
 const CLASS = { auto: '自動適用可', manual: '手動で確認', unlisted: '分類なし' };
 const REASON = {
  manual: '手動で確認してから適用する更新が含まれています。',
  'too-large': '更新の規模が自動適用の上限を超えています。',
  'ledger-mismatch': '更新の分類台帳がこの版と一致しません。',
  'previous-failed': '前回の適用が失敗しました。',
  interrupted: '前回の適用が中断されました。',
  'staging-present': '前回の作業領域が残っています。',
  'status-unreadable': '前回の適用の記録を読めません。',
  'backup-not-configured': 'バックアップ先（SEM_BACKUP_DIRECTORY）が設定されていません。',
  'backup-unavailable': 'バックアップ先を使用できません。',
  'pre-migrate-limit': '適用前バックアップ（pre-migrate-*）が上限の3件に達しています。',
  space: '空き容量が足りません。',
  downgrade: 'このデータベースは新しい版で更新済みです。この版のアプリでは使えません。',
  'unknown-history': 'データベースの更新履歴がこの版と一致しません。',
  'no-history': 'データベースの更新履歴がありません。',
  'integrity-failed': 'データベースの整合性を確認できませんでした。',
  'schema-mismatch': 'データベースの構造がこの版と一致しません。',
  'legacy-events': '旧形式のテストデータが残っています。',
  'rollback-failed': '前回の巻き戻しが完了していません。',
 };
 const CLI = 'サーバーの運用者が、アプリを停止してから運用者コマンド apply-migrations を実行してください（--check で確認し、--confirm で適用します）。';
 const BLOCKED = {
  precondition: 'この理由はWebからは解消できません。サーバーの運用者が環境を整えてから、運用者コマンドで適用してください。',
  'auth-unsafe': 'ログインに使う情報を変更する更新が含まれるため、Webからは実行できません。',
  'cli-only': '中断した更新（適用の記録を読めない・作業領域が残っている場合を含みます）、または更新の一覧の不一致があるため、Webからは実行できません。',
  attempts: 'Webからの再実行の上限（失敗後2回）に達しました。原因を確認してから、運用者コマンドで適用してください。',
  refused: 'この状態では更新を適用できません。新しい版のイメージへ戻すか、サーバーの運用者が状況を確認してください（自動で元の版へは戻しません）。',
  state: 'いまは実行できる状態ではありません。',
  busy: '別の処理がデータベースを使用中です。',
  unavailable: '状態を確認できませんでした。',
 };
 const CODE_ENTRY = 'ログインに使う情報を変更する更新が含まれるため、管理者のログインだけでは実行できません。サーバーの起動ログのコードを確認すると実行できます。';
 const RECOVERY = '元の版へ戻すときは、サーバーの運用者が前の版のイメージで restore-backup を実行し、適用前バックアップを復元します。原因を確認してから、もう一度実行することもできます。';
 const MSG = {
  loading: '状態を確認しています…',
  held: '更新は保留中です。内容を確認してから実行してください。',
  queued: '実行を受け付けました。開始を待っています…',
  running: '更新を適用しています。この画面を閉じても処理は続きます。',
  applied: 'データベースの更新を適用しました。通常の画面を開くには再読み込みしてください。',
  failed: '更新を適用できませんでした。データベースは適用前のままです（自動で元の版へは戻しません）。',
  rollbackFailed: '自動で元に戻せませんでした。サーバーの運用者の確認が必要です。',
  heldAfter: '更新は適用されませんでした。データベースは変わっていません。',
  confirm: '確認の文字列が一致しません。表示どおりに入力してください。',
  stale: '未適用の更新の一覧が変わりました。内容を確認してから、もう一度実行してください。',
  busy: '別の適用を実行中です。進行状況を確認しています。',
  conflict: 'いまは実行できない状態になりました。表示を更新しました。',
  reload: 'ページを再読み込みしてからお試しください。',
  origin: 'この送信元からの操作は許可されていません。',
  throttled: '操作が多すぎます。しばらく待ってからお試しください。',
  maintenance: 'サーバーの状態を確認しています。しばらく待ってからお試しください。',
  network: '通信できませんでした。結果を確認しています。同じ操作をもう一度押しても二重には実行されません。',
  shape: '想定外の応答でした。ページを再読み込みしてください。',
 };
 const $ = id => document.getElementById(id);
 const ID = /^[0-9]{14}_[A-Za-z0-9_]{1,128}$/, HEX32 = /^[0-9a-f]{32}$/, HEX64 = /^[0-9a-f]{64}$/, WORD = /^[a-z][a-z0-9-]{0,63}$/, TIME = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/, BACKUP = /^pre-migrate-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}$/;
 let view = null, busy = false, operation = null, timer = 0, tracking = false, finished = false;

 const keys = (o, list) => !!o && typeof o === 'object' && !Array.isArray(o) && Object.keys(o).sort().join(',') === list;
 const word = v => v === null || (typeof v === 'string' && WORD.test(v));
 const time = v => v === null || (typeof v === 'string' && TIME.test(v));
 const backup = v => v === null || (typeof v === 'string' && BACKUP.test(v));
 function valid(v) {
  if (!keys(v, 'attemptLimit,attempts,blocked,codeEntry,confirmWord,last,pending,pendingDigest,reason,run,runnable,state')) return false;
  if (!(v.state in STATE) || !word(v.reason) || !word(v.blocked) || typeof v.runnable !== 'boolean' || typeof v.codeEntry !== 'boolean') return false;
  if (!Number.isSafeInteger(v.attempts) || v.attempts < 0 || !Number.isSafeInteger(v.attemptLimit)) return false;
  if (!Array.isArray(v.pending) || !v.pending.every(p => keys(p, 'class,id') && typeof p.id === 'string' && ID.test(p.id) && p.class in CLASS)) return false;
  if (!(v.pendingDigest === null || HEX64.test(v.pendingDigest)) || !(v.confirmWord === null || (typeof v.confirmWord === 'string' && v.confirmWord.length <= 32))) return false;
  if (v.last !== null && !(keys(v.last, 'backup,finishedAt,rollback,stage,state,trigger') && word(v.last.state) && word(v.last.stage) && word(v.last.trigger) && word(v.last.rollback) && backup(v.last.backup) && time(v.last.finishedAt))) return false;
  if (v.run !== null && !(keys(v.run, 'backup,elapsedSeconds,reason,runId,stage,startedAt,state') && HEX32.test(v.run.runId) && word(v.run.state) && word(v.run.stage) && word(v.run.reason) && backup(v.run.backup) && time(v.run.startedAt) && Number.isSafeInteger(v.run.elapsedSeconds))) return false;
  return !(v.runnable && (v.pendingDigest === null || v.confirmWord === null));
 }

 function text(tag, value, cls) { const e = document.createElement(tag); e.textContent = value; if (cls) e.className = cls; return e; }
 function live(message) { $('mg-live').textContent = message; }
 function fact(dl, term, value) { dl.append(text('dt', term), text('dd', value)); }

 function render(v) {
  view = v;
  const facts = $('mg-facts'); facts.replaceChildren();
  fact(facts, '状態', STATE[v.state]);
  if (v.reason) fact(facts, '理由', REASON[v.reason] || '理由：' + v.reason);
  if (v.last) {
   const stage = v.last.stage && v.last.state !== 'applied' ? '（段階：' + (STAGE_LABEL[v.last.stage] || v.last.stage) + '）' : '';
   fact(facts, '前回の記録', (v.last.state || '不明') + stage + (v.last.finishedAt ? '　' + v.last.finishedAt : ''));
   if (v.last.backup) fact(facts, '直前の適用前バックアップ', v.last.backup);
  }
  fact(facts, '失敗の回数', v.attempts + '回（Webからの再実行は失敗後' + v.attemptLimit + '回まで）');
  const list = $('mg-pending'); list.replaceChildren();
  for (const p of v.pending) { const li = text('li', ''); li.append(text('span', p.id, 'id'), document.createTextNode('（' + CLASS[p.class] + '）')); list.append(li); }
  if (!v.pending.length) list.append(text('li', '確認できる未適用の更新はありません。'));
  const guide = $('mg-guide'); guide.replaceChildren();
  $('mg-code').hidden = !v.codeEntry;
  if (v.codeEntry) {
   guide.append(text('p', CODE_ENTRY, 'note warn'));
  } else if (v.blocked) {
   guide.append(text('p', BLOCKED[v.blocked] || BLOCKED.state, 'note warn'));
   if (v.blocked !== 'busy' && v.blocked !== 'unavailable') guide.append(text('p', CLI, 'note'));
  } else if (v.state === 'held' || v.state === 'failed') {
   guide.append(text('p', '実行前に、適用前バックアップが作られることと、バックアップ先の空き容量を確認してください。', 'note'));
  }
  const form = $('mg-form');
  form.hidden = !v.runnable;
  if (v.runnable) $('mg-word').textContent = v.confirmWord;
  $('mg-run').disabled = busy || !v.runnable;
  stages(v);
  if (finished) return;
  const r = v.run;
  if (r && (r.state === 'queued' || r.state === 'running')) { tracking = true; live(r.state === 'queued' ? MSG.queued : MSG.running); schedule(); return; }
  if (r && r.state === 'applied') return success(r.backup);
  if (r && tracking && (r.state === 'failed' || r.state === 'held' || r.state === 'refused' || r.state === 'busy')) { tracking = false; return failure(v, r); }
  if (v.state === 'applying') { live(MSG.running); schedule(); return; }
  // 起動直後（判定の準備中）は状態を確かめられないので、少し待って読み直す。
  if (v.blocked === 'unavailable') schedule();
  if (!$('mg-error').textContent) live(v.state === 'failed' ? MSG.failed : v.state === 'refused' ? BLOCKED.refused : MSG.held);
 }

 function stages(v) {
  const r = v.run, panel = $('mg-progress'), list = $('mg-stages');
  const active = r && (r.state === 'queued' || r.state === 'running');
  const stage = r ? r.stage : null;
  panel.hidden = !r;
  if (!r) return;
  const at = STAGES.findIndex(s => s[0] === stage);
  list.replaceChildren();
  STAGES.forEach(([key, label], i) => {
   let status = '';
   if (r.state === 'applied') status = '完了';
   else if (active) status = at < 0 ? '' : i < at ? '完了' : i === at ? '実行中' : '';
   else if (stage === key) status = '失敗';
   else if (at >= 0 && i < at) status = '完了';
   const li = text('li', label + (status ? '：' + status : ''));
   if (active && i === at) li.setAttribute('aria-current', 'step');
   list.append(li);
  });
 }

 function success(name) {
  finished = true; tracking = false; clearTimeout(timer);
  $('mg-form').hidden = true;
  $('mg-guide').replaceChildren(text('p', name ? '適用前バックアップ：' + name : '適用前バックアップの名前は状態ファイルに記録されています。', 'note'));
  live(MSG.applied);
  $('mg-done').hidden = false;
  $('mg-reload').focus();
 }

 function failure(v, r) {
  const guide = $('mg-guide');
  if (r.state === 'failed') {
   live(MSG.failed + (r.stage ? '（段階：' + (STAGE_LABEL[r.stage] || r.stage) + '）' : ''));
   const notes = [];
   if (r.backup) notes.push(text('p', '適用前バックアップ：' + r.backup, 'note'));
   notes.push(text('p', r.reason === 'rollback-failed' ? MSG.rollbackFailed : RECOVERY, 'note warn'));
   guide.prepend(...notes);
  } else {
   live(MSG.heldAfter + (r.reason && REASON[r.reason] ? REASON[r.reason] : ''));
  }
  operation = null;
  if (v.runnable) $('mg-confirm').focus(); else $('mg-title').focus();
 }

 function schedule() { clearTimeout(timer); timer = setTimeout(load, 2000); }

 // /health/ready：200 なら 'ready'、メンテナンス中（503）なら固定語（migration-*）、分からなければ null。
 async function readiness() {
  try {
   const r = await fetch('/health/ready', { cache: 'no-store', credentials: 'same-origin' });
   if (r.status === 200) return 'ready';
   const status = r.status === 503 ? (await r.json()).status : null;
   return typeof status === 'string' ? status : null;
  } catch { return null; }
 }

 async function load() {
  clearTimeout(timer);
  let r;
  try { r = await fetch('/api/maintenance/migrations', { cache: 'no-store', credentials: 'same-origin', headers: { Accept: 'application/json' } }); }
  catch { r = null; }
  if (finished) return;
  if (r && r.status === 200) {
   let v = null; try { v = await r.json(); } catch { v = null; }
   if (!valid(v)) { live(MSG.shape); return; }
   render(v); return;
  }
  // 追跡していないのに 404：セッションが終わった（コードの期限切れ・再起動）。読み直して、サーバーが出す画面（コードの入力欄など）へ戻る。
  // 適用の成功後はメンテナンスホストが止まり、通常の起動へ進む（このAPIは無くなる）。追跡中に読めなくなったら準備状態で確かめる。
  if (tracking && (!r || r.status === 404 || r.status === 502)) {
   const ready = await readiness();
   if (ready === 'ready') return success(null);
   // 適用中ではないメンテナンス（再起動で中断した等）：何も実行されていないので待ち続けず、読み直してサーバーが出す画面へ戻る。
   if (ready && ready !== 'migration-applying') return location.reload();
   live(MSG.running); schedule(); return;
  }
  if (!r || r.status === 503) { live(r ? MSG.maintenance : MSG.network); schedule(); return; }
  if (r.status === 429) { live(MSG.throttled); schedule(); return; }
  if (r.status === 404) return location.reload();
  live(MSG.shape);
 }

 async function submit(event) {
  event.preventDefault();
  if (busy || !view || !view.runnable) return;
  const input = $('mg-confirm'), error = $('mg-error');
  const typed = input.value.trim().normalize('NFKC');
  if (typed !== view.confirmWord) { error.textContent = MSG.confirm; input.setAttribute('aria-invalid', 'true'); input.focus(); return; }
  busy = true; $('mg-run').disabled = true; error.textContent = ''; input.removeAttribute('aria-invalid');
  // 結果が分からなかった（通信失敗）送信は、同じ operationId で送り直す（サーバーが同じ実行を返し、二重には実行しない）。
  operation = operation || (crypto.randomUUID ? crypto.randomUUID().replace(/-/g, '') : Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join(''));
  const body = JSON.stringify({ operationId: operation, pendingDigest: view.pendingDigest, confirm: typed });
  let r = null, v = null;
  try {
   const t = await fetch('/api/maintenance/csrf', { cache: 'no-store', credentials: 'same-origin' });
   const token = t.status === 200 ? (await t.json()).token : null;
   if (t.status === 404) return location.reload();
   if (typeof token !== 'string' || !token) { busy = false; error.textContent = t.status === 429 ? MSG.throttled : MSG.reload; $('mg-run').disabled = false; return; }
   r = await fetch('/api/maintenance/migrations/runs', { method: 'POST', cache: 'no-store', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body });
   try { v = await r.json(); } catch { v = null; }
  } catch { r = null; }
  busy = false;
  if (!r) { error.textContent = MSG.network; $('mg-run').disabled = false; tracking = true; return load(); }
  const accepted = (r.status === 202 || r.status === 200) && keys(v, 'runId,state') && HEX32.test(v.runId) && WORD.test(v.state);
  if (accepted) { tracking = true; input.value = ''; live(MSG.queued); return load(); }
  operation = null;
  if (r.status === 404) return location.reload();
  const code = keys(v, 'code') ? v.code : null;
  if (r.status === 400 && code === 'confirm') { error.textContent = MSG.confirm; input.setAttribute('aria-invalid', 'true'); input.focus(); $('mg-run').disabled = false; return; }
  error.textContent = r.status === 409 ? (code === 'stale' ? MSG.stale : code === 'busy' ? MSG.busy : MSG.conflict)
   : r.status === 403 ? MSG.origin : r.status === 429 ? MSG.throttled : r.status === 503 ? MSG.maintenance : r.status === 400 ? MSG.reload : MSG.shape;
  if (r.status === 409) { if (code === 'busy') tracking = true; return load(); }
  $('mg-run').disabled = false;
 }

 $('mg-form').addEventListener('submit', submit);
 $('mg-confirm').addEventListener('input', () => { $('mg-confirm').removeAttribute('aria-invalid'); });
 $('mg-reload').addEventListener('click', () => location.replace('/'));
 document.addEventListener('visibilitychange', () => { if (!document.hidden && !finished && (tracking || view?.state === 'applying')) load(); });
 live(MSG.loading);
 load();
})();
