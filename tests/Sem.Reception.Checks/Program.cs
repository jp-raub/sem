// WP19 PR①②：受付QRの発行・再発行・本人状態API（GET／POST /api/ui/events/{id}/checkin-qr）と、管理者のQR読取の記録API（POST …/checkin/reads）と、受付完了API（POST …/receptions）。合成データ・一時SQLite・loopback HTTPS・偽の時計。
// 実HTTP経路（境界→通常セッション→権限→発行→既存の監査ログ表示）を通す。
// PR①：QrChecks／QrConcurrencyChecks（同時再発行）／QrLimitChecks。PR②：ReadChecks／ReadConcurrencyChecks／ReadLimitChecks。PR③：CompleteChecks／CompleteConcurrencyChecks／CompleteLimitChecks。PR④：CancelChecks／CancelConcurrencyChecks／CancelLimitChecks。PR⑤：ListChecks。
var watch = System.Diagnostics.Stopwatch.StartNew();
await QrChecks.RunAsync();
await QrConcurrencyChecks.RunAsync();
await QrLimitChecks.RunAsync();
await ReadChecks.RunAsync();
await ReadConcurrencyChecks.RunAsync();
await ReadLimitChecks.RunAsync();
await ListChecks.RunAsync(); // WP19 PR⑤：受付一覧・履歴の読取API
await CompleteChecks.RunAsync(); // WP19 PR③：受付完了API（QR・手動共通）
await CompleteConcurrencyChecks.RunAsync();
await CompleteLimitChecks.RunAsync();
await CancelChecks.RunAsync(); // WP19 PR④：受付取消API
await CancelConcurrencyChecks.RunAsync();
await CancelLimitChecks.RunAsync();
await CheckinCodeChecks.RunAsync(); // 受付コード（8桁）：発行・読取り・再発行・当てずっぽうの対策
await CheckinItemChecks.RunAsync(); // 受付の接続書⑪：チェックイン項目の編集・既定値・本人の確認
Console.WriteLine($"受付QRの発行・再発行・本人状態API、QR読取の記録API、受付完了API、受付取消API {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ・{watch.Elapsed.TotalSeconds:F1}秒）");
