using Microsoft.Data.Sqlite;
using System.Text.RegularExpressions;
namespace Sem.Hosting;

/// <summary>
/// スナップショットに入れる表。<see cref="Template"/> は行を選ぶ条件で、パラメーター <c>$e</c> がイベントID、<c>{s}</c> が表のあるスキーマ名。
/// <see cref="Where"/> は元DB（別名 <c>src</c>）向け、<see cref="WhereFor"/> は任意のスキーマ向け（ロールバックの実行では稼働中DBの <c>main</c>・退避の <c>pre</c> に使う）。
/// </summary>
public sealed record EventSnapshotTable(string Name, string Template)
{
    public string Where => WhereFor("src");
    public string WhereFor(string schema) => Template.Replace("{s}", schema, StringComparison.Ordinal);
}

/// <summary>
/// イベント単位のスナップショットの対象／対象外の分類（設計 EVENT-BACKUP-ROLLBACK-DESIGN 3章・T57）。表の分類はここ1か所だけに置く。
/// 全モデルの表は必ず「対象」か「対象外（理由つき）」のどちらかに分類されなければならず、検査（<see cref="Unclassified"/>）が未分類の表を見つけたら落ちる。
/// 受付（チェックイン・QR）と当日進行の記録は対象外（Q24回答）。パスワード・トークンのハッシュ・鍵・QRトークン等の秘密値を持つ表は対象にしない。
/// 並びは親→子。
/// </summary>
public static class EventSnapshotCatalog
{
    static EventSnapshotTable T(string name, string where = "\"EventId\" = $e") => new(name, where);

    /// <summary>
    /// 保管（古い版で取ったもの）にこの表が無くても戻せる表。取ったあとに増えた、参加登録に関わらない設定の表だけ。
    /// 戻すときはこの表に触れず、今の行をそのまま残す（無かった時点の状態へ消すことはしない）。参加登録・取り消し・キャンセル待ちの表が無い保管は戻さない。
    /// </summary>
    public static readonly IReadOnlySet<string> MayBeAbsent = new HashSet<string>(StringComparer.Ordinal) { "EventCheckinItems" };

    /// <summary>画面に出す名前（保管に無く、今のまま残る項目の表示用）。</summary>
    public static readonly IReadOnlyDictionary<string, string> MayBeAbsentLabels = new Dictionary<string, string>(StringComparer.Ordinal) { ["EventCheckinItems"] = "チェックイン項目" };

