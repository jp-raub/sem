using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Sem.Web.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static T;

// ホスト運用者限定の緊急復旧（WP05 PR③b：運用者コマンド＋既存の本人完了APIの HostPrepared 対応）の合成検査。
// 実DB・実鍵・実メール・実個人情報には触れない（example.invalid・一時ディレクトリの合成DB／鍵・loopback）。偽の時計（TimeProvider）を使う。
// 注意: パスキーの暗号検証（署名・challenge・Origin・RP）はここでは固定結果の差し替え境界（IPasskeyEnrollment）で代替する。
//       標準Identityを呼ぶ実装が既定であることだけを検査し、実暗号検証はPR④の仮想認証器（CDP）のブラウザー検査で確認する。
int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("検査失敗: " + label); checks++; }
var collected = new List<string>(); // 応答・DB・ログ・コマンド出力へ出てはいけない秘密（トークン・challenge・新しいCredential ID）
var bodies = new List<string>();     // 観測した応答本文
const string Uniform = "復旧リンクは無効、期限切れ、または使用済みです。";
const string Reason = "合成の緊急復旧（検査）";

// ---- 共通 ----
Task<PasskeyRecoveryOperation?> Op(Harness h, string userId) => h.Db(d => d.PasskeyRecoveryOperations.AsNoTracking().SingleOrDefaultAsync(o => o.UserId == userId));
Task<ApplicationUser> User(Harness h, string userId) => h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == userId));
Task<int> KeyCount(Harness h, string userId) => h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == userId));
Task<List<PasskeyRecoveryAudit>> Audits(Harness h, string userId) => h.Db(d => d.PasskeyRecoveryAudits.AsNoTracking().Where(a => a.TargetUserId == userId).OrderBy(a => a.At).ToListAsync());
Task<int> OpCount(Harness h) => h.Db(d => d.PasskeyRecoveryOperations.CountAsync());
Task<int> AuditCount(Harness h) => h.Db(d => d.PasskeyRecoveryAudits.CountAsync());
void Hex64(string? v, string label) => Check(v is { Length: 64 } && v.All(Uri.IsHexDigit), label);
string Hash(string purpose, string v) => AuthenticationSession.Hash(purpose + v);
IEnumerable<string> SetCookies(Resp r) => r.Raw.Headers.TryGetValues("Set-Cookie", out var v) ? v : [];
string TokenFromLastMail(Harness h, string email) { var t = RecordingMail.TokenOf(h.Mail.All.Last(m => m.To == email && m.Body.Contains("token="))); collected.Add(t); return t; }
void Quiet(Harness h, CmdResult r, string label, params string[] also)
{
    var text = r.All;
    var secrets = collected.Concat(also).Concat([Sentinel, "example.invalid", h.Dir, h.DbPath, h.Keys, h.Backup, "SMTP failed", "@", Reason]).Distinct();
    foreach (var s in secrets) Check(!text.Contains(s, StringComparison.Ordinal), $"{label}: コマンド出力にメール・トークン・パス・例外本文・理由が出ない");
}
/// <summary>関連データ（他フロー・Push・プロフィール）を持たせる。</summary>
async Task Prep(Harness h, Seed t)
{
    var now = h.Clock.Unix;
    await h.Db(async d =>
    {
        d.UserProfiles.Add(new UserProfile { UserId = t.Id, Reading = "ごうせい", CallName = "合成さん", RowVersion = 1 });
        d.PasskeyAdditions.Add(new PasskeyAddition { UserId = t.Id, SessionHash = new string('A', 64), Email = new string('B', 64), SecurityStamp = "s", EmailTokenHash = Hash("add:", t.Id), CreationChallengeHash = new string('D', 64), Created = now, Expires = now + 900 });
        d.PasskeyDeletionProofs.Add(new PasskeyDeletionProof { UserId = t.Id, CredentialHash = new string('E', 64), SessionHash = new string('A', 64), SecurityStamp = "s", ChallengeHash = new string('F', 64), CreatedAt = now, ExpiresAt = now + 300 });
        d.EmailChangeOperations.Add(new EmailChangeOperation { UserId = t.Id, OriginalEmailHash = new string('1', 64), TargetEmailHash = Hash("ec:", t.Id), ProtectedTargetEmail = "protected-synthetic", SecurityStamp = "s", SessionHash = new string('A', 64), ChallengeHash = new string('3', 64), TokenHash = new string('4', 64), CreatedAt = now, ExpiresAt = now + 900, Status = "Pending" });
        d.PushDevices.Add(new PushDevice { UserId = t.Id, Endpoint = "https://push.example.invalid/" + t.Tag, P256dh = "p", Auth = "a" });
        await d.SaveChangesAsync();
    });
}
/// <summary>対象アカウントの状態の要約（復旧行・監査は含めない）。準備の段階・拒否・巻き戻しで変わらないことの比較に使う。</summary>
async Task<string> Acct(Harness h, string userId) => await h.Db(async d =>
{
    var u = await d.Users.AsNoTracking().SingleAsync(x => x.Id == userId);
    var keys = await d.UserPasskeys.AsNoTracking().Where(p => p.UserId == userId).OrderBy(p => p.CredentialId).Select(p => Convert.ToHexString(p.CredentialId)).ToListAsync();
    return string.Join("|", u.Enabled, u.EmailConfirmed, u.SecurityStamp, u.ConcurrencyStamp, u.IsAdmin, u.Bootstrap, u.Email, u.DisplayName, string.Join(",", keys),
        await d.PasskeyAdditions.CountAsync(a => a.UserId == userId && !a.Cancelled && a.CompletedAt == null),
        await d.PasskeyDeletionProofs.CountAsync(p => p.UserId == userId && p.ConsumedAt == null),
        await d.EmailChangeOperations.CountAsync(o => o.UserId == userId && o.Status == "Pending"),
        await d.PushDevices.CountAsync(p => p.UserId == userId),
        await d.UserProfiles.CountAsync(p => p.UserId == userId && p.CallName == "合成さん"));
});
/// <summary>復旧行の要約（トークン・グラントのハッシュも含める）。</summary>
async Task<string> OpSum(Harness h, string userId)
{
    var o = await Op(h, userId);
    return o is null ? "none" : string.Join("|", o.Id, o.RecoveryMode, o.ActorType, o.ActorId, o.BackupId, o.Reason, o.Status, o.EmailHash, o.SecurityStamp, o.TokenHash, o.GrantHash, o.CreationChallengeHash,
        o.CreatedAt, o.ExpiresAt, o.EmailVerifiedAt, o.GrantExpiresAt, o.LastSentAt, o.DisabledForRecovery, o.RowVersion, o.AdminId);
}
async Task<string> Backup(Harness h, string snapshotId) => Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(h.Backup, snapshotId, "verified.json"))));
string SnapshotOf(CmdResult r) => r.Out.Split("snapshot=")[1].Split(' ')[0].Trim();
async Task<Ctx> Issued(Harness h, string tag, bool bootstrap = true, int keys = 2, bool admin = true)
{
    var s = await h.SeedUser(tag, keys, admin: admin, bootstrap: bootstrap);
    await Prep(h, s);
    var r = await h.Emergency(s.Id);
    Check(r.Code == 0, $"運用者コマンド（{tag}）が成功 {r.All}");
    return new Ctx(h, s, TokenFromLastMail(h, s.Email), h.NewClient());
}
Task<Resp> Confirm(Client u, string token) => u.Post(R + "confirm", new { token });
async Task<(Resp Resp, string Options, string Challenge)> Options(Client u)
{
    var r = await u.Post(R + "passkey-options", new { });
    if (r.Code != 200) return (r, "", "");
    var challenge = JsonDocument.Parse(r.Body).RootElement.GetProperty("challenge").GetString()!; collected.Add(challenge);
    return (r, r.Body, challenge);
}
Task<Resp> CompleteWith(Client u, string options, string newId) => u.Post(R + "complete", new { credential = Cred.Attestation(options, newId) });
async Task<Resp> Full(Ctx x, string newId)
{
    var c = await Confirm(x.U, x.Token); Check(c.Code == 200, $"confirm {c.Code} {c.Body}");
    var o = await Options(x.U); Check(o.Resp.Code == 200, $"options {o.Resp.Code}");
    collected.Add(newId);
    var r = await CompleteWith(x.U, o.Options, newId); bodies.Add(r.Body);
    return r;
}
async Task Trigger(Harness h, string name, string sql) { await h.Db(d => d.Database.ExecuteSqlRawAsync(sql)); }
async Task Drop(Harness h, string name) { var s = "DROP TRIGGER IF EXISTS " + name; await h.Db(d => d.Database.ExecuteSqlRawAsync(s)); }

