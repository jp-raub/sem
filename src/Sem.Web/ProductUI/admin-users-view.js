'use strict';
// サービス管理（#/admin/users）のアカウント表（閲覧専用）と、管理者が復旧（認証リセット）を始める操作を、
// 読み取り投影 /api/ui/admin/users と復旧API /api/admin/recovery/*（WP05 PR①）へ接続する（WP05 PR④b）。
// 固定mockの account-management.js のDOM（表・role-tags・account-name・モーダルの fieldset／認証リセットの追加確認）を使い、模擬の保存・ブラウザー保存領域の利用は移植しない。
// 同じ画面の「演奏パートのプリセット」（WP11 PR②）と「プロフィールの追加設問」（WP13 PR④）は、1つの編集モードで下書きにし、プリセット→プロフィール設問の順に別の要求で確定する。
// 全体管理者の権限（WP22 PR②）の編集は、ユーザー一覧ページ（#/admin/accounts、T29 PR-5〜7）だけで行う。このサービス管理の編集モードには権限の下書きを持たない（T29 PR-8で撤去）。
// サービス名・説明（WP22 PR④）は、見出しの直後の「サイトの基本設定」で同じ編集モードの下書きにし（入力のたびにヘッダーへ下書きプレビュー。サーバーへは送らない）、最初に POST /api/ui/site-settings へ確定する。
// サイトのテーマ設定（既定テーマ・テーマ定義・配色の追加。WP22 PR⑥を集約）は、編集モードに入らず、共通設定を開いたとき編集用GETを1回読んで最初から編集でき、下書き（プレビューは SemAppearanceView.preview）が1つ以上あるときだけ枠の中に保存・キャンセルを出し、POST /api/ui/themes へ確定する（ほかの区画の編集モードとは独立）。
// 編集モードの保存順：サイト設定→プリセット→プロフィールの追加設問。サービス全体のPush配信は切り替えられず、VAPID設定の有無の表示だけを「サイトの基本設定」の直後に出す（読取専用）。
// プロフィール編集は未接続、アカウント削除は提供しない。メール・Credential ID・トークン・assertionはDTO・DOM・URL・保存領域・コンソールへ出さず、
// 復旧の操作は下書き・保存／取消の状態に触れない即時操作として扱う（他の未保存設定を確定せず、取消・再読込で取り消さない）。
window.SemAdminUsers=(()=>{
 const $=s=>document.querySelector(s),dialog=()=>$('#dialog');
 const keys=(v,s)=>v!==null&&typeof v==='object'&&!Array.isArray(v)&&Object.keys(v).sort().join(',')===s;
 const id=v=>typeof v==='string'&&v.length>0&&v.length<=128,text=(v,n)=>typeof v==='string'&&v.length<=n,date=v=>v===null||typeof v==='string'&&Number.isFinite(Date.parse(v));
 const STATUSES=['Pending','HostPrepared','EmailConfirmed','Expired','Cancelled','Invalidated'];
 const E={
  fail:'通信できませんでした。接続を確認して、もう一度お試しください。',
  throttled:'操作が多すぎます。しばらく待ってからお試しください。',
  mail:'メール送信が未設定のため、復旧を始められません。サーバーの運用者へ連絡してください。',
  forbidden:'この操作を行う権限がありません。全体管理者の現在権限を確認できませんでした。',
  cancelled:'本人確認を中断しました。端末の確認を完了してから、もう一度お試しください。復旧は始まっていません。',
  unsupported:'この環境ではパスキーを使えません。対応するブラウザー・端末（HTTPS）で開き直してください。復旧は始まっていません。',
  reauth:'管理者本人の確認を完了できませんでした。端末とパスキーを確認して、もう一度お試しください。復旧は始まっていません。',
  target:'この利用者は復旧の対象にできません（条件を満たさない、またはすでに復旧中です。理由はここでは区別できません）。一覧を読み直して確認してください。',
  rejected:'操作を完了できませんでした（再認証が通らなかった、期限が切れた、または対象の状態が変わった可能性があります。理由は区別できません）。復旧は始まっていません。最初からやり直してください。',
  unknown:'結果を確認できませんでした。復旧が始まっている可能性があります。画面を閉じて一覧を読み直し、状態を確認してください。'
 };
 const supported=()=>isSecureContext&&!!window.PublicKeyCredential&&typeof PublicKeyCredential.parseRequestOptionsFromJSON==='function';
 let env=null,gen=0,controller=null,flow=null,notice='';
 // 演奏パートのプリセットの状態（編集モードの下書き・保存の状態）と、その編集モーダル。
 let noticeFreeze=false,noticeShown='',site=null,pmodal=null,presetNotice='',questionNotice='',siteNotice='',themeNotice='',themeError='',enterController=null,previewFn=null,siteTip=null,suppressUntil=0,helpCatalogue=null,helpTip=null;

 // ---- 読み取り投影 ----
 function valid(v){
  if(!keys(v,'actorId,more,page,siteName,users')||!id(v.actorId)||!text(v.siteName,2000)||!Number.isInteger(v.page)||v.page<0||typeof v.more!=='boolean'||!Array.isArray(v.users)||v.users.length>100)return false;
  const seen=new Set();
  return v.users.every(u=>{
   if(!keys(u,'canRecover,displayName,emailConfirmed,enabled,eventAdmin,id,isAdmin,lastLoginAt,privileged,recovery,registeredAt,self')||!id(u.id)||seen.has(u.id)||!text(u.displayName,2000)||!date(u.lastLoginAt)||!date(u.registeredAt))return false;seen.add(u.id);
   if(!['canRecover','emailConfirmed','enabled','eventAdmin','isAdmin','privileged','self'].every(k=>typeof u[k]==='boolean'))return false;
   // 自分自身・特権アカウントは復旧の対象にならない（サーバーも拒否するが、表示でも矛盾を受け入れない）。
   if(u.self!==(u.id===v.actorId)||u.canRecover&&(u.self||u.privileged||!u.emailConfirmed))return false;
   const r=u.recovery;
   return r===null||keys(r,'emailConfirmed,expiresAt,mode,operationId,status')&&id(r.operationId)&&['Administrator','HostEmergency'].includes(r.mode)&&STATUSES.includes(r.status)&&date(r.expiresAt)&&typeof r.emailConfirmed==='boolean';
  });
 }
 async function read(page,signal,actor){
  const r=await fetch('/api/ui/admin/users'+(page?'/page/'+page:''),{cache:'no-store',credentials:'same-origin',signal});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok)throw Error('admin-users');
  const t=await r.text();if(t.length>1048576)throw Error('admin-users');
  const v=JSON.parse(t);if(!valid(v)||v.actorId!==actor||v.page!==page)throw Error('admin-users');
  return v;
 }

 // ---- 表 ----
 // eff＝下書きを含む現在の全体管理者か（未指定は保存済みの値）、draft＝下書きで変更した行か。
 function tags(u,esc,eff,draft){const admin=eff===undefined?u.isAdmin:eff;return `${u.privileged?'<span class="badge">特権アカウント</span> ':''}${admin?'<span class="badge">全体管理者</span> ':''}${draft?`<span class="badge" data-role-draft="${admin?'grant':'revoke'}">${admin?'権限付与（下書き）':'権限解除（下書き）'}</span> `:''}${u.eventAdmin?'<span class="badge">イベント管理者</span> ':''}<span class="badge">ユーザー</span>`;}
 function rowsHtml(users){
  const {esc,dateText}=env;
  return users.map(u=>`<tr data-account-row="${esc(u.id)}"><td><button type="button" class="account-name" id="account-open-${esc(u.id)}" data-account-id="${esc(u.id)}" title="${esc(u.displayName||'')}" style="display:inline-block;max-width:10em;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;vertical-align:bottom">${esc(u.displayName||'（表示名なし）')}</button></td><td><div class="role-tags">${tags(u,esc)}</div></td><td>${u.registeredAt?esc(dateText(u.registeredAt)):'不明'}</td><td>${u.lastLoginAt?esc(dateText(u.lastLoginAt)):'不明'}</td></tr>`).join('');
 }
 function panel(v){
  const {esc}=env;
  const rows=rowsHtml(v.users);
  return `<section class="panel admin-users" id="admin-users"><h2>ユーザー一覧</h2><p class="tiny muted">表示名からプロフィール（閲覧専用）・権限・認証の復旧を確認できます。登録日時は登録完了の記録、最終ログイン日時は認証成功の記録に基づき、記録がない場合は「不明」と表示します（推測で補いません）。全体管理者の権限は「✎ サービス設定を編集」の編集モードで下書きにし、「変更を保存」で確定します。他の人のプロフィールの編集は提供しません（本人だけが自分のプロフィールを編集できます）。アカウントの削除は、本人の申請を「承認待ちボックス」で承認して行います（この画面では直接削除しません）。</p>${notice?`<p id="admin-users-notice" class="notice" role="status">${esc(notice)}</p>`:''}<p class="mobile-hint">表は左右にスクロールできます →</p><div class="table-wrap"><table class="account-table"><thead><tr><th>表示名</th><th>権限</th><th>登録日時</th><th>最終ログイン日時</th></tr></thead><tbody>${rows}</tbody></table></div>${v.users.length===0?'<p>表示できるアカウントはありません。</p>':''}${v.page>0||v.more?`<div class="actions"><button type="button" id="admin-users-prev" ${v.page===0?'disabled':''}>前の100件</button><button type="button" id="admin-users-next" ${!v.more?'disabled':''}>次の100件</button></div><p class="tiny muted">${v.page+1}ページ目・100件まで。</p>`:''}</section>`;
 }
 function failedPanel(){return '<section class="panel admin-users" id="admin-users"><h2>ユーザー一覧</h2><p role="alert">アカウント一覧を表示できません。全体管理者の現在権限・保存済み記録・通信を確認できません。0件という意味ではありません。</p><button type="button" id="retry-admin-users">再読み込み</button></section>';}
 // authentication.js の loadAdministration から、招待台帳の描画の直後に呼ぶ。アカウント表・プリセット区画の失敗で招待台帳を消さない。
 // presets は {presets,version}（読取失敗は presetsFailed）、questions は {questions,version}（読取失敗は questionsFailed）。編集モード中は読み直さず（渡さず）、下書きを保つ。
 function mount({app,v,failed,view,esc,dateText,actor,page,setPage,reload,unauthorized,preview,siteSettings,siteSettingsFailed,pushService,pushServiceFailed,presets,presetsFailed,questions,questionsFailed}){
  env={app,esc,dateText,actor,page,setPage,reload,unauthorized,users:!failed&&v?v.users:[]};previewFn=typeof preview==='function'?preview:null;
  const anchor=app.querySelector('#unconnected-scope');if(!anchor)return;
  anchor.insertAdjacentHTML('afterend','<section class="panel" id="admin-users-moved"'+(view?' hidden':'')+'><h2>ユーザー一覧</h2><p>アカウントの一覧・権限の変更・認証の復旧は、メニューの「ユーザー一覧」に移りました。</p><p><a href="#/admin/accounts" id="open-admin-accounts">ユーザー一覧を開く</a></p></section>');notice='';
  mountSite(app,presets,presetsFailed,questions,questionsFailed,siteSettings,siteSettingsFailed,pushService,pushServiceFailed,view||null);
 }

 // ユーザー一覧ページ（#/admin/accounts。T29 PR-5）：サービス管理と同じ表・行のモーダル（プロフィール閲覧・認証の復旧の開始）を、サービス管理とは別の画面へ描く。
 // 権限の付与・解除は、表示名を押して開くユーザーの画面（モーダル）だけで行う。一覧に編集ボタンは置かない。
 let acctNotice='';
 function mountAccounts({app,v,failed,esc,dateText,actor,page,setPage,reload,unauthorized}){
  env={app,esc,dateText,actor,page,setPage,reload,unauthorized,users:!failed&&v?v.users:[]};notice=acctNotice;acctNotice='';
  const slot=app.querySelector('#admin-accounts-slot');if(!slot)return;
  slot.innerHTML=failed||!v?failedPanel():panel(v).replace('全体管理者の権限は「✎ サービス設定を編集」の編集モードで下書きにし、「変更を保存」で確定します。','全体管理者の権限は、表示名を押して開く画面で付与・解除します。');
  slot.querySelector('#retry-admin-users')?.addEventListener('click',()=>reload());
  bindAccounts(slot);
  const prev=slot.querySelector('#admin-users-prev'),next=slot.querySelector('#admin-users-next');
  if(prev)prev.onclick=()=>{setPage(v.page-1);reload();};if(next)next.onclick=()=>{setPage(v.page+1);reload();};
 }

 function acctState(u){
  if(u.privileged)return {can:false,reason:'特権アカウントは全体管理権限の解除・付与ができません（サーバーの運用者の手順で管理します）。'};
  const why=u.isAdmin?'':grantReason(u);
  return why?{can:false,reason:why}:{can:true,reason:''};
 }
 const accountsEditing=()=>false; // 一覧に権限の編集モードは無い（権限の付与・解除は、表示名を押して開くユーザーの画面だけ。2026-12-30 指示）
 function bindAccounts(root){root.querySelectorAll('[data-account-id]').forEach(b=>{b.onclick=()=>open(b.dataset.accountId,b);});}

 // ---- 演奏パートのプリセット（WP11 PR②） ----
 const CAT={Sing:'声パート',Play:'楽器パート'},PRESET_MAX=50;
 // 項目別の固定文言（サーバーの検証コード name・duplicate・category・count・presetId・body と対応。入力値は含めない）。
 const PF={
  name:'パート名は1〜40字で入力してください（< > & " \' | と改行・制御文字は使えません）。',
  duplicate:'パート名が重複しています（大文字・小文字の違いは同じ名前として扱います）。',
  category:'分類は「声パート」「楽器パート」から選んでください。',
  count:'プリセットは50件までです。',
  presetId:'削除された、または存在しないプリセットが含まれています。「最新を読み込む」で確認してください。',
  body:'入力内容を確認してください。',operationId:'入力内容を確認してください。',version:'入力内容を確認してください。'
 };
 const LONE=/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/;
 const nameOk=t=>t.length>=1&&t.length<=40&&!/[<>&"'|\r\n]/.test(t)&&!/[\u0000-\u001f\u007f-\u009f]/.test(t)&&!LONE.test(t);
 const attr=k=>String(k).replace(/["\\]/g,'\\$&');
 const norm=t=>t.trim().toUpperCase();
 const uuid=()=>crypto.randomUUID?crypto.randomUUID():'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g,c=>{const r=crypto.getRandomValues(new Uint8Array(1))[0]&15;return (c==='x'?r:(r&3|8)).toString(16);});
 const qfresh=()=>({base:null,failed:false,draft:null,deleted:[],seq:0,unknown:false,pending:null,conflict:false});
   const sfresh=()=>({base:null,failed:false,draft:null,unknown:false,pending:null,conflict:false,errors:{},confirming:false,confirmed:false});
 const fresh=()=>({base:null,failed:false,editing:false,scope:null,entering:false,draft:null,seq:0,busy:false,unknown:false,pending:null,conflict:false,note:null,ss:sfresh(),th:tfresh(),ps:{base:null,failed:false},q:qfresh()});
 const toDraft=list=>list.map(p=>({key:p.id,id:p.id,name:p.name,category:p.category,orig:{name:p.name,category:p.category}}));
 const wire=d=>d.map(x=>({id:x.id,name:x.name.trim(),category:x.category}));
 const baseWire=b=>b.presets.map(x=>({id:x.id,name:x.name,category:x.category}));
 const SCOPE_LABEL={ss:'サイトの基本設定',pr:'演奏パート',q:'プロフィールの追加設問',all:'サービス設定すべて'};
 // 区画ごとの編集の入口。編集中でない・その区画が読めているときだけ出す（編集は同時に1つの区画だけ）。
 function beginBtn(k){const ok={ss:site?.ss&&!site.ss.failed&&site.ss.base,pr:site&&!site.failed&&site.base,q:site?.q&&!site.q.failed&&site.q.base}[k];if(true||!site||site.editing||!ok)return '';return `<button type="button" class="compact begin-section" data-begin="${k}" aria-label="${SCOPE_LABEL[k]}を編集">✎ 編集</button>`;}
 const dirty=()=>!!site?.draft&&JSON.stringify(wire(site.draft))!==JSON.stringify(baseWire(site.base));
 // 最初から編集できるため、「編集中」と数えるのは、未保存の変更・保存の途中・結果不明・入力中のときだけ。
 const siteHeld=()=>!!site?.editing&&(site.busy||site.entering||!!site.pending||anyUnknown()||!!site.note||ssDirty()||dirty()||qDirty()||site.ss.confirming||site.ss.pending||site.q.pending||!!env?.app?.contains(document.activeElement?.closest?.('input,textarea,select')||null));
 const anyUnknown=()=>!!site&&(site.unknown||site.ss.unknown||site.q.unknown);
 const locked=()=>!!site&&(site.busy||anyUnknown());
 // 保存前の事前検査（サーバーが最終判断）。問題が無ければ空文字。
 function listError(d){
  if(d.length>PRESET_MAX)return 'count';
  if(!d.every(x=>nameOk(x.name.trim())))return 'name';
  if(!d.every(x=>x.category==='Sing'||x.category==='Play'))return 'category';
  return new Set(d.map(x=>norm(x.name))).size===d.length?'':'duplicate';
 }
 async function readPresets(signal){
  const r=await fetch('/api/ui/event-creation/editor',{cache:'no-store',credentials:'same-origin',signal});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok)throw Error('presets');
  const t=await r.text();if(t.length>1048576)throw Error('presets');
  const v=JSON.parse(t);if(!window.SemEventView.createValid(v))throw Error('presets');
  return {presets:v.presets.map(p=>({id:p.id,name:p.name,category:p.category})),version:v.version};
 }
 function presetRows(list,editing,lock){
  const {esc}=env;
  return list.map((p,i)=>{
   if(!editing)return `<tr><td>${esc(p.name)}</td><td>${CAT[p.category]}</td></tr>`;
   const move=(d,t,off)=>`<button type="button" data-definition-move="${i},${d}" class="compact" ${off||lock?'disabled':''}>${t}</button>`;
   return `<tr data-order-id="${esc(p.key)}"><td><button type="button" class="order-grip" title="ドラッグで並び替え。上下ボタンも利用できます" aria-label="ドラッグして並び替え" ${lock?'disabled':'draggable="true"'}>⠿</button><span class="preset-name-edit" ${lock?'aria-disabled="true"':'tabindex="0" role="button"'}>${esc(p.name)}</span></td><td>${CAT[p.category]}</td><td><div class="actions">${move(-1,'↑',i===0)}${move(1,'↓',i===list.length-1)}</div></td></tr>`;
  }).join('');
 }
 // 固定mock（definitions.js・preset-refinement.js・management.js）の最終DOMと同じ骨格。通知・競合時の「最新を読み込む」・0件の案内だけを製品側で足す。
 function presetPanel(){
  const {esc}=env,s=site,editing=s.editing&&!!s.draft,lock=locked(),list=editing?s.draft:s.base.presets;
  return `<section class="panel" id="admin-presets"><h2>演奏パート</h2>${beginBtn('pr')}<p class="tiny muted">イベント作成時にコピーされます。変更しても既存イベントの定義は変わりません。</p>${presetNotice?`<p id="admin-presets-notice" class="notice" role="status">${esc(presetNotice)}</p>`:''}${editing&&s.conflict?`<div class="actions"><button type="button" id="preset-reload" class="compact" ${lock?'disabled':''}>最新を読み込む</button></div>`:''}${editing?`<button id="add-part-definition" class="primary" type="button" ${lock?'disabled':''}>＋ 演奏パートを追加</button>`:''}<div class="table-wrap"><table><thead><tr><th>パート名</th><th>分類</th>${editing?'<th>操作</th>':''}</tr></thead><tbody>${presetRows(list,editing,lock)}</tbody></table></div>${list.length===0?'<p class="tiny muted" id="admin-presets-empty">プリセットはありません（イベントは追加パートだけでも作成できます）。</p>':''}</section>`;
 }
 const presetFailedPanel=()=>`<section class="panel" id="admin-presets"><h2>演奏パート</h2>${presetNotice?`<p id="admin-presets-notice" class="notice" role="status">${env.esc(presetNotice)}</p>`:''}<p role="alert">プリセットを表示できません。全体管理者の現在権限・保存済み記録・通信を確認できません。0件という意味ではありません。</p><button type="button" id="retry-admin-presets">再読み込み</button></section>`;
 // 画面（view）ごとに出す区画。共通設定・イベントプリセット設定・通知設定の3ページに分ける（view無しは従来の1ページ）。
 const VIEW_PANELS={common:['#admin-site-settings','#site-digest-frame','#site-retention-frame','#admin-profile-questions','#admin-site-theme'],presets:['#admin-presets'],notifications:['#admin-push-service']};
 const ALL_PANELS=[...new Set(Object.values(VIEW_PANELS).flat())];
 function mountSite(app,presets,presetsFailed,questions,questionsFailed,siteSettings,siteSettingsFailed,pushService,pushServiceFailed,view){
  if(!site)site=fresh();
  site.view=view||null;site.leaving=false;
  /* 最初から編集できるため、変更がなく・操作中でもないときの自動再取得は、下書きを作り直して他の人の変更を反映する。 */
  if(site.editing&&!site.busy&&!site.pending&&!site.entering&&!anyUnknown()&&!site.conflict&&!site.ss.conflict&&!site.q.conflict&&!site.ss.pending&&!site.q.pending&&!site.ss.confirming&&!site.note&&!ssDirty()&&!dirty()&&!qDirty()&&!dialog().open&&!env?.app?.contains(document.activeElement?.closest?.('input,textarea,select')||null)){
   site.editing=false;site.scope=null;site.draft=null;site.ss.draft=null;site.q.draft=null;site.q.deleted=[];document.querySelector('.edit-bar')?.remove();
  }
  if(!site.editing){
   const t=site.ss;t.base=siteSettings||null;t.failed=siteSettingsFailed===true||!siteSettings;t.draft=null;t.errors={};t.conflict=false;t.pending=null;
   site.ps={base:pushService||null,failed:pushServiceFailed===true||!pushService};
   site.base=presets||null;site.failed=presetsFailed===true||!presets;site.draft=null;
   const q=site.q;q.base=questions||null;q.failed=questionsFailed===true||!questions;q.draft=null;q.deleted=[];
  }
  const users=app.querySelector('#admin-users-moved');if(!users)return;
  for(const sel of [...ALL_PANELS,'#admin-delivery-failures','#admin-push-service'])app.querySelectorAll(sel).forEach(e=>e.remove());
  users.insertAdjacentHTML('afterend',(site.failed?presetFailedPanel():presetPanel())+(site.q.failed?questionFailedPanel():questionPanel()));
  const heading=app.querySelector('.heading');
  /* サイトの基本設定は固定mockと同じく見出しの直後。 */
  heading?.insertAdjacentHTML('afterend',site.ss.failed?siteFailedPanel():sitePanel());
  /* サービス全体のPush配信の状態（読取専用）は、サイトの基本設定の直後。 */
  (app.querySelector('#site-retention-frame')||app.querySelector('#admin-site-settings'))?.insertAdjacentHTML('afterend',site.ps.failed?psFailedPanel():psPanel());
  /* 送信の失敗（読み取りだけ）は、Push配信の状態の直後。読み込みはこの節だけが行い、自動更新では60秒以内なら読み直さない。 */
  app.querySelector('#admin-push-service')?.insertAdjacentHTML('afterend',dfPanel());
  /* サイトのテーマ設定（既定テーマ・テーマ定義・配色の追加を1枠にまとめる）は、追加設問の直後。編集モードに入らず、最初から編集できる。 */
  app.querySelector('#admin-profile-questions')?.insertAdjacentHTML('afterend',themePanel());
  /* 通知（保存しました等）は、描画のたびに消すと、保存直後の読み直しに自動更新などの再描画が重なったとき、見られる前に消える。
     同じ内容が2回続けて描かれたあとの描画で消す（表示を始めてからの消え方は、次の自動更新までという今の仕様のまま）。 */
  const shown=[presetNotice,questionNotice,siteNotice,themeNotice,themeError].join('\u0000');
  if(noticeFreeze){/* 自動で編集に入る描き直しは、通知の表示回数に数えない */}else if(shown.replace(/\u0000/g,'')===''||shown===noticeShown){presetNotice='';questionNotice='';siteNotice='';themeNotice='';themeError='';noticeShown='';}else noticeShown=shown;
  if(view){const keep=VIEW_PANELS[view]||[];for(const sel of [...ALL_PANELS,'#admin-delivery-failures'])if(!keep.includes(sel))app.querySelector(sel)?.remove();}
  if(app.querySelector('#admin-delivery-failures')){dfBind();dfLoad(false);}
  app.querySelector('#retry-admin-site-settings')?.addEventListener('click',()=>env.reload());
  app.querySelector('#retry-admin-push-service')?.addEventListener('click',()=>env.reload());
  app.querySelector('#retry-admin-presets')?.addEventListener('click',()=>env.reload());
  app.querySelector('#retry-admin-profile-questions')?.addEventListener('click',()=>env.reload());
  bindPresets();bindQuestions();bindSite();bindThemes();
  if(app.querySelector('#admin-site-theme')){if(!site.th.draft&&!site.th.loading&&!site.th.failed)themeLoad();else themePreview();}
  if(site.editing){mountBar();lockOthers();paintBar();previewNow();}
  else{
   document.querySelectorAll('#begin-site').forEach(b=>b.remove());
   // 最初から編集できる（2026-12-28 指示）。編集の入口のボタンは出さず、読み込めた区画の下書きを自動で作る。保存・取消は、変更があるときだけ出す。
   const auto=(view===null||view===undefined)&&!site.failed&&!site.q.failed&&!site.ss.failed&&heading||view==='common'&&!site.q.failed&&!site.ss.failed&&heading?'all':view==='presets'&&!site.failed&&heading?'pr':null;
   if(auto&&!site.leaving)setTimeout(()=>{if(site&&!site.editing&&!site.entering)enter(auto,true);},0);
   bindBegin();
  }
 }
 function bindBegin(){document.querySelectorAll('[data-begin]').forEach(b=>{b.onclick=()=>enter(b.dataset.begin);});}
 function bindPresets(){
  const root=$('#admin-presets');if(!root||!site?.editing||!site.draft)return;
  $('#add-part-definition').onclick=()=>openPreset(null);
  const reload=$('#preset-reload');if(reload)reload.onclick=reloadLatest;
  const rows=[...root.querySelectorAll('tbody tr[data-order-id]')];
  rows.forEach(tr=>{
   const key=tr.dataset.orderId,name=tr.querySelector('.preset-name-edit'),grip=tr.querySelector('.order-grip');
   tr.addEventListener('dragstart',()=>{suppressUntil=Date.now()+800;});tr.addEventListener('dragend',()=>{suppressUntil=Date.now()+300;});
   if(locked())return;
   name.onclick=()=>{if(Date.now()<suppressUntil)return;openPreset(key,name);};
   name.onkeydown=ev=>{if(ev.key==='Enter'||ev.key===' '){ev.preventDefault();name.onclick();}};
   let touch=false;
   grip.ondragstart=ev=>{ev.dataTransfer.setData('application/sem-order',JSON.stringify({kind:'preset',id:key}));ev.dataTransfer.effectAllowed='move';};
   tr.ondragover=ev=>{ev.preventDefault();tr.classList.add('order-target');};
   tr.ondragleave=()=>tr.classList.remove('order-target');
   tr.ondrop=ev=>{ev.preventDefault();tr.classList.remove('order-target');try{const data=JSON.parse(ev.dataTransfer.getData('application/sem-order'));if(data.kind==='preset')moveTo(data.id,key);}catch{/* 別の種類のドラッグは無視する */}};
   grip.onpointerdown=ev=>{if(ev.pointerType!=='touch')return;touch=true;grip.setPointerCapture(ev.pointerId);};
   grip.onpointerup=ev=>{if(!touch)return;touch=false;const target=document.elementFromPoint(ev.clientX,ev.clientY)?.closest('[data-order-id]');if(target&&rows.includes(target))moveTo(key,target.dataset.orderId);};
  });
  root.querySelectorAll('[data-definition-move]').forEach(b=>{b.onclick=()=>{const [i,n]=b.dataset.definitionMove.split(',').map(Number);const key=site.draft[i]?.key;if(key)moveBy(key,n);};});
 }
 // 区画（プリセット・プロフィールの追加設問）を、現在の状態で描き直す。
 function replacePanels(){
  for(const [sel,html] of [['#admin-site-settings',sitePanel],['#admin-presets',presetPanel],['#admin-profile-questions',questionPanel],['#admin-site-theme',themePanel]]){
   if(noticeFreeze&&sel==='#admin-site-theme')continue; // 自動で編集に入るときは、独立したテーマ枠（通知を含む）を描き直さない
   const old=$(sel);if(!old||sel==='#admin-site-settings'&&(site.ss.failed||!site.ss.base))continue;const t=document.createElement('template');t.innerHTML=html();if(sel==='#admin-site-settings')document.querySelectorAll('#site-digest-frame,#site-retention-frame').forEach(e=>e.remove());old.replaceWith(...t.content.children);
  }
  bindPresets();bindQuestions();bindSite();bindThemes();bindBegin();
 }
 // 下書きの変更後に、区画と編集barを描き直す。focus は描き直し後に戻す先のセレクター。
 function sync(focus){
  if(!site?.editing)return;
  if(!$('#admin-presets,#admin-site-settings,#admin-profile-questions,#admin-site-theme'))return;
  replacePanels();paintBar();themePreview();
  if(focus)document.querySelector(focus)?.focus({preventScroll:true});
 }
 const IDLE='サービス名・説明の入力、任意通知のPush配信のON/OFF、プリセット・プロフィールの追加設問の追加・改名・使用停止・削除・並び替えは下書きです。「変更を保存」で、サイト設定、Push配信、プリセット、プロフィールの追加設問の順に確定します。招待の緊急失効などは招待管理で行います。';
 function mountBar(){
  if(document.querySelector('.edit-bar'))return;
  const bar=document.createElement('div');bar.className='edit-bar float-save';
  bar.innerHTML='<div><strong>保存</strong><span id="dirty-label"></span><small id="edit-status" role="status"></small></div><div class="actions"><button type="button" id="cancel-edit">キャンセル</button><button type="button" id="commit-edit" class="primary" disabled>変更を保存</button></div>';
  env.app.prepend(bar);$('#cancel-edit').onclick=cancelEdit;$('#commit-edit').onclick=commit;
 }
 function paintBar(){
  const s=site,label=$('#dirty-label'),commit=$('#commit-edit'),cancel=$('#cancel-edit'),status=$('#edit-status');
  if(!s?.editing||!label||!commit)return;
  const dirtyParts=[ssDirty()&&'サイト設定',dirty()&&'プリセット',qDirty()&&'プロフィールの追加設問'].filter(Boolean),unknown=anyUnknown();
  label.textContent=s.busy?'保存しています':unknown?'保存結果を確認できていません':dirtyParts.length?dirtyParts.join('・')+'に未保存の変更があります':'変更はありません';
  commit.disabled=!(dirtyParts.length||unknown)||s.busy;commit.textContent=unknown?'保存結果を確認する':'変更を保存';cancel.disabled=s.busy;
  if(dirtyParts.length&&(siteNotice||presetNotice||questionNotice)){siteNotice='';presetNotice='';questionNotice='';noticeShown='';document.querySelectorAll('#admin-site-settings-notice,#admin-presets-notice,#admin-profile-questions-notice').forEach(n=>n.remove());} // 新しい変更を始めたら、前の保存の通知は消す
  const barEl=document.querySelector('.edit-bar');if(barEl){barEl.hidden=false;barEl.style.display='';} // 保存ボタンは変更の有無に関わらず右下に常に出し、押せるのは変更があるときだけ（2026-12-30 指示）
  status.hidden=!s.note;status.textContent=s.note?s.note.text:IDLE;status.setAttribute('role',s.note?.error?'alert':'status');
 }
 // 編集モード中は、サイト設定・テーマ・プリセット・プロフィールの追加設問以外の操作（招待台帳）を無効にし、未接続の範囲を明示する。
 function lockOthers(){
  const root=env.app;
  root.querySelectorAll('.invitation-admin-ledger button,#admin-invitations-prev,#admin-invitations-next').forEach(b=>{b.disabled=true;b.dataset.editLocked='1';});
  const scope=root.querySelector('#unconnected-scope');
  if(scope&&!scope.querySelector('#edit-unconnected'))scope.insertAdjacentHTML('beforeend','<p class="tiny muted" id="edit-unconnected" role="status">編集モードの間は、サービス名・説明・任意通知のPush配信・プリセット・プロフィールの追加設問だけを下書きにできます。招待台帳の操作は、保存またはキャンセルで編集モードを終えるまで無効です。招待の緊急失効などは招待管理で行います。</p>');
 }
 // 編集モードに入る。テーマの編集用GETと本人の編集用GETを、ここで1回だけ読む（失敗したら入らない）。
 async function enter(scope,auto){
  const s=site;
  const need={ss:()=>s.ss.failed||!s.ss.base,pr:()=>s.failed||!s.base,q:()=>s.q.failed||!s.q.base,all:()=>(!s.view&&(s.failed||!s.base))||s.q.failed||!s.q.base||s.ss.failed||!s.ss.base}[scope];
  if(!s||!need||s.editing||s.entering||need()||dialog().open)return;
  s.entering=true;s.scope=scope;document.querySelectorAll('[data-begin],#begin-site').forEach(b=>{b.disabled=true;});
  const controller=enterController=new AbortController();
  if(site!==s||enterController!==controller||s.editing||dialog().open){if(site===s&&enterController===controller){enterController=null;s.entering=false;s.scope=null;again();}return;}
  enterController=null;s.entering=false;
  // 編集する区画の下書きだけを作る（他の区画は読取のまま）。
  Object.assign(s,{editing:true,draft:null,note:null,unknown:false,conflict:false,pending:null,busy:false});if(!auto){presetNotice='';questionNotice='';siteNotice='';themeNotice='';themeError='';noticeShown='';}
  if(scope==='pr'||scope==='all'&&!s.view)s.draft=toDraft(s.base.presets);
  if(scope==='ss'||scope==='all')Object.assign(s.ss,{draft:{name:s.ss.base.name,description:s.ss.base.description,days:String(s.ss.base.deliveryRetentionDays),hour:String(s.ss.base.dailyDigestHourJst),minute:String(s.ss.base.dailyDigestMinuteJst)},unknown:false,conflict:false,pending:null,errors:{},confirming:false,confirmed:false});
  if(scope==='q'||scope==='all')Object.assign(s.q,{draft:toQDraft(s.q.base.questions),deleted:[],unknown:false,conflict:false,pending:null});
  $('#begin-site')?.remove();mountBar();lockOthers();noticeFreeze=!!auto;try{sync(auto?null:{ss:'#site-name',pr:'#add-part-definition',q:'#add-profile-question',all:'#site-name'}[scope]);}finally{noticeFreeze=false;}previewNow();
 }
 // 編集モードを終える。下書きを捨て、最新の保存済みの内容を読み直す（reload が全体を描き直す）。
 function leave(){
  if(!site)return;site.leaving=true;site.editing=false;site.scope=null;site.draft=null;site.pending=null;site.unknown=false;site.conflict=false;site.note=null;
  Object.assign(site.q,{draft:null,deleted:[],pending:null,unknown:false,conflict:false});
  Object.assign(site.ss,{draft:null,unknown:false,conflict:false,pending:null,errors:{},confirming:false,confirmed:false});previewFn?.(null,site.ss.base); // 下書きのプレビューを確定値へ戻す
  document.querySelector('.edit-bar')?.remove();
  if(site.base&&site.q.base)replacePanels();
  env?.reload();
 }
 function cancelEdit(){
  if(!site?.editing||site.busy)return;
  if(anyUnknown()){const m='キャンセルしました。直前の保存の結果は確認できていません。表示は最新の保存済みの内容です。';if(site.view&&site.view!=='presets')siteNotice=m;else presetNotice=m;}
  leave();
 }

 // ---- 下書きの操作 ----
 function moveBy(key,n){
  const d=site.draft,i=d.findIndex(x=>x.key===key),j=i+n;if(i<0||j<0||j>=d.length||locked())return;
  [d[i],d[j]]=[d[j],d[i]];site.note=null;
  const row=`[data-order-id="${attr(key)}"]`,q=`${row} [data-definition-move$=",${n}"]`,other=`${row} [data-definition-move]`;
  sync(null);(document.querySelector(q+':not([disabled])')||document.querySelector(other))?.focus({preventScroll:true});
 }
 function moveTo(from,target){
  const d=site?.draft;if(!d||locked())return;const a=d.findIndex(x=>x.key===from),b=d.findIndex(x=>x.key===target);if(a<0||b<0||a===b)return;
  const [row]=d.splice(a,1);d.splice(b,0,row);site.note=null;sync(null);
 }
 function itemError(name,category,self){
  const t=name.trim(),d=site.draft;
  if(!nameOk(t))return PF.name;
  if(category!=='Sing'&&category!=='Play')return PF.category;
  if(d.some(x=>x.key!==self&&norm(x.name)===norm(t)))return PF.duplicate;
  if(!self&&d.length>=PRESET_MAX)return PF.count;
  return '';
 }
 // 入力説明は固定の外部日本語JSON（part.name・part.category）。
 function bindHelp(root){
  helpCatalogue??=fetch('/field-help.ja.json',{cache:'no-store',credentials:'same-origin'}).then(r=>r.ok?r.json():{}).catch(()=>({}));
  const m=pmodal;
  for(const hint of root.querySelectorAll('.field-help')){
   helpCatalogue.then(c=>{if(pmodal!==m||!hint.isConnected)return;const t=c[hint.dataset.helpKey];hint.querySelector('.help-text').textContent=typeof t==='string'?t:'';});
   const b=hint.querySelector('button'),hide=()=>{helpTip?.remove();helpTip=null;b.removeAttribute('aria-describedby');};
   const show=()=>{hide();const text=hint.querySelector('.help-text').textContent;if(!text)return;helpTip=document.createElement('div');helpTip.className='help-float';helpTip.id='preset-field-help';helpTip.setAttribute('role','tooltip');helpTip.textContent=text;dialog().append(helpTip);const r=b.getBoundingClientRect(),t=helpTip.getBoundingClientRect();helpTip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';helpTip.style.top=Math.max(8,Math.min(r.bottom+8,innerHeight-t.height-8))+'px';b.setAttribute('aria-describedby','preset-field-help');};
   b.onclick=e=>{e.preventDefault();show();};b.onfocus=show;b.onmouseenter=show;b.onblur=hide;b.onmouseleave=hide;
  }
 }
 const field=(name,required,key,html)=>`<label data-field-extra="" data-explicit-required="false"><span class="compact-caption">${name}<span class="field-status${required?' required':''}">${required?'必須':'任意'}</span></span><span class="field-help" data-help-key="${key}"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span>${html}</label>`;
 function presetForm(item){
  const {esc}=env,cat=item?.category||'Sing';
  return field('パート名',true,'part.name',`<input name="name" maxlength="40" required value="${esc(item?.name||'')}">`)
   +field('分類',false,'part.category',`<select name="category"><option value="Sing" ${cat==='Sing'?'selected':''}>${CAT.Sing}</option><option value="Play" ${cat==='Play'?'selected':''}>${CAT.Play}</option></select>`)
   +'<p class="tiny muted">プリセットの変更は、これから作成するイベントにだけ反映します。既存イベントのパート定義は変更しません。最後の「変更を保存」で確定します。</p>';
 }
 function openPreset(key,origin){
  const d=dialog();if(!site?.editing||locked()||d.open||flow||pmodal)return;
  const item=key?site.draft.find(x=>x.key===key):null;if(key&&!item)return;
  pmodal={kind:'preset',key,stage:'edit',origin:origin||$('#add-part-definition'),done:null};
  d.dataset.adminUsersEditor='true';
  chrome(item?'演奏パートを編集':'演奏パートを追加',presetForm(item),'下書きに反映',true);
  if(item)$('#dialog-body').insertAdjacentHTML('beforeend','<div class="row-delete-area"><button type="button" id="delete-preset-in-modal" class="danger">このプリセットを削除</button><p class="tiny muted">変更は新規イベント用です。既存イベントのパート定義は変更しません。最後の保存で確定します。</p></div>');
  bindHelp($('#dialog-body'));
  const del=$('#delete-preset-in-modal');if(del)del.onclick=()=>toDelete(item);
  d.showModal();$('#dialog-body [name=name]').focus();
 }
 function toDelete(item){
  if(!pmodal)return;pmodal.stage='delete';helpTip?.remove();helpTip=null;
  chrome('演奏パートを削除',`<p>${env.esc(item.name)}を定義から削除しますか？</p>`,'下書きで削除',true);
 }
 function presetSubmit(){
  const m=pmodal;if(!m)return;
  if(!site?.editing||locked()){dialog().close();return;}
  if(m.stage==='delete'){
   const i=site.draft.findIndex(x=>x.key===m.key);if(i>=0)site.draft.splice(i,1);site.note=null;m.done='#add-part-definition';dialog().close();closePreset();return;
  }
  const body=$('#dialog-body'),name=body.querySelector('[name=name]').value,category=body.querySelector('[name=category]').value;
  const error=itemError(name,category,m.key);if(error){$('#modal-error').textContent=error;return;}
  if(m.key){const x=site.draft.find(y=>y.key===m.key);if(x){x.name=name.trim();x.category=category;}m.done=`[data-order-id="${attr(m.key)}"] .preset-name-edit`;}
  else{const key='new:'+(++site.seq);site.draft.push({key,id:null,name:name.trim(),category,orig:null});m.done=`[data-order-id="${key}"] .preset-name-edit`;}
  site.note=null;dialog().close();closePreset(); // close イベントを待たず、描き直しまで同期で終える
 }
 // ダイアログが閉じたとき（反映・キャンセル・×・Escape・背景）。反映済みなら描き直して、行へ focus を戻す。
 function closePreset(){
  const m=pmodal;if(!m)return;pmodal=null;helpTip?.remove();helpTip=null;
  if(m.kind==='theme'){if(tLive()){themeRepaint(m.done||null);if(!m.done&&m.origin?.isConnected)m.origin.focus({preventScroll:true});}return;}
  if(site?.editing){sync(m.done||null);if(!m.done&&m.origin?.isConnected)m.origin.focus({preventScroll:true});}
 }

 // ---- 保存（プリセット→プロフィールの追加設問。それぞれ全件置換の1要求） ----
 async function postJson(url,body){
  const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
  if(c.status===401)return {status:401};
  if(!c.ok)return {status:0};
  const token=(await c.json()).token;if(typeof token!=='string')return {status:0};
  const r=await fetch(url,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body});
  let json=null;try{const t=await r.text();if(t.length<=1048576)json=JSON.parse(t);}catch{json=null;}
  return {status:r.status,json};
 }
 const rolesPost=b=>postJson('/api/ui/admin/users/roles',b); // 権限の保存の送信先は1か所（ユーザー一覧ページの権限編集だけが使う）
 const UNKNOWN='保存できたかどうかを確認できませんでした。保存済みの可能性があります。「保存結果を確認する」を押すと同じ内容で再送して確認します（保存済みなら二重には保存されません）。下書きは保持しています。';
 // 保存の対象（保存順）。st＝その対象の保存状態（pending・unknown・conflict）。apply は正しい成功応答のときだけ保存済みの内容へ置き換えて true。
 function parts(){
  const s=site,q=s.q;
  return [
   // サイト設定は最初（保存順：サイト設定→Push配信→テーマ→プリセット→プロフィールの追加設問）。送るのは名前・説明だけ（trim後）。期待値は編集モードの読込時の版。
   {label:'サイト設定',st:s.ss,dirty:ssDirty,check:ssCheck,messages:SF,
    build:()=>JSON.stringify({operationId:uuid(),expectedVersion:s.ss.base.version,...ssWire(s.ss.draft),...ssDaysWire(),...ssHourWire()}),post:b=>postJson('/api/ui/site-settings',b),
    apply:ssApply,onBlock:ssBlock,onField:ssField,focus:code=>code==='name'?'#site-name':code==='deliveryRetentionDays'?'#site-retention-days':code==='dailyDigestHourJst'?'#site-digest-hour':'#site-subtitle',
    conflict:r=>r.json?.code==='siteVersion'?SF.siteVersion:null},
   {label:'プリセット',st:s,dirty,check:()=>listError(s.draft),messages:PF,
    build:()=>JSON.stringify({operationId:uuid(),version:s.base.version,presets:wire(s.draft)}),post:b=>postJson('/api/ui/part-presets',b),
    apply:r=>{
     if(!(r.status===200&&r.json&&Object.keys(r.json).sort().join(',')==='presets,version'&&window.SemEventView.createValid(r.json)&&r.json.version>=s.base.version))return false;
     const saved=r.json.presets.map(p=>({id:p.id,name:p.name,category:p.category}));
     Object.assign(s,{base:{presets:saved,version:r.json.version},draft:toDraft(saved),pending:null,unknown:false,conflict:false});
     presetNotice=`プリセットを保存しました（${saved.length}件）。開いたままのイベント作成画面は、開き直すと最新のプリセットになります。`;return true;
    },
    conflict:r=>r.json?.code==='presetVersion'?'パートのプリセットは他の画面・操作で更新されています（自動では上書きしません）。「最新を読み込む」で最新の内容に下書きを重ね、確認してもう一度保存してください。':null},
   {label:'プロフィールの追加設問',st:q,dirty:qDirty,check:()=>qListError(q.draft),messages:QF,
    build:()=>JSON.stringify({operationId:uuid(),expectedVersion:q.base.version,questions:qWire(q.draft),deleted:[...q.deleted]}),post:b=>postJson('/api/ui/profile-questions',b),
    apply:r=>{
     if(!(r.status===200&&qValid(r.json)))return false;
     const saved=qRead(r.json);
     Object.assign(q,{base:saved,draft:toQDraft(saved.questions),deleted:[],pending:null,unknown:false,conflict:false});
     questionNotice=`プロフィールの追加設問を保存しました（${saved.questions.length}件）。本人のプロフィール画面は、開き直すと最新の設問になります。`;return true;
    },
    conflict:r=>r.json?.code==='profileQuestionVersion'?'プロフィールの追加設問は他の画面・操作で更新されています（自動では上書きしません）。「最新を読み込む」で最新の内容に下書きを重ね、確認してもう一度保存してください。':r.json?.code==='questionAnswered'?QF.answered+'（他の操作で回答が付いた可能性があります）「最新を読み込む」で回答の状況を確認してください。':null},
   ];
 }
 async function commit(){
  const s=site;if(!s?.editing||s.busy||!(ssDirty()||dirty()||qDirty()||anyUnknown()))return;
  const list=parts();
  // 事前検査（サーバーが最終判断）。結果不明の再送は、検査済みの同じ内容をそのまま送る。
  for(const p of list){
   if(p.st.unknown&&p.st.pending||!p.dirty())continue;
   const code=p.check();if(code){s.note={text:`${p.label}：${p.messages[code]} 下書きは保持しています。`,error:true};if(p.onBlock){p.onBlock(code);sync(p.focus?.(code)||null);}else paintBar();return;}
  }
  // ONにする保存の前に、画面内の確認（ブラウザー標準の確認は使わない）。結果不明の再送（pending）は確認済みの同じ内容なので出さない。
  if(ssNeedsConfirm()&&!s.ss.confirmed){s.ss.confirming=true;s.note=null;sync('#site-retention-confirm-ok');return;}
  s.ss.confirming=false;s.ss.confirmed=false;
  s.busy=true;s.note=null;sync(null);
  const saved=[];
  for(const [i,p] of list.entries()){
   const st=p.st;
   if(!st.pending){if(!p.dirty())continue;st.pending=p.build();}
   let r;try{r=await p.post(st.pending);}catch{r={status:0};}
   if(site!==s||!s.editing)return; // 送信中に破棄された（失効・移動）。結果は表示しない。
   if(r.status===401){env.unauthorized();return;}
   if(p.apply(r)){saved.push(p.label);continue;}
   // この対象で止まる。保存済みの対象と未送信の対象を明示する。
   s.busy=false;
   const rest=list.slice(i+1).filter(x=>x.dirty()).map(x=>x.label);
   const prefix=(saved.length?`${saved.join('・')}は保存済みです。`:'')+(rest.length?`${rest.join('・')}は送信していません（未保存）。`:'');
   const fail=(text,extra)=>{st.unknown=false;st.pending=null;Object.assign(st,extra||{});s.note={text:`${p.label}：${text} ${prefix}下書きは保持しています。`.replace(/\s+/g,' '),error:true};sync(null);};
   if(r.status===400){p.onField?.(r.json?.code);return fail(p.messages[r.json?.code]||p.messages.body);}
   if(r.status===404&&p.hidden404)return fail('この操作はこのログイン状態では使用できません（全体管理者の権限が必要です）。');
   if(r.status===403)return fail('この操作はこのログイン状態では使用できません（全体管理者の権限が必要です）。');
   if(r.status===409){
    const text=p.conflict(r);
    if(text){p.onConflict?.(r);fail(text,{conflict:p.reloadable?p.reloadable(r):true});p.afterFail?.();return;}
    return fail('この操作番号は別の内容で使用済みです。内容を確認して、もう一度保存してください。');
   }
   if(r.status===429)return fail('操作が多すぎます。しばらく待ってからもう一度お試しください。');
   // 通信失敗・5xx・不正な成功応答＝結果不明。保存済みの可能性があるため成功と断定せず、同じoperationId・同じ内容で確認する。編集は確認が済むまで止める。
   st.unknown=true;s.note={text:`${p.label}：${UNKNOWN}${prefix?' '+prefix:''}`,error:true};sync(null);return;
  }
  // すべて保存できた。編集モードを終え、最新の保存済みの内容を読み直す。
  s.busy=false;Object.assign(s,{editing:false,scope:null,draft:null,pending:null,unknown:false,conflict:false,note:null});
  Object.assign(s.q,{draft:null,deleted:[],pending:null,unknown:false,conflict:false});
  Object.assign(s.ss,{draft:null,unknown:false,conflict:false,pending:null,errors:{},confirming:false,confirmed:false});previewFn?.(null,s.ss.base); // 保存した値が確定値（読み直しで取り直す）
  document.querySelector('.edit-bar')?.remove();replacePanels();
  env.reload();
 }
 // 他の画面・操作で版が進んだとき、明示的に最新を読み込み、下書きを重ねる（自動では上書きしない）。
 async function reloadLatest(){
  const s=site;if(!s?.editing||locked())return;
  s.busy=true;sync(null);let latest;
  try{latest=await readPresets();}catch(e){
   if(site!==s||!s.editing)return;s.busy=false;
   if(e.unauthorized){env.unauthorized();return;}
   s.note={text:'最新のプリセットを読み込めませんでした。下書きは保持しています。時間をおいてもう一度お試しください。',error:true};sync(null);return;
  }
  if(site!==s||!s.editing)return;
  const old=new Map(s.base.presets.map(p=>[p.id,p])),lat=new Map(latest.presets.map(p=>[p.id,p])),have=new Set(s.draft.filter(x=>x.id).map(x=>x.id));
  const next=s.draft.map(x=>{
   if(!x.id)return x;
   const l=lat.get(x.id);
   if(!l)return {...x,key:'new:'+(++s.seq),id:null,orig:null}; // 他の操作で削除された項目は、下書きの内容を新規として残す
   const nameTouched=!x.orig||x.name!==x.orig.name,categoryTouched=!x.orig||x.category!==x.orig.category; // 自分が変えた項目だけ残し、変えていない項目は最新の値にする
   return {...x,name:nameTouched?x.name:l.name,category:categoryTouched?x.category:l.category,orig:{name:l.name,category:l.category}};
  });
  for(const p of latest.presets)if(!have.has(p.id)&&!old.has(p.id))next.push(toDraft([p])[0]); // 他の操作で追加された項目
  Object.assign(s,{draft:next,base:latest,busy:false,conflict:false,pending:null,note:{text:'最新のプリセットを読み込み、下書きを重ねました。内容を確認して「変更を保存」してください。'}});
  sync('#add-part-definition');
 }

 // ---- サイト設定（WP22 PR④） ----
 const SITE_DEFAULT='SESSION ROOM',SITE_NAME_MAX=60,SITE_DESC_MAX=80;
 const SITE_HELP={name:'ヘッダーとブラウザのタイトルに表示し、メール・通知の件名にも使うサービスの名前です。60文字以内で指定してください。',description:'ヘッダーのサービス名の下に表示する短い説明です。80文字以内で指定できます。'};
 // 固定mock（site-ui.js）のtoast文言と同じ。項目別の固定文言（サーバーの 400 の code と対応。入力値は含めない）。
 const SITE_TOAST='サービス名は必須です（60文字以内）。表示説明は80文字以内です。';
 const SF={
  name:'サービス名は必須です（60文字以内）。制御文字・URL・{{ }}は使えません。',description:'表示説明は80文字以内です。使えない文字（制御文字など）は入力できません。',
  dailyDigestHourJst:'日次ダイジェストの送信時刻は、時（0〜23）と分（0〜59）で選んでください。',
  deliveryRetentionDays:'送信記録の保持日数は、-1以上の整数で入力してください（-1＝無制限、0＝残さない）。',
  body:'入力内容を確認してください。',operationId:'入力内容を確認してください。',expectedVersion:'入力内容を確認してください。',
  siteVersion:'サイト設定は他の画面・操作で更新されています（自動では上書きしません）。「最新を読み込む」で最新の内容に下書きを重ね、確認してもう一度保存してください。'
 };
 const BADCHAR=/[\p{Cc}\p{Cf}]/u,points=t=>[...t].length;
 const ssWire=d=>({name:d.name.trim(),description:d.description.trim()});
 // 送信記録の保持日数：下書きは入力の文字列（不正な文字列も保てる）。-1以上int上限以下の整数だけが有効。変更したときだけ送る（項目なし＝サーバーは現在値を保つ）。
 const DAYS_MAX=2147483647,SITE_RET_CONFIRM='保持日数を減らすと、期限を過ぎた送信記録が消えます。元に戻せません。';
 const ssDays=d=>{const t=String(d?.days??'').trim();if(!/^-?\d{1,12}$/.test(t))return null;const n=Number(t)+0;return n>=-1&&n<=DAYS_MAX?n:null;};
 const ssDaysDirty=()=>{const t=site?.ss;return !!t?.draft&&!!t.base&&ssDays(t.draft)!==t.base.deliveryRetentionDays;};
 const ssDaysWire=()=>ssDaysDirty()?{deliveryRetentionDays:ssDays(site.ss.draft)}:{};
 const ssHour=d=>{const t=String(d?.hour??'').trim();if(!/^\d{1,2}$/.test(t))return null;const n=Number(t);return n>=0&&n<=23?n:null;};
 const ssMin=d=>{const t=String(d?.minute??'0').trim();if(!/^\d{1,2}$/.test(t))return null;const n=Number(t);return n>=0&&n<=59?n:null;};
 const ssHourDirty=()=>{const t=site?.ss;return !!t?.draft&&!!t.base&&(ssHour(t.draft)!==t.base.dailyDigestHourJst||ssMin(t.draft)!==t.base.dailyDigestMinuteJst);};
 const ssHourWire=()=>ssHourDirty()?{dailyDigestHourJst:ssHour(site.ss.draft),dailyDigestMinuteJst:ssMin(site.ss.draft)}:{};
 const ssRank=n=>n===-1?Infinity:n;
 const ssNeedsConfirm=()=>{const t=site?.ss,n=t?.draft?ssDays(t.draft):null;return n!==null&&!t.pending&&ssRank(n)<ssRank(t.base.deliveryRetentionDays);};
 const ssDirty=()=>{const t=site?.ss;return !!t?.draft&&!!t.base&&(t.draft.name.trim()!==t.base.name||t.draft.description.trim()!==t.base.description||ssDaysDirty()||ssHourDirty());};
 // 保存前の事前検査（サーバーが最終判断）。項目別の問題。
 function ssProblems(d){
  const n=d.name.trim(),m=d.description.trim(),r={};
  if(n.length===0||points(n)>SITE_NAME_MAX||BADCHAR.test(n)||LONE.test(n))r.name=SF.name;
  if(points(m)>SITE_DESC_MAX||BADCHAR.test(m)||LONE.test(m))r.description=SF.description;
  if(ssDays(d)===null)r.deliveryRetentionDays=SF.deliveryRetentionDays;
  if(ssHour(d)===null||ssMin(d)===null)r.dailyDigestHourJst=SF.dailyDigestHourJst;
  return r;
 }
 const ssCheck=()=>{const p=ssProblems(site.ss.draft);return p.name?'name':p.description?'description':p.deliveryRetentionDays?'deliveryRetentionDays':p.dailyDigestHourJst?'dailyDigestHourJst':'';};
 function ssBlock(code){const t=site.ss;t.errors=ssProblems(t.draft);toast(code==='deliveryRetentionDays'?SF.deliveryRetentionDays:code==='dailyDigestHourJst'?SF.dailyDigestHourJst:SITE_TOAST);}
 function ssField(code){if(code==='name'||code==='description'||code==='deliveryRetentionDays'||code==='dailyDigestHourJst')site.ss.errors={[code]:SF[code]};}
 function toast(message){const t=$('#toast');if(!t)return;t.textContent=message;t.style.display='block';clearTimeout(toast.timer);toast.timer=setTimeout(()=>{t.style.display='none';},3000);}
 // 成功応答の検査：送った名前・説明と同じ値で、版が進んだ応答だけを受け入れる。違う形の200は結果不明として扱う。
 function ssApply(r){
  const t=site.ss;let sent;try{sent=JSON.parse(t.pending);}catch{return false;}
  const v=r.json;
  if(!(r.status===200&&keys(v,'dailyDigestHourJst,dailyDigestMinuteJst,deliveryRetentionDays,description,name,version')&&Number.isSafeInteger(v.dailyDigestHourJst)&&v.dailyDigestHourJst>=0&&v.dailyDigestHourJst<=23&&Number.isSafeInteger(v.dailyDigestMinuteJst)&&v.dailyDigestMinuteJst>=0&&v.dailyDigestMinuteJst<=59&&(sent.dailyDigestHourJst===undefined||(v.dailyDigestHourJst===sent.dailyDigestHourJst&&v.dailyDigestMinuteJst===sent.dailyDigestMinuteJst))&&Number.isSafeInteger(v.deliveryRetentionDays)&&v.deliveryRetentionDays>=-1&&v.deliveryRetentionDays<=DAYS_MAX&&(sent.deliveryRetentionDays===undefined||v.deliveryRetentionDays===sent.deliveryRetentionDays)&&v.name===sent.name&&v.description===sent.description&&Number.isSafeInteger(v.version)&&v.version>=sent.expectedVersion+1))return false;
  const saved={name:v.name,description:v.description,version:v.version,deliveryRetentionDays:v.deliveryRetentionDays,dailyDigestHourJst:v.dailyDigestHourJst,dailyDigestMinuteJst:v.dailyDigestMinuteJst};
  Object.assign(t,{base:saved,draft:{name:saved.name,description:saved.description,days:String(saved.deliveryRetentionDays),hour:String(saved.dailyDigestHourJst),minute:String(saved.dailyDigestMinuteJst)},pending:null,unknown:false,conflict:false,errors:{},confirming:false,confirmed:false});
  siteNotice='サイトの基本設定を保存しました。';previewFn?.({name:saved.name||SITE_DEFAULT,description:saved.description},saved);return true;
 }
 async function readSiteSettings(signal){
  const r=await fetch('/api/ui/site-settings/editor',{cache:'no-store',credentials:'same-origin',signal});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok)throw Error('site-settings');
  const t=await r.text();if(t.length>4096)throw Error('site-settings');
  const v=JSON.parse(t);
  if(!keys(v,'dailyDigestHourJst,dailyDigestMinuteJst,deliveryRetentionDays,description,name,version')||!Number.isSafeInteger(v.dailyDigestHourJst)||v.dailyDigestHourJst<0||v.dailyDigestHourJst>23||!Number.isSafeInteger(v.dailyDigestMinuteJst)||v.dailyDigestMinuteJst<0||v.dailyDigestMinuteJst>59||!Number.isSafeInteger(v.deliveryRetentionDays)||v.deliveryRetentionDays<-1||v.deliveryRetentionDays>DAYS_MAX||!text(v.name,240)||v.name.length<1||!text(v.description,240)||!Number.isSafeInteger(v.version)||v.version<0)throw Error('site-settings');
  return {name:v.name,description:v.description,version:v.version,deliveryRetentionDays:v.deliveryRetentionDays,dailyDigestHourJst:v.dailyDigestHourJst,dailyDigestMinuteJst:v.dailyDigestMinuteJst};
 }
 // 下書きをヘッダーのブランドへ重ねる（サーバーへは送らない・保存しない）。編集中でなければ何もしない。
 function previewNow(confirmed){
  if(!previewFn||!site?.editing||!site.ss.draft)return;
  const d=ssWire(site.ss.draft);previewFn({name:d.name||SITE_DEFAULT,description:d.description},confirmed);
 }
 // 固定mock（site-ui.js）の最終DOM（見出し→form-grid（サービス名・表示説明）→説明文）と同じ骨格。入力説明（?）は固定mockの annotate が付ける構造（文言は data-extra-text）。固定mock側は説明文の辞書に項目がなく表示の有無が読込の順序で揺れるため、製品側は常に表示し、?ボタンの操作でフロートの説明を出す。通知・競合時の「最新を読み込む」・項目別のエラーだけを製品側で足す。
 function sitePanel(){
  const {esc}=env,t=site.ss,editing=site.editing&&!!t.draft,lock=locked(),d=editing?t.draft:t.base,off=!editing||lock;
  const field=(id,name,label,key,required,max)=>{
   const err=editing?t.errors[key]:'';
   return `<label data-field-extra="${esc(SITE_HELP[key])}" data-explicit-required="false"><span class="compact-caption">${label}<span class="field-status${required?' required':''}"${off?' hidden':''}>${required?'必須':'任意'}</span></span><span class="field-help" data-extra-text="${esc(SITE_HELP[key])}"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span><input id="${id}" name="${name}"${required?' required':''} maxlength="${max}" value="${esc(d[key])}" ${off?'disabled':''}${err?` aria-invalid="true" aria-describedby="site-error-${key}"`:''}>${err?`<span class="error tiny" id="site-error-${key}" data-site-error="${key}" role="alert">${esc(err)}</span>`:''}</label>`;
  };
  return `<section class="panel site-identity" id="admin-site-settings"><h2>サイト設定</h2>${beginBtn('ss')}${siteNotice?`<p id="admin-site-settings-notice" class="notice" role="status">${esc(siteNotice)}</p>`:''}${editing&&t.conflict?`<div class="actions"><button type="button" id="site-reload" class="compact" ${lock?'disabled':''}>最新を読み込む</button></div>`:''}<div class="form-grid">${field('site-name','SiteName','サービス名','name',true,SITE_NAME_MAX)}${field('site-subtitle','SiteSubtitle','表示説明','description',false,SITE_DESC_MAX)}</div><p class="tiny muted">${editing?'変更は下書きです。右下の保存で確定、取消で元に戻ります。':'サービス設定を編集すると変更できます。'}</p></section><section class="panel" id="site-digest-frame"><h2>日次ダイジェストの送信時刻</h2>${digestBlock(t,editing,off,d)}</section><section class="panel" id="site-retention-frame"><h2>送信記録の保持日数</h2>${retentionBlock(t,editing,lock,d,off)}</section>`;
 }
 // 送信記録の保持日数。固定mockに無い欄なので、固定mockの骨格（見出し→form-grid→説明文）の後ろへ1つの塊（#site-retention）として足す。
 // 日次ダイジェスト（管理者向けメール）の送信時刻。保持日数の塊（#site-retention。常に最後）の直前へ、同じ作りの塊（#site-digest）として足す。
 function digestBlock(t,editing,off,d){
  const {esc}=env,err=editing?t.errors.dailyDigestHourJst:'';
  const val=editing&&d.hour!==undefined?d.hour:String(d.dailyDigestHourJst);
  const mval=editing&&d.minute!==undefined?d.minute:String(d.dailyDigestMinuteJst??0);
  const opts=Array.from({length:24},(_,h)=>`<option value="${h}"${String(h)===val?' selected':''}>${String(h).padStart(2,'0')}</option>`).join('');
  const mopts=Array.from({length:60},(_,m)=>`<option value="${m}"${String(m)===mval?' selected':''}>${String(m).padStart(2,'0')}</option>`).join('');
  return `<div id="site-digest"><div class="form-grid"><label><span class="compact-caption">日次ダイジェストの送信時刻（日本時間・HH:mm）</span><span class="inline-time"><select id="site-digest-hour" name="DailyDigestHourJst" aria-label="送信時刻の時" aria-describedby="site-digest-help${err?' site-error-dailyDigestHourJst':''}"${err?' aria-invalid="true"':''} ${off?'disabled':''}>${opts}</select>:<select id="site-digest-minute" name="DailyDigestMinuteJst" aria-label="送信時刻の分" ${err?'aria-invalid="true" ':''}${off?'disabled':''}>${mopts}</select></span>${err?`<span class="error tiny" id="site-error-dailyDigestHourJst" data-site-error="dailyDigestHourJst" role="alert">${esc(err)}</span>`:''}</label></div><p class="tiny muted" id="site-digest-help">管理者向けの日次ダイジェストメールを、前日分の集計としてこの時刻以降に送ります。既定は08:00です。</p></div>`;
 }
 function retentionBlock(t,editing,lock,d,off){
  const {esc}=env,err=editing?t.errors.deliveryRetentionDays:'';
  const confirm=editing&&t.confirming&&ssNeedsConfirm()?`<div class="notice" id="site-retention-confirm" role="alertdialog" aria-labelledby="site-retention-confirm-text"><p id="site-retention-confirm-text">${esc(SITE_RET_CONFIRM)}</p><div class="actions"><button type="button" id="site-retention-confirm-ok" class="primary" ${lock?'disabled':''}>減らして保存</button><button type="button" id="site-retention-confirm-cancel" ${lock?'disabled':''}>戻る</button></div></div>`:'';
  const val=editing&&d.days!==undefined?d.days:String(d.deliveryRetentionDays);
  return `<div id="site-retention"><div class="form-grid"><label><span class="compact-caption">送信記録の保持日数（日）</span><input id="site-retention-days" name="DeliveryRetentionDays" type="number" step="1" min="-1" inputmode="numeric" value="${esc(val)}" aria-describedby="site-retention-help${err?' site-error-deliveryRetentionDays':''}"${err?' aria-invalid="true"':''} ${off?'disabled':''}>${err?`<span class="error tiny" id="site-error-deliveryRetentionDays" data-site-error="deliveryRetentionDays" role="alert">${esc(err)}</span>`:''}</label></div><p class="tiny muted" id="site-retention-help">-1＝無制限、0＝残さない（送信期限が過ぎた記録を1時間ごとの削除で消します。業務メールは最大24時間残ります）。既定は90日です。強制送信の理由・重複防止の記録は消えません。</p>${confirm}</div>`;
 }
 const siteFailedPanel=()=>`<section class="panel site-identity" id="admin-site-settings"><h2>サイト設定</h2>${siteNotice?`<p id="admin-site-settings-notice" class="notice" role="status">${env.esc(siteNotice)}</p>`:''}<p role="alert">サイト設定を表示できません。全体管理者の現在権限・保存済み記録・通信を確認できません。空の設定という意味ではありません。</p><button type="button" id="retry-admin-site-settings">再読み込み</button></section>`;
 function hideSiteHelp(){siteTip?.remove();siteTip=null;document.querySelectorAll('#admin-site-settings [aria-describedby],#admin-site-theme [aria-describedby]').forEach(b=>b.removeAttribute('aria-describedby'));}
 function showSiteHelp(button){
  hideSiteHelp();const message=button.closest('.field-help')?.dataset.extraText;if(!message)return;
  siteTip=document.createElement('div');siteTip.id='site-field-help';siteTip.className='help-float';siteTip.setAttribute('role','tooltip');siteTip.textContent=message;document.body.append(siteTip);
  const r=button.getBoundingClientRect(),t=siteTip.getBoundingClientRect();siteTip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';siteTip.style.top=(r.bottom+8+t.height>innerHeight?Math.max(8,r.top-t.height-8):r.bottom+8)+'px';button.setAttribute('aria-describedby',siteTip.id);
 }
 function bindSite(){
  const root=$('#admin-site-settings');if(!root)return;
  for(const hint of root.querySelectorAll('.field-help')){const b=hint.querySelector('button');b.onclick=e=>{e.preventDefault();showSiteHelp(b);};b.onfocus=()=>showSiteHelp(b);b.onmouseenter=()=>showSiteHelp(b);b.onmouseleave=hideSiteHelp;b.onblur=hideSiteHelp;}
  if(!site?.editing||site.ss.failed||!site.ss.draft)return;
  const name=$('#site-name'),desc=$('#site-subtitle'),reload=$('#site-reload');if(reload)reload.onclick=reloadSite;
  const input=key=>()=>{
   const t=site.ss;if(!site.editing||locked()||!t.draft)return;
   t.draft.name=name.value;t.draft.description=desc.value;
   if(t.errors[key]){delete t.errors[key];$(`#site-error-${key}`)?.remove();(key==='name'?name:desc).removeAttribute('aria-invalid');}
   previewNow();paintBar();
  };
  name.oninput=input('name');desc.oninput=input('description');
  const days=$('#site-retention-days'),ok=$('#site-retention-confirm-ok'),no=$('#site-retention-confirm-cancel');
  const hourSel=$('#site-digest-hour');
  const minSel=$('#site-digest-minute');
  if(minSel)minSel.onchange=()=>{
   const t=site.ss;if(!site.editing||locked()||!t.draft)return;
   t.draft.minute=minSel.value;paintBar();
  };
  if(hourSel)hourSel.onchange=()=>{
   const t=site.ss;if(!site.editing||locked()||!t.draft)return;
   t.draft.hour=hourSel.value;
   if(t.errors.dailyDigestHourJst){delete t.errors.dailyDigestHourJst;$('#site-error-dailyDigestHourJst')?.remove();hourSel.removeAttribute('aria-invalid');}
   paintBar();
  };
  if(days)days.oninput=()=>{
   const t=site.ss;if(!site.editing||locked()||!t.draft)return;
   t.draft.days=days.value;t.confirming=false;t.confirmed=false;
   if(t.errors.deliveryRetentionDays){delete t.errors.deliveryRetentionDays;$('#site-error-deliveryRetentionDays')?.remove();days.removeAttribute('aria-invalid');}
   $('#site-retention-confirm')?.remove();paintBar();
  };
  if(ok)ok.onclick=()=>{site.ss.confirmed=true;commit();};
  if(no)no.onclick=()=>{site.ss.confirming=false;site.ss.confirmed=false;sync('#site-retention-days');};
 }
 // 他の画面・操作で版が進んだとき、明示的に最新（GET）を読み込み、下書きを重ねる（自動では上書きしない）。触っていない項目だけ最新の値にする。
 async function reloadSite(){
  const s=site;if(!s?.editing||locked())return;
  s.busy=true;sync(null);let latest;
  try{latest=await readSiteSettings();}catch(e){
   if(site!==s||!s.editing)return;s.busy=false;
   if(e.unauthorized){env.unauthorized();return;}
   s.note={text:'最新のサイト設定を読み込めませんでした。下書きは保持しています。時間をおいてもう一度お試しください。',error:true};sync(null);return;
  }
  if(site!==s||!s.editing)return;
  const t=s.ss,b=t.base,d=t.draft;
  Object.assign(t,{base:latest,draft:{name:d.name===b.name?latest.name:d.name,description:d.description===b.description?latest.description:d.description,days:d.days===String(b.deliveryRetentionDays)?String(latest.deliveryRetentionDays):d.days,hour:d.hour===String(b.dailyDigestHourJst)?String(latest.dailyDigestHourJst):d.hour,minute:d.minute===String(b.dailyDigestMinuteJst)?String(latest.dailyDigestMinuteJst):d.minute},conflict:false,pending:null,errors:{},confirming:false,confirmed:false});
  Object.assign(s,{busy:false,note:{text:'最新のサイト設定を読み込み、下書きを重ねました。内容を確認して「変更を保存」してください。'}});
  sync('#site-name');previewNow(latest);
 }

 // ---- サービス全体のPush配信の状態（読取専用。GET /api/ui/admin/push-service。切り替えは無く、VAPID設定の有無で決まる） ----
 const PS_OFF_NOTE='送信設定（VAPID）が未設定のため、Pushは送られません（受信箱・メールには影響しません）。設定すると、再起動後に自動で有効になります。';
 // GET の応答検査（キーと型）。鍵・設定値は返らない（enabled は真偽だけ）。
 const psValid=v=>keys(v,'enabled')&&typeof v.enabled==='boolean';
 async function readPushService(signal){
  const r=await fetch('/api/ui/admin/push-service',{cache:'no-store',credentials:'same-origin',signal});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok)throw Error('push-service');
  const t=await r.text();if(t.length>1024)throw Error('push-service');
  const v=JSON.parse(t);if(!psValid(v))throw Error('push-service');
  return {enabled:v.enabled};
 }
 function psPanel(){
  const {esc}=env,on=site.ps.base.enabled;
  return `<section class="panel" id="admin-push-service"><h2>通知のON/OFF</h2><p id="push-service-state">現在の状態：<strong>${on?'有効':'無効'}</strong>。Push配信は、送信設定（VAPID）が設定されていれば有効、なければ無効です（切り替えるスイッチはありません）。個人ごとの通知設定は「通知設定」で変更します。</p>${on?'':`<p class="notice" id="push-service-no-sender" role="note">${esc(PS_OFF_NOTE)}</p>`}</section>`;
 }
 const psFailedPanel=()=>`<section class="panel" id="admin-push-service"><h2>通知のON/OFF</h2><p role="alert">Push配信の状態を表示できません。全体管理者の現在権限・通信を確認できません。無効という意味ではありません。</p><button type="button" id="retry-admin-push-service">再読み込み</button></section>`;
 // ---- 送信の失敗（読み取りだけ。GET /api/ui/admin/delivery-failures。メール・Pushの失敗／期限切れの件数と直近の失敗。宛先・本文は出ない） ----
 const DF_KINDS={'push-manual':'任意通知（Push）','push-event':'開催・準備・開始の通知（Push）','mail-business':'登録・解除のメール','mail-digest':'日次ダイジェスト（メール）','mail-event':'開催・準備・開始のメール','mail-rollback':'ロールバックの知らせ（メール）','mail-manual':'任意通知（メール）'};
 const DF_REASONS={Permanent:'送信先に恒久的に拒否された',RetryLimit:'再試行の上限（5回）に達した',RetryWindow:'再試行の期限を過ぎた',Expired:'期限を過ぎた',Gone:'端末の購読が失効していた',Payload:'本文を作れなかった',Other:'その他'};
 const DF_TTL=60000;
 let df={state:'idle',data:null,at:0,seq:0,only:false,flt:{kind:'',state:'',from:'',to:'',limit:'10'}};
 // 絞り込みの指定があるか（既定は直近10件・条件なし）。あるときだけ、サーバーへ条件を送る。
 const dfFiltered=()=>{const f=df.flt;return f.kind!==''||f.state!==''||f.from!==''||f.to!==''||f.limit!=='10';};
 const dfQuery=()=>{const f=df.flt,q=new URLSearchParams();for(const k of ['kind','state','from','to','limit'])if(f[k]!==''&&!(k==='limit'&&f[k]==='10'))q.set(k,f[k]);const t=q.toString();return t?'?'+t:'';};
 const dfAt=iso=>{const t=Date.parse(iso);if(!Number.isFinite(t))return '';return new Date(t).toLocaleString('ja-JP',{timeZone:'Asia/Tokyo',year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit'});};
 const dfValid=v=>(keys(v,'counts,recent,sentRecent')||keys(v,'counts,matched,recent,sentRecent')&&Number.isSafeInteger(v.matched)&&v.matched>=0)&&Array.isArray(v.counts)&&v.counts.length===7&&Object.keys(DF_KINDS).every((k,i)=>keys(v.counts[i],'expired,failed,kind,sent')&&v.counts[i].kind===k&&Number.isSafeInteger(v.counts[i].sent)&&v.counts[i].sent>=0&&Number.isSafeInteger(v.counts[i].failed)&&v.counts[i].failed>=0&&Number.isSafeInteger(v.counts[i].expired)&&v.counts[i].expired>=0)
  &&Array.isArray(v.recent)&&v.recent.length<=100&&v.recent.every(r=>keys(r,'at,kind,reason,state')&&typeof r.at==='string'&&/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$/.test(r.at)&&DF_KINDS[r.kind]!==undefined&&(r.state==='failed'||r.state==='expired')&&typeof r.reason==='string'&&/^[A-Za-z]{1,24}$/.test(r.reason))
  &&Array.isArray(v.sentRecent)&&v.sentRecent.length<=100&&v.sentRecent.every(r=>keys(r,'at,kind,reason,state')&&typeof r.at==='string'&&/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$/.test(r.at)&&DF_KINDS[r.kind]!==undefined&&r.state==='sent'&&r.reason==='None');
 function dfPanel(){
  const {esc}=env;
  const head='<h2>通知メール送信履歴</h2><p class="tiny muted">メール・Pushの送信の履歴です。送れたもの（成功）、送れなかったもの（失敗）、期限までに送れなかったもの（期限切れ）の件数と、直近の記録を示します。記録が残っている範囲（古い記録は自動で消えます）の数で、宛先や本文は表示しません。時刻は、成功は送信（受理）の時刻、失敗は最後の送信予定の時刻です。</p>';
  if(df.state==='loading'&&!df.data)return `<section class="panel" id="admin-delivery-failures">${head}<p id="delivery-failures-status" role="status">読み込み中です。</p></section>`;
  if(df.state==='error'&&!df.data)return `<section class="panel" id="admin-delivery-failures">${head}<p role="alert" id="delivery-failures-error">送信の失敗を読み込めませんでした。時間をおいて、もう一度お試しください。</p><div class="actions"><button type="button" id="delivery-failures-reload" class="compact">再読み込み</button></div></section>`;
  if(!df.data)return `<section class="panel" id="admin-delivery-failures">${head}</section>`;
  const c=df.data.counts,total=c.reduce((n,x)=>n+x.failed+x.expired,0),sentTotal=c.reduce((n,x)=>n+x.sent,0);
  const rows=c.map(x=>`<tr><th scope="row">${esc(DF_KINDS[x.kind])}</th><td>${x.sent}</td><td>${x.failed}</td><td>${x.expired}</td></tr>`).join('');
  const hist=(df.only?df.data.recent:[...df.data.recent,...df.data.sentRecent].sort((a,b)=>a.at<b.at?1:a.at>b.at?-1:0)).slice(0,dfFiltered()?Number(df.flt.limit):20);
  const word=r=>r.state==='sent'?'成功':r.state==='expired'?'期限切れ':'失敗';
  const opt=(v,t,cur)=>`<option value="${v}"${cur===v?' selected':''}>${esc(t)}</option>`;
  const filter=`<form class="inline-form" id="delivery-filter" novalidate><p class="tiny"><label>種類 <select id="delivery-filter-kind">${opt('','すべて',df.flt.kind)}${Object.keys(DF_KINDS).map(k=>opt(k,DF_KINDS[k],df.flt.kind)).join('')}</select></label> <label>結果 <select id="delivery-filter-state">${opt('','すべて',df.flt.state)}${opt('sent','成功',df.flt.state)}${opt('failed','失敗',df.flt.state)}${opt('expired','期限切れ',df.flt.state)}</select></label> <label>期間 <input type="date" id="delivery-filter-from" data-sem-picker="date" value="${esc(df.flt.from)}" aria-label="期間の開始日"></label>〜<label><input type="date" id="delivery-filter-to" data-sem-picker="date" value="${esc(df.flt.to)}" aria-label="期間の終了日"></label> <label>表示件数 <select id="delivery-filter-limit">${['10','20','50','100'].map(n=>opt(n,n+'件',df.flt.limit)).join('')}</select></label> <button type="button" id="delivery-filter-apply">絞り込む</button> <button type="button" id="delivery-filter-reset"${dfFiltered()?'':' disabled'}>条件をリセット</button></p><p class="tiny" id="delivery-filter-error" role="alert" hidden></p></form>${dfFiltered()&&typeof df.data.matched==='number'?`<p class="tiny" id="delivery-filter-count" role="status">条件に合う記録は${df.data.matched}件です（新しい順に${hist.length}件を表示）。</p>`:''}`;
  const recent=`<h3>直近の履歴</h3>${filter}<p class="tiny"><label><input type="checkbox" id="delivery-failures-only" ${df.only?'checked':''}> 失敗だけを表示する</label></p>${hist.length?`<div class="table-wrap"><table id="delivery-failures-recent"><thead><tr><th scope="col">時刻</th><th scope="col">種類</th><th scope="col">結果</th><th scope="col">理由</th></tr></thead><tbody>${hist.map(r=>`<tr data-result="${r.state}"><td>${esc(dfAt(r.at))}</td><td>${esc(DF_KINDS[r.kind])}</td><td>${word(r)}</td><td>${r.state==='sent'?'―':esc(DF_REASONS[r.reason]||r.reason)}</td></tr>`).join('')}</tbody></table></div>`:`<p class="tiny muted" id="delivery-failures-empty">${df.only?'失敗の記録はありません。':'送信の記録はありません。'}</p>`}`;
  const note=df.state==='error'?'<p role="alert" id="delivery-failures-error" class="tiny error">更新できませんでした。表示は前回の読み込み時のものです。</p>':'';
  return `<section class="panel" id="admin-delivery-failures">${head}${note}<p id="delivery-failures-summary" role="status">${total===0?'失敗・期限切れの記録はありません。':`失敗・期限切れの記録が合計${total}件あります。`}成功は合計${sentTotal}件です。</p><div class="table-wrap"><table id="delivery-failures-counts"><thead><tr><th scope="col">種類</th><th scope="col">成功</th><th scope="col">失敗</th><th scope="col">期限切れ</th></tr></thead><tbody>${rows}</tbody></table></div>${recent}<div class="actions"><button type="button" id="delivery-failures-reload" class="compact" ${df.state==='loading'?'disabled':''}>更新</button></div></section>`;
 }
 async function dfLoad(force){
  if(df.state==='loading')return;
  if(!force&&df.data&&Date.now()-df.at<DF_TTL)return;
  const seq=++df.seq;df.state='loading';dfRender(false);
  try{
   const r=await fetch('/api/ui/admin/delivery-failures'+dfQuery(),{cache:'no-store',credentials:'same-origin'});
   if(r.status===401){env.unauthorized();return;}
   if(!r.ok)throw Error('delivery-failures');
   const t=await r.text();if(t.length>65536)throw Error('delivery-failures');
   const v=JSON.parse(t);if(!dfValid(v))throw Error('delivery-failures');
   if(seq!==df.seq)return;df.data=v;df.at=Date.now();df.state='ok';
  }catch{if(seq!==df.seq)return;df.state='error';}
  dfRender(true);
 }
 // この節だけを描き直す（他の節・編集中の入力には触れない）。読み込み完了のときだけ、押したボタンへフォーカスを戻す。
 function dfRender(restoreFocus){
  const el=env.app?.querySelector('#admin-delivery-failures');if(!el)return;
  const had=restoreFocus&&el.contains(document.activeElement);
  el.outerHTML=dfPanel();dfBind();
  if(had||restoreFocus&&document.activeElement===document.body)env.app.querySelector('#delivery-failures-reload')?.focus({preventScroll:true});
 }
 function mountDelivery(slot,{esc,unauthorized}){env=Object.assign(env||{},{app:slot,esc,unauthorized});slot.innerHTML=dfPanel();dfBind();dfLoad(false);}
 function dfBind(){env.app?.querySelector('#delivery-failures-reload')?.addEventListener('click',()=>dfLoad(true));const q=s=>env.app?.querySelector(s);q('#delivery-filter-apply')?.addEventListener('click',()=>{const g=id=>q('#delivery-filter-'+id)?.value||'';for(const id of['from','to']){const m=window.SemPicker?.dateProblem(q('#delivery-filter-'+id));if(m){const e=q('#delivery-filter-error');if(e){e.textContent=m;e.hidden=false;}q('#delivery-filter-'+id)?.focus();return;}}const f={kind:g('kind'),state:g('state'),from:g('from'),to:g('to'),limit:g('limit')||'10'};const fe=q('#delivery-filter-error');if(fe)fe.hidden=true;if(f.from&&f.to&&f.from>f.to){if(fe){fe.textContent='期間の開始日が終了日より後になっています。日付を確かめてください。';fe.hidden=false;}return;}df.flt=f;dfLoad(true);});q('#delivery-filter-reset')?.addEventListener('click',()=>{df.flt={kind:'',state:'',from:'',to:'',limit:'10'};dfLoad(true);});env.app?.querySelector('#delivery-failures-only')?.addEventListener('change',e=>{df.only=e.target.checked;dfRender(false);env.app.querySelector('#delivery-failures-only')?.focus({preventScroll:true});});}

 // ---- プロフィールの追加設問（WP13 PR④） ----
 const QT={Text:'自由記述',YesNo:'YES / NO'},QUESTION_MAX=50;
 // 項目別の固定文言（サーバーの検証コード text・type・count・questionId・body と対応。入力値は含めない）。
 const QF={
  text:'質問文は1〜200字で入力してください（改行・制御文字は使えません）。',
  type:'回答形式は「自由記述」「YES / NO」から選んでください。形式は作成後に変更できません。',
  count:'プロフィールの追加設問は50件までです。',
  questionId:'削除された、または存在しない設問が含まれています。「最新を読み込む」で確認してください。',
  answered:'回答があるため削除できません。使用停止にしてください。',
  body:'入力内容を確認してください。',questions:'入力内容を確認してください。',deleted:'入力内容を確認してください。',operationId:'入力内容を確認してください。',expectedVersion:'入力内容を確認してください。',enabled:'入力内容を確認してください。'
 };
 const textOk=t=>t.length>=1&&t.length<=200&&!/[\u0000-\u001f\u007f-\u009f]/.test(t)&&!LONE.test(t);
 const toQDraft=list=>list.map(x=>({key:x.id,id:x.id,text:x.text,type:x.type,enabled:x.enabled,hasAnswers:x.hasAnswers,orig:{text:x.text,enabled:x.enabled}}));
 const qWire=d=>d.map(x=>({id:x.id,text:x.text.trim(),type:x.type,enabled:x.enabled}));
 const qBaseWire=b=>b.questions.map(x=>({id:x.id,text:x.text,type:x.type,enabled:x.enabled}));
 const qDirty=()=>{const q=site?.q;return !!q?.draft&&!!q.base&&(q.deleted.length>0||JSON.stringify(qWire(q.draft))!==JSON.stringify(qBaseWire(q.base)));};
 function qListError(d){
  if(d.length>QUESTION_MAX)return 'count';
  if(!d.every(x=>textOk(x.text.trim())))return 'text';
  return d.every(x=>x.type==='Text'||x.type==='YesNo')?'':'type';
 }
 // 編集用読取（GET /api/ui/profile-questions/editor）の形式検査。回答の値は含まれない（hasAnswers の真偽だけ）。
 function qValid(v){
  if(!keys(v,'profileQuestionVersion,questions')||typeof v.profileQuestionVersion!=='string'||!/^[0-9a-f]{64}$/.test(v.profileQuestionVersion)||!Array.isArray(v.questions)||v.questions.length>QUESTION_MAX)return false;
  const seen=new Set();
  return v.questions.every(x=>{
   if(!keys(x,'enabled,hasAnswers,id,text,type')||!id(x.id)||seen.has(x.id)||!text(x.text,200)||x.text.length<1||!['Text','YesNo'].includes(x.type)||typeof x.enabled!=='boolean'||typeof x.hasAnswers!=='boolean')return false;
   seen.add(x.id);return true;
  });
 }
 const qRead=v=>({questions:v.questions.map(x=>({id:x.id,text:x.text,type:x.type,enabled:x.enabled,hasAnswers:x.hasAnswers})),version:v.profileQuestionVersion});
 async function readQuestions(signal){
  const r=await fetch('/api/ui/profile-questions/editor',{cache:'no-store',credentials:'same-origin',signal});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok)throw Error('profile-questions');
  const t=await r.text();if(t.length>1048576)throw Error('profile-questions');
  const v=JSON.parse(t);if(!qValid(v))throw Error('profile-questions');
  return qRead(v);
 }
 function questionItems(list,editing,lock){
  const {esc}=env;
  return list.map((x,i)=>{
   const k=esc(x.key??x.id),info=`${QT[x.type]}・${x.enabled?'使用中':'停止中'}${editing&&!x.id?'・新規（未保存）':''}${editing&&x.hasAnswers?'・回答があるため削除できません。使用停止にしてください。':''}`;
   if(!editing)return `<article class="profile-question-definition"><strong>${esc(x.text)}</strong><p class="tiny muted">${info}</p></article>`;
   const move=(d,t,off)=>`<button type="button" class="compact" data-profile-question-move="${i},${d}" ${off||lock?'disabled':''}>${t}</button>`;
   return `<article class="profile-question-definition" data-order-id="${k}"><button type="button" class="order-grip" title="ドラッグで並び替え。上下ボタンも利用できます" aria-label="ドラッグして並び替え" ${lock?'disabled':'draggable="true"'}>⠿</button><strong>${esc(x.text)}</strong><p class="tiny muted">${info}</p><div class="actions"><button type="button" class="compact" data-profile-question-edit="${k}" ${lock?'disabled':''}>編集</button><button type="button" class="compact" data-profile-question-toggle="${k}" ${lock?'disabled':''}>${x.enabled?'使用停止':'再開'}</button>${move(-1,'↑',i===0)}${move(1,'↓',i===list.length-1)}<button type="button" class="compact danger" data-profile-question-delete="${k}" ${lock||x.hasAnswers?'disabled':''}${x.hasAnswers?` title="${esc(QF.answered)}"`:''}>削除</button></div></article>`;
  }).join('');
 }
 // 固定mock（completion.js・management.js）の最終DOMと同じ骨格。通知・競合時の「最新を読み込む」・0件の案内だけを製品側で足す。
 function questionPanel(){
  const {esc}=env,q=site.q,editing=site.editing&&!!q.draft,lock=locked(),list=editing?q.draft:q.base.questions;
  return `<section class="panel" id="admin-profile-questions"><h2>プロフィール設問</h2>${beginBtn('q')}${questionNotice?`<p id="admin-profile-questions-notice" class="notice" role="status">${esc(questionNotice)}</p>`:''}${editing&&q.conflict?`<div class="actions"><button type="button" id="profile-question-reload" class="compact" ${lock?'disabled':''}>最新を読み込む</button></div>`:''}${editing?`<button id="add-profile-question" class="compact" type="button" ${lock?'disabled':''}>＋ 設問を追加</button>`:''}${questionItems(list,editing,lock)}${list.length===0?'<p class="tiny muted" id="admin-profile-questions-empty">プロフィールの追加設問はありません。</p>':''}</section>`;
 }
 const questionFailedPanel=()=>`<section class="panel" id="admin-profile-questions"><h2>プロフィール設問</h2>${questionNotice?`<p id="admin-profile-questions-notice" class="notice" role="status">${env.esc(questionNotice)}</p>`:''}<p role="alert">プロフィールの追加設問を表示できません。全体管理者の現在権限・保存済み記録・通信を確認できません。0件という意味ではありません。</p><button type="button" id="retry-admin-profile-questions">再読み込み</button></section>`;
 function bindQuestions(){
  const root=$('#admin-profile-questions');if(!root||!site?.editing||!site.q.draft)return;
  $('#add-profile-question').onclick=()=>openQuestion(null);
  const reload=$('#profile-question-reload');if(reload)reload.onclick=reloadQuestions;
  const items=[...root.querySelectorAll('article[data-order-id]')];
  items.forEach(el=>{
   const key=el.dataset.orderId,grip=el.querySelector('.order-grip');
   el.addEventListener('dragstart',()=>{suppressUntil=Date.now()+800;});el.addEventListener('dragend',()=>{suppressUntil=Date.now()+300;});
   if(locked())return;
   let touch=false;
   grip.ondragstart=ev=>{ev.dataTransfer.setData('application/sem-order',JSON.stringify({kind:'profile-question',id:key}));ev.dataTransfer.effectAllowed='move';};
   el.ondragover=ev=>{ev.preventDefault();el.classList.add('order-target');};
   el.ondragleave=()=>el.classList.remove('order-target');
   el.ondrop=ev=>{ev.preventDefault();el.classList.remove('order-target');try{const data=JSON.parse(ev.dataTransfer.getData('application/sem-order'));if(data.kind==='profile-question')qMoveTo(data.id,key);}catch{/* 別の種類のドラッグは無視する */}};
   grip.onpointerdown=ev=>{if(ev.pointerType!=='touch')return;touch=true;grip.setPointerCapture(ev.pointerId);};
   grip.onpointerup=ev=>{if(!touch)return;touch=false;const target=document.elementFromPoint(ev.clientX,ev.clientY)?.closest('#admin-profile-questions [data-order-id]');if(target&&items.includes(target))qMoveTo(key,target.dataset.orderId);};
  });
  root.querySelectorAll('[data-profile-question-edit]').forEach(b=>{b.onclick=()=>{if(Date.now()<suppressUntil)return;openQuestion(b.dataset.profileQuestionEdit,b);};});
  root.querySelectorAll('[data-profile-question-toggle]').forEach(b=>{b.onclick=()=>qToggle(b.dataset.profileQuestionToggle);});
  root.querySelectorAll('[data-profile-question-delete]').forEach(b=>{b.onclick=()=>{if(Date.now()<suppressUntil)return;openQuestion(b.dataset.profileQuestionDelete,b,true);};});
  root.querySelectorAll('[data-profile-question-move]').forEach(b=>{b.onclick=()=>{const [i,n]=b.dataset.profileQuestionMove.split(',').map(Number);const key=site.q.draft[i]?.key;if(key)qMoveBy(key,n);};});
 }
 const qSel=(key,part)=>`#admin-profile-questions [data-order-id="${attr(key)}"] ${part}`;
 function qToggle(key){
  const q=site?.q;if(!q?.draft||locked())return;const x=q.draft.find(y=>y.key===key);if(!x)return;
  x.enabled=!x.enabled;site.note=null;sync(qSel(key,'[data-profile-question-toggle]'));
 }
 function qMoveBy(key,n){
  const d=site?.q.draft,i=d?d.findIndex(x=>x.key===key):-1,j=i+n;if(i<0||j<0||j>=d.length||locked())return;
  [d[i],d[j]]=[d[j],d[i]];site.note=null;
  sync(null);(document.querySelector(qSel(key,`[data-profile-question-move$=",${n}"]:not([disabled])`))||document.querySelector(qSel(key,'[data-profile-question-move]')))?.focus({preventScroll:true});
 }
 function qMoveTo(from,target){
  const d=site?.q.draft;if(!d||locked())return;const a=d.findIndex(x=>x.key===from),b=d.findIndex(x=>x.key===target);if(a<0||b<0||a===b)return;
  const [row]=d.splice(a,1);d.splice(b,0,row);site.note=null;sync(null);
 }
 function questionForm(item){
  const {esc}=env;
  return field('質問文',true,'question.text',`<input name="Text" maxlength="200" required value="${esc(item?.text||'')}">`)
   +field('形式',false,'question.type',`<select name="Type" ${item?'disabled':''}><option value="Text">自由記述</option><option value="YesNo" ${item?.type==='YesNo'?'selected':''}>YES / NO</option></select>`)
   +'<p class="tiny muted">ユーザーのプロフィールに表示する設問です。回答形式は作成後に変更できません。</p>';
 }
 // 追加・編集・削除の確認（del）。下書きへ反映するだけで、保存は編集barの「変更を保存」。
 function openQuestion(key,origin,del){
  const d=dialog();if(!site?.editing||locked()||d.open||flow||pmodal)return;
  const item=key?site.q.draft.find(x=>x.key===key):null;if(key&&!item||del&&item.hasAnswers)return;
  pmodal={kind:'question',key,stage:del?'delete':'edit',origin:origin||$('#add-profile-question'),done:null};
  d.dataset.adminUsersEditor='true';
  if(del){chrome('プロフィール設問を削除','<p>回答のない設問を削除しますか？</p>','下書きで削除',true);d.showModal();return;}
  chrome(item?'プロフィール設問を編集':'プロフィール設問を追加',questionForm(item),'下書きに反映',true);
  bindHelp($('#dialog-body'));
  d.showModal();$('#dialog-body [name=Text]').focus();
 }
 function questionSubmit(){
  const m=pmodal;if(!m)return;
  if(!site?.editing||locked()){dialog().close();return;}
  const q=site.q;
  if(m.stage==='delete'){
   const i=q.draft.findIndex(x=>x.key===m.key);
   if(i>=0&&!q.draft[i].hasAnswers){const [x]=q.draft.splice(i,1);if(x.id)q.deleted.push(x.id);}
   site.note=null;m.done='#add-profile-question';dialog().close();closePreset();return;
  }
  const body=$('#dialog-body'),value=body.querySelector('[name=Text]').value.trim(),type=m.key?q.draft.find(x=>x.key===m.key)?.type:body.querySelector('[name=Type]').value;
  const error=!textOk(value)?QF.text:type!=='Text'&&type!=='YesNo'?QF.type:!m.key&&q.draft.length>=QUESTION_MAX?QF.count:'';
  if(error){$('#modal-error').textContent=error;return;}
  if(m.key){const x=q.draft.find(y=>y.key===m.key);if(x)x.text=value;m.done=qSel(m.key,'[data-profile-question-edit]');}
  else{const key='pq-new:'+(++q.seq);q.draft.push({key,id:null,text:value,type,enabled:true,hasAnswers:false,orig:null});m.done=qSel(key,'[data-profile-question-edit]');}
  site.note=null;dialog().close();closePreset();
 }
 // 他の画面・操作で版が進んだ、または回答が付いたとき、明示的に最新を読み込み、下書きを重ねる（自動では上書きしない）。
 async function reloadQuestions(){
  const s=site,q=s?.q;if(!s?.editing||locked())return;
  s.busy=true;sync(null);let latest;
  try{latest=await readQuestions();}catch(e){
   if(site!==s||!s.editing)return;s.busy=false;
   if(e.unauthorized){env.unauthorized();return;}
   s.note={text:'最新のプロフィールの追加設問を読み込めませんでした。下書きは保持しています。時間をおいてもう一度お試しください。',error:true};sync(null);return;
  }
  if(site!==s||!s.editing)return;
  const old=new Set(q.base.questions.map(x=>x.id)),lat=new Map(latest.questions.map(x=>[x.id,x])),have=new Set(q.draft.filter(x=>x.id).map(x=>x.id));
  const next=q.draft.map(x=>{
   if(!x.id)return x;
   const l=lat.get(x.id);
   if(!l)return {...x,key:'pq-new:'+(++q.seq),id:null,hasAnswers:false,orig:null}; // 他の操作で削除された項目は、下書きの内容を新規として残す
   const textTouched=!x.orig||x.text!==x.orig.text,enabledTouched=!x.orig||x.enabled!==x.orig.enabled; // 自分が変えた項目だけ残し、変えていない項目は最新の値にする
   return {...x,text:textTouched?x.text:l.text,enabled:enabledTouched?x.enabled:l.enabled,type:l.type,hasAnswers:l.hasAnswers,orig:{text:l.text,enabled:l.enabled}};
  });
  let restored=0;
  const deleted=q.deleted.filter(id=>{const l=lat.get(id);if(!l)return false; // 他の操作ですでに削除された
   if(l.hasAnswers){ // 他の操作で回答が付いた設問は削除できない。削除を取り消して下書きへ戻す
    restored++;const at=latest.questions.findIndex(x=>x.id===id),prev=latest.questions.slice(0,at).reverse().find(x=>next.some(y=>y.id===x.id));
    const row=toQDraft([l])[0],pos=prev?next.findIndex(y=>y.id===prev.id)+1:0;next.splice(pos,0,row);return false;}
   return true;});
  for(const x of latest.questions)if(!have.has(x.id)&&!old.has(x.id)&&!deleted.includes(x.id)&&!next.some(y=>y.id===x.id))next.push(toQDraft([x])[0]); // 他の操作で追加された項目
  Object.assign(q,{draft:next,deleted,base:latest,conflict:false,pending:null});
  Object.assign(s,{busy:false,note:{text:'最新のプロフィールの追加設問を読み込み、下書きを重ねました。'+(restored?'回答が付いた設問は削除から外し、使用停止にできます。':'')+'内容を確認して「変更を保存」してください。'}});
  sync('#add-profile-question');
 }

 // ---- 全体管理者の権限（WP22 PR②） ----
 // 項目別の固定文言（サーバーの 400 の code・409 の code と対応。入力値・名前・対象IDは含めない）。
 const RF={
  body:'入力内容を確認してください。',operationId:'入力内容を確認してください。',changes:'入力内容を確認してください。',userId:'入力内容を確認してください。',
  roleChanged:'対象の権限が他の操作で更新されています（自動では上書きしません）。「最新を読み込む」で最新の内容に下書きを重ね、確認してもう一度保存してください。',
  privileged:'特権アカウントの権限は変更できません。下書きからその変更を外してください。「最新を読み込む」で対象の状態を確認できます。',
  notEligible:'有効でメール確認済み、かつ復旧中でないアカウントだけを全体管理者にできます。下書きを見直してください。「最新を読み込む」で対象の状態を確認できます。',
  lastAdmin:'使える全体管理者がいなくなるため保存できません。下書きを見直してください。'
 };
 const ROLE_CONFLICT=['roleChanged','privileged','notEligible','lastAdmin'],ROLE_RELOAD=['roleChanged','privileged','notEligible'];
 // 復旧が進行中か（サーバーの付与資格と同じ見方：EmailConfirmed／HostPrepared、期限内の Pending）。表示のための写しで、最終判断はサーバー。
 const recoveryActive=rec=>!!rec&&(rec.status==='EmailConfirmed'||rec.status==='HostPrepared'||rec.status==='Pending'&&(!rec.expiresAt||!(Date.parse(rec.expiresAt)<=Date.now())));
 // 付与できない理由（解除は資格を問わない）。既存のDTOだけから計算する（DTOは変えない）。
 function grantReason(u){
  if(!u.enabled)return 'アカウントが停止中のため、全体管理者にできません。';
  if(!u.emailConfirmed)return 'メールアドレスが未確認のため、全体管理者にできません。';
  if(recoveryActive(u.recovery))return '復旧が進行中のため、全体管理者にできません。復旧の完了または取消の後に付与できます。';
  return '';
 }
 // ユーザー詳細モーダルの権限チェックは表示専用（権限の付与・解除はこの画面だけ）。reason＝チェックが無効な理由。
 const roleCan=u=>!u.privileged&&acctState(u).can;
 function roleView(u){
  if(u.privileged)return {reason:'特権アカウントは全体管理権限の解除・付与ができません（サーバーの運用者の手順で管理します）。'};
  return {reason:'チェックを変えて「権限を保存」を押すと確定します。'};
 }

 // ---- テーマ（WP22 PR⑥） ----
 // サイトの既定テーマ（配色・明るさ）とテーマ定義（追加・改名・色・削除）を、同じ編集モードの下書きにする。保存は POST /api/ui/themes（保存順：サイト設定の次）。
 // 編集用GET（/api/ui/themes/editor）と、個人設定の優先の判定に使う本人の編集用GET（/api/ui/appearance/editor）は、編集モードに入るときだけ読む（画面表示・自動再取得では読まない）。
 // 下書きのプレビューは SemAppearanceView.preview（CSS変数・data属性を重ねるだけ。送信・保存なし）。取消・ルート移動・401・ログアウト・pagehide で確定値へ戻す。
 const THEME_NAME_MAX=30,THEME_CUSTOM_MAX=40,COLORS=['accent','background','surface','text'],COLOR_LABEL={accent:'アクセント',background:'背景',surface:'パネル背景',text:'文字色'};
 const THEME_INUSE='使用中のテーマは削除できません。先に設定を変更してください。',THEME_HELP='任意項目です。候補から選択してください。'; // 入力説明は固定mock（annotate）の文言
 // 固定文言（サーバーの 400／409 の code と対応。入力値・名前・IDは含めない）。mock（event-features.js）の「テーマ名を指定してください」「色を選択してください」を先頭に使う。
 const TF={
  name:'テーマ名を指定してください（30文字以内）。使えない文字（制御文字など）は入力できません。',color:'色を選択してください',
  duplicate:'テーマ名が重複しています（大文字・小文字の違いは同じ名前として扱います）。',count:'カスタムテーマは40件までです。',
  builtIn:'組み込みのテーマは削除できません。',themeId:'対象のテーマを確認できません。「最新を読み込む」で最新の内容を確認してください。',
  siteTheme:'サイトの既定テーマに、存在しないテーマが選ばれています。選び直してください。',mode:'明るさの選択を確認してください。',
  body:'入力内容を確認してください。',operationId:'入力内容を確認してください。',
  themeVersion:'テーマは他の画面・操作で更新されています（自動では上書きしません）。「最新を読み込む」で最新の内容に下書きを重ね、確認してもう一度保存してください。',
  siteVersion:'サイトの既定テーマは他の画面・操作で更新されています（自動では上書きしません）。「最新を読み込む」で最新の内容に下書きを重ね、確認してもう一度保存してください。',
  themeInUse:THEME_INUSE
 };
 const THEME_CONFLICT=['themeVersion','siteVersion','themeInUse'],THEME_RELOAD=['themeVersion','siteVersion'];
 const HEX_UP=/^#[0-9A-F]{6}$/,HEX_ANY=/^#[0-9A-Fa-f]{6}$/,MODES=['system','light','dark'];
 const tfresh=()=>({base:null,draft:null,deleted:[],seq:0,unknown:false,pending:null,conflict:false,personal:null,inuse:null,busy:false,loading:false,failed:false,note:null});
 let themeController=null;
 const tItem=x=>({key:x.id,id:x.id,name:x.name,accent:x.accent,background:x.background,surface:x.surface,text:x.text,builtIn:x.builtIn,version:x.version,inUse:x.inUse,blocked:false});
 const tSame=(a,b)=>!!b&&a.name===b.name&&COLORS.every(k=>a[k].toUpperCase()===b[k].toUpperCase());
 const tDraftOf=base=>({themes:base.themes.map(tItem),siteTheme:base.site.themeId,siteMode:base.site.mode,siteStyle:base.site.style??null});
 const themeNameOk=n=>{const m=n.trim(),c=points(m);return c>=1&&c<=THEME_NAME_MAX&&!BADCHAR.test(m)&&!LONE.test(m);};
 const customCount=list=>list.filter(x=>!x.builtIn).length;
 const themeSiteChanged=()=>{const t=site.th;return t.draft.siteTheme!==t.base.site.themeId||t.draft.siteMode!==t.base.site.mode||t.draft.siteStyle!==(t.base.site.style??null);};
 const themeChanged=()=>{const t=site.th;return t.draft.themes.filter(x=>x.id&&!tSame(x,t.base.themes.find(b=>b.id===x.id)));};
 const themeDirty=()=>{const t=site?.th;return !!t?.draft&&!!t.base&&(t.draft.themes.some(x=>!x.id)||t.deleted.length>0||themeChanged().length>0||themeSiteChanged());};
 // 保存前の事前検査（サーバーが最終判断）。問題が無ければ空文字。
 function themeListError(){
  const d=site.th.draft;
  if(!d.themes.every(x=>themeNameOk(x.name)))return 'name';
  if(!d.themes.every(x=>COLORS.every(k=>HEX_ANY.test(x[k]))))return 'color';
  if(new Set(d.themes.map(x=>norm(x.name))).size!==d.themes.length)return 'duplicate';
  return customCount(d.themes)>THEME_CUSTOM_MAX?'count':'';
 }
 // 編集用読取・保存応答の形式検査（GET は themes・site、POST は created も）。色は大文字の #RRGGBB。
 function tValid(v,saved){
  if(!keys(v,saved?'created,site,themes':'site,themes')||!Array.isArray(v.themes)||v.themes.length>200||!keys(v.site,'mode,style,themeId,version'))return false;
  const ids=new Set();
  if(!v.themes.every(x=>{
   if(!keys(x,'accent,background,builtIn,id,inUse,name,surface,text,version')||!id(x.id)||ids.has(x.id)||!text(x.name,256)||x.name.length<1||typeof x.builtIn!=='boolean'||typeof x.inUse!=='boolean'||!Number.isSafeInteger(x.version)||x.version<0||!COLORS.every(k=>typeof x[k]==='string'&&HEX_UP.test(x[k])))return false;
   ids.add(x.id);return true;
  }))return false;
  const s=v.site;
  if(!(s.themeId===null||ids.has(s.themeId))||!(s.mode===null||MODES.includes(s.mode))||!Number.isSafeInteger(s.version)||s.version<0)return false;
  return !saved||Array.isArray(v.created)&&v.created.length<=100&&v.created.every(c=>keys(c,'id,key')&&/^new-[0-9]{1,3}$/.test(c.key)&&ids.has(c.id));
 }
 const tRead=v=>({themes:v.themes.map(x=>({id:x.id,name:x.name,accent:x.accent,background:x.background,surface:x.surface,text:x.text,builtIn:x.builtIn,version:x.version,inUse:x.inUse})),site:{themeId:v.site.themeId,mode:v.site.mode,style:v.site.style??null,version:v.site.version}});
 async function readThemes(signal){
  const r=await fetch('/api/ui/themes/editor',{cache:'no-store',credentials:'same-origin',signal});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok)throw Error('themes');
  const t=await r.text();if(t.length>262144)throw Error('themes');
  const v=JSON.parse(t);if(!tValid(v,false))throw Error('themes');
  return tRead(v);
 }
 // 本人（個人の層）が配色・明るさを選んでいるか。選んでいればサイト既定は本人の画面には見えない（個人が優先）。
 async function readPersonal(signal){
  const r=await fetch('/api/ui/appearance/editor',{cache:'no-store',credentials:'same-origin',signal});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok)throw Error('appearance');
  const t=await r.text();if(t.length>1048576)throw Error('appearance');
  const v=JSON.parse(t);if(!window.SemAppearanceView.editorValid(v,env.actor,null))throw Error('appearance');
  return {color:v.color,mode:v.mode,style:v.style??null};
 }
 const swatch=c=>HEX_ANY.test(c)?c:'#555555';
 // サイトのテーマ設定（1枠）。サイトの既定テーマ（配色・明るさ）・テーマ定義（追加・改名・色・削除）をまとめ、編集モードに入らずに最初から編集できる。
 // 変更（下書き）が1つ以上あるときだけ、枠の中に「変更を保存」「キャンセル」を出す。ほかの設定区画の編集モードとは独立（互いに邪魔しない）。
 const tLive=()=>!!site?.th?.draft&&!!site.th.base;
 const tLock=()=>!!site?.th&&(site.th.busy||site.th.unknown);
 const themeKeep=()=>{const t=site?.th;return !!t?.draft&&(themeDirty()||t.busy||t.unknown||!!t.pending);};
 // 自動再取得を止める条件：下書き・保存中・結果不明・テーマの入力欄にフォーカスがある・テーマのモーダルを開いている。
 const themeHolding=()=>{const t=site?.th;return !!t?.draft&&(themeKeep()||!!document.activeElement?.closest?.('#admin-site-theme')||pmodal?.kind==='theme');};
 function themePanel(){
  const {esc}=env,t=site.th,head='<section class="panel" id="admin-site-theme"><h2>サイトのテーマ設定</h2>';
  if(!t.draft)return head+(t.failed?'<p id="admin-themes-error" role="alert">テーマの設定を読み込めませんでした。時間をおいてもう一度お試しください。</p><button type="button" id="retry-admin-themes" class="compact">再読み込み</button>':'<p class="tiny muted" id="admin-themes-loading" role="status">テーマの設定を読み込んでいます。</p>')+'</section>';
  const d=t.draft,lock=tLock(),off=lock?'disabled':'';
  const options=(list,value,unset)=>`<option value="" ${value===null?'selected':''}>${unset}</option>`+list.map(([v,n])=>`<option value="${esc(v)}" ${v===value?'selected':''}>${esc(n)}</option>`).join('');
  const color=options(d.themes.map(x=>[x.key,x.name]),d.siteTheme,'（未設定：標準の配色）');
  const mode=options([['system','端末設定に従う'],['light','ライト'],['dark','ダーク']],d.siteMode,'（未設定：端末設定に従う）');
  const style=options(window.SemAppearanceView.styles.map(x=>[x.id,x.name]),d.siteStyle,'（未設定：A やわらか）');
  const p=t.personal,hidden=p?[p.color!==null&&'配色',p.mode!==null&&'明るさ',p.style!==null&&'画面デザイン'].filter(Boolean):[];
  const field=(label,id,html)=>`<label data-field-extra="" data-explicit-required="false"><span class="compact-caption">${label}<span class="field-status">任意</span></span><span class="field-help" data-extra-text="${esc(THEME_HELP)}"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span><select id="${id}" aria-label="サイトの既定の${label}" ${off}>${html}</select></label>`;
  const rows=d.themes.map(x=>`<div class="theme-definition"><span class="theme-swatch" style="background:${swatch(x.accent)}"></span><strong>${esc(x.name)}</strong><button type="button" class="compact" data-theme-edit="${esc(x.key)}" ${off}>編集</button>${x.builtIn?'':`<button type="button" class="compact danger" data-theme-delete="${esc(x.key)}" ${off}>削除</button>`}</div>`).join('');
  const dirtyNow=themeDirty()||t.unknown;
  const bar=dirtyNow?`<div id="theme-bar" role="group" aria-label="テーマ設定の保存" style="display:flex;justify-content:space-between;align-items:center;gap:12px;flex-wrap:wrap;padding:10px 14px;border:2px solid var(--edit);border-radius:10px;margin:14px 0 4px;background:var(--surface)"><span id="theme-dirty-label">${t.busy?'保存しています':t.unknown?'保存結果を確認できていません':'テーマ設定に未保存の変更があります'}</span><div class="actions"><button type="button" id="theme-cancel" ${t.busy?'disabled':''}>キャンセル</button><button type="button" id="theme-save" class="primary" ${t.busy?'disabled':''}>${t.unknown?'保存結果を確認する':'変更を保存'}</button></div></div>`:'';
  return `${head}${themeNotice?`<p id="admin-themes-notice" class="notice" role="status">${esc(themeNotice)}</p>`:''}${t.note?`<p id="theme-status" ${t.note.error?'role="alert"':'class="notice" role="status"'}>${esc(t.note.text)}</p>`:''}<div class="form-grid">${field('配色','site-theme-color',color)}${field('明るさ','site-theme-mode',mode)}${field('画面デザイン','site-theme-style',style)}</div>${hidden.length?`<p class="tiny muted" id="site-theme-personal" role="status">あなたは個人の表示設定で${hidden.join('・')}を選んでいるため、この画面ではサイトの既定の${hidden.join('・')}は反映されません（個人設定が優先されます）。ほかの利用者には、個人設定がなければサイトの既定が使われます。</p>`:''}<p class="tiny muted">サイトの既定の配色と明るさです。テーマ（配色）の追加・編集・削除もここで行い、変更すると「変更を保存」が出ます。組み込みのテーマも名前・色を編集できます（削除はできません）。</p>${t.conflict?`<div class="actions"><button type="button" id="theme-reload" class="compact" ${off}>最新を読み込む</button></div>`:''}<div class="actions"><button type="button" class="compact" data-custom-css="site" ${off}>サイトのカスタムCSSを編集…</button></div><button id="add-system-theme" class="primary" type="button" ${off}>＋ テーマを追加</button>${rows}${bar}</section>`;
 }
 function replaceThemePanels(){
  const old=$('#admin-site-theme');if(!old)return;
  const t=document.createElement('template');t.innerHTML=themePanel();old.replaceWith(t.content.firstElementChild);bindThemes();
 }
 // 描き直し＋プレビュー。focus は描き直し後に戻す先のセレクター。
 function themeRepaint(focus){
  replaceThemePanels();themePreview();
  if(focus)document.querySelector(focus)?.focus({preventScroll:true});
 }
 // テーマの編集用GETと本人の編集用GETを、サービス管理の共通設定を開いたとき1回だけ読む（自動再取得では読み直さない）。
 async function themeLoad(){
  const s=site,t=s?.th;if(!t||t.loading||t.busy)return;
  t.loading=true;t.failed=false;themeController?.abort();const controller=themeController=new AbortController();let themes,personal;
  try{[themes,personal]=await Promise.all([readThemes(controller.signal),readPersonal(controller.signal)]);}
  catch(e){
   controller.abort();if(site!==s||s.th!==t||themeController!==controller)return;
   t.loading=false;themeController=null;
   if(e.unauthorized){env.unauthorized();return;}
   t.failed=true;replaceThemePanels();return;
  }
  if(site!==s||s.th!==t||themeController!==controller)return;
  t.loading=false;themeController=null;
  Object.assign(t,{base:themes,draft:tDraftOf(themes),deleted:[],personal,failed:false,conflict:false,pending:null,unknown:false,inuse:null,note:null});
  themeRepaint();
 }
 function themeCancel(){
  const s=site,t=s?.th;if(!t?.draft||t.busy)return;
  if(t.unknown){ // 直前の保存の結果は確認できていない。下書きを捨て、保存済みの最新の内容を読み直す。
   s.th=tfresh();window.SemAppearanceView?.restore();themeNotice='キャンセルしました。直前の保存の結果は確認できていません。表示は最新の保存済みの内容です。';replaceThemePanels();themeLoad();return;
  }
  Object.assign(t,{draft:tDraftOf(t.base),deleted:[],pending:null,conflict:false,inuse:null,note:null});
  window.SemAppearanceView?.restore();themeRepaint('#site-theme-color');
 }
 // 保存（POST /api/ui/themes の1要求）。事前検査→送信→正しい成功応答だけ受け入れる。通信失敗・5xx・不正な成功応答は結果不明として同じ要求で再送する。
 async function themeCommit(){
  const s=site,t=s?.th;if(!t?.draft||t.busy||!(themeDirty()||t.unknown))return;
  if(!t.pending){const code=themeListError();if(code){t.note={text:`${TF[code]} 下書きは保持しています。`,error:true};themeRepaint();return;}}
  t.busy=true;t.note=null;themeNotice='';if(!t.pending)t.pending=themeBuild();themeRepaint();
  let r;try{r=await postJson('/api/ui/themes',t.pending);}catch{r={status:0};}
  if(site!==s||s.th!==t)return; // 送信中に破棄された（失効・移動）。結果は表示しない。
  if(r.status===401){env.unauthorized();return;}
  t.busy=false;
  if(themeApply(r)){window.SemAppearanceView?.restore();themeRepaint();env.reload();return;}
  const fail=(text,extra)=>{t.unknown=false;t.pending=null;Object.assign(t,extra||{});t.note={text:`${text} 下書きは保持しています。`,error:true};themeRepaint('#theme-save');};
  if(r.status===400)return fail(TF[r.json?.code]||TF.body);
  if(r.status===403)return fail('この操作はこのログイン状態では使用できません（全体管理者の権限が必要です）。');
  if(r.status===409){
   const code=r.json?.code;
   if(THEME_CONFLICT.includes(code)){if(code==='themeInUse')themeInUseRestore(r);fail(TF[code],{conflict:THEME_RELOAD.includes(code)});themeInUseOpen();return;}
   return fail('この操作番号は別の内容で使用済みです。内容を確認して、もう一度保存してください。');
  }
  if(r.status===429)return fail('操作が多すぎます。しばらく待ってからもう一度お試しください。');
  t.unknown=true;t.note={text:UNKNOWN,error:true};themeRepaint('#theme-save');
 }
 function bindThemes(){
  for(const hint of document.querySelectorAll('#admin-site-theme .field-help')){const b=hint.querySelector('button');b.onclick=e=>{e.preventDefault();showSiteHelp(b);};b.onfocus=()=>showSiteHelp(b);b.onmouseenter=()=>showSiteHelp(b);b.onmouseleave=hideSiteHelp;b.onblur=hideSiteHelp;}
  const retry=$('#retry-admin-themes');if(retry)retry.onclick=()=>{site.th.failed=false;replaceThemePanels();themeLoad();};
  const reload=$('#theme-reload');if(reload)reload.onclick=reloadThemes;
  if(!tLive())return;
  const t=site.th,d=t.draft,root=$('#admin-site-theme');
  $('#add-system-theme').onclick=()=>openTheme(null);
  root.querySelectorAll('[data-theme-edit]').forEach(b=>{b.onclick=()=>openTheme(b.dataset.themeEdit,b);});
  root.querySelectorAll('[data-theme-delete]').forEach(b=>{b.onclick=()=>openThemeDelete(b.dataset.themeDelete,b);});
  const color=$('#site-theme-color'),mode=$('#site-theme-mode'),style=$('#site-theme-style');
  color.onchange=()=>{if(tLock())return;d.siteTheme=color.value===''?null:color.value;t.note=null;themeRepaint('#site-theme-color');};
  mode.onchange=()=>{if(tLock())return;d.siteMode=mode.value===''?null:mode.value;t.note=null;themeRepaint('#site-theme-mode');};
  style.onchange=()=>{if(tLock())return;d.siteStyle=style.value===''?null:style.value;t.note=null;themeRepaint('#site-theme-style');};
  const save=$('#theme-save'),cancel=$('#theme-cancel');if(save)save.onclick=themeCommit;if(cancel)cancel.onclick=themeCancel;
 }
 // 下書きを、いま本人に見える配色・明るさへ反映する（本人の個人設定が優先。なければサイト既定。どちらもなければ標準）。確定済みと同じなら重ねない。
 function themePreview(){
  const A=window.SemAppearanceView,t=site?.th;if(!A||!tLive()||!t.personal)return;
  if(!themeDirty()){A.restore();return;}
  const d=t.draft,pick=t.personal.color??d.siteTheme??'green',th=d.themes.find(x=>x.key===pick)||d.themes.find(x=>x.key==='green');
  if(!th){A.restore();return;}
  A.preview({colors:{accent:th.accent,background:th.background,surface:th.surface,text:th.text},mode:t.personal.mode??d.siteMode??'system',style:t.personal.style??d.siteStyle??'soft',themeId:th.key,builtIn:th.builtIn});
 }
 function themeForm(item){
  const {esc}=env,t=item||{name:'',accent:'#416d78',background:'#f2f7f8',surface:'#ffffff',text:'#20343a'};
  return `<label>テーマ名<input name="ThemeName" required maxlength="${THEME_NAME_MAX}" value="${esc(t.name)}"></label>`+COLORS.map(k=>`<label>${COLOR_LABEL[k]}<input type="color" name="Theme${k[0].toUpperCase()+k.slice(1)}" value="${esc(String(t[k]).toLowerCase())}"></label>`).join('')
   +'<p class="tiny muted">ライト表示の配色です。ダーク表示では背景を暗くし、アクセントを明るくします。文字が読みやすい組み合わせにしてください。変更は下書きで、最後の「変更を保存」で確定します。</p>';
 }
 function openTheme(key,origin){
  const d=dialog();if(!tLive()||tLock()||d.open||flow||pmodal)return;
  const item=key?site.th.draft.themes.find(x=>x.key===key):null;if(key&&!item)return;
  pmodal={kind:'theme',key,stage:'edit',origin:origin||$('#add-system-theme'),done:null};
  d.dataset.adminUsersEditor='true';
  chrome(item?'テーマを編集':'テーマを追加',themeForm(item),'下書きに反映',true);
  d.showModal();$('#dialog-body [name=ThemeName]').focus();
 }
 // 下書きで使用中か（サイト既定に選んでいる、または保存済みの参照がある）。保存済みの参照がサイト既定だけで、下書きでサイト既定を外したときは、同じ要求で削除できるため許す（最終判断はサーバー）。
 function themeUsed(item){
  const t=site.th,d=t.draft;
  if(d.siteTheme===item.key||item.blocked)return true;
  if(!item.id)return false;
  return t.personal?.color===item.id||item.inUse&&!(t.base.site.themeId===item.id&&d.siteTheme!==item.id);
 }
 function openThemeDelete(key,origin){
  const d=dialog();if(!tLive()||tLock()||d.open||flow||pmodal)return;
  const item=site.th.draft.themes.find(x=>x.key===key);if(!item||item.builtIn)return;
  const used=themeUsed(item);
  pmodal={kind:'theme',key,stage:used?'inuse':'delete',origin,done:null};d.dataset.adminUsersEditor='true';
  if(used)chrome('テーマの削除',`<p>${THEME_INUSE}</p>`,'閉じる',true);else chrome('テーマを削除','<p>未使用のテーマを削除しますか？</p>','下書きで削除',true);
  d.showModal();
 }
 // サーバーが 409 themeInUse を返したテーマを、削除の下書きから戻す（その削除は確定していない）。使用中の案内は保存の失敗表示の後に出す。
 function themeInUseRestore(r){
  const t=site.th,i=t.deleted.findIndex(x=>x.id===r.json?.id);t.inuse=null;
  if(i<0)return;
  const [dd]=t.deleted.splice(i,1),item={...dd.item,inUse:true,blocked:true};t.draft.themes.splice(Math.min(dd.at,t.draft.themes.length),0,item);t.inuse=item.key;
 }
 function themeInUseOpen(){
  const t=site?.th;if(!tLive()||!t?.inuse)return;const key=t.inuse;t.inuse=null;
  if(!dialog().open&&!pmodal&&t.draft.themes.some(x=>x.key===key))openThemeDelete(key,$(`[data-theme-delete="${attr(key)}"]`));
 }
 function themeSubmit(){
  const m=pmodal;if(!m)return;
  if(!tLive()||tLock()){dialog().close();return;}
  const t=site.th,d=t.draft;
  if(m.stage==='inuse'){m.done=`[data-theme-delete="${attr(m.key)}"]`;dialog().close();closePreset();return;}
  if(m.stage==='delete'){
   const i=d.themes.findIndex(x=>x.key===m.key);
   if(i>=0&&!d.themes[i].builtIn&&!themeUsed(d.themes[i])){const [x]=d.themes.splice(i,1);if(x.id)t.deleted.push({id:x.id,version:x.version,item:x,at:i});}
   t.note=null;m.done='#add-system-theme';dialog().close();closePreset();return;
  }
  const body=$('#dialog-body'),name=body.querySelector('[name=ThemeName]').value.trim(),values={};
  for(const k of COLORS)values[k]=String(body.querySelector(`[name=Theme${k[0].toUpperCase()+k.slice(1)}]`).value);
  const error=!themeNameOk(name)?TF.name:!COLORS.every(k=>HEX_ANY.test(values[k]))?TF.color:d.themes.some(x=>x.key!==m.key&&norm(x.name)===norm(name))?TF.duplicate:!m.key&&customCount(d.themes)>=THEME_CUSTOM_MAX?TF.count:'';
  if(error){$('#modal-error').textContent=error;return;}
  const up=Object.fromEntries(COLORS.map(k=>[k,values[k].toUpperCase()]));
  if(m.key){const x=d.themes.find(y=>y.key===m.key);if(x)Object.assign(x,{name},up);m.done=`[data-theme-edit="${attr(m.key)}"]`;}
  else{const key='th-new:'+(++t.seq);d.themes.push({key,id:null,name,...up,builtIn:false,version:0,inUse:false,blocked:false});m.done=`[data-theme-edit="${attr(key)}"]`;}
  t.note=null;dialog().close();closePreset();
 }
 // 保存する要求。新規は key（new-1〜）、既存の変更は id と読込時の版、削除は id と版。サイト既定は変えたときだけ（版は読込時）。
 function themeBuild(){
  const t=site.th,d=t.draft,wire=new Map(),changed=themeChanged();let n=0;
  for(const x of d.themes)if(!x.id)wire.set(x.key,'new-'+(++n));
  const row=x=>({id:x.id,key:x.id?null:wire.get(x.key),expectedVersion:x.id?x.version:0,name:x.name.trim(),accent:x.accent.toUpperCase(),background:x.background.toUpperCase(),surface:x.surface.toUpperCase(),text:x.text.toUpperCase()});
  const theme=d.siteTheme===null?null:wire.has(d.siteTheme)?{key:wire.get(d.siteTheme)}:{id:d.siteTheme};
  return JSON.stringify({operationId:uuid(),upserts:d.themes.filter(x=>!x.id||changed.includes(x)).map(row),deleted:t.deleted.map(x=>({id:x.id,expectedVersion:x.version})),site:themeSiteChanged()?{expectedVersion:t.base.site.version,theme,mode:d.siteMode,style:d.siteStyle}:null});
 }
 // 成功応答の検査：送った内容が保存後の状態に現れている応答だけを受け入れる。違う形の200は結果不明として扱う。
 function themeApply(r){
  const t=site.th;let sent;try{sent=JSON.parse(t.pending);}catch{return false;}
  const v=r.json;if(!(r.status===200&&tValid(v,true)))return false;
  const fresh=sent.upserts.filter(u=>u.id===null),made=new Map(v.created.map(c=>[c.key,c.id])),byId=new Map(v.themes.map(x=>[x.id,x]));
  if(v.created.length!==fresh.length||made.size!==fresh.length||!fresh.every(u=>made.has(u.key)))return false;
  for(const u of sent.upserts){const x=byId.get(u.id??made.get(u.key));if(!x||x.name!==u.name||COLORS.some(k=>x[k]!==u[k])||u.id!==null&&x.version!==u.expectedVersion+1)return false;}
  if(sent.deleted.some(x=>byId.has(x.id)))return false;
  if(sent.site){const want=sent.site.theme===null?null:sent.site.theme.id??made.get(sent.site.theme.key);if(v.site.themeId!==want||v.site.mode!==sent.site.mode||(v.site.style??null)!==sent.site.style||v.site.version<sent.site.expectedVersion+1)return false;}
  const saved=tRead(v);
  Object.assign(t,{base:saved,draft:tDraftOf(saved),deleted:[],pending:null,unknown:false,conflict:false,inuse:null});
  themeNotice='テーマを保存しました。';return true;
 }
 // 他の画面・操作で版が進んだとき、明示的に最新を読み込み、下書きを重ねる（自動では上書きしない）。触っていない項目だけ最新にする。
 async function reloadThemes(){
  const s=site,t=s?.th;if(!tLive()||tLock())return;
  t.busy=true;t.note=null;themeRepaint();let latest;
  try{latest=await readThemes();}catch(e){
   if(site!==s||s.th!==t)return;t.busy=false;
   if(e.unauthorized){env.unauthorized();return;}
   t.note={text:'最新のテーマを読み込めませんでした。下書きは保持しています。時間をおいてもう一度お試しください。',error:true};themeRepaint();return;
  }
  if(site!==s||s.th!==t)return;
  const old=new Map(t.base.themes.map(x=>[x.id,x])),lat=new Map(latest.themes.map(x=>[x.id,x])),known=new Set([...t.draft.themes.filter(x=>x.id).map(x=>x.id),...t.deleted.map(x=>x.id)]),rekey=new Map(),next=[];
  for(const x of t.draft.themes){
   if(!x.id){next.push(x);continue;}
   const l=lat.get(x.id),touched=!tSame(x,old.get(x.id));
   if(!l){if(touched){const key='th-new:'+(++t.seq);rekey.set(x.key,key);next.push({...x,key,id:null,version:0,inUse:false,blocked:false});}continue;} // 他の操作で削除された。触っていれば内容を新規として残す
   if(!touched){next.push(tItem(l));continue;}
   const ox=old.get(x.id),merged=tItem(l); // 自分が変えた項目（名前・各色）だけ残し、変えていない項目は最新の値にする
   for(const k of ['name',...COLORS]){const mine=k==='name'?x[k]!==ox[k]:x[k].toUpperCase()!==ox[k].toUpperCase();if(mine)merged[k]=x[k];}
   next.push({...x,...merged,key:x.key,version:l.version,inUse:l.inUse,blocked:false});
  }
  for(const x of latest.themes)if(!known.has(x.id)&&!old.has(x.id))next.push(tItem(x)); // 他の操作で追加された
  const deleted=t.deleted.filter(x=>lat.has(x.id)).map(x=>({...x,version:lat.get(x.id).version,item:{...x.item,version:lat.get(x.id).version,inUse:lat.get(x.id).inUse,blocked:false}}));
  const d=t.draft,b=t.base.site,l=latest.site;let siteTheme=d.siteTheme===b.themeId?l.themeId:d.siteTheme;
  siteTheme=siteTheme!==null&&rekey.has(siteTheme)?rekey.get(siteTheme):siteTheme;if(siteTheme!==null&&!next.some(x=>x.key===siteTheme))siteTheme=null;
  Object.assign(t,{base:latest,draft:{themes:next,siteTheme,siteMode:d.siteMode===b.mode?l.mode:d.siteMode,siteStyle:d.siteStyle===(b.style??null)?(l.style??null):d.siteStyle},deleted,conflict:false,pending:null,inuse:null,busy:false,note:{text:'最新のテーマを読み込み、下書きを重ねました。内容を確認して「変更を保存」してください。'}});
  themeRepaint('#add-system-theme');
 }

 // ---- 復旧API ----
 async function csrf(signal){const r=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});if(!r.ok)throw Error('csrf');const c=await r.json();if(typeof c.token!=='string')throw Error('csrf');return c.token;}
 async function api(action,body,signal){
  const token=await csrf(signal);
  const r=await fetch('/api/admin/recovery/'+action,{method:'POST',cache:'no-store',credentials:'same-origin',signal,headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(body)});
  let json=null;try{const t=await r.text();if(t.length<=70000)json=JSON.parse(t);}catch{/* 本文なしまたは非JSON */}
  return {status:r.status,json};
 }
 // 進行中の復旧の最新の状態（最小投影）。取得できなければnull（一覧の情報を使う）。
 async function liveState(operationId,signal){
  try{
   const r=await fetch('/api/admin/recovery/state',{cache:'no-store',credentials:'same-origin',signal});if(!r.ok)return null;
   const t=await r.text();if(t.length>70000)return null;const j=JSON.parse(t);if(!keys(j,'operations')||!Array.isArray(j.operations))return null;
   const o=j.operations.find(x=>x&&x.id===operationId);
   return o&&keys(o,'createdAt,emailConfirmed,expiresAt,id,mode,status,targetId')&&STATUSES.concat(['Completed']).includes(o.status)&&date(o.expiresAt)?{status:o.status,mode:o.mode,expiresAt:o.expiresAt,emailConfirmed:o.emailConfirmed===true}:null;
  }catch{return null;}
 }
 async function assertion(options,signal){
  const c=await navigator.credentials.get({publicKey:PublicKeyCredential.parseRequestOptionsFromJSON(options),signal});
  if(!c)throw Error('no-credential');return JSON.stringify(c.toJSON());
 }
 const beginError=s=>s===401?'unauthorized':s===403?E.forbidden:s===429?E.throttled:s===503?E.mail:s===400?E.target:E.fail;
 const finalError=s=>s===401?'unauthorized':s===403?E.forbidden:s===429?E.throttled:s===503?E.mail:s===400?E.rejected:E.unknown;
 // begin → 管理者本人の再認証 → 確定。トークン・credentialはこの関数の変数だけで扱う。
 async function ceremony(g,f,beginAction,beginBody,finalAction,finalBody,status){
  const c=controller;let b;
  try{b=await api(beginAction,beginBody,c.signal);}catch(e){return g!==gen?{aborted:true}:{error:E.fail};}
  if(g!==gen)return {aborted:true};
  if(b.status!==200||!b.json||typeof b.json.challengeId!=='string'||!b.json.options)return {error:beginError(b.status)};
  status('管理者本人のパスキーで再認証してください。端末の確認が表示されます。');
  let credential;
  try{credential=await assertion(b.json.options,c.signal);}
  catch(e){if(g!==gen)return {aborted:true};return {error:e.name==='NotAllowedError'||e.name==='AbortError'?E.cancelled:E.reauth};}
  if(g!==gen)return {aborted:true};
  // ここから先は確定要求。画面を閉じても中断しない（結果は閉じた後でも一覧の通知へ出す）。
  f.committing=true;status('復旧を実行しています。しばらくお待ちください。');
  try{const s=await api(finalAction,finalBody(b.json.challengeId,credential));credential=null;return s.status===200&&s.json?{ok:s.json}:{error:finalError(s.status)};}
  catch(e){credential=null;return {error:E.unknown,uncertain:true};}
 }

 // ---- モーダル ----
 const label=(name,required,html,cls)=>`<label ${cls?`class="${cls}" `:''}data-field-extra="" data-explicit-required="false"><span class="compact-caption">${name}<span class="field-status ${required?'required':'optional'}">${required?'必須':'任意'}</span></span>${html}</label>`;
 function chrome(title,html,submit,cancel){
  $('#dialog-title').textContent=title;$('#dialog-body').innerHTML=html;$('#modal-submit').textContent=submit;$('#modal-submit').disabled=false;
  const c=$('#cancel');c.hidden=!cancel;if(cancel){c.textContent='キャンセル';c.disabled=false;c.onclick=()=>dialog().close();}
  $('#modal-error').textContent='';$('#modal-form').removeAttribute('aria-busy');
 }
 function setBusy(f,on){
  f.busy=on;$('#modal-form').toggleAttribute('aria-busy',on);
  document.querySelectorAll('#dialog-body button,#dialog-body input,#dialog-body textarea,#modal-submit,#cancel').forEach(e=>{if(on){e.dataset.wasDisabled=e.disabled?'1':'';e.disabled=true;}else{e.disabled=e.dataset.wasDisabled==='1';delete e.dataset.wasDisabled;}});
 }
 const status=text=>{const p=$('#admin-users-dialog-status');if(p)p.textContent=text;};
 function stateText(row,rec){
  const {dateText}=env;
  if(!rec)return row.enabled?'有効':'停止中（復旧の記録はありません）';
  const until=rec.expiresAt?dateText(rec.expiresAt):'不明';
  return {
   Pending:`復旧リンク送信済み・本人の確認待ち（リンクの期限 ${until}）。対象のアカウントは停止中です。`,
   EmailConfirmed:'本人が保存済みメールを確認済み・新しいパスキーの登録待ち。対象のアカウントは停止中です。',
   HostPrepared:'サーバーの運用者が緊急復旧を準備済み・本人の確認待ち。',
   Expired:'復旧リンクの期限が切れました。アカウントは停止のままです（再開始できます）。',
   Cancelled:'復旧は取り消されました。失効済みの旧パスキーは戻らず、アカウントは停止のままです（再開始できます）。',
   Invalidated:'復旧は無効になりました。アカウントは停止のままの場合があります。'
  }[rec.status]||'不明';
 }
 function viewHTML(row,live,note){
  const {esc}=env,rec=row.recovery?{...row.recovery,...(live||{})}:null;
  const active=rec&&rec.mode==='Administrator'&&rec.status==='Pending';
  const reason=row.privileged?'特権アカウントの復旧は、サーバーの運用者がホスト上の手順（緊急復旧）で行います。この画面からは始められません。':row.self?'自分自身は復旧の対象にできません。パスキーを失った場合は、他の全体管理者またはサーバーの運用者に依頼してください。':!row.emailConfirmed?'メールアドレスが未確認のため、復旧リンクを送れません。':active||rec&&['EmailConfirmed','HostPrepared'].includes(rec.status)?'進行中の復旧があります。':!row.enabled&&!row.canRecover?'停止中のアカウントで、この画面の復旧の再開始の対象ではありません（別の理由で停止している場合は復旧できません）。':!row.canRecover?'現在の状態では復旧の対象にできません。':'';
  const unsupported=!supported(),st=roleView(row),shownReason=reason;
  return `<fieldset><legend>プロフィール（閲覧専用）</legend><h3>${esc(row.displayName||'（表示名なし）')}</h3><p class="tiny muted">読み方・メール・SNS・設問への回答はこの画面では取得しません。本人以外のプロフィールを管理者が編集する機能は提供しません。</p><button type="button" id="admin-profile-page">プロフィールページを開く</button></fieldset>`
   +`<fieldset><legend>権限</legend><div class="role-tags">${tags(row,esc)}</div><label class="inline" data-field-extra="" data-explicit-required="false"><span class="compact-caption">全体管理者<span class="field-status" hidden>任意</span></span><input name="IsAdmin" type="checkbox" ${row.isAdmin?'checked':''} ${roleCan(row)?'':'disabled'}></label>${roleCan(row)?`${row.self&&row.isAdmin?'<label class="inline" id="admin-role-self-row" hidden><input type="checkbox" id="admin-role-self-confirm"> 自分自身の全体管理権限を解除すると、保存後はこのアカウントでユーザー一覧・サービス管理を使えなくなることを確認しました</label>':''}<div class="actions"><button type="button" id="admin-role-save" class="compact primary" disabled>権限を保存</button></div>`:''}${st.reason&&!roleCan(row)?`<p class="tiny muted" id="admin-users-role-reason">${esc(st.reason)}</p>`:''}<p class="tiny muted" id="admin-users-role-note">他の人のプロフィールは編集できません（本人だけが編集できます）。アカウントの削除は、本人の申請を「承認待ちボックス」で承認して行います（この画面では直接削除しません）。</p><p class="tiny muted">イベント限定権限は各イベントの設定で変更します。</p></fieldset>`
   +`<fieldset id="admin-users-recovery"><legend>認証のリセット（復旧モード）</legend><p id="admin-users-recovery-state">状態：${esc(stateText(row,rec))}</p><button type="button" id="account-start-recovery" ${row.canRecover&&!unsupported?'':'disabled'}>認証をリセットする</button>${active?' <button type="button" id="account-recovery-resend">復旧リンクを再送する</button> <button type="button" id="account-recovery-cancel" class="danger">復旧を取り消す</button>':''}${shownReason?`<p class="tiny muted" id="admin-users-recovery-reason">${esc(shownReason)}</p>`:''}${unsupported&&row.canRecover?`<p class="tiny muted" role="alert">${esc(E.unsupported)}</p>`:''}<p class="tiny muted">追加確認と管理者本人のパスキー再認証の後、直ちに実行します。通常の編集の保存・取消とは独立した即時操作で、取り消しても元に戻りません。未保存の権限・他のサービス設定は確定しません。</p><p id="admin-users-dialog-status" class="tiny muted" role="status">${esc(note||'')}</p></fieldset>`;
 }
 function bindView(f){
  $('#admin-profile-page').onclick=()=>{const target=f.row.id;dialog().close();location.hash='#/profiles/'+encodeURIComponent(target);};
  $('#account-start-recovery').onclick=()=>toReset(f);
  {const box=$('#dialog-body [name=IsAdmin]'),save=$('#admin-role-save');if(box&&save&&!box.disabled){
   const selfRow=$('#admin-role-self-row'),selfBox=$('#admin-role-self-confirm');
   const sync=()=>{const changed=box.checked!==f.row.isAdmin;save.disabled=!changed;if(selfRow)selfRow.hidden=!(changed&&!box.checked);};
   box.onchange=sync;
   save.onclick=()=>doRole(f,box.checked,selfBox);}}
  const resend=$('#account-recovery-resend'),cancel=$('#account-recovery-cancel');
  if(resend)resend.onclick=()=>doResend(f);if(cancel)cancel.onclick=()=>toCancel(f);
 }
 function showView(f,live,note){f.stage='view';chrome('ユーザーアカウントの管理',viewHTML(f.row,live,note),'閉じる',false);bindView(f);}
 function toReset(f){
  const {esc}=env,row=f.row;if(!row.canRecover||row.self||row.privileged||!supported())return;f.stage='reset';
  chrome('認証リセットの追加確認',`<div class="notice">理由と管理者の再認証の後、直ちに復旧を始めます。通常の下書き保存・取消では元に戻りません。</div><p>対象：${esc(row.displayName||'（表示名なし）')}</p><p>対象の旧パスキーをすべて削除し、既存のログインを失効させ、アカウントを停止します。保存済みメールへ復旧リンクを送り、本人が確認して新しいパスキーを登録すると再び使えます。ユーザーID・権限・参加登録は維持します。</p>`
   +label('理由',true,'<textarea name="Reason" required minlength="3" maxlength="500"></textarea>')+label('上記を確認し、管理者本人のパスキーで再認証して実行する',true,'<input name="Confirmed" type="checkbox" required>','inline')
   +'<p class="tiny muted">理由は3〜500文字です。トークン・パスキーの情報はこの画面に表示しません。実メールの到達はこの画面では確認できません。</p><p id="admin-users-dialog-status" class="tiny muted" role="status"></p>','認証をリセットして即時実行',true);
  $('#dialog-body [name=Reason]').focus();
 }
 function toCancel(f){
  f.stage='cancel';chrome('復旧の取り消し',`<div class="notice">この復旧を取り消します。取り消しても、失効済みの旧パスキーとログインは戻らず、アカウントは停止のままです。</div><p>対象：${env.esc(f.row.displayName||'（表示名なし）')}</p><p>本人に送った復旧リンクは使えなくなります。取り消した後も、この画面から復旧を再開始できます。</p><p id="admin-users-dialog-status" class="tiny muted" role="status"></p>`,'復旧を取り消す',true);
 }
 function done(f,html){f.stage='done';f.busy=false;chrome('復旧の結果',html,'閉じる',false);}
 function fail(f,message,after){
  if(message==='unauthorized'){env.unauthorized();return;}
  setBusy(f,false);$('#modal-error').textContent=message;status('');if(after)after();
 }
 // 画面を閉じた後に確定要求の結果が届いたとき、モーダルへは書かず、一覧の通知へ出す。
 function afterClose(message){notice=message;env?.reload();}

 // ユーザー一覧のモーダルから、この1人の全体管理者の権限を付与・解除する（POST /api/ui/admin/users/roles。変更は1件）。
 async function doRole(f,want,selfBox){
  if(f.busy||want===f.row.isAdmin)return;
  if(f.row.self&&!want&&!selfBox?.checked){$('#modal-error').textContent='自分自身の権限の解除は、確認のチェックが必要です。';return;}
  const body=JSON.stringify({operationId:uuid(),changes:[{userId:f.row.id,expectedIsAdmin:f.row.isAdmin,isAdmin:want}]});
  setBusy(f,true);$('#modal-error').textContent='';
  let r;try{r=await rolesPost(body);}catch{r={status:0};}
  if(!dialog().open)return;
  if(r.status===401){env.unauthorized();return;}
  const v=r.json;
  if(r.status===200&&keys(v,'users')&&Array.isArray(v.users)&&v.users.length===1&&v.users[0].id===f.row.id&&v.users[0].isAdmin===want){
   f.busy=false;const name=f.row.displayName||'（表示名なし）';acctNotice=`${name} の全体管理者の権限を${want?'付与':'解除'}しました。${want?'':'解除した対象の復旧が進行中だった場合、その復旧は有効のまま残ります。'}`;dialog().close();env.reload();return;
  }
  setBusy(f,false);
  const code=v?.code;
  $('#modal-error').textContent=r.status===403||r.status===404?(RF.forbidden||'この操作はこのログイン状態では使用できません（全体管理者の権限が必要です）。'):r.status===429?'操作が多すぎます。しばらく待ってからもう一度お試しください。':(r.status===400||r.status===409)&&RF[code]?RF[code]:r.status===0||r.status>=500?'保存結果を確認できませんでした。閉じて一覧を読み込み直し、権限の状態を確認してください。':'権限を保存できませんでした。閉じて一覧を読み込み直してください。';
 }
 async function doReset(f){
  const body=$('#dialog-body'),reason=body.querySelector('[name=Reason]').value.trim(),ok=body.querySelector('[name=Confirmed]').checked,length=Array.from(reason).length;
  if(length<3||length>500||/\p{Cc}/u.test(reason)){$('#modal-error').textContent='理由は3〜500文字で入力してください。';return;}
  if(!ok){$('#modal-error').textContent='確認のチェックが必要です。';return;}
  if(!supported()){$('#modal-error').textContent=E.unsupported;return;}
  const g=gen,row=f.row;controller=new AbortController();setBusy(f,true);$('#modal-error').textContent='';status('管理者の現在権限と対象の資格を確認しています。');
  const r=await ceremony(g,f,'begin',{targetId:row.id,reason},'start',(challengeId,credential)=>({challengeId,targetId:row.id,reason,credential,confirm:true}),status);
  if(r.aborted&&g!==gen)return;
  if(g!==gen){afterClose(r.ok?'復旧を開始しました。対象の保存済みメールへ復旧リンクを送りました（到達は確認できません）。':r.error);return;}
  if(r.error)return fail(f,r.error);
  f.changed=true;f.committing=false;
  const accepted=r.ok.mailAccepted===true,until=r.ok.operation?.expiresAt?env.dateText(r.ok.operation.expiresAt):'不明';
  done(f,`<div class="notice" id="admin-users-result" role="status">${accepted?'復旧を開始しました。対象の保存済みメールへ復旧リンクを送りました（到達は確認できません）。':'復旧を開始しましたが、復旧リンクのメール送信は受け付けられませんでした。この画面から再送してください。'}</div><p>対象：${env.esc(row.displayName||'（表示名なし）')}</p><p>対象の旧パスキーはすべて削除され、既存のログインは失効し、アカウントは停止しました。取り消しても旧パスキーやログインは戻りません。</p><p>復旧リンクの期限は ${env.esc(until)} です（再送しても延びません）。対象本人がリンクから確認して新しいパスキーを登録すると、アカウントが再び使えます。</p><p class="tiny muted">サービス管理の状態表示から、再送・取り消しができます。この操作は未保存の設定を確定していません。</p>`);
 }
 async function doResend(f){
  if(f.busy||!supported())return;const g=gen,rec=f.row.recovery;if(!rec)return;controller=new AbortController();setBusy(f,true);status('管理者の現在権限と復旧の状態を確認しています。');
  const r=await ceremony(g,f,'resend-begin',{operationId:rec.operationId},'resend',(challengeId,credential)=>({operationId:rec.operationId,challengeId,credential}),status);
  if(r.aborted&&g!==gen)return;
  if(g!==gen){afterClose(r.ok?'復旧リンクを再送しました（到達は確認できません）。':r.error);return;}
  if(r.error)return fail(f,r.error);
  f.committing=false;f.changed=true;
  await refreshRow(f,r.ok.mailAccepted===true?'復旧リンクを再送しました（到達は確認できません）。旧リンクは使えなくなりました。期限は延びていません。':'復旧リンクの再送は受け付けられませんでした。しばらく待って、もう一度お試しください。');
 }
 async function doCancel(f){
  const rec=f.row.recovery;if(!rec||f.busy)return;const g=gen;controller=new AbortController();setBusy(f,true);status('復旧を取り消しています。');
  let r;try{r=await api('cancel',{operationId:rec.operationId},controller.signal);}catch{r={status:0};}
  if(g!==gen)return;
  if(r.status===401)return fail(f,'unauthorized');
  if(r.status!==200)return fail(f,r.status===403?E.forbidden:r.status===429?E.throttled:r.status===400?'この復旧は取り消せません（すでに進んだ、期限が切れた、または取り消された可能性があります）。一覧を読み直して確認してください。':E.fail);
  f.changed=true;await refreshRow(f,'復旧を取り消しました。失効済みの旧パスキーは戻らず、アカウントは停止のままです。');
 }
 // 実行後に、対象の最新の状態を読み直して表示する（成功の断定は読み直した状態に従う）。
 async function refreshRow(f,note){
  const g=gen;controller=new AbortController();
  try{
   const v=await read(env.page,controller.signal,env.actor);if(g!==gen)return;
   const row=v.users.find(u=>u.id===f.row.id);if(!row)throw Error('missing');
   const live=row.recovery?await liveState(row.recovery.operationId,controller.signal):null;if(g!==gen)return;
   f.row=row;f.busy=false;showView(f,live,note);
  }catch(e){if(g!==gen)return;if(e.unauthorized){env.unauthorized();return;}f.busy=false;done(f,`<p role="alert">${env.esc(note)}ただし、最新の状態を読み込めませんでした。閉じて一覧を読み直してください。</p>`);}
 }

 async function open(userId,origin){
  const d=dialog();if(!env||d.open||flow)return;
  const g=++gen;controller=new AbortController();const f=flow={id:userId,row:null,stage:'loading',busy:false,committing:false,changed:false,origin};
  d.dataset.adminUsersEditor='true';chrome('ユーザーアカウントの管理','<p role="status">管理者の現在権限と対象の状態を確認しています。</p>','閉じる',false);d.showModal();
  try{
   const v=await read(env.page,controller.signal,env.actor);if(g!==gen)return;
   const row=v.users.find(u=>u.id===userId);if(!row)throw Error('missing');
   const live=row.recovery?await liveState(row.recovery.operationId,controller.signal):null;if(g!==gen)return;
   f.row=row;showView(f,live,row.recovery&&!live?'最新の状態を取得できなかったため、一覧の情報を表示しています。':'');
  }catch(e){if(g!==gen)return;if(e.unauthorized){env.unauthorized();return;}f.stage='error';chrome('ユーザーアカウントの管理','<p role="alert">現在権限・対象の状態を確認できません。閉じて再読み込みしてください。</p>','閉じる',false);}
 }
 function submit(){
  if(pmodal){pmodal.kind==='question'?questionSubmit():pmodal.kind==='theme'?themeSubmit():presetSubmit();return;}
  const f=flow;if(!f||f.busy)return;
  if(f.stage==='reset')doReset(f);else if(f.stage==='cancel')doCancel(f);else dialog().close();
 }
 // ダイアログが閉じたとき（×・Escape・背景・キャンセル・閉じる）。未送信の入力は破棄する。確定要求の送信後なら中断せず結果を待つ。
 function closeEditor(){
  closePreset();
  const f=flow;if(!f)return;gen++;if(!f.committing)controller?.abort();controller=null;flow=null;
  if(f.changed)env?.reload();
  if(f.origin?.isConnected)f.origin.focus({preventScroll:true});
 }
 function reset(){themeController?.abort();themeController=null;previewFn?.(null,null);window.SemAppearanceView?.restore();enterController?.abort();enterController=null;hideSiteHelp();gen++;controller?.abort();controller=null;flow=null;env=null;notice='';site=null;pmodal=null;presetNotice='';questionNotice='';themeNotice='';themeError='';helpTip?.remove();helpTip=null;}
 // サービス管理を離れたとき（別の経路への移動）。編集中の下書きと保存の状態を捨てる。
 function discard(){themeController?.abort();themeController=null;previewFn?.(null,null);window.SemAppearanceView?.restore();enterController?.abort();enterController=null;hideSiteHelp();if(site){site=null;presetNotice='';questionNotice='';siteNotice='';themeNotice='';themeError='';}pmodal=null;}
 return Object.freeze({valid,read,readSiteSettings,readPushService,readPresets,readQuestions,mount,mountAccounts,mountDelivery,accountsEditing,submit,closeEditor,reset,discard,editing:()=>siteHeld(),holding:()=>siteHeld()||themeHolding(),active:()=>!!flow});
})();

