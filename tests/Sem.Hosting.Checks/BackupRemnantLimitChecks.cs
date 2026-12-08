using System.Text.Json;
using Sem.Hosting;

// 日次バックアップPR4「failed-attempts-limit」（残骸が3件以上なら新しい作成を始めない。設計書7.2-5・7.4）の検査。合成の一時ディレクトリ・合成DB・合成鍵だけ。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class BackupRunnerChecks
{
    static async Task RemnantLimitAsync()
    {
        var l = await NewAsync("remnant-limit");
        var at = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        // 既定（BackupRunnerOptions の RemnantLimit 未指定）は3件
        BackupRunner Default(DateTimeOffset now) => new(l.Product, l.Backup, new BackupRunnerOptions(new FixedClock(now), l.Err, false, 1024 * 1024));
        Check(BackupRetention.DefaultRemnantLimit == 3, "残骸の上限の既定は3件");

        // 2件までは作れる。検証済み・形式外の名前・通常ファイルは残骸に数えない
        Fake(l, BackupKind.Auto, at.AddMinutes(-1), verified: false); Fake(l, BackupKind.Manual, at.AddMinutes(-2), verified: false);
        Fake(l, BackupKind.Auto, at.AddMinutes(-3)); Directory.CreateDirectory(Path.Combine(l.Bk, "pre-restore-20261220"), Dir700); File.WriteAllText(Path.Combine(l.Bk, "notes.txt"), "x");
        var ok = await Default(at).RunAsync(BackupKind.Auto);
        Check(ok.Succeeded && ok.Stage == "ok" && Unverified(l).Length == 2, "残骸が2件（検証済み・形式外は数えない）なら作れる");
        Check(RetStatus(l).GetProperty("remnants").GetInt32() == 2, "状態の残骸は2件");

        // 3件（種類を問わない）：自動・手動とも作らず、固定語1行・状態に記録・何も消さない
        var third = Fake(l, BackupKind.Manual, at.AddMinutes(-4), verified: false);
        var before = Snapshots(l);
        foreach (var kind in new[] { BackupKind.Auto, BackupKind.Manual }) {
            l.Err.GetStringBuilder().Clear();
            var r = await Default(at.AddMinutes(1)).RunAsync(kind);
            var word = kind == BackupKind.Auto ? "auto" : "manual";
            Check(!r.Succeeded && r.Stage == "failed-attempts-limit" && r.Name is null, "残骸3件：作成しない（" + word + "）");
            Check(l.Err.ToString() == "SEM_BACKUP_FAILED kind=" + word + " stage=failed-attempts-limit" + Environment.NewLine && NoLeak(l, l.Err.ToString()), "標準エラーは固定語1行だけ（" + word + "）");
            Check(Snapshots(l).SequenceEqual(before), "何も作らず何も消さない（" + word + "）");
            var st = RetStatus(l);
            var entry = st.GetProperty(kind == BackupKind.Auto ? "lastAuto" : "lastManual");
            Check(entry.GetProperty("result").GetString() == "failed-attempts-limit" && st.GetProperty("remnants").GetInt32() == 3 && st.GetProperty("consecutiveFailures").GetInt32() >= 1, "状態に failed-attempts-limit・残骸3件・連続失敗（" + word + "）");
            Check(NoLeak(l, File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName))), "状態にパス・秘密がない（" + word + "）");
        }

        // 人が残骸を1件消せば再び作れ、成功で連続失敗が0に戻る
        Directory.Delete(Path.Combine(l.Bk, third), true);
        var again = await Default(at.AddMinutes(2)).RunAsync(BackupKind.Manual);
        Check(again.Succeeded && RetStatus(l).GetProperty("consecutiveFailures").GetInt32() == 0, "残骸を減らせば再開できる");
    }
}
