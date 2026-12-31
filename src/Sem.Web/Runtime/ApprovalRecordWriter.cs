using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 承認・否認の判断を、サービス管理の「監査履歴」（<c>ApprovalRecords</c>）へ1行書く。呼び出し側の判断と同じトランザクション（同じ <c>SaveChanges</c>）で保存する。
/// 申請理由・判断理由は、申請の側が判断のたびに消去するため（個人の自由記述を残さない）、消去の前に読んだ値をここで写す。写すのは判断の確認に必要な最小限（各500字まで）で、
/// 申請者が後でアカウントを削除したときは <c>AccountErasure</c> が2つの理由を消す。申請事項の要約（<c>summary</c>）は、サーバーが組み立てた短い文だけ（メール・個人情報を含めない）。
/// </summary>
internal static class ApprovalRecordWriter
{
    public const string AccountDeletion = "AccountDeletion", AccountRecovery = "AccountRecovery", InvitationRequest = "InvitationRequest", SelfRelease = "SelfRelease", PartException = "PartException";
    public const int ReasonMax = 500, SummaryMax = 200;

    public static void Add(ApplicationDbContext db, string kind, string requestId, string? eventId, string applicantId, string reviewerId, bool approve,
        long requestedAt, long decidedAt, string summary, string? applicantReason, string? decisionReason)
    {
        db.ApprovalRecords.Add(new ApprovalRecord
        {
            Id = Guid.NewGuid().ToString(), Kind = kind, RequestId = requestId, EventId = eventId, ApplicantId = applicantId, ReviewerId = reviewerId,
            Result = approve ? "Approved" : "Rejected", RequestedAt = Math.Max(1, requestedAt), DecidedAt = Math.Max(decidedAt, Math.Max(1, requestedAt)),
            Summary = AuditDetailText.Text(summary, SummaryMax) is { Length: > 0 } s ? s : "申請",
            ApplicantReason = Reason(applicantReason), DecisionReason = Reason(decisionReason),
        });
    }

    /// <summary>理由：制御文字を除き（改行は空白）、前後の空白を除いて500字まで。空は NULL（CHECK は1〜500字かNULL）。</summary>
    static string? Reason(string? text) => AuditDetailText.Text(text, ReasonMax) is { Length: > 0 } t ? t : null;
}
