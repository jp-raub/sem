'use strict';
// 採用mockの最終account管理hub・旧入口・パスキー追加3段階・削除確認のDOMを使い、本人のパスキー追加・削除を
// /api/account/passkeys/*（WP03 PR①）へ、メールアドレス変更を /api/account/email/*（WP04 PR①）へ接続する。復旧の本人側の完了は ProductUI/recovery-view.js が接続する。管理者が復旧を始める操作は ProductUI/admin-users-view.js（サービス管理）が接続する。
// mockの模擬段階送り・デモ用の期限切れ表示ボタン・既定名・localStorage／sessionStorageは使わない。
// メールのトークン・assertion／attestation（credential）はこのクロージャのメモリだけで扱い、DOM・URL・console・保存領域へ残さない。
(()=>{
 const TOKEN=/^[A-Za-z0-9_-]{1,128}$/,REF=/^[A-Za-z0-9_-]{1,128}$/,LINK=/^#\/account\/passkeys\?addition=(.*)$/,EMAIL_LINK=/^#\/account\/email\?change=(.*)$/,PLAIN=/^#\/account\/(?:manage|passkeys|email)$/;
 const FAIL='通信できませんでした。接続を確認して、もう一度お試しください。',THROTTLED='操作が多すぎます。しばらく待ってからお試しください。';
 const UNSUPPORTED='この環境ではパスキーを使えません。対応するブラウザー・端末（HTTPS）で開き直してください。';
 const CANCELLED='本人確認を中断しました。端末の確認を完了してから、もう一度お試しください。';
 const MAIL_OFF='メール送信が未設定のため、パスキーを追加できません。管理者へ連絡してください。';
 const INVALID='この追加手続きは無効、期限切れ、使用済み、または追加を始めたログインとは別のログインで開かれています。パスキーの追加を最初からやり直してください。';
 const NAME_BAD=/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}\p{Co}\p{Cn}\p{Cs}]/u;
 const MAIL_OFF_EMAIL='メール送信が未設定のため、メールアドレスを変更できません。管理者へ連絡してください。';
 const BAD_ADDRESS='このメールアドレスには変更できません。形式と、現在のアドレスと異なることを確認してください。';
 const EMAIL_INVALID='このメール変更の手続きは無効、期限切れ、使用済み、または変更を始めたログインとは別のログインで開かれています（理由はここでは区別できません）。メールアドレスの変更を最初からやり直してください。';
 const EMAIL_DONE='メールアドレスを変更しました。すべてのログインが失効しました。新しいアドレスでログインし直してください（ログインには新しいアドレスを入力します）。';
 const EMAIL_SENT='確認メールの送信を依頼しました。メールの到達はこの画面では確認できません。届かない場合は、入力したアドレス・迷惑メールフォルダーを確認し、再送するか最初からやり直してください。';
 const NOTIFY='登録済みのメールアドレスへ通知メールを送る設定です。到達はこの画面では確認できません。';

 // ---- 検証（取得した値は信用せず、形・件数・型を固定する） ----
 const isoOrNull=x=>x===null||typeof x==='string'&&Number.isFinite(Date.parse(x));
 const keyOk=(k,ref)=>!!k&&typeof k==='object'&&Object.keys(k).sort().join(',')===(ref?'createdAt,name,ref':'createdAt,name')&&typeof k.name==='string'&&isoOrNull(k.createdAt)&&(!ref||typeof k.ref==='string'&&REF.test(k.ref));
 const head=v=>!!v&&Object.keys(v).sort().join(',')==='actorId,email,passkeys,siteName'&&['actorId','email','siteName'].every(k=>typeof v[k]==='string')&&Array.isArray(v.passkeys)&&v.passkeys.length<=512;
 const additionOk=a=>!!a&&Object.keys(a).sort().join(',')==='expiresAt,id,registrationUntil,stage'&&typeof a.id==='string'&&a.id.length>0&&a.id.length<=64&&['reauthentication','email','registration'].includes(a.stage)&&typeof a.expiresAt==='string'&&Number.isFinite(Date.parse(a.expiresAt))&&isoOrNull(a.registrationUntil);
 const validDto=v=>head(v)&&v.passkeys.every(k=>keyOk(k,false));
 const validState=s=>!!s&&Object.keys(s).sort().join(',')==='addition,keys'&&Array.isArray(s.keys)&&s.keys.length<=512&&s.keys.every(k=>keyOk(k,true))&&(s.addition===null||additionOk(s.addition));
 // 画面が使う本人値：/api/ui/account（変更しない）に、キー一覧だけ state の {ref,name,createdAt} を使う。
 const valid=v=>head(v)&&v.passkeys.every(k=>keyOk(k,true));
 function combine(dto,state){if(!validDto(dto)||!validState(state))return null;const v={...dto,passkeys:state.keys};return valid(v)?v:null;}
 const supported=()=>isSecureContext&&!!window.PublicKeyCredential&&typeof PublicKeyCredential.parseRequestOptionsFromJSON==='function'&&typeof PublicKeyCredential.parseCreationOptionsFromJSON==='function';

 // ---- 状態（メモリだけ） ----
 let actor=null,routeKey=null,emailDraft='',flow=null,emailFlow=null,pendingEmail=null,notice=null,hooks=null,gen=0,controller=null,pendingDelete=null,deleteGen=0,stale=false;
 function reset(){gen++;controller?.abort();controller=null;deleteGen++;pendingDelete?.controller?.abort();pendingDelete=null;pendingEmail?.controller?.abort();pendingEmail=null;stale=false;actor=null;routeKey=null;emailDraft='';flow=null;emailFlow=null;notice=null;}
 window.addEventListener('hashchange',reset);window.addEventListener('pagehide',reset);
 const newFlow=stage=>({stage,id:null,expiresAt:null,registrationUntil:null,token:null,name:'',status:null,busy:false,mailAccepted:null});
 const newEmailFlow=stage=>({stage,id:null,expiresAt:null,token:null,target:'',status:null,busy:false,focus:null});
 const changeOk=c=>!!c&&Object.keys(c).sort().join(',')==='expiresAt,id,stage'&&typeof c.id==='string'&&c.id.length>0&&c.id.length<=64&&['reauthentication','email'].includes(c.stage)&&typeof c.expiresAt==='string'&&Number.isFinite(Date.parse(c.expiresAt));
 const cur=()=>flow||emailFlow;

 // ---- ルート。メールのリンク（?addition=）は passkeys 画面として扱い、トークンは accept で取り込んでURLから消す ----
 function route(hash){if(PLAIN.test(hash))return hash;if(EMAIL_LINK.test(hash))return '#/account/email';return LINK.test(hash)?'#/account/passkeys':null;}
 function accept(hash,actorId){
  const em=EMAIL_LINK.exec(hash);
  if(em){
   // メール変更の確認リンク：受け取ったらすぐURLから消し、ここでは消費しない（ボタン操作でだけ confirm を呼ぶ）。
   try{history.replaceState(history.state,'',location.pathname+location.search+'#/account/email');}catch{/* 消せない環境でもトークンは表示しない */}
   reset();actor=actorId;routeKey='#/account/email';
   const t=TOKEN.test(em[1])?em[1]:null;
   emailFlow=newEmailFlow(t?'confirm':'invalid');emailFlow.token=t;
   if(!t)emailFlow.status={kind:'error',text:'確認リンクが正しくありません。メールのリンクを開き直すか、メールアドレスの変更を最初からやり直してください。'};
   return;
  }
  const m=LINK.exec(hash);if(!m)return;
  // 受け取ったらすぐURLから消す（履歴・共有・Referer・再読込への残存を避ける）。ここでは消費しない。
  try{history.replaceState(history.state,'',location.pathname+location.search+'#/account/passkeys');}catch{/* 消せない環境でもトークンは表示しない */}
  reset();actor=actorId;routeKey='#/account/passkeys';
  const token=TOKEN.test(m[1])?m[1]:null;
  flow=newFlow(token?'confirm':'invalid');flow.token=token;
  if(!token)flow.status={kind:'error',text:'確認リンクが正しくありません。メールのリンクを開き直すか、パスキーの追加を最初からやり直してください。'};
 }
 const active=()=>flow!==null||emailFlow!==null||pendingDelete?.busy===true||pendingEmail?.busy===true;

 // ---- API（CSRFはログイン後に毎回取り直す） ----
 async function post(action,value,signal,area='passkeys'){
  const r=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});
  if(!r.ok)throw Error('csrf');
  const csrf=await r.json();if(typeof csrf.token!=='string')throw Error('csrf');
  return fetch('/api/account/'+area+'/'+action,{method:'POST',cache:'no-store',credentials:'same-origin',signal,headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf.token},body:JSON.stringify(value)});
 }
 async function readJson(response,limit=65536){const text=await response.text();if(text.length>limit)throw Error('size');return JSON.parse(text);}

 // ---- 追加フローの表示 ----
 const labels=['既存パスキー再認証','保存済みメール再確認','追加パスキー登録'];
 function additionPage(v,{esc,dateText,displayName}){
  const f=flow,step=f.stage==='start'?0:f.stage==='create'?2:1,off=!supported()||f.busy;
  let text='',extra='',action='';
  if(f.stage==='start'){
   text='既存パスキーで直近の本人確認を行います。続けて、保存済みのメールアドレスへ確認メールの送信を依頼します。';
   action=`<button id="flow-next" class="primary" data-flow-action ${off?'disabled':''}>既存パスキーで本人確認</button>`;
  }else if(f.stage==='waiting'){
   text='確認メールの送信を依頼しました。メールの到達はこの画面では確認できません。届いたメールのリンクを開き、表示されるボタンを押して確認を完了してください（リンクを開いただけでは確認されません）。';
   action=`<button id="flow-resend" data-flow-action ${f.busy?'disabled':''}>確認メールを再送</button>`;
   extra=`<p class="tiny muted" id="flow-expires">この手続きの期限：${esc(dateText(f.expiresAt))}。再送しても期限は延びません。</p>`;
  }else if(f.stage==='confirm'){
   text='確認リンクから開きました。下のボタンを押すと、保存済みのメールアドレスの確認を完了します。ボタンを押すまで確認は行いません。';
   action=`<button id="flow-confirm" class="primary" data-flow-action ${f.busy?'disabled':''}>メールの確認を完了する</button>`;
  }else if(f.stage==='create'){
   text='メールの確認が完了しました。新しいパスキーの名前を指定してください。';
   extra=`<label>パスキー名<input id="passkey-name" maxlength="60" autocomplete="off" placeholder="例：仕事用のスマートフォン" value="${esc(f.name)}"></label>`;
   action=`<button id="flow-next" class="primary" data-flow-action ${off?'disabled':''}>パスキーを作成して登録</button>`;
  }else{
   text='この追加手続きは続けられません。';
   action='<button id="flow-restart" class="primary">最初からやり直す</button>';
  }
  const note=f.stage==='start'?'既存パスキーの再認証と、その時点のメール確認が両方必要です。過去の確認済みフラグだけでは追加できません。':f.stage==='create'?`作成できる期限：${esc(dateText(f.registrationUntil||f.expiresAt))}。端末の本人確認（生体認証・PIN等）が求められます。追加が完了すると、${NOTIFY}`:'パスキーの追加は、本人確認とメール確認が両方そろうまで保存されません。';
  const s=f.status,warn=!supported()&&f.stage!=='invalid'?UNSUPPORTED:'';
  return `<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / パスキー追加</div><section class="panel"><h1>パスキー追加</h1><ol class="flow-steps">${labels.map((l,i)=>`<li${i===step?' class="active"':''}>${l}</li>`).join('')}</ol><p>対象：${esc(displayName||'本人')} / ${esc(v.email)}</p><p id="flow-message">${esc(text)}</p>${extra}${action}<button id="cancel-account-flow">マイアカウントへ戻る</button><p id="account-flow-status" class="${s?.kind==='error'||warn?'error':'tiny muted'}" role="${s?.kind==='error'||warn?'alert':'status'}" aria-live="polite" data-state="${esc(s?.kind||(warn?'error':''))}" ${s||warn?'':'hidden'}>${esc(s?.text||warn)}</p><p class="tiny muted">${note}</p></section></div>`;
 }
 function status(kind,text){
  const f=cur();if(f)f.status=text?{kind,text}:null;
  const p=document.querySelector('#account-flow-status');if(!p)return;
  p.className=kind==='error'?'error':'tiny muted';p.setAttribute('role',kind==='error'?'alert':'status');p.dataset.state=text?kind:'';p.textContent=text;p.hidden=!text;
 }
 function busy(on){const f=cur();if(f)f.busy=on;document.querySelectorAll('#app [data-flow-action]').forEach(b=>{b.disabled=on||b.id==='flow-next'&&!supported();});}
 function paint(ctx,focusId){ctx.repaint(ctx.v);if(focusId)document.getElementById(focusId)?.focus({preventScroll:true});}
 // 失敗の区別。401はセッション終了として呼び出し側へ戻す。stageを無効に倒すのは手続き自体が続けられないとき。
 function failure(response,kind,ctx){
  if(response.status===401){ctx.expired();return null;}
  if(response.status===503)return MAIL_OFF;
  if(response.status===429)return kind==='resend'?'再送の回数または間隔の上限です。しばらく待つか、最初からやり直してください。':THROTTLED;
  if(response.status===400||response.status===404){if(kind!=='complete'){invalidate();return INVALID;}return '登録を完了できませんでした。名前の文字・期限・本人確認を確認して、もう一度お試しください。期限が切れている場合は最初からやり直してください。';}
  return '操作を完了できませんでした。時間をおいてお試しください。';
 }
 function invalidate(){if(flow){flow.stage='invalid';flow.token=null;}}
 const cancelled=e=>e&&(e.name==='NotAllowedError'||e.name==='AbortError');
 // 標準のoptionsは既存の鍵を除外対象に含めるため、同じ認証器には作成できない（InvalidStateError）。
 const DUPLICATE='この端末（認証器）には、このアカウントのパスキーがすでに登録されています。別の端末・認証器で作成してください。';
 const errorText=e=>cancelled(e)?CANCELLED:e&&e.name==='InvalidStateError'?DUPLICATE:FAIL;

 // ---- 追加の各操作 ----
 async function guarded(ctx,work,which){
  const f=which==='email'?emailFlow:flow;if(!f||f.busy)return;
  const g=gen,c=new AbortController();controller=c;busy(true);
  try{await work(f,g,c);}
  catch(e){if(g===gen)status('error',errorText(e));}
  finally{if(g===gen){controller=null;if(cur()===f)busy(false);}}
 }
 // 失敗の表示。手続き自体が続けられないときは「最初からやり直す」へ倒す。status() は flow に保持するため、再描画しても残る。
 function reject(ctx,response,kind){
  const text=failure(response,kind,ctx);if(text===null)return;
  status('error',text);
  if(flow?.stage==='invalid')paint(ctx,'flow-restart');
 }
 // 再認証付きの開始：add-begin → 既存鍵のassertion → add-reauth。
 const begin=ctx=>guarded(ctx,async(f,g,c)=>{
  if(!supported()){status('error',UNSUPPORTED);return;}
  status('info','端末で本人確認を行ってください。');
  const b=await post('add-begin',{},c.signal);if(g!==gen)return;
  if(!b.ok){reject(ctx,b,'begin');return;}
  const begun=await readJson(b);if(g!==gen)return;
  if(!begun||typeof begun.id!=='string'||!begun.options||typeof begun.options!=='object')throw Error('shape');
  f.id=begun.id;
  const credential=await navigator.credentials.get({publicKey:PublicKeyCredential.parseRequestOptionsFromJSON(begun.options),signal:c.signal});
  if(g!==gen)return;
  if(!credential){status('error','本人確認を完了できませんでした。');return;}
  const r=await post('add-reauth',{id:begun.id,credential:JSON.stringify(credential.toJSON())},c.signal);if(g!==gen)return;
  if(!r.ok){reject(ctx,r,'reauth');return;}
  const done=await readJson(r);if(g!==gen)return;
  if(!done||!additionOk(done.addition)||typeof done.mailAccepted!=='boolean')throw Error('shape');
  f.stage='waiting';f.expiresAt=done.addition.expiresAt;f.mailAccepted=done.mailAccepted;f.busy=false;
  f.status=done.mailAccepted?null:{kind:'error',text:'確認メールの送信を受け付けられませんでした。「確認メールを再送」を試してください。'};
  paint(ctx,'flow-resend');
 });
 const resend=ctx=>guarded(ctx,async(f,g,c)=>{
  status('info','再送を依頼しています。');
  const r=await post('add-resend',{id:f.id},c.signal);if(g!==gen)return;
  if(!r.ok){reject(ctx,r,'resend');return;}
  const done=await readJson(r);if(g!==gen)return;
  if(!done||!additionOk(done.addition)||typeof done.mailAccepted!=='boolean')throw Error('shape');
  f.expiresAt=done.addition.expiresAt;f.mailAccepted=done.mailAccepted;
  const e=document.querySelector('#flow-expires');if(e)e.textContent='この手続きの期限：'+ctx.dateText(f.expiresAt)+'。再送しても期限は延びません。';
  status(done.mailAccepted?'info':'error',done.mailAccepted?'確認メールの再送を依頼しました。古いリンクは使えなくなります。期限は延びません。到達はこの画面では確認できません。':'確認メールの再送を受け付けられませんでした。時間をおいて再送してください。');
 });
 // リンクを開いただけでは確認しない。利用者のボタン操作でだけ add-confirm を呼ぶ。
 const confirmMail=ctx=>guarded(ctx,async(f,g,c)=>{
  if(!f.token){invalidate();paint(ctx,'flow-restart');return;}
  status('info','確認しています。');
  const r=await post('add-confirm',{token:f.token},c.signal);if(g!==gen)return;
  if(!r.ok){reject(ctx,r,'confirm');return;}
  const done=await readJson(r);if(g!==gen)return;
  if(!done||!additionOk(done.addition)||done.addition.stage!=='registration')throw Error('shape');
  f.token=null;f.stage='create';f.expiresAt=done.addition.expiresAt;f.registrationUntil=done.addition.registrationUntil;f.busy=false;f.status=null;
  paint(ctx,'passkey-name');
 });
 // 名前→作成→完了。名前を先に検査し、作成後に名前で失敗して端末に未登録の鍵が残ることを避ける。
 const create=ctx=>guarded(ctx,async(f,g,c)=>{
  if(!supported()){status('error',UNSUPPORTED);return;}
  const name=(document.querySelector('#passkey-name')?.value??'').trim().normalize('NFC');f.name=name;
  if(!name||name.length>60||NAME_BAD.test(name)){status('error','パスキー名を1〜60文字で入力してください（制御文字などは使えません）。');document.querySelector('#passkey-name')?.focus();return;}
  status('info','端末で本人確認を行い、パスキーを作成します。');
  const o=await post('add-options',{},c.signal);if(g!==gen)return;
  if(!o.ok){reject(ctx,o,'options');return;}
  const options=await readJson(o);if(g!==gen)return;
  if(!options||typeof options!=='object')throw Error('shape');
  const created=await navigator.credentials.create({publicKey:PublicKeyCredential.parseCreationOptionsFromJSON(options),signal:c.signal});
  if(g!==gen)return;
  if(!created){status('error','パスキーを作成できませんでした。');return;}
  const r=await post('add-complete',{credential:JSON.stringify(created.toJSON()),name},c.signal);if(g!==gen)return;
  if(!r.ok){reject(ctx,r,'complete');return;}
  flow=null;notice={kind:'info',text:'パスキー「'+name+'」を追加しました。'+NOTIFY};
  ctx.reload();
 });
 function cancelFlow(ctx){
  const f=flow;gen++;controller?.abort();controller=null;
  // サーバー側の未完了の手続きを取り消す（最善努力。失敗しても次の開始が取り消すため画面には出さない）。
  if(f?.id)post('add-cancel',{id:f.id}).then(()=>{},()=>{});
  flow=null;notice=null;ctx.repaint(ctx.v);
  document.getElementById('add-passkey')?.focus({preventScroll:true});
 }

 // ---- メールアドレス変更（再認証は確認ダイアログ内、確認待ち・確認・無効は画面内） ----
 const emailLabels=['既存パスキー再認証','新アドレス確認','変更完了'];
 function emailPage(v,{esc,dateText,displayName}){
  const f=emailFlow;let text='',extra='',action='';
  if(f.stage==='waiting'){
   text=EMAIL_SENT+'届いたメールのリンクを開き、表示されるボタンを押して変更を確定してください（リンクを開いただけでは確定しません）。';
   action=`<button id="email-resend" data-flow-action ${f.busy?'disabled':''}>確認メールを再送</button><button id="email-cancel" data-flow-action ${f.busy?'disabled':''}>変更を取り消す</button>`;
   extra=`<p>変更先：${esc(f.target)}</p><p class="tiny muted" id="email-expires">この手続きの期限：${esc(dateText(f.expiresAt))}。再送しても期限は延びません。</p>`;
  }else if(f.stage==='confirm'){
   text='確認リンクから開きました。下のボタンを押すと、メールアドレスの変更を確定します。ボタンを押すまで確定は行いません。';
   action=`<button id="email-confirm" class="primary" data-flow-action ${f.busy?'disabled':''}>メールアドレスの変更を確定する</button><button id="email-back" data-flow-action ${f.busy?'disabled':''}>変更しないで戻る</button>`;
   extra='<p class="tiny muted">確定すると、このアカウントのすべてのログインが失効します。確定後は新しいアドレスでログインし直してください。</p>';
  }else{
   text='このメール変更の手続きは続けられません。';
   action='<button id="email-restart" class="primary">最初からやり直す</button>';
  }
  const s=f.status;
  const note=f.stage==='waiting'?'確認メールの宛先は新しいアドレスです。変更の確定後に、旧アドレスへ通知メールを送る設定です（到達はこの画面では確認できません）。':'メールアドレスの変更は、既存パスキーでの本人確認と新アドレスのメール確認が両方そろうまで確定しません。';
  return `<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / メールアドレス変更</div><section class="panel"><h1>メールアドレス変更</h1><ol class="flow-steps">${emailLabels.map((l,i)=>`<li${i===1?' class="active"':''}>${l}</li>`).join('')}</ol><p>対象：${esc(displayName||'本人')} / ${esc(v.email)}</p><p id="email-flow-message">${esc(text)}</p>${extra}${action}<p id="account-flow-status" class="${s?.kind==='error'?'error':'tiny muted'}" role="${s?.kind==='error'?'alert':'status'}" aria-live="polite" data-state="${esc(s?.kind||'')}" ${s?'':'hidden'}>${esc(s?.text||'')}</p><p class="tiny muted">${note}</p></section></div>`;
 }
 function emailFailure(response,kind,ctx){
  if(response.status===401){ctx.expired();return null;}
  if(response.status===503)return MAIL_OFF_EMAIL;
  if(response.status===429)return kind==='resend'?'再送の回数または間隔の上限です。しばらく待つか、最初からやり直してください。':THROTTLED;
  if(response.status===400||response.status===404){if(emailFlow){emailFlow.stage='invalid';emailFlow.token=null;}return EMAIL_INVALID;}
  return '操作を完了できませんでした。時間をおいてお試しください。';
 }
 function emailReject(ctx,response,kind){
  const text=emailFailure(response,kind,ctx);if(text===null)return;
  status('error',text);
  if(emailFlow?.stage==='invalid')paint(ctx,'email-restart');
 }
 const emailResend=ctx=>guarded(ctx,async(f,g,c)=>{
  status('info','再送を依頼しています。');
  const r=await post('resend',{id:f.id},c.signal,'email');if(g!==gen)return;
  if(!r.ok){emailReject(ctx,r,'resend');return;}
  const done=await readJson(r);if(g!==gen)return;
  // mailAccepted は検証するだけで、表示は分けない（使用中のアドレスかどうかを表示から推測させない）。
  if(!done||!changeOk(done.change)||typeof done.mailAccepted!=='boolean')throw Error('shape');
  f.expiresAt=done.change.expiresAt;
  const e=document.querySelector('#email-expires');if(e)e.textContent='この手続きの期限：'+ctx.dateText(f.expiresAt)+'。再送しても期限は延びません。';
  status('info','確認メールの再送を依頼しました。古いリンクは使えなくなります。期限は延びません。到達はこの画面では確認できません。');
 },'email');
 // リンクを開いただけでは確定しない。利用者のボタン操作でだけ confirm を呼ぶ。
 const emailConfirm=ctx=>guarded(ctx,async(f,g,c)=>{
  if(!f.token){f.stage='invalid';paint(ctx,'email-restart');return;}
  status('info','変更を確定しています。');
  const r=await post('confirm',{token:f.token},c.signal,'email');if(g!==gen)return;
  if(!r.ok){emailReject(ctx,r,'confirm');return;}
  // 確定でこのアカウントの全セッションが失効した。画面の状態を捨ててログイン画面へ（新しいアドレスでログインし直す）。
  f.token=null;reset();ctx.ended(EMAIL_DONE);
 },'email');
 function emailBack(ctx){
  const f=emailFlow;gen++;controller?.abort();controller=null;
  if(f?.stage==='waiting'&&f.id)return emailCancel(ctx,f);
  emailFlow=null;notice=null;ctx.repaint(ctx.v);document.getElementById('new-email')?.focus({preventScroll:true});
 }
 // 取消：サーバーが取り消したと確認できたときだけ「取り消しました」と表示する（失敗時は期限まで確認リンクが有効なことを伝える）。
 async function emailCancel(ctx,f){
  const g=++gen,c=new AbortController();controller=c;busy(true);status('info','取り消しています。');
  try{
   const r=await post('cancel',{id:f.id},c.signal,'email');if(g!==gen)return;
   if(r.status===401){ctx.expired();return;}
   if(r.ok||r.status===404){emailFlow=null;notice={kind:'info',text:r.ok?'メールアドレスの変更を取り消しました。':'この手続きはすでに終了しています。'};ctx.repaint(ctx.v);document.getElementById('new-email')?.focus({preventScroll:true});return;}
   status('error','取り消しできませんでした。期限まで確認リンクは有効です。時間をおいてもう一度お試しください。');
  }catch(e){if(g===gen)status('error',cancelled(e)?CANCELLED:FAIL+'取り消しできていない可能性があります。');}
  finally{if(g===gen){controller=null;if(emailFlow===f)busy(false);}}
 }

 // ---- 一覧・メール変更入口 ----
 function content(v,{esc,dateText,displayName},routeHash){
  if(actor!==v.actorId||routeKey!==routeHash){reset();actor=v.actorId;routeKey=routeHash;}
  if(flow)return additionPage(v,{esc,dateText,displayName});
  if(emailFlow&&routeHash==='#/account/email')return emailPage(v,{esc,dateText,displayName});
  const mine=routeHash==='#/account',hub=routeHash==='#/account/manage'||mine,email=routeHash==='#/account/email',title=email?'メールアドレス変更':hub?'アカウント管理':'パスキー管理';
  const scope=email?'<div id="account-scope" class="notice preview-notice">本人の保存済みアカウント情報を参照しています。メールアドレスの変更は、既存パスキーでの本人確認と新アドレスのメール確認を経て確定します（メールを送信できる配置でだけ使えます）。復旧は管理者または運用者が始めた場合に、保存済みメールのリンクから本人が完了します。管理者が復旧を始める操作は、全体管理者のサービス管理から行います。</div>':'<div id="account-scope" class="notice preview-notice">本人の保存済みアカウント情報を参照しています。パスキーの追加・削除・メールアドレスの変更は、既存パスキーでの本人確認を経て保存します（追加・メール変更はメール確認も必要で、メールを送信できる配置でだけ使えます）。復旧は管理者または運用者が始めた場合に、保存済みメールのリンクから本人が完了します。管理者が復旧を始める操作は全体管理者のサービス管理から行い、ここでは何も変更しません。</div>';
  const mail=hub?`<section class="account-email-summary"><h2>メールアドレス</h2><p id="account-email">${esc(v.email)}</p><a id="manage-email" href="#/account/email">メールアドレスを変更</a><h2>パスキー</h2></section>`:'';
  const note=notice?`<p id="account-notice" class="tiny muted" role="status" aria-live="polite">${esc(notice.text)}</p>`:'';
  const keys=`${note}<p>複数の端末を登録しておくと、端末紛失時に別のパスキーを使えます。</p><div class="table-wrap"><table><thead><tr><th>パスキー名</th><th>登録日時</th><th>操作</th></tr></thead><tbody>${v.passkeys.map((k,index)=>`<tr><td>${esc(k.name||'名前未設定')}</td><td>${k.createdAt===null?'記録なし':esc(dateText(k.createdAt))}</td><td><button id="account-delete-${index}" data-key-delete="${index}" ${v.passkeys.length<=1?'disabled':''} aria-describedby="account-scope">削除</button></td></tr>`).join('')}</tbody></table></div>${v.passkeys.length?'':'<p class="muted">登録済みパスキーはありません。</p>'}<p class="tiny muted">最後の有効なパスキーは削除できません。追加・削除では既存パスキーでの本人確認が求められ、完了すると${NOTIFY}</p><button id="add-passkey" class="primary" aria-describedby="account-scope">パスキーを追加</button>${hub?'':'<p><a href="#/account/email">メールアドレス変更の画面</a></p>'}<details><summary>運用者の緊急復旧</summary><p>最後のサービス管理者も全パスキーを紛失した場合は、ホスト管理権限を持つ運用者の限定手順を利用します。公開画面からの認証迂回は提供しません。</p></details>`;
  const change=note+'<p>既存パスキーの再認証→新アドレス確認→変更完了。旧アドレスにも通知します。復旧とは別の操作です。変更を確定すると、このアカウントのすべてのログインが失効するため、新しいアドレスでログインし直してください。</p><label data-field-extra="" data-explicit-required="false"><span class="compact-caption">新しいメールアドレス<span class="field-status">任意</span></span><input id="new-email" type="email" maxlength="254" autocomplete="off" placeholder="新しいメールアドレス"></label><button id="email-preview" aria-describedby="account-scope">メール変更を始める</button><p class="tiny muted">入力はこのページのメモリ内だけです。画面移動・再読み込み・ログアウトでは破棄します。</p>';
  // 統合画面（#/account）：見出し・パンくずは持たず、メールアドレスとパスキーの区画だけを返す（運用者の緊急復旧は置かない。Q55=B）。
  if(mine)return `<section class="panel account-management-hub" id="my-account-security"><h2>メールアドレスとパスキー</h2>${scope}${mail.replace(/<h2>/g,'<h3>').replace(/<\/h2>/g,'</h3>')}${keys.replace(/<details>.*<\/details>/,'')}</section>`;
  return `<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / ${title}</div><section class="panel${hub?' account-management-hub':''}">${scope}<h1>${title}</h1>${mail}${email?change:keys}</section></div>`;
 }
 function bind(v,ctx){
  hooks=ctx;const c={...ctx,v};
  const input=document.querySelector('#new-email');
  if(input){input.value=emailDraft;input.oninput=()=>{emailDraft=input.value;input.setCustomValidity('');};document.querySelector('#email-preview').onclick=()=>{const value=input.value.trim();if(!value){input.setCustomValidity('新しいメールアドレスを入力してください。');input.reportValidity();return;}if(!input.reportValidity())return;if(value.toLowerCase()===String(v.email).toLowerCase()){input.setCustomValidity('現在のメールアドレスと同じです。別のアドレスを入力してください。');input.reportValidity();return;}ctx.open('email',{email:value});};}
  document.querySelector('#add-passkey')?.addEventListener('click',()=>ctx.open('add',{}));
  document.querySelectorAll('[data-key-delete]').forEach(b=>b.onclick=()=>ctx.open('delete',{index:Number(b.dataset.keyDelete),fingerprint:JSON.stringify(v.passkeys)}));
  document.querySelector('#cancel-account-flow')?.addEventListener('click',()=>cancelFlow(c));
  if(emailFlow){
   const q=id=>document.getElementById(id);
   if(q('email-resend'))q('email-resend').onclick=()=>emailResend(c);
   if(q('email-cancel'))q('email-cancel').onclick=()=>emailBack(c);
   if(q('email-confirm'))q('email-confirm').onclick=()=>emailConfirm(c);
   if(q('email-back'))q('email-back').onclick=()=>emailBack(c);
   if(q('email-restart'))q('email-restart').onclick=()=>{emailFlow=null;ctx.repaint(v);document.getElementById('new-email')?.focus({preventScroll:true});};
   if(emailFlow.focus){document.getElementById(emailFlow.focus)?.focus({preventScroll:true});emailFlow.focus=null;}
  }
  if(!flow)return;
  const name=document.querySelector('#passkey-name');if(name)name.oninput=()=>{flow.name=name.value;};
  const next=document.querySelector('#flow-next');if(next)next.onclick=()=>flow.stage==='create'?create(c):begin(c);
  const re=document.querySelector('#flow-resend');if(re)re.onclick=()=>resend(c);
  const cf=document.querySelector('#flow-confirm');if(cf)cf.onclick=()=>confirmMail(c);
  const rs=document.querySelector('#flow-restart');if(rs)rs.onclick=()=>{flow=newFlow('start');paint(c,'flow-next');};
 }
 function startAddition(){flow=newFlow('start');notice=null;}

 // ---- 削除（確認ダイアログ→delete-begin→本人の任意の鍵でassertion→delete-complete） ----
 function confirmation(kind,v,value,esc){
  if(kind==='delete'){
   if(v.passkeys.length<=1||JSON.stringify(v.passkeys)!==value.fingerprint||!Number.isInteger(value.index)||!v.passkeys[value.index])throw Error('changed');
   const key=v.passkeys[value.index];pendingDelete={ref:key.ref,name:key.name,busy:false,controller:null,done:false};
   const warn=supported()?'':'<p class="error" role="alert">'+UNSUPPORTED+'</p>';
   return {title:'パスキーを削除',body:'<p>直近のパスキー再認証を経て、この認証情報を削除します。</p><p>対象：'+esc(key.name||'名前未設定')+'</p><p class="tiny muted">本人確認は、登録済みのどのパスキーでも行えます（紛失した鍵も削除できます）。最後の有効なパスキーは削除できません。削除が完了すると、'+NOTIFY+'</p>'+warn+'<p id="account-dialog-status" class="tiny muted" role="status" aria-live="polite" hidden></p>',submit:'本人確認して削除',origin:'account-delete-'+value.index,enabled:supported()};
  }
  if(kind!=='email'||typeof value.email!=='string'||!value.email||value.email.length>254)throw Error('input');
  pendingEmail={email:value.email,busy:false,controller:null,done:false};
  const warn=supported()?'':'<p class="error" role="alert">'+UNSUPPORTED+'</p>';
  return {title:'メール変更の再認証',body:'<p>次に'+esc(value.email)+'のメール確認へ進みます。</p><p>既存パスキーで本人確認をすると、このアドレスへ確認メールの送信を依頼します。確認後に変更を確定し、旧アドレスへ通知します。確定するとすべてのログインが失効します。</p><p class="tiny muted">本人確認が完了するまで、確認メールは送りません。メールの到達はこの画面では確認できません。</p>'+warn+'<p id="account-dialog-status" class="tiny muted" role="status" aria-live="polite" hidden></p>',submit:'パスキーで本人確認',origin:'email-preview',enabled:supported()};
 }
 function dialogStatus(kind,text){const p=document.querySelector('#account-dialog-status');if(!p)return;p.className=kind==='error'?'error':'tiny muted';p.setAttribute('role',kind==='error'?'alert':'status');p.textContent=text;p.hidden=!text;}
 async function submitEmail(ctx){
  const d=pendingEmail,button=document.querySelector('#modal-submit');
  if(!d||d.busy||d.done||!button||button.disabled)return;
  if(!supported()){dialogStatus('error',UNSUPPORTED);return;}
  const g=++deleteGen,c=new AbortController();d.controller=c;d.busy=true;button.disabled=true;dialogStatus('info','端末で本人確認を行ってください。');
  const live=()=>g===deleteGen&&pendingEmail===d;
  try{
   const b=await post('begin',{email:d.email},c.signal,'email');if(!live())return;
   if(!b.ok){
    if(b.status===401){ctx.expired();return;}
    dialogStatus('error',b.status===503?MAIL_OFF_EMAIL:b.status===429?THROTTLED:b.status===400?BAD_ADDRESS:'本人確認を開始できませんでした。時間をおいてお試しください。');button.disabled=false;return;
   }
   const begun=await readJson(b);if(!live())return;
   if(!begun||typeof begun.id!=='string'||!begun.id||begun.id.length>64||!begun.options||typeof begun.options!=='object')throw Error('shape');
   let credential;
   try{credential=await navigator.credentials.get({publicKey:PublicKeyCredential.parseRequestOptionsFromJSON(begun.options),signal:c.signal});}
   catch(e){if(!live())return;dialogStatus('error',errorText(e));button.disabled=false;return;}
   if(!live())return;
   if(!credential){dialogStatus('error','本人確認を完了できませんでした。');button.disabled=false;return;}
   const r=await post('reauth',{id:begun.id,credential:JSON.stringify(credential.toJSON())},c.signal,'email');if(!live())return;
   if(!r.ok){
    if(r.status===401){ctx.expired();return;}
    if(r.status===429){dialogStatus('error',THROTTLED);button.disabled=false;return;}
    if(r.status===503){dialogStatus('error',MAIL_OFF_EMAIL);button.disabled=false;return;}
    dialogStatus('error','本人確認を完了できませんでした。閉じて、もう一度「メール変更を始める」から始めてください。');d.done=true;return;
   }
   const done=await readJson(r);if(!live())return;
   // mailAccepted は検証するだけで、表示は分けない（使用中のアドレスかどうかを表示から推測させない）。
   if(!done||!changeOk(done.change)||done.change.stage!=='email'||typeof done.mailAccepted!=='boolean')throw Error('shape');
   const f=newEmailFlow('waiting');f.id=done.change.id;f.expiresAt=done.change.expiresAt;f.target=d.email;f.focus='email-resend';
   f.status={kind:'info',text:EMAIL_SENT};
   emailFlow=f;d.done=true;stale=true;ctx.close();
  }catch(e){if(live()){dialogStatus('error',errorText(e));button.disabled=false;}}
  finally{if(live())d.busy=false;}
 }
 async function submit(ctx){
  if(pendingEmail)return submitEmail(ctx);
  const d=pendingDelete,button=document.querySelector('#modal-submit');
  if(!d||d.busy||d.done||!button||button.disabled)return;
  if(!supported()){dialogStatus('error',UNSUPPORTED);return;}
  const g=++deleteGen,c=new AbortController();d.controller=c;d.busy=true;button.disabled=true;dialogStatus('info','端末で本人確認を行ってください。');
  const live=()=>g===deleteGen&&pendingDelete===d;
  try{
   const b=await post('delete-begin',{ref:d.ref},c.signal);if(!live())return;
   if(!b.ok){
    if(b.status===401){ctx.expired();return;}
    if(b.status===404||b.status===409){stale=true;d.done=true;dialogStatus('error','削除する対象が見つかりません。すでに削除された、または一覧が古い可能性があります。閉じて最新の一覧を確認してください。');return;}
    dialogStatus('error',b.status===429?THROTTLED:'本人確認を開始できませんでした。時間をおいてお試しください。');button.disabled=false;return;
   }
   const begun=await readJson(b);if(!live())return;
   if(!begun||typeof begun.proofId!=='string'||!begun.options||typeof begun.options!=='object')throw Error('shape');
   let credential;
   try{credential=await navigator.credentials.get({publicKey:PublicKeyCredential.parseRequestOptionsFromJSON(begun.options),signal:c.signal});}
   catch(e){if(!live())return;dialogStatus('error',errorText(e));button.disabled=false;return;}
   if(!live())return;
   if(!credential){dialogStatus('error','本人確認を完了できませんでした。');button.disabled=false;return;}
   const r=await post('delete-complete',{proofId:begun.proofId,credential:JSON.stringify(credential.toJSON())},c.signal);if(!live())return;
   if(r.ok){d.done=true;stale=true;notice={kind:'info',text:'パスキー「'+(d.name||'名前未設定')+'」を削除しました。'+NOTIFY};ctx.close();return;}
   if(r.status===401){ctx.expired();return;}
   if(r.status===409){stale=true;d.done=true;dialogStatus('error','最後のパスキーは削除できません。または、対象はすでに変更されています。閉じて最新の一覧を確認してください。');return;}
   if(r.status===429){dialogStatus('error',THROTTLED);button.disabled=false;return;}
   dialogStatus('error','本人確認を完了できませんでした。閉じて、もう一度「削除」から始めてください。');stale=true;d.done=true;
  }catch(e){if(live()){dialogStatus('error',errorText(e));button.disabled=false;}}
  finally{if(live())d.busy=false;}
 }
 function closeEditor(){
  const d=document.querySelector('#dialog');if(d.dataset.accountEditor!=='true')return;
  deleteGen++;pendingDelete?.controller?.abort();pendingDelete=null;pendingEmail?.controller?.abort();pendingEmail=null;
  document.querySelector('#modal-submit').disabled=false;document.querySelector('#cancel').onclick=null;document.getElementById(d.dataset.accountOrigin||'')?.focus();delete d.dataset.accountEditor;delete d.dataset.accountOrigin;
 }
 document.querySelector('#dialog').addEventListener('close',()=>{if(stale){stale=false;hooks?.reload();}});
 document.querySelector('#dialog').addEventListener('keydown',e=>{const d=e.currentTarget;if(e.key!=='Tab'||!d.open||d.dataset.accountEditor!=='true')return;const c=[...d.querySelectorAll('button,input,select,textarea,a[href],[tabindex]')].filter(x=>!x.disabled&&x.tabIndex>=0&&x.getClientRects().length),i=c.indexOf(document.activeElement);if(c.length&&(i<0||!e.shiftKey&&i===c.length-1||e.shiftKey&&i===0)){e.preventDefault();c[e.shiftKey?c.length-1:0].focus();}});
 const flowing=()=>flow!==null,noticed=()=>notice!==null;
 window.SemAccountView={valid,combine,route,accept,active,flowing,noticed,content,bind,reset,startAddition,confirmation,submit,closeEditor};
})();
// アカウントの削除（本人の申請・取消と、全体管理者の承認・却下）。マイアカウントの区画 `#my-deletion-slot` と、ユーザー一覧の区画 `#admin-deletion-slot` へ描く。
// 本人：GET /api/ui/account/deletion ・ POST .../request（理由3〜500字＋確認チェック）・POST .../cancel。管理者：GET /api/ui/administration/account-deletions ・ POST .../{id}/decision。
// 入力値・理由はtextContent・value経由でだけ表示する。承認は取り消せないため、確認チェックを必須にする。メール・復旧キーは画面に出さない（復旧キーは本人宛のメールだけ）。
(()=>{
 const ERASED='メールアドレス・パスキー・プロフィール・通知の設定・イベントへの回答・コメント・端末の登録など';
 const KEPT='表示名と、参加登録・受付・操作の記録などの履歴（イベントの運営で表示名とともに参照するため）';
 async function csrf(){const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});if(!c.ok)return null;const t=(await c.json()).token;return typeof t==='string'?t:null;}
 async function post(path,body){
  try{
   const token=await csrf();if(!token)return {status:0};
   const r=await fetch(path,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(body)});
   let json=null;try{const t=await r.text();if(t.length<=16384)json=JSON.parse(t);}catch{json=null;}
   return {status:r.status,json};
  }catch{return {status:0};}
 }
 async function get(path){try{const r=await fetch(path,{cache:'no-store',credentials:'same-origin'});if(r.status!==200)return {status:r.status};const t=await r.text();return t.length>262144?{status:0}:{status:200,json:JSON.parse(t)};}catch{return {status:0};}}
 const el=(tag,props={},...kids)=>{const e=document.createElement(tag);for(const [k,v] of Object.entries(props)){if(k==='text')e.textContent=v;else if(k==='class')e.className=v;else if(v!==undefined)e.setAttribute(k,v);}for(const k of kids)if(k)e.append(k);return e;};
 const message=(r,fallback)=>typeof r?.json?.error==='string'?r.json.error:r?.status===0?'通信できませんでした。結果を確認できていません。開き直して状態を確認してください。':fallback;
 const text=(slot,id,msg,role)=>{let p=slot.querySelector('#'+id);if(!p){p=el('p',{id,role:role||'status'});slot.append(p);}p.textContent=msg;p.hidden=!msg;};

 // ---- 本人 ----
 async function load(slot,{dateText,unauthorized}={}){
  slot.replaceChildren(el('p',{role:'status',text:'アカウント削除の状態を確認しています。'}));
  const r=await get('/api/ui/account/deletion');
  if(r.status===401){unauthorized?.();return;}
  const v=r.json;
  if(r.status!==200||!v||typeof v.state!=='string'){slot.replaceChildren(el('p',{role:'alert',text:'アカウント削除の状態を表示できません。'}),el('button',{type:'button',id:'retry-deletion',text:'再読み込み'}));slot.querySelector('#retry-deletion').onclick=()=>load(slot,{dateText,unauthorized});return;}
  const intro=el('div',{},
   el('p',{text:'削除を申請すると、全体管理者が理由を確認して承認します。承認されると、登録のメールアドレスへ復旧キーが届き、個人情報が削除されます。'}),
   el('p',{class:'tiny muted',text:'削除される情報：'+ERASED+'。'}),
   el('p',{class:'tiny muted',text:'残る情報：'+KEPT+'。'}),
   el('p',{class:'tiny muted',text:'あとで同じ人として使い直すときは、新しいアカウントを作り、登録から1週間以内でイベントへの参加登録をする前に、復旧キーで履歴の引き継ぎを申請できます。'}));
  if(v.state==='pending'){
   slot.replaceChildren(intro,el('p',{id:'deletion-pending',role:'status',text:'削除を申請中です（'+(dateText?dateText(v.requestedAt):v.requestedAt)+'）。全体管理者の判断をお待ちください。'}),
    el('button',{type:'button',id:'deletion-cancel',text:'申請を取り消す'}),el('p',{id:'deletion-message',role:'alert',hidden:''}));
   slot.querySelector('#deletion-cancel').onclick=async ev=>{ev.target.disabled=true;const c=await post('/api/ui/account/deletion/cancel',{});if(c.status===401){unauthorized?.();return;}if(c.status===200){load(slot,{dateText,unauthorized});return;}ev.target.disabled=false;text(slot,'deletion-message',message(c,'取り消せませんでした。'),'alert');};
   return;
  }
  if(!v.canRequest){slot.replaceChildren(intro,el('p',{id:'deletion-blocked',role:'status',text:typeof v.blocked==='string'?v.blocked:'このアカウントは削除を申請できません。'}));return;}
  const open=el('button',{type:'button',id:'deletion-open',text:'アカウントの削除を申請する'});
  slot.replaceChildren(intro,open);
  open.onclick=()=>{
   const ta=el('textarea',{id:'deletion-reason',rows:'4',maxlength:'500',required:'','aria-describedby':'deletion-count'});
   const count=el('p',{id:'deletion-count',class:'tiny muted'});
   const ok=el('input',{type:'checkbox',id:'deletion-confirm'});
   const submit=el('button',{type:'submit',id:'deletion-submit',class:'primary',text:'削除を申請する',disabled:''});
   const back=el('button',{type:'button',id:'deletion-back',text:'やめる'});
   const form=el('form',{id:'deletion-form'},el('label',{for:'deletion-reason',text:'削除したい理由（3〜500字。全体管理者が確認します）'}),ta,count,
    el('label',{class:'inline'},ok,el('span',{text:' 上記の内容を理解しました（承認されると元に戻せません。履歴の引き継ぎには復旧キーが必要です）'})),el('p',{id:'deletion-message',role:'alert',hidden:''}),submit,back);
   const sync=()=>{const n=[...ta.value.trim()].length;count.textContent=n+' / 500字';submit.disabled=!(ok.checked&&n>=3&&n<=500);};
   ta.oninput=sync;ok.onchange=sync;sync();
   back.onclick=()=>load(slot,{dateText,unauthorized});
   form.onsubmit=async ev=>{ev.preventDefault();if(submit.disabled)return;submit.disabled=true;const c=await post('/api/ui/account/deletion/request',{reason:ta.value.trim()});if(c.status===401){unauthorized?.();return;}if(c.status===200){load(slot,{dateText,unauthorized});return;}text(slot,'deletion-message',message(c,'申請できませんでした。'),'alert');sync();};
   slot.replaceChildren(intro,form);ta.focus();
  };
 }

 // マイアカウントを開くたびにAPIを呼ばないよう、区画を開いたとき（details）に初めて状態を読む。
 function mount(slot,opts={}){
  const body=el('div',{id:'deletion-body'});
  const d=el('details',{id:'deletion-details'},el('summary',{text:'アカウントの削除について'}),body);
  slot.replaceChildren(d);
  let loaded=false;
  d.addEventListener('toggle',()=>{if(d.open&&!loaded){loaded=true;load(body,opts);}});
  window.SemAccountRecovery?.mount(slot,opts);
 }

 // ---- 全体管理者 ----
 async function mountAdmin(slot,{dateText,unauthorized}={}){
  slot.replaceChildren(el('p',{role:'status',text:'アカウント削除の申請を確認しています。'}));
  const r=await get('/api/ui/administration/account-deletions');
  if(r.status===401){unauthorized?.();return;}
  if(r.status===403){slot.replaceChildren();return;}
  const list=r.json?.requests;
  if(r.status!==200||!Array.isArray(list)){slot.replaceChildren(el('p',{role:'alert',text:'アカウント削除の申請を表示できません。'}),el('button',{type:'button',id:'retry-admin-deletion',text:'再読み込み'}));slot.querySelector('#retry-admin-deletion').onclick=()=>mountAdmin(slot,{dateText,unauthorized});return;}
  const head=el('h2',{text:'アカウント削除の申請'});
  if(list.length===0){slot.replaceChildren(head,el('p',{id:'admin-deletion-empty',class:'tiny muted',text:'確認待ちの申請はありません。'}));return;}
  const items=list.map(q=>{
   const reason=el('p',{class:'deletion-reason',text:q.reason});reason.style.whiteSpace='pre-wrap';reason.style.overflowWrap='anywhere';
   const ok=el('input',{type:'checkbox','aria-label':q.displayName+' さんの削除を承認する内容を理解した'});
   const approve=el('button',{type:'button',class:'primary','data-decision':'approve',text:'承認して削除する',disabled:''});
   const reject=el('button',{type:'button','data-decision':'reject',text:'却下する'});
   const msg=el('p',{role:'alert',class:'deletion-message',hidden:''});
   ok.onchange=()=>{approve.disabled=!ok.checked;};
   const decide=async(decision,btn)=>{approve.disabled=true;reject.disabled=true;const c=await post('/api/ui/administration/account-deletions/'+encodeURIComponent(q.id)+'/decision',{decision});if(c.status===401){unauthorized?.();return;}if(c.status===200){mountAdmin(slot,{dateText,unauthorized});return;}msg.textContent=message(c,'処理できませんでした。');msg.hidden=false;reject.disabled=false;approve.disabled=!ok.checked;};
   approve.onclick=()=>decide('approve',approve);reject.onclick=()=>decide('reject',reject);
   return el('li',{class:'deletion-request','data-id':q.id},el('p',{},el('strong',{text:q.displayName}),document.createTextNode('　申請日時：'+(dateText?dateText(q.requestedAt):q.requestedAt))),reason,
    el('label',{class:'inline'},ok,el('span',{text:' 承認すると、本人のメールアドレス・パスキー・プロフィールなどを削除し、復旧キーを本人のメールへ送ります（取り消せません）'})),approve,reject,msg);
  });
  const ul=el('ul',{id:'admin-deletion-list'},...items);ul.style.listStyle='none';ul.style.padding='0';
  slot.replaceChildren(head,el('p',{class:'tiny muted',text:'復旧キーのメールを送れないときは承認できません（何も変更されません）。'}),ul);
 }
 window.SemAccountDeletion={mount,mountAdmin};
})();

