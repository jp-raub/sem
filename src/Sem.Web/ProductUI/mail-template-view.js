'use strict';
// メール文面の編集画面（#/admin/mail-templates。全体管理者のみ。設計：docs/runtime/MAIL-TEMPLATE-STORAGE-DESIGN.ja.md 3章・Q37=B・Q38=A。T30 第4段）。
// 固定mockに該当画面は無いため、mockの既存DOM（breadcrumb・panel・notice・form-grid・compact・primary・badge・error・tiny・table-wrap）だけで構成する（mail-settings-view.js と同じ方針）。
// 呼ぶAPIは /api/ui/admin/mail-templates の GET 一覧・GET {kindId}・POST {kindId}（保存）・POST {kindId}/reauth-options（リンクつき認証メールだけ）・POST {kindId}/reset・POST common・POST common/reset だけ。プレビューAPIは無いので、プレビューは出さない。
// 守ること：
// - 件名・本文・署名・サービス名は textContent／value だけで扱い、console・URL・端末保存へ出さない。localStorage／sessionStorage・mockの模擬動作は使わない。
// - 保存・既定へ戻す（共通項目も）は確認を挟む。成功は形式検査済みの200だけ。形式が違う応答・未接続・失敗を成功表示しない。
// - 版の競合（409 version）は上書きしない。入力欄はそのまま残し、保存・既定へ戻すを止めて、「最新を読み直す」（入力中の内容は破棄）だけを出す。
// - 結果不明（通信断）は入力を固定して同じ操作番号・同じ本文で再送する（二重には反映されない）。
// - リンクつき認証メール（requiresReauth）の保存は、パスキーによる本人確認（options→assertion。UV必須はサーバー側）を挟む。assertionは1回の送信にだけ使い、保持・表示しない。再送は本人確認からやり直す。
// - URLの直書きは保存時に拒否される（Q38=A）。理由とともに入力欄の近くへ常に示し、拒否された（url-not-allowed）ときは入力欄に結び付けて知らせる。
// - 文字数はUTF-16の単位数（JSの length）で数える（サーバーのレンダラーと同じ数え方）。
(() => {
 const ROUTE = /^#\/admin\/(?:mail-templates|notifications)(?:\?|$)/;
 const API = '/api/ui/admin/mail-templates';
 const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
 const KIND = /^[a-z][a-z0-9]*(?:\.[a-z0-9-]+)+$/;
 const NAME = /^[a-z][a-z0-9_]{0,40}$/;
 const CODE = /^[a-z][A-Za-z-]{0,40}$/;
 const UNSUPPORTED = 'この環境ではパスキーによる本人確認ができません。対応するブラウザー・端末で、HTTPS接続の画面を開いてください。';
 const REAUTH_FAILED = 'パスキーによる本人確認を確認できませんでした。保存していません。もう一度お試しください。';
 const REAUTH_LOCKED = '本人確認の失敗が続いたため、しばらく操作できません。時間をおいてお試しください。';
 const REAUTH_CANCELLED = '本人確認を完了できませんでした。保存していません。もう一度お試しください。';
 const NAME_MAX = 30, SIGNATURE_MAX = 200;
 const FAIL = '通信できませんでした。接続を確認して、もう一度お試しください。';
 const SHAPE = '応答の形式を確認できませんでした。成功としては扱いません。開き直してください。';
 const FORBIDDEN = 'メール文面を表示できません。全体管理者の権限が必要です。';
 const THROTTLED = '操作が多すぎます。しばらく待ってからお試しください。';
 const UNCERTAIN = '結果を確認できませんでした。反映済みかもしれません。入力は固定しています。「同じ操作をもう一度送る」を押すと、同じ操作番号で送り直します（二重には反映されません）。';
 const URL_WHY = 'URL（http:// や https:// で始まる文字列、www. で始まる文字列、javascript: などの書き方）は書けません。全体管理者のアカウントが乗っ取られたとき、正規の送信元から偽のリンクの入ったメールが参加者へ届くのを防ぐためです。サイトのアドレスなどは、文面には書かず、メールの案内に任せてください。';
 const URL_SHORT = 'URLを含む文面は保存できません。http:// や https:// などの書き方・www. で始まる文字列・「example.com/…」のような形を取り除いてください（全体管理者のアカウントが乗っ取られたときに、偽のリンクが参加者へ届くのを防ぐためです）。';
 // レンダラー（MailTemplateRenderer）の固定語を日本語にする。入力の文字・位置はサーバーも返さない。
 const TEMPLATE_ERRORS = {
  'url-not-allowed': URL_SHORT,
  'missing-required': '必須のプレースホルダが入っていません。下の一覧で「必須」の項目をすべて、件名か本文のどちらかに入れてください。',
  'subject-length': '件名は1字以上、上限の字数以内にしてください。', 'body-length': '本文は1字以上、上限の字数以内にしてください。',
  'subject-control-char': '件名に改行や制御文字は使えません。', 'body-control-char': '本文に使えない制御文字が含まれています（改行とタブは使えます）。',
  'subject-syntax': '件名のプレースホルダの書き方が正しくありません。{{名前}} の形で、閉じ忘れや余分な波かっこがないようにしてください。',
  'body-syntax': '本文のプレースホルダの書き方が正しくありません。{{名前}} の形で、閉じ忘れや余分な波かっこがないようにしてください。',
  'unknown-placeholder': 'この種類で使えないプレースホルダが含まれています。下の一覧にある名前だけを使えます。',
  'placeholder-not-allowed-in-subject': '件名に使えないプレースホルダが含まれています（複数行の項目などは本文だけで使えます）。',
  'too-many-placeholders': 'プレースホルダの数が上限を超えています。',
  'missing-value': '見本の値で文面を展開できませんでした。プレースホルダを確認してください。', 'value-too-long': '見本の値で展開すると長すぎます。プレースホルダの使い方を確認してください。',
  'subject-result-invalid': '展開した件名が長すぎるか、使えない文字を含みます。', 'body-result-too-long': '展開した本文が長すぎます。'
 };
 const FIELD = {
  serviceName: 'サービス名を確認してください（前後の空白を除いて1〜' + NAME_MAX + '字。改行・制御文字・{{ }}・URLは使えません）。',
  signature: '署名を確認してください（' + SIGNATURE_MAX + '字以内。改行は使えます。制御文字・{{ }}・URLは使えません）。',
  body: '入力内容を確認してください。', operationId: '操作番号を確認できませんでした。開き直してください。', expectedVersion: '版を確認できませんでした。最新を読み直してください。'
 };
 const CONFLICT_VERSION = '他の操作で更新されています。上書きはしていません。入力中の内容はこの画面に残していますので、必要なら控えてから「最新を読み直す」を押してください（読み直すと入力中の内容は破棄されます）。';
 const CONFLICT_OPERATION = 'この操作番号は別の内容で使用済みです。上書きはしていません。必要なら入力中の内容を控えてから「最新を読み直す」を押してください（入力中の内容は破棄されます）。';

 let generation = 0, listCtl = null, kindCtl = null, opCtl = null, busy = false, shown = false, root = null, ctxRef = null;
 let L = null, listFailed = false; // 一覧 {items:[…], common:{serviceName, signature, version}}（検証済みの形だけ）
 let D = null, detail = 'none', selected = null; // 選択中の種類の現在の文面（検証済み）／ none|loading|ready|error
 let dirtyKind = false, dirtyCommon = false;
 let uncertain = null; // 結果不明の操作 {scope, action, path, body}：同じ本文で再送する
 let conflict = null; // 'kind'|'common'：版の競合（上書きしない）
 let notice = null, askState = null, lastField = 'body', commonOpen = false;

 const route = hash => ROUTE.test(hash);
 function reset() {
  generation++; listCtl?.abort(); kindCtl?.abort(); opCtl?.abort(); listCtl = kindCtl = opCtl = null; busy = false; shown = false; root = null; ctxRef = null;
  L = null; listFailed = false; D = null; detail = 'none'; selected = null; dirtyKind = false; dirtyCommon = false; uncertain = null; conflict = null; notice = null; askState = null; lastField = 'body'; commonOpen = false;
 }

 // ---- DOM補助（動的な文字列は textContent だけで入れる） ----
 const el = (tag, attrs = {}, ...kids) => {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
   if (v === false || v === null || v === undefined) continue;
   if (k === 'text') e.textContent = v; else if (k === 'class') e.className = v; else if (k.startsWith('on')) e[k] = v; else e.setAttribute(k, v === true ? '' : String(v));
  }
  for (const c of kids.flat()) if (c !== null && c !== undefined && c !== false) e.append(c);
  return e;
 };
 const q = sel => root?.querySelector(sel);
 // 長い行（既定の文面・安全の文・プレースホルダ名）で画面幅をはみ出さないよう、折り返しをCSSOMで指定する（インラインstyle属性は使わない）。
 const wrapped = e => { e.style.whiteSpace = 'pre-wrap'; e.style.overflowWrap = 'anywhere'; e.style.maxWidth = '100%'; e.style.margin = '0 0 12px'; e.style.minWidth = '0'; return e; };
 const when = sec => ctxRef.dateText(sec * 1000);

 // ---- 形式の検査（違えば成功にしない） ----
 const keys = (o, k) => !!o && typeof o === 'object' && !Array.isArray(o) && Object.keys(o).sort().join(',') === k.split(',').sort().join(',');
 const uint = v => Number.isSafeInteger(v) && v >= 0;
 const text = (v, max) => typeof v === 'string' && v.length <= max;
 const isSummary = i => keys(i, 'kindId,label,group,audience,timing,customized,version,updatedAt,valid') && typeof i.kindId === 'string' && KIND.test(i.kindId) && text(i.label, 60) && i.label.length > 0 && (i.group === 'business' || i.group === 'authentication') && (i.audience === 'user' || i.audience === 'admin') && text(i.timing, 200) && i.timing.length > 0 &&
  typeof i.customized === 'boolean' && uint(i.version) && (i.updatedAt === null || uint(i.updatedAt)) && typeof i.valid === 'boolean';
 const isCommon = (c, written) => keys(c, written ? 'serviceName,signature,version,updatedAt,replayed' : 'serviceName,signature,version') && text(c.serviceName, 200) && text(c.signature, 2000) && uint(c.version) &&
  (!written || ((c.updatedAt === null || uint(c.updatedAt)) && typeof c.replayed === 'boolean'));
 const isItem = i => keys(i, 'name,label,required,subjectOk,block') && typeof i.name === 'string' && NAME.test(i.name) && text(i.label, 80) && typeof i.required === 'boolean' && typeof i.subjectOk === 'boolean' && typeof i.block === 'boolean';
 const isKind = (k, written) => {
  const { replayed, ...rest } = k ?? {};
  if (written ? typeof replayed !== 'boolean' : 'replayed' in (k ?? {})) return false;
  return keys(rest, 'kindId,label,group,audience,timing,version,customized,updatedAt,valid,subject,body,defaultSubject,defaultBody,fixedTrailer,requiresReauth,items,limits') && typeof k.requiresReauth === 'boolean' && typeof k.kindId === 'string' && KIND.test(k.kindId) && text(k.label, 60) && (k.group === 'business' || k.group === 'authentication') && (k.audience === 'user' || k.audience === 'admin') && text(k.timing, 200) &&
   uint(k.version) && typeof k.customized === 'boolean' && (k.updatedAt === null || uint(k.updatedAt)) && typeof k.valid === 'boolean' && text(k.subject, 1000) && text(k.body, 40000) && text(k.defaultSubject, 1000) && text(k.defaultBody, 40000) &&
   text(k.fixedTrailer, 2000) && Array.isArray(k.items) && k.items.length <= 60 && k.items.every(isItem) && keys(k.limits, 'subject,body,placeholders') && uint(k.limits.subject) && uint(k.limits.body) && uint(k.limits.placeholders) &&
   k.limits.subject > 0 && k.limits.body > 0;
 };
 const isList = v => keys(v, 'items,common') && Array.isArray(v.items) && v.items.length > 0 && v.items.length <= 30 && v.items.every(isSummary) && new Set(v.items.map(i => i.kindId)).size === v.items.length && isCommon(v.common, false);

 // ---- 通信 ----
 async function csrf(signal) {
  const response = await fetch('/api/auth/csrf', { cache: 'no-store', credentials: 'same-origin', signal });
  if (!response.ok) throw Error('csrf');
  const value = await response.json();
  if (typeof value.token !== 'string') throw Error('csrf');
  return value.token;
 }
 // 本文があればPOST。返すのは {status, json}（形式が読めなければ json は null）。通信そのものの失敗は例外。
 async function call(path, body, signal) {
  const init = { cache: 'no-store', credentials: 'same-origin', signal };
  let response;
  if (body === undefined) response = await fetch(path, init);
  else {
   const token = await csrf(signal);
   response = await fetch(path, { ...init, method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token }, body: JSON.stringify(body) });
  }
  const raw = await response.text();
  let json = null;
  if (raw.length <= 262144) { try { json = JSON.parse(raw); } catch { json = null; } }
  return { status: response.status, json };
 }
 const codeOf = r => (r.json && typeof r.json.code === 'string' && CODE.test(r.json.code)) ? r.json.code : null;
 const errorsOf = r => (r.json && Array.isArray(r.json.errors) && r.json.errors.length <= 20 && r.json.errors.every(e => typeof e === 'string' && /^[a-z-]{1,40}$/.test(e))) ? r.json.errors : null;
 const newOperation = () => crypto.randomUUID();

 // ---- 表示：通知・確認 ----
 function setNotice(kind, message) { notice = message ? { kind, text: message } : null; paintNotice(); }
 function paintNotice() {
  const p = q('#mt-status');
  if (!p) return;
  p.hidden = !notice; p.textContent = notice?.text ?? '';
  p.dataset.state = notice?.kind ?? 'idle';
  p.className = notice?.kind === 'error' ? 'error' : 'tiny muted';
  p.setAttribute('role', notice?.kind === 'error' ? 'alert' : 'status');
  const area = q('#mt-retry-area');
  area.replaceChildren();
  if (uncertain) area.append(el('button', { id: 'mt-retry', type: 'button', class: 'compact', text: '同じ操作をもう一度送る', onclick: retry }));
  paintLocks();
 }
 // 確認（保存・既定へ戻す・破棄）。画面の入力を消さない、モーダルのポップアップ（Escは「やめる」と同じ）。
 function ask(message, okLabel, run, back) {
  askState = { message, okLabel, run, back };
  const box = q('#mt-confirm');
  box.replaceChildren(
   el('p', { id: 'mt-confirm-text', text: message }),
   el('p', { class: 'actions' },
    el('button', { id: 'mt-confirm-ok', type: 'button', class: 'primary', text: okLabel, onclick: () => { const s = askState; closeAsk(false); s?.run(); } }),
    el('button', { id: 'mt-confirm-cancel', type: 'button', text: 'やめる', onclick: () => closeAsk(true) })));
  box.hidden = false;
  box.setAttribute('role', 'alertdialog'); box.setAttribute('aria-labelledby', 'mt-confirm-text');
  if (!box.open) box.showModal();
  paintLocks();
  q('#mt-confirm-cancel').focus();
 }
 function closeAsk(restore) {
  const s = askState; askState = null;
  const box = q('#mt-confirm');
  if (box) { if (box.open) box.close(); box.hidden = true; box.replaceChildren(); box.removeAttribute('role'); }
  paintLocks();
  if (restore && s?.back) s.back()?.focus();
 }
 // 操作できる範囲（処理中・結果不明・競合・確認中は入力を固定し、押せる操作を絞る）。
 function paintLocks() {
  if (!root) return;
  root.dataset.busy = busy ? 'true' : 'false';
  const kindLocked = busy || !!uncertain || conflict === 'kind' || !!askState, commonLocked = busy || !!uncertain || conflict === 'common' || !!askState;
  for (const id of ['#mt-subject', '#mt-body']) { const e = q(id); if (e) e.readOnly = busy || !!uncertain || !!askState; }
  for (const id of ['#mt-common-name', '#mt-common-signature']) { const e = q(id); if (e) e.readOnly = busy || !!uncertain || !!askState; }
  const set = (id, off) => { const e = q(id); if (e) e.disabled = off; };
  set('#mt-save', kindLocked); set('#mt-reset', kindLocked || !D?.customized); set('#mt-load-default', busy || !!uncertain || !!askState);
  set('#mt-common-save', commonLocked); set('#mt-common-reset', commonLocked || !L || (L.common.serviceName === 'SEM' && L.common.signature === ''));
  set('#mt-reload', busy || !!askState);
  for (const b of root.querySelectorAll('.mt-list button[data-kind]')) b.disabled = busy || !!askState;
  set('#mt-close', busy || !!askState); set('#mt-common-close', busy || !!askState); set('#mt-common-edit', busy || !!askState);
  const retryButton = q('#mt-retry'); if (retryButton) retryButton.disabled = busy || !!askState;
  for (const b of root.querySelectorAll('.mt-reload-latest')) b.disabled = busy || !!askState;
  const dirty = q('#mt-dirty'); if (dirty) dirty.textContent = !D ? '' : dirtyKind ? '未保存の変更があります' : '変更はありません';
  const cdirty = q('#mt-common-dirty'); if (cdirty) cdirty.textContent = dirtyCommon ? '未保存の変更があります' : '変更はありません';
 }
 // 入力欄の近くのエラー（kind: 件名・本文／common: サービス名・署名）。aria-invalid・aria-describedby で結び付ける。
 function setFieldError(scope, messages) {
  const box = q(scope === 'kind' ? '#mt-field-error' : '#mt-common-error');
  if (!box) return;
  box.replaceChildren();
  box.hidden = messages.length === 0;
  if (messages.length === 1) box.append(el('span', { text: messages[0] }));
  else if (messages.length > 1) box.append(el('ul', {}, messages.map(m => el('li', { text: m }))));
  for (const id of scope === 'kind' ? ['#mt-subject', '#mt-body'] : ['#mt-common-name', '#mt-common-signature']) { const e = q(id); if (e) { if (messages.length) e.setAttribute('aria-invalid', 'true'); else e.removeAttribute('aria-invalid'); } }
 }

 // ---- 一覧（ユーザー向け・管理者向け。表は「種類名」と「送信されるタイミング」だけ。種類名を押すと編集のモーダルが開く） ----
 function paintList() {
  for (const audience of ['user', 'admin']) {
   const box = q('#mt-list-' + audience);
   if (!box) continue;
   box.replaceChildren();
   if (!L) {
    box.dataset.state = listFailed ? 'error' : 'loading';
    box.append(listFailed ? el('p', { class: 'error', role: 'alert', text: '一覧を読み込めませんでした。「最新の一覧に更新」を押してください。' }) : el('p', { class: 'tiny muted', role: 'status', text: '読み込んでいます。' }));
    continue;
   }
   box.dataset.state = 'ready';
   const items = L.items.filter(i => i.audience === audience);
   const rows = items.map(i => el('tr', { 'data-kind-row': i.kindId, 'data-customized': String(i.customized) },
    el('th', { scope: 'row' },
     el('button', { type: 'button', class: 'compact', 'data-kind': i.kindId, 'aria-label': '「' + i.label + '」の文面を編集', 'aria-current': selected === i.kindId ? 'true' : null, text: i.label, onclick: () => select(i.kindId) }),
     !i.valid && el('p', { class: 'error tiny', 'data-valid': 'false', text: 'この文面は今の仕様では使えないため、実際には既定の文面で送っています。直して保存するか、既定に戻してください。' })),
    el('td', { text: i.timing })));
   box.append(el('p', { class: 'mobile-hint', text: '表は左右にスクロールできます →' }), el('div', { class: 'table-wrap' }, el('table', { id: 'mt-table-' + audience },
    el('caption', { class: 'tiny muted', text: (audience === 'user' ? 'ユーザー向け' : '管理者向け') + 'のメール文面の種類（' + items.length + '種類）。種類名を押すと編集できます。' }),
    el('thead', {}, el('tr', {}, ['種類名', '送信されるタイミング'].map(h => el('th', { scope: 'col', text: h })))),
    el('tbody', {}, rows))));
  }
  paintLocks();
 }
 function paintCommon() {
  if (!L || dirtyCommon) return;
  const n = q('#mt-common-name'), s = q('#mt-common-signature');
  n.value = L.common.serviceName; s.value = L.common.signature;
  countCommon();
 }
 // 署名の枠の表示（保存済みの値。編集はモーダルで行う）。入力中の内容には左右されない。
 function paintCommonSummary() {
  const sig = q('#mt-common-current-signature'), name = q('#mt-common-current-name');
  if (!sig || !name || !L) return;
  sig.textContent = L.common.signature.length === 0 ? '（なし。署名は付きません）' : L.common.signature;
  name.textContent = L.common.serviceName;
 }
 const countCommon = () => { q('#mt-common-count').textContent = '署名 ' + q('#mt-common-signature').value.length + ' / ' + SIGNATURE_MAX + '字・サービス名 ' + q('#mt-common-name').value.trim().length + ' / ' + NAME_MAX + '字'; };
 async function loadList(manual, discardCommon) {
  const g = generation, c = new AbortController();
  listCtl?.abort(); listCtl = c;
  if (manual) setNotice('info', '最新の一覧を確認しています。');
  try {
   const r = await call(API, undefined, c.signal);
   if (g !== generation) return false;
   if (r.status === 401) { ctxRef.unauthorized(); return false; }
   if (r.status === 403 || r.status === 404) { listFailed = !L; paintList(); setNotice('error', FORBIDDEN); return false; }
   if (r.status === 429) { listFailed = !L; paintList(); setNotice('error', THROTTLED); return false; }
   if (r.status !== 200 || !isList(r.json)) { listFailed = !L; paintList(); setNotice('error', r.status === 200 ? SHAPE : '一覧を読み込めませんでした。時間をおいてお試しください。'); return false; }
   L = r.json; listFailed = false;
   if (discardCommon) { dirtyCommon = false; setFieldError('common', []); }
   paintList(); paintCommon(); paintCommonSummary();
   if (manual) setNotice('ok', '最新の一覧を表示しました。');
   return true;
  } catch (e) {
   if (g === generation && e.name !== 'AbortError') { listFailed = !L; paintList(); setNotice('error', '一覧を読み込めませんでした。' + FAIL); }
   return false;
  } finally { if (listCtl === c) listCtl = null; }
 }

 // ---- 種類の選択・読み込み ----
 function select(kindId) {
  if (busy || askState) return;
  const go = () => loadKind(kindId, true);
  if (dirtyKind || uncertain) ask('編集中の内容' + (uncertain ? '（結果が確認できていない操作を含みます）' : '') + 'を破棄して、別の種類を開きますか？', '破棄して開く', () => { uncertain = uncertain?.scope === 'kind' ? null : uncertain; go(); }, () => q('.mt-list button[data-kind="' + kindId + '"]'));
  else go();
 }
 async function loadKind(kindId, focusAfter) {
  const g = generation, c = new AbortController();
  kindCtl?.abort(); kindCtl = c;
  selected = kindId; D = null; detail = 'loading'; dirtyKind = false; conflict = conflict === 'kind' ? null : conflict; lastField = 'body';
  openEditor(); paintList(); paintEditor();
  try {
   const r = await call(API + '/' + encodeURIComponent(kindId), undefined, c.signal);
   if (g !== generation) return false;
   if (r.status === 401) { ctxRef.unauthorized(); return false; }
   if (r.status !== 200 || !isKind(r.json, false) || r.json.kindId !== kindId) {
    detail = 'error'; paintEditor();
    setNotice('error', r.status === 200 ? SHAPE : r.status === 404 ? 'この種類のメール文面は見つかりません。' : r.status === 403 ? FORBIDDEN : r.status === 429 ? THROTTLED : '文面を読み込めませんでした。時間をおいてお試しください。');
    return false;
   }
   D = r.json; detail = 'ready'; paintEditor(); setNotice(null);
   if (focusAfter) q('#mt-editor-heading')?.focus();
   return true;
  } catch (e) {
   if (g === generation && e.name !== 'AbortError') { detail = 'error'; paintEditor(); setNotice('error', '文面を読み込めませんでした。' + FAIL); }
   return false;
  } finally { if (kindCtl === c) kindCtl = null; }
 }

 // ---- 署名・サービス名のモーダル（「編集」で開く。保存できたら閉じる） ----
 function openCommon() {
  if (busy || askState || commonOpen) return;
  const dlg = q('#mt-common-dialog');
  if (!dlg) return;
  commonOpen = true;
  dirtyCommon = false; setFieldError('common', []); paintCommon();
  dlg.querySelector('#mt-common-dialog-top').after(q('#mt-status-wrap'));
  if (!dlg.open) dlg.showModal();
  paintLocks();
  q('#mt-common-name')?.focus();
 }
 function requestCommonClose() {
  if (busy || askState || !commonOpen) return;
  if (dirtyCommon || uncertain) ask('編集中の内容' + (uncertain ? '（結果が確認できていない操作を含みます）' : '') + 'を破棄して、閉じますか？', '破棄して閉じる', () => { uncertain = uncertain?.scope === 'common' ? null : uncertain; closeCommon(); }, () => q('#mt-common-close'));
  else closeCommon();
 }
 function closeCommon() {
  const dlg = q('#mt-common-dialog');
  commonOpen = false; dirtyCommon = false; if (conflict === 'common') conflict = null; q('#mt-common-conflict')?.remove(); setFieldError('common', []);
  if (dlg) { if (dlg.open) dlg.close(); q('#mt-status-home')?.append(q('#mt-status-wrap')); }
  paintCommon(); paintCommonSummary(); paintLocks();
  q('#mt-common-edit')?.focus();
 }

 // ---- 編集のモーダル（種類を選ぶと開く。状態の表示と再送ボタンは、開いている間だけこの中へ移す） ----
 function openEditor() {
  const dlg = q('#mt-editor-dialog');
  if (!dlg) return;
  dlg.querySelector('#mt-dialog-top').after(q('#mt-status-wrap'));
  if (!dlg.open) dlg.showModal();
 }
 function requestClose() {
  if (busy || askState) return;
  if (dirtyKind || uncertain) ask('編集中の内容' + (uncertain ? '（結果が確認できていない操作を含みます）' : '') + 'を破棄して、閉じますか？', '破棄して閉じる', () => { uncertain = uncertain?.scope === 'kind' ? null : uncertain; closeEditor(); }, () => q('#mt-close'));
  else closeEditor();
 }
 function closeEditor() {
  const kindId = selected, dlg = q('#mt-editor-dialog');
  kindCtl?.abort(); kindCtl = null;
  selected = null; D = null; detail = 'none'; dirtyKind = false; if (conflict === 'kind') conflict = null; setFieldError('kind', []);
  const wrap = q('#mt-status-wrap');
  if (dlg) { if (dlg.open) dlg.close(); q('#mt-status-home')?.append(wrap); }
  paintEditor(); paintList();
  if (kindId) q('.mt-list button[data-kind="' + kindId + '"]')?.focus();
 }
 const TOKEN = /\{\{([a-z][a-z0-9_]{0,31})\}\}/g;
 // ---- 項目つきの入力欄（保存する文字列は {{名前}} のまま。画面では、既知の項目を意味（項目名）のチップで見せる） ----
 // 文字列と DOM の変換：value は {{名前}} を含む普通の文字列。チップは削除・移動が1文字単位ではなく1個単位。
 let chipSheet = false;
 function ensureChipStyle() {
  if (chipSheet) return; chipSheet = true;
  try {
   const sheet = new CSSStyleSheet();
   sheet.replaceSync('.mt-tok{display:inline-block;padding:0 .45em;margin:0 .1em;border-radius:.7em;background:rgba(80,120,200,.18);border:1px solid rgba(80,120,200,.5);white-space:nowrap;cursor:grab;user-select:all}.mt-rich:focus{outline:2px solid rgba(80,120,200,.7);outline-offset:1px}');
   document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];
  } catch { /* 古いブラウザーではチップの装飾なしで表示する */ }
 }
 const chipOf = name => {
  const it = D?.items.find(i => i.name === name);
  if (!it) return null;
  const c = document.createElement('span');
  c.className = 'mt-tok'; c.contentEditable = 'false'; c.dataset.name = name; c.title = '{{' + name + '}}'; c.textContent = it.label;
  return c;
 };
 function toValue(root) {
  let out = '';
  const walk = (n, atEnd) => {
   for (let i = 0; i < n.childNodes.length; i++) {
    const c = n.childNodes[i];
    if (c.nodeType === 3) out += c.data;
    else if (c.nodeType === 1) {
     if (c.classList.contains('mt-tok')) out += '{{' + c.dataset.name + '}}';
     else if (c.tagName === 'BR') { if (!(n !== root && n.childNodes.length === 1)) out += '\n'; }
     else { const prev = n.childNodes[i - 1]; if ((c.tagName === 'DIV' || c.tagName === 'P') && i > 0 && !(prev?.nodeType === 3 && prev.data.endsWith('\n'))) out += '\n'; walk(c); }
    }
   }
  };
  walk(root);
  return out.replace(/[\u200b\ufeff]/g, '').replace(/\u00a0/g, ' ');
 }
 function fromValue(root, value) {
  const nodes = [];
  let last = 0;
  for (const m of value.matchAll(TOKEN)) {
   const chip = chipOf(m[1]);
   if (!chip) continue;
   if (m.index > last) nodes.push(document.createTextNode(value.slice(last, m.index)));
   nodes.push(chip); last = m.index + m[0].length;
  }
  if (last < value.length) nodes.push(document.createTextNode(value.slice(last)));
  root.replaceChildren(...nodes);
  guardChips(root);
 }
 // チップの前後に、カーソルを置ける（見えない）文字の場所を必ず作る。保存する文字列には入らない（toValue が取り除く）。
 const ZW = '\u200b';
 function guardChips(root) {
  for (const c of root.querySelectorAll('.mt-tok')) {
   if (!c.nextSibling || c.nextSibling.nodeType !== 3) c.after(document.createTextNode(ZW));
   if (!c.previousSibling || c.previousSibling.nodeType !== 3) c.before(document.createTextNode(ZW));
  }
 }
 // チップを入れた直後のカーソルを、チップの後ろの文字の場所へ置く（チップの中や端に取り残さない）。
 function caretAfterChip(root) {
  guardChips(root);
  const sel = getSelection();
  if (!sel.rangeCount) return;
  let n = sel.anchorNode, o = sel.anchorOffset, prev = null;
  if (n === root) prev = root.childNodes[o - 1] ?? null;
  else if (n?.nodeType === 3 && o === 0) prev = n.previousSibling;
  else if (n?.parentElement?.closest?.('.mt-tok')) prev = n.parentElement.closest('.mt-tok');
  if (!prev?.classList?.contains('mt-tok')) return;
  const t = prev.nextSibling;
  if (t?.nodeType === 3) { const r = document.createRange(); r.setStart(t, t.data.startsWith(ZW) ? 1 : 0); r.collapse(true); sel.removeAllRanges(); sel.addRange(r); }
 }
 function richField(id, multiline, labelledby, describedby) {
  ensureChipStyle();
  const f = el('div', { id, class: 'mt-rich', role: 'textbox', 'aria-multiline': String(multiline), 'aria-labelledby': labelledby, 'aria-describedby': describedby, contenteditable: 'true', spellcheck: 'false', tabindex: '0', 'data-multiline': String(multiline) });
  Object.assign(f.style, { whiteSpace: 'pre-wrap', overflowWrap: 'anywhere', border: '1px solid rgba(128,128,128,.6)', borderRadius: '6px', padding: '8px', minHeight: multiline ? '14em' : '2.4em', maxHeight: multiline ? '40vh' : '8em', overflow: 'auto', boxSizing: 'border-box', width: '100%', background: 'var(--paper)', font: 'inherit', cursor: 'text' });
  let saved = null, ro = false;
  Object.defineProperty(f, 'value', { get: () => toValue(f), set: v => fromValue(f, String(v)), configurable: true });
  Object.defineProperty(f, 'readOnly', { get: () => ro, set: v => { ro = !!v; f.contentEditable = ro ? 'false' : 'true'; if (ro) f.setAttribute('aria-readonly', 'true'); else f.removeAttribute('aria-readonly'); }, configurable: true });
  f.addEventListener('blur', () => { const sel = getSelection(); if (sel.rangeCount && f.contains(sel.anchorNode)) saved = sel.getRangeAt(0).cloneRange(); });
  const restore = () => {
   f.focus();
   const sel = getSelection();
   if (saved && f.contains(saved.startContainer)) { sel.removeAllRanges(); sel.addRange(saved); }
   else if (!sel.rangeCount || !f.contains(sel.anchorNode)) { const r = document.createRange(); r.selectNodeContents(f); r.collapse(false); sel.removeAllRanges(); sel.addRange(r); }
  };
  // 文字列を、いまのカーソル位置へ入れる（{{既知の名前}} はチップに。元に戻す（Ctrl+Z）の履歴を保つため execCommand を使う）
  const put = text => {
   const t = (multiline ? text : text.replace(/\s*[\r\n]+\s*/g, ' ')).replace(/\r\n?/g, '\n');
   let last = 0;
   const plain = x => { if (x) document.execCommand('insertText', false, x); };
   for (const m of t.matchAll(TOKEN)) {
    const chip = chipOf(m[1]);
    if (!chip) continue;
    plain(t.slice(last, m.index));
    document.execCommand('insertHTML', false, chip.outerHTML); caretAfterChip(f); last = m.index + m[0].length;
   }
   plain(t.slice(last));
   caretAfterChip(f);
  };
  f.insertAtCaret = text => { if (ro) return; restore(); put(text); };
  // チップの直後で Backspace：見えない文字ではなく、チップそのものを消す（1回で消える）。
  f.addEventListener('beforeinput', e => {
   if (e.inputType !== 'deleteContentBackward') return;
   const sel = getSelection();
   if (!sel.isCollapsed || sel.anchorNode?.nodeType !== 3) return;
   const n = sel.anchorNode, chip = n.previousSibling;
   if (chip?.classList?.contains('mt-tok') && n.data.slice(0, sel.anchorOffset).replace(/\u200b/g, '') === '') { e.preventDefault(); chip.remove(); guardChips(f); f.dispatchEvent(new Event('input', { bubbles: true })); }
  });
  f.addEventListener('beforeinput', e => { if (!multiline && (e.inputType === 'insertParagraph' || e.inputType === 'insertLineBreak')) e.preventDefault(); });
  f.addEventListener('paste', e => { e.preventDefault(); if (ro) return; put(e.clipboardData?.getData('text/plain') ?? ''); });
  f.addEventListener('dragover', e => { if (!ro && e.dataTransfer?.types.includes('application/x-sem-token')) { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; } });
  f.addEventListener('drop', e => {
   const token = e.dataTransfer?.getData('application/x-sem-token');
   if (!token) return;
   e.preventDefault(); if (ro) return;
   const pos = document.caretPositionFromPoint?.(e.clientX, e.clientY);
   const r = pos ? (() => { const x = document.createRange(); x.setStart(pos.offsetNode, pos.offset); x.collapse(true); return x; })() : document.caretRangeFromPoint?.(e.clientX, e.clientY);
   f.focus();
   if (r && f.contains(r.startContainer)) { const sel = getSelection(); sel.removeAllRanges(); sel.addRange(r); }
   put(token);
  });
  return f;
 }
 // クリックで、最後に触った入力欄のカーソル位置へ差し込む（同時にコピーもする）。ドラッグは入力欄へ落とせばその位置に入る。
 function insertToken(item) {
  if (busy || uncertain || askState || !D) return;
  const token = '{{' + item.name + '}}';
  const toSubject = lastField === 'subject' && item.subjectOk;
  const field = q(toSubject ? '#mt-subject' : '#mt-body');
  if (!field) return;
  field.insertAtCaret(token);
  try { navigator.clipboard?.writeText(token).catch(() => {}); } catch { /* コピーできなくても差し込みは済んでいる */ }
  setNotice('info', '「' + item.label + '」を' + (toSubject ? '件名' : '本文') + 'に差し込みました（クリップボードにもコピーしています）。' + (lastField === 'subject' && !toSubject ? 'この項目は件名では使えないため、本文に入れました。' : ''));
 }

 // ---- 編集欄（種類を開いた・保存した・読み直したときだけ作り直す） ----
 const count = (id, value, max) => { const e = q(id); if (e) { e.textContent = value.length + ' / ' + max + '字'; e.dataset.over = String(value.length > max); } };
 function paintEditor() {
  const box = q('#mt-editor');
  box.replaceChildren();
  box.dataset.state = detail; box.dataset.kind = selected ?? '';
  if (detail === 'none') { box.append(el('p', { class: 'tiny muted', id: 'mt-editor-empty', text: '上の一覧から、編集する種類を選んでください。' })); paintLocks(); return; }
  if (detail === 'loading') { box.append(el('p', { class: 'tiny muted', role: 'status', text: '文面を読み込んでいます。' })); paintLocks(); return; }
  if (detail === 'error' || !D) {
   box.append(el('p', { class: 'error', role: 'alert', text: '文面を表示できません。' }), el('p', {}, el('button', { id: 'mt-editor-retry', type: 'button', class: 'compact', text: 'もう一度読み込む', onclick: () => { if (!busy && selected) loadKind(selected, true); } })));
   paintLocks(); return;
  }
  const subject = richField('mt-subject', false, 'mt-subject-cap', 'mt-url-note mt-field-error mt-subject-count');
  const body = richField('mt-body', true, 'mt-body-cap', 'mt-url-note mt-field-error mt-body-count');
  subject.value = D.subject; body.value = D.body;
  const edited = () => { dirtyKind = true; setFieldError('kind', []); count('#mt-subject-count', subject.value, D.limits.subject); count('#mt-body-count', body.value, D.limits.body); paintLocks(); };
  subject.addEventListener('input', edited); body.addEventListener('input', edited);
  subject.addEventListener('focus', () => { lastField = 'subject'; }); body.addEventListener('focus', () => { lastField = 'body'; });
  const ph = D.items.map(i => {
   const token = '{{' + i.name + '}}';
   const chip = el('button', { type: 'button', class: 'compact mt-chip', draggable: 'true', title: token, 'data-token': token, text: i.label,
    onclick: () => insertToken(i),
    ondragstart: ev => { ev.dataTransfer.setData('application/x-sem-token', token); ev.dataTransfer.setData('text/plain', token); ev.dataTransfer.effectAllowed = 'copy'; } });
   chip.style.overflowWrap = 'anywhere'; chip.style.cursor = 'grab'; chip.style.textAlign = 'left';
   return el('li', { 'data-placeholder': i.name }, chip, ' ',
    el('span', { class: 'badge' + (i.required ? '' : ' view'), text: i.required ? '必須' : '任意' }), ' ',
    el('span', { class: 'tiny muted', text: (i.subjectOk ? '件名・本文で使えます' : '本文だけで使えます') + (i.block ? '（複数行になることがあります）' : '') }));
  });
  box.append(...[
   el('h3', { id: 'mt-editor-heading', tabindex: '-1', text: '「' + D.label + '」の文面' }),
   el('p', {}, el('span', { class: 'badge' + (D.customized ? '' : ' view'), id: 'mt-kind-state', text: D.customized ? '編集済み' : '既定の文面' }), ' ',
    el('span', { class: 'tiny muted', id: 'mt-kind-updated', text: D.updatedAt === null ? '' : '最終更新：' + when(D.updatedAt) })),
   !D.valid && el('div', { class: 'notice', id: 'mt-invalid', role: 'status' }, el('p', { text: '保存済みの文面は今の仕様では使えないため、実際には既定の文面で送っています。直して保存するか、「既定に戻す」を押してください。' })),
   el('p', { class: 'tiny', id: 'mt-url-note', text: URL_WHY }),
   el('h3', { text: '差し込める項目' }),
   el('p', { class: 'tiny muted', text: '項目を入力欄へドラッグして落とすか、クリックしてカーソルの位置へ差し込みます（クリックするとコピーもします）。差し込んだ項目は入力欄の中でも意味（項目名）のまま表示され、送るときに実際の内容へ置き換わります。「必須」はどちらか（件名か本文）に必ず入れてください。' }),
   el('ul', { id: 'mt-placeholders' }, ph),
   el('form', { id: 'mt-form', novalidate: true, autocomplete: 'off', onsubmit: e => { e.preventDefault(); startSave(); } },
    el('div', {}, el('span', { class: 'compact-caption', id: 'mt-subject-cap' }, '件名', el('span', { class: 'field-status required', text: '必須' })), subject),
    el('p', { class: 'tiny muted', id: 'mt-subject-count', 'aria-live': 'off' }),
    el('div', {}, el('span', { class: 'compact-caption', id: 'mt-body-cap' }, '本文', el('span', { class: 'field-status required', text: '必須' })), body),
    el('p', { class: 'tiny muted', id: 'mt-body-count', 'aria-live': 'off' }),
    el('div', { class: 'error', id: 'mt-field-error', role: 'alert', hidden: true }),
    el('p', { class: 'tiny', id: 'mt-trailer-label', text: '本文の末尾には、次の安全の文が自動で付きます（編集できません）。さらにその後ろに、共通項目の署名があれば付きます。' + (D.requiresReauth ? '「{{valid_for}}」は、リンクの実際の有効期間に置き換わります。' : '') }),
    D.requiresReauth && el('p', { class: 'tiny', id: 'mt-reauth-note', text: 'この種類の文面は、アカウントの安全に関わるメールです。保存するときに、パスキーによる本人確認が必要です。' }),
    wrapped(el('pre', { id: 'mt-trailer', 'aria-labelledby': 'mt-trailer-label', text: D.fixedTrailer })),
    el('p', { class: 'actions' },
     el('button', { id: 'mt-save', type: 'submit', class: 'primary', text: '保存する' }),
     el('button', { id: 'mt-reset', type: 'button', class: 'danger', text: '既定に戻す', onclick: startReset }),
     el('button', { id: 'mt-load-default', type: 'button', class: 'compact', text: '既定の文面を入力欄へ読み込む（保存はしません）', onclick: loadDefault })),
    el('p', { class: 'tiny muted', id: 'mt-dirty', role: 'status' }),
    conflict === 'kind' && conflictBox('kind'),
    el('p', { class: 'tiny muted', text: '保存するとプレビューなしで反映されます。保存の前に、使えるプレースホルダ（下の一覧）と上のURLの注意を確かめてください。保存した文面は、以後に送るメールから使われます（送信済みのメールは変わりません）。' })),
   el('h3', { text: '既定の文面' }),
   el('p', { class: 'tiny muted', id: 'mt-default', text: '件名' }), wrapped(el('pre', { id: 'mt-default-subject', text: D.defaultSubject })),
   el('p', { class: 'tiny muted', text: '本文' }), wrapped(el('pre', { id: 'mt-default-body', text: D.defaultBody }))].filter(Boolean));
  count('#mt-subject-count', subject.value, D.limits.subject); count('#mt-body-count', body.value, D.limits.body);
  paintLocks();
 }
 function conflictBox(scope) {
  return el('div', { class: 'notice mt-conflict', id: scope === 'kind' ? 'mt-conflict' : 'mt-common-conflict', role: 'alert' },
   el('p', { text: scope === 'kind' ? '版が古くなっています。' : '共通項目の版が古くなっています。' }),
   el('p', { class: 'actions' }, el('button', { type: 'button', class: 'compact mt-reload-latest', id: scope === 'kind' ? 'mt-reload-latest' : 'mt-common-reload-latest', text: '最新を読み直す（入力中の内容は破棄）', onclick: () => reloadLatest(scope) })));
 }
 function reloadLatest(scope) {
  if (busy) return;
  conflict = null; uncertain = null; setNotice(null);
  if (scope === 'kind') { setFieldError('kind', []); if (selected) loadKind(selected, true); }
  else { q('#mt-common-conflict')?.remove(); loadList(true, true); }
 }
 function loadDefault() {
  if (busy || !D || askState || uncertain) return;
  q('#mt-subject').value = D.defaultSubject; q('#mt-body').value = D.defaultBody;
  dirtyKind = true; setFieldError('kind', []);
  count('#mt-subject-count', q('#mt-subject').value, D.limits.subject); count('#mt-body-count', q('#mt-body').value, D.limits.body);
  paintLocks(); setNotice('info', '既定の文面を入力欄へ読み込みました。まだ保存していません。');
 }

 // ---- 操作（保存・既定へ戻す・共通項目） ----
 function startSave() {
  if (busy || !D || askState || uncertain || conflict === 'kind') return;
  const subject = q('#mt-subject').value, body = q('#mt-body').value;
  const problems = [];
  if (subject.length === 0 || subject.length > D.limits.subject) problems.push('件名は1〜' + D.limits.subject + '字で入力してください。');
  if (body.length === 0 || body.length > D.limits.body) problems.push('本文は1〜' + D.limits.body + '字で入力してください。');
  if (problems.length) { setFieldError('kind', problems); return; }
  setFieldError('kind', []);
  const label = D.label, version = D.version;
  const reauth = D.requiresReauth;
  ask('「' + label + '」の文面を、この内容で保存します。以後に送るメールからこの文面が使われます。' + (reauth ? 'この種類はアカウントの安全に関わるため、保存の前にパスキーによる本人確認を行います。' : '') + 'よろしいですか？', reauth ? '本人確認して保存する' : '保存する',
   () => submit({ scope: 'kind', action: 'save', reauth, path: API + '/' + encodeURIComponent(D.kindId), body: { operationId: newOperation(), expectedVersion: version, subject: subject, body: body.replace(/\r\n?/g, '\n') } }), () => q('#mt-save'));
 }
 function startReset() {
  if (busy || !D || askState || uncertain || conflict === 'kind' || !D.customized) return;
  const version = D.version;
  ask('「' + D.label + '」の文面を、既定の文面へ戻します。編集した件名・本文は残りません（入力中の内容も破棄されます）。よろしいですか？', '既定に戻す',
   () => submit({ scope: 'kind', action: 'reset', path: API + '/' + encodeURIComponent(D.kindId) + '/reset', body: { operationId: newOperation(), expectedVersion: version } }), () => q('#mt-reset'));
 }
 function startCommonSave() {
  if (busy || !L || askState || uncertain || conflict === 'common') return;
  const name = q('#mt-common-name').value.trim(), signature = q('#mt-common-signature').value;
  const problems = [];
  if (name.length === 0 || name.length > NAME_MAX) problems.push('サービス名は1〜' + NAME_MAX + '字で入力してください。');
  if (signature.length > SIGNATURE_MAX) problems.push('署名は' + SIGNATURE_MAX + '字以内で入力してください。');
  if (problems.length) { setFieldError('common', problems); return; }
  setFieldError('common', []);
  const version = L.common.version;
  ask('共通項目（サービス名・署名）を、この内容で保存します。すべてのメールのサービス名と、メールの最後に付く署名に反映されます。よろしいですか？', '保存する',
   () => submit({ scope: 'common', action: 'save', path: API + '/common', body: { operationId: newOperation(), expectedVersion: version, serviceName: name, signature } }), () => q('#mt-common-save'));
 }
 function startCommonReset() {
  if (busy || !L || askState || uncertain || conflict === 'common') return;
  const version = L.common.version;
  ask('共通項目（サービス名・署名）を、初期値（サービス名「SEM」・署名なし）へ戻します。入力中の内容も破棄されます。よろしいですか？', '初期値に戻す',
   () => submit({ scope: 'common', action: 'reset', path: API + '/common/reset', body: { operationId: newOperation(), expectedVersion: version } }), () => q('#mt-common-reset'));
 }
 function retry() { if (busy || askState || !uncertain) return; submit(uncertain); }

 const MESSAGE = {
  429: THROTTLED, 403: '全体管理者の権限が必要です。権限が変わった可能性があります。画面を開き直してください。', 404: '対象のメール文面が見つかりません。画面を開き直してください。'
 };
 const supported = () => isSecureContext && !!window.PublicKeyCredential && typeof PublicKeyCredential.parseRequestOptionsFromJSON === 'function' && !!navigator.credentials;
 const fail = text => Object.assign(Error('fail'), { fail: text });
 const hex = buf => [...new Uint8Array(buf)].map(b => b.toString(16).padStart(2, '0')).join('');
 // 文面の内容ハッシュ＝SHA-256(UTF-8(件名 + NUL + 本文))。サーバー（MailTemplateEditRules.ContentHash）と同じ式。再認証の束縛に入り、本人確認のあとで文面をすり替えられない。
 const contentHash = async (subject, body) => hex(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(subject + '\0' + body)));
 // 本人確認：reauth-options → assertion。assertionは1回の送信にだけ使い、保持しない。再送でも本人確認からやり直す。
 async function reauthenticate(op, signal) {
  if (!supported()) throw fail(UNSUPPORTED);
  const o = await call(op.path + '/reauth-options', { operationId: op.body.operationId, expectedVersion: op.body.expectedVersion, contentHash: await contentHash(op.body.subject, op.body.body) }, signal);
  if (o.status === 401) { ctxRef.unauthorized(); throw fail(''); }
  if (o.status === 429) throw fail(codeOf(o) === 'reauth-locked' ? REAUTH_LOCKED : THROTTLED);
  if (o.status === 403) throw fail(MESSAGE[403]);
  if (o.status !== 200) throw fail('本人確認を始められませんでした。保存していません。時間をおいてお試しください。');
  if (!keys(o.json, 'options,expiresAt') || !o.json.options || typeof o.json.options !== 'object') throw fail(SHAPE);
  setNotice('info', '端末でパスキーによる本人確認を行ってください。');
  let credential;
  try { credential = await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(o.json.options), signal }); }
  catch (e) { if (e.name === 'AbortError') throw e; throw fail(REAUTH_CANCELLED); }
  if (!credential) throw fail(REAUTH_CANCELLED);
  return JSON.stringify(credential.toJSON());
 }
 async function submit(op) {
  if (busy) return;
  const g = generation, c = new AbortController();
  opCtl?.abort(); opCtl = c; busy = true; paintLocks(); setNotice('info', op.reauth ? '本人確認を始めています。' : '送信しています。');
  let r;
  try {
   let body = op.body;
   if (op.reauth) {
    try { body = { ...op.body, credential: await reauthenticate(op, c.signal) }; }
    catch (e) {
     if (g !== generation || e.name === 'AbortError') return;
     busy = false; if (opCtl === c) opCtl = null; paintLocks();
     if (e.fail !== undefined) { if (e.fail) setNotice('error', e.fail); return; }
     setNotice('error', '本人確認を始められませんでした。' + FAIL); return;
    }
    setNotice('info', '送信しています。');
   }
   r = await call(op.path, body, c.signal);
  }
  catch (e) {
   if (g !== generation || e.name === 'AbortError') return;
   busy = false; uncertain = op; setNotice('error', UNCERTAIN); return;
  } finally { if (g === generation && opCtl === c) opCtl = null; }
  if (g !== generation) return;
  busy = false; uncertain = null;
  if (r.status === 401) { ctxRef.unauthorized(); return; }
  if (r.status === 200) { finish(op, r); return; }
  const code = codeOf(r);
  if (r.status === 409 && (code === 'version' || code === 'operationId')) {
   conflict = op.scope;
   const box = q(op.scope === 'kind' ? '#mt-form' : '#mt-common-form');
   if (box && !q(op.scope === 'kind' ? '#mt-conflict' : '#mt-common-conflict')) box.append(conflictBox(op.scope));
   setNotice('error', code === 'version' ? CONFLICT_VERSION : CONFLICT_OPERATION);
   q(op.scope === 'kind' ? '#mt-reload-latest' : '#mt-common-reload-latest')?.focus();
   return;
  }
  if (r.status === 429 && code === 'reauth-locked') { setNotice('error', REAUTH_LOCKED); return; }
  if (r.status === 400) {
   if (code === 'reauthentication') { setNotice('error', REAUTH_FAILED); return; }
   if (code === 'template') {
    const list = errorsOf(r);
    const messages = (list && list.length ? list : ['?']).map(e => TEMPLATE_ERRORS[e] ?? 'メール文面を確認してください。');
    setFieldError('kind', [...new Set(messages)]);
    setNotice('error', list?.includes('url-not-allowed') ? URL_SHORT : '保存していません。入力欄の近くの案内を確認してください。');
    (list?.includes('url-not-allowed') ? q('#mt-body') : q('#mt-subject'))?.focus();
    return;
   }
   if (op.scope === 'common' && (code === 'serviceName' || code === 'signature')) { setFieldError('common', [FIELD[code]]); setNotice('error', '保存していません。' + FIELD[code]); return; }
   setNotice('error', '保存していません。' + (code && FIELD[code] ? FIELD[code] : '入力内容を確認してください。')); return;
  }
  setNotice('error', MESSAGE[r.status] ?? '操作を完了できませんでした。時間をおいてお試しください。');
 }
 // 成功（200・形式検査済み）だけを反映する。形式が違えば成功にしない。
 function finish(op, r) {
  if (op.scope === 'kind') {
   if (!isKind(r.json, true) || r.json.kindId !== D?.kindId) { setNotice('error', SHAPE); return; }
   const { replayed, ...view } = r.json;
   D = view; dirtyKind = false; conflict = null;
   if (L) L.items = L.items.map(i => i.kindId === D.kindId ? { kindId: D.kindId, label: D.label, group: D.group, audience: D.audience, timing: D.timing, customized: D.customized, version: D.version, updatedAt: D.updatedAt, valid: D.valid } : i);
   paintList(); paintEditor();
   setNotice('ok', replayed ? '前回と同じ操作の結果を表示しました（二重には反映していません）。' : op.action === 'reset' ? '既定の文面へ戻しました。以後に送るメールは既定の文面です。' : '保存しました。以後に送るメールからこの文面が使われます（送信済みのメールは変わりません）。');
   if (op.action === 'save') closeEditor(); // 保存できたら編集のモーダルを閉じる（結果は一覧の上の表示で伝える）
   else q('#mt-editor-heading')?.focus();
  } else {
   if (!isCommon(r.json, true) || !L) { setNotice('error', SHAPE); return; }
   const { updatedAt, replayed, ...view } = r.json;
   L.common = view; dirtyCommon = false; conflict = null; q('#mt-common-conflict')?.remove(); setFieldError('common', []);
   paintCommon(); paintCommonSummary(); paintLocks();
   setNotice('ok', replayed ? '前回と同じ操作の結果を表示しました（二重には反映していません）。' : op.action === 'reset' ? '署名・サービス名を初期値へ戻しました。' : '署名・サービス名を保存しました。以後に送るメールから使われます（送信済みのメールは変わりません）。');
   if (op.action === 'save') closeCommon(); // 保存できたらモーダルを閉じる
  }
 }

 // ---- 画面の骨格 ----
 function frame(app) {
  const name = el('input', { id: 'mt-common-name', name: 'ServiceName', type: 'text', autocomplete: 'off', spellcheck: 'false', 'aria-describedby': 'mt-common-help mt-common-error mt-common-count' });
  const signature = el('textarea', { id: 'mt-common-signature', name: 'Signature', rows: 3, autocomplete: 'off', spellcheck: 'false', 'aria-describedby': 'mt-common-help mt-common-error mt-common-count' });
  const edited = () => { dirtyCommon = true; setFieldError('common', []); countCommon(); paintLocks(); };
  name.addEventListener('input', edited); signature.addEventListener('input', edited);
  const secs = Array.isArray(ctxRef.sections) ? ctxRef.sections : ['user', 'admin', 'signature'];
  root = el('div', { class: 'preview-page', id: 'mail-templates', 'data-busy': 'false' },
   ctxRef.frame ? null : el('div', { class: 'breadcrumb' }, el('a', { href: '#/', text: 'イベント一覧' }), ' / ', el('a', { href: '#/admin/service', text: 'サービス管理' }), ' / 通知内容の設定'),
   el('section', { class: 'panel', id: 'mt-heading-panel' },
    ctxRef.frame ? null : el('h1', { id: 'mt-heading', text: '通知内容の設定' }),
    el('div', { class: 'notice preview-notice' }, el('p', { text: '参加者・管理者へ送る業務通知メール（演奏登録・解除、代理操作、日次ダイジェスト、開催・準備・開始の通知）の件名と本文を編集できます。登録・パスキー・メールアドレスの変更・アカウント削除などの本人宛のメールも編集できます（リンクつきのメールの保存には、本人確認のやり直しが要ります。復旧用の緊急メールと、メール送信の設定に使うメールは編集できません）。保存や既定へ戻す操作は、確認のあとに反映され、全体の監査履歴に記録されます（文面の内容は記録しません）。プレビューは未対応です。' })),
    el('div', { id: 'mt-status-home' }, el('div', { id: 'mt-status-wrap' }, el('p', { id: 'mt-status', class: 'tiny muted', role: 'status', 'aria-live': 'polite', hidden: true }), el('div', { id: 'mt-retry-area' }))),
    el('p', {}, el('button', { id: 'mt-reload', type: 'button', class: 'compact', text: '最新の一覧に更新', onclick: () => { if (!busy && !askState) loadList(true, false); } })),
    el('dialog', { id: 'mt-confirm', class: 'mt-confirm-dialog', hidden: true, style: 'background:var(--paper)', oncancel: e => { e.preventDefault(); closeAsk(true); } })),
   secs.includes('user') && el('section', { class: 'panel', id: 'mt-section-user' }, el('h2', { text: 'ユーザー向け通知内容' }),
    el('p', { class: 'tiny', text: '参加者・ユーザーへ送るメールの一覧です。種類名を押すと、その文面の編集画面が開きます。' }),
    el('div', { id: 'mt-list-user', class: 'mt-list', 'data-state': 'loading' })),
   secs.includes('admin') && el('section', { class: 'panel', id: 'mt-section-admin' }, el('h2', { text: '管理者向け通知内容' }),
    el('p', { class: 'tiny', text: '管理者へ送るメールの一覧です。種類名を押すと、その文面の編集画面が開きます。' }),
    el('div', { id: 'mt-list-admin', class: 'mt-list', 'data-state': 'loading' })),
   el('dialog', { id: 'mt-editor-dialog', 'aria-labelledby': 'mt-editor-heading', oncancel: e => { e.preventDefault(); requestClose(); } },
    el('div', { id: 'mt-dialog-top' }, el('button', { id: 'mt-close', type: 'button', class: 'compact', text: '閉じる', onclick: requestClose })),
    el('div', { id: 'mt-editor', 'data-state': 'none' })),
   el('dialog', { id: 'mt-common-dialog', 'aria-labelledby': 'mt-common-heading', oncancel: e => { e.preventDefault(); requestCommonClose(); } },
    el('div', { id: 'mt-common-dialog-top' }, el('button', { id: 'mt-common-close', type: 'button', class: 'compact', text: '閉じる', onclick: requestCommonClose })),
    el('div', { id: 'mt-common-panel-body' },
     el('h2', { id: 'mt-common-heading', tabindex: '-1', text: 'メール通知の署名の編集' }),
     el('p', { class: 'tiny', id: 'mt-common-help', text: 'サービス名は件名・本文の {{service_name}} に入ります。署名は、すべてのメールの最後に必ず付きます（文面の編集では外せません）。サービス名は1〜' + NAME_MAX + '字、署名は' + SIGNATURE_MAX + '字以内（空でも構いません。空なら何も付きません）です。{{ }} とURLは使えません。' }),
     el('form', { id: 'mt-common-form', novalidate: true, autocomplete: 'off', onsubmit: e => { e.preventDefault(); startCommonSave(); } },
      el('label', { for: 'mt-common-name' }, el('span', { class: 'compact-caption' }, 'サービス名', el('span', { class: 'field-status required', text: '必須' })), name),
      el('label', { for: 'mt-common-signature' }, el('span', { class: 'compact-caption' }, '署名', el('span', { class: 'field-status', text: '任意' })), signature),
      el('p', { class: 'tiny muted', id: 'mt-common-count', 'aria-live': 'off' }),
      el('div', { class: 'error', id: 'mt-common-error', role: 'alert', hidden: true }),
      el('p', { class: 'actions' },
       el('button', { id: 'mt-common-save', type: 'submit', class: 'primary', text: '保存する' }),
       el('button', { id: 'mt-common-reset', type: 'button', class: 'danger', text: '初期値に戻す', onclick: startCommonReset })),
      el('p', { class: 'tiny muted', id: 'mt-common-dirty', role: 'status' })))),
   secs.includes('signature') && el('section', { class: 'panel', id: 'mt-common-panel' }, el('h2', { text: 'メール通知の署名' }),
    el('p', { class: 'tiny', text: 'すべてのメール通知の最後に必ず付く署名です。サービス名は、件名・本文の {{service_name}} に入ります。' }),
    el('p', { class: 'tiny muted', text: 'ここのサービス名は、メールの文面だけで使う名前です。サイトの設定の「サイト名」（画面の見出しなど）とは別に保存され、変えてもサイト名は変わりません。' }),
    el('dl', { class: 'tiny' }, el('dt', { text: '署名' }), el('dd', { id: 'mt-common-current-signature', style: 'white-space:pre-wrap' }), el('dt', { text: 'サービス名' }), el('dd', { id: 'mt-common-current-name' })),
    el('p', {}, el('button', { id: 'mt-common-edit', type: 'button', class: 'compact', text: '署名を編集する', onclick: openCommon })))
  );
  for (const d of root.querySelectorAll('#mt-editor-dialog, #mt-common-dialog')) Object.assign(d.style, { background: 'var(--paper)', color: 'inherit', width: d.id === 'mt-common-dialog' ? 'min(640px, 96vw)' : 'min(960px, 96vw)', maxHeight: '92vh', overflow: 'auto', boxSizing: 'border-box', padding: '16px' });
  app.replaceChildren(root);
  paintList(); paintEditor(); countCommon(); paintCommonSummary(); paintLocks();
 }

 window.SemMailTemplateView = {
  route,
  // 表示中は、フォーカス復帰などの自動の再読込で入力中の内容を消さない（authentication.js が参照）。
  active: () => shown,
  busy: () => busy,
  reset,
  // ctx: { dateText, isAdmin, unauthorized() }
  render(app, hash, ctx) {
   reset();
   ctxRef = ctx;
   if (!ctx.isAdmin) {
    app.replaceChildren(el('section', { class: 'panel', id: 'mt-forbidden' }, el('h1', { text: 'メール文面を表示できません' }), el('p', { role: 'alert', text: FORBIDDEN }), el('a', { href: '#/', text: 'イベント一覧へ戻る' })));
    ctxRef = null;
    return;
   }
   shown = true;
   frame(app);
   loadList(false, false);
  }
 };
})();
