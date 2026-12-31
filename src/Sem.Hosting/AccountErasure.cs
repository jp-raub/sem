using Microsoft.Data.Sqlite;
namespace Sem.Hosting;

/// <summary>
/// アカウント削除で「本人の行を消す表と列」と、消去のSQL（<c>AspNetUsers</c> は表示名以外を消去して残す）。
/// 承認時の消去（<c>AccountDeletionService</c>）と、サービス全体の復旧で戻った個人情報の再消去（<see cref="BackupRestorer"/>）が同じ定義を使う。
/// 表名・列名は固定の定数だけで、利用者の入力は含まない。値はパラメーター。
/// </summary>
public static class AccountErasure
{
    /// <summary>本人の行を消す表と列（順序は外部キーの依存順。先に子を消す）。個人情報・秘密値・本人の設定・本文を含む表。</summary>
    public static readonly (string Table, string Column)[] Erased =
    [
        ("EmailChangeMails", "UserId"), ("EmailChangeRateStates", "UserId"), ("EmailChangeOperations", "UserId"),
        ("PasskeyRecoveryMails", "UserId"), ("PasskeyRecoveryRateStates", "UserId"), ("PasskeyRecoveryAdminChallenges", "TargetUserId"),
        ("PasskeyDeletionProofs", "UserId"), ("PasskeyAdditions", "UserId"), ("RevokedAuthSessions", "UserId"),
        ("UserProfiles", "UserId"), ("ProfileAnswers", "UserId"), ("ProfileQrCredentials", "UserId"), ("ProfileImages", "UserId"),
        ("PushDevices", "UserId"), ("UserNotificationPreferences", "UserId"), ("UserEventNotificationDefaults", "UserId"), ("EventNotificationSettings", "UserId"),
        ("UserThemePreferences", "UserId"), ("PartStartPreferences", "UserId"), ("UserLastLogins", "UserId"), ("UserServiceNoticeOptOuts", "UserId"), ("UserNotificationKindSettings", "UserId"), ("AccountDevices", "UserId"),
        ("EventQuestionAnswers", "UserId"), ("NoticeAnswers", "UserId"), ("EventComments", "UserId"), ("EventParticipantQrs", "UserId"), ("EventAdmins", "UserId"),
        ("Messages", "UserId"), ("Deliveries", "UserId"), ("EmailTickets", "UserId"), ("InvitationRequests", "UserId"),
        ("BusinessNotifications", "UserId"), ("RegistrationMailItems", "UserId"), ("EventPushDeliveries", "UserId"), ("EventMailDeliveries", "UserId"), ("DailyDigestMails", "UserId"),
        ("AdminNotificationDeliveries", "UserId"), ("NoticeDeliveries", "UserId"), ("SelfReleaseRequests", "UserId"), ("PartExceptionRequests", "UserId"), ("AdminNotificationPreferences", "UserId"),
        ("EventSpectatorWaits", "UserId"), ("EventSpectatorWaits", "RegisteredBy"), ("EventCheckinConfirmations", "UserId"), ("EventSlotLocks", "UserId"),
    ];

    /// <summary>認証の保存（パスキー・外部ログイン・ロール・クレーム・トークン）。行の削除で本人のログイン手段をすべて失わせる。</summary>
    public static readonly string[] AuthenticationTables = ["AspNetUserPasskeys", "AspNetUserLogins", "AspNetUserClaims", "AspNetUserTokens", "AspNetUserRoles"];

    /// <summary>消去のSQL1本。パラメーターは名前（<c>@id</c> など）と値。</summary>
    public sealed record Statement(string Sql, IReadOnlyList<(string Name, object Value)> Parameters);

    /// <summary>1人分の消去を、実行順のSQLで返す。<c>AspNetUsers</c> の行は履歴の参照先として残し、表示名以外を消去する（ログイン名は一意制約のため利用者IDから作る）。</summary>
    public static IEnumerable<Statement> Statements(string userId)
    {
        foreach (var (table, column) in Erased)
            yield return new("DELETE FROM \"" + table + "\" WHERE \"" + column + "\" = @id", [("@id", userId)]);
        // 承認・否認の履歴（ApprovalRecords）は残すが、申請者本人の自由記述（申請理由・判断理由）は消す。
        yield return new("UPDATE \"ApprovalRecords\" SET \"ApplicantReason\"=NULL,\"DecisionReason\"=NULL WHERE \"ApplicantId\" = @id", [("@id", userId)]);
        foreach (var table in AuthenticationTables)
            yield return new("DELETE FROM \"" + table + "\" WHERE \"UserId\" = @id", [("@id", userId)]);
        var placeholder = "deleted:" + userId;
        yield return new(
            "UPDATE \"AspNetUsers\" SET \"Email\"=NULL,\"NormalizedEmail\"=NULL,\"EmailConfirmed\"=0,\"UserName\"=@u,\"NormalizedUserName\"=@n,\"PasswordHash\"=NULL," +
            "\"SecurityStamp\"=@stamp,\"ConcurrencyStamp\"=@stamp,\"PhoneNumber\"=NULL,\"PhoneNumberConfirmed\"=0,\"TwoFactorEnabled\"=0,\"LockoutEnd\"=NULL,\"LockoutEnabled\"=0,\"AccessFailedCount\"=0," +
            "\"Enabled\"=0,\"IsAdmin\"=0,\"Bootstrap\"=0,\"InvitationId\"=NULL WHERE \"Id\"=@id",
            [("@u", placeholder), ("@n", placeholder.ToUpperInvariant()), ("@stamp", Guid.NewGuid().ToString("N")), ("@id", userId)]);
    }

    /// <summary>開いている接続・トランザクションの上で1人分を消去する（復旧の作業コピー用）。</summary>
    public static void Apply(SqliteConnection connection, SqliteTransaction transaction, string userId)
    {
        foreach (var statement in Statements(userId))
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = statement.Sql;
            foreach (var (name, value) in statement.Parameters) command.Parameters.AddWithValue(name, value);
            command.ExecuteNonQuery();
        }
    }
}
