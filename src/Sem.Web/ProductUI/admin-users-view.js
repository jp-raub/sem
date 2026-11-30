'use strict';
// サービス管理（#/admin/users）のアカウント表（閲覧専用）と、管理者が復旧（認証リセット）を始める操作を、
// 読み取り投影 /api/ui/admin/users と復旧API /api/admin/recovery/*（WP05 PR①）へ接続する（WP05 PR④b）。
// 固定mockの account-management.js のDOM（表・role-tags・account-name・モーダルの fieldset／認証リセットの追加確認）を使い、模擬の保存・ブラウザー保存領域の利用は移植しない。
// プロフィール編集・権限変更・アカウント削除は未接続（無効）と明示する。メール・Credential ID・トークン・assertionはDTO・DOM・URL・保存領域・コンソールへ出さず、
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

 // ---- 読み取り投影 ----
 function valid(v){
  if(!keys(v,'actorId,more,page,siteName,users')||!id(v.actorId)||!text(v.siteName,2000)||!Number.isInteger(v.page)||v.page<0||typeof v.more!=='boolean'||!Array.isArray(v.users)||v.users.length>100)return false;
  const seen=new Set();
  return v.users.every(u=>{
   if(!keys(u,'canRecover,displayName,emailConfirmed,enabled,eventAdmin,id,isAdmin,lastLoginAt,privileged,recovery,self')||!id(u.id)||seen.has(u.id)||!text(u.displayName,2000)||!date(u.lastLoginAt))return false;seen.add(u.id);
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
 function tags(u,esc){return `${u.privileged?'<span class="badge">特権アカウント</span> ':''}${u.isAdmin?'<span class="badge">全体管理者</span> ':''}${u.eventAdmin?'<span class="badge">イベント管理者</span> ':''}<span class="badge">ユーザー</span>`;}
 function panel(v){
  const {esc,dateText}=env;
  const rows=v.users.map(u=>`<tr data-account-row="${esc(u.id)}"><td><button type="button" class="account-name" id="account-open-${esc(u.id)}" data-account-id="${esc(u.id)}">${esc(u.displayName||'（表示名なし）')}</button></td><td><div class="role-tags">${tags(u,esc)}</div></td><td>${u.lastLoginAt?esc(dateText(u.lastLoginAt)):'不明'}</td></tr>`).join('');
  return `<section class="panel admin-users" id="admin-users"><h2>ユーザーアカウント</h2><p class="tiny muted">表示名からプロフィール（閲覧専用）・権限・認証の復旧を確認できます。最終ログインは認証成功の記録に基づき、記録がない場合は「不明」と表示します（推測で補いません）。プロフィールの編集・権限の変更・アカウントの削除はまだ接続していません。</p>${notice?`<p id="admin-users-notice" class="notice" role="status">${esc(notice)}</p>`:''}<div class="table-wrap"><table class="account-table"><thead><tr><th>表示名</th><th>権限</th><th>最終ログイン</th></tr></thead><tbody>${rows}</tbody></table></div>${v.users.length===0?'<p>表示できるアカウントはありません。</p>':''}${v.page>0||v.more?`<div class="actions"><button type="button" id="admin-users-prev" ${v.page===0?'disabled':''}>前の100件</button><button type="button" id="admin-users-next" ${!v.more?'disabled':''}>次の100件</button></div><p class="tiny muted">${v.page+1}ページ目・100件まで。</p>`:''}</section>`;
 }
 function failedPanel(){return '<section class="panel admin-users" id="admin-users"><h2>ユーザーアカウント</h2><p role="alert">アカウント一覧を表示できません。全体管理者の現在権限・保存済み記録・通信を確認できません。0件という意味ではありません。</p><button type="button" id="retry-admin-users">再読み込み</button></section>';}
 // authentication.js の loadAdministration から、招待台帳の描画の直後に呼ぶ。アカウント表の失敗で招待台帳を消さない。
 function mount({app,v,failed,esc,dateText,actor,page,setPage,reload,unauthorized}){
  env={esc,dateText,actor,page,setPage,reload,unauthorized};
  const anchor=app.querySelector('#unconnected-scope');if(!anchor)return;
  anchor.insertAdjacentHTML('afterend',failed||!v?failedPanel():panel(v));notice='';
  app.querySelector('#retry-admin-users')?.addEventListener('click',()=>reload());
  app.querySelectorAll('[data-account-id]').forEach(b=>{b.onclick=()=>open(b.dataset.accountId,b);});
  const prev=app.querySelector('#admin-users-prev'),next=app.querySelector('#admin-users-next');
  if(prev)prev.onclick=()=>{setPage(v.page-1);reload();};if(next)next.onclick=()=>{setPage(v.page+1);reload();};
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
  const unsupported=!supported();
  return `<fieldset><legend>プロフィール（閲覧専用）</legend><h3>${esc(row.displayName||'（表示名なし）')}</h3><p class="tiny muted">読み方・メール・SNS・設問への回答はこの画面では取得しません。本人以外のプロフィールを管理者が編集する機能は提供しません。</p><button type="button" id="admin-profile-page">プロフィールページを開く</button></fieldset>`
   +`<fieldset><legend>権限</legend><div class="role-tags">${tags(row,esc)}</div><label class="inline" data-field-extra="" data-explicit-required="false"><span class="compact-caption">全体管理者<span class="field-status" hidden>任意</span></span><input name="IsAdmin" type="checkbox" ${row.isAdmin?'checked':''} disabled></label><p class="tiny muted" id="admin-users-unconnected">プロフィールの編集・権限の変更・アカウントの削除はまだ接続していません（権限の変更は後続のWPで接続します）。${row.privileged?'特権アカウントは全体管理権限の解除・アカウント削除ができません。':''}</p><p class="tiny muted">イベント限定権限は各イベントの設定で変更します。</p></fieldset>`
   +`<fieldset><legend>認証のリセット（復旧モード）</legend><p id="admin-users-recovery-state">状態：${esc(stateText(row,rec))}</p><button type="button" id="account-start-recovery" ${row.canRecover&&!unsupported?'':'disabled'}>認証をリセットする</button>${active?' <button type="button" id="account-recovery-resend">復旧リンクを再送する</button> <button type="button" id="account-recovery-cancel" class="danger">復旧を取り消す</button>':''}${reason?`<p class="tiny muted" id="admin-users-recovery-reason">${esc(reason)}</p>`:''}${unsupported&&row.canRecover?`<p class="tiny muted" role="alert">${esc(E.unsupported)}</p>`:''}<p class="tiny muted">追加確認と管理者本人のパスキー再認証の後、直ちに実行します。通常の編集の保存・取消とは独立した即時操作で、取り消しても元に戻りません。未保存の権限・他のサービス設定は確定しません。</p><p id="admin-users-dialog-status" class="tiny muted" role="status">${esc(note||'')}</p></fieldset>`;
 }
 function bindView(f){
  $('#admin-profile-page').onclick=()=>{const target=f.row.id;dialog().close();location.hash='#/profiles/'+encodeURIComponent(target);};
  $('#account-start-recovery').onclick=()=>toReset(f);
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
  const f=flow;if(!f||f.busy)return;
  if(f.stage==='reset')doReset(f);else if(f.stage==='cancel')doCancel(f);else dialog().close();
 }
 // ダイアログが閉じたとき（×・Escape・背景・キャンセル・閉じる）。未送信の入力は破棄する。確定要求の送信後なら中断せず結果を待つ。
 function closeEditor(){
  const f=flow;if(!f)return;gen++;if(!f.committing)controller?.abort();controller=null;flow=null;
  if(f.changed)env?.reload();
  if(f.origin?.isConnected)f.origin.focus({preventScroll:true});
 }
 function reset(){gen++;controller?.abort();controller=null;flow=null;env=null;notice='';}
 return Object.freeze({valid,read,mount,submit,closeEditor,reset,active:()=>!!flow});
})();
