'use strict';
// サービス管理の「イベントプリセット設定」（フェーズ・タイムテーブル・イベント設問）。全体管理者だけ。
// 管理者がサービス全体の初期値を用意し、イベントの新規作成時にコピーされる。作成済みのイベントは変わらない。
// 送信先は GET /api/ui/event-presets と POST /api/ui/event-presets/{phases|timetable|questions} だけ。区画ごとに版を持ち、区画ごとに編集・保存する。
// 守ること：端末（Web Storage）・URL・consoleへ内容を出さない。保存は二重送信を防ぎ、結果が分からないときは同じ操作番号で再送して確認する（サーバーは冪等）。
// 成功は保存応答を確認してからだけ表示し、通信失敗を「保存済み」と表示しない。
window.SemEventPresetView=(()=>{
 const URL_BASE='/api/ui/event-presets';
 const PHASE_MAX=50,PHASE_NAME_MAX=100,QUESTION_MAX=50,QUESTION_TEXT_MAX=200,SECONDS_MAX=86400;
 const ICONS=['🎵','💿','🎤'];
 const SPEC={
  phases:{id:'admin-event-phase-presets',title:'フェーズ',lead:'新しいイベントに最初から用意するフェーズ（非表示・閲覧に続けて追加）。開始・終了日時は入れず、イベントごとに設定します。'},
  timetable:{id:'admin-event-timetable-presets',title:'タイムテーブル',lead:'新しいイベントの曲パートの準備時間・開始時間の丸め・時刻と所要時間の表示形式・曲のアイコンの初期値です。'},
  questions:{id:'admin-event-question-presets',title:'イベント設問',lead:'新しいイベントに最初から用意する設問（使用中の状態でコピーされます）。'}
 };
 const ORDER=['phases','timetable','questions'];
 const FIELD={phases:'items',timetable:'settings',questions:'items'};
 const CODES={
  name:'フェーズ名は1〜100字で入力してください（改行・制御文字は使えません）。',duplicate:'フェーズ名が重複しています（大文字・小文字の違いは同じ名前として扱います）。',
  maxPicks:'参加枠は -1（無制限）または0〜999の整数で入力してください。',count:'登録できる件数の上限を超えています。',
  text:'設問文は1〜200字で入力してください（改行・制御文字は使えません）。',type:'設問の種類を選んでください。',
  publicText:'本文の公開は、種類が「自由記述」で集計も公開する設問だけ選べます。',
  defaultPrepSeconds:'準備時間は0〜86400秒の整数で入力してください。',clockFormat:'時計の表示形式を選んでください。',durationFormat:'所要時間の表示形式を選んでください。',songIcon:'曲のアイコンを選んでください。'
 };
 const UNKNOWN='保存できたかどうかを確認できませんでした。保存済みの可能性があります。「保存結果を確認する」を押すと同じ内容で再送して確認します（保存済みなら二重には保存されません）。下書きは保持しています。';
 const LONE=/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/;
 const CTRL=/[\u0000-\u001f\u007f-\u009f]/;
 const uuid=()=>crypto.randomUUID?crypto.randomUUID():'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g,c=>{const r=crypto.getRandomValues(new Uint8Array(1))[0]&15;return (c==='x'?r:(r&3|8)).toString(16);});
 let ctx=null,gen=0,controller=null,state=null;
 const fresh=()=>({base:null,draft:null,op:null,busy:false,msg:'',err:false,conflict:false,unknown:false,failed:false});
 const newState=()=>Object.fromEntries(ORDER.map(k=>[k,fresh()]));
 const editing=()=>!!state&&ORDER.some(k=>state[k].draft!==null);
 const clone=v=>JSON.parse(JSON.stringify(v));
 const textOk=(t,max)=>t.length>=1&&t.length<=max&&!CTRL.test(t)&&!LONE.test(t);

 // ---- 読み取り投影（形が違えば受け入れない） ----
 const isObj=(v,keys)=>v&&typeof v==='object'&&!Array.isArray(v)&&Object.keys(v).sort().join(',')===keys.split(',').sort().join(',');
 const ver=v=>Number.isSafeInteger(v)&&v>=0;
 function validSection(k,s){
  if(!isObj(s,'version,'+FIELD[k])||!ver(s.version))return false;
  if(k==='phases')return Array.isArray(s.items)&&s.items.length<=PHASE_MAX&&s.items.every(p=>isObj(p,'name,maxPicks')&&typeof p.name==='string'&&Number.isInteger(p.maxPicks)&&p.maxPicks>=-1&&p.maxPicks<=999);
  if(k==='questions')return Array.isArray(s.items)&&s.items.length<=QUESTION_MAX&&s.items.every(q=>isObj(q,'text,type,required,public,publicText')&&typeof q.text==='string'&&['YesNo','Text'].includes(q.type)&&['required','public','publicText'].every(f=>typeof q[f]==='boolean'));
  const t=s.settings;
  return isObj(t,'defaultPrepSeconds,roundStarts,clockFormat,durationFormat,songIcon')&&Number.isInteger(t.defaultPrepSeconds)&&t.defaultPrepSeconds>=0&&t.defaultPrepSeconds<=SECONDS_MAX&&typeof t.roundStarts==='boolean'&&['seconds','minutes'].includes(t.clockFormat)&&['units','colon'].includes(t.durationFormat)&&ICONS.includes(t.songIcon);
 }
 const validAll=v=>isObj(v,'phases,timetable,questions')&&ORDER.every(k=>validSection(k,v[k]));
 async function read(signal){
  const r=await fetch(URL_BASE,{cache:'no-store',credentials:'same-origin',signal});
  if(r.status===401){const e=Error('unauthorized');e.unauthorized=true;throw e;}
  if(!r.ok)throw Error('event-presets');
  const t=await r.text();if(t.length>1048576)throw Error('event-presets');
  const v=JSON.parse(t);if(!validAll(v))throw Error('event-presets');
  return v;
 }
 async function postJson(url,body){
  const c=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin'});
  if(c.status===401)return {status:401};
  if(!c.ok)return {status:0};
  const token=(await c.json()).token;if(typeof token!=='string')return {status:0};
  const r=await fetch(url,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body});
  let json=null;try{const t=await r.text();if(t.length<=1048576)json=JSON.parse(t);}catch{json=null;}
  return {status:r.status,json};
 }

 // ---- 下書き・送信内容 ----
 const toDraft=(k,s)=>k==='timetable'?clone(s.settings):s.items.map(x=>({...x}));
 const wire=(k,d)=>k==='phases'?d.map(p=>({name:String(p.name).trim(),maxPicks:Number(p.maxPicks)}))
  :k==='questions'?d.map(q=>({text:String(q.text).trim(),type:q.type,required:!!q.required,public:!!q.public,publicText:q.type==='Text'&&!!q.public&&!!q.publicText}))
  :{defaultPrepSeconds:Number(d.defaultPrepSeconds),roundStarts:!!d.roundStarts,clockFormat:d.clockFormat,durationFormat:d.durationFormat,songIcon:d.songIcon};
 const baseWire=(k,s)=>JSON.stringify(wire(k,toDraft(k,s)));
 const dirty=k=>{const st=state[k];return st.draft!==null&&JSON.stringify(wire(k,st.draft))!==baseWire(k,st.base);};
 function check(k,d){
  if(k==='phases'){
   if(d.length>PHASE_MAX)return CODES.count;
   const seen=new Set();
   for(const p of d){const n=String(p.name).trim();if(!textOk(n,PHASE_NAME_MAX))return CODES.name;if(!Number.isInteger(Number(p.maxPicks))||String(p.maxPicks).trim()===''||Number(p.maxPicks)<-1||Number(p.maxPicks)>999)return CODES.maxPicks;if(seen.has(n.toUpperCase()))return CODES.duplicate;seen.add(n.toUpperCase());}
  }else if(k==='questions'){
   if(d.length>QUESTION_MAX)return CODES.count;
   for(const q of d)if(!textOk(String(q.text).trim(),QUESTION_TEXT_MAX))return CODES.text;
  }else{
   const n=Number(d.defaultPrepSeconds);if(String(d.defaultPrepSeconds).trim()===''||!Number.isInteger(n)||n<0||n>SECONDS_MAX)return CODES.defaultPrepSeconds;
  }
  return '';
 }

 // ---- 表示 ----
 const picks=n=>n<0?'無制限':n===0?'登録を受けない':n+'人';
 const TYPE={YesNo:'はい／いいえ',Text:'自由記述'};
 function viewBody(k,s){
  const {esc}=ctx;
  if(k==='phases')return s.items.length===0?'<p class="tiny muted" data-empty>追加するフェーズはありません（非表示・閲覧の2つだけで作成されます）。</p>':`<div class="table-wrap"><table><thead><tr><th>フェーズ名</th><th>参加枠</th></tr></thead><tbody>${s.items.map(p=>`<tr><td>${esc(p.name)}</td><td>${esc(picks(p.maxPicks))}</td></tr>`).join('')}</tbody></table></div>`;
  if(k==='questions')return s.items.length===0?'<p class="tiny muted" data-empty>設問はありません。</p>':`<div class="table-wrap"><table><thead><tr><th>設問</th><th>種類</th><th>必須</th><th>集計の公開</th><th>本文の公開</th></tr></thead><tbody>${s.items.map(q=>`<tr><td>${esc(q.text)}</td><td>${esc(TYPE[q.type])}</td><td>${q.required?'必須':'任意'}</td><td>${q.public?'公開':'非公開'}</td><td>${q.type==='Text'?(q.publicText?'公開':'非公開'):'—'}</td></tr>`).join('')}</tbody></table></div>`;
  const t=s.settings;
  return `<dl class="preset-defaults"><div><dt>曲パートの準備時間</dt><dd>${esc(String(t.defaultPrepSeconds))}秒</dd></div><div><dt>開始時間の丸め</dt><dd>${t.roundStarts?'あり':'なし'}</dd></div><div><dt>時刻の表示形式</dt><dd>${t.clockFormat==='seconds'?'時:分:秒':'時:分'}</dd></div><div><dt>所要時間の表示形式</dt><dd>${t.durationFormat==='units'?'分・秒の単位つき':'コロン区切り'}</dd></div><div data-unlisted><dt>曲のアイコン</dt><dd>${esc(t.songIcon)}</dd></div></dl>`;
 }
 function editBody(k,st){
  const {esc}=ctx,d=st.draft,lock=st.busy||st.unknown?' disabled':'';
  const move=(i,dir,dis)=>`<button type="button" class="compact" data-act="move" data-i="${i}" data-dir="${dir}" aria-label="${dir<0?'上へ':'下へ'}"${dis||lock?' disabled':''}>${dir<0?'↑':'↓'}</button>`;
  if(k==='phases')return `<div class="table-wrap"><table><thead><tr><th>フェーズ名</th><th>参加枠（-1＝無制限／0＝登録を受けない）</th><th>操作</th></tr></thead><tbody>${d.map((p,i)=>`<tr><td><input data-f="name" data-i="${i}" maxlength="${PHASE_NAME_MAX}" value="${esc(p.name)}" aria-label="フェーズ名 ${i+1}"${lock}></td><td><input data-f="maxPicks" data-i="${i}" type="number" min="-1" max="999" step="1" value="${esc(String(p.maxPicks))}" aria-label="参加枠 ${i+1}"${lock}></td><td><div class="actions">${move(i,-1,i===0)}${move(i,1,i===d.length-1)}<button type="button" class="compact danger" data-act="del" data-i="${i}" aria-label="フェーズ ${i+1} を削除"${lock}>削除</button></div></td></tr>`).join('')}</tbody></table></div>${d.length===0?'<p class="tiny muted" data-empty>追加するフェーズはありません。</p>':''}<button type="button" class="compact" data-act="add"${d.length>=PHASE_MAX||lock?' disabled':''}>＋ フェーズを追加</button>`;
  if(k==='questions')return `<div class="table-wrap"><table><thead><tr><th>設問</th><th>種類</th><th>必須</th><th>集計の公開</th><th>本文の公開</th><th>操作</th></tr></thead><tbody>${d.map((q,i)=>`<tr><td><input data-f="text" data-i="${i}" maxlength="${QUESTION_TEXT_MAX}" value="${esc(q.text)}" aria-label="設問文 ${i+1}"${lock}></td><td><select data-f="type" data-i="${i}" aria-label="種類 ${i+1}"${lock}><option value="YesNo"${q.type==='YesNo'?' selected':''}>はい／いいえ</option><option value="Text"${q.type==='Text'?' selected':''}>自由記述</option></select></td><td><input type="checkbox" data-f="required" data-i="${i}" aria-label="必須 ${i+1}"${q.required?' checked':''}${lock}></td><td><input type="checkbox" data-f="public" data-i="${i}" aria-label="集計の公開 ${i+1}"${q.public?' checked':''}${lock}></td><td><input type="checkbox" data-f="publicText" data-i="${i}" aria-label="本文の公開 ${i+1}"${q.publicText&&q.type==='Text'&&q.public?' checked':''}${q.type==='Text'&&q.public&&!lock?'':' disabled'}></td><td><div class="actions">${move(i,-1,i===0)}${move(i,1,i===d.length-1)}<button type="button" class="compact danger" data-act="del" data-i="${i}" aria-label="設問 ${i+1} を削除"${lock}>削除</button></div></td></tr>`).join('')}</tbody></table></div>${d.length===0?'<p class="tiny muted" data-empty>設問はありません。</p>':''}<button type="button" class="compact" data-act="add"${d.length>=QUESTION_MAX||lock?' disabled':''}>＋ 設問を追加</button>`;
  const opt=(v,t,cur)=>`<option value="${esc(v)}"${v===cur?' selected':''}>${esc(t)}</option>`;
  return `<div class="form-grid"><label><span class="compact-caption">曲パートの準備時間（秒）</span><input data-f="defaultPrepSeconds" type="number" min="0" max="${SECONDS_MAX}" step="1" value="${esc(String(d.defaultPrepSeconds))}"${lock}></label><label><span class="compact-caption">開始時間の丸め</span><select data-f="roundStarts"${lock}>${opt('true','あり',String(d.roundStarts))}${opt('false','なし',String(d.roundStarts))}</select></label><label><span class="compact-caption">時刻の表示形式</span><select data-f="clockFormat"${lock}>${opt('seconds','時:分:秒',d.clockFormat)}${opt('minutes','時:分',d.clockFormat)}</select></label><label><span class="compact-caption">所要時間の表示形式</span><select data-f="durationFormat"${lock}>${opt('units','分・秒の単位つき',d.durationFormat)}${opt('colon','コロン区切り',d.durationFormat)}</select></label><label data-unlisted><span class="compact-caption">曲のアイコン</span><select data-f="songIcon"${lock}>${ICONS.map(i=>opt(i,i,d.songIcon)).join('')}</select></label></div>`;
 }
 function panelHtml(k){
  const {esc}=ctx,spec=SPEC[k],st=state[k];
  if(st.failed||!st.base)return `<section class="panel" id="${spec.id}"><h2>${esc(spec.title)}</h2><p role="alert">イベントプリセットを表示できません。全体管理者の現在権限・保存済み記録・通信を確認できません。0件という意味ではありません。</p><button type="button" class="compact" data-act="retry">再読み込み</button></section>`;
  const isEdit=st.draft!==null,lock=st.busy;
  const head=!isEdit?`<button type="button" class="compact begin-section" data-act="begin" aria-label="${esc(spec.title)}のプリセットを編集">✎ 編集</button>`:'';
  const notice=st.msg?`<p class="notice${st.err?' error':''}" role="${st.err?'alert':'status'}" data-notice>${esc(st.msg)}</p>`:'';
  const conflict=isEdit&&st.conflict?`<div class="actions"><button type="button" class="compact" data-act="reload"${lock?' disabled':''}>最新を読み込む</button></div>`:'';
  const bar=isEdit?`<div class="actions preset-save"><button type="button" class="primary" data-act="save"${lock||!st.unknown&&!dirty(k)?' disabled':''}>${st.unknown?'保存結果を確認する':'保存'}</button><button type="button" class="compact" data-act="cancel"${lock?' disabled':''}>キャンセル</button></div>`:'';
  return `<section class="panel" id="${spec.id}" data-section="${k}"><h2>${esc(spec.title)}</h2>${head}<p class="tiny muted">${esc(spec.lead)}変更しても作成済みのイベントは変わりません。</p>${notice}${conflict}${isEdit?editBody(k,st):viewBody(k,st.base)}${bar}</section>`;
 }
 function paint(k){
  const el=document.getElementById(SPEC[k].id);if(!el||!ctx)return;
  const active=document.activeElement,key=el.contains(active)?[active.dataset?.f,active.dataset?.i,active.dataset?.act]:null,pos=active&&typeof active.selectionStart==='number'?active.selectionStart:null;
  el.outerHTML=panelHtml(k);bind(k);
  if(key){const next=document.getElementById(SPEC[k].id);const sel=key[2]?`[data-act="${key[2]}"]${key[1]!==undefined?`[data-i="${key[1]}"]`:''}`:`[data-f="${key[0]}"][data-i="${key[1]}"]`;const t=next?.querySelector(sel);if(t){t.focus({preventScroll:true});if(pos!==null&&typeof t.setSelectionRange==='function'){try{t.setSelectionRange(pos,pos);}catch{/* number・checkboxは位置を持たない */}}}}
 }

 // ---- 操作 ----
 function begin(k){const st=state[k];if(st.draft!==null||!st.base)return;st.draft=toDraft(k,st.base);st.op=null;st.msg='';st.err=false;st.conflict=false;st.unknown=false;paint(k);}
 function cancel(k){const st=state[k];if(st.busy)return;st.draft=st.base?toDraft(k,st.base):null;st.op=null;st.msg='';st.err=false;st.conflict=false;st.unknown=false;paint(k);}
 function touch(k){const st=state[k];st.op=null;st.msg='';st.err=false;st.unknown=false;}
 function edit(k,t){
  const st=state[k],f=t.dataset.f,i=Number(t.dataset.i);if(st.busy||st.unknown)return false;
  if(k==='timetable'){const d=st.draft;if(f==='defaultPrepSeconds')d.defaultPrepSeconds=t.value;else if(f==='roundStarts')d.roundStarts=t.value==='true';else d[f]=t.value;touch(k);paintSave(k);return false;}
  const row=st.draft[i];if(!row)return false;
  if(['required','public','publicText'].includes(f))row[f]=t.checked;
  else if(f==='maxPicks')row.maxPicks=t.value;else row[f]=t.value;
  touch(k);
  if(k==='questions'&&(f==='type'||f==='public')){if(row.type!=='Text'||!row.public)row.publicText=false;return true;}
  paintSave(k);return false;
 }
 // 入力中は再描画せず、保存ボタンの状態だけ更新する（フォーカスを保つ）。
 function paintSave(k){const el=document.getElementById(SPEC[k].id),b=el?.querySelector('[data-act="save"]'),st=state[k];if(b){b.disabled=st.busy||!st.unknown&&!dirty(k);b.textContent=st.unknown?'保存結果を確認する':'保存';}el?.querySelector('[data-notice]')?.remove();}
 function act(k,t){
  const st=state[k],a=t.dataset.act,i=Number(t.dataset.i);
  if(a==='begin')return begin(k);
  if(a==='cancel')return cancel(k);
  if(a==='retry')return ctx.reload();
  if(a==='reload')return reloadLatest(k);
  if(a==='save')return save(k);
  if(st.busy||st.unknown||st.draft===null)return;
  if(a==='add'){touch(k);st.draft.push(k==='phases'?{name:'',maxPicks:0}:{text:'',type:'YesNo',required:false,public:false,publicText:false});paint(k);const rows=document.querySelectorAll('#'+SPEC[k].id+' tbody tr');rows[rows.length-1]?.querySelector('input')?.focus();return;}
  if(a==='del'){touch(k);st.draft.splice(i,1);paint(k);return;}
  if(a==='move'){const j=i+Number(t.dataset.dir);if(j<0||j>=st.draft.length)return;touch(k);[st.draft[i],st.draft[j]]=[st.draft[j],st.draft[i]];paint(k);}
 }
 function bind(k){
  const el=document.getElementById(SPEC[k].id);if(!el)return;
  el.onclick=e=>{const t=e.target.closest('[data-act]');if(t&&el.contains(t)&&!t.disabled)act(k,t);};
  const onInput=e=>{const t=e.target;if(!t.dataset?.f||state[k].draft===null)return;if(t.type==='checkbox'||t.tagName==='SELECT'){if(edit(k,t))paint(k);else paintSave(k);}else edit(k,t);};
  el.oninput=onInput;el.onchange=e=>{if(e.target.type==='checkbox'||e.target.tagName==='SELECT')onInput(e);};
 }
 async function reloadLatest(k){
  const st=state[k];if(st.busy)return;
  try{const v=await read();if(!state)return;ORDER.forEach(x=>{if(x===k||state[x].draft===null){state[x].base=v[x];state[x].failed=false;}});st.draft=toDraft(k,st.base);st.op=null;st.conflict=false;st.unknown=false;st.msg='最新の内容を読み込みました。下書きを最新の内容に置き換えています。';st.err=false;paint(k);}
  catch(e){if(e.unauthorized){ctx.unauthorized();return;}st.msg='最新の内容を読み込めませんでした。';st.err=true;paint(k);}
 }
 async function save(k){
  const st=state[k];if(st.busy||st.draft===null)return;
  const problem=st.unknown?'':check(k,st.draft);
  if(problem){st.msg=problem;st.err=true;paint(k);return;}
  if(!st.unknown&&!dirty(k))return;
  if(!st.op)st.op={id:uuid(),version:st.base.version,body:wire(k,st.draft)};
  const op=st.op;st.busy=true;st.msg='';st.err=false;paint(k);
  let r;try{r=await postJson(URL_BASE+'/'+k,JSON.stringify({operationId:op.id,version:op.version,[FIELD[k]]:op.body}));}catch{r={status:0};}
  if(!state)return;st.busy=false;
  if(r.status===401){ctx.unauthorized();return;}
  if(r.status===200&&r.json&&validAll(r.json)){
   ORDER.forEach(x=>{if(x===k||state[x].draft===null)state[x].base=r.json[x];});
   st.draft=toDraft(k,st.base);st.op=null;st.unknown=false;st.conflict=false;st.msg='保存しました。新しく作成するイベントから反映されます。';st.err=false;paint(k);return;
  }
  if(r.status===409){const code=r.json?.code;st.unknown=false;st.op=null;
   if(code==='presetVersion'){st.conflict=true;st.msg='このプリセットは他の操作で更新されています。「最新を読み込む」で最新の内容に置き換えてから、もう一度編集してください（下書きは破棄されます）。';}
   else st.msg='この操作番号は別の内容で使用済みです。内容を確認して、もう一度保存してください。';
   st.err=true;paint(k);return;}
  if(r.status===400){st.op=null;st.unknown=false;st.msg=CODES[r.json?.code]||'入力内容を確認してください。';st.err=true;paint(k);return;}
  if(r.status===429){st.msg='操作が多すぎます。しばらく待ってからもう一度お試しください。';st.err=true;paint(k);return;}
  if(r.status===403||r.status===404){st.msg='このプリセットを保存する権限がありません。';st.err=true;st.op=null;paint(k);return;}
  st.unknown=true;st.msg=UNKNOWN;st.err=true;paint(k);
 }

 // ---- 画面への取り付け ----
 // 固定ヘッダーの下へ潜らないよう、区画へ移動・スクロールしたときの上の余白を取る（メニューのリンクからの移動も同じ）。
 function style(){if(document.getElementById('sem-event-preset-style'))return;const e=document.createElement('style');e.id='sem-event-preset-style';e.textContent='#admin-event-presets>section{position:relative;scroll-margin-top:96px}#admin-event-presets .preset-defaults{display:grid;grid-template-columns:repeat(auto-fit,minmax(10rem,1fr));gap:.5rem 1rem;margin:.5rem 0}#admin-event-presets .preset-defaults dt{font-size:.8rem;color:var(--muted)}#admin-event-presets .preset-defaults dd{margin:0}#admin-event-presets table input:not([type=checkbox]),#admin-event-presets table select{width:100%;min-width:6rem}';document.head.append(e);}
 function insert(){
  style();
  const anchor=ctx.app.querySelector('#admin-presets')||ctx.app.querySelector('#admin-users-moved');if(!anchor)return false;
  ctx.app.querySelector('#admin-event-presets')?.remove();
  anchor.insertAdjacentHTML('afterend','<div id="admin-event-presets">'+ORDER.map(k=>state[k].base||state[k].failed?panelHtml(k):`<section class="panel" id="${SPEC[k].id}"><h2>${ctx.esc(SPEC[k].title)}</h2><p role="status">読み込んでいます。</p></section>`).join('')+'</div>');
  ORDER.forEach(bind);return true;
 }
 async function mount(c){
  ctx=c;const token=++gen;controller?.abort();controller=null;
  if(!state)state=newState();
  if(editing()){insert();return;} // 編集中は読み直さず、下書きを保つ。
  ORDER.forEach(k=>{state[k]=fresh();});
  if(!insert())return;
  controller=new AbortController();
  try{
   const v=await read(controller.signal);if(token!==gen||!state)return;
   ORDER.forEach(k=>{state[k].base=v[k];state[k].draft=toDraft(k,v[k]);}); // 最初から編集できる状態で表示する（2026-12-30 指示）
  }catch(e){
   if(token!==gen||!state)return;
   if(e.unauthorized){ctx.unauthorized();return;}
   ORDER.forEach(k=>{state[k].failed=true;});
  }
  insert();
 }
 function reset(){gen++;controller?.abort();controller=null;state=null;ctx=null;}
 return {mount,reset,editing,read};
})();
