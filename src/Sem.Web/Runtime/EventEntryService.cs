using System.Globalization;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventEntryStatus { Ok, Unauthorized, NotFound, Conflict, Unprocessable, Failed, Invalid }

/// <summary>設問への回答1件。<c>Value</c> はtrim済み。空文字は「未回答（クリア）」。</summary>
public sealed record EventEntryAnswer(string QuestionId, string Value);

/// <summary>
/// 検証済みの演奏登録入力。<c>SlotIds</c> は要求の並びのまま（重複なし）。<c>Answers</c>・<c>Comment</c> は任意項目（WP15 PR②）で、
/// 無い（null）ときは従来どおり。<c>Answers</c> は設問IDの順序（Ordinal）で整列済み。<c>Comment</c> はtrim済み。
/// </summary>
public sealed record EventEntryInput(string OperationId, string PhaseId, string[] SlotIds, EventEntryAnswer[]? Answers = null, string? Comment = null, bool RequireLock = false);

/// <summary>検証済みの管理者による代理登録入力（代理登録の設計書 PR③）。<c>Reason</c> はtrim済み（1〜500コードポイント）。<c>SlotIds</c> は要求の並びのまま（重複なし）。<c>PartException</c> が真なら、同じ曲の兼務の制限だけを外す（QRQ19。曲数・人数・先着・フェーズは外さない）。</summary>
public sealed record ProxyRegistrationInput(string OperationId, string SubjectId, string PhaseId, string Reason, string[] SlotIds, bool PartException = false);

/// <summary>代理の回答更新の1件（代理登録の設計書 PR④）。<c>Value</c> はtrim済み（空文字＝消去）。<c>ExpectedAt</c> は画面が見ていた <c>EventQuestionAnswers.UpdatedAt</c>（行が無ければ空文字）。</summary>
public sealed record ProxyAnswer(string QuestionId, string Value, string ExpectedAt);

/// <summary>検証済みの管理者による代理の回答更新入力（代理登録の設計書 PR④）。<c>Reason</c> はtrim済み（1〜500コードポイント）。<c>Answers</c> は1〜50件・設問IDの順序（Ordinal）で整列済み（送るのは変更する設問だけ。省略＝保持）。</summary>
public sealed record ProxyAnswersInput(string OperationId, string SubjectId, string PhaseId, string Reason, ProxyAnswer[] Answers);

/// <summary>検証済みの観覧申込み入力（WP16 PR①）。<c>Answers</c> は必須（空配列可・設問IDの順序で整列済み）、<c>Comment</c> はtrim済みで任意。</summary>
public sealed record EventSpectateInput(string OperationId, string PhaseId, EventEntryAnswer[] Answers, string? Comment = null);

/// <summary>検証済みの回答だけの更新入力（WP17 PR①）。<c>Answers</c> は必須（空配列可・設問IDの順序で整列済み）、<c>Comment</c> はtrim済みで任意。</summary>
public sealed record EventAnswersInput(string OperationId, string PhaseId, EventEntryAnswer[] Answers, string? Comment = null);

/// <summary>検証済みのコメントのみの投稿入力（WP17 PR③）。<c>Comment</c> はtrim済み（3〜2000コードポイント）。</summary>
public sealed record EventCommentInput(string OperationId, string Comment);

/// <summary>検証済みの管理者によるコメント削除入力（WP17 PR⑤）。<c>CommentId</c> は小文字のGUID（D形式）。</summary>
public sealed record EventCommentDeleteInput(string OperationId, string CommentId);
/// <summary>本人による登録の取り消し（演奏枠・観覧のみ）。<c>SlotIds</c> は0〜100件（重複なし）、<c>Spectator</c> が真なら観覧申込みも取り消す。どちらも無い要求は拒否する。</summary>
public sealed record EventSelfReleaseInput(string OperationId, string PhaseId, string[] SlotIds, bool Spectator, string Reason);

public sealed record EventEntrySlotResult(string SlotId, string Status);

/// <summary>
/// 登録の結果。<c>Code</c> は409の固定語（operationId／phaseChanged／phaseClosed／pickLimit／compatibility／capacity）。
/// 付随値は該当するコードのときだけ入る（現在のフェーズID・曲数・兼務違反の曲ID・代理の回答更新で照合が合わなかった設問ID）。
/// <c>AnswersChanged</c> は代理の回答更新で実際に値が変わった設問の数（代理登録の設計書 PR④）。
/// </summary>
public sealed record EventEntryResult(EventEntryStatus Status, EventEntrySlotResult[]? Results = null, int OwnPhaseSongs = 0, int MaxPicks = 0, bool SpectatorConverted = false,
    string? Code = null, string? CurrentPhaseId = null, int? CurrentSongs = null, int? RequestedSongs = null, string[]? SongIds = null,
    int AnswersSaved = 0, bool CommentPosted = false, bool CommentDeleted = false, int AnswersChanged = 0, string[]? QuestionIds = null,
    EventReleaseItem[]? ReleaseItems = null, string[]? SlotIds = null, SelfReleaseRequestView[]? SelfRequests = null, bool Waitlisted = false, string? LockExpiresAt = null, string? ServerNow = null, PartExceptionView[]? PartExceptions = null);

public sealed class EventEntryInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>演奏登録の入力検査（WP15 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。</summary>
public static class EventEntryRules
{
    public const int SlotMax = 100, IdMax = 128, AnswerMax = 50, AnswerValueMax = 2000, CommentMin = 3, CommentMax = 2000, ReasonMax = 500;
    static readonly string[] ProxyRequired = ["operationId", "subjectId", "phaseId", "reason", "slotIds"];
    static readonly string[] ProxyAnswersRequired = ["operationId", "subjectId", "phaseId", "reason", "answers"], ProxyAnswerFields = ["value", "expectedAt"];
    const int ExpectedAtMax = 64;
    static readonly string[] SelfReleaseRequired = ["operationId", "phaseId", "slotIds", "spectator", "reason"];
    static readonly string[] Required = ["operationId", "phaseId", "slotIds"], Optional = ["answers", "comment", "requireLock"], SpectateRequired = ["operationId", "phaseId", "answers"], CommentRequired = ["operationId", "comment"], DeleteRequired = ["operationId", "commentId"];

