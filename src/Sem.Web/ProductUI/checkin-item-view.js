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
   const bar=dirty()?`<div class="actions"><button type="button" class="primary" data-act="save"${lock}>保存</button><button type="button" class="compact" data-act="revert"${lock}>変更を取り消す</button></div>`:'';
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
   const bar=host.querySelector('.actions [data-act="save"]')?.closest('.actions');
   if(dirty()&&!bar||!dirty()&&bar)paint();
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
  async function mount(c,el){
   ctx=c;host=el;const token=++gen;controller?.abort();controller=null;
   if(!st)st=fresh();
   bind();
   if(editing()){paint();return;}
   st=fresh();paint();
   controller=new AbortController();
   try{const v=await read(spec.url,controller.signal);if(token!==gen||!st)return;st.base=v;st.draft=clone(v.items);}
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
 function reset(){preset.reset();}
 return {create,mountPreset,reset,editing:()=>preset.editing()};
})();
