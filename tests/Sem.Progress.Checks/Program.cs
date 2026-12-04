// WP20 PR①：当日進行の読取API（GET /api/ui/events/{id}/progress）と進行の計算（Core/ProgressCalculator）。合成データ・一時SQLite・loopback HTTPS・偽の時計。
// 実HTTP経路（境界→通常セッション→権限→読取）を通す。PR②で記録API（POST …/progress/records）を追加。見積（PR③）・短縮案の承認（PR④）のAPIも通す。
var watch = System.Diagnostics.Stopwatch.StartNew();
await CalculatorChecks.RunAsync();
await ReadChecks.RunAsync();
await RecordChecks.RunAsync(); // WP20 PR②：記録API
await RecordConcurrencyChecks.RunAsync();
await RecordLimitChecks.RunAsync();
await EstimateChecks.RunAsync(); // WP20 PR③：当日見積API
await EstimateConcurrencyChecks.RunAsync();
await EstimateLimitChecks.RunAsync();
await ShorteningChecks.RunAsync(); // WP20 PR④：短縮案と承認API
await ShorteningConcurrencyChecks.RunAsync();
await ShorteningLimitChecks.RunAsync();
await ProtectChecks.RunAsync(); // WP20 PR⑤：当初計画の保護（進行開始後のタイムテーブル・開始/開場の変更を409）
Console.WriteLine($"当日進行の読取API・記録API・当日見積API・短縮案の承認API・当初計画の保護・計算 {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ・{watch.Elapsed.TotalSeconds:F1}秒）");
