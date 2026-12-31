using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace Sem.Hosting;

/// <summary>ロールバックの操作者。権限の再確認（トランザクション内）に使う。値は応答・ログへ出さない。</summary>
public sealed record RollbackActor(string UserId, string SecurityStamp, string SessionHash);

/// <summary>1人ずつのチェック（プレビューの <c>key</c> と <c>changeHash</c>）。</summary>
public sealed record RollbackCheck(string Key, string ChangeHash);

/// <summary>
/// 実行の入力（検証済みの値）。<see cref="OperationKey"/> は <c>erb:</c> ＋64桁（冪等キー兼監査ID）、<see cref="RequestHash"/> は要求の正規形のsha256、
/// <see cref="SnapshotLabel"/> は監査の要約に入れる表示（例「12月15日 03:30（自動）」。理由・名前・IDを含めない）。
/// </summary>
public sealed record RollbackExecuteInput(string OperationKey, string RequestHash, string EventId, RollbackActor Actor, string Reason, string PreviewFingerprint,
    IReadOnlyList<RollbackCheck> Checks, string SnapshotLabel);

/// <summary>実行（または保存済みの再送）の結果。<see cref="NotificationState"/> は <c>Queued</c>（知らせを積んだ）／<c>NotRequired</c>（宛先なし）／<c>Unconnected</c>（積めなかった・接続なし。送られていない）。</summary>
public sealed record RollbackDone(string OperationKey, long AcceptedAt, string SnapshotId, string SnapshotKind, long SnapshotAt, string PreRollbackSnapshotId, long PreRollbackAt,
    int AffectedUsers, RollbackCounts Counts, string NotificationState);

/// <summary>
/// <see cref="Status"/> は固定語：<c>ok</c>／<c>busy</c>／<c>unavailable</c>／<c>notfound</c>（権限が外れた）／<c>verify</c>／<c>incompatible</c>／<c>changed</c>／<c>checks</c>／<c>too-many-users</c>／
/// <c>reception-exists</c>／<c>operationId</c>／<c>conflict</c>／<c>failed</c>、および退避の失敗段階（<c>space</c>／<c>copy</c>／<c>mark</c>／<c>remnant-limit</c>）。
/// </summary>
public sealed record RollbackRunResult(string Status, RollbackDone? Done = null, bool Replayed = false);

/// <summary>
/// 知らせの作成を依頼する内容（T57 PR⑤）。<see cref="UserIds"/> は実行時点で有効かつメール確認済みの影響ユーザー（<c>NoticeState = Pending</c> の人だけ）。
/// 理由・操作者名・個人情報は持たない（<see cref="ActorId"/> は内部の操作記録のためだけ。本人への知らせには出さない）。
/// </summary>
public sealed record RollbackNoticeRequest(string OperationKey, string EventId, string ActorId, long AcceptedAt, long SnapshotAt, IReadOnlyList<string> UserIds, long? QueuedAt = null);

/// <summary>
/// 受信箱・強制Pushの行を、実行のトランザクション（<paramref name="connection"/>・<paramref name="transaction"/>）の中で作る。例外を投げたら、知らせの行はすべて巻き戻される（実行は成功のまま）。
/// メールの配信行（<c>EventRollbackMails</c>）は <see cref="EventRollbackRunner"/> が同じSAVEPOINTの中で作る。
/// </summary>
public delegate Task RollbackNotifier(SqliteConnection connection, SqliteTransaction transaction, RollbackNoticeRequest request, CancellationToken ct);

