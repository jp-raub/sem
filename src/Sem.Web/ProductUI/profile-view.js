'use strict';
// 採用mockの本人／メンバー／コンパクトDOM。文面の保存・画像の即時保存／削除（WP06 PR③）は下の編集モーダル部。QRは未接続。
window.SemProfileView=(()=>{
 const valid=v=>v&&['id','siteName','displayName','reading','callName','icon'].every(k=>typeof v[k]==='string')&&typeof v.own==='boolean'&&typeof v.hasImage==='boolean'&&Array.isArray(v.social)&&v.social.every(s=>typeof s.service==='string'&&typeof s.url==='string')&&Array.isArray(v.answers)&&v.answers.every(a=>typeof a.id==='string'&&typeof a.text==='string'&&['Text','YesNo'].includes(a.type)&&(a.value===null||typeof a.value==='string'))&&Array.isArray(v.registrations)&&v.registrations.every(e=>['id','title','phaseName','scheduledDate'].every(k=>typeof e[k]==='string')&&Number.isFinite(Date.parse(e.scheduledDate))&&typeof e.spectator==='boolean'&&Array.isArray(e.songs)&&e.songs.every(s=>['id','title','artist'].every(k=>typeof s[k]==='string')&&Array.isArray(s.parts)&&s.parts.every(p=>typeof p==='string')));
 function content(v,{esc,dateText,ownPage=false},compact=false){
  const own=ownPage&&v.own;
  const avatar=`<div class="profile-avatar${compact?' compact-avatar':''}">${v.hasImage?`<img src="/api/ui/profiles/${esc(encodeURIComponent(v.id))}/image" alt="プロフィールアイコン">`:esc(v.icon||'♬')}</div>`;
  const social=v.social.map(s=>`<a href="${esc(s.url)}" target="_blank" rel="noopener noreferrer">${esc(s.service)}${compact?'':' ↗'}</a>`).join('');
  const answers=v.answers.map(a=>`${compact?'':'<div class="profile-answer">'}<h3>${esc(a.text)}</h3><p>${esc(a.value||'未回答').replace(/\n/g,'<br>')}</p>${compact?'':'</div>'}`).join('');
  if(compact)return `<section class="profile-card">${avatar}<h2>${esc(v.displayName)}</h2><p>${esc(v.reading)}</p><p>対面での呼び方：${esc(v.callName||v.displayName)}</p><div class="profile-socials">${social}</div>${answers}</section><div class="actions"><button type="button" id="profile-detail" data-profile-id="${esc(v.id)}" class="primary">詳細プロフィールへ</button></div>`;
  const card=`<section class="panel profile-card">${own?'':avatar}<p class="eyebrow">PLAYER PROFILE</p>${own?avatar:''}<p class="muted">${esc(v.reading||(own?'読み方未設定':''))}</p><h1>${esc(v.displayName)}</h1>${own?`<p>対面では <strong>${esc(v.callName||v.displayName)}</strong> と呼んでください</p><button id="edit-profile" class="primary">プロフィールを編集</button>`:`<p>対面での呼び方：${esc(v.callName||v.displayName)}</p>`}<h2>SNSアカウント</h2><div class="profile-socials">${social||(own?'<p class="tiny muted">SNSは未登録です。編集からサービスを選んで追加できます。</p>':'')}</div><h2>自己紹介</h2>${answers}${own?`<p><a id="member-profile-link" href="#/profiles/${esc(encodeURIComponent(v.id))}">公開時の表示を確認</a></p>`:''}</section>`;
  const history=`<section class="panel" id="profile-history"><h2>参加登録したイベント・曲・パート</h2><p class="tiny muted">演奏参加と観覧のみの申込みをまとめて表示しています。実際の出席・演奏を証明する履歴ではありません。閲覧できないイベントは表示しません。</p>${v.registrations.map(e=>`<article class="profile-event"><h3><a href="#/events/${esc(encodeURIComponent(e.id))}">${esc(e.title)}</a></h3><p class="tiny muted">${dateText(e.scheduledDate)} · ${esc(e.phaseName)}</p>${e.spectator?'<p><span class="badge">観覧のみ</span></p>':e.songs.map(s=>`<div class="profile-song"><strong>${esc(s.title)}</strong><span class="muted">${esc(s.artist)}</span><span>${s.parts.map(p=>`<span class="badge">${esc(p)}</span>`).join(' ')}</span></div>`).join('')}</article>`).join('')||'<p class="muted">表示できる参加登録履歴はありません。</p>'}</section>`;
  const intro=`<div class="breadcrumb"><a href="#/">イベント一覧</a> / ${own?'自分のプロフィール':'メンバープロフィール'}</div><div class="notice tiny">ログインユーザー向けのプロフィール参照です。メール・認証情報は表示しません。本人画面では「プロフィールを編集」から文面の保存と画像の更新ができます。QR共有はまだ接続していません。</div>`;
  return intro+(own?`<div class="profile-layout"><div>${card}${history}</div><aside class="panel profile-qr"><h2>プロフィールQR</h2><p class="tiny muted">発行・再発行・未ログイン共有はまだ接続していません。</p><button disabled>QR専用リンクを発行</button></aside></div>`:card+history)+`<p id="profile-scope" class="tiny muted">現在の登録候補を開催日時順で最大100件選び、閲覧権を確認して表示します。全履歴や出席実績の証明ではありません。参照だけで保存データは変更しません。</p><p id="auth-status" role="alert" hidden></p>`;
 }
 function bind(root,edit){if(edit&&root.querySelector('#edit-profile')){const b=root.querySelector('#edit-profile');b.onclick=edit;if(working>0){b.disabled=true;b.title='保存中です。完了後に開けます。';}}root.querySelectorAll('.profile-avatar img').forEach(i=>i.onerror=()=>{i.removeAttribute('src');i.alt='画像を表示できません';});}
 // ---- 編集モーダル（WP06 PR③）----
 // 文面は「プロフィールを保存」でだけ送信する。画像は選択・削除の時点で即時に保存し、文面の保存／取消とは独立。
 // 送信はモーダルを閉じても中断せず、結果は画面（#auth-status）で通知する。QR発行は未接続のまま。
 const q=s=>document.querySelector(s),dlg=()=>q('#dialog');
 const services=['X','Facebook','Instagram','TikTok','YouTube','その他'];
 const IMAGE_LIMIT=10*1024*1024;
 let ctx={actor:()=>null,expired:()=>{},reload:()=>{},dialogNotice:()=>{},renamed:()=>{}};
 let current=null,working=0,notice=null,wantReload=false;
 const attach=c=>{ctx={...ctx,...c};};
 const editorKeys='answers,callName,displayName,icon,id,imageVersion,reading,social,textVersion';
 const isStr=(x,max)=>typeof x==='string'&&x.length<=max;
 const isVersion=x=>Number.isSafeInteger(x)&&x>=0;
 // 編集用取得（GET /api/ui/profile/editor）のDTO。安全上限を超える既存値は黙って切り詰めず、編集を開けない。
 const editorValid=(v,actor)=>!!v&&typeof v==='object'&&Object.keys(v).sort().join(',')===editorKeys&&v.id===actor&&isStr(v.displayName,60)&&isStr(v.reading,80)&&isStr(v.callName,60)&&isStr(v.icon,32)&&isVersion(v.textVersion)&&isVersion(v.imageVersion)&&Array.isArray(v.social)&&v.social.length<=64&&v.social.every(s=>!!s&&Object.keys(s).sort().join(',')==='service,url'&&isStr(s.service,60)&&isStr(s.url,500))&&Array.isArray(v.answers)&&v.answers.length<=256&&new Set(v.answers.map(a=>a?.id)).size===v.answers.length&&v.answers.every(a=>!!a&&Object.keys(a).sort().join(',')==='id,text,type,value'&&isStr(a.id,128)&&a.id.length>0&&isStr(a.text,2000)&&['Text','YesNo'].includes(a.type)&&(a.value===null||isStr(a.value,1000))&&(a.type!=='YesNo'||a.value===null||['','YES','NO'].includes(a.value)));
 const catalogue=fetch('/field-help.ja.json',{cache:'no-store',credentials:'same-origin'}).then(r=>r.ok?r.json():{}).catch(()=>({}));let editorEpoch=0,profileTip=null,profileTipAnchor=null;
 function hideEditorTip(){profileTipAnchor?.removeAttribute('aria-describedby');profileTipAnchor=null;profileTip?.remove();profileTip=null;}
 function showEditorTip(button){hideEditorTip();const text=button.closest('.field-help')?.querySelector('.help-text')?.textContent;if(!text)return;profileTip=document.createElement('div');profileTip.id='profile-editor-field-help';profileTip.className='help-float';profileTip.setAttribute('role','tooltip');profileTip.textContent=text;q('#dialog').append(profileTip);if(profileTip.showPopover){profileTip.popover='manual';profileTip.showPopover();}const r=button.getBoundingClientRect(),t=profileTip.getBoundingClientRect();profileTip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';profileTip.style.top=(r.bottom+8+t.height>innerHeight?Math.max(8,r.top-t.height-8):r.bottom+8)+'px';profileTipAnchor=button;button.setAttribute('aria-describedby',profileTip.id);}
 // モーダルの破棄。進行中の送信（文面・画像）は中断しない（結果はannounceで通知）。
 function closeEditor(){
  editorEpoch++;hideEditorTip();
  q('#dialog-body')?.querySelectorAll('[aria-describedby="profile-editor-field-help"]').forEach(b=>b.removeAttribute('aria-describedby'));
  if(current){current.closed=true;if(current.imageChanged)wantReload=true;current=null;}
  if(q('#dialog')?.dataset.profileEditor==='true'){q('#modal-submit').disabled=false;q('#cancel').onclick=null;q('#edit-profile')?.focus();}
 }
 q('#dialog').addEventListener('close',()=>{if(wantReload){wantReload=false;setTimeout(()=>ctx.reload(),0);}});
 document.addEventListener('click',e=>{if(!e.target.closest('.field-help,.help-float'))hideEditorTip();});window.addEventListener('scroll',hideEditorTip,true);
 q('#dialog').addEventListener('keydown',e=>{
  const d=e.currentTarget;if(!d.open||d.dataset.profileEditor!=='true')return;
  // Enterでの暗黙保存は行わない（保存は「プロフィールを保存」ボタンだけ）。
  if(e.key==='Enter'&&e.target instanceof HTMLInputElement&&e.target.type!=='file'){e.preventDefault();return;}
  if(e.key!=='Tab')return;
  const controls=[...d.querySelectorAll('button,input,select,textarea,a[href],[tabindex]')].filter(x=>!x.disabled&&x.tabIndex>=0&&x.getClientRects().length>0),index=controls.indexOf(document.activeElement);if(!controls.length){e.preventDefault();return;}if(index<0||!e.shiftKey&&index===controls.length-1||e.shiftKey&&index===0){e.preventDefault();controls[e.shiftKey?controls.length-1:0].focus();}
 });
 window.addEventListener('hashchange',()=>{notice=null;});

 const EDITOR_NOTE='文面は「プロフィールを保存」を押したときだけ保存されます。キャンセル・閉じる・Escape・背景操作では文面の入力を破棄します。画像の選択・削除は選んだ時点で即時に保存され、文面の保存／取消とは別です。QR発行は未接続です。';
 const ICON_NOTE='JPEG・PNG・GIF・WebP、10MiBまで。選択するとすぐに保存し、中央を正方形に切り出して512px以下に縮小します。「既定アイコンに戻す」は保存済みの画像を即時に削除します。絵文字は文面と一緒に保存されます。';
 function editorContent(v,esc){const label=(text,field,key,required=false,extra='')=>`<label data-field-extra="" data-explicit-required="false"><span class="compact-caption">${esc(text)}<span class="field-status${required?' required':''}">${required?'必須':'任意'}</span></span>${key?`<span class="field-help" data-help-key="${key}"${extra?` data-extra-text="${esc(extra)}"`:''}><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span>`:''}${field}</label>`;
 return `<fieldset class="icon-editor"><legend>プロフィールアイコン</legend><div id="icon-preview" class="profile-avatar">${esc(v.icon||'♬')}</div>${label('画像を選択','<input id="profile-icon-file" type="file" accept="image/png,image/jpeg,image/gif,image/webp">')}${label('または絵文字',`<input id="profile-icon-emoji" maxlength="8" value="${esc(v.icon)}">`)}<button type="button" id="reset-profile-icon">既定アイコンに戻す</button><p id="profile-icon-note" class="tiny muted" role="status">${esc(ICON_NOTE)}</p></fieldset>`+label('表示名',`<input name="display" maxlength="60" required value="${esc(v.displayName)}">`,'profile.display',true)+label('表示名の読み',`<input name="reading" maxlength="80" value="${esc(v.reading)}">`,'profile.reading',false,'ひらがなで指定します。カタカナは保存時にひらがなへ変換します。')+label('対面での呼び',`<input name="call" maxlength="60" value="${esc(v.callName)}">`,'profile.call',false,'ひらがな・カタカナで指定できます。')+'<fieldset><legend>SNSアカウント</legend><div id="profile-social-editor"></div><button type="button" id="add-profile-social">＋ SNSを追加</button></fieldset><div id="profile-service-questions">'+v.answers.map(a=>label(a.text,a.type==='YesNo'?`<select name="profile-${esc(a.id)}"><option value="">未回答</option><option value="YES" ${a.value==='YES'?'selected':''}>YES</option><option value="NO" ${a.value==='NO'?'selected':''}>NO</option></select>`:`<textarea name="profile-${esc(a.id)}" maxlength="1000">${esc(a.value??'')}</textarea>`)).join('')+`</div><p id="profile-editor-note" class="tiny muted" role="status">${esc(EDITOR_NOTE)}</p>`;}

 // ---- 送信の共通部 ----
 const newId=()=>{if(crypto.randomUUID)return crypto.randomUUID();const b=crypto.getRandomValues(new Uint8Array(16));return[...b].map(x=>x.toString(16).padStart(2,'0')).join('');};
 // 失敗は{prep:true}（送信前。保存されていない）または{net:true}（送信後の通信失敗。結果不明）。応答本文は小さいJSONだけ読む。
 async function send(method,url,headers,body){
  let token;
  try{const r=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});if(r.status===401)return{status:401,body:null};if(!r.ok)throw 0;const j=await r.json();if(typeof j?.token!=='string')throw 0;token=j.token;}catch{throw{prep:true};}
  let r;
  try{r=await fetch(url,{method,cache:'no-store',credentials:'same-origin',headers:{...headers,'X-CSRF-TOKEN':token},body});}catch{throw{net:true};}
  let data=null;try{const t=await r.text();if(t.length<=65536&&t)data=JSON.parse(t);}catch{data=null;}
  return{status:r.status,body:data&&typeof data==='object'&&!Array.isArray(data)?data:null};
 }
 const modalActive=s=>!!s&&!s.closed&&current===s&&dlg().open&&dlg().dataset.profileEditor==='true';
 // 結果の通知。モーダルが生きていればモーダル内、閉じていれば画面（#auth-status）へ。
 function announce(actor,text){
  if(ctx.actor()!==actor)return;
  notice={actor,text,at:Date.now()};
  const p=q('#auth-status');
  if(location.hash==='#/profile'&&p){p.textContent=text;p.hidden=false;}
  else if(!dlg().open)ctx.dialogNotice('プロフィール',text);
 }
 const takeNotice=actor=>notice&&notice.actor===actor&&Date.now()-notice.at<60000?notice.text:'';
 function problem(s,kind,text,field=null){
  if(modalActive(s)){
   if(kind==='image')q('#profile-icon-note').textContent=text+' '+ICON_NOTE;else q('#modal-error').textContent=text;
   if(field){field.setAttribute('aria-invalid','true');field.focus();}
  }else announce(s.actor,text);
 }
 function lock(s){
  const submit=q('#modal-submit'),file=q('#profile-icon-file'),reset=q('#reset-profile-icon');
  if(!modalActive(s))return;
  if(submit)submit.disabled=s.textBusy;
  if(file)file.disabled=s.imageBusy;if(reset)reset.disabled=s.imageBusy;
  q('#modal-form')?.setAttribute('aria-busy',String(s.textBusy||s.imageBusy));
 }
 function begin(s,kind){if(kind==='text')s.textBusy=true;else s.imageBusy=true;working++;lock(s);}
 function end(s,kind){if(kind==='text')s.textBusy=false;else s.imageBusy=false;working--;lock(s);const edit=q('#edit-profile');if(working===0&&edit?.disabled&&edit.title){edit.disabled=false;edit.removeAttribute('title');}}
 // 結果の通知：プロフィール画面なら最新の表示へ更新してから通知する（更新前の表示と食い違う通知を出さない）。
 const settle=async(actor,text)=>{notice={actor,text,at:Date.now()};if(ctx.actor()===actor&&location.hash==='#/profile'&&!dlg().open){try{await ctx.reload();}catch{/* 通知は続ける */}}announce(actor,text);};
 async function readEditor(){
  try{const r=await fetch('/api/ui/profile/editor',{cache:'no-store',credentials:'same-origin'});if(!r.ok)return{status:r.status,view:null};const t=await r.text();if(t.length>1048576)return{status:200,view:null};return{status:200,view:JSON.parse(t)};}catch{return{status:0,view:null};}
 }

 // ---- 文面の保存 ----
 const FIELD_MESSAGE={
  displayName:'表示名を確認してください（1〜60字。制御文字・見えない文字は使えません）。',
  reading:'表示名の読みを確認してください（ひらがな・カタカナ・長音・中黒・スペースで80字まで）。',
  callName:'対面での呼びを確認してください（ひらがな・カタカナ・長音・中黒・スペースで60字まで）。',
  icon:'絵文字を確認してください（絵文字1つだけ。空にするとアイコンなしになります）。',
  social:'SNSアカウントを確認してください（URLはhttp(s)で、同じURLの重複なし、64件まで）。',
  answers:'設問の回答を確認してください（1000字まで。使えない制御文字があります）。'
 };
 const FIELD_TARGET={displayName:'[name=display]',reading:'[name=reading]',callName:'[name=call]',icon:'#profile-icon-emoji',social:'#profile-social-editor input,#add-profile-social',answers:'#profile-service-questions textarea,#profile-service-questions select'};
 function collect(s){
  const root=q('#dialog-body'),value=n=>root.querySelector(`[name=${n}]`).value;
  const social=[...root.querySelectorAll('.social-editor-row')].map(row=>({service:row.querySelector('select').value,url:row.querySelector('input').value.trim()}));
  const blank=[...root.querySelectorAll('.social-editor-row')].find(row=>!row.querySelector('input').value.trim());
  if(blank)return{error:'SNSアカウントのURLを入力するか、その行を削除してください。',field:blank.querySelector('input')};
  const controls=[...root.querySelectorAll('#profile-service-questions [name]')];
  const answers=s.questions.map((a,i)=>({id:a.id,value:controls[i].value}));
  return{value:{displayName:value('display'),reading:value('reading'),callName:value('call'),icon:root.querySelector('#profile-icon-emoji').value.trim(),social,answers}};
 }
 const fold=t=>t.normalize('NFKC').replace(/[ァ-ヶ]/g,c=>String.fromCharCode(c.charCodeAt(0)-0x60));
 // 結果不明の再取得で、保存済みの内容が送った内容と一致するか（サーバーの正規化に合わせて比べる）。
 function sameContent(v,p){
  if(v.displayName!==p.displayName.trim()||v.reading!==fold(p.reading)||v.callName!==p.callName.normalize('NFKC')||v.icon!==p.icon)return false;
  if(v.social.length!==p.social.length||v.social.some((x,i)=>x.service!==p.social[i].service.trim()||x.url!==p.social[i].url))return false;
  return p.answers.every(a=>{const x=v.answers.find(y=>y.id===a.id);if(!x)return true;return(x.value??'')===(x.type==='Text'?a.value.trim():a.value);});
 }
 async function savedOk(s,saved,verified){
  s.textVersion=saved.version;
  const skipped=saved.skippedQuestions.length;
  const text=(verified?'通信結果を再取得して、保存されていることを確認しました。':'')+'プロフィールを保存しました。'+(skipped?`停止中の設問${skipped}件は保存されませんでした。`:'');
  if(ctx.actor()===s.actor)ctx.renamed(saved.displayName);
  if(modalActive(s))dlg().close();
  await settle(s.actor,text);
 }
 const savedShape=r=>!!r&&isVersion(r.version)&&['displayName','reading','callName','icon'].every(k=>typeof r[k]==='string')&&Array.isArray(r.social)&&Array.isArray(r.skippedQuestions)&&r.skippedQuestions.every(x=>typeof x==='string');
 async function verifyText(s,p){
  const{status,view}=await readEditor();
  if(status===401){if(ctx.actor()===s.actor)ctx.expired();return;}
  if(!view||!editorValid(view,s.actor)){problem(s,'text','保存されたかどうか確認できませんでした。通信状態を確認し、プロフィールを開き直して現在の内容を確認してください。入力はそのまま残しています。');return;}
  if(view.textVersion===p.expectedVersion){problem(s,'text','通信が途切れ、保存を完了できませんでした。再取得した結果、保存はされていません。入力はそのまま残しています。もう一度保存できます。');return;}
  if(view.textVersion===p.expectedVersion+1&&sameContent(view,p)){await savedOk(s,{version:view.textVersion,displayName:view.displayName,skippedQuestions:[]},true);return;}
  problem(s,'text','保存されたかどうか確定できませんでした。他の画面や操作でプロフィールが更新された可能性があります。入力はそのまま残しています。キャンセルして開き直すと、最新の内容を読み込めます。');
 }
 async function submit(){
  const s=current;if(!modalActive(s)||s.textBusy)return;
  q('#modal-error').textContent='';q('#dialog-body').querySelectorAll('[aria-invalid]').forEach(x=>x.removeAttribute('aria-invalid'));
  const form=collect(s);if(form.error){problem(s,'text',form.error,form.field);return;}
  const payload={operationId:newId(),expectedVersion:s.textVersion,...form.value};
  begin(s,'text');
  try{
   let r;
   try{r=await send('POST','/api/ui/profile/text',{'Content-Type':'application/json'},JSON.stringify(payload));}
   catch(e){if(e.prep){problem(s,'text','通信できませんでした。保存は送信していません。通信状態を確認してもう一度お試しください。');}else await verifyText(s,payload);return;}
   if(r.status===200){if(savedShape(r.body))await savedOk(s,r.body,false);else await verifyText(s,payload);return;}
   if(r.status===401){if(ctx.actor()===s.actor)ctx.expired();return;}
   if(r.status===400){const code=r.body?.code,target=FIELD_TARGET[code];problem(s,'text',FIELD_MESSAGE[code]||'入力を送信できませんでした。ページを再読み込みしてからお試しください。',target&&modalActive(s)?q('#dialog-body').querySelector(target):null);return;}
   if(r.status===409){problem(s,'text','プロフィールが他の画面や操作で更新されています。入力はそのまま残しています（上書きはしていません）。キャンセルして開き直すと、最新の内容を読み込めます。');return;}
   if(r.status===403){problem(s,'text','このログイン状態ではプロフィールを保存できません。ログインし直してください。');return;}
   if(r.status===413||r.status===415){problem(s,'text','入力が大きすぎるため保存できませんでした。内容を減らしてください。');return;}
   if(r.status===429){problem(s,'text','操作が多すぎます。しばらく待ってからもう一度お試しください。保存はされていません。');return;}
   if(r.status===500){problem(s,'text','保存できませんでした。変更は保存されていません。時間をおいてもう一度お試しください。');return;}
   await verifyText(s,payload);
  }finally{end(s,'text');}
 }

 // ---- 画像の即時保存・削除 ----
 const ascii=(h,a,b)=>String.fromCharCode(...h.slice(a,b));
 function imageKind(h){
  if(h.length>=8&&h[0]===0x89&&ascii(h,1,4)==='PNG'&&h[4]===0x0d&&h[5]===0x0a&&h[6]===0x1a&&h[7]===0x0a)return'png';
  if(h.length>=3&&h[0]===0xff&&h[1]===0xd8&&h[2]===0xff)return'jpeg';
  if(h.length>=6&&/^GIF8[79]a$/.test(ascii(h,0,6)))return'gif';
  if(h.length>=12&&ascii(h,0,4)==='RIFF'&&ascii(h,8,12)==='WEBP')return'webp';
  return null;
 }
 const IMAGE_MESSAGE={decode:'画像を読み取れませんでした。壊れていないか確認し、別の画像でお試しください。',dimensions:'画像の縦横が大きすぎます。小さくしてからお試しください。',output:'画像を1MiB以下に変換できませんでした。別の画像でお試しください。',format:'この形式の画像は使えません。JPEG・PNG・GIF・WebPから選んでください。'};
 // 同じURLの画像はブラウザーが文書の存続中に使い回す（no-storeでも）。更新後に古い画像を出さないよう、表示の前に取り直して入れ替える。
 async function purge(actor){try{const r=await fetch('/api/ui/profiles/'+encodeURIComponent(actor)+'/image',{cache:'reload',credentials:'same-origin'});await r.body?.cancel();}catch{/* 取り直せなくても表示は試す */}}
 // プレビューは読取APIの保存済み画像を表示する（選択したローカルファイルは表示しない）。
 function paint(s){
  const box=q('#icon-preview');if(!box||!modalActive(s))return;
  const emoji=q('#profile-icon-emoji')?.value.trim()||'♬';
  if(s.hasImage===false){box.replaceChildren(document.createTextNode(emoji));return;}
  const img=document.createElement('img');img.alt='プロフィールアイコン';
  img.onload=()=>{if(modalActive(s))s.hasImage=true;};
  img.onerror=()=>{if(!modalActive(s))return;s.hasImage=false;box.replaceChildren(document.createTextNode(q('#profile-icon-emoji')?.value.trim()||'♬'));};
  img.src='/api/ui/profiles/'+encodeURIComponent(s.actor)+'/image';
  box.replaceChildren(img);
 }
 async function imageDone(s,text){
  s.imageChanged=true;
  await purge(s.actor);
  if(modalActive(s)){q('#profile-icon-note').textContent=text+' '+ICON_NOTE;paint(s);}
  else await settle(s.actor,text);
 }
 // 画像の結果不明（通信失敗・500）。保存済みの版を再取得して、保存された可能性を示す。
 async function verifyImage(s,expected){
  const{status,view}=await readEditor();
  if(status===401){if(ctx.actor()===s.actor)ctx.expired();return;}
  if(!view||!editorValid(view,s.actor)){problem(s,'image','画像が保存されたか確認できませんでした。通信状態を確認し、プロフィールを開き直して現在の画像を確認してください。');return;}
  if(view.imageVersion===expected){problem(s,'image','通信が途切れ、画像は保存されていません。もう一度お試しください。');return;}
  s.imageVersion=view.imageVersion;s.hasImage=null;
  await imageDone(s,'画像の保存結果を再取得しました。保存された可能性があるため、表示の画像を確認してください。');
 }
 async function imageRequest(s,method,body,headers){
  const expected=s.imageVersion;
  begin(s,'image');
  try{
   let r;
   try{r=await send(method,'/api/ui/profile/image',{...headers,'X-Sem-Expected-Image-Version':String(expected),'X-Sem-Operation-Id':newId()},body);}
   catch(e){if(e.prep)problem(s,'image','通信できませんでした。画像は送信していません。通信状態を確認してもう一度お試しください。');else await verifyImage(s,expected);return;}
   if(r.status===200&&r.body&&isVersion(r.body.imageVersion)){s.imageVersion=r.body.imageVersion;s.hasImage=method==='POST'?null:false;await imageDone(s,method==='POST'?'画像を保存しました。':'画像を削除しました。');return;}
   if(r.status===401){if(ctx.actor()===s.actor)ctx.expired();return;}
   if(r.status===409){
    const v=r.body?.currentVersion;if(isVersion(v)){s.imageVersion=v;s.hasImage=null;}
    s.imageChanged=true;await purge(s.actor);
    problem(s,'image','画像が他の画面や操作で更新されています。最新の画像を表示しました。もう一度操作してください。');if(modalActive(s))paint(s);return;
   }
   if(r.status===400){problem(s,'image',IMAGE_MESSAGE[r.body?.code]||'画像を送信できませんでした。ページを再読み込みしてからお試しください。');return;}
   if(r.status===415){problem(s,'image',IMAGE_MESSAGE.format);return;}
   if(r.status===413||r.status===411){problem(s,'image','画像が大きすぎます。10MiB以下の画像を選んでください。');return;}
   if(r.status===403){problem(s,'image','このログイン状態では画像を変更できません。ログインし直してください。');return;}
   if(r.status===429){problem(s,'image','操作が多すぎます。しばらく待ってからもう一度お試しください。画像は変更されていません。');return;}
   if(r.status===500){problem(s,'image','画像を保存できませんでした。画像は変更されていません。時間をおいてもう一度お試しください。');return;}
   await verifyImage(s,expected);
  }finally{end(s,'image');}
 }
 async function chooseImage(s,input){
  const file=input.files?.[0];input.value='';
  if(!file||!modalActive(s)||s.imageBusy)return;
  if(file.size<12||file.size>IMAGE_LIMIT){problem(s,'image',file.size>IMAGE_LIMIT?'画像が大きすぎます。10MiB以下の画像を選んでください。':IMAGE_MESSAGE.decode);return;}
  let kind=null;try{kind=imageKind(new Uint8Array(await file.slice(0,16).arrayBuffer()));}catch{kind=null;}
  if(!kind){problem(s,'image',IMAGE_MESSAGE.format);return;}
  if(!modalActive(s))return;
  await imageRequest(s,'POST',file,{'Content-Type':'application/octet-stream'});
 }
 async function resetImage(s){
  const icon=q('#profile-icon-emoji');icon.value='♬';
  if(s.hasImage===false||s.imageVersion===0){paint(s);icon.focus();return;}
  await imageRequest(s,'DELETE',undefined,{});
  if(modalActive(s)&&s.hasImage===false)paint(s);
 }

 function bindEditor(root,v){const epoch=++editorEpoch;
 current={actor:v.id,textVersion:v.textVersion,imageVersion:v.imageVersion,hasImage:null,questions:v.answers.map(a=>({id:a.id,type:a.type})),textBusy:false,imageBusy:false,closed:false,imageChanged:false};current.hasImage=v.imageVersion===0?false:null;const s=current;notice=null;
 const help=async hint=>{const c=await catalogue;if(epoch!==editorEpoch||!hint.isConnected)return;hint.querySelector('.help-text').textContent=typeof c?.[hint.dataset.helpKey]==='string'?c[hint.dataset.helpKey]:'説明文を読み込めませんでした。';const b=hint.querySelector('button');b.onclick=e=>{e.preventDefault();e.stopPropagation();showEditorTip(b);};b.onfocus=()=>showEditorTip(b);b.onmouseenter=()=>showEditorTip(b);b.onmouseleave=hideEditorTip;b.onblur=hideEditorTip;};
 const add=s2=>{const row=document.createElement('div');row.className='social-editor-row';const select=document.createElement('select');select.setAttribute('aria-label','SNSサービス');for(const name of [...new Set([...services,s2.service])]){const option=document.createElement('option');option.textContent=name;option.value=name;select.append(option);}select.value=s2.service;const input=document.createElement('input');input.type='url';input.maxLength=500;input.setAttribute('aria-label','SNSアカウントURL');input.placeholder='https://...';input.value=s2.url;const remove=document.createElement('button');remove.type='button';remove.className='compact danger';remove.setAttribute('aria-label','SNSを削除');remove.textContent='削除';remove.onclick=()=>{hideEditorTip();row.remove();root.querySelector('#add-profile-social').focus();};row.append(select,input,remove);root.querySelector('#profile-social-editor').append(row);};v.social.forEach(add);root.querySelector('#add-profile-social').onclick=()=>{if(root.querySelectorAll('.social-editor-row').length>=64)return;add({service:'X',url:''});root.querySelector('.social-editor-row:last-child select').focus();};
 const icon=root.querySelector('#profile-icon-emoji');icon.oninput=()=>{if(s.hasImage!==true)paint(s);};
 root.querySelector('#reset-profile-icon').onclick=()=>resetImage(s);
 const file=root.querySelector('#profile-icon-file');file.onchange=()=>chooseImage(s,file);
 root.querySelectorAll('input,textarea,select').forEach(x=>x.addEventListener('input',()=>x.removeAttribute('aria-invalid')));
 root.querySelectorAll('.field-help').forEach(help);bind(root);if(s.hasImage===false)paint(s);else purge(s.actor).then(()=>paint(s));q('#modal-submit').disabled=false;root.querySelector('[name=display]').focus();}

 return Object.freeze({valid,content,bind,editorValid,editorContent,bindEditor,closeEditor,submit,attach,takeNotice,busy:()=>working>0});
})();