// サービス管理の「履歴」：操作履歴（#/admin/history?f=operations）と監査履歴（?f=audit）。どちらも読取専用で、全体管理者だけ。
// 操作履歴：GET /api/ui/admin/audit（新しい順・1ページ200件・続きは next）。列は 時刻・操作者・操作項目1（システム／イベント）・操作項目2（設定項目／イベント名）・操作内容・詳細ボタン。
//   詳細：GET /api/ui/admin/audit/{id}（操作前・操作後の状態データ）。状態データが無い行は「記録されていません」と示し、無いものを成功のように見せない。
// 監査履歴：GET /api/ui/admin/approval-history（承認・否認の判断の新しい順）。列は 時刻・申請者・申請事項・確認者・承認／否認・詳細ボタン。詳細：申請理由・承認／否認の理由。
// 表示は textContent だけで組み立てる（サーバーが整形した短い文字列のみ）。
window.SemHistoryUi=(()=>{
 function el(tag,attrs,text){const n=document.createElement(tag);for(const[k,v]of Object.entries(attrs||{}))n.setAttribute(k,v);if(text!==undefined)n.textContent=text;return n;}
 const str=v=>typeof v==='string',strOrNull=v=>v===null||typeof v==='string';
 // 詳細のモーダル。rows は [見出し, 値（文字列）] の組、または {title, pairs} の区画。閉じると元のボタンへ焦点を戻す。
 function modal(title,sections,opener){
  const d=el('dialog',{class:'history-dialog','aria-labelledby':'history-dialog-title'});
  d.style.cssText='max-width:min(40rem,94vw);width:100%;padding:1rem;overflow:auto;max-height:90vh';
  d.append(el('h2',{id:'history-dialog-title'},title));
  for(const s of sections){
   if(s.title)d.append(el('h3',{},s.title));
   if(s.note){d.append(el('p',{class:'tiny muted'},s.note));}
   if(s.pairs&&s.pairs.length){const dl=el('dl',{class:'history-pairs'});for(const[k,v]of s.pairs){dl.append(el('dt',{class:'tiny muted'},k),Object.assign(el('dd',{},v),{}));dl.lastChild.style.cssText='margin:0 0 .5rem 0;white-space:pre-wrap;overflow-wrap:anywhere';}d.append(dl);}
  }
  const close=el('button',{type:'button',class:'compact'},'閉じる');close.onclick=()=>d.close();
  const bar=el('p');bar.append(close);d.append(bar);
  d.addEventListener('close',()=>{d.remove();opener?.focus?.();});
  document.body.append(d);d.showModal();return d;
 }
 // 一覧の表。heads は列見出し、rows は {cells:[文字列], open:()=>void}。最後の列は詳細ボタン。
 function table(label,heads,rows){
  const wrap=el('div',{class:'audit-scroll',tabindex:'0','aria-label':label}),t=el('table',{class:'audit-table'});
  const hr=el('tr');for(const h of heads)hr.append(el('th',{},h));hr.append(el('th',{},'詳細'));
  t.append(el('thead').appendChild(hr).parentNode);
  const body=el('tbody');
  for(const r of rows){const tr=el('tr');for(const c of r.cells)tr.append(el('td',{},c));const td=el('td'),b=el('button',{type:'button',class:'compact','aria-label':'詳細を表示',title:'詳細を表示'},'ⓘ');b.onclick=()=>r.open(b);td.append(b);tr.append(td);body.append(tr);}
  t.append(body);wrap.append(t);return wrap;
 }
 // 共通の一覧部品：取得・列の絞り込み・件数の選択・続きの読み込み・失敗の再試行。
 // cfg={api,title,note,empty,valid,heads,label,rowOf,filters:[{key,label,type:'text'|'select'|'date',options:[[値,表示]]}]}
 // 絞り込みは「絞り込む」で適用（Enterでも可）。条件・件数を変えると先頭から取り直す。条件はこの画面の中だけで持ち、URL・端末へ保存しない。
 const LIMITS=[20,50,100,200],DEFAULT_LIMIT=50;
 function list(app,options,cfg){
  let gen=0,ctl=null;const section=el('section',{class:'panel',id:cfg.id});app.replaceChildren(section);
  let rows=[],next=null,extra={},applied={},limit=DEFAULT_LIMIT;
  // 見出し・説明・絞り込み欄は1度だけ作る（入力中の欄を再描画で壊さない）。表と状態表示だけを body に描く。
  const note=el('p',{class:'tiny muted'},cfg.note+' ');const reload=el('button',{type:'button',id:cfg.id+'-reload',class:'compact'},'最新を取得');reload.onclick=()=>load(false);note.append(reload);
  const form=el('form',{id:cfg.id+'-filter',class:'history-filter',role:'search','aria-label':cfg.title+'の絞り込み'});
  form.style.cssText='display:flex;flex-wrap:wrap;gap:.5rem .75rem;align-items:flex-end;margin:.5rem 0';form.noValidate=true; // 日付が途中のときの注意は、ブラウザー標準の吹き出しでなく画面の注意（role=alert）で出す
  const fields={};
  for(const f of cfg.filters||[]){
   const lab=el('label',{class:'tiny muted'});lab.style.cssText='display:flex;flex-direction:column;gap:.15rem';lab.append(document.createTextNode(f.label));
   let c;
   if(f.type==='select'){c=el('select',{name:f.key});c.append(el('option',{value:''},'すべて'));for(const[v,t]of f.options)c.append(el('option',{value:v},t));}
   else if(f.type==='date'){c=el('input',{type:'date',name:f.key,'data-sem-picker':'date'});}
   else{c=el('input',{type:'text',name:f.key,maxlength:'50',autocomplete:'off',placeholder:'含む語'});}
   fields[f.key]=c;lab.append(c);form.append(lab);
  }
  const limLab=el('label',{class:'tiny muted'});limLab.style.cssText='display:flex;flex-direction:column;gap:.15rem';limLab.append(document.createTextNode('表示件数'));
  const limSel=el('select',{name:'limit',id:cfg.id+'-limit'});for(const n of LIMITS)limSel.append(el('option',{value:String(n)},n+'件'));limSel.value=String(DEFAULT_LIMIT);limLab.append(limSel);form.append(limLab);
  const go=el('button',{type:'submit',class:'primary compact',id:cfg.id+'-apply'},'絞り込む'),clear=el('button',{type:'button',class:'compact',id:cfg.id+'-clear'},'条件をクリア');
  form.append(go,clear);
  const err=el('p',{id:cfg.id+'-filter-error',class:'tiny',role:'alert'});err.hidden=true;
  const body=el('div');
  section.append(el('h2',{},cfg.title),note,form,err,body);
  const collect=()=>{const o={};for(const f of cfg.filters||[]){const v=fields[f.key].value.trim();if(v)o[f.key]=v;}return o;};
  form.onsubmit=e=>{
   e.preventDefault();
   for(const f of cfg.filters||[]){if(f.type!=='date')continue;const m=window.SemPicker?.dateProblem(fields[f.key],f.label);fields[f.key].toggleAttribute('aria-invalid',!!m);if(m){err.textContent=m;err.hidden=false;fields[f.key].focus();return;}}
   const o=collect();
   if(o.from&&o.to&&o.from>o.to){err.textContent='期間の開始日が終了日より後になっています。';err.hidden=false;fields.from?.focus();return;}
   err.hidden=true;applied=o;limit=Number(limSel.value)||DEFAULT_LIMIT;load(false);
  };
  limSel.onchange=()=>form.requestSubmit();
  clear.onclick=()=>{for(const f of cfg.filters||[])fields[f.key].value='';limSel.value=String(DEFAULT_LIMIT);err.hidden=true;applied={};limit=DEFAULT_LIMIT;load(false);};
  const filtered=()=>Object.keys(applied).length>0;
  const paint=(status,error)=>{
   body.replaceChildren();
   if(cfg.extraNote?.(extra))body.append(el('p',{id:cfg.id+'-since',class:'tiny muted'},cfg.extraNote(extra)));
   if(status==='loading'&&!rows.length){body.append(el('p',{id:cfg.id+'-status',class:'tiny muted',role:'status'},'読み込んでいます。'));return;}
   if(status==='error'){const p=el('p',{id:cfg.id+'-status',class:'tiny muted',role:'alert'},error+' ');const b=el('button',{type:'button',id:cfg.id+'-retry',class:'compact'},'再試行');b.onclick=()=>load(false);p.append(b);body.append(p);if(!rows.length)return;}
   const moreBtn=label=>{const more=el('button',{type:'button',id:cfg.id+'-more',class:'compact'},status==='loading'?'読み込んでいます…':label);more.disabled=status==='loading';more.onclick=()=>load(true);body.append(el('p').appendChild(more).parentNode);};
   if(!rows.length){body.append(el('p',{id:cfg.id+'-empty',class:'muted tiny'},filtered()?'条件に一致する記録はありません。':cfg.empty));if(next&&filtered())moreBtn('さらに古い記録から探す');return;}
   body.append(el('p',{id:cfg.id+'-count',class:'tiny muted',role:'status'},rows.length+'件を表示'+(filtered()?'（絞り込み中）':'')));
   body.append(table(cfg.label,cfg.heads,rows.map(cfg.rowOf)));
   if(next)moreBtn(filtered()?'さらに古い記録から探す':'さらに古い記録を読み込む');
   else body.append(el('p',{id:cfg.id+'-end',class:'tiny muted'},'ここまでです。'));
  };
  async function load(append){
   ctl?.abort();const c=ctl=new AbortController(),g=++gen;if(!append){rows=[];next=null;}paint('loading');
   try{
    const p=new URLSearchParams(applied);p.set('limit',String(limit));if(append&&next)p.set('before',next);
    const r=await fetch(cfg.api+'?'+p.toString(),{cache:'no-store',credentials:'same-origin',signal:c.signal});if(g!==gen)return;
    if(r.status===401){options.unauthorized?.();return;}
    if(r.status===400){paint('error','絞り込みの指定が正しくありません。条件を見直してください。');return;}
    if(!r.ok){paint('error',r.status===404?cfg.denied:cfg.failed);return;}
    const text=await r.text();if(text.length>2097152)throw Error('size');const v=JSON.parse(text);if(g!==gen)return;
    if(!cfg.valid(v)){paint('error','形式が正しくないため表示できません。再読み込みしてください。');return;}
    rows=append?rows.concat(v.rows):v.rows;next=v.next;extra=v;paint('ready');
   }catch{if(g===gen)paint('error',cfg.failed);}
  }
  load(false);
  return()=>{gen++;ctl?.abort();};
 }
 return Object.freeze({el,str,strOrNull,modal,list});
})();

