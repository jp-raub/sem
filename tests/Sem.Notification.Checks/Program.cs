// WP25 PR⑤：Push送信基盤（IPushSender／HttpPushSender／VAPID）と任意通知のPush配信（受付・NotificationWorker）。
// 合成データ・一時SQLite・偽の送信器・loopbackの偽HTTPサーバーだけ。実VAPID鍵・実Pushサービス・実端末へは接続しない。HostedServiceは登録せず RunOnceAsync を直接呼ぶ。
var part = args.Length == 2 && args[0] == "--part" ? args[1] : null; // CIでは区画ごとに別プロセスで並列実行する（--part a|b。指定なしは全部）
var sw = System.Diagnostics.Stopwatch.StartNew();
async Task Step(string p, string name, Func<Task> run) { if (part is not null && part != p) return; var t = sw.Elapsed; await run(); Console.Error.WriteLine($"  [{name}] {(sw.Elapsed - t).TotalSeconds:F0}秒"); }
await Step("a","HttpSenderChecks.RunAsync",()=>HttpSenderChecks.RunAsync());
await Step("a","WorkerChecks.RunAsync",()=>WorkerChecks.RunAsync());
await Step("a","ContentChecks.RunAsync",()=>ContentChecks.RunAsync()); // T71 PR③b：既存の通知（任意・開催）の本文（保護した鍵の復号・固定文・消去・復号できない行は本文なし）
await Step("a","SchedulerChecks.RunAsync",()=>SchedulerChecks.RunAsync()); // WP25 PR⑧：開催通知・準備通知の予約の照合と配信
await Step("a","StartDeliveryChecks.RunAsync",()=>StartDeliveryChecks.RunAsync()); // WP25 PR⑨：本人の開始通知（PartStart）の配信
await Step("a","NotificationSettingsDeliveryChecks.RunAsync",()=>NotificationSettingsDeliveryChecks.RunAsync()); // T64-1：イベントごとの通知設定（EventNotificationSettings）のPush宛先判定への反映
await Step("a","EventMailChecks.RunAsync",()=>EventMailChecks.RunAsync()); // T64-2：開催・準備・開始のメール配信（EventMailDeliveries。偽の送信器）
await Step("b","RollbackNoticeChecks.RunAsync",()=>RollbackNoticeChecks.RunAsync()); // T57 PR⑤：ロールバック後の知らせ（強制メール・強制Push・本文・他の通知の抑止規則の不変）
await Step("b","BusinessMailChecks.RunAsync",()=>BusinessMailChecks.RunAsync()); // WP25 PR⑩：登録・解除メールの送信（偽の送信器・loopbackの偽SMTP）
await Step("b","DailyDigestChecks.RunAsync",()=>DailyDigestChecks.RunAsync()); // WP25 PR⑪：管理者向け日次ダイジェストの作成と送信（偽の送信器）
await Step("b","MailTemplateChecks.RunAsync",()=>MailTemplateChecks.RunAsync()); // T30 第1段・第2段：メール文面テンプレートのレンダラーと送信経路への接続（既定文面が現行と同一出力・編集文面の差し込み・フォールバック）
await Step("b","MailTemplateStoreChecks.RunAsync",()=>MailTemplateStoreChecks.RunAsync()); // T30 ③-2：メール文面の編集内容・共通項目の送信側の読み出し（表を直接用意。既定落ち・読めない表・他の種類への非影響）
await Step("b","ManualMailChecks.RunAsync",()=>ManualMailChecks.RunAsync()); // T58 PR-3：任意通知のメール（受付・送信直前の再確認・強制・再試行・二重送信なし・秘密・他の通知への非影響・保持削除）
await Step("b","AdminNoticeChecks.RunAsync",()=>AdminNoticeChecks.RunAsync()); // 管理者向け通知のメール・Push配信（招待依頼が発生元。偽の送信器）
await Step("b","RetentionChecks.RunAsync",()=>RetentionChecks.RunAsync()); // 送信記録の保持日数による削除（NotificationWorker.Retention.cs）
await Step("b","BusinessMailAggregationChecks.RunAsync",()=>BusinessMailAggregationChecks.RunAsync()); // 申込み・解除メールの集約（QNT32〜35。5分・上限10分・最後の状態だけ）
await Step("im","ItemMailChecks.RunAsync",()=>ItemMailChecks.RunAsync()); // 観覧・取り消し申請の受付メールの集約（RegistrationMailItems。1通・打ち消し・二重送信なし）
await Step("b","PhaseNoticeChecks.RunAsync",()=>PhaseNoticeChecks.RunAsync()); // フェーズの変更通知（QNT37・38）
await Step("b","ChangeNoticeChecks.RunAsync",()=>ChangeNoticeChecks.RunAsync()); // 日時・会場の変更通知（QNT27・29〜31。記録・10分の待ち・宛先・本文）
await Step("b","AccountDeletionMailChecks.RunAsync",()=>AccountDeletionMailChecks.RunAsync()); // アカウント削除の完了メール（QNT21。暗号化して一時保存・送信後に消す・7日で期限）
await Step("b","KindRulesChecks.RunAsync",()=>KindRulesChecks.RunAsync()); // 通知の種類ごとの設定の規則（QNT2・3・6・11・12・13・15）
await Step("b","AccountSecurityNoticeChecks.RunAsync",()=>AccountSecurityNoticeChecks.RunAsync()); // アカウント保護の完了通知の受信箱・Push（QNT14）
Env.CleanupTemplate();
Console.WriteLine($"Push送信・任意通知・開催通知・準備通知・本人の開始通知のPush配信・登録解除メール・開催準備開始のメール・管理者向け日次ダイジェストの送信・任意通知のメール・保持日数による削除 {Checks.Count}検査: 成功（合成データ・一時SQLite・偽の送信器・loopbackの偽サーバーのみ。実Push・実メール送信なし）");