    // 孤立サロゲートはSQLiteのUTF-8保存で壊れるため拒否する。制御文字（改行・タブ含む）も拒否する。
    static bool Clean(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsControl(c)) return false;
            if (char.IsHighSurrogate(c)) { if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false; i++; }
            else if (char.IsLowSurrogate(c)) return false;
        }
        return true;
    }

    // 自由記述（回答・コメント）用：改行・タブは許し、それ以外の制御文字と孤立サロゲートを拒否する。
    static bool CleanText(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) return false;
            if (char.IsHighSurrogate(c)) { if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false; i++; }
            else if (char.IsLowSurrogate(c)) return false;
        }
        return true;
    }

    // 孤立サロゲートの文字列は GetString が例外になるため、項目別の拒否（null）へ写す。
    static string? Text(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) return null;
        try { return e.GetString(); } catch (InvalidOperationException) { return null; }
    }

    // 項目の構成（重複・欠落・余分を拒否）。通過したら項目の一覧を返す。
    static JsonProperty[] Shape(JsonElement root, string[] required, string[] optional)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventEntryInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length ||
            !required.All(f => properties.Any(p => p.Name == f)) || properties.Any(p => !required.Contains(p.Name) && !optional.Contains(p.Name))) throw new EventEntryInputException("body");
        return properties;
    }

    static string ParseOperation(JsonElement op) =>
        Text(op) is { Length: 36 } opText && Guid.TryParseExact(opText, "D", out var opGuid) && opGuid != Guid.Empty ? opGuid.ToString("D") : throw new EventEntryInputException("operationId");

    static string ParsePhase(JsonElement phase) =>
        Text(phase) is { Length: >= 1 and <= IdMax } phaseText && Clean(phaseText) ? phaseText : throw new EventEntryInputException("phaseId");

    // 回答（設問ID→値）。型違い・上限超過・不正文字は固定語 answers で拒否する。演奏登録と観覧申込みで共通。
    static EventEntryAnswer[] ParseAnswers(JsonElement a)
    {
        if (a.ValueKind != JsonValueKind.Object) throw new EventEntryInputException("answers");
        var list = new List<EventEntryAnswer>();
        foreach (var item in a.EnumerateObject())
        {
            string id;
            try { id = item.Name; } catch (InvalidOperationException) { throw new EventEntryInputException("answers"); } // 孤立サロゲートの設問ID
            if (id.Length is < 1 or > IdMax || !Clean(id) || list.Count >= AnswerMax) throw new EventEntryInputException("answers");
            if (Text(item.Value) is not { } value || !CleanText(value)) throw new EventEntryInputException("answers");
            value = value.Trim();
            if (value.Length > AnswerValueMax) throw new EventEntryInputException("answers");
            list.Add(new EventEntryAnswer(id, value));
        }
        if (list.Select(x => x.QuestionId).Distinct(StringComparer.Ordinal).Count() != list.Count) throw new EventEntryInputException("answers");
        return list.OrderBy(x => x.QuestionId, StringComparer.Ordinal).ToArray();
    }

    // コメント（trim後3〜2000コードポイント）。演奏登録と観覧申込みで共通。
    static string ParseComment(JsonElement c)
    {
        if (Text(c) is not { } raw || !CleanText(raw)) throw new EventEntryInputException("comment");
        var comment = raw.Trim();
        var points = comment.EnumerateRunes().Count();
        if (points < CommentMin || points > CommentMax) throw new EventEntryInputException("comment");
        return comment;
    }

    public static EventEntryInput Parse(JsonElement root)
    {
        var properties = Shape(root, Required, Optional);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var opId = ParseOperation(P("operationId"));
        var phaseText = ParsePhase(P("phaseId"));
        var slots = ParseSlots(P("slotIds"));

        // 任意項目（WP15 PR②）。無ければ従来どおり（null）。
        var answers = properties.Any(p => p.Name == "answers") ? ParseAnswers(P("answers")) : null;
        var comment = properties.Any(p => p.Name == "comment") ? ParseComment(P("comment")) : null;
        // 仮申し込みのロックを確認して登録する（画面の申込みのモーダルが送る）。無ければ従来どおりロックなしで登録できる。
        var requireLock = false;
        if (properties.Any(p => p.Name == "requireLock"))
        {
            var lockElement = P("requireLock");
            if (lockElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new EventEntryInputException("requireLock");
            requireLock = lockElement.ValueKind == JsonValueKind.True;
        }
        return new EventEntryInput(opId, phaseText, slots, answers, comment, requireLock);
    }

    /// <summary>仮申し込み（ロック）の入力。<c>phaseId</c> と <c>slotIds</c> だけ。操作番号は持たない（何度押しても、本人の前のロックを置き換えるだけ）。</summary>
    public static (string PhaseId, string[] SlotIds) ParseLock(JsonElement root)
    {
        var properties = Shape(root, ["phaseId", "slotIds"], []);
        return (ParsePhase(properties.Single(p => p.Name == "phaseId").Value), ParseSlots(properties.Single(p => p.Name == "slotIds").Value));
    }

    // 枠IDの配列（1〜100件・重複なし）。演奏登録と代理登録で共通。
    static string[] ParseSlots(JsonElement ids)
    {
        if (ids.ValueKind != JsonValueKind.Array) throw new EventEntryInputException("slotIds");
        var length = ids.GetArrayLength();
        if (length is < 1 or > SlotMax) throw new EventEntryInputException("count");
        var slots = new List<string>();
        foreach (var e in ids.EnumerateArray())
        {
            if (Text(e) is not { Length: >= 1 and <= IdMax } s || !Clean(s)) throw new EventEntryInputException("slotIds");
            slots.Add(s);
        }
        if (slots.Distinct(StringComparer.Ordinal).Count() != slots.Count) throw new EventEntryInputException("slotIds");
        return slots.ToArray();
    }

    /// <summary>
    /// 代理登録（代理登録の設計書 PR③）。<c>operationId</c>・<c>subjectId</c>・<c>phaseId</c>・<c>reason</c>・<c>slotIds</c> の5項目が必須で、任意は <c>partException</c>（真偽。兼務の例外として登録する）だけ（余分・重複・欠落は <c>body</c>）。
    /// 通知の有無を変える項目は存在せず、足しても <c>body</c> で拒否する。<c>reason</c> はtrim後1〜500コードポイント（改行・タブは可）。
    /// </summary>
    public static ProxyRegistrationInput ParseProxy(JsonElement root)
    {
        var properties = Shape(root, ProxyRequired, ["partException"]);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var opId = ParseOperation(P("operationId"));
        var subject = ParseSubject(P("subjectId"));
        var phaseText = ParsePhase(P("phaseId"));
        var reason = ParseReason(P("reason"));
        var slots = ParseSlots(P("slotIds"));
        var exception = false;
        if (properties.Any(p => p.Name == "partException"))
        {
            var element = P("partException");
            if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new EventEntryInputException("partException");
            exception = element.ValueKind == JsonValueKind.True;
        }
        return new ProxyRegistrationInput(opId, subject, phaseText, reason, slots, exception);
    }

    // 代理の操作で共通の対象者ID・理由（trim後1〜500コードポイント。改行・タブは可）。
    static string ParseSubject(JsonElement e) =>
        Text(e) is { Length: >= 1 and <= IdMax } subjectText && Clean(subjectText) ? subjectText : throw new EventEntryInputException("subjectId");

    static string ParseReason(JsonElement e)
    {
        if (Text(e) is not { } rawReason || !CleanText(rawReason)) throw new EventEntryInputException("reason");
        var reason = rawReason.Trim();
        var points = reason.EnumerateRunes().Count();
        if (points < 1 || points > ReasonMax) throw new EventEntryInputException("reason");
        return reason;
    }

    /// <summary>
    /// 代理の回答更新（代理登録の設計書 PR④）。<c>operationId</c>・<c>subjectId</c>・<c>phaseId</c>・<c>reason</c>・<c>answers</c> の5項目だけ（全て必須。余分・重複・欠落は <c>body</c>）。
    /// 通知の有無を変える項目は存在せず、足しても <c>body</c> で拒否する。<c>answers</c> は <c>{"設問ID":{"value":"…","expectedAt":"…"}}</c> の1〜50件で、各設問は
    /// <c>value</c>（回答の規則と同じ：2000字・改行／タブ以外の制御文字不可・trim）と <c>expectedAt</c>（画面が見ていた更新時刻。行が無ければ空文字。制御文字不可・64字まで）の2項目だけ。違反は <c>answers</c>。
    /// </summary>
    public static ProxyAnswersInput ParseProxyAnswers(JsonElement root)
    {
        var properties = Shape(root, ProxyAnswersRequired, []);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var opId = ParseOperation(P("operationId"));
        var subject = ParseSubject(P("subjectId"));
        var phaseText = ParsePhase(P("phaseId"));
        var reason = ParseReason(P("reason"));
        var a = P("answers");
        if (a.ValueKind != JsonValueKind.Object) throw new EventEntryInputException("answers");
        var list = new List<ProxyAnswer>();
        foreach (var item in a.EnumerateObject())
        {
            string id;
            try { id = item.Name; } catch (InvalidOperationException) { throw new EventEntryInputException("answers"); } // 孤立サロゲートの設問ID
            if (id.Length is < 1 or > IdMax || !Clean(id) || list.Count >= AnswerMax) throw new EventEntryInputException("answers");
            if (item.Value.ValueKind != JsonValueKind.Object) throw new EventEntryInputException("answers");
            var fields = item.Value.EnumerateObject().ToArray();
            if (fields.Length != ProxyAnswerFields.Length || fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length || fields.Any(f => !ProxyAnswerFields.Contains(f.Name)))
                throw new EventEntryInputException("answers");
            if (Text(fields.Single(f => f.Name == "value").Value) is not { } value || !CleanText(value)) throw new EventEntryInputException("answers");
            value = value.Trim();
            if (value.Length > AnswerValueMax) throw new EventEntryInputException("answers");
            if (Text(fields.Single(f => f.Name == "expectedAt").Value) is not { Length: <= ExpectedAtMax } expected || !Clean(expected)) throw new EventEntryInputException("answers");
            list.Add(new ProxyAnswer(id, value, expected));
        }
        if (list.Count == 0 || list.Select(x => x.QuestionId).Distinct(StringComparer.Ordinal).Count() != list.Count) throw new EventEntryInputException("answers");
        return new ProxyAnswersInput(opId, subject, phaseText, reason, list.OrderBy(x => x.QuestionId, StringComparer.Ordinal).ToArray());
    }

    /// <summary>観覧申込み（WP16 PR①）。<c>answers</c> は必須（設問が無いときは <c>{}</c>）、<c>comment</c> は任意。</summary>
    public static EventSpectateInput ParseSpectate(JsonElement root)
    {
        var properties = Shape(root, SpectateRequired, ["comment"]);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var opId = ParseOperation(P("operationId"));
        var phaseText = ParsePhase(P("phaseId"));
        var answers = ParseAnswers(P("answers"));
        var comment = properties.Any(p => p.Name == "comment") ? ParseComment(P("comment")) : null;
        return new EventSpectateInput(opId, phaseText, answers, comment);
    }

    /// <summary>回答だけの更新（WP17 PR①）。項目の規則は観覧申込みと同じ（<c>answers</c> 必須・<c>{}</c> 可、<c>comment</c> 任意）。</summary>
    public static EventAnswersInput ParseAnswersOnly(JsonElement root)
    {
        var input = ParseSpectate(root);
        return new EventAnswersInput(input.OperationId, input.PhaseId, input.Answers, input.Comment);
    }

    /// <summary>本人による登録の取り消し。<c>operationId</c>・<c>phaseId</c>・<c>slotIds</c>（空配列可）・<c>spectator</c>（真偽）の4項目だけ（全て必須。余分・重複・欠落は <c>body</c>）。理由は受け取らない。枠も観覧も無い要求は <c>count</c>。</summary>
    public static EventSelfReleaseInput ParseSelfRelease(JsonElement root)
    {
        var properties = Shape(root, SelfReleaseRequired, []);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var opId = ParseOperation(P("operationId"));
        var phaseText = ParsePhase(P("phaseId"));
        var ids = P("slotIds");
        var slots = ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() == 0 ? [] : ParseSlots(ids);
        var spectatorElement = P("spectator");
        if (spectatorElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new EventEntryInputException("spectator");
        var spectator = spectatorElement.ValueKind == JsonValueKind.True;
        if (slots.Length == 0 && !spectator) throw new EventEntryInputException("count");
        // 観覧のみの取り消しは承認する人がいない（即時）ので、理由は求めない（空でよい。書いたときだけ3〜500字の検査をする）。演奏枠を含むときは従来どおり必須。
        var reasonElement = P("reason");
        var reasonText = slots.Length == 0 && reasonElement.ValueKind == JsonValueKind.String && reasonElement.GetString()!.Trim().Length == 0 ? "" : ParseRequestReason(reasonElement);
        return new EventSelfReleaseInput(opId, phaseText, slots, spectator, reasonText);
    }

    // 申請の理由（3〜500字・trim後。制御文字は改行・タブだけ許す）。判断するまで管理者だけが読める。
    static string ParseRequestReason(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) throw new EventEntryInputException("reason");
        var reason = e.GetString()!.Trim();
        if (reason.Length is < 3 or > 500 || reason.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) throw new EventEntryInputException("reason");
        return reason;
    }

    /// <summary>兼務の例外の申請。<c>operationId</c>・<c>phaseId</c>・<c>slotId</c>・<c>reason</c> の4項目だけ（全て必須。余分・重複・欠落は <c>body</c>）。</summary>
    public static PartExceptionInput ParsePartException(JsonElement root)
    {
        var properties = Shape(root, ["operationId", "phaseId", "slotId", "reason"], []);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var opId = ParseOperation(P("operationId"));
        var phase = ParsePhase(P("phaseId"));
        var slot = Text(P("slotId")) is { Length: >= 1 and <= IdMax } id && Clean(id) ? id : throw new EventEntryInputException("slotId");
        return new PartExceptionInput(opId, phase, slot, ParseRequestReason(P("reason")));
    }

    /// <summary>申請の判断。<c>{approve}</c> または <c>{approve, reason}</c>（判断の理由。任意・500字まで）。</summary>
    public static (bool Approve, string? Reason) ParseDecision(JsonElement root)
    {
        var properties = Shape(root, ["approve"], ["reason"]);
        var approve = properties.Single(p => p.Name == "approve").Value;
        string? reason = null;
        if (approve.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new EventEntryInputException("body");
        foreach (var p in properties.Where(p => p.Name == "reason"))
            if (p.Value.ValueKind != JsonValueKind.String || !AccountDeletionEndpoints.ReasonText(p.Value.GetString() ?? "", out reason)) throw new EventEntryInputException("body");
        return (approve.ValueKind == JsonValueKind.True, reason);
    }

    /// <summary>コメントのみの投稿（WP17 PR③）。<c>operationId</c>・<c>comment</c> の2項目だけ（どちらも必須）。コメントの規則は演奏登録と共通。</summary>
    public static EventCommentInput ParseCommentOnly(JsonElement root)
    {
        var properties = Shape(root, CommentRequired, []);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var opId = ParseOperation(P("operationId"));
        return new EventCommentInput(opId, ParseComment(P("comment")));
    }

    /// <summary>管理者によるコメント削除（WP17 PR⑤）。<c>operationId</c>・<c>commentId</c> の2項目だけ（どちらも必須。理由は受け取らない）。</summary>
    public static EventCommentDeleteInput ParseCommentDelete(JsonElement root)
    {
        var properties = Shape(root, DeleteRequired, []);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var opId = ParseOperation(P("operationId"));
        var commentId = Text(P("commentId")) is { Length: 36 } text && Guid.TryParseExact(text, "D", out var guid) && guid != Guid.Empty ? guid.ToString("D") : throw new EventEntryInputException("commentId");
        return new EventCommentDeleteInput(opId, commentId);
    }
}

/// <summary>
/// 通常セッションの本人による演奏登録（WP15 PR①。空き枠を複数選んで一括登録）。権限は毎回DBで確認し、claimを信用しない。
/// 登録は BEGIN IMMEDIATE の1トランザクション：本人の再確認 → イベント・閲覧権限 → 冪等照合 → フェーズ照合 → 枠の分類 → 兼務 → 人数上限 → 曲数上限 →
/// <c>SongParts</c> の条件付き更新（<c>AssignedUserId IS NULL</c>・行数確認）→ 観覧の解除 → 参加状態 → 操作記録 → Audits → コミット。途中失敗は全体を巻き戻す。
/// 曲数超過・兼務違反・人数上限は全件拒否（何も書かない）。他者が先に確保した枠・既に本人の枠・存在しない枠は項目別の結果として部分成功にする。
/// 変更は作らない（管理者の解除はWP16。本人による登録の取り消しは <c>EventEntryService.SelfRelease.cs</c>）。登録メール（BusinessNotifications。WP25 PR⑩）は、実際に枠を確保できた登録だけ、操作記録と同じトランザクションで1通積む（<see cref="BusinessMailOutbox"/>。再送・already・全件拒否・観覧・回答だけ・コメントは積まない）。
/// 冪等性（migrationなし）：<c>RegistrationOperations.Id = "reg:" + H(actor|eventId|operationId)</c>・<c>RequestHash = H(phaseId＋ソート済みslotIds)</c>。
/// 全件拒否・成功0件は記録しない（再送しても同じ判定を再度行うだけで、何も書かない）。
/// </summary>
public sealed partial class EventEntryService(ApplicationDbContext db, TimeProvider clock, IDataProtectionProvider protection)
{
    public const string RegisteredAction = "SongPartRegistered", ConvertedAction = "SpectatorConverted", AnswersAction = "EventAnswersUpdated", CommentAction = "CommentCreated", CommentDeletedAction = "CommentDeleted", CommentOwnDeletedAction = "CommentOwnDeleted", SpectatorAction = "SpectatorRegistered";
    /// <summary>代理登録（管理者が本人に代わって演奏パートを登録）の監査 Action。ActorId＝操作した管理者。</summary>
    public const string ProxyRegisteredAction = "SongPartRegisteredByProxy", ProxyConvertedAction = "SpectatorConvertedByProxy";
    /// <summary>代理の回答更新（管理者が本人に代わって設問への回答を更新。代理登録の設計書 PR④）の監査 Action。ActorId＝操作した管理者。</summary>
    public const string ProxyAnswersAction = "EventAnswersUpdatedByProxy";
    const string KeyPrefix = "reg:", ProxyKeyPrefix = "prg:", ProxyAnswersKeyPrefix = "pra:", SpectateKeyPrefix = "spe:", AnswersKeyPrefix = "ans:", CommentKeyPrefix = "cmt:", CommentDeleteKeyPrefix = "cmd:", CommentOwnDeleteKeyPrefix = "cmo:", Registered = "registered", Taken = "taken", Already = "already", Unavailable = "unavailable", Locked = "locked";

    sealed class Abort(EventEntryResult result) : Exception { public EventEntryResult Result { get; } = result; }

    static readonly JsonSerializerOptions ResultOptions = new(JsonSerializerDefaults.Web); // [{slotId,status}]

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    // 回答・コメントが無い要求は PR① と同じ式（互換）。有る要求は内容も束縛する（別内容の同じ操作番号は409 operationId）。
    // 区切りに制御文字（\u0001・\u0002）を使う。設問IDと回答の先頭の検査で、これらの文字は入力に含められない。
    static string RequestHash(EventEntryInput i)
    {
        var baseHash = H(i.PhaseId + "\n" + string.Join("\n", i.SlotIds.Order(StringComparer.Ordinal)));
        if (i.Answers is null && i.Comment is null) return baseHash;
        var answers = i.Answers is null ? "-" : "A" + string.Join("\u0002", i.Answers.Select(a => a.QuestionId + "\u0001" + a.Value));
        return H(baseHash + "\n" + answers + "\n" + (i.Comment is null ? "-" : "C" + i.Comment));
    }

    // 通常セッションの再確認と、対象イベントの閲覧権限。不明・Hidden非管理者は同じNotFound。
    async Task<(EventEntryStatus Status, SessionEvent? Event, EventPhase? Phase, bool Manage)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, DateTimeOffset now, CancellationToken ct, bool requireManage = false)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventEntryStatus.Unauthorized, null, null, false);
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        var phase = e is null ? null : EventListReader.Effective(e, now);
        var manage = e is not null && (user.IsAdmin || e.Admins.Any(x => x.UserId == s.UserId));
        // 管理操作（コメント削除）：全体管理者または担当管理者だけ。非担当・不明は区別しない（Hiddenでも管理者は対象にできる。保存データの判定は呼び出し側）。
        if (requireManage) return e is null || !manage ? (EventEntryStatus.NotFound, null, null, false) : (EventEntryStatus.Ok, e, phase, true);
        if (e is null || phase is null || EventListReader.Instant(e.ScheduledDate) is null || phase.Kind == "Hidden" && !manage) return (EventEntryStatus.NotFound, null, null, false);
        return (EventEntryStatus.Ok, e, phase, manage);
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventEntryStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct, bool requireManage = false)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, _, _, _) = await AuthorizeCoreAsync(s, eventId, clock.GetUtcNow(), ct, requireManage);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventEntryStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // BEGIN IMMEDIATE の1トランザクションで core を実行する（演奏登録・観覧申込み・回答だけの更新で共通）。
    // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判定と更新の間に他の書込みが割り込まない。
    async Task<EventEntryResult> InTransactionAsync(Func<Task<EventEntryResult>> core, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await core();
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventEntryStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public Task<EventEntryResult> RegisterAsync(AccountPasskeySession s, string eventId, EventEntryInput input, CancellationToken ct) =>
        InTransactionAsync(() => RegisterCoreAsync(s, s.UserId, eventId, input, ct), ct);

    /// <summary>
    /// 管理者による代理登録（代理登録の設計書 PR③）。権限は全体管理者または当該イベントの担当管理者（非担当・不明は NotFound）。対象者は有効・メール確認済み・メールありで、操作者本人は不可
    /// （不明・停止中・未確認・メールなし・本人は区別せず <c>Invalid</c>＋<c>subjectId</c>）。曲数・人数・先着・兼務は本人の登録と同じコアで判定し、管理者でも回避させない。
    /// 例外は兼務だけ：<c>PartException</c> を明示した要求は、同じ曲の兼務の制限を外して登録する（理由は必須のまま。監査の Detail に「兼務の例外」を残す。F06・QRQ19）。
    /// 本人への通知（<c>BusinessNotifications</c>。変更者の表示名つき）は操作記録と同じトランザクションで必ず積み、積めなければ全体を巻き戻して Conflict＋<c>notifyUnavailable</c>（何も保存しない）。
    /// </summary>
    public Task<EventEntryResult> ProxyRegisterAsync(AccountPasskeySession s, string eventId, ProxyRegistrationInput input, CancellationToken ct) =>
        InTransactionAsync(() => RegisterCoreAsync(s, input.SubjectId, eventId, new EventEntryInput(input.OperationId, input.PhaseId, input.SlotIds), ct, input.Reason, partException: input.PartException), ct);

    // 回答・コメントの検査（演奏登録・観覧申込みで共通。書込み前に呼ぶ）。回答：有効な設問（削除・使用停止でない）のIDだけ・YES/NO形式・必須は
    // 「今回の回答、無ければ保存済みの回答」が空でないこと。コメント：期限（日本時間の開催日の終わりまで。管理者は例外）。
    async Task CheckAnswersAndCommentAsync(EventEntryAnswer[]? answers, string? comment, SessionEvent e, bool manage, string me, DateTimeOffset now, CancellationToken ct)
    {
        if (answers is not null)
        {
            var eventId = e.Id;
            var active = await EventEntryQuestions.Active(db, eventId).Select(q => new { q.Id, q.Type, q.Required }).ToListAsync(ct);
            var activeTypes = active.ToDictionary(q => q.Id, q => q.Type, StringComparer.Ordinal);
            var sent = answers.ToDictionary(a => a.QuestionId, a => a.Value, StringComparer.Ordinal);
            if (sent.Keys.Any(k => !activeTypes.ContainsKey(k)) || answers.Any(a => activeTypes[a.QuestionId] == "YesNo" && a.Value is not ("" or "YES" or "NO")))
                throw new Abort(new(EventEntryStatus.Invalid, Code: "answers"));
            var requiredIds = active.Where(q => q.Required).Select(q => q.Id).ToArray();
            var keptRows = await db.EventQuestionAnswers.AsNoTracking().Where(a => a.UserId == me && requiredIds.Contains(a.QuestionId) && a.Value != null).Select(a => new { a.QuestionId, a.Value }).ToListAsync(ct);
            var kept = keptRows.ToDictionary(a => a.QuestionId, a => a.Value!.Trim(), StringComparer.Ordinal);
            if (requiredIds.Any(id => (sent.TryGetValue(id, out var v) ? v : kept.GetValueOrDefault(id, "")).Length == 0)) throw new Abort(new(EventEntryStatus.Invalid, Code: "answers"));
        }
        if (comment is not null && !EventDetailReader.CommentOpen(manage, EventListReader.Instant(e.ScheduledDate)!.Value, now)) throw new Abort(new(EventEntryStatus.Conflict, Code: "commentClosed"));
    }

    sealed record SlotRow(string Id, string SongId, string PartDefinitionId, string? AssignedUserId, string? PhaseId);

    // 登録コア。操作者（actor＝セッションのユーザー。権限・冪等キー・操作記録のActorId・監査のActorId）と対象者（subject＝枠・回答・参加状態・
    // 人数・曲数・兼務・メール宛先の持ち主）を別々に受ける。既存の本人用の呼出しは subjectId に s.UserId を渡す（actor＝subject。挙動不変）。
    // 対象者の有効性・メール確認・本人でないこと等の検査は呼出し側（代理用の入口）の責務で、このコアは subjectId を信頼する。
    // proxyReason が null でなければ管理者による代理登録（代理登録の設計書 PR③）：権限は管理者（全体／担当）、対象者の再確認、冪等キー・内容の束縛（prg:・対象者・理由）、
    // 操作記録の Reason、代理用の監査 Action・Detail、変更者の表示名つきの本人宛通知（積めなければ notifyUnavailable）が加わる。それ以外の規則（フェーズ・兼務・人数・曲数・先着）は本人の登録と同じ。
    async Task<EventEntryResult> RegisterCoreAsync(AccountPasskeySession s, string subjectId, string eventId, EventEntryInput input, CancellationToken ct, string? proxyReason = null, bool acquireLock = false, bool partException = false, bool checkOnly = false)
    {
        var now = clock.GetUtcNow();
        var proxy = proxyReason is not null;
        // 1・2 本人・イベント・閲覧権限の再確認（代理は全体管理者または担当管理者だけ。非担当・不明は同じNotFound）
        var (status, e, phase, manage) = await AuthorizeCoreAsync(s, eventId, now, ct, requireManage: proxy);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!) || phase is null) throw new Abort(new(EventEntryStatus.Unprocessable));
        var actor = s.UserId;
        var subject = subjectId;

        // 2b 代理の対象者の再確認：有効・メール確認済み・メールあり・操作者本人でない。不明・停止中・未確認・メールなし・本人は区別しない。
        string? subjectName = null, actorName = null;
        if (proxy)
        {
            subjectName = subject == actor ? null : await ProxyRegistrationUsers.SubjectNameAsync(db, subject, ct);
            if (subjectName is null) throw new Abort(new(EventEntryStatus.Invalid, Code: "subjectId"));
            actorName = await ProxyRegistrationUsers.ActorNameAsync(db, actor, ct);
        }

        // 3 冪等：同じ（操作者, イベント, operationId）の記録があれば、要求の内容が一致するときだけ保存済みの行別結果を返す（集計値は現在値）。
        // 代理は接頭辞 prg: で本人の reg: と分け、内容（対象者・フェーズ・理由・枠）を RequestHash へ束縛する（別の対象者・別の理由・別の枠の再利用は409）。
        var key = (proxy ? ProxyKeyPrefix : KeyPrefix) + H(actor + "|" + eventId + "|" + input.OperationId);
        var hash = proxy ? H((partException ? "proxyException\n" : "proxy\n") + subject + "\n" + proxyReason + "\n" + RequestHash(input)) : RequestHash(input);
        var previous = acquireLock || checkOnly ? null : await db.RegistrationOperations.AsNoTracking().Where(o => o.Id == key).SingleOrDefaultAsync(ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash || previous.EventId != eventId || previous.ActorId != actor || previous.SubjectId != subject || previous.Kind != "Register") throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            var stored = JsonSerializer.Deserialize<EventEntrySlotResult[]>(previous.ResultJson, ResultOptions) ?? throw new Abort(new(EventEntryStatus.Failed));
            var opPhase = await db.Phases.AsNoTracking().Where(p => p.EventId == eventId && p.Id == previous.PhaseId).Select(p => new { p.MaxPicks }).SingleOrDefaultAsync(ct);
            var upper = key + "$"; // '#'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
            var replayConverted = await db.Audits.AsNoTracking().AnyAsync(a => a.Id.CompareTo(key + "#") >= 0 && a.Id.CompareTo(upper) < 0 && a.Action == ConvertedAction, ct);
            var songs = await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && x.AssignedUserId == subject && x.PhaseId == previous.PhaseId &&
                db.Songs.Any(g => g.Id == x.SongId && g.EventId == eventId && g.DeletedAt == null) &&
                db.EventPartDefinitions.Any(d => d.Id == x.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null)).Select(x => x.SongId).Distinct().CountAsync(ct);
            return new(EventEntryStatus.Ok, stored, songs, opPhase?.MaxPicks ?? 0, replayConverted, AnswersSaved: input.Answers?.Length ?? 0, CommentPosted: input.Comment is not null);
        }

        // 4 フェーズ照合：画面が見ていた有効フェーズと現在の有効フェーズが違えば全件拒否。登録できるのはCustomで枠数が0でないときだけ。
        if (phase!.Id != input.PhaseId) throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseChanged", CurrentPhaseId: phase.Id));
        if (phase.Kind != "Custom" || phase.MaxPicks == 0) throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseClosed"));

        // 4b 回答・コメントの検査（書込み前。違反は全体を拒否する。観覧申込みと共通の処理）。
        await CheckAnswersAndCommentAsync(input.Answers, input.Comment, e!, manage, subject, now, ct);

        // 保存データの整合（EventDetailReader と同じ基準）：曲とタイムパートが一対一であること・タイムテーブルが計算できること。
        var songRows = await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
        var timeParts = await db.TimeParts.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
        if (timeParts.Count(x => x.Kind == "Song") != songRows.Length || timeParts.Where(x => x.Kind == "Song").Select(x => x.SongId).Distinct().Count() != songRows.Length) throw new Abort(new(EventEntryStatus.Unprocessable));
        try { TimetableCalculator.Calculate(e!, timeParts, songRows); } catch (ValidationException) { throw new Abort(new(EventEntryStatus.Unprocessable)); }
        var songIds = songRows.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var definitions = await db.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToDictionaryAsync(x => x.Id, x => x.Category, StringComparer.Ordinal, ct);

        // 5 枠の分類。削除されていない曲・定義の枠だけが候補。他者保有=taken・本人=already・存在しない／他イベント／削除済み=unavailable。
        var requested = (await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && input.SlotIds.Contains(x.Id))
            .Select(x => new SlotRow(x.Id, x.SongId, x.PartDefinitionId, x.AssignedUserId, x.PhaseId)).ToListAsync(ct)).ToDictionary(x => x.Id, StringComparer.Ordinal);
        var own = (await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && x.AssignedUserId == subject)
            .Select(x => new SlotRow(x.Id, x.SongId, x.PartDefinitionId, x.AssignedUserId, x.PhaseId)).ToListAsync(ct))
            .Where(x => songIds.Contains(x.SongId) && definitions.ContainsKey(x.PartDefinitionId)).ToList();
        var outcome = new Dictionary<string, string>(StringComparer.Ordinal);
        var candidates = new List<SlotRow>();
        var locks = await ActiveLocksAsync(eventId, now, ct); // 期限内の仮申し込みのロック（枠ID→持ち主）
        foreach (var id in input.SlotIds)
        {
            if (!requested.TryGetValue(id, out var slot) || !songIds.Contains(slot.SongId) || !definitions.ContainsKey(slot.PartDefinitionId)) outcome[id] = Unavailable;
            else if (slot.AssignedUserId == subject) outcome[id] = Already;
            else if (slot.AssignedUserId is not null) outcome[id] = Taken;
            else if (locks.TryGetValue(id, out var holder) && holder != subject) outcome[id] = Locked; // 他の人が手続き中の枠は登録しない
            else candidates.Add(slot);
        }
        // ロックを確認する登録：選んだ枠のどれかに本人の有効なロックが無ければ（期限切れ）、全体を拒否する。
        if (input.RequireLock && input.SlotIds.Any(id => outcome.GetValueOrDefault(id) is not (Unavailable or Already or Taken) && !(locks.TryGetValue(id, out var own1) && own1 == subject)))
            throw new Abort(new(EventEntryStatus.Conflict, Code: "lockExpired"));

        // 6 兼務：曲ごとに、本人の既存枠（全フェーズ）と登録できる候補の合計が1枠、または声（Sing）1＋楽器（Play）1だけを許す。違反があれば全件拒否。兼務の例外（partException）はこの判定だけを外し、7・8・10の判定は外さない。
        var violations = candidates.Select(x => x.SongId).Distinct(StringComparer.Ordinal).Where(song =>
        {
            var categories = own.Where(x => x.SongId == song).Concat(candidates.Where(x => x.SongId == song)).Select(x => definitions[x.PartDefinitionId]).ToArray();
            return !(categories.Length == 1 || categories.Length == 2 && categories.Count(c => c == "Sing") == 1 && categories.Count(c => c == "Play") == 1);
        }).Order(StringComparer.Ordinal).ToArray();
        if (violations.Length > 0 && !partException) throw new Abort(new(EventEntryStatus.Conflict, Code: "compatibility", SongIds: violations));

        // 7 人数上限：演奏者でも観覧者でもない本人が新たに加わる場合だけ。演奏＋観覧のユニーク人数で数える（観覧→演奏の切替では増えない）。
        var spectator = await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == subject, ct);
        if (candidates.Count > 0 && own.Count == 0 && !spectator && e!.Capacity is { } capacity)
        {
            var people = await PeopleAsync(eventId, ct);
            if (people >= capacity) throw new Abort(new(EventEntryStatus.Conflict, Code: "capacity"));
        }

        // 8 曲数上限：現在有効なフェーズの、保存済みの曲＋今回登録できる曲（兼務は1曲）のユニーク数。-1は無制限。
        var saved = own.Where(x => x.PhaseId == phase.Id).Select(x => x.SongId).ToHashSet(StringComparer.Ordinal);
        var added = candidates.Select(x => x.SongId).Where(x => !saved.Contains(x)).ToHashSet(StringComparer.Ordinal);
        if (phase.MaxPicks >= 0 && saved.Count + added.Count > phase.MaxPicks)
            throw new Abort(new(EventEntryStatus.Conflict, Code: "pickLimit", MaxPicks: phase.MaxPicks, CurrentSongs: saved.Count, RequestedSongs: added.Count));
        // 判定だけ（兼務の例外の申請）：登録できない枠と、兼務の制限を超える曲を返し、何も書かない。
        if (checkOnly) return new(EventEntryStatus.Ok, outcome.Select(x => new EventEntrySlotResult(x.Key, x.Value)).ToArray(), SongIds: violations);
        // 仮申し込み（ロックの取得）：ここまでの判定（フェーズ・兼務・人数・曲数）は押した時点の本登録と同じ。選んだ枠が1つでも押さえられなければ、何も書かず全体を拒否する。
        if (acquireLock) return await AcquireLocksAsync(eventId, subject, input.SlotIds, candidates, outcome, now, ct);
        var written = false; // 回答・コメントは登録が1件以上成功したときだけ同じトランザクションで書く（0件・全件拒否では書かない）
        EventEntryResult Done(bool converted) => new(EventEntryStatus.Ok, input.SlotIds.Select(id => new EventEntrySlotResult(id, outcome[id])).ToArray(),
            saved.Count + candidates.Where(x => outcome[x.Id] == Registered).Select(x => x.SongId).Where(x => !saved.Contains(x)).Distinct(StringComparer.Ordinal).Count(), phase.MaxPicks, converted,
            AnswersSaved: written ? input.Answers?.Length ?? 0 : 0, CommentPosted: written && input.Comment is not null);

        // 9 候補が無ければ何も書かない（操作記録・監査も無し）。
        if (candidates.Count == 0) return Done(false);

        // 10 条件付き更新（AssignedUserId IS NULL）。行数が1でなければ他者が先に確保した枠（taken）。
        foreach (var slot in candidates.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            var rows = await db.SongParts.Where(x => x.Id == slot.Id && x.EventId == eventId && x.AssignedUserId == null)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, subject).SetProperty(x => x.PhaseId, phase.Id).SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct);
            outcome[slot.Id] = rows == 1 ? Registered : Taken;
        }
        var succeeded = candidates.Where(x => outcome[x.Id] == Registered).OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        if (succeeded.Length == 0) return Done(false); // 成功0件は書込み・操作記録・監査なし
        await db.EventSlotLocks.Where(x => x.EventId == eventId && x.UserId == subject).ExecuteDeleteAsync(ct); // 登録できたので本人の仮申し込みは役目を終える

        // 11 観覧の解除（観覧→演奏の切替）
        var converted = await db.EventSpectators.Where(x => x.EventId == eventId && x.UserId == subject).ExecuteDeleteAsync(ct) > 0;
        await db.EventSpectatorWaits.Where(x => x.EventId == eventId && x.UserId == subject).ExecuteDeleteAsync(ct); // 演奏へ登録した人のキャンセル待ちは片付ける

        // 12 参加状態（行版を進める。無ければ作る）
        await BumpParticipantAsync(eventId, subject, ct);

        // 12b 回答・コメント（登録が1件以上成功したときだけ。同じトランザクション）。値は返さず、監査には事実（種類）だけを書く。
        var at = now.ToUnixTimeSeconds();
        var stamp = ProfileQrService.Format(now);
        var answersChanged = await SaveAnswerRowsAsync(input.Answers, input.Comment, eventId, subject, stamp, ct);

        // 13・14 操作記録（行別結果だけ）と監査（操作の事実だけ。内容・名前・パート名は書かない）。同じコミット。
        var results = input.SlotIds.Select(id => new EventEntrySlotResult(id, outcome[id])).ToArray();
        db.RegistrationOperations.Add(new RegistrationOperation
        {
            Id = key, EventId = eventId, ActorId = actor, SubjectId = subject, PhaseId = phase.Id, Kind = "Register", Reason = proxyReason ?? "",
            At = ProfileQrService.Format(now), RequestHash = hash, ResultJson = JsonSerializer.Serialize(results, ResultOptions)
        });
        // 登録メール（同じコミット。本人の登録は宛先が有効でなければ積まない）。代理登録は通知が強制：本人宛（変更者の表示名つき）を必ず積み、積めなければ（宛先の保存メールが使えない等）全体を巻き戻す。省略する経路はない。
        var queued = await BusinessMailOutbox.AddAsync(db, protection.CreateProtector(BusinessMailOutbox.ProtectorPurpose), e!, BusinessMailOutbox.Register, key, subject, proxy ? proxyReason! : "", now, ct, proxyBy: proxy ? actorName : null, slotIds: succeeded.Select(x => x.Id).ToArray());
        if (proxy && !queued) throw new Abort(new(EventEntryStatus.Conflict, Code: "notifyUnavailable"));
        // 受信箱の通知（操作ごとに1通）とPush。本人が自分で操作したときだけ、操作した端末（このログインセッション）へはPushを送らない（QNT33）。
        await RegistrationNotices.AddAsync(db, eventId, e!.Title, false, key, subject, succeeded.Select(x => x.Id).ToArray(), now.ToUnixTimeSeconds(), actor == subject ? s.SessionHash : null, ct);
        var n = 0;
        if (proxy)
        {
            // 代理の監査：Detail＝サーバー組立（対象者の表示名・パート名・状態の遷移・理由100字）。メール・利用者ID・自由記述は書かない。
            var partNames = await db.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId).ToDictionaryAsync(x => x.Id, x => x.Name, StringComparer.Ordinal, ct);
            var reasonText = AuditDetailText.Reason(proxyReason);
            foreach (var slot in succeeded)
            {
                var slotSummary = AuditDetailText.Summary("代理登録：対象＝" + subjectName, "パート＝" + AuditDetailText.Name(partNames.GetValueOrDefault(slot.PartDefinitionId), "（名称なし）"), violations.Contains(slot.SongId) ? "空き→登録（兼務の例外）" : "空き→登録", "理由＝" + reasonText);
                db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = ProxyRegisteredAction, EntityId = slot.SongId, At = at, Detail = slotSummary });
            }
            if (converted)
            {
                var convertedSummary = AuditDetailText.Summary("代理登録に伴い観覧を解除：対象＝" + subjectName);
                db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = ProxyConvertedAction, EntityId = eventId, At = at, Detail = convertedSummary });
            }
        }
        else
        {
            foreach (var slot in succeeded) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = RegisteredAction, EntityId = slot.SongId, At = at });
            if (converted) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = ConvertedAction, EntityId = eventId, At = at });
        }
        if (answersChanged > 0) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = AnswersAction, EntityId = eventId, At = at });
        if (input.Comment is not null) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = CommentAction, EntityId = eventId, At = at });
        var expected = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        written = true;
        return Done(converted);
    }

    // 演奏者（削除されていない曲・定義の枠を持つ人）か。観覧申込み・回答だけの更新で共通。
    async Task<bool> IsPerformerAsync(string eventId, string me, CancellationToken ct) =>
        await db.SongParts.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.AssignedUserId == me &&
            db.Songs.Any(g => g.Id == x.SongId && g.EventId == eventId && g.DeletedAt == null) &&
            db.EventPartDefinitions.Any(d => d.Id == x.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null), ct);

    // 演奏＋観覧のユニーク人数（演奏者は削除されていない曲・定義の枠を持つ人）。人数上限の判定で演奏登録・観覧申込みが共通に使う。
    async Task<int> PeopleAsync(string eventId, CancellationToken ct)
    {
        var performers = await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && x.AssignedUserId != null &&
            db.Songs.Any(g => g.Id == x.SongId && g.EventId == eventId && g.DeletedAt == null) &&
            db.EventPartDefinitions.Any(d => d.Id == x.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null)).Select(x => x.AssignedUserId!).Distinct().ToListAsync(ct);
        return performers.Union(await db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId).Select(x => x.UserId).ToListAsync(ct), StringComparer.Ordinal).Count();
    }

    // 参加状態の行版を進める。無ければ作る（演奏登録・観覧申込みで共通）。
    async Task BumpParticipantAsync(string eventId, string me, CancellationToken ct)
    {
        if (await db.EventParticipantStates.Where(x => x.EventId == eventId && x.UserId == me).ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct) == 0)
        {
            db.EventParticipantStates.Add(new EventParticipantState { EventId = eventId, UserId = me, RowVersion = 1 });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventEntryStatus.Failed));
            db.ChangeTracker.Clear();
        }
    }

    // 回答・コメントの保存（演奏登録・観覧申込みで共通。呼び出し側のトランザクション内。値は返さず、変更があった回答の件数だけ返す）。
    async Task<int> SaveAnswerRowsAsync(EventEntryAnswer[]? answers, string? comment, string eventId, string me, string stamp, CancellationToken ct)
    {
        var answersChanged = 0;
        if (answers is { Length: > 0 })
        {
            var ids = answers.Select(a => a.QuestionId).ToArray();
            var rows = await db.EventQuestionAnswers.Where(a => a.UserId == me && ids.Contains(a.QuestionId)).ToDictionaryAsync(a => a.QuestionId, StringComparer.Ordinal, ct);
            foreach (var a in answers)
            {
                string? value = a.Value.Length == 0 ? null : a.Value;
                if (rows.TryGetValue(a.QuestionId, out var row)) { if (row.Value != value) { row.Value = value; row.UpdatedAt = stamp; answersChanged++; } }
                else if (value is not null) { db.EventQuestionAnswers.Add(new EventQuestionAnswer { QuestionId = a.QuestionId, UserId = me, Value = value, UpdatedAt = stamp }); answersChanged++; }
            }
        }
        if (comment is not null) db.EventComments.Add(new EventComment { Id = Guid.NewGuid().ToString(), EventId = eventId, UserId = me, Body = comment, CreatedAt = stamp });
        return answersChanged;
    }

    // 観覧申込みのRequestHash。種別を含めて演奏登録の式と分け、回答・コメントの内容も束縛する（別内容の同じ操作番号は409 operationId）。
    static string SpectateHash(EventSpectateInput i) =>
        H("spectate\n" + i.PhaseId + "\nA" + string.Join("\u0002", i.Answers.Select(a => a.QuestionId + "\u0001" + a.Value)) + "\n" + (i.Comment is null ? "-" : "C" + i.Comment));

    /// <summary>
    /// 観覧申込み（WP16 PR①）。カスタムフェーズ中に、演奏者でも観覧者でもない本人が <c>EventSpectators</c> へ加わる。BEGIN IMMEDIATE の1トランザクション：
    /// 本人・イベント・閲覧権限 → 保存データ → 冪等 → フェーズ → 回答・コメント検査 → 演奏者409 → 申込み済み409 → 人数上限 → 観覧の追加 → 参加状態 → 回答・コメント保存 → 操作記録 → Audits。
    /// 途中失敗は全体を巻き戻す。演奏→観覧の切替は作らない（本人の取り消しは <c>EventEntryService.SelfRelease.cs</c>）。通知は書かない。
    /// </summary>
    /// <summary>
    /// 観覧申込み（WP16 PR①）。カスタムフェーズ中に、演奏者でも観覧者でもない本人が <c>EventSpectators</c> へ加わる。BEGIN IMMEDIATE の1トランザクション：
    /// 本人・イベント・閲覧権限 → 保存データ → 冪等 → フェーズ → 回答・コメント検査 → 演奏者409 → 申込み済み409 → 人数上限 → 観覧の追加 → 参加状態 → 回答・コメント保存 → 操作記録 → Audits。
    /// 途中失敗は全体を巻き戻す。演奏→観覧の切替は作らない（本人の取り消しは <c>EventEntryService.SelfRelease.cs</c>）。通知は書かない。
    /// </summary>
    const string WaitlistedResultJson = "[\"waitlisted\"]";
    public Task<EventEntryResult> SpectateAsync(AccountPasskeySession s, string eventId, EventSpectateInput input, CancellationToken ct) =>
        InTransactionAsync(() => SpectateCoreAsync(s, eventId, input, ct), ct);

    async Task<EventEntryResult> SpectateCoreAsync(AccountPasskeySession s, string eventId, EventSpectateInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // 1・2 本人・イベント・閲覧権限の再確認と保存データの判定
        var (status, e, phase, manage) = await AuthorizeCoreAsync(s, eventId, now, ct);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!)) throw new Abort(new(EventEntryStatus.Unprocessable));
        var me = s.UserId;

        // 3 冪等：同じ（本人, イベント, operationId）で内容が一致するときだけ、保存済みの成功を再送として返す。
        var key = SpectateKeyPrefix + H(me + "|" + eventId + "|" + input.OperationId);
        var hash = SpectateHash(input);
        var previous = await db.RegistrationOperations.AsNoTracking().Where(o => o.Id == key).SingleOrDefaultAsync(ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash || previous.EventId != eventId || previous.ActorId != me || previous.Kind != "Spectate") throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            return new(EventEntryStatus.Ok, AnswersSaved: input.Answers.Length, CommentPosted: input.Comment is not null, Waitlisted: previous.ResultJson == WaitlistedResultJson);
        }

        // 4 フェーズ：画面が見ていた有効フェーズと現在が違えば phaseChanged。観覧はCustomの間だけ（曲数上限MaxPicksは問わない）。
        if (phase!.Id != input.PhaseId) throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseChanged", CurrentPhaseId: phase.Id));
        if (phase.Kind != "Custom") throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseClosed"));

        // 5 回答・コメントの検査（演奏登録と共通）
        await CheckAnswersAndCommentAsync(input.Answers, input.Comment, e!, manage, me, now, ct);

        // 6 演奏者は観覧へ切り替えられない。7 申込み済みの再申込み。
        if (await IsPerformerAsync(eventId, me, ct)) throw new Abort(new(EventEntryStatus.Conflict, Code: "performer"));
        if (await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == me, ct)) throw new Abort(new(EventEntryStatus.Conflict, Code: "already"));

        // 8 人数上限（演奏＋観覧のユニーク人数。演奏登録と同じ式）
        // 8b キャンセル待ち済みの再申込み。上限に達していて、キャンセル待ちを受け入れるイベントで期限内なら、観覧の代わりにキャンセル待ちへ並ぶ。
        if (await db.EventSpectatorWaits.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == me, ct)) throw new Abort(new(EventEntryStatus.Conflict, Code: "waiting"));
        var waitlisted = false;
        if (e!.Capacity is { } capacity && await PeopleAsync(eventId, ct) >= capacity)
        {
            if (!e.WaitlistEnabled) throw new Abort(new(EventEntryStatus.Conflict, Code: "capacity"));
            if (!EventWaitlistService.Open(e, now)) throw new Abort(new(EventEntryStatus.Conflict, Code: "waitlistClosed"));
            waitlisted = true;
        }

        // 9 観覧の追加（行数確認）。キャンセル待ちのときは EventSpectatorWaits へ先着順（Sequence）で追加する。
        var at = now.ToUnixTimeSeconds();
        var stamp = ProfileQrService.Format(now);
        if (waitlisted)
        {
            var last = await db.EventSpectatorWaits.AsNoTracking().Where(x => x.EventId == eventId).MaxAsync(x => (long?)x.Sequence, ct) ?? 0;
            db.EventSpectatorWaits.Add(new EventSpectatorWait { EventId = eventId, UserId = me, Sequence = last + 1, RegisteredAt = stamp, RegisteredBy = me });
        }
        else db.EventSpectators.Add(new EventSpectator { EventId = eventId, UserId = me, RegisteredAt = stamp, RegisteredBy = me });
        if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();

        // 10 参加状態 11 回答・コメント（同じトランザクション。値は返さず、監査には事実だけを書く）
        await BumpParticipantAsync(eventId, me, ct);
        var answersChanged = await SaveAnswerRowsAsync(input.Answers, input.Comment, eventId, me, stamp, ct);

        // 12・13 操作記録（本人・種別・内容のハッシュだけ。理由は空・結果は空配列）と監査（内容・名前は書かない）
        var spectateOp = new RegistrationOperation
        {
            Id = key, EventId = eventId, ActorId = me, SubjectId = me, PhaseId = phase.Id, Kind = "Spectate", Reason = "",
            At = stamp, RequestHash = hash, ResultJson = "[]"
        };
        if (waitlisted) spectateOp.ResultJson = WaitlistedResultJson; // キャンセル待ちの申込みは結果に印を付ける（再送で同じ応答を返すため。Kind の CHECK は変えない）
        db.RegistrationOperations.Add(spectateOp);
        var n = 0;
        db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = me, Action = waitlisted ? EventWaitlistService.WaitRegisteredAction : SpectatorAction, EntityId = eventId, At = at });
        if (answersChanged > 0) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = me, Action = AnswersAction, EntityId = eventId, At = at });
        if (input.Comment is not null) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = me, Action = CommentAction, EntityId = eventId, At = at });
        var expected = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        // 受信箱とPush（本人の操作なので、操作した端末へはPushを送らない）。同じトランザクション。
        await RegistrationNotices.AddSimpleAsync(db, protection.CreateProtector(BusinessMailOutbox.ProtectorPurpose), e, waitlisted ? RegistrationNotices.SpectatorWaitingKind : RegistrationNotices.SpectatorConfirmedKind, key, key, me, now, s.SessionHash, ct);
        await db.SaveChangesAsync(ct); // メールの送信待ち（RegistrationMailItems）は追加だけで保存しないため、ここで同じコミットへ入れる
        db.ChangeTracker.Clear();
        return new(EventEntryStatus.Ok, AnswersSaved: input.Answers.Length, CommentPosted: input.Comment is not null, Waitlisted: waitlisted);
    }

    // 回答だけの更新のRequestHash。種別を含めて他の式と分け、回答・コメントの内容も束縛する（別内容の同じ操作番号は409 operationId）。
    static string AnswersHash(EventAnswersInput i) =>
        H("answers\n" + i.PhaseId + "\nA" + string.Join("\u0002", i.Answers.Select(a => a.QuestionId + "\u0001" + a.Value)) + "\n" + (i.Comment is null ? "-" : "C" + i.Comment));

    // 代理の回答更新のRequestHash（代理登録の設計書 PR④）。種別を含めて本人の式と分け、対象者・フェーズ・理由・設問ごとの値と expectedAt を束縛する
    // （別の対象者・別の理由・別の値・別の expectedAt での同じ操作番号の再利用は409 operationId）。各部分を先にハッシュして区切りの曖昧さをなくす。
    static string ProxyAnswersHash(ProxyAnswersInput i) =>
        H("proxyAnswers\n" + H(i.SubjectId) + "\n" + H(i.PhaseId) + "\n" + H(i.Reason) + "\n" + H(string.Join("\u0002", i.Answers.Select(a => a.QuestionId + "\u0001" + a.Value + "\u0001" + a.ExpectedAt))));

    // 代理の回答更新の操作記録の結果（再送で同じ件数を返す）。
    sealed record ProxyAnswersStored(int Changed);

    /// <summary>
    /// 回答だけの更新（WP17 PR①）。カスタムフェーズ中に、参加者（演奏者または観覧者）の本人が、枠・参加状態を変えずに設問への回答（とコメント）だけを保存する。
    /// BEGIN IMMEDIATE の1トランザクション：本人・イベント・閲覧権限 → 保存データ → 冪等 → フェーズ → 回答・コメント検査 → 参加者409 → 回答・コメント保存 → 操作記録 → Audits。
    /// 曲数上限・人数上限は問わない。参加状態の版は進めない。途中失敗は全体を巻き戻す。通知は書かない。
    /// </summary>
    public Task<EventEntryResult> AnswersOnlyAsync(AccountPasskeySession s, string eventId, EventAnswersInput input, CancellationToken ct) =>
        InTransactionAsync(() => AnswersOnlyCoreAsync(s, s.UserId, eventId, input, ct), ct);

    /// <summary>
    /// 管理者による代理の回答更新（代理登録の設計書 PR④）。権限は全体管理者または当該イベントの担当管理者（非担当・不明は NotFound）。対象者は有効・メール確認済み・メールありで、操作者本人は不可
    /// （不明・停止中・未確認・メールなし・本人は区別せず <c>Invalid</c>＋<c>subjectId</c>）。フェーズ（Custom中のみ）・有効な設問・YES/NO・必須・参加者の規則は本人の回答だけの更新と同じコアで判定する。
    /// 設問ごとの <c>expectedAt</c> が現在の <c>EventQuestionAnswers.UpdatedAt</c>（行が無ければ空文字）と1つでも違えば全体を拒否（Conflict＋<c>answerChanged</c>・該当設問ID。何も保存しない）。
    /// 値が変わった設問があれば、本人への通知（<c>BusinessNotifications</c>・Kind=Answers・変更者の表示名つき）を操作記録と同じトランザクションで必ず積み、積めなければ全体を巻き戻して Conflict＋<c>notifyUnavailable</c>。
    /// </summary>
    public Task<EventEntryResult> ProxyAnswersAsync(AccountPasskeySession s, string eventId, ProxyAnswersInput input, CancellationToken ct) =>
        InTransactionAsync(() => AnswersOnlyCoreAsync(s, input.SubjectId, eventId, new EventAnswersInput(input.OperationId, input.PhaseId, input.Answers.Select(a => new EventEntryAnswer(a.QuestionId, a.Value)).ToArray()), ct, input), ct);

    // 回答コア。操作者（actor）と対象者（subject）を別々に受ける（RegisterCoreAsync と同じ。本人用の呼出しは actor＝subject で挙動不変）。
    // proxyInput が null でなければ管理者による代理の回答更新（代理登録の設計書 PR④）：権限は管理者（全体／担当）、対象者の再確認、冪等キー・内容の束縛（pra:・対象者・理由・expectedAt）、
    // 設問ごとの expectedAt の照合（1つでも違えば全体を拒否）、操作記録の Reason・結果（変わった件数）、代理用の監査 Action・Detail、変更者の表示名つきの本人宛通知（積めなければ notifyUnavailable）が加わる。
    // それ以外の規則（フェーズ・有効な設問・YES/NO・必須・参加者）は本人の回答だけの更新と同じ。代理ではコメントを扱わない（入力に項目が無い）。
    async Task<EventEntryResult> AnswersOnlyCoreAsync(AccountPasskeySession s, string subjectId, string eventId, EventAnswersInput input, CancellationToken ct, ProxyAnswersInput? proxyInput = null)
    {
        var now = clock.GetUtcNow();
        var proxy = proxyInput is not null;
        // 1・2 本人・イベント・閲覧権限の再確認と保存データの判定（代理は全体管理者または担当管理者だけ。非担当・不明は同じNotFound）
        var (status, e, phase, manage) = await AuthorizeCoreAsync(s, eventId, now, ct, requireManage: proxy);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!) || phase is null) throw new Abort(new(EventEntryStatus.Unprocessable));
        var actor = s.UserId;
        var subject = subjectId;

        // 2b 代理の対象者の再確認：有効・メール確認済み・メールあり・操作者本人でない。不明・停止中・未確認・メールなし・本人は区別しない。
        string? subjectName = null, actorName = null;
        if (proxy)
        {
            subjectName = subject == actor ? null : await ProxyRegistrationUsers.SubjectNameAsync(db, subject, ct);
            if (subjectName is null) throw new Abort(new(EventEntryStatus.Invalid, Code: "subjectId"));
            actorName = await ProxyRegistrationUsers.ActorNameAsync(db, actor, ct);
        }

        // 3 冪等：同じ（操作者, イベント, operationId）で内容が一致するときだけ、保存済みの成功を再送として返す。
        // 代理は接頭辞 pra: で本人の ans: と分け、内容（対象者・フェーズ・理由・値・expectedAt）を RequestHash へ束縛する。
        var key = (proxy ? ProxyAnswersKeyPrefix : AnswersKeyPrefix) + H(actor + "|" + eventId + "|" + input.OperationId);
        var hash = proxy ? ProxyAnswersHash(proxyInput!) : AnswersHash(input);
        var previous = await db.RegistrationOperations.AsNoTracking().Where(o => o.Id == key).SingleOrDefaultAsync(ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash || previous.EventId != eventId || previous.ActorId != actor || previous.SubjectId != subject || previous.Kind != "Answers") throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            var replayChanged = proxy ? (JsonSerializer.Deserialize<ProxyAnswersStored>(previous.ResultJson, ResultOptions) ?? throw new Abort(new(EventEntryStatus.Failed))).Changed : 0;
            return new(EventEntryStatus.Ok, AnswersSaved: input.Answers.Length, CommentPosted: input.Comment is not null, AnswersChanged: replayChanged);
        }

        // 4 フェーズ：画面が見ていた有効フェーズと現在が違えば phaseChanged。回答の更新はCustomの間だけ（代理も本人と同じ）。
        if (phase.Id != input.PhaseId) throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseChanged", CurrentPhaseId: phase.Id));
        if (phase.Kind != "Custom") throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseClosed"));

        // 5 回答・コメントの検査（演奏登録・観覧申込みと共通）
        await CheckAnswersAndCommentAsync(input.Answers, input.Comment, e!, manage, subject, now, ct);

        // 6 参加者（演奏者または観覧者）だけ。人数上限は見ない。
        if (!await IsPerformerAsync(eventId, subject, ct) && !await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == subject, ct))
            throw new Abort(new(EventEntryStatus.Conflict, Code: "notParticipant"));

        // 6b 代理：設問ごとの expectedAt を現在の保存値（行が無ければ空文字）と照合し、1つでも違えば全体を拒否する（管理者が見ていない本人・他の管理者の更新を黙って上書きしない）。
        // 合えば、監査の前後（YES/NOは前後の値、自由記述は「更新」だけ）を書込み前の値から組み立てる。
        var proxyDetail = proxy ? await ProxyAnswersDetailAsync(proxyInput!, eventId, subject, subjectName!, ct) : null;

        // 7 回答・コメント（同じトランザクション。値は返さず、監査には事実だけを書く）
        var at = now.ToUnixTimeSeconds();
        var stamp = ProfileQrService.Format(now);
        var answersChanged = await SaveAnswerRowsAsync(input.Answers, input.Comment, eventId, subject, stamp, ct);

        // 8 操作記録（本人・種別・内容のハッシュだけ。値が変わらなくても記録する）と監査（内容・名前は書かない）。参加状態の版は進めない。
        // 代理は Actor＝管理者・Subject＝対象者・Reason＝理由・結果＝変わった件数（再送で同じ値を返すため）。
        db.RegistrationOperations.Add(new RegistrationOperation
        {
            Id = key, EventId = eventId, ActorId = actor, SubjectId = subject, PhaseId = phase.Id, Kind = "Answers", Reason = proxyInput?.Reason ?? "",
            At = stamp, RequestHash = hash, ResultJson = proxy ? JsonSerializer.Serialize(new ProxyAnswersStored(answersChanged), ResultOptions) : "[]"
        });
        var n = 0;
        if (proxy)
        {
            // 9 代理：値が変わったときは本人宛の通知（Kind=Answers・変更者の表示名つき）を同じコミットで必ず積み、積めなければ全体を巻き戻す。省略する経路はない。
            // 値が1つも変わらない要求は本人の回答に変化が無いので、通知・監査を書かない（操作記録だけ。本人の回答だけの更新と同じ）。
            if (answersChanged > 0)
            {
                var queued = await BusinessMailOutbox.AddAsync(db, protection.CreateProtector(BusinessMailOutbox.ProtectorPurpose), e!, BusinessMailOutbox.Answers, key, subject, "", now, ct, proxyBy: actorName);
                if (!queued) throw new Abort(new(EventEntryStatus.Conflict, Code: "notifyUnavailable"));
                await RegistrationNotices.AddProxyAnswersAsync(db, e!.Title, actorName ?? "管理者", key, subject, now.ToUnixTimeSeconds(), ct); // 受信箱とPush（同じコミット）
                db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = ProxyAnswersAction, EntityId = eventId, At = at, Detail = proxyDetail });
            }
        }
        else if (answersChanged > 0) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = AnswersAction, EntityId = eventId, At = at });
        if (input.Comment is not null) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = CommentAction, EntityId = eventId, At = at });
        var expected = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventEntryStatus.Ok, AnswersSaved: input.Answers.Length, CommentPosted: input.Comment is not null, AnswersChanged: answersChanged);
    }

    // 代理の回答更新：expectedAt の照合（不一致は全体を拒否）と、監査 Detail の組立て（書込み前の値から）。Detail は対象者の表示名・理由（100字）・変わった設問ごとに
    // YES/NOは「前→後」（固定語だけ。想定外の保存値は「不明」）、自由記述は「更新」だけ。メール・利用者ID・自由記述の本文は書かない。設問は表示順。
    async Task<string> ProxyAnswersDetailAsync(ProxyAnswersInput input, string eventId, string subject, string subjectName, CancellationToken ct)
    {
        var ids = input.Answers.Select(a => a.QuestionId).ToArray();
        var current = await db.EventQuestionAnswers.AsNoTracking().Where(a => a.UserId == subject && ids.Contains(a.QuestionId))
            .Select(a => new { a.QuestionId, a.Value, a.UpdatedAt }).ToDictionaryAsync(a => a.QuestionId, StringComparer.Ordinal, ct);
        var mismatched = input.Answers.Where(a => (current.TryGetValue(a.QuestionId, out var c) ? c.UpdatedAt : "") != a.ExpectedAt).Select(a => a.QuestionId).ToArray();
        if (mismatched.Length > 0) throw new Abort(new(EventEntryStatus.Conflict, Code: "answerChanged", QuestionIds: mismatched));
        var questions = await EventEntryQuestions.Active(db, eventId).Where(q => ids.Contains(q.Id)).OrderBy(q => q.SortOrder).ThenBy(q => q.Id)
            .Select(q => new { q.Id, q.Text, q.Type }).ToListAsync(ct);
        var sent = input.Answers.ToDictionary(a => a.QuestionId, a => a.Value, StringComparer.Ordinal);
        var parts = new List<string> { "代理更新：対象＝" + subjectName, "理由＝" + AuditDetailText.Reason(input.Reason) };
        foreach (var q in questions)
        {
            var before = current.TryGetValue(q.Id, out var c) ? c.Value ?? "" : "";
            if (before == sent[q.Id]) continue;
            var name = AuditDetailText.Name(q.Text, "（無題）");
            parts.Add(q.Type == "YesNo" ? name + "：" + YesNoLabel(before) + "→" + YesNoLabel(sent[q.Id]) : name + "（自由記述）：更新");
        }
        return AuditDetailText.Summary([.. parts]);
    }

    static string YesNoLabel(string value) => value switch { "" => "未回答", "YES" => "YES", "NO" => "NO", _ => "不明" };

    // コメントのみの投稿のRequestHash（64桁。CommentOperations の CHECK）。種別を含め、本文を束縛する。
    static string CommentHash(EventCommentInput i) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("post\n" + i.Comment)));

    /// <summary>
    /// コメントのみの投稿（WP17 PR③）。ログイン済みで閲覧できる本人が、フェーズ・参加の有無を問わず、期限内（日本時間の開催日の終わりまで。管理者は期限なし）に
    /// <c>EventComments</c> へ1件追加する。BEGIN IMMEDIATE の1トランザクション：本人・イベント・閲覧権限 → 保存データ → 冪等 → 期限 → コメント追加 → 操作記録 → Audits。
    /// 同じ（本人, イベント, operationId）で本文が一致する再送は、コメントが後で削除されていても作り直さず元の成功を返す。途中失敗は全体を巻き戻す。通知は書かない。
    /// </summary>
    public Task<EventEntryResult> CommentOnlyAsync(AccountPasskeySession s, string eventId, EventCommentInput input, CancellationToken ct) =>
        InTransactionAsync(() => CommentOnlyCoreAsync(s, eventId, input, ct), ct);

    async Task<EventEntryResult> CommentOnlyCoreAsync(AccountPasskeySession s, string eventId, EventCommentInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // 1・2 本人・イベント・閲覧権限の再確認と保存データの判定（フェーズ・参加は問わない）
        var (status, e, _, manage) = await AuthorizeCoreAsync(s, eventId, now, ct);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!)) throw new Abort(new(EventEntryStatus.Unprocessable));
        var me = s.UserId;

        // 3 冪等：同じ（本人, イベント, operationId）で本文が一致するときだけ、保存済みの成功を再送として返す（期限は見ない）。
        var key = CommentKeyPrefix + H(me + "|" + eventId + "|" + input.OperationId);
        var hash = CommentHash(input);
        var previous = await db.CommentOperations.AsNoTracking().Where(o => o.Id == key).SingleOrDefaultAsync(ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash || previous.EventId != eventId || previous.ActorId != me || previous.Kind != "Post") throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            return new(EventEntryStatus.Ok, CommentPosted: true);
        }

        // 4 期限（日本時間の開催日の終わりまで。管理者は例外）
        if (!EventDetailReader.CommentOpen(manage, EventListReader.Instant(e!.ScheduledDate)!.Value, now)) throw new Abort(new(EventEntryStatus.Conflict, Code: "commentClosed"));

        // 5・6 コメントと操作記録（同じトランザクション）、監査（種類だけ。本文・名前は書かない）
        var stamp = ProfileQrService.Format(now);
        var commentId = Guid.NewGuid().ToString();
        db.EventComments.Add(new EventComment { Id = commentId, EventId = eventId, UserId = me, Body = input.Comment, CreatedAt = stamp });
        db.CommentOperations.Add(new CommentOperation { Id = key, EventId = eventId, ActorId = me, Kind = "Post", CommentId = commentId, RequestHash = hash, At = stamp });
        db.Audits.Add(new Audit { Id = key + "#0", ActorId = me, Action = CommentAction, EntityId = eventId, At = now.ToUnixTimeSeconds() });
        var expected = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventEntryStatus.Ok, CommentPosted: true);
    }

    // コメント削除のRequestHash（64桁。CommentOperations の CHECK）。種別を含め、対象のコメントIDを束縛する。
    static string CommentDeleteHash(EventCommentDeleteInput i) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("delete\n" + i.CommentId)));

    /// <summary>
    /// 管理者によるコメントの削除（WP17 PR⑤）。全体管理者または担当管理者だけ（毎回DBで確認。非担当・不明は同じNotFound）。BEGIN IMMEDIATE の1トランザクション：
    /// 操作者・管理権限の再確認 → 保存データ → 冪等（同内容は元の結果、別内容の同じ操作番号は409 operationId）→ <c>EventComments</c> の物理削除（このイベントのコメントIDだけ）→ 操作記録 → Audits。
    /// 削除対象が無い（存在しない・他イベント・削除済み）ときは何も書かず <c>CommentDeleted=false</c>（already）。フェーズ・期限の制限は無い。理由・通知は無い。途中失敗は全体を巻き戻す。
    /// </summary>
    public Task<EventEntryResult> DeleteCommentAsync(AccountPasskeySession s, string eventId, EventCommentDeleteInput input, CancellationToken ct) =>
        InTransactionAsync(() => DeleteCommentCoreAsync(s, eventId, input, ct), ct);

    async Task<EventEntryResult> DeleteCommentCoreAsync(AccountPasskeySession s, string eventId, EventCommentDeleteInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // 1・2 操作者・管理権限の再確認と保存データの判定
        var (status, e, phase, _) = await AuthorizeCoreAsync(s, eventId, now, ct, requireManage: true);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!) || phase is null) throw new Abort(new(EventEntryStatus.Unprocessable));
        var me = s.UserId;

        // 3 冪等：同じ（操作者, イベント, operationId）で内容が一致するときだけ、保存済みの成功を再送として返す。
        var key = CommentDeleteKeyPrefix + H(me + "|" + eventId + "|" + input.OperationId);
        var hash = CommentDeleteHash(input);
        var previous = await db.CommentOperations.AsNoTracking().Where(o => o.Id == key).SingleOrDefaultAsync(ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash || previous.EventId != eventId || previous.ActorId != me || previous.Kind != "Delete") throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            return new(EventEntryStatus.Ok, CommentDeleted: true);
        }

        // 4 物理削除（このイベントのコメントだけ）。0行は「既に無い」で、何も書かない。
        var removed = await db.EventComments.Where(c => c.Id == input.CommentId && c.EventId == eventId).ExecuteDeleteAsync(ct);
        if (removed == 0) return new(EventEntryStatus.Ok);
        if (removed != 1) throw new Abort(new(EventEntryStatus.Failed));

        // 5・6 操作記録（同じトランザクション。本文は残さない）と監査（種類と、Detail＝固定語彙「コメント1件の削除」だけ。理由は無い。本文・名前・コメントIDは書かない）
        db.CommentOperations.Add(new CommentOperation { Id = key, EventId = eventId, ActorId = me, Kind = "Delete", CommentId = input.CommentId, RequestHash = hash, At = ProfileQrService.Format(now) });
        db.Audits.Add(new Audit { Id = key + "#0", ActorId = me, Action = CommentDeletedAction, EntityId = eventId, Detail = "コメント1件の削除", At = now.ToUnixTimeSeconds() });
        var expected = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventEntryStatus.Ok, CommentDeleted: true);
    }
    // 本人によるコメント削除のRequestHash（64桁）。管理者の削除（"delete\n"）とは別の種別として、対象のコメントIDを束縛する。
    static string CommentOwnDeleteHash(EventCommentDeleteInput i) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("ownDelete\n" + i.CommentId)));

    /// <summary>
    /// 本人によるコメントの削除（WP17 PR⑦）。演奏登録・コメント投稿と同じ閲覧権限（不明・Hidden非管理者は同じNotFound）。BEGIN IMMEDIATE の1トランザクション：
    /// 操作者・閲覧権限の再確認 → 保存データ → 冪等（同内容は元の結果、別内容の同じ操作番号は409 operationId）→ <c>EventComments</c> の物理削除（このイベント・本人の投稿のコメントIDだけ）→ 操作記録 → Audits。
    /// 削除対象が無い（存在しない・他イベント・削除済み・<b>他人のコメント</b>）ときは何も書かず <c>CommentDeleted=false</c>（already）。他人のコメントは消えず、存在の有無も区別して返さない。
    /// フェーズ・期限・Hiddenでない限りの制限は無い。通知は無い。途中失敗は全体を巻き戻す。
    /// </summary>
    /// <summary>本人がコメントを削除できる期間（投稿から）。</summary>
    public static readonly TimeSpan OwnCommentDeleteWindow = TimeSpan.FromMinutes(10);

    public Task<EventEntryResult> DeleteOwnCommentAsync(AccountPasskeySession s, string eventId, EventCommentDeleteInput input, CancellationToken ct) =>
        InTransactionAsync(() => DeleteOwnCommentCoreAsync(s, eventId, input, ct), ct);

    async Task<EventEntryResult> DeleteOwnCommentCoreAsync(AccountPasskeySession s, string eventId, EventCommentDeleteInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // 1・2 操作者・閲覧権限の再確認と保存データの判定
        var (status, e, phase, _) = await AuthorizeCoreAsync(s, eventId, now, ct);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!) || phase is null) throw new Abort(new(EventEntryStatus.Unprocessable));
        var me = s.UserId;

        // 3 冪等：同じ（操作者, イベント, operationId）で内容が一致するときだけ、保存済みの成功を再送として返す。
        var key = CommentOwnDeleteKeyPrefix + H(me + "|" + eventId + "|" + input.OperationId);
        var hash = CommentOwnDeleteHash(input);
        var previous = await db.CommentOperations.AsNoTracking().Where(o => o.Id == key).SingleOrDefaultAsync(ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash || previous.EventId != eventId || previous.ActorId != me || previous.Kind != "Delete") throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            return new(EventEntryStatus.Ok, CommentDeleted: true);
        }

        // 3b 本人の削除は、投稿から10分以内だけ（QRQ14）。過ぎていれば何も書かず Conflict(commentDeleteExpired)。管理者の削除（DeleteCommentAsync）には期限が無い。
        var postedAt = await db.EventComments.AsNoTracking().Where(c => c.Id == input.CommentId && c.EventId == eventId && c.UserId == me).Select(c => c.CreatedAt).SingleOrDefaultAsync(ct);
        if (postedAt is not null && !(DateTimeOffset.TryParse(postedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var posted) && now - posted <= OwnCommentDeleteWindow))
            throw new Abort(new(EventEntryStatus.Conflict, Code: "commentDeleteExpired"));

        // 4 物理削除（このイベントの本人のコメントだけ）。0行は「既に無い／本人のものではない」で、何も書かない。
        var removed = await db.EventComments.Where(c => c.Id == input.CommentId && c.EventId == eventId && c.UserId == me).ExecuteDeleteAsync(ct);
        if (removed == 0) return new(EventEntryStatus.Ok);
        if (removed != 1) throw new Abort(new(EventEntryStatus.Failed));

        // 5・6 操作記録（同じトランザクション。本文は残さない）と監査（種類と、Detail＝サーバー組立の固定語彙だけ。本文・名前・コメントIDは書かない）
        db.CommentOperations.Add(new CommentOperation { Id = key, EventId = eventId, ActorId = me, Kind = "Delete", CommentId = input.CommentId, RequestHash = hash, At = ProfileQrService.Format(now) });
        db.Audits.Add(new Audit { Id = key + "#0", ActorId = me, Action = CommentOwnDeletedAction, EntityId = eventId, Detail = AuditDetailText.Summary("本人によるコメント1件の削除"), At = now.ToUnixTimeSeconds() });
        var expected = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventEntryStatus.Ok, CommentDeleted: true);
    }
}