window.SemGlobalAuditView=(()=>{
 const ROUTE='#/admin/history';let stop=null;
 const {el,str,strOrNull,modal,list}=window.SemHistoryUi;
 const route=hash=>hash===ROUTE;
 const RK=['id','at','actorDisplayName','scope','item','action'];
 function valid(v){return !!v&&typeof v==='object'&&Array.isArray(v.rows)&&v.rows.length<=200&&typeof v.truncated==='boolean'&&strOrNull(v.next)&&v.rows.every(r=>r&&RK.every(k=>str(r[k]))&&strOrNull(r.detail)&&typeof r.stateRecorded==='boolean');}
 function validDetail(v){const ok=a=>a===null||Array.isArray(a)&&a.length<=100&&a.every(x=>x&&str(x.key)&&str(x.value));return !!v&&typeof v==='object'&&v.row&&RK.every(k=>str(v.row[k]))&&typeof v.stateRecorded==='boolean'&&ok(v.before)&&ok(v.after);}
 function reset(){stop?.();stop=null;}
 function render(app,options){
  reset();app.replaceChildren();
  if(!options.isAdmin){app.append(el('p',{role:'alert'},'全体管理者の権限が必要です。'));return;}
  const openDetail=async(r,opener)=>{
   const m=modal('操作の詳細',[{pairs:[['時刻',options.dateText(r.at)],['操作者',r.actorDisplayName],['操作項目1',r.scope],['操作項目2',r.item],['操作内容',r.action]]},{note:'読み込んでいます。'}],opener);
   try{
    const res=await fetch('/api/ui/admin/audit/'+encodeURIComponent(r.id),{cache:'no-store',credentials:'same-origin'});
    if(res.status===401){m.close();options.unauthorized?.();return;}
    const v=res.ok?JSON.parse(await res.text()):null;
    if(!v||!validDetail(v)){m.querySelector('p.tiny').textContent='詳細を読み込めませんでした。';return;}
    const sections=[{pairs:[['時刻',options.dateText(v.row.at)],['操作者',v.row.actorDisplayName],['操作項目1',v.row.scope],['操作項目2',v.row.item],['操作内容',v.row.action]].concat(v.row.detail?[['概要',v.row.detail]]:[])}];
    if(!v.stateRecorded)sections.push({title:'状態データ',note:'この操作の前後の状態は記録されていません（記録を始める前の操作、または状態を記録していない種類の操作です）。'});
    else{
     sections.push(v.before===null?{title:'操作前の状態',note:'新規作成のため、操作前の状態はありません。'}:{title:'操作前の状態',pairs:v.before.map(x=>[x.key,x.value])});
     sections.push(v.after===null?{title:'操作後の状態',note:'削除のため、操作後の状態はありません。'}:{title:'操作後の状態',pairs:v.after.map(x=>[x.key,x.value])});
    }
    m.remove();modal('操作の詳細',sections,opener);
   }catch{m.querySelector('p.tiny').textContent='詳細を読み込めませんでした。';}
  };
  stop=list(app,options,{id:'global-audit',title:'操作履歴',api:'/api/ui/admin/audit',label:'操作履歴。枠内でスクロール',
   note:'サービスとイベントで行われた操作を新しい順に表示します。操作前後の状態は、記録を始めた操作の分だけ詳細に出ます。',
   empty:'操作記録はまだありません。',denied:'操作履歴を表示できません。全体管理者の権限がなくなった可能性があります。',failed:'操作履歴を読み込めませんでした。',
   filters:[{key:'from',label:'期間（開始日）',type:'date'},{key:'to',label:'期間（終了日）',type:'date'},{key:'actor',label:'操作者',type:'text'},{key:'scope',label:'操作項目1',type:'select',options:[['システム','システム'],['イベント','イベント']]},{key:'item',label:'操作項目2',type:'text'},{key:'action',label:'操作内容',type:'text'}],
   valid,heads:['時刻','操作者','操作項目1','操作項目2','操作内容'],
   rowOf:r=>({cells:[options.dateText(r.at),r.actorDisplayName,r.scope,r.item,r.action],open:b=>openDetail(r,b)})});
 }
 return Object.freeze({route,render,reset});
})();

