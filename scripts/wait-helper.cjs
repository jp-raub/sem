'use strict';
// 上限つきの待ち。条件が成り立つまで間隔を空けて確かめ、上限を過ぎたら何を待っていたかを書いて失敗させる。
// `while (条件) await sleep(20)` のように上限のない待ちは、条件が起きないと検査全体の時間切れまで止まり、原因が見えない。
module.exports = async function waitUntil(cond, label, ms = 20000, step = 20) {
  const end = Date.now() + ms;
  while (!(await cond())) {
    if (Date.now() > end) throw new Error('待ち上限（' + ms + 'ms）: ' + label);
    await new Promise(r => setTimeout(r, step));
  }
};
