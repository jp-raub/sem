'use strict';
// ジョブ内で集中検査（SEM_FOCUSED_*）を2本のレーンに分けて並列に流すための補助（テスト高速化 手順5）。
//
// 仕組み：ジョブ環境変数 SEM_BROWSER_BACKGROUND に「後ろへ回す区画のキー（SEM_FOCUSED_ の後ろ）」をカンマ区切りで置く。
//  - 最初に product-authentication-browser.cjs を実行したstepが、背景レーンを1本だけ起動する（detached）。
//    背景レーンは該当キーの区画を順に、port移動量（SEM_BROWSER_PORT_OFFSET=100）を付けた子プロセスとして実行し、
//    /tmp/sem-lanes/<KEY>.log と <KEY>.rc へ書く。区画の検査内容・合否の判定は子が従来どおり行う。
//  - 該当キーのstep（ジョブの後ろに置く）は、検査を再実行せず、背景の結果（log）を表示して同じ終了コードで終わる。
//  - 背景レーンが生きていない・起動できない場合は、そのstepで従来どおり前景で実行する（検査を省略しない）。
// 手動実行（SEM_BROWSER_BACKGROUND なし）の挙動は変えない。
const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');

const DIR = process.env.SEM_LANE_DIR || '/tmp/sem-lanes';
const OFFSET_STEP = 100; // レーンiのport移動量は 100*(i+1)。モジュールのport幅（約60）と前景（0）と重ならない
const SECTION_LIMIT_MS = 12 * 60 * 1000;
const sleep = ms => new Promise(r => setTimeout(r, ms));
const lanes = () => (process.env.SEM_BROWSER_BACKGROUND || '').split(';').map(l => l.split(',').map(x => x.trim()).filter(Boolean)).filter(l => l.length > 0);
const keys = () => lanes().flat();
const currentKey = () => Object.keys(process.env).filter(k => k.startsWith('SEM_FOCUSED_') && process.env[k] === '1').map(k => k.slice('SEM_FOCUSED_'.length))[0] || null;
const alive = pid => { try { process.kill(pid, 0); return true; } catch { return false; } };
const read = f => { try { return fs.readFileSync(f, 'utf8'); } catch { return null; } };

function startRunner() {
  try { fs.mkdirSync(DIR); } catch (e) { if (e.code === 'EEXIST') return; throw e; }
  const out = fs.openSync(path.join(DIR, 'runner.log'), 'a');
  const child = spawn(process.execPath, [__filename, '--run'], { detached: true, stdio: ['ignore', out, out], env: process.env });
  fs.writeFileSync(path.join(DIR, 'runner.pid'), String(child.pid));
  child.unref();
}

async function runSection(key, offset) {
  const log = fs.openSync(path.join(DIR, key + '.log'), 'w');
  const env = { ...process.env, ['SEM_FOCUSED_' + key]: '1', SEM_BROWSER_PORT_OFFSET: String(offset), SEM_LANE_CHILD: '1' };
  delete env.SEM_BROWSER_BACKGROUND;
  for (const k of Object.keys(env)) if (k.startsWith('SEM_FOCUSED_') && k !== 'SEM_FOCUSED_' + key) delete env[k]; // 起動したstepの区画キーを引き継がない
  const started = Date.now();
  const rc = await new Promise(resolve => {
    const c = spawn(process.execPath, [path.join(__dirname, 'product-authentication-browser.cjs')], { stdio: ['ignore', log, log], env });
    const timer = setTimeout(() => { fs.writeSync(log, `\n[レーン] 区画 ${key} が ${SECTION_LIMIT_MS / 60000} 分を超えたため打ち切り\n`); c.kill('SIGKILL'); }, SECTION_LIMIT_MS);
    c.on('exit', code => { clearTimeout(timer); resolve(code === null ? 1 : code); });
    c.on('error', () => { clearTimeout(timer); resolve(1); });
  });
  fs.writeFileSync(path.join(DIR, key + '.rc'), String(rc));
  fs.writeSync(log, `\n[レーン] 区画 ${key} 終了 rc=${rc} ${Math.round((Date.now() - started) / 1000)}秒（port移動量 ${offset}）\n`);
}

async function runner() {
  // レーンは互いに並列、レーン内は順に実行する。
  await Promise.all(lanes().map(async (lane, i) => { for (const key of lane) await runSection(key, OFFSET_STEP * (i + 1)); }));
}

// product-authentication-browser.cjs の先頭から呼ぶ。true を返したら、そのstepはここで完結している（呼び出し側は何もしない）。
async function handle() {
  const bg = keys();
  if (bg.length === 0 || process.env.SEM_LANE_CHILD === '1') return false;
  startRunner();
  const key = currentKey();
  if (!key || !bg.includes(key)) return false;
  const pid = Number(read(path.join(DIR, 'runner.pid')) || 0);
  for (;;) {
    const rc = read(path.join(DIR, key + '.rc'));
    if (rc !== null) {
      process.stdout.write(`[レーン] 背景で実行済みの区画 ${key} の結果を表示（rc=${rc.trim()}）\n`);
      process.stdout.write(read(path.join(DIR, key + '.log')) || '');
      process.exitCode = Number(rc) === 0 ? 0 : 1;
      return true;
    }
    if (!pid || !alive(pid)) {
      process.stdout.write(`[レーン] 背景レーンが動いていないため、区画 ${key} をこのstepで実行する\n`);
      return false;
    }
    await sleep(2000);
  }
}

module.exports = { handle };
if (require.main === module && process.argv[2] === '--run') runner().catch(e => { console.error(e); process.exit(1); });
