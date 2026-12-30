'use strict';
// 通知管理の表示と、この端末（現在のブラウザー）のPush購読の操作（WP24 PR④）。本人の開始通知（パートごとON/OFF）の保存は saveStart（WP24 PR⑤）、管理者のイベント別ルール（開催通知・準備通知）の保存は saveRule（WP25 PR⑦）だけが行う。
// 許可要求（Notification.requestPermission）・Service Worker登録・購読の生成（pushManager.subscribe）は「このブラウザーの通知を有効にする」を押した処理（enable）だけが呼ぶ。
// 画面を開く・イベント選択・7.5秒の自動再取得・ログインでは呼ばない（購読の「読取」だけ、画面に入った時と操作直後に1回：getRegistration→getSubscription→購読があればPOST status）。
// 状態はこのスクリプトのメモリだけ（localStorage等・console・DOMへ endpoint／鍵を残さない）。端末別テストは押した端末へ固定のテスト通知をサーバーが1回送るだけ（T40 PR-4）。Push送信はサーバー側（WP25）で、端末登録とサーバーの送信設定がある場合だけ行われ、到達は保証されない。
window.SemNotificationView=(()=>{
 const keys=(v,s)=>v&&Object.keys(v).sort().join(',')===s;
 const id=v=>typeof v==='string'&&v.length>0&&v.length<=128;
 const text=v=>typeof v==='string'&&v.length<=2000;
 const prefValid=v=>keys(v.manualPush,'optedOut,version')&&typeof v.manualPush.optedOut==='boolean'&&Number.isInteger(v.manualPush.version)&&v.manualPush.version>=0&&(v.dailyDigest===null||keys(v.dailyDigest,'optedOut')&&typeof v.dailyDigest.optedOut==='boolean');
 const valid=v=>keys(v,'actorId,dailyDigest,events,manualMail,manualPush,selected,siteName')&&typeof v.manualMail==='boolean'&&prefValid(v)&&id(v.actorId)&&text(v.siteName)&&Array.isArray(v.events)&&v.events.length<=4096&&new Set(v.events.map(e=>e?.id)).size===v.events.length&&v.events.every(e=>keys(e,'id,title')&&id(e.id)&&text(e.title))&&(v.selected===null||keys(v.selected,'canManage,id,parts,rules,title')&&id(v.selected.id)&&text(v.selected.title)&&v.events.some(e=>e.id===v.selected.id&&e.title===v.selected.title)&&typeof v.selected.canManage==='boolean'&&Array.isArray(v.selected.parts)&&v.selected.parts.length<=4097&&new Set(v.selected.parts.map(p=>p?.id)).size===v.selected.parts.length&&v.selected.parts.every(p=>keys(p,'enabled,id,kind,start,title')&&id(p.id)&&['Song','Transition','Opening'].includes(p.kind)&&text(p.title)&&typeof p.start==='string'&&Number.isFinite(Date.parse(p.start))&&typeof p.enabled==='boolean')&&Array.isArray(v.selected.rules)&&v.selected.rules.length===2&&new Set(v.selected.rules.map(r=>r?.kind)).size===2&&v.selected.rules.every(r=>keys(r,'configured,enabled,kind,leadMinutes,version')&&['OpeningReminder','SongPreparation'].includes(r.kind)&&(r.leadMinutes===null||Number.isInteger(r.leadMinutes)&&r.leadMinutes>=1&&r.leadMinutes<=1440)&&typeof r.configured==='boolean'&&typeof r.enabled==='boolean'&&Number.isInteger(r.version)&&r.version>=0&&(r.configured||(!r.enabled&&r.version===0))));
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
 const newDev=()=>({state:'loading',list:[],limit:0,msg:'',confirm:null,busy:false,focus:null,tests:new Map()});
 const st={dev:newDev(),saving:new Set(),prefDraft:null,prefSaved:null,prefMsg:'',startMsg:null,ruleMsg:null,ruleSaved:new Map(),actor:null,ctx:null,epoch:0,shown:false,busy:false,holds:false,cfg:null,local:null,bound:null,checking:true,msg:''};
 let cleanup=Promise.resolve();
 const sleep=ms=>new Promise(r=>setTimeout(r,ms));
 const swOk=()=>{try{return isSecureContext&&'serviceWorker'in navigator&&'PushManager'in window;}catch{return false;}};
 const b64u=buf=>btoa(String.fromCharCode(...new Uint8Array(buf))).replace(/\+/g,'-').replace(/\//g,'_').replace(/=+$/,'');
 const fromB64u=t=>{if(typeof t!=='string'||!/^[A-Za-z0-9_-]{1,200}$/.test(t))return null;try{const b=atob(t.replace(/-/g,'+').replace(/_/g,'/')+'='.repeat((4-t.length%4)%4));return Uint8Array.from(b,c=>c.charCodeAt(0));}catch{return null;}};
 const same=(a,b)=>!!a&&!!b&&a.byteLength===b.byteLength&&new Uint8Array(a).every((x,i)=>x===new Uint8Array(b)[i]);
 const bodyOf=sub=>{const p=sub.getKey('p256dh'),a=sub.getKey('auth');return p&&a&&typeof sub.endpoint==='string'?{endpoint:sub.endpoint,p256dh:b64u(p),auth:b64u(a)}:null;};
 async function api(path,body,limit=4096){
  try{
   const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
   if(c.status===401)return {status:401};
   if(!c.ok)return {status:0};
   const token=(await c.json()).token;if(typeof token!=='string')return {status:0};
   const r=await fetch(path,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(body)});
   let json=null;try{const t=await r.text();if(t.length<=limit)json=JSON.parse(t);}catch{json=null;}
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
  st.msg=msg;paint();await readState(true);await loadDevices();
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
  st.msg=msg;paint();await readState(true);await loadDevices();
 }
 // ---- 通知を受け取る端末（T40 PR-4）。一覧 GET /api/ui/push/devices・個別解除 POST …/devices/remove・他端末の一括解除 POST …/devices/remove-others・端末別テスト送信 POST …/devices/test。
 // 一覧の読取は区画を表示したときと、解除・テストの直後だけ（7.5秒の自動再取得・Push推奨の案内からは呼ばない）。応答に endpoint・鍵・SessionHash は無い。表示は textContent だけで、端末Idは関数の変数だけに持ちDOM属性へ出さない。
 // 解除・テストの結果は固定語で出し、成功と確認できないもの（通信断・結果不明）を成功にしない。テスト送信はサーバーが固定のテスト文をこの端末へ1回送るだけで、ローカルで通知は作らない。到達・表示は保証しない。
 const DEV_SERVICE={fcm:'Chrome・Edge・Android など',mozilla:'Firefox',apple:'Safari（iPhone・iPad・Mac）',unknown:'不明'};
 const DEV_ID=/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
 const DEV_MSG={
  loading:'端末の一覧を読み込んでいます。',
  empty:'通知を受け取る端末はありません。',
  loadFailed:'端末の一覧を読み込めませんでした。時間をおいて、もう一度お試しください。',
  removed:'端末の通知を解除しました。',
  removeUnknown:'通信できず、解除できたかを確認できませんでした。一覧を確認してから、必要ならもう一度操作してください。',
  removeFailed:'解除できませんでした。時間をおいて、もう一度お試しください。',
  throttled:'操作が多すぎます。しばらく待ってからお試しください。',
  none:'解除する端末はありません。'
 };
 const TEST_MSG={
  accepted:'送信を受け付けました。この端末に「テスト通知です」と表示されるか確認してください。「SEMからの通知があります」と表示された場合も受信できています（その端末の通知の仕組みが古い版のため）。何も出ない場合は、端末の通知設定を確認してください。表示・到達は保証されません。',
  gone:'この端末の登録は無効になったため、一覧から削除しました。',
  retry:'Pushサービスが一時的に受け付けませんでした。時間をおいて、もう一度お試しください。',
  failed:'この端末へは送れませんでした。その端末で通知を一度解除し、もう一度有効にしてください。',
  'not-configured':'サーバーのPush送信設定がありません。管理者に連絡してください（送信していません）。',
  sending:'前回の送信の結果を確認できませんでした。「結果を確認」を押すと、同じ送信の結果を確認します（自動では送り直しません）。',
  unknown:'通信できず、送信できたかを確認できませんでした。「結果を確認」を押すと、同じ送信の結果を確認します（二重には送りません）。',
  badRequest:'送信できませんでした。画面を開き直して、もう一度お試しください。',
  device:'この端末は一覧に見つかりません。一覧を更新しました。',
  inactive:'この端末のログインは終了しているため、通知は届きません（送信していません）。',
  operation:'前の送信の記録と重なったため送っていません。もう一度「テスト通知を送る」を押してください。',
  cooldown:'同じ端末へは、1分ほど待ってからお試しください（送信していません）。',
  throttled:'テスト送信の回数が上限に達しました。しばらく待ってからお試しください（送信していません）。'
 };
 const TEST_RESULT=new Set(['accepted','gone','retry','failed','not-configured','sending']);
 const newOp=()=>[...crypto.getRandomValues(new Uint8Array(16))].map(b=>b.toString(16).padStart(2,'0')).join('');
 function devicesOf(j){
  if(!keys(j,'devices,limit')||!Number.isInteger(j.limit)||j.limit<1||j.limit>100||!Array.isArray(j.devices)||j.devices.length>j.limit)return null;
  const ids=new Set();
  for(const x of j.devices){
   if(!keys(x,'active,current,id,registeredAt,service')||typeof x.id!=='string'||!DEV_ID.test(x.id)||ids.has(x.id)||typeof x.active!=='boolean'||typeof x.current!=='boolean'||!Object.hasOwn(DEV_SERVICE,x.service)||!(x.registeredAt===null||typeof x.registeredAt==='string'&&x.registeredAt.length<=40&&Number.isFinite(Date.parse(x.registeredAt))))return null;
   ids.add(x.id);
  }
  return j.devices.filter(x=>x.current).length<=1?{list:j.devices.map(x=>({id:x.id,current:x.current,service:x.service,registeredAt:x.registeredAt,active:x.active})),limit:j.limit}:null;
 }
 async function loadDevices(){
  const e=st.epoch,d=st.dev;
  if(d.state!=='ok'){d.state='loading';paintDevices();}
  let r;
  try{
   const res=await fetch('/api/ui/push/devices',{cache:'no-store',credentials:'same-origin'});
   if(res.status===401)r={status:401};
   else{let j=null;try{const t=await res.text();if(res.ok&&t.length<=16384)j=JSON.parse(t);}catch{j=null;}r={status:res.status,json:j};}
  }catch{r={status:0};}
  if(e!==st.epoch)return;
  if(r.status===401){st.ctx?.unauthorized();return;}
  const v=r.status===200?devicesOf(r.json):null;
  if(v){d.state='ok';d.list=v.list;d.limit=v.limit;for(const k of [...d.tests.keys()])if(!v.list.some(x=>x.id===k))d.tests.delete(k);}
  else{d.state='error';d.list=[];}
  paintDevices();
 }
 const setDevMsg=t=>{st.dev.msg=t||'';const m=document.querySelector('#push-devices-message');if(m){m.textContent=st.dev.msg;m.hidden=!st.dev.msg;}};
 // 古い Service Worker が残る端末向け（Q71＝B）：テストを新しく押したときだけ、送信の前に Service Worker の更新確認を1回（失敗・遅延しても送信は止めない）。
 async function refreshWorker(){
  if(!swOk())return;
  try{
   const {reg}=await Promise.race([localRead(),sleep(3000).then(()=>({reg:null}))]);
   if(reg&&typeof reg.update==='function')await Promise.race([reg.update(),sleep(3000)]);
  }catch{/* 更新確認の失敗では送信を止めない */}
 }
 async function removeOne(x){
  const d=st.dev;if(d.busy||st.busy)return;
  const e=st.epoch;d.busy=true;d.confirm=null;setDevMsg('');paintDevices();
  let msg='';
  if(x.current&&st.local===true){
   // このブラウザーの行は、既存の「解除」（unregister→unsubscribe）と同じ処理へ渡す。
   d.busy=false;await disable();
   if(e!==st.epoch)return;
   setDevMsg(st.msg);return;
  }else{
   const r=await api('/api/ui/push/devices/remove',{id:x.id});
   if(e!==st.epoch)return;
   if(r.status===401){st.ctx?.unauthorized();return;}
   msg=r.status===200&&keys(r.json,'state')&&r.json.state==='unbound'?DEV_MSG.removed:r.status===429?DEV_MSG.throttled:r.status===400?DEV_MSG.removeFailed:DEV_MSG.removeUnknown;
   if(x.current){await readState(true);if(e!==st.epoch)return;}
  }
  d.busy=false;setDevMsg(msg);await loadDevices();
 }
 async function removeOthers(){
  const d=st.dev;if(d.busy||st.busy)return;
  const e=st.epoch;d.busy=true;d.confirm=null;setDevMsg('');paintDevices();
  const r=await api('/api/ui/push/devices/remove-others',{});
  if(e!==st.epoch)return;
  if(r.status===401){st.ctx?.unauthorized();return;}
  const ok=r.status===200&&keys(r.json,'removed')&&Number.isInteger(r.json.removed)&&r.json.removed>=0&&r.json.removed<=100;
  d.busy=false;
  setDevMsg(ok?(r.json.removed===0?DEV_MSG.none:r.json.removed+'件の端末の通知を解除しました。'):r.status===429?DEV_MSG.throttled:r.status===400?DEV_MSG.removeFailed:DEV_MSG.removeUnknown);
  await loadDevices();
 }
 // テスト送信：押すたびに新しい operationId。通信断・結果不明（sending）だけ同じ operationId で「結果を確認」できる。retry は送信を試みた結果なので、次に押すと新しい送信になる。
 async function runTest(x){
  const d=st.dev,prev=d.tests.get(x.id)||{};
  if(d.busy||prev.busy||!x.active)return;
  const e=st.epoch,resume=prev.pending===true&&typeof prev.op==='string',t={op:resume?prev.op:newOp(),busy:true,pending:false,msg:''};
  d.tests.set(x.id,t);paintDevices();
  if(!resume){await refreshWorker();if(e!==st.epoch)return;}
  const r=await api('/api/ui/push/devices/test',{operationId:t.op,id:x.id});
  if(e!==st.epoch)return;
  if(r.status===401){st.ctx?.unauthorized();return;}
  t.busy=false;
  let reload=true,gone=false;
  const code=r.json&&typeof r.json.code==='string'?r.json.code:'';
  if(r.status===200&&keys(r.json,'result')&&TEST_RESULT.has(r.json.result)){t.msg=TEST_MSG[r.json.result];if(r.json.result==='sending'){t.pending=true;reload=false;}gone=r.json.result==='gone';}
  else if(r.status===400)t.msg=TEST_MSG.badRequest;
  else if(r.status===409)t.msg=code==='inactive'?TEST_MSG.inactive:code==='operationId'?TEST_MSG.operation:TEST_MSG.device;
  else if(r.status===429)t.msg=code==='cooldown'?TEST_MSG.cooldown:TEST_MSG.throttled;
  else{t.msg=TEST_MSG.unknown;t.pending=true;reload=false;}
  paintDevices();
  if(reload){await loadDevices();if(e!==st.epoch)return;if(gone&&x.current)await readState(true);}
 }
 function paintDevices(){
  const root=document.querySelector('#push-devices');if(!root)return;
  const d=st.dev,ul=root.querySelector('#push-device-body'),stat=root.querySelector('#push-devices-status');
  const mk=(tag,txt,cls)=>{const n=document.createElement(tag);if(txt)n.textContent=txt;if(cls)n.className=cls;return n;};
  const btn=(txt,attr,off,fn)=>{const b=mk('button',txt);b.type='button';b.setAttribute(attr,'');b.disabled=!!off;b.onclick=fn;return b;};
  const note=d.state==='loading'?DEV_MSG.loading:d.state==='error'?DEV_MSG.loadFailed:d.list.length?'':DEV_MSG.empty;
  stat.textContent=note;stat.hidden=!note;
  ul.replaceChildren();
  let focus=null;
  for(const x of d.list){
   const li=mk('tr');li.setAttribute('data-push-device','');const tdName=mk('td'),tdAt=mk('td'),tdState=mk('td'),tdOp=mk('td');li.append(tdName,tdAt,tdState,tdOp);if(x.current)li.setAttribute('data-current','true');
   if(x.current)tdName.append(mk('strong','このブラウザー'),' ');
   tdName.append(DEV_SERVICE[x.service]);
   tdAt.append('登録：'+(x.registeredAt?st.ctx.dateText(x.registeredAt):'不明'));
   tdState.append(mk('span',x.active?'通知を受け取れる状態':'このログインは終了しています（通知は届きません）','badge'));
   const t=d.tests.get(x.id)||{},off=d.busy||st.busy;
   const row=mk('div','','actions');
   if(d.confirm?.kind==='one'&&d.confirm.id===x.id){
    row.append(mk('span',x.current?'このブラウザーの通知を解除します。よろしいですか。':'この端末の通知を解除します。その端末でもう一度有効にすれば、再び受け取れます。よろしいですか。','tiny muted'));
    const ok=btn('解除する','data-push-remove-confirm',off,()=>removeOne(x)),no=btn('やめる','data-push-remove-cancel',false,()=>{d.confirm=null;paintDevices();});
    row.append(ok,no);if(d.focus==='cancel')focus=no;
   }else{
    {const tb=btn(t.pending?'結果を確認':'テスト通知を送る','data-push-test',!x.active||off||t.busy,()=>runTest(x));tb.setAttribute('data-unlisted','');row.append(tb);}
    row.append(btn('解除','data-push-remove',off||t.busy,()=>{d.confirm={kind:'one',id:x.id};d.focus='cancel';paintDevices();}));
   }
   tdOp.append(row);
   if(t.busy)tdOp.append(mk('p',t.pending?'同じ送信の結果を確認しています。':'送信しています。','tiny muted'));
   else if(t.msg){const p=mk('p',t.msg,'tiny muted');p.setAttribute('role','status');p.setAttribute('data-push-test-message','');tdOp.append(p);}
   ul.append(li);
  }
  const others=d.list.filter(x=>!x.current).length,box=root.querySelector('#push-others-confirm'),ob=root.querySelector('#push-remove-others');
  ob.disabled=d.busy||st.busy||d.state!=='ok'||!others;ob.onclick=()=>{d.confirm={kind:'others'};d.focus='cancel';paintDevices();};
  box.replaceChildren();box.hidden=!(d.confirm?.kind==='others'&&others);
  if(!box.hidden){
   box.append(mk('span',others+'件の端末の通知を解除します。このブラウザーは解除しません。よろしいですか。','tiny muted'));
   const ok=btn('解除する','data-push-remove-others-confirm',d.busy||st.busy,removeOthers),no=btn('やめる','data-push-remove-others-cancel',false,()=>{d.confirm=null;paintDevices();});
   box.append(ok,no);if(d.focus==='cancel')focus=no;
  }
  const m=root.querySelector('#push-devices-message');m.textContent=d.msg;m.hidden=!d.msg;
  if(focus){d.focus=null;focus.focus();}
 }
 // ---- 本人のイベント別開始通知（WP24 PR⑤）。POST /api/ui/events/{id}/notifications/starts/{rowId} {enabled}。表示は既存の通知読取（parts[].enabled）を使い、新しいGETは増やさない。 ----
 const START_MSG={
  bulkDone:{All:'全曲の開始通知をONにしました。',Mine:'あなたが演奏者の曲だけONにし、ほかの曲はOFFにしました。'},
  individual:'下の曲ごとのチェックで、通知する曲を指定してください。',
  throttled:'操作が多すぎます。しばらく待ってからお試しください。',
  notFound:'通知の対象が見つかりません。画面を開き直して最新の状態を確認してください。',
  conflict:'他の操作と重なったため保存できませんでした。表示を元に戻しました。もう一度お試しください。',
  failed:'保存できませんでした。表示を元に戻しました。時間をおいて再度お試しください。',
  unknown:'通信できず、保存結果を確認できませんでした。表示を元に戻しました。'
 };
 const setStartMsg=(eventId,t)=>{st.startMsg=t?{eventId,text:t}:null;const m=document.querySelector('#start-notification-message');if(m){m.textContent=t||'';m.hidden=!t;}};
 const findStart=(eventId,partId)=>[...document.querySelectorAll('input[data-start-part]')].find(i=>i.dataset.startEvent===eventId&&i.dataset.startPart===partId);
 const paintStart=(i,on)=>{i.checked=on;const l=i.closest('[data-notification-part]')?.querySelector('span');if(l)l.textContent=on?'ON':'OFF';};
 async function saveBulk(btn,value,ctx){
  const eventId=value.id,mode=btn.dataset.startBulkMode;
  if(mode==='Individual'){setStartMsg(eventId,START_MSG.individual);document.querySelector('input[data-start-part]')?.focus();return;}
  if(st.saving.has(eventId+'/*'))return;
  const bar=document.querySelector('#start-bulk');const lock=v=>{bar?.querySelectorAll('button').forEach(b=>{b.disabled=v;});document.querySelectorAll('input[data-start-part]').forEach(i=>{i.disabled=v||st.saving.has(i.dataset.startEvent+'/'+i.dataset.startPart);});};
  st.saving.add(eventId+'/*');lock(true);setStartMsg(eventId,'');
  const r=await api('/api/ui/events/'+encodeURIComponent(eventId)+'/notifications/starts',{mode},262144);
  st.saving.delete(eventId+'/*');lock(false);
  if(r.status===401){ctx.unauthorized();return;}
  const ok=r.status===200&&keys(r.json,'mode,parts')&&r.json.mode===mode&&Array.isArray(r.json.parts)&&r.json.parts.every(p=>keys(p,'enabled,id')&&typeof p.enabled==='boolean'&&typeof p.id==='string');
  if(ok){for(const p of r.json.parts){const part=value.parts.find(x=>x.id===p.id);if(part)part.enabled=p.enabled;const i=findStart(eventId,p.id);if(i)paintStart(i,p.enabled);}setStartMsg(eventId,START_MSG.bulkDone[mode]);return;}
  setStartMsg(eventId,r.status===429?START_MSG.throttled:r.status===404?START_MSG.notFound:r.status===0?START_MSG.unknown:START_MSG.failed);
 }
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
  setStartMsg(eventId,r.status===429?START_MSG.throttled:r.status===404?START_MSG.notFound:r.status===409?START_MSG.conflict:r.status===0?START_MSG.unknown:START_MSG.failed);if(r.status===409)st.ctx?.reload?.();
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
 const paintRule=(i,r)=>{i.checked=r.enabled;const li=document.querySelector('input[data-rule-lead-kind="'+i.dataset.ruleKind+'"]'),lb=document.querySelector('button[data-rule-lead-save="'+i.dataset.ruleKind+'"]');if(li)li.disabled=!r.enabled;if(lb)lb.disabled=!r.enabled;const b=i.closest('[data-notification-rule]')?.querySelector('.badge');if(b)b.textContent=ruleBadge(r);};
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
   st.ruleSaved.set(key,{enabled:rule.enabled,version:rule.version,configured:rule.configured,leadMinutes:rule.leadMinutes});
   if(now){paintRule(now,rule);now.disabled=false;}
   setRuleMsg(eventId,want?RULE_MSG.savedOn:RULE_MSG.saved);return;
  }
  Object.assign(rule,before);
  if(now){paintRule(now,before);now.disabled=false;}
  setRuleMsg(eventId,ok||r.status===200?RULE_MSG.shape:r.status===429?RULE_MSG.throttled:r.status===404?RULE_MSG.notFound:r.status===409?RULE_MSG.conflict:r.status===0?RULE_MSG.unknown:RULE_MSG.failed);
  /* 画面は一定間隔では更新しない（イベント詳細だけ）ので、版が重なったときは最新を取り直す */if(r.status===409)st.ctx?.reload?.();
 }

 // ---- イベントごとの「何分前」（QNT8）。POST …/rules/{kind} に leadMinutes（1〜1440の整数）を足して送る。空欄＝サービスの既定（開催120分・準備10分）のまま。 ----
 const LEAD_DEFAULT={OpeningReminder:120,SongPreparation:10};
 const leadText=r=>r.leadMinutes===null?'既定（'+LEAD_DEFAULT[r.kind]+'分前）':r.leadMinutes+'分前';
 const leadHtml=(value,r,esc)=>{
  if(!value.canManage)return ` <span class="tiny muted">送る時刻：${leadText(r)}</span>`;
  const sid=esc(value.id),dis=!r.enabled||st.saving.has('rule/'+value.id+'/'+r.kind)?' disabled':'';
  return ` <label class="inline"><span>何分前に送る</span> <input type="number" min="1" max="1440" step="1" inputmode="numeric" data-rule-lead-event="${sid}" data-rule-lead-kind="${r.kind}" value="${r.leadMinutes===null?'':r.leadMinutes}" placeholder="${LEAD_DEFAULT[r.kind]}"${dis}> 分前</label> <button type="button" data-rule-lead-save="${r.kind}"${dis}>何分前を保存</button><span class="tiny muted"> 空欄で保存すると既定（${LEAD_DEFAULT[r.kind]}分前）に戻ります。1〜1440分。通知がONのときだけ変えられます。</span>`;};
 async function saveLead(btn,rule,ctx){
  const eventId=btn.closest('[data-notification-rule]')?.querySelector('input[data-rule-lead-event]')?.dataset.ruleLeadEvent,kind=rule?.kind,key=eventId+'/'+kind;
  const input=[...document.querySelectorAll('input[data-rule-lead-kind]')].find(i=>i.dataset.ruleLeadKind===kind&&i.dataset.ruleLeadEvent===eventId);
  if(!input||!rule||!RULE_ROUTE[kind]||st.saving.has('rule/'+key)||!rule.enabled)return;
  const raw=input.value.trim(),n=raw===''?null:Number(raw);
  if(n!==null&&(!Number.isInteger(n)||n<1||n>1440)){setRuleMsg(eventId,'何分前かは、1〜1440の整数で入れてください。');input.focus();return;}
  const before={enabled:rule.enabled,version:rule.version,configured:rule.configured,leadMinutes:rule.leadMinutes};
  st.saving.add('rule/'+key);input.disabled=true;btn.disabled=true;setRuleMsg(eventId,'');
  const r=await api('/api/ui/events/'+encodeURIComponent(eventId)+'/notifications/rules/'+RULE_ROUTE[kind],{enabled:before.enabled,expectedVersion:before.version,leadMinutes:n});
  st.saving.delete('rule/'+key);input.disabled=false;btn.disabled=false;
  if(r.status===401){ctx.unauthorized();return;}
  const ok=r.status===200&&keys(r.json,'enabled,leadMinutes,version')&&r.json.enabled===before.enabled&&r.json.leadMinutes===n&&Number.isInteger(r.json.version)&&r.json.version>=before.version&&r.json.version<=before.version+1;
  if(ok){Object.assign(rule,{version:r.json.version,leadMinutes:n,configured:true});st.ruleSaved.set(key,{enabled:rule.enabled,version:rule.version,configured:true,leadMinutes:n});setRuleMsg(eventId,n===null?'何分前を空にして、既定（'+LEAD_DEFAULT[kind]+'分前）に戻しました。':'何分前を保存しました（'+n+'分前）。これから先に予定された通知から反映します。');return;}
  input.value=before.leadMinutes===null?'':String(before.leadMinutes);
  setRuleMsg(eventId,r.status===200?RULE_MSG.shape:r.status===429?RULE_MSG.throttled:r.status===404?RULE_MSG.notFound:r.status===409?RULE_MSG.conflict:r.status===0?RULE_MSG.unknown:RULE_MSG.failed);
  if(r.status===409)st.ctx?.reload?.();
 }

 // 管理者のイベント別ルール（開催通知・曲準備通知のオン・オフと何分前）の表示。通知管理（イベント選択後）と、イベント管理タブの「通知のルール」の枠で同じ表示を使う。
 function ruleListHtml(value,esc){return `${value.rules.map(r=>`<p data-notification-rule="${r.kind}"><strong>${r.kind==='OpeningReminder'?'開催通知':'曲準備通知'}</strong> <span class="badge">${ruleBadge(r)}</span>${value.canManage?` <label class="inline"><input type="checkbox" data-rule-event="${esc(value.id)}" data-rule-kind="${r.kind}" ${r.enabled?'checked':''} ${st.saving.has('rule/'+value.id+'/'+r.kind)?'disabled':''}><span>${RULE_NAME[r.kind]}をONにする</span></label>`:''}${leadHtml(value,r,esc)}</p>`).join('')}<p class="tiny muted">上は保存済み管理ルールの有効状態です。配信・予約の稼働確認ではありません。</p>${value.canManage?`<p id="rule-notification-message" class="tiny muted" role="status" aria-live="polite" ${st.ruleMsg?.eventId===value.id?'':'hidden'}>${st.ruleMsg?.eventId===value.id?esc(st.ruleMsg.text):''}</p><p class="tiny muted" id="rule-notification-note">チェックを切り替えると、このイベントのルールとして保存します（保存中は操作できません）。ONにした時点以降の予定だけが対象で、過去の予定は送りません。Push通知は、予約に基づき、端末の登録とサーバーの送信設定がある場合だけ送られます。到達は保証されません。</p>`:''}`;}

 function bindPush(v,ctx){
  if(st.actor!==v.actorId){st.epoch++;st.actor=v.actorId;st.shown=false;st.cfg=null;st.local=null;st.bound=null;st.checking=true;st.msg='';st.dev=newDev();}
  st.ctx=ctx;
  document.querySelector('#enable-push').onclick=enable;document.querySelector('#disable-push').onclick=disable;
  paint();paintDevices();
  if(!st.shown){st.shown=true;st.checking=true;paint();enter();loadDevices();}
 }
 // ---- 本人の通知オプトアウト（任意通知のPush・日次ダイジェスト）と任意通知メールの受け取り（T58 PR-2 画面。オプトイン＝チェックで受け取る）。POST /api/ui/notification-preferences {expectedVersion,manualPushOptedOut,dailyDigestOptedOut,manualMail}。表示は既存の通知読取（manualPush／dailyDigest）を使い、新しいGETは増やさない。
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
  let base={push:v.manualPush.optedOut,digest:v.dailyDigest?v.dailyDigest.optedOut:false,mail:v.manualMail,version:v.manualPush.version};
  const o=st.prefSaved;if(o&&o.actor===v.actorId&&o.version>base.version)base={push:o.push,digest:o.digest,mail:o.mail,version:o.version};
  const d=st.prefDraft;
  return {base,push:d&&d.actor===v.actorId?d.push:base.push,digest:d&&d.actor===v.actorId?d.digest:base.digest,mail:d&&d.actor===v.actorId?d.mail:base.mail,draft:!!(d&&d.actor===v.actorId)};
 }
 function paintPref(v){
  const root=document.querySelector('#notification-preferences');if(!root)return;
  const p=prefView(v),busy=st.saving.has('pref');
  root.querySelector('#pref-manual-push').checked=!p.push;
  root.querySelector('#pref-manual-mail').checked=p.mail;
  const dg=root.querySelector('#pref-daily-digest');if(dg)dg.checked=!p.digest;
  for(const el of root.querySelectorAll('input'))el.disabled=busy;
  root.querySelector('#save-notification-preferences').disabled=busy||!p.draft;
  const n=root.querySelector('#pref-state');n.textContent=p.draft?'未保存の変更があります。「保存」を押すまで反映されません。':'';n.hidden=!p.draft;
  const m=root.querySelector('#pref-message');m.textContent=st.prefMsg;m.hidden=!st.prefMsg;
 }
 function editPref(v){
  const root=document.querySelector('#notification-preferences'),cur=prefView(v);
  const push=!root.querySelector('#pref-manual-push').checked,dgEl=root.querySelector('#pref-daily-digest'),digest=dgEl?!dgEl.checked:cur.base.digest,mail=root.querySelector('#pref-manual-mail').checked;
  st.prefDraft=push===cur.base.push&&digest===cur.base.digest&&mail===cur.base.mail?null:{actor:v.actorId,base:cur.base.version,push,digest,mail};
  st.prefMsg='';paintPref(v);
 }
 async function savePref(v,ctx){
  const d=st.prefDraft;
  if(!d||d.actor!==v.actorId||st.saving.has('pref'))return;
  st.saving.add('pref');st.prefMsg='';paintPref(v);
  const r=await api('/api/ui/notification-preferences',{expectedVersion:d.base,manualPushOptedOut:d.push,dailyDigestOptedOut:d.digest,manualMail:d.mail});
  st.saving.delete('pref');
  if(r.status===401){ctx.unauthorized();return;}
  const j=r.json;
  const ok=r.status===200&&keys(j,'dailyDigest,manualMail,manualPush')&&typeof j.manualMail==='boolean'&&j.manualMail===d.mail&&keys(j.manualPush,'optedOut,version')&&typeof j.manualPush.optedOut==='boolean'&&j.manualPush.optedOut===d.push&&j.manualPush.version===d.base+1&&(j.dailyDigest===null?!v.dailyDigest:keys(j.dailyDigest,'optedOut')&&typeof j.dailyDigest.optedOut==='boolean'&&!!v.dailyDigest&&j.dailyDigest.optedOut===d.digest);
  if(ok){
   st.prefSaved={actor:v.actorId,push:j.manualPush.optedOut,digest:j.dailyDigest?j.dailyDigest.optedOut:false,mail:j.manualMail,version:j.manualPush.version};
   v.manualMail=j.manualMail;v.manualPush={optedOut:j.manualPush.optedOut,version:j.manualPush.version};if(v.dailyDigest&&j.dailyDigest)v.dailyDigest={optedOut:j.dailyDigest.optedOut};
   st.prefDraft=null;st.prefMsg=PREF_MSG.saved;paintPref(v);return;
  }
  st.prefMsg=r.status===200?PREF_MSG.shape:r.status===429?PREF_MSG.throttled:r.status===409?PREF_MSG.conflict:r.status===0?PREF_MSG.unknown:PREF_MSG.failed;
  paintPref(v);
 }
 // 通知画面を離れたら、次に入ったときに読取し直す（定期再取得・イベント選択・フォーカス復帰では読み直さない）。進行中の操作の結果は画面へ適用しない。
 function leave(){st.prefDraft=null;st.prefSaved=null;st.prefMsg='';st.ruleSaved.clear();st.ruleMsg=null;st.epoch++;st.shown=false;st.ctx=null;st.cfg=null;st.local=null;st.bound=null;st.checking=true;st.msg='';st.dev=newDev();}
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
 // 端末のPush許可の区画のHTML（マイアカウントの「この端末の通知」。T62 PR-3で通知管理から移した。id・文言は移す前と同じ）。
 function deviceHtml(device){const sub='h4';return `<section class="notification-device" id="push-device"><h4>通知許可設定</h4><p>ブラウザーAPI：${device.supported?'対応':'非対応'} / 実際の通知許可：<strong id="browser-notification-permission">${({granted:'許可済み',denied:'拒否',default:'未確認（未選択）',unsupported:'非対応'})[device.state]}</strong></p><p>このブラウザーの購読・本人への紐付け：<strong id="push-binding">確認しています</strong></p><div class="actions"><button id="enable-push" class="primary" disabled>このブラウザーの通知を有効にする</button><button id="disable-push" disabled>このブラウザーの通知を解除</button></div><p id="push-message" class="tiny muted" role="status" aria-live="polite" hidden></p><p class="tiny muted">「有効にする」を押したときだけ、ブラウザーの許可確認と登録を行います。ページを開くだけでは許可を要求しません。登録済みでも配信可能とは限りません。</p><p id="push-denied" class="notice" hidden>通知が拒否されています。必要な場合はブラウザー／OSの設定（サイトの通知を許可に戻す）を確認してください。通知なしでも通常利用できます。</p><details class="plain-section" id="push-enable-steps"><summary>通知を有効にするための手順</summary><ol><li>「このブラウザーの通知を有効にする」を押します。</li><li>ブラウザーの許可確認が出たら、許可します。</li></ol><div data-unlisted><h4>スマートフォンでの利用</h4><p>iPhone/iPadは対応OSでホーム画面に追加し、追加したWebアプリを起動してから通知を有効にします。Androidは対応ブラウザーを使用します。</p><p>通知は端末・ブラウザー別です。管理者の設定では端末の許可を強制できません。拒否・非対応でも通常利用できます。</p></div></details><p class="tiny muted">配信遅延・未達があり、端末到達時刻は保証されません。</p><section id="push-devices"><h5>通知を受け取る端末</h5><p class="tiny muted">このアカウントで通知を有効にした端末です（最大20件）。端末の名前は表示できません。表示できるのは、登録した時刻・ブラウザーなどの種類・通知を受け取れる状態だけです。</p><p id="push-devices-status" class="tiny muted" role="status" aria-live="polite" hidden></p><div class="table-wrap"><table id="push-device-list"><thead><tr><th scope="col">端末</th><th scope="col">登録日時</th><th scope="col">状態</th><th scope="col">操作</th></tr></thead><tbody id="push-device-body"></tbody></table></div><div class="actions"><button id="push-remove-others" type="button" data-unlisted disabled>ほかの端末をすべて解除</button></div><div id="push-others-confirm" data-unlisted class="actions" role="group" aria-label="ほかの端末の解除の確認" hidden></div><p id="push-devices-message" class="tiny muted" role="status" aria-live="polite" hidden></p><p class="tiny muted">「テスト通知を送る」は、選んだ端末へ固定のテスト通知を1回だけ送ります。この端末に「テスト通知です」と表示されれば成功です。「SEMからの通知があります」と表示された場合も受信できています（その端末の通知の仕組みが古い版のためで、SEMを開き直すと新しくなります）。表示・到達は保証されません。ログアウトせずに使わなくなった端末も表示されることがあります。</p></section></section>`;}
 // ---- イベント管理タブの「通知のルール」の枠（独立した section.panel）。通知の読取（GET …/notifications）と、同じ保存（saveRule・saveLead）を使う。保存は枠の中のチェックと「何分前を保存」で独立している。 ----
 let evr=null;
 // 読取は共通の読取枠を使うので、同じイベントの30秒以内の再描画は取得済みの値で描く（保存すると同じ値のオブジェクトが更新される）。
 let evCache=null;
 function paintEventRules(c,own,value){
  own.value=value;own.sec.hidden=false;
  own.sec.innerHTML='<h2>通知のルール</h2><p class="tiny muted">このイベントで、開催通知・曲準備通知を送るかどうかと、何分前に送るかを決めます。</p>'+ruleListHtml(value,c.esc);
 }
 async function loadEventRules(c,own,force=false){
  if(!force&&evCache&&evCache.eventId===own.eventId&&Date.now()-evCache.at<30000){paintEventRules(c,own,evCache.value);return;}
  let v=null;
  try{const r=await fetch('/api/ui/events/'+encodeURIComponent(own.eventId)+'/notifications',{cache:'no-store',credentials:'same-origin'});if(r.status===401){c.unauthorized?.();return;}if(r.ok){const t=await r.text();if(t.length<=1048576)v=JSON.parse(t);}}catch{v=null;}
  if(evr!==own||!own.sec.isConnected)return;
  if(!v||!valid(v)||!v.selected||v.selected.id!==own.eventId||!v.selected.canManage){own.sec.hidden=true;return;}
  const value=v.selected;
  for(const r of value.rules){const o=st.ruleSaved.get(value.id+'/'+r.kind);if(o&&o.version>r.version)Object.assign(r,o);}
  evCache={eventId:own.eventId,value,at:Date.now()};
  paintEventRules(c,own,value);
 }
 function mountEventRules(c,eventId,host){
  if(!host||!eventId)return;
  let sec=host.querySelector('#event-notification-rules');
  if(!sec||evr?.eventId!==eventId){sec?.remove();sec=document.createElement('section');sec.className='panel';sec.id='event-notification-rules';sec.hidden=true;host.append(sec);}
  else if(evr&&evr.sec===sec){return;}
  const own={eventId,sec,value:null};evr=own;
  const ctx={unauthorized:()=>c.unauthorized?.(),reload:()=>loadEventRules(c,own,true)};st.ctx=ctx;
  sec.onchange=e=>{const t=e.target;if(t?.matches?.('input[data-rule-kind]')&&own.value)saveRule(t,own.value.rules.find(r=>r.kind===t.dataset.ruleKind),ctx);};
  sec.onclick=e=>{const b=e.target?.closest?.('button[data-rule-lead-save]');if(b&&own.value)saveLead(b,own.value.rules.find(r=>r.kind===b.dataset.ruleLeadSave),ctx);};
  // 読取は管理タブを開いているときだけ（共通の読取枠を使うので、開く前は取得しない）。
  const tab=document.querySelector('[data-event-tab="manage"]'),on=()=>tab?.getAttribute('aria-selected')==='true';
  const start=()=>{if(evr!==own||own.started||!own.sec.isConnected)return;own.started=true;loadEventRules(c,own);};
  if(on())start();else tab?.addEventListener('click',()=>setTimeout(start,0),{once:true});
 }

 function render(v,ctx){const {app,esc,dateText,select}=ctx,value=v.selected,pv=prefView(v);
 if(value)for(const r of value.rules){const o=st.ruleSaved.get(value.id+'/'+r.kind);if(o&&o.version>r.version)Object.assign(r,o);}
 app.innerHTML=`${ctx.frame?'':`<div class="preview-page"><div class="breadcrumb"><a href="#/">イベント一覧</a> / 通知管理</div><section class="panel" id="push-device-guide"><h1>通知管理</h1><p>この端末の通知（許可・登録・解除、通知を受け取る端末）は<a id="open-my-account-device" href="#/account">マイアカウント</a>で設定します。</p></section></div>`}<section class="panel" id="notification-preferences"><h2>通知の受け取り設定</h2><p class="tiny muted">本人の設定です。チェックを外した通知は、あなたへは送られません。メッセージボックス（受信箱）への配信には影響しません。</p><label class="inline"><input type="checkbox" id="pref-manual-push" ${pv.push?'':'checked'} ${st.saving.has('pref')?'disabled':''}><span>管理者からの任意通知をPushで受け取る</span></label><label class="inline"><input type="checkbox" id="pref-manual-mail" ${pv.mail?'checked':''} ${st.saving.has('pref')?'disabled':''}><span>管理者からの任意通知をメールでも受け取る</span></label><p class="tiny muted">メールは、あなたが選んだ場合だけ届きます（初期はオフ）。管理者がメールを選んで送ったお知らせだけが対象で、開催・曲準備・曲開始のメール設定とは別です。</p>${v.dailyDigest?`<label class="inline"><input type="checkbox" id="pref-daily-digest" ${pv.digest?'':'checked'} ${st.saving.has('pref')?'disabled':''}><span>日次ダイジェスト（管理者向けのメール）を受け取る</span></label>`:''}<div class="actions preset-save"><button id="save-notification-preferences" class="primary" ${pv.draft&&!st.saving.has('pref')?'':'disabled'}>保存</button></div><p id="pref-state" class="tiny muted" role="status" aria-live="polite" ${pv.draft?'':'hidden'}>${pv.draft?'未保存の変更があります。「保存」を押すまで反映されません。':''}</p><p id="pref-message" class="tiny muted" role="status" aria-live="polite" ${st.prefMsg?'':'hidden'}>${esc(st.prefMsg)}</p><p class="tiny muted">保存しても、Pushの到達やメールの送信を保証するものではありません。メールは送信設定がある場合だけ送られます。</p></section><section class="panel notification-definitions" data-actor="${esc(v.actorId)}"><h2>通知事項の定義</h2><p class="tiny muted">通知許可はこの端末の設定、通知事項はイベント管理者が定義する内容です。既存メール通知は置き換えません。</p><table id="notification-definition-table"><thead><tr><th scope="col">通知</th><th scope="col">送るとき</th></tr></thead><tbody id="notification-definition-body"><tr><th scope="row">開催通知</th><td>開場日時があれば開場、なければ開始の120分前</td></tr><tr><th scope="row">準備通知</th><td>直前パートの実開始時。直前パートがない場合は準備開始の10分前</td></tr><tr><th scope="row">管理者からの任意通知</th><td>参加登録者のメッセージボックスへ</td></tr></tbody></table></section><section class="panel" id="notification-event-starts"><h2>本人のイベント別開始通知</h2><p>閲覧できる曲・進行・開場の実開始を知らせる本人設定です。参加登録や端末の通知許可とは別で、既定はOFFです。ONにした後の実開始から、通知を送ります（過去の開始は送りません）。</p><label>イベント<select id="notification-event"><option value="">イベントを選択</option>${v.events.map(e=>`<option value="${esc(e.id)}" ${value?.id===e.id?'selected':''}>${esc(e.title)}</option>`).join('')}</select></label>${v.events.length?'':'<p id="notification-empty">閲覧できるイベントはありません。</p>'}<div id="notification-selection">${value?`<article class="notification-event-definition"><h3>${esc(value.title)}</h3>${ruleListHtml(value,esc)}<h3>本人の開始通知</h3><div class="actions" role="group" aria-label="開始通知のまとめて設定" id="start-bulk" data-start-bulk="${esc(value.id)}"><button type="button" class="compact" data-start-bulk-mode="All">全曲</button> <button type="button" class="compact" data-start-bulk-mode="Mine">自分が演奏者</button> <button type="button" class="compact" data-start-bulk-mode="Individual">個別に指定</button></div><p class="tiny muted">「全曲」「自分が演奏者」は、押した時点で下の各曲の設定をまとめて書き換えます（ボタン自体は状態を持ちません）。ONにした後に始まる曲だけが通知の対象で、後から追加された曲は押し直すか個別に指定します。</p>${value.parts.length?`<table id="start-notification-table"><thead><tr><th scope="col">曲・パート</th><th scope="col">予定の開始</th><th scope="col">開始通知</th></tr></thead><tbody id="start-notification-body">${value.parts.map(p=>`<tr><th scope="row">${esc(p.title)}</th><td>${esc(dateText(p.start))}（予定）</td><td><label class="inline" data-notification-part="${esc(p.id)}"><input type="checkbox" data-start-event="${esc(value.id)}" data-start-part="${esc(p.id)}" ${p.enabled?'checked':''} ${st.saving.has(value.id+'/'+p.id)?'disabled':''}><span>${p.enabled?'ON':'OFF'}</span></label></td></tr>`).join('')}</tbody></table>`:'<p>開始通知の対象パートはありません。</p>'}<p id="start-notification-message" class="tiny muted" role="status" aria-live="polite" ${st.startMsg?.eventId===value.id?'':'hidden'}>${st.startMsg?.eventId===value.id?esc(st.startMsg.text):''}</p><p class="tiny muted">チェックを切り替えると、本人の設定として保存します（保存中は操作できません）。ONにした後の実開始から、通知を送ります（過去の開始は送りません）。実開始の記録から5分以内に、端末の登録とサーバーの送信設定がある場合だけPush通知を送ります。保存は送信を意味せず、到達は保証されません。予定時刻の表示は実開始・送信実績ではありません。</p></article>`:'<p>イベントを選択すると本人の保存済み設定を表示します。</p>'}</div></section>`;
 app.querySelector('#notification-event').onchange=e=>select(e.target.value||null);
 const box=app.querySelector('#notification-selection');if(box)box.onclick=e=>{const b=e.target?.closest?.('button[data-start-bulk-mode]');if(b){saveBulk(b,value,ctx);return;}const lb=e.target?.closest?.('button[data-rule-lead-save]');if(lb&&value?.canManage)saveLead(lb,value.rules.find(r=>r.kind===lb.dataset.ruleLeadSave),ctx);};if(box)box.onchange=e=>{const i=e.target;if(i?.matches?.('input[data-start-part]'))saveStart(i,value?.parts.find(p=>p.id===i.dataset.startPart),ctx);else if(i?.matches?.('input[data-rule-kind]')&&value?.canManage)saveRule(i,value.rules.find(r=>r.kind===i.dataset.ruleKind),ctx);};
 const pr=app.querySelector('#notification-preferences');pr.onchange=()=>editPref(v);pr.querySelector('#save-notification-preferences').onclick=()=>savePref(v,ctx);
 st.ctx=ctx;
 }
 // マイアカウント（#/account）の「この端末の通知」区画。描画だけを足し、許可要求・登録・購読は既存の bindPush／enable のまま（ページを開くだけでは許可を要求しない）。
 function renderDevice(root,{actorId,dateText,unauthorized}){root.innerHTML=deviceHtml(permission());bindPush({actorId},{dateText,unauthorized});}
 // ---- 種類ごとの通知設定（QNT9・36=A。旧「イベントの既定」を置き換えた。マイアカウントの区画）。GET /api/ui/notification-kinds と POST /api/ui/notification-kinds/{id} だけへ接続する。 ----
 // 種類ごとに Push・メール・「何分前」を持つ。本人の既定として、これから作るイベントに使われる。イベントごとの「あなたへの通知」は上書きとして残る。
 const eh=v=>String(v).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
 const KIND_KEYS='id,category,name,mail,push,mailCanChange,pushCanChange,leadMinutes,savedMail,savedPush,notice,version';
 const kindValid=k=>!!k&&typeof k==='object'&&Object.keys(k).sort().join(',')===KIND_KEYS.split(',').sort().join(',')&&typeof k.id==='string'&&/^[a-z-]{1,40}$/.test(k.id)&&typeof k.name==='string'&&typeof k.mail==='boolean'&&typeof k.push==='boolean'&&typeof k.mailCanChange==='boolean'&&typeof k.pushCanChange==='boolean'&&typeof k.savedMail==='boolean'&&typeof k.savedPush==='boolean'&&(k.leadMinutes===null||Number.isInteger(k.leadMinutes))&&Number.isInteger(k.version)&&k.version>=0;
 const kindsValid=v=>!!v&&typeof v==='object'&&typeof v.pushUsable==='boolean'&&Array.isArray(v.kinds)&&v.kinds.length>0&&v.kinds.length<=60&&v.kinds.every(kindValid);
 const DEF_MSG={
  load:'通知の設定を表示できません。通信状態を確認して、もう一度お試しください。',
  throttled:'操作が多すぎます。しばらく待ってからお試しください。',
  conflict:'設定は他の操作で更新されています。「最新を読み込む」を押すと、入力中の内容を捨てて最新の状態を表示します。',
  invalid:'保存できない内容でした。Push・メールのどちらか一方はオンにし、「何分前」は1〜1440の数値にしてください。',
  failed:'保存できませんでした。時間をおいて再度お試しください。',
  unknown:'通信できず、結果を確認できませんでした。もう一度「保存」を押すと再実行します（同じ版の保存は二重には反映されません）。',
  saved:'通知の設定を保存しました。これから作るイベントに使われます。'
 };
 let df={gen:0};
 function defGet(){return fetch('/api/ui/notification-kinds',{cache:'no-store',credentials:'same-origin'}).then(async r=>{let json=null;try{const t=await r.text();if(t.length<=32768)json=JSON.parse(t);}catch{json=null;}return {status:r.status,json};}).catch(()=>({status:0}));}
 const leadOf=(v)=>{const t=String(v??'').trim();if(t==='')return null;return /^\d{1,4}$/.test(t)&&Number(t)>=1&&Number(t)<=1440?Number(t):NaN;};
 const kindDirty=(k,d)=>d.push!==k.savedPush||d.mail!==k.savedMail||!Object.is(d.lead,k.leadMinutes);
 function defHtml(saved,draft,state){
  const rows=saved.kinds,dirty=rows.some(k=>kindDirty(k,draft[k.id]));
  const row=k=>{const d=draft[k.id];return `<tr><th scope="row">${eh(k.name)}</th><td><label><input type="checkbox" id="def-push-${k.id}" data-def="push" data-kind="${k.id}"${d.push?' checked':''}${state.busy||!k.pushCanChange?' disabled':''} aria-label="${eh(k.name)}をPushで受け取る"> Push</label></td><td>${k.mailCanChange?`<label><input type="checkbox" id="def-mail-${k.id}" data-def="mail" data-kind="${k.id}"${d.mail?' checked':''}${state.busy?' disabled':''} aria-label="${eh(k.name)}をメールで受け取る"> メール</label>`:'<span class="tiny muted">なし</span>'}</td><td>${k.leadMinutes===null?'<span class="tiny muted">—</span>':`<label><input type="text" inputmode="numeric" size="4" id="def-lead-${k.id}" data-def="lead" data-kind="${k.id}" value="${eh(d.leadText)}"${state.busy?' disabled':''} aria-label="${eh(k.name)}を何分前に知らせるか"> 分前</label>`}</td></tr>`;};
  return `<h5>通知の設定（種類ごと）</h5><p class="tiny muted">通知の種類ごとに、受け取る方法と「何分前」を決めます。これから作るイベントの初期値として使われ、作成済みのイベントの「あなたへの通知」が優先されます。「何分前」を空にすると標準の分数に戻ります。</p>${saved.pushUsable?'':'<p class="tiny muted" id="push-unusable">Pushが使える端末が登録されていません。設定は保持され、使えるようになると有効になります。</p>'}<div class="table-wrap"><table class="notification-defaults-table"><thead><tr><th scope="col">通知</th><th scope="col">Push</th><th scope="col">メール</th><th scope="col">何分前</th></tr></thead><tbody id="defaults-body">${rows.map(row).join('')}</tbody></table></div><p class="tiny muted">管理者がそのイベントで送らないと決めた通知は、ここがオンでも送られません。メールはアドレスが確認済みの場合だけ届きます。受信箱には常に届きます。</p><div class="actions preset-save"><button type="button" id="save-defaults"${!dirty||state.busy?' disabled':''}>設定を保存</button>${state.conflict?'<button type="button" id="reload-defaults">最新を読み込む</button>':''}</div><p id="defaults-status" role="status"${state.msg?'':' hidden'}>${state.msg||''}</p>`;
 }
 function renderDefaults(root,{unauthorized}={}){
  const gen=++df.gen;df={gen,root,saved:null,draft:null,state:{busy:false,msg:'',conflict:false}};
  const live=()=>df.gen===gen&&root.isConnected;
  const mkDraft=v=>Object.fromEntries(v.kinds.map(k=>[k.id,{push:k.savedPush,mail:k.savedMail,lead:k.leadMinutes,leadText:k.leadMinutes===null?'':String(k.leadMinutes)}]));
  const paint=()=>{if(!live())return;const focus=document.activeElement?.id;root.innerHTML=defHtml(df.saved,df.draft,df.state);const sec=root.querySelector('table');
   root.querySelectorAll('input[data-def]').forEach(i=>i.onchange=i.oninput=()=>{const d=df.draft[i.dataset.kind];if(i.dataset.def==='lead'){d.leadText=i.value;d.lead=leadOf(i.value);}else d[i.dataset.def]=i.checked;df.state.msg='';
    root.querySelector('#save-defaults').disabled=!df.saved.kinds.some(k=>kindDirty(k,df.draft[k.id]));const m=root.querySelector('#defaults-status');m.hidden=true;});
   root.querySelector('#save-defaults').onclick=save;const rl=root.querySelector('#reload-defaults');if(rl)rl.onclick=()=>load(true);
   if(focus&&sec)root.querySelector('#'+CSS.escape(focus))?.focus({preventScroll:true});};
  const fail=(text)=>{if(!live())return;root.innerHTML=`<h5>通知の設定（種類ごと）</h5><p role="alert">${text}</p><button type="button" id="retry-defaults">再読み込み</button>`;root.querySelector('#retry-defaults').onclick=()=>load(false);};
  async function load(keepFocus){
   if(!keepFocus)root.innerHTML='<h5>通知の設定（種類ごと）</h5><p role="status">読み込んでいます。</p>';
   const r=await defGet();if(!live())return;
   if(r.status===401){unauthorized?.();return;}
   if(r.status===404){root.innerHTML='';root.closest('section')?.setAttribute('hidden','');return;}
   if(r.status===429){fail(DEF_MSG.throttled);return;}
   if(r.status!==200||!kindsValid(r.json)){fail(DEF_MSG.load);return;}
   df.saved=r.json;df.draft=mkDraft(r.json);df.state={busy:false,msg:'',conflict:false};paint();}
  async function save(){
   if(df.state.busy||!live())return;
   if(df.saved.kinds.some(k=>kindDirty(k,df.draft[k.id])&&Number.isNaN(df.draft[k.id].lead))){df.state.msg=DEF_MSG.invalid;paint();const m=root.querySelector('#defaults-status');if(m)m.hidden=false;return;}
   df.state.busy=true;df.state.msg='';paint();
   // 変更のある種類を1つずつ保存する。途中で失敗したら止め、保存できた分は反映済みとして残す。
   let msg=DEF_MSG.saved,conflict=false;
   for(const k of df.saved.kinds.filter(x=>kindDirty(x,df.draft[x.id]))){
    const d=df.draft[k.id];
    const r=await api('/api/ui/notification-kinds/'+encodeURIComponent(k.id),{expectedVersion:k.version,mail:d.mail,push:d.push,leadMinutes:d.lead});if(!live())return;
    if(r.status===401){unauthorized?.();return;}
    if(r.status===200&&kindValid(r.json)&&r.json.id===k.id){const i=df.saved.kinds.findIndex(x=>x.id===k.id);df.saved.kinds[i]=r.json;df.draft[k.id]={push:r.json.savedPush,mail:r.json.savedMail,lead:r.json.leadMinutes,leadText:r.json.leadMinutes===null?'':String(r.json.leadMinutes)};continue;}
    if(r.status===409){msg=DEF_MSG.conflict;conflict=true;}
    else if(r.status===400)msg=DEF_MSG.invalid;
    else if(r.status===429)msg=DEF_MSG.throttled;
    else if(r.status===0||r.status===200)msg=DEF_MSG.unknown;
    else msg=DEF_MSG.failed;
    break;}
   df.state={busy:false,msg,conflict};
   paint();const m=root.querySelector('#defaults-status');if(m)m.hidden=!df.state.msg;}
  load(false);
 }
 // Push通知のすすめを出すべきかの判定だけを返す（表示と「1日1回」の記録は authentication.js）。保存・画面への書込みは無い。
 // 出す＝サイトでPushが使え、この端末で許可・購読・サーバー登録のいずれかが欠ける。対応外・確認できないとき（通信失敗など）は出さない。
 async function deviceState(){
  try{
   const d=permission();if(!d.supported)return {show:false};
   const cfg=await config();if(cfg.status!==200||!cfg.available)return {show:false};
   if(d.state==='granted'){
    if(!swOk())return {show:false};
    const {sub}=await localRead();
    if(sub){const b=bodyOf(sub);if(!b)return {show:false};const r=await api('/api/ui/push/current/status',b);if(r.status!==200||!r.json||r.json.state==='bound')return {show:false};}
   }
   return {show:true,denied:d.state==='denied'};
  }catch{return {show:false};}
 }
 // ---- サービスの通知（イベントに属さない本人宛ての通知。種類ごとのオン・オフ）とアクセスのあった端末（あなたへの通知）。
 // 本人確認・安全に関わる種類は「常に送信」と示し、変更の入口を出さない。端末は粗い分類（種類・ブラウザー・OS）と最終利用日時だけ（IPアドレスは持たない）。
 const hx=t=>String(t).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'})[c]);
 const SV={gen:0};
 async function getJson(path){
  try{const r=await fetch(path,{cache:'no-store',credentials:'same-origin'});let json=null;try{const t=await r.text();if(t.length<=65536)json=JSON.parse(t);}catch{json=null;}return {status:r.status,json};}catch{return {status:0};}
 }
 function renderServiceNotices(root,{unauthorized}={}){
  const gen=++SV.gen,live=()=>SV.gen===gen&&root.isConnected;let busy='',msg='',list=null;
  const paint=()=>{if(!live())return;const focus=document.activeElement?.id;
   root.innerHTML=`<div id="service-notices"><p class="tiny muted">イベントに属さない、あなた宛ての通知です。オン・オフを選べるものと、本人確認や安全に関わるため常に送るものがあります。</p>${msg?`<p id="service-notices-status" class="${msg.error?'':'tiny muted'}" role="${msg.error?'alert':'status'}">${hx(msg.text)}</p>`:''}<div class="table-wrap"><table class="service-notices-table"><thead><tr><th scope="col">通知</th><th scope="col">送られるとき</th><th scope="col">設定</th></tr></thead><tbody id="service-notices-body">${list.map(n=>`<tr data-service-notice="${hx(n.id)}"><th scope="row">${hx(n.name)}</th><td>${hx(n.timing)}</td><td>${n.always?'<span class="tag" data-always="true">常に送信</span>':`<label><input type="checkbox" id="service-notice-${hx(n.id)}" data-service-kind="${hx(n.id)}"${n.enabled?' checked':''}${busy?' disabled':''} aria-label="${hx(n.name)}を受け取る"> 受け取る</label>`}</td></tr>`).join('')}</tbody></table></div></div>`;
   root.querySelectorAll('input[data-service-kind]').forEach(i=>i.onchange=()=>save(i.dataset.serviceKind,i.checked));
   if(focus&&root.querySelector('#'+CSS.escape(focus)))root.querySelector('#'+CSS.escape(focus)).focus({preventScroll:true});};
  const load=async()=>{const r=await getJson('/api/ui/service-notices');if(!live())return;
   if(r.status===401){unauthorized?.();return;}
   if(r.status!==200||!r.json||!Array.isArray(r.json.notices)){root.innerHTML='<p role="alert">サービスの通知の設定を表示できません。</p><button type="button" id="retry-service-notices">再読み込み</button>';root.querySelector('#retry-service-notices').onclick=()=>{root.innerHTML='<p role="status">読み込んでいます。</p>';load();};return;}
   list=r.json.notices;paint();};
  const save=async(kind,enabled)=>{busy=kind;msg='';paint();const r=await api('/api/ui/service-notices',{kind,enabled});busy='';if(!live())return;
   if(r.status===401){unauthorized?.();return;}
   if(r.status===200&&r.json&&Array.isArray(r.json.notices)){list=r.json.notices;msg={text:'保存しました。',error:false};}
   else msg={text:r.status===0?'通信できず、結果を確認できませんでした。もう一度お試しください。':'保存できませんでした。時間をおいて再度お試しください。',error:true};
   if(msg.error)await load();paint();};
  root.innerHTML='<p role="status">読み込んでいます。</p>';load();
 }
 function renderAccessDevices(root,{dateText,unauthorized}={}){
  const gen=++SV.gen+1000,live=()=>root.isConnected;
  const KIND={pc:'パソコン',smartphone:'スマートフォン',tablet:'タブレット',other:'その他'};
  const when=sec=>{const d=new Date(sec*1000);return Number.isFinite(d.getTime())?(dateText?dateText(d.toISOString()):d.toISOString()):'不明';};
  const load=async()=>{const r=await getJson('/api/ui/devices');if(!live())return;
   if(r.status===401){unauthorized?.();return;}
   if(r.status!==200||!r.json||!Array.isArray(r.json.devices)){root.innerHTML='<p role="alert">アクセスのあった端末を表示できません。</p><button type="button" id="retry-access-devices">再読み込み</button>';root.querySelector('#retry-access-devices').onclick=()=>{root.innerHTML='<p role="status">読み込んでいます。</p>';load();};return;}
   const d=r.json.devices;
   root.innerHTML=`<p class="tiny muted">このアカウントでログインしたことのある端末です。端末の種類・ブラウザー・OSの分類だけを記録しており、同じ分類の端末は1つにまとめて表示します。IPアドレスは記録しません。プッシュ通知は、この端末では有効・無効を確かめられます。ほかの端末は、同じ分類の端末と区別できないため、受け取り登録があるときは「不明」と表示します（登録がなければ「無効」）。</p>${d.length?`<div class="table-wrap"><table class="access-devices-table"><thead><tr><th scope="col">端末</th><th scope="col">最後に使った日時</th><th scope="col">状態・プッシュ通知</th></tr></thead><tbody id="access-devices-body">${d.map(x=>`<tr data-access-device><th scope="row">${hx(KIND[x.deviceClass]||'その他')}（${hx(x.browser)} / ${hx(x.os)}）</th><td>${hx(when(x.lastSeenAt))}</td><td>${x.current?'この端末　':''}<span data-push-state="${hx(x.push)}">プッシュ通知：${x.push==='on'?'有効':x.push==='off'?'無効':'不明'}</span></td></tr>`).join('')}</tbody></table></div>`:'<p class="muted" id="access-devices-empty">記録はまだありません。次にログインしたときから記録します。</p>'}`;};
  root.innerHTML='<p role="status">読み込んでいます。</p>';load();
 }
 return Object.freeze({valid,mountEventRules,render,renderDevice,renderDefaults,renderServiceNotices,renderAccessDevices,permission,leave,signOut,afterLogin,sessionLost,deviceState});
})();