// 監査履歴（承認・否認した申請の履歴）。GET /api/ui/admin/approval-history ・ /{id}。
window.SemApprovalHistoryView=(()=>{
 let stop=null;const {el,str,strOrNull,modal,list}=window.SemHistoryUi;
 const RESULT={Approved:'承認',Rejected:'否認'};
 const RK=['id','at','applicant','summary','reviewer','result'];
 const valid=v=>!!v&&typeof v==='object'&&Array.isArray(v.rows)&&v.rows.length<=200&&strOrNull(v.next)&&strOrNull(v.recordedSince)&&v.rows.every(r=>r&&RK.every(k=>str(r[k])&&(k!=='result'||r[k] in RESULT)));
 function validDetail(v){return !!v&&v.row&&RK.every(k=>str(v.row[k]))&&str(v.kind)&&str(v.requestedAt)&&strOrNull(v.eventTitle)&&strOrNull(v.applicantReason)&&typeof v.applicantReasonErased==='boolean'&&strOrNull(v.decisionReason);}
 function render(app,options){
  stop?.();app.replaceChildren();
  const openDetail=async(r,opener)=>{
   const m=modal('判断の詳細',[{note:'読み込んでいます。'}],opener);
   try{
    const res=await fetch('/api/ui/admin/approval-history/'+encodeURIComponent(r.id),{cache:'no-store',credentials:'same-origin'});
    if(res.status===401){m.close();options.unauthorized?.();return;}
    const v=res.ok?JSON.parse(await res.text()):null;
    if(!v||!validDetail(v)){m.querySelector('p.tiny').textContent='詳細を読み込めませんでした。';return;}
    const base=[['判断の時刻',options.dateText(v.row.at)],['申請日時',options.dateText(v.requestedAt)],['申請者',v.row.applicant],['確認者',v.row.reviewer],['承認／否認',RESULT[v.row.result]||v.row.result],['申請事項',v.row.summary],['申請の種類',v.kind]].concat(v.eventTitle?[['イベント',v.eventTitle]]:[]);
    const s=[{title:'申請内容',pairs:base}];
    s.push(v.applicantReasonErased?{title:'申請理由',note:'申請者のアカウントが削除されたため、理由は消去されています。'}:v.applicantReason?{title:'申請理由',pairs:[['',v.applicantReason]]}:{title:'申請理由',note:'申請理由は入力されていません。'});
    s.push(v.applicantReasonErased?{title:'承認／否認の理由',note:'申請者のアカウントが削除されたため、理由は消去されています。'}:v.decisionReason?{title:'承認／否認の理由',pairs:[['',v.decisionReason]]}:{title:'承認／否認の理由',note:'理由は入力されていません。'});
    m.remove();modal('判断の詳細',s,opener);
   }catch{m.querySelector('p.tiny').textContent='詳細を読み込めませんでした。';}
  };
  stop=list(app,options,{id:'history-approval-list',title:'監査履歴',api:'/api/ui/admin/approval-history',label:'監査履歴（承認・否認した申請）。枠内でスクロール',
   note:'全体管理者や担当管理者が承認・否認した申請を、判断の新しい順に表示します。',
   extraNote:v=>v.recordedSince?'この履歴は '+options.dateText(v.recordedSince)+' 以降の判断から記録しています（それ以前の判断は残っていません）。':'',
   empty:'承認・否認の記録はまだありません（記録は、この機能を入れたあとの判断から残ります）。',denied:'監査履歴を表示できません。全体管理者の権限がなくなった可能性があります。',failed:'監査履歴を読み込めませんでした。',
   filters:[{key:'from',label:'期間（開始日）',type:'date'},{key:'to',label:'期間（終了日）',type:'date'},{key:'applicant',label:'申請者',type:'text'},{key:'summary',label:'申請事項',type:'text'},{key:'reviewer',label:'確認者',type:'text'},{key:'result',label:'承認／否認',type:'select',options:[['Approved','承認'],['Rejected','否認']]}],
   valid,heads:['時刻','申請者','申請事項','確認者','承認／否認'],
   rowOf:r=>({cells:[options.dateText(r.at),r.applicant,r.summary,r.reviewer,RESULT[r.result]],open:b=>openDetail(r,b)})});
 }
 return Object.freeze({render,reset:()=>{stop?.();stop=null;}});
})();

