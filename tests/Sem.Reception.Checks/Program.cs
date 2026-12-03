// WP19 PR①：受付QRの発行・再発行・本人状態API（GET／POST /api/ui/events/{id}/checkin-qr）。合成データ・一時SQLite・loopback HTTPS・偽の時計。
// 実HTTP経路（境界→通常セッション→権限→発行→既存の監査ログ表示）を通す。
// 同時実行（同時再発行・別々の本人）は QrConcurrencyChecks.cs、流量制限は QrLimitChecks.cs。後続PR（読取・受付完了・取消・一覧）の検査はここへ足す。
var watch = System.Diagnostics.Stopwatch.StartNew();
await QrChecks.RunAsync();
await QrConcurrencyChecks.RunAsync();
await QrLimitChecks.RunAsync();
await ListChecks.RunAsync(); // WP19 PR⑤：受付一覧・履歴の読取API
Console.WriteLine($"受付QRの発行・再発行・本人状態API {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ・{watch.Elapsed.TotalSeconds:F1}秒）");
