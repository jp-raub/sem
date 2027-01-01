// WP15 PR①：演奏登録API（POST /api/ui/events/{id}/registration）。合成データ・一時SQLite・loopback HTTPS・偽の時計。
// 実HTTP経路（境界→通常セッション→権限→登録→既存の詳細／監査／タイムテーブル編集）を通す。
// 同時実行（同じ枠・同一本人・最終人数枠）は ConcurrencyChecks.cs、流量・本文上限は EntryLimitChecks.cs。
// WP17 PR①：回答だけの更新API（POST /api/ui/events/{id}/answers）は AnswerOnlyChecks.cs。
// WP17 PR③：コメントのみの投稿API（POST /api/ui/events/{id}/comments）は CommentChecks.cs。
// WP17 PR⑤：管理者によるコメント削除API（POST /api/ui/events/{id}/comment-deletions）は CommentDeleteChecks.cs。
// WP15 PR②：登録と同じ要求で送る回答・コメントの保存は AnswerChecks.cs。
// WP16 PR③：管理者による解除API（POST /api/ui/events/{id}/releases）は ReleaseChecks.cs（同時実行は ReleaseConcurrencyChecks.cs）。
// 本人による登録の取り消しAPI（POST /api/ui/events/{id}/my-releases）は SelfReleaseChecks.cs。
// WP15 PR③a：詳細の登録者向け設問と本人の保存済み回答（entryQuestions／ownAnswers）は QuestionReadChecks.cs。
var part = args.Length == 2 && args[0] == "--part" ? args[1] : null; // CIでは区画ごとに別プロセスで並列実行する（--part a|b。指定なしは全部）
var sw = System.Diagnostics.Stopwatch.StartNew();
async Task Step(string p, string name, Func<Task> run) { if (part is not null && part != p) return; var t = sw.Elapsed; await run(); Console.Error.WriteLine($"  [{name}] {(sw.Elapsed - t).TotalSeconds:F0}秒"); }
var watch = System.Diagnostics.Stopwatch.StartNew();
if (part is null || part == "a")
    await using (var h = await Harness.StartAsync())
        await EntryChecks.RunAsync(h);
await Step("a","ConcurrencyChecks.RunAsync",()=>ConcurrencyChecks.RunAsync());
await Step("a","EntryLimitChecks.RunAsync",()=>EntryLimitChecks.RunAsync());
await Step("a","AnswerChecks.RunAsync",()=>AnswerChecks.RunAsync());
await Step("a","QuestionReadChecks.RunAsync",()=>QuestionReadChecks.RunAsync());
await Step("a","SpectatorChecks.RunAsync",()=>SpectatorChecks.RunAsync()); // WP16 PR①：観覧申込みAPI（同時実行は ConcurrencyChecks.cs の末尾）
await Step("a","WaitlistChecks.RunAsync",()=>WaitlistChecks.RunAsync()); // 観覧のキャンセル待ち（申込み・繰り上げ・取り下げ・設定・期限）
await Step("a","LockChecks.RunAsync",()=>LockChecks.RunAsync()); // 仮申し込み（5分のロック。取得・判定・他の人・期限切れ・手放し）
await Step("a","AnswerOnlyChecks.RunAsync",()=>AnswerOnlyChecks.RunAsync()); // WP17 PR①：回答だけの更新API（同時実行は ConcurrencyChecks.cs の末尾）
await Step("a","CommentChecks.RunAsync",()=>CommentChecks.RunAsync()); // WP17 PR③：コメントのみの投稿API（同時実行は ConcurrencyChecks.cs の末尾）
await Step("a","CommentDeleteChecks.RunAsync",()=>CommentDeleteChecks.RunAsync()); // WP17 PR⑤：管理者によるコメント削除API（同時実行は ConcurrencyChecks.cs の末尾）
await Step("b","OwnCommentDeleteChecks.RunAsync",()=>OwnCommentDeleteChecks.RunAsync()); // WP17 PR⑦：本人によるコメント削除API（同時実行・流量を含む）
await Step("b","SelfReleaseChecks.RunAsync",()=>SelfReleaseChecks.RunAsync()); // 本人による登録の取り消しAPI（POST /api/ui/events/{id}/my-releases。同時実行・流量を含む）
await Step("b","PartExceptionChecks.RunAsync",()=>PartExceptionChecks.RunAsync()); // 兼務の例外の申請・判断API（part-exception-requests）
await Step("b","ReleaseChecks.RunAsync",()=>ReleaseChecks.RunAsync());
await Step("b","ReleaseConcurrencyChecks.RunAsync",()=>ReleaseConcurrencyChecks.RunAsync());
await Step("b","ProxyRegisterChecks.RunAsync",()=>ProxyRegisterChecks.RunAsync()); // 代理登録 PR③：管理者による代理登録API（本人宛メール通知の強制）
await Step("b","ProxySpectateChecks.RunAsync",()=>ProxySpectateChecks.RunAsync()); // QNT44=B：管理者による代理の観覧申込み
await Step("b","ProxyAnswersChecks.RunAsync",()=>ProxyAnswersChecks.RunAsync()); // 代理登録 PR④：管理者による代理の回答更新API（expectedAt照合・本人宛メール通知の強制）
await Step("b","BusinessMailChecks.RunAsync",()=>BusinessMailChecks.RunAsync()); // WP25 PR⑩：登録・解除メールの outbox（積む側。送信側は Sem.Notification.Checks）
await Step("b","DeliveryThroughChecks.RunAsync",()=>DeliveryThroughChecks.RunAsync()); // 操作→受信箱→メールの通し（積む側と送る側の継ぎ目。771の再発防止）
Console.WriteLine($"演奏登録・観覧申込み・回答だけの更新・コメントのみの投稿・コメント削除（管理者・本人）・解除（管理者・本人）API {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ・{watch.Elapsed.TotalSeconds:F1}秒）");