// 全体管理者の「バックアップ管理」（#/admin/backups。サービス全体の復旧）。docs/ui/SERVICE-RESTORE-CONNECTION.ja.md・docs/runtime/SERVICE-RESTORE-DESIGN.ja.md。
// 画面からできるのは「復旧の予約」まで。実際の復元は予約のあとのアプリの再起動時に行われる（画面は結果を示すだけで、復旧を成功と偽らない）。
// 表示は textContent だけで組み立てる。バックアップ名・パスキーの応答は画面・URL・端末ストレージに保存しない（入力欄とクロージャのメモリだけ）。
window.SemServiceRestoreView=(()=>{
 const ROUTE='#/admin/backups',API='/api/ui/admin/service-restore',SS_API='/api/ui/admin/service-settings-backups';
 const KIND={auto:'自動',manual:'手動','pre-restore':'復旧前の退避','pre-migrate':'migration適用前'};
 const MIGRATION={match:'復旧できます',mismatch:'今のイメージでは戻せません（版が異なる）',unreadable:'内容を確認できません'};
 const LAST={ok:['復旧しました。','ok'],partial:['復旧しました。ただし作業用の後片付けが未完です。運用者の確認が必要です。','warn'],'rolled-back':['復旧に失敗したため、元の状態へ戻しました。','warn'],
  'rollback-failed':['復旧に失敗し、元の状態へ戻せませんでした。運用者の確認が必要です。','error'],failed:['復旧に失敗しました。','error'],refused:['復旧の条件を満たさなかったため、行いませんでした。','warn'],
  expired:['予約の期限が切れたため、復旧は行われていません。','warn'],invalid:['予約を確認できなかったため、復旧は行われていません。','warn'],changed:['予約のあとにコピーが書き換わったため、復旧は行われていません。','warn'],
  requested:['復旧を予約しました。まだ適用されていません。','warn'],cancelled:['復旧の予約を取り消しました。復旧は行われていません。','warn']};
 const REAUTH_FAIL='パスキーの再認証を確認できませんでした。予約していません。もう一度お試しください。';
 let gen=0,ctl=null,sctl=null,hctl=null,rctl=null,timer=0,tick=0;
 const route=hash=>hash===ROUTE;
 const el=(tag,attrs,text)=>{const n=document.createElement(tag);for(const[k,v]of Object.entries(attrs||{}))n.setAttribute(k,v);if(text!==undefined)n.textContent=text;return n;};
 const keys=(v,list)=>!!v&&typeof v==='object'&&!Array.isArray(v)&&Object.keys(v).sort().join()===list.split(',').sort().join();
 const int=(v,lo,hi)=>Number.isSafeInteger(v)&&v>=lo&&v<=hi;
 const NAME=/^(auto-[0-9]{8}-[0-9]{8}T[0-9]{9}|manual-[0-9]{8}T[0-9]{9}|pre-restore-[0-9]{8}T[0-9]{9}|pre-migrate-[0-9]{8}T[0-9]{9})-[0-9a-f]{32}$/;
 const candidateOk=c=>keys(c,'at,kind,migrations,name')&&typeof c.name==='string'&&c.name.length<=120&&NAME.test(c.name)&&Object.hasOwn(KIND,c.kind)&&Object.hasOwn(MIGRATION,c.migrations)&&int(c.at,0,4102444800);
 const lastOk=l=>l===null||keys(l,'at,erasedAccounts,result,source,stage')&&Object.hasOwn(LAST,l.result)&&(l.at===null||int(l.at,0,4102444800))&&int(l.erasedAccounts,0,1000000)&&(l.source===null||typeof l.source==='string'&&NAME.test(l.source))&&(l.stage===null||typeof l.stage==='string'&&/^[A-Za-z0-9-]{1,32}$/.test(l.stage));
 const reservationOk=r=>r===null||keys(r,'expiresAt,name,requestedAt')&&NAME.test(r.name)&&int(r.requestedAt,0,4102444800)&&int(r.expiresAt,0,4102444800);
 const valid=v=>keys(v,'candidates,last,preRestoreCount,preRestoreLimit,reservation,state')&&['disabled','unavailable','ready'].includes(v.state)&&Array.isArray(v.candidates)&&v.candidates.length<=100&&v.candidates.every(candidateOk)&&
  lastOk(v.last)&&reservationOk(v.reservation)&&int(v.preRestoreCount,0,1000)&&int(v.preRestoreLimit,1,1000);
 const jst=s=>{const d=new Date(s*1000+9*3600000),p=n=>String(n).padStart(2,'0');return d.getUTCFullYear()+'年'+(d.getUTCMonth()+1)+'月'+d.getUTCDate()+'日 '+p(d.getUTCHours())+':'+p(d.getUTCMinutes())+'（JST）';};
 const supported=()=>isSecureContext&&!!window.PublicKeyCredential&&typeof PublicKeyCredential.parseRequestOptionsFromJSON==='function'&&!!navigator.credentials;
 async function csrf(signal){const r=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});if(!r.ok)throw Error('csrf');const v=await r.json();if(typeof v.token!=='string')throw Error('csrf');return v.token;}
 async function call(path,body,signal){
  const init={cache:'no-store',credentials:'same-origin',signal};let r;
  if(body===undefined)r=await fetch(path,init);
  else{const token=await csrf(signal);r=await fetch(path,{...init,method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(body)});}
  const raw=await r.text();let json=null;if(raw.length<=262144){try{json=JSON.parse(raw);}catch{json=null;}}
  return{status:r.status,json};
 }
 const codeOf=r=>r.json&&typeof r.json.code==='string'&&/^[a-z-]{1,40}$/.test(r.json.code)?r.json.code:'';
 function reset(){gen++;ctl?.abort();ctl=null;sctl?.abort();sctl=null;hctl?.abort();hctl=null;rctl?.abort();rctl=null;clearInterval(timer);timer=0;clearInterval(tick);tick=0;}
 function render(app,options){
  reset();const g=gen,c=ctl=new AbortController();
  app.replaceChildren();
  const head=el('div',{class:'heading'});head.append(el('h1',{},'バックアップ管理'));
  app.append(head);
  if(!options.isAdmin){app.append(el('section',{class:'panel'}));app.lastChild.append(el('p',{role:'alert'},'全体管理者の権限が必要です。'),Object.assign(el('a',{href:'#/'},'イベント一覧へ戻る')));return;}
  const manual=el('section',{class:'panel',id:'backup-manual-info'});
  manual.append(el('h2',{},'手動バックアップ'),el('p',{class:'tiny muted'},'手動バックアップは、イベント詳細の「バックアップ」タブから作成できます（担当管理者も作成できます）。バックアップはサービス全体を1つのコピーとして保管します。自動バックアップは直近7回分、手動は作成から180日で期限切れになります。'));
  const section=el('section',{class:'panel',id:'service-restore'});
  app.append(manual,section);
  let state=null,selected=null,busy=false,notice=null,done=false;
  const setNotice=(kind,text)=>{notice=text?{kind,text}:null;paintNotice();};
  const noticeBox=el('p',{id:'sr-status',class:'tiny',role:'status'});
  function paintNotice(){noticeBox.textContent=notice?notice.text:'';noticeBox.setAttribute('role',notice&&notice.kind==='error'?'alert':'status');noticeBox.className='tiny'+(notice&&notice.kind==='error'?' error':' muted');}
  function paint(){
   section.replaceChildren(el('h2',{},'復旧・ロールバック'));
   section.append(noticeBox);
   if(!state){section.append(el('p',{class:'tiny muted',role:'status'},'読み込んでいます。'));return;}
   if(state==='error'){const p=el('p',{class:'tiny error',role:'alert'},'復旧の状態を読み込めませんでした。復旧は行われていません。');const b=el('button',{type:'button',id:'sr-retry',class:'compact'},'再読み込み');b.onclick=load;p.append(' ',b);section.append(p);return;}
   const v=state;
   if(v.state==='disabled'){section.append(el('p',{id:'sr-disabled',class:'tiny muted'},'バックアップ先が設定されていないため、復旧は使えません（復旧が行われなかった・失敗したという意味ではありません）。'));return;}
   if(v.state==='unavailable'){section.append(el('p',{id:'sr-unavailable',class:'tiny error',role:'alert'},'バックアップ先を読み込めません。サーバーの運用者に確認してください。'));return;}
   const intro=el('div',{class:'tiny muted'});
   intro.append(el('p',{},'サービス全体（全イベント・全アカウント）を、保管中のコピーの時点へ戻します。次のことが起こります。'));
   const ul=el('ul');
   for(const t of['コピーより後の変更（参加登録・進行の記録・プロフィールの変更・新しく作ったアカウントなど）はすべて消えます。','全員がログアウトされます。復旧のあと、管理者も入り直してください（パスキーは消えません）。',
    '未送信の通知（Push・メール）は送られません。','削除が承認されたアカウントの個人情報は、コピーに残っていても、復旧のあとに自動で再び消去します。','復旧の直前の状態は「復旧前の退避」として自動で保管されます（これを選べば、復旧を取り消せます）。',
    '予約すると、アプリが数十秒止まります。再起動のあとに復旧が適用されます。予約は15分で失効します。'])ul.append(el('li',{},t));
   intro.append(ul,el('p',{},'イベント1件だけを戻したいときは、そのイベント詳細の「バックアップ」タブ（バックアップ・ロールバック）から行ってください。このページは、サービス全体を戻す画面です。'));
   section.append(intro);
   if(v.last){const[text,kind]=LAST[v.last.result];const p=el('p',{id:'sr-last',class:'tiny'+(kind==='error'?' error':' muted'),role:kind==='error'?'alert':'status'},
     '前回の復旧の結果：'+text+(v.last.at?'（'+jst(v.last.at)+'）':'')+(v.last.erasedAccounts>0?' 削除済みアカウント'+v.last.erasedAccounts+'件の個人情報を再び消去しました。':''));section.append(p);}
   if(v.reservation){
    const box=el('div',{id:'sr-reserved',class:'tiny',role:'status'});box.append(el('p',{},'復旧の予約があります。アプリの再起動のときに適用されます。有効期限：'+jst(v.reservation.expiresAt)+'。'));
    const b=el('button',{type:'button',id:'sr-cancel',class:'compact'},'予約を取り消す');b.disabled=busy||done;b.onclick=cancel;box.append(b);section.append(box);
   }
   if(done){section.append(el('p',{id:'sr-after',class:'tiny',role:'status'},'復旧を予約しました。まもなくアプリが再起動します。再起動が確認できたら、自動でログイン画面へ移ります。復旧が適用されたかどうかは、ログイン後にこのページで確認できます。'));return;}
   if(v.preRestoreCount>=v.preRestoreLimit)section.append(el('p',{id:'sr-limit',class:'tiny error',role:'alert'},'復旧前の退避が上限（'+v.preRestoreLimit+'件）に達しているため、新しい復旧は予約できません。サーバーの運用者に整理を依頼してください。'));
   catPaint(v);
  }
  function confirmPanel(v){
   const box=el('div',{id:'sr-confirm',class:'panel'});
   box.append(el('h3',{},'復旧の確認'),el('p',{class:'tiny'},'戻す先：'+KIND[selected.kind]+'のコピー（'+jst(selected.at)+'）'));
   const label=el('label',{class:'tiny'},'確認のため、このコピーの名前をそのまま入力してください：'),code=el('code',{id:'sr-name',class:'tiny'},selected.name);
   label.append(el('br'),code);
   const input=el('input',{type:'text',id:'sr-confirm-name',autocomplete:'off',spellcheck:'false',maxlength:'120','aria-label':'バックアップ名の確認入力'});
   const ack=el('input',{type:'checkbox',id:'sr-ack'}),ackLabel=el('label',{class:'tiny'});ackLabel.append(ack,' 全員がログアウトされ、このコピーより後の変更が消えることを理解しました。');
   const submit=el('button',{type:'button',id:'sr-submit'},'パスキーで確認して復旧を予約する'),back=el('button',{type:'button',id:'sr-back',class:'compact'},'やめる');
   const sync=()=>{submit.disabled=busy||input.value!==selected.name||!ack.checked||!supported();};
   input.oninput=sync;ack.onchange=sync;back.onclick=()=>{selected=null;paint();};submit.onclick=()=>reserve(input.value);sync();
   box.append(label,input,el('br'),ackLabel,el('br'),submit,' ',back);
   if(!supported())box.append(el('p',{class:'tiny error',role:'alert'},'この環境ではパスキーの再認証を使えません。対応するブラウザー（HTTPS）で開いてください。'));
   section.append(box);
  }
  async function load(){
   ctl?.abort();const cc=ctl=new AbortController();state=null;paint();
   try{
    const r=await call(API,undefined,cc.signal);if(g!==gen||cc!==ctl)return;
    if(r.status===401){options.unauthorized?.();return;}
    if(r.status===403){state='error';paint();setNotice('error','全体管理者の権限が必要です。権限が変わった可能性があります。');return;}
    if(r.status!==200||!valid(r.json)){state='error';paint();return;}
    state=r.json;if(selected&&!state.candidates.some(x=>x.name===selected.name))selected=null;paint();
   }catch{if(g!==gen||cc!==ctl)return;state='error';paint();}
  }
  async function reserve(typed){
   if(busy||!selected||typed!==selected.name)return;
   busy=true;paint();setNotice('info','本人確認を始めています。');const name=selected.name,cc=ctl;
   try{
    const o=await call(API+'/reauth-options',{name},cc.signal);if(g!==gen)return;
    if(o.status===401){options.unauthorized?.();return;}
    if(o.status===429){fail(codeOf(o)==='reauth-locked'?'本人確認の失敗が続いたため、しばらく操作できません。時間をおいてお試しください。':'時間をおいてお試しください。予約していません。');return;}
    if(o.status===409){fail('このコピーは今は復旧できません（'+(codeOf(o)==='pre-restore-limit'?'復旧前の退避が上限です':'検証に通りませんでした')+'）。予約していません。');return;}
    if(o.status!==200||!keys(o.json,'expiresAt,options')||!o.json.options||typeof o.json.options!=='object'){fail('本人確認を始められませんでした。予約していません。');return;}
    setNotice('info','端末でパスキーによる本人確認を行ってください。');
    let credential;
    try{credential=await navigator.credentials.get({publicKey:PublicKeyCredential.parseRequestOptionsFromJSON(o.json.options),signal:cc.signal});}
    catch(e){if(e.name==='AbortError')return;fail(REAUTH_FAIL);return;}
    if(!credential){fail(REAUTH_FAIL);return;}
    const r=await call(API+'/requests',{name,confirmName:typed,credential:JSON.stringify(credential.toJSON())},cc.signal);if(g!==gen)return;
    if(r.status===401){options.unauthorized?.();return;}
    if(r.status===200&&keys(r.json,'reservation,state,stopsInSeconds')&&r.json.state==='scheduled'){busy=false;done=true;selected=null;state={...state,reservation:{name,requestedAt:r.json.reservation.requestedAt,expiresAt:r.json.reservation.expiresAt}};setNotice(null);paint();watchRestart();return;}
    if(r.status===400&&codeOf(r)==='reauthentication'){fail(REAUTH_FAIL);return;}
    if(r.status===409&&codeOf(r)==='reserved'){fail('すでに復旧の予約があります。予約していません。');load();return;}
    if(r.status===429){fail(codeOf(r)==='reauth-locked'?'本人確認の失敗が続いたため、しばらく操作できません。時間をおいてお試しください。':'時間をおいてお試しください。予約していません。');return;}
    if(r.status===409){fail('このコピーは今は復旧できません。予約していません。');return;}
    fail('予約できませんでした。復旧は行われていません。時間をおいて、もう一度お試しください。');
   }catch(e){if(g!==gen||e.name==='AbortError')return;fail('通信に失敗しました。予約できたかどうかを確認できません。下の一覧で予約の有無を確認してください。');load();}
  }
  function fail(text){busy=false;setNotice('error',text);paint();}
  async function cancel(){
   if(busy)return;busy=true;paint();setNotice('info','取り消しています。');const cc=ctl;
   try{
    const r=await call(API+'/cancel',{},cc.signal);if(g!==gen)return;
    if(r.status===401){options.unauthorized?.();return;}
    busy=false;
    if(r.status===200||r.status===404){setNotice('info',r.status===200?'予約を取り消しました。復旧は行われません。':'取り消せる予約はありませんでした。');load();return;}
    fail('取り消せませんでした。時間をおいてお試しください。');
   }catch(e){if(g!==gen||e.name==='AbortError')return;fail('通信に失敗しました。取り消せたかどうかを確認できません。');load();}
  }
  // 予約のあと、アプリが止まって戻るのを待つ（止まるまで・戻るまで3秒おきに確認。最長5分）。戻ったらログイン画面へ（全員がログアウトされる）。
  function watchRestart(){
   let down=false,left=100;clearInterval(timer);
   timer=setInterval(async()=>{
    if(g!==gen){clearInterval(timer);return;}
    left--;
    try{const r=await fetch('/health/live',{cache:'no-store',credentials:'same-origin'});if(r.ok&&down){clearInterval(timer);location.hash='#/';location.reload();return;}if(!r.ok)down=true;}
    catch{down=true;}
    if(left<=0){clearInterval(timer);setNotice('error','再起動を確認できませんでした。復旧が適用されたかどうかは、ログイン後にこのページで確認してください。再起動されない構成のときは、サーバーの運用者が起動する必要があります（予約は15分で失効します）。');}
   },3000);
  }
  // ---- バックアップ設定：自動バックアップの実行時刻（全体管理者だけ。GET／POST /api/ui/admin/backup-schedule） ----
  const schedBox=el('section',{class:'panel',id:'backup-schedule'});manual.before(schedBox);
  const SCH_API='/api/ui/admin/backup-schedule',hm=m=>String(Math.floor(m/60)).padStart(2,'0')+':'+String(m%60).padStart(2,'0');
  const schOk=b=>keys(b,'defaultTimeOfDayMinutesJst,isDefault,timeOfDayMinutesJst,updatedAt,version')&&int(b.timeOfDayMinutesJst,0,1439)&&int(b.defaultTimeOfDayMinutesJst,0,1439)&&int(b.version,0,Number.MAX_SAFE_INTEGER)&&typeof b.isDefault==='boolean'&&(b.updatedAt===null||int(b.updatedAt,0,4102444800));
  let sch=null,schBusy=false,schDraft=null,schOp=null,schNote=null;
  function schPaint(){
   schedBox.replaceChildren(el('h2',{},'自動バックアップの実行時刻'));
   schedBox.append(el('p',{class:'tiny muted'},'日次の自動バックアップを取る時刻（JST）です。保存すると、次回の自動実行から反映されます。起動直後・失敗後の再試行などでは、実際の時刻が前後することがあります。'));
   if(sch===null){schedBox.append(el('p',{class:'tiny muted',role:'status',id:'sch-loading'},'読み込んでいます。'));return;}
   if(sch==='error'){const p=el('p',{class:'tiny error',role:'alert',id:'sch-error'},'実行時刻を読み込めませんでした。');const b=el('button',{type:'button',id:'sch-retry',class:'compact'},'再読み込み');b.onclick=schLoad;p.append(' ',b);schedBox.append(p);return;}
   const cur=hm(sch.timeOfDayMinutesJst),val=schDraft===null?cur:schDraft;
   const lab=el('label',{class:'tiny'},'実行時刻（JST）：'),inp=el('input',{type:'time','data-sem-picker':'time',id:'sch-time',value:val,required:'true','aria-label':'自動バックアップの実行時刻（JST）'});inp.disabled=schBusy;
   lab.append(inp);schedBox.append(lab,el('p',{class:'tiny muted',id:'sch-state'},(sch.isDefault?'初期値':'設定済み')+'：'+cur+'（初期値は '+hm(sch.defaultTimeOfDayMinutesJst)+'）'));
   const changed=schDraft!==null&&schDraft!==cur;
   {const b=el('button',{type:'button',id:'sch-save',class:'primary'},schBusy?'保存しています':'保存'),no=el('button',{type:'button',id:'sch-cancel',class:'compact'},'元に戻す');b.disabled=schBusy||!changed;no.disabled=schBusy||!changed;b.onclick=schSave;no.onclick=()=>{schDraft=null;schNote=null;schPaint();};
    // 保存ボタンは右下に常に出し、変更があるときだけ押せる（2026-12-30 指示）。
    const bar=el('div',{class:'sch-float',id:'sch-bar'}),top=el('div',{}),acts=el('div',{class:'actions'});top.append(el('strong',{},'保存'),el('span',{id:'sch-dirty'},changed?'　変更があります':'　変更はありません'));acts.append(no,b);bar.append(top,acts);schedBox.append(bar);}
   inp.oninput=()=>{schDraft=inp.value;schNote=null;const ch=schDraft!==''&&schDraft!==cur;const sv=schedBox.querySelector('#sch-save'),cn=schedBox.querySelector('#sch-cancel'),dl=schedBox.querySelector('#sch-dirty');if(sv)sv.disabled=schBusy||!ch;if(cn)cn.disabled=schBusy||!ch;if(dl)dl.textContent=ch?'　変更があります':'　変更はありません';};
   if(schNote)schedBox.append(el('p',{class:'tiny'+(schNote.kind==='error'?' error':' muted'),role:schNote.kind==='error'?'alert':'status',id:'sch-note'},schNote.text));
  }
  function schPaintKeep(){const pos=schedBox.querySelector('#sch-time');const v=pos?pos.value:'';schPaint();const n=schedBox.querySelector('#sch-time');if(n){n.value=v;n.focus();}}
  async function schLoad(){
   hctl?.abort();const hc=hctl=new AbortController();
   try{
    const r=await call(SCH_API,undefined,hc.signal);if(g!==gen||hc!==hctl)return;
    if(r.status===401){options.unauthorized?.();return;}
    sch=r.status===200&&schOk(r.json)?r.json:'error';schDraft=null;
   }catch(e){if(g!==gen||hc!==hctl||e.name==='AbortError')return;sch='error';}
   schPaint();
  }
  async function schSave(){
   if(schBusy||!sch||sch==='error')return;
   const m=/^([01]\d|2[0-3]):([0-5]\d)$/.exec(schDraft||'');
   if(!m){schNote={kind:'error',text:'時刻を「時:分」（00:00〜23:59）で入力してください。'};schPaint();return;}
   const minutes=Number(m[1])*60+Number(m[2]);
   if(!schOp||schOp.minutes!==minutes||schOp.version!==sch.version)schOp={id:crypto.randomUUID(),minutes,version:sch.version};
   const op=schOp,hc=hctl=new AbortController();schBusy=true;schNote=null;schPaint();
   try{
    const r=await call(SCH_API,{operationId:op.id,expectedVersion:op.version,timeOfDayMinutesJst:minutes},hc.signal);if(g!==gen||hc!==hctl)return;
    schBusy=false;
    if(r.status===401){options.unauthorized?.();return;}
    if(r.status===200&&schOk(r.json)&&r.json.timeOfDayMinutesJst===minutes){sch=r.json;schDraft=null;schOp=null;schNote={kind:'ok',text:'保存しました（'+hm(minutes)+' JST）。次回の自動実行から反映されます。'};schPaint();return;}
    if(r.status===409&&codeOf(r)==='version'){schOp=null;await schLoad();schDraft=hm(minutes);schNote={kind:'error',text:'ほかの操作で先に変更されたため、保存していません。最新の設定を読み込み直しました。入力は残してあります。'};schPaint();return;}
    if(r.status===409||r.status===400){schOp=null;schNote={kind:'error',text:'入力を受け付けられませんでした。保存していません。時刻を確認して、もう一度お試しください。'};schPaint();return;}
    if(r.status===429){schNote={kind:'error',text:'時間をおいてお試しください。保存していません。入力は残してあります。'};schPaint();return;}
    schNote={kind:'error',text:'保存されたかどうかを確認できません。もう一度押すと同じ操作として再送します（二重には保存されません）。入力は残してあります。'};schPaint();
   }catch(e){if(g!==gen||hc!==hctl||e.name==='AbortError')return;schBusy=false;schNote={kind:'error',text:'通信に失敗しました。保存されたかどうかを確認できません。もう一度押すと同じ操作として再送します。入力は残してあります。'};schPaint();}
  }
  const ssSize=n=>n===null?'—':n<1024?n+' バイト':n<1048576?(n/1024).toFixed(1)+' KB':(n/1048576).toFixed(1)+' MB';
  // 戻す操作：試算（GET preview）→ 確認 → 実行（POST restore）。ssr＝{id,at,phase:'loading'|'preview'|'running'|'done'|'error',data,msg}
  const SS_WORD='戻す';let ssr=null;
  const SSR_ERR={404:'この保管は見つかりません（作成から7日を過ぎて消えた可能性があります）。一覧を再読み込みしてください。',409:'今は戻せません。保管の確認が取れない・設定の版が合わない・ほかのバックアップが使用中のいずれかです。しばらくしてからやり直してください。',403:'この操作は全体管理者だけです。',429:'操作が続いたため、少し待ってからやり直してください。'};
  const ssrErr=r=>r.status===401?null:SSR_ERR[r.status]||'戻せませんでした。何も変更していない可能性が高いですが、一覧と設定を確認してください。';
  const ssrDataOk=v=>keys(v,'kept,notRestored,tables,total')&&Array.isArray(v.kept)&&v.kept.length<=20&&v.kept.every(x=>typeof x==='string'&&x.length<=80)&&typeof v.notRestored==='string'&&v.notRestored.length<=300&&int(v.total,0,100000)&&Array.isArray(v.tables)&&v.tables.length<=20&&v.tables.every(t=>keys(t,'changed,table')&&typeof t.table==='string'&&t.table.length<=80&&int(t.changed,0,100000));
  const ssrDone=()=>{ssr=null;paint();};
  function ssrPanel(){
   const box=el('div',{id:'ssb-restore',role:'region','aria-label':'設定を戻す'});
   if(!ssr)return box;
   box.append(el('h3',{},'設定を戻す：'+jst(ssr.at)+' の時点'));
   if(ssr.phase==='loading'){box.append(el('p',{class:'tiny muted',role:'status',id:'ssr-loading'},'戻した場合の変更を確認しています。まだ何も変えていません。'));return box;}
   if(ssr.phase==='error'||ssr.phase==='failed'){const p=el('p',{class:'tiny error',role:'alert',id:'ssr-error'},ssr.msg);box.append(p);const b=el('button',{type:'button',class:'compact',id:'ssr-close'},'閉じる');b.onclick=()=>{ssr=null;paint();};box.append(b);return box;}
   if(ssr.phase==='done'){
    box.append(el('p',{class:'tiny',role:'status',id:'ssr-done'},ssr.data.total===0?'戻しました。変更はありませんでした（すでに同じ内容です）。':'戻しました（'+ssr.data.total+'件）。戻す前の状態も保管したので、一覧から選んでやり直せます。'));
    box.append(el('p',{class:'tiny muted'},ssr.data.notRestored));
    const b=el('button',{type:'button',class:'compact',id:'ssr-close'},'閉じる');b.onclick=()=>{ssr=null;paint();};box.append(b);return box;
   }
   const d=ssr.data,changed=d.tables.filter(t=>t.changed>0);
   if(d.total===0)box.append(el('p',{class:'tiny',id:'ssr-same'},'今の設定は、この時点と同じ内容です。戻す変更はありません。'));
   else{
    box.append(el('p',{class:'tiny',id:'ssr-sum'},'戻すと、次の項目が変わります（合計'+d.total+'件）。'));
    const ul=el('ul',{id:'ssr-tables'});for(const t of changed)ul.append(el('li',{},t.table+'：'+t.changed+'件'));box.append(ul);
   }
   if(d.kept.length>0)box.append(el('p',{class:'tiny',id:'ssr-kept'},'この項目は保管に無いため、今のまま残ります：'+d.kept.join('、')));
   box.append(el('p',{class:'tiny muted',id:'ssr-not'},d.notRestored),el('p',{class:'tiny muted'},'戻す前の状態も自動で保管します。戻したあとの保存は、開いている編集画面では「ほかの操作で変更」の案内になることがあります。'));
   const inp=el('input',{type:'text',id:'ssr-word',autocomplete:'off',spellcheck:'false',maxlength:'10','aria-label':'確認のための入力'});inp.value=ssr.typed||'';inp.disabled=ssr.phase==='running'||d.total===0;
   const lab=el('label',{class:'tiny'},'確認のため、「'+SS_WORD+'」と入力してください：');if(d.total>0)box.append(lab,el('br'),inp,el('br'));
   const run=el('button',{type:'button',class:'primary',id:'ssr-run'},ssr.phase==='running'?'戻しています':'この時点へ戻す'),no=el('button',{type:'button',class:'compact',id:'ssr-cancel'},d.total===0?'閉じる':'やめる');
   run.disabled=ssr.phase==='running'||d.total===0||inp.value!==SS_WORD;inp.oninput=()=>{ssr.typed=inp.value;run.disabled=ssr.phase==='running'||inp.value!==SS_WORD;};no.disabled=ssr.phase==='running';
   run.onclick=ssrRun;no.onclick=()=>{ssr=null;paint();};box.append(run,' ',no);return box;
  }
  async function ssrOpen(i){
   if(ssr&&ssr.phase==='running')return;
   const g0=g,sc=rctl=new AbortController();ssr={id:i.id,at:i.at,phase:'loading',data:null,msg:''};paint();
   try{
    const r=await call(SS_API+'/'+i.id+'/preview',undefined,sc.signal);if(g0!==gen||sc!==rctl)return;
    if(r.status===401){options.unauthorized?.();return;}
    if(r.status===200&&ssrDataOk(r.json))ssr={id:i.id,at:i.at,phase:'preview',data:r.json,msg:''};
    else ssr={id:i.id,at:i.at,phase:'error',data:null,msg:r.status===200?'応答を確認できませんでした。何も変えていません。':ssrErr(r)};
   }catch(e){if(g0!==gen||sc!==rctl||e.name==='AbortError')return;ssr={id:i.id,at:i.at,phase:'error',data:null,msg:'通信できませんでした。何も変えていません。'};}
   paint();
  }
  async function ssrRun(){
   if(!ssr||ssr.phase!=='preview'||ssr.data.total===0||ssr.typed!==SS_WORD)return;
   const cur=ssr,g0=g,sc=rctl=new AbortController();ssr={...cur,phase:'running'};paint();
   try{
    const r=await call(SS_API+'/restore',{id:cur.id,confirm:SS_WORD},sc.signal);if(g0!==gen||sc!==rctl)return;
    if(r.status===401){options.unauthorized?.();return;}
    if(r.status===200&&r.json&&r.json.restored===true&&ssrDataOk({kept:r.json.kept,notRestored:r.json.notRestored,tables:r.json.tables,total:r.json.total}))ssr={...cur,phase:'done',data:r.json};
    else ssr={...cur,phase:'failed',msg:r.status===200?'結果を確認できませんでした。設定を確認してください。':ssrErr(r)};
   }catch(e){if(g0!==gen||sc!==rctl||e.name==='AbortError')return;ssr={...cur,phase:'failed',msg:'通信が途中で切れました。戻せたかどうかが分かりません。設定の画面で内容を確認してください。'};}
   paint();loadCat();
  }
  // ---- バックアップ一覧：全保管（日次の自動・手動・復旧前の退避・migration適用前・設定の自動保管）を1つの表に。 ----
  const CAT_API='/api/ui/admin/backup-catalog',DEL_WORD='削除';
  const REASON={auto:'日次の自動',manual:'手動','pre-restore':'復旧の直前（退避）','pre-migrate':'migration適用の直前',settings:'サービス設定の保存'};
  const catOk=v=>keys(v,'items,state,truncated')&&['disabled','unavailable','ready'].includes(v.state)&&typeof v.truncated==='boolean'&&Array.isArray(v.items)&&v.items.length<=200&&v.items.every(i=>keys(i,'at,bytes,id,reason,valid')&&typeof i.id==='string'&&/^[0-9a-f]{32}$/.test(i.id)&&Object.hasOwn(REASON,i.reason)&&int(i.at,0,4102444800)&&typeof i.valid==='boolean'&&(i.bytes===null||int(i.bytes,0,1<<30)));
  let cat=null,showInvalid=false,delSel=null,delBusy=false,delNote='',delWord='';
  function catPaint(v){
   const box=el('div',{id:'backup-catalog'});section.append(box);
   box.append(el('h3',{},'保管中のバックアップ'));
   if(cat===null){box.append(el('p',{class:'tiny muted',role:'status',id:'cat-loading'},'読み込んでいます。'));return;}
   if(cat==='error'){const p=el('p',{class:'tiny error',role:'alert',id:'cat-error'},'保管の一覧を読み込めませんでした（保管されていないという意味ではありません）。');const b=el('button',{type:'button',id:'cat-retry',class:'compact'},'再読み込み');b.onclick=loadCat;p.append(' ',b);box.append(p);return;}
   if(cat.state!=='ready'){box.append(el('p',{class:cat.state==='disabled'?'tiny muted':'tiny error',role:cat.state==='disabled'?'status':'alert',id:'cat-'+cat.state},cat.state==='disabled'?'バックアップ先が設定されていないため、保管されません。':'バックアップ先を読み込めません。サーバーの運用者に確認してください。'));return;}
   const lab=el('label',{class:'tiny'}),chk=el('input',{type:'checkbox',id:'cat-invalid'});chk.checked=showInvalid;chk.onchange=()=>{showInvalid=chk.checked;paint();};lab.append(chk,' 無効なデータも表示する');box.append(lab);
   const rows=cat.items.filter(i=>i.valid||showInvalid),hidden=cat.items.length-cat.items.filter(i=>i.valid).length;
   box.append(el('p',{class:'tiny',id:'cat-count'},'保管中：'+rows.length+'件'+(cat.truncated?'以上':'')+(!showInvalid&&hidden>0?'（無効 '+hidden+'件は非表示）':'')));
   if(!rows.length)box.append(el('p',{class:'tiny muted',id:'cat-empty'},'表示できるバックアップはありません。'));
   else{
    const shown=rows.slice(0,50),wrap=el('div',{class:'audit-scroll bk-scroll',tabindex:'0','aria-label':'保管中のバックアップ。枠内でスクロール'}),table=el('table',{class:'audit-table',id:'cat-list'}),hr=el('tr');
    for(const h of['取得時刻','取得理由','サイズ','操作'])hr.append(el('th',{},h));table.append(el('thead').appendChild(hr).parentNode);
    const body=el('tbody');
    for(const i of shown){
     const tr=el('tr',{'data-reason':i.reason,'data-valid':String(i.valid)});
     tr.append(el('td',{},jst(i.at)),el('td',{},REASON[i.reason]+(i.valid?'':'（無効：作成途中）')),el('td',{},ssSize(i.bytes)));
     const td=el('td'),cand=i.reason==='settings'?null:v.candidates.find(x=>x.name.endsWith('-'+i.id)),
      why=!i.valid?'作成途中のため戻せません':busy||ssr&&ssr.phase==='running'?'処理中です':v.reservation?'復旧の予約があるため、いまは戻せません':i.reason==='settings'?'':!cand?'このバックアップは、サービス全体の復旧に使えません':cand.migrations!=='match'?MIGRATION[cand.migrations]:v.preRestoreCount>=v.preRestoreLimit?'復旧前の退避が上限です':'';
     const rb=el('button',{type:'button',class:'compact','data-rollback':i.id},'ロールバック');rb.disabled=why!=='';if(why)rb.title=why;
     rb.onclick=()=>{delSel=null;delNote='';delWord='';selected=null;ssr=null;setNotice(null);if(i.reason==='settings')ssrOpen(i);else{selected=cand;paint();section.querySelector('#sr-confirm-name')?.focus();}};
     const del=el('button',{type:'button',class:'compact','data-delete':i.id},'削除');del.disabled=busy||delBusy||v.reservation!==null&&v.reservation!==undefined;if(v.reservation)del.title='復旧の予約があるため、いまは消せません';
     del.onclick=()=>{ssr=null;selected=null;delSel=i;delNote='';delWord='';setNotice(null);paint();section.querySelector('#cat-del-word')?.focus();};
     td.append(rb,' ',del);tr.append(td);body.append(tr);
    }
    table.append(body);wrap.append(table);box.append(wrap);
    if(rows.length>shown.length||cat.truncated)box.append(el('p',{class:'tiny muted',id:'cat-more'},'新しい順に'+shown.length+'件まで表示しています。'));
   }
   const rl=el('button',{type:'button',id:'cat-reload',class:'compact'},'一覧を再読み込み');rl.onclick=loadCat;box.append(rl);
   if(ssr)box.append(ssrPanel());
   if(delSel)box.append(delPanel());
   if(selected&&v.candidates.some(x=>x.name===selected.name))confirmPanel(v);
  }
  function delPanel(){
   const box=el('div',{id:'cat-delete',class:'panel',role:'region','aria-label':'バックアップの削除'});
   box.append(el('h3',{},'バックアップを削除する'),el('p',{class:'tiny'},'対象：'+REASON[delSel.reason]+'（'+jst(delSel.at)+'）'),
    el('p',{class:'tiny error',id:'cat-del-warn'},'削除すると元に戻せません。このバックアップへは、もう戻せなくなります。'+(delSel.reason==='auto'?'日次の自動バックアップは、実行時刻を過ぎていれば、次の周期で作り直されます。':'')));
   const lab=el('label',{class:'tiny'},'確認のため、「'+DEL_WORD+'」と入力してください：'),inp=el('input',{type:'text',id:'cat-del-word',autocomplete:'off',spellcheck:'false',maxlength:'10','aria-label':'削除の確認のための入力'});inp.value=delWord;inp.disabled=delBusy;
   const run=el('button',{type:'button',class:'primary',id:'cat-del-run'},delBusy?'削除しています':'削除する'),no=el('button',{type:'button',class:'compact',id:'cat-del-cancel'},'やめる');
   run.disabled=delBusy||inp.value!==DEL_WORD;no.disabled=delBusy;
   inp.oninput=()=>{delWord=inp.value;run.disabled=delBusy||inp.value!==DEL_WORD;};run.onclick=delRun;no.onclick=()=>{delSel=null;delNote='';delWord='';paint();};
   box.append(lab,el('br'),inp,el('br'),run,' ',no);
   if(delNote)box.append(el('p',{class:'tiny error',role:'alert',id:'cat-del-note'},delNote));
   return box;
  }
  async function delRun(){
   if(!delSel||delBusy||delWord!==DEL_WORD)return;
   const target=delSel,hc=new AbortController();delBusy=true;delNote='';paint();
   try{
    const r=await call(CAT_API+'/delete',{id:target.id,confirm:DEL_WORD},hc.signal);if(g!==gen)return;
    delBusy=false;
    if(r.status===401){options.unauthorized?.();return;}
    if(r.status===200&&r.json&&r.json.deleted===true){delSel=null;delWord='';setNotice('info','削除しました。');loadCat();return;}
    delNote=r.status===404?'このバックアップは見つかりません。一覧を読み込み直しました。':r.status===409?'いまは消せません。復旧の予約がある、またはほかのバックアップ・復旧が進んでいます。しばらくしてからやり直してください。':r.status===403?'この操作は全体管理者だけです。':'削除できませんでした。一覧を読み込み直して、確認してください。';
    if(r.status===404)delSel=null;
    paint();loadCat();
   }catch(e){if(g!==gen||e.name==='AbortError')return;delBusy=false;delNote='通信に失敗しました。削除できたかどうかを確認できません。一覧を読み込み直してください。';paint();loadCat();}
  }
  async function loadCat(){
   sctl?.abort();const sc=sctl=new AbortController();
   try{
    const r=await call(CAT_API,undefined,sc.signal);if(g!==gen||sc!==sctl)return;
    if(r.status===401){options.unauthorized?.();return;}
    cat=r.status===200&&catOk(r.json)?r.json:'error';
   }catch(e){if(g!==gen||sc!==sctl||e.name==='AbortError')return;cat='error';}
   if(state&&state!=='error')paint();
  }
  void c;paintNotice();load();schPaint();schLoad();loadCat();
 }
 return Object.freeze({route,render,reset});
})();

