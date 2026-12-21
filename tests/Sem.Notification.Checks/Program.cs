// WP25 PR⑤：Push送信基盤（IPushSender／HttpPushSender／VAPID）と任意通知のPush配信（受付・NotificationWorker）。
// 合成データ・一時SQLite・偽の送信器・loopbackの偽HTTPサーバーだけ。実VAPID鍵・実Pushサービス・実端末へは接続しない。HostedServiceは登録せず RunOnceAsync を直接呼ぶ。
await HttpSenderChecks.RunAsync();
await WorkerChecks.RunAsync();
await ContentChecks.RunAsync(); // T71 PR③b：既存の通知（任意・開催）の本文（保護した鍵の復号・固定文・消去・復号できない行は本文なし）
await SchedulerChecks.RunAsync(); // WP25 PR⑧：開催通知・準備通知の予約の照合と配信
await StartDeliveryChecks.RunAsync(); // WP25 PR⑨：本人の開始通知（PartStart）の配信
await StartScopeChecks.RunAsync(); // T66：曲の開始通知の範囲（全曲一括／曲単位）
await NotificationSettingsDeliveryChecks.RunAsync(); // T64-1：イベントごとの通知設定（EventNotificationSettings）のPush宛先判定への反映
await EventMailChecks.RunAsync(); // T64-2：開催・準備・開始のメール配信（EventMailDeliveries。偽の送信器）
await RollbackNoticeChecks.RunAsync(); // T57 PR⑤：ロールバック後の知らせ（強制メール・強制Push・本文・他の通知の抑止規則の不変）
await BusinessMailChecks.RunAsync(); // WP25 PR⑩：登録・解除メールの送信（偽の送信器・loopbackの偽SMTP）
await DailyDigestChecks.RunAsync(); // WP25 PR⑪：管理者向け日次ダイジェストの作成と送信（偽の送信器）
await MailTemplateChecks.RunAsync(); // T30 第1段・第2段：メール文面テンプレートのレンダラーと送信経路への接続（既定文面が現行と同一出力・編集文面の差し込み・フォールバック）
await MailTemplateStoreChecks.RunAsync(); // T30 ③-2：メール文面の編集内容・共通項目の送信側の読み出し（表を直接用意。既定落ち・読めない表・他の種類への非影響）
await ManualMailChecks.RunAsync(); // T58 PR-3：任意通知のメール（受付・送信直前の再確認・強制・再試行・二重送信なし・秘密・他の通知への非影響・保持削除）
await RetentionChecks.RunAsync(); // 送信記録の保持日数による削除（NotificationWorker.Retention.cs）
Env.CleanupTemplate();
Console.WriteLine($"Push送信・任意通知・開催通知・準備通知・本人の開始通知のPush配信・登録解除メール・開催準備開始のメール・管理者向け日次ダイジェストの送信・任意通知のメール・保持日数による削除 {Checks.Count}検査: 成功（合成データ・一時SQLite・偽の送信器・loopbackの偽サーバーのみ。実Push・実メール送信なし）");
