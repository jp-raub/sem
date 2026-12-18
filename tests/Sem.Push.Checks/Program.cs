// WP24 PR①：Push購読の登録API（設定取得・状態確認・登録）。合成データ・一時SQLite・loopback HTTPS・偽の時計。
// 実HTTP経路（境界→通常セッション→流量→入力検査→トランザクション内の再確認）を通す。実Pushの送信・外部への接続はしない（endpointは合成の文字列）。
// 解除・release・ログアウトの端末削除（PR②）は PushChecks.Removal.cs。本人の購読端末の一覧・個別解除・一括解除（T40 PR-1）は PushChecks.Devices.cs。開始通知の保存（PR③）は StartNotificationChecks。
await PushChecks.RunAsync();
await PushChecks.RunConcurrencyAsync();
await PushChecks.RunRollbackAsync();
await PushChecks.RunLimitsAsync();
await PushChecks.RunRemovalAsync();
await PushChecks.RunRemovalConcurrencyAsync();
await PushChecks.RunRemovalRollbackAsync();
await PushChecks.RunRemovalLimitsAsync();
await PushChecks.RunDevicesAsync();
await PushChecks.RunDevicesConcurrencyAsync();
await PushChecks.RunDevicesRollbackAsync();
await PushChecks.RunDevicesLimitsAsync();
await PushChecks.RunDeviceTestAsync();
await PushChecks.RunDeviceTestLimitsAsync();
await PushChecks.RunWorkerAsync();
await StartNotificationChecks.RunAsync();
await StartNotificationChecks.RunBoundaryAsync();
await StartNotificationChecks.RunConcurrencyAsync();
await StartNotificationChecks.RunRollbackAsync();
await StartNotificationChecks.RunLimitsAsync();
PushPayloadEncryptionChecks.Run();
Console.WriteLine($"Push購読API {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ。外部通信なし）");
