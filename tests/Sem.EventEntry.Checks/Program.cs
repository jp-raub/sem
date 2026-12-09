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
var watch = System.Diagnostics.Stopwatch.StartNew();
await using (var h = await Harness.StartAsync())
    await EntryChecks.RunAsync(h);
await ConcurrencyChecks.RunAsync();
await EntryLimitChecks.RunAsync();
await AnswerChecks.RunAsync();
await QuestionReadChecks.RunAsync();
await SpectatorChecks.RunAsync(); // WP16 PR①：観覧申込みAPI（同時実行は ConcurrencyChecks.cs の末尾）
await AnswerOnlyChecks.RunAsync(); // WP17 PR①：回答だけの更新API（同時実行は ConcurrencyChecks.cs の末尾）
await CommentChecks.RunAsync(); // WP17 PR③：コメントのみの投稿API（同時実行は ConcurrencyChecks.cs の末尾）
await CommentDeleteChecks.RunAsync(); // WP17 PR⑤：管理者によるコメント削除API（同時実行は ConcurrencyChecks.cs の末尾）
await OwnCommentDeleteChecks.RunAsync(); // WP17 PR⑦：本人によるコメント削除API（同時実行・流量を含む）
await SelfReleaseChecks.RunAsync(); // 本人による登録の取り消しAPI（POST /api/ui/events/{id}/my-releases。同時実行・流量を含む）
await ReleaseChecks.RunAsync();
await ReleaseConcurrencyChecks.RunAsync();
await ProxyRegisterChecks.RunAsync(); // 代理登録 PR③：管理者による代理登録API（本人宛メール通知の強制）
await ProxyAnswersChecks.RunAsync(); // 代理登録 PR④：管理者による代理の回答更新API（expectedAt照合・本人宛メール通知の強制）
await BusinessMailChecks.RunAsync(); // WP25 PR⑩：登録・解除メールの outbox（積む側。送信側は Sem.Notification.Checks）
Console.WriteLine($"演奏登録・観覧申込み・回答だけの更新・コメントのみの投稿・コメント削除（管理者・本人）・解除（管理者・本人）API {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ・{watch.Elapsed.TotalSeconds:F1}秒）");
