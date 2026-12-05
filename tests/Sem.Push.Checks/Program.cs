// WP24 PR①：Push購読の登録API（設定取得・状態確認・登録）。合成データ・一時SQLite・loopback HTTPS・偽の時計。
// 実HTTP経路（境界→通常セッション→流量→入力検査→トランザクション内の再確認）を通す。実Pushの送信・外部への接続はしない（endpointは合成の文字列）。
// 解除・release（PR②）の検査は後続PRで追加する。開始通知の保存（PR③）は StartNotificationChecks。
await PushChecks.RunAsync();
await PushChecks.RunConcurrencyAsync();
await PushChecks.RunRollbackAsync();
await PushChecks.RunLimitsAsync();
await StartNotificationChecks.RunAsync();
await StartNotificationChecks.RunBoundaryAsync();
await StartNotificationChecks.RunConcurrencyAsync();
await StartNotificationChecks.RunRollbackAsync();
await StartNotificationChecks.RunLimitsAsync();
Console.WriteLine($"Push購読API {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ。外部通信なし）");
