using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class MergeAdminNotificationKinds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 管理者向け通知の受け取り方法を、招待の依頼・アカウント削除の申請・アカウント復旧の申請の3種類から、
            // 「承認が必要な項目がある」（approval-required）の1種類へまとめる（通知の決定QNT24）。表の形は変えない（データだけ）。
            // 引き継ぎ：旧3種類のどれか1つでもオンの経路は、新しい1行でもオン。行のない種類は既定（Push＝オン・メール＝オフ）として数える。
            // 旧3種類の行は新しい行へ移したあとで消す（受け取り方法の行を持つ管理者だけが対象。行のない管理者は既定のまま）。
            migrationBuilder.Sql("""
                INSERT INTO "AdminNotificationPreferences" ("UserId", "Kind", "MailEnabled", "PushEnabled", "Version", "ChangedAt")
                SELECT "UserId", 'approval-required', MAX("MailEnabled"),
                       CASE WHEN COUNT(*) < 3 THEN 1 ELSE MAX("PushEnabled") END,
                       1, MAX("ChangedAt")
                FROM "AdminNotificationPreferences"
                WHERE "Kind" IN ('InvitationRequested', 'account-deletion-request', 'account-recovery-request')
                GROUP BY "UserId";
                """);
            migrationBuilder.Sql("""
                DELETE FROM "AdminNotificationPreferences"
                WHERE "Kind" IN ('InvitationRequested', 'account-deletion-request', 'account-recovery-request');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // 1行を旧3種類へ分け直す元の情報はないため、戻すときは新しい行をそのまま残す（旧3種類は既定に戻る）。
        }
    }
}
