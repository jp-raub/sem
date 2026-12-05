// WP25 PR⑤：Push送信基盤（IPushSender／HttpPushSender／VAPID）と任意通知のPush配信（受付・NotificationWorker）。
// 合成データ・一時SQLite・偽の送信器・loopbackの偽HTTPサーバーだけ。実VAPID鍵・実Pushサービス・実端末へは接続しない。HostedServiceは登録せず RunOnceAsync を直接呼ぶ。
await HttpSenderChecks.RunAsync();
await WorkerChecks.RunAsync();
await SchedulerChecks.RunAsync(); // WP25 PR⑧：開催通知・準備通知の予約の照合と配信
await StartDeliveryChecks.RunAsync(); // WP25 PR⑨：本人の開始通知（PartStart）の配信
Env.CleanupTemplate();
Console.WriteLine($"Push送信・任意通知・開催通知・準備通知・本人の開始通知のPush配信 {Checks.Count}検査: 成功（合成データ・一時SQLite・偽の送信器・loopbackの偽サーバーのみ。実Push送信なし）");