// 全体管理者の「管理者向け通知の設定」（#/admin/admin-notifications）。承認の依頼など管理者に届く通知の種類ごとに、受信箱に加えてメール・Pushでも受け取るかを選ぶ。
// GET/POST /api/ui/administration/admin-notifications（本人の設定だけ。他の管理者の設定は読み書きしない）へ接続する。受信箱には常に届く（ここでは変えない）。
// 表示は textContent だけで組み立てる（サーバーが返す固定の種類名・説明）。保存は変更した種類だけを版つきで送り、409（ほかの操作で変更）では再読込を促す。
// メール・Pushが今は届かない理由（メール未設定・VAPID未設定・端末なし・メールなし）は画面に明示し、選択だけを成功とは見せない。
window.SemAdminNotificationView=(()=>{
 const ROUTE='#/admin/notifications';
 let gen=0,ctl=null;
 const route=hash=>hash===ROUTE;
 const el=(tag,props={},...kids)=>{const e=document.createElement(tag);for(const[k,v]of Object.entries(props)){if(k==='text')e.textContent=v;else if(k==='class')e.className=v;else if(v!==undefined)e.setAttribute(k,v);}for(const k of kids)if(k)e.append(k);return e;};
 const bool=v=>typeof v==='boolean';
 function valid(v){return !!v&&typeof v==='object'&&Array.isArray(v.items)&&v.items.length>0&&v.items.length<=50&&['mailAvailable','pushAvailable','hasEmail','hasDevice'].every(k=>bool(v[k]))&&v.items.every(i=>i&&typeof i.kind==='string'&&typeof i.label==='string'&&typeof i.description==='string'&&bool(i.mail)&&bool(i.push)&&Number.isInteger(i.version)&&i.version>=0);}
 async function csrf(signal){const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});if(!c.ok)return null;const t=(await c.json()).token;return typeof t==='string'?t:null;}
 function reset(){gen++;ctl?.abort();ctl=null;}
 function render(app,options){
  reset();const g=gen;ctl=new AbortController();
  app.replaceChildren();
  const head=el('div',{class:'heading'});head.append(el(options.frame?'h2':'h1',{text:'管理者向け通知の設定'}));
  const section=el('section',{class:'panel',id:'admin-notifications'});section.setAttribute('data-unlisted',''); // 修正事項にない項目（管理者ごとの受け取り方法）。いったん非表示
  if(options.frame)section.append(head);else app.append(head);
  app.append(section);
  if(!options.isAdmin){section.append(el('p',{role:'alert',text:'全体管理者の権限が必要です。'}),el('a',{href:'#/',text:'イベント一覧へ戻る'}));return;}
  let view=null,draft=new Map(),message=null,busy=false;
  const dirty=()=>view?.items.some(i=>{const d=draft.get(i.kind);return d&&(d.mail!==i.mail||d.push!==i.push);})===true;
  const stateLine=(id,ok,onText,offText)=>el('li',{id,class:ok?'ok':'warn',text:(ok?'✓ ':'△ ')+(ok?onText:offText)});
  function paint(status,error){
   section.replaceChildren(el('h2',{text:'管理者向け通知の設定'}));
   if(status==='loading'){section.append(el('p',{id:'admin-notifications-status',class:'tiny muted',role:'status',text:'設定を読み込んでいます。'}));return;}
   if(status==='error'){const p=el('p',{id:'admin-notifications-status',role:'alert',text:error+' '});const b=el('button',{type:'button',id:'admin-notifications-retry',class:'compact',text:'再読み込み'});b.onclick=load;p.append(b);section.append(p);return;}
   section.append(el('p',{class:'tiny muted',text:'承認の依頼などが届いたときに、サービス管理者のあなたへ知らせる方法を、通知の種類ごとに選びます。メッセージ（受信箱）には常に届きます。ここで選ぶのは、受信箱に加えてメール・プッシュでも受け取るかどうかです。この設定はあなた自身の受け取り方だけで、ほかの管理者には影響しません。'}));
   const states=el('ul',{id:'admin-notifications-states',class:'tiny'});
   states.append(
    stateLine('an-mail-service',view.mailAvailable,'サービスのメール送信は設定済みです。','サービスのメール送信が未設定のため、メールは届きません。「メール送信設定」で設定してください。'),
    stateLine('an-mail-address',view.hasEmail,'あなたのメールアドレスは登録済みです。','あなたのメールアドレスを確認できないため、メールは届きません。'),
    stateLine('an-push-service',view.pushAvailable,'サービスのプッシュ配信は有効です（送信設定あり）。','サービスのプッシュ配信が無効（送信設定なし）のため、プッシュは届きません。'),
    stateLine('an-push-device',view.hasDevice,'プッシュを受け取る端末を登録済みです。','プッシュを受け取る端末が未登録です。通知設定で端末を登録するとプッシュが届きます。'));
   section.append(states);
   const table=el('table',{id:'admin-notifications-table'});
   const hr=el('tr');for(const h of['通知の種類','受信箱','メール','プッシュ'])hr.append(el('th',{scope:'col',text:h}));
   table.append(el('thead',{},hr));
   const body=el('tbody');
   for(const i of view.items){
    const d=draft.get(i.kind)??{mail:i.mail,push:i.push};
    const box=(channel,label)=>{const cb=el('input',{type:'checkbox','data-kind':i.kind,'data-channel':channel,'aria-label':i.label+'を'+label+'で受け取る'});cb.checked=d[channel];cb.disabled=busy;cb.onchange=()=>{draft.set(i.kind,{...(draft.get(i.kind)??{mail:i.mail,push:i.push}),[channel]:cb.checked});message=null;paint('ready');};return cb;};
    const name=el('td');name.append(el('strong',{text:i.label}),el('br'),el('span',{class:'tiny muted',text:i.description}));
    body.append(el('tr',{'data-kind':i.kind},name,el('td',{text:'常に届く'}),el('td',{},box('mail','メール')),el('td',{},box('push','プッシュ'))));
   }
   table.append(body);section.append(el('div',{class:'table-wrap'},table));
   const save=el('button',{type:'button',id:'admin-notifications-save',class:'primary',text:'保存',disabled:busy||!dirty()?'':undefined});
   const cancel=el('button',{type:'button',id:'admin-notifications-cancel',class:'compact',text:'変更を取り消す',disabled:busy||!dirty()?'':undefined});
   save.onclick=submit;cancel.onclick=()=>{draft=new Map();message=null;paint('ready');};
   section.append(el('div',{class:'actions'},save,cancel));
   if(message)section.append(el('p',{id:'admin-notifications-message',class:message.kind==='error'?'error':'notice',role:message.kind==='error'?'alert':'status',text:message.text}));
   section.append(el('p',{class:'tiny muted',text:'届く内容は件名と固定の案内文だけです（利用者の入力・メールアドレスは含めません）。メールの文面は「メール文面」で編集できます。'}));
  }
  async function submit(){
   if(busy||!dirty())return;
   const changes=view.items.filter(i=>{const d=draft.get(i.kind);return d&&(d.mail!==i.mail||d.push!==i.push);}).map(i=>({kind:i.kind,mail:draft.get(i.kind).mail,push:draft.get(i.kind).push,expectedVersion:i.version}));
   busy=true;message=null;paint('ready');
   try{
    const token=await csrf(ctl.signal);if(g!==gen)return;
    if(!token)throw Error('csrf');
    const r=await fetch('/api/ui/administration/admin-notifications',{method:'POST',cache:'no-store',credentials:'same-origin',signal:ctl.signal,headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify({changes})});
    if(g!==gen)return;
    if(r.status===401){options.unauthorized?.();return;}
    const text=await r.text();let json=null;try{if(text.length<=65536)json=JSON.parse(text);}catch{json=null;}
    busy=false;
    if(r.ok&&valid(json)){view=json;draft=new Map();message={kind:'ok',text:'保存しました。'};paint('ready');return;}
    message={kind:'error',text:r.status===409?'ほかの操作で設定が変わっています。最新の内容を読み込んでから、もう一度選んでください。':r.status===403?'全体管理者の権限がなくなった可能性があります。':'保存できませんでした。時間をおいて、もう一度お試しください。'};
    paint('ready');
    if(r.status===409){const b=el('button',{type:'button',id:'admin-notifications-reload',class:'compact',text:'最新を読み込む'});b.onclick=load;section.querySelector('#admin-notifications-message')?.after(b);}
   }catch{if(g!==gen)return;busy=false;message={kind:'error',text:'通信できませんでした。保存できたかどうかを確認できていません。「最新を読み込む」で状態を確認してください。'};paint('ready');const b=el('button',{type:'button',id:'admin-notifications-reload',class:'compact',text:'最新を読み込む'});b.onclick=load;section.querySelector('#admin-notifications-message')?.after(b);}
  }
  async function load(){
   ctl?.abort();const cc=ctl=new AbortController();paint('loading');view=null;draft=new Map();message=null;busy=false;
   try{
    const r=await fetch('/api/ui/administration/admin-notifications',{cache:'no-store',credentials:'same-origin',signal:cc.signal});if(g!==gen||cc!==ctl)return;
    if(r.status===401){options.unauthorized?.();return;}
    if(!r.ok){paint('error',r.status===403?'全体管理者の権限がなくなった可能性があります。':'設定を読み込めませんでした。');return;}
    const text=await r.text();if(text.length>65536)throw Error('size');const v=JSON.parse(text);if(g!==gen||cc!==ctl)return;
    if(!valid(v)){paint('error','設定の形式が正しくないため表示できません。再読み込みしてください。');return;}
    view=v;paint('ready');
   }catch{if(g!==gen||cc!==ctl)return;paint('error','設定を読み込めませんでした。');}
  }
  load();
 }
 return Object.freeze({route,render,reset,editing:()=>!!document.querySelector('#admin-notifications-save:not([disabled])')});
})();