// ======================================================================================
// 0. 既定・暫定値・構造（運用者コマンドはHTTPに存在しない／作成の経路は運用者だけ）
// ======================================================================================
{
    var o = new HostEmergencyRecoveryOptions();
    Check(o.LinkLifetime == TimeSpan.FromHours(1) && o.GrantLifetime == TimeSpan.FromMinutes(10), "暫定値: 復旧リンク1時間・グラント10分");
    Check(HostEmergencyRecovery.Mode == "HostEmergency" && HostEmergencyRecovery.ActorType == "HostOperator" && HostEmergencyRecovery.PreparedStatus == "HostPrepared", "復旧行の固定語");
    var tokenHash = HostEmergencyRecovery.TokenHash("x");
    Check(tokenHash == AuthenticationSession.Hash(PasskeyRecoveryService.TokenPurpose + "x") && tokenHash.Length == 64, "トークンのハッシュは復旧と同じ用途接頭辞（公開APIの確認が同じ関数で引く）");
    Check(new[] { EmailChangeService.TokenPurpose, AccountPasskeyService.EmailTokenPurpose, JoinService.EmailPurpose, JoinService.EnrollmentPurpose, PrivilegedSetupService.TokenPurpose, PrivilegedSetupService.GrantPurpose, PasskeyRecoveryCompletionService.GrantPurpose }
        .All(p => AuthenticationSession.Hash(p + "x") != tokenHash), "復旧トークンの用途接頭辞は他フローと分離");
    var services = new ServiceCollection().AddLogging().AddSemNativeAuthentication(new AuthenticationSettings("https://x.example.invalid", Path.Combine(Path.GetTempPath(), "sem-hostemerg-di-" + Guid.NewGuid().ToString("N"))));
    var e = services.Single(x => x.ServiceType == typeof(IPasskeyEnrollment));
    Check(e.ImplementationType == typeof(IdentityPasskeyEnrollment) && e.Lifetime == ServiceLifetime.Scoped, "DIの既定のattestation検証は標準Identityを呼ぶ実装");
    Check(!services.Any(x => x.ServiceType.Name.Contains("Operator") || x.ImplementationType?.Name.Contains("Operator") == true), "運用者側の型はDIに登録されない（HTTPから解決できない）");
    var asm = typeof(PasskeyRecoveryCompletionService).Assembly;
    Check(!asm.GetReferencedAssemblies().Any(a => a.Name == "Sem.Hosting") && asm.GetTypes().All(t => t.Name is not ("HostOperator" or "HostEmergencyOperator" or "HostEmergencyIssue")),
        "HTTPの境界を持つSem.Authenticationは運用者コマンド（Sem.Hosting）を参照できず、緊急復旧の準備の型も持たない");
    Check(typeof(HostOperator).Assembly.GetTypes().All(t => t.IsInterface || !typeof(IPasskeyEnrollment).IsAssignableFrom(t)), "製品assemblyに検査用の固定attestation実装を含めない");
}

// ======================================================================================
// 1. 運用者コマンド：入力の拒否（デモ・引数・確認・理由・メール設定・DBなし・アプリ起動中）。DBへ触れず保全も作らない
// ======================================================================================
{
    var id = "any-user-id";
    var o = new StringWriter(); var e = new StringWriter();
    var code = await HostOperator.RunAsync(["emergency-recovery", "--target-user-id", id, "--reason", Reason, "--confirm-target", id], _ => null, o, e);
    Check(code == 1 && e.ToString().Trim() == "SEM_HOST_OPERATOR_REJECTED reason=demo" && o.ToString().Length == 0, "demo（設定なし）では拒否（reason=demo）");
    var mixed = new Dictionary<string, string> { ["SEM_AUTH_ORIGIN"] = "https://localhost:1" };
    e = new StringWriter();
    code = await HostOperator.RunAsync(["emergency-recovery", "--target-user-id", id, "--reason", Reason, "--confirm-target", id], k => mixed.GetValueOrDefault(k), new StringWriter(), e);
    Check(code == 1 && e.ToString().Trim() == "SEM_HOST_OPERATOR_REJECTED reason=configuration", "demoへ実配置値が混在した設定は拒否");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    var t = await h.SeedUser("rej", 2, admin: true, bootstrap: true);
    await Prep(h, t);
    var before = await Acct(h, t.Id);
    var mail0 = h.Mail.All.Length;
    async Task Rejected(string reason, string label, params string[] args)
    {
        var dirs = Directory.GetDirectories(h.Backup).Length;
        var r = await h.Cmd(args);
        Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=" + reason && r.Out.Length == 0, $"{label}: 拒否（{reason}）{r.All}");
        Quiet(h, r, label);
        Check(await OpCount(h) == 0 && await AuditCount(h) == 0 && h.Mail.All.Length == mail0 && before == await Acct(h, t.Id), $"{label}: 何も作らず・メールも送らず・アカウントも変えない");
        Check(Directory.GetDirectories(h.Backup).Length == dirs, $"{label}: 入力検査の拒否ではDBへ触れず保全も作らない");
    }
    var tid = t.Id;
    await Rejected("usage", "引数なし");
    await Rejected("usage", "対象なし", "emergency-recovery", "--reason", Reason, "--confirm-target", tid);
    await Rejected("usage", "理由なし", "emergency-recovery", "--target-user-id", tid, "--confirm-target", tid);
    await Rejected("usage", "未知の引数", "emergency-recovery", "--target-user-id", tid, "--reason", Reason, "--confirm-target", tid, "--force");
    await Rejected("usage", "値の欠落", "emergency-recovery", "--target-user-id", tid, "--reason");
    await Rejected("usage", "対象の重複指定", "emergency-recovery", "--target-user-id", tid, "--target-user-id", tid, "--reason", Reason, "--confirm-target", tid);
    await Rejected("usage", "理由の重複指定", "emergency-recovery", "--target-user-id", tid, "--reason", Reason, "--reason", Reason, "--confirm-target", tid);
    await Rejected("usage", "確認の重複指定", "emergency-recovery", "--target-user-id", tid, "--reason", Reason, "--confirm-target", tid, "--confirm-target", tid);
    await Rejected("usage", "--reissueの重複指定", "emergency-recovery", "--target-user-id", tid, "--reason", Reason, "--confirm-target", tid, "--reissue", "--reissue");
    await Rejected("usage", "setup-privilegedの引数は使えない", "emergency-recovery", "--target-user-id", tid, "--reason", Reason, "--confirm-target", tid, "--confirm");
    await Rejected("confirm-required", "--confirm-targetなし", "emergency-recovery", "--target-user-id", tid, "--reason", Reason);
    await Rejected("confirm-mismatch", "--confirm-targetが対象と違う", "emergency-recovery", "--target-user-id", tid, "--reason", Reason, "--confirm-target", tid + "x");
    await Rejected("confirm-mismatch", "--confirm-targetが別の利用者", "emergency-recovery", "--target-user-id", tid, "--reason", Reason, "--confirm-target", Guid.NewGuid().ToString());
    await Rejected("confirm-mismatch", "--confirm-targetが空", "emergency-recovery", "--target-user-id", tid, "--reason", Reason, "--confirm-target", "");
    foreach (var bad in new[] { "", "  ", "ab", "  ab  ", new string('あ', 501), "abc\nxyz", "abc\u0000xyz" })
        await Rejected("invalid-input", $"理由の不正（{bad.Length}文字）", "emergency-recovery", "--target-user-id", tid, "--reason", bad, "--confirm-target", tid);
    await Rejected("invalid-input", "対象IDが長すぎる", "emergency-recovery", "--target-user-id", new string('a', 129), "--reason", Reason, "--confirm-target", new string('a', 129));
    await Rejected("invalid-input", "対象IDの制御文字", "emergency-recovery", "--target-user-id", "a\nb", "--reason", Reason, "--confirm-target", "a\nb");
    await Rejected("invalid-input", "対象IDが空", "emergency-recovery", "--target-user-id", "", "--reason", Reason, "--confirm-target", "");
    // 境界値：理由はtrim後に3〜500文字。
    var ok3 = await h.Emergency(tid, "あいう"); Check(ok3.Code == 0, $"理由3文字は許可 {ok3.All}");
    Quiet(h, ok3, "理由3文字");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    var t = await h.SeedUser("rej-len", 1, admin: true, bootstrap: true);
    var r = await h.Emergency(t.Id, new string('あ', 500)); Check(r.Code == 0, $"理由500文字は許可 {r.All}");
    var op = (await Op(h, t.Id))!;
    Check(op.Reason == new string('あ', 500), "理由は保存される（trim後）");
    var t2 = await h.SeedUser("rej-trim", 1, admin: true, bootstrap: true);
    Check((await h.Emergency(t2.Id, "  trim済みの理由  ")).Code == 0 && (await Op(h, t2.Id))!.Reason == "trim済みの理由", "理由はtrimして保存");
}
await using (var h = await Harness.StartAsync(mailSettings: false, startHost: false))
{
    var t = await h.SeedUser("nomail", 1, admin: true, bootstrap: true);
    var r = await h.Emergency(t.Id);
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=mail-not-configured" && await OpCount(h) == 0 && await AuditCount(h) == 0 && Directory.GetDirectories(h.Backup).Length == 0, "メール送信設定が無ければ拒否し、何も作らず保全も作らない");
    Quiet(h, r, "メール設定なし");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    var t = await h.SeedUser("nodb", 1, admin: true, bootstrap: true);
    h.Env["SEM_AUTH_DATABASE"] = Path.Combine(h.Data, "missing.sqlite");
    var r = await h.Emergency(t.Id);
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=mail-not-configured" && !File.Exists(Path.Combine(h.Data, "missing.sqlite")) && h.Mail.All.Length == 0, "DBが無ければ（メールの有効設定も読めないので）拒否し、DBを新規作成しない");
    Quiet(h, r, "DBなし");
    h.Env["SEM_AUTH_DATABASE"] = h.DbPath;
    using (StorageLease.Acquire(h.Data))
    {
        var busy = await h.Emergency(t.Id);
        Check(busy.Code == 1 && busy.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=storage-not-ready" && await OpCount(h) == 0 && await AuditCount(h) == 0 && h.Mail.All.Length == 0, "アプリ（StorageLease）が動作中なら拒否する");
        Quiet(h, busy, "起動中");
    }
    Check((await h.Emergency(t.Id)).Code == 0, "アプリ停止後は実行できる");
}

// ======================================================================================
// 2. 対象の資格：特権アカウント、または「使える全体管理者が1人だけ」のときのその管理者だけ
// ======================================================================================
await using (var h = await Harness.StartAsync(startHost: false))
{
    var boot = await h.SeedUser("el-boot", 1, admin: true, bootstrap: true);
    var a1 = await h.SeedUser("el-a1", 1, admin: true);
    var a2 = await h.SeedUser("el-a2", 1, admin: true);
    var plain = await h.SeedUser("el-plain", 1);
    var disabledAdmin = await h.SeedUser("el-disabled", 1, admin: true, enabled: false);
    var unconfirmed = await h.SeedUser("el-unconfirmed", 1, admin: true, emailConfirmed: false);
    var pendingBoot = await h.SeedUser("el-pendingboot", 0, bootstrap: true, enabled: false, emailConfirmed: false);
    var bootNoAdmin = await h.SeedUser("el-bootnoadmin", 1, bootstrap: true);
    async Task NotEligible(Seed s, string code, string label)
    {
        var acct = await Acct(h, s.Id); var mails = h.Mail.All.Length;
        var r = await h.Emergency(s.Id);
        Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=" + code && r.Out.Length == 0, $"{label}は拒否（{code}）{r.All}");
        Quiet(h, r, label);
        Check(await OpCount(h) == (label.StartsWith("特権") ? 1 : 0) && h.Mail.All.Length == mails && acct == await Acct(h, s.Id), $"{label}: 何も作らず変えない");
    }
    // 有効な全体管理者が複数（boot・a1・a2）：a1・a2は対象外。
    await NotEligible(a1, "target-not-eligible", "複数の有効な全体管理者がいるときの管理者（a1）");
    await NotEligible(a2, "target-not-eligible", "複数の有効な全体管理者がいるときの管理者（a2）");
    await NotEligible(plain, "target-not-eligible", "一般ユーザー");
    await NotEligible(disabledAdmin, "target-not-eligible", "無効な管理者");
    await NotEligible(unconfirmed, "target-not-eligible", "メール未確認の管理者");
    await NotEligible(pendingBoot, "target-not-eligible", "初期設定が未完了の特権アカウント（無効）");
    await NotEligible(bootNoAdmin, "target-not-eligible", "全体管理者でない特権アカウント");
    var missing = await h.Emergency(Guid.NewGuid().ToString());
    Check(missing.Code == 1 && missing.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=target-not-found" && await OpCount(h) == 0, "存在しない対象は拒否");
    Quiet(h, missing, "存在しない対象");
    // 特権アカウントは（他に有効な管理者がいても）対象にできる。
    var ok = await h.Emergency(boot.Id);
    Check(ok.Code == 0 && (await Op(h, boot.Id)) is { Status: "HostPrepared", RecoveryMode: "HostEmergency" }, $"特権アカウントは対象にできる {ok.All}");
    // 管理者の1人が使えなくなると、残る1人が対象になる（他の管理者は無効→a2だけ…ではなく boot・a2 が有効のまま）。
    await h.Db(d => d.Users.Where(u => u.Id == boot.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, false)));
    await NotEligible(a1, "target-not-eligible", "特権アカウントを無効にしても、有効な管理者がa1・a2の2人のとき");
    await h.Db(d => d.Users.Where(u => u.Id == a2.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.EmailConfirmed, false)));
    var sole = await h.Emergency(a1.Id);
    Check(sole.Code == 0 && (await Op(h, a1.Id)) is { Status: "HostPrepared" }, $"使える全体管理者が1人だけになれば、その管理者は対象にできる {sole.All}");
    Quiet(h, sole, "使える管理者が1人");
    var a1Acct = await Acct(h, a1.Id);
    Check(!(await User(h, a1.Id)).Bootstrap && (await User(h, a1.Id)).IsAdmin && (await User(h, a1.Id)).Enabled, "特権アカウントでない管理者の役割は変えない");
    Check(a1Acct == await Acct(h, a1.Id), "（準備だけではアカウントは変わらない）");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // 管理者が1人だけの配置：その管理者は対象。ほかに一般ユーザーがいても影響しない。
    var only = await h.SeedUser("sole-admin", 2, admin: true);
    await h.SeedUser("sole-plain", 1);
    var r = await h.Emergency(only.Id);
    Check(r.Code == 0, $"管理者が1人だけの配置では対象にできる {r.All}");
}

