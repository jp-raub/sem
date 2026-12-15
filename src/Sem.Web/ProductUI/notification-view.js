'use strict';
// 通知管理の表示と、この端末（現在のブラウザー）のPush購読の操作（WP24 PR④）。本人の開始通知（パートごとON/OFF）の保存は saveStart（WP24 PR⑤）、管理者のイベント別ルール（開催通知・準備通知）の保存は saveRule（WP25 PR⑦）だけが行う。
// 許可要求（Notification.requestPermission）・Service Worker登録・購読の生成（pushManager.subscribe）は「このブラウザーの通知を有効にする」を押した処理（enable）だけが呼ぶ。
// 画面を開く・イベント選択・7.5秒の自動再取得・ログインでは呼ばない（購読の「読取」だけ、画面に入った時と操作直後に1回：getRegistration→getSubscription→購読があればPOST status）。
// 状態はこのスクリプトのメモリだけ（localStorage等・console・DOMへ endpoint／鍵を残さない）。テストボタンはない。Push送信はサーバー側（WP25）で、端末登録とサーバーの送信設定がある場合だけ行われ、到達は保証されない。
window.SemNotificationView=(()=>{
 const keys=(v,s)=>v&&Object.keys(v).sort().join(',')===s;
 const id=v=>typeof v==='string'&&v.length>0&&v.length<=128;
 const text=v=>typeof v==='string'&&v.length<=2000;
 const prefValid=v=>keys(v.manualPush,'optedOut,version')&&typeof v.manualPush.optedOut==='boolean'&&Number.isInteger(v.manualPush.version)&&v.manualPush.version>=0&&(v.dailyDigest===null||keys(v.dailyDigest,'optedOut')&&typeof v.dailyDigest.optedOut==='boolean');
 const valid=v=>keys(v,'actorId,dailyDigest,events,manualPush,selected,siteName')&&prefValid(v)&&id(v.actorId)&&text(v.siteName)&&Array.isArray(v.events)&&v.events.length<=4096&&new Set(v.events.map(e=>e?.id)).size===v.events.length&&v.events.every(e=>keys(e,'id,title')&&id(e.id)&&text(e.title))&&(v.selected===null||keys(v.selected,'canManage,id,parts,rules,title')&&id(v.selected.id)&&text(v.selected.title)&&v.events.some(e=>e.id===v.selected.id&&e.title===v.selected.title)&&typeof v.selected.canManage==='boolean'&&Array.isArray(v.selected.parts)&&v.selected.parts.length<=4097&&new Set(v.selected.parts.map(p=>p?.id)).size===v.selected.parts.length&&v.selected.parts.every(p=>keys(p,'enabled,id,kind,start,title')&&id(p.id)&&['Song','Transition','Opening'].includes(p.kind)&&text(p.title)&&typeof p.start==='string'&&Number.isFinite(Date.parse(p.start))&&typeof p.enabled==='boolean')&&Array.isArray(v.selected.rules)&&v.selected.rules.length===2&&new Set(v.selected.rules.map(r=>r?.kind)).size===2&&v.selected.rules.every(r=>keys(r,'configured,enabled,kind,version')&&['OpeningReminder','SongPreparation'].includes(r.kind)&&typeof r.configured==='boolean'&&typeof r.enabled==='boolean'&&Number.isInteger(r.version)&&r.version>=0&&(r.configured||(!r.enabled&&r.version===0))));
 // ---- この端末のPush購読（WP24 PR④）。送信先は /api/ui/push/* だけ。endpoint・鍵は関数内の変数だけで、DOM・Web Storage・consoleへ残さない。 ----
 const SCOPE='/sem-push/',WORKER='/push-worker';
 const MSG={
  unsupported:'このブラウザーは通知（Push）に対応していません。通知なしでも通常利用できます。',
  unavailable:'この環境ではPush通知の設定が完了していないため、有効にできません。通知なしでも通常利用できます。',
  statusUnknown:'購読の状態を確認できませんでした。通信状態を確認してください。',
  unknown:'通信できず、結果を確認できませんでした。もう一度同じ操作を押すと再実行します（繰り返しても二重にはなりません）。',
  enabled:'このブラウザーの通知を有効にしました。配信を保証するものではありません。',
  disabled:'このブラウザーの通知を解除しました。',
  none:'このブラウザーに解除する購読はありません。',
  binding:'この通知先は登録できません。ブラウザーの通知設定を確認してから、もう一度お試しください。',
  limit:'登録できる端末の上限に達しています。',
  failed:'処理できませんでした。時間をおいて再度お試しください。',
  throttled:'操作が多すぎます。しばらく待ってからお試しください。',
  dismissed:'通知の許可が選ばれませんでした。もう一度押すと許可を確認します。',
  subscribe:'このブラウザーの通知登録に失敗しました。ブラウザーの通知設定と通信状態を確認してから、もう一度お試しください。',
  browser:'サーバー側の登録は解除しましたが、ブラウザー側の解除を確認できませんでした。もう一度押してください。'
 };
 const st={saving:new Set(),prefDraft:null,prefSaved:null,prefMsg:'',startMsg:null,ruleMsg:null,ruleSaved:new Map(),actor:null,ctx:null,epoch:0,shown:false,busy:false,holds:false,cfg:null,local:null,bound:null,checking:true,msg:''};
 let cleanup=Promise.resolve();
 const sleep=ms=>new Promise(r=>setTimeout(r,ms));
 const swOk=()=>{try{return isSecureContext&&'serviceWorker'in navigator&&'PushManager'in window;}catch{return false;}};
 const b64u=buf=>btoa(String.fromCharCode(...new Uint8Array(buf))).replace(/\+/g,'-').replace(/\//g,'_').replace(/=+$/,'');
 const fromB64u=t=>{if(typeof t!=='string'||!/^[A-Za-z0-9_-]{1,200}$/.test(t))return null;try{const b=atob(t.replace(/-/g,'+').replace(/_/g,'/')+'='.repeat((4-t.length%4)%4));return Uint8Array.from(b,c=>c.charCodeAt(0));}catch{return null;}};
 const same=(a,b)=>!!a&&!!b&&a.byteLength===b.byteLength&&new Uint8Array(a).every((x,i)=>x===new Uint8Array(b)[i]);
 const bodyOf=sub=>{const p=sub.getKey('p256dh'),a=sub.getKey('auth');return p&&a&&typeof sub.endpoint==='string'?{endpoint:sub.endpoint,p256dh:b64u(p),auth:b64u(a)}:null;};
 async function api(path,body){
  try{
   const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
   if(c.status===401)return {status:401};
   if(!c.ok)return {status:0};
   const token=(await c.json()).token;if(typeof token!=='string')return {status:0};
   const r=await fetch(path,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(body)});
   let json=null;try{const t=await r.text();if(t.length<=4096)json=JSON.parse(t);}catch{json=null;}
   return {status:r.status,json};
  }catch{return {status:0};}
 }
 async function config(){
  try{
   const r=await fetch('/api/ui/push/config',{cache:'no-store',credentials:'same-origin'});
   if(r.status===401)return {status:401};
   if(!r.ok)return {status:r.status};
   const t=await r.text();if(t.length>4096)return {status:0};
   const j=JSON.parse(t);if(!keys(j,'applicationServerKey,available')||typeof j.available!=='boolean')return {status:0};
   if(!j.available)return {status:200,available:false};
   const k=fromB64u(j.applicationServerKey);return k&&k.length===65?{status:200,available:true,key:k}:{status:0};
  }catch{return {status:0};}
 }
 async function localRead(){const reg=await navigator.serviceWorker.getRegistration(SCOPE);return {reg:reg||null,sub:reg?await reg.pushManager.getSubscription():null};}
 async function drop(){if(!swOk())return;const {sub}=await localRead();if(sub)await sub.unsubscribe();}
 const settled=()=>Promise.race([cleanup,sleep(3000)]);
 function paint(){
  const root=document.querySelector('#push-device');if(!root)return;
  const d=permission(),unavailable=st.cfg?.status===200&&!st.cfg.available;
  root.querySelector('#browser-notification-permission').textContent=({granted:'許可済み',denied:'拒否',default:'未確認（未選択）',unsupported:'非対応'})[d.state];
  root.querySelector('#push-binding').textContent=!d.supported?'非対応':st.checking?'確認しています':st.bound===true?'登録済み':st.bound===false?(st.local?'未登録（このブラウザーに購読が残っています）':'未登録'):'確認できませんでした';
  root.querySelector('#enable-push').disabled=!d.supported||st.busy||st.checking||d.state==='denied'||unavailable;
  root.querySelector('#disable-push').disabled=!d.supported||st.busy||st.checking||st.local===false;
  root.querySelector('#push-denied').hidden=d.state!=='denied';
  const note=st.msg||(!d.supported?MSG.unsupported:unavailable?MSG.unavailable:'');
  const m=root.querySelector('#push-message');m.textContent=note;m.hidden=!note;
 }
 // 購読の「読取」。画面に入った時と操作直後だけ。購読があるときだけ状態確認（POST status）を送る。許可要求・SW登録・購読の生成はしない。
 async function readState(keepMsg){
  const e=st.epoch;st.checking=true;paint();await settled();
  let local=null,bound=null,expired=false;
  try{
   if(swOk()){
    const {sub}=await localRead();local=!!sub;if(sub)st.holds=true;
    if(!sub)bound=false;
    else{const b=bodyOf(sub);if(b){const r=await api('/api/ui/push/current/status',b);if(r.status===401)expired=true;else if(r.status===200&&keys(r.json,'state')&&['bound','unbound'].includes(r.json.state))bound=r.json.state==='bound';}}
   }
  }catch{local=null;bound=null;}
  if(e!==st.epoch)return;
  if(expired){st.ctx?.unauthorized();return;}
  st.local=local;st.bound=bound;st.checking=false;
  if(swOk()&&bound===null&&!(keepMsg&&st.msg))st.msg=MSG.statusUnknown;
  paint();
 }
 async function enter(){
  const e=st.epoch;
  if(!permission().supported){st.checking=false;paint();return;}
  const c=await config();if(e!==st.epoch)return;
  if(c.status===401){st.ctx?.unauthorized();return;}
  st.cfg=c;await readState(false);
 }
 const activated=reg=>new Promise((ok,no)=>{const w=reg.active||reg.waiting||reg.installing;if(!w)return no(Error('worker'));if(w.state==='activated')return ok(reg);const t=setTimeout(()=>no(Error('timeout')),10000);w.addEventListener('statechange',()=>{if(w.state==='activated'){clearTimeout(t);ok(reg);}else if(w.state==='redundant'){clearTimeout(t);no(Error('redundant'));}});});
 // 「有効にする」を押したときだけ：許可要求 → Service Worker登録 → 購読の生成 → 登録API。
 async function enable(){
  if(st.busy||!permission().supported)return;
  const e=st.epoch;st.busy=true;st.msg='';paint();
  let msg='',expired=false;
  try{
   await settled();
   const cfg=st.cfg?.status===200?st.cfg:await config();
   if(cfg.status===401)expired=true;
   else if(cfg.status!==200)msg=MSG.unknown;
   else{
    st.cfg=cfg;
    if(!cfg.available)msg=MSG.unavailable;
    else{
     const permitted=await Notification.requestPermission();
     if(permitted==='denied')msg='';
     else if(permitted!=='granted')msg=MSG.dismissed;
     else{
      const reg=await activated(await navigator.serviceWorker.register(WORKER,{scope:SCOPE}));
      const old=await reg.pushManager.getSubscription();
      if(old&&old.options?.applicationServerKey&&!same(old.options.applicationServerKey,cfg.key)){const ob=bodyOf(old);if(ob)await api('/api/ui/push/current/release',ob);await old.unsubscribe();}
      let sub=null;
      try{sub=await reg.pushManager.subscribe({userVisibleOnly:true,applicationServerKey:cfg.key});}
      catch(error){if(error?.name!=='InvalidStateError')throw error;const cur=await reg.pushManager.getSubscription();if(cur)await cur.unsubscribe();sub=await reg.pushManager.subscribe({userVisibleOnly:true,applicationServerKey:cfg.key});}
      st.holds=true;
      const body=bodyOf(sub);
      const r=body?await api('/api/ui/push/current',body):{status:400};
      if(r.status===401)expired=true;
      else if(r.status===200&&keys(r.json,'state')&&r.json.state==='bound')msg=MSG.enabled;
      else if(r.status===409||r.status===400){msg=r.status===409?(r.json?.code==='limit'?MSG.limit:MSG.binding):MSG.failed;try{await sub.unsubscribe();}catch{/* 続行 */}}
      else msg=r.status===429?MSG.throttled:MSG.unknown;
     }
    }
   }
  }catch(error){msg=error?.name==='NotAllowedError'&&Notification.permission==='denied'?'':MSG.subscribe;}
  st.busy=false;
  if(expired){if(e===st.epoch)st.ctx?.unauthorized();return;}
  if(e!==st.epoch)return;
  st.msg=msg;paint();await readState(true);
 }
 // 「解除」：登録API（unregister）→ ブラウザー側の unsubscribe。結果不明のときはブラウザー側の購読を残して再実行できるようにする。
 async function disable(){
  if(st.busy||!swOk())return;
  const e=st.epoch;st.busy=true;st.msg='';paint();
  let msg='',expired=false;
  try{
   await settled();
   const {sub}=await localRead();
   if(!sub)msg=MSG.none;
   else{
    const r=await api('/api/ui/push/current/unregister',{endpoint:sub.endpoint});
    if(r.status===401)expired=true;
    else if(r.status===200&&keys(r.json,'state')&&r.json.state==='unbound'){let ok=false;try{ok=await sub.unsubscribe();}catch{ok=false;}msg=ok?MSG.disabled:MSG.browser;if(ok)st.holds=false;}
    else msg=r.status===429?MSG.throttled:r.status===400?MSG.failed:MSG.unknown;
   }
  }catch{msg=MSG.unknown;}
  st.busy=false;
  if(expired){if(e===st.epoch)st.ctx?.unauthorized();return;}
  if(e!==st.epoch)return;
  st.msg=msg;paint();await readState(true);
 }
 // ---- 本人のイベント別開始通知（WP24 PR⑤）。POST /api/ui/events/{id}/notifications/starts/{rowId} {enabled}。表示は既存の通知読取（parts[].enabled）を使い、新しいGETは増やさない。 ----
 const START_MSG={
  throttled:'操作が多すぎます。しばらく待ってからお試しください。',
  notFound:'通知の対象が見つかりません。画面を開き直して最新の状態を確認してください。',
  conflict:'他の操作と重なったため保存できませんでした。表示を元に戻しました。もう一度お試しください。',
  failed:'保存できませんでした。表示を元に戻しました。時間をおいて再度お試しください。',
  unknown:'通信できず、保存結果を確認できませんでした。表示を元に戻しました。'
 };
 const setStartMsg=(eventId,t)=>{st.startMsg=t?{eventId,text:t}:null;const m=document.querySelector('#start-notification-message');if(m){m.textContent=t||'';m.hidden=!t;}};
 const findStart=(eventId,partId)=>[...document.querySelectorAll('input[data-start-part]')].find(i=>i.dataset.startEvent===eventId&&i.dataset.startPart===partId);
 const paintStart=(i,on)=>{i.checked=on;const l=i.closest('[data-notification-part]')?.querySelector('small');if(l)l.textContent=l.textContent.replace(/ \/ (ON|OFF)$/,' / '+(on?'ON':'OFF'));};
 async function saveStart(input,part,ctx){
  const eventId=input.dataset.startEvent,partId=input.dataset.startPart,key=eventId+'/'+partId,want=input.checked;
  if(!part||st.saving.has(key))return;
  const before=part.enabled;
  st.saving.add(key);input.disabled=true;setStartMsg(eventId,'');
  const r=await api('/api/ui/events/'+encodeURIComponent(eventId)+'/notifications/starts/'+encodeURIComponent(partId),{enabled:want});
  st.saving.delete(key);
  const now=findStart(eventId,partId);
  if(r.status===401){ctx.unauthorized();return;}
  const ok=r.status===200&&keys(r.json,'enabled,version')&&typeof r.json.enabled==='boolean'&&Number.isInteger(r.json.version)&&r.json.version>=0;
  if(ok){part.enabled=r.json.enabled;if(now){paintStart(now,r.json.enabled);now.disabled=false;}setStartMsg(eventId,r.json.enabled===want?'':START_MSG.conflict);return;}
  part.enabled=before;
  if(now){paintStart(now,before);now.disabled=false;}
  setStartMsg(eventId,r.status===429?START_MSG.throttled:r.status===404?START_MSG.notFound:r.status===409?START_MSG.conflict:r.status===0?START_MSG.unknown:START_MSG.failed);
 }

 // ---- 管理者のイベント別ルール（WP25 PR⑦）。POST /api/ui/events/{id}/notifications/rules/{opening|preparation} {enabled,expectedVersion}。表示は既存の通知読取（rules[]）を使い、新しいGETは増やさない。保存と配信は別：ここは設定の保存だけで、予約に基づく配信はサーバー側（WP25 PR⑧）が行う。 ----
 const RULE_ROUTE={OpeningReminder:'opening',SongPreparation:'preparation'},RULE_NAME={OpeningReminder:'開催通知',SongPreparation:'準備通知'};
 const RULE_MSG={
  saved:'設定を保存しました。OFFにしたため、以降この通知は送りません。',
  savedOn:'設定を保存しました。条件を満たす端末へ、配信可能な場合にPush通知を送ります（到達は保証されません）。ONにした時点以降の予定だけが対象で、過去の予定は送りません。端末の登録とサーバーの送信設定がない場合は送られません。',
  throttled:'操作が多すぎます。しばらく待ってからお試しください。表示を元に戻しました。',
  notFound:'このイベントの通知ルールを編集できません（権限またはイベントが変わった可能性があります）。画面を開き直して確認してください。表示を元に戻しました。',
  conflict:'他の管理者の操作と重なったため保存できませんでした。表示を元に戻しました。最新の状態が表示されてから、もう一度お試しください。',
  failed:'保存できませんでした。表示を元に戻しました。時間をおいて再度お試しください。',
  unknown:'通信できず、保存結果を確認できませんでした。表示を元に戻しました。',
  shape:'保存結果の形式を確認できませんでした。表示を元に戻しました。画面を開き直して最新の状態を確認してください。'
 };
 const setRuleMsg=(eventId,t)=>{st.ruleMsg=t?{eventId,text:t}:null;const m=document.querySelector('#rule-notification-message');if(m){m.textContent=t||'';m.hidden=!t;}};
 const findRule=(eventId,kind)=>[...document.querySelectorAll('input[data-rule-kind]')].find(i=>i.dataset.ruleEvent===eventId&&i.dataset.ruleKind===kind);
 const ruleBadge=r=>r.configured?(r.enabled?'有効':'無効'):'未設定（OFF）';
 const paintRule=(i,r)=>{i.checked=r.enabled;const b=i.closest('[data-notification-rule]')?.querySelector('.badge');if(b)b.textContent=ruleBadge(r);};
 async function saveRule(input,rule,ctx){
  const eventId=input.dataset.ruleEvent,kind=input.dataset.ruleKind,key=eventId+'/'+kind,want=input.checked;
  if(!rule||!RULE_ROUTE[kind]||st.saving.has('rule/'+key))return;
  const before={configured:rule.configured,enabled:rule.enabled,version:rule.version};
  st.saving.add('rule/'+key);input.disabled=true;setRuleMsg(eventId,'');
  const r=await api('/api/ui/events/'+encodeURIComponent(eventId)+'/notifications/rules/'+RULE_ROUTE[kind],{enabled:want,expectedVersion:before.version});
  st.saving.delete('rule/'+key);
  const now=findRule(eventId,kind);
  if(r.status===401){ctx.unauthorized();return;}
  const ok=r.status===200&&keys(r.json,'enabled,version')&&typeof r.json.enabled==='boolean'&&Number.isInteger(r.json.version)&&r.json.version>=before.version&&r.json.version<=before.version+1&&(r.json.version>0||!r.json.enabled);
  if(ok&&r.json.enabled===want){
   Object.assign(rule,{enabled:r.json.enabled,version:r.json.version,configured:r.json.version>0});
   st.ruleSaved.set(key,{enabled:rule.enabled,version:rule.version,configured:rule.configured});
   if(now){paintRule(now,rule);now.disabled=false;}
   setRuleMsg(eventId,want?RULE_MSG.savedOn:RULE_MSG.saved);return;
  }
  Object.assign(rule,before);
  if(now){paintRule(now,before);now.disabled=false;}
  setRuleMsg(eventId,ok||r.status===200?RULE_MSG.shape:r.status===429?RULE_MSG.throttled:r.status===404?RULE_MSG.notFound:r.status===409?RULE_MSG.conflict:r.status===0?RULE_MSG.unknown:RULE_MSG.failed);
 }

 function bindPush(v,ctx){
  if(st.actor!==v.actorId){st.epoch++;st.actor=v.actorId;st.shown=false;st.cfg=null;st.local=null;st.bound=null;st.checking=true;st.msg='';}
  st.ctx=ctx;
  document.querySelector('#enable-push').onclick=enable;document.querySelector('#disable-push').onclick=disable;
  paint();
  if(!st.shown){st.shown=true;st.checking=true;paint();enter();}
 }
 // ---- 本人の通知オプトアウト（任意通知のPush・日次ダイジェスト）。POST /api/ui/notification-preferences {expectedVersion,manualPushOptedOut,dailyDigestOptedOut}。表示は既存の通知読取（manualPush／dailyDigest）を使い、新しいGETは増やさない。
 // 画面の「受け取る」は optedOut の反対。保存するまで下書き（st.prefDraft）として保持し、失敗しても下書きは消さない。日次ダイジェストは受信対象（dailyDigest が null でない管理者）だけに表示する。受信箱への配信は影響を受けない。 ----
 const PREF_MSG={
  saved:'通知の受け取り設定を保存しました。',
  throttled:'操作が多すぎます。しばらく待ってから、もう一度「保存」を押してください。まだ保存されていません。',
  conflict:'設定が他の操作で更新されています。まだ保存されていません。画面を開き直して最新の状態を確認し、もう一度操作してください。',
  failed:'保存できませんでした。入力は残してあります。時間をおいて、もう一度「保存」を押してください。',
  unknown:'通信できず、保存結果を確認できませんでした。入力は残してあります。もう一度「保存」を押してください（同じ内容の再実行は二重になりません）。',
  shape:'保存結果の形式を確認できませんでした。入力は残してあります。画面を開き直して最新の状態を確認してください。'
 };
 // 保存済み（サーバーの値）に、この画面で保存済みの新しい値と下書きを重ねた表示用の値。
 function prefView(v){
  let base={push:v.manualPush.optedOut,digest:v.dailyDigest?v.dailyDigest.optedOut:false,version:v.manualPush.version};
  const o=st.prefSaved;if(o&&o.actor===v.actorId&&o.version>base.version)base={push:o.push,digest:o.digest,version:o.version};
  const d=st.prefDraft;
  return {base,push:d&&d.actor===v.actorId?d.push:base.push,digest:d&&d.actor===v.actorId?d.digest:base.digest,draft:!!(d&&d.actor===v.actorId)};
 }
 function paintPref(v){
  const root=document.querySelector('#notification-preferences');if(!root)return;
  const p=prefView(v),busy=st.saving.has('pref');
  root.querySelector('#pref-manual-push').checked=!p.push;
  const dg=root.querySelector('#pref-daily-digest');if(dg)dg.checked=!p.digest;
  for(const el of root.querySelectorAll('input'))el.disabled=busy;
  root.querySelector('#save-notification-preferences').disabled=busy||!p.draft;
  const n=root.querySelector('#pref-state');n.textContent=p.draft?'未保存の変更があります。「保存」を押すまで反映されません。':'';n.hidden=!p.draft;
  const m=root.querySelector('#pref-message');m.textContent=st.prefMsg;m.hidden=!st.prefMsg;
 }
 function editPref(v){
  const root=document.querySelector('#notification-preferences'),cur=prefView(v);
  const push=!root.querySelector('#pref-manual-push').checked,dgEl=root.querySelector('#pref-daily-digest'),digest=dgEl?!dgEl.checked:cur.base.digest;
  st.prefDraft=push===cur.base.push&&digest===cur.base.digest?null:{actor:v.actorId,base:cur.base.version,push,digest};
  st.prefMsg='';paintPref(v);
 }
 async function savePref(v,ctx){
  const d=st.prefDraft;
  if(!d||d.actor!==v.actorId||st.saving.has('pref'))return;
  st.saving.add('pref');st.prefMsg='';paintPref(v);
  const r=await api('/api/ui/notification-preferences',{expectedVersion:d.base,manualPushOptedOut:d.push,dailyDigestOptedOut:d.digest});
  st.saving.delete('pref');
  if(r.status===401){ctx.unauthorized();return;}
  const j=r.json;
  const ok=r.status===200&&keys(j,'dailyDigest,manualPush')&&keys(j.manualPush,'optedOut,version')&&typeof j.manualPush.optedOut==='boolean'&&j.manualPush.optedOut===d.push&&j.manualPush.version===d.base+1&&(j.dailyDigest===null?!v.dailyDigest:keys(j.dailyDigest,'optedOut')&&typeof j.dailyDigest.optedOut==='boolean'&&!!v.dailyDigest&&j.dailyDigest.optedOut===d.digest);
  if(ok){
   st.prefSaved={actor:v.actorId,push:j.manualPush.optedOut,digest:j.dailyDigest?j.dailyDigest.optedOut:false,version:j.manualPush.version};
   v.manualPush={optedOut:j.manualPush.optedOut,version:j.manualPush.version};if(v.dailyDigest&&j.dailyDigest)v.dailyDigest={optedOut:j.dailyDigest.optedOut};
   st.prefDraft=null;st.prefMsg=PREF_MSG.saved;paintPref(v);return;
  }
  st.prefMsg=r.status===200?PREF_MSG.shape:r.status===429?PREF_MSG.throttled:r.status===409?PREF_MSG.conflict:r.status===0?PREF_MSG.unknown:PREF_MSG.failed;
  paintPref(v);
 }
 // 通知画面を離れたら、次に入ったときに読取し直す（定期再取得・イベント選択・フォーカス復帰では読み直さない）。進行中の操作の結果は画面へ適用しない。
 function leave(){st.prefDraft=null;st.prefSaved=null;st.prefMsg='';st.ruleSaved.clear();st.ruleMsg=null;st.epoch++;st.shown=false;st.ctx=null;st.cfg=null;st.local=null;st.bound=null;st.checking=true;st.msg='';}
 // ログアウト：サーバーのログアウトの前にブラウザー側の購読を解除する（2秒で打ち切り、失敗しても続行）。自動で再購読しない。
 async function signOut(){
  let timer;
  try{await Promise.race([drop(),new Promise(r=>{timer=setTimeout(r,2000);})]);}catch{/* 失敗しても続行 */}
  clearTimeout(timer);st.holds=false;leave();st.actor=null;
 }
 // ログイン成功後：購読が残っていれば（許可は求めない）release→unsubscribe。失敗しても続行。
 function afterLogin(){
  cleanup=(async()=>{try{if(!swOk())return;const {sub}=await localRead();if(!sub)return;try{const b=bodyOf(sub);if(b)await api('/api/ui/push/current/release',b);}catch{/* 続行 */}await sub.unsubscribe();}catch{/* 続行 */}})();
  return cleanup;
 }
 // セッション失効（401）：この画面が把握している購読があればブラウザー側から外す（サーバー側の行は次のログインのreleaseか失効整理で消える）。
 function sessionLost(){if(!st.holds)return;st.holds=false;leave();cleanup=drop().catch(()=>{});}
 function permission(){try{const supported=isSecureContext&&'serviceWorker'in navigator&&'PushManager'in window&&typeof Notification!=='undefined';const p=typeof Notification==='undefined'?'unsupported':Notification.permission;return{supported,state:['granted','denied','default'].includes(p)?p:'unsupported'};}catch{return{supported:false,state:'unsupported'};}}
 function render(v,ctx){const {app,esc,dateText,select}=ctx,device=permission(),value=v.selected,pv=prefView(v);
 if(value)for(const r of value.rules){const o=st.ruleSaved.get(value.id+'/'+r.kind);if(o&&o.version>r.version)Object.assign(r,o);}
 app.innerHTML=`<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / この端末の通知設定</div><section class="panel notification-device" id="push-device"><h1>通知管理</h1><h2>通知許可設定</h2><p>ブラウザーAPI：${device.supported?'対応':'非対応'} / 実際の通知許可：<strong id="browser-notification-permission">${({granted:'許可済み',denied:'拒否',default:'未確認（未選択）',unsupported:'非対応'})[device.state]}</strong></p><p>このブラウザーの購読・本人への紐付け：<strong id="push-binding">確認しています</strong></p><div class="actions"><button id="enable-push" class="primary" disabled>このブラウザーの通知を有効にする</button><button id="disable-push" disabled>このブラウザーの通知を解除</button></div><p id="push-message" class="tiny muted" role="status" aria-live="polite" hidden></p><p class="tiny muted">「有効にする」を押したときだけ、ブラウザーの許可確認と登録を行います。ページを開くだけでは許可を要求しません。登録済みでも配信可能とは限りません。</p><p id="push-denied" class="notice" hidden>通知が拒否されています。必要な場合はブラウザー／OSの設定（サイトの通知を許可に戻す）を確認してください。通知なしでも通常利用できます。</p><details open><summary>スマートフォンでの利用</summary><p>iPhone/iPadは対応OSでホーム画面に追加し、追加したWebアプリを起動してから通知を有効にします。Androidは対応ブラウザーを使用します。</p><p>通知は端末・ブラウザー別です。管理者の設定では端末の許可を強制できません。拒否・非対応でも通常利用できます。</p></details><p class="tiny muted">配信遅延・未達があり、端末到達時刻は保証されません。</p></section></div><section class="panel" id="notification-preferences"><h2>通知の受け取り設定</h2><p class="tiny muted">本人の設定です。チェックを外した通知は、あなたへは送られません。メッセージボックス（受信箱）への配信には影響しません。</p><label class="inline"><input type="checkbox" id="pref-manual-push" ${pv.push?'':'checked'} ${st.saving.has('pref')?'disabled':''}><span>管理者からの任意通知をPushで受け取る</span></label>${v.dailyDigest?`<label class="inline"><input type="checkbox" id="pref-daily-digest" ${pv.digest?'':'checked'} ${st.saving.has('pref')?'disabled':''}><span>日次ダイジェスト（管理者向けのメール）を受け取る</span></label>`:''}<div class="actions"><button id="save-notification-preferences" class="primary" ${pv.draft&&!st.saving.has('pref')?'':'disabled'}>保存</button></div><p id="pref-state" class="tiny muted" role="status" aria-live="polite" ${pv.draft?'':'hidden'}>${pv.draft?'未保存の変更があります。「保存」を押すまで反映されません。':''}</p><p id="pref-message" class="tiny muted" role="status" aria-live="polite" ${st.prefMsg?'':'hidden'}>${esc(st.prefMsg)}</p><p class="tiny muted">保存しても、Pushの到達やメールの送信を保証するものではありません。メールは送信設定がある場合だけ送られます。</p></section><section class="panel notification-definitions" data-actor="${esc(v.actorId)}"><h2>通知事項の定義</h2><p class="tiny muted">通知許可はこの端末の設定、通知事項はイベント管理者が定義する内容です。既存メール通知は置き換えません。</p><ul><li>開催通知：開場日時があれば開場、なければ開始の120分前</li><li>準備通知：直前パートの実開始時。直前パートがない場合は準備開始の10分前</li><li>管理者からの任意通知：参加登録者のメッセージボックスへ</li></ul><h2>本人のイベント別開始通知</h2><p>閲覧できる曲・進行・開場の実開始を知らせる本人設定です。参加登録や端末の通知許可とは別で、既定はOFFです。ONにした後の実開始から、通知を送ります（過去の開始は送りません）。</p><label>イベント<select id="notification-event"><option value="">イベントを選択</option>${v.events.map(e=>`<option value="${esc(e.id)}" ${value?.id===e.id?'selected':''}>${esc(e.title)}</option>`).join('')}</select></label>${v.events.length?'':'<p id="notification-empty">閲覧できるイベントはありません。</p>'}<div id="notification-selection">${value?`<article class="notification-event-definition"><h3>${esc(value.title)}</h3>${value.rules.map(r=>`<p data-notification-rule="${r.kind}"><strong>${r.kind==='OpeningReminder'?'開催通知':'曲準備通知'}</strong> <span class="badge">${ruleBadge(r)}</span>${value.canManage?` <label class="inline"><input type="checkbox" data-rule-event="${esc(value.id)}" data-rule-kind="${r.kind}" ${r.enabled?'checked':''} ${st.saving.has('rule/'+value.id+'/'+r.kind)?'disabled':''}><span>${RULE_NAME[r.kind]}をONにする</span></label>`:''}</p>`).join('')}<p class="tiny muted">上は保存済み管理ルールの有効状態です。配信・予約の稼働確認ではありません。</p>${value.canManage?`<p id="rule-notification-message" class="tiny muted" role="status" aria-live="polite" ${st.ruleMsg?.eventId===value.id?'':'hidden'}>${st.ruleMsg?.eventId===value.id?esc(st.ruleMsg.text):''}</p><p class="tiny muted" id="rule-notification-note">チェックを切り替えると、このイベントのルールとして保存します（保存中は操作できません）。ONにした時点以降の予定だけが対象で、過去の予定は送りません。Push通知は、予約に基づき、端末の登録とサーバーの送信設定がある場合だけ送られます。到達は保証されません。</p>`:''}<h3>本人の開始通知</h3>${value.parts.map(p=>`<label class="inline" data-notification-part="${esc(p.id)}"><input type="checkbox" data-start-event="${esc(value.id)}" data-start-part="${esc(p.id)}" ${p.enabled?'checked':''} ${st.saving.has(value.id+'/'+p.id)?'disabled':''}><span>${esc(p.title)} <small>${esc(dateText(p.start))}（予定） / ${p.enabled?'ON':'OFF'}</small></span></label>`).join('')||'<p>開始通知の対象パートはありません。</p>'}<p id="start-notification-message" class="tiny muted" role="status" aria-live="polite" ${st.startMsg?.eventId===value.id?'':'hidden'}>${st.startMsg?.eventId===value.id?esc(st.startMsg.text):''}</p><p class="tiny muted">チェックを切り替えると、本人の設定として保存します（保存中は操作できません）。ONにした後の実開始から、通知を送ります（過去の開始は送りません）。実開始の記録から5分以内に、端末の登録とサーバーの送信設定がある場合だけPush通知を送ります。保存は送信を意味せず、到達は保証されません。予定時刻の表示は実開始・送信実績ではありません。</p></article>`:'<p>イベントを選択すると本人の保存済み設定を表示します。</p>'}</div></section>`;
 app.querySelector('#notification-event').onchange=e=>select(e.target.value||null);
 const box=app.querySelector('#notification-selection');if(box)box.onchange=e=>{const i=e.target;if(i?.matches?.('input[data-start-part]'))saveStart(i,value?.parts.find(p=>p.id===i.dataset.startPart),ctx);else if(i?.matches?.('input[data-rule-kind]')&&value?.canManage)saveRule(i,value.rules.find(r=>r.kind===i.dataset.ruleKind),ctx);};
 const pr=app.querySelector('#notification-preferences');pr.onchange=()=>editPref(v);pr.querySelector('#save-notification-preferences').onclick=()=>savePref(v,ctx);
 bindPush(v,ctx);
 }
 // ---- Push通知のすすめ（1日1回）。ログイン後の通常の読込（ページ全体の再読込）のあと、この端末でPushが有効でないときだけ、案内を1つ出す。 ----
 // 有効でない＝端末の許可が granted でない、または購読がない、またはサーバー側で未登録。対応していないブラウザー・状態を確認できないとき（通信失敗など）は出さない。
 // 日付（日本時間）だけを localStorage に残して1日1回にする。個人情報・購読情報は残さない。通知の設定画面を開いているときは出さない。
 const NUDGE_KEY='sem-push-nudge-day';
 const jstDay=()=>new Date(Date.now()+9*3600*1000).toISOString().slice(0,10);
 async function nudge(){
  try{
   if(document.querySelector('#push-nudge'))return;
   if(['#/notifications/manage','#/account/notifications'].includes(location.hash))return;
   const d=permission();if(!d.supported)return;
   const day=jstDay();if(localStorage.getItem(NUDGE_KEY)===day)return;
   const cfg=await config();if(cfg.status!==200||!cfg.available)return; // サイトでPushが使えない・確認できないときは出さない
   if(d.state==='granted'){
    if(!swOk())return;
    const {sub}=await localRead();
    if(sub){const b=bodyOf(sub);if(!b)return;const r=await api('/api/ui/push/current/status',b);if(r.status!==200||!r.json)return;if(r.json.state==='bound')return;}
   }
   if(document.querySelector('#push-nudge')||localStorage.getItem(NUDGE_KEY)===day)return;
   localStorage.setItem(NUDGE_KEY,day);
   const box=document.createElement('section');box.id='push-nudge';box.setAttribute('role','region');box.setAttribute('aria-label','Push通知のおすすめ');
   box.setAttribute('style','position:fixed;left:12px;right:12px;bottom:12px;z-index:50;max-width:480px;margin:0 auto;padding:14px 16px;background:#fff;color:#222;border:1px solid #999;border-radius:8px;box-shadow:0 4px 16px rgba(0,0,0,.25)');
   const p=document.createElement('p');p.style.margin='0 0 10px';
   p.textContent=d.state==='denied'?'この端末では通知がブラウザーでブロックされています。開催や曲の準備をお知らせするPush通知を使うには、ブラウザーの設定で通知を許可してから、通知の設定を開いてください。':'開催や曲の準備をお知らせするPush通知を、この端末で有効にしませんか。通知の設定から、いつでも切り替えられます。';
   const row=document.createElement('div');row.style.display='flex';row.style.gap='8px';row.style.justifyContent='flex-end';
   const open=document.createElement('button');open.type='button';open.id='push-nudge-open';open.className='primary';open.textContent='通知の設定を開く';open.onclick=()=>{box.remove();location.hash='#/notifications/manage';};
   const later=document.createElement('button');later.type='button';later.id='push-nudge-later';later.textContent='あとで';later.onclick=()=>box.remove();
   row.append(later,open);box.append(p,row);document.body.append(box);
  }catch{/* 出せないときは何も出さない */}
 }
 return Object.freeze({valid,render,permission,leave,signOut,afterLogin,sessionLost,nudge});
})();
