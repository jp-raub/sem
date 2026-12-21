// WP24 PR①：Push購読の登録API（設定取得・状態確認・登録）。合成データ・一時SQLite・loopback HTTPS・偽の時計。
// 実HTTP経路（境界→通常セッション→流量→入力検査→トランザクション内の再確認）を通す。実Pushの送信・外部への接続はしない（endpointは合成の文字列）。
// 解除・release・ログアウトの端末削除（PR②）は PushChecks.Removal.cs。本人の購読端末の一覧・個別解除・一括解除（T40 PR-1）は PushChecks.Devices.cs。開始通知の保存（PR③）は StartNotificationChecks。
var part = args.Length == 2 && args[0] == "--part" ? args[1] : null; // CIでは区画ごとに別プロセスで並列実行する（--part a|b。指定なしは全部）
var sw = System.Diagnostics.Stopwatch.StartNew();
async Task Step(string p, string name, Func<Task> run) { if (part is not null && part != p) return; var t = sw.Elapsed; await run(); Console.Error.WriteLine($"  [{name}] {(sw.Elapsed - t).TotalSeconds:F0}秒"); }
await Step("a","PushChecks.RunAsync",()=>PushChecks.RunAsync());
await Step("a","PushChecks.RunConcurrencyAsync",()=>PushChecks.RunConcurrencyAsync());
await Step("a","PushChecks.RunRollbackAsync",()=>PushChecks.RunRollbackAsync());
await Step("a","PushChecks.RunLimitsAsync",()=>PushChecks.RunLimitsAsync());
await Step("a","PushChecks.RunRemovalAsync",()=>PushChecks.RunRemovalAsync());
await Step("a","PushChecks.RunRemovalConcurrencyAsync",()=>PushChecks.RunRemovalConcurrencyAsync());
await Step("a","PushChecks.RunRemovalRollbackAsync",()=>PushChecks.RunRemovalRollbackAsync());
await Step("a","PushChecks.RunRemovalLimitsAsync",()=>PushChecks.RunRemovalLimitsAsync());
await Step("a","PushChecks.RunDevicesAsync",()=>PushChecks.RunDevicesAsync());
await Step("a","PushChecks.RunDevicesConcurrencyAsync",()=>PushChecks.RunDevicesConcurrencyAsync());
await Step("b","PushChecks.RunDevicesRollbackAsync",()=>PushChecks.RunDevicesRollbackAsync());
await Step("b","PushChecks.RunDevicesLimitsAsync",()=>PushChecks.RunDevicesLimitsAsync());
await Step("b","PushChecks.RunDeviceTestAsync",()=>PushChecks.RunDeviceTestAsync());
await Step("b","PushChecks.RunDeviceTestLimitsAsync",()=>PushChecks.RunDeviceTestLimitsAsync());
await Step("b","PushChecks.RunWorkerAsync",()=>PushChecks.RunWorkerAsync());
await Step("b","StartNotificationChecks.RunAsync",()=>StartNotificationChecks.RunAsync());
await Step("b","StartNotificationChecks.RunBoundaryAsync",()=>StartNotificationChecks.RunBoundaryAsync());
await Step("b","StartNotificationChecks.RunConcurrencyAsync",()=>StartNotificationChecks.RunConcurrencyAsync());
await Step("b","StartNotificationChecks.RunRollbackAsync",()=>StartNotificationChecks.RunRollbackAsync());
await Step("b","StartNotificationChecks.RunBulkAsync",()=>StartNotificationChecks.RunBulkAsync()); // T66：一括設定（全曲／自分が演奏者）
await Step("b","StartNotificationChecks.RunLimitsAsync",()=>StartNotificationChecks.RunLimitsAsync());
if (part is null || part == "b") PushPayloadEncryptionChecks.Run();
Console.WriteLine($"Push購読API {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ。外部通信なし）");