// ======================================================================================
// 3. 運用者コマンド：正常系（1トランザクションでHostPrepared行と監査。アカウントは何も変わらない）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var t = await h.SeedUser("ok", 2, admin: true, bootstrap: true);
    await Prep(h, t);
    var (session, _) = await h.Login(t);
    Check((await session.Get("/test/business")).Code == 200, "準備前: 通常セッションで業務APIに入れる");
    var acct = await Acct(h, t.Id);
    var r = await h.Emergency(t.Id, Reason);
    Check(r.Code == 0 && r.Err.Length == 0, $"成功 {r.All}");
    var snapshotId = SnapshotOf(r);
    var op = (await Op(h, t.Id))!;
    var backup = await Backup(h, snapshotId);
    Check(r.Out.Trim() == $"SEM_HOST_OPERATOR_OK command=emergency-recovery result=prepared mail=sent userId={t.Id} operation={op.Id} snapshot={snapshotId} backup={backup}", "成功コードは固定語・ID・保全スナップショットID・BackupIdだけ");
    Check(snapshotId.StartsWith("startup-") && File.Exists(Path.Combine(h.Backup, snapshotId, "verified.json")) && File.Exists(Path.Combine(h.Backup, snapshotId, "database.sqlite")), "検証済み保全スナップショット（verified.json）が作られる");
    Hex64(op.BackupId, "BackupIdは64桁の16進");
    Check(op.BackupId == backup, "BackupIdは保全スナップショット（verified.json）のSHA-256");
    Check(op.RecoveryMode == "HostEmergency" && op.ActorType == "HostOperator" && op.ActorId == "host-operator" && op.AdminId is null && op.Status == "HostPrepared" && op.Reason == Reason, "HostEmergency／HostPrepared・ActorType=HostOperator・AdminIdなし・理由");
    var token = TokenFromLastMail(h, t.Email);
    Check(op.TokenHash == Hash("passkey-recovery-email:", token) && op.TokenHash != token, "トークンはハッシュだけ（用途接頭辞付き）");
    Check(op.EmailHash == Hash("passkey-recovery-original:", t.Email.ToUpperInvariant()), "EmailHashは開始時の保存済みメール（正規化）のハッシュ");
    Check(op.ExpiresAt == h.Clock.Unix + 3600 && op.CreatedAt == h.Clock.Unix && op.LastSentAt == h.Clock.Unix && op.RowVersion == 1, "期限（暫定1時間）・作成・送信時刻・RowVersion");
    Check(!op.DisabledForRecovery && op.GrantHash is null && op.CreationChallengeHash is null && op.EmailVerifiedAt is null && op.GrantExpiresAt is null, "確認前: 停止していない・グラントなし");
    Check(op.SecurityStamp == (await User(h, t.Id)).SecurityStamp, "復旧行のstampは準備時点のユーザーのstamp");
    var audits = await Audits(h, t.Id);
    Check(audits.Count == 1 && audits[0].Action == "RecoveryHostPrepared" && audits[0].ActorType == "HostOperator" && audits[0].ActorId == "host-operator" && audits[0].AdminId is null &&
          audits[0].BackupId == backup && audits[0].OperationId == op.Id && audits[0].Reason == Reason && audits[0].At == h.Clock.Unix, "監査 RecoveryHostPrepared（運用者・BackupId・理由）が1件");
    var sent = h.Mail.All.Single(m => m.To == t.Email);
    Check(sent.Body.Contains(h.Origin + "/#/account/recovery?token=" + token) && !sent.Body.Contains(t.Id) && !sent.Body.Contains(Reason) && !sent.Body.Contains(op.Id), "復旧メールは保存済みのメールへ・リンクは設定済みOrigin（要求のHostではない）・ID・理由を含まない");
    Check(sent.MessageId.Length > 0 && h.Mail.All.Length == 1, "送信は1通");
    Quiet(h, r, "正常系");
    // この段階でアカウントは何も変わらない。
    Check(acct == await Acct(h, t.Id), "準備ではアカウントは何も変わらない（旧キー・Enabled・stamp・パスキー追加・メール変更・Push・プロフィール）");
    Check((await session.Get("/test/business")).Code == 200 && (await session.Get("/api/auth/session")).Code == 200, "準備後も旧セッションはそのまま使える");
    // 保全は変更の前に取る＝スナップショットの中にはまだ復旧行が無い。
    await using (var snap = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(Path.Combine(h.Backup, snapshotId, "database.sqlite"))).Options))
        Check(!await snap.PasskeyRecoveryOperations.AnyAsync() && !await snap.PasskeyRecoveryAudits.AnyAsync(), "保全スナップショットは変更の前の状態");
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    // リンクを開いただけ（statusなど）では何も起きない。
    var anon = h.NewClient();
    Check((await anon.Get(R + "status")).Code == 401 && acct == await Acct(h, t.Id) && await OpSum(h, t.Id) == await OpSum(h, t.Id), "確認前（リンクを開いただけ・status）は何も失効しない");
    Check(!(await h.Db(d => d.PasskeyRecoveryAudits.AnyAsync(a => a.Action == "RecoveryHostReset"))), "確認前に失効の監査は無い");
}

