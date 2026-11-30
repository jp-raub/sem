'use strict';
// 採用mockの最終account管理hub・旧入口・パスキー追加3段階・削除確認のDOMを使い、本人のパスキー追加・削除を
// /api/account/passkeys/*（WP03 PR①）へ接続する。メール変更（WP04）は未接続のまま、実際の動作に見せない。
// mockの模擬段階送り・デモ用の期限切れ表示ボタン・既定名・localStorage／sessionStorageは使わない。
// メールのトークン・assertion／attestation（credential）はこのクロージャのメモリだけで扱い、DOM・URL・console・保存領域へ残さない。
(()=>{
 const TOKEN=/^[A-Za-z0-9_-]{1,128}$/,REF=/^[A-Za-z0-9_-]{1,128}$/,LINK=/^#\/account\/passkeys\?addition=(.*)$/,PLAIN=/^#\/account\/(?:manage|passkeys|email)$/;
 const FAIL='通信できませんでした。接続を確認して、もう一度お試しください。',THROTTLED='操作が多すぎます。しばらく待ってからお試しください。';
 const UNSUPPORTED='この環境ではパスキーを使えません。対応するブラウザー・端末（HTTPS）で開き直してください。';
 const CANCELLED='本人確認を中断しました。端末の確認を完了してから、もう一度お試しください。';
 const MAIL_OFF='メール送信が未設定のため、パスキーを追加できません。管理者へ連絡してください。';
 const INVALID='この追加手続きは無効、期限切れ、使用済み、または追加を始めたログインとは別のログインで開かれています。パスキーの追加を最初からやり直してください。';
 const NAME_BAD=/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}\p{Co}\p{Cn}\p{Cs}]/u;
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
 let actor=null,routeKey=null,emailDraft='',flow=null,notice=null,hooks=null,gen=0,controller=null,pendingDelete=null,deleteGen=0,stale=false;
 function reset(){gen++;controller?.abort();controller=null;deleteGen++;pendingDelete?.controller?.abort();pendingDelete=null;stale=false;actor=null;routeKey=null;emailDraft='';flow=null;notice=null;}
 window.addEventListener('hashchange',reset);window.addEventListener('pagehide',reset);
 const newFlow=stage=>({stage,id:null,expiresAt:null,registrationUntil:null,token:null,name:'',status:null,busy:false,mailAccepted:null});

 // ---- ルート。メールのリンク（?addition=）は passkeys 画面として扱い、トークンは accept で取り込んでURLから消す ----
 function route(hash){if(PLAIN.test(hash))return hash;return LINK.test(hash)?'#/account/passkeys':null;}
 function accept(hash,actorId){
  const m=LINK.exec(hash);if(!m)return;
  // 受け取ったらすぐURLから消す（履歴・共有・Referer・再読込への残存を避ける）。ここでは消費しない。
  try{history.replaceState(history.state,'',location.pathname+location.search+'#/account/passkeys');}catch{/* 消せない環境でもトークンは表示しない */}
  reset();actor=actorId;routeKey='#/account/passkeys';
  const token=TOKEN.test(m[1])?m[1]:null;
  flow=newFlow(token?'confirm':'invalid');flow.token=token;
  if(!token)flow.status={kind:'error',text:'確認リンクが正しくありません。メールのリンクを開き直すか、パスキーの追加を最初からやり直してください。'};
 }
 const active=()=>flow!==null||pendingDelete?.busy===true;

 // ---- API（CSRFはログイン後に毎回取り直す） ----
 async function post(action,value,signal){
  const r=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});
  if(!r.ok)throw Error('csrf');
  const csrf=await r.json();if(typeof csrf.token!=='string')throw Error('csrf');
  return fetch('/api/account/passkeys/'+action,{method:'POST',cache:'no-store',credentials:'same-origin',signal,headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf.token},body:JSON.stringify(value)});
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
  return `<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / パスキー追加</div><section class="panel"><h1>パスキー追加</h1><ol class="flow-steps">${labels.map((l,i)=>`<li${i===step?' class="active"':''}>${l}</li>`).join('')}</ol><p>対象：${esc(displayName||'本人')} / ${esc(v.email)}</p><p id="flow-message">${esc(text)}</p>${extra}${action}<button id="cancel-account-flow">アカウント管理へ戻る</button><p id="account-flow-status" class="${s?.kind==='error'||warn?'error':'tiny muted'}" role="${s?.kind==='error'||warn?'alert':'status'}" aria-live="polite" data-state="${esc(s?.kind||(warn?'error':''))}" ${s||warn?'':'hidden'}>${esc(s?.text||warn)}</p><p class="tiny muted">${note}</p></section></div>`;
 }
 function status(kind,text){
  if(flow)flow.status=text?{kind,text}:null;
  const p=document.querySelector('#account-flow-status');if(!p)return;
  p.className=kind==='error'?'error':'tiny muted';p.setAttribute('role',kind==='error'?'alert':'status');p.dataset.state=text?kind:'';p.textContent=text;p.hidden=!text;
 }
 function busy(on){if(flow)flow.busy=on;document.querySelectorAll('#app [data-flow-action]').forEach(b=>{b.disabled=on||b.id==='flow-next'&&!supported();});}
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
 async function guarded(ctx,work){
  const f=flow;if(!f||f.busy)return;
  const g=gen,c=new AbortController();controller=c;busy(true);
  try{await work(f,g,c);}
  catch(e){if(g===gen)status('error',errorText(e));}
  finally{if(g===gen){controller=null;if(flow===f)busy(false);}}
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

 // ---- 一覧・メール変更入口 ----
 function content(v,{esc,dateText,displayName},routeHash){
  if(actor!==v.actorId||routeKey!==routeHash){reset();actor=v.actorId;routeKey=routeHash;}
  if(flow)return additionPage(v,{esc,dateText,displayName});
  const hub=routeHash==='#/account/manage',email=routeHash==='#/account/email',title=email?'メールアドレス変更':hub?'アカウント管理':'パスキー管理';
  const scope=email?'<div id="account-scope" class="notice preview-notice">本人の保存済みアカウント情報を参照しています。メール変更の確定操作はまだ接続していません。メール送信や認証情報の変更は行いません。</div>':'<div id="account-scope" class="notice preview-notice">本人の保存済みアカウント情報を参照しています。パスキーの追加・削除は、既存パスキーでの本人確認を経て保存します（追加はメール確認も必要で、メールを送信できる配置でだけ使えます）。メール変更はまだ接続しておらず、ここでは何も変更しません。</div>';
  const mail=hub?`<section class="account-email-summary"><h2>メールアドレス</h2><p id="account-email">${esc(v.email)}</p><a id="manage-email" href="#/account/email">メールアドレスを変更</a><h2>パスキー</h2></section>`:'';
  const note=notice?`<p id="account-notice" class="tiny muted" role="status" aria-live="polite">${esc(notice.text)}</p>`:'';
  const keys=`${note}<p>複数の端末を登録しておくと、端末紛失時に別のパスキーを使えます。</p><div class="table-wrap"><table><thead><tr><th>パスキー名</th><th>登録日時</th><th>操作</th></tr></thead><tbody>${v.passkeys.map((k,index)=>`<tr><td>${esc(k.name||'名前未設定')}</td><td>${k.createdAt===null?'記録なし':esc(dateText(k.createdAt))}</td><td><button id="account-delete-${index}" data-key-delete="${index}" ${v.passkeys.length<=1?'disabled':''} aria-describedby="account-scope">削除</button></td></tr>`).join('')}</tbody></table></div>${v.passkeys.length?'':'<p class="muted">登録済みパスキーはありません。</p>'}<p class="tiny muted">最後の有効なパスキーは削除できません。追加・削除では既存パスキーでの本人確認が求められ、完了すると${NOTIFY}</p><button id="add-passkey" class="primary" aria-describedby="account-scope">パスキーを追加</button>${hub?'':'<p><a href="#/account/email">メールアドレス変更の画面</a></p>'}<details><summary>運用者の緊急復旧</summary><p>最後のサービス管理者も全パスキーを紛失した場合は、ホスト管理権限を持つ運用者の限定手順を利用します。公開画面からの認証迂回は提供しません。</p></details>`;
  const change='<p>既存パスキーの再認証→新アドレス確認→変更完了。旧アドレスにも通知します。復旧とは別の操作です。</p><label data-field-extra="" data-explicit-required="false"><span class="compact-caption">新しいメールアドレス<span class="field-status">任意</span></span><input id="new-email" type="email" maxlength="254" autocomplete="off" placeholder="新しいメールアドレス"></label><button id="email-preview" aria-describedby="account-scope">変更フローを確認（変更なし）</button><p class="tiny muted">入力はこのページのメモリ内だけです。画面移動・再読み込み・ログアウトでは破棄します。</p>';
  return `<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / ${title}</div><section class="panel${hub?' account-management-hub':''}">${scope}<h1>${title}</h1>${mail}${email?change:keys}</section></div>`;
 }
 function bind(v,ctx){
  hooks=ctx;const c={...ctx,v};
  const input=document.querySelector('#new-email');
  if(input){input.value=emailDraft;input.oninput=()=>{emailDraft=input.value;input.setCustomValidity('');};document.querySelector('#email-preview').onclick=()=>{if(!input.value.trim()){input.setCustomValidity('新しいメールアドレスを入力してください。');input.reportValidity();return;}if(!input.reportValidity())return;ctx.open('email',{email:input.value.trim()});};}
  document.querySelector('#add-passkey')?.addEventListener('click',()=>ctx.open('add',{}));
  document.querySelectorAll('[data-key-delete]').forEach(b=>b.onclick=()=>ctx.open('delete',{index:Number(b.dataset.keyDelete),fingerprint:JSON.stringify(v.passkeys)}));
  document.querySelector('#cancel-account-flow')?.addEventListener('click',()=>cancelFlow(c));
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
  if(kind!=='email'||typeof value.email!=='string'||value.email.length>254)throw Error('input');
  return {title:'メール変更の再認証',body:'<p>次に'+esc(value.email)+'のメール確認へ進みます。</p><p>既存パスキーの再認証と新アドレス確認後に変更を確定し、旧アドレスへ通知します。</p><p class="tiny muted">再認証・確認メール送信・アドレス変更は未接続です。まだ本人確認済み／メール確認済みではありません。</p>',submit:'パスキーで本人確認（未接続）',origin:'email-preview',enabled:false};
 }
 function dialogStatus(kind,text){const p=document.querySelector('#account-dialog-status');if(!p)return;p.className=kind==='error'?'error':'tiny muted';p.setAttribute('role',kind==='error'?'alert':'status');p.textContent=text;p.hidden=!text;}
 async function submit(ctx){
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
  deleteGen++;pendingDelete?.controller?.abort();pendingDelete=null;
  document.querySelector('#modal-submit').disabled=false;document.querySelector('#cancel').onclick=null;document.getElementById(d.dataset.accountOrigin||'')?.focus();delete d.dataset.accountEditor;delete d.dataset.accountOrigin;
 }
 document.querySelector('#dialog').addEventListener('close',()=>{if(stale){stale=false;hooks?.reload();}});
 document.querySelector('#dialog').addEventListener('keydown',e=>{const d=e.currentTarget;if(e.key!=='Tab'||!d.open||d.dataset.accountEditor!=='true')return;const c=[...d.querySelectorAll('button,input,select,textarea,a[href],[tabindex]')].filter(x=>!x.disabled&&x.tabIndex>=0&&x.getClientRects().length),i=c.indexOf(document.activeElement);if(c.length&&(i<0||!e.shiftKey&&i===c.length-1||e.shiftKey&&i===0)){e.preventDefault();c[e.shiftKey?c.length-1:0].focus();}});
 window.SemAccountView={valid,combine,route,accept,active,content,bind,reset,startAddition,confirmation,submit,closeEditor};
})();
