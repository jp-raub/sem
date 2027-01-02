'use strict';
// チェックイン項目（受付時に参加者へ示す確認・対応事項）の編集部品。
// サービス管理「イベントのプリセット設定」の「チェックイン項目」（新規イベントの既定値）で使う。送信先は GET／POST /api/ui/checkin-item-presets だけ（全体管理者だけ）。
// イベント管理・チェックインタブの部品（GET／POST /api/ui/events/{id}/checkin-items ほか）は、同じ編集部品 SemCheckinItemView.create をURLだけ変えて使う。
// 項目は最初から編集でき、保存ボタンは変更があるときだけ出す。成功は保存応答（形を検証）を確認してからだけ表示し、通信失敗を「保存済み」と表示しない。
// 内容はWeb Storage・URL・consoleへ出さない。
window.SemCheckinItemView=(()=>{
 const TEXT_MAX=200,COUNT_MAX=30;
 const CODES={
  text:'項目は1〜200字で入力してください（改行・制御文字は使えません）。',count:'項目は30件までです。',itemId:'項目の一覧が最新ではありません。最新を読み込み直してください。',
  items:'入力内容を確認してください。',body:'入力内容を確認してください。',expectedVersion:'入力内容を確認してください。'
 };
 const LONE=/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/;
 const CTRL=/[\u0000-\u001f\u007f-\u009f]/;
 const isObj=(v,keys)=>v&&typeof v==='object'&&!Array.isArray(v)&&Object.keys(v).sort().join(',')===keys.split(',').sort().join(',');
 const valid=v=>isObj(v,'version,items')&&typeof v.version==='string'&&/^[0-9a-f]{64}$/.test(v.version)&&Array.isArray(v.items)&&v.items.length<=COUNT_MAX&&v.items.every(i=>isObj(i,'id,text')&&typeof i.id==='string'&&i.id.length>0&&typeof i.text==='string');
 const textOk=t=>t.length>=1&&t.length<=TEXT_MAX&&!CTRL.test(t)&&!LONE.test(t);
 async function postJson(url,body){
  const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
  if(c.status===401)return {status:401};
  if(!c.ok)return {status:0};
  const token=(await c.json()).token;if(typeof token!=='string')return {status:0};
  const r=await fetch(url,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body});
  let json=null;try{const t=await r.text();if(t.length<=1048576)json=JSON.parse(t);}catch{json=null;}
  return {status:r.status,json};
 }
 async function read(url,signal){
  const r=await fetch(url,{cache:'no-store',credentials:'same-origin',signal});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok)throw Error('checkin-items');
  const t=await r.text();if(t.length>1048576)throw Error('checkin-items');
  const v=JSON.parse(t);if(!valid(v))throw Error('checkin-items');
  return v;
 }

 // spec：{url, id（枠のid）, title, lead, saved（保存成功の文）, forbidden（権限なしの文）}
 function create(spec){
  let ctx=null,st=null,gen=0,controller=null,host=null;
  const fresh=()=>({base:null,draft:null,busy:false,msg:'',err:false,conflict:false,failed:false});
  const clone=items=>items.map(i=>({id:i.id,text:i.text}));
  const dirty=()=>!!st&&!!st.base&&!!st.draft&&JSON.stringify(st.draft)!==JSON.stringify(st.base.items);
  const editing=()=>!!st&&dirty();
  function problem(){
   if(st.draft.length>COUNT_MAX)return CODES.count;
   for(const i of st.draft){const t=i.text.trim();if(!textOk(t))return CODES.text;}
   return '';
  }
  function html(){
   const {esc}=ctx;
   if(!st||(!st.base&&!st.failed))return `<h2>${esc(spec.title)}</h2><p role="status">読み込んでいます…</p>`;
   if(st.failed)return `<h2>${esc(spec.title)}</h2><p role="alert">チェックイン項目を表示できません。権限・通信を確認して、もう一度開いてください。</p><div class="actions"><button type="button" class="compact" data-act="retry">もう一度読み込む</button></div>`;
   const lock=st.busy?' disabled':'',d=st.draft,n=d.length;
   const rows=n===0?'<p class="tiny muted" data-empty>チェックイン項目はありません。</p>':`<ol class="checkin-item-list">${d.map((it,i)=>`<li data-i="${i}"><input data-f="text" data-i="${i}" maxlength="${TEXT_MAX}" value="${esc(it.text)}" aria-label="チェックイン項目 ${i+1}"${lock}><span class="actions"><button type="button" class="compact" data-act="move" data-i="${i}" data-dir="-1" aria-label="項目 ${i+1} を上へ"${i===0||st.busy?' disabled':''}>↑</button><button type="button" class="compact" data-act="move" data-i="${i}" data-dir="1" aria-label="項目 ${i+1} を下へ"${i===n-1||st.busy?' disabled':''}>↓</button><button type="button" class="compact danger" data-act="del" data-i="${i}" aria-label="項目 ${i+1} を削除"${lock}>削除</button></span></li>`).join('')}</ol>`;
   const notice=st.msg?`<p class="notice${st.err?' error':''}" role="${st.err?'alert':'status'}" data-notice>${esc(st.msg)}</p>`:'';
   const conflict=st.conflict?`<div class="actions"><button type="button" class="compact" data-act="reload"${lock}>最新を読み込む</button></div>`:'';
   const off=lock||!dirty()?' disabled':'';const bar=`<div class="actions preset-save"><button type="button" class="primary" data-act="save"${off}>保存</button><button type="button" class="compact" data-act="revert"${off}>変更を取り消す</button></div>`; // 右下に常に出し、変更があるときだけ押せる（2026-12-30 指示）
   return `<h2>${esc(spec.title)}</h2><p class="tiny muted">${esc(spec.lead)}</p>${notice}${conflict}${rows}<div class="actions"><button type="button" class="compact" data-act="add"${n>=COUNT_MAX||st.busy?' disabled':''}>項目を追加</button></div>${bar}`;
  }
  function paint(focus){
   if(!host||!ctx)return;
   const active=document.activeElement,key=host.contains(active)&&active.dataset?[active.dataset.f,active.dataset.i,active.dataset.act]:null,pos=active&&typeof active.selectionStart==='number'?active.selectionStart:null;
   host.innerHTML=html();
   if(focus){host.querySelector(focus)?.focus();return;}
   if(key){const sel=key[2]?`[data-act="${key[2]}"]${key[1]!==undefined?`[data-i="${key[1]}"]`:''}`:`[data-f="${key[0]}"][data-i="${key[1]}"]`;const t=host.querySelector(sel);if(t){t.focus();if(pos!==null&&typeof t.setSelectionRange==='function')try{t.setSelectionRange(pos,pos);}catch{}}}
  }
  // 入力中は再描画せず、保存ボタンの出し入れだけをする（フォーカスを保つ）。
  function paintBar(){
   if(!host)return;
   const sv=host.querySelector('.preset-save [data-act="save"]'),rv=host.querySelector('.preset-save [data-act="revert"]'),off=st.busy||!dirty();
   if(sv)sv.disabled=off;if(rv)rv.disabled=off;
  }
  function touch(){st.msg='';st.err=false;}
  async function act(t){
   const a=t.dataset.act,i=Number(t.dataset.i);
   if(a==='retry')return ctx.reload();
   if(st.busy)return;
   if(a==='reload')return reloadLatest();
   if(a==='save')return save();
   if(a==='revert'){st.draft=clone(st.base.items);touch();st.conflict=false;paint();return;}
   if(a==='add'){if(st.draft.length>=COUNT_MAX)return;touch();st.draft.push({id:null,text:''});paint();host.querySelector(`input[data-i="${st.draft.length-1}"]`)?.focus();return;}
   if(a==='del'){touch();st.draft.splice(i,1);paint();return;}
   if(a==='move'){const j=i+Number(t.dataset.dir);if(j<0||j>=st.draft.length)return;touch();[st.draft[i],st.draft[j]]=[st.draft[j],st.draft[i]];paint(`[data-act="move"][data-i="${j}"][data-dir="${t.dataset.dir}"]`);}
  }
  function bind(){
   host.onclick=e=>{const t=e.target.closest('[data-act]');if(t&&host.contains(t)&&!t.disabled)act(t);};
   host.oninput=e=>{const t=e.target;if(!st||st.busy||t.dataset?.f!=='text')return;const row=st.draft[Number(t.dataset.i)];if(!row)return;row.text=t.value;touch();paintBar();};
  }
  async function reloadLatest(){
   try{const v=await read(spec.url);if(!st)return;st.base=v;st.draft=clone(v.items);st.conflict=false;st.msg='最新の内容を読み込みました。';st.err=false;paint();}
   catch(e){if(e.unauthorized){ctx.unauthorized();return;}st.msg='最新の内容を読み込めませんでした。';st.err=true;paint();}
  }
  async function save(){
   if(st.busy||!dirty())return;
   const p=problem();if(p){st.msg=p;st.err=true;paint();return;}
   const body=JSON.stringify({expectedVersion:st.base.version,items:st.draft.map(i=>({id:i.id,text:i.text.trim()}))});
   st.busy=true;st.msg='';st.err=false;paint();
   let r;try{r=await postJson(spec.url,body);}catch{r={status:0};}
   if(!st)return;st.busy=false;
   if(r.status===401){ctx.unauthorized();return;}
   if(r.status===200&&valid(r.json)){st.base=r.json;st.draft=clone(r.json.items);st.conflict=false;st.msg=spec.saved;st.err=false;paint();return;}
   if(r.status===409){st.conflict=true;st.msg='チェックイン項目は他の操作で更新されています。「最新を読み込む」で最新の内容に置き換えてから、もう一度編集してください（変更中の内容は置き換わります）。';st.err=true;paint();return;}
   if(r.status===400){st.msg=CODES[r.json?.code]||'入力内容を確認してください。';st.err=true;paint();return;}
   if(r.status===429){st.msg='操作が多すぎます。しばらく待ってからもう一度お試しください。';st.err=true;paint();return;}
   if(r.status===403||r.status===404){st.msg=spec.forbidden;st.err=true;paint();return;}
   st.msg='保存できたかどうかを確認できませんでした。「最新を読み込む」で保存済みかを確認してから、もう一度お試しください。';st.err=true;st.conflict=true;paint();
  }
  // 枠は呼び出し側が持つ。編集中（未保存の変更がある）は読み直さず、下書きを保つ。
  async function mount(c,el,opt){
   ctx=c;host=el;const token=++gen;controller?.abort();controller=null;
   if(!st)st=fresh();
   bind();
   if(editing()){paint();return;}
   // 読み込み済みなら読み直さない（イベント詳細の自動更新のたびに読取りを増やさない）。
   if(opt&&opt.lazy&&st.base&&Date.now()-(st.at||0)<60000){paint();return;}
   if(opt&&opt.lazy&&!opt.active){paint();return;}
   st=fresh();paint();
   if(opt&&opt.lazy){await later();if(token!==gen||!st||!host||!host.isConnected)return;}
   controller=new AbortController();
   try{const v=await read(spec.url,controller.signal);if(token!==gen||!st)return;st.base=v;st.at=Date.now();st.draft=clone(v.items);}
   catch(e){if(token!==gen||!st)return;if(e.unauthorized){ctx.unauthorized();return;}st.failed=true;}
   paint();
  }
  function reset(){gen++;controller?.abort();controller=null;st=null;ctx=null;host=null;}
  return {mount,reset,editing};
 }

 // サービス管理「イベントのプリセット設定」の枠。
 const preset=create({url:'/api/ui/checkin-item-presets',id:'admin-checkin-presets',title:'チェックイン項目',
  lead:'新しいイベントに最初から用意するチェックイン項目（受付時に参加者へ示す確認・対応事項）です。変更しても作成済みのイベントは変わりません。',
  saved:'保存しました。新しく作成するイベントから反映されます。',forbidden:'チェックイン項目の既定値を保存する権限がありません。'});
 function mountPreset(c){
  const anchor=c.app.querySelector('#admin-presets')||c.app.querySelector('#admin-users-moved');if(!anchor)return;
  let el=c.app.querySelector('#admin-checkin-presets');
  if(!el){el=document.createElement('section');el.className='panel';el.id='admin-checkin-presets';anchor.insertAdjacentElement('afterend',el);}
  return preset.mount(c,el);
 }
 // 画面を描いた直後は他の読取り（編集用の一覧など）が集中するため、少し待ってから読む（読取りの流量制限に当てない）。
 const later=()=>new Promise(r=>setTimeout(r,1200));
 const tabOn=b=>!!b&&b.getAttribute('aria-selected')==='true';
 // ---- イベント管理タブ：このイベントのチェックイン項目の編集 ----
 let evInst=null,evId=null;
 function mountEvent(c,eventId,host){
  if(!host||!eventId)return;
  if(!evInst||evId!==eventId){evInst?.reset();evId=eventId;evInst=create({url:'/api/ui/events/'+encodeURIComponent(eventId)+'/checkin-items',id:'event-checkin-items',title:'チェックイン項目',
   lead:'受付のあと、参加者とこのイベントの管理者に表示する確認・対応事項です。参加者の確認は記録するだけで、受付は確認を待たずに完了できます。',
   saved:'保存しました。参加者の確認は項目が変わるともう一度必要になります。',forbidden:'このイベントのチェックイン項目を編集する権限がありません。'});}
  let el=host.querySelector('#event-checkin-items');
  if(!el){el=document.createElement('section');el.id='event-checkin-items';el.className='panel checkin-items-edit';host.append(el);}
  return evInst.mount(c,el,{lazy:true,active:tabOn(host.closest('.manage-panel')?host.closest('.manage-panel').ownerDocument.querySelector('[data-event-tab="manage"]'):null)});
 }
 function resetEvent(){evInst?.reset();evInst=null;evId=null;}

 // ---- チェックインタブ：本人の確認と、管理者向けの確認状況 ----
 const cf={self:null,admin:null};
 const fmt=t=>{const d=new Date(t);return Number.isFinite(d.getTime())?d.toLocaleString('ja-JP',{month:'numeric',day:'numeric',hour:'2-digit',minute:'2-digit'}):'';};
 async function getJson(url){
  const r=await fetch(url,{cache:'no-store',credentials:'same-origin'});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok){const e=Error('status');e.status=r.status;throw e;}
  const t=await r.text();if(t.length>1048576)throw Error('size');return JSON.parse(t);
 }
 const HASH=/^[0-9a-f]{64}$/;
 const selfOk=v=>v&&typeof v==='object'&&typeof v.itemsHash==='string'&&HASH.test(v.itemsHash)&&Array.isArray(v.items)&&v.items.length<=COUNT_MAX&&v.items.every(i=>i&&typeof i.id==='string'&&typeof i.text==='string')&&typeof v.requested==='boolean'&&typeof v.confirmed==='boolean';
 function paintSelf(c){
  const host=c.app.querySelector('#checkin-self');if(!host)return;
  host.querySelectorAll('[data-checkin-confirm]').forEach(n=>n.remove());
  const d=c.data;if(!d||!d.items.length||!d.requested)return;
  const {esc}=c,box=document.createElement('div');box.setAttribute('data-checkin-confirm','');box.className='checkin-confirm';
  const list=d.items.map(i=>`<li>${esc(i.text)}</li>`).join('');
  const msg=c.msg?`<p class="notice${c.err?' error':''}" role="${c.err?'alert':'status'}" data-notice>${esc(c.msg)}</p>`:'';
  box.innerHTML=`<h3>確認・対応事項</h3><p class="tiny muted">受付の担当者が確認する事項です。内容を見て、確認できたら「確認しました」を押してください（受付は、押さなくても進められます）。</p><ol>${list}</ol>${d.confirmed?`<p class="tiny" role="status" data-confirmed>確認済みです${d.confirmedAt?'（'+esc(fmt(d.confirmedAt))+'）':''}。</p>`:`<div class="actions"><button type="button" class="primary" data-act="confirm"${c.busy?' disabled':''}>確認しました</button></div>`}${msg}`;
  host.append(box);
  box.querySelector('[data-act="confirm"]')?.addEventListener('click',()=>confirmSelf(c));
 }
 async function loadSelf(c){
  if(c.loading)return;c.loading=true;
  try{await later();if(cf.self!==c||!c.app.isConnected)return;const v=await getJson('/api/ui/events/'+encodeURIComponent(c.eventId)+'/checkin-confirmation');if(cf.self!==c)return;if(!selfOk(v))throw Error('shape');c.data=v;c.at=Date.now();c.fail=false;}
  catch(e){if(cf.self!==c)return;if(e.unauthorized){c.unauthorized?.();return;}c.fail=true;}
  finally{c.loading=false;}
  paintSelf(c);
 }
 async function confirmSelf(c){
  if(c.busy||!c.data)return;c.busy=true;c.msg='';c.err=false;paintSelf(c);
  let r;try{r=await postJson('/api/ui/events/'+encodeURIComponent(c.eventId)+'/checkin-confirmation',JSON.stringify({itemsHash:c.data.itemsHash}));}catch{r={status:0};}
  if(cf.self!==c)return;c.busy=false;
  if(r.status===401){c.unauthorized?.();return;}
  if(r.status===200&&selfOk(r.json)){c.data=r.json;c.msg='';c.err=false;paintSelf(c);return;}
  if(r.status===409){c.msg=r.json?.code==='itemsChanged'?'確認事項が更新されました。内容をもう一度ご確認ください。':'まだ確認できる状態ではありません。';c.err=true;await loadSelf(c);return;}
  c.msg='確認を記録できたかどうか分かりませんでした。表示を読み込み直してから、もう一度お試しください。';c.err=true;paintSelf(c);
 }
 // 本人（参加者・観覧者）側。イベント詳細を描き直すたびに呼ぶ。取得は20秒に1回まで。
 function syncSelf(c){
  const on=c.selfState==='performer'||c.selfState==='spectator';
  const key=c.userId+'|'+c.eventId;
  if(!on){cf.self=null;return;}
  if(!cf.self||cf.self.key!==key){cf.self={key,eventId:c.eventId,data:null,at:0,loading:false,busy:false,msg:'',err:false,fail:false};}
  const x=cf.self;x.app=c.app;x.esc=c.esc;x.unauthorized=c.unauthorized;
  paintSelf(x);if(tabOn(c.app.querySelector('[data-event-tab="checkin"]'))&&!x.loading&&(!x.data||Date.now()-x.at>20000))loadSelf(x);
 }
 // 管理者側：受付一覧の下に、確認事項と「確認済み／未確認」を出す。未確認でも受付は止めない。
 function paintAdmin(){
  const c=cf.admin;if(!c||!c.app)return;
  const pane=c.app.querySelector('.checkin-panel');if(!pane)return;
  pane.querySelectorAll('[data-checkin-admin]').forEach(n=>n.remove());
  const d=c.data;if(!d||!d.items.length)return;
  const {esc}=c,people=c.readers?c.readers():[],done=new Map((d.confirmations||[]).filter(x=>x.current).map(x=>[x.userId,x.confirmedAt]));
  const rows=people.map(p=>`<tr><td>${esc(p.displayName)}</td><td>${done.has(p.userId)?'確認済み'+(done.get(p.userId)?'（'+esc(fmt(done.get(p.userId)))+'）':''):'<strong>未確認</strong>'}</td></tr>`).join('');
  const box=document.createElement('div');box.setAttribute('data-checkin-admin','');box.className='checkin-confirm-admin';
  box.innerHTML=`<h3>確認・対応事項</h3><ol>${d.items.map(i=>`<li>${esc(i.text)}</li>`).join('')}</ol><p class="tiny muted">QRの読取り・コード入力・手動受付のあと、参加者と管理者の両方に表示されます。参加者が未確認でも受付は完了できます。</p>${rows?`<div class="table-wrap"><table><thead><tr><th>参加者</th><th>確認</th></tr></thead><tbody>${rows}</tbody></table></div>`:'<p class="tiny muted">QRの読取りか受付のあった参加者は、まだいません。</p>'}`;
  (pane.querySelector('.reception-history')||pane.querySelector('#checkin-content')||pane).after(box);
 }
 async function loadAdmin(c){
  if(c.loading)return;c.loading=true;
  try{await later();if(cf.admin!==c||!c.app.isConnected)return;
   const [items,conf]=await Promise.all([getJson('/api/ui/events/'+encodeURIComponent(c.eventId)+'/checkin-items'),getJson('/api/ui/events/'+encodeURIComponent(c.eventId)+'/checkin-confirmations')]);
   if(cf.admin!==c)return;
   if(!valid(items)||!conf||!Array.isArray(conf.confirmations))throw Error('shape');
   c.data={items:items.items,confirmations:conf.confirmations.filter(x=>x&&typeof x.userId==='string')};c.at=Date.now();
  }catch(e){if(cf.admin!==c)return;if(e.unauthorized){c.unauthorized?.();return;}}
  finally{c.loading=false;}
  paintAdmin();
 }
 function syncAdmin(c){
  if(!c.canManage){cf.admin=null;return;}
  const key=c.userId+'|'+c.eventId;
  if(!cf.admin||cf.admin.key!==key)cf.admin={key,eventId:c.eventId,data:null,at:0,loading:false};
  const x=cf.admin;x.app=c.app;x.esc=c.esc;x.unauthorized=c.unauthorized;x.readers=c.readers;
  paintAdmin();if(tabOn(c.app.querySelector('[data-event-tab="checkin"]'))&&!x.loading&&(!x.data||Date.now()-x.at>10000))loadAdmin(x);
 }
 // 管理者のQR読取り・手動受付の確認モーダルに、確認事項と「参加者はまだ確認していない」旨を出す。受付の完了は止めない。
 const mb={key:'',data:null,at:0,loading:false,boxes:new Set()};
 function paintModalBox(box){
  const q=box._ci;if(!q)return;
  const d=mb.key===q.eventId?mb.data:null;
  if(!d||!d.items.length){box.hidden=true;box.innerHTML='';return;}
  const {esc}=q,done=(d.confirmations||[]).some(x=>x.userId===q.userId&&x.current);
  box.hidden=false;
  box.innerHTML=`<h3>確認・対応事項</h3><ol>${d.items.map(i=>`<li>${esc(i.text)}</li>`).join('')}</ol><p class="tiny" role="status" data-confirm-state>${done?'参加者の確認：確認済みです。':'参加者の確認：まだ確認していません。受付は完了できます。'}</p>`;
 }
 async function loadModal(eventId){
  if(mb.loading)return;mb.loading=true;
  try{
   const [items,conf]=await Promise.all([getJson('/api/ui/events/'+encodeURIComponent(eventId)+'/checkin-items'),getJson('/api/ui/events/'+encodeURIComponent(eventId)+'/checkin-confirmations')]);
   if(!valid(items)||!conf||!Array.isArray(conf.confirmations))throw Error('shape');
   mb.key=eventId;mb.data={items:items.items,confirmations:conf.confirmations.filter(x=>x&&typeof x.userId==='string')};mb.at=Date.now();
  }catch{}
  finally{mb.loading=false;}
  for(const b of [...mb.boxes]){if(!b.isConnected){mb.boxes.delete(b);continue;}paintModalBox(b);}
 }
 function modalBlock(eventId,userId,esc){
  const box=document.createElement('div');box.setAttribute('data-checkin-modal','');box.className='checkin-confirm-modal';box.hidden=true;box._ci={eventId,userId,esc};
  mb.boxes.add(box);paintModalBox(box);
  if(mb.key!==eventId||Date.now()-mb.at>8000)loadModal(eventId);
  return box;
 }
 // event-view.js から、イベント詳細を描くたびに呼ぶ。c：{app,esc,eventId,userId,selfState,canManage,readers,unauthorized}
 function syncCheckin(c){c.reload=c.reload||(()=>{});if(c.editing)return;try{syncSelf(c);syncAdmin(c);}catch{}
  for(const b of c.app.querySelectorAll('[data-event-tab="checkin"],[data-event-tab="manage"]'))b.addEventListener('click',()=>setTimeout(()=>{try{syncSelf(c);syncAdmin(c);if(c.canManage&&!c.editing)mountEvent(c,c.eventId,c.app.querySelector('.manage-panel'));}catch{}},0));}
 function refreshAdmin(){try{paintAdmin();}catch{}}
 function resetCheckin(){cf.self=null;cf.admin=null;mb.key='';mb.data=null;mb.boxes.clear();resetEvent();}
 function reset(){preset.reset();resetCheckin();}
 return {create,mountPreset,mountEvent,syncCheckin,refreshAdmin,modalBlock,reset,editing:()=>preset.editing()||!!(evInst&&evInst.editing())};
})();
