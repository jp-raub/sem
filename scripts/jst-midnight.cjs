'use strict';
// 日本時間の0時またぎで検査の結果が変わらないようにする。
// 多くの検査は「今日（日本時間）」の日付でイベントを作り、サーバーは本物の時計で「今日」を判定する。
// 検査の実行中に日本時間の0時をまたぐと、作ったイベントが「昨日」になり、開催日の判定や表示が変わって失敗する。
// そこで、0時まで WINDOW 以内に始まる実行は、0時を過ぎてから始める（実行時間より長い窓を取る）。
// JOB_WINDOW_MS：ジョブの先頭で待つ窓。ジョブ全体（最長で約20〜25分）が0時をまたがないよう、各検査の窓（WINDOW_MS）より長く取る。
// 各検査の先頭の待ち（WINDOW_MS）はstepの上限（2〜8分）で打ち切られるため、待ちはジョブの先頭の専用stepに寄せる。
const WINDOW_MS = 15 * 60000, JOB_WINDOW_MS = 30 * 60000, DAY_MS = 86400000, JST_MS = 9 * 3600000, SETTLE_MS = 10000;

// 今から待つべきミリ秒（0なら待たない）。now は UNIX ミリ秒。
function msUntilSafeStart(now, windowMs = WINDOW_MS) {
  const toMidnight = DAY_MS - ((now + JST_MS) % DAY_MS);
  return toMidnight <= windowMs ? toMidnight + SETTLE_MS : 0;
}

async function waitForSafeStart(log = console.log, windowMs = WINDOW_MS) {
  const wait = msUntilSafeStart(Date.now(), windowMs);
  if (wait <= 0) return 0;
  log('日本時間の0時まで' + Math.ceil((wait - SETTLE_MS) / 1000) + '秒。日付をまたいで結果が変わらないよう、0時を過ぎてから始めます。');
  await new Promise(r => setTimeout(r, wait));
  return wait;
}

module.exports = { msUntilSafeStart, waitForSafeStart, WINDOW_MS, JOB_WINDOW_MS };