// ======================================================================================
// 4. 再実行・再発行・期限切れ・既存の復旧の扱い
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var t = await h.SeedUser("again", 2, admin: true, bootstrap: true);
    await Prep(h, t);
    var re0 = await h.Emergency(t.Id, Reason, "--reissue");
    Check(re0.Code == 1 && re0.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=no-pending" && await OpCount(h) == 0, "進行中が無いのに--reissueは拒否");
    Check((await h.Emergency(t.Id)).Code == 0, "初回");
    var op1 = (await Op(h, t.Id))!; var token1 = TokenFromLastMail(h, t.Email);
    var acct = await Acct(h, t.Id); var sum1 = await OpSum(h, t.Id); var mails = h.Mail.All.Length;
    var r = await h.Emergency(t.Id);
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=pending-exists" && sum1 == await OpSum(h, t.Id) && h.Mail.All.Length == mails && acct == await Acct(h, t.Id), "進行中の再実行（--reissueなし）は拒否し何も変えない");
    Check((await Audits(h, t.Id)).Count == 1, "拒否では監査を増やさない");
    h.Clock.Advance(TimeSpan.FromHours(2));
    Check((await h.Emergency(t.Id)).Err.Contains("reason=pending-exists"), "期限切れの進行中も--reissueなしでは置き換えない（明示を要求）");
    Check((await Confirm(h.NewClient(), token1)).Code == 400 && acct == await Acct(h, t.Id), "期限切れのリンクでは確認できず、アカウントも変わらない");
    // 再発行：同じ行を更新（OperationIdを保つ）、旧トークンは無効、期限を更新、監査が増える。
    var re = await h.Emergency(t.Id, "再発行の理由", "--reissue");
    Check(re.Code == 0 && re.Out.Contains("result=reissued mail=sent userId=" + t.Id), $"--reissueで再発行 {re.All}");
    var op2 = (await Op(h, t.Id))!; var token2 = TokenFromLastMail(h, t.Email);
    Check(op2.Id == op1.Id && await OpCount(h) == 1 && op2.RowVersion == op1.RowVersion + 1 && op2.Status == "HostPrepared" && op2.TokenHash == Hash("passkey-recovery-email:", token2) && op2.TokenHash != op1.TokenHash && token2 != token1, "同じ復旧行を更新（OperationIdを保つ）・新しいトークン");
    Check(op2.ExpiresAt == h.Clock.Unix + 3600 && op2.CreatedAt == h.Clock.Unix && op2.Reason == "再発行の理由" && op2.BackupId != op1.BackupId && op2.BackupId == await Backup(h, SnapshotOf(re)), "期限・理由・BackupId（新しい保全スナップショット）を更新");
    Check((await Audits(h, t.Id)).Count(a => a.Action == "RecoveryHostPrepared") == 2 && acct == await Acct(h, t.Id), "準備の監査は再発行ごとに1件増える・アカウントは変わらない");
    var old = await Confirm(h.NewClient(), token1); bodies.Add(old.Body);
    Check(old.Code == 400 && old.Body.Contains(Uniform) && acct == await Acct(h, t.Id), "旧トークンは無効（同一の固定文）・アカウントは変わらない");
    var again = await h.Emergency(t.Id, Reason, "--reissue");
    Check(again.Code == 0, "再発行は繰り返せる");
    var token3 = TokenFromLastMail(h, t.Email);
    Check((await Confirm(h.NewClient(), token2)).Code == 400, "2回目のトークンも無効");
    // 完了済みの復旧の後は、再び準備できる（--reissueは不要）。
    var x = new Ctx(h, t, token3, h.NewClient());
    Check((await Full(x, "newcred-again")).Code == 200 && (await Op(h, t.Id))!.Status == "Completed", "完了");
    var next = await h.Emergency(t.Id);
    var op3 = (await Op(h, t.Id))!;
    Check(next.Code == 0 && op3.Id == op1.Id && op3.Status == "HostPrepared" && op3.GrantHash is null && op3.EmailVerifiedAt is null && !op3.DisabledForRecovery, "完了済みの行は--reissueなしで新しい準備に使える（同じ行を更新）");
    Check((await h.Emergency(t.Id, Reason, "--reissue")).Code == 0 && (await Audits(h, t.Id)).Count(a => a.Action == "RecoveryHostPrepared") == 5, "再び再発行できる");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // 管理者起点の復旧が進行中の対象は、--reissueでも置き換えない（安全側）。終わった行（取消済み）は使える。
    var t = await h.SeedUser("adminrow", 1, admin: true, bootstrap: true);
    var admin = await h.SeedUser("adminrow-admin", 1, admin: true);
    await h.Db(async d =>
    {
        d.PasskeyRecoveryOperations.Add(new PasskeyRecoveryOperation
        {
            UserId = t.Id, AdminId = admin.Id, RecoveryMode = "Administrator", ActorType = "Administrator", ActorId = admin.Id, Reason = "abc", Status = "Pending", EmailHash = new string('1', 64),
            SecurityStamp = "s", TokenHash = new string('2', 64), CreatedAt = h.Clock.Unix, ExpiresAt = h.Clock.Unix + 900, DisabledForRecovery = true
        });
        await d.SaveChangesAsync();
    });
    var sum = await OpSum(h, t.Id); var acct = await Acct(h, t.Id);
    foreach (var extra in new string[][] { [], ["--reissue"] })
    {
        var r = await h.Emergency(t.Id, Reason, extra);
        Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=admin-recovery-in-progress" && sum == await OpSum(h, t.Id) && acct == await Acct(h, t.Id) && await AuditCount(h) == 0, $"管理者起点の進行中の復旧は置き換えない（{string.Join(' ', extra)}）");
    }
    await h.Db(d => d.PasskeyRecoveryOperations.Where(o => o.UserId == t.Id).ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "Cancelled")));
    var ok = await h.Emergency(t.Id);
    var row = (await Op(h, t.Id))!;
    Check(ok.Code == 0 && row.RecoveryMode == "HostEmergency" && row.ActorType == "HostOperator" && row.AdminId is null && row.Status == "HostPrepared" && await OpCount(h) == 1, "管理者起点の取消済みの行は、同じ行をホスト運用者起点へ更新して使える");
}

// ======================================================================================
// 5. メール送信の失敗：準備済み・送信失敗を区別（終了コード2）
// ======================================================================================
await using (var h = await Harness.StartAsync(startHost: false))
{
    var t = await h.SeedUser("mailfail", 1, admin: true, bootstrap: true);
    var acct = await Acct(h, t.Id);
    h.Mail.Throw = true; // 例外本文へ宛先・本文が入っても、出力へ漏れないこと
    var r = await h.Emergency(t.Id);
    var op = (await Op(h, t.Id))!;
    Check(r.Code == 2 && r.Out.Length == 0 && r.Err.Trim().StartsWith("SEM_HOST_OPERATOR_PARTIAL command=emergency-recovery result=prepared mail=failed userId=" + t.Id + " operation=" + op.Id + " snapshot=startup-") && r.Err.Contains("next=reissue"), $"送信失敗は「準備済み・送信失敗」（成功コードにしない）{r.All}");
    Quiet(h, r, "送信失敗（例外）");
    Check(op.Status == "HostPrepared" && (await Audits(h, t.Id)).Count == 1 && acct == await Acct(h, t.Id), "送信に失敗しても準備済みの状態は残る（コミット後に送信）・アカウントは変わらない");
    h.Mail.Throw = false; h.Mail.Outcome = EmailSendOutcome.PermanentFailure;
    var rej = await h.Emergency(t.Id, Reason, "--reissue");
    Check(rej.Code == 2 && rej.Err.Contains("result=reissued mail=failed"), "配送が拒否されたときも区別する");
    Quiet(h, rej, "送信拒否");
    h.Mail.Outcome = EmailSendOutcome.Accepted;
    var ok = await h.Emergency(t.Id, Reason, "--reissue");
    Check(ok.Code == 0 && ok.Out.Contains("result=reissued mail=sent") && await OpCount(h) == 1, "--reissueで届け直せる");
    Quiet(h, ok, "再発行");
}