/// <summary>
/// イベント単位ロールバックの実行（設計 EVENT-ROLLBACK-EXECUTE-DESIGN 4章・T57 PR③c）。呼び出し側が再認証の消費を終えた後に呼ぶ。
/// <c>backup.lock</c>（終わりまで保持）→ <c>verified.json</c> のsha256 → migration一覧の一致 → 読み取りだけの事前照合（指紋）→ 直前の退避 <c>event-prerb-*</c> →
/// 専用接続（稼働中DB＝<c>main</c>、対象のスナップショット＝<c>snap</c>、退避＝<c>pre</c> を読み取り専用でATTACH）→ <c>BEGIN IMMEDIATE</c> の1トランザクションで置き換える。
/// <c>SessionEvents</c> は <c>REPLACE</c>せずUPDATE。論理削除列のある表は物理削除せず論理削除。版（RowVersion／Version）は戻さず <c>max(現在,スナップショット)+1</c>。
/// 受付・QR・当日進行・権限・個人設定・監査は触れない（Q24）。受付（チェックイン）の記録が1件でもあれば実行しない（Q30=C。<c>reception-exists</c>）。
/// 参加登録が変わった人への知らせ（受信箱・強制Push・メール。T57 PR⑤）は、同じトランザクションの <c>SAVEPOINT</c> の中で作る（<see cref="RollbackNotifier"/>）：実行が失敗すれば知らせも残らず、知らせの作成だけが失敗しても実行は成功のまま（<c>NotificationState</c>＝<c>Unconnected</c>・<c>NoticeState</c>＝<c>Pending</c> が残り、送られていない）。
/// 途中のどの失敗も全体を <c>ROLLBACK</c>（DBは実行前のまま）。例外本文・SQL・パス・表名・値は結果へ出さない。トランザクション以降は中断を無視して最後まで行う。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class EventRollbackRunner(TimeProvider clock, Func<string, Task>? stageHook = null, long marginBytes = 64L * 1024 * 1024, RollbackNotifier? notifier = null)
{
    public const int MaxUsers = 2000;
    public const string NotificationUnconnected = "Unconnected", NotificationQueued = "Queued", NotificationNotRequired = "NotRequired";
    /// <summary>メール配信の期限（実行から24時間。登録・解除メールと同じ）。</summary>
    public const long MailWindowSeconds = 24 * 3600;
    // 知らせの行を書く表。SAVEPOINTの中で外部キー違反が無いことを確かめる（違反が残ると、実行そのものがコミット時に失敗してしまうため）。表名は定数。
    static readonly string[] NoticeTables = ["Messages", "ManualNotificationOperations", "ManualNotificationRecipients", "ManualNotificationPushPreparations", "ManualNotificationPushDeliveries", "EventRollbackMails"];

    // 外部キー違反の一覧（表|rowid|親表|fkid ごとの件数）。対象の表だけを調べる（表名は定数）。SAVEPOINT内の読み取りで、書き込みロックは延びない（既に保持中のトランザクション内）。
    static Dictionary<string, int> FkViolations(SqliteConnection c, SqliteTransaction tx, IEnumerable<string> tables)
    {
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var table in tables)
            using (var fk = Cmd(c, tx, $"PRAGMA main.foreign_key_check(\"{table}\")"))
            using (var r = fk.ExecuteReader())
                while (r.Read())
                {
                    var key = table + "|" + (r.IsDBNull(1) ? "-" : r.GetInt64(1).ToString(CultureInfo.InvariantCulture)) + "|" + r.GetString(2) + "|" + r.GetInt64(3).ToString(CultureInfo.InvariantCulture);
                    found[key] = found.GetValueOrDefault(key) + 1;
                }
        return found;
    }

    static bool HasNewFkViolation(Dictionary<string, int> before, Dictionary<string, int> after) => after.Any(kv => kv.Value > before.GetValueOrDefault(kv.Key));

    static string MailId(string operationKey, string userId) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("erm|" + operationKey + "|" + userId)));

    sealed record Spec(string Table, string Mode, string[] Keys, string? Version = null);

    // 親→子の順（設計 4.6）。Mode：update＝主キーで1行をUPDATE／soft＝UPSERT＋余剰は論理削除／hard＝UPSERT＋余剰は物理削除（全置換と同じ結果）。
    static readonly Spec[] Specs =
    [
        new("SessionEvents", "update", ["Id"], "RowVersion"),
        new("Phases", "soft", ["Id"]),
        new("EventPartDefinitions", "soft", ["Id"]),
        new("Songs", "soft", ["Id"]),
        new("TimeParts", "soft", ["Id"]),
        new("SongParts", "hard", ["Id"], "RowVersion"),
        new("EventShorteningPolicies", "hard", ["EventId", "PartId", "Scope"]),
        new("EventQuestions", "soft", ["Id"]),
        new("EventQuestionAnswers", "hard", ["QuestionId", "UserId"]),
        new("EventCheckinItems", "hard", ["Id"]),
        new("EventSpectators", "hard", ["EventId", "UserId"]),
        new("EventSpectatorWaits", "hard", ["EventId", "UserId"]),
        new("EventParticipantStates", "hard", ["EventId", "UserId"], "RowVersion"),
        new("EventComments", "hard", ["Id"]),
        new("EventPushRules", "hard", ["EventId", "Kind"], "Version"),
        new("EventHeaderImages", "hard", ["EventId"]),
        new("EventThemePreferences", "hard", ["EventId"], "RowVersion"),
    ];

    /// <summary>対象表の仕様がカタログ（<see cref="EventSnapshotCatalog.Included"/>）と同じ表・同じ順であること（検査用）。</summary>
    public static bool SpecsMatchCatalog() => Specs.Select(s => s.Table).SequenceEqual(EventSnapshotCatalog.Included.Select(t => t.Name), StringComparer.Ordinal);

    /// <summary>実行。失敗した結果は、固定語の段階だけを標準エラーへ1行で出す（<c>SEM_EVENT_ROLLBACK_FAILED stage=…</c>。理由・パス・例外本文は出さない）。</summary>
    public async Task<RollbackRunResult> RunAsync(string root, string liveDb, EventSnapshotEntry entry, RollbackExecuteInput input, int remnantLimit, int preRollbackRetentionDays)
    {
        var result = await RunCoreAsync(root, liveDb, entry, input, remnantLimit, preRollbackRetentionDays);
        if (result.Status is "failed" or "verify" or "space" or "copy" or "mark" or "remnant-limit" or "conflict") Console.Error.WriteLine("SEM_EVENT_ROLLBACK_FAILED stage=" + result.Status);
        return result;
    }

    async Task<RollbackRunResult> RunCoreAsync(string root, string liveDb, EventSnapshotEntry entry, RollbackExecuteInput input, int remnantLimit, int preRollbackRetentionDays)
    {
        if (EventSnapshotStore.UsableRoot(root) is not { } usable) return new("unavailable");
        FileStream? held;
        try { held = BackupRunner.TryLock(usable); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return new("unavailable"); }
        if (held is null) return new("busy");
        string? preName = null;
        using (held)
        {
            try
            {
                StorageLease.RejectLinks(liveDb);
                if (!EventSnapshotStore.VerifyFile(entry)) return new("verify"); // 12
                // 13・14：migration一覧の一致（Q27）と、読み取りだけの事前照合。不一致なら退避ファイルを作らずに返す。
                var preview = EventRollbackPreview.Compute(entry, liveDb, input.EventId);
                if (preview.Status == "incompatible") return new("incompatible");
                if (preview.Status != "ok") return new("failed");
                if (!string.Equals(preview.PreviewFingerprint, input.PreviewFingerprint, StringComparison.Ordinal)) return new("changed");
                // 15：直前の退避（検証済みになるまで。失敗の段階は固定語）。
                var outcome = await new EventSnapshotWriter(clock, marginBytes, stage => Hook("prerb-" + stage)).WritePreRollbackAsync(usable, liveDb, input.EventId, input.Actor.UserId, input.Reason, remnantLimit, CancellationToken.None);
                if (outcome.Stage != "ok" || outcome.Name is null) return new(outcome.Stage);
                preName = outcome.Name;
                var pre = EventSnapshotStore.Find(usable, input.EventId, EventSnapshotStore.SnapshotIdFor(preName, input.EventId));
                if (pre is null || !EventSnapshotStore.VerifyFile(pre)) return new("verify");
                await Hook("prerb-written");
                return await TransactAsync(liveDb, entry, pre, input);
            }
            catch (Exception)
            {
                return new("failed"); // 例外本文・パスは返さない
            }
            finally
            {
                // ロック中に退避の保持（180日）を適用する。失敗しても今回の結果は変えない。
                if (preName is not null)
                {
                    try { BackupRetention.ApplyEventPreRollback(usable, preName, preRollbackRetentionDays, clock.GetUtcNow()); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
                }
            }
        }
    }

    async Task Hook(string stage)
    {
        if (stageHook is not null) await stageHook(stage);
    }

    static SqliteCommand Cmd(SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    static int Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = Cmd(c, tx, sql, parameters);
        return cmd.ExecuteNonQuery();
    }

    static T? Scalar<T>(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = Cmd(c, tx, sql, parameters);
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? default : (T)Convert.ChangeType(v, typeof(T), CultureInfo.InvariantCulture);
    }

    static void Attach(SqliteConnection c, string file, string alias)
    {
        StorageLease.RejectLinks(file);
        using var attach = c.CreateCommand();
        attach.CommandText = $"ATTACH DATABASE $uri AS {alias}"; // aliasは定数（snap／pre）
        attach.Parameters.AddWithValue("$uri", new Uri(file).AbsoluteUri + "?mode=ro");
        attach.ExecuteNonQuery();
    }

    static string Q(string identifier) => "\"" + identifier + "\"";

    // 列（順序つき）と主キー（pk順）。
    static (List<string> Columns, List<string> Pk) Columns(SqliteConnection c, SqliteTransaction tx, string schema, string table)
    {
        var columns = new List<string>(); var pk = new List<(int Order, string Name)>();
        using var cmd = Cmd(c, tx, "SELECT name, pk FROM pragma_table_info($t, $s) ORDER BY cid", ("$t", table), ("$s", schema));
        using var r = cmd.ExecuteReader();
        while (r.Read()) { columns.Add(r.GetString(0)); if (r.GetInt32(1) > 0) pk.Add((r.GetInt32(1), r.GetString(0))); }
        return (columns, pk.OrderBy(x => x.Order).Select(x => x.Name).ToList());
    }

    static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    async Task<RollbackRunResult> TransactAsync(string liveDb, EventSnapshotEntry entry, EventSnapshotEntry pre, RollbackExecuteInput input)
    {
        var eventId = input.EventId;
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = new Uri(liveDb).AbsoluteUri, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true, DefaultTimeout = 5, Pooling = false }.ToString());
        c.Open();
        // 16：トランザクションの外で読み取り専用にATTACH（SQLiteはトランザクション中のATTACHを拒む）。
        Attach(c, entry.FilePath, "snap"); Attach(c, pre.FilePath, "pre");
        await Hook("before-begin");

        SqliteTransaction tx;
        try { tx = c.BeginTransaction(deferred: false); } // BEGIN IMMEDIATE
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) { return new("busy"); }
        using (tx)
        {
            try
            {
                await Hook("begin");
                var now = clock.GetUtcNow();
                // 17-1：権限の再確認（途中で担当を外された・停止された・stamp変更・失効）。
                var authorized = Scalar<long>(c, tx,
                    "SELECT COUNT(*) FROM main.\"AspNetUsers\" u WHERE u.\"Id\" = $u AND u.\"Enabled\" = 1 AND u.\"EmailConfirmed\" = 1 AND u.\"SecurityStamp\" = $stamp " +
                    "AND NOT EXISTS (SELECT 1 FROM main.\"RevokedAuthSessions\" r WHERE r.\"TokenHash\" = $sh) " +
                    "AND EXISTS (SELECT 1 FROM main.\"SessionEvents\" ev WHERE ev.\"Id\" = $e) " +
                    "AND (u.\"IsAdmin\" = 1 OR EXISTS (SELECT 1 FROM main.\"EventAdmins\" a WHERE a.\"EventId\" = $e AND a.\"UserId\" = $u))",
                    ("$u", input.Actor.UserId), ("$stamp", input.Actor.SecurityStamp), ("$sh", input.Actor.SessionHash), ("$e", eventId));
                if (authorized != 1) return new("notfound");

                // 17-2：冪等の再照合（同じ operationId の同時要求）。
                using (var q = Cmd(c, tx, "SELECT \"ActorId\", \"RequestHash\", \"SnapshotId\", \"SnapshotKind\", \"SnapshotAt\", \"PreRollbackSnapshotId\", \"PreRollbackAt\", \"AffectedUsers\", \"NotificationState\", \"AcceptedAt\", \"ResultJson\" " +
                           "FROM main.\"EventRollbackOperations\" WHERE \"Id\" = $id", ("$id", input.OperationKey)))
                using (var r = q.ExecuteReader())
                {
                    if (r.Read())
                    {
                        if (r.GetString(0) != input.Actor.UserId || r.GetString(1) != input.RequestHash) return new("operationId");
                        return new("ok", DoneFromRow(input.OperationKey, r.GetInt64(9), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5), r.GetInt64(6), r.GetInt32(7), r.GetString(8), r.GetString(10)), true);
                    }
                }

                // Q30=C：受付（チェックイン）の記録が1件でもあれば拒否（取り消し済みの記録も数える）。
                if (Scalar<long>(c, tx, "SELECT COUNT(*) FROM main.\"EventReceptions\" WHERE \"EventId\" = $e", ("$e", eventId)) > 0) return new("reception-exists");

                // 17-3：影響一覧を稼働中（main）とスナップショット（snap）から作り直し、previewFingerprint が一致すること。
                var recomputed = EventRollbackPreview.ComputeOn(c, tx, "main", "snap", entry.SnapshotId, entry.Migrations, eventId);
                if (recomputed.Status == "incompatible") return new("incompatible");
                if (recomputed.Status != "ok" || recomputed.Users is null || recomputed.Counts is null) return new("failed");
                if (!string.Equals(recomputed.PreviewFingerprint, input.PreviewFingerprint, StringComparison.Ordinal)) return new("changed");
                // 17-4：退避が「今の状態そのもの」であること（退避の作成からここまでに稼働中の状態が変わっていない）。
                if (!string.Equals(EventRollbackPreview.StateFingerprint(c, tx, "pre", eventId), EventRollbackPreview.StateFingerprint(c, tx, "main", eventId), StringComparison.Ordinal)) return new("changed");
                // 17-5：影響ユーザーの上限。
                if (recomputed.Users.Count > MaxUsers) return new("too-many-users");
                // 17-6：チェックの key 集合が影響一覧の全員と過不足なく一致し、各 changeHash が一致（重複は不一致）。
                var expected = recomputed.Users.ToDictionary(u => u.Key, u => u.ChangeHash, StringComparer.Ordinal);
                if (input.Checks.Count != expected.Count || input.Checks.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != input.Checks.Count
                    || input.Checks.Any(x => !expected.TryGetValue(x.Key, out var hash) || !string.Equals(hash, x.ChangeHash, StringComparison.Ordinal))) return new("checks");

                // 17-7：FK検査はコミット時へ。
                Exec(c, tx, "PRAGMA defer_foreign_keys = ON");
                var tables = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
                foreach (var spec in Specs)
                {
                    tables[spec.Table] = Replace(c, tx, spec, eventId, now);
                    await Hook("table:" + spec.Table);
                }
                // EventPushRules：ArmedAt／ArmedProgressVersion は戻さず、実行時点で有効化したものとして記録し直す（進行はQ24で戻らないため、古い値を戻すと過去の進行が送信対象になりうる）。
                Exec(c, tx, "UPDATE main.\"EventPushRules\" SET \"ArmedAt\" = CASE WHEN \"Enabled\" = 1 THEN $now ELSE NULL END, " +
                    "\"ArmedProgressVersion\" = CASE WHEN \"Enabled\" = 1 THEN COALESCE((SELECT \"RowVersion\" FROM main.\"EventProgressStates\" WHERE \"EventId\" = $e), 0) ELSE NULL END WHERE \"EventId\" = $e",
                    ("$now", now.ToUnixTimeSeconds()), ("$e", eventId));
                await Hook("push-rules");

                // 17-9：操作記録・影響ユーザー・監査（同じコミット）。
                var accepted = now.ToUnixTimeSeconds();
                var counts = recomputed.Counts;
                var resultJson = JsonSerializer.Serialize(new
                {
                    counts = new { users = counts.Users, answersChangedUsers = counts.AnswersChangedUsers, commentsAdded = counts.CommentsAdded, commentsRemoved = counts.CommentsRemoved, commentsChanged = counts.CommentsChanged, songsAdded = counts.SongsAdded, songsRemoved = counts.SongsRemoved },
                    tables
                });
                Exec(c, tx, "INSERT INTO main.\"EventRollbackOperations\" (\"Id\",\"EventId\",\"ActorId\",\"RequestHash\",\"SnapshotId\",\"SnapshotKind\",\"SnapshotAt\",\"PreRollbackSnapshotId\",\"PreRollbackAt\",\"PreviewFingerprint\",\"Reason\",\"AffectedUsers\",\"NotificationState\",\"AcceptedAt\",\"ResultJson\") " +
                    "VALUES ($id,$e,$a,$rh,$sid,$sk,$sat,$pid,$pat,$pf,$reason,$n,$ns,$at,$rj)",
                    ("$id", input.OperationKey), ("$e", eventId), ("$a", input.Actor.UserId), ("$rh", input.RequestHash), ("$sid", entry.SnapshotId), ("$sk", entry.Kind), ("$sat", entry.At),
                    ("$pid", pre.SnapshotId), ("$pat", pre.At), ("$pf", input.PreviewFingerprint), ("$reason", input.Reason), ("$n", recomputed.Users.Count), ("$ns", NotificationUnconnected), ("$at", accepted), ("$rj", resultJson));
                await Hook("operation");
                var pending = new List<string>();
                foreach (var u in recomputed.Users)
                {
                    long enabled, confirmed;
                    using (var q = Cmd(c, tx, "SELECT \"Enabled\", \"EmailConfirmed\" FROM main.\"AspNetUsers\" WHERE \"Id\" = $u", ("$u", u.UserId)))
                    using (var r = q.ExecuteReader())
                    {
                        if (!r.Read()) throw new InvalidOperationException();
                        enabled = r.GetInt64(0); confirmed = r.GetInt64(1);
                    }
                    Exec(c, tx, "INSERT INTO main.\"EventRollbackAffectedUsers\" (\"OperationId\",\"UserId\",\"Change\",\"UserStatus\",\"ChangeHash\",\"NoticeState\") VALUES ($o,$u,$ch,$st,$h,$ns)",
                        ("$o", input.OperationKey), ("$u", u.UserId), ("$ch", u.Change), ("$st", enabled != 0 ? "active" : "disabled"), ("$h", u.ChangeHash), ("$ns", enabled != 0 && confirmed != 0 ? "Pending" : "Skipped"));
                    if (enabled != 0 && confirmed != 0) pending.Add(u.UserId);
                }
                await Hook("affected-users");
                Exec(c, tx, "INSERT INTO main.\"Audits\" (\"Id\",\"ActorId\",\"Action\",\"EntityId\",\"At\",\"Detail\") VALUES ($id,$a,$action,$e,$at,$d)",
                    ("$id", input.OperationKey), ("$a", input.Actor.UserId), ("$action", "EventRolledBack"), ("$e", eventId), ("$at", accepted),
                    ("$d", "ロールバック：" + input.SnapshotLabel + "の時点へ；参加登録の変更 " + recomputed.Users.Count.ToString(CultureInfo.InvariantCulture) + " 人"));
                await Hook("audit");

                // 17-9b：参加登録が変わった人への知らせ（受信箱・強制Push・メール。PR⑤）。同じトランザクションの SAVEPOINT の中で作る：
                // 実行が失敗すればこのトランザクションごと消える（知らせも残らない）。知らせの作成だけが失敗したら SAVEPOINT へ戻し、実行は成功のまま、状態（NotificationState／NoticeState）は
                // Unconnected／Pending のまま残る（送られていない）。宛先は NoticeState=Pending の人だけ（有効かつメール確認済み。Skipped は送らない）。
                var notification = NotificationUnconnected;
                if (pending.Count == 0)
                {
                    Exec(c, tx, "UPDATE main.\"EventRollbackOperations\" SET \"NotificationState\" = 'NotRequired' WHERE \"Id\" = $id", ("$id", input.OperationKey));
                    notification = NotificationNotRequired;
                }
                else if (notifier is not null)
                {
                    if (await WriteNoticeAsync(c, tx, new RollbackNoticeRequest(input.OperationKey, eventId, input.Actor.UserId, accepted, entry.At, pending), accepted, accepted + MailWindowSeconds))
                        notification = NotificationQueued;
                }
                await Hook("notice-done");

                // 17-10：FK違反が残っていないこと。
                // 対象15表と操作記録の表だけを調べる（範囲外の既存の不整合で全ロールバックが止まらないようにする）。表名は定数。
                foreach (var table in Specs.Select(x => x.Table).Concat(["EventRollbackOperations", "EventRollbackAffectedUsers"]))
                    using (var fk = Cmd(c, tx, $"PRAGMA main.foreign_key_check(\"{table}\")"))
                    using (var r = fk.ExecuteReader())
                        if (r.Read()) return new("conflict");
                await Hook("before-commit");
                tx.Commit(); // 17-11
                return new("ok", new RollbackDone(input.OperationKey, accepted, entry.SnapshotId, entry.Kind, entry.At, pre.SnapshotId, pre.At, recomputed.Users.Count, counts, notification));
            }
            catch (SqliteException e) when (e.SqliteErrorCode == 19) { return new("conflict"); } // 一意・CHECK・FK違反。トランザクションは破棄＝ROLLBACK
            catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) { return new("busy"); }
            catch (Exception) { return new("failed"); } // 想定外も失敗側（トランザクションは破棄＝ROLLBACK。例外本文は返さない）
        }
    }

    /// <summary>
    /// 知らせ（受信箱・強制Push・メール配信行）を SAVEPOINT の中で積む。成功したら <c>NoticeState</c>／<c>NotificationState</c> を <c>Queued</c> にして true。
    /// 失敗したら SAVEPOINT へ戻して false（呼び出し側のトランザクションは続行できる。固定語だけを標準エラーへ出す）。<paramref name="request"/>.UserIds は <c>NoticeState = Pending</c> の人だけ。
    /// </summary>
    async Task<bool> WriteNoticeAsync(SqliteConnection c, SqliteTransaction tx, RollbackNoticeRequest request, long mailDue, long mailExpires)
    {
        Exec(c, tx, "SAVEPOINT rb_notice");
        try
        {
            var baseline = FkViolations(c, tx, NoticeTables); // 知らせを書く前から在る違反（範囲外の既存の不整合）。今回の知らせの失敗にはしない
            await Hook("notice");
            await notifier!(c, tx, request, CancellationToken.None);
            foreach (var userId in request.UserIds)
                Exec(c, tx, "INSERT INTO main.\"EventRollbackMails\" (\"Id\",\"OperationId\",\"EventId\",\"UserId\",\"ChangedAt\",\"Due\",\"Expires\",\"Status\",\"Attempts\") VALUES ($id,$o,$e,$u,$at,$due,$ex,'Pending',0)",
                    ("$id", MailId(request.OperationKey, userId)), ("$o", request.OperationKey), ("$e", request.EventId), ("$u", userId), ("$at", request.AcceptedAt), ("$due", mailDue), ("$ex", mailExpires));
            if (Exec(c, tx, "UPDATE main.\"EventRollbackAffectedUsers\" SET \"NoticeState\" = 'Queued' WHERE \"OperationId\" = $o AND \"NoticeState\" = 'Pending'", ("$o", request.OperationKey)) != request.UserIds.Count) throw new InvalidOperationException();
            if (Exec(c, tx, "UPDATE main.\"EventRollbackOperations\" SET \"NotificationState\" = 'Queued' WHERE \"Id\" = $o", ("$o", request.OperationKey)) != 1) throw new InvalidOperationException();
            if (HasNewFkViolation(baseline, FkViolations(c, tx, NoticeTables))) throw new InvalidOperationException(); // 今回の知らせで増えた違反だけを失敗にする
            await Hook("notice-written");
            Exec(c, tx, "RELEASE rb_notice");
            return true;
        }
        catch (Exception)
        {
            Exec(c, tx, "ROLLBACK TO rb_notice");
            Exec(c, tx, "RELEASE rb_notice");
            Console.Error.WriteLine("SEM_EVENT_ROLLBACK_NOTICE_FAILED"); // 固定語だけ（例外本文・値は出さない）
            return false;
        }
    }

    /// <summary>
    /// 知らせの再積み（M2）。実行は成功したが知らせの作成に失敗した（<c>NotificationState = Unconnected</c>）操作について、保存済みの影響者一覧（<c>NoticeState = Pending</c>）から知らせを積み直す。
    /// 影響ユーザーは再計算しない（スナップショット・稼働中の参加登録に触れない）。<c>BEGIN IMMEDIATE</c> の1トランザクションの中で、操作の存在・イベント・操作者・<c>Unconnected</c> を確かめてから積むので、
    /// 同時の再送でも1回だけ積まれる（二重の行は決定的Id・一意索引でも防ぐ）。<c>Unconnected</c> 以外・別イベント・別操作者・通知器なしでは何もしない。
    /// 宛先は今も有効かつメール確認済みの人だけ（外れた人は <c>Skipped</c>）。受信箱・Push・メールの時刻と期限は今から数える（本文の変更日時は元の実行の時刻）。
    /// 戻り値は積み直した後の <c>NotificationState</c>（<c>Queued</c>／<c>NotRequired</c>）。何もしなかったら（積めなかった場合も含め）null。
    /// </summary>
    public async Task<string?> RequeueNoticeAsync(string liveDb, string operationKey, string eventId, string actorId)
    {
        if (notifier is null) return null;
        try
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = new Uri(liveDb).AbsoluteUri, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true, DefaultTimeout = 5, Pooling = false }.ToString());
            c.Open();
            SqliteTransaction tx;
            try { tx = c.BeginTransaction(deferred: false); }
            catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) { return null; }
            using (tx)
            {
                long acceptedAt, snapshotAt;
                using (var q = Cmd(c, tx, "SELECT \"AcceptedAt\", \"SnapshotAt\" FROM main.\"EventRollbackOperations\" WHERE \"Id\" = $id AND \"EventId\" = $e AND \"ActorId\" = $a AND \"NotificationState\" = 'Unconnected'",
                           ("$id", operationKey), ("$e", eventId), ("$a", actorId)))
                using (var r = q.ExecuteReader())
                {
                    if (!r.Read()) return null;
                    acceptedAt = r.GetInt64(0); snapshotAt = r.GetInt64(1);
                }
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                // 今も有効かつメール確認済みの人だけ。外れた人は送らない（Skipped）。
                Exec(c, tx, "UPDATE main.\"EventRollbackAffectedUsers\" SET \"NoticeState\" = 'Skipped' WHERE \"OperationId\" = $o AND \"NoticeState\" = 'Pending' " +
                    "AND NOT EXISTS (SELECT 1 FROM main.\"AspNetUsers\" u WHERE u.\"Id\" = \"EventRollbackAffectedUsers\".\"UserId\" AND u.\"Enabled\" = 1 AND u.\"EmailConfirmed\" = 1)", ("$o", operationKey));
                var pending = new List<string>();
                using (var q = Cmd(c, tx, "SELECT \"UserId\" FROM main.\"EventRollbackAffectedUsers\" WHERE \"OperationId\" = $o AND \"NoticeState\" = 'Pending' ORDER BY \"UserId\"", ("$o", operationKey)))
                using (var r = q.ExecuteReader())
                    while (r.Read()) pending.Add(r.GetString(0));
                string state;
                if (pending.Count == 0)
                {
                    if (Exec(c, tx, "UPDATE main.\"EventRollbackOperations\" SET \"NotificationState\" = 'NotRequired' WHERE \"Id\" = $id", ("$id", operationKey)) != 1) return null;
                    state = NotificationNotRequired;
                }
                else if (await WriteNoticeAsync(c, tx, new RollbackNoticeRequest(operationKey, eventId, actorId, acceptedAt, snapshotAt, pending, now), now, now + MailWindowSeconds)) state = NotificationQueued;
                else return null; // 積めなかった：Unconnected のまま（Skipped への変更も含め、このトランザクションごと破棄）
                tx.Commit();
                return state;
            }
        }
        catch (SqliteException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>1表の置き換え（設計 4.6・4.7）。件数（upserted／softDeleted／deleted）を返す。列の名前・順序・主キーが想定と違えば例外（全体を巻き戻す）。</summary>
    Dictionary<string, long> Replace(SqliteConnection c, SqliteTransaction tx, Spec spec, string eventId, DateTimeOffset now)
    {
        var table = EventSnapshotCatalog.Included.Single(t => t.Name == spec.Table);
        var (liveColumns, mainPk) = Columns(c, tx, "main", spec.Table);
        var (snapColumns, _) = Columns(c, tx, "snap", spec.Table);
        // 保管のあとに増えた列（稼働中にだけある列）は、戻さずに現在の値（新規の行は既定値）のままにする。保管にある列は、事前に形を確認済み（ShapeCompatible）。
        if (snapColumns.Count == 0 && EventSnapshotCatalog.MayBeAbsent.Contains(spec.Table))
            return new Dictionary<string, long>(StringComparer.Ordinal) { ["upserted"] = 0, ["softDeleted"] = 0, ["deleted"] = 0 }; // 古い保管に無い表は、今のままにする
        var mainColumns = liveColumns.Where(snapColumns.Contains).ToList();
        if (mainColumns.Count == 0 || mainColumns.Count != snapColumns.Count || !mainPk.SequenceEqual(spec.Keys, StringComparer.Ordinal)
            || spec.Keys.Any(k => !mainColumns.Contains(k)) || spec.Version is not null && !mainColumns.Contains(spec.Version) || spec.Mode == "soft" && !mainColumns.Contains("DeletedAt"))
            throw new InvalidOperationException();
        var t = Q(spec.Table);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal) { ["upserted"] = 0, ["softDeleted"] = 0, ["deleted"] = 0 };
        var eventParam = ("$e", (object?)eventId);

        if (spec.Mode == "update")
        {
            // 一度 true になったら戻さない値は max(現在, スナップショット)。
            var set = string.Join(", ", mainColumns.Where(x => !spec.Keys.Contains(x) && x != spec.Version).Select(x => x is "HasEverRegistrationPhase" or "ImportHistoryKnown"
                ? $"{Q(x)} = max({Q(x)}, (SELECT s.{Q(x)} FROM snap.{t} AS s WHERE s.\"Id\" = $e))"
                : $"{Q(x)} = (SELECT s.{Q(x)} FROM snap.{t} AS s WHERE s.\"Id\" = $e)"));
            var version = $"{Q(spec.Version!)} = max({Q(spec.Version!)}, (SELECT s.{Q(spec.Version!)} FROM snap.{t} AS s WHERE s.\"Id\" = $e)) + 1";
            var changed = Exec(c, tx, $"UPDATE main.{t} SET {(set.Length > 0 ? set + ", " : "")}{version} WHERE \"Id\" = $e AND EXISTS (SELECT 1 FROM snap.{t} AS s WHERE s.\"Id\" = $e)", eventParam);
            if (changed != 1) throw new InvalidOperationException();
            counts["upserted"] = changed;
            return counts;
        }

        var missing = $"NOT EXISTS (SELECT 1 FROM snap.{t} AS s WHERE {string.Join(" AND ", spec.Keys.Select(k => $"s.{Q(k)} = {t}.{Q(k)}"))})";
        var scope = table.WhereFor("main");
        if (spec.Table == "Phases") Exec(c, tx, $"UPDATE main.{t} SET \"IsActive\" = 0 WHERE ({scope}) AND \"IsActive\" = 1", eventParam); // 有効フェーズの一意索引を先に外す
        if (spec.Mode == "soft")
            counts["softDeleted"] = Exec(c, tx, $"UPDATE main.{t} SET \"DeletedAt\" = $del{(spec.Table == "Phases" ? ", \"IsActive\" = 0" : "")} WHERE ({scope}) AND \"DeletedAt\" IS NULL AND {missing}", eventParam, ("$del", Iso(now)));
        else
            counts["deleted"] = Exec(c, tx, $"DELETE FROM main.{t} WHERE ({scope}) AND {missing}", eventParam);

        var insertColumns = string.Join(", ", mainColumns.Select(Q));
        // 版は戻さず max(現在, スナップショット)+1。新規の行は スナップショット+1、競合時は excluded（＝スナップショット+1）から1を引いて max を取る。
        var select = string.Join(", ", mainColumns.Select(x => x == spec.Version ? $"s.{Q(x)} + 1" : $"s.{Q(x)}"));
        var updatable = mainColumns.Where(x => !spec.Keys.Contains(x)).ToList();
        var onConflict = updatable.Count == 0
            ? "DO NOTHING"
            : "DO UPDATE SET " + string.Join(", ", updatable.Select(x => x == spec.Version ? $"{Q(x)} = max({t}.{Q(x)}, excluded.{Q(x)} - 1) + 1" : $"{Q(x)} = excluded.{Q(x)}"));
        counts["upserted"] = Exec(c, tx, $"INSERT INTO main.{t} ({insertColumns}) SELECT {select} FROM snap.{t} AS s WHERE ({table.WhereFor("snap")}) ON CONFLICT ({string.Join(", ", spec.Keys.Select(Q))}) {onConflict}", eventParam);
        return counts;
    }

    /// <summary>保存済みの操作記録から結果を作る（再送の応答）。<paramref name="resultJson"/> の <c>counts</c> を読む。</summary>
    public static RollbackDone DoneFromRow(string operationKey, long acceptedAt, string snapshotId, string snapshotKind, long snapshotAt, string preSnapshotId, long preAt, int affectedUsers, string notificationState, string resultJson)
    {
        using var doc = JsonDocument.Parse(resultJson);
        var c = doc.RootElement.GetProperty("counts");
        int N(string name) => c.GetProperty(name).GetInt32();
        return new(operationKey, acceptedAt, snapshotId, snapshotKind, snapshotAt, preSnapshotId, preAt, affectedUsers,
            new(N("users"), N("answersChangedUsers"), N("commentsAdded"), N("commentsRemoved"), N("commentsChanged"), N("songsAdded"), N("songsRemoved")), notificationState);
    }
}
