using System.Runtime.Versioning;
namespace Sem.Hosting;

/// <summary>
/// 起動時の復旧の適用（設計 docs/runtime/SERVICE-RESTORE-DESIGN.ja.md 4章）。Web画面が作った予約（<see cref="RestoreReservation"/>）があれば、
/// migrationの判定・通常起動より前に、運用者コマンドと同じ復元の全手順（<see cref="BackupRestorer.ConfirmAsync"/>）を実行する。
/// 予約は読んだ時点で名前を変えて消費する（再起動を繰り返しても1回だけ）。期限切れ・改ざん・コピーの書き換え・検証失敗は<b>適用せず通常起動</b>し、結果を状態ファイルへ残す。
/// 標準エラーには固定語の1行だけを出す（名前・パス・例外本文・利用者IDは出さない）。
/// </summary>
public static class RestoreStartup
{
    /// <summary>元へ戻せなかった復元の印があるか（ある間は通常起動しない）。</summary>
    public static bool Blocked(BackupSettings backup) => BackupRestorer.Blocked(backup);


    [SupportedOSPlatform("linux")]
    public static async Task<string?> ApplyAsync(ProductSettings product, BackupSettings? backup, TextWriter error, RestoreBackupHooks? hooks = null, TimeProvider? clock = null, CancellationToken ct = default)
    {
        if (backup is null || !OperatingSystem.IsLinux()) return null;
        clock ??= TimeProvider.System;
        var state = RestoreReservation.Read(product, backup, clock.GetUtcNow(), out var data);
        if (state == ReservationState.None) return null;
        if (!RestoreReservation.Consume(backup, out var consumed)) { error.WriteLine("SEM_RESTORE_RESERVATION_REJECTED reason=not-consumed"); return "not-consumed"; }
        try
        {
            if (state != ReservationState.Valid)
            {
                var why = state == ReservationState.Expired ? "expired" : "invalid";
                BackupRestorer.RecordStatus(backup.Directory, clock, why, data?.Name ?? "unknown", null, "reservation");
                error.WriteLine("SEM_RESTORE_RESERVATION_REJECTED reason=" + why);
                return why;
            }
            if (!string.Equals(RestoreReservation.MarkerSha(backup, data!.Name), data.MarkerSha256, StringComparison.Ordinal))
            {
                BackupRestorer.RecordStatus(backup.Directory, clock, "changed", data.Name, null, "reservation");
                error.WriteLine("SEM_RESTORE_RESERVATION_REJECTED reason=changed");
                return "changed";
            }
            var r = await BackupRestorer.ConfirmAsync(product, backup, data.Name, hooks, clock, ct, new RestoreOrigin(data.RequestedBy));
            switch (r.Outcome)
            {
                case RestoreOutcome.Restored: error.WriteLine($"SEM_RESTORE_APPLIED result=restored sessions=revoked deleted-accounts-reapplied={r.Erased}"); return "restored";
                case RestoreOutcome.Partial: error.WriteLine("SEM_RESTORE_APPLIED result=partial cleanup=incomplete"); return "partial";
                case RestoreOutcome.Failed: error.WriteLine($"SEM_RESTORE_FAILED stage={r.Stage} rollback={(r.RollbackComplete ? "complete" : "incomplete")}"); return "failed";
                default:
                    BackupRestorer.RecordStatus(backup.Directory, clock, "refused", data.Name, null, r.Reason ?? "rejected");
                    error.WriteLine("SEM_RESTORE_RESERVATION_REJECTED reason=" + (r.Reason ?? "rejected")); return "rejected";
            }
        }
        finally { RestoreReservation.DropConsumed(consumed); }
    }
}