    /// <summary>保管（<paramref name="snapSchema"/>）に無く、戻すときに今のまま残る表の表示名（無ければ空）。</summary>
    public static string[] KeptTables(SqliteConnection c, SqliteTransaction tx, string snapSchema)
    {
        var kept = new List<string>();
        foreach (var name in MayBeAbsent.Order(StringComparer.Ordinal)) {
            using var q = c.CreateCommand(); q.Transaction = tx;
            q.CommandText = "SELECT COUNT(*) FROM pragma_table_info($t, $s)"; q.Parameters.AddWithValue("$t", name); q.Parameters.AddWithValue("$s", snapSchema);
            if (Convert.ToInt64(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0) kept.Add(MayBeAbsentLabels.GetValueOrDefault(name, name));
        }
        return [.. kept];
    }

    /// <summary>
    /// 戻せるかの判定（migrationの一覧ではなく、対象の表の形）。無関係なmigrationが増えるたびに、すべての保管が戻せなくなるのを避ける。
    /// 対象の表ごとに、保管（<paramref name="snapSchema"/>）の列がすべて稼働中（<paramref name="liveSchema"/>）にあり、主キーが同じで、
    /// 稼働中にだけある列は省略できる（NULL可・既定値あり）なら true。同じ列名のまま値の意味が変わる変更は列名では分からない（制約違反なら全体を取り消す）。
    /// </summary>
    public static bool ShapeCompatible(SqliteConnection c, SqliteTransaction tx, string liveSchema, string snapSchema)
    {
        List<(string Name, bool Optional, int Pk)> Cols(string schema, string table)
        {
            var list = new List<(string, bool, int)>();
            using var q = c.CreateCommand(); q.Transaction = tx;
            q.CommandText = "SELECT name, \"notnull\", dflt_value, pk FROM pragma_table_info($t, $s) ORDER BY cid";
            q.Parameters.AddWithValue("$t", table); q.Parameters.AddWithValue("$s", schema);
            using var r = q.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetInt64(1) == 0 || !r.IsDBNull(2), (int)r.GetInt64(3)));
            return list;
        }
        foreach (var table in Included) {
            var live = Cols(liveSchema, table.Name); var snap = Cols(snapSchema, table.Name);
            if (live.Count == 0) return false;
            if (snap.Count == 0) { if (MayBeAbsent.Contains(table.Name)) continue; return false; } // 取ったあとに増えた表。参加登録に関わる表が無い保管は戻さない
            var liveNames = live.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            var snapNames = snap.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            if (!snapNames.IsSubsetOf(liveNames)) return false;
            if (live.Any(x => !snapNames.Contains(x.Name) && !x.Optional)) return false;
            if (!live.Where(x => x.Pk > 0).OrderBy(x => x.Pk).Select(x => x.Name).SequenceEqual(snap.Where(x => x.Pk > 0).OrderBy(x => x.Pk).Select(x => x.Name), StringComparer.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>対象の表（設計3.1）。</summary>
    public static readonly IReadOnlyList<EventSnapshotTable> Included =
    [
        T("SessionEvents", "\"Id\" = $e"), T("Phases"), T("EventPartDefinitions"), T("Songs"), T("TimeParts"), T("SongParts"),
        T("EventShorteningPolicies"), T("EventQuestions"),
        T("EventQuestionAnswers", "\"QuestionId\" IN (SELECT \"Id\" FROM {s}.\"EventQuestions\" WHERE \"EventId\" = $e)"),
        T("EventCheckinItems"),
        T("EventSpectators"), T("EventSpectatorWaits"), T("EventParticipantStates"), T("EventComments"), T("EventPushRules"), T("EventHeaderImages"), T("EventThemePreferences"),
    ];

    const string Auth = "利用者・認証・本人の設定・プロフィールは戻さない（設計1.3）。秘密値を含みうる";
    const string Ops = "操作記録（冪等照合と履歴）。戻すと冪等キーが再利用され二重処理を招く";
    const string Sent = "送信済み・送信待ちの通知（既に送った事実）";
    const string Site = "サイト全体の設定・状態・共通の一覧（イベントに属さない）";
    const string Reception = "受付・QR・当日進行は当日の事実として残す（Q24）。QRトークンは秘密値";

    /// <summary>対象外の表と理由（設計3.2）。</summary>
    public static readonly IReadOnlyDictionary<string, string> Excluded = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["__EFMigrationsHistory"] = "migration履歴（スナップショット側は SnapshotMeta.Migrations に記録する）",
        ["AspNetUsers"] = Auth, ["AspNetRoles"] = Auth, ["AspNetUserRoles"] = Auth, ["AspNetUserClaims"] = Auth, ["AspNetUserLogins"] = Auth,
        ["AspNetUserTokens"] = Auth, ["AspNetRoleClaims"] = Auth, ["AspNetUserPasskeys"] = Auth,
        ["EventAdmins"] = "権限。戻すと解除済みの担当管理者が復活しうる",
        ["Audits"] = "監査は追記のみ", ["ApprovalRecords"] = "承認・否認の判断の履歴は追記のみ。戻すと判断の事実が消える",
        ["RegistrationOperations"] = Ops, ["CommentOperations"] = Ops, ["ProgressOperations"] = Ops, ["ShorteningOperations"] = Ops,
        ["EventQrOperations"] = Ops, ["ReceptionOperations"] = Ops, ["EventImportOperations"] = Ops,
        ["SelfReleaseRequests"] = "本人による取り消しの申請の記録。戻すと申請と実際の登録が食い違う", ["PartExceptionRequests"] = "兼務の例外の申請の記録。戻すと申請と実際の登録が食い違う", ["EventRollbackOperations"] = "ロールバックの操作記録。戻すと冪等キーと履歴が壊れる", ["EventRollbackAffectedUsers"] = "ロールバックの操作記録（影響を受けた人の一覧）。戻すと冪等キーと履歴が壊れる", // T57 PR③b
        ["EventReceptionStates"] = Reception, ["EventReceptions"] = Reception, ["EventParticipantQrs"] = Reception, ["EventQrReads"] = Reception,
        ["EventCheckinConfirmations"] = Reception, ["CheckinItemPresets"] = Site, // 受付時の本人の確認は当日の事実として残す。既定の項目はサービス設定のバックアップ側で戻す
        ["NoticeQuestionSets"] = "通知作成者の設問セット（イベントに属さない、利用者の作成物）。戻さない", ["NoticeQuestions"] = "通知作成者の設問セットの設問。戻さない", ["NoticeOperationQuestions"] = Sent, ["NoticeAnswers"] = "受け手の通知への回答（既に送った通知への本人の入力）。戻さない",
        ["EventChangeNotices"] = "日時・会場の変更通知の送信待ち（時刻を基準にする派生状態）。戻すと通知の基準がずれる",
        ["EventPhaseNotices"] = "フェーズの変更通知の基準（通知ワーカーが最後に見た状態。派生状態）。戻すと通知の基準がずれる",
        ["RegistrationMailItems"] = "観覧・取り消し申請の受付メールの送信待ち（送信の履歴で、時刻を基準にする派生状態）。戻すと送信済みのメールが再送されるおそれがある",
        ["EventSlotLocks"] = "パート参加の仮申し込みのロック（5分で切れる一時の行）。戻すと期限切れのロックが復活する",
        ["EventProgressStates"] = Reception, ["ProgressMarks"] = Reception, ["ProgressEstimates"] = Reception,
        ["PartStartPreferences"] = "本人の個人設定", ["AdminNotificationPreferences"] = "本人の個人設定", // 管理者向け通知の受け取り方法（管理者本人の設定。PartStartPreferences と同じく戻さない）
        ["AccountDeletionRequests"] = Auth, ["DeletedAccounts"] = Auth, ["AccountRecoveryRequests"] = Auth, // アカウント削除の申請と削除済みの印（復旧キーのハッシュ）。イベントの参加登録ではなく、戻さない
        ["UserLastLogins"] = Auth, // 最終ログイン（認証成功の記録）。イベントの参加登録ではなく、戻さない
        ["UserServiceNoticeOptOuts"] = "本人の個人設定", ["UserNotificationKindSettings"] = "本人の個人設定", ["AccountDevices"] = Auth, // 本人宛てサービス通知のオフ設定・アクセスした端末の最小の記録。イベントの参加登録ではなく、戻さない
        ["UserEventNotificationDefaults"] = "本人の個人設定", ["EventNotificationSettings"] = "本人の個人設定", // 通知の既定・イベントごとの通知設定（T64-1）。戻さない（PartStartPreferences と同じ）
        ["NotificationScheduleStates"] = "周期ごとに現在の登録から再計算される派生状態", ["NotificationReservations"] = "周期ごとに再計算される派生状態",
        ["EventPushDeliveries"] = Sent, ["EventMailDeliveries"] = Sent, ["AdminNotificationDeliveries"] = Sent, ["NoticeDeliveries"] = Sent, ["AccountDeletionMails"] = Sent, ["EventRollbackMails"] = Sent, ["BusinessNotifications"] = Sent, ["Messages"] = Sent, ["Deliveries"] = Sent,
        ["BackupSchedules"] = Site, ["MailTemplates"] = Site, ["MailTemplateSettings"] = Site, ["MailSettingsRevisions"] = Site, ["MailSettingsState"] = Site, ["ServiceSettings"] = Site, ["SiteStates"] = Site, ["SiteThemePreferences"] = Site, ["ThemeCatalogEntries"] = Site, ["PartPresetStates"] = Site, ["PartPresets"] = Site, ["EventPresetSections"] = Site, ["__EFMigrationsLock"] = Site,
        ["DailyDigestMails"] = Sent, ["DailyDigestRuns"] = Sent, ["EmailChangeMails"] = Sent, ["EmailTickets"] = Sent, ["PasskeyRecoveryMails"] = Sent, ["ManualNotificationOperations"] = Sent, ["ManualNotificationMailAdmissions"] = Sent, ["ManualNotificationMailDeliveries"] = Sent, ["ManualNotificationPushActivationOperations"] = Sent, ["ManualNotificationPushActivations"] = Sent, ["ManualNotificationPushAdmissions"] = Sent, ["ManualNotificationPushDeliveries"] = Sent, ["ManualNotificationPushPreparations"] = Sent, ["ManualNotificationRecipients"] = Sent, ["PushDevices"] = Sent,
        ["EmailChangeOperations"] = Auth, ["EmailChangeRateStates"] = Auth, ["InvitationRequests"] = Auth, ["Invitations"] = Auth, ["PasskeyAdditions"] = Auth, ["PasskeyDeletionProofs"] = Auth, ["PasskeyRecoveryAdminChallenges"] = Auth, ["PasskeyRecoveryAudits"] = Auth, ["PasskeyRecoveryOperations"] = Auth, ["PasskeyRecoveryRateStates"] = Auth, ["RevokedAuthSessions"] = Auth, ["UserNotificationPreferences"] = Auth, ["ProfileAnswers"] = Auth, ["ProfileImages"] = Auth, ["ProfileQrCredentials"] = Auth, ["ProfileQuestions"] = Auth, ["UserProfiles"] = Auth, ["UserThemePreferences"] = Auth,
        ["Events"] = "旧モデルの表（製品から使われない）", ["Participations"] = "旧モデルの表（製品から使われない）",
    };

    /// <summary>
    /// 分類されていない表の名前（昇順）。<paramref name="tables"/> は元DBの表名（<c>sqlite_master</c>）か EF モデルの表名。
    /// <c>sqlite_*</c> は内部表として除く。空でなければ、新しい表を足したPRが分類を忘れている。
    /// </summary>
    public static string[] Unclassified(IEnumerable<string> tables)
    {
        var included = Included.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return tables.Where(t => !t.StartsWith("sqlite_", StringComparison.Ordinal) && !included.Contains(t) && !Excluded.ContainsKey(t)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>対象の表に置いてはならない秘密値らしい列名（ハッシュ・トークン・パスワード・鍵・保護済み値）。</summary>
    public static readonly Regex ForbiddenColumn = new("hash|token|password|secret|stamp|protected|credential|passkey|key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
