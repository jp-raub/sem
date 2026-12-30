// 保全済み旧mainからモデル宣言のみを抽出。サービス・画面・起動処理は含めない。
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Runtime;
namespace Sem.Web.Core;

// Immutable accepted request and recipient snapshot. No worker consumes this outbox yet.
public sealed class ManualNotificationOperation
{
    public string Id { get; set; } = "";
    public string EventId { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string PreviewFingerprint { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public int RecipientCount { get; set; }
    public long AcceptedAt { get; set; }
    // Off / On / Forced. Fixed at acceptance like the rest of the operation. Existing rows are On.
    public string PushMode { get; set; } = "On";
    // Required evidence text when PushMode is Forced (1-200 chars after trim); null otherwise. Audits keep kind+id only, so the text lives only here.
    public string? ForceReason { get; set; }
    // 要確認通知の確認方法：None（なし）／View（受信箱で表示して既読になったとき）／Button（「確認した」ボタン）。送信時に固定する。既存の行は None。
    public string ConfirmMode { get; set; } = "None";
}

public sealed class ManualNotificationRecipient
{
    // Same deterministic ID as its inbox message. Snapshot plus dormant recipient-level Push outbox.
    public string Id { get; set; } = "";
    public string OperationId { get; set; } = "";
    public string EventId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string PushState { get; set; } = "Pending";
    // 要確認通知で、受け手の確認が済んだ時刻（Unix秒）。確認方法が None の通知、または未確認の間は null。
    public long? ConfirmedAt { get; set; }
}

// 任意通知のメール送付の受付記録（T58 PR-1・docs/runtime/MANUAL-NOTIFICATION-MAIL-DESIGN.ja.md 3.1）。操作ごと1行。保持日数では消さない。
// Mode は On／Forced（Forced は T59 のために先に許可）。ExpiresAt は受付から24時間。このPRではどのコードも読み書きしない。
public sealed class ManualNotificationMailAdmission
{
    public string OperationId { get; set; } = "";
    public string Mode { get; set; } = "On";
    public long AcceptedAt { get; set; }
    public long ExpiresAt { get; set; }
}

// 任意通知のメール送付の宛先ごとの配信行（同 3.1）。RecipientId は宛先行（受信箱のメッセージIdと同じ値）で、主キーなので同じ宛先へ二重に行を作れない。
// 宛先メール・件名・本文・理由・操作者・保護済みペイロードは持たない（送信時に操作行と本人の確認済みアドレスから組み立てる）。Error は固定語だけ。
public sealed class ManualNotificationMailDelivery
{
    public string RecipientId { get; set; } = "";
    public long Due { get; set; }
    public long Expires { get; set; }
    // Pending／Sending／Sent／Cancelled／Failed。
    public string Status { get; set; } = "Pending";
    public int Attempts { get; set; }
    public string? Claim { get; set; }
    public long? LeaseUntil { get; set; }
    public long? SentAt { get; set; }
    public string? Error { get; set; }
}
