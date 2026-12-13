using System.Security.Cryptography;
using System.Text;
namespace Sem.Hosting;

/// <summary>Web の保留画面に出す判定（<see cref="MigrationWeb.AssessAsync"/>）。未適用の ID と台帳の区分（auto／manual／unlisted）だけを持つ。
/// <c>LedgerMatched</c>＝台帳の ID 列がこのイメージの migration と順序まで一致する（読めなければ偽）。</summary>
public sealed record MigrationWebAssessment(string Decision, string? Reason, IReadOnlyList<(string Id, string Class)> Pending, bool AuthSafe, string PendingDigest, bool LedgerMatched);

/// <summary>
/// 保留時の Web 実行（docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 4章・5.1⑤）の Sem.Hosting 側。メンテナンスホスト（Sem.Web の MaintenanceAdmin）から呼ぶ。
/// 判定は読み取り専用（<see cref="MigrationApplier.AssessAsync"/>）、適用は人の判断の経路（<see cref="MigrationTrigger.Web"/>。監査の ActorId は実行した管理者）。
/// 人が越えてよい保留（<see cref="MigrationApplier.HumanCanOverride"/>）だけを越え、拒否と物理的な前提の保留（<c>backup-not-configured</c> など。QMIG10）は越えない。
/// 認証に使う表・列へ触れる未適用分（台帳の <c>authSafe=false</c>）があれば Web 実行は出さない（設計 4.2 の W2。CLI だけ）。
/// 失敗後の Web 再実行は2回まで（QMIG8）：状態ファイルの <c>attempts</c>（適用の開始ごとに数え、成功で0）が <see cref="AttemptLimit"/> を超えたら CLI だけ。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class MigrationWeb(MigrationStartup startup)
{
    /// <summary>QMIG8：試行回数の上限（既定2回）。<c>attempts</c> がこれを超えたら Web からは実行しない（409 <c>attempts</c>）。</summary>
    public const int AttemptLimit = 2;

    /// <summary>起動ログの一回限りコードのセッションで実行したときの監査の ActorId（個人は特定しない固定の識別子）。</summary>
    public const string CodeActorId = "maintenance-code";

    /// <summary>読み取り専用の判定（DB・鍵・保存先・状態ファイルへ何も書かず、lockも作らない。lease を自分が持っている間は busy になるので、手放してから呼ぶ）。</summary>
    public async Task<MigrationWebAssessment> AssessAsync(CancellationToken ct = default)
    {
        var applier = startup.Applier();
        var a = await applier.AssessAsync(ct);
        Dictionary<string, string> classes;
        var matched = false;
        try {
            var ledger = (startup.LedgerOverride ?? MigrationLedger.LoadEmbedded()).Migrations;
            classes = ledger.GroupBy(m => m.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Class, StringComparer.Ordinal);
            matched = ledger.Select(m => m.Id).SequenceEqual(MigrationApplier.KnownMigrationIds(), StringComparer.Ordinal);
        }
        catch (InvalidOperationException) { classes = new(StringComparer.Ordinal); }
        var pending = a.Pending.Select(id => (id, classes.GetValueOrDefault(id, "unlisted"))).ToArray();
        return new(a.Decision, a.Reason, pending, a.AuthSafe, Digest(a.Pending), matched);
    }

    /// <summary>画面に出した未適用一覧の hash（表示と実行の対象のずれを防ぐ。設計 4.3）。ID の順序つき連結の SHA-256（16進小文字）。</summary>
    public static string Digest(IEnumerable<string> pending) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("sem-migration-pending-v1\n" + string.Join("\n", pending))));

    /// <summary>状態ファイルの公開できる要約（読むだけ）。</summary>
    public MigrationStatusSummary? Status() => startup.Applier().ReadStatusSummary(out _);

    /// <summary>人の判断（Web）として越えてよい保留の理由か。</summary>
    public static bool Overridable(string? reason) => reason is not null && MigrationApplier.HumanCanOverride(reason);

    /// <summary>Web の経路で適用する（<paramref name="actorId"/>＝実行した管理者の ID）。<paramref name="runId"/>・<paramref name="operationId"/>は状態ファイルへ残す。</summary>
    public Task<MigrationResult> RunAsync(string actorId, string operationId, string runId, CancellationToken ct = default) =>
        startup.Applier().RunAsync(MigrationTrigger.Web, actorId, operationId, runId, ct);
}