// 管理者の「承認待ちボックス」（#/admin/approvals）。アカウント削除・履歴の引き継ぎ（復旧）・招待リンクの依頼の確認待ちを、申請の古い順に1か所へ並べる。メールボックスと同じく、一覧だけを先に出し、行を押すとモーダルで詳細と承認／否認を出す。
// 読み取り：GET /api/ui/administration/approvals ・ GET .../approvals/count（メニューの件数）。判断は各業務の既存API（削除・復旧：.../{id}/decision。招待：既存の判断画面）を使い、権限・監査・メール通知の条件はサーバーのまま。
// 利用者の入力（理由・説明・表示名）はtextContentだけで表示する。処理後は一覧から消える（記録はサーバーの監査履歴）。結果不明のときは成功と表示せず、読み直して確かめる。
// #/admin/approvals/<deletion|recovery|invitation>/<id> は、その申請のモーダルを直接開く（通知のリンク。見つからなければ処理済みの案内）。閉じると一覧（#/admin/approvals）へ戻す。
window.SemApprovalsView=(()=>{
 const BASE='#/admin/approvals';
 const DAY=86400000;
 const KINDS={deletion:'アカウントの削除',recovery:'履歴の引き継ぎ（復旧）',invitation:'招待リンクの依頼',selfRelease:'登録の取り消しの申請',partException:'兼務の例外の申請'};
 const byEvent=kind=>kind==='selfRelease'||kind==='partException'; // イベントの登録に関する申請（判断はイベント側のAPI。担当管理者も判断できる）
 let gen=0,ctl=null,countCtl=null;
 const route=hash=>hash===BASE||/^#\/admin\/approvals\/(deletion|recovery|invitation|selfRelease|partException)\/[A-Za-z0-9:-]{1,128}$/.test(hash);
 const target=hash=>{const m=/^#\/admin\/approvals\/(deletion|recovery|invitation|selfRelease|partException)\/([A-Za-z0-9:-]{1,128})$/.exec(hash);return m?{kind:m[1],id:m[2]}:null;};
 const el=(tag,props={},...kids)=>{const e=document.createElement(tag);for(const[k,v]of Object.entries(props)){if(k==='text')e.textContent=v;else if(k==='class')e.className=v;else if(v!==undefined)e.setAttribute(k,v);}for(const k of kids)if(k)e.append(k);return e;};
 const str=(v,n)=>typeof v==='string'&&v.length<=n;
 const date=v=>typeof v==='string'&&Number.isFinite(Date.parse(v));
 function valid(v){
  return !!v&&typeof v==='object'&&Array.isArray(v.items)&&v.items.length<=300&&v.items.every(i=>i&&typeof i==='object'&&KINDS[i.kind]&&str(i.id,128)&&i.id.length>0&&str(i.requesterName,2000)&&str(i.text,2000)&&date(i.requestedAt)
   &&(i.kind!=='recovery'||str(i.deletedDisplayName,2000)&&date(i.deletedAt)&&typeof i.eligible==='boolean')&&(i.kind!=='invitation'||Number.isInteger(i.count)&&Number.isInteger(i.days))&&(!byEvent(i.kind)||str(i.eventId,128)&&i.eventId.length>0&&str(i.eventTitle,2000)&&str(i.what,2000)));
 }
 async function csrf(signal){const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});if(!c.ok)return null;const t=(await c.json()).token;return typeof t==='string'?t:null;}
 async function post(path,body,signal){
  try{
   const token=await csrf(signal);if(!token)return {status:0};
   const r=await fetch(path,{method:'POST',cache:'no-store',credentials:'same-origin',signal,headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(body)});
   let json=null;try{const t=await r.text();if(t.length<=16384)json=JSON.parse(t);}catch{json=null;}
   return {status:r.status,json};
  }catch{return {status:0};}
 }
 const elapsed=at=>{const d=Math.floor((Date.now()-Date.parse(at))/DAY);return d<=0?'本日申請':'申請から'+d+'日';};
 const message=(r,fallback)=>typeof r?.json?.error==='string'?r.json.error:r?.status===0?'通信できませんでした。処理できたかどうかを確認できていません。「最新に更新」で状態を確認してください。':fallback;

 // メニューの件数。管理者だけが呼ぶ。失敗・権限なしは null（件数を出さない。0件とは見せない）。
 async function count(){
  countCtl?.abort();const c=countCtl=new AbortController();
  try{
   const r=await fetch('/api/ui/administration/approvals/count',{cache:'no-store',credentials:'same-origin',signal:c.signal});
   if(c!==countCtl||!r.ok)return null;
   const t=await r.text();if(t.length>1024)return null;const j=JSON.parse(t);
   return j&&Object.keys(j).join()==='count'&&Number.isInteger(j.count)&&j.count>=0&&j.count<=100000?j.count:null;
  }catch{return null;}
 }
 function dropModal(){const d=document.getElementById('approval-dialog');if(d){if(d.open)d.close();d.remove();}}
 function reset(){gen++;ctl?.abort();ctl=null;dropModal();}

 function render(app,options){
  reset();const g=gen;
  app.replaceChildren();
  const head=el('div',{class:'heading'});head.append(el('h1',{text:'承認待ちボックス'}));
  const section=el('section',{class:'panel',id:'approval-box'});
  app.append(head,section);
  if(!options.isAdmin){section.append(el('p',{role:'alert',text:'管理者（全体管理者・担当管理者）の権限が必要です。'}),el('a',{href:'#/',text:'イベント一覧へ戻る'}));return;}
  const want=target(location.hash);
  let notice=null;
  const dt=at=>options.dateText?options.dateText(at):at;
  function paint(items){
   section.replaceChildren(el('p',{class:'tiny muted',text:'アカウントの削除・履歴の引き継ぎ（復旧）・招待リンクの依頼・登録の取り消しの申請・兼務の例外の申請のうち、判断を待っているものを（担当管理者には、自分が担当するイベントの取り消しと兼務の申請だけが出ます）、申請の古い順に表示します。判断すると一覧から消え、記録は「履歴」の監査履歴に残ります。'}));
   const bar=el('p',{},el('strong',{id:'approval-total',text:items.length+'件'}),document.createTextNode('　'));
   const refresh=el('button',{type:'button',id:'approval-refresh',class:'compact',text:'最新に更新'});refresh.onclick=()=>load();bar.append(refresh);
   section.append(bar);
   if(notice){section.append(el('p',{id:'approval-notice',role:'status',text:notice}));}
   if(items.length===0){section.append(el('p',{id:'approval-empty',role:'status',text:'確認待ちの申請はありません。'}));return;}
   const ul=el('ul',{id:'approval-list'});ul.style.listStyle='none';ul.style.padding='0';
   for(const q of items)ul.append(row(q));
   section.append(ul);
   const hit=want&&items.find(i=>i.kind===want.kind&&i.id===want.id);
   if(hit&&!deepOpened){deepOpened=true;openModal(hit);}
  }
  let deepOpened=false;
  // 一覧の1行（メールボックスと同じ。押すとモーダルで詳細）。理由・説明の全文は一覧に出さず、冒頭だけ。
  function row(q){
   const first=q.text.replace(/\s+/g,' ').trim();
   const snippet=first.length>40?first.slice(0,40)+'…':first;
   const open=el('button',{type:'button',class:'message-title approval-open','data-kind':q.kind,'data-id':q.id,text:q.requesterName+' さん：'+snippet});
   open.onclick=()=>openModal(q,open);
   const li=el('li',{class:'approval-row','data-kind':q.kind,'data-id':q.id});
   li.append(el('article',{class:'inbox-message'},el('span',{class:'badge',text:KINDS[q.kind]}),open,el('small',{text:elapsed(q.requestedAt)+'（'+dt(q.requestedAt)+'）'})));
   return li;
  }
  // モーダル（詳細と承認／否認）。閉じる（×・キャンセル・Esc）では何も保存しない。通知の直接リンクで開いたときは、閉じたあと一覧のURLへ戻す。
  function closeModal(){const d=document.getElementById('approval-dialog');if(d?.open)d.close();}
  function openModal(q,origin){
   dropModal();
   const d=el('dialog',{id:'approval-dialog','aria-labelledby':'approval-dialog-title'});
   const title=el('h2',{id:'approval-dialog-title',text:KINDS[q.kind]});
   const x=el('button',{type:'button','aria-label':'閉じる',text:'×'});x.onclick=closeModal;
   const form=el('div',{class:'approval-modal'},el('div',{class:'dialog-heading'},title,x),detail(q),el('div',{class:'dialog-footer'},(()=>{const b=el('button',{type:'button',id:'approval-close',text:'閉じる'});b.onclick=closeModal;return b;})()));
   d.append(form);
   d.addEventListener('close',()=>{d.remove();if(target(location.hash)){try{history.replaceState(history.state,'',location.pathname+location.search+BASE);}catch{}}if(origin?.isConnected)origin.focus({preventScroll:true});});
   app.append(d);
   if(d.showModal)d.showModal();else d.setAttribute('open','');
  }
  function detail(q){
   const reason=el('p',{class:'approval-text',text:q.text});reason.style.whiteSpace='pre-wrap';reason.style.overflowWrap='anywhere';
   const msg=el('p',{role:'alert',class:'approval-message',hidden:''});
   const li=el('div',{class:'approval-detail','data-kind':q.kind,'data-id':q.id});
   const why=el('textarea',{name:'DecisionReason',maxlength:'500',rows:'2','aria-label':'判断の理由（任意）'});
   const whyLabel=()=>el('label',{},el('span',{class:'tiny muted',text:'判断の理由（任意・500文字まで。申請者には通知されません）'}),why);
   const whyValue=()=>{const t=why.value.replace(/\r\n/g,'\n').trim();if(t.length>500||/[\p{Cc}\p{Cf}]/u.test(t.replace(/\n/g,''))){msg.textContent='理由は500文字以内で、改行以外の制御文字は使えません。';msg.hidden=false;why.focus();return false;}return t;};
   const title=el('p',{},el('span',{class:'badge',text:KINDS[q.kind]}),document.createTextNode(' '),el('strong',{text:q.requesterName}),document.createTextNode(' さん　'+elapsed(q.requestedAt)+'（'+dt(q.requestedAt)+'）'));
   li.append(title);
   if(q.kind==='recovery'){
    li.append(el('p',{text:'削除済みアカウント「'+q.deletedDisplayName+'」（'+dt(q.deletedAt)+' に削除）の履歴の引き継ぎを申請しています。'}),
     el('p',{class:'tiny muted',text:q.eligible?'条件を満たしています（登録から1週間以内・参加登録前）。':'条件を満たしていません（登録から1週間を過ぎた、または参加登録などがあります）。承認できません。'}));
   }
   if(q.kind==='invitation')li.append(el('p',{class:'tiny muted',text:'招待人数 '+q.count+'人・有効期間 '+q.days+'日の依頼です。'}));
   if(q.kind==='selfRelease')li.append(el('p',{text:'イベント「'+q.eventTitle+'」の「'+q.what+'」の取り消しを申請しています。'}));
   if(q.kind==='partException')li.append(el('p',{text:'イベント「'+q.eventTitle+'」の「'+q.what+'」を、同じ曲の別のパートに追加して兼ねる申請です。'}));
   li.append(el('p',{class:'tiny muted',text:q.kind==='deletion'?'削除したい理由':q.kind==='recovery'?'説明':q.kind==='selfRelease'?'取り消したい理由':q.kind==='partException'?'兼ねたい理由':'依頼の目的'}),reason);
   if(byEvent(q.kind)){
    const pe=q.kind==='partException',name=pe?'兼務の例外の申請':'登録の取り消しの申請';
    const yes=el('button',{type:'button',class:'primary','data-decision':'approve',text:pe?'承認して登録する':'承認して取り消す'});
    const no=el('button',{type:'button','data-decision':'reject',text:'却下する'});
    const act=async approve=>{
     const r=whyValue();if(r===false)return;
     yes.disabled=true;no.disabled=true;msg.hidden=true;
     const c=await post('/api/ui/events/'+encodeURIComponent(q.eventId)+(pe?'/part-exception-requests/':'/my-release-requests/')+encodeURIComponent(q.id)+'/decision',r?{approve,reason:r}:{approve},ctl?.signal);
     if(g!==gen)return;
     if(c.status===401){options.unauthorized?.();return;}
     if(c.status===200&&c.json&&['Approved','Rejected'].includes(c.json.status)){notice=name+'を'+(approve?pe?'承認し、パートを登録しました。':'承認し、登録を取り消しました。':'却下しました。')+'申請者の受信箱へ結果を通知します。';options.changed?.();closeModal();load();return;}
     if(c.status===409&&c.json&&c.json.code==='selfDecision'){notice='自分自身の申請は、承認も却下もできません。ほかの管理者に判断を依頼してください。';closeModal();load();return;}
     if(c.status===404||c.status===409&&c.json&&c.json.code==='notPending'){notice='この申請は、すでに判断または取り下げられたか、見つかりませんでした。最新の状態を表示しています。';closeModal();load();return;}
     msg.textContent=message(c,'処理できませんでした。');msg.hidden=false;yes.disabled=false;no.disabled=false;
    };
    yes.onclick=()=>act(true);no.onclick=()=>act(false);
    if(q.own===true&&q.selfApprovable===true&&!pe){li.append(el('p',{class:'tiny muted','data-self-decision':'sole',text:'ほかに承認できる管理者がいないため、自分で承認できます。承認の履歴には「自己承認（ほかに承認者なし）」と残ります。却下はできません（取り下げはイベントのページからできます）。'}),yes,msg);yes.textContent='自己承認して取り消す';return li;}
    if(q.own===true){li.append(el('p',{class:'tiny muted','data-self-decision':'blocked',text:'自分自身の申請は、承認も却下もできません。ほかの管理者に判断を依頼してください。'}));return li;}
    li.append(el('p',{class:'tiny muted',text:pe?'承認すると、このパートを申請者で登録します（曲数の上限などのほかの条件は通常どおりです。ほかの人が先に登録していると承認できません）。申請者へ結果を通知します。':'承認すると登録を取り消します（キャンセル待ちがあれば繰り上げます）。申請者へ結果を通知します。'}),whyLabel(),yes,no,msg);
    return li;
   }
   if(q.kind==='invitation'){
    const sel=el('select',{name:'ApprovalDecision','aria-label':q.requesterName+' さんの依頼への判断'},el('option',{value:'Approved',text:'許可してリンクを発行'}),el('option',{value:'Rejected',text:'拒否'}));
    const note=el('textarea',{name:'ApprovalComment',maxlength:'500',rows:'2','aria-label':'依頼者へのコメント（任意）'});
    const go=el('button',{type:'button',class:'primary','data-invitation-decide':q.id,text:'判断を確定'});
    let opId=null,sent=null;
    go.onclick=async()=>{
     const comment=note.value.replace(/\r\n/g,'\n').trim();
     if(comment.length>500||/[\p{Cc}\p{Cf}]/u.test(comment.replace(/\n/g,''))||/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/.test(comment)){msg.textContent='コメントは500文字以内で、改行以外の制御文字は使えません。';msg.hidden=false;note.focus();return;}
     const decision=sel.value;
     if(!opId||sent!==decision+'\n'+comment){opId=crypto.randomUUID?crypto.randomUUID():'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g,c=>{const r=crypto.getRandomValues(new Uint8Array(1))[0]&15;return (c==='x'?r:(r&3|8)).toString(16);});sent=decision+'\n'+comment;} // 結果不明の再送は同じ操作番号（二重に発行しない）
     go.disabled=true;sel.disabled=true;note.readOnly=true;msg.hidden=true;
     const c=await post('/api/ui/administration/invitations/requests/'+encodeURIComponent(q.id)+'/decision',{operationId:opId,decision,comment},ctl?.signal);
     if(g!==gen)return;
     if(c.status===401){options.unauthorized?.();return;}
     const j=c.json,good=c.status===200&&j&&j.request&&j.request.id===q.id&&j.request.status===decision&&(decision==='Rejected'?j.invitation===null:!!j.invitation&&typeof j.invitation.id==='string');
     if(good){notice=decision==='Approved'?'依頼を許可し、招待リンクを発行しました。「招待管理」の発行済み一覧から表示できます。依頼者の受信箱へ結果を通知します。':'依頼を拒否しました。依頼者の受信箱へ結果を通知します。';closeModal();load();return;}
     const code=j&&j.code;
     if(c.status===404||c.status===409&&code==='requestDecided'){notice='この依頼は、ほかの管理者が先に判断したか、見つかりませんでした。最新の状態を表示しています。';closeModal();load();return;}
     sel.disabled=false;note.readOnly=false;go.disabled=false;
     msg.textContent=c.status===409&&code==='requestInvalid'?'この依頼は内容に不備があるため許可できません。拒否はできます。':c.status===409&&code==='requesterInactive'?'依頼者が現在利用できない状態のため許可できません。拒否はできます。':c.status===403?'全体管理者の権限を確認できないため、この操作はできません。':c.status===429?'操作が多すぎます。しばらく待ってからもう一度お試しください。':message(c,'判断できませんでした。');
     if(c.status===0||c.status>=500)msg.textContent='処理できたかどうかを確認できませんでした。もう一度「判断を確定」を押すと同じ内容で確認します（処理済みなら二重には発行しません）。';
     msg.hidden=false;
    };
    li.append(el('label',{},el('span',{class:'tiny muted',text:'判断 '}),sel),el('label',{},el('span',{class:'tiny muted',text:'依頼者へのコメント（任意・500文字まで）'}),note),go,el('p',{class:'tiny muted',text:'許可すると招待リンクを発行します。結果は依頼者の受信箱へ通知します（Push・メールは送りません）。'}),msg);
    return li;
   }
   const ok=el('input',{type:'checkbox','aria-label':q.requesterName+' さんの'+(q.kind==='deletion'?'削除':'復旧')+'を承認する内容を理解した'});
   const approve=el('button',{type:'button',class:'primary','data-decision':'approve',text:q.kind==='deletion'?'承認して削除する':'承認して引き継ぐ',disabled:''});
   const reject=el('button',{type:'button','data-decision':'reject',text:'却下する'});
   ok.onchange=()=>{approve.disabled=!ok.checked||q.eligible===false;};
   const decide=async decision=>{
    const r=whyValue();if(r===false)return;
    approve.disabled=true;reject.disabled=true;ok.disabled=true;msg.hidden=true;
    const path=(q.kind==='deletion'?'/api/ui/administration/account-deletions/':'/api/ui/administration/account-recoveries/')+encodeURIComponent(q.id)+'/decision';
    const c=await post(path,r?{decision,reason:r}:{decision},ctl?.signal);
    if(g!==gen)return;
    if(c.status===401){options.unauthorized?.();return;}
    if(c.status===200&&c.json&&c.json.id===q.id&&['Approved','Rejected'].includes(c.json.status)){
     notice=(q.kind==='deletion'?'アカウント削除の申請':'履歴の引き継ぎの申請')+'を'+(decision==='approve'?'承認':'却下')+'しました。';
     options.changed?.();closeModal();load();return;
    }
    msg.textContent=message(c,'処理できませんでした。');msg.hidden=false;reject.disabled=false;ok.disabled=false;ok.onchange();
    if(c.status===404||c.status===409||c.status===0){const b=el('button',{type:'button',class:'compact',text:'最新に更新'});b.onclick=()=>load();msg.after(b);}
   };
   approve.onclick=()=>decide('approve');reject.onclick=()=>decide('reject');
   li.append(el('label',{class:'inline'},ok,el('span',{text:q.kind==='deletion'?' 承認すると、本人のメールアドレス・パスキー・プロフィールなどを削除し、復旧キーを本人のメールへ送ります（取り消せません。復旧キーのメールを送れないときは承認できません）':' 承認すると、削除済みアカウントの履歴を、このアカウントへ引き継ぎます（取り消せません。メール・パスキー・プロフィールは戻りません）'})),whyLabel(),approve,reject,msg);
   return li;
  }
  async function load(){
   ctl?.abort();const cc=ctl=new AbortController();
   section.replaceChildren(el('p',{id:'approval-status',class:'tiny muted',role:'status',text:'承認待ちを読み込んでいます。'}));
   try{
    const r=await fetch('/api/ui/administration/approvals',{cache:'no-store',credentials:'same-origin',signal:cc.signal});if(g!==gen||cc!==ctl)return;
    if(r.status===401){options.unauthorized?.();return;}
    const fail=t=>{const p=el('p',{id:'approval-status',role:'alert',text:t+' '});const b=el('button',{type:'button',id:'approval-retry',class:'compact',text:'再読み込み'});b.onclick=()=>load();p.append(b);section.replaceChildren(p);};
    if(!r.ok){fail(r.status===403?'管理者の権限がなくなった可能性があります。':'承認待ちを読み込めませんでした。');return;}
    const t=await r.text();if(t.length>1048576)throw Error('size');const v=JSON.parse(t);if(g!==gen||cc!==ctl)return;
    if(!valid(v)){fail('承認待ちの形式が正しくないため表示できません。');return;}
    let items=v.items;
    if(want&&!items.some(i=>i.kind===want.kind&&i.id===want.id)&&!notice)notice='指定された申請は、すでに処理されたか、見つかりませんでした。';
    paint(items);options.counted?.(items.length);
   }catch{if(g!==gen||cc!==ctl)return;section.replaceChildren(el('p',{id:'approval-status',role:'alert',text:'承認待ちを読み込めませんでした。'}));}
  }
  load();
 }
 return Object.freeze({route,render,reset,count,editing:()=>false});
})();