// アカウントの復旧（削除済みアカウントの履歴を新しいアカウントへ引き継ぐ申請と、全体管理者の承認・却下）。
// 本人：GET /api/ui/account/recovery ・ POST .../request（復旧キー＋説明3〜500字）・POST .../cancel。管理者：GET /api/ui/administration/account-recoveries ・ POST .../{id}/decision。
// 区画は <details> で、開いたときに初めてAPIを読む（マイアカウント・ユーザー一覧を開くたびの呼び出しを増やさない）。キー・説明はtextContent・value経由でだけ扱い、画面・ログへ残さない。
(()=>{
 async function csrf(){const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});if(!c.ok)return null;const t=(await c.json()).token;return typeof t==='string'?t:null;}
 async function post(path,body){
  try{
   const token=await csrf();if(!token)return {status:0};
   const r=await fetch(path,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(body)});
   let json=null;try{const t=await r.text();if(t.length<=16384)json=JSON.parse(t);}catch{json=null;}
   return {status:r.status,json};
  }catch{return {status:0};}
 }
 async function get(path){try{const r=await fetch(path,{cache:'no-store',credentials:'same-origin'});if(r.status!==200)return {status:r.status};const t=await r.text();return t.length>262144?{status:0}:{status:200,json:JSON.parse(t)};}catch{return {status:0};}}
 const el=(tag,props={},...kids)=>{const e=document.createElement(tag);for(const [k,v] of Object.entries(props)){if(k==='text')e.textContent=v;else if(k==='class')e.className=v;else if(v!==undefined)e.setAttribute(k,v);}for(const k of kids)if(k)e.append(k);return e;};
 const message=(r,fallback)=>typeof r?.json?.error==='string'?r.json.error:r?.status===0?'通信できませんでした。結果を確認できていません。開き直して状態を確認してください。':fallback;
 const text=(slot,id,msg)=>{let p=slot.querySelector('#'+id);if(!p){p=el('p',{id,role:'alert'});slot.append(p);}p.textContent=msg;p.hidden=!msg;};

 async function load(slot,{dateText,unauthorized}={}){
  slot.replaceChildren(el('p',{role:'status',text:'アカウント復旧の状態を確認しています。'}));
  const r=await get('/api/ui/account/recovery');
  if(r.status===401){unauthorized?.();return;}
  const v=r.json;
  if(r.status!==200||!v||typeof v.state!=='string'){slot.replaceChildren(el('p',{role:'alert',text:'アカウント復旧の状態を表示できません。'}),el('button',{type:'button',id:'retry-recovery',text:'再読み込み'}));slot.querySelector('#retry-recovery').onclick=()=>load(slot,{dateText,unauthorized});return;}
  const intro=el('div',{},
   el('p',{text:'以前のアカウントを削除した人が、新しいアカウントへ履歴（参加登録・受付・操作の記録など）を引き継ぐ申請です。メールアドレス・パスキー・プロフィール・各種設定は戻りません。'}),
   el('p',{class:'tiny muted',text:'申請できるのは、このアカウントの登録から1週間以内で、イベントへの参加登録などをする前だけです。削除が承認されたときに届いた復旧キーが必要で、全体管理者が説明を確認して承認します。'}));
  if(v.state==='pending'){
   slot.replaceChildren(intro,el('p',{id:'recovery-pending',role:'status',text:'復旧を申請中です（'+(dateText?dateText(v.requestedAt):v.requestedAt)+'）。全体管理者の判断をお待ちください。'}),
    el('button',{type:'button',id:'recovery-cancel',text:'申請を取り消す'}),el('p',{id:'recovery-message',role:'alert',hidden:''}));
   slot.querySelector('#recovery-cancel').onclick=async ev=>{ev.target.disabled=true;const c=await post('/api/ui/account/recovery/cancel',{});if(c.status===401){unauthorized?.();return;}if(c.status===200){load(slot,{dateText,unauthorized});return;}ev.target.disabled=false;text(slot,'recovery-message',message(c,'取り消せませんでした。'));};
   return;
  }
  if(!v.canRequest){slot.replaceChildren(intro,el('p',{id:'recovery-blocked',role:'status',text:typeof v.blocked==='string'?v.blocked:'このアカウントは復旧を申請できません。'}));return;}
  const open=el('button',{type:'button',id:'recovery-open',text:'復旧を申請する'});
  slot.replaceChildren(intro,el('p',{class:'tiny muted',text:'申請の期限：'+(dateText&&v.deadline?dateText(v.deadline):(v.deadline||'')) }),open);
  open.onclick=()=>{
   const key=el('input',{type:'text',id:'recovery-key',autocomplete:'off',spellcheck:'false',maxlength:'64',required:'',placeholder:'SEM-XXXXX-XXXXX-XXXXX-XXXXX'});
   const ta=el('textarea',{id:'recovery-explanation',rows:'4',maxlength:'500',required:'','aria-describedby':'recovery-count'});
   const count=el('p',{id:'recovery-count',class:'tiny muted'});
   const submit=el('button',{type:'submit',id:'recovery-submit',class:'primary',text:'復旧を申請する',disabled:''});
   const back=el('button',{type:'button',id:'recovery-back',text:'やめる'});
   const form=el('form',{id:'recovery-form'},el('label',{for:'recovery-key',text:'復旧キー（削除の承認メールに書かれていたもの）'}),key,
    el('label',{for:'recovery-explanation',text:'説明（3〜500字。以前のアカウントとの関係など、全体管理者が確認できること）'}),ta,count,el('p',{id:'recovery-message',role:'alert',hidden:''}),submit,back);
   const sync=()=>{const n=[...ta.value.trim()].length;count.textContent=n+' / 500字';submit.disabled=!(key.value.trim().length>=10&&n>=3&&n<=500);};
   ta.oninput=sync;key.oninput=sync;sync();
   back.onclick=()=>load(slot,{dateText,unauthorized});
   form.onsubmit=async ev=>{ev.preventDefault();if(submit.disabled)return;submit.disabled=true;const c=await post('/api/ui/account/recovery/request',{key:key.value.trim(),explanation:ta.value.trim()});if(c.status===401){unauthorized?.();return;}if(c.status===200){load(slot,{dateText,unauthorized});return;}text(slot,'recovery-message',message(c,'申請できませんでした。'));sync();};
   slot.replaceChildren(intro,form);key.focus();
  };
 }

 function mount(slot,opts={}){
  const body=el('div',{id:'recovery-body'});
  const d=el('details',{id:'recovery-details'},el('summary',{text:'削除済みアカウントの履歴を引き継ぐ（復旧）'}),body);
  slot.append(d);
  let loaded=false;
  d.addEventListener('toggle',()=>{if(d.open&&!loaded){loaded=true;load(body,opts);}});
 }

 async function loadAdmin(slot,{dateText,unauthorized}={}){
  slot.replaceChildren(el('p',{role:'status',text:'アカウント復旧の申請を確認しています。'}));
  const r=await get('/api/ui/administration/account-recoveries');
  if(r.status===401){unauthorized?.();return;}
  if(r.status===403){slot.replaceChildren();return;}
  const list=r.json?.requests;
  if(r.status!==200||!Array.isArray(list)){slot.replaceChildren(el('p',{role:'alert',text:'アカウント復旧の申請を表示できません。'}),el('button',{type:'button',id:'retry-admin-recovery',text:'再読み込み'}));slot.querySelector('#retry-admin-recovery').onclick=()=>loadAdmin(slot,{dateText,unauthorized});return;}
  if(list.length===0){slot.replaceChildren(el('p',{id:'admin-recovery-empty',class:'tiny muted',text:'確認待ちの復旧申請はありません。'}));return;}
  const items=list.map(q=>{
   const note=el('p',{class:'recovery-explanation',text:q.explanation});note.style.whiteSpace='pre-wrap';note.style.overflowWrap='anywhere';
   const ok=el('input',{type:'checkbox','aria-label':q.displayName+' さんの復旧を承認する内容を理解した'});
   const approve=el('button',{type:'button',class:'primary','data-decision':'approve',text:'承認して引き継ぐ',disabled:''});
   const reject=el('button',{type:'button','data-decision':'reject',text:'却下する'});
   const msg=el('p',{role:'alert',class:'recovery-message',hidden:''});
   ok.onchange=()=>{approve.disabled=!ok.checked||q.eligible===false;};
   const decide=async decision=>{approve.disabled=true;reject.disabled=true;const c=await post('/api/ui/administration/account-recoveries/'+encodeURIComponent(q.id)+'/decision',{decision});if(c.status===401){unauthorized?.();return;}if(c.status===200){loadAdmin(slot,{dateText,unauthorized});return;}msg.textContent=message(c,'判断できませんでした。');msg.hidden=false;reject.disabled=false;ok.onchange();};
   approve.onclick=()=>decide('approve');reject.onclick=()=>decide('reject');
   return el('li',{class:'recovery-request','data-id':q.id},
    el('p',{},el('strong',{text:q.displayName}),document.createTextNode(' さんが、削除済みアカウント「'+q.deletedDisplayName+'」（'+(dateText?dateText(q.deletedAt):q.deletedAt)+' に削除）の履歴の引き継ぎを申請'+'　申請日時：'+(dateText?dateText(q.requestedAt):q.requestedAt))),
    el('p',{class:'tiny muted',text:q.eligible===false?'条件を満たしていません（登録から1週間を過ぎた、または参加登録などがあります）。承認できません。':'条件を満たしています（登録から1週間以内・参加登録前）。'}),note,
    el('label',{class:'inline'},ok,el('span',{text:' 承認すると、削除済みアカウントの履歴を、このアカウントへ引き継ぎます（取り消せません。メール・パスキー・プロフィールは戻りません）'})),approve,reject,msg);
  });
  const ul=el('ul',{id:'admin-recovery-list'},...items);ul.style.listStyle='none';ul.style.padding='0';
  slot.replaceChildren(ul);
 }
 function mountAdmin(slot,opts={}){
  const body=el('div',{id:'admin-recovery-body'});
  const d=el('details',{id:'admin-recovery-details'},el('summary',{text:'アカウント復旧の申請（履歴の引き継ぎ）'}),body);
  slot.replaceChildren(d);
  let loaded=false;
  d.addEventListener('toggle',()=>{if(d.open&&!loaded){loaded=true;loadAdmin(body,opts);}});
 }
 window.SemAccountRecovery={mount,mountAdmin};
})();