// ======================================================================================
// 6. 運用者側の途中失敗は全体を巻き戻す（トリガー注入）
//    注意: トリガーを足したDBはSqliteStorageInitializerの厳密なschema照合で（保全コピー上でも）拒否されるため、コマンド経由ではなく
//    コマンドが呼ぶ同じ1つのトランザクション（HostEmergencyOperator）を直接呼ぶ。
// ======================================================================================
await using (var h = await Harness.StartAsync(startHost: false))
{
    var t = await h.SeedUser("rb", 2, admin: true, bootstrap: true);
    await Prep(h, t);
    var backupId = new string('a', 64);
    async Task<HostEmergencyIssue> Issue(bool reissue)
    {
        using var scope = h.Svc.CreateScope();
        return await new HostEmergencyOperator(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), h.Clock, new HostEmergencyRecoveryOptions()).IssueAsync(t.Id, Reason, backupId, reissue, default);
    }
    var acct = await Acct(h, t.Id);
    var triggers = new Dictionary<string, string>
    {
        ["fail_audit"] = "CREATE TRIGGER fail_audit BEFORE INSERT ON PasskeyRecoveryAudits BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_op"] = "CREATE TRIGGER fail_op BEFORE INSERT ON PasskeyRecoveryOperations BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;"
    };
    foreach (var (name, sql) in triggers)
    {
        await Trigger(h, name, sql);
        var r = await Issue(false);
        Check(r.Result == HostEmergencyIssueResult.Failed && r.Token is null && r.OperationId is null && r.Address is null, $"途中の失敗（{name}）は固定の失敗結果（トークン・宛先を返さない）");
        Check(await OpCount(h) == 0 && await AuditCount(h) == 0 && acct == await Acct(h, t.Id), $"途中の失敗（{name}）で全体を巻き戻す（復旧行・監査が残らず、アカウントも変わらない）");
        await Drop(h, name);
    }
    var okIssue = await Issue(false);
    Check(okIssue.Result == HostEmergencyIssueResult.Prepared && okIssue.Token is not null && okIssue.Address == t.Email && await OpCount(h) == 1, "巻き戻した後は実行できる");
    // 再発行の途中失敗：旧状態（旧トークン・期限・BackupId・監査数）が元のまま。
    var sum = await OpSum(h, t.Id);
    foreach (var (name, sql) in new Dictionary<string, string>
    {
        ["fail_audit"] = triggers["fail_audit"],
        ["fail_update"] = "CREATE TRIGGER fail_update BEFORE UPDATE ON PasskeyRecoveryOperations BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;"
    })
    {
        await Trigger(h, name, sql);
        var re = await Issue(true);
        Check(re.Result == HostEmergencyIssueResult.Failed && sum == await OpSum(h, t.Id) && (await Audits(h, t.Id)).Count == 1 && acct == await Acct(h, t.Id), $"再発行の途中失敗（{name}）でも旧トークン・期限・BackupId・監査が元のまま");
        await Drop(h, name);
    }
    // 結果の種別（直接呼び出し）。
    Check((await Issue(false)).Result == HostEmergencyIssueResult.PendingExists && (await Issue(true)).Result == HostEmergencyIssueResult.Reissued, "進行中は拒否・--reissueで再発行（直接呼び出しでも同じ）");
}

// ======================================================================================
// 7. 運用者側の同時実行：準備は1件だけ（複数ラウンド）
// ======================================================================================
for (var round = 1; round <= 3; round++)
{
    await using var h = await Harness.StartAsync(startHost: false);
    var t = await h.SeedUser($"race-c{round}", 1, admin: true, bootstrap: true);
    var cmds = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => h.Emergency(t.Id)));
    Check(cmds.Count(c => c.Code == 0) == 1 && await OpCount(h) == 1 && (await Audits(h, t.Id)).Count == 1, $"同時の運用者コマンド（ラウンド{round}）の成功は1件: {string.Join(",", cmds.Select(c => c.Code))}");
    await using var g = await Harness.StartAsync(startHost: false);
    var u = await g.SeedUser($"race-s{round}", 1, admin: true, bootstrap: true);
    var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
    {
        using var scope = g.Svc.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await new HostEmergencyOperator(db, g.Clock, new HostEmergencyRecoveryOptions()).IssueAsync(u.Id, Reason, new string('b', 64), false, default);
    })).ToList();
    var issued = await Task.WhenAll(tasks);
    Check(issued.Count(i => i.Result == HostEmergencyIssueResult.Prepared) == 1 && issued.Count(i => i.Result == HostEmergencyIssueResult.PendingExists) == 3 && await OpCount(g) == 1 && (await Audits(g, u.Id)).Count == 1, $"同時のIssue（ラウンド{round}）の成功は1件: {string.Join(",", issued.Select(i => i.Result))}");
}

// ======================================================================================
// 8. 本人の完了：HostPreparedのconfirmで同じトランザクションで全失効 → options → complete → 新しいキーでログイン
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Issued(h, "flow");
    var t = x.S;
    var (oldSession, _) = await h.Login(t);
    var ops0 = (await Op(h, t.Id))!;
    var before = await User(h, t.Id);
    var oldKeys = await h.KeyCredentialIds(t.Id);
    Check(oldKeys.Length == 2 && (await oldSession.Get("/test/business")).Code == 200, "確認前: 旧キー2本・旧セッションが有効");
    // 確認（confirm）
    var c = await Confirm(x.U, x.Token); bodies.Add(c.Body);
    Check(c.Code == 200 && c.Json().GetProperty("stage").GetString() == "passkey-pending", $"confirm {c.Code} {c.Body}");
    Check(x.U.HasCookie("__Host-SEM-Recovery") && !x.U.HasCookie("__Host-SEM-Auth") && !SetCookies(c).Any(s => s.Contains("SEM-Auth") || s.Contains("Identity.Application")), "発行するのは限定Cookieだけ（ログインCookieは発行しない）");
    var u1 = await User(h, t.Id); var op = (await Op(h, t.Id))!;
    Check(!u1.Enabled && u1.EmailConfirmed && u1.SecurityStamp != before.SecurityStamp && u1.IsAdmin && u1.Bootstrap && u1.Email == before.Email && u1.DisplayName == before.DisplayName && u1.Id == t.Id, "確認で停止（Enabled=0）・新しいstamp・メール確認済みのまま・IsAdmin／Bootstrap／メール／表示名は保持");
    Check(await KeyCount(h, t.Id) == 0, "確認と同時に旧キーをすべて削除");
    Check((await h.Db(d => d.PasskeyAdditions.CountAsync(a => a.UserId == t.Id && !a.Cancelled && a.CompletedAt == null))) == 0 &&
          (await h.Db(d => d.PasskeyDeletionProofs.CountAsync(p => p.UserId == t.Id && p.ConsumedAt == null))) == 0 &&
          (await h.Db(d => d.EmailChangeOperations.CountAsync(o => o.UserId == t.Id && o.Status == "Pending"))) == 0 &&
          (await h.Db(d => d.EmailChangeOperations.CountAsync(o => o.UserId == t.Id && o.Status == "Invalidated" && o.TokenHash == null && o.ProtectedTargetEmail == ""))) == 1 &&
          (await h.Db(d => d.PushDevices.CountAsync(p => p.UserId == t.Id))) == 0, "パスキー追加・削除証明・メール変更の失効・Push紐付けの削除");
    Check(await h.Db(d => d.UserProfiles.CountAsync(p => p.UserId == t.Id && p.CallName == "合成さん" && p.Reading == "ごうせい")) == 1, "業務データ（プロフィール）は保持");
    Check(op.Id == ops0.Id && op.Status == "EmailConfirmed" && op.TokenHash is null && op.DisabledForRecovery && op.GrantHash is { Length: 64 } && op.EmailVerifiedAt == h.Clock.Unix && op.GrantExpiresAt == h.Clock.Unix + 600 &&
          op.SecurityStamp == u1.SecurityStamp && op.RowVersion == ops0.RowVersion + 1 && op.BackupId == ops0.BackupId && op.RecoveryMode == "HostEmergency", "復旧行: EmailConfirmed・トークン消費・グラント（確認+10分）・停止・stamp・BackupId保持");
    var au = await Audits(h, t.Id);
    Check(au.Select(a => a.Action).OrderBy(a => a).SequenceEqual(["RecoveryEmailConfirmed", "RecoveryHostPrepared", "RecoveryHostReset"]) &&
          au.All(a => a.ActorType == "HostOperator" && a.ActorId == "host-operator" && a.AdminId is null && a.BackupId == ops0.BackupId && a.OperationId == op.Id && a.Reason == Reason), "監査: RecoveryHostPrepared・RecoveryHostReset・RecoveryEmailConfirmed（運用者・BackupId・理由）");
    Check((await oldSession.Get("/test/business")).Code == 401 && (await oldSession.Get("/api/auth/session")).Code == 401, "旧セッションは確認の時点で使えなくなる");
    // 限定Cookieは他へ入れない
    Check((await x.U.Get("/api/auth/session")).Code == 401 && (await x.U.Get("/test/business")).Code == 401, "限定Cookieでは/api/auth/sessionも業務APIにも入れない");
    Check((await x.U.Get("/api/account/passkeys/state")).Code == 401 && (await x.U.Get("/api/account/email/state")).Code == 401 && (await x.U.Get("/api/join/status")).Code == 401 && (await x.U.Get("/api/setup/status")).Code is 401 or 403 && (await x.U.Get(Base + "state")).Code == 401,
        "限定Cookieではパスキー追加・メール変更・招待登録・特権初期設定・管理者の復旧にも入れない");
    Check(!(await h.NewClient().Get($"/test/can-sign-in/{t.Id}")).Json().GetProperty("can").GetBoolean(), "完了前は通常ログインできない（停止中）");
    var st = await x.U.Get(R + "status");
    Check(st.Code == 200 && st.Json().GetProperty("stage").GetString() == "passkey-pending" && !st.Body.Contains(t.Email) && !st.Body.Contains(t.Id), "status: 段階・表示名・期限だけ");
    // options → complete
    var o = await Options(x.U);
    Check(o.Resp.Code == 200 && (await Op(h, t.Id))!.CreationChallengeHash == Hash(PasskeyRecoveryCompletionService.CreationPurpose, o.Challenge), "passkey-options: challengeは用途付きハッシュで保存");
    collected.Add("newcred-flow");
    var done = await CompleteWith(x.U, o.Options, "newcred-flow"); bodies.Add(done.Body);
    Check(done.Code == 200, $"complete {done.Code} {done.Body}");
    var u2 = await User(h, t.Id); var op2 = (await Op(h, t.Id))!;
    Check(u2.Enabled && u2.EmailConfirmed && u2.IsAdmin && u2.Bootstrap && u2.Id == t.Id && u2.Email == before.Email && u2.SecurityStamp != u1.SecurityStamp, "完了で再有効化（Enabled=1）・IsAdmin／Bootstrap／IDを保持・新しいstamp");
    Check(await KeyCount(h, t.Id) == 1 && (await h.KeyCredentialIds(t.Id)).Single() == WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("newcred-flow")) && !oldKeys.AsEnumerable().Contains((await h.KeyCredentialIds(t.Id)).Single()), "新しいキーだけが保存される（旧キーは戻らない）");
    Check(op2.Status == "Completed" && !op2.DisabledForRecovery && op2.GrantHash is null && op2.TokenHash is null && op2.CreationChallengeHash is null, "復旧行: Completed・グラント／トークン／challengeを消去");
    var au2 = await Audits(h, t.Id);
    Check(au2.Count == 4 && au2.Count(a => a.Action == "RecoveryCompleted" && a.ActorType == "HostOperator" && a.BackupId == ops0.BackupId && a.AdminId is null) == 1, "監査 RecoveryCompleted（HostOperator・BackupId）");
    Check(!x.U.HasCookie("__Host-SEM-Auth") && !x.U.HasCookie("__Host-SEM-Recovery") && !SetCookies(done).Any(s => s.Contains("SEM-Auth") || s.Contains("Identity.Application") && !s.Contains("expires=Thu, 01 Jan 1970")), "完了でログインCookieを発行せず、限定Cookieは削除する");
    Check((await x.U.Get(R + "status")).Code == 401 && (await x.U.Post(R + "complete", new { credential = Cred.Attestation(o.Options, "newcred-flow-again") })).Code == 401 && (await Confirm(h.NewClient(), x.Token)).Code == 400, "完了後はstatus・complete・confirmを再利用できない");
    // 新しいキーのユーザーで通常セッションに入れる（実キーでのログインはPR④の仮想認証器のブラウザー検査）。
    Check((await h.NewClient().Get($"/test/can-sign-in/{t.Id}")).Json().GetProperty("can").GetBoolean(), "完了後は通常ログインできる状態（CanSignIn）");
    var (nc, _) = await h.Login(new Seed(t.Id, t.Email, t.Tag, 1));
    var sess = await nc.Get("/api/auth/session");
    Check(sess.Code == 200 && sess.Json().GetProperty("id").GetString() == t.Id && sess.Json().GetProperty("isAdmin").GetBoolean() && (await nc.Get("/test/business")).Code == 200, "復旧後は通常セッションで業務APIに入れる（IDと役割を保持）");
    Check((await oldSession.Get("/api/auth/session")).Code == 401, "復旧前の旧セッションは使えないまま");
    var completed = h.Mail.All.Where(m => m.To == t.Email && m.Subject.Contains("復旧が完了")).ToList();
    Check(completed.Count == 1 && !completed[0].Body.Contains("token=") && !completed[0].Body.Contains(h.Origin), "完了通知は保存済みアドレスへ・リンクなし");
}

