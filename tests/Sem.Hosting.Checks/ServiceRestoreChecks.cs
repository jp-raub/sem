using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sem.Hosting;

// サービス全体の復旧（予約→起動時に適用。docs/runtime/SERVICE-RESTORE-DESIGN.ja.md）の検査。合成の一時ディレクトリ・合成DB・合成鍵だけを使い、実DB・鍵・volumeには触れない。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class BackupRunnerChecks
{
    static string Hash64(char c) => new(c, 64);

    // 承認済みの削除を合成する（申請・削除済みの印・本人の行の消去。実際の承認と同じ消去の定義 AccountErasure を使う）。
    static void DeleteAccount(Layout l, string userId, string requestId, string hash, long at)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(l.Db)); c.Open();
        using var tx = c.BeginTransaction();
        void Run(string sql) { using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        Run($"INSERT INTO AccountDeletionRequests (Id,UserId,Reason,Status,CreatedAt,DecidedAt,DecidedBy) VALUES ('{requestId}','{userId}','','Approved',{at - 10},{at},NULL)");
        Run($"INSERT INTO DeletedAccounts (UserId,DeletedAt,RecoveryKeyHash,RequestId,RecoveredAt,RecoveredToUserId) VALUES ('{userId}',{at},'{hash}','{requestId}',NULL,NULL)");
        AccountErasure.Apply(c, tx, userId);
        tx.Commit();
        SqliteConnection.ClearAllPools();
    }

    static async Task RestServiceRestore()
    {
        await ReservationPrimitives();
        await StartupApply();
        await StartupRefusals();
    }

    static async Task ReservationPrimitives()
    {
        var l = await NewAsync("sr-res"); var other = await NewAsync("sr-res-other");
        var name = await MakeBackup(l, BackupKind.Manual, RestBase);
        var sha = RestoreReservation.MarkerSha(l.Backup, name)!;
        Check(sha.Length == 64 && RestoreReservation.MarkerSha(l.Backup, "../" + name) is null && RestoreReservation.MarkerSha(l.Backup, "manual-x") is null, "復旧の予約：検証ファイルのSHA-256（不正な名前・無いコピーはnull）");
        var path = Path.Combine(l.Bk, RestoreReservation.FileName);
        Check(RestoreReservation.Read(l.Product, l.Backup, RestBase, out _) == ReservationState.None, "復旧の予約：無ければNone");
        Check(RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-1", RestBase, out var data) == ReservationCreate.Created && data is not null &&
              data.ExpiresAt - data.RequestedAt == 900 && File.Exists(path) && !File.ReadAllText(path).Contains(name) && !File.ReadAllText(path).Contains("admin-1"), "復旧の予約：作成（15分・保護され、名前も利用者IDも平文で読めない）");
        Check(RestoreReservation.Read(l.Product, l.Backup, RestBase.AddMinutes(14), out var read) == ReservationState.Valid && read == data, "復旧の予約：期限内はValid");
        Check(RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-2", RestBase.AddMinutes(1), out _) == ReservationCreate.Conflict, "復旧の予約：有効な予約があれば2件目は作れない");
        Check(RestoreReservation.Read(l.Product, l.Backup, RestBase.AddMinutes(16), out _) == ReservationState.Expired, "復旧の予約：期限切れはExpired");
        Check(RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-3", RestBase.AddMinutes(16), out var renewed) == ReservationCreate.Created && renewed!.RequestedBy == "admin-3", "復旧の予約：期限切れは置き換えられる");
        var bytes = File.ReadAllBytes(path); bytes[bytes.Length / 2] ^= 1; File.WriteAllBytes(path, bytes);
        Check(RestoreReservation.Read(l.Product, l.Backup, RestBase.AddMinutes(17), out _) == ReservationState.Invalid, "復旧の予約：1バイトの改ざんはInvalid");
        Check(RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-4", RestBase.AddMinutes(17), out _) == ReservationCreate.Created, "復旧の予約：壊れた予約は置き換えられる");
        var otherProduct = other.Product; // 別の鍵リングで読む（別の配置から持ち込まれた予約）
        File.Copy(path, Path.Combine(other.Bk, RestoreReservation.FileName), true);
        Check(RestoreReservation.Read(otherProduct, other.Backup, RestBase.AddMinutes(17), out _) == ReservationState.Invalid, "復旧の予約：別の鍵リングで保護された予約は読めない（Invalid）");
        File.WriteAllBytes(path, new byte[20000]);
        Check(RestoreReservation.Read(l.Product, l.Backup, RestBase, out _) == ReservationState.Invalid, "復旧の予約：大きすぎるファイルはInvalid");
        Check(RestoreReservation.Cancel(l.Backup) && !File.Exists(path) && RestoreReservation.Cancel(l.Backup), "復旧の予約：取り消し（無くても成功）");
        var target = Path.Combine(l.Dir, "link-target"); File.WriteAllText(target, "x"); File.CreateSymbolicLink(path, target);
        Check(RestoreReservation.Read(l.Product, l.Backup, RestBase, out _) == ReservationState.Invalid && RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-5", RestBase, out _) == ReservationCreate.Failed && File.ReadAllText(target) == "x", "復旧の予約：リンクは読まず・書かない");
        File.Delete(path);
        Check(RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-6", RestBase, out _) == ReservationCreate.Created, "復旧の予約：前提");
        var first = RestoreReservation.Consume(l.Backup, out var consumed);
        Check(first && !File.Exists(path) && File.Exists(consumed) && !RestoreReservation.Consume(l.Backup, out _), "復旧の予約：消費は1回だけ（名前を変えて再実行を防ぐ）");
        RestoreReservation.DropConsumed(consumed);
        Check(!Directory.GetFiles(l.Bk, "restore-request*").Any(), "復旧の予約：消費後に残らない");
    }

    // 予約→起動時の適用：バックアップより後に承認された削除が、戻った個人情報から再び消される。
    static async Task StartupApply()
    {
        var l = await NewAsync("sr-apply"); await SeedRestoreData(l); await AddUser(l, "synthetic4");
        Exec(l.Db, "INSERT INTO AspNetUserClaims (UserId, ClaimType, ClaimValue) VALUES ('synthetic2','t','v');");
        DeleteAccount(l, "synthetic4", "11111111-1111-1111-1111-111111111111", Hash64('4'), 100); // バックアップの時点で削除済み
        var name = await MakeBackup(l, BackupKind.Manual, RestBase.AddHours(1));
        // バックアップ後：synthetic2の削除が承認され、synthetic3が登録される（復旧で存在しなくなる）。
        DeleteAccount(l, "synthetic2", "22222222-2222-2222-2222-222222222222", Hash64('b'), 200);
        await AddUser(l, "synthetic3");
        Check(Scalar(l.Db, "SELECT count(*) FROM AspNetUsers WHERE Id='synthetic2' AND Email IS NULL") == 1, "復旧の適用：前提（今のDBでは削除済み）");
        var sha = RestoreReservation.MarkerSha(l.Backup, name)!; var at = new DateTimeOffset(2026, 12, 8, 1, 2, 3, TimeSpan.Zero);
        Check(RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-7", at.AddMinutes(-1), out _) == ReservationCreate.Created, "復旧の適用：前提（予約）");
        var err = new StringWriter();
        var outcome = await RestoreStartup.ApplyAsync(l.Product, l.Backup, err, NotRoot, new FixedClock(at));
        Check(outcome == "restored" && err.ToString().Trim() == "SEM_RESTORE_APPLIED result=restored sessions=revoked deleted-accounts-reapplied=1", "復旧の適用：起動時に復元され、固定語の1行だけを出す");
        Check(!Directory.GetFiles(l.Bk, "restore-request*").Any(), "復旧の適用：予約は消費されて残らない");
        Check(Scalar(l.Db, "SELECT count(*) FROM AspNetUsers WHERE Id='synthetic3'") == 0, "復旧の適用：バックアップ後に登録された利用者は存在しない");
        Check(Scalar(l.Db, "SELECT count(*) FROM AspNetUsers WHERE Id='synthetic2' AND Email IS NULL AND NormalizedEmail IS NULL AND UserName='deleted:synthetic2' AND Enabled=0 AND EmailConfirmed=0 AND DisplayName='合成synthetic2'") == 1 &&
              Scalar(l.Db, "SELECT count(*) FROM AspNetUserClaims WHERE UserId='synthetic2'") == 0, "復旧の適用：戻った個人情報を再び消去し、表示名だけ残す");
        Check(Scalar(l.Db, "SELECT count(*) FROM DeletedAccounts WHERE UserId='synthetic2' AND RecoveryKeyHash='" + Hash64('b') + "' AND RequestId='22222222-2222-2222-2222-222222222222' AND DeletedAt=200 AND RecoveredAt IS NULL") == 1 &&
              Scalar(l.Db, "SELECT count(*) FROM AccountDeletionRequests WHERE Id='22222222-2222-2222-2222-222222222222' AND Status='Approved' AND Reason='' AND DecidedAt=200") == 1, "復旧の適用：削除済みの印と承認済みの申請を引き継ぐ（受け取った復旧キーが復元後も使える）");
        Check(Scalar(l.Db, "SELECT count(*) FROM DeletedAccounts") == 2 && Scalar(l.Db, "SELECT count(*) FROM AspNetUsers WHERE Id='synthetic' AND Email='synthetic@example.invalid' AND Enabled=1") == 1, "復旧の適用：バックアップ時点で削除済みの人は変わらず、未削除の人は触れない");
        Check(Scalar(l.Db, "SELECT count(*) FROM Audits WHERE Action='BackupRestored' AND Detail LIKE 'source=" + name + " pre=pre-restore-%requestedBy=admin-7 erased=1'") == 1, "復旧の適用：監査に復元元・予約者・再消去の件数");
        var lr = RetStatus(l).GetProperty("lastRestore");
        Check(lr.GetProperty("result").GetString() == "ok" && lr.GetProperty("erasedAccounts").GetInt32() == 1 && lr.GetProperty("source").GetString() == name, "復旧の適用：結果をDBの外にも記録（再消去の件数つき）");
        var before = Fingerprint(l.Db);
        Check(await RestoreStartup.ApplyAsync(l.Product, l.Backup, new StringWriter(), NotRoot, new FixedClock(at)) is null && Fingerprint(l.Db) == before, "復旧の適用：次の起動では予約が無く、何も変わらない（一回性）");
    }

    // 適用しない場合：期限切れ・改ざん・コピーの書き換え・復元できないコピー・root。通常起動へ進み、DBは変わらず、結果を状態ファイルへ残す。
    static async Task StartupRefusals()
    {
        var l = await NewAsync("sr-refuse"); await SeedRestoreData(l);
        var name = await MakeBackup(l, BackupKind.Manual, RestBase);
        Exec(l.Db, "UPDATE AspNetUsers SET DisplayName='変更後';");
        var sha = RestoreReservation.MarkerSha(l.Backup, name)!;
        var path = Path.Combine(l.Bk, RestoreReservation.FileName);
        var fp0 = Fingerprint(l.Db); var kt0 = KeyTree(l.Keys);
        async Task<(string? Outcome, string Err)> Run(DateTimeOffset now, RestoreBackupHooks? hooks = null)
        {
            var err = new StringWriter(); var o = await RestoreStartup.ApplyAsync(l.Product, l.Backup, err, hooks ?? NotRoot, new FixedClock(now)); return (o, err.ToString().Trim());
        }
        void Unchanged(string label) => Check(Fingerprint(l.Db) == fp0 && KeyTree(l.Keys) == kt0 && Text(l.Db, "SELECT DisplayName FROM AspNetUsers WHERE Id='synthetic'") == "変更後" && !Directory.GetFiles(l.Bk, "restore-request*").Any() && !Directory.GetFileSystemEntries(l.Data, ".sem-restore-*").Any(), label);

        RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-8", RestBase, out _);
        var expired = await Run(RestBase.AddMinutes(20));
        Check(expired.Outcome == "expired" && expired.Err == "SEM_RESTORE_RESERVATION_REJECTED reason=expired" && RetStatus(l).GetProperty("lastRestore").GetProperty("result").GetString() == "expired", "復旧の適用：期限切れは適用せず、結果を記録");
        Unchanged("復旧の適用：期限切れでDB・予約は変わらない（予約は消費済み）");

        RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-8", RestBase, out _);
        var bytes = File.ReadAllBytes(path); bytes[bytes.Length / 2] ^= 1; File.WriteAllBytes(path, bytes);
        var tampered = await Run(RestBase.AddMinutes(1));
        Check(tampered.Outcome == "invalid" && tampered.Err == "SEM_RESTORE_RESERVATION_REJECTED reason=invalid", "復旧の適用：改ざんは適用しない");
        Unchanged("復旧の適用：改ざんでDBは変わらない");

        RestoreReservation.Create(l.Product, l.Backup, name, sha, "admin-8", RestBase, out _);
        EditMarker(Path.Combine(l.Bk, name), n => n["createdBy"] = "swapped");
        var changed = await Run(RestBase.AddMinutes(1));
        Check(changed.Outcome == "changed" && changed.Err == "SEM_RESTORE_RESERVATION_REJECTED reason=changed" && RetStatus(l).GetProperty("lastRestore").GetProperty("result").GetString() == "changed", "復旧の適用：予約後にコピーの検証ファイルが書き換わっていれば適用しない");
        Unchanged("復旧の適用：すり替えでDBは変わらない");

        var bad = await MakeBackup(l, BackupKind.Manual, RestBase.AddHours(2)); EditMarker(Path.Combine(l.Bk, bad), n => n["migrations"] = new System.Text.Json.Nodes.JsonArray("0_Other"));
        RestoreReservation.Create(l.Product, l.Backup, bad, RestoreReservation.MarkerSha(l.Backup, bad)!, "admin-8", RestBase, out _);
        var mismatch = await Run(RestBase.AddMinutes(1));
        Check(mismatch.Outcome == "rejected" && mismatch.Err == "SEM_RESTORE_RESERVATION_REJECTED reason=migration-mismatch" && RetStatus(l).GetProperty("lastRestore").GetProperty("result").GetString() == "refused", "復旧の適用：今のイメージで開けないコピーは適用しない");
        Unchanged("復旧の適用：migrationの不一致でDBは変わらない");

        RestoreReservation.Create(l.Product, l.Backup, name, RestoreReservation.MarkerSha(l.Backup, name)!, "admin-8", RestBase, out _);
        var asRoot = await Run(RestBase.AddMinutes(1), new RestoreBackupHooks(TreatAsRoot: true));
        Check(asRoot.Outcome is not ("restored" or "partial" or "failed") && asRoot.Err.StartsWith("SEM_RESTORE_RESERVATION_REJECTED reason=root-not-allowed", StringComparison.Ordinal), "復旧の適用：root実行では適用しない");
        Unchanged("復旧の適用：rootの拒否でDBは変わらない");
        Check(NoLeak(l, expired.Err, tampered.Err, changed.Err, mismatch.Err, asRoot.Err, File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName))), "復旧の適用：出力・状態ファイルにパス・秘密・利用者IDを出さない");
    }
}
