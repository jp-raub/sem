using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;

// イベント単位のスナップショット PR①（T57：保存・自動取得）の検査。合成の一時ディレクトリ・合成DB・合成鍵だけ。実DB・鍵・volumeには触れない。
// 設計書 docs/runtime/EVENT-BACKUP-ROLLBACK-DESIGN.ja.md 13.1 の 1〜4（書き出し・同時取得・保持・分類の網羅）に対応する。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class BackupRunnerChecks
{
    static async Task EventSnapshotsAsync()
    {
        await EvCatalogAsync();
        await EvWriteAsync();
        await EvFailuresAsync();
        await EvRetentionAsync();
        EvNames();
    }

    // 合成の2イベント（A・B）。各イベントに全対象表の行を1つ以上入れる。利用者 synthetic の参加登録と回答も入れる。
    static async Task SeedEventsAsync(Layout l)
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(l.Db, SqliteOpenMode.ReadWrite)).Options);
        foreach (var e in new[] { "A", "B" }) {
            db.Add(new SessionEvent { Id = "ev-" + e, Title = "合成イベント" + e, ScheduledDate = "2026-12-20" });
            db.Add(new EventPhase { Id = "ph-" + e, EventId = "ev-" + e, Name = "合成フェーズ" });
            db.Add(new EventPartDefinition { Id = "pd-" + e, EventId = "ev-" + e, Name = "Gt", NormalizedName = "gt" });
            db.Add(new Song { Id = "so-" + e, EventId = "ev-" + e, Title = "合成曲" + e });
            db.Add(new SongPart { Id = "sp-" + e, EventId = "ev-" + e, SongId = "so-" + e, PartDefinitionId = "pd-" + e, AssignedUserId = "synthetic", PhaseId = "ph-" + e });
            db.Add(new EventQuestion { Id = "qu-" + e, EventId = "ev-" + e, Text = "合成の設問" });
            db.Add(new EventQuestionAnswer { QuestionId = "qu-" + e, UserId = "synthetic", Value = "回答-" + e, UpdatedAt = "2026-12-16T00:00:00Z" });
            db.Add(new EventSpectator { EventId = "ev-" + e, UserId = "synthetic", RegisteredAt = "2026-12-16T00:00:00Z", RegisteredBy = "synthetic" });
            db.Add(new EventCheckinItem { Id = "ck-" + e, EventId = "ev-" + e, Text = "合成の確認事項", SortOrder = 0 });
            db.Add(new EventSpectatorWait { EventId = "ev-" + e, UserId = "synthetic", Sequence = 1, RegisteredAt = "2026-12-16T00:00:00Z", RegisteredBy = "synthetic" });
            db.Add(new EventParticipantState { EventId = "ev-" + e, UserId = "synthetic", RowVersion = 1 });
            db.Add(new EventComment { Id = "co-" + e, EventId = "ev-" + e, UserId = "synthetic", Body = "合成コメント" + e, CreatedAt = "2026-12-16T00:00:00Z" });
            db.Add(new EventPushRule { EventId = "ev-" + e, Kind = "OpeningReminder", Version = 1, ChangedAt = 1 });
            db.Add(new EventHeaderImage { EventId = "ev-" + e, Data = [1, 2, 3, 4, 5, 6, 7, 8], Width = 1, Height = 1 });
        }
        await db.SaveChangesAsync();
        db.Add(new TimePart { Id = "tp-A", EventId = "ev-A", Kind = "Transition", Name = "転換" });
        db.Add(new EventShorteningPolicy { EventId = "ev-A", PartId = "tp-A" });
        db.Add(new EventThemePreference { EventId = "ev-A" });
        await db.SaveChangesAsync();
    }

    static string[] EvDirs(Layout l, bool verifiedOnly = false) =>
        Directory.GetDirectories(l.Bk).Select(Path.GetFileName).Select(n => n!).Where(n => BackupNames.EventAuto.IsMatch(n) && (!verifiedOnly || BackupRetention.IsVerified(Path.Combine(l.Bk, n)))).Order(StringComparer.Ordinal).ToArray();

    static async Task EvCatalogAsync()
    {
        var l = await NewAsync("ev-catalog");
        var tables = new List<string>();
        using (var c = new SqliteConnection(ProductStorage.ConnectionString(l.Db, SqliteOpenMode.ReadOnly))) {
            c.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
            using var r = q.ExecuteReader(); while (r.Read()) tables.Add(r.GetString(0));
        }
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(l.Db, SqliteOpenMode.ReadOnly)).Options);
        var modelTables = db.Model.GetEntityTypes().Select(t => t.GetTableName()).Where(n => n is not null).Select(n => n!).ToArray();
        Check(tables.Count > 20 && modelTables.Length > 20, "表の一覧が取れる");
        var missing = EventSnapshotCatalog.Unclassified(tables.Concat(modelTables));
        Check(missing.Length == 0, "全モデルの表が対象か対象外に分類済み（未分類: " + string.Join(",", missing) + "）");
        Check(EventSnapshotCatalog.Unclassified(tables.Concat(["NewFutureTable"])).SequenceEqual(["NewFutureTable"]), "未分類の表が増えたら検出する");
        Check(EventSnapshotCatalog.Unclassified(["sqlite_sequence"]).Length == 0, "sqlite_* は内部表として除く");
        Check(EventSnapshotCatalog.Excluded.ContainsKey("EventRollbackMails") && !EventSnapshotCatalog.Included.Any(t => t.Name == "EventRollbackMails") && EventSnapshotCatalog.Excluded["EventRollbackMails"] == EventSnapshotCatalog.Excluded["EventMailDeliveries"], "ロールバック後の知らせのメール（EventRollbackMails）は送信記録として分類し、戻さない（T57 PR⑤）");
        Check(new[] { "ManualNotificationMailAdmissions", "ManualNotificationMailDeliveries" }.All(t => EventSnapshotCatalog.Excluded.ContainsKey(t) && !EventSnapshotCatalog.Included.Any(i => i.Name == t) && EventSnapshotCatalog.Excluded[t] == EventSnapshotCatalog.Excluded["EventMailDeliveries"]), "任意通知のメール送付の2表は送信記録として分類し、戻さない（T58 PR-1）");
        var included = EventSnapshotCatalog.Included.Select(t => t.Name).ToArray();
        Check(included.Distinct().Count() == included.Length && !included.Any(EventSnapshotCatalog.Excluded.ContainsKey), "対象と対象外は重ならない");
        Check(included.All(tables.Contains) && EventSnapshotCatalog.Excluded.Keys.All(tables.Contains), "分類した表が実在する（古い名前が残らない）");
        Check(EventSnapshotCatalog.Excluded.Values.All(v => v.Length > 0), "対象外には理由がある");
        foreach (var t in new[] { "EventReceptions", "EventParticipantQrs", "EventQrReads", "EventProgressStates", "ProgressMarks", "EventReceptionStates", "ProgressEstimates", "EventAdmins", "AspNetUsers", "Audits" })
            Check(EventSnapshotCatalog.Excluded.ContainsKey(t), "対象外（受付・当日進行・権限・認証・監査）: " + t);
        // 対象表に秘密値らしい列が無い
        foreach (var t in included) {
            var cols = Strings(l.Db, "SELECT name FROM pragma_table_info('" + t + "')");
            Check(cols.Length > 0 && !cols.Any(EventSnapshotCatalog.ForbiddenColumn.IsMatch), "対象表に秘密値らしい列が無い: " + t);
        }
    }

    static string[] Strings(string db, string sql)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(db, SqliteOpenMode.ReadOnly)); c.Open();
        using var q = c.CreateCommand(); q.CommandText = sql; using var r = q.ExecuteReader();
        var list = new List<string>(); while (r.Read()) list.Add(Convert.ToString(r.GetValue(0))!); return list.ToArray();
    }

    static async Task EvWriteAsync()
    {
        var l = await NewAsync("ev-write");
        await SeedEventsAsync(l);
        var now = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        // 一般の自動作成の前に、既存の形式の項目（手動・形式外）を置き、触れないことを後で確かめる
        var manual = Fake(l, BackupKind.Manual, now.AddDays(-1));
        var r = await l.Runner(now, remnantLimit: 3).RunAsync(BackupKind.Auto);
        Check(r.Succeeded && r.Stage == "ok", "全体の自動バックアップは成功");
        var evName = "event-" + r.Name;
        Check(EvDirs(l).SequenceEqual([evName]) && BackupNames.EventAuto.IsMatch(evName), "全体と同じ時刻部の event-auto-* が1件できる");
        var dir = Path.Combine(l.Bk, evName);
        Check(BackupRetention.IsVerified(dir), "検証済み（状態: " + File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName)) + l.Err + ")");
        Check(Private(dir) && Private(Path.Combine(dir, "events")), "検証済み・ディレクトリは所有者のみ");
        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
        Check(files.All(Private), "ファイルは所有者のみ");
        Check(files.Select(f => Path.GetRelativePath(dir, f)).Order(StringComparer.Ordinal).SequenceEqual(new[] { "events/" + EventSnapshotWriter.FileNameFor("ev-A"), "events/" + EventSnapshotWriter.FileNameFor("ev-B"), "source.json", "verified.json" }.Order(StringComparer.Ordinal)),
            "source.json・イベントごと1ファイル（sha256(eventId).sqlite）・verified.json だけ");
        Check(EventSnapshotWriter.FileNameFor("ev-A").Length == 64 + ".sqlite".Length && !EventSnapshotWriter.FileNameFor("ev-A").Contains("ev-A"), "ファイル名にイベントIDを使わない");
        using (var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "verified.json")))) {
            var listed = doc.RootElement.GetProperty("files").EnumerateArray().ToDictionary(f => f.GetProperty("file").GetString()!, f => f.GetProperty("sha256").GetString()!);
            Check(listed.Count == 3 && listed.All(kv => Hash(Path.Combine(dir, kv.Key)) == kv.Value), "verified.json の sha256 が一致");
            Check(doc.RootElement.GetProperty("events").GetInt32() == 2 && doc.RootElement.GetProperty("kind").GetString() == "event-auto" && doc.RootElement.GetProperty("migrations").GetArrayLength() > 0, "verified.json に件数・種類・migrations");
        }
        using (var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "source.json"))))
            Check(doc.RootElement.GetProperty("source").GetString() == r.Name && doc.RootElement.GetProperty("sourceVerifiedSha256").GetString() == Hash(Path.Combine(l.Bk, r.Name!, "verified.json")), "source.json に元の全体バックアップ名とその verified.json の sha256");

        foreach (var (id, other) in new[] { ("ev-A", "ev-B"), ("ev-B", "ev-A") }) {
            var f = Path.Combine(dir, "events", EventSnapshotWriter.FileNameFor(id));
            var tables = Strings(f, "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name");
            Check(tables.SequenceEqual(EventSnapshotCatalog.Included.Select(t => t.Name).Append("SnapshotMeta").Order(StringComparer.Ordinal)), "対象の表とメタだけ（認証・監査・受付の表が無い）: " + id);
            foreach (var t in EventSnapshotCatalog.Included) {
                var expected = t.Name == "EventShorteningPolicies" || t.Name == "TimeParts" || t.Name == "EventThemePreferences" ? (id == "ev-A" ? 1 : 0) : 1;
                Check(Scalar(f, "SELECT COUNT(*) FROM \"" + t.Name + "\"") == expected, "行数がそのイベントの分だけ: " + id + "/" + t.Name);
            }
            Check(Text(f, "SELECT Title FROM SessionEvents") == "合成イベント" + id[^1] && Text(f, "SELECT Value FROM EventQuestionAnswers") == "回答-" + id[^1], "内容が元と一致: " + id);
            Check(Text(f, "SELECT \"EventId\" || '|' || \"Kind\" || '|' || \"Schema\" FROM SnapshotMeta") == id + "|auto|1", "メタ: " + id);
            Check(Scalar(f, "SELECT COUNT(*) FROM SnapshotMeta") == 1 && Scalar(f, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND sql IS NOT NULL") > 0, "メタ1行・索引も写す");
            var bytes = File.ReadAllBytes(f); var text = System.Text.Encoding.UTF8.GetString(bytes);
            Check(!text.Contains("合成イベント" + other[^1]) && !text.Contains("回答-" + other[^1]) && !text.Contains("合成コメント" + other[^1]), "他イベントの内容が無い: " + id);
            Check(!text.Contains("example.invalid") && !text.Contains("synthetic-stamp") && !text.Contains("合成人物") && !text.Contains("<key") && !text.Contains(Sentinel), "メール・SecurityStamp・表示名・鍵・パスが入っていない: " + id);
            Check(!File.Exists(f + "-journal") && !File.Exists(f + "-wal") && !File.Exists(f + "-shm"), "単一ファイルで完結: " + id);
        }
        // 参加登録（演奏枠・観覧）と回答は含まれる（ロールバックの材料）
        var fa = Path.Combine(dir, "events", EventSnapshotWriter.FileNameFor("ev-A"));
        Check(Text(fa, "SELECT AssignedUserId || '|' || PhaseId FROM SongParts") == "synthetic|ph-A" && Scalar(fa, "SELECT COUNT(*) FROM EventSpectators") == 1, "参加登録（演奏枠・観覧）が入る");

        // 既存の枠は変わらない：全体の一覧・復元・残骸の対象に event-* が入らない
        Check(!BackupNames.IsBackupName(evName) && !BackupNames.IsRestorableName(evName) && BackupRetention.CountRemnants(l.Bk) == 0, "全体の名前判定・残骸の数に影響しない");
        Check(Directory.Exists(Path.Combine(l.Bk, manual)), "手動バックアップに触れない");
        var st = RetStatus(l);
        Check(st.GetProperty("eventSnapshots").GetProperty("result").GetString() == "ok" && st.GetProperty("lastAuto").GetProperty("result").GetString() == "ok", "状態ファイルに eventSnapshots=ok");
        Check(NoLeak(l, File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName)), l.Err.ToString()) && l.Err.ToString() == "", "状態・標準エラーにパス・秘密がなく、成功は標準エラーへ書かない");
        // 手動では作らない
        var mr = await l.Runner(now.AddMinutes(5), remnantLimit: 3).RunAsync(BackupKind.Manual);
        Check(mr.Succeeded && EvDirs(l).Length == 1, "手動の全体バックアップでは event-auto を作らない（PR①は自動のみ）");

        // イベントが0件でも作れる
        var empty = await NewAsync("ev-empty");
        var er = await empty.Runner(now, remnantLimit: 3).RunAsync(BackupKind.Auto);
        Check(er.Succeeded && EvDirs(empty, true).Length == 1 && Directory.GetFiles(Path.Combine(empty.Bk, EvDirs(empty)[0]), "*.sqlite", SearchOption.AllDirectories).Length == 0, "イベント0件でも検証済みの空のスナップショットができる");
    }

    static async Task EvFailuresAsync()
    {
        var l = await NewAsync("ev-fail");
        await SeedEventsAsync(l);
        var now = new DateTimeOffset(2026, 12, 21, 3, 0, 0, TimeSpan.Zero);
        // 段階ごとの失敗：全体は成功のまま、状態に固定語、標準エラーに固定語1行、検証済みにならない
        foreach (var stage in new[] { "copy", "verify", "mark" }) {
            l.Err.GetStringBuilder().Clear();
            var runner = l.Runner(now = now.AddMinutes(1), remnantLimit: int.MaxValue);
            runner.EventStageHook = s => s == stage ? throw new IOException(Sentinel + l.Dir) : Task.CompletedTask;
            var r = await runner.RunAsync(BackupKind.Auto);
            Check(r.Succeeded && r.Stage == "ok", "イベント書き出しが失敗（" + stage + "）しても全体は ok");
            Check(l.Err.ToString() == "SEM_EVENT_SNAPSHOT_FAILED stage=" + stage + Environment.NewLine && NoLeak(l, l.Err.ToString()), "標準エラーは固定語1行だけ（" + stage + "）");
            var st = RetStatus(l);
            Check(st.GetProperty("eventSnapshots").GetProperty("result").GetString() == stage && st.GetProperty("lastAuto").GetProperty("result").GetString() == "ok" && NoLeak(l, File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName))), "状態に固定語（" + stage + "）・全体は ok");
            var failed = Path.Combine(l.Bk, "event-" + r.Name);
            Check(Directory.Exists(failed) && !BackupRetention.IsVerified(failed), "失敗したコピーは残り、検証済みではない（" + stage + "）");
        }
        Check(EvDirs(l, true).Length == 0 && EvDirs(l).Length == 3 && BackupRetention.CountEventRemnants(l.Bk) == 3 && BackupRetention.CountRemnants(l.Bk) == 0, "残骸3件は event 側だけに数える（全体の残骸は0）");

        // 残骸が3件なら以降のイベント作成を止める（全体は成功。残骸は消さない）
        l.Err.GetStringBuilder().Clear();
        var before = Snapshots(l);
        var blocked = await l.Runner(now = now.AddMinutes(1), remnantLimit: 3).RunAsync(BackupKind.Auto);
        Check(blocked.Succeeded && l.Err.ToString() == "SEM_EVENT_SNAPSHOT_FAILED stage=remnant-limit" + Environment.NewLine, "残骸3件：全体は ok、イベントは remnant-limit");
        Check(RetStatus(l).GetProperty("eventSnapshots").GetProperty("result").GetString() == "remnant-limit" && EvDirs(l).Length == 3 && Snapshots(l).Except(before).Count() == 1, "状態に remnant-limit・event を作らず何も消さない（増えたのは全体の1件だけ）");
        // 人が残骸を消せば再開できる
        foreach (var d in EvDirs(l)) Directory.Delete(Path.Combine(l.Bk, d), true);
        l.Err.GetStringBuilder().Clear();
        var again = await l.Runner(now = now.AddMinutes(1), remnantLimit: 3).RunAsync(BackupKind.Auto);
        Check(again.Succeeded && l.Err.ToString() == "" && EvDirs(l, true).SequenceEqual(["event-" + again.Name]) && RetStatus(l).GetProperty("eventSnapshots").GetProperty("result").GetString() == "ok", "残骸を消せば再開できる");

        // 壊れたファイル：書き出した後に中身を壊すと verify で拒否（検証済みにならない）
        l.Err.GetStringBuilder().Clear();
        var corrupt = l.Runner(now = now.AddMinutes(1), remnantLimit: int.MaxValue);
        corrupt.EventStageHook = s => { if (s == "verify") foreach (var f in Directory.GetFiles(l.Bk, "*.sqlite", SearchOption.AllDirectories).Where(f => f.Contains("event-auto-") && !f.Contains("verified"))) if (!BackupRetention.IsVerified(Path.GetDirectoryName(Path.GetDirectoryName(f))!)) File.WriteAllText(f, "not a database"); return Task.CompletedTask; };
        var cr = await corrupt.RunAsync(BackupKind.Auto);
        Check(cr.Succeeded && RetStatus(l).GetProperty("eventSnapshots").GetProperty("result").GetString() == "verify" && !BackupRetention.IsVerified(Path.Combine(l.Bk, "event-" + cr.Name)), "書き出し後に壊れたファイルは検証で拒否し、検証済みにしない");
        Check(Directory.Exists(Path.Combine(l.Bk, "event-" + again.Name)) && BackupRetention.IsVerified(Path.Combine(l.Bk, "event-" + again.Name)), "壊れた1件が他の検証済みに影響しない");

        // 全体の自動バックアップ自体が失敗したら、イベントは作らない
        var l2 = await NewAsync("ev-nofull");
        File.Delete(l2.Db);
        var nf = await l2.Runner(now, remnantLimit: 3).RunAsync(BackupKind.Auto);
        Check(!nf.Succeeded && EvDirs(l2).Length == 0, "全体が失敗したらイベントのスナップショットは作らない");
    }

    static async Task EvRetentionAsync()
    {
        var l = await NewAsync("ev-retention");
        await SeedEventsAsync(l);
        var t0 = new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);
        // 無関係な項目：手動・退避・形式外・イベント手動・リンク・通常ファイル（触れない）
        var manual = Fake(l, BackupKind.Manual, t0.AddDays(-400));
        var other = new[] { "event-manual-20261201T000000000-" + new string('a', 32), "event-prerb-20261201T000000000-" + new string('b', 32), "event-auto-bad", "pre-restore-20261201T000000000-" + new string('c', 32) };
        foreach (var o in other) { Directory.CreateDirectory(Path.Combine(l.Bk, o), Dir700); File.WriteAllText(Path.Combine(l.Bk, o, "verified.json"), "{\"files\":[]}"); }
        File.WriteAllText(Path.Combine(l.Bk, "event-auto-note.txt"), "x");
        var names = new List<string>();
        for (var i = 0; i < 9; i++) {
            var r = await l.Runner(t0.AddDays(i), remnantLimit: 3).RunAsync(BackupKind.Auto);
            Check(r.Succeeded, "自動バックアップ " + i);
            names.Add(r.Name!);
        }
        var keptFull = Snapshots(l).Where(n => BackupNames.Auto.IsMatch(n)).ToArray();
        var keptEvents = EvDirs(l, true);
        Check(keptFull.Length == 7 && keptEvents.Length == 7, "全体の auto-* と同じ7世代（全体7・イベント7）");
        Check(keptEvents.SequenceEqual(keptFull.Select(n => "event-" + n).Order(StringComparer.Ordinal)), "残る世代が全体の auto-* と一致する");
        Check(!keptEvents.Contains("event-" + names[0]) && !keptEvents.Contains("event-" + names[1]) && keptEvents.Contains("event-" + names[8]), "古い2件が消え、最新が残る");
        Check(Directory.Exists(Path.Combine(l.Bk, manual)) && other.All(o => Directory.Exists(Path.Combine(l.Bk, o))) && File.Exists(Path.Combine(l.Bk, "event-auto-note.txt")), "手動・退避・形式外・event-manual/prerb・通常ファイルに触れない");
        Check(BackupRetention.CountRemnants(l.Bk) == 0 && BackupRetention.CountEventRemnants(l.Bk) == 0, "残骸は0（event-auto-bad は形式外・event-manual/prerb は数えない）");

        // 未検証の event-auto（壊れた verified.json・files なし）は残骸として数え、保持は消さない
        var junk = "event-auto-20261101-20261101T000000000-" + new string('d', 32);
        Directory.CreateDirectory(Path.Combine(l.Bk, junk), Dir700); File.WriteAllText(Path.Combine(l.Bk, junk, "verified.json"), "{ broken");
        var junk2 = "event-auto-20261102-20261102T000000000-" + new string('e', 32);
        Directory.CreateDirectory(Path.Combine(l.Bk, junk2), Dir700); File.WriteAllText(Path.Combine(l.Bk, junk2, "verified.json"), "{\"nofiles\":1}");
        Check(BackupRetention.CountEventRemnants(l.Bk) == 2 && !BackupRetention.IsVerified(Path.Combine(l.Bk, junk)), "壊れた verified.json は未検証＝残骸");
        var r9 = await l.Runner(t0.AddDays(9), remnantLimit: 3).RunAsync(BackupKind.Auto);
        Check(r9.Succeeded && Directory.Exists(Path.Combine(l.Bk, junk)) && Directory.Exists(Path.Combine(l.Bk, junk2)) && EvDirs(l, true).Length == 7, "保持は未検証の残骸を消さず、検証済みは7世代のまま");

        // 時計の巻き戻り：より新しい時刻の検証済みがあれば整理しない
        var rewind = await l.Runner(t0.AddDays(-30), remnantLimit: 3).RunAsync(BackupKind.Auto);
        Check(rewind.Succeeded && EvDirs(l, true).Length == 8 && Directory.Exists(Path.Combine(l.Bk, "event-" + rewind.Name)), "時計が巻き戻っても今回分を最古と誤認して消さない（整理しない）");

        // リンクを含む古い世代は消さない
        var link = EvDirs(l, true).Where(n => n != "event-" + rewind.Name).OrderBy(n => n[(n.IndexOf("-2") + 1)..], StringComparer.Ordinal).First();
        var linkTarget = Path.Combine(l.Dir, "outside"); Directory.CreateDirectory(linkTarget, Dir700);
        File.CreateSymbolicLink(Path.Combine(l.Bk, link, "events", "link.sqlite"), Path.Combine(linkTarget, "x"));
        var rl = await l.Runner(t0.AddDays(20), remnantLimit: 3).RunAsync(BackupKind.Auto);
        Check(rl.Succeeded && Directory.Exists(Path.Combine(l.Bk, link)) && !Directory.Exists(Path.Combine(l.Bk, "event-" + rewind.Name)), "リンクを含む古い世代は消さず、他の期限切れは消す");
        Check(Directory.Exists(linkTarget), "リンク先に触れない");
    }

    static void EvNames()
    {
        var ok = "20261216-20261216T120000000-" + new string('f', 32);
        Check(BackupNames.EventAuto.IsMatch("event-auto-" + ok) && BackupNames.EventManual.IsMatch("event-manual-20261216T120000000-" + new string('f', 32)) && BackupNames.EventPreRollback.IsMatch("event-prerb-20261216T120000000-" + new string('f', 32)), "名前の正規表現（auto・manual・prerb）");
        foreach (var bad in new[] { "event-auto-" + ok + "\n", "event-auto-" + ok + "x", "event-auto-2026121-20261216T120000000-" + new string('f', 32), "event-auto-" + ok.ToUpperInvariant(), "xevent-auto-" + ok, "auto-" + ok, "event-auto-" + ok.Replace("f", "g") })
            Check(!BackupNames.EventAuto.IsMatch(bad), "名前の正規表現は厳密一致: " + bad.Replace("\n", "\\n"));
        Check(!BackupNames.IsBackupName("event-auto-" + ok) && !BackupNames.IsRestorableName("event-auto-" + ok), "既存の判定（一覧・復元）には含めない");
        Check(EventSnapshotWriter.NameFor("auto-" + ok) == "event-auto-" + ok, "全体の名前から同じ時刻部の名前ができる");
    }
}