// ======================================================================================
// 9. 確認の拒否：誤り・再使用・期限切れ・他用途・別の状態は同一の固定文。アカウントは壊れない
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var shapes = new HashSet<string>();
    async Task Reject(Client c, string token, string label)
    {
        var r = await Confirm(c, token); bodies.Add(r.Body); shapes.Add(r.Code + "|" + r.Body);
        Check(r.Code == 400 && r.Body.Contains(Uniform) && !c.HasCookie("__Host-SEM-Recovery"), label + "は拒否（限定Cookieも出さない）");
    }
    var baseline = await Confirm(h.NewClient(), "random-" + Guid.NewGuid().ToString("N")); shapes.Add(baseline.Code + "|" + baseline.Body);
    Check(baseline.Code == 400, "誤ったトークンは400");
    // 再使用
    var a = await Issued(h, "tk-a");
    Check((await Confirm(a.U, a.Token)).Code == 200, "確認");
    await Reject(h.NewClient(), a.Token, "使用済みのトークン（再使用）");
    // 期限切れ（リンク1時間）
    var b = await Issued(h, "tk-b");
    var acctB = await Acct(h, b.S.Id);
    h.Clock.Advance(TimeSpan.FromMinutes(61));
    await Reject(h.NewClient(), b.Token, "期限切れ");
    Check(acctB == await Acct(h, b.S.Id) && (await Op(h, b.S.Id))!.Status == "HostPrepared", "期限切れの確認ではアカウントも復旧行も変わらない");
    // 他用途のトークンの流用：別の用途接頭辞のハッシュを持つ行は復旧のconfirmでは見つからない
    var c = await Issued(h, "tk-c");
    var foreign = "foreign-token-" + Guid.NewGuid().ToString("N"); collected.Add(foreign);
    foreach (var purpose in new[] { PrivilegedSetupService.TokenPurpose, PrivilegedSetupService.GrantPurpose, JoinService.EmailPurpose, EmailChangeService.TokenPurpose, AccountPasskeyService.EmailTokenPurpose, PasskeyRecoveryCompletionService.GrantPurpose })
    {
        await h.Db(d => d.PasskeyRecoveryOperations.Where(o => o.UserId == c.S.Id).ExecuteUpdateAsync(u => u.SetProperty(o => o.TokenHash, (string?)Hash(purpose, foreign))));
        await Reject(h.NewClient(), foreign, $"他用途（{purpose}）のトークン");
    }
    await h.Db(d => d.PasskeyRecoveryOperations.Where(o => o.UserId == c.S.Id).ExecuteUpdateAsync(u => u.SetProperty(o => o.TokenHash, (string?)HostEmergencyRecovery.TokenHash(c.Token))));
    // 他フローのトークンを復旧のconfirmへ・復旧トークンを他フローへ流用しても消費されない
    var join = await h.NewClient().Post("/api/join/confirm", new { token = c.Token });
    var setup = await h.NewClient().Post("/api/setup/confirm", new { token = c.Token });
    Check(join.Code == 400 && setup.Code == 400 && (await Op(h, c.S.Id))!.Status == "HostPrepared", "復旧のトークンを招待登録・特権初期設定のconfirmへ流用しても拒否され、復旧は消費されない");
    // 状態の食い違い：Administrator行でHostPrepared（運用者が作ったものではない）／ホスト行でもBackupIdなし等はあり得ない（CHECK）が、モードの食い違いは拒否
    var d = await Issued(h, "tk-d");
    await h.Db(db => db.Database.ExecuteSqlRawAsync("UPDATE PasskeyRecoveryOperations SET RecoveryMode='Administrator', ActorType='Administrator', AdminId={0}, ActorId={0}, BackupId=NULL WHERE UserId={1}", d.S.Id, d.S.Id));
    await Reject(h.NewClient(), d.Token, "Administrator行にHostPreparedの状態を持つ行");
    // 空・長すぎ・制御文字は400（本文は同じ固定文）
    Check((await Confirm(h.NewClient(), " ")).Code == 400 && (await Confirm(h.NewClient(), new string('x', 200))).Code == 400, "空・長すぎるトークンは400");
    var oneShape = shapes.Count == 1;
    Check(oneShape, $"拒否の応答（状態コード・本文）は理由によらず同一: {shapes.Count}種類");
    Check(!(await h.Db(db => db.PasskeyRecoveryAudits.AnyAsync(x => x.Action == "RecoveryHostReset" && x.TargetUserId != a.S.Id))), "拒否では失効の監査を書かない");
}

// ======================================================================================
// 10. 確認時の再照合：メール変更・stamp更新・準備後の状態の変化があれば拒否（アカウントは壊れない）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var a = await Issued(h, "chg-mail");
    var acct = await Acct(h, a.S.Id); var sum = await OpSum(h, a.S.Id);
    var newMail = Harness.NewAddress("chg");
    await h.Db(d => d.Users.Where(u => u.Id == a.S.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Email, newMail).SetProperty(x => x.NormalizedEmail, newMail.ToUpperInvariant())));
    var acctA = await Acct(h, a.S.Id);
    Check((await Confirm(a.U, a.Token)).Code == 400 && !a.U.HasCookie("__Host-SEM-Recovery") && acctA == await Acct(h, a.S.Id) && sum == await OpSum(h, a.S.Id), "確認時に保存済みメールが準備時と違えば拒否（限定Cookieも出さず、キー・Enabled・stampはそのまま）");
    var b = await Issued(h, "chg-stamp");
    await h.Db(d => d.Users.Where(u => u.Id == b.S.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, Guid.NewGuid().ToString("N"))));
    var acctB = await Acct(h, b.S.Id);
    Check((await Confirm(b.U, b.Token)).Code == 400 && !b.U.HasCookie("__Host-SEM-Recovery") && acctB == await Acct(h, b.S.Id) && await KeyCount(h, b.S.Id) == 2, "確認時にstampが更新されていれば拒否（旧キーは残る）");
    var c = await Issued(h, "chg-disabled");
    await h.Db(d => d.Users.Where(u => u.Id == c.S.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, false)));
    var acctC = await Acct(h, c.S.Id);
    Check((await Confirm(c.U, c.Token)).Code == 400 && acctC == await Acct(h, c.S.Id), "準備後に別の理由で停止されたアカウントは確認できない（停止の理由を上書きしない）");
    var d2 = await Issued(h, "chg-unconfirmed");
    await h.Db(d => d.Users.Where(u => u.Id == d2.S.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.EmailConfirmed, false)));
    var acctD = await Acct(h, d2.S.Id);
    Check((await Confirm(d2.U, d2.Token)).Code == 400 && acctD == await Acct(h, d2.S.Id), "メール確認済みでなくなったアカウントは確認できない");
    // 確認後のメール変更・stamp更新：別のメールアドレスでは完了できない
    var e = await Issued(h, "chg-after");
    Check((await Confirm(e.U, e.Token)).Code == 200, "確認");
    var o = await Options(e.U); Check(o.Resp.Code == 200, "options");
    var other = Harness.NewAddress("after");
    await h.Db(d => d.Users.Where(u => u.Id == e.S.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Email, other).SetProperty(x => x.NormalizedEmail, other.ToUpperInvariant())));
    Check((await e.U.Get(R + "status")).Code == 401 && (await CompleteWith(e.U, o.Options, "after-mail")).Code == 401 && !(await User(h, e.S.Id)).Enabled && await KeyCount(h, e.S.Id) == 0, "確認後に保存済みメールが変わっても（別のメールアドレスでは）完了できない");
    var f = await Issued(h, "chg-extra");
    var extra = await f.U.Post(R + "confirm", new { token = f.Token, email = Harness.NewAddress("extra") });
    Check(extra.Code == 400 && !f.U.HasCookie("__Host-SEM-Recovery") && (await Op(h, f.S.Id))!.Status == "HostPrepared" && await KeyCount(h, f.S.Id) == 2, "別のメールアドレスを送っても受け付けない（余分な項目）・トークンを消費しない");
    // 通常セッション中の利用者・登録用Cookieでは使えない（トークンは消費されない）
    var g = await Issued(h, "excl");
    var other2 = await h.SeedUser("excl-other", 1); var (oc, _) = await h.Login(other2);
    var acctG = await Acct(h, g.S.Id);
    Check((await Confirm(oc, g.Token)).Code == 403 && (await oc.Get(R + "status")).Code == 403 && (await oc.Post(R + "passkey-options", new { })).Code == 403, "通常セッション中の利用者は復旧APIを使えない（403）");
    var enr = h.NewClient();
    Check((await enr.Get($"/test/enrollment-cookie/{other2.Id}")).Code == 200 && (await Confirm(enr, g.Token)).Code == 403, "登録用Cookieでは復旧APIを使えない（403）");
    Check(acctG == await Acct(h, g.S.Id) && (await Op(h, g.S.Id))!.Status == "HostPrepared" && (await Confirm(g.U, g.Token)).Code == 200, "拒否した操作はトークンを消費せず何も変えない・その後の確認は成功");
    // 対象の本人のログイン中のセッションでも、確認はログアウトしてから
    var hh = await Issued(h, "self-session");
    var (selfSession, _) = await h.Login(hh.S);
    Check((await Confirm(selfSession, hh.Token)).Code == 403 && (await Op(h, hh.S.Id))!.Status == "HostPrepared", "対象の本人が通常セッション中でも、ログアウトしてから操作する（403）");
}

// ======================================================================================
// 11. confirmの途中失敗は全体を巻き戻す（トリガー注入）。旧キー・Enabled・stampが元のまま。トークンも消費されない
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Issued(h, "rbc");
    var acct = await Acct(h, x.S.Id); var sum = await OpSum(h, x.S.Id); var audits = await AuditCount(h);
    var triggers = new Dictionary<string, string>
    {
        ["fail_push"] = "CREATE TRIGGER fail_push BEFORE DELETE ON PushDevices BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_proof"] = "CREATE TRIGGER fail_proof BEFORE UPDATE ON PasskeyDeletionProofs BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_email"] = "CREATE TRIGGER fail_email BEFORE UPDATE ON EmailChangeOperations BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_reset_audit"] = "CREATE TRIGGER fail_reset_audit BEFORE INSERT ON PasskeyRecoveryAudits WHEN NEW.Action='RecoveryHostReset' BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_confirm_audit"] = "CREATE TRIGGER fail_confirm_audit BEFORE INSERT ON PasskeyRecoveryAudits WHEN NEW.Action='RecoveryEmailConfirmed' BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_user"] = "CREATE TRIGGER fail_user BEFORE UPDATE ON AspNetUsers WHEN NEW.Enabled=0 AND OLD.Enabled=1 BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_keys"] = "CREATE TRIGGER fail_keys BEFORE DELETE ON AspNetUserPasskeys BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["ignore_user"] = "CREATE TRIGGER ignore_user BEFORE UPDATE ON AspNetUsers WHEN NEW.Enabled=0 AND OLD.Enabled=1 BEGIN SELECT RAISE(IGNORE); END;"
    };
    foreach (var (name, sql) in triggers)
    {
        await Trigger(h, name, sql);
        var r = await Confirm(x.U, x.Token); bodies.Add(r.Body);
        Check(r.Code == 400 && r.Body.Contains(Uniform) && !x.U.HasCookie("__Host-SEM-Recovery"), $"途中の失敗（{name}）は固定文の拒否（限定Cookieなし）");
        Check(acct == await Acct(h, x.S.Id) && sum == await OpSum(h, x.S.Id) && await AuditCount(h) == audits && await KeyCount(h, x.S.Id) == 2 && (await User(h, x.S.Id)).Enabled, $"途中の失敗（{name}）で全体を巻き戻す（旧キー・Enabled・stamp・他フロー・Push・復旧行・監査が元のまま。トークンも未消費）");
        await Drop(h, name);
    }
    var ok = await Confirm(x.U, x.Token);
    Check(ok.Code == 200 && !(await User(h, x.S.Id)).Enabled && await KeyCount(h, x.S.Id) == 0, "巻き戻した後は同じトークンで確認できる");
}

// ======================================================================================
// 12. 同時のconfirm：成功は1件だけ（複数ラウンド）
// ======================================================================================
for (var round = 1; round <= 3; round++)
{
    await using var h = await Harness.StartAsync();
    var x = await Issued(h, $"race-confirm-{round}");
    var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(async () => { var c = h.NewClient(); var r = await Confirm(c, x.Token); return (r.Code, Cookie: c.HasCookie("__Host-SEM-Recovery")); })));
    Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 400) == 4 && results.Count(r => r.Cookie) == 1, $"同時のconfirm（ラウンド{round}）の成功は1件: {string.Join(",", results.Select(r => r.Code))}");
    var au = await Audits(h, x.S.Id);
    Check(au.Count(a => a.Action == "RecoveryHostReset") == 1 && au.Count(a => a.Action == "RecoveryEmailConfirmed") == 1 && !(await User(h, x.S.Id)).Enabled && await KeyCount(h, x.S.Id) == 0, $"同時のconfirm（ラウンド{round}）: 失効と監査は1回だけ");
    Check(await OpCount(h) == 1, "復旧行は1行");
}
await using (var h = await Harness.StartAsync())
{
    for (var round = 1; round <= 3; round++)
    {
        var x = await Issued(h, $"race-complete-{round}");
        Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
        var o = await Options(x.U);
        var credential = Cred.Attestation(o.Options, $"newcred-race-{round}"); collected.Add($"newcred-race-{round}");
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => x.U.Clone()).Select(c => c.Post(R + "complete", new { credential })));
        Check(results.Count(r => r.Code == 200) == 1 && await KeyCount(h, x.S.Id) == 1 && (await User(h, x.S.Id)).Enabled, $"同時のcomplete（ラウンド{round}）の成功は1件: {string.Join(",", results.Select(r => r.Code))}");
    }
}

// ======================================================================================
// 13. 失敗の永続と運用者の再開：失敗が上限でExpired → 運用者が--reissueで再開（停止中のアカウントは使える管理者が他にいないときだけ）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Issued(h, "restart", bootstrap: false);
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認（唯一の管理者を停止）");
    h.Enroll.NotUserVerified = true;
    for (var i = 0; i < 5; i++)
    {
        var o = await Options(x.U);
        if (o.Resp.Code != 200) break;
        var r = await CompleteWith(x.U, o.Options, "newcred-uv-" + i); bodies.Add(r.Body);
        Check(r.Code == 400, $"UVなしの登録は拒否（{i + 1}回目）");
    }
    h.Enroll.NotUserVerified = false;
    var op = (await Op(h, x.S.Id))!;
    Check(op.Status == "Expired" && op.TokenHash is null && op.GrantHash is null && !(await User(h, x.S.Id)).Enabled && await KeyCount(h, x.S.Id) == 0, "失敗が上限に達すると復旧行はExpired・アカウントは停止のまま（運用者が再開する）");
    var denied = await h.Emergency(x.S.Id);
    Check(denied.Code == 1 && denied.Err.Contains("reason=pending-exists"), "停止中・Expiredの行は--reissueなしでは再開しない");
    var re = await h.Emergency(x.S.Id, Reason, "--reissue");
    Check(re.Code == 0 && re.Out.Contains("result=reissued") && (await Op(h, x.S.Id))!.Status == "HostPrepared" && (await Op(h, x.S.Id))!.DisabledForRecovery && !(await User(h, x.S.Id)).Enabled, $"運用者が--reissueで再開（停止中のアカウント・使える管理者が他にいない）{re.All}");
    var token = TokenFromLastMail(h, x.S.Email);
    var x2 = new Ctx(h, x.S, token, h.NewClient());
    var r2 = await Full(x2, "newcred-restart");
    Check(r2.Code == 200 && (await User(h, x.S.Id)).Enabled && await KeyCount(h, x.S.Id) == 1 && (await Op(h, x.S.Id))!.Status == "Completed", "再開した復旧を完了できる（再確認で失効を繰り返しても壊れない）");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    var a = await h.SeedUser("rs-a", 1, admin: true);
    var r = await h.Emergency(a.Id);
    Check(r.Code == 0, "唯一の管理者を準備");
    var b = await h.SeedUser("rs-b", 1, admin: true); // 準備後にもう1人の管理者が増えた
    await h.Db(d => d.Users.Where(u => u.Id == a.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, false)));
    await h.Db(d => d.PasskeyRecoveryOperations.Where(o => o.UserId == a.Id).ExecuteUpdateAsync(u => u.SetProperty(o => o.DisabledForRecovery, true).SetProperty(o => o.Status, "EmailConfirmed")));
    var re = await h.Emergency(a.Id, Reason, "--reissue");
    Check(re.Code == 1 && re.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=target-not-eligible", "使える全体管理者が他にいる（停止中の非特権の管理者の再開）は対象外");
}

// ======================================================================================
// 14. 完了の拒否：UVなし・UserEntity不一致・Credential ID衝突でもアカウントは停止のまま
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Issued(h, "cmp");
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
    var o = await Options(x.U);
    h.Enroll.WrongUser = true;
    Check((await CompleteWith(x.U, o.Options, "newcred-wrong")).Code == 400 && !(await User(h, x.S.Id)).Enabled && await KeyCount(h, x.S.Id) == 0, "UserEntityが本人でなければ拒否（停止のまま・キーなし）");
    h.Enroll.WrongUser = false;
    var o2 = await Options(x.U);
    var other = await h.SeedUser("cmp-other", 1);
    var clash = await CompleteWith(x.U, o2.Options, other.Key(1));
    Check(clash.Code == 400 && !(await User(h, x.S.Id)).Enabled && await KeyCount(h, x.S.Id) == 0 && await KeyCount(h, other.Id) == 1 && (await Op(h, x.S.Id))!.Status == "EmailConfirmed", "既存のCredential IDと衝突すれば拒否（他人のキーは触れず、全体を巻き戻す）");
    var o3 = await Options(x.U);
    collected.Add("newcred-cmp");
    Check((await CompleteWith(x.U, o3.Options, "newcred-cmp")).Code == 200 && (await User(h, x.S.Id)).Enabled, "正しい登録は完了できる");
}

// ======================================================================================
// 15. 平文・秘密がDB・応答・ログ・コマンド出力に無い
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var cmdOutputs = new List<CmdResult>();
    var t = await h.SeedUser("secrets", 2, admin: true, bootstrap: true);
    await Prep(h, t);
    h.Mail.Throw = true; // 例外本文へ宛先・本文が入っても、出力へ漏れないこと
    cmdOutputs.Add(await h.Emergency(t.Id));
    h.Mail.Throw = false;
    cmdOutputs.Add(await h.Emergency(t.Id, Reason, "--reissue"));
    var x = new Ctx(h, t, TokenFromLastMail(h, t.Email), h.NewClient());
    bodies.Add((await Confirm(h.NewClient(), "wrong-" + Sentinel)).Body);
    Check((await Full(x, "newcred-secrets")).Code == 200, "完了");
    var users = await h.Db(async d => (await d.Users.AsNoTracking().ToListAsync()).Select(u => { u.Email = null; u.UserName = null; u.NormalizedEmail = null; u.NormalizedUserName = null; return u; }).ToList());
    var dump = await h.Db(async d => JsonSerializer.Serialize(await d.PasskeyRecoveryOperations.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.PasskeyRecoveryAudits.AsNoTracking().ToListAsync()) +
        JsonSerializer.Serialize(await d.Audits.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.EmailTickets.AsNoTracking().ToListAsync())) + JsonSerializer.Serialize(users);
    var secrets = collected.Concat([t.Email, t.Email.ToUpperInvariant(), Sentinel, "example.invalid", "newcred-secrets"]).Distinct().ToList();
    foreach (var secret in secrets) Check(!dump.Contains(secret, StringComparison.Ordinal), "DB（復旧行・監査・他の列）に平文のトークン・challenge・メール・Credential IDが無い（メールはIdentityの正規化列だけ）");
    var stampNow = (await User(h, t.Id)).SecurityStamp!;
    Check(!dump.Contains(x.Token) && !dump.Contains(HostEmergencyRecovery.TokenHash("wrong-" + Sentinel)), "DBにはトークンのハッシュだけ");
    var logText = h.Logs.Text;
    foreach (var secret in secrets.Concat(["SMTP failed", stampNow])) Check(!logText.Contains(secret, StringComparison.Ordinal), "ログにトークン・challenge・宛先・Credential ID・stamp・例外本文が出ない");
    Check(logText.Contains("SEM_RECOVERY_BOUNDARY") && logText.Contains("confirm-accepted") && logText.Contains("complete-accepted"), "診断は段階と理由の固定語だけで記録される");
    foreach (var body in bodies) Check(!body.Contains(Sentinel) && !body.Contains("example.invalid") && !body.Contains("cred-") && secrets.All(s => !body.Contains(s)), "応答にトークン・宛先・Credential IDが出ない");
    foreach (var c in cmdOutputs) Quiet(h, c, "コマンド出力");
    var sideTables = await h.Db(async d => JsonSerializer.Serialize(await d.PasskeyRecoveryAudits.AsNoTracking().ToListAsync()));
    Check(!sideTables.Contains(stampNow), "stampを監査へ残さない");
    var emails = h.Mail.All;
    Check(emails.All(m => m.To == t.Email), "復旧に関するメールの宛先は保存済みアドレスだけ");
}

// ======================================================================================
// 16. 公開APIに準備の経路が無い・デモには存在しない
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var t = await h.SeedUser("noroute", 1, admin: true, bootstrap: true);
    var acct = await Acct(h, t.Id);
    var c = h.NewClient();
    foreach (var action in new[] { "prepare", "start", "emergency", "host-prepare", "issue", "create", "reissue", "reset", "emergency-recovery" })
    {
        var r = await c.Post(R + action, new { targetUserId = t.Id, reason = Reason });
        Check(r.Code == 404, $"/api/recovery/{action} は存在しない（404）");
        var s = await c.Post("/api/setup/" + action, new { targetUserId = t.Id, reason = Reason });
        Check(s.Code == 404, $"/api/setup/{action} は存在しない（404）");
    }
    Check(await OpCount(h) == 0 && acct == await Acct(h, t.Id), "公開APIから復旧行は作れず、アカウントも変わらない");
    // 管理者の復旧API（PR①）は特権アカウントを対象にできず、ホスト運用者起点の行も作れない。
    var admin = await h.SeedUser("noroute-admin", 1, admin: true); var (ac, _) = await h.Login(admin);
    var b = await ac.Post(Base + "begin", new { targetId = t.Id, reason = Reason });
    Check(b.Code != 200 && await OpCount(h) == 0, "管理者の復旧は特権アカウントを対象にできない（運用者コマンドだけが緊急復旧を準備する）");
}

Console.WriteLine($"ホスト運用者の緊急復旧（運用者コマンド＋HostPreparedを消費する本人完了API）: {checks}検査成功。合成データ・一時ディレクトリの合成DB／鍵・loopbackのみ。");
Console.WriteLine("注意: パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界で代替した。標準Identityを呼ぶ実装が既定であることだけを検査している。実暗号検証（署名・challenge・Origin・RP）とパスキーでの実ログインはPR④の仮想認証器（CDP）のブラウザー検査で確認する。");

sealed record Ctx(Harness H, Seed S, string Token, Client U);
