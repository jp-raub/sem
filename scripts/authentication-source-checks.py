#!/usr/bin/env python3
"""認証製品接続の配置境界。実HTTP・暗号検証の代用ではない。"""
from pathlib import Path
import re
root=Path(__file__).resolve().parents[1]
web=root/'src/Sem.Web'
assert 'Sem.Hosting/Sem.Hosting.csproj' in (web/'Sem.Web.csproj').read_text()
program=(web/'Program.cs').read_text()
assert 'if (product is not null)' in program and 'app.MapSemNativeAuthentication();' in program
assert 'ProductSettings.Load(Environment.GetEnvironmentVariable)' in program
settings=(root/'src/Sem.Hosting/ProductSettings.cs').read_text()
assert 'mode is null or "demo"' in settings and 'SEM_PRODUCT_MIXED_CONFIGURATION' in settings
adapter=(web/'ProductUI/authentication.js').read_text()
assert 'navigator.credentials.get' in adapter and 'PublicKeyCredential.parseRequestOptionsFromJSON' in adapter
# 例外は「過去ログインの目印」（固定値'1'の1キーだけ・ヒント）の3関数のみ（PR③）。
assert adapter.count('localStorage')==14 and "const AUTO_KEY='sem-auto-refresh-v1'" in adapter and 'auto-refresh-switch' in adapter and 'refresh-now' not in adapter and "const layoutKey='sem.layout-mode'" in adapter and adapter.count('localStorage.setItem(layoutKey,v)')==1 and "const nudgeKey='sem.push-nudge-day'" in adapter and adapter.count('localStorage.setItem(nudgeKey,day)')==1 and 'pushManager' not in adapter and adapter.count("localStorage.getItem(hintKey)==='1'")==1 and adapter.count("localStorage.setItem(hintKey,'1')")==1 and adapter.count('localStorage.removeItem(hintKey)')==1 and "const hintKey='sem.passkey-hint'" in adapter
assert 'sessionStorage' not in adapter
for project in (root/'src').glob('*/*.csproj'):
    # 例外：メール送信設定の検査（10章④）が internal の差し込み口（MailProbeOverride）を登録できるよう、Sem.Authentication だけが InternalsVisibleTo でFixtureへ内部を見せる（依存・参照ではない。下で名指しで確認する）。
    assert 'Sem.Authentication.Fixture' not in project.read_text().replace('<InternalsVisibleTo Include="Sem.Authentication.Fixture" />',''), project
workflow=(root/'.github/workflows/main-integration.yml').read_text()
# CIは scripts/run-dotnet-checks.sh（ビルド1回→並列）へ検査プロジェクト名を渡す。従来の `dotnet run` 直書きも許す。
def ci_runs(project):
    return ('dotnet run --project tests/%s -c Release'%project in workflow) or bool(re.search(r'run-dotnet-checks\.sh [^\n]*(?:\\\n[^\n]*)*?\b%s\b'%re.escape(project),workflow))
assert ci_runs('Sem.Authentication.Checks')
# 認可の既定拒否検査：製品の MapSem*() 登録と同じ一覧を持つ（登録を増やしたら検査側も足す）。
_prog_maps=set(re.findall(r'app\.(MapSem\w+)\(\)',(root/'src/Sem.Web/Program.cs').read_text()))
_auth_maps=set(re.findall(r'app\.(MapSem\w+)\(\)',(root/'tests/Sem.Authorization.Checks/Program.cs').read_text()))
assert _prog_maps and _prog_maps<=_auth_maps, sorted(_prog_maps-_auth_maps)
assert ci_runs('Sem.Authorization.Checks')
assert 'run: node scripts/authentication-native-browser.cjs' in workflow
assert "if: steps.auth-scope.outputs.storage != 'false'" in workflow
assert 'SEM_AUTH_FIXTURE_DLL: /tmp/sem-auth-fixture/Sem.Authentication.Fixture.dll' in workflow
assert 'AddSemNativeAuthentication' in (root/'src/Sem.Authentication/AuthenticationPipeline.cs').read_text()
# 信頼プロキシ（単体IP／CIDR）の転送ヘッダー設定は共通ヘルパーだけが行う（製品・メンテナンスホストで重複させない）。
assert all('TrustedProxyList.Apply(o, settings)' in (root/p).read_text() for p in ('src/Sem.Authentication/AuthenticationPipeline.cs','src/Sem.Web/Runtime/MaintenanceAdmin.cs'))
assert [s.name for s in (root/'src').rglob('*.cs') if 'KnownProxies.Add' in s.read_text() or 'KnownIPNetworks.Add' in s.read_text()]==['TrustedProxyList.cs']
assert 'TrustedProxyList.Parse(raw)' in settings and 'IPAddress.Parse' not in settings
assert not (root/'README.md').exists()
assert 'run: node scripts/product-authentication-browser.cjs' in workflow
# 招待登録API（WP02）。製品ホストへは認証モードの配線（MapSemNativeAuthentication）だけで入り、demoでは登録されない。
pipeline=(root/'src/Sem.Authentication/AuthenticationPipeline.cs').read_text()
# 平文HTTPのhealth例外（sem-cdの内部確認）：2パス・GET／HEAD・完全一致だけ。他は従来の厳密検査（HTTPS＋公開Origin一致）のまま。
assert 'IsPlainHttpHealthProbe(c.Request)' in pipeline and '!c.Request.IsHttps ||' in pipeline and 'StringComparison.Ordinal' in pipeline
assert pipeline.count('"/health/')==2 and '"/api/version"' not in pipeline and 'HttpMethods.IsGet' in pipeline and 'HttpMethods.IsHead' in pipeline
assert '/api/join/{action}' in pipeline and 'RequireRateLimiting(JoinPolicy)' in pipeline
assert 'IPasskeyEnrollment, IdentityPasskeyEnrollment' in pipeline  # 暗号検証の既定は標準Identity
assert 'Join' not in program.replace('JoinPolicy','')  # 製品Program.csはjoin固有の配線を持たない
assert 'MapSemNativeAuthentication' in program and program.index('if (product is not null)') < program.index('app.MapSemNativeAuthentication();')
for source in (root/'src').rglob('*.cs'):
    text=source.read_text()
    assert 'class FixedPasskeys' not in text, source  # 固定結果実装を製品へ置かない
    assert 'IPasskeyEnrollment' not in text or '/Sem.Authentication/' in str(source), source  # 境界はSem.Authenticationだけ
join=(root/'src/Sem.Authentication/JoinService.cs').read_text()
assert 'BeginTransaction(deferred: false)' in join and 'join-email:' in join and 'join-enroll:' in join
assert 'Request.Host' not in join and 'Request.Host' not in (root/'src/Sem.Authentication/ApplicationJoinEndpoints.cs').read_text()  # 確認リンクは設定済みOriginだけ
endpoints=(root/'src/Sem.Authentication/ApplicationJoinEndpoints.cs').read_text()
# POST境界（Origin完全一致・CSRF・本文上限・厳格JSON）は招待登録とアカウントのパスキー操作で共有する JsonPostBoundary にある。
boundary=(root/'src/Sem.Authentication/JsonPostBoundary.cs').read_text()
assert '__Host-SEM-Enrollment' in endpoints and 'SameSiteMode.Strict' in endpoints and 'JsonPostBoundary.ReadAsync' in endpoints
assert 'PublicOrigin' in boundary and 'antiforgery.ValidateRequestAsync' in boundary and 'X-CSRF-TOKEN' in boundary and 'StrictUtf8' in boundary and 'HttpMethods.IsPost' in boundary
assert ci_runs('Sem.Join.Checks')
# 招待登録画面（WP02 PR②）。模擬の成功・保存・パスコード欄を持たず、標準のWebAuthn APIで作る。製品配布は許可リストだけ。
registration=(web/'ProductUI/registration-view.js').read_text()
assert 'navigator.credentials.create' in registration and 'PublicKeyCredential.parseCreationOptionsFromJSON' in registration and 'toJSON()' in registration
assert 'localStorage' not in registration.replace('localStorage／sessionStorage','') and 'sessionStorage' not in registration.replace('localStorage／sessionStorage','')
assert 'type="password"' not in registration and "type='password'" not in registration and 'console.' not in registration
assert 'history.replaceState' in registration and "post('confirm'" in registration
assert '/assets/registration-view.js' in program and '"registration-view.js"' in program
assert 'MapSemNativeAuthentication' in program and 'registration' not in program.split('if (product is not null)')[0]  # demoでは配らない
for source in (root/'src').rglob('*.cs'):
    assert 'JoinMailRecorder' not in source.read_text(), source  # 記録用送信器・fixture endpointは検査projectだけ
fixture_host=(root/'tests/Sem.Authentication.Fixture/Program.cs').read_text()
assert '/fixture/join-mail' in fixture_host and 'SEM_JOIN_FIXTURE' in fixture_host
assert 'SEM_FOCUSED_JOIN: ' in workflow and './join-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text()
# アカウントのパスキー追加・削除（WP03 PR①）。実認証モード（MapSemNativeAuthentication）だけに登録し、demoには出さない。
assert '/api/account/passkeys/{action}' in pipeline and 'RequireRateLimiting(AccountPasskeyPolicy)' in pipeline and '"sem-account-passkey"' in pipeline
assert 'IPasskeyReauthentication, IdentityPasskeyReauthentication' in pipeline  # assertion検証の既定は標準Identity
assert 'passkeys' not in program and 'Passkey' not in program  # 製品Program.csはパスキー操作固有の配線を持たない
account=(root/'src/Sem.Authentication/AccountPasskeyEndpoints.cs').read_text()
service=(root/'src/Sem.Authentication/AccountPasskeyService.cs').read_text()
assert 'AuthenticationSession.ValidAsync' in account and 'JsonPostBoundary.ReadAsync' in account and 'EnrollmentScheme' not in account  # 通常セッションだけ・登録用Cookieは受け付けない
assert 'Request.Host' not in service and 'Request.Host' not in account and 'settings.PublicOrigin' in service  # リンクは設定済みOriginだけ
assert 'BeginTransaction(deferred: false)' in service and 'passkey-add-email:' in service and 'passkey-ref:' in service
assert 'PerformPasskeyAssertionAsync' in (root/'src/Sem.Authentication/PasskeyReauthentication.cs').read_text()
assert 'PasskeySignInAsync' not in (root/'src/Sem.Authentication/PasskeyReauthentication.cs').read_text().replace('<c>PasskeySignInAsync</c>','')  # セッションを発行するAPIは使わない
assert 'db.Audits' not in service and 'Audits.Add' not in service  # 監査はWP14の後続
assert 'AspNetUserPasskeys' in service and 'SELECT COUNT(*)' in service  # 最後の鍵の削除拒否は件数確認と削除を1文で行う
for source in (root/'src').rglob('*.cs'):
    text=source.read_text()
    assert 'class FixedReauth' not in text, source  # 固定結果実装を製品へ置かない
    assert 'IPasskeyReauthentication' not in text or '/Sem.Authentication/' in str(source), source  # 境界はSem.Authenticationだけ
assert ci_runs('Sem.AccountPasskey.Checks')
# パスキー追加・削除の画面接続（WP03 PR②）。既存の account-view.js／authentication.js を接続するだけで、新しいJSファイル・製品Program.csの変更は無い。
account_view=(web/'ProductUI/account-view.js').read_text()
assert '/api/account/passkeys/' in account_view and 'navigator.credentials.create' in account_view and 'navigator.credentials.get' in account_view
assert 'parseCreationOptionsFromJSON' in account_view and 'parseRequestOptionsFromJSON' in account_view and 'toJSON()' in account_view
assert 'history.replaceState' in account_view and "post('add-confirm'" in account_view and "'/api/auth/csrf'" in account_view  # トークンはURLから消し、ボタン操作でだけ確認。CSRFは毎回取り直す
plain=account_view.replace('localStorage／sessionStorage','')
assert 'localStorage' not in plain and 'sessionStorage' not in plain and 'console.' not in plain
assert 'flow-expired' not in account_view and 'type="password"' not in account_view  # デモの期限切れ表示・段階送りは移植しない
assert 'account-view' in program  # 配布は既存の許可リスト
for source in (root/'src').rglob('*.cs'):
    text=source.read_text()
    assert 'class MailRecorder' not in text and 'AccountPasskeyFixture' not in text, source  # 記録用送信器・合成利用者は検査projectだけ
assert '/fixture/account-passkey-mail' in fixture_host and 'SEM_ACCOUNT_PASSKEY_FIXTURE' in fixture_host
assert 'SEM_FOCUSED_ACCOUNT_PASSKEY: ' in workflow and './account-passkey-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text()
assert (root/'docs/auth/ACCOUNT-PASSKEYS.ja.md').exists()
# メールアドレス変更（WP04 PR①：サーバー側API＋合成検査）。実認証モード（MapSemNativeAuthentication）だけに登録し、demoには出さない。
assert '/api/account/email/{action}' in pipeline and 'RequireRateLimiting(AccountEmailPolicy)' in pipeline and '"sem-account-email"' in pipeline
assert 'AddScoped<EmailChangeService>' in pipeline and 'EmailChange' not in program and '/api/account/email' not in program  # 製品Program.csはメール変更固有の配線を持たない
email_endpoints=(root/'src/Sem.Authentication/EmailChangeEndpoints.cs').read_text()
email_service=(root/'src/Sem.Authentication/EmailChangeService.cs').read_text()
assert 'AuthenticationSession.ValidAsync' in account and 'AccountPasskeyEndpoints.SessionAsync' in email_endpoints and 'JsonPostBoundary.ReadAsync' in email_endpoints and 'EnrollmentScheme' not in email_endpoints  # 通常セッションだけ・登録用Cookieは受け付けない
assert 'Request.Host' not in email_service and 'Request.Host' not in email_endpoints and 'settings.PublicOrigin' in email_service  # リンクは設定済みOriginだけ
assert 'BeginTransaction(deferred: false)' in email_service and 'email-change-token:' in email_service and 'email-change-target:' in email_service and 'SEM.EmailChange.Target.v1' in email_service
assert 'db.Audits' not in email_service and 'Audits.Add' not in email_service and 'EmailChangeMails' not in email_service  # 監査はWP14の後続・アウトボックスは使わない
assert 'IPasskeyReauthentication' in email_service and 'PasskeySignInAsync' not in email_service  # 暗号検証は標準Identityの境界へ委ねる
assert 'RevokedAuthSessions' in email_service and 'PasskeyAdditions' in email_service and 'PasskeyDeletionProofs' in email_service and 'ExecuteUpdateAsync' in email_service  # 確定時にセッション失効・追加/削除証明の無効化を同一トランザクションで行う
assert 'PasskeyAdditionOptions' not in (root/'src/Sem.Authentication/EmailChangeOptions.cs').read_text().replace('<see cref="PasskeyAdditionOptions"/>','')  # 調整値はパスキー追加と共有しない
for source in (root/'src').rglob('*.cs'):
    text=source.read_text()
    assert 'EmailChangeService' not in text or '/Sem.Authentication/' in str(source), source  # メール変更のドメイン処理はSem.Authenticationだけ
assert ci_runs('Sem.EmailChange.Checks')
assert (root/'docs/auth/EMAIL-CHANGE.ja.md').exists()
# メールアドレス変更の画面接続（WP04 PR②）。既存の account-view.js／authentication.js を接続するだけで、新しいJSファイル・製品Program.csの変更は無い。
assert '/api/account/' in account_view and "post('confirm'" in account_view and "post('begin'" in account_view and "post('reauth'" in account_view and 'EMAIL_LINK' in account_view  # メール変更APIへ接続（確定はボタン操作でだけ）
assert 'history.replaceState' in account_view and 'password' not in account_view.lower().replace('パスワード','')  # トークンはURLから消す
assert '（未接続）' not in account_view and 'enabled:false' not in account_view  # メール変更の確定ボタンを無効のままにしない
for source in (root/'src').rglob('*.cs'):
    text=source.read_text()
    assert 'AccountEmailFixture' not in text, source  # 合成利用者はtests内だけ
assert '/fixture/email-change-mail' in fixture_host and 'SEM_ACCOUNT_EMAIL_FIXTURE' in fixture_host
assert 'SEM_FOCUSED_ACCOUNT_EMAIL: ' in workflow and './account-email-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text()
assert (root/'docs/ui/ACCOUNT-EMAIL-CONNECTION.ja.md').exists()
# 管理者が始めるパスキー復旧（WP05 PR①：サーバー側API＋合成検査）。実認証モード（MapSemNativeAuthentication）だけに登録し、demoには出さない。
assert '/api/admin/recovery/{action}' in pipeline and 'RequireRateLimiting(AdminRecoveryPolicy)' in pipeline and '"sem-admin-recovery"' in pipeline
assert 'AddScoped<PasskeyRecoveryService>' in pipeline and 'PasskeyRecovery' not in program and '/api/admin/recovery' not in program  # 製品Program.csは復旧固有の配線を持たない
recovery_endpoints=(root/'src/Sem.Authentication/PasskeyRecoveryEndpoints.cs').read_text()
recovery_service=(root/'src/Sem.Authentication/PasskeyRecoveryService.cs').read_text()
assert 'AccountPasskeyEndpoints.SessionAsync' in recovery_endpoints and 'JsonPostBoundary.ReadAsync' in recovery_endpoints and 'EnrollmentScheme' not in recovery_endpoints  # 通常セッションだけ・登録用Cookieは受け付けない
assert 'Request.Host' not in recovery_service and 'Request.Host' not in recovery_endpoints and 'settings.PublicOrigin' in recovery_service  # リンクは設定済みOriginだけ
assert 'BeginTransaction(deferred: false)' in recovery_service and 'passkey-recovery-email:' in recovery_service and 'passkey-recovery-original:' in recovery_service  # 開始は1つのIMMEDIATEトランザクション・トークンは用途付きハッシュ
assert 'u.IsAdmin' in recovery_service and '!u.Bootstrap' in recovery_service and 'x.Bootstrap' in recovery_service and 'targetId == adminId' in recovery_service  # 呼び出し者は全体管理者・対象は特権アカウント（Bootstrap）と自分自身を除く
assert 'PasskeyRecoveryMails' not in recovery_service and recovery_service.replace('PasskeyRecoveryAudits.Add','').count('Audits.Add')==2 and 'Action = CancelledAuditAction' in recovery_service and 'Action = StartedAuditAction' in recovery_service and 'PasskeyRecoveryCancelled' in recovery_service and 'PasskeyRecoveryStarted' in recovery_service  # 送信workerは使わず直接送信・汎用Auditsへ書くのは開始・取消の各1行と、完了（完了サービス）の1行だけ（QRQ20。復旧用の監査表のCHECKは変えない）
assert 'PasskeyRecoveryAudits.Add' in recovery_service and 'RecoveryStarted' in recovery_service and 'RecoveryMailResent' in recovery_service  # 監査は復旧専用テーブルへ同じトランザクションで
assert 'IPasskeyReauthentication' in recovery_service and 'PasskeySignInAsync' not in recovery_service and 'UserVerified' in recovery_service  # 暗号検証は標準Identityの境界・UV必須
assert 'UserPasskeys' in recovery_service and 'PasskeyAdditions' in recovery_service and 'PasskeyDeletionProofs' in recovery_service and 'EmailChangeOperations' in recovery_service and 'PushDevices' in recovery_service  # 開始時の失効
assert 'Enabled, true' not in recovery_service and 'x.Enabled, false' in recovery_service and 'Enabled = true' not in recovery_service  # 復旧の開始でも取消でもアカウントを再有効化しない
assert 'PasskeyRecoveryOptions' not in (root/'src/Sem.Authentication/EmailChangeOptions.cs').read_text() and 'EmailChangeOptions' not in (root/'src/Sem.Authentication/PasskeyRecoveryOptions.cs').read_text().replace('<see cref="EmailChangeOptions"/>','')  # 調整値は他フローと共有しない
for source in (root/'src').rglob('*.cs'):
    text=source.read_text()
    assert 'PasskeyRecoveryService' not in text or '/Sem.Authentication/' in str(source), source  # 復旧のドメイン処理はSem.Authenticationだけ
    assert 'IPasskeyReauthentication' not in text or '/Sem.Authentication/' in str(source), source  # 固定結果の実装はtests内だけ
assert ci_runs('Sem.PasskeyRecovery.Checks')
assert (root/'docs/auth/PASSKEY-RECOVERY.ja.md').exists()
# 本人が復旧を完了する側（WP05 PR②：メール確認と新しいキーの登録）。これも実認証モード（MapSemNativeAuthentication）だけに登録し、demoには出さない。
assert pipeline.index('/api/recovery/{action}') > pipeline.index('MapSemNativeAuthentication') and 'RequireRateLimiting(RecoveryPolicy)' in pipeline and '"sem-recovery"' in pipeline
assert 'AddScoped<PasskeyRecoveryCompletionService>' in pipeline and 'PasskeyRecoveryCompletion' not in program and '/api/recovery' not in program  # 製品Program.csは配線を持たない
completion_endpoints=(root/'src/Sem.Authentication/PasskeyRecoveryCompletionEndpoints.cs').read_text()
completion_service=(root/'src/Sem.Authentication/PasskeyRecoveryCompletionService.cs').read_text()
assert 'AddCookie(PasskeyRecoveryCompletionEndpoints.RecoveryScheme' in pipeline and 'o.DefaultScheme = IdentityConstants.ApplicationScheme' in pipeline and 'DefaultScheme = PasskeyRecovery' not in pipeline  # 限定Cookieは既定スキームではない
assert 'SignInWithClaimsAsync' not in completion_endpoints and 'SignInManager' not in completion_endpoints and 'IdentityConstants' not in completion_endpoints and 'SignInAsync(RecoveryScheme' in completion_endpoints and 'SignOutAsync(RecoveryScheme)' in completion_endpoints  # 完了でログインCookieを発行しない
assert 'Request.Host' not in completion_endpoints and 'Request.Host' not in completion_service and 'JsonPostBoundary.ReadAsync' in completion_endpoints and 'EnrollmentScheme' in completion_endpoints  # Hostを使わない・境界は共通・登録用Cookieは対象外
assert 'IPasskeyEnrollment' in completion_endpoints and 'IsUserVerified' in completion_endpoints and 'UserEntity?.Id != claims.UserId' in completion_endpoints and 'VerifyAsync' not in completion_service  # 暗号検証は標準Identityの境界・UV必須・本人のUserEntity
assert 'BeginTransaction(deferred: false)' in completion_service and 'passkey-recovery-grant:' in completion_service and 'PasskeyRecoveryService.TokenPurpose' in completion_service  # 完了は1つのIMMEDIATEトランザクション・トークンは用途付きハッシュ
assert 'PasskeyRecoveryService.CompletedAuditAction' in completion_service and completion_service.count('db.Audits.Add(')==1  # 完了は操作の履歴へも1行（QRQ20の続き）
assert 'RecoveryEmailConfirmed' in completion_service and 'RecoveryCompleted' in completion_service and 'PasskeyRecoveryAudits.Add' in completion_service and 'PasskeyRecoveryMails' not in completion_service  # 監査は復旧専用テーブル・直接送信
assert 'o.RecoveryMode == "Administrator"' in completion_service and 'op.RecoveryMode != "Administrator"' in completion_service and '"HostPrepared"' not in completion_service  # 管理者起点の条件は残し、ホスト運用者起点は定数（HostEmergencyRecovery）経由でだけ扱う
assert completion_service.count('x.Enabled, true') == 1 and 'UpdateUser' not in completion_service  # 再有効化は完了の条件付きUPDATE1か所だけ
assert 'settings' not in completion_service.split('PasskeyRecoveryCompletionService(')[1].split(')')[0]  # 完了通知にリンク（設定済みOrigin）を入れない
for source in (root/'src').rglob('*.cs'):
    text=source.read_text()
    assert 'IPasskeyEnrollment' not in text or '/Sem.Authentication/' in str(source), source  # 固定結果の実装はtests内だけ
    assert 'PasskeyRecoveryCompletion' not in text or '/Sem.Authentication/' in str(source), source
assert ci_runs('Sem.PasskeyRecovery.Complete.Checks')
# ホスト運用者限定の特権初期設定（WP05 PR③a：運用者コマンド＋発行済みトークンを消費するだけの公開API）。公開APIは実認証モード（MapSemNativeAuthentication）だけに登録し、demoには出さない。
assert pipeline.index('/api/setup/{action}') > pipeline.index('MapSemNativeAuthentication') and 'RequireRateLimiting(SetupPolicy)' in pipeline and '"sem-setup"' in pipeline
assert 'AddScoped<PrivilegedSetupService>' in pipeline and 'PrivilegedSetup' not in program and '/api/setup' not in program and 'Bootstrap' not in program  # 製品Program.csは公開APIの配線を持たない
assert 'AddCookie(PrivilegedSetupEndpoints.SetupScheme' in pipeline and 'DefaultScheme = PrivilegedSetup' not in pipeline and 'o.DefaultScheme = IdentityConstants.ApplicationScheme' in pipeline  # 限定Cookieは既定スキームではない
setup_endpoints=(root/'src/Sem.Authentication/PrivilegedSetupEndpoints.cs').read_text()
setup_service=(root/'src/Sem.Authentication/PrivilegedSetupService.cs').read_text()
hostop=(root/'src/Sem.Hosting/HostOperator.cs').read_text()
setup_operator=(root/'src/Sem.Hosting/PrivilegedSetupOperator.cs').read_text()
assert 'SignInWithClaimsAsync' not in setup_endpoints and 'SignInManager' not in setup_endpoints and 'IdentityConstants' not in setup_endpoints and 'SignInAsync(SetupScheme' in setup_endpoints and 'SignOutAsync(SetupScheme)' in setup_endpoints  # 完了でログインCookieを発行しない
assert 'Request.Host' not in setup_endpoints and 'Request.Host' not in setup_service and 'Request.Host' not in hostop and 'Request.Host' not in setup_operator and 'PublicOrigin' in hostop  # リンクは設定済みOriginだけ
assert 'JsonPostBoundary.ReadAsync' in setup_endpoints and 'EnrollmentScheme' in setup_endpoints and 'RecoveryScheme' in setup_endpoints  # 境界は共通・他の限定Cookieを持つ要求は対象外
assert 'IPasskeyEnrollment' in setup_endpoints and 'IsUserVerified' in setup_endpoints and 'UserEntity?.Id != claims.UserId' in setup_endpoints and 'VerifyAsync' not in setup_service  # 暗号検証は標準Identityの境界・UV必須・本人のUserEntity
assert 'BeginTransaction(deferred: false)' in setup_service and 'BeginTransaction(deferred: false)' in setup_operator and 'privileged-setup-email:' in setup_service and 'privileged-setup-grant:' in setup_service  # 1つのIMMEDIATEトランザクション・用途付きハッシュ
assert 'Initialized, true' in setup_service and 'IsAdmin, true' in setup_service and 'Enabled, true' in setup_service and 'EmailConfirmed, true' in setup_service and setup_service.count('x.Enabled, true') == 1  # 完了の条件付きUPDATE（有効化は完了1か所だけ）
assert 'Bootstrap = true' not in setup_service and 'Users.Add' not in setup_service and 'UserId = userId, Hash = Hash(GrantPurpose, nonce)' in setup_service and setup_service.count('EmailTickets.Add(') == 1  # 公開APIは利用者を作らず、トークンを発行せず、グラントだけを作る
assert 'ProductStorage.OpenAsync' in hostop and 'ProductSettings.Load' in hostop and 'Rejected("demo")' in hostop and 'confirm-required' in hostop  # 運用者コマンドは検証済み保全・デモ拒否・--confirm必須
for forbidden in ('Migrate', 'EnsureCreated', 'ReadWriteCreate', 'SqliteStorageInitializer', 'Database.ExecuteSql'):
    assert forbidden not in hostop and forbidden not in setup_operator, forbidden  # DBを新規作成・schema更新しない（初期化済みのDBだけを対象にする）
assert 'HttpContext' not in hostop and 'HttpContext' not in setup_operator and 'Microsoft.AspNetCore.Http' not in hostop and 'Microsoft.AspNetCore.Http' not in setup_operator  # 運用者コマンドはHTTPのコードではない
assert 'Sem.Hosting' not in (root/'src/Sem.Authentication/Sem.Authentication.csproj').read_text() and 'using Sem.Hosting' not in ''.join(p.read_text() for p in (root/'src/Sem.Authentication').glob('*.cs'))  # HTTPの境界を持つ側は運用者コマンドを参照できない
assert 'RunAsync(args[1..], Environment.GetEnvironmentVariable' in program and program.index('--host-operator') < program.index('ProductSettings.Load') < program.index('WebApplication.CreateBuilder') and program.index('--host-operator') > program.index('--build-info')  # Webへ進む前に分岐し、終了コードで終わる
for source in (root/'src').rglob('*.cs'):
    text=source.read_text(); path=str(source)
    assert ('HostOperator.RunAsync' not in text and 'PrivilegedSetupOperator' not in text and 'HostOperatorEnvironment' not in text) or '/Sem.Hosting/' in path or path.endswith('/Sem.Web/Program.cs'), source  # 運用者コマンドはSem.Hostingと起動の分岐だけ
    assert 'Bootstrap = true' not in text or path.endswith('/Sem.Hosting/PrivilegedSetupOperator.cs'), source  # 特権アカウントの作成は運用者コマンドだけ
    assert 'PrivilegedSetupService' not in text or '/Sem.Authentication/' in path or path.endswith('/Sem.Hosting/PrivilegedSetupOperator.cs'), source  # 運用者はトークンのハッシュ関数だけを共有する
assert ci_runs('Sem.PrivilegedSetup.Checks')
# 初回設定のWeb化 PR④（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.4・5章）：初期化待ちホストがブラウザーへ渡すトークンの行ID接頭辞 psw: は、公開API側と運用者側で同じ値。
# 公開API側は確認だけ（旧版が発行した psw: を端末表示と同じ pstg: のグラントへ）。psw: はもう発行しない（運用者側は再開判定にだけ使う）。
assert 'public const string WebTicketPrefix = "psw:";' in setup_service and 'public const string WebTicketPrefix = "psw:";' in (root/'src/Sem.Hosting/FirstSetupStartup.cs').read_text()
assert 'StartsWith(WebTicketPrefix, StringComparison.Ordinal)' in setup_service and 'PrivilegedSetupService.WebTicketPrefix' in setup_operator
assert 'WebTicketPrefix : ' not in setup_operator and 'WebTicketPrefix +' not in setup_operator and 'if (terminal && web) throw new ArgumentException(' in setup_operator  # Web からの psw: の発行の分岐が無い
# 新規インストールの初期化（init-storage）。DB・鍵を新規に作る処理は ProductStorageInitializer.cs だけ。
init_storage=(root/'src/Sem.Hosting/ProductStorageInitializer.cs').read_text()
for source in (root/'src').rglob('*.cs'):
    text=source.read_text(); path=str(source)
    if '/Sem.Hosting/' in path:
        assert ('ReadWriteCreate' not in text and 'SqliteStorageInitializer' not in text) or path.endswith(('/Sem.Hosting/ProductStorageInitializer.cs','/Sem.Hosting/ProductStorage.cs','/Sem.Hosting/MigrationApplier.cs')), source  # DB作成・migration適用は初期化器・保全コピー検証・適用コア（作業コピー上だけ）
        assert 'ReadWriteCreate' not in text or path.endswith('/Sem.Hosting/ProductStorageInitializer.cs'), source
        assert 'SqliteOpenMode.ReadWriteCreate' not in text, source  # 空ファイルを先に作ってから開く（作成モードで開かない）
    assert 'CreateNewKey' not in text or path.endswith('/Sem.Hosting/ProductStorageInitializer.cs'), source  # 鍵の新規作成は初期化器だけ（製品ホストは自動生成禁止）
    assert 'StorageInitHooks' not in text or '/Sem.Hosting/' in path, source  # 失敗注入の口はSem.Hostingの外へ出さない
    assert 'ProductStorageInitializer' not in text or '/Sem.Hosting/' in path, source
for required in ('StorageLease.Acquire','RejectLinks','ProtectionApplicationName','DisableAutomaticKeyGeneration','ProductStorage.OpenAsync','overwrite: false','SqliteStorageInitializer.InitializeAsync','CreateNewKey'):
    assert required in init_storage, required  # 排他・リンク拒否・製品と同じ受入検査・上書き禁止・正規APIでの鍵作成
for forbidden in ('Console.','File.Delete(settings.','Directory.Delete(settings.','SqliteOpenMode.ReadWriteCreate'):
    assert forbidden not in init_storage, forbidden  # 出力は運用者コマンド側だけ・配置値のパスを直接消さない
assert 'InitStorageCommand' in hostop and 'InitStorageAsync' in hostop and hostop.index('ProductSettings.Load') < hostop.index('InitStorageAsync') < hostop.index('MailMaybeConfiguredAsync(product, ct)')  # 振り分けは設定の読込・demo拒否の後、メール設定の要求より前
assert 'init-storage' in (root/'docs/auth/INIT-STORAGE.ja.md').read_text()
# ホスト運用者限定の緊急復旧（WP05 PR③b）。HostPrepared行の作成は運用者コマンド（Sem.Hosting）だけ。公開APIは発行済みトークンの消費だけ。
emergency_operator=(root/'src/Sem.Hosting/HostEmergencyOperator.cs').read_text()
emergency_command=(root/'src/Sem.Hosting/HostOperator.Emergency.cs').read_text()
emergency_shared=(root/'src/Sem.Authentication/HostEmergencyRecovery.cs').read_text()
assert 'BeginTransaction(deferred: false)' in emergency_operator and 'RecoveryHostPrepared' in emergency_operator and 'PasskeyRecoveryAudits.Add' in emergency_operator  # 準備は1つのIMMEDIATEトランザクション・監査付き
assert 'ExecuteDeleteAsync' not in emergency_operator and 'UserPasskeys' not in emergency_operator and 'PushDevices' not in emergency_operator and 'db.Users.Where' not in emergency_operator and 'db.Users.Add' not in emergency_operator  # 準備ではアカウントを失効・変更しない（失効は本人の確認時）
assert 'HttpContext' not in emergency_operator and 'HttpContext' not in emergency_command and 'Request.Host' not in emergency_operator and 'Request.Host' not in emergency_command and 'PublicOrigin' in emergency_command  # HTTPではない・リンクは設定済みOriginだけ
assert 'ProductStorage.OpenAsync' in emergency_command and 'storage.BackupId' in emergency_command and 'confirm-mismatch' in emergency_command and 'confirm-required' in emergency_command  # 検証済み保全・BackupId・対象の二重入力
assert 'Migrate' not in emergency_command and 'EnsureCreated' not in emergency_command and 'ReadWriteCreate' not in emergency_command and 'SqliteStorageInitializer' not in emergency_command  # DBを新規作成・schema更新しない
assert 'RecoveryMode, HostEmergencyRecovery.Mode' in emergency_operator and 'HostPrepared' not in completion_endpoints and 'HostEmergency' not in completion_endpoints  # 作成は運用者だけ・公開APIの境界はモードを扱わない
assert 'ConfirmHostPreparedAsync' in completion_service and 'RecoveryHostReset' in completion_service and 'Status, HostEmergencyRecovery.PreparedStatus' not in completion_service  # 本人の確認時に同じトランザクションで失効・公開側はHostPreparedを作らない
assert 'PasskeyRecoveryOperations.Add' not in completion_service and 'PasskeyRecoveryOperation {' not in completion_service  # 公開側のサービスは復旧行を作らない
assert 'Request.Host' not in emergency_shared and 'EnrollmentScheme' not in emergency_shared
for source in (root/'src').rglob('*.cs'):
    text=source.read_text(); path=str(source)
    assert 'HostEmergencyOperator' not in text or '/Sem.Hosting/' in path, source  # 準備の処理はSem.Hostingだけ
    assert 'Status = HostEmergencyRecovery.PreparedStatus' not in text or path.endswith('/Sem.Hosting/HostEmergencyOperator.cs'), source  # HostPrepared行の作成は運用者コマンドだけ
    assert '"RecoveryHostPrepared"' not in text or path.endswith('/Sem.Hosting/HostEmergencyOperator.cs'), source
assert ci_runs('Sem.HostEmergency.Checks')
assert (root/'docs/auth/PRIVILEGED-SETUP.ja.md').exists()
# 本人側の復旧の画面接続（WP05 PR④a）。復旧用の別ビュー（recovery-view.js）が /api/recovery/* へ接続する。製品Program.csは配布の許可リストだけで、復旧固有の配線を持たない。
recovery_view=(web/'ProductUI/recovery-view.js').read_text()
assert 'navigator.credentials.create' in recovery_view and 'PublicKeyCredential.parseCreationOptionsFromJSON' in recovery_view and 'toJSON()' in recovery_view
plain_recovery=recovery_view.replace('localStorage／sessionStorage','')
assert 'localStorage' not in plain_recovery and 'sessionStorage' not in plain_recovery and 'console.' not in plain_recovery  # トークン・credentialを保存領域・consoleへ出さない
assert 'type="password"' not in recovery_view and "type='password'" not in recovery_view and 'flow-expired' not in recovery_view and 'flow-next' not in recovery_view and '（デモ）' not in recovery_view  # mockの模擬の段階送り・期限切れ表示・デモ表記は移植しない
assert 'history.replaceState' in recovery_view and "post('confirm'" in recovery_view and "'/api/recovery/'" in recovery_view  # トークンはURLから消し、確認はボタン操作でだけ
assert '/assets/recovery-view.js' in program and '"recovery-view.js"' in program and 'recovery' not in program.split('if (product is not null)')[0]  # demoでは配らない
assert '/api/admin/recovery' not in recovery_view and '/api/setup' not in recovery_view  # 管理者の復旧開始・特権初期設定の画面は未接続
assert 'SemRecoveryView' in adapter and 'loginNotice' in adapter  # 登録途中・復旧用のCookieでは通常画面に入れない（セッション確認の前に振り分ける）
for source in (root/'src').rglob('*.cs'):
    text=source.read_text()
    assert 'RecoveryFixture' not in text, source  # 合成利用者・検査専用操作は検査projectだけ
assert '/fixture/recovery-mail' in fixture_host and 'SEM_RECOVERY_FIXTURE' in fixture_host and 'HostEmergencyOperator' in (root/'tests/Sem.Authentication.Fixture/RecoveryFixture.cs').read_text()
assert 'SEM_FOCUSED_RECOVERY: ' in workflow and './account-recovery-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text()
assert (root/'docs/ui/ACCOUNT-RECOVERY-CONNECTION.ja.md').exists()
# サービス管理のアカウント表と復旧の開始の画面接続（WP05 PR④b）。読み取り投影（Runtime/AdminUsersReader.cs）と専用ビュー（admin-users-view.js）。製品Program.csは配布の許可リストと登録だけで、復旧固有の配線を持たない。
admin_view=(web/'ProductUI/admin-users-view.js').read_text()
# 日付・時刻の入力は共通の選択部品を使う（履歴の期間の絞り込みと、自動バックアップの実行時刻。2026-12-31）。
assert "el('input',{type:'date',name:f.key,'data-sem-picker':'date'})" in admin_view and "el('input',{type:'time','data-sem-picker':'time',id:'sch-time'" in admin_view
assert 'navigator.credentials.get' in admin_view and 'PublicKeyCredential.parseRequestOptionsFromJSON' in admin_view and 'toJSON()' in admin_view and "'/api/admin/recovery/'" in admin_view and '/api/ui/admin/users' in admin_view
plain_admin=admin_view.replace('localStorage／sessionStorage','')
assert 'localStorage' not in plain_admin and 'sessionStorage' not in plain_admin and 'console.' not in plain_admin  # トークン・credentialを保存領域・consoleへ出さない
assert 'type="password"' not in admin_view and '（デモ）' not in admin_view and 'Reauthenticated' not in admin_view  # mockの模擬の再認証チェック・デモ表記は移植しない
assert '/assets/admin-users-view.js' in program and '"admin-users-view.js"' in program and 'MapSemAdminUsers' in program and 'admin-users' not in program.split('if (product is not null)')[0]  # demoでは配らず、登録もしない
assert '/api/admin/recovery' not in program and 'PasskeyRecovery' not in program
reader=(web/'Runtime/AdminUsersReader.cs').read_text()
assert 'AuthenticationSession.ValidAsync' in reader and 'u.IsAdmin' in reader and 'MapGet' not in reader  # 毎回DBで現在権限を確認。登録は別ファイル
for forbidden in ('TokenHash','PasswordHash','ProtectedToken','GrantHash','EmailHash','AspNetUserPasskeys','GetPasskeys','Reason,'):
    assert forbidden not in reader, forbidden  # 秘密値・鍵情報・理由を読み取り投影へ出さない
endpoints=(web/'Runtime/AdminUsersEndpoints.cs').read_text()
assert 'MapGet' in endpoints and 'MapPost' not in endpoints and 'RequireRateLimiting' in endpoints  # GETのみ
fixture_project=(root/'tests/Sem.Authentication.Fixture/Sem.Authentication.Fixture.csproj').read_text()
assert 'src/Sem.Web/Runtime/AdminUsersReader.cs' in fixture_project and 'Sem.Web/Sem.Web.csproj' not in fixture_project  # 合成ホストは読み取り投影の同じソースだけを使い、製品ホストは参照しない
for source in (root/'src').rglob('*.cs'):
    assert 'AdminUsersFixture' not in source.read_text(), source  # 合成利用者は検査projectだけ
assert '/api/ui/admin/users' in fixture_host and 'SEM_ADMIN_USERS_FIXTURE' in fixture_host
assert 'SEM_FOCUSED_ADMIN_USERS: ' in workflow and './admin-users-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text() and ci_runs('Sem.AdminUsers.Checks')
assert (root/'docs/ui/ADMIN-USERS-CONNECTION.ja.md').exists()
# 演奏パートのプリセット編集（WP11 PR②）：読取は既存の編集用GET、確定は全件置換の1要求（POST /api/ui/part-presets）。新しいJSファイルは作らず、下書きはメモリだけ。
assert "'/api/ui/event-creation/editor'" in admin_view and "'/api/ui/part-presets'" in admin_view and 'operationId' in admin_view and 'SemEventView.createValid' in admin_view
assert "SemAdminUsers.editing()" in (web/'ProductUI/authentication.js').read_text()  # 編集中は自動再取得・フォーカス復帰で下書きを上書きしない
# プロフィールの追加設問（WP13 PR④）：読取は専用の編集用GET、確定は全件置換の1要求（POST /api/ui/profile-questions）。保存順はプリセット→設問。下書きはメモリだけ・「必須」は作らない・回答の値は読まない。
assert "'/api/ui/profile-questions/editor'" in admin_view and "'/api/ui/profile-questions'" in admin_view and 'expectedVersion' in admin_view and 'profileQuestionVersion' in admin_view and 'hasAnswers' in admin_view and 'questionAnswered' in admin_view
assert admin_view.index("label:'プリセット'")<admin_view.index("label:'プロフィールの追加設問'")  # 保存順：プリセット→プロフィールの追加設問（別の要求）
assert 'readQuestions' in (web/'ProductUI/authentication.js').read_text() and 'questionsFailed' in (web/'ProductUI/authentication.js').read_text()  # 読取失敗は区画だけの失敗表示
# サービス全体のPush配信の状態（読取専用。T「VAPIDの有無で切り替える」）：切り替えのスイッチ・保存・確認は無い。読取は専用のGET（authentication.js の loadAdministration が別に呼ぶ。共有の応答形状は変えない）。保存順はサイト設定→テーマ→プリセット。
ps_ui=admin_view.split('// ---- サービス全体のPush配信の状態（読取専用。GET /api/ui/admin/push-service。切り替えは無く、VAPID設定の有無で決まる） ----',1)[1].split('// ---- 送信の失敗（読み取りだけ。',1)[0]
assert "'/api/ui/admin/push-service'" in ps_ui and "'enabled'" in ps_ui and 'localStorage' not in ps_ui and 'sessionStorage' not in ps_ui and 'console.' not in ps_ui and 'postJson' not in ps_ui and 'checkbox' not in ps_ui  # 読むだけ。操作部品なし・端末保存・consoleなし
assert 'manual-push' not in admin_view and 'expectedEpoch' not in admin_view and 'senderConfigured' not in admin_view and "label:'Push配信'" not in admin_view  # 旧・全体スイッチの画面・保存は無い
assert admin_view.index("label:'サイト設定'")<admin_view.index("label:'プリセット'") and "label:'テーマ'" not in admin_view  # 保存順：サイト設定→プリセット（テーマは編集モードと独立し、枠の中で保存する）
assert 'readPushService' in (web/'ProductUI/authentication.js').read_text() and 'pushServiceFailed' in (web/'ProductUI/authentication.js').read_text() and 'readPushService' in admin_view.split('Object.freeze({',1)[1]  # 読取失敗は区画だけの失敗表示
assert '必須' not in admin_view.split('// ---- プロフィールの追加設問（WP13 PR④） ----',1)[1].split('// ---- 復旧API ----',1)[0]  # 保存先の無い「必須」を作らない
# 特権初期設定の確認リンクを開く画面の接続（WP05 PR④c）。専用ビュー（setup-view.js）は /api/setup/* の確認・状態・options・完了だけを呼ぶ。初期設定の開始（作成・発行）は画面にもHTTPにも無い（運用者コマンドだけ）。
setup_view=(web/'ProductUI/setup-view.js').read_text()
assert 'navigator.credentials.create' in setup_view and 'PublicKeyCredential.parseCreationOptionsFromJSON' in setup_view and 'toJSON()' in setup_view
plain_setup=setup_view.replace('localStorage／sessionStorage','')
assert 'localStorage' not in plain_setup and 'sessionStorage' not in plain_setup and 'console.' not in plain_setup  # トークン・credentialを保存領域・consoleへ出さない
assert 'type="password"' not in setup_view and "type='password'" not in setup_view and 'flow-expired' not in setup_view and 'flow-next' not in setup_view and '（デモ）' not in setup_view  # mockの模擬の段階送り・期限切れ表示・デモ表記は移植しない
assert 'history.replaceState' in setup_view and "post('confirm'" in setup_view and "'/api/setup/'" in setup_view and "post('passkey-options'" in setup_view and "post('complete'" in setup_view  # トークンはURLから消し、確認はボタン操作でだけ
for forbidden in ("post('create'", "post('issue'", "post('start'", "post('begin'", 'Bootstrap', '<input', '<form'):
    assert forbidden not in setup_view, forbidden  # 画面から初期設定（特権アカウントの作成・発行）を開始できない
assert '/assets/setup-view.js' in program and '"setup-view.js"' in program and 'setup' not in program.split('if (product is not null)')[0].replace('setupWebDisabled','')  # demoでは配らない（SEM_SETUP_WEB の指定を持つ変数名は除く）
assert 'SemSetupView' in adapter and 'SemRecoveryView' in adapter  # 初期設定用のCookieでも通常画面に入れない（セッション確認の前に振り分ける）
for source in (root/'src').rglob('*.cs'):
    assert 'SetupFixture' not in source.read_text(), source  # 合成の未初期設定環境・検査専用操作は検査projectだけ
setup_fixture=(root/'tests/Sem.Authentication.Fixture/SetupFixture.cs').read_text()
assert '/fixture/setup-issue' in fixture_host and 'SEM_SETUP_FIXTURE' in fixture_host and 'PrivilegedSetupOperator' in setup_fixture  # 運用者の発行は運用者コマンドが呼ぶ処理を検査専用操作から直接呼ぶ
assert 'SEM_FOCUSED_SETUP: ' in workflow and './privileged-setup-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text()
assert (root/'docs/ui/PRIVILEGED-SETUP-CONNECTION.ja.md').exists()
# プロフィール文面の保存API（WP06 PR①）。本人の行だけ・IDを受け取らない・版はUserProfiles.RowVersion・Auditsとログへ書かない。画像・画面は含めない。
edit_service=(web/'Runtime/ProfileEditService.cs').read_text()
edit_endpoints=(web/'Runtime/ProfileEditEndpoints.cs').read_text()
edit_rules=(web/'Runtime/ProfileTextRules.cs').read_text()
assert 'MapSemProfileEdit' in (web/'Runtime/ProfileEndpoints.cs').read_text() and 'MapSemProfiles' in program and 'MapSemProfiles' not in program.split('if (product is not null)')[0]  # 保存APIは実認証モードの登録の中だけ。demoには存在しない
assert 'AddSemProfileEdit' in program and 'AddSemProfileEdit' not in program.split('if (product is not null)')[0] and 'ProfileEdit' not in program.replace('AddSemProfileEdit','')  # 製品Program.csは登録の1行だけ
assert '/api/ui/profile/editor' in edit_endpoints and '/api/ui/profile/text' in edit_endpoints and 'MapGet' in edit_endpoints and 'MapPost' in edit_endpoints and 'RequireRateLimiting(Policy)' in edit_endpoints
assert '{id' not in edit_endpoints and 'RouteValues' not in edit_endpoints and 'Request.Query[' not in edit_endpoints and 'Request.Query.' not in edit_endpoints  # 対象IDを受け取らない（本人のセッションだけ）
assert 'AccountPasskeyEndpoints.SessionAsync' in edit_endpoints and 'JsonPostBoundary.ReadAsync' in edit_endpoints and 'BodyLimit = 64 * 1024' in edit_endpoints  # 通常セッション＋共通のPOST境界（64KiB）
assert 'BeginTransaction(deferred: false)' in edit_service and 'RowVersion == input.ExpectedVersion' in edit_service and 'ExecuteUpdateAsync' in edit_service and 'SessionValidAsync' in edit_service  # BEGIN IMMEDIATE＋条件付きUPDATE＋セッション再確認
assert 'ConcurrencyStamp' not in edit_service and 'ConcurrencyStamp' not in edit_endpoints and 'ConcurrencyStamp' not in edit_rules  # 版にConcurrencyStampを使わない
for source in (edit_service, edit_endpoints, edit_rules):
    assert 'Audits' not in source and 'Audit(' not in source and 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'Console.' not in source  # 監査・ログへ入力値を書かない
    assert 'Magick' not in source and 'ProfileImage.' not in source  # 画像の保存・変換は別ファイル（ProfileImage*）。文面側へ混ぜない
assert edit_service.count('db.ProfileImages')==1 and 'db.ProfileImages.AsNoTracking()' in edit_service  # 文面側の画像参照は編集用取得のimageVersion（読み取り専用）の1か所だけ
auth_project=(root/'src/Sem.Authentication/Sem.Authentication.csproj').read_text()
assert 'InternalsVisibleTo Include="Sem.Web"' in auth_project and 'Sem.Web/' not in ''.join(__import__('re').findall(r'<ProjectReference[^>]*>',auth_project))  # Sem.AuthenticationはSem.Webへ依存しない（InternalsVisibleToは依存ではない）
assert ci_runs('Sem.ProfileEdit.Checks') and (root/'docs/ui/PROFILE-SAVE-CONNECTION.ja.md').exists()
for source in (root/'src').rglob('*.cs'):
    assert 'tests/Sem.ProfileEdit' not in source.read_text(), source
# 個人の配色保存API（WP08-A）。実認証モードだけ・本人の行だけ・IDを受け取らない・版はUserThemePreferences.RowVersion・Auditsとログへ書かない。サイト・イベントの層は含めない。
appearance_service=(web/'Runtime/AppearanceEditService.cs').read_text()
appearance_endpoints=(web/'Runtime/AppearanceEditEndpoints.cs').read_text()
appearance_reader=(web/'Runtime/AppearanceReader.cs').read_text()
assert 'MapSemAppearanceEdit' in appearance_reader and 'MapSemAppearance' in program and 'MapSemAppearance' not in program.split('if (product is not null)')[0] and 'AppearanceEdit' not in program  # 保存APIは実認証モードの登録（MapSemAppearance／AddSemProfileEdit）の中だけ。demoには存在せず、製品Program.csは変更しない
assert 'AddSemAppearanceEdit' in edit_endpoints and '/api/ui/appearance/personal' in appearance_endpoints and 'MapPost' in appearance_endpoints and 'MapGet' not in appearance_endpoints and 'RequireRateLimiting(Policy)' in appearance_endpoints
assert '{id' not in appearance_endpoints and 'RouteValues' not in appearance_endpoints and 'Request.Query[' not in appearance_endpoints and 'Request.Query.' not in appearance_endpoints  # 対象IDを受け取らない（本人のセッションだけ）
assert 'ProfileEditEndpoints.Session' in appearance_endpoints and 'JsonPostBoundary.ReadAsync' in appearance_endpoints and 'BodyLimit = 4 * 1024' in appearance_endpoints and 'TryEnter("appearance-edit:"' in appearance_endpoints  # 通常セッション＋共通のPOST境界＋ユーザー別の流量制限
assert 'BeginTransaction(deferred: false)' in appearance_service and 'RowVersion == input.ExpectedVersion' in appearance_service and 'ExecuteUpdateAsync' in appearance_service and 'SessionValidAsync' in appearance_service  # BEGIN IMMEDIATE＋条件付きUPDATE＋セッション再確認
assert 'ExecuteDeleteAsync' not in appearance_service and 'Remove(' not in appearance_service  # 取消は行を消さない（版を戻さない）
assert 'EventThemePreferences' not in appearance_service and 'SiteThemePreferences' not in appearance_service and 'ThemeCatalogEntries.Add' not in appearance_service  # 個人の層だけ。サイト・イベント・カタログは書かない
for source in (appearance_service, appearance_endpoints):
    assert 'Audits' not in source and 'Audit(' not in source and 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'Console.' not in source  # 監査・ログへ書かない
assert ci_runs('Sem.AppearanceEdit.Checks') and (root/'docs/ui/APPEARANCE-SAVE-CONNECTION.ja.md').exists()
for source in (root/'src').rglob('*.cs'):
    assert 'tests/Sem.AppearanceEdit' not in source.read_text(), source
assert "fetch('/api/ui/appearance/personal'" in (web/'ProductUI/appearance-view.js').read_text() and 'localStorage' not in (web/'ProductUI/appearance-view.js').read_text() and 'sessionStorage' not in (web/'ProductUI/appearance-view.js').read_text()  # 保存は製品APIだけ。Web Storageを使わない
# 本人宛メッセージの既読保存API（WP08-B）。実認証モード（MapSemMessages／AddSemProfileEdit）だけ・UserIdを条件に含める・未読へ戻さない・一括既読なし・Auditsとログへ書かない。
read_service=(web/'Runtime/MessageReadEditService.cs').read_text()
read_endpoints=(web/'Runtime/MessageReadEditEndpoints.cs').read_text()
message_reader=(web/'Runtime/MessageReader.cs').read_text()
# 本人宛メッセージ一覧の閲覧：同順位は rowid 降順（後に書いた行が先。Idはランダムでページ境界の重複・欠落になるため使わない）。生SQLは一覧の1本だけで、補間文字列のパラメーター化のみ（LIKEなし・本文を選ばない）。
assert message_reader.count('SqlQuery<')==1 and message_reader.count('ORDER BY m."Created" DESC, m.rowid DESC')==1 and message_reader.count('LIMIT {take} OFFSET {skip}')==1 and 'OrderByDescending' not in message_reader and 'ThenByDescending' not in message_reader  # 並びはCreated降順→rowid降順・Skip/Takeは生SQLのLIMIT/OFFSETパラメーター
assert '$"""' in message_reader and ' LIKE ' not in message_reader and 'EF.Functions.Like' not in message_reader and 'FromSql' not in message_reader and 'ExecuteSql' not in message_reader and 'string.Format' not in message_reader and 'm."Body"' not in message_reader and 'WHERE m."UserId" = {actor}' in message_reader  # 補間文字列のパラメーター化だけ・LIKEなし・本文を取らない・本人へ限定
assert 'MapSemMessageReadEdit' in message_reader and 'MapSemMessages' in program and 'MapSemMessages' not in program.split('if (product is not null)')[0] and 'MessageRead' not in program  # 既読保存は実認証モードの登録の中だけ。demoには存在せず、製品Program.csは変更しない
assert 'AddSemMessageReadEdit' in edit_endpoints and '"/api/ui/messages/{id}/read"' in read_endpoints and 'MapPost' in read_endpoints and 'MapGet' not in read_endpoints and 'MapPut' not in read_endpoints and 'MapDelete' not in read_endpoints and 'MapMethods' not in read_endpoints and 'RequireRateLimiting(Policy)' in read_endpoints
assert 'ProfileEditEndpoints.Session' in read_endpoints and 'JsonPostBoundary.ReadAsync' in read_endpoints and 'TryEnter("message-read:"' in read_endpoints and 'QueryString.HasValue' in read_endpoints and 'no-store' in read_endpoints  # 通常セッション＋共通のPOST境界＋クエリ拒否＋no-store＋ユーザー別の流量制限
assert 'BeginTransaction(deferred: false)' in read_service and 'SessionValidAsync' in read_service and 'ExecuteUpdateAsync' in read_service and 'm.UserId == s.UserId' in read_service and 'm.ReadAt == null' in read_service  # BEGIN IMMEDIATE＋セッション再確認＋本人宛かつ未読の行だけの条件付きUPDATE
assert 'ReadAt, (long?)now' in read_service and 'SetProperty(m => m.ReadAt, (long?)null' not in read_service and 'ExecuteDeleteAsync' not in read_service and 'Remove(' not in read_service and 'Title' not in read_service and 'Body' not in read_service  # 既読時刻の設定だけ（未読へ戻さない・削除しない・件名／本文に触れない）
for source in (read_service, read_endpoints):
    assert 'Audits' not in source and 'Audit(' not in source and 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'Console.' not in source and 'ReadAll' not in source and 'read-all' not in source  # 監査・ログへ書かない・一括既読なし
assert ci_runs('Sem.MessageRead.Checks') and (root/'docs/ui/MESSAGE-READ-SAVE-CONNECTION.ja.md').exists()
for source in (root/'src').rglob('*.cs'):
    assert 'tests/Sem.MessageRead' not in source.read_text(), source
assert "'/read'" in adapter and 'sessionStorage' not in adapter and 'localStorage' not in (web/'ProductUI/message-view.js').read_text()  # 既読保存は製品APIだけ。Web Storageを使わない
# プロフィール画像の保存・削除API（WP06 PR②）。実認証モードだけ・本人の行だけ・IDを受け取らない・Auditsとログへ書かない・画像の版はProfileImages.RowVersion（文面と独立）。
image_service=(web/'Runtime/ProfileImageService.cs').read_text()
image_endpoints=(web/'Runtime/ProfileImageEndpoints.cs').read_text()
image_processor=(web/'Runtime/ProfileImageProcessor.cs').read_text()
assert 'MapSemProfileImage' in (web/'Runtime/ProfileEndpoints.cs').read_text() and 'AddSemProfileImage' in edit_endpoints and 'ProfileImage' not in program  # 画像APIは実認証モードの登録（MapSemProfiles／AddSemProfileEdit）の中だけ。製品Program.csは変更しない
assert 'Image' not in program.split('if (product is not null)')[0].replace('ProfileImage','')  # demoの登録に画像APIを含めない
assert 'MapPost(Route' in image_endpoints and 'MapDelete(Route' in image_endpoints and 'Route = "/api/ui/profile/image"' in image_endpoints and 'RequireRateLimiting(Policy)' in image_endpoints
assert '{id' not in image_endpoints and 'RouteValues' not in image_endpoints and 'Request.Query[' not in image_endpoints and 'Request.Query.' not in image_endpoints and 'Request.Form' not in image_endpoints and 'ReadFormAsync' not in image_endpoints and 'IFormFile' not in image_endpoints  # 対象IDを受け取らない・multipartを使わない
assert 'ProfileEditEndpoints.Session' in image_endpoints and 'MaxInputBytes' in image_endpoints and 'settings.PublicOrigin' in image_endpoints and 'X-CSRF-TOKEN' in image_endpoints and 'ValidateRequestAsync' in image_endpoints  # 通常セッション＋Origin・CSRF・Antiforgery
assert 'BeginTransaction(deferred: false)' in image_service and 'RowVersion == expected' in image_service and 'ExecuteUpdateAsync' in image_service and 'SessionValidAsync' in image_service and 'db.UserProfiles' not in image_service  # BEGIN IMMEDIATE＋条件付き更新＋セッション再確認。文面の版へ触れない
assert 'ConcurrencyStamp' not in image_service and 'ConcurrencyStamp' not in image_endpoints
for source in (image_service, image_endpoints, image_processor):
    assert 'Audits' not in source and 'Audit(' not in source and 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # 監査・ログへ画像・ファイル名を書かない
    assert 'FileName' not in source and 'Content-Disposition' not in source and 'ContentDisposition' not in source  # ファイル名を扱わない
assert 'Magick' not in image_service and 'Magick' not in image_endpoints  # 画像ライブラリの利用は変換器（ProfileImageProcessor）だけ
assert 'rights="none" pattern="*"' in image_processor and 'Strip()' in image_processor and 'AutoOrient()' in image_processor and 'ResourceLimits.Area' in image_processor and 'FrameCount = 1' in image_processor  # ポリシーで形式を限定・メタデータ除去・EXIF回転・リソース制限・先頭フレームのみ
assert 'tests/Sem.ProfileImage' not in ''.join(p.read_text() for p in (root/'src').rglob('*.cs'))
sem_web_project=(web/'Sem.Web.csproj').read_text()
assert 'Magick.NET-Q8-AnyCPU' in sem_web_project and all('Magick' not in (root/'src'/n/f'{n}.csproj').read_text() for n in ('Sem.Authentication','Sem.Storage','Sem.Hosting'))  # 画像ライブラリはSem.Webだけ
assert ci_runs('Sem.ProfileImage.Checks')
# プロフィールQR（WP07 PR①）。実認証モードだけ・本人の行だけ・平文トークンを保存／記録しない・resolveは読み取り専用・QRライブラリは ProfileQr*.cs だけ。受付QR（WP19）とは共用しない。
qr_service=(web/'Runtime/ProfileQrService.cs').read_text()
qr_endpoints=(web/'Runtime/ProfileQrEndpoints.cs').read_text()
qr_svg=(web/'Runtime/ProfileQrSvg.cs').read_text()
assert 'MapSemProfileQr' in (web/'Runtime/ProfileEndpoints.cs').read_text() and 'AddSemProfileQr' in edit_endpoints and 'ProfileQr' not in program  # QR APIは実認証モードの登録（MapSemProfiles／AddSemProfileEdit）の中だけ。製品Program.csは変更しない
assert 'Qr' not in program.split('if (product is not null)')[0]  # demoの登録にQR APIを含めない
assert 'Route = "/api/ui/profile/qr"' in qr_endpoints and 'ResolveRoute = "/api/ui/profile-qr/resolve"' in qr_endpoints and 'MapGet(Route' in qr_endpoints and qr_endpoints.count('MapPost(')==2 and qr_endpoints.count('RequireRateLimiting(')==3
assert '{id' not in qr_endpoints and 'RouteValues' not in qr_endpoints and 'Request.Query[' not in qr_endpoints and 'Request.Query.' not in qr_endpoints and 'ProfileEditEndpoints.Session' in qr_endpoints and qr_endpoints.count('JsonPostBoundary.ReadAsync')==2  # 本人側は対象IDを受け取らない・通常セッション・共通のPOST境界
assert 'Request.Host' not in qr_endpoints and 'Request.Host' not in qr_service and 'settings.PublicOrigin' in qr_endpoints  # 公開オリジンは設定済みの値だけ
assert 'BeginTransaction(deferred: false)' in qr_service and 'RowVersion == expected' in qr_service and 'ExecuteUpdateAsync' in qr_service and 'SessionValidAsync' in qr_service and 'ProfileQRLinkIssued' in qr_service and 'ConcurrencyStamp' not in qr_service  # BEGIN IMMEDIATE＋条件付きUPDATE＋セッション再確認＋同じトランザクションの監査
assert 'Prefix = "profile-qr:"' in qr_service and 'RandomNumberGenerator.GetBytes(32)' in qr_service and 'WebEncoders.Base64UrlEncode' in qr_service and 'HashOf(token)' in qr_service  # 接頭辞付きハッシュだけを保存。受付QR（EventParticipantQr）の表・接頭辞を使わない
assert 'EventParticipantQr' not in qr_service and 'EventQrRead' not in qr_service and 'event-qr' not in qr_service
resolve_body=qr_service.split('public async Task<ProfileQrPublicView?> ResolveAsync')[1]
assert 'SaveChanges' not in resolve_body and 'ExecuteUpdate' not in resolve_body and 'ExecuteDelete' not in resolve_body and 'Audits' not in resolve_body and 'BeginTransaction(deferred: true)' in resolve_body  # 公開解決は読み取り専用（期限を延長しない）
assert qr_service.count('db.Audits.Add(')==1 and 'Token' not in qr_service.split('db.Audits.Add(')[1].split(';')[0] and 'hash' not in qr_service.split('db.Audits.Add(')[1].split(';')[0]  # 監査へトークン・ハッシュを渡さない
for source in (qr_service, qr_endpoints, qr_svg):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへトークンを出さない
    assert 'FromQuery' not in source and 'Cookie' not in source  # トークンはURL・Cookieに置かない
assert 'qrSvg = ProfileQrSvg.Create' in qr_endpoints and 'QrCode.EncodeText' in qr_svg and 'QrCode.Ecc.Quartile' in qr_svg and '<script' not in qr_svg and 'href' not in qr_svg  # QRはサーバー側のSVG（誤り訂正はM以上・固定構造）
for source in (root/'src').rglob('*.cs'):
    if '/obj/' in str(source) or source.name.startswith('ProfileQr'): continue
    assert 'Net.Codecrete' not in source.read_text(), source  # QRライブラリの利用は ProfileQr*.cs だけ
assert 'Net.Codecrete.QrCodeGenerator' in sem_web_project and all('Codecrete' not in (root/'src'/n/f'{n}.csproj').read_text() for n in ('Sem.Authentication','Sem.Storage','Sem.Hosting'))  # QRライブラリはSem.Webだけ
assert (root/'docs/ui/PROFILE-QR-CONNECTION.ja.md').exists() and 'tests/Sem.ProfileEdit' not in ''.join(p.read_text() for p in (root/'src').rglob('*.cs') if '/obj/' not in str(p))

# 全体管理者によるイベント作成API（WP09 PR①）。実認証モード（MapSemEventList／AddSemProfileEdit）だけ・IDをクライアントから受けない・IsAdminを毎回DBで確認・Auditsへ題名等を書かない・migrationなし。
create_service=(web/'Runtime/EventCreationService.cs').read_text()
create_endpoints=(web/'Runtime/EventCreationEndpoints.cs').read_text()
list_endpoints=(web/'Runtime/EventListEndpoints.cs').read_text()
assert 'MapSemEventCreation' in list_endpoints and 'MapSemEventList' in program and 'MapSemEventList' not in program.split('if (product is not null)')[0] and 'EventCreation' not in program and 'EventAdmin' not in program  # 作成APIは実認証モードの登録（MapSemEventList／AddSemProfileEdit）の中だけ。demoには存在せず、製品Program.csは変更しない
assert 'AddSemEventAdmin' in edit_endpoints and '/api/ui/events"' in create_endpoints and '/api/ui/event-creation/editor' in create_endpoints and create_endpoints.count('MapPost')==1 and create_endpoints.count('RequireRateLimiting(Policy)')==2
assert 'RouteValues' not in create_endpoints and 'Request.Query[' not in create_endpoints and 'Request.Query.' not in create_endpoints and '{id' not in create_endpoints  # 対象・イベントIDをクライアントから受け取らない
assert 'ProfileEditEndpoints.Session' in create_endpoints and 'JsonPostBoundary.ReadAsync' in create_endpoints and 'TryEnter("event-admin-"' in create_endpoints and 'AuthorizeAsync' in create_endpoints  # 通常セッション＋共通のPOST境界＋ユーザー別の流量制限＋入力検査より先の権限確認
assert 'Guid.NewGuid().ToString()' in create_service and 'Id = eventId' in create_service and 'input.Id' not in create_service and 'EventId' not in ''.join(__import__('re').findall(r'record EventCreationInput[^;]*;',create_service))  # イベントIDはサーバー生成。入力のレコードにIDを持たない
assert 'IsAdmin' in create_service and 'u.Enabled' in create_service and 'u.EmailConfirmed' in create_service and 'u.SecurityStamp == s.Stamp' in create_service and 'RevokedAuthSessions' in create_service and 'ClaimTypes' not in create_service and 'IsInRole' not in create_service  # 全体管理者はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in create_service and 'RollbackAsync' in create_service and 'AuthorizeCoreAsync(s, ct)' in create_service  # BEGIN IMMEDIATE＋トランザクション内の権限再確認＋全体Rollback
assert 'new Audit {' in create_service and 'Title' not in create_service.split('new Audit {',1)[1].split('};',1)[0].replace('AuditDetailText.Name(input.Title)', '') and 'Location' not in create_service.split('new Audit {',1)[1].split('};',1)[0] and 'evc:' in create_service  # Auditsへ題名・場所を書かない。冪等キーはAudit.Id（migrationなし）
for forbidden in ('EventAdmins','EventThemePreferences','EventHeaderImages','EventReceptionStates','EventProgressStates','NotificationScheduleStates','ExecuteDeleteAsync','ExecuteUpdateAsync'):
    assert forbidden not in create_service, forbidden  # 担当管理者・テーマ・ヘッダー画像・各種状態行は作らず、既存行を更新・削除しない
for source in (create_service, create_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
assert ci_runs('Sem.EventAdmin.Checks') and (root/'docs/ui/EVENT-CREATE-CONNECTION.ja.md').exists() and "SEM_FOCUSED_EVENT_ADMIN: '1'" in workflow
for source in (root/'src').rglob('*.cs'):
    assert 'tests/Sem.EventAdmin' not in source.read_text(), source
view=(web/'ProductUI/event-view.js').read_text()
create_ui=view.split('全体管理者によるイベント作成',1)[1]
assert "fetch('/api/ui/events'" in create_ui and "fetch('/api/auth/csrf'" in create_ui and 'localStorage' not in create_ui and 'sessionStorage' not in create_ui and 'randomUUID' in create_ui  # 保存は製品APIだけ。Web Storageを使わず、operationIdはクライアントで生成
assert "'/api/ui/event-creation/editor'" in (web/'ProductUI/authentication.js').read_text() and 'person.isAdmin' in (web/'ProductUI/authentication.js').read_text()
assert 'event-view' not in (web/'wwwroot/index.html').read_text() and not (web/'wwwroot/event-view.js').exists()  # 製品UIはdemoの配布物へ含めない
# 担当管理者によるイベント概要の保存API（WP09 PR②）。実認証モード（MapSemEventOverview）だけ・担当／全体管理者をDBで毎回確認・非担当は404・版照合の条件付き更新・内容を監査へ書かない・画像／担当／フェーズは触らない・migrationなし。
overview_service=(web/'Runtime/EventOverviewEditService.cs').read_text()
overview_endpoints=(web/'Runtime/EventOverviewEditEndpoints.cs').read_text()
overview_reader=(web/'Runtime/EventOverviewReader.cs').read_text()
assert 'MapSemEventOverviewEdit' in overview_reader and 'MapSemEventOverviewEdit' not in program and 'EventOverviewEdit' not in program and 'AddScoped<EventOverviewEditService>' in create_endpoints  # 概要の保存は既存の概要読取の登録の中（実認証モードだけ）。demoと製品Program.csには現れない
assert overview_endpoints.count('MapPost')==1 and '/api/ui/events/{id}/overview"' in overview_endpoints and 'MapGet' not in overview_endpoints and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in overview_endpoints
assert 'ProfileEditEndpoints.Session' in overview_endpoints and 'JsonPostBoundary.ReadAsync' in overview_endpoints and 'TryEnter("event-overview-save:"' in overview_endpoints and 'AuthorizeAsync' in overview_endpoints and 'StatusCodes.Status404NotFound' in overview_endpoints  # 通常セッション＋共通のPOST境界＋ユーザー別の流量制限＋入力検査より先の権限確認（非担当は404）
assert 'u.IsAdmin' in overview_service and 'x.Admins' in overview_service and 'u.Enabled' in overview_service and 'u.EmailConfirmed' in overview_service and 'u.SecurityStamp == s.Stamp' in overview_service and 'RevokedAuthSessions' in overview_service and 'ClaimTypes' not in overview_service and 'IsInRole' not in overview_service  # 担当／全体管理者はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in overview_service and 'RollbackAsync' in overview_service and 'ExecuteUpdateAsync' in overview_service and 'RowVersion == input.ExpectedVersion' in overview_service and 'rows != 1' in overview_service  # BEGIN IMMEDIATE＋版照合の条件付き更新（1行確認）＋全体Rollback
overview_code=''.join(l for l in overview_service.splitlines(True) if not l.strip().startswith('//'))
assert 'new Audit {' in overview_code and not any(w in overview_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('Title','Description','Location','Announcement'))  # Auditsの列へ生の入力を書かない（Detailは下の項目名の要約だけ）
assert 'Detail = ChangeDetail(e, input, theme)' in overview_code and 'AuditDetailText.Summary' in overview_code and 'e.Description != i.Description' in overview_code and 'AuditDetailText.Name(e.Title)' in overview_code and all(w not in ''.join(l for l in overview_code.splitlines() if 'parts.Add' in l) for w in ('i.Description','i.AnnouncementMessage','i.Location','i.LocationUrl'))  # N04第3段階：概要のDetailは項目名だけ（本文・URL・場所の値を入れない。タイトルだけ旧→新）
for forbidden in ('.EventHeaderImages','.EventAdmins','db.Phases','ManualPhaseOverride','PhaseKind','ExecuteDeleteAsync','EventPartDefinitions.Add','EventSpectators.Add','SongParts.Add','.Remove('):
    assert forbidden not in overview_code, forbidden  # 画像・担当・フェーズ・参加者・パート・手動切替を書かない・消さない
for source in (overview_service, overview_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
assert ci_runs('Sem.EventAdmin.Checks') and (root/'docs/ui/EVENT-OVERVIEW-SAVE-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/OverviewChecks.cs').exists()
# 担当管理者によるフェーズ管理API（WP10 PR①）。実認証モード（MapSemEventOverview経由）だけ・担当／全体管理者をDBで毎回確認・非担当は404・Effectiveを再利用・IDをクライアントから受けない・概要の版を動かさない・Auditsへ内容を書かない。
phase_service=(web/'Runtime/EventPhaseEditService.cs').read_text()
phase_endpoints=(web/'Runtime/EventPhaseEditEndpoints.cs').read_text()
phase_code=''.join(l for l in phase_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemEventPhases' in overview_reader and 'MapSemEventPhases' not in program and 'EventPhase' not in program and 'AddScoped<EventPhaseEditService>' in create_endpoints  # フェーズ管理は既存の概要読取の登録（実認証モードだけ）に載る
assert phase_endpoints.count('MapPost')==1 and phase_endpoints.count('MapGet')==1 and '/api/ui/events/{id}/phases"' in phase_endpoints and '/api/ui/events/{id}/phases/editor"' in phase_endpoints and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in phase_endpoints and 'RequireRateLimiting(EventDetailEndpoints.ReadPolicy)' in phase_endpoints
assert 'ProfileEditEndpoints.Session' in phase_endpoints and 'JsonPostBoundary.ReadAsync' in phase_endpoints and 'TryEnter("event-phase-save:"' in phase_endpoints and 'AuthorizeAsync' in phase_endpoints and 'StatusCodes.Status404NotFound' in phase_endpoints and 'BodyLimit = 64 * 1024' in phase_endpoints
assert 'u.IsAdmin' in phase_service and 'x.Admins' in phase_service and 'u.Enabled' in phase_service and 'u.EmailConfirmed' in phase_service and 'u.SecurityStamp == s.Stamp' in phase_service and 'RevokedAuthSessions' in phase_service  # 権限は毎回DB
assert 'BeginTransaction(deferred: false)' in phase_service and 'RollbackAsync' in phase_service and 'ExecuteUpdateAsync' in phase_service and 'rows != 1' in phase_service  # BEGIN IMMEDIATE・行数確認・巻き戻し
assert 'EventListReader.Effective(' in phase_service and 'IsActive' in phase_service and 'DeletedAt' in phase_service and '"active-phase"' in phase_service  # 判定は既存のEffectiveを再利用・論理削除・有効中の削除は409
assert 'Remove(' not in phase_code and 'RemoveRange' not in phase_code and 'ExecuteDeleteAsync' not in phase_code and 'DELETE' not in phase_code  # 物理削除しない
assert 'RowVersion' not in phase_code  # SessionEvent.RowVersion（概要の版）を更新しない・読まない
assert 'Guid.NewGuid()' in phase_code and 'input.Id' not in phase_code and 'EventId' not in ''.join(__import__('re').findall(r'record EventPhaseSaveInput[^;]*;',phase_service))  # 新フェーズのIDはサーバー生成。入力にイベントIDを持たない
assert 'new Audit {' in phase_code and not any(w in phase_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('Name','Title','ActivateAt','DeactivateAt','MaxPicks'))  # Auditsの列へ生の入力を書かない（Detailは下の要約だけ）
assert 'Detail = actions[i].Detail' in phase_code and 'static string DetailName' in phase_code and 'static string Summary' in phase_code and 'DetailNameMax = 40, DetailMax = 1000' in phase_code and 'ActivateAt' not in ''.join(l for l in phase_code.splitlines() if 'Summary(' in l or 'DetailName(' in l)  # N04第2段階：Detailはサーバー組立の短い要約（名称は40字・全体1000字・日時を含めない）
for source in (phase_service, phase_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
assert (root/'docs/ui/EVENT-PHASE-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/PhaseChecks.cs').exists()
# 担当管理者によるタイムテーブル編集API（WP12 PR①）。実認証モード（MapSemEventOverview経由）だけ・権限をDBで毎回確認・非担当は404・TimetableCalculatorを再利用・計算結果を保存しない・SessionEvent.RowVersionを更新しない・SongPartsの削除は未登録の枠だけ・論理削除・Auditsへ内容を書かない。
tt_service=(web/'Runtime/EventTimetableEditService.cs').read_text()
tt_endpoints=(web/'Runtime/EventTimetableEditEndpoints.cs').read_text()
tt_code=''.join(l for l in tt_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemEventTimetable' in overview_reader and 'MapSemEventTimetable' not in program and 'EventTimetable' not in program and 'AddScoped<EventTimetableEditService>' in create_endpoints  # タイムテーブル編集は既存の概要読取の登録（実認証モードだけ）。demoと製品Program.csには現れない
assert tt_endpoints.count('MapPost')==1 and tt_endpoints.count('MapGet')==1 and '/api/ui/events/{id}/timetable"' in tt_endpoints and '/api/ui/events/{id}/timetable/editor"' in tt_endpoints and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in tt_endpoints and 'RequireRateLimiting(EventDetailEndpoints.ReadPolicy)' in tt_endpoints
assert 'ProfileEditEndpoints.Session' in tt_endpoints and 'JsonPostBoundary.ReadAsync' in tt_endpoints and 'TryEnter("event-timetable-save:"' in tt_endpoints and 'AuthorizeAsync' in tt_endpoints and 'StatusCodes.Status404NotFound' in tt_endpoints and 'BodyLimit = 256 * 1024' in tt_endpoints
assert 'u.IsAdmin' in tt_service and 'x.Admins' in tt_service and 'u.Enabled' in tt_service and 'u.EmailConfirmed' in tt_service and 'u.SecurityStamp == s.Stamp' in tt_service and 'RevokedAuthSessions' in tt_service  # 権限は毎回DB
assert 'BeginTransaction(deferred: false)' in tt_service and 'RollbackAsync' in tt_service and 'ExecuteUpdateAsync' in tt_service and '!= 1)' in tt_service  # BEGIN IMMEDIATE・行数確認・巻き戻し
assert 'TimetableCalculator.Calculate(' in tt_code and 'static CalculatedTimetable' not in tt_code and 'CeilMinute' not in tt_code and 'AddSeconds' not in tt_code  # 連鎖計算は既存の TimetableCalculator.Calculate を再利用（複製しない）
assert 'RowVersion' not in tt_code and 'SessionEvents.Add' not in tt_code  # SessionEvent.RowVersion（概要の版）・SongPart.RowVersionを読まない・更新しない（内容版は別）
assert 'AssignedUserId' in tt_code and tt_code.count('ExecuteDeleteAsync')==1 and 'x.AssignedUserId == null).ExecuteDeleteAsync' in tt_code and 'DELETE' not in tt_code and 'Remove(' not in tt_code and 'RemoveRange' not in tt_code  # SongPartsの削除は AssignedUserId IS NULL 条件付きの1箇所だけ。他の物理削除なし
assert 'DeletedAt' in tt_code and 'db.TimeParts.Where' in tt_code and 'db.Songs.Where' in tt_code and 'x.DeletedAt, deletedAt' in tt_code  # TimeParts／Songsは DeletedAt の論理削除
assert 'Guid.NewGuid()' in tt_code and 'input.Id' not in tt_code and 'EventId' not in ''.join(__import__('re').findall(r'record EventTimetableSaveInput[^;]*;',tt_service))  # 新しい行のIDはサーバー生成。入力にイベントIDを持たない
assert 'new Audit {' in tt_code and not any(w in tt_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('Title','Artist','Seconds','Parts','Name'))  # Auditsへ内容を書かない
assert 'KeyPrefix = "evt:"' in tt_service and 'ProfileQrService.Format' in tt_service  # 冪等キーの接頭辞・ミリ秒固定幅UTCの保存
for source in (tt_service, tt_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
assert (root/'docs/ui/EVENT-TIMETABLE-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/TimetableChecks.cs').exists() and 'TimetableChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text()
# タイムテーブル編集UI（WP12 PR③）。製品API（GET .../timetable/editor・POST .../timetable）だけを使い、Web Storage・mockの模擬保存・デモ時計を使わない・曲名等はescして文字として表示する・
# 連鎖計算のJS移植は表示専用（サーバーが最終判断）・保存順は概要→フェーズ→タイムテーブル（例外だけタイムテーブルが先）・編集中は自動再取得とフォーカス復帰の再取得を止める・新しいJSファイルを作らない。
tt_ui=''.join(l for l in view.split('タイムテーブル編集（WP12 PR③）',1)[1].split(" const overviewKeys=",1)[0].splitlines(True) if not l.strip().startswith('//'))
assert "'/timetable/editor'" in tt_ui and "'timetable',cache" in tt_ui and 'createUuid()' in tt_ui and 'overviewSend(' in tt_ui  # 保存・取得は製品APIだけ。operationIdはクライアントで生成し、CSRFは概要・フェーズと同じ経路
for forbidden in ('localStorage','sessionStorage','DemoClock','demoClock','MockRevision','db.events','innerText','insertAdjacentHTML','document.write','eval(','new Function'):
    assert forbidden not in tt_ui, forbidden  # Web Storage・デモ時計・mockの模擬保存を使わない
assert 'esc(r.title)' in tt_ui and 'esc(r.artist)' in tt_ui and 'esc(d.name)' in tt_ui and 'esc(r.title+' in tt_ui  # 曲名・アーティスト・パート名は文字として表示する
assert 'function timetableCalc(' in tt_ui and "ttShown()" in tt_ui and 'base.timetable' in tt_ui  # JS移植は表示専用。保存済みの状態はサーバー計算済みの行を表示
assert "['タイムテーブル','概要','フェーズ']" in view and "['概要','フェーズ','タイムテーブル']" in view and "['フェーズ','概要','タイムテーブル']" in view and 'phaseFirst(d,p)' in view and 'ttFirst(d,t)' in view and 'window.confirm(' in view and "'/timetable'" not in view.replace("'timetable',cache","")  # 保存順（例外はタイムテーブルが先）・超過の確認
assert adapter.count('window.SemEventView.editing()')==2 and 'timetableApply' in adapter and 'closeTimetable' in adapter and "dataset.timetableEditor!=='true'&&dialog.dataset.questionEditor!=='true'&&dialog.dataset.releaseEditor!=='true')dialog.close()" in adapter  # 編集中は自動再取得・フォーカス復帰の再取得を止める。モーダルは専用の配線
assert sorted(f.name for f in (web/'ProductUI').glob('*.js'))==['account-view.js','admin-users-view.js','appearance-view.js','authentication.js','camera-scan.js','checkin-item-view.js','datetime-picker.js','event-preset-view.js','event-view.js','first-setup-view.js','invitation-administration-view.js','invitation-view.js','mail-settings-view.js','mail-template-view.js','maintenance-view.js','message-view.js','migration-view.js','notification-view.js','profile-view.js','push-worker.js','recovery-view.js','registration-view.js','setup-view.js']  # 新しいJSファイルを作らない（配布許可リストの変更が要る）。例外：WP24 PR④の push-worker.js は配布許可リスト（Program.cs）を通さず MapSemPush が /push-worker で配る。初回設定Web化 PR⑤の first-setup-view.js は通常ホストでは配らず、初期化待ちホスト（FirstSetupHost）だけが公開OriginのHTTPSに配る。migration自動適用 PR⑤の migration-view.js は通常ホストでは配らず、メンテナンスホストの MaintenanceAdmin が管理者にだけ配る。更新の流れの見直し PR③の maintenance-view.js は通常ホストでは配らず、MaintenanceAdmin がコードの経路のある保留中（と管理者の保留画面）だけ配る
assert (root/'scripts/event-timetable-browser.cjs').exists() and "SEM_FOCUSED_EVENT_TIMETABLE" in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_EVENT_TIMETABLE: '1'" in workflow
# イベント設問の編集UI（WP13 PR②）。製品API（GET/POST .../questions）だけを使い、Web Storage・デモ時計・mockの模擬保存を使わず、質問文はescして表示する。保存順は概要→フェーズ→タイムテーブル→設問（設問は常に最後）・編集中は自動再取得を止める（既存のediting）・回答の値は取得しない。
qs_ui=''.join(l for l in view.split('イベント設問（WP13 PR②）',1)[1].split(" // ---- イベント設問の回答一覧（管理者のみ）",1)[0].splitlines(True) if not l.strip().startswith('//'))
assert "'/questions/editor'" in qs_ui and "'questions',cache" in qs_ui and 'createUuid()' in qs_ui and 'overviewSend(' in qs_ui  # 保存・取得は製品APIだけ。operationIdはクライアントで生成し、CSRFは概要・フェーズ・タイムテーブルと同じ経路
for forbidden in ('localStorage','sessionStorage','DemoClock','demoClock','MockRevision','db.events','db.Questions','innerText','insertAdjacentHTML','document.write','eval(','new Function','hasAnswers:q.value','answers'):
    assert forbidden not in qs_ui, forbidden  # Web Storage・デモ時計・mockの模擬保存を使わず、回答の値・回答者を扱わない
assert 'esc(q.text)' in qs_ui and "id:q.id||null" in qs_ui and "'設問':q&&{run:c=>qsStep(q,c)" in view and ",'設問','登録の解除','ヘッダー画像','担当管理者'].filter(n=>all[n])" in view  # 質問文は文字として表示・新規はid:null（クライアントはIDを作らない）・設問→登録の解除→ヘッダー画像→担当管理者（担当管理者が最後）
assert "['概要','フェーズ','タイムテーブル']),'設問','登録の解除','ヘッダー画像','担当管理者']" in view and 'questionApply' in adapter and 'closeQuestion' in adapter and "dataset.questionEditor!=='true'&&dialog.dataset.releaseEditor!=='true')dialog.close()" in adapter  # 例外規則でも設問→登録の解除→担当管理者の順・モーダルは専用の配線
assert 'qsReset();' in view and 'qsMount(v,options)' in view and 'questionEditor' in view  # 編集modeの終了・失効で下書きを破棄し、区画は編集modeだけ
assert (root/'scripts/event-question-browser.cjs').exists() and "SEM_FOCUSED_EVENT_QUESTIONS" in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_EVENT_QUESTIONS: '1'" in workflow
# イベント設問の回答一覧（管理者のみ）のUI。製品API（GET .../questions/answers）だけを手動の「最新を取得」で呼ぶ（自動再取得・定期取得なし）・応答は厳密なバリデーターを通ったものだけ・表示名と回答は esc 経由の文字・端末ストレージ／メール／内部IDを扱わない・失敗は区画内の表示と再試行だけで設問の下書きに触れない。
ans_ui=''.join(l for l in view.split(' // ---- イベント設問の回答一覧（管理者のみ）',1)[1].split(" // ---- 管理者による登録の解除（WP16 PR④）",1)[0].splitlines(True) if not l.strip().startswith('//'))
assert "'/questions/answers'" in ans_ui and "ansKeys='questions,truncated'" in ans_ui and "ansQKeys='answers,disabled,text,truncated,type'" in ans_ui and "ansAKeys='at,displayName,userId,value'" in ans_ui and 'ansValid(v)' in ans_ui and "cache:'no-store'" in ans_ui and 'signal:c.signal' in ans_ui
assert 'esc(x.displayName)' in ans_ui and 'esc(x.value)' in ans_ui and 'esc(q.text)' in ans_ui and "id=\"answers-fetch\"" in ans_ui and "id=\"answers-retry\"" in ans_ui
for forbidden in ('localStorage','sessionStorage','indexedDB','document.cookie','innerText','insertAdjacentHTML','document.write','eval(','new Function','setInterval','setTimeout','mail','Mail','x.userId','UserId','method:','qsPaint','overviewPaint'):
    assert forbidden not in ans_ui, forbidden  # 端末へ保存せず・定期取得せず・メール／内部IDを扱わず・書込みをせず・設問の下書きの再描画を起こさない
assert ans_ui.count('fetch(')==1 and ans_ui.count("'/api/ui/events/'")==1  # 回答一覧の取得はこの1か所だけ（GET）
assert 'ansPaint(s)' in ans_ui and 'qsReset' in view and 'qs.ans?.controller?.abort()' in view  # 取得は編集modeを離れると中断・破棄する
# 担当管理者によるイベント設問管理API（WP13 PR①）。実認証モード（MapSemEventOverview経由）だけ・権限をDBで毎回確認・非担当は404・設問IDの突き合わせ（消し忘れ＝削除にしない）・回答（EventQuestionAnswers）に書かない・値を読まない・SessionEvent.RowVersionを更新しない・物理削除しない・Auditsへ内容を書かない。
q_service=(web/'Runtime/EventQuestionEditService.cs').read_text()
q_endpoints=(web/'Runtime/EventQuestionEditEndpoints.cs').read_text()
q_code=''.join(l for l in q_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemEventQuestions' in overview_reader and 'MapSemEventQuestions' not in program and 'EventQuestion' not in program and 'AddScoped<EventQuestionEditService>' in create_endpoints  # 設問管理は既存の概要読取の登録（実認証モードだけ）に載り、demoと製品Program.csには現れない
assert q_endpoints.count('MapPost')==1 and q_endpoints.count('MapGet')==1 and '/api/ui/events/{id}/questions"' in q_endpoints and '/api/ui/events/{id}/questions/editor"' in q_endpoints and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in q_endpoints and 'RequireRateLimiting(EventDetailEndpoints.ReadPolicy)' in q_endpoints
assert 'ProfileEditEndpoints.Session' in q_endpoints and 'JsonPostBoundary.ReadAsync' in q_endpoints and 'TryEnter("event-question-save:"' in q_endpoints and 'AuthorizeAsync' in q_endpoints and 'StatusCodes.Status404NotFound' in q_endpoints and 'BodyLimit = 32 * 1024' in q_endpoints and 'QuestionSaveUserPermitLimit' in create_endpoints
assert 'u.IsAdmin' in q_service and 'x.Admins' in q_service and 'u.Enabled' in q_service and 'u.EmailConfirmed' in q_service and 'u.SecurityStamp == s.Stamp' in q_service and 'RevokedAuthSessions' in q_service  # 権限は毎回DB
assert 'BeginTransaction(deferred: false)' in q_service and 'RollbackAsync' in q_service and 'ExecuteUpdateAsync' in q_service and 'count != 1' in q_service  # BEGIN IMMEDIATE・行数確認・巻き戻し
assert '"questionId"' in q_service and 'live.Keys.Any(id => !deletedSet.Contains(id)' in q_service and '"questionAnswered"' in q_service and 'EventId == eventId' in q_service  # 設問Idの突き合わせ（消し忘れ＝削除にしない）・回答のある設問は409・イベント内に限る
assert 'EventQuestionAnswers.Any(a => a.QuestionId == id)' in q_service  # 削除の更新条件にも「回答の行が無い」を含める（二重の防御）
assert 'Guid.NewGuid()' in q_code and 'input.Id' not in q_code and 'EventId' not in ''.join(__import__('re').findall(r'record EventQuestionSaveInput[^;]*;',q_service))  # 新設問のIDはサーバー生成。入力にイベントIDを持たない
for forbidden in ('Remove(','RemoveRange','ExecuteDeleteAsync','DELETE','EventQuestionAnswers.Add','EventQuestionAnswers.Remove','EventQuestionAnswers.Update','a.Value','.Value ','RowVersion','db.Phases','db.Songs','SongParts','EventPartDefinitions','db.EventAdmins','.EventAdmins.Add','EventThemePreferences','ExecuteUpdateAsync(u => u.SetProperty(x => x.'):
    assert forbidden not in q_code, forbidden  # 物理削除しない・回答に書かない／値を読まない・SessionEvent.RowVersion・フェーズ・曲・担当管理者に触れない
assert 'new Audit {' in q_code and not any(w in q_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('Text','Name','Title','Value'))  # Auditsへ質問文などの内容を書かない
for source in (q_service, q_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
assert (root/'docs/ui/EVENT-QUESTION-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/QuestionChecks.cs').exists()
# 担当管理者の割当の編集UI（WP14 PR②）。製品API（GET .../admins/editor・POST .../admins・POST .../admins/candidates）だけを使い、Web Storage・デモ時計・mockの模擬保存を使わず、表示名はescして表示する。メールは扱わない。保存は担当管理者が最後（自己解除で権限を失う前に他を保存）・自己解除は確認・ProductUIの新規JSは作らない。
ad_ui=''.join(l for l in view.split('イベント限定管理者設定（WP14 PR②）',1)[1].split(" const overviewKeys=",1)[0].splitlines(True) if not l.strip().startswith('//'))
assert "'/admins/editor'" in ad_ui and "'admins',cache" in ad_ui and "'admins/candidates'" in ad_ui and 'createUuid()' in ad_ui and 'overviewSend(' in ad_ui
for forbidden in ('localStorage','sessionStorage','DemoClock','demoClock','MockRevision','db.events','db.users','innerText','insertAdjacentHTML','document.write','eval(','new Function','Email','.email','email:'):
    assert forbidden not in ad_ui, forbidden  # Web Storage・デモ時計・mockの模擬保存を使わず、メールを扱わない
assert 'esc(a.displayName)' in ad_ui and 'esc(u.displayName)' in ad_ui and "==='displayName,userId'" in ad_ui and "==='adminVersion,admins,canManage'" in ad_ui.replace("adKeys='adminVersion,admins,canManage'","==='adminVersion,admins,canManage'")  # 表示名は文字として表示・応答の形は厳密に照合
assert "'担当管理者':a&&{run:c=>adStep(a,c)" in view and 'window.confirm(' in ad_ui and 'r.canManage===false' in view and 'adLockout(' in view  # 担当管理者は保存の最後・自分の解除は確認・自己解除後は閲覧へ戻す
assert 'adReset()' in view and '#admin-section button,#admin-section input' in view and 'adMount(v,options)' in view
# 担当管理者の割当API（WP14 PR①）。実認証モード（MapSemEventOverview経由）だけ・権限をDBで毎回確認・非担当は404・BEGIN IMMEDIATE＋内容版・追加できるのは有効かつメール確認済みだけ・メールを返さない／監査へ書かない・EventAdminsを書く経路はこのサービスだけ。
aa_service=(web/'Runtime/EventAdminAssignService.cs').read_text()
assert 'Detail = actions[i].Detail' in aa_service and 'AuditDetailText.Name(' in aa_service and '（表示名なし）' in aa_service and '（自己解除）' in aa_service and 'Email' not in ''.join(l for l in aa_service.splitlines() if 'Who(' in l or 'Summary(' in l)  # N04第3段階：担当管理者のDetailは表示名と追加／解除だけ（メールを入れない）
aa_endpoints=(web/'Runtime/EventAdminAssignEndpoints.cs').read_text()
aa_code=''.join(l for l in aa_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
aa_endpoint_code=''.join(l for l in aa_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemEventAdminAssign' in overview_reader and 'MapSemEventAdminAssign' not in program and 'EventAdminAssign' not in program and 'AddScoped<EventAdminAssignService>' in create_endpoints  # 担当管理者の割当は既存の概要読取の登録（実認証モードだけ）に載り、demoと製品Program.csには現れない
assert aa_endpoints.count('MapPost')==2 and aa_endpoints.count('MapGet')==1 and '/api/ui/events/{id}/admins"' in aa_endpoints and '/api/ui/events/{id}/admins/editor"' in aa_endpoints and '/api/ui/events/{id}/admins/candidates"' in aa_endpoints and aa_endpoints.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==2 and 'RequireRateLimiting(EventDetailEndpoints.ReadPolicy)' in aa_endpoints
assert 'ProfileEditEndpoints.Session' in aa_endpoints and 'JsonPostBoundary.ReadAsync' in aa_endpoints and '"event-admin-assign"' in aa_endpoints and '"event-admin-candidates"' in aa_endpoints and 'AdminAssignUserPermitLimit' in aa_endpoints and 'AdminCandidateUserPermitLimit' in aa_endpoints and 'AuthorizeAsync' in aa_endpoints and 'StatusCodes.Status404NotFound' in aa_endpoints and 'BodyLimit = 8 * 1024' in aa_endpoints and 'AdminAssignUserPermitLimit' in create_endpoints and 'AdminCandidateUserPermitLimit' in create_endpoints
assert 'u.IsAdmin' in aa_service and 'x.Admins' in aa_service and 'u.Enabled' in aa_service and 'u.EmailConfirmed' in aa_service and 'u.SecurityStamp == s.Stamp' in aa_service and 'RevokedAuthSessions' in aa_service  # 権限は毎回DB
assert 'BeginTransaction(deferred: false)' in aa_service and 'RollbackAsync' in aa_service and 'ExecuteDeleteAsync' in aa_service and 'count != 1' in aa_service and 'AdminVersion(rows)' in aa_service  # BEGIN IMMEDIATE・行数確認・巻き戻し・内容版
assert 'u.Enabled && u.EmailConfirmed' in aa_service and '"userId"' in aa_service and 'EF.Functions.Like' in aa_service and 'LikeEscape' in aa_service and 'CandidateMax = 10' in aa_service and 'NormalizedEmail == normalized' in aa_service  # 追加は有効かつメール確認済みだけ・候補はLIKEをエスケープ・最大10件・メールは正規化後の完全一致
assert 'KeyPrefix = "eva:"' in aa_service and 'EventAdminGranted' in aa_service and 'EventAdminRevoked' in aa_service and 'eventId + "/" + ' in aa_service  # 冪等prefix・監査のAction・EntityId＝イベントID/利用者ID
import re as _re2
assert not _re2.search(r'\.Email\b|\.UserName\b|\bEmail\s*=', aa_code) and 'Email' not in aa_endpoint_code.replace('EmailConfirmed','')  # メールを選択・返却しない（NormalizedEmailの比較だけ）
assert 'new Audit {' in aa_code and not any(w in aa_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('DisplayName','Email','Name','Text'))  # Auditsへメール・表示名を書かない
for forbidden in ('EventQuestions','EventQuestionAnswers','db.Phases','db.Songs','SongParts','EventPartDefinitions','EventThemePreferences','RowVersion','Remove(','RemoveRange','DELETE'):
    assert forbidden not in aa_code, forbidden  # 概要・設問・回答・フェーズ・曲・配色・版には触れない
for source in (aa_service, aa_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
# 冪等prefixは機能ごとに別（evc/evp/evs/evt/evq/evf/eva）。eva: を使うのはこのサービスだけ。
_prefixes=[]
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts): continue
    text=source_file.read_text()
    if source_file.name!='EventAdminAssignService.cs': assert '"eva:"' not in text, source_file
    _prefixes+=_re2.findall(r'(?:KeyPrefix\s*=\s*|")(ev[a-z]:)"',text) if source_file.name.endswith('Service.cs') else []
assert len(set(_prefixes))>=7 and 'eva:' in _prefixes, _prefixes
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='EventAdminAssignService.cs': continue
    assert not _re2.search(r'EventAdmins\s*\.\s*(Add|AddRange|Remove|RemoveRange|Update|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b', source_file.read_text()), source_file  # EventAdmins を書く経路は担当管理者の割当API（EventAdminAssignService）だけ
assert (root/'docs/ui/EVENT-ADMIN-ASSIGN-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/AdminAssignChecks.cs').exists()
# イベント監査ログの閲覧（WP14 PR③）。読取専用のGET 1本・実認証モード（MapSemEventOverview経由）だけ・権限をDBで毎回確認・非担当は404・最大100件・新しい順・LIKEを使わない順序比較・メール／EntityId／内容を返さない・書込みと版を持たない。
au_reader=(web/'Runtime/EventAuditReader.cs').read_text()
au_code=''.join(l for l in au_reader.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemEventAudit' in overview_reader and 'MapSemEventAudit' not in program and 'EventAudit' not in program  # demoと製品Program.csには現れない（既存の概要読取の登録に載る）
assert au_code.count('MapGet')==1 and 'MapPost' not in au_code and 'MapPut' not in au_code and 'MapDelete' not in au_code and 'MapPatch' not in au_code and '/api/ui/events/{id}/audit"' in au_code and 'RequireRateLimiting(EventDetailEndpoints.ReadPolicy)' in au_code and '"no-store"' in au_code
assert 'ProfileEditEndpoints.Session' in au_code and 'u.IsAdmin' in au_code and 'x.Admins' in au_code and 'u.Enabled' in au_code and 'u.EmailConfirmed' in au_code and 'u.SecurityStamp == s.Stamp' in au_code and 'RevokedAuthSessions' in au_code and 'StatusCodes.Status404NotFound' in au_code  # 権限は毎回DB
assert 'Max = 100' in au_code and 'ORDER BY a."At" DESC, a.rowid DESC' in au_code and 'LIMIT {Max + 1}' in au_code and 'OrderByDescending(a => a.Id)' not in au_code and 'ThenByDescending(a => a.Id)' not in au_code and 'EF.Functions.Like' not in au_code and ' LIKE ' not in au_code and 'a."EntityId" >= {prefix}' in au_code and 'a."EntityId" < {upper}' in au_code  # 最大100件・新しい順・同順位はrowid降順（後に書いた行が先。Idは使わない）・前方一致はLIKEでなく順序比較
for forbidden in ('SaveChanges','.Add(','.Remove(','ExecuteUpdate','ExecuteDelete','BeginTransaction(deferred: false)','ILogger','LogInformation','LogWarning','LogError','Console.','Email','UserName','PasswordHash','FromSql','ExecuteSql'):
    assert forbidden not in au_code.replace('EmailConfirmed',''), forbidden  # 書込み・ログ・メールを持たない
assert au_code.count('SqlQuery<')==2 and 'SqlQuery<ActorRaw>($"""' in au_code and 'SqlQuery<AuditRaw>($"""' in au_code and 'SqlQuery<AuditRaw>("' not in au_code and 'string.Format' not in au_code and '+ eventId' not in au_code  # 生SQLは読取の2本（操作者の候補・記録）だけ・補間文字列（FormattableString）でパラメーター化
assert 'EntityId' not in au_code.split('new EventAuditRow(',1)[1].split(')',1)[0] and 'ActorId' not in au_code.split('new EventAuditRow(',1)[1].split(')',1)[0]  # 応答の行へ内部IDを入れない
au_ui=''.join(l for l in view.split('イベント監査ログの閲覧（WP14 PR③）',1)[1].split(" function adLockout(",1)[0].splitlines(True) if not l.strip().startswith('//'))
assert "'/audit'" in au_ui and 'esc(r.actorDisplayName)' in au_ui and 'esc(r.entityLabel)' in au_ui and "'actors,next,rows,truncated'" in au_ui and 'method' not in au_ui and 'localStorage' not in au_ui and 'sessionStorage' not in au_ui and 'innerText' not in au_ui and 'Email' not in au_ui and 'auReset()' in view and 'auMount(v,options)' in view  # 取得はGETだけ・文字として表示・端末ストレージを使わない
assert (root/'docs/ui/EVENT-AUDIT-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/AuditChecks.cs').exists()
assert 'a."Detail"' in au_reader and 'CleanDetail(f.Detail)' in au_reader and 'detail = x.Detail' in au_reader and 'DetailMax = 1000' in au_reader and 'Audits.Add' not in au_reader  # 変更内容（N04の第1段階）：読取だけ（書込みは後続）・読取時にも制御文字と長さを防御
assert "esc(r.detail===null?auNoDetail:r.detail)" in au_ui and "'action,actorDisplayName,at,category,detail,entityKind,entityLabel'" in au_ui and 'AU_CATS' in au_ui and 'audit-filter' in au_ui  # nullなら固定文言・あれば esc 経由で表示
# イベント設問の回答一覧（管理者のみ）のAPI。読取のGET 1本・実認証モード（MapSemEventOverview経由）だけ・権限をDBで毎回確認・非担当は404・BEGIN IMMEDIATE（読取でも監査を書く）・閲覧は種類＋イベントIDと件数だけを Audits へ・10分デデュープ・メール／内部IDを選択・返却しない・回答テーブルへ書かない。
al_service=(web/'Runtime/EventAnswerListService.cs').read_text()
al_endpoints=(web/'Runtime/EventAnswerListEndpoints.cs').read_text()
al_code=''.join(l for l in al_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
al_endpoint_code=''.join(l for l in al_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemEventAnswerList' in overview_reader and 'MapSemEventAnswerList' not in program and 'EventAnswerList' not in program and 'AddScoped<EventAnswerListService>' in create_endpoints  # demoと製品Program.csには現れない
assert al_endpoint_code.count('MapGet')==1 and all(w not in al_endpoint_code for w in ('MapPost','MapPut','MapDelete','MapPatch','JsonPostBoundary.ReadAsync')) and '/api/ui/events/{id}/questions/answers"' in al_endpoint_code and 'RequireRateLimiting(EventDetailEndpoints.ReadPolicy)' in al_endpoint_code and '"no-store"' in al_endpoint_code and 'TryEnter("event-answers-view:"' in al_endpoint_code and 'AnswerListUserPermitLimit' in al_endpoint_code and 'AnswerListUserPermitLimit' in create_endpoints and 'StatusCodes.Status404NotFound' in al_endpoint_code and 'ProfileEditEndpoints.Session' in al_endpoint_code
assert 'u.IsAdmin' in al_code and 'x.Admins' in al_code and 'u.Enabled' in al_code and 'u.EmailConfirmed' in al_code and 'u.SecurityStamp == s.Stamp' in al_code and 'RevokedAuthSessions' in al_code  # 権限は毎回DB
assert 'BeginTransaction(deferred: false)' in al_code and 'RollbackAsync' in al_code and 'DedupeWindow = TimeSpan.FromMinutes(10)' in al_code and 'clock.GetUtcNow()' in al_code and 'select new { u.DisplayName, u.Enabled, a.Value, a.UpdatedAt, a.UserId }' in al_code and 'PerQuestionMax = 200, TotalMax = 1000' in al_code  # BEGIN IMMEDIATE・10分デデュープ（TimeProviderだけ）・選択する列は表示名・回答・日時だけ・件数上限
assert al_code.count('new Audit')==1 and al_code.count('db.Audits.Add(')==1 and 'Action = ViewedAction, EntityId = eventId' in al_code and 'Detail = "回答一覧の閲覧（" + list.Count + "設問・" + count + "件）"' in al_code and not any(w in al_code.split('new Audit',1)[1].split('});',1)[0] for w in ('DisplayName','Email','Name','Text','Value','answer'))  # Auditsへ名前・回答を書かない（件数だけの固定要約）
for forbidden in ('.Email','UserName','PasswordHash','Users.Add','EventQuestionAnswers.Add','EventQuestionAnswers.Remove','EventQuestionAnswers.Update','ExecuteUpdate','ExecuteDelete','SqlQuery','FromSql','DateTime.Now','DateTime.UtcNow','DateTimeOffset.UtcNow','ILogger','LogInformation','LogWarning','LogError','Console.'):
    assert forbidden not in al_code.replace('EmailConfirmed','') and forbidden not in al_endpoint_code, forbidden  # メール・認証情報を選ばず・回答に書かず・現在時刻はTimeProviderだけ・ログを出さない
assert "userId = a.UserId" in al_endpoint_code and 'Email' not in al_code.split('select new {',1)[1].split('}',1)[0] and 'SecurityStamp' not in al_code.split('select new {',1)[1].split('}',1)[0]  # 応答は回答者のuserIdだけを足す（管理者の参加者表が本人の回答を引く）。メール・認証情報は選択しない
assert al_code.count('SecurityStamp')==1 and 'u.SecurityStamp == s.Stamp' in al_code  # 認証情報の列は再確認の比較だけ（選択・返却しない）
assert 'EventAnswerListService.ViewedAction' in au_reader and 'ViewedAction = "EventAnswersViewed"' in al_code  # 監査ログの表示名
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='EventAnswerListService.cs': continue
    assert '"evav:"' not in source_file.read_text() and 'EventAnswersViewed' not in source_file.read_text(), source_file  # 閲覧の監査を書く経路はこのサービスだけ
assert (root/'docs/ui/EVENT-ANSWER-LIST-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/AnswerListChecks.cs').exists()
# 代理登録の対象者の検索・現状読取API（代理登録 PR②）。読み取りのPOST2本・実認証モード（MapSemEventOverview経由）だけ・権限をDBで毎回確認・非担当は404・メールを選択／返却しない・書込みは閲覧の監査1行だけ（BEGIN IMMEDIATE）・登録／回答／参加状態へ書かない。
px_service=(web/'Runtime/ProxySubjectService.cs').read_text()
px_endpoints=(web/'Runtime/ProxySubjectEndpoints.cs').read_text()
px_code=''.join(l for l in px_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
px_endpoint_code=''.join(l for l in px_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemProxySubject' in overview_reader and 'MapSemProxySubject' not in program and 'ProxySubject' not in program and 'AddScoped<ProxySubjectService>' in create_endpoints  # demoと製品Program.csには現れない
assert px_endpoint_code.count('MapPost')==3 and '/proxy/subjects/list"' in px_endpoint_code and all(w not in px_endpoint_code for w in ('MapGet','MapPut','MapDelete','MapPatch')) and '/proxy/subjects/search"' in px_endpoint_code and '/proxy/subject"' in px_endpoint_code and px_endpoint_code.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==3 and '"no-store"' in px_endpoint_code and 'JsonPostBoundary.ReadAsync' in px_endpoint_code and 'ProfileEditEndpoints.Session' in px_endpoint_code and 'TryEnter(kind + ":" + s.UserId' in px_endpoint_code and 'StatusCodes.Status404NotFound' in px_endpoint_code and 'BodyLimit = 32 * 1024' in px_endpoint_code
assert 'u.IsAdmin' in px_code and 'x.Admins' in px_code and 'u.Enabled' in px_code and 'u.EmailConfirmed' in px_code and 'u.SecurityStamp == s.Stamp' in px_code and 'RevokedAuthSessions' in px_code and 'BeginTransaction(deferred: false)' in px_code and 'subjectId == s.UserId ? null' in px_code and 'CandidateMax = 10' in px_code  # 権限・対象者の条件・本人拒否は毎回DB
assert px_code.count('db.Audits.Add(')==1 and px_code.count('new Audit')==1 and 'Action = ViewedAction, EntityId = eventId' in px_code and 'DedupeWindow = TimeSpan.FromMinutes(10)' in px_code and 'ViewedAction = "ProxySubjectViewed"' in px_code  # 書込みは閲覧の監査1行だけ（10分デデュープ）
audit_part=px_code.split('new Audit',1)[1].split('});',1)[0]
assert not any(w in audit_part for w in ('Email','answer','Value','subjectId','UserName'))  # 監査へメール・回答・利用者IDを書かない（表示名だけ）
for forbidden in ('.Email','UserName','PasswordHash','Users.Add','SongParts.Add','SongParts.Remove','EventSpectators.Add','EventSpectators.Remove','EventQuestionAnswers.Add','EventQuestionAnswers.Remove','EventQuestionAnswers.Update','RegistrationOperations.Add','BusinessNotifications','ExecuteUpdate','ExecuteDelete','SqlQuery','FromSql','DateTime.Now','DateTime.UtcNow','DateTimeOffset.UtcNow','ILogger','LogInformation','LogWarning','LogError','Console.'):
    assert forbidden not in px_code.replace('EmailConfirmed','').replace('NormalizeEmail','').replace('NormalizedEmail','') and forbidden not in px_endpoint_code, forbidden  # メール・認証情報を選ばず・登録／回答／参加状態／通知へ書かず・現在時刻はTimeProviderだけ・ログを出さない
assert 'ProxySubjectService.ViewedAction' in au_reader  # 監査ログの表示名
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='ProxySubjectService.cs': continue
    assert '"pxv:"' not in source_file.read_text() and 'ProxySubjectViewed' not in source_file.read_text(), source_file  # 代理の閲覧の監査を書く経路はこのサービスだけ
assert (root/'docs/ui/PROXY-SUBJECT-READ-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/ProxySubjectChecks.cs').exists()
# 代理登録API（代理登録の設計書 PR③）：実認証モードだけ・管理者権限を入力検査より先に確認・通知は同一トランザクションで必ず積む（省略する引数・経路を持たない）・積めなければ巻き戻す。
pr_endpoints=(web/'Runtime/ProxyRegistrationEndpoints.cs').read_text()
pr_en_code=''.join(l for l in (web/'Runtime/EventEntryService.cs').read_text().splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
pr_endpoint_code=''.join(l for l in pr_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemProxyRegistration' in overview_reader and 'MapSemProxyRegistration' not in program and 'ProxyRegistration' not in program  # demoと製品Program.csには現れない
assert pr_endpoint_code.count('MapPost')==1 and all(w not in pr_endpoint_code for w in ('MapGet','MapPut','MapDelete','MapPatch')) and '/api/ui/events/{id}/proxy/registrations"' in pr_endpoint_code and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in pr_endpoint_code and 'requireManage: true' in pr_endpoint_code and 'ProxyRegisterUserPermitLimit' in pr_endpoint_code
assert pr_endpoint_code.index('AuthorizeAsync')<pr_endpoint_code.index('EventEntryRules.ParseProxy')<pr_endpoint_code.index('ProxyRegisterAsync')  # 権限確認→入力検査→登録
for forbidden in ('ILogger','LogInformation','LogWarning','LogError','Console.','DisplayName','.Email','FromSql','SqlQuery','ExecuteSql'):
    assert forbidden not in pr_endpoint_code, forbidden  # 応答・ログへ名前・メールを出さない
assert 'ProxyRequired = ["operationId", "subjectId", "phaseId", "reason", "slotIds"]' in pr_en_code and 'Shape(root, ProxyRequired, ["partException"])' in pr_en_code  # 通知の有無を変える項目を受け付けない（必須5項目と、任意の兼務の例外だけ）
assert 'if (violations.Length > 0 && !partException) throw' in pr_en_code and pr_en_code.count('!partException')==1  # 兼務の例外が外すのは兼務の判定だけ（曲数・人数・先着・フェーズは外さない）
assert 'ProxyKeyPrefix = "prg:"' in pr_en_code and 'Code: "notifyUnavailable"' in pr_en_code and 'if (proxy && !queued) throw new Abort' in pr_en_code and 'requireManage: proxy' in pr_en_code and 'ProxyRegistrationUsers.SubjectNameAsync' in pr_en_code and 'subject == actor ? null' in pr_en_code  # 接頭辞・通知の強制・管理者権限・本人拒否
assert pr_en_code.index('var queued = await BusinessMailOutbox.AddAsync(')<pr_en_code.index('if (proxy && !queued)')<pr_en_code.index('db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = actor, Action = ProxyRegisteredAction')<pr_en_code.index('db.SaveChangesAsync(ct) != expected')  # 通知の積込み（積めなければ中止）→監査→同じ保存
assert 'EventEntryService.ProxyRegisteredAction' in au_reader and 'EventEntryService.ProxyConvertedAction' in au_reader  # 監査ログの表示名
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts): continue
    assert source_file.name=='EventEntryService.cs' or '"prg:"' not in source_file.read_text(), source_file  # 代理登録の操作記録を書く経路は EventEntryService だけ
assert (root/'docs/ui/PROXY-REGISTRATION-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventEntry.Checks/ProxyRegisterChecks.cs').exists()
# 代理の回答更新API（代理登録の設計書 PR④）：実認証モードだけ・管理者権限を入力検査より先に確認・expectedAt の照合（1つでも違えば全体を拒否）・値が変わったら通知を同一トランザクションで必ず積む・積めなければ巻き戻す。
pa_endpoint_code=''.join(l for l in (web/'Runtime/ProxyAnswersEndpoints.cs').read_text().splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemProxyAnswers' in overview_reader and 'MapSemProxyAnswers' not in program and 'ProxyAnswers' not in program  # demoと製品Program.csには現れない
assert pa_endpoint_code.count('MapPost')==1 and all(w not in pa_endpoint_code for w in ('MapGet','MapPut','MapDelete','MapPatch')) and '/api/ui/events/{id}/proxy/answers"' in pa_endpoint_code and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in pa_endpoint_code and 'requireManage: true' in pa_endpoint_code and 'ProxyAnswersUserPermitLimit' in pa_endpoint_code
assert pa_endpoint_code.index('UserAllowed(')<pa_endpoint_code.index('AuthorizeAsync')<pa_endpoint_code.index('EventEntryRules.ParseProxyAnswers')<pa_endpoint_code.index('ProxyAnswersAsync')  # 流量→権限確認→入力検査→更新
for forbidden in ('ILogger','LogInformation','LogWarning','LogError','Console.','DisplayName','.Email','FromSql','SqlQuery','ExecuteSql','input.Reason','input.Answers','SubjectName'):
    assert forbidden not in pa_endpoint_code, forbidden  # 応答・ログへ名前・メール・理由・回答の値を出さない
assert 'ProxyAnswersRequired = ["operationId", "subjectId", "phaseId", "reason", "answers"]' in pr_en_code and 'Shape(root, ProxyAnswersRequired, [])' in pr_en_code  # 通知の有無を変える項目・コメントを受け付けない（5項目だけ）
assert 'ProxyAnswersKeyPrefix = "pra:"' in pr_en_code and 'ProxyAnswersAction = "EventAnswersUpdatedByProxy"' in pr_en_code and 'Code: "answerChanged"' in pr_en_code and 'EventEntryService.ProxyAnswersAction' in au_reader
pa_core=pr_en_code[pr_en_code.index('static string AnswersHash('):pr_en_code.index('static string CommentHash(')]
assert pa_core.index('requireManage: proxy')<pa_core.index('ProxyRegistrationUsers.SubjectNameAsync')<pa_core.index('Code: "phaseClosed"')<pa_core.index('CheckAnswersAndCommentAsync(')<pa_core.index('Code: "notParticipant"')<pa_core.index('ProxyAnswersDetailAsync(proxyInput!')<pa_core.index('SaveAnswerRowsAsync(')  # 権限→対象者→フェーズ（Customだけ）→通常の回答規則→参加者→expectedAt の照合→保存
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts): continue
    assert source_file.name=='EventEntryService.cs' or '"pra:"' not in source_file.read_text(), source_file  # 代理の回答更新の操作記録を書く経路は EventEntryService だけ
assert (root/'tests/Sem.EventEntry.Checks/ProxyAnswersChecks.cs').exists() and 'ProxyAnswersChecks.RunAsync' in (root/'tests/Sem.EventEntry.Checks/Program.cs').read_text()
# パートのプリセット管理API（WP11 PR①）。実認証モード（MapSemEventCreation経由）だけ・全体管理者をDBで毎回確認・BEGIN IMMEDIATE＋版照合・一時名の処理・論理削除・イベント内の定義／曲／枠／イベント本体へ書かない・Auditsへ名前を書かない。
preset_service=(web/'Runtime/PartPresetEditService.cs').read_text()
preset_endpoints=(web/'Runtime/PartPresetEditEndpoints.cs').read_text()
preset_code=''.join(l for l in preset_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemPartPresets' in create_endpoints and 'MapSemPartPresets' not in program and 'PartPreset' not in program and 'AddScoped<PartPresetEditService>' in create_endpoints  # 明示認証モードの登録（MapSemEventList→MapSemEventCreation）だけに載り、demoには存在しない
assert preset_endpoints.count('MapPost')==1 and 'MapGet' not in preset_endpoints and '/api/ui/part-presets"' in preset_endpoints and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in preset_endpoints and 'BodyLimit = 32 * 1024' in preset_endpoints
assert 'ProfileEditEndpoints.Session' in preset_endpoints and 'JsonPostBoundary.ReadAsync' in preset_endpoints and 'TryEnter("part-preset-save:"' in preset_endpoints and 'AuthorizeAsync' in preset_endpoints and 'StatusCodes.Status403Forbidden' in preset_endpoints and 'StatusCodes.Status404NotFound' not in preset_endpoints  # 通常セッション＋共通のPOST境界＋ユーザー別の流量制限＋入力検査より先の権限確認（資源が無いので403）
assert 'u.IsAdmin' in preset_service and 'u.Enabled' in preset_service and 'u.EmailConfirmed' in preset_service and 'u.SecurityStamp == s.Stamp' in preset_service and 'RevokedAuthSessions' in preset_service and 'ClaimTypes' not in preset_service and 'IsInRole' not in preset_service  # 全体管理者はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in preset_service and 'RollbackAsync' in preset_service and 'ExecuteUpdateAsync' in preset_service and 'rows != 1' in preset_service and 'RowVersion == input.Version' in preset_service  # BEGIN IMMEDIATE・行数確認・版の条件付き更新・全体Rollback
assert '"~tmp:"' in preset_code and '"evs:"' in preset_code and 'DeletedAt' in preset_code  # 一意索引の一時違反を避ける一時名・冪等キー・論理削除
assert preset_code.index('SetProperty(x => x.DeletedAt')<preset_code.index('"~tmp:"')<preset_code.index('SetProperty(x => x.Name, p.Name)')<preset_code.index('db.PartPresets.Add(')  # 反映順：①削除 ②一時名 ③最終値 ④新規
for forbidden in ('SessionEvents','EventPartDefinitions','SongParts','db.Songs','db.Phases','EventAdmins','ExecuteDeleteAsync','.Remove(','RemoveRange','DELETE'):
    assert forbidden not in preset_code, forbidden  # イベント本体・イベント内の定義・曲・枠・フェーズ・担当に書かない。物理削除しない
assert 'new Audit {' in preset_code and not any(w in preset_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('Name','p.Name','Category'))  # Auditsへ名前・分類を書かない
for source in (preset_service, preset_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
import re as _re
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='EventCreationService.cs': continue
    assert not _re.search(r'EventPartDefinitions\s*\.\s*(Add|AddRange|Remove|RemoveRange|Update|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b', source_file.read_text()), source_file  # EventPartDefinitions を書く経路は作成API（EventCreationService）だけ
assert (root/'docs/ui/PART-PRESET-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/PresetChecks.cs').exists()
# サイト共通のプロフィール設問の管理API（WP13 PR③）。実認証モード（MapSemEventCreation経由）だけ・全体管理者をDBで毎回確認・回答（ProfileAnswers）に書かない・値を読まない・回答があれば削除しない（物理削除は回答なしのみ）・Auditsへ内容を書かない。
pq_service=(web/'Runtime/ProfileQuestionEditService.cs').read_text()
pq_endpoints=(web/'Runtime/ProfileQuestionEditEndpoints.cs').read_text()
pq_code=''.join(l for l in pq_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemProfileQuestions' in create_endpoints and 'MapSemProfileQuestions' not in program and 'ProfileQuestion' not in program and 'AddScoped<ProfileQuestionEditService>' in create_endpoints  # 明示認証モードの登録（MapSemEventList→MapSemEventCreation）だけに載り、demoには存在しない
assert pq_endpoints.count('MapPost')==1 and pq_endpoints.count('MapGet')==1 and '/api/ui/profile-questions"' in pq_endpoints and '/api/ui/profile-questions/editor"' in pq_endpoints and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in pq_endpoints and 'BodyLimit = 32 * 1024' in pq_endpoints
assert 'ProfileEditEndpoints.Session' in pq_endpoints and 'JsonPostBoundary.ReadAsync' in pq_endpoints and 'TryEnter("profile-question-save:"' in pq_endpoints and 'AuthorizeAsync' in pq_endpoints and 'StatusCodes.Status403Forbidden' in pq_endpoints and 'StatusCodes.Status404NotFound' not in pq_endpoints  # 通常セッション＋共通のPOST境界＋ユーザー別の流量制限＋入力検査より先の権限確認
assert 'u.IsAdmin' in pq_service and 'u.Enabled' in pq_service and 'u.EmailConfirmed' in pq_service and 'u.SecurityStamp == s.Stamp' in pq_service and 'RevokedAuthSessions' in pq_service and 'ClaimTypes' not in pq_service and 'IsInRole' not in pq_service  # 全体管理者はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in pq_service and 'RollbackAsync' in pq_service  # BEGIN IMMEDIATE・全体Rollback
assert pq_code.count('count != 1')>=2 and 'ExecuteDeleteAsync' in pq_code and '!db.ProfileAnswers.Any(a => a.QuestionId == id)' in pq_code and 'q.RowVersion == stored.RowVersion' in pq_code and '"evf:"' in pq_code  # 行数確認・削除の更新条件に「回答の行が無い」を含める二重の防御・RowVersionの条件付き更新・冪等キー
for forbidden in ('ProfileAnswers.Add','ProfileAnswers.Remove','ProfileAnswers.Update','ProfileAnswers.Execute','a.Value','.Value ','db.Users.Where','db.UserProfiles','SessionEvents','EventQuestion','EventPartDefinitions','db.PartPresets'):
    assert forbidden not in pq_code, forbidden  # 回答・本人のプロフィール・イベント側へ書かない／回答の値を読まない
assert 'new Audit {' in pq_code and not any(w in pq_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('Text','q.Text','next.Text'))  # Auditsへ質問文を書かない
for source in (pq_service, pq_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
assert (root/'docs/ui/PROFILE-QUESTION-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/ProfileQuestionChecks.cs').exists()
overview_ui=''.join(l for l in view.split('概要の下書きと保存（WP09 PR②）',1)[1].split('const overviewKeys',1)[0].splitlines(True) if not l.strip().startswith('//'))
assert "'/api/auth/csrf'" in overview_ui and "path='overview'" in overview_ui and 'localStorage' not in overview_ui and 'sessionStorage' not in overview_ui and 'expectedVersion' in overview_ui and 'expectedThemeVersion' in overview_ui  # 保存は製品APIだけ・版を送る・Web Storageを使わない
# フェーズ設定のUI接続（WP10 PR②）。編集用取得と保存は製品APIだけ・phaseVersionとoperationIdを送る・名前はHTMLとして実行しない（escを通す）・デモ時計（日時で再評価）を使わない・並べ替えを作らない。
phase_ui=''.join(l for l in view.split('フェーズ設定（WP10 PR②）',1)[1].split('const overviewKeys',1)[0].splitlines(True) if not l.strip().startswith('//'))
assert "'/phases/editor'" in phase_ui and "'phases'" in phase_ui and 'phaseVersion' in phase_ui and 'operationId' in phase_ui and 'createUuid()' in phase_ui and 'expectedVersion:s.base.phaseVersion' in phase_ui  # 製品API・内容版・冪等キー
assert 'localStorage' not in phase_ui and 'sessionStorage' not in phase_ui and 'phase-clock' not in phase_ui and '日時で再評価' not in phase_ui and 'evaluate-phases' in phase_ui and '自動判定に戻す' in phase_ui  # Web Storage・デモ時計を使わず「自動判定に戻す」へ置き換え
assert '${esc(p.name)}' in phase_ui and '${esc(s.error)}' in phase_ui and 'eval(' not in phase_ui and 'insertAdjacentHTML' not in phase_ui  # 名前・フェーズ名は文字として表示する
assert (root/'docs/ui/EVENT-PHASE-CONNECTION.ja.md').read_text().count('UI接続')>=1  # UI接続の節（仮判断・片方成功時の表示）を文書へ記す
# 演奏登録API（WP15 PR①）。POST 1本・実認証モード（MapSemEventDetail経由）だけ・権限をDBで毎回確認・不明／Hidden非管理者は404・BEGIN IMMEDIATE＋AssignedUserId IS NULL の条件付き更新と行数確認・
# 登録APIの中身（SongParts.AssignedUserIdの書込み）はこのサービスだけ・Auditsへ内容を書かない・ログを出さない・解除／変更APIと通知は持たない。
import re as _re3
en_service=(web/'Runtime/EventEntryService.cs').read_text()
en_endpoints=(web/'Runtime/EventEntryEndpoints.cs').read_text()
en_code=''.join(l for l in en_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
en_endpoint_code=''.join(l for l in en_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
detail_endpoints=(web/'Runtime/EventDetailEndpoints.cs').read_text()
assert 'app.MapSemEventEntry()' in detail_endpoints and 'services.AddSemEventEntry()' in detail_endpoints and 'EventEntry' not in program  # 実認証モードの既存の詳細読取の登録に載り、demoと製品Program.csには現れない
assert en_endpoint_code.count('MapPost')==12 and '/api/ui/events/{id}/entry-locks"' in en_endpoint_code and '/api/ui/events/{id}/entry-lock-release"' in en_endpoint_code and en_endpoint_code.count('MapGet')==1 and en_endpoint_code.count('Map')==en_endpoint_code.count('MapPost')+en_endpoint_code.count('MapGet')+en_endpoint_code.count('MapSemEventEntry') and '/api/ui/events/{id}/registration"' in en_endpoint_code and '/api/ui/events/{id}/spectator"' in en_endpoint_code and '/api/ui/events/{id}/answers"' in en_endpoint_code and '/api/ui/events/{id}/comments"' in en_endpoint_code and '/api/ui/events/{id}/comment-deletions"' in en_endpoint_code and '/api/ui/events/{id}/my-comment-deletions"' in en_endpoint_code and '/api/ui/events/{id}/my-releases"' in en_endpoint_code and '/api/ui/events/{id}/my-release-requests"' in en_endpoint_code and '/api/ui/events/{id}/my-release-requests/{requestId}/cancel"' in en_endpoint_code and '/api/ui/events/{id}/my-release-requests/{requestId}/decision"' in en_endpoint_code  # 本人の登録の取り消しは申請→承認（申請・一覧・取り下げ・判断の4本）。# 登録API（WP15）・観覧申込みAPI（WP16 PR①）・回答だけの更新API（WP17 PR①）・コメントのみの投稿API（WP17 PR③）・管理者によるコメント削除API（WP17 PR⑤）・本人によるコメント削除API（WP17 PR⑦）・本人による登録の取り消しAPI（my-releases）の7本だけ
for verb in ('MapPut','MapDelete','MapPatch'):
    assert verb not in en_endpoint_code, verb  # 本人の解除・変更APIは作らない（管理者の解除はWP16）
assert 'RequireRateLimiting(Policy)' in en_endpoint_code and 'Policy = "sem-event-entry"' in en_endpoint_code and 'IpPermitLimit { get; set; } = 120' in en_endpoint_code and 'RegisterUserPermitLimit { get; set; } = 20' in en_endpoint_code and '"event-entry-register:"' in en_endpoint_code
assert 'BodyLimit = 320 * 1024' in en_endpoint_code and 'JsonPostBoundary.ReadAsync' in en_endpoint_code and 'ProfileEditEndpoints.Session' in en_endpoint_code and '"no-store"' in en_endpoint_code and 'StatusCodes.Status404NotFound' in en_endpoint_code and 'StatusCodes.Status422UnprocessableEntity' in en_endpoint_code and 'StatusCodes.Status429TooManyRequests' in en_endpoint_code
assert en_endpoint_code.index('AuthorizeAsync')<en_endpoint_code.index('EventEntryRules.Parse')<en_endpoint_code.index('RegisterAsync')  # 権限確認→入力検査→登録
assert 'u.IsAdmin' in en_code and 'x.Admins' in en_code and 'u.Enabled' in en_code and 'u.EmailConfirmed' in en_code and 'u.SecurityStamp == s.Stamp' in en_code and 'RevokedAuthSessions' in en_code and 'EventListReader.Effective' in en_code and 'phase.Kind == "Hidden" && !manage' in en_code  # 権限・閲覧可否は毎回DB
assert 'BeginTransaction(deferred: false)' in en_code and 'RollbackAsync' in en_code and 'x.AssignedUserId == null' in en_code and 'ExecuteUpdateAsync' in en_code and 'rows == 1' in en_code and 'x.RowVersion + 1' in en_code  # BEGIN IMMEDIATE・条件付き更新・行数確認・行版+1
assert 'KeyPrefix = "reg:"' in en_code and 'RegistrationOperations' in en_code and 'Kind = "Register"' in en_code and 'new RegistrationOperation' in en_code and 'RequestHash' in en_code and 'EventSpectators' in en_code and 'EventParticipantStates' in en_code
assert 'new Audit {' in en_code and all(w not in ' '.join(m.split('}',1)[0].replace('AuditDetailText.Summary("本人によるコメント1件の削除")','') for m in en_code.split('new Audit {')[1:]) for w in ('DisplayName','Email','Name','Title','Text','Category'))  # Auditsへ内容・名前・メールを書かない（本人削除のDetailはサーバー組立の固定語彙だけ）
for forbidden in ('BusinessNotification','ILogger','LogInformation','LogWarning','LogError','Console.','FromSql','SqlQuery','ExecuteSql','Songs.Add','EventPartDefinitions.Add','SessionEvents.Add'):
    assert forbidden not in en_code and forbidden not in en_endpoint_code, forbidden  # 通知・ログ・生SQL・概要／定義／曲の書込みを持たない
assert not _re3.search(r'\.Email\b|\.UserName\b|\bEmail\s*=|DisplayName', en_code) and 'DisplayName' not in en_endpoint_code  # 名前・メールを選択・返却しない
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts): continue
    text=source_file.read_text()
    if source_file.name not in ('EventEntryService.cs','EventEntryService.ProxySpectate.cs','EventReleaseService.cs','EventWaitlistService.cs'):
        assert not _re3.search(r'AssignedUserId\s*=(?!=)|SetProperty\([^)]*AssignedUserId',text), source_file  # SongParts.AssignedUserIdを書く経路は演奏登録（EventEntryService）だけ
        assert '"reg:"' not in text and 'RegistrationOperations.Add' not in text and not _re3.search(r'EventSpectators\s*\.\s*(Add|AddRange|Remove|RemoveRange|ExecuteDelete|ExecuteDeleteAsync|ExecuteUpdate|ExecuteUpdateAsync)\b',text), source_file
        assert not _re3.search(r'SongParts\s*\.[^;]*ExecuteUpdate',text), source_file  # 枠の更新は演奏登録だけ
timetable_service=(web/'Runtime/EventTimetableEditService.cs').read_text()
assert 'x.AssignedUserId == null).ExecuteDeleteAsync' in timetable_service and 'registered-part' in timetable_service and 'registered-song' in timetable_service  # タイムテーブル編集は登録済みの枠を消さない（未登録の枠だけ条件付きで削除）
# 登録者がいる曲の理由付き削除：タイムテーブル保存は解除の書込み部（EventReleaseService.ApplyAsync）を共有し、枠の更新・操作記録・解除メール・監査を複製しない。releases が無ければ従来どおり registered-song。
assert 'EventReleaseService.ApplyAsync(' in timetable_service and 'EventReleaseService.Prefix(' in timetable_service and '"assignmentChanged"' in timetable_service and 'Conflict("registered-song")' in timetable_service and '"rel:"' not in timetable_service and 'BusinessMailOutbox' not in timetable_service and 'RegistrationOperations' not in timetable_service
assert timetable_service.index('Conflict("progressStarted")')<timetable_service.index('Conflict("registered-song")')<timetable_service.index('EventReleaseService.ApplyAsync(')<timetable_service.index('x.DeletedAt == null).ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, deletedAt)')  # 進行状態の保護→登録者の照合→解除→論理削除（同じトランザクション）
assert 'internal static async Task<EventReleaseResult> ApplyAsync(' in (web/'Runtime/EventReleaseService.cs').read_text() and (web/'Runtime/EventReleaseService.cs').read_text().count('BusinessMailOutbox.AddAsync(')==1  # 解除の書込み部は1か所
assert '"releases"' in timetable_service and 'EventReleaseRules.CleanText' in timetable_service and 'ReleaseSlotsMax = 100' in timetable_service  # 省略可能な releases の形（理由は解除と同じ検査）
detail_reader=(web/'Runtime/EventDetailReader.cs').read_text()
assert 'string PhaseId,string SelfState' in detail_reader and '"performer"' in detail_reader and '"spectator"' in detail_reader and 'StoredEventValid' in detail_reader and 'StoredEventValid' in en_code  # 詳細のDTOへ実効フェーズIDと本人の状態・保存データの判定基準は共通
# WP15 PR③a：登録者向けの設問と本人の保存済み回答（詳細DTOの末尾 EntryQuestions／OwnAnswers）。読取だけ・本人（UserId == userId）に限る・有効な設問の判定は登録APIと共通・氏名／メールを選ばない。
eq_code=''.join(l for l in (web/'Runtime/EventEntryQuestions.cs').read_text().splitlines(True) if not l.strip().startswith('//'))
assert 'EntryQuestion[] EntryQuestions,Dictionary<string,string> OwnAnswers,' in detail_reader and 'EventEntryQuestions.ReadAsync(db,id,userId,ct)' in detail_reader and 'entry.Questions,entry.Own,' in detail_reader  # 末尾へ追加・認可済みsnapshot内・本人のuserId
assert 'a.UserId==userId' in eq_code and 'a.Value!=null' in eq_code and 'ids.Contains(a.QuestionId)' in eq_code and 'Active(db,eventId)' in eq_code  # 回答は本人かつ有効な設問だけ
assert 'q.EventId==eventId&&q.DeletedAt==null&&!q.Disabled' in eq_code and 'EventEntryQuestions.Active(db, eventId)' in en_code and 'q.DeletedAt == null && !q.Disabled' not in en_code  # 「有効な設問」の判定は共通（登録APIで重複実装しない）
assert 'QuestionMax=50' in eq_code and 'ValueMax=2000' in eq_code and 'return null' in eq_code
assert not _re3.search(r'\bDisplayName\b|\bEmail\b|\bUserName\b|Users\b|Public\b|PublicText|Add\(|Remove|ExecuteUpdate|ExecuteDelete|SaveChanges|ILogger',eq_code)  # 氏名・メール・公開設定を選ばず、書かない
# WP15 PR②：回答・コメントは登録と同じトランザクション（成功1件以上のときだけ）で書く。書込み経路は演奏登録サービスだけ・内容を監査／ログへ出さない・RequestHashに内容を含める・新migrationなし。
assert 'EventQuestionAnswers.Add' in en_code and 'EventComments.Add' in en_code and 'CommentOpen(' in en_code and 'AnswersAction' in en_code and 'CommentAction' in en_code and 'Code: "answers"' in en_code and 'Code: "commentClosed"' in en_code
assert en_code.index('var written = false')<en_code.index('SaveAnswerRowsAsync(')<en_code.index('RegistrationOperations.Add')<en_code.index('SaveChangesAsync(ct) != expected')  # 回答・コメントは登録の書込み（成功1件以上の後）と同じ保存の中
assert en_code.index('"commentClosed"')<en_code.index('x.AssignedUserId == null')  # 検査はSongPartsを書く前
assert 'i.Answers' in en_code and 'i.Comment' in en_code and 'if (i.Answers is null && i.Comment is null) return baseHash' in en_code  # 内容をRequestHashへ含め、無い要求は従来の式
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='EventEntryService.cs': continue
    text=source_file.read_text()
    assert not _re3.search(r'EventQuestionAnswers\s*\.\s*(Add|AddRange|Remove|RemoveRange|ExecuteDelete|ExecuteDeleteAsync|ExecuteUpdate|ExecuteUpdateAsync)\b|EventComments\s*\.\s*(Add|AddRange|Remove|RemoveRange|ExecuteDelete|ExecuteDeleteAsync|ExecuteUpdate|ExecuteUpdateAsync)\b',text), source_file  # 回答・コメントを書く経路は演奏登録だけ（設問管理は回答に書かない）
assert (root/'tests/Sem.EventEntry.Checks/AnswerChecks.cs').exists()
assert ci_runs('Sem.EventEntry.Checks')
assert (root/'docs/ui/EVENT-ENTRY-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventEntry.Checks/EntryChecks.cs').exists() and (root/'tests/Sem.EventEntry.Checks/ConcurrencyChecks.cs').exists() and (root/'tests/Sem.EventEntry.Checks/EntryLimitChecks.cs').exists()
# WP16 PR①：観覧申込みAPI（POST /api/ui/events/{id}/spectator）。登録と同じ境界・権限（入力検査より先）・BEGIN IMMEDIATE。回答・コメントの検査／保存は登録と共通の処理（重複実装しない）。
# EventSpectators を書く経路は演奏登録サービス（登録＝観覧の解除、観覧申込み）だけ（上のループで検査。WP16 PR③の解除サービスはその時点で許可を足す）。内容は監査・ログ・応答へ出さない。新migrationなし。
spec_code=en_code[en_code.index('async Task<EventEntryResult> SpectateCoreAsync'):en_code.index('static string AnswersHash(')]  # 観覧申込みの本体（回答だけの更新の前まで）
assert 'SpectateKeyPrefix = "spe:"' in en_code and 'Kind = "Spectate"' in en_code and 'ResultJson = "[]"' in en_code and 'SpectatorAction = "SpectatorRegistered"' in en_code and en_code.count('BeginTransaction(deferred: false)')==1 and en_code.count('InTransactionAsync(')==9  # BEGIN IMMEDIATEの実行は共通の1か所（定義1＋登録・代理登録・観覧・回答だけの更新・代理の回答更新・コメントのみの投稿・管理者のコメント削除・本人のコメント削除の呼出し8）
assert spec_code.index('AuthorizeCoreAsync')<spec_code.index('StoredEventValid')<spec_code.index('SpectateKeyPrefix')<spec_code.index('Code: "phaseChanged"')<spec_code.index('Code: "phaseClosed"')<spec_code.index('CheckAnswersAndCommentAsync(')<spec_code.index('Code: "performer"')<spec_code.index('Code: "already"')<spec_code.index('Code: "capacity"')<spec_code.index('EventSpectators.Add(')<spec_code.index('BumpParticipantAsync(')<spec_code.index('SaveAnswerRowsAsync(')<spec_code.index('RegistrationOperations.Add')<spec_code.index('SpectatorAction')  # 判定の順序：権限→保存データ→冪等→フェーズ→回答・コメント→演奏者→申込み済み→人数上限→書込み
assert 'MaxPicks' not in spec_code and 'BusinessNotification' not in spec_code and 'ExecuteDelete' not in spec_code and not _re3.search(r'AssignedUserId\s*=(?!=)',spec_code)  # 観覧は曲数上限を問わず、枠・通知・観覧の削除を書かない
assert en_code.count('CheckAnswersAndCommentAsync(')==4 and en_code.count('SaveAnswerRowsAsync(')==4 and en_code.count('PeopleAsync(')==3 and en_code.count('BumpParticipantAsync(')==3 and en_code.count('IsPerformerAsync(')==3  # 検査・保存は登録・観覧・回答だけの更新で共有（定義1＋呼出し3）。人数・参加状態は登録と観覧（定義1＋呼出し2）。演奏者の判定は観覧と回答だけの更新（定義1＋呼出し2）
assert 'SpectateUserPermitLimit { get; set; } = 20' in en_endpoint_code and '"event-entry-spectate:"' in en_endpoint_code and 'EventEntryRules.ParseSpectate' in en_endpoint_code and en_endpoint_code.index('Begin(c, id, "event-entry-spectate:"')<en_endpoint_code.index('ParseSpectate')<en_endpoint_code.index('SpectateAsync')
assert 'AuthorizeAsync' in en_endpoint_code[en_endpoint_code.index('static async Task<Entry?> Begin'):en_endpoint_code.index('static async Task Register(')] and 'EventEntryService.SpectatorAction' in (web/'Runtime/EventAuditReader.cs').read_text()
assert not _re3.search(r'\bDisplayName\b|\bEmail\b|ILogger',spec_code)  # 名前・メール・ログを持たない
assert (root/'tests/Sem.EventEntry.Checks/SpectatorChecks.cs').exists() and (root/'docs/ui/EVENT-SPECTATOR-RELEASE-CONNECTION.ja.md').exists() and 'SpectatorChecks.RunAsync' in (root/'tests/Sem.EventEntry.Checks/Program.cs').read_text()
# WP17 PR①：回答だけの更新API（POST /api/ui/events/{id}/answers）。登録・観覧と同じ境界・権限（入力検査より先）・BEGIN IMMEDIATE。回答・コメントの検査／保存は登録と共通の処理（重複実装しない）。
# 書込み経路は演奏登録サービスだけ（上のループで検査）。曲数上限（MaxPicks）・枠（SongParts）・観覧（EventSpectators）・参加状態は書かない。内容は監査・ログ・応答へ出さない。新migrationなし（Kind=Answers は既存の列挙）。
ans_code=en_code[en_code.index('static string AnswersHash('):en_code.index('static string CommentHash(')]  # 回答だけの更新の本体（コメントのみの投稿の前まで）
assert 'AnswersKeyPrefix = "ans:"' in en_code and 'Kind = "Answers"' in ans_code and 'ResultJson = proxy ? JsonSerializer.Serialize(new ProxyAnswersStored(answersChanged), ResultOptions) : "[]"' in ans_code and 'previous.Kind != "Answers"' in ans_code and 'AnswersHash(input)' in ans_code  # 本人の結果は従来どおり "[]"（代理だけ変わった件数）
assert ans_code.index('AuthorizeCoreAsync')<ans_code.index('StoredEventValid')<ans_code.index('AnswersKeyPrefix')<ans_code.index('Code: "phaseChanged"')<ans_code.index('Code: "phaseClosed"')<ans_code.index('CheckAnswersAndCommentAsync(')<ans_code.index('IsPerformerAsync(')<ans_code.index('Code: "notParticipant"')<ans_code.index('SaveAnswerRowsAsync(')<ans_code.index('RegistrationOperations.Add')<ans_code.index('AnswersAction')<ans_code.index('CommentAction')<ans_code.index('SaveChangesAsync(ct) != expected')  # 判定の順序：権限→保存データ→冪等→フェーズ→回答・コメント→参加者→書込み→操作記録→監査
assert 'MaxPicks' not in ans_code and 'SongParts' not in ans_code and 'EventSpectators.Add' not in ans_code and 'EventSpectators.Remove' not in ans_code and 'ExecuteDelete' not in ans_code and 'ExecuteUpdate' not in ans_code and 'BumpParticipantAsync' not in ans_code and 'EventParticipantStates' not in ans_code and 'BusinessNotification' not in ans_code and not _re3.search(r'AssignedUserId\s*=(?!=)',ans_code)  # 曲数上限・枠・観覧・参加状態・通知を書かない
assert not _re3.search(r'\bDisplayName\b|\bEmail\b|ILogger',ans_code)  # 名前・メール・ログを持たない
assert 'AnswersUserPermitLimit { get; set; } = 20' in en_endpoint_code and '"event-entry-answers:"' in en_endpoint_code and 'EventEntryRules.ParseAnswersOnly' in en_endpoint_code and en_endpoint_code.index('Begin(c, id, "event-entry-answers:"')<en_endpoint_code.index('ParseAnswersOnly')<en_endpoint_code.index('AnswersOnlyAsync')
assert 'status = "updated"' in en_endpoint_code and 'case "notParticipant"' in en_endpoint_code
assert (root/'tests/Sem.EventEntry.Checks/AnswerOnlyChecks.cs').exists() and (root/'docs/ui/EVENT-ANSWER-COMMENT-CONNECTION.ja.md').exists() and 'AnswerOnlyChecks.RunAsync' in (root/'tests/Sem.EventEntry.Checks/Program.cs').read_text()
# WP17 PR③：コメントのみの投稿API（POST /api/ui/events/{id}/comments）。登録・観覧・回答と同じ境界・権限（入力検査より先）・BEGIN IMMEDIATE。コメントの検査（ParseComment）・期限（CommentOpen）は既存の共通処理。
# フェーズ・参加の有無は問わない。EventComments／CommentOperations を書く経路は演奏登録サービスだけ。RequestHashは64桁（CommentOperations の CHECK）。内容は監査・ログ・応答へ出さない。新migrationなし。
cmt_code=en_code[en_code.index('static string CommentHash('):en_code.index('static string CommentDeleteHash(')]  # コメントのみの投稿の本体（コメント削除の前まで）
assert 'CommentKeyPrefix = "cmt:"' in en_code and 'Kind = "Post"' in cmt_code and 'previous.Kind != "Post"' in cmt_code and 'CommentHash(input)' in cmt_code and 'SHA256.HashData' in cmt_code and 'Convert.ToHexStringLower(SHA256.HashData(' in cmt_code and '[..32]' not in cmt_code  # RequestHashは64桁の完全なSHA-256
assert cmt_code.index('AuthorizeCoreAsync')<cmt_code.index('StoredEventValid')<cmt_code.index('CommentKeyPrefix')<cmt_code.index('previous.RequestHash != hash')<cmt_code.index('CommentOpen(')<cmt_code.index('Code: "commentClosed"')<cmt_code.index('EventComments.Add(')<cmt_code.index('CommentOperations.Add(')<cmt_code.index('CommentAction')<cmt_code.index('SaveChangesAsync(ct) != expected')  # 判定の順序：権限→保存データ→冪等（内容照合）→期限→コメント→操作記録→監査
assert 'phase!' not in cmt_code and 'phase.' not in cmt_code and 'phaseChanged' not in cmt_code and 'phaseClosed' not in cmt_code and 'MaxPicks' not in cmt_code and 'IsPerformerAsync' not in cmt_code and 'EventSpectators' not in cmt_code and 'SongParts' not in cmt_code and 'EventQuestionAnswers' not in cmt_code and 'RegistrationOperations' not in cmt_code and 'EventParticipantStates' not in cmt_code and 'BusinessNotification' not in cmt_code and 'ExecuteDelete' not in cmt_code and 'ExecuteUpdate' not in cmt_code  # フェーズ・参加・回答・登録・通知を見ない／書かない
assert not _re3.search(r'\bDisplayName\b|\bEmail\b|ILogger',cmt_code)  # 名前・メール・ログを持たない
assert en_code.count('CommentOperations.Add(')==3 and cmt_code.count('CommentOperations.Add(')==1 and en_code.count('EventComments.Add(')==2  # コメントの操作記録は投稿・管理者の削除・本人の削除の3か所。コメントの追加は共通の保存（SaveAnswerRowsAsync）とこの投稿の2か所だけ
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='EventEntryService.cs': continue
    assert not _re3.search(r'CommentOperations\s*\.\s*(Add|AddRange|Remove|RemoveRange|ExecuteDelete|ExecuteDeleteAsync|ExecuteUpdate|ExecuteUpdateAsync)\b',source_file.read_text()), source_file  # 操作記録を書く経路は演奏登録サービスだけ（コメント削除もこのサービス）
assert 'CommentUserPermitLimit { get; set; } = 20' in en_endpoint_code and '"event-entry-comment:"' in en_endpoint_code and 'CommentBodyLimit = 32 * 1024' in en_endpoint_code and 'EventEntryRules.ParseCommentOnly' in en_endpoint_code and en_endpoint_code.index('Begin(c, id, "event-entry-comment:"')<en_endpoint_code.index('ParseCommentOnly')<en_endpoint_code.index('CommentOnlyAsync')
assert 'status = "posted"' in en_endpoint_code and 'CommentBodyLimit);' in en_endpoint_code and 'int bodyLimit = BodyLimit' in en_endpoint_code
assert (root/'tests/Sem.EventEntry.Checks/CommentChecks.cs').exists() and 'CommentChecks.RunAsync' in (root/'tests/Sem.EventEntry.Checks/Program.cs').read_text()
# WP17 PR⑤：管理者によるコメント削除API（POST /api/ui/events/{id}/comment-deletions）。全体管理者または担当管理者だけ（毎回DB確認。非担当・不明は同じ404で入力検査より先）・BEGIN IMMEDIATE。
# EventComments を消す経路は演奏登録サービスのこの1本だけ（上のループで他ファイルを検査）。対象は（コメントID＋イベントID）で、行数1のときだけ操作記録・監査を書く。0行はalready（何も書かない）。
# 本文・名前・コメントIDは監査・ログ・応答へ出さない。フェーズ・期限・理由・通知は無い。RequestHashは64桁。新migrationなし。
del_code=en_code[en_code.index('static string CommentDeleteHash('):en_code.index('static string CommentOwnDeleteHash(')]  # 管理者の削除の本体（本人の削除の前まで）
own_code=en_code[en_code.index('static string CommentOwnDeleteHash('):]  # 本人の削除の本体（末尾まで）
assert 'CommentDeleteKeyPrefix = "cmd:"' in en_code and 'Kind = "Delete"' in del_code and 'previous.Kind != "Delete"' in del_code and 'CommentDeleteHash(input)' in del_code and 'Convert.ToHexStringLower(SHA256.HashData(' in del_code and '[..32]' not in del_code and '"delete\\n"' in del_code
assert del_code.index('AuthorizeCoreAsync')<del_code.index('requireManage: true')<del_code.index('StoredEventValid')<del_code.index('CommentDeleteKeyPrefix')<del_code.index('previous.RequestHash != hash')<del_code.index('ExecuteDeleteAsync(')<del_code.index('CommentOperations.Add(')<del_code.index('CommentDeletedAction')<del_code.index('SaveChangesAsync(ct) != expected')  # 判定の順序：管理権限→保存データ→冪等（内容照合）→物理削除→操作記録→監査
assert del_code.count('ExecuteDeleteAsync(')==1 and 'EventComments.Where(c => c.Id == input.CommentId && c.EventId == eventId' in del_code and 'removed == 0' in del_code and del_code.index('removed == 0')<del_code.index('CommentOperations.Add(')  # コメントを消す経路は1か所。対象はコメントIDとイベントIDの両方で、0行は何も書かずに返す
assert 'phase!' not in del_code and 'phaseChanged' not in del_code and 'phaseClosed' not in del_code and 'CommentOpen(' not in del_code and 'commentClosed' not in del_code and 'MaxPicks' not in del_code and 'EventSpectators' not in del_code and 'SongParts' not in del_code and 'EventQuestionAnswers' not in del_code and 'RegistrationOperations' not in del_code and 'EventParticipantStates' not in del_code and 'BusinessNotification' not in del_code and 'ExecuteUpdate' not in del_code  # フェーズ・期限・参加・回答・登録・通知を見ない／書かない
assert not _re3.search(r'\bDisplayName\b|\bEmail\b|ILogger|\bBody\b|input\.CommentId\s*\}|Reason',del_code[del_code.index('SaveChangesAsync(ct)')-400:])  # 名前・メール・ログ・本文・理由を持たない
assert _re3.search(r'Action = CommentDeletedAction, EntityId = eventId',del_code) and 'CommentId' not in del_code[del_code.index('db.Audits.Add('):del_code.index('var expected')]  # 監査はイベントIDだけ（コメントIDを含めない）
assert 'requireManage) return' in en_code and 'Begin(c, id, "event-entry-comment-delete:", o => o.CommentDeleteUserPermitLimit, CommentDeleteBodyLimit, requireManage: true)' in en_endpoint_code and 'service.AuthorizeAsync(session, id, c.RequestAborted, requireManage)' in en_endpoint_code  # 管理権限の確認は入力検査より先（Begin内）
assert 'CommentDeleteUserPermitLimit { get; set; } = 30' in en_endpoint_code and 'CommentDeleteBodyLimit = 4 * 1024' in en_endpoint_code and 'EventEntryRules.ParseCommentDelete' in en_endpoint_code and en_endpoint_code.index('Begin(c, id, "event-entry-comment-delete:"')<en_endpoint_code.index('ParseCommentDelete')<en_endpoint_code.index('DeleteCommentAsync')
assert 'status = r.CommentDeleted ? "deleted" : "already"' in en_endpoint_code and 'CommentDeletedAction] = "コメント削除"' in (web/'Runtime/EventAuditReader.cs').read_text()
assert (root/'tests/Sem.EventEntry.Checks/CommentDeleteChecks.cs').exists() and 'CommentDeleteChecks.RunAsync' in (root/'tests/Sem.EventEntry.Checks/Program.cs').read_text()
# WP17 PR⑦：本人によるコメント削除API（POST /api/ui/events/{id}/my-comment-deletions）。権限は演奏登録・コメント投稿と同じ閲覧権限（requireManage なし。不明・Hidden非管理者は同じ404で入力検査より先）・BEGIN IMMEDIATE。
# 消せるのは（コメントID＋イベントID＋本人）の行だけ。0行（存在しない・削除済み・他人・他イベント）はalready（何も書かず、区別しない）。監査は新しい CommentOwnDeleted（Detailは AuditDetailText の固定語彙）。編集は未接続（mockに位置がなく、保存モデルの変更＝migrationが要るため）。
assert 'CommentOwnDeleteKeyPrefix = "cmo:"' in en_code and 'CommentOwnDeletedAction = "CommentOwnDeleted"' in en_code and 'Kind = "Delete"' in own_code and 'previous.Kind != "Delete"' in own_code and '"ownDelete\\n"' in own_code and 'CommentOwnDeleteHash(input)' in own_code and 'requireManage' not in own_code
assert own_code.index('AuthorizeCoreAsync')<own_code.index('StoredEventValid')<own_code.index('CommentOwnDeleteKeyPrefix')<own_code.index('previous.RequestHash != hash')<own_code.index('ExecuteDeleteAsync(')<own_code.index('CommentOperations.Add(')<own_code.index('CommentOwnDeletedAction')<own_code.index('SaveChangesAsync')  # 判定の順序
assert own_code.count('ExecuteDeleteAsync(')==1 and 'EventComments.Where(c => c.Id == input.CommentId && c.EventId == eventId && c.UserId == me)' in own_code and 'removed == 0' in own_code and own_code.index('removed == 0')<own_code.index('CommentOperations.Add(')  # 他人・他イベントのコメントは消えない。0行は何も書かない
assert 'AuditDetailText.Summary("本人によるコメント1件の削除")' in own_code and 'CommentId' not in own_code[own_code.index('db.Audits.Add('):own_code.index('var expected')] and 'Body' not in own_code and 'DisplayName' not in own_code  # 監査にコメントID・本文・名前を書かない
assert 'Begin(c, id, "event-entry-my-comment-delete:", o => o.OwnCommentDeleteUserPermitLimit, CommentDeleteBodyLimit)' in en_endpoint_code and 'requireManage' not in en_endpoint_code[en_endpoint_code.index('static async Task DeleteOwnComment('):en_endpoint_code.index('static async Task WriteConflict(')] and 'OwnCommentDeleteUserPermitLimit { get; set; } = 30' in en_endpoint_code and 'service.DeleteOwnCommentAsync(entry.Session, id, input, c.RequestAborted)' in en_endpoint_code and en_endpoint_code.count('EventEntryRules.ParseCommentDelete')==2  # 境界・流量・入力検査は管理者の削除と共通
assert 'CommentOwnDeletedAction] = "コメント削除（本人）"' in (web/'Runtime/EventAuditReader.cs').read_text() and 'bool IsOwn' in (web/'Runtime/EventDetailReader.cs').read_text() and 'x.UserId==userId)' in (web/'Runtime/EventDetailReader.cs').read_text()  # 監査の表示名・詳細の comments[].isOwn（本人かどうかだけ。利用者IDは出さない）
assert (root/'tests/Sem.EventEntry.Checks/OwnCommentDeleteChecks.cs').exists() and 'OwnCommentDeleteChecks.RunAsync' in (root/'tests/Sem.EventEntry.Checks/Program.cs').read_text()
# WP15 PR③b：演奏登録のUI接続（ProductUI/event-view.js）。送信先は登録API1本だけ・状態はメモリだけ（localStorage・模擬認証・ダミー値を使わない）・二重送信防止・
# 失敗を成功表示しない・3文字未満のコメントを送らない・answersは有効な全設問をキー付きで送る・入力中／送信中は定期再取得を止める・未接続の機能は成功を偽らない。
entry_ui=view[view.index('// ---- 本人の演奏登録（WP15 PR③b）'):view.index('// コメント下書きは同一文書の本人×イベントだけ。')]
# 仮申し込みのロック（5分）：送信先は entry-locks・entry-lock-release の2本だけ。残り時間はサーバーの期限と時刻の差（端末の時計に頼らない・performance.now）で数え、1秒ごとのタイマーは1本だけ。端末保存・乱数・時限の成功表示を使わない。
lk_ui=view[view.index('// ---- 仮申し込みのロック（5分）'):view.index('// ---- 本人の演奏登録（WP15 PR③b）')]
assert lk_ui.count("'entry-locks'")==1 and lk_ui.count("'entry-lock-release'")==1 and lk_ui.count('overviewSend(')==2 and lk_ui.count('fetch(')==0
assert lk_ui.count('setInterval(')==1 and 'setInterval(lkTick,1000)' in lk_ui and 'performance.now()' in lk_ui and 'Date.now' not in lk_ui and 'setTimeout' not in lk_ui and not _re3.search(r'localStorage|sessionStorage|document\.cookie|indexedDB|Math\.random|\bmock|demo',lk_ui)
assert 'Date.parse(l.expiresAt),now=Date.parse(l.serverNow)' in lk_ui and 'exp-now' in lk_ui  # 残り時間は、サーバーの期限とサーバーの現在時刻の差
assert "requireLock:true" in entry_ui and "code==='lockExpired'" in entry_ui and 'entry-lock-expired' in entry_ui and '他ユーザーが手続き中' in view  # 確定は有効な確保を確認して送る・期限切れは何も登録せず案内・他の人の手続き中を表示
assert entry_ui.count("'registration'")==1 and entry_ui.count('fetch(')==0 and entry_ui.count('overviewSend(')==1  # 送信は共通のPOST部品（CSRF・同一オリジン）経由で、登録APIへだけ
assert not _re3.search(r'localStorage|document\.cookie|indexedDB|Math\.random|\bmock|demo|\.db\b|setTimeout|setInterval',entry_ui)  # 端末保存・模擬動作・ダミー値・時限の成功表示を使わない
assert 'if(!s||s.busy||s.editing)return;if(!s.flow)return;const gate=enGate(v,s.flow);if(gate.disabled)return;' in entry_ui and 's.busy=true' in entry_ui and 's.op=createUuid()' in entry_ui and 's.sig!==sig' in entry_ui  # 二重送信の防止・同じ内容は同じoperationId・内容を変えたら新しいoperationId
assert 'enCount(text)' in entry_ui and 'if(n>=3)body.comment=text' in entry_ui and 'answers[q.id]=' in entry_ui and 'q.required&&!t' in entry_ui  # 3文字以上だけcomment・全設問をキー付きで送る・必須はUIで先にブロック
assert 'const definite=r.status>=400&&r.status<500' in entry_ui and "s.error='サーバーでエラーが発生しました" in entry_ui and 'if(ok){' in entry_ui  # 成功表示は検証済みの200だけ
assert "editing:()=>overviewScope!==null||enHold()" in view and 'enReset()' in view and "window.addEventListener('pagehide',()=>{closeCreate();enReset();})" in view  # 入力中・送信中は再取得しない・認証消失／画面離脱で状態を捨てる
assert 'entry-scope' in entry_ui and '代理登録は接続済みです' in entry_ui and '代理登録は未接続です' not in view  # 代理登録は接続済み（PR #352）と明示し、旧「未接続」文言を残さない
# WP16 PR②：観覧のみの申込みのUI接続。送信先は観覧API1本（共通のPOST部品経由・同じ送信関数）・演奏登録と同じ二重送信防止／operationId規則／必須ブロック／3文字以上のコメント。
# 観覧は「枠未選択・Custom・本人が未登録・編集modeでない」だけ（MaxPicksは問わない）。満員は無効。成功は検証済みの200（status==='registered'）だけ。
assert "sp?'spectator':'registration'" in entry_ui and entry_ui.count('overviewSend(')==1 and entry_ui.count('fetch(')==0
assert "if(flow==='spectator'){" in entry_ui and "if(!(s.form&&v.phaseKind==='Custom'&&v.selfState==='none'))return{disabled:true,hide:true,mode:flow};" in entry_ui and "'参加人数上限に達しています'" in entry_ui and 'function enFull(v)' in entry_ui  # 観覧のみは「Custom・本人が未登録」だけ。満員は無効（押せるのはキャンセル待ちを受け付けるときだけ）
assert "function enForm(v,editing){return !editing&&v.phaseKind==='Custom'&&enValid(v)&&(v.maxPicks!==0||v.selfState==='none'||enAnswerable(v));}" in entry_ui  # MaxPicks=0でも観覧のみ・回答だけの更新を受け付ける状態なら設問・コメント欄を描く
assert 'data-entry-mode="${g.mode}"' in entry_ui and "['registered','waitlisted'].includes(b.status)&&Number.isSafeInteger(b.answersSaved)&&typeof b.commentPosted==='boolean'" in entry_ui  # 成功表示は検証済みの応答だけ
assert "code==='performer'" in entry_ui and "code==='already'" in entry_ui and "sp||am?{phaseId:v.phaseId,answers}:{phaseId:v.phaseId,slotIds:[...s.selected],answers,requireLock:true}" in entry_ui and 'JSON.stringify({mode:gate.mode,...body})' in entry_ui  # 観覧に slotIds を送らない・種別を含む署名で operationId を切り替える
assert '観覧のみの申込みは接続済み' in view and '観覧のみの申込み' not in view[view.index('id="entry-scope"'):view.index('id="entry-scope"')+260]  # 未接続の一覧から観覧を外す
assert 'SEM_FOCUSED_EVENT_ENTRY' in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_EVENT_ENTRY: '1'" in workflow and (root/'scripts/event-entry-browser.cjs').exists()
# WP17 PR②：設問回答だけの更新のUI接続。送信先は回答API1本（共通のPOST部品経由・同じ送信関数）・演奏登録／観覧と同じ二重送信防止／operationId規則／必須ブロック／3文字以上のコメント。
# answersモードは「枠未選択・Custom・本人が演奏者または観覧者・使用中の設問が1件以上・編集modeでない」だけ（MaxPicksは問わない）。本文は {phaseId, answers(全設問), comment?}（slotIdsを送らない）。
# 成功は検証済みの200（status==='updated'・operationId一致・answersSavedが整数・commentPostedが真偽値）だけ。成功後は詳細を取り直して公開集計を再描画し、未送信のコメントは投稿できたときだけ空にする。
assert entry_ui.count("am?'answers':sp?'spectator':'registration'")==1 and entry_ui.count('overviewSend(')==1 and entry_ui.count('fetch(')==0  # 送信先は共通のPOST部品経由で、回答APIは1経路
assert "function enAnswerable(v){return (v.selfState==='performer'||v.selfState==='spectator')&&Array.isArray(v.entryQuestions)&&v.entryQuestions.length>0;}" in entry_ui and 'maxPicks' not in entry_ui[entry_ui.index('function enAnswerable'):entry_ui.index('function enForm')]  # 参加者かつ設問あり。MaxPicksを問わない
assert "if(flow==='answers'){if(!(s.form&&enAnswerable(v)&&!s.selected.size))return{disabled:true,hide:true,mode:flow};" in entry_ui and entry_ui.index("if(s.editing)return")<entry_ui.index("if(flow==='spectator')")<entry_ui.index("if(flow==='answers')")  # 編集中は先に無効・観覧・回答・パートの順
assert "b.status==='updated'&&Number.isSafeInteger(b.answersSaved)&&typeof b.commentPosted==='boolean'" in entry_ui and 'b.operationId===op' in entry_ui and "'設問回答を更新しました（登録パートと登録数は変更していません）'" in entry_ui  # 形式違いの200は成功にしない
assert "code==='notParticipant'" in entry_ui and 'JSON.stringify({mode:gate.mode,...body})' in entry_ui  # 参加していない409・署名に種別を含む
assert '設問回答だけの更新・コメントのみの投稿・管理者による代理登録は未接続' not in view and '設問回答だけの更新（公開集計へ即時反映）とコメントのみの投稿も接続済み' in view and '設問回答だけの更新' not in view[view.index('id="entry-scope"'):view.index('id="entry-scope"')+120]  # 未接続の一覧から外す（WP17 PR④でコメントのみの投稿も接続済みへ）
assert 'SEM_FOCUSED_EVENT_ANSWER_COMMENT' in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_EVENT_ANSWER_COMMENT: '1'" in workflow and (root/'scripts/event-answer-comment-browser.cjs').exists()
# WP17 PR④：コメントのみの投稿のUI接続。送信先はコメントAPI1本（POST /api/ui/events/{id}/comments）で、共通のPOST部品 overviewSend 経由の2入口だけ（主ボタンの comment モードと独立モーダル）。
# comment モードは「枠未選択・コメント3文字以上・コメント受付中」で、編集mode・未参加の観覧モード・参加者の回答モード・枠選択より後ろ。本文は {operationId, comment} だけ（phaseId・slotIds・answersを送らない）。
# 成功は検証済みの200（status==='posted'・operationId一致・項目は operationId と status だけ）だけ。結果不明は同じ本文・同じ operationId で再送し、本文を変えたら新しい operationId。送信中は×・Escape・キャンセルで閉じない。
cm_ui=view[view.index('function cmFail('):view.index('function bindComment(')]  # 独立モーダルの送信部
assert view.count("'comments'")==2 and "cm?'comments':am?'answers':sp?'spectator':'registration'" in entry_ui and "JSON.stringify({operationId:rec.op,comment:text}),'comments',{}" in cm_ui  # 送信先は2入口のみ
assert 'overviewSend(' in cm_ui and 'fetch(' not in cm_ui and 'localStorage' not in cm_ui and 'sessionStorage' not in cm_ui and 'phaseId' not in cm_ui and 'slotIds' not in cm_ui and 'answers' not in cm_ui  # 共通のPOST部品経由・端末ストレージなし・本文はcommentだけ
assert "const body=cm?{}:sp||am?{phaseId:v.phaseId,answers}:{phaseId:v.phaseId,slotIds:[...s.selected],answers,requireLock:true};if(n>=3)body.comment=text;" in entry_ui and "qs=cm?[]:v.entryQuestions" in entry_ui  # commentモードの本文は comment だけ（設問・phaseId・slotIdsなし）
assert "mode:'comment'" not in entry_ui and '#apply-parts' in entry_ui and 'id="entry-cancel"' in entry_ui  # 主ボタンのコメントモードは廃止（コメントのみの投稿は独立モーダル。申込みのモーダルでは任意のコメントを同時に送る）
assert "v.canComment&&!dis?'':' disabled'" in entry_ui and 'id="comment-input"' in entry_ui  # コメント欄はフォームに依存せず受付中なら有効（編集modeは除く）。入力でモード表示も更新
assert "Object.keys(b).sort().join(',')==='operationId,status'&&b.operationId===op&&b.status==='posted'" in entry_ui and "Object.keys(b).sort().join(',')==='operationId,status'&&b.operationId===rec.op&&b.status==='posted'" in cm_ui  # 形式違いの200は成功にしない（主ボタン・モーダル）
assert "if(cm){s.error=cmFail(status,code);" in entry_ui and "toast('コメントを投稿しました')" in cm_ui and 'commentOps.delete(editor.id)' in cm_ui and 'commentOps.clear()' in view and 'editor.discard=true;close();' in cm_ui  # エラー表示は共通関数・成功で下書きと操作番号を破棄しトースト
assert "createBusy:()=>createBusyNow()||commentBusyNow()||!!commentDelete?.busy||!!selfRelease?.busy||!!rqModal?.busy||!!scModal?.busy||!!mnModal?.busy||!!cnModal?.busy||!!pxModal?.busy||!!nxm?.busy||!!peModal?.busy,commentSubmit,commentDeleteSubmit,closeCommentDelete,selfReleaseSubmit,closeSelfRelease,checkinQrSubmit,closeCheckinQr," in view and "window.SemEventView.commentSubmit({close:()=>dialog.close(),unauthorized:guardedExpiry(),saved:()=>refresh(true)})" in adapter and "dialog.addEventListener('cancel',e=>{if(window.SemEventView.createBusy())e.preventDefault();})" in adapter  # 送信中は×・Escapeで閉じない・成功で詳細を取り直す
assert '投稿保存は未接続' not in view and 'コメントのみの投稿は未接続' not in view and 'コメントのみの投稿' not in view[view.index('id="entry-scope"'):view.index('id="entry-scope"')+260] and '管理者によるコメント削除も接続済みです' in view[view.index('id="detail-scope"'):view.index('id="detail-scope"')+1200] and '管理者によるコメント削除・' not in view[view.index('id="detail-scope"'):view.index('id="detail-scope"')+1200] and '本人によるコメントの削除も接続済みです（本人のコメントの編集は未接続）' in view[view.index('id="detail-scope"'):view.index('id="detail-scope"')+1200] and '本人のコメントの編集と削除' not in view  # 未接続の一覧から外す（管理者のコメント削除はWP17 PR⑥、本人の削除はPR⑦で接続済みへ。本人の編集は未接続のまま）
assert "id=\"comment-only\"" in view and 'POST1回' in (root/'scripts/comment-editor-browser.cjs').read_text() and 'comments' in (root/'scripts/event-answer-comment-browser.cjs').read_text()  # 検査が追随している（コメント集中検査は×・Escape・キャンセルでPOSTなし／投稿でだけPOST1回）
# WP17 PR⑥：管理者によるコメント削除のUI接続。送信先は削除API1本（POST /api/ui/events/{id}/comment-deletions）で、共通のPOST部品 overviewSend 経由の1入口だけ。
# 「削除」ボタンは詳細の canManage（全体管理者または担当管理者）のときだけ・編集modeでも出す（mock準拠）。確認モーダルの「削除する」で即時に1回（下書きにしない）。本文は {operationId, commentId} だけ。
cd_ui=view[view.index('// ---- 管理者によるコメント削除（WP17 PR⑥）と本人によるコメント削除（PR⑦）'):view.index(' // ---- 本人による登録の取り消し。')]
sr_ui=view[view.index(' // ---- 本人による登録の取り消し。'):view.index(' // ---- 本人による登録の取り消しの許可設定')]
ss_ui=view[view.index(' // ---- 本人による登録の取り消しの許可設定'):view.index(' // 申請の一覧（メモリだけ）')]
req_ui=view[view.index(' // 申請の一覧（メモリだけ）'):view.index(' // 管理者の概要入力。')]
assert req_ui.count('overviewSend(')==1 and req_ui.count('fetch(')==1 and "/my-release-requests'" in req_ui and "'/'+kind" in req_ui and "method:'POST'" not in req_ui.split('fetch(')[1].split(')')[0] and 'localStorage' not in req_ui and 'sessionStorage' not in req_ui and 'console.' not in req_ui and 'innerHTML' not in req_ui and 'textContent=' in req_ui  # 取り消しの申請の一覧・取り下げ・判断UI：共通のPOST部品経由・端末ストレージ・consoleを使わず、理由・名前は textContent だけで入れる
assert sr_ui.count('overviewSend(')==1 and "'my-releases'" in sr_ui and 'fetch(' not in sr_ui and 'localStorage' not in sr_ui and 'sessionStorage' not in sr_ui and 'console.' not in sr_ui and 'textContent=' in sr_ui and 'dataset.selfRelease' in sr_ui and 'spectator:!slot' in sr_ui  # 本人の取り消しUI：共通のPOST部品経由・本文は4項目だけ・端末ストレージ・consoleを使わず、確認モーダルの文はtextContentで入れる
assert cd_ui.count('overviewSend(')==1 and "'comment-deletions'" in cd_ui and "'my-comment-deletions'" in cd_ui and "m.path,{})" in cd_ui and "JSON.stringify({operationId:rec.op,commentId:m.id})" in cd_ui and 'fetch(' not in cd_ui and 'localStorage' not in cd_ui and 'sessionStorage' not in cd_ui and 'console.' not in cd_ui  # 共通のPOST部品経由・本文は2項目だけ・端末ストレージ・consoleを使わない
assert "Object.keys(b).sort().join(',')==='operationId,status'&&b.operationId===rec.op&&(b.status==='deleted'||b.status==='already')" in cd_ui and "toast(b.status==='deleted'?'コメントを削除しました':'既に削除されています')" in cd_ui  # 成功の検証（形式違いの200は成功にしない）・結果表示
assert 'commentDeleteOps.delete(m.id)' in cd_ui and 'commentDeleteOps.get(m.id)||{op:createUuid()}' in cd_ui and 'commentDeleteOps.clear()' in view and 'const definite=r.status>=400&&r.status<500;if(definite&&same)commentDeleteOps.delete(m.id)' in cd_ui  # 結果不明は同じ operationId を再利用・確定した失敗と成功で破棄・本人が変われば破棄
assert "const m=commentDelete,d=document.querySelector('#dialog');" in cd_ui and 'm.busy||m.dead' in cd_ui and 'cdSetBusy(m,true)' in cd_ui and "setAttribute('aria-busy'" in cd_ui and "cancel.onclick=()=>{const m=commentDelete;if(m?.busy)return;d.close();if(m?.dead)options.overviewSaved?.();}" in cd_ui  # 二重クリック防止・送信中はキャンセルできない（×・Escapeは createBusy で止める）
assert "options.notice('コメントを削除','')" in cd_ui and "submit.textContent='削除する'" in cd_ui and 'このコメントを削除しますか？' in cd_ui and "d.dataset.commentDelete='true'" in cd_ui  # 確認モーダルの文言（mockと同じ）
assert 'cdFail(r.status,r.body)' in cd_ui and all(t in cd_ui for t in ['status===409','status===400','status===403','status===404','status===422','status===429']) and 'コメントが削除されたかどうかを確認できません' in cd_ui and 'if(definite&&(r.status===403||r.status===404))m.dead=true' in cd_ui  # 確定した失敗の表示・結果不明の再送案内・権限喪失は閉じて取り直す
assert "v.canManage||(c.isOwn&&ownCommentDeletable(c.createdAt))?`<button type=\"button\" class=\"danger\" data-delete-comment=\"${esc(c.id)}\">削除</button>`:''" in view and "OWN_COMMENT_DELETE_MS=10*60*1000" in view and "cdOpen(options,v.id,b.dataset.deleteComment,v.canManage?'comment-deletions':'my-comment-deletions')" in view and "typeof c.isOwn==='boolean'" in view and "/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(c.id)" in view  # canManage（管理者）または本人（isOwn）のときだけ削除ボタン・管理者は管理者API・本人は本人APIへ送る・コメントIDはGUIDを検査・isOwn は真偽値だけ（WP17 PR⑦）
assert "window.SemEventView.commentDeleteSubmit({close:()=>dialog.close(),unauthorized:guardedExpiry(),saved:()=>refresh(true)})" in adapter and adapter.count('closeCommentDelete()')==2 and "delete dialog.dataset.commentDelete" in adapter  # 配線：送信・閉じる／切替で破棄・成功で詳細を取り直す
assert 'SEM_FOCUSED_EVENT_COMMENT_DELETE' in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_EVENT_COMMENT_DELETE: '1'" in workflow and 'comment-deletions' in (root/'scripts/event-comment-delete-browser.cjs').read_text()  # 検査が追随している（専用ファイル・専用step）
assert 'SEM_FOCUSED_SELF_RELEASE' in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_SELF_RELEASE: '1'" in workflow and 'my-releases' in (root/'scripts/event-self-release-browser.cjs').read_text()  # 本人の取り消しUIの検査が追随している（専用ファイル・専用step）
# 本人による登録の取り消しのイベントごとの許可設定（オーナー決定：管理者がイベントごとにOK/NG。既定はNG＝採用mockの「登録後のキャンセルは運営へご相談ください」）。
# 保存は SessionEvents.SelfReleaseAllowed（新migration）。設定APIは管理者だけ・値の指定 {allowed}。my-releases は許可のときだけ。詳細の読取の末尾に selfReleaseAllowed。
ss_code=(root/'src/Sem.Web/Runtime/EventSelfReleaseSettingEndpoints.cs').read_text()
assert ss_code.count('MapPost(')==1 and '"/api/ui/events/{id}/self-release-setting"' in ss_code and '.RequireRateLimiting(EventCreationEndpoints.Policy)' in ss_code and 'c.Response.Headers.CacheControl = "no-store"' in ss_code and 'JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit' in ss_code and 'public const int BodyLimit = 1024;' in ss_code  # 境界（CSRF・Origin・1KiB）・no-store・IP別の流量は管理APIと同じ
assert ss_code.index('ProfileEditEndpoints.Session(c)')<ss_code.index('SelfReleaseSettingUserPermitLimit')<ss_code.index('service.AuthorizeAsync(session, id')<ss_code.index('TryParse(document.RootElement')<ss_code.index('service.SaveAsync(')  # セッション→流量→権限（404）→入力検査（400）→保存の順
assert 'properties.Length != 1 || properties[0].Name != "allowed"' in ss_code and 'new { allowed = r.Allowed, changed = r.Changed }' in ss_code  # 本文は {allowed} だけ・応答は {allowed, changed} だけ
assert 'if (e is null || !user.IsAdmin && !e.Managed) return (EventSelfReleaseSettingStatus.NotFound, false);' in ss_code and 'u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp' in ss_code and 'RevokedAuthSessions' in ss_code  # 全体管理者または担当管理者だけ（毎回DB確認。非担当・不明は同じ404）
assert 'BeginTransaction(deferred: false)' in ss_code and 'if (current == allowed) return new(EventSelfReleaseSettingStatus.Ok, allowed, Changed: false);' in ss_code and 'x.SelfReleaseAllowed == current' in ss_code and 'SetProperty(x => x.RowVersion' not in ss_code  # 同じ値は何も書かない（冪等）・条件付きUPDATE・概要の版は変えない
assert 'public const string AuditAction = "EventSelfReleaseSettingChanged";' in ss_code and 'Detail = "本人による登録の取り消し：" + Label(current) + " → " + Label(allowed)' in ss_code and '[EventSelfReleaseSettingService.AuditAction] = "本人による取り消しの設定変更"' in (root/'src/Sem.Web/Runtime/EventAuditReader.cs').read_text()  # 監査（変更前→後）と監査ログの日本語ラベル
assert 'app.MapSemEventSelfReleaseSetting();' in (root/'src/Sem.Web/Runtime/EventOverviewReader.cs').read_text() and 'services.AddScoped<EventSelfReleaseSettingService>();' in (root/'src/Sem.Web/Runtime/EventCreationEndpoints.cs').read_text()  # 実認証モード（MapSemEventOverview）の中だけに登録
# 兼務の例外の申請（F06・QRQ19）：申請は判定だけ（checkOnly）で書かず、承認は登録コアを通って兼務の判定だけを外す。自分の申請は判断できない。
_pe=(root/'src/Sem.Web/Runtime/EventEntryService.PartException.cs').read_text();_pep=(root/'src/Sem.Web/Runtime/EventEntryEndpoints.PartException.cs').read_text()
assert 'partException: true, checkOnly: true)' in _pe and _pe.count('RegisterCoreAsync(s,')==2 and 'requireManage: true' in _pe and _pe.index('Code: "selfDecision"')<_pe.index('Code: "notPending"));\n        if (approve)') and 'ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId' not in _pe
assert _pep.count('MapPost(')==3 and _pep.count('MapGet(')==1 and _pep.count('RequireRateLimiting(Policy)')==4 and 'requireManage: action == "decision"' in _pep and 'AddPartExceptionRoutes(app);' in (root/'src/Sem.Web/Runtime/EventEntryEndpoints.cs').read_text()
xr_ui=view[view.index(' // ---- 兼務の例外の申請（F06'):view.index(' // ---- 仮申し込みのロック（5分）')]
assert xr_ui.count('overviewSend(')==2 and xr_ui.count('fetch(')==1 and 'localStorage' not in xr_ui and 'sessionStorage' not in xr_ui and 'console.' not in xr_ui and xr_ui.count('innerHTML')==1 and "d.innerHTML='<form" in xr_ui  # 名前・理由・曲名は textContent だけ（innerHTML は固定の枠だけ）
_srsvc=(root/'src/Sem.Web/Runtime/EventEntryService.SelfRelease.cs').read_text()
assert 'if (!e!.SelfReleaseAllowed) throw new Abort(new(EventEntryStatus.Conflict, Code: "selfReleaseDisabled"));' in _srsvc and _srsvc.index('AuthorizeCoreAsync(s, eventId, now, ct)')<_srsvc.index('Code: "operationId"')<_srsvc.index('Code: "selfReleaseDisabled"')<_srsvc.index('Code: "phaseChanged"')  # 閲覧権限（404）→保存済みの結果の再送→許可設定→フェーズの順
assert 'if (r.Code == "selfReleaseDisabled")' in (root/'src/Sem.Web/Runtime/EventEntryEndpoints.cs').read_text() and '"このイベントでは、登録後のキャンセルは運営へご相談ください。"' in (root/'src/Sem.Web/Runtime/EventEntryEndpoints.cs').read_text()
_dr=(root/'src/Sem.Web/Runtime/EventDetailReader.cs').read_text()
assert 'ProxyChange[]? ProxyChanges=null,bool SelfReleaseAllowed=false,WaitlistView? Waitlist=null,EntryLockView? EntryLock=null);' in _dr and 'await ProxyChangesAsync(db,id,userId,ct),e.SelfReleaseAllowed,await WaitlistAsync(db,e,userId,manage,now,ct),ownLocks.Length==0?null:new EntryLockView(' in _dr  # 詳細の読取の末尾に selfReleaseAllowed（追加の読取要求なし）
assert "selfReleaseAllowed:pick('selfReleaseAllowed')" in view and "selfReleaseAllowed:f('SelfReleaseAllowed')==='true'" in view and 'name="SelfReleaseAllowed"' in view and "typeof v.selfReleaseAllowed==='boolean'" in view and 'self-release-setting' not in view and 'data-self-release-setting' not in view  # 許可設定は概要の編集（概要と一緒に保存。値は真偽だけ）へ移した。登録欄の専用ボタン・専用POSTは使わない
assert "waitlistEnabled:f('WaitlistEnabled')==='true'" in view and "waitlistEnabled:pick('waitlistEnabled')" in view and 'name="WaitlistEnabled"' in view and "(v.waitlistDeadline===null||typeof v.waitlistDeadline==='string')" in view and 'waitlist-save' not in view and "id=\"waitlist-enabled\"" not in view  # キャンセル待ちの受け入れ・期限は「概要を編集」の参加人数上限の隣（概要と一緒に保存）。登録欄には現在値と待ちの人の一覧だけ
assert "function ssBlock(v,esc){if(!en||en.editing||v.canManage!==true)return '';return '<div id=\"self-release-requests\" aria-live=\"polite\"></div>';}" in view  # 登録欄には担当管理者向けの申請欄の入れ物だけを置く
assert "function srBlock(v,esc){if(!en||en.editing||v.selfReleaseAllowed!==true||" in sr_ui and "en.busy||v.selfReleaseAllowed!==true||v.phaseKind!=='Custom'" in sr_ui and "'selfReleaseDisabled','requestPending'].includes(code)))m.dead=true;" in sr_ui  # 参加者：許可のときだけ「取り消す」（偽・欠落は出さない）。409 selfReleaseDisabled は再送不可
assert "${v.selfReleaseAllowed===true?'自分の登録の取り消しは、受付中に「自分の登録」欄から理由を書いて申請できます（担当管理者の承認で取り消されます）':'登録後のキャンセルは運営へご相談ください'}" in view  # 許可していないイベントは採用mockと同じ案内文
assert 'SelfReleaseAllowed' in (root/'scripts/event-self-release-browser.cjs').read_text() and 'selfReleaseDisabled' in (root/'scripts/event-self-release-browser.cjs').read_text()  # 集中ブラウザー検査が許可設定の切替と参加者側の拒否を確かめる
# WP18：イベント詳細の自動再取得（ProductUI/authentication.js の autoTick／event-view.js の enSync・enHold・enAnnounce）。間隔5〜10秒・非表示で停止・表示復帰で即時取得・入力と選択の保持・他の人の確保の通知・失敗は黙って次回へ。
_auto=adapter[adapter.index(' let autoAt=0,autoMiss=false,autoMisses=0;'):adapter.index("document.addEventListener('visibilitychange'")+200]
assert "setInterval(()=>autoTick(false),7500)" in _auto and "Date.now()-autoAt<5000" in _auto and adapter.count('setInterval(')==1 and 5000<=7500<=10000  # 間隔7.5秒・最短でも5秒あける（5〜10秒の範囲）・タイマーは1本だけ
assert "document.addEventListener('visibilitychange',()=>{if(!document.hidden)autoTick(true);})" in _auto and "pending||document.hidden||" in _auto  # 非表示の間は取得しない・表示へ戻ったら即時に1回取得する
assert all(w in _auto for w in ('window.SemAccountView.active()','window.SemAdminUsers.holding()','window.SemEventView.editing()','if(dialog.open)')) and _auto.count('refresh(true,true)')==1 and 'localStorage' not in _auto and 'sessionStorage' not in _auto  # 編集・入力中・ダイアログ表示中は止める・取得は共通の refresh だけ
assert "async function refresh(soft=false,auto=false){soft=soft===true;auto=soft&&auto===true;" in adapter and "loadDetail(id,controller.signal,token,soft,auto)" in adapter and "loadAppearance(appearanceEvent,controller.signal,token,auto)" in adapter  # 自動取得だけが失敗を黙って扱う（明示の再読込・保存後の取り直しは従来どおり）
assert "if(soft&&auto){autoMiss=true;return;}" in adapter and "if(auto&&person){autoMiss=true;return;}" in adapter and adapter.count('autoMiss=true')==3 and "if(auto)autoSettle();" in adapter  # 通信断・429・5xxは画面・入力・ログイン状態を壊さず次回へ回す
assert "if(autoMisses<3){old?.remove();return;}" in adapter and "p.id='refresh-stale'" in adapter and "setAttribute('role','status')" in adapter[adapter.index('function autoSettle'):adapter.index('function autoTick')]  # 連続3回の失敗で壊さない案内だけを足し、成功で消す
assert "if(response.status===401){remember();person=null;authEpoch++;brand();login();status('セッションが終了しました。もう一度ログインしてください。');return;}" in adapter[adapter.index('async function loadDetail'):adapter.index('async function openCreate')] and "if(!person||pending||document.hidden" in _auto  # 認証消失（401）は従来どおりログイン画面・以後は取得しない
assert "const EN_IDLE=30000;" in view and "return en.composing||Date.now()-en.touched<EN_IDLE;" in view and "'compositionstart','compositionend'" in view and "editing:()=>overviewScope!==null||enHold()" in view  # フォーカス中でも30秒操作がなく変換中でなければ止めない（長期停止の解消）・編集modeは従来どおり止める
assert "function enRefocus(app,snap)" in view and "enRefocus(app,snap);enAnnounce(options,snap);" in view and "setSelectionRange(snap.start,snap.end,snap.dir)" in view and 'f.scrollTop=snap.top' in view  # 再描画の後にフォーカス・カーソル・欄内のスクロールを戻す（値は en が保持）
_sync=view[view.index(' function enSync('):view.index(' // 外れた選択があれば')]
assert "他の人が先に登録したため、選択から外しました" in _sync and "フェーズが切り替わったため、選択をすべて解除しました" in _sync and "参加人数の上限に達したため、選択をすべて解除しました" in _sync and "参加登録の受付が終了したため、選択をすべて解除しました" in _sync and "すでにあなたが登録済みのため" in _sync and "wasFull===false&&v.selfState==='none'" in _sync  # 外れる理由ごとに文を溜める・人数上限は新しく達したときだけ
assert "if(!s.busy&&!s.lost.includes(line))s.lost.push(line)" in view and "if(!s||!s.lost.length||s.busy||!d||d.open||typeof options.notice!=='function')return;" in view and "s.lost=[];options.notice('選択を解除しました',text)" in view  # 通知は共通の notice で1回だけ（溜めた文は出したら捨てる・別のダイアログが開いている間は待つ・送信中は結果表示に任せる）
assert "s.selected.delete(id)" in _sync and _sync.count('s.selected.clear()')==3 and "for(const id of [...s.selected]){const x=slotOf(id);if(x&&x.displayName===null&&x.locked!==true)continue;" in _sync  # 外すのは空きでなくなった枠だけ（有効な選択は残す）
assert 'SEM_FOCUSED_EVENT_REFRESH' in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_EVENT_REFRESH: '1'" in workflow and 'visibilitychange' in (root/'scripts/event-refresh-browser.cjs').read_text() and (root/'docs/ui/EVENT-REFRESH-CONNECTION.ja.md').exists()  # 検査が追随している（専用ファイル・専用step・docs）
# 管理者による解除API（WP16 PR③）。POST 1本・実認証モード（MapSemEventOverview経由）だけ・権限をDBで毎回確認・非担当／不明は同じ404（入力検査より先）・BEGIN IMMEDIATE＋
# AssignedUserId == 画面の登録者 の条件付き更新と行数確認・観覧の条件付き削除・Auditsへ理由／名前を書かない・ログと通知を持たない・SongParts／EventSpectatorsを書く経路は登録・（観覧・）解除サービスだけ。
rl_service=(web/'Runtime/EventReleaseService.cs').read_text()
rl_endpoints=(web/'Runtime/EventReleaseEndpoints.cs').read_text()
rl_code=''.join(l for l in rl_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
rl_endpoint_code=''.join(l for l in rl_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'app.MapSemEventRelease()' in overview_reader and 'MapSemEventRelease' not in program and 'EventRelease' not in program and 'services.AddScoped<EventReleaseService>()' in create_endpoints  # 実認証モードの既存の登録に載り、demoと製品Program.csには現れない
assert rl_endpoint_code.count('MapPost')==1 and rl_endpoint_code.count('Map')==rl_endpoint_code.count('MapPost')+rl_endpoint_code.count('MapSemEventRelease') and '/api/ui/events/{id}/releases"' in rl_endpoint_code
for verb in ('MapGet','MapPut','MapDelete','MapPatch'):
    assert verb not in rl_endpoint_code, verb
assert 'RequireRateLimiting(EventCreationEndpoints.Policy)' in rl_endpoint_code and 'BodyLimit = 32 * 1024' in rl_endpoint_code and '"event-release:"' in rl_endpoint_code and 'ReleaseUserPermitLimit' in rl_endpoint_code and 'ReleaseUserPermitLimit { get; set; } = 30' in create_endpoints
assert 'JsonPostBoundary.ReadAsync' in rl_endpoint_code and 'ProfileEditEndpoints.Session' in rl_endpoint_code and '"no-store"' in rl_endpoint_code and 'StatusCodes.Status404NotFound' in rl_endpoint_code and 'StatusCodes.Status422UnprocessableEntity' in rl_endpoint_code and 'StatusCodes.Status429TooManyRequests' in rl_endpoint_code and 'StatusCodes.Status409Conflict' in rl_endpoint_code
assert rl_endpoint_code.index('AuthorizeAsync')<rl_endpoint_code.index('EventReleaseRules.Parse')<rl_endpoint_code.index('ReleaseAsync')  # 権限確認→入力検査→解除
assert 'u.IsAdmin' in rl_code and 'x.Admins' in rl_code and 'u.Enabled' in rl_code and 'u.EmailConfirmed' in rl_code and 'u.SecurityStamp == s.Stamp' in rl_code and 'RevokedAuthSessions' in rl_code and 'EventDetailReader.StoredEventValid' in rl_code and 'EventListReader.Effective' in rl_code  # 権限・保存データは毎回DB
assert 'BeginTransaction(deferred: false)' in rl_code and 'RollbackAsync' in rl_code and 'x.AssignedUserId == expected' in rl_code and 'ExecuteUpdateAsync' in rl_code and 'count != 1' in rl_code and 'x.RowVersion + 1' in rl_code and 'x.EventId == eventId' in rl_code  # BEGIN IMMEDIATE・条件付き更新・行数確認・行版+1
assert 'EventSpectators.Where(x => x.EventId == eventId && x.UserId == userId).ExecuteDeleteAsync' in rl_code and 'EventParticipantStates' in rl_code and 'KeyPrefix = "rel:"' in rl_code and 'new RegistrationOperation' in rl_code and 'RequestHash' in rl_code and '"Release"' in rl_code and '"RemoveSpectator"' in rl_code
assert rl_code.index('x.AssignedUserId == expected')<rl_code.index('ExecuteDeleteAsync')<rl_code.index('db.RegistrationOperations.Add')<rl_code.index('db.Audits.Add')<rl_code.index('SaveChangesAsync(ct) != expectedWrites')  # 枠→観覧→操作記録→監査→保存（全て同じトランザクション）
assert 'new Audit {' in rl_code and all(w not in ' '.join(m.split('}',1)[0] for m in rl_code.split('new Audit {')[1:]) for w in ('Reason','DisplayName','Email','Name','Title','Text','Category','Body'))  # Auditsへ理由・名前・メールを書かない
for forbidden in ('BusinessNotification','ILogger','LogInformation','LogWarning','LogError','Console.','FromSql','SqlQuery','ExecuteSql','Songs.Add','EventPartDefinitions.Add','SessionEvents.Add','EventQuestionAnswers','EventComments','Users.Add','PhaseId == null'):
    assert forbidden not in rl_code and forbidden not in rl_endpoint_code, forbidden  # 通知・ログ・生SQL・他の行の書込みを持たない
assert not _re3.search(r'\.Email\b|\.UserName\b|\bEmail\s*=|DisplayName', rl_code) and 'DisplayName' not in rl_endpoint_code and 'reason' not in ''.join(m.split('}',1)[0] for m in rl_endpoint_code.split('WriteAsJsonAsync(new')[1:])  # 名前・メール・理由を選択・返却しない
assert 'EventReleaseService.ReleasedAction' in (web/'Runtime/EventAuditReader.cs').read_text() and 'EventReleaseService.RemovedAction' in (web/'Runtime/EventAuditReader.cs').read_text()  # 監査ログの表示名
assert 'ManagedSpectator[]? ManagedSpectators=null' in detail_reader and 'manage?await ManagedSpectatorsAsync(db,id,ct):null' in detail_reader and 'Select(x=>new{x.UserId,x.RegisteredAt})' in detail_reader  # 観覧申込みの一覧は管理者だけ・氏名／メールを選ばない
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='EventReleaseService.cs': continue
    assert '"rel:"' not in source_file.read_text(), source_file  # 解除の操作記録を書く経路は解除サービスだけ
assert (root/'tests/Sem.EventEntry.Checks/ReleaseChecks.cs').exists() and (root/'tests/Sem.EventEntry.Checks/ReleaseConcurrencyChecks.cs').exists() and (root/'docs/ui/EVENT-RELEASE-CONNECTION.ja.md').exists()
# WP16 PR④：管理者による解除のUI接続。送信先は解除API1本（共通のPOST部品経由）・編集モードの下書き（メモリだけ）・理由モーダル・保存の連鎖は設問→登録の解除→担当管理者。
# 要求は {operationId, batches:[{reason, slots:{枠ID:画面が見ていた登録者}, spectators}]}。成功は検証済みの200だけ・結果不明は同じoperationId／内容で再送・assignmentChangedは再取得して該当の下書きを外す。
rl_ui_all=view[view.index('// ---- 管理者による登録の解除（WP16 PR④）'):view.index(' // ---- イベント限定管理者設定（WP14 PR②）')]
rl_ui=''.join(l for l in rl_ui_all.splitlines(True) if not l.strip().startswith('//'))
assert rl_ui.count("'releases'")==1 and view.count("'releases'")==1 and rl_ui.count('overviewSend(')==1 and rl_ui.count('fetch(')==0  # APIへの経路は1本（共通のPOST部品＝CSRF・同一オリジン）
assert not _re3.search(r'localStorage|sessionStorage|document\.cookie|indexedDB|Math\.random|\bmock|demo|\.db\b|setTimeout|setInterval|console\.|[Ee]mail',rl_ui)  # 端末保存・模擬動作・ダミー値・時限の成功表示・メールを使わない
assert rl_ui.count('b.reason')==rl_ui.count('esc(b.reason)')+rl_ui.count('reason:b.reason') and 'esc(b.reason)' in rl_ui  # 理由は常に文字として表示し、通信本文以外へ出さない（ログ・通知・HTML生挿入なし）
assert "slots:Object.fromEntries(b.slots)" in rl_ui and "JSON.stringify({operationId:op,...payload})" in rl_ui and 'rlSave.sig!==sig' in rl_ui and 'rlSave.op=createUuid()' in rl_ui  # 対象表 {枠ID:登録者ID}・同じ内容は同じoperationId・内容を変えたら新しいoperationId
assert "status===200&&rlOk(body,op,slots,spectators)" in rl_ui and "return{unknown:true" in rl_ui and "body?.code==='assignmentChanged'" in rl_ui and 'body.slotIds' in rl_ui and 'overviewSaved?.()' in rl_ui  # 成功は検証済みの応答だけ・結果不明・assignmentChangedは再取得して下書きから外す
assert 'if([...reason].length>500)' in rl_ui and 'if(!reason)return{error:rlFixed.empty}' in rl_ui and 'const v=rlReason(' in rl_ui and '理由を入力してください。' in rl_ui and '登録済みユーザーへの変更理由を入力してください。' in rl_ui and '理由（必須）' in rl_ui  # 理由モーダル（mockの文言）・空は拒否・500文字以内
assert 's.batches.length>=20' in rl_ui and 'rlTargets(s)+slots.length+spectators.length>100' in rl_ui  # サーバーの上限（20件・100件）を先に示す
assert "'設問','登録の解除','ヘッダー画像','担当管理者'].filter(n=>all[n])" in view and view.index("'設問':q&&{run:c=>qsStep(q,c)")<view.index("'登録の解除':r&&{run:c=>rlStep(r,c)")<view.index("'ヘッダー画像':h&&{run:()=>hdStep(h)")<view.index("'担当管理者':a&&{run:c=>adStep(a,c)")  # 保存の連鎖：設問→登録の解除→担当管理者
assert 'rlDirty()' in view and 'rlSave.unknown' in view and 'rlReset();' in view and 'releaseApply:rlApply' in view and 'closeRelease' in view and 'releaseApply' in adapter and 'closeRelease' in adapter and 'dataset.releaseEditor' in adapter  # 下書き・結果不明・モーダルの配線。編集modeを出れば破棄
assert "editingOverview&&rl&&typeof s.userId==='string'?rlCell" in view and "section.className='panel spectator-management'" in rl_ui and 'managedSpectators' in view and 'data-remove-spectator' in rl_ui and '.cell.occupied[data-slot]' in rl_ui  # 編集mode＋管理権限のときだけ解除UI（閲覧・権限なしではプロフィール表示用のまま）
assert '演奏枠の解除と観覧申込みの削除（理由つき）' in view and '登録者がいる曲の理由付き削除' in view and '管理者による代理登録' in view[view.index('id="detail-scope"'):view.index('id="detail-scope"')+700]  # 未接続の一覧は実態に合わせる（解除は接続済み・代理登録／登録者がいる曲の削除／通知は未接続）
assert '管理者の受付・通知・当日進行はまだ接続していません' not in view and '管理者の受付（チェックイン）・参加者への通知・当日進行は、それぞれのタブから接続済みです' in view  # 接続済みの機能を未接続と案内しない（古い案内文の撤去）
assert 'SEM_FOCUSED_EVENT_RELEASE' in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_EVENT_RELEASE: '1'" in workflow and (root/'scripts/event-release-browser.cjs').exists()
# 登録者がいる曲の理由付き削除のUI（タイムテーブルの編集）：理由モーダル（mockの文言）・理由の検査は解除と共通（rlReason）・登録者は最新の詳細（rl.v）から・保存は既存のタイムテーブル保存へ releases として載せる（新しいAPIなし）。
ttr_ui=''.join(l for l in view[view.index(' function ttRegistered(r)'):view.index(' function ttSettingsApply(')].splitlines(True) if not l.strip().startswith('//'))
assert 'rlReason(' in ttr_ui and 'rl?.v?.slots' in ttr_ui and "typeof y.userId==='string'" in ttr_ui and 'releases.set(r.id' in ttr_ui and 'fetch(' not in ttr_ui and 'overviewSend(' not in ttr_ui and not _re3.search(r'localStorage|sessionStorage|document\.cookie|indexedDB|Math\.random|console\.',ttr_ui)
assert "releases:Object.fromEntries([...w.releases]" in view and "slots:Object.fromEntries(x.slots)" in view and "body?.code==='assignmentChanged'" in view and "登録者のある曲を削除" in view and "m.reason)return ttReasonApply" in view and 'data-song-release-undo' in view and 'esc(x.reason)' in view  # 保存要求・assignmentChanged（理由を破棄して再取得）・mockの題・取消・理由は文字として表示
# 受付QRの発行・再発行・本人状態API（WP19 PR①）。GET／POST 各1本・実認証モード（MapSemEventDetail／AddSemEventReads経由）だけ・権限（通常セッション・参加者）をDBで毎回確認・非参加者／不明は同じ404（入力検査より先）・
# BEGIN IMMEDIATE＋RowVersion == expected の条件付き更新と行数確認・トークン平文を保存／記録しない（SHA-256＋目的別Data Protection）・プロフィールQRと接頭辞・表を共用しない。migrationなし。
ck_service=(web/'Runtime/CheckinQrService.cs').read_text()
ck_endpoints=(web/'Runtime/CheckinQrEndpoints.cs').read_text()
ck_code=''.join(l for l in ck_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
ck_endpoint_code=''.join(l for l in ck_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'app.MapSemCheckinQr()' in detail_endpoints and 'services.AddSemCheckinQr()' in detail_endpoints and 'Checkin' not in program and 'Reception' not in program  # 実認証モードの既存の登録に載り、demoと製品Program.csには現れない
assert ck_endpoint_code.count('MapGet(')==1 and ck_endpoint_code.count('MapPost(')==1 and ck_endpoint_code.count('RequireRateLimiting(')==2 and 'Route = "/api/ui/events/{id}/checkin-qr"' in ck_endpoint_code and 'MapPut' not in ck_endpoint_code and 'MapDelete' not in ck_endpoint_code and 'MapPatch' not in ck_endpoint_code  # GET／POST各1本だけ
assert 'JsonPostBoundary.ReadAsync' in ck_endpoint_code and 'ProfileEditEndpoints.Session' in ck_endpoint_code and ck_endpoint_code.count('"no-store"')==2 and 'BodyLimit = 1024' in ck_endpoint_code and 'IssueUserPermitLimit { get; set; } = 5' in ck_endpoint_code and '"checkin-qr-issue:"' in ck_endpoint_code and 'ReadIpPermitLimit { get; set; } = 60' in ck_endpoint_code and 'StatusCodes.Status404NotFound' in ck_endpoint_code and 'StatusCodes.Status409Conflict' in ck_endpoint_code and 'StatusCodes.Status429TooManyRequests' in ck_endpoint_code
assert ck_endpoint_code.index('AuthorizeAsync')<ck_endpoint_code.index('"expectedVersion"')<ck_endpoint_code.index('IssueAsync')  # 権限確認→入力検査→発行
assert 'Request.Host' not in ck_endpoint_code and 'Request.Host' not in ck_code and 'settings.PublicOrigin' in ck_endpoint_code and '"/#/checkin?token="' in ck_endpoint_code and 'FromQuery' not in ck_endpoint_code and 'Request.Query[' not in ck_endpoint_code and 'Cookie' not in ck_endpoint_code  # 公開オリジンは設定済みの値だけ・トークンはフラグメント
assert 'u.Enabled' in ck_code and 'u.EmailConfirmed' in ck_code and 'u.SecurityStamp == s.Stamp' in ck_code and 'RevokedAuthSessions' in ck_code and 'EventListReader.Effective' in ck_code and 'p.AssignedUserId == me' in ck_code and 'EventSpectators' in ck_code and 'x.DeletedAt == null' in ck_code and 'd.DeletedAt == null' in ck_code and 'ClaimTypes' not in ck_code and 'IsInRole' not in ck_code  # 本人・参加者はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in ck_code and 'RollbackAsync' in ck_code and 'q.RowVersion == expected' in ck_code and 'ExecuteUpdateAsync' in ck_code and 'rows != 1' in ck_code and 'q.EventId == eventId && q.UserId == s.UserId' in ck_code  # BEGIN IMMEDIATE・条件付き更新・行数確認
assert ck_code.index('issued > expiry')<ck_code.index('current != expected')<ck_code.index('db.Audits.Add(')<ck_code.index('SaveChangesAsync(ct) != expectedWrites')  # 期限→版照合→監査→保存（同じトランザクション）
assert 'Prefix = "event-checkin-qr:"' in ck_code and 'RandomNumberGenerator.GetBytes(32)' in ck_code and 'WebEncoders.Base64UrlEncode' in ck_code and 'ProtectorPurpose = "SEM.EventCheckinQr.Token.v1"' in ck_code and 'CreateProtector(ProtectorPurpose)' in ck_code and 'HashOf(token)' in ck_code and 'profile-qr:' not in ck_code and 'ProfileQrCredential' not in ck_code and 'event-checkin-qr:' not in qr_service  # 接頭辞・表をプロフィールQRと共用しない（受付QRは別の接頭辞・目的別保護）
audit_args=ck_code.split('new Audit {')[1].split('}')[0]
assert 'x.State != EntityState.Unchanged' in ck_code and ck_code.count('new Audit {')==1 and 'Action = IssuedAction, EntityId = eventId' in audit_args and all(w not in audit_args for w in ('Token','hash','Hash','expiry','Expir','Name','Email'))  # Auditsへトークン・ハッシュ・期限・名前を渡さない
read_body=ck_code[ck_code.index('public async Task<CheckinQrReadResult> ReadAsync'):ck_code.index('public async Task<CheckinQrIssueResult> IssueAsync')]
assert 'BeginTransaction(deferred: true)' in read_body and all(w not in read_body for w in ('SaveChanges','ExecuteUpdate','ExecuteDelete','Audits','.Add('))  # 状態取得は読取専用（期限を延長しない）
for source in (ck_service, ck_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへトークンを出さない
    assert 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source and 'BusinessNotification' not in source  # 生SQL・通知を持たない
assert ck_endpoint_code.count('ProfileQrSvg.Create(')==2 and 'ProfileQrSvg.Create(url, "受付QR")' in ck_endpoint_code and 'Codecrete' not in ck_service+ck_endpoints and 'QrCode' not in ck_service+ck_endpoints  # QRはProfileQrSvg経由（QRライブラリを直接使わない）
assert 'CheckinQrService.IssuedAction' in (web/'Runtime/EventAuditReader.cs').read_text() and 'IssuedAction = "CheckinQrIssued"' in ck_code  # 監査ログの表示名
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='CheckinQrService.cs': continue
    assert 'event-checkin-qr:' not in source_file.read_text() and ('EventParticipantQrs' not in source_file.read_text() or source_file.name in ('CheckinReadService.cs','ReceptionCompleteService.cs','EventTimetableImportService.cs','AccountDeletionService.cs')), source_file  # 受付QRの接頭辞は受付QRサービスだけ。EventParticipantQrsは受付QRサービスと、読むだけの読取の記録・受付完了サービス・取込資格の判定（存在確認だけ）と、アカウント削除での消去（表名の列挙だけ）だけ
# QR読取の記録API（WP19 PR②）。POST 1本・実認証モード（MapSemCheckinQr経由）だけ・管理権限（全体管理者／担当管理者）をDBで毎回確認・非担当／不明は同じ404（入力検査より先）・
# 読取だけを記録（受付状態は書かない）・EventQrReadsを書く経路は1サービスだけ・BEGIN IMMEDIATE・無効QRはすべて同じ404 code:"qr"で記録しない・Audits／ログにトークンを渡さない。migrationなし。
rd_service=(web/'Runtime/CheckinReadService.cs').read_text()
rd_endpoints=(web/'Runtime/CheckinReadEndpoints.cs').read_text()
rd_code=''.join(l for l in rd_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
rd_endpoint_code=''.join(l for l in rd_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'app.MapSemCheckinRead()' in ck_endpoint_code and 'services.AddSemCheckinRead()' in ck_endpoint_code and 'Checkin' not in program and 'Reception' not in program  # 実認証モードの既存の登録（MapSemCheckinQr／AddSemCheckinQr）に載り、demoと製品Program.csには現れない
assert rd_endpoint_code.count('MapPost(')==1 and rd_endpoint_code.count('MapGet(')==0 and rd_endpoint_code.count('RequireRateLimiting(')==1 and 'Route = "/api/ui/events/{id}/checkin/reads"' in rd_endpoint_code and 'MapPut' not in rd_endpoint_code and 'MapDelete' not in rd_endpoint_code  # POST1本だけ
assert 'JsonPostBoundary.ReadAsync' in rd_endpoint_code and 'ProfileEditEndpoints.Session' in rd_endpoint_code and rd_endpoint_code.count('"no-store"')==1 and 'BodyLimit = 1024' in rd_endpoint_code and 'ReadUserPermitLimit { get; set; } = 60' in ck_endpoint_code and 'InvalidReadPermitLimit { get; set; } = 20' in ck_endpoint_code and 'InvalidReadWindow { get; set; } = TimeSpan.FromMinutes(10)' in ck_endpoint_code and 'RecordIpPermitLimit { get; set; } = 240' in ck_endpoint_code and 'code = "qr"' in rd_endpoint_code and 'StatusCodes.Status429TooManyRequests' in rd_endpoint_code  # 本文1KiB・流量（ユーザー別60回/分・無効読取20回/10分・IP別240回/分）・無効QRは code:"qr"
assert rd_endpoint_code.index('AuthorizeAsync')<rd_endpoint_code.index('"operationId"')<rd_endpoint_code.index('RecordAsync')  # 権限確認→入力検査→記録
assert 'u.Enabled' in rd_code and 'u.EmailConfirmed' in rd_code and 'u.SecurityStamp == s.Stamp' in rd_code and 'RevokedAuthSessions' in rd_code and 'u.IsAdmin' in rd_code and 'x.Admins' in rd_code and 'x.UserId == s.UserId' in rd_code and 'ClaimTypes' not in rd_code and 'IsInRole' not in rd_code  # 管理権限はDBで毎回確認（全体管理者または担当管理者。claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in rd_code and 'RollbackAsync' in rd_code and 'SaveChangesAsync(ct) != expectedWrites' in rd_code  # BEGIN IMMEDIATE・行数確認
assert rd_code.index('previous is not null')<rd_code.index('db.EventParticipantQrs')<rd_code.index('db.EventQrReads.Add(')<rd_code.index('db.Audits.Add(')<rd_code.index('SaveChangesAsync(ct) != expectedWrites')  # 冪等→QR検索→読取の追加→監査→保存（同じトランザクション）
assert 'Kind = "Read"' in rd_code and 'KeyPrefix = "qrr:"' in rd_code and rd_code.count('db.EventQrReads.Add(')==1 and rd_code.count('db.EventQrOperations.Add(')==1 and 'q.EventId == eventId && (isCode ? q.ShortCodeHash == tokenHash : q.TokenHash == tokenHash)' in rd_code and 'CheckinQrService.ExpiryOf(' in rd_code and 'now > expiry' in rd_code  # 読取と操作記録は各1経路・このイベントの行だけ・期限
for forbidden in ('EventReceptions.Add','EventReceptionStates','EventReceptionStates.Add','ReceptionOperations','ExecuteUpdate','ExecuteDelete','.Remove(','EventParticipantQrs.Add'):
    assert forbidden not in rd_code.replace('db.EventReceptionStates.AsNoTracking()','').replace('db.EventReceptions.AsNoTracking()',''), forbidden  # 読取は受付状態・QRの行を書かない（読むだけ）
assert 'db.EventReceptions.AsNoTracking()' in rd_code and 'db.EventReceptionStates.AsNoTracking()' in rd_code  # 受付状態は表示のための読取だけ
rd_audit_args=rd_code.split('new Audit {')[1].split('}')[0]
assert rd_code.count('new Audit {')==1 and 'Action = ReadAction, EntityId = eventId' in rd_audit_args and all(w not in rd_audit_args for w in ('token','Token','hash','Hash','holder','qr.','Name','Email'))  # Auditsへトークン・ハッシュ・参加者・名前を渡さない
assert 'CheckinQrService.HashOf(credential)' in rd_code and 'CheckinQrService.HashOfCode(eventId, credential)' in rd_code and all(w not in rd_code.split('db.EventQrReads.Add(')[1].split(');')[0] for w in ('token','tokenHash','TokenHash')) and 'ResultJson = JsonSerializer.Serialize(new { readId = newReadId })' in rd_code  # 読取・操作記録へトークン・ハッシュを書かない（操作記録のハッシュは "read|"+ハッシュのさらにハッシュ）
assert 'Email' not in rd_code.split('async Task<CheckinReadOutcome> OutcomeAsync')[1] and 'Email' not in rd_endpoint_code and 'TokenHash' not in rd_code.split('async Task<CheckinReadOutcome> OutcomeAsync')[1] and 'ProtectedToken' not in rd_code and 'ProtectedToken' not in rd_endpoint_code  # 応答用の参加者・受付状態の取得はメール・トークン・保護済みトークンを選択しない
for source in (rd_service, rd_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへトークンを出さない
    assert 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source and 'BusinessNotification' not in source  # 生SQL・通知を持たない
    assert 'Codecrete' not in source and 'QrCode' not in source and 'ProfileQrSvg' not in source  # 読取の記録はQR画像を扱わない
assert 'CheckinReadService.ReadAction' in (web/'Runtime/EventAuditReader.cs').read_text() and 'ReadAction = "CheckinQrRead"' in rd_code  # 監査ログの表示名
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='CheckinReadService.cs': continue
    if source_file.name=='ReceptionCompleteService.cs':  # 受付完了（PR③）はEventQrReadsを読むだけ（読取を書く経路は読取の記録サービスだけ）
        assert 'db.EventQrReads.AsNoTracking()' in source_file.read_text() and source_file.read_text().count('EventQrReads')==1, source_file
        continue
    if source_file.name=='ReceptionListReader.cs':  # 受付一覧（PR⑤）はEventQrReadsを読むだけ。書く経路にしない
        assert 'AsNoTracking' in source_file.read_text() and '.Add(' not in source_file.read_text() and 'SaveChanges' not in source_file.read_text() and 'ExecuteUpdate' not in source_file.read_text() and 'ExecuteDelete' not in source_file.read_text(), source_file
        continue
    if source_file.name=='EventTimetableImportService.cs':  # 取込のプレビュー（WP21 PR①）の資格判定はEventQrReadsの存在を読むだけ
        assert 'db.EventQrReads.AsNoTracking().AnyAsync' in source_file.read_text() and source_file.read_text().count('EventQrReads')==1, source_file
        continue
    if source_file.name=='CheckinItemService.cs':  # チェックイン項目の本人の確認（接続書⑪）は、管理者の読取があったかをEventQrReadsの存在だけで読む（書かない）
        assert 'db.EventQrReads.AsNoTracking().AnyAsync' in source_file.read_text() and source_file.read_text().count('EventQrReads')==1, source_file
        continue
    if source_file.name=='AccountRecoveryService.cs':  # アカウント復旧は、削除済みの利用者IDを新しいIDへ付け替える生SQLの表名（文字列）としてだけ触れる。型付きの書込み（db.EventQrReads）はしない
        assert 'db.EventQrReads' not in source_file.read_text() and source_file.read_text().count('"EventQrReads"')==2, source_file
        continue
    assert 'EventQrReads' not in source_file.read_text(), source_file  # EventQrReadsを書く経路は読取の記録サービスだけ（受付完了PR③で読取の参照を足すときは、このブロックを更新する）
assert all((root/('tests/Sem.Reception.Checks/'+n)).exists() for n in ('ReadChecks.cs','ReadConcurrencyChecks.cs','ReadLimitChecks.cs'))  # 検査が追随している
assert (root/'tests/Sem.Reception.Checks/QrChecks.cs').exists() and (root/'tests/Sem.Reception.Checks/QrConcurrencyChecks.cs').exists() and (root/'tests/Sem.Reception.Checks/QrLimitChecks.cs').exists() and (root/'docs/ui/RECEPTION-CONNECTION.ja.md').exists() and ci_runs('Sem.Reception.Checks') and 'RECEPTION-CONNECTION' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書・CIが追随している
# 受付一覧・履歴の読取API（WP19 PR⑤）。GET1本・管理者（全体／担当）だけ・実認証モードだけ・読取専用・TokenHash／ProtectedTokenをSELECTしない・メールを返さない。
rl_reader=(web/'Runtime/ReceptionListReader.cs').read_text()
rl_endpoints=(web/'Runtime/ReceptionListEndpoints.cs').read_text()
rl_code=''.join(l for l in rl_reader.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
rl_endpoint_code=''.join(l for l in rl_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'app.MapSemReceptionList()' in detail_endpoints and 'services.AddSemReceptionList()' in detail_endpoints and 'Reception' not in program  # 実認証モードの既存の登録に載り、demoと製品Program.csには現れない
assert rl_endpoint_code.count('MapGet(')==2 and 'MapPost' not in rl_endpoint_code and 'MapPut' not in rl_endpoint_code and 'MapDelete' not in rl_endpoint_code and 'MapPatch' not in rl_endpoint_code and rl_endpoint_code.count('RequireRateLimiting(')==2 and 'Route = "/api/ui/events/{id}/receptions"' in rl_endpoint_code and 'LogRoute = "/api/ui/events/{id}/reception-log"' in rl_endpoint_code  # GET2本だけ（一覧・履歴の続き）
assert 'ProfileEditEndpoints.Session' in rl_endpoint_code and '"no-store"' in rl_endpoint_code and 'StatusCodes.Status404NotFound' in rl_endpoint_code and 'StatusCodes.Status429TooManyRequests' in rl_endpoint_code and '"reception-list:"' in rl_endpoint_code and 'JsonPostBoundary' in rl_endpoint_code and 'Request.Host' not in rl_endpoint_code  # 通常セッション・no-store・同一404・IP＋ユーザー別の流量制限
assert 'u.Enabled' in rl_code and 'u.EmailConfirmed' in rl_code and 'u.SecurityStamp == s.Stamp' in rl_code and 'RevokedAuthSessions' in rl_code and 'user.IsAdmin' in rl_code and 'e.Admins.Any(x => x.UserId == s.UserId)' in rl_code and 'ClaimTypes' not in rl_code and 'IsInRole' not in rl_code  # 全体管理者／担当管理者をDBで毎回確認（claimを信用しない）
rl_scan=rl_code.replace('r.TokenHash == s.SessionHash','').replace('u.EmailConfirmed','')  # 失効セッションの照合（RevokedAuthSessions）の列だけは受付QRのハッシュではない
for forbidden in ('TokenHash','ProtectedToken','EventParticipantQrs','EventParticipantQr','event-checkin-qr:','.Email','NormalizedEmail','UserName'):
    assert forbidden not in rl_scan and forbidden not in rl_endpoint_code, forbidden  # 一覧のSELECT・応答にトークン・ハッシュ・メールを使わない
for forbidden in ('SaveChanges','ExecuteUpdate','ExecuteDelete','.Add(','.Remove(','db.Audits','BeginTransaction(deferred: false)','FromSql','ExecuteSql','BusinessNotification'):
    assert forbidden not in rl_code, forbidden  # GETは書き込まない（読取専用スナップショットだけ）
# 並び：At降順→rowid降順（後に書いた行が先。Idはランダムで同時刻の並びが決まらない）。生SQLは読取の3本だけ（受付・読取・本人の最新読取）で、補間文字列のパラメーター化のみ・LIKEなし・トークン／ハッシュ／メールを選ばない（上のforbiddenが本体を検査）。
assert rl_code.count('SqlQuery<')==5 and rl_code.count('$"""')==5 and 'SqlQuery<ReceptionRaw>($"""' in rl_code and 'SqlQuery<ReadRaw>($"""' in rl_code and 'SqlQuery<LastReadRaw>($"""' in rl_code and rl_code.count('ORDER BY q."At" DESC, q.rowid DESC')==3 and 'LIMIT {limit + 1}' in rl_code and 'LIMIT {take}' in rl_code and 'WHERE r."EventId" = {eventId}' in rl_code and rl_code.count('q."EventId" = {eventId}')==3 and ' LIKE ' not in rl_code and 'EF.Functions.Like' not in rl_code and 'string.Format' not in rl_code and 'ThenByDescending(x => x.Id' not in rl_code and rl_code.count('ThenByDescending(x => x.RowId)')==3
assert 'BeginTransaction(deferred: true)' in rl_code and 'public const int Limit = 200' in rl_code and rl_code.count('Take(Limit)')==4  # 読取専用トランザクション・上限200
for source in (rl_reader, rl_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへメモ・氏名を出さない
assert (root/'tests/Sem.Reception.Checks/ListChecks.cs').exists() and 'ListChecks.RunAsync' in (root/'tests/Sem.Reception.Checks/Program.cs').read_text()  # 検査が追随している
# 受付完了API（WP19 PR③。QR・手動共通）。POST1本・管理者（全体／担当）だけ・実認証モード（MapSemCheckinQr経由）だけ・BEGIN IMMEDIATE・冪等・条件付き更新と行数確認・
# EventReceptions／EventReceptionStates／ReceptionOperationsを書く経路は受付完了サービス1つだけ・Deleteなし・Audits／ログにNote／Tokenを渡さない。migrationなし。
rc_service=(web/'Runtime/ReceptionCompleteService.cs').read_text()
rc_endpoints=(web/'Runtime/ReceptionCompleteEndpoints.cs').read_text()
rc_code=''.join(l for l in rc_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
rc_endpoint_code=''.join(l for l in rc_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'app.MapSemReceptionComplete()' in ck_endpoint_code and 'services.AddSemReceptionComplete()' in ck_endpoint_code and 'Checkin' not in program and 'Reception' not in program  # 実認証モードの既存の登録（MapSemCheckinQr／AddSemCheckinQr）に載り、demoと製品Program.csには現れない
assert rc_endpoint_code.count('MapPost(')==1 and rc_endpoint_code.count('MapGet(')==0 and rc_endpoint_code.count('RequireRateLimiting(')==1 and 'Route = "/api/ui/events/{id}/receptions"' in rc_endpoint_code and 'MapPut' not in rc_endpoint_code and 'MapDelete' not in rc_endpoint_code and 'MapPatch' not in rc_endpoint_code  # POST1本だけ（受付行の削除経路を作らない）
assert 'JsonPostBoundary.ReadAsync' in rc_endpoint_code and 'ProfileEditEndpoints.Session' in rc_endpoint_code and rc_endpoint_code.count('"no-store"')==1 and 'BodyLimit = 4096' in rc_endpoint_code and 'NoteMax = 500' in rc_endpoint_code and 'CompleteUserPermitLimit { get; set; } = 30' in ck_endpoint_code and 'CompleteIpPermitLimit { get; set; } = 240' in ck_endpoint_code and 'StatusCodes.Status429TooManyRequests' in rc_endpoint_code and 'Request.Host' not in rc_endpoint_code  # 本文4KiB・メモ500・流量（ユーザー別30回/分・IP別）
assert rc_endpoint_code.index('AuthorizeAsync')<rc_endpoint_code.index('"operationId"')<rc_endpoint_code.index('CompleteAsync') and 'JsonValueKind.True' in rc_endpoint_code and 'Rune.IsControl' in rc_endpoint_code and 'EnumerateRunes' in rc_endpoint_code  # 権限確認→入力検査→受付完了。identityConfirmed==true・メモはコードポイント数と制御文字を検査
assert 'u.Enabled' in rc_code and 'u.EmailConfirmed' in rc_code and 'u.SecurityStamp == s.Stamp' in rc_code and 'RevokedAuthSessions' in rc_code and 'u.IsAdmin' in rc_code and 'x.Admins' in rc_code and 'x.UserId == s.UserId' in rc_code and 'ClaimTypes' not in rc_code and 'IsInRole' not in rc_code  # 管理権限はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in rc_code and 'RollbackAsync' in rc_code and 'SaveChangesAsync(ct) != expectedWrites' in rc_code and 'x.RowVersion == expectedVersion' in rc_code and 'ExecuteUpdateAsync' in rc_code and 'rows != 1' in rc_code  # BEGIN IMMEDIATE・条件付きUPDATEと行数確認
assert rc_code.index('AuthorizeCoreAsync(s, eventId, ct)')<rc_code.index('previous is not null')<rc_code.index('Abort(new(ReceptionCompleteStatus.Conflict, Code: "notParticipant"')<rc_code.index('Abort(new(ReceptionCompleteStatus.Conflict, Code: "alreadyReceived"')<rc_code.index('Abort(new(ReceptionCompleteStatus.Conflict, Code: "versionChanged"')<rc_code.index('Abort(new(ReceptionCompleteStatus.Conflict, Code: "readMismatch"')<rc_code.index('Abort(new(ReceptionCompleteStatus.Conflict, Code: "qrReissued"')<rc_code.index('Abort(new(ReceptionCompleteStatus.Conflict, Code: "readExpired"')<rc_code.index('db.EventReceptions.Add(')<rc_code.index('db.ReceptionOperations.Add(')<rc_code.index('db.Audits.Add(')<rc_code.index('SaveChangesAsync(ct) != expectedWrites')  # 権限→冪等→参加者→受付済み→版→読取（QR時）→追加→操作記録→監査→保存（同じトランザクション）
assert 'KeyPrefix = "rcp:"' in rc_code and 'Kind = KindComplete' in rc_code and 'KindComplete = "Complete"' in rc_code and 'ReadValidity = TimeSpan.FromMinutes(30)' in rc_code and 'now - readAt > ReadValidity' in rc_code and 'SqliteExtendedErrorCode: 2067 or 1555' in rc_code and 'Code: "alreadyReceived"' in rc_code  # 冪等キー・読取30分・一意制約違反はalreadyReceived
assert rc_code.count('db.EventReceptions.Add(')==1 and rc_code.count('db.EventReceptionStates.Add(')==1 and rc_code.count('db.ReceptionOperations.Add(')==1 and rc_code.count('ExecuteUpdateAsync')==1 and 'ExecuteDelete' not in rc_code and '.Remove(' not in rc_code and 'EventParticipantQrs.Add' not in rc_code and 'EventQrReads.Add' not in rc_code  # 追加は各1経路・削除なし・取消（PR④）・QR・読取は書かない
rc_scan=rc_code.replace('r.TokenHash == s.SessionHash','').replace('u.EmailConfirmed','').replace('CancellationToken','').replace('q.RowVersion','')  # 失効セッションの照合・メール確認済みの列・取消トークンはQRのトークンではない
assert 'TokenHash' not in rc_scan and 'ProtectedToken' not in rc_scan and 'CheckinQrService.HashOf' not in rc_scan and 'event-checkin-qr:' not in rc_scan and 'Email' not in rc_scan and 'Token' not in rc_scan.replace('TokenVersion','') and 'Token' not in rc_endpoint_code.replace('CancellationToken','')  # トークン・ハッシュ・メールは扱わない
rc_audit_args=rc_code.split('new Audit {')[1].split('}')[0]
assert rc_code.count('new Audit {')==1 and 'Action = CompletedAction, EntityId = eventId' in rc_audit_args and all(w not in rc_audit_args for w in ('note','Note','userId','Name','Email','token','Token','readId'))  # Auditsへメモ・参加者・氏名・トークンを渡さない
rc_op_args=rc_code.split('new ReceptionOperation {')[1].split('}')[0]
assert 'note' not in rc_op_args and 'Note' not in rc_op_args and 'RequestHash = requestHash' in rc_op_args and 'Id = operationKey' in rc_op_args  # 操作記録にメモを渡さない（内容のハッシュだけ）
assert rc_code.count('Note = note')==1 and 'Note' not in rc_endpoint_code.replace('NoteMax','').replace('NoteOf','').replace('rawNote','') and 'note' not in ''.join(l for l in rc_endpoint_code.splitlines(True) if 'WriteAsJsonAsync' in l)  # メモはEventReceptions.Noteへだけ書き、応答へ返さない
for source in (rc_service, rc_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへメモ・トークンを出さない
    assert 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source and 'BusinessNotification' not in source  # 生SQL・通知を持たない
    assert 'Codecrete' not in source and 'QrCode' not in source and 'ProfileQrSvg' not in source  # 受付完了はQR画像を扱わない
assert 'ReceptionCompleteService.CompletedAction' in (web/'Runtime/EventAuditReader.cs').read_text() and 'CompletedAction = "ReceptionCompleted"' in rc_code  # 監査ログの表示名
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name in ('ReceptionCompleteService.cs','ReceptionCancelService.cs'): continue
    text=source_file.read_text()
    for forbidden in ('EventReceptions.Add','EventReceptions.Remove','EventReceptionStates.Add','EventReceptionStates.Remove','ReceptionOperations.Add','ReceptionOperations.Remove','new ReceptionOperation','new EventReception'):
        assert forbidden not in text, (source_file, forbidden)  # EventReceptions／EventReceptionStates／ReceptionOperationsを書く経路は受付完了サービスと受付取消サービスだけ（取消サービスはPR④の検査で個別に確かめる）
    assert not __import__('re').search(r'EventReceptions[^;\n]*\.(Remove|ExecuteDelete|RemoveRange)', text), source_file  # EventReceptionsにDeleteなし（取消は行を残す）
assert all((root/('tests/Sem.Reception.Checks/'+n)).exists() for n in ('CompleteChecks.cs','CompleteConcurrencyChecks.cs','CompleteLimitChecks.cs')) and all(n in (root/'tests/Sem.Reception.Checks/Program.cs').read_text() for n in ('CompleteChecks.RunAsync','CompleteConcurrencyChecks.RunAsync','CompleteLimitChecks.RunAsync'))  # 検査が追随している
# WP19 PR⑥：本人の「自分のチェックインQR」UI（ProductUI/event-view.js の rq* 部）。UIだけの変更で、送信先は受付QR API1本・秘密（トークン・URL・SVG）はクロージャのメモリだけ。
rq_ui=view.split('// ---- 本人の「自分のチェックインQR」（WP19 PR⑥）',1)[1].split("window.addEventListener('hashchange',()=>{if(rq&&",1)[0]
assert rq_ui.count("'/api/ui/events/'+encodeURIComponent(id)+'/checkin-qr'")==1 and rq_ui.count("overviewSend(ctx.eventId,JSON.stringify({expectedVersion:expected}),'checkin-qr',{})")==1 and rq_ui.count('fetch(')==1  # 取得は1か所・送信は {expectedVersion} だけ（overviewSend＝CSRF付きのPOST）
assert "cache:'no-store'" in rq_ui and "credentials:'same-origin'" in rq_ui and 'localStorage' not in rq_ui and 'sessionStorage' not in rq_ui and 'console.' not in rq_ui and 'document.cookie' not in rq_ui  # Web Storage・console・Cookieへ秘密を出さない
assert 'history.' not in rq_ui and 'location.href' not in rq_ui and "location.hash=" not in rq_ui and "'href'" not in rq_ui and "createElement('a')" not in rq_ui  # トークンをURL・リンクへ出さない（受付リンクは readonly の入力欄の値だけ）
assert 'innerHTML' not in rq_ui and 'insertAdjacentHTML' not in rq_ui and 'outerHTML' not in rq_ui and 'innerText' not in rq_ui and 'eval(' not in rq_ui and 'new Function' not in rq_ui and 'document.write' not in rq_ui  # DOMは文字として組み立てる（HTMLを実行しない）
assert 'input.value=m.secret.url' in rq_ui and rq_ui.count("setAttribute('value'")==0 and "rqEl('input',{readonly:'',id:'checkin-link'" in rq_ui  # URLは入力欄の value プロパティだけ（DOM属性へ残さない）
assert "RQ_URL=/^https?:\\/\\/[^\\s#]+\\/#\\/checkin\\?token=[A-Za-z0-9_-]{43}$/" in rq_ui and "startsWith('<svg ')" in rq_ui and '<script|<foreignObject|<image|<use|<style' in rq_ui and "'data:image/svg+xml;charset=utf-8,'+encodeURIComponent(svg)" in rq_ui and rq_ui.count('img.src=m.secret.img')==1  # SVGを再検査して data:image/svg+xml の <img> として表示する（文書へ埋め込まない）
assert "v.selfState!=='performer'&&v.selfState!=='spectator'" in rq_ui and 'r.status===404){ctx.state=null;ctx.img=null;ctx.code=null;ctx.hidden=true' in rq_ui and 'ctx.editing' in rq_ui and 'overviewSave.busy' in rq_ui and 'rqMount(v,options,editingOverview)' in view  # 参加者だけ・404は出さない・編集modeでは押せない
assert 'if(rqModal!==m||rq!==m.ctx||m.busy||m.dead||m.loading||m.unknown)return;' in rq_ui and 'm.busy=true;rqFill(m);' in rq_ui and 'rqVerify(m,' in rq_ui and 'Date.now()-rq.at>30000' in rq_ui  # 二重送信防止・結果不明は再取得で確かめてから再開・状態の取り直しは30秒以上あけてから
assert "return{state:{issued:b.issued,version:b.version,expiresAt:b.expiresAt,expired:b.expired,displayable:b.displayable,reception:b.reception},secret:" in rq_ui and 'ctx.state=r.state' in rq_ui and 'ctx.secret' not in rq_ui and 'rq.secret' not in rq_ui  # 状態表示用に保持する値（rq）へトークン・URL・SVGを含めない（秘密はモーダルのmだけ）
assert "window.addEventListener('pagehide',()=>rqReset())" in view and 'rqReset();' in view.split(' function commentActor(actor){',1)[1].split('}',1)[0] and 'closeCheckinQr(true)' in adapter and 'window.SemEventView.checkinQrSubmit()' in adapter and 'window.SemEventView.closeCheckinQr();delete dialog.dataset.checkinQr' in adapter  # 画面を離れる・利用者が変わる・ログアウトで破棄し、dialogの閉じる／確認ボタンを接続する
assert 'ProfileQr' not in rq_ui and 'QrCode' not in rq_ui and 'Codecrete' not in rq_ui and 'Sem.Web/Runtime' not in rq_ui  # QR画像の生成は持たない（サーバーのSVGを表示するだけ）
assert 'checkin-qr' not in program and 'checkinQr' not in program  # UIの変更はProgram.csへ触れない
# WP19 PR⑦：管理者の「チェックイン」タブUI（ProductUI/event-view.js の ck* 部）。UIだけの変更・読取専用。送信先は受付一覧API（GET）1本だけで、受付完了・取消・読取の記録は呼ばない。
ck_ui=view.split('// ---- 管理者の「チェックイン」タブ（WP19 PR⑦。読取専用）',1)[1].split("window.addEventListener('hashchange',()=>{if(ck&&",1)[0]
assert ck_ui.count("'/api/ui/events/'+encodeURIComponent(id)+'/receptions'")==1 and ck_ui.count('fetch(')==2 and ck_ui.count("'/reception-log?kind='")==1 and 'overviewSend' not in ck_ui and "'POST'" not in ck_ui and 'method:' not in ck_ui and 'FormData' not in ck_ui  # 取得は2か所のGETだけ（一覧と、履歴の続き。書込みの経路を持たない）
assert "cache:'no-store'" in ck_ui and "credentials:'same-origin'" in ck_ui and 'signal' in ck_ui and 'controller?.abort()' in ck_ui  # no-store・同一オリジン・画面離脱で取得を中止する
for forbidden in ('localStorage','sessionStorage','console.','document.cookie','window.history','history.push','history.replace','location.href','innerText','insertAdjacentHTML','outerHTML','document.write','eval(','new Function',"createElement('a')",'oken','data-scan-user','data-manual-checkin','（模擬）','デモ','/receptions/cancel','checkin/reads',"'checkin-qr'",'operationId','expectedVersion','identityConfirmed'):
    assert forbidden not in ck_ui, forbidden  # 端末ストレージ・console・URLへ出さない／トークンの語を持たない／模擬読取りを出さない／他の受付APIを呼ばない
assert ck_ui.count('innerHTML')==1 and ck_ui.count('esc(')>=13 and "const {esc}=c.options" in ck_ui  # innerHTMLは履歴の1か所だけ（名簿の表は roster() が描き、受付の列は ckCells が esc 経由で渡す）。値はすべて esc 経由（HTMLを実行しない）
assert "if(!v.canManage){ckReset();return;}" in ck_ui and "setAttribute('data-participants-reception','')" in ck_ui and "'data-ops-tab':'checkin'" not in ck_ui and "'data-ops-pane':'checkin'" not in ck_ui and "ckMount(v,options,editingOverview,cks)" in view  # 管理者（canManage）だけにタブ・パネル。編集modeを引き継ぐ
assert "id:'scan-checkin',type:'button'}" in ck_ui and "if(c.editing){scan.disabled=true;" in ck_ui and "scan.onclick=scOpen;" in ck_ui and "'QRリンクを読み取る'" in ck_ui and '${mnButton(r,c.editing,esc)}' in ck_ui and 'mnBind(content);' in ck_ui and 'disabled title="手動受付はまだ接続されていません"' not in ck_ui  # 読取（PR⑧で接続。編集mode中は無効）と手動受付（PR⑨で接続。mnButton・mnBindは手動受付の節）
assert ck_ui.count('ckKeys(')>=6 and "'history,participants,reads'" in ck_ui and 'ids.has(p.userId)' in ck_ui and "d?{status:200,data:d}:{status:0}" in ck_ui  # 応答を厳格に検証し、形式違いの200は失敗として扱う
assert "r.status===401){const o=c.options;ckReset();o.unauthorized?.();return;}" in ck_ui and "r.status===403||r.status===404){ckGone(c);return;}" in ck_ui and '読み込めませんでした。空とは限りません。' in ck_ui and "id:'retry-reception-list'" in ck_ui  # 401は再ログイン・403／404は何も出さない・その他は再読込み付きの失敗表示
assert "Date.now()-c.at>=5000" in ck_ui and "c.active&&!c.editing&&!c.loading" in ck_ui  # 取得はタブを開いたとき／開いている間の再描画（5秒以上あけ・編集modeでは取らない）
assert "function ckHold(){" in ck_ui and "return ck.composing||Date.now()-ck.touched<EN_IDLE;" in ck_ui and "editing:()=>overviewScope!==null||enHold()||ckHold()" in view and "'compositionstart','compositionend'" in ck_ui and 'function ckRefocus(' in ck_ui and 'setSelectionRange(snap.s,snap.e,snap.d)' in ck_ui  # 検索欄はWP18と同じ保留条件（30秒・変換中）で、再描画後に文字列・フォーカス・カーソルを戻す
assert "window.addEventListener('pagehide',()=>ckReset())" in view and 'ckReset();' in view.split(' function commentActor(actor){',1)[1].split('}',1)[0] and 'cks=ckSnap()' in view  # 画面を離れる・利用者が変わる・ログアウトで破棄する
assert "toLocaleLowerCase('ja')" in ck_ui and ".normalize('NFKC')" in ck_ui and "replace(/\\s/g,'')" in ck_ui and "[ァ-ヶ]" in ck_ui and "timeZone:'Asia/Tokyo'" in ck_ui  # 検索の正規化（NFKC・小文字・空白除去・カタカナ→ひらがな）と日本時間の秒表示
assert 'checkin' not in program.lower().replace('checkin-item-view.js','') and 'reception' not in program.lower()  # UIの変更はProgram.csへ触れない（チェックイン項目の画面部品の配信だけは例外）
# WP19 PR⑧：管理者のQR読取り→受付対応の確認→受付完了UI（ProductUI/event-view.js の sc* 部）。UIだけの変更。送信先は読取API（checkin/reads）と受付完了API（receptions。method QR）の2本だけ。
sc_ui=view.split('// ---- 管理者のQR読取→確認→受付完了（WP19 PR⑧）',1)[1].split('return Object.freeze(',1)[0]
assert sc_ui.count("'checkin/reads'")==1 and sc_ui.count("'receptions'")==1 and sc_ui.count('overviewSend(')==2 and sc_ui.count('fetch(')==0 and "method:'QR'" in sc_ui and "method:'Manual'" not in sc_ui and '/receptions/cancel' not in sc_ui and "'checkin-qr'" not in sc_ui  # 送信は2か所だけ（QR読取り・QRでの受付完了）。手動受付・取消・発行は呼ばない
for forbidden in ('localStorage','sessionStorage','console.','document.cookie','window.history','history.push','location.href','innerText','innerHTML','insertAdjacentHTML','outerHTML','document.write','eval(','new Function',"createElement('a')",'data-scan-user','data-manual-checkin','（模擬）','デモ','dataset.token','dataset.read','.href='):
    assert forbidden not in sc_ui, forbidden  # 端末ストレージ・console・URL・DOM属性へトークンを出さない／HTMLを実行しない（textContentだけ）／模擬読取りを出さない
assert sc_ui.count('history.replaceState(')==1 and "'#/checkin'" in sc_ui and r"checkinLinkRoute=h=>/^#\/checkin(?:\?|$)/.test(h)" in sc_ui and "'受付担当者に提示してください。'" in sc_ui  # 直接リンクはtokenをURLから消して「受付担当者に提示してください」だけを表示（自動では読み取らない）
direct=sc_ui.split('function checkinLinkRender(app){',1)[1]
assert 'overviewSend' not in direct and 'scRead' not in direct and 'scOpen' not in direct and 'fetch' not in direct  # 直接リンクの表示は通信も読取りも始めない
assert "operationId:op,token}" in sc_ui and "identityConfirmed:true" in sc_ui and "readId:rd.readId" in sc_ui and "expectedVersion:rd.reception.version" in sc_ui and 'crypto.randomUUID()' in sc_ui and "m.readTokenSent!==token||!m.readOp" in sc_ui and "m.doneNote!==note" in sc_ui  # operationIdはGUID。同じ内容の再送だけ再利用する。受付完了は identityConfirmed:true・QR・読取ID・版
assert "if(!m.checked){m.error='受付対応の確認が必要です。" in sc_ui and "type:'checkbox',required:''" in sc_ui and "maxlength:'500'" in sc_ui and 'SC_CTRL.test(note)||note.trim().length>500' in sc_ui and "toast('受付対応を確認してチェックインを登録しました')" in sc_ui  # ReceptionDone必須・メモ500字・成功は応答を検証してからだけ表示
assert "scDoneParse(b,op,userId)" in sc_ui and "scReadParse(b,op)" in sc_ui and "ckKeys(b,'actorDisplayName,operationId,participant,readAt,readId,reception')" in sc_ui and "ckKeys(b,'at,method,operationId,receptionId,replayed,userId,version')" in sc_ui  # 応答を厳格に検証（形式違いの200は成功にしない）
for code in ('alreadyReceived','versionChanged','readMismatch','qrReissued','readExpired','notParticipant','operationId'):
    assert code in sc_ui, code  # 競合の各codeを日本語で表示
assert "r.status===404&&b&&b.code==='qr'" in sc_ui and "'有効な参加者QRではありません" in sc_ui and 'SC_FAIL' in sc_ui and "r.status===401){c.options.unauthorized?.();return;}" in sc_ui  # 無効QR（404 code qr）・権限／流量制限・401は再ログイン
assert "if(!c||c.hidden||c.editing||!d||d.open||scModal||rqModal||overviewSave.busy)return;" in sc_ui and '!!scModal?.busy' in view and 'function ckReset(){scClose(true);' in view and "window.SemEventView.closeReceptionScan(true)" in adapter and "dialog.dataset.receptionScan" in adapter and "window.SemEventView.checkinLinkRoute(bh())" in adapter  # 編集mode中・他のモーダル中・送信中は開けない／閉じない。画面離脱・利用者変更で破棄。入口はauthentication.jsから呼ぶ
assert "m.token='';m.read=null;" in sc_ui and "m.token='';m.readTokenSent=null;" in sc_ui  # 読取り後・閉じるときにトークンと読取結果を捨てる

# WP19 PR⑨：管理者の手動受付UI（ProductUI/event-view.js の mn* 部）。UIだけの変更。送信先は受付完了API（receptions。method Manual）の1本だけ。
mn_ui=view.split('// ---- 管理者の手動受付（WP19 PR⑨）',1)[1].split('// ---- 管理者のQR読取→確認→受付完了（WP19 PR⑧）',1)[0]
assert mn_ui.count("'receptions'")==1 and mn_ui.count('overviewSend(')==1 and mn_ui.count('fetch(')==0 and "method:'Manual'" in mn_ui and "readId:null" in mn_ui and "method:'QR'" not in mn_ui and '/receptions/cancel' not in mn_ui and "'checkin/reads'" not in mn_ui and "'checkin-qr'" not in mn_ui  # 送信は1か所だけ（手動での受付完了）。QR・取消・読取り・発行は呼ばない
for forbidden in ('localStorage','sessionStorage','console.','document.cookie','window.history','history.push','history.replace','location.href','innerText','innerHTML','insertAdjacentHTML','outerHTML','document.write','eval(','new Function',"createElement('a')",'data-scan-user','（模擬）','デモ','dataset.note','dataset.token','.href='):
    assert forbidden not in mn_ui, forbidden  # 端末ストレージ・console・URL・DOM属性へメモを出さない／HTMLを実行しない（textContentだけ）／模擬を出さない
assert "operationId:op,userId,method:'Manual',readId:null,expectedVersion:m.version,identityConfirmed:true,note}" in mn_ui and 'crypto.randomUUID()' in mn_ui and "!m.op||m.opNote!==note" in mn_ui and "version:p.reception.version" in mn_ui  # operationIdはGUID。同じ内容の再送だけ再利用する。受付完了は Manual・readId null・identityConfirmed:true・行の版
assert "if(!m.checked){m.error='受付対応の確認が必要です。" in mn_ui and "type:'checkbox',required:''" in mn_ui and "maxlength:'500'" in mn_ui and 'SC_CTRL.test(note)||note.trim().length>500' in mn_ui and "toast('受付対応を確認してチェックインを登録しました')" in mn_ui and 'mnDoneParse(b,op,userId)' in mn_ui and "ckKeys(b,'at,method,operationId,receptionId,replayed,userId,version')" in mn_ui  # ReceptionDone必須・メモ500字・成功は応答を検証してからだけ表示
for code in ('alreadyReceived','versionChanged','notParticipant','operationId'):
    assert code in mn_ui, code  # 競合の各codeを日本語で表示
assert "r.status===401){c.options.unauthorized?.();return;}" in mn_ui and 'SC_FAIL[r.status]' in mn_ui and "p.reception.state==='received'||editing" in mn_ui and "if(!c||c.hidden||c.editing||!d||d.open||mnModal||scModal||rqModal||overviewSave.busy)return;" in mn_ui and "p.reception.state!=='none')return;" in mn_ui  # 401は再ログイン・権限／流量制限は日本語。受付済み・編集mode中・他のモーダル中は開けない
assert '!!mnModal?.busy' in view and 'mnClose(true);' in view.split('function ckReset(){',1)[1][:60] and "window.SemEventView.closeReceptionManual(true)" in adapter and "dialog.dataset.receptionManual" in adapter and "window.SemEventView.receptionManualSubmit()" in adapter  # 送信中は閉じない。画面離脱・利用者変更で破棄。入口はauthentication.jsから呼ぶ
# WP19 PR⑩：管理者の受付取消UI（ProductUI/event-view.js の cn* 部）。UIだけの変更。送信先は受付取消API（receptions/cancel）の1本だけ。
cn_ui=view.split('// ---- 管理者の受付取消（WP19 PR⑩）',1)[1].split('// ---- 管理者の手動受付（WP19 PR⑨）',1)[0]
assert cn_ui.count("'receptions/cancel'")==1 and cn_ui.count('overviewSend(')==1 and cn_ui.count('fetch(')==0 and "method:'" not in cn_ui and "'checkin/reads'" not in cn_ui and "'checkin-qr'" not in cn_ui and "'receptions'" not in cn_ui  # 送信は1か所だけ（受付の取消）。受付完了・読取り・発行は呼ばない
for forbidden in ('localStorage','sessionStorage','console.','document.cookie','window.history','history.push','history.replace','location.href','innerText','innerHTML','insertAdjacentHTML','outerHTML','document.write','eval(','new Function',"createElement('a')",'data-scan-user','（模擬）','デモ','dataset.operation','dataset.reception.','dataset.token','.href=','textarea','reason','note'):
    assert forbidden not in cn_ui, forbidden  # 端末ストレージ・console・URL・DOM属性へ出さない／HTMLを実行しない／模擬を出さない／理由・メモの入力を持たない
assert "JSON.stringify({operationId:op,receptionId,expectedVersion:m.version})" in cn_ui and 'crypto.randomUUID()' in cn_ui and "if(!m.op)m.op=crypto.randomUUID();" in cn_ui and "version:r.version" in cn_ui and "receptionId:r.receptionId" in cn_ui  # operationIdはGUID。結果不明の再送だけ同じ値を使う。入力は3項目だけ（理由は送らない）
assert "ckKeys(b,'operationId,receptionId,status,version')" in cn_ui and "b.status==='cancelled'||b.status==='already'" in cn_ui and 'cnDoneParse(b,op,receptionId)' in cn_ui and "toast(b.status==='cancelled'?'受付を取消しました':'すでに取消されています（変更はありません）')" in cn_ui  # 応答を検証してからだけ成功を表示。already は中立表示
for code in ('receptionChanged','versionChanged','operationId'):
    assert code in cn_ui, code  # 競合の各codeを日本語で表示
assert "r.status===401){c.options.unauthorized?.();return;}" in cn_ui and 'SC_FAIL[r.status]' in cn_ui and "r.status===404){m.dead=true;" in cn_ui and "p.reception.state!=='received'?'':" in cn_ui and "(editing?' disabled title=" in cn_ui and "if(!c||c.hidden||c.editing||!d||d.open||cnModal||mnModal||scModal||rqModal||overviewSave.busy)return;" in cn_ui and "p.reception.state!=='received')return;" in cn_ui  # 401は再ログイン・権限／流量制限は日本語。未受付の行・編集mode中・他のモーダル中は開けない
assert '!!cnModal?.busy' in view and 'cnClose(true);' in view.split('function ckReset(){',1)[1][:80] and 'cnBind(content);' in ck_ui and '${cnButton(r,c.editing,esc)}' in ck_ui and "window.SemEventView.closeReceptionCancel(true)" in adapter and "dialog.dataset.receptionCancel" in adapter and "window.SemEventView.receptionCancelSubmit()" in adapter and 'data-cancel-reception' not in ck_ui  # 送信中は閉じない。画面離脱・利用者変更で破棄。入口はauthentication.jsから呼ぶ。ボタンの生成は取消の節だけ
# 受付取消API（WP19 PR④）。POST1本・管理者（全体／担当）だけ・実認証モード（MapSemCheckinQr経由）だけ・BEGIN IMMEDIATE・冪等・条件付き更新と行数確認・
# 受付行は削除せずCancelledAt／CancelledByだけを更新・EventReceptions等を書く経路は受付完了サービスと受付取消サービスだけ・EventReceptionsにDeleteなし・Audits／ログにToken／Noteを渡さない。migrationなし。
cc_service=(web/'Runtime/ReceptionCancelService.cs').read_text()
cc_endpoints=(web/'Runtime/ReceptionCancelEndpoints.cs').read_text()
cc_code=''.join(l for l in cc_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
cc_endpoint_code=''.join(l for l in cc_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'app.MapSemReceptionCancel()' in ck_endpoint_code and 'services.AddSemReceptionCancel()' in ck_endpoint_code and 'Checkin' not in program and 'Reception' not in program  # 実認証モードの既存の登録（MapSemCheckinQr／AddSemCheckinQr）に載り、demoと製品Program.csには現れない
assert cc_endpoint_code.count('MapPost(')==1 and cc_endpoint_code.count('MapGet(')==0 and cc_endpoint_code.count('RequireRateLimiting(')==1 and 'Route = "/api/ui/events/{id}/receptions/cancel"' in cc_endpoint_code and 'MapPut' not in cc_endpoint_code and 'MapDelete' not in cc_endpoint_code and 'MapPatch' not in cc_endpoint_code  # POST1本だけ
assert 'JsonPostBoundary.ReadAsync' in cc_endpoint_code and 'ProfileEditEndpoints.Session' in cc_endpoint_code and cc_endpoint_code.count('"no-store"')==1 and 'BodyLimit = 1024' in cc_endpoint_code and 'CancelUserPermitLimit { get; set; } = 30' in ck_endpoint_code and 'CancelIpPermitLimit { get; set; } = 240' in ck_endpoint_code and 'StatusCodes.Status429TooManyRequests' in cc_endpoint_code and 'Request.Host' not in cc_endpoint_code  # 本文1KiB・流量（ユーザー別30回/分・IP別）
assert cc_endpoint_code.index('AuthorizeAsync')<cc_endpoint_code.index('"operationId"')<cc_endpoint_code.index('CancelAsync') and 'string[] names = ["operationId", "receptionId", "expectedVersion"]' in cc_endpoint_code and 'reason' not in cc_endpoint_code.lower() and 'note' not in cc_endpoint_code.lower()  # 権限確認→入力検査→取消。入力は3項目だけで理由・メモは受け取らない
assert 'u.Enabled' in cc_code and 'u.EmailConfirmed' in cc_code and 'u.SecurityStamp == s.Stamp' in cc_code and 'RevokedAuthSessions' in cc_code and 'u.IsAdmin' in cc_code and 'x.Admins' in cc_code and 'x.UserId == s.UserId' in cc_code and 'ClaimTypes' not in cc_code and 'IsInRole' not in cc_code  # 管理権限はDBで毎回確認
assert 'BeginTransaction(deferred: false)' in cc_code and 'RollbackAsync' in cc_code and 'SaveChangesAsync(ct) != expectedWrites' in cc_code and 'x.RowVersion == expectedVersion' in cc_code and 'r.CancelledAt == null' in cc_code and 'updated != 1' in cc_code and 'rows != 1' in cc_code  # BEGIN IMMEDIATE・条件付きUPDATEと行数確認
assert cc_code.index('AuthorizeCoreAsync(s, eventId, ct)')<cc_code.index('previous is not null')<cc_code.index('Code: "receptionChanged"')<cc_code.index('reception.CancelledAt is not null')<cc_code.index('Code: "versionChanged"')<cc_code.index('ExecuteUpdateAsync(u => u.SetProperty(r => r.CancelledAt')<cc_code.index('db.ReceptionOperations.Add(')<cc_code.index('db.Audits.Add(')<cc_code.index('SaveChangesAsync(ct) != expectedWrites')  # 権限→冪等→受付の存在→取消済み→版→取消→操作記録→監査→保存（同じトランザクション）
assert 'KeyPrefix = "rcc:"' in cc_code and 'Kind = KindCancel' in cc_code and 'KindCancel = "Cancel"' in cc_code and 'CancelledAction = "ReceptionCancelled"' in cc_code  # 冪等キー・種類
assert cc_code.count('SetProperty(')==3 and cc_code.count('SetProperty(r => r.CancelledAt, stamp).SetProperty(r => r.CancelledBy, me)')==1 and 'SetProperty(x => x.RowVersion, x => x.RowVersion + 1)' in cc_code and 'ExecuteDelete' not in cc_code and '.Remove(' not in cc_code and 'RemoveRange' not in cc_code and 'db.EventReceptions.Add' not in cc_code and 'EventParticipantQrs' not in cc_code and 'EventQrReads' not in cc_code  # 受付行はCancelledAt／CancelledBy以外を更新せず、削除しない。読取・QRには触れない
assert cc_code.count('db.EventReceptionStates.Add(')==1 and cc_code.count('db.ReceptionOperations.Add(')==1 and cc_code.count('ExecuteUpdateAsync')==2  # 追加・更新は各1経路
cc_scan=cc_code.replace('r.TokenHash == s.SessionHash','').replace('u.EmailConfirmed','').replace('CancellationToken','')
assert 'TokenHash' not in cc_scan and 'ProtectedToken' not in cc_scan and 'Token' not in cc_scan and 'event-checkin-qr:' not in cc_scan and 'Email' not in cc_scan and 'Note' not in cc_scan and 'note' not in cc_scan and 'Token' not in cc_endpoint_code.replace('CancellationToken','')  # トークン・ハッシュ・メール・メモは扱わない
cc_audit_args=cc_code.split('new Audit {')[1].split('}')[0]
assert cc_code.count('new Audit {')==1 and 'Action = CancelledAction, EntityId = eventId' in cc_audit_args and all(w not in cc_audit_args for w in ('note','Note','userId','Name','Email','token','Token','receptionId','reception'))  # Auditsへ参加者・氏名・メモ・トークンを渡さない
cc_op_args=cc_code.split('new ReceptionOperation {')[1].split('}')[0]
assert 'RequestHash = requestHash' in cc_op_args and 'Id = operationKey' in cc_op_args and 'Kind = KindCancel' in cc_op_args  # 操作記録は内容のハッシュ
for source in (cc_service, cc_endpoints):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ出さない
    assert 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source and 'BusinessNotification' not in source  # 生SQL・通知を持たない
    assert 'Codecrete' not in source and 'QrCode' not in source and 'ProfileQrSvg' not in source  # 取消はQR画像を扱わない
assert 'ReceptionCancelService.CancelledAction' in (web/'Runtime/EventAuditReader.cs').read_text()  # 監査ログの表示名
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name in ('ReceptionCompleteService.cs','ReceptionCancelService.cs'): continue
    assert 'SetProperty(r => r.CancelledAt' not in source_file.read_text() and 'SetProperty(x => x.CancelledAt' not in source_file.read_text(), source_file  # 取消の更新は取消サービスだけ
assert all((root/('tests/Sem.Reception.Checks/'+n)).exists() for n in ('CancelChecks.cs','CancelConcurrencyChecks.cs','CancelLimitChecks.cs')) and all(n in (root/'tests/Sem.Reception.Checks/Program.cs').read_text() for n in ('CancelChecks.RunAsync','CancelConcurrencyChecks.RunAsync','CancelLimitChecks.RunAsync'))  # 検査が追随している
# 当日進行の読取API（WP20 PR①）。GET1本・実認証モード（MapSemEventDetail経由）だけ・読取専用・TimeProviderのみ・参加者投影に管理者キーなし・ログなし。Sem.Storageは変更しない（既存表を読むだけ）。
pg_reader=(web/'Runtime/ProgressReader.cs').read_text()
pg_endpoints=(web/'Runtime/ProgressEndpoints.cs').read_text()
pg_calc=(web/'Core/ProgressCalculator.cs').read_text()
def pg_strip(text): return ''.join(l for l in text.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
pg_reader_code=pg_strip(pg_reader); pg_endpoint_code=pg_strip(pg_endpoints); pg_calc_code=pg_strip(pg_calc)
assert 'app.MapSemProgress()' in detail_endpoints and 'services.AddSemProgress()' in detail_endpoints and 'Progress' not in program  # 実認証モードの既存の登録に載り、demoと製品Program.csには現れない
assert pg_endpoint_code.count('MapGet(')==1 and all(x not in pg_endpoint_code for x in ('MapPost','MapPut','MapDelete','MapPatch')) and pg_endpoint_code.count('RequireRateLimiting(')==1 and 'Route = "/api/ui/events/{id}/progress"' in pg_endpoint_code  # GET1本だけ
assert 'ProfileEditEndpoints.Session' in pg_endpoint_code and '"no-store"' in pg_endpoint_code and 'StatusCodes.Status404NotFound' in pg_endpoint_code and 'StatusCodes.Status422UnprocessableEntity' in pg_endpoint_code and 'StatusCodes.Status429TooManyRequests' in pg_endpoint_code and '"progress-read:"' in pg_endpoint_code and 'JsonPostBoundary' in pg_endpoint_code and 'Request.Host' not in pg_endpoint_code  # 通常セッション・no-store・同一404・IP＋ユーザー別の流量制限
assert 'u.Enabled' in pg_reader_code and 'u.EmailConfirmed' in pg_reader_code and 'u.SecurityStamp == s.Stamp' in pg_reader_code and 'RevokedAuthSessions' in pg_reader_code and 'user.IsAdmin' in pg_reader_code and 'e.Admins.Any(x => x.UserId == s.UserId)' in pg_reader_code and 'phase.Kind == "Hidden" && !manage' in pg_reader_code and 'ClaimTypes' not in pg_reader_code and 'IsInRole' not in pg_reader_code  # 権限はDBで毎回確認（claimを信用しない）・Hiddenは管理者だけ
for forbidden in ('SaveChanges','ExecuteUpdate','ExecuteDelete','.Add(','.Remove(','db.Audits','BeginTransaction(deferred: false)','FromSql','SqlQuery','ExecuteSql','BusinessNotification','ShorteningOperations','ProgressOperations','EventProgressStates.Add'):
    assert forbidden not in pg_reader_code, forbidden  # GETは書き込まない（読取専用スナップショットだけ。進行状態も作らない）
assert 'BeginTransaction(deferred: true)' in pg_reader_code and 'clock.GetUtcNow()' in pg_reader_code and 'TimeProvider clock' in pg_reader_code  # 読取専用トランザクション・時刻はTimeProviderだけ
for source in (pg_reader_code, pg_endpoint_code, pg_calc_code):
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source and 'Stopwatch' not in source  # 時刻をTimeProvider以外から取らない
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ内容を出さない
for forbidden in ('.Email','NormalizedEmail','UserName','DisplayName','EventReceptions','EventAnswers','Note','TokenHash','ProtectedToken'):
    assert forbidden not in pg_reader_code.replace('u.EmailConfirmed','').replace('r.TokenHash == s.SessionHash','') and forbidden not in pg_endpoint_code, forbidden  # 参加者名・メール・回答・受付メモ・トークンを読まない・返さない
pg_manager_start=pg_endpoint_code.index('if (b.Manager is { } m)')
pg_common_code=pg_endpoint_code[:pg_manager_start]
for key in ('rows','nextAction','canRecord','artist','prepInput','shorten','estimable','proposal'):
    assert key not in pg_common_code.split('var common =',1)[1], key  # 参加者にも出る共通の応答に管理者のキーを含めない（管理者のキーは if (b.Manager is { } m) の中だけ）
assert 'EventShorteningPolicies.AsNoTracking()' in pg_reader_code and 'x.Scope == "Live"' in pg_reader_code and 'manage ?' in pg_reader_code  # 短縮方針は当日(Live)だけを管理者投影のときだけ読む
assert 'migrationBuilder' not in pg_reader+pg_endpoints+pg_calc  # このPRはmigrationを持たない（Sem.Storageは変更しない）
assert (root/'tests/Sem.Progress.Checks/ReadChecks.cs').exists() and (root/'tests/Sem.Progress.Checks/CalculatorChecks.cs').exists() and all(n in (root/'tests/Sem.Progress.Checks/Program.cs').read_text() for n in ('ReadChecks.RunAsync','CalculatorChecks.RunAsync')) and ci_runs('Sem.Progress.Checks') and (root/'docs/ui/EVENT-PROGRESS-CONNECTION.ja.md').exists() and 'EVENT-PROGRESS-CONNECTION' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書・CIが追随している
# 当日進行の記録API（WP20 PR②）。POST1本・管理者（全体／担当）だけ・実認証モード（MapSemProgress経由）だけ・BEGIN IMMEDIATE・冪等・条件付き更新と行数確認・
# EventProgressStates／ProgressMarks／ProgressOperationsを書く経路は記録サービス1つだけ・ProgressMarksはAddだけ（Update／Deleteなし）・入力に時刻項目なし・TimeProviderのみ・Auditsに内容なし。Sem.Storageは変更しない。
pr_service=(web/'Runtime/ProgressRecordService.cs').read_text()
pr_endpoints=(web/'Runtime/ProgressRecordEndpoints.cs').read_text()
pr_code=pg_strip(pr_service); pr_endpoint_code=pg_strip(pr_endpoints)
assert 'app.MapSemProgressRecord()' in pg_endpoint_code and 'AddSemProgressRecord()' in pg_endpoint_code and 'Progress' not in program  # 既存の登録（AddSemProgress／MapSemProgress）に載り、demoと製品Program.csには現れない
assert pr_endpoint_code.count('MapPost(')==1 and pr_endpoint_code.count('MapGet(')==0 and pr_endpoint_code.count('RequireRateLimiting(')==1 and 'Route = "/api/ui/events/{id}/progress/records"' in pr_endpoint_code and all(x not in pr_endpoint_code for x in ('MapPut','MapDelete','MapPatch'))  # POST1本だけ（実績の削除・更新経路を作らない）
assert 'JsonPostBoundary.ReadAsync' in pr_endpoint_code and 'ProfileEditEndpoints.Session' in pr_endpoint_code and pr_endpoint_code.count('"no-store"')==1 and 'BodyLimit = 1024' in pr_endpoint_code and 'UserPermitLimit { get; set; } = 30' in pr_endpoint_code and 'IpPermitLimit { get; set; } = 240' in pr_endpoint_code and 'StatusCodes.Status429TooManyRequests' in pr_endpoint_code and '"progress-record:"' in pr_endpoint_code and 'Request.Host' not in pr_endpoint_code  # 本文1KiB・流量（ユーザー別30回/分・IP別240回/分）
assert pr_endpoint_code.index('AuthorizeAsync')<pr_endpoint_code.index('"operationId"')<pr_endpoint_code.index('RecordAsync') and 'string[] names = ["operationId", "expectedVersion", "partId", "point"]' in pr_endpoint_code and 'map.Count != names.Length' in pr_endpoint_code  # 権限確認→入力検査→記録。入力は4項目だけ（時刻項目は400 body）
assert 'u.Enabled' in pr_code and 'u.EmailConfirmed' in pr_code and 'u.SecurityStamp == s.Stamp' in pr_code and 'RevokedAuthSessions' in pr_code and 'u.IsAdmin' in pr_code and 'x.Admins' in pr_code and 'x.UserId == s.UserId' in pr_code and 'ClaimTypes' not in pr_code and 'IsInRole' not in pr_code  # 管理権限はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in pr_code and 'RollbackAsync' in pr_code and 'SaveChangesAsync(ct) != expectedWrites' in pr_code and 'x.RowVersion == expectedVersion' in pr_code and 'ExecuteUpdateAsync' in pr_code and 'updated != 1' in pr_code  # BEGIN IMMEDIATE・条件付きUPDATEと行数確認
assert pr_code.index('AuthorizeCoreAsync(s, eventId, ct)')<pr_code.index('previous is not null')<pr_code.index('Abort(new(ProgressRecordStatus.Invalid))')<pr_code.index('Conflict("notEventDay")')<pr_code.index('Conflict("versionChanged", current)')<pr_code.index('Conflict("stateChanged")')<pr_code.index('Conflict("timeReversed")')<pr_code.index('db.EventProgressStates.Add(')<pr_code.index('db.ProgressOperations.Add(')<pr_code.index('db.ProgressMarks.Add(')<pr_code.index('db.Audits.Add(')<pr_code.index('SaveChangesAsync(ct) != expectedWrites')  # 権限→冪等→422→期間→版→次の操作→逆行→状態→操作記録→実績→監査→保存（同じトランザクション）
assert 'KeyPrefix = "prr:"' in pr_code and 'KindRecord = "Record"' in pr_code and 'SqliteExtendedErrorCode: 2067 or 1555' in pr_code and 'Code: "stateChanged"' in pr_code and 'ProgressPlanSource.LoadAsync' in pr_code and 'PlanJson = plan.Serialize()' in pr_code and 'RowVersion = nextVersion' in pr_code  # 冪等キー・主キー違反はstateChanged・初回に当初計画を凍結して版1
assert pr_code.count('db.EventProgressStates.Add(')==1 and pr_code.count('db.ProgressOperations.Add(')==1 and pr_code.count('db.ProgressMarks.Add(')==1 and pr_code.count('ExecuteUpdateAsync')==1 and 'ExecuteDelete' not in pr_code and '.Remove(' not in pr_code and 'ProgressMarks.Update' not in pr_code and 'ProgressMarks.Where' not in pr_code and 'EventShorteningPolicies' not in pr_code and 'ShorteningOperations' not in pr_code and 'ProgressEstimates.Add' not in pr_code  # 追加は各1経路・実績のUpdate／Deleteなし・見積／方針／承認は書かない（後続のPR）
assert 'clock.GetUtcNow()' in pr_code and 'TimeProvider clock' in pr_code and 'at < existing' in pr_code  # 時刻はTimeProviderだけ・逆行の検査
pr_audit_args=pr_code.split('new Audit {')[1].split('}')[0]
assert pr_code.count('new Audit {')==1 and 'Action = RecordedAction, EntityId = eventId' in pr_audit_args and all(w not in pr_audit_args for w in ('partId','point','stamp','recorded','operation','Name','Email'))  # Auditsへ部品・点・時刻・操作番号を渡さない
assert 'RecordedAction = "ProgressRecorded"' in pr_code and 'ProgressRecordService.RecordedAction' in (web/'Runtime/EventAuditReader.cs').read_text()  # 監査ログの表示名
for source in (pr_code, pr_endpoint_code):
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source and 'Stopwatch' not in source  # 時刻をTimeProvider以外から取らない
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ内容を出さない
    assert 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source and 'BusinessNotification' not in source  # 生SQL・通知を持たない
    assert '.Email' not in source.replace('u.EmailConfirmed','') and 'DisplayName' not in source and 'EventReceptions' not in source and 'EventAnswers' not in source  # 参加者名・メール・受付・回答を扱わない
assert 'migrationBuilder' not in pr_service+pr_endpoints  # このPRはmigrationを持たない（Sem.Storageは変更しない）
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='ProgressRecordService.cs': continue
    text=source_file.read_text()
    estimate_service=source_file.name=='ProgressEstimateService.cs'  # 見積サービス（WP20 PR③）は進行状態の凍結・版+1と操作記録だけ追加でき、実績（ProgressMarks）は一切書けない
    shortening_service=source_file.name=='ProgressShorteningService.cs'  # 承認サービス（WP20 PR④）は進行状態の凍結・版+1だけ書け（ProgressOperationsは書かない）、実績（ProgressMarks）は一切書けない
    for forbidden in ('ProgressMarks.Add','ProgressMarks.Remove','ProgressMarks.Update','new ProgressMark') + (() if estimate_service else ('ProgressOperations.Add','ProgressOperations.Remove','new ProgressOperation')) + (() if estimate_service or shortening_service else ('EventProgressStates.Add','EventProgressStates.Remove','new EventProgressState')):
        assert forbidden not in text, (source_file, forbidden)  # ProgressMarksを書く経路は記録サービスだけ・EventProgressStatesは記録・見積・承認サービスだけ・ProgressOperationsは記録・見積サービスだけ
    assert not __import__('re').search(r'(ProgressMarks'+('' if estimate_service or shortening_service else '|EventProgressStates')+r')[^;\n]*\.(Remove|ExecuteDelete|ExecuteUpdate|RemoveRange)', text), source_file  # 実績にUpdate／Deleteなし
assert all((root/('tests/Sem.Progress.Checks/'+n)).exists() for n in ('RecordChecks.cs','RecordConcurrencyChecks.cs','RecordLimitChecks.cs')) and all(n in (root/'tests/Sem.Progress.Checks/Program.cs').read_text() for n in ('RecordChecks.RunAsync','RecordConcurrencyChecks.RunAsync','RecordLimitChecks.RunAsync')) and 'progress/records' in (root/'docs/ui/EVENT-PROGRESS-CONNECTION.ja.md').read_text()  # 検査・文書が追随している
# 当日見積API（WP20 PR③）。POST1本・管理者（全体／担当）だけ・実認証モード（MapSemProgress経由）だけ・BEGIN IMMEDIATE・冪等（pre:）・条件付き更新と行数確認・
# ProgressEstimates／EventShorteningPolicies(Live)を書く経路は見積サービス1つだけ・曲のDurationSecondsは書かない・AllowDurationは進行だけ・実績(ProgressMarks)は書かない・Auditsに内容なし。Sem.Storageは変更しない。
es_service=(web/'Runtime/ProgressEstimateService.cs').read_text()
es_endpoints=(web/'Runtime/ProgressEstimateEndpoints.cs').read_text()
es_code=pg_strip(es_service); es_endpoint_code=pg_strip(es_endpoints)
assert 'app.MapSemProgressEstimate()' in pg_endpoint_code and 'AddSemProgressEstimate()' in pg_endpoint_code and 'Progress' not in program  # 既存の登録（AddSemProgress／MapSemProgress）に載り、demoと製品Program.csには現れない
assert es_endpoint_code.count('MapPost(')==1 and es_endpoint_code.count('MapGet(')==0 and es_endpoint_code.count('RequireRateLimiting(')==1 and 'Route = "/api/ui/events/{id}/progress/estimates"' in es_endpoint_code and all(x not in es_endpoint_code for x in ('MapPut','MapDelete','MapPatch'))  # POST1本だけ
assert 'JsonPostBoundary.ReadAsync' in es_endpoint_code and 'ProfileEditEndpoints.Session' in es_endpoint_code and es_endpoint_code.count('"no-store"')==1 and 'BodyLimit = 1024' in es_endpoint_code and 'MaxSeconds = 86400' in es_endpoint_code and 'UserPermitLimit { get; set; } = 30' in es_endpoint_code and 'IpPermitLimit { get; set; } = 240' in es_endpoint_code and 'StatusCodes.Status429TooManyRequests' in es_endpoint_code and '"progress-estimate:"' in es_endpoint_code and 'Request.Host' not in es_endpoint_code  # 本文1KiB・秒の上限・流量（ユーザー別30回/分・IP別240回/分）
assert es_endpoint_code.index('AuthorizeAsync')<es_endpoint_code.index('"operationId"')<es_endpoint_code.index('SaveAsync') and '"operationId", "expectedVersion", "partId", "prepSeconds", "durationSeconds", "shorten"' in es_endpoint_code and '"allow", "minSeconds"' in es_endpoint_code and 'map.Count == names.Length' in es_endpoint_code  # 権限確認→入力検査→保存。入力は6項目＋shorten2項目だけ
assert 'u.Enabled' in es_code and 'u.EmailConfirmed' in es_code and 'u.SecurityStamp == s.Stamp' in es_code and 'RevokedAuthSessions' in es_code and 'u.IsAdmin' in es_code and 'x.Admins' in es_code and 'x.UserId == s.UserId' in es_code and 'ClaimTypes' not in es_code and 'IsInRole' not in es_code  # 管理権限はDBで毎回確認
assert 'BeginTransaction(deferred: false)' in es_code and 'RollbackAsync' in es_code and 'SaveChangesAsync(ct) != expectedWrites' in es_code and 'x.RowVersion == expectedVersion' in es_code and 'ExecuteUpdateAsync' in es_code and 'updated != 1' in es_code  # BEGIN IMMEDIATE・条件付きUPDATEと行数確認
assert es_code.index('AuthorizeCoreAsync(s, eventId, ct)')<es_code.index('previous is not null')<es_code.index('Abort(new(ProgressEstimateStatus.Invalid))')<es_code.index('Conflict("notEventDay")')<es_code.index('Conflict("versionChanged", current)')<es_code.index('Conflict("partChanged")')<es_code.index('Conflict("partLocked")')<es_code.index('Bad("durationSeconds")')<es_code.index('Bad("minSeconds")')<es_code.index('Bad("range")')<es_code.index('db.EventProgressStates.Add(')<es_code.index('db.ProgressOperations.Add(')<es_code.index('db.ProgressEstimates.Add(')<es_code.index('db.EventShorteningPolicies.Add(')<es_code.index('db.Audits.Add(')<es_code.index('SaveChangesAsync(ct) != expectedWrites')  # 権限→冪等→422→期間→版→部品→型依存400→range→状態→操作記録→見積→方針→監査→保存（同じトランザクション）
assert 'KeyPrefix = "pre:"' in es_code and 'KindEstimate = "Estimate"' in es_code and 'ProgressPlanSource.LoadAsync' in es_code and 'PlanJson = plan.Serialize()' in es_code and 'RowVersion = nextVersion' in es_code and es_code.count('PlanJson')==1 and 'x.Scope == "Live"' in es_code and 'Scope = "Live"' in es_code and 'Scope = "Plan"' not in es_code  # 冪等キー・初回に当初計画を凍結して版1・既存のPlanJsonは書かない・方針はLiveだけ
assert 'if (song && input.Duration is not null) throw Bad("durationSeconds")' in es_code and 'DurationSeconds = song ? null : input.Duration' in es_code and 'estimate.DurationSeconds = song ? null : input.Duration' in es_code and 'PrepSeconds = song ? input.Prep : null' in es_code  # 曲のDurationSecondsは常にnull（演奏の見積を書かない）
assert 'policy.AllowDuration = false' in es_code and 'policy.AllowDuration = input.Allow' in es_code and es_code.count('AllowDuration')==2 and 'policy.AllowPrep = input.Allow' in es_code and 'policy.AllowPrep = false' in es_code  # AllowDurationは進行だけ（曲は常にfalse）・AllowPrepは曲だけ
assert es_code.count('db.EventProgressStates.Add(')==1 and es_code.count('db.ProgressOperations.Add(')==1 and es_code.count('db.ProgressEstimates.Add(')==1 and es_code.count('db.EventShorteningPolicies.Add(')==1 and es_code.count('ExecuteUpdateAsync')==1 and 'ExecuteDelete' not in es_code and '.Remove(' not in es_code and 'ProgressMarks.Add' not in es_code and 'new ProgressMark' not in es_code and 'ShorteningOperations' not in es_code  # 追加は各1経路・実績と承認操作は書かない・削除なし
assert 'clock.GetUtcNow()' in es_code and 'TimeProvider clock' in es_code  # 時刻はTimeProviderだけ
es_audit_args=es_code.split('new Audit {')[1].split('}')[0]
assert es_code.count('new Audit {')==1 and 'Action = SavedAction, EntityId = eventId' in es_audit_args and all(w not in es_audit_args for w in ('partId','input','Prep','Duration','Allow','stamp','operation','Name','Email'))  # Auditsへ部品・秒数・短縮可否・操作番号を渡さない
assert 'SavedAction = "ProgressEstimateSaved"' in es_code and 'ProgressEstimateService.SavedAction' in (web/'Runtime/EventAuditReader.cs').read_text()  # 監査ログの表示名
for source in (es_code, es_endpoint_code):
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source and 'Stopwatch' not in source  # 時刻をTimeProvider以外から取らない
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ内容を出さない
    assert 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source and 'BusinessNotification' not in source  # 生SQL・通知を持たない
    assert '.Email' not in source.replace('u.EmailConfirmed','') and 'DisplayName' not in source and 'EventReceptions' not in source and 'EventAnswers' not in source  # 参加者名・メール・受付・回答を扱わない
assert 'migrationBuilder' not in es_service+es_endpoints  # このPRはmigrationを持たない（Sem.Storageは変更しない）
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='ProgressEstimateService.cs': continue
    text=source_file.read_text()
    writes_estimates=source_file.name=='ProgressShorteningService.cs'  # 承認サービス（WP20 PR④）は見積へ反映できるが、短縮方針は書けない
    for forbidden in (() if writes_estimates else ('ProgressEstimates.Add','ProgressEstimates.Remove','ProgressEstimates.Update')) + (() if writes_estimates or source_file.name=='ShorteningCalculator.cs' else ('new ProgressEstimate',)) + ('EventShorteningPolicies.Add','EventShorteningPolicies.Remove','EventShorteningPolicies.Update','new EventShorteningPolicy'):
        assert forbidden not in text, (source_file, forbidden)  # ProgressEstimatesを書く経路は見積・承認サービスだけ（短縮計算は保存しないコピーを作るだけ）・EventShorteningPoliciesを書く経路は見積サービスだけ
assert all((root/('tests/Sem.Progress.Checks/'+n)).exists() for n in ('EstimateChecks.cs','EstimateConcurrencyChecks.cs','EstimateLimitChecks.cs')) and all(n in (root/'tests/Sem.Progress.Checks/Program.cs').read_text() for n in ('EstimateChecks.RunAsync','EstimateConcurrencyChecks.RunAsync','EstimateLimitChecks.RunAsync')) and 'progress/estimates' in (root/'docs/ui/EVENT-PROGRESS-CONNECTION.ja.md').read_text()  # 検査・文書が追随している
# 短縮案（GET管理者投影のproposal）と承認API（WP20 PR④）。POST1本・管理者（全体／担当）だけ・実認証モード（MapSemProgress経由）だけ・BEGIN IMMEDIATE・冪等（sha:）・条件付き更新と行数確認・
# 承認はサーバーで短縮案を再計算し（クライアントの削減量は受け取らない）、削る枠をProgressEstimatesへ反映（曲は準備PrepSecondsの明示秒、進行はDurationSeconds。曲のDurationSecondsは書かない）。
# 短縮方針（EventShorteningPolicies）・当初計画（PlanJson）・実績（ProgressMarks）・ProgressOperationsは書かない。ShorteningOperations（Kind=Approve）を書く経路は承認サービスだけ・Auditsに内容なし。Sem.Storageは変更しない。
sh_service=(web/'Runtime/ProgressShorteningService.cs').read_text()
sh_endpoints=(web/'Runtime/ProgressShorteningEndpoints.cs').read_text()
sh_calc=(web/'Core/ShorteningCalculator.cs').read_text()
sh_code=pg_strip(sh_service); sh_endpoint_code=pg_strip(sh_endpoints); sh_calc_code=pg_strip(sh_calc)
assert 'app.MapSemProgressShortening()' in pg_endpoint_code and 'AddSemProgressShortening()' in pg_endpoint_code and 'Progress' not in program  # 既存の登録（AddSemProgress／MapSemProgress）に載り、demoと製品Program.csには現れない
assert sh_endpoint_code.count('MapPost(')==1 and sh_endpoint_code.count('MapGet(')==0 and sh_endpoint_code.count('RequireRateLimiting(')==1 and 'Route = "/api/ui/events/{id}/progress/shortening/approve"' in sh_endpoint_code and all(x not in sh_endpoint_code for x in ('MapPut','MapDelete','MapPatch'))  # POST1本だけ
assert 'JsonPostBoundary.ReadAsync' in sh_endpoint_code and 'ProfileEditEndpoints.Session' in sh_endpoint_code and sh_endpoint_code.count('"no-store"')==1 and 'BodyLimit = 1024' in sh_endpoint_code and 'UserPermitLimit { get; set; } = 10' in sh_endpoint_code and 'IpPermitLimit { get; set; } = 120' in sh_endpoint_code and 'StatusCodes.Status429TooManyRequests' in sh_endpoint_code and '"progress-shortening:"' in sh_endpoint_code and 'Request.Host' not in sh_endpoint_code  # 本文1KiB・流量（ユーザー別10回/分・IP別120回/分）
assert sh_endpoint_code.index('AuthorizeAsync')<sh_endpoint_code.index('"operationId"')<sh_endpoint_code.index('ApproveAsync') and 'string[] names = ["operationId", "expectedVersion", "proposalToken"]' in sh_endpoint_code and 'map.Count != names.Length' in sh_endpoint_code  # 権限確認→入力検査→承認。入力は3項目だけ（時刻・削減量の項目は400 body）
assert 'u.Enabled' in sh_code and 'u.EmailConfirmed' in sh_code and 'u.SecurityStamp == s.Stamp' in sh_code and 'RevokedAuthSessions' in sh_code and 'u.IsAdmin' in sh_code and 'x.Admins' in sh_code and 'x.UserId == s.UserId' in sh_code and 'ClaimTypes' not in sh_code and 'IsInRole' not in sh_code  # 管理権限はDBで毎回確認
assert 'BeginTransaction(deferred: false)' in sh_code and 'RollbackAsync' in sh_code and 'SaveChangesAsync(ct) != expectedWrites' in sh_code and 'x.RowVersion == expectedVersion' in sh_code and 'ExecuteUpdateAsync' in sh_code and 'updated != 1' in sh_code  # BEGIN IMMEDIATE・条件付きUPDATEと行数確認
assert sh_code.index('AuthorizeCoreAsync(s, eventId, ct)')<sh_code.index('previous is not null')<sh_code.index('Abort(new(ProgressShorteningStatus.Invalid))')<sh_code.index('Conflict("notEventDay")')<sh_code.index('Conflict("versionChanged", current)')<sh_code.index('ShorteningCalculator.Build(')<sh_code.index('Conflict("proposalChanged")')<sh_code.index('Conflict("noCuts")')<sh_code.index('db.EventProgressStates.Add(')<sh_code.index('db.ProgressEstimates.Add(')<sh_code.index('db.ShorteningOperations.Add(')<sh_code.index('db.Audits.Add(')<sh_code.index('SaveChangesAsync(ct) != expectedWrites')  # 権限→冪等→422→期間→版→再計算→token→削る枠→状態→見積→承認操作→監査→保存（同じトランザクション）
assert 'KeyPrefix = "sha:"' in sh_code and 'KindApprove = "Approve"' in sh_code and 'ProgressPlanSource.LoadAsync' in sh_code and 'PlanJson = plan.Serialize()' in sh_code and 'RowVersion = nextVersion' in sh_code and sh_code.count('PlanJson')==1 and 'x.Scope == "Live"' in sh_code and 'StringComparison.Ordinal' in sh_code  # 冪等キー・初回に当初計画を凍結して版1・既存のPlanJsonは書かない・方針はLiveを読むだけ
assert 'estimate.PrepSeconds = cut.AfterSeconds' in sh_code and 'estimate.DurationSeconds = cut.AfterSeconds' in sh_code and 'if (prep)' in sh_code and 'DurationSeconds = ' not in sh_code.replace('estimate.DurationSeconds = cut.AfterSeconds','')  # 曲は準備の明示秒、進行は所要時間だけ（曲の演奏は書かない）
assert sh_code.count('db.EventProgressStates.Add(')==1 and sh_code.count('db.ProgressEstimates.Add(')==1 and sh_code.count('db.ShorteningOperations.Add(')==1 and sh_code.count('ExecuteUpdateAsync')==1 and 'ExecuteDelete' not in sh_code and '.Remove(' not in sh_code and 'ProgressMarks.Add' not in sh_code and 'new ProgressMark' not in sh_code and 'ProgressOperations' not in sh_code and 'EventShorteningPolicies.Add' not in sh_code and 'new EventShorteningPolicy' not in sh_code and 'AllowPrep' not in sh_code and 'AllowDuration' not in sh_code and 'BusinessNotification' not in sh_code  # 追加は各1経路・実績／見積操作記録／短縮方針は書かない・削除なし
assert 'clock.GetUtcNow()' in sh_code and 'TimeProvider clock' in sh_code  # 時刻はTimeProviderだけ
sh_audit_args=sh_code.split('new Audit {')[1].split('}')[0]
assert sh_code.count('new Audit {')==1 and 'Action = ApprovedAction, EntityId = eventId' in sh_audit_args and all(w not in sh_audit_args for w in ('partId','cut','proposal','Token','token','stamp','operation','Name','Email'))  # Auditsへ部品・秒数・token・操作番号を渡さない
assert 'ApprovedAction = "ShorteningApproved"' in sh_code and 'ProgressShorteningService.ApprovedAction' in (web/'Runtime/EventAuditReader.cs').read_text()  # 監査ログの表示名
# 短縮の計算：曲は準備だけ（AllowPrep）・進行は所要時間だけ（AllowDuration）・開場と記録済みの行は対象外・保存しない純粋計算
assert 'song ? policy.AllowPrep : policy.AllowDuration' in sh_calc_code and 'if (song) edit.PrepSeconds = seconds; else edit.DurationSeconds = seconds;' in sh_calc_code and 'row.Plan.Kind == "Opening"' in sh_calc_code and 'p.Actual is not null' in sh_calc_code and 'SHA256.HashData' in sh_calc_code and 'EventShorteningPolicy' in sh_calc_code and 'DbContext' not in sh_calc_code and 'SaveChanges' not in sh_calc_code
assert 'ShorteningCalculator.Build(' in pg_reader_code and 'proposal' not in pg_common_code and '"proposal"' not in pg_common_code and 'common["proposal"]' in pg_endpoint_code.split('if (b.Manager is { } m)')[1]  # proposal は管理者投影の中だけ（参加者投影には出さない）
for source in (sh_code, sh_endpoint_code, sh_calc_code):
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source and 'Stopwatch' not in source  # 時刻をTimeProvider以外から取らない
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ内容を出さない
    assert 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source and 'BusinessNotification' not in source  # 生SQL・通知を持たない
    assert '.Email' not in source.replace('u.EmailConfirmed','') and 'DisplayName' not in source and 'EventReceptions' not in source and 'EventAnswers' not in source  # 参加者名・メール・受付・回答を扱わない
assert 'migrationBuilder' not in sh_service+sh_endpoints+sh_calc  # このPRはmigrationを持たない（Sem.Storageは変更しない）
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='ProgressShorteningService.cs': continue
    assert 'ShorteningOperations.Add' not in source_file.read_text() and 'new ShorteningOperation' not in source_file.read_text() and 'ShorteningOperations.Update' not in source_file.read_text(), source_file  # ShorteningOperationsを書く経路は承認サービスだけ
assert all((root/('tests/Sem.Progress.Checks/'+n)).exists() for n in ('ShorteningChecks.cs','ShorteningConcurrencyChecks.cs','ShorteningLimitChecks.cs')) and all(n in (root/'tests/Sem.Progress.Checks/Program.cs').read_text() for n in ('ShorteningChecks.RunAsync','ShorteningConcurrencyChecks.RunAsync','ShorteningLimitChecks.RunAsync')) and 'shortening/approve' in (root/'docs/ui/EVENT-PROGRESS-CONNECTION.ja.md').read_text()  # 検査・文書が追随している
# 当初計画の保護（WP20 PR⑤）。進行状態（EventProgressStates）の行がある後は、タイムテーブル保存と概要の開始・開場の変更を409 progressStartedで拒否する。
# 判定は同じBEGIN IMMEDIATEトランザクション内・冪等の再送の照合より後・版の照合より先。読むだけ（EventProgressStatesへ書かない）で、Sem.Storageは変更しない。
tt_service=(web/'Runtime/EventTimetableEditService.cs').read_text()
ov_service=(web/'Runtime/EventOverviewEditService.cs').read_text()
assert 'EventProgressStates.AsNoTracking().AnyAsync' in tt_service and 'Conflict("progressStarted")' in tt_service
assert tt_service.index('previous.Count > 0')<tt_service.index('Conflict("progressStarted")')<tt_service.index('Conflict("timetableVersion", currentVersion)')  # 冪等の再送より後・版の照合より先
assert 'EventProgressStates.AsNoTracking().AnyAsync' in ov_service and 'Code: "progressStarted"' in ov_service
assert ov_service.index('SameContent(e, input) && themeSame')<ov_service.index('Code: "progressStarted"')<ov_service.index('if (versionMismatch) throw')  # 同上（概要は開始・開場を変える保存だけ）
assert 'SameInstant(e.ScheduledDate, input.ScheduledDate) && SameInstant(e.OpensAt, input.OpensAt)' in ov_service  # 開始・開場を変えない保存は拒否しない
for guarded in (tt_service, ov_service):
    assert 'EventProgressStates.Add' not in guarded and 'EventProgressStates.Remove' not in guarded and 'ExecuteDelete' not in guarded.split('EventProgressStates')[1][:200]  # 読むだけ
assert 'progressStarted' in (web/'Runtime/EventTimetableEditEndpoints.cs').read_text() and 'progressStarted' in (web/'Runtime/EventOverviewEditEndpoints.cs').read_text()
assert 'ProtectChecks.RunAsync' in (root/'tests/Sem.Progress.Checks/Program.cs').read_text() and (root/'tests/Sem.Progress.Checks/ProtectChecks.cs').exists() and 'progressStarted' in (root/'docs/ui/EVENT-PROGRESS-CONNECTION.ja.md').read_text()  # 検査・文書が追随している
# WP20 PR⑥：当日進行の参加者表示UI（ProductUI/event-view.js の pg* 部）。UIだけの変更（サーバー・保存モデル・Program.cs・wwwroot・Fixtureは変更しない）。送信先は進行GET（progress）の1か所だけで、読取専用。
pg_all=view.split('// ---- 当日進行の参加者表示・管理者表示（WP20 PR⑥・PR⑦）',1)[1].split('// ---- 本人の「自分のチェックインQR」（WP19 PR⑥）',1)[0]
# 当日見積（PR⑨）の節は別ブロックで検査する。PR⑥〜⑧の検査（読取専用・記録の1本だけ等）は、その節を除いた部分に対して行う。
pg_tail='// ---- 当日見積・短縮可否（WP20 PR⑨）'+pg_all.split('// ---- 当日見積・短縮可否（WP20 PR⑨）',1)[1]
# 短縮案の承認（PR⑩）の節も別ブロックで検査する（PR⑨の節の次に置く）。
pg_apr='// ---- 短縮案の承認（WP20 PR⑩）'+pg_tail.split('// ---- 短縮案の承認（WP20 PR⑩）',1)[1]
pg_est=pg_tail.replace(pg_apr,'')
pg_all=pg_all.replace(pg_tail,'')
# 実績の記録（PR⑧）の節は別ブロックで検査する。PR⑥・PR⑦の読取専用の検査は、その節を除いた部分に対して行う（読取部のPOSTなし・storageなし等は変えない）。
pg_rec=pg_all.split('// ---- 実績の記録（WP20 PR⑧）',1)[1].split(' // カウントダウンは1秒ごと',1)[0]
pg_ui=pg_all.replace('// ---- 実績の記録（WP20 PR⑧）'+pg_rec,'')
assert pg_ui.count("+'/progress'")==1 and pg_ui.count('fetch(')==1 and "'/api/ui/events/'+encodeURIComponent(id)+'/progress'" in pg_ui and 'overviewSend(' not in pg_ui and 'method:' not in pg_ui and "'POST'" not in pg_ui and '/progress/' not in pg_ui and 'FormData' not in pg_ui and 'sendBeacon' not in pg_ui  # 送信先は進行GETの1か所だけ（記録・見積・短縮案の承認は呼ばない）
for forbidden in ('localStorage','sessionStorage','console.','document.cookie','window.history','history.push','history.replace','location.href','innerText','insertAdjacentHTML','outerHTML','document.write','eval(','new Function',"createElement('a')",'（模擬）','デモ','ReadyLead','FixedAt','予定固定','data-actual','data-estimate','dataset.token',"setAttribute('data-token",'data-proposal','data-operation','new Date()','Math.random'):
    assert forbidden not in pg_ui, forbidden  # 端末ストレージ・console・URL・DOM属性へ残さない／HTMLは esc 済みの文字列だけ／模擬要素・管理者の操作・短縮案のトークンを持たない／端末時計は Date.now だけ
assert pg_ui.count('innerHTML')==2 and pg_ui.count('esc(')>=20 and 'pane.innerHTML=html' in pg_ui and 'pane.innerHTML=h;' in pg_ui  # 動的な値はすべて esc を通してから innerHTML へ（参加者表示と管理者表示の2か所だけ）
assert "'data-ops-tab':'progress'" in pg_ui and "'data-ops-pane':'progress'" in pg_ui and "'進行状況'" in pg_ui and 'nav.insertBefore(tab,nav.querySelector(\'[data-ops-tab="messages"]\'));layout.after(pane)' in pg_ui and "role:'tabpanel'" in pg_ui and "'aria-controls':prefix+'-progress-panel'" in pg_ui  # mockと同じ data-ops-tab／data-ops-pane（チェックインの後ろへタブ、同じ位置へパネル）
assert 'const pgShown=c=>c.data?c.data.eventDay===true:c.error;' in pg_ui and "if(!ckKeys(b,b.view==='manager'?PG_ALL:PG_BASE)" in pg_ui and "ckKeys(b,'eventDay,serverNow,view')" in pg_ui and 'h.behind!==h.deltaMs>0' in pg_ui and 'Number.isSafeInteger(h.deltaMs)' in pg_ui and "return d?{status:200,data:d" in pg_ui and 'if(r.status===200){c.data=r.data;c.offset=r.offset;c.error=false;}else c.error=true;' in pg_ui  # eventDay:true のときだけタブ。応答は厳格に検証し、形式違いの200は失敗扱い
assert "r.status===401){const o=c.options;pgReset();o.unauthorized?.();return;}" in pg_ui and "r.status===403||r.status===404){c.gone=true;" in pg_ui  # 401は再ログイン。403／404は何も出さずタブごと取り除く
failed=pg_ui.split('if(!d){pane.append(',1)[1].split('return;}',1)[0]
assert '進行を読み込めませんでした。' in failed and "'再読み込み'" in pg_ui and 'オンスケ' not in failed and 'ビハインド' not in failed and 'イベントが終了しました' not in failed and 'participant-progress' not in failed  # 読込み失敗では成功・終了・オンスケを出さず、読み込めなかったことと再読み込みだけ
assert '最新の進行に更新できませんでした。表示は最後に取得できた内容です。オンスケや終了とは限りません。' in pg_ui  # 取得済みの後の失敗は最後の表示を保ち、更新できない旨を添える
assert 'Math.abs(pgDay(Date.parse(v.scheduledDate))-pgDay(Date.now()))<=1' in pg_ui and 'Math.floor((ms+32400000)/86400000)' in pg_ui  # クライアント日付（JST）の前後1日以内のときだけ取得する
assert 'document.hidden' in pg_ui.split('function pgBusy(c){',1)[1].split('}\n',1)[0] and "document.querySelector('#dialog')?.open" in pg_ui and 'overviewScope!==null||overviewSave.busy' in pg_ui and 'c.editing' in pg_ui and 'const pgEvery=c=>c.manage||c.data?.view===\'manager\'?5000:10000;' in pg_ui and 'Date.now()-c.at>=pgEvery(c)' in pg_ui  # 取得は表示中だけ・モーダル／送信中／編集中は保留・間隔は参加者10秒以上・管理者5秒以上（WP18の再描画に乗せる）
assert pg_ui.count('setInterval(')==1 and ',1000);' in pg_ui and 'pgLoad' not in pg_ui.split('setInterval(',1)[1].split(',1000);',1)[0] and 'document.hidden' in pg_ui.split('setInterval(',1)[1].split(',1000);',1)[0]  # 独自のタイマーは1秒ごとの文言更新だけ（取得しない。非表示中は止める）
assert 'const pgRemain=c=>c.data.current.target-(Date.now()+c.offset);' in pg_ui and 'offset:d.serverNow-Math.round((t0+t1)/2)' in pg_ui and "if(ms===0)return '切替予定時刻です';" in pg_ui and "ms<60000?'あと'+Math.ceil(ms/1000)+'秒':'あと'+Math.ceil(ms/60000)+'分'" in pg_ui and "'分'+String(s%60).padStart(2,'0')+'秒')+'遅れ中'" in pg_ui  # serverNow と送受信の中点でずれを補正し、文言は固定mock（time-comparison.js）と同じ規則。状態は端末時計では進めない
assert 'pgReset();nxReset();commentEditor=null' in view and "window.addEventListener('pagehide',()=>pgReset());" in pg_ui and 'ck=null' not in pg_ui and 'cks=ckSnap()||pgSnap()||nxSnap()' in view and 'ckMount(v,options,editingOverview,cks);pgMount(v,options,editingOverview,cks);nxMount(v,options,editingOverview,cks);' in view  # 利用者変更・画面離脱で捨てる。チェックインの後に載せる
assert 'function ckShow(' not in view and 'opsKeys(app)' not in view.split('function ckBuild(v,app){',1)[1].split('async function ckLoad(){',1)[0] and "app.querySelector('[data-event-tab=\"checkin\"]')?.getAttribute('aria-selected')==='true'" in ck_ui and "c.active=b.dataset.eventTab==='checkin'" in ck_ui  # T55：チェックインのタブは無く、名簿（参加者）のタブが選ばれている間だけ受付一覧を取る（選択の復元を含む）
assert view.index("if(status===409&&body?.code==='progressStarted')return{text:'当日進行が始まっているため、開始日時・開場日時は変更できません。この2つを元に戻すと、他の項目は保存できます。下書きは保持しています。'};")<view.index("if(status===409&&body&&typeof body.currentVersion==='number')return{text:'概要または配色が")  # 概要の409 progressStarted は currentVersion の分岐より先に専用文言
assert view.index("if(status===409&&body?.code==='progressStarted')return{text:'当日進行が始まっているため、タイムテーブルは変更できません。下書きは保持していますが、保存はできません。'};")<view.index("if(status===409&&body?.code==='operationId'){ttSave.op=null;")  # タイムテーブルの409 progressStarted も専用文言（「保存できたか確認できません」にしない）
# WP20 PR⑦：当日進行の管理者表示UI（pg*部の管理者表示）。UIだけの変更で、表示は読取専用（記録はPR⑧・当日見積はPR⑨・短縮案の承認はPR⑩の節で接続）。送信先は引き続き進行GET1か所だけ・POSTなし（上のブロックが検査）。
pg_admin=pg_ui.split('function pgParseManager(b){',1)[1].split('async function pgRead(',1)[0]
admin_paint=pg_ui.split('function pgPaintAdmin(c){',1)[1].split(' // カウントダウンは1秒ごと',1)[0]
assert "if(d.view==='manager'&&c.persp==='manager'){pgPaintAdmin(c);" in pg_ui and "persp:'participant'" in pg_ui and 'pgPerspective' not in pg_ui and 'data-progress-view' not in pg_ui and "'進行管理'" in pg_ui and "data-ops-tab':'progress-admin'" in pg_ui and "data?.view==='manager'&&!!c.tab" in pg_ui  # 管理者表示は応答が view:"manager" のときだけ。管理者には「当日進行」「当日進行（管理）」の2つのタブを出し、切替ボタンはない（選択はメモリだけ）。参加者の応答には管理のタブも管理者表示も出さない
assert "ckKeys(b,b.view==='manager'?PG_ALL:PG_BASE)" in pg_ui and all(x in pg_ui for x in ('PG_ROW=','PG_PT=','PG_PROP=','PG_CUT=','p.point!==names[i]','q.absorbedSeconds+q.remainingSeconds!==q.delaySeconds','c.afterSeconds>=c.beforeSeconds','/^[0-9a-f]{64}$/.test(q.token)',"admin.rows.find(r=>r.status!=='done')?.partId!==current.partId"))  # 管理者の項目も厳格に検証（キー集合・点の順序・合計の整合・トークン形式・現在の行と次の操作の一致）
assert pg_ui.count('.token')==3 and pg_admin.split('const q=b.proposal;',1)[1].count('token:q.token')==1 and 'token' not in admin_paint  # トークンは形式の検証後にメモリの投影へ置き（承認の送信にだけ使う。PR⑩）、描画（DOM・属性）・URL・storage・consoleへ出さない
for need in ('pgAprHtml(c,esc)','data-progress-estimate="\'+esc(r.partId)+\'"\'+(estOff?\' disabled title="\'+esc(estOff)+\'"\':\'\')+\'>当日見積</button>','短縮できる未開始の許可枠がありません。','現在は短縮が必要な遅れがありません。','監査ログはイベント詳細の「監査」で確認できます。','当日タイムテーブル','巻き・バッファ短縮の最新提案','class="time initial-plan"','data-comparison-part','current-part-alert'):
    assert need in admin_paint, need  # mockの骨格・文言どおり。承認ボタンの描画は pgAprHtml（PR⑩の節）。入口の当日見積は estimable な行だけ・無効条件のときだけ disabled
assert admin_paint.count('onclick')==3 and admin_paint.count('ontoggle')==0 and 'show-progress-plan' in admin_paint and 'rb.onclick=()=>pgRecord(c)' in admin_paint and 'ab.onclick=()=>pgApprove(c)' in admin_paint and 'pgRecHtml(c,esc)' in admin_paint and 'data-progress-estimate]' not in admin_paint  # ボタンに処理を付けるのは開閉・記録（PR⑧）・承認（PR⑩）と監査の開閉だけ（見積の入口は pgEstBind で結ぶ）
assert "ms<60000?'low':ms<300000?'medium':'high'" in pg_ui and "const pgSeverity=ms=>ms<=0?'none'" in pg_ui and 'now>p.latest)delta=Math.max(delta,now-p.original)' in pg_ui and 'Date.now()+c.offset' in pg_ui and 'p.actual===null' in pg_ui  # 遅延段階は mock（progress-emphasis.js）と同じ。実績は作らず、サーバー値と serverNow 補正の時計だけで数える
assert 'pgLoad' not in admin_paint and 'c.persp' not in pg_ui.split('function pgBusy(c){',1)[1].split('}\n',1)[0]  # 描画は取得しない。取得の保留は PR⑥ のまま
# WP20 PR⑧：実績の記録UI（pg*部の記録）。UIだけの変更（サーバー・保存モデル・Program.cs・wwwroot・Fixtureは変更しない）。送信先は POST /api/ui/events/{id}/progress/records の1か所だけ。
assert pg_rec.count("overviewSend(")==1 and "overviewSend(c.eventId,q.body,'progress/records',{})" in pg_rec and pg_rec.count('fetch(')==0 and pg_rec.count("'progress/")==1 and 'sendBeacon' not in pg_rec and 'FormData' not in pg_rec  # POSTは記録の1本だけ（CSRFは既存の overviewSend）。当日見積・承認の送信先を持たない
assert "JSON.stringify({operationId:op,expectedVersion:c.data.version,partId:n.partId,point:n.point})" in pg_rec and all(x not in pg_rec for x in ('serverNow','Date.now()','new Date','recordedAt','toISOString','prepSeconds','durationSeconds','proposalToken','shorten'))  # 送る項目は4つだけ。時刻は送らない（サーバー時刻）
assert 'PG_REC_409' in pg_rec and all(x in pg_rec for x in ('versionChanged:','stateChanged:','timeReversed:','notEventDay:','operationId:')) and all(str(n)+':' in pg_rec.split('const PG_REC_FAIL={',1)[1].split('};',1)[0] for n in (400,403,404,422,429))  # 409の各code・主な失敗は個別の日本語
assert "ckKeys(b,'marks,operationId,replayed,version')||b.operationId!==q.op" in pg_rec and 'b.marks.length>2' in pg_rec and 'out.some(m=>m.partId===q.partId&&m.point===q.point)' in pg_rec  # 応答は厳格に検証（キー集合・操作番号の一致・marks）。形式違いの200は成功にしない
assert "if(pg!==c||c.rec.busy||c.persp!=='manager'||c.data?.view!=='manager'||pgRecBlocked(c))return;" in pg_rec and 'r.busy=true;pgPaint(c);' in pg_rec and "if(c.editing||overviewScope!==null)return '編集中は記録できません。';" in pg_rec  # 二重クリック・参加者表示・編集中・他のモーダル中は送らない
assert 'if(!r.req){' in pg_rec and 'r.req=null' in pg_rec and pg_rec.count('crypto.randomUUID()')==1 and '結果を確認する' in pg_rec and '同じ操作番号で再送します（二重には記録されません）' in pg_rec  # 操作番号は結果不明の間だけ再利用し、明示した再送だけ（自動再送しない）
assert "toast('時刻を記録しました（'" in pg_rec and 'again()' in pg_rec and 'c.reload=true' in pg_rec and 'c.data=' not in pg_rec  # 成功は検証後だけ表示し、画面の記録は応答のmarksで楽観更新せずGETを取り直す
assert 'c.reload&&pg===c&&!c.gone' in pg_all and '!!c.rec?.busy' in pg_all.split('function pgBusy(c){',1)[1].split('}\n',1)[0]  # 送信中は再取得を保留し、記録後は必ず取り直す
for forbidden in ('localStorage','sessionStorage','console.','document.cookie','window.history','history.push','history.replace','location.href','innerText','insertAdjacentHTML','outerHTML','document.write','eval(','new Function',"createElement('a')",'（模擬）','デモ','dataset.operation','data-operation','data-part','data-point','dataset.part','setAttribute(','Math.random','window.name','URLSearchParams'):
    assert forbidden not in pg_rec, forbidden  # 操作番号・partId・時刻を端末ストレージ・console・URL・DOM属性へ残さない
assert pg_all.count('overviewSend(')==1 and pg_all.count("'progress/records'")==1 and 'progress/estimates' not in pg_all and 'shortening/approve' not in pg_all and "(r.estimable?'<button type=\"button\" data-progress-estimate=" in pg_all  # PR⑥〜⑧の部分に見積・承認の送信先はない（見積はPR⑨・承認はPR⑩の節だけ）
# WP20 PR⑨：当日見積モーダルUI（pg*部の見積）。UIだけの変更（サーバー・保存モデル・Program.cs・wwwroot・Fixtureは変更しない）。送信先は POST /api/ui/events/{id}/progress/estimates の1か所だけ。
assert pg_est.count('overviewSend(')==1 and "overviewSend(c.eventId,q.body,'progress/estimates',{})" in pg_est and pg_est.count("'progress/")==1 and pg_est.count('fetch(')==0 and 'sendBeacon' not in pg_est and 'FormData' not in pg_est and 'progress/records' not in pg_est and 'shortening/approve' not in pg_est  # POSTは見積の1本だけ（CSRFは既存の overviewSend）。記録・承認の送信先を持たない
assert "JSON.stringify({operationId:op,expectedVersion:expected,partId:m.partId,prepSeconds:m.song?prep:null,durationSeconds:m.song?null:dur,shorten:{allow:f.allow,minSeconds:min}})" in pg_est and "expected=m.ctx.data.version" in pg_est and all(x not in pg_est for x in ('serverNow','Date.now()','new Date','recordedAt','toISOString','proposalToken','token'))  # 送る項目は6つだけ（曲は durationSeconds=null・進行は prepSeconds=null）。expectedVersion は表示中のGETの版。時刻・短縮案のトークンは送らない
assert "readonly:''" in pg_est and "m.song?prep:null" in pg_est and "else if(known!==null&&min>known)errs.min=PE_MSG.over" in pg_est and 'ttParse(' in pg_est and "'演奏時間は短縮不可（時間を確保）'" in pg_est and "'当日見積を保存'" in pg_est and "'準備を短縮可'" in pg_est and "'所要時間を短縮可'" in pg_est  # 曲の演奏時間は readonly で送らない／最短は見積以下を送る前に検査／mockの文言（演奏時間は短縮不可・当日見積を保存）
assert 'r.estimable?' in pg_all and "if(!row||!row.estimable)return;" in pg_est and 'estimable:r.estimable,prepInput:r.prepInput' in pg_all  # 入口は estimable な行だけ（応答の検証を通った値）
assert "ckKeys(b,'operationId,replayed,version')&&b.operationId===q.op&&typeof b.replayed==='boolean'&&b.version===q.expected+1" in pg_est and "res.status===200&&pgEstParse(b,q)" in pg_est  # 応答は厳格に検証（キー集合・操作番号・版）。形式違いの200は成功にしない
assert all(x in pg_est for x in ('PE_STALE','versionChanged:','partChanged:','partLocked:','notEventDay:')) and all(str(n)+':' in pg_est.split('const PE_FAIL={',1)[1].split('};',1)[0] for n in (403,429)) and 'res.status===404||res.status===422' in pg_est and 'res.status===401' in pg_est and "res.status===503?'サーバーが一時的に利用できません。'" in pg_est and "const PE_BAD={prepSeconds:'prep',durationSeconds:'duration',minSeconds:'min'}" in pg_est and "b.code==='range'" in pg_est  # 409の各code・400の項目別／全体・401／403／404／422／429／503は個別の日本語
assert "const m=peModal;if(!m||m.busy)return;" in pg_est and 'm.busy=true;pgEstFill(m);' in pg_est and 'if(!m.req){' in pg_est and pg_est.count('crypto.randomUUID()')==1 and 'm.req=null' in pg_est and 'm.unknown=true' in pg_est and '結果を確認して再送する' in pg_est and 'again()' in pg_est and 'c.reload=true' in pg_est and 'c.data=' not in pg_est  # 二重送信なし・操作番号は結果不明の間だけ再利用し明示した再送だけ・成功も409も最新をGETで取り直す（応答で楽観更新しない）
assert "if(pg!==c||peModal||!d||d.open||c.persp!=='manager'||c.data?.view!=='manager'||pgEstOff(c))return;" in pg_est and "return '編集中は当日見積を変更できません。'" in pg_est and 'peModal?.busy' in pg_all.split('function pgBusy(c){',1)[1].split('}\n',1)[0] and 'peModal?.busy' in view.split('createBusy:',1)[1].split(',commentSubmit',1)[0] and 'peModal?.busy' in view.split('editing:()=>',1)[1].split(',createValid',1)[0]  # 編集中・他のモーダル中・参加者表示は開かない。送信中は再取得を保留し、閉じられない（Esc・×・外側クリック）
assert 'progressEstimateSubmit:pgEstSubmit,closeProgressEstimate:pgEstClose' in view and 'dialog.dataset.progressEstimate){window.SemEventView.progressEstimateSubmit();return;}' in adapter and 'window.SemEventView.closeProgressEstimate();delete dialog.dataset.progressEstimate;' in adapter and 'pgEstClose();if(pg){' in pg_all  # 既存のダイアログ（#dialog）の送信・閉じる処理へ接続し、画面離脱・利用者変更で閉じる
for forbidden in ('localStorage','sessionStorage','console.','document.cookie','window.history','history.push','history.replace','location.href','innerText','insertAdjacentHTML','outerHTML','innerHTML','document.write','eval(','new Function',"createElement('a')",'（模擬）','デモ','ReadyLead','FixedAt','予定固定','dataset.operation','data-operation','data-part','data-point','dataset.part','Math.random','window.name','URLSearchParams'):
    assert forbidden not in pg_est, forbidden  # 入力値・操作番号・partIdを端末ストレージ・console・URL・DOM属性へ残さない／HTMLは文字列で組まず textContent・value だけ／模擬要素なし
assert 'pgEstBind(c);' in pg_all and pg_all.count('overviewSend(')==1 and pg_all.count("'progress/records'")==1  # 見積の入口は描画のたびに結び直す。PR⑧の記録は1本のまま
assert '## PR⑨：当日見積UI（UI接続）' in (root/'docs/ui/EVENT-PROGRESS-CONNECTION.ja.md').read_text() and '## 当日進行の当日見積（WP20 PR⑨）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and (root/'scripts/progress-estimate-browser.cjs').exists() and 'progress-estimate-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text()  # 検査・文書が追随している
# WP20 PR⑩：短縮案の承認UI（pg*部の承認）。UIだけの変更（サーバー・保存モデル・Program.cs・wwwroot・Fixtureは変更しない）。送信先は POST /api/ui/events/{id}/progress/shortening/approve の1か所だけ。
assert pg_apr.count('overviewSend(')==1 and "overviewSend(c.eventId,q.body,'progress/shortening/approve',{})" in pg_apr and pg_apr.count("'progress/")==1 and pg_apr.count('fetch(')==0 and 'sendBeacon' not in pg_apr and 'FormData' not in pg_apr and 'progress/records' not in pg_apr and 'progress/estimates' not in pg_apr  # POSTは承認の1本だけ（CSRFは既存の overviewSend）。記録・見積の送信先を持たない
assert "JSON.stringify({operationId:op,expectedVersion:expected,proposalToken:q.token})" in pg_apr and "expected=c.data.version" in pg_apr and "const q=a.proposal;if(!q.cuts.length)return;" in pg_apr and all(x not in pg_apr for x in ('serverNow','Date.now()','new Date','recordedAt','toISOString','prepSeconds','durationSeconds','shorten:','beforeSeconds:','afterSeconds:'))  # 送る項目は3つだけ（表示中の投影のトークンと版をそのまま。削減量・時刻は送らない。cutsが無いときは送らない）
assert "ckKeys(b,'cuts,operationId,remainingSeconds,replayed,version')" in pg_apr and "b.operationId!==q.op" in pg_apr and "b.version!==q.expected+1" in pg_apr and 'b.cuts.length!==q.cuts' in pg_apr and "['prep','duration'].includes(x.field)" in pg_apr and "res.status===200&&pgAprParse(b,q)" in pg_apr  # 応答は厳格に検証（キー集合・操作番号・版・cuts の数と形・field は prep／duration だけ）。形式違いの200は成功にしない
assert all(x in pg_apr for x in ('PA_409','proposalChanged:','noCuts:','versionChanged:','notEventDay:','progressStarted:','operationId:')) and all(str(n)+':' in pg_apr.split('const PA_FAIL={',1)[1].split('};',1)[0] for n in (400,403,404,422,429)) and 'res.status===401' in pg_apr and "res.status===503?'サーバーが一時的に利用できません。'" in pg_apr and "if(b.code!=='operationId')again();" in pg_apr and 'res.status===404||res.status===422' in pg_apr  # 409の各code・主な失敗は個別の日本語。401は再ログイン。409は最新を取り直し（自動再送しない）
assert "if(pg!==c||c.apr.busy||c.rec.busy||c.persp!=='manager'||c.data?.view!=='manager'||pgRecBlocked(c))return;" in pg_apr and 'r.busy=true;pgPaint(c);' in pg_apr and "'編集中は承認できません。'" in pg_apr and "if(c.apr?.busy)return '短縮案を承認しています。';" in pg_all  # 二重クリック・参加者表示・編集中・他のモーダル中は送らない
assert 'if(!r.req){' in pg_apr and pg_apr.count('crypto.randomUUID()')==1 and 'r.req=null' in pg_apr and 'r.unknown=true' in pg_apr and "'結果を確認する'" in pg_apr and '同じ操作番号で再送します（二重には承認されません）' in pg_apr  # 操作番号は結果不明の間だけ再利用し、明示した再送だけ（自動再送しない）
assert "toast('表示中の短縮提案を当日見積へ反映しました')" in pg_apr and 'again()' in pg_apr and 'c.reload=true' in pg_apr and 'c.data=' not in pg_apr  # 成功は検証後だけ表示し、画面は応答で更新せずGETを取り直す
assert '!!c.apr?.busy' in pg_all.split('function pgBusy(c){',1)[1].split('}\n',1)[0] and 'apr:{busy:false,req:null,unknown:false,msg:\'\',err:false}' in pg_all and "if(a.id==='approve-live-buffer')return{sel:'#approve-live-buffer'};" in pg_all  # 送信中は再取得を保留。承認ボタンのフォーカスを再描画後も戻す
assert "reason='承認できる短縮案がありません。'" in pg_apr and "(v.off?' disabled':'')" in pg_apr and 'aria-describedby="approve-status"' in pg_apr and "esc(v.note)" in pg_apr  # cutsが無い（noCuts）ときはボタン無効＋案内。理由・結果はテキストで（HTML組み立ては esc を通す）
for forbidden in ('localStorage','sessionStorage','console.','document.cookie','window.history','history.push','history.replace','location.href','innerText','insertAdjacentHTML','outerHTML','document.write','eval(','new Function',"createElement('a')",'（模擬）','デモ','ReadyLead','FixedAt','予定固定','dataset.operation','data-operation','data-token','data-proposal','data-part','data-point','dataset.part','setAttribute(','Math.random','window.name','URLSearchParams'):
    assert forbidden not in pg_apr, forbidden  # 操作番号・トークン・partIdを端末ストレージ・console・URL・DOM属性へ残さない／模擬要素なし
assert 'pgApprove(c)' in admin_paint and pg_all.count('overviewSend(')==1 and pg_all.count("'progress/records'")==1  # 承認の入口は描画のたびに結び直す。PR⑥〜⑧の部分の書込みは記録の1本のまま
assert '## PR⑩：短縮案の承認UI（UI接続）' in (root/'docs/ui/EVENT-PROGRESS-CONNECTION.ja.md').read_text() and '## 当日進行の短縮案の承認（WP20 PR⑩）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and (root/'scripts/progress-shortening-browser.cjs').exists() and 'progress-shortening-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text()  # 検査・文書が追随している
# タイムテーブル取込のプレビューAPI（WP21 PR①）。実認証モード（MapSemEventTimetable経由）だけ・DBへ書かない・外向き通信なし・ログへ出さない・権限と資格をDBで毎回確認・Program.csに現れない・migrationなし。
imp_service=(web/'Runtime/EventTimetableImportService.cs').read_text()
imp_endpoints=(web/'Runtime/EventTimetableImportEndpoints.cs').read_text()
imp_code=''.join(l for l in (imp_service+imp_endpoints).splitlines(True) if not l.strip().startswith('//'))
assert 'MapSemEventTimetableImport' in tt_endpoints and 'MapSemEventTimetable' in overview_reader and 'EventTimetableImport' not in program and 'MapSemEventTimetableImport' not in program and 'AddScoped<EventTimetableImportService>' in create_endpoints  # 実認証モードだけ。demoと製品Program.csには現れない
assert imp_endpoints.count('MapPost')==2 and imp_endpoints.count('MapGet')==1 and '/api/ui/events/{id}/timetable/import/sheet-preview"' in imp_endpoints and '/api/ui/events/{id}/timetable/import/preview"' in imp_endpoints and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in imp_endpoints
assert 'ProfileEditEndpoints.Session' in imp_endpoints and 'JsonPostBoundary.ReadAsync' in imp_endpoints and 'TryEnter("event-timetable-import:"' in imp_endpoints and 'TimetableImportUserPermitLimit' in imp_endpoints and 'BodyLimit = 2 * 1024 * 1024' in imp_endpoints and 'StatusCodes.Status404NotFound' in imp_endpoints
assert 'TimetableImportUserPermitLimit { get; set; } = 20' in create_endpoints
assert imp_endpoints.index('AuthorizeAsync')<imp_endpoints.index('CheckText')<imp_endpoints.index('PreviewAsync')  # 権限(404)→形式(400)→資格・解析の順
# 公開Spreadsheet URL取込（T42）。外向き通信は EventTimetableSheetFetcher.cs の1か所だけ：docs.google.com固定・IDとgidから組み立て・リダイレクトは許可ホストへ最大3回だけ手動で追う・接続先アドレス検査・1MiB・UTF-8。既定は無効（SEM_SHEET_IMPORT=1）。
sheet=(web/'Runtime/EventTimetableSheetFetcher.cs').read_text()
sheet_code=''.join(l for l in sheet.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'RedirectsMax = 3' in sheet_code and 'RedirectAllowed(next)' in sheet_code and '.googleusercontent.com' in sheet_code and 'AllowAutoRedirect = false' in sheet_code and 'UseProxy = false' in sheet_code and 'UseCookies = false' in sheet_code and 'ConnectCallback = ConnectAsync' in sheet_code and 'policy.AllowsAddress(a)' in sheet_code  # 追わない・接続時にアドレスを検査
assert sheet_code.count('"https://docs.google.com/')==1 and 'uri.Host, "docs.google.com"' in sheet_code and 'Uri.UriSchemeHttps' in sheet_code and 'uri.IsDefaultPort' in sheet_code and 'UserInfo.Length != 0' in sheet_code  # 取得先もURL検査もdocs.google.comだけ・https・既定ポート・userinfoなし
assert 'BuildUri(id, gid)' in sheet_code and 'FetchAsync(string id, string? gid' in sheet_code  # 取得先は利用者の文字列ではなくIDとgidだけから
for forbidden in ('ILogger','Console.','File.','Directory.','Process.','SaveChanges','db.'):
    assert forbidden not in sheet_code, forbidden  # ログ・ファイル・DBを使わない
assert sheet.count('HttpClient(')==2 and 'HttpClient' not in imp_service and 'HttpClient' not in imp_endpoints and 'IPublicSheetFetcher' not in imp_service  # 取得口は1ファイル。プレビューのサービスは通信しない
assert 'SheetImportEnabled { get; set; }' in create_endpoints and 'SEM_SHEET_IMPORT' in create_endpoints and 'TryAddSingleton<IPublicSheetFetcher>' in create_endpoints and 'SheetImportEnabled' in imp_endpoints  # 既定は無効・運用者が環境変数で明示
assert imp_endpoints.index('"url"')<imp_endpoints.index('SheetImportEnabled')<imp_endpoints.index('PreflightAsync')<imp_endpoints.index('fetcher.FetchAsync')<imp_endpoints.index('PreviewAsync(session, id, fetched.Csv')  # 権限→URL形式→無効→進行・資格→取得→解析（資格がなければ通信しない）
assert 'timetable/import/options' in imp_endpoints and 'sheetImportEnabled = o.SheetImportEnabled' in imp_endpoints and "timetable/import/options" in open('src/Sem.Web/ProductUI/event-view.js',encoding='utf-8').read() and 'b.sheetImportEnabled)return' in open('src/Sem.Web/ProductUI/event-view.js',encoding='utf-8').read()  # 取込が無効のとき、URLの欄を隠す（QRQ17）
assert 'u.IsAdmin' in imp_service and 'x.Admins' in imp_service and 'u.Enabled' in imp_service and 'u.EmailConfirmed' in imp_service and 'u.SecurityStamp == s.Stamp' in imp_service and 'RevokedAuthSessions' in imp_service  # 権限は毎回DB
assert 'EventProgressStates' in imp_service and imp_service.index('EventProgressStates')<imp_service.index('EventImportEligibility.CheckAsync(')  # progressStartedが最優先
assert 'public static async Task<string?> CheckAsync(ApplicationDbContext db, SessionEvent e, DateTimeOffset now' in imp_service and 'EventListReader.Effective' in imp_service and 'ImportHistoryKnown' in imp_service and 'HasEverRegistrationPhase' in imp_service  # 取込資格は共通関数（PR②で再利用）
for forbidden in ('SaveChanges','ExecuteUpdate','ExecuteDelete','db.Add','.Add(new Audit','Audits.Add','EventImportOperations','BeginTransaction(deferred: false)','HttpClient','WebRequest','Socket','Process.','File.','Directory.','Console.','ILogger','LogInformation','LogWarning','LogError','LogDebug'):
    assert forbidden not in imp_code, forbidden  # プレビューはDBへ書かず、外向き通信・ファイル・ログを使わない
assert 'BeginTransaction(deferred: true)' in imp_service and 'EventTimetableEditService.Version(' in imp_service  # 読取専用の1スナップショット。版は既存の関数を再利用
assert 'SELECT' not in imp_code and 'FromSql' not in imp_code and 'ExecuteSql' not in imp_code
assert (root/'docs/ui/EVENT-IMPORT-CONNECTION.ja.md').exists() and (root/'tests/Sem.EventAdmin.Checks/ImportChecks.cs').exists() and 'ImportChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and 'ImportChecks.RunEligibilityAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text()
assert '## タイムテーブル取込のプレビュー（WP21 PR①）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()
# タイムテーブル取込の反映（WP21 PR②）。既存の保存API（SaveAsync）へ import を足しただけ：資格関数は import があるときだけ・外向き通信とログなし・新しいエンドポイントなし・資格は進行開始の後／422・版の照合の前。
imp_apply=tt_service  # EventTimetableEditService.cs
imp_apply_code=''.join(l for l in imp_apply.splitlines(True) if not l.strip().startswith('//'))
assert imp_apply_code.count('EventImportEligibility.CheckAsync(')==1 and 'input.Import is not null && await EventImportEligibility.CheckAsync(db, e!, now, ct)' in imp_apply_code  # importがあるときだけ資格関数を呼ぶ（共通関数を再利用）
assert imp_apply.index('throw Conflict("progressStarted")')<imp_apply.index('EventImportEligibility.CheckAsync(')<imp_apply.index('if (!Readable(e!, stored, now))')<imp_apply.index('throw Conflict("timetableVersion", currentVersion)')  # progressStarted → 資格 → 422 → 版
assert imp_apply.index('EventImportEligibility.CheckAsync(')>imp_apply.index('BeginTransaction(deferred: false)')  # BEGIN IMMEDIATE のトランザクション内
assert 'ImportedAction = "TimePartsImported"' in imp_apply and 'actions.Add((ImportedAction, eventId))' in imp_apply and 'EventTimetableEditService.ImportedAction] = "タイムパート取込"' in au_reader  # 監査は1行・イベントIDだけ・表示名あり
assert 'i.Import is null ? []' in imp_apply  # importが無い要求の正規形（冪等キー）は従来のまま
for forbidden in ('HttpClient','WebRequest','Socket','Process.','File.','Directory.','Console.','ILogger','LogInformation','LogWarning','LogError','LogDebug','EventImportOperations'):
    assert forbidden not in imp_apply_code, forbidden  # 保存サービスは外向き通信・ファイル・ログを使わない
assert (web/'Runtime/EventTimetableEditEndpoints.cs').read_text().count('MapPost')==1 and 'import/apply' not in tt_endpoints  # 新しいエンドポイントを増やさない（既存の保存APIだけ）
assert '## PR②：取込の反映' in (root/'docs/ui/EVENT-IMPORT-CONNECTION.ja.md').read_text() and '## タイムテーブル取込の反映（WP21 PR②）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and 'RunApplyAsync' in (root/'tests/Sem.EventAdmin.Checks/ImportChecks.cs').read_text() and 'ImportChecks.RunApplyAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text()
# タイムテーブル取込のUI接続（WP21 PR③・CSV）。送信先はプレビューAPIと既存の保存API（import.keys付き）の2つだけ・端末保存なし・二重送信防止・成功表示の条件・URL取込なし。
im_marker='タイムテーブルのインポート（WP21 PR③）'
assert view.count(im_marker)==1
im_ui=''.join(l for l in view.split(im_marker,1)[1].split(" // 開始を終了予定（保存済み）より後ろへ動かす概要の保存は",1)[0].splitlines(True) if not l.strip().startswith('//'))
assert im_ui.count('overviewSend(')==1 and view.count("'timetable/import/preview'")==1 and view.count("'timetable/import/sheet-preview'")==1 and view.count('/import/apply')==0 and view.count('import/apply')==0  # 送信先はプレビューと既存の保存（ttStep）の2つだけ（新しい書込み先を作らない）
assert "'timetable',cache" in tt_ui and "import:{keys:imKeys(w)}" in tt_ui and 'imKeys(w).length?' in tt_ui  # 保存本文へ import.keys を付けるのは取込行があるときだけ（空なら付けない）
for forbidden in ('localStorage','sessionStorage','indexedDB','IndexedDB','document.cookie','insertAdjacentHTML','innerText','eval(','new Function','console.','fetch(','XMLHttpRequest','sendBeacon','WebSocket','history.push','history.replace','location.href'):
    assert forbidden not in im_ui, forbidden  # 端末保存・直接のfetch・URL取込（Google Spreadsheet）・ログを使わない。値は既存の経路（overviewSend）だけ
assert "new TextDecoder('utf-8',{fatal:true})" in im_ui and 'CSV UTF-8 形式で保存し直してください' in im_ui and 'IM_MAX=1048576' in im_ui and 'file.size>IM_MAX' in im_ui and 'new TextEncoder().encode(text).length>IM_MAX' in im_ui  # UTF-8以外・1MiB超はサーバーへ送らない
assert 'JSON.stringify(sheet?{url:text}:{csv:text})' in im_ui and "'timetable/import/sheet-preview'" in im_ui and 'new URL(' not in im_ui and 'location' not in im_ui.replace('location.href','')  # URL取込はURLだけをサーバーへ送る。ブラウザーはGoogleへ接続しない（fetch・new URLなし）
assert "overviewSend(m.s.eventId,JSON.stringify(" in im_ui and 'JSON.stringify({csv:text})' not in im_ui and 'href="/sample-import.csv"' in im_ui  # 送るのは csv だけ・サンプルCSVは既存資産へのリンク
assert 'esc(j.r.title??\'\')' in im_ui and 'esc(label(j))' in im_ui and 'm.o.esc' in im_ui  # CSVの内容は文字として表示する
assert 'if(im!==m||m.busy||tt!==m.s)return;' in im_ui and 'imBusy(m,true)' in im_ui and 'imBusy(m,false)' in im_ui and 'm.epoch!==epoch' in im_ui and 'function imBusy(m,on){m.busy=on;' in im_ui  # 検証・プレビューは1回だけ（送信中は二重送信不可・閉じたら結果を採用しない）
assert "if(!document.querySelector('#dialog').open||!m||m.busy||!s||m.s!==s||s.status!=='ready'||overviewSave.busy||!m.result||!m.add||!m.add.length)return;" in im_ui and 'const ok=add>0&&err===0&&m.result.applicable&&add<=room;' in im_ui and 'if(s.work.rows.length+m.add.length>300)' in im_ui  # 「下書きへ追加」はプレビュー済み・エラー0・追加1件以上・applicable・300行以内のときだけ
assert "body.timetableVersion!==m.s.base.timetableVersion" in im_ui and 'imShape(body,m.s.base.definitions)' in im_ui and "r.status!=='add'||" in im_ui  # プレビューの応答は厳密に検査し、版が違えば採用しない（成功を装わない）
assert "key:'imp-'+createUuid(),imp:true" in im_ui and 's.work.rows.push(...rows)' in im_ui and 'overviewSend' not in im_ui.split('function imSubmit(){',1)[1].split('function imClose(){',1)[0]  # 追加はメモリ上の下書きだけ（保存しない）
assert 'imKeys(tt.work).length&&!imPhaseOk()' in view and 'フェーズ設定の読み込みが終わってから、インポートを含む編集を保存してください' in view and "body?.code==='importNotAllowed'" in view  # 非表示以外のフェーズ下書きでは送らない・資格409は理由を表示して下書きを保つ
assert "timetableImportSubmit:imSubmit" in view and "dialog.dataset.timetableImport==='true'){window.SemEventView.timetableImportSubmit();return;}" in adapter and 'delete dialog.dataset.timetableImport;' in adapter and "e.currentTarget.dataset.timetableImport!=='true'" in view  # モーダルの専用配線（送信・閉じる・Tab循環）
assert '↓ インポート' in view and 'インポートは未接続です' not in view and 'URL取込は未接続です' not in view and '公開Spreadsheet URLも同じ入口から取り込めます' in view  # 入口は有効化され、URL取込は同じ入口（サーバーで有効なときだけ）
assert (root/'scripts/event-import-browser.cjs').exists() and "SEM_FOCUSED_EVENT_IMPORT" in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_EVENT_IMPORT: '1'" in workflow and "ProductUI" in (root/'docs/ui/EVENT-IMPORT-CONNECTION.ja.md').read_text()
assert '## PR③：UI接続（CSV）' in (root/'docs/ui/EVENT-IMPORT-CONNECTION.ja.md').read_text() and '## タイムテーブル取込のUI接続（WP21 PR③）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()
# 全体管理権限の付与・解除API（WP22 PR①。サーバーのみ・UI未接続）。POST1本・実認証モード（MapSemEventCreation経由）だけ・全体管理者をDBで毎回確認・BEGIN IMMEDIATE・冪等（adr:）・条件付きUPDATEと行数確認・
# IsAdminをfalseに書く経路はこのサービスだけ・Bootstrap／SecurityStampを書かない・Auditsへ名前・メールを書かない・ログ／通信／生SQLなし・TimeProviderのみ。Sem.Storage・Program.cs・ProductUI・wwwrootは変更しない。
ar_service=(web/'Runtime/AdminRoleEditService.cs').read_text()
ar_endpoints=(web/'Runtime/AdminRoleEditEndpoints.cs').read_text()
ar_code=''.join(l for l in ar_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
ar_endpoint_code=''.join(l for l in ar_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemAdminRoles' in create_endpoints and 'MapSemAdminRoles' not in program and 'AdminRole' not in program and 'AddScoped<AdminRoleEditService>' in create_endpoints  # 明示認証モードの登録（MapSemEventList→MapSemEventCreation）だけに載り、demoと製品Program.csには現れない
assert ar_endpoint_code.count('MapPost(')==1 and 'MapGet' not in ar_endpoint_code and all(x not in ar_endpoint_code for x in ('MapPut','MapDelete','MapPatch')) and '"/api/ui/admin/users/roles"' in ar_endpoint_code and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in ar_endpoint_code and 'BodyLimit = 16 * 1024' in ar_endpoint_code  # POST1本・16KiB・既存のIP別政策
assert 'ProfileEditEndpoints.Session' in ar_endpoint_code and 'JsonPostBoundary.ReadAsync' in ar_endpoint_code and 'TryEnter("admin-role-save:"' in ar_endpoint_code and 'AdminRoleUserPermitLimit' in ar_endpoint_code and 'AdminRoleUserPermitLimit { get; set; } = 10' in create_endpoints and '"no-store"' in ar_endpoint_code and 'QueryString.HasValue' in ar_endpoint_code and 'StatusCodes.Status403Forbidden' in ar_endpoint_code and 'StatusCodes.Status404NotFound' not in ar_endpoint_code  # 通常セッション＋共通のPOST境界＋ユーザー別10回/分＋no-store＋クエリ400＋403
assert ar_endpoint_code.index('AuthorizeAsync')<ar_endpoint_code.index('AdminRoleEditRules.Parse')<ar_endpoint_code.index('SaveAsync')  # 権限確認→入力検査→保存（非管理者へ入力検査の結果を返さない）
assert 'u.IsAdmin' in ar_code and 'u.Enabled' in ar_code and 'u.EmailConfirmed' in ar_code and 'u.SecurityStamp == s.Stamp' in ar_code and 'RevokedAuthSessions' in ar_code and 'ClaimTypes' not in ar_code and 'IsInRole' not in ar_code  # 全体管理者はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in ar_code and 'RollbackAsync' in ar_code and 'ExecuteUpdateAsync' in ar_code and 'changed == 1' in ar_code and '!u.Bootstrap' in ar_code and 'u.IsAdmin == expected' in ar_code  # BEGIN IMMEDIATE・条件付きUPDATE（期待値・Bootstrap=0）と行数確認・全体Rollback
assert 'KeyPrefix = "adr:"' in ar_code and 'Code: "roleChanged"' in ar_code and 'Code: "privileged"' in ar_code and 'Code: "notEligible"' in ar_code and 'Code: "lastAdmin"' in ar_code and 'Code: "operationId"' in ar_code and 'PasskeyRecoveryOperations' in ar_code  # 冪等キー・409の固定コード・復旧中の判定
assert ar_code.index('AuthorizeCoreAsync(s, ct)')<ar_code.index('previous.Count > 0')<ar_code.index('"roleChanged"')<ar_code.index('"privileged"')<ar_code.index('"notEligible"')<ar_code.index('"lastAdmin"')<ar_code.index('ExecuteUpdateAsync')<ar_code.index('new Audit {')  # 順序：操作者→冪等→期待値→特権→資格→最後の管理者→更新→監査
assert ar_code.count('ExecuteUpdateAsync')==1 and ar_code.count('SetProperty(')==2 and 'SetProperty(x => x.IsAdmin, target)' in ar_code and 'SetProperty(x => x.ConcurrencyStamp' in ar_code and ar_code.count('db.Users.Where(')==1 and 'SetProperty(x => x.SecurityStamp' not in ar_code and 'SetProperty(x => x.Bootstrap' not in ar_code and 'ExecuteDelete' not in ar_code and '.Remove(' not in ar_code and 'db.Users.Add' not in ar_code and 'UserManager' not in ar_code  # 書くのは IsAdmin と ConcurrencyStamp だけ。SecurityStamp・Bootstrapは書かない。削除・追加しない
assert ar_code.count('new Audit {')==1 and 'EntityId = input.Changes[i].UserId' in ar_code and all(w not in ar_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('DisplayName','Email','UserName','Reason','Name')) and 'GrantedAction = "AdminRoleGranted"' in ar_code and 'RevokedAction = "AdminRoleRevoked"' in ar_code  # Auditsへ名前・メール・理由を書かない（対象の利用者IDと付与／解除だけ）
for source in (ar_code, ar_endpoint_code):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
    assert 'HttpClient' not in source and 'IHttpClientFactory' not in source and 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source  # 外部通信・生SQLを持たない
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source  # 時刻はTimeProviderだけ
assert 'clock.GetUtcNow()' in ar_code and 'TimeProvider clock' in ar_code and 'migrationBuilder' not in ar_service+ar_endpoints  # TimeProviderのみ・migrationなし
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='AdminRoleEditService.cs': continue
    text=source_file.read_text()
    assert not __import__('re').search(r'SetProperty\(\s*\w+\s*=>\s*\w+\.IsAdmin\s*,\s*false\s*\)',text), source_file  # IsAdminをfalseへ書く経路は権限変更サービスだけ
    assert 'AdminRoleEditService' not in text or source_file.name in ('EventCreationEndpoints.cs','AdminRoleEditEndpoints.cs'), source_file  # サービスの利用箇所は登録とエンドポイントだけ
assert (root/'tests/Sem.EventAdmin.Checks/RoleChecks.cs').exists() and 'RoleChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and '## 権限の変更API（WP22 PR①）' in (root/'docs/ui/ADMIN-USERS-CONNECTION.ja.md').read_text() and '## 全体管理者の権限変更API（WP22 PR①）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# サイト設定API（WP22 PR③。サーバーのみ・UI未接続）。GET 2本（編集用＝全体管理者・公開用＝通常セッション）とPOST 1本・実認証モード（MapSemEventCreation経由）だけ・全体管理者をDBで毎回確認・BEGIN IMMEDIATE・冪等（sst:）・
# 版つき条件付きUPDATEと行数確認・ServiceSettingsを書く経路はこのサービスだけ・SiteStatesへ書かない・Auditsへ名前・説明を書かない・ログ／通信／生SQLなし・TimeProviderのみ。Sem.Storage・Program.cs・ProductUI・wwwrootは変更しない。
ss_service=(web/'Runtime/SiteSettingsEditService.cs').read_text()
ss_endpoints=(web/'Runtime/SiteSettingsEditEndpoints.cs').read_text()
ss_code=''.join(l for l in ss_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
ss_endpoint_code=''.join(l for l in ss_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemSiteSettings' in create_endpoints and 'MapSemSiteSettings' not in program and 'SiteSettings' not in program and 'AddScoped<SiteSettingsEditService>' in create_endpoints  # 明示認証モードの登録（MapSemEventList→MapSemEventCreation）だけに載り、demoと製品Program.csには現れない
assert ss_endpoint_code.count('MapPost(')==1 and ss_endpoint_code.count('MapGet(')==2 and all(x not in ss_endpoint_code for x in ('MapPut','MapDelete','MapPatch')) and '"/api/ui/site-settings/editor"' in ss_endpoint_code and '"/api/ui/site-settings"' in ss_endpoint_code and '"/api/ui/site"' in ss_endpoint_code and ss_endpoint_code.count('RequireRateLimiting(EventDetailEndpoints.ReadPolicy)')==2 and ss_endpoint_code.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==1 and 'BodyLimit = 4 * 1024' in ss_endpoint_code  # GET2本（読取制限）＋POST1本（4KiB・既存のIP別政策）
assert ss_endpoint_code.count('ProfileEditEndpoints.Session')==2 and 'JsonPostBoundary.ReadAsync' in ss_endpoint_code and 'TryEnter("site-settings-save:"' in ss_endpoint_code and 'SiteSettingsUserPermitLimit' in ss_endpoint_code and 'SiteSettingsUserPermitLimit { get; set; } = 30' in create_endpoints and ss_endpoint_code.count('"no-store"')==2 and ss_endpoint_code.count('QueryString.HasValue')==2 and 'StatusCodes.Status403Forbidden' in ss_endpoint_code and 'StatusCodes.Status404NotFound' not in ss_endpoint_code  # 通常セッション＋共通のPOST境界＋ユーザー別30回/分＋no-store＋クエリ400＋403
assert ss_endpoint_code.index('AuthorizeAsync')<ss_endpoint_code.index('SiteSettingsEditRules.Parse')<ss_endpoint_code.index('SaveAsync')  # 権限確認→入力検査→保存（非管理者へ入力検査の結果を返さない）
assert 'u.IsAdmin' in ss_code and 'u.Enabled' in ss_code and 'u.EmailConfirmed' in ss_code and 'u.SecurityStamp == s.Stamp' in ss_code and 'RevokedAuthSessions' in ss_code and 'ClaimTypes' not in ss_code and 'IsInRole' not in ss_code  # 全体管理者はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in ss_code and 'RollbackAsync' in ss_code and 'ExecuteUpdateAsync' in ss_code and 'changed != 1' in ss_code and 'x.RowVersion == expected' in ss_code and 'KeyPrefix = "sst:"' in ss_code and 'Code: "siteVersion"' in ss_code and 'Code: "operationId"' in ss_code  # BEGIN IMMEDIATE・版つき条件付きUPDATEと行数確認・全体Rollback・冪等キー・409の固定コード
assert ss_code.index('AdminCoreAsync(s, ct)')<ss_code.index('previous.Count > 0')<ss_code.index('"siteVersion"')<ss_code.index('ExecuteUpdateAsync')<ss_code.index('new Audit {')  # 順序：操作者→冪等→版→更新→監査
assert ss_code.count('ExecuteUpdateAsync')==1 and ss_code.count('db.ServiceSettings.Add(')==1 and 'ExecuteDelete' not in ss_code and '.Remove(' not in ss_code and 'db.SiteStates.Add' not in ss_code and ss_code.count('db.SiteStates.')==1 and 'db.SiteStates.AsNoTracking()' in ss_code and 'new SiteState' not in ss_code and 'UserManager' not in ss_code  # ServiceSettingsはINSERT1か版つきUPDATE1だけ。SiteStatesは読むだけ
assert ss_code.count('new Audit {')==3 and 'EntityId = AuditEntity' in ss_code and 'AuditEntity = "site"' in ss_code and 'AuditAction = "SiteSettingsUpdated"' in ss_code and 'RetentionAuditAction = "DeliveryRetentionChanged"' in ss_code and 'DigestHourAuditAction = "DailyDigestHourChanged"' in ss_code and all(w not in blk.split('}',1)[0] for blk in ss_code.split('new Audit {')[1:] for w in ('Name','Description','Reason','input','days','Days','hour')) and 'ConcurrencyStamp' not in ss_code  # 監査は3種（SiteSettingsUpdated／値が変わったときだけDeliveryRetentionChanged・DailyDigestHourChanged）。名前・説明・理由・保持日数・送信時刻の値は書かない
assert ss_code.index('retentionChanged')<ss_code.index('RetentionAuditAction, EntityId')<ss_code.index('SaveChangesAsync(ct) != expectedWrites') and 'RetentionKeyPrefix = "ssr:"' in ss_code and 'x.DeliveryRetentionDays' in ss_code  # 値の変更時だけ同じSaveChanges（同じコミット）で追加。Idは冪等照合の範囲（sst:）の外
assert 'deliveryRetentionDays = r.View.DeliveryRetentionDays' in ss_endpoint_code and ss_endpoint_code.count('deliveryRetentionDays')==2 and 'SiteSettingsEditRules.Parse' in ss_endpoint_code  # 編集用の読取と保存の応答だけが値を返す（公開用は返さない）  # Auditsへ名前・説明・理由を書かない（操作の事実だけ）
for source in (ss_code, ss_endpoint_code):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
    assert 'HttpClient' not in source and 'IHttpClientFactory' not in source and 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source  # 外部通信・生SQLを持たない
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source  # 時刻はTimeProviderだけ
assert 'clock.GetUtcNow()' in ss_code and 'TimeProvider clock' in ss_code and 'migrationBuilder' not in ss_service+ss_endpoints  # TimeProviderのみ・migrationなし
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='SiteSettingsEditService.cs': continue
    text=source_file.read_text()
    assert not __import__('re').search(r'ServiceSettings\s*\.\s*(Add|AddAsync|Update|Remove|ExecuteUpdate)|ServiceSettings\s*\.\s*Where\([^;]*(ExecuteUpdate|ExecuteDelete)|new\s+ServiceSettings\b',text), source_file  # ServiceSettingsを書く経路はサイト設定サービスだけ
    assert not __import__('re').search(r'SiteStates\s*\.\s*(Add|AddAsync|Update|Remove|ExecuteUpdate|ExecuteDelete)',text), source_file  # SiteStatesは書かない
    assert 'SiteSettingsEditService' not in text or source_file.name in ('EventCreationEndpoints.cs','SiteSettingsEditEndpoints.cs'), source_file  # サービスの利用箇所は登録とエンドポイントだけ
assert (root/'tests/Sem.EventAdmin.Checks/SiteSettingsChecks.cs').exists() and 'SiteSettingsChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and '## サイト設定API（WP22 PR③）' in (root/'docs/ui/ADMIN-USERS-CONNECTION.ja.md').read_text() and '## サイト設定API（WP22 PR③）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# メール文面API（T30 ③-3。サーバーのみ・UI未接続）。GET 2本（一覧・取得）とPOST 4本（保存・既定へ戻す・共通項目の保存・共通項目を既定へ戻す）・実認証モード（MapSemEventCreation経由）だけ・全体管理者をDBで毎回確認・
# BEGIN IMMEDIATE・冪等（mtp:）・版つき条件付きUPDATEと行数確認・「既定に戻す」は行を消さずNULL＋版+1・MailTemplates／MailTemplateSettingsを書く経路はこのサービスだけ・Auditsへ文面を書かない・URL（Q38=A）は保存時に拒否・ログ／通信／生SQLなし・TimeProviderのみ。
mt_service=(web/'Runtime/MailTemplateEditService.cs').read_text()
mt_endpoints=(web/'Runtime/MailTemplateEditEndpoints.cs').read_text()
mt_code=''.join(l for l in mt_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
mt_endpoint_code=''.join(l for l in mt_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemMailTemplates' in create_endpoints and 'MapSemMailTemplates' not in program and 'MailTemplateEdit' not in program and 'AddScoped<MailTemplateEditService>' in create_endpoints  # 明示認証モードの登録だけに載り、demoと製品Program.csには現れない
assert mt_endpoint_code.count('MapPost(')==5 and mt_endpoint_code.count('MapGet(')==2 and all(x not in mt_endpoint_code for x in ('MapPut','MapDelete','MapPatch')) and 'Prefix = "/api/ui/admin/mail-templates"' in mt_endpoint_code and all(x in mt_endpoint_code for x in ('Prefix + "/{kindId}"','Prefix + "/{kindId}/reset"','Prefix + "/{kindId}/reauth-options"','Prefix + "/common"','Prefix + "/common/reset"')) and mt_endpoint_code.count('RequireRateLimiting(EventDetailEndpoints.ReadPolicy)')==2 and mt_endpoint_code.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==5 and 'BodyLimit = 32 * 1024' in mt_endpoint_code  # 集合：GET2本（読取制限）＋POST4本（32KiB・既存のIP別政策）。PUT／DELETEなし
assert mt_endpoint_code.count('ProfileEditEndpoints.Session')==4 and 'JsonPostBoundary.ReadAsync' in mt_endpoint_code and 'TryEnter("mail-template-save:"' in mt_endpoint_code and 'MailTemplateSaveUserPermitLimit { get; set; } = 10' in create_endpoints and mt_endpoint_code.count('"no-store"')==4 and mt_endpoint_code.count('QueryString.HasValue')==3 and 'StatusCodes.Status403Forbidden' in mt_endpoint_code and 'StatusCodes.Status404NotFound' in mt_endpoint_code  # 通常セッション＋共通のPOST境界＋ユーザー別10回/分＋no-store＋クエリ400＋403／404
_w=mt_endpoint_code[mt_endpoint_code.index('static async Task Write('):]
assert _w.index('JsonPostBoundary.ReadAsync')<_w.index('ProfileEditEndpoints.Session')<_w.index('TryEnter("mail-template-save:"')<_w.index('AuthorizeAsync')<_w.index('MailTemplateCatalog.Find')<_w.index('MailTemplateEditRules.ParseSave')<_w.index('CheckTemplate')<_w.index('service.SaveAsync')  # 境界→セッション→流量→権限→種類ID(404)→入力検査→テンプレート検査→保存（非管理者へ検査結果を返さない）
_g=mt_endpoint_code[mt_endpoint_code.index('static async Task Get('):mt_endpoint_code.index('static async Task<bool> Preflight')]
assert _g.index('AuthorizeAsync')<_g.index('MailTemplateCatalog.Find')<_g.index('service.GetAsync') and 'MailTemplateCatalog.UserEditable' in _g and 'MailTemplateCatalog.UserEditable' in _w  # 取得でも権限→種類ID(404)の順。編集可能な種類だけ
assert 'u.IsAdmin' in mt_code and 'u.Enabled' in mt_code and 'u.EmailConfirmed' in mt_code and 'u.SecurityStamp == s.Stamp' in mt_code and 'RevokedAuthSessions' in mt_code and 'ClaimTypes' not in mt_code and 'IsInRole' not in mt_code  # 全体管理者はDBで毎回確認
assert mt_code.count('BeginTransaction(deferred: false)')==1 and 'RollbackAsync' in mt_code and mt_code.count('ExecuteUpdateAsync')==4 and mt_code.count('changed != 1')==4 and mt_code.count('x.Version == expected')==4 and 'KeyPrefix = "mtp:"' in mt_code and mt_code.count('"version"')>=8 and '"operationId"' in mt_code  # BEGIN IMMEDIATE・版つき条件付きUPDATE4本（保存・既定へ戻す×2系統）と行数確認・冪等キー・409の固定コード
assert mt_code.index('AdminCoreAsync(s, ct)')<mt_code.index('previous.Count > 0')<mt_code.index('await write(key)')  # 順序：操作者→冪等→（版・更新・監査は write の中）
assert mt_code.count('!= input.ExpectedVersion')==4 and mt_code.index('!= input.ExpectedVersion')<mt_code.index('ExecuteUpdateAsync')<mt_code.index('db.Audits.Add(new Audit') and all(seg.index('!= input.ExpectedVersion')<seg.index('db.Audits.Add(new Audit') for seg in mt_code.split('public Task<MailTemplateResult<')[3:7])  # 各書込みで 版の照合→更新→監査（共通項目を含む4系統）
assert 'ExecuteDelete' not in mt_code and '.Remove(' not in mt_code and mt_code.count('db.MailTemplates.Add(')==1 and mt_code.count('db.MailTemplateSettings.Add(')==1 and '(string?)null' in mt_code and 'UserManager' not in mt_code  # 行は消さない（既定へ戻すはNULL＋版+1）。INSERTは各表1か所
assert mt_code.count('new Audit {')==4 and all(a in mt_code for a in ('UpdatedAction = "MailTemplateUpdated"','ResetAction = "MailTemplateReset"','CommonUpdatedAction = "MailTemplateSettingsUpdated"','CommonResetAction = "MailTemplateSettingsReset"','EntityPrefix = "mail-template:"')) and all(w not in blk.split('}',1)[0] for blk in mt_code.split('new Audit {')[1:] for w in ('input.Subject','input.Body','input.Signature','input.ServiceName','Subject)','Body)')) and 'ConcurrencyStamp' not in mt_code  # 監査は4種。Audit の項目へ文面・署名・サービス名を渡さない（Detail は種類・版・文字数・ハッシュの要約変数だけ）
assert mt_code.count('Short(JsonSerializer.Serialize(')==2 and 'Short(string value)' in mt_code and '[..12]' in mt_code  # 内容は SHA-256 先頭12字だけ（復元できない）
assert 'UrlError = "url-not-allowed"' in mt_code and 'ContainsUrl(subject) || ContainsUrl(body)' in mt_code and mt_code.count('ContainsUrl(')>=4 and 'ServiceNameRules.ContainsUrl(text)' in mt_code and 'NormalizationForm.FormKC' in (root/'src/Sem.Hosting/ServiceNameRules.cs').read_text() and 'MailTemplateRenderer.Validate(kindId, subject, body)' in mt_code and 'MailTemplateRenderer.Render(kindId, subject, body, MailTemplateSamples.For(kindId))' in mt_code  # Q38=A：URLは保存時に拒否（正規化後）。Validateと合成見本値での試し展開を再利用
assert 'MailTemplateUpdated' in (web/'Runtime/EventAuditReader.cs').read_text() and 'mail-template:' in (web/'Runtime/GlobalAuditReader.cs').read_text() and 'MailTemplateStore.LoadAsync(db,' in (web/'Runtime/Delivery/NotificationWorker.Mail.cs').read_text()  # 監査の日本語ラベル・全体の監査履歴の分岐・送信側の読み出し（③-2）
for source in (mt_code, mt_endpoint_code):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
    assert 'HttpClient' not in source and 'IHttpClientFactory' not in source and 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source and 'SmtpClient' not in source and 'MailKit' not in source  # 外部通信・生SQL・メール送信を持たない
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source  # 時刻はTimeProviderだけ
assert 'clock.GetUtcNow()' in mt_code and 'TimeProvider clock' in mt_code and 'migrationBuilder' not in mt_service+mt_endpoints and 'UpdatedBy' not in mt_endpoint_code and 'Email' not in mt_endpoint_code  # TimeProviderのみ・migrationなし・応答へ UpdatedBy／メールを出さない
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name=='MailTemplateEditService.cs': continue
    text=source_file.read_text()
    assert not __import__('re').search(r'(MailTemplates|MailTemplateSettings)\s*\.\s*(Add|AddAsync|Update|Remove|ExecuteUpdate|ExecuteDelete)|new\s+MailTemplate(Settings)?\s*[{(]',text), source_file  # MailTemplates／MailTemplateSettingsを書く経路はこのサービスだけ（送信側は読むだけ）
    assert 'MailTemplateEditService' not in text or source_file.name in ('EventCreationEndpoints.cs','MailTemplateEditEndpoints.cs'), source_file  # サービスの利用箇所は登録とエンドポイントだけ
assert (root/'tests/Sem.EventAdmin.Checks/MailTemplateEditChecks.cs').exists() and 'MailTemplateEditChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text()  # 検査が追随している
# テーマAPI（WP22 PR⑤。サーバーのみ・UI未接続）。GET 1本（編集用）とPOST 1本・実認証モード（MapSemEventCreation経由）だけ・全体管理者をDBで毎回確認・BEGIN IMMEDIATE・冪等（thm:）・
# 版つき条件付きUPDATE／DELETEと行数確認・組み込みは削除しない（BuiltIn=0）・ThemeCatalogEntries／SiteThemePreferencesを書く経路はこのサービスだけ・Auditsへ名前・色を書かない・ログ／通信／生SQLなし・TimeProviderのみ。
th_service=(web/'Runtime/ThemeEditService.cs').read_text()
th_endpoints=(web/'Runtime/ThemeEditEndpoints.cs').read_text()
th_code=''.join(l for l in th_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
th_endpoint_code=''.join(l for l in th_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemThemes' in create_endpoints and 'MapSemThemes' not in program and 'ThemeEdit' not in program and 'AddScoped<ThemeEditService>' in create_endpoints  # 明示認証モードの登録（MapSemEventList→MapSemEventCreation）だけに載り、demoと製品Program.csには現れない
assert th_endpoint_code.count('MapPost(')==1 and th_endpoint_code.count('MapGet(')==1 and all(x not in th_endpoint_code for x in ('MapPut','MapDelete','MapPatch')) and '"/api/ui/themes/editor"' in th_endpoint_code and '"/api/ui/themes"' in th_endpoint_code and th_endpoint_code.count('RequireRateLimiting(EventDetailEndpoints.ReadPolicy)')==1 and th_endpoint_code.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==1 and 'BodyLimit = 32 * 1024' in th_endpoint_code  # GET1本（読取制限）＋POST1本（32KiB・既存のIP別政策）
assert th_endpoint_code.count('ProfileEditEndpoints.Session')==2 and 'JsonPostBoundary.ReadAsync' in th_endpoint_code and 'TryEnter("theme-save:"' in th_endpoint_code and 'ThemeSaveUserPermitLimit' in th_endpoint_code and 'ThemeSaveUserPermitLimit { get; set; } = 30' in create_endpoints and th_endpoint_code.count('"no-store"')==2 and th_endpoint_code.count('QueryString.HasValue')==2 and 'StatusCodes.Status403Forbidden' in th_endpoint_code and 'StatusCodes.Status404NotFound' not in th_endpoint_code  # 通常セッション＋共通のPOST境界＋ユーザー別30回/分＋no-store＋クエリ400＋403
assert th_endpoint_code.index('AuthorizeAsync')<th_endpoint_code.index('ThemeEditRules.Parse')<th_endpoint_code.index('SaveAsync')  # 権限確認→入力検査→保存（非管理者へ入力検査の結果を返さない）
assert 'u.IsAdmin' in th_code and 'u.Enabled' in th_code and 'u.EmailConfirmed' in th_code and 'u.SecurityStamp == s.Stamp' in th_code and 'RevokedAuthSessions' in th_code and 'ClaimTypes' not in th_code and 'IsInRole' not in th_code  # 全体管理者はDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in th_code and 'RollbackAsync' in th_code and 'KeyPrefix = "thm:"' in th_code and all(c in th_code for c in ('"themeVersion"','"siteVersion"','"themeInUse"','"operationId"','"builtIn"','"duplicate"','"count"','"siteTheme"'))  # BEGIN IMMEDIATE・全体Rollback・冪等キー・固定コード
assert th_code.index('AdminCoreAsync(s, ct)')<th_code.index('previous.Count > 0')<th_code.index('"themeVersion"')<th_code.index('"siteVersion"')<th_code.index('"duplicate"')<th_code.index('ExecuteUpdateAsync')<th_code.index('db.SiteThemePreferences.Add(')<th_code.index('LayersAsync(d.Id, ct)')<th_code.index('ExecuteDeleteAsync')<th_code.index('new Audit {')  # 順序：操作者→冪等→版→重複→更新→サイト既定→参照確認→削除→監査
assert th_code.index('db.ThemeCatalogEntries.Add(')<th_code.index('db.SiteThemePreferences.Add(')<th_code.index('ExecuteDeleteAsync')  # 新規→サイト既定→削除（サイト既定は削除より先）
assert th_code.count('ExecuteUpdateAsync')==2 and th_code.count('ExecuteDeleteAsync')==1 and 'changed != 1' in th_code and 'removed != 1' in th_code and 'RowVersion == expected' in th_code and 'RowVersion == d.ExpectedVersion && !t.BuiltIn' in th_code and 't.BuiltIn) throw new Abort' in th_code and '.Remove(' not in th_code and 'BuiltIn = true' not in th_code and 'new SiteState' not in th_code and 'db.SiteStates' not in th_code and 'db.ServiceSettings' not in th_code  # 版つき条件付きUPDATE／DELETEと行数確認・組み込みは削除しない・組み込みを作らない
assert all(f'db.{t}.AsNoTracking().AnyAsync(p => p.ThemeId == id' in th_code for t in ('UserThemePreferences','EventThemePreferences','SiteThemePreferences')) and 'Distinct().ToListAsync' in th_code  # 参照は ThemeCatalogEntries を指す全FK（利用者・イベント・サイト既定）
assert th_code.count('new Audit {')==1 and 'EntityId = audits[i].EntityId' in th_code and all(a in th_code for a in ('"SystemThemeCreated"','"SystemThemeUpdated"','"SystemThemeDeleted"','"SiteThemeChanged"')) and all(w not in th_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('Name','Accent','Reason','input')) and 'ConcurrencyStamp' not in th_code  # Auditsへ名前・色・理由を書かない（種類とEntityIdだけ）
for source in (th_code, th_endpoint_code):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
    assert 'HttpClient' not in source and 'IHttpClientFactory' not in source and 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source  # 外部通信・生SQLを持たない
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source  # 時刻はTimeProviderだけ
css_service=(web/'Runtime/CustomCssService.cs').read_text()
assert all(f'p.{c}' not in css_service.replace('p.CustomCss','') for c in ('ThemeId','Mode','Style')) and 'SetProperty(p => p.CustomCss' in css_service and css_service.count('new Audit {')==1  # 配色の列は書かない・監査はサイトの変更の1箇所だけ
assert 'clock.GetUtcNow()' in th_code and 'TimeProvider clock' in th_code and 'migrationBuilder' not in th_service+th_endpoints  # TimeProviderのみ・migrationなし
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name in ('ThemeEditService.cs','CustomCssService.cs'): continue  # サイトの層の書込みは ThemeEditService（配色）と CustomCssService（CSS。上で列を限定）だけ
    text=source_file.read_text()
    assert not __import__('re').search(r'(ThemeCatalogEntries|SiteThemePreferences)\s*\.\s*(Add|AddAsync|Update|Remove|ExecuteUpdate|ExecuteDelete)|(ThemeCatalogEntries|SiteThemePreferences)\s*\.\s*Where\([^;]*(ExecuteUpdate|ExecuteDelete)|new\s+(ThemeCatalogEntry|SiteThemePreference)\b',text), source_file  # カタログとサイト既定を書く経路はテーマサービスだけ
    assert 'ThemeEditService' not in text or source_file.name in ('EventCreationEndpoints.cs','ThemeEditEndpoints.cs'), source_file  # サービスの利用箇所は登録とエンドポイントだけ
assert (root/'tests/Sem.EventAdmin.Checks/ThemeChecks.cs').exists() and 'ThemeChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and '## テーマAPI（WP22 PR⑤）' in (root/'docs/ui/ADMIN-USERS-CONNECTION.ja.md').read_text() and '## テーマAPI（WP22 PR⑤）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# 招待依頼の送信API（WP23 PR①。サーバーのみ・UI未接続）。POST 1本・実認証モード（MapSemEventCreation経由）だけ・通常セッション全員・BEGIN IMMEDIATE・冪等（ivq:）・確認待ち1件・
# InvitationRequestsを作る経路はこのサービスだけ・Auditsへ理由を書かない・ログ／通信／生SQLなし・TimeProviderのみ・既存の POST /api/ui/invitations は登録しない（405のまま）。
iv_service=(web/'Runtime/InvitationRequestService.cs').read_text()
iv_endpoints=(web/'Runtime/InvitationWriteEndpoints.cs').read_text()
iv_code=''.join(l for l in iv_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
iv_endpoint_code=''.join(l for l in iv_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'MapSemInvitationWrites' in create_endpoints and 'MapSemInvitationWrites' not in program and 'InvitationWrite' not in program and 'InvitationRequestService' not in program and 'AddScoped<InvitationRequestService>' in create_endpoints  # 明示認証モードの登録（MapSemEventList→MapSemEventCreation）だけに載り、demoと製品Program.csには現れない
assert iv_endpoint_code.count('MapPost(')==4 and 'MapGet(' not in iv_endpoint_code and all(x not in iv_endpoint_code for x in ('MapPut','MapDelete','MapPatch')) and '"/api/ui/invitations/requests"' in iv_endpoint_code and '"/api/ui/invitations"' not in iv_endpoint_code and iv_endpoint_code.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==4 and 'BodyLimit = 4 * 1024' in iv_endpoint_code and '"/api/ui/administration/invitations/requests/{id}/decision"' in iv_endpoint_code and '"/api/ui/administration/invitations/direct"' in iv_endpoint_code  # POST4本（依頼の送信＋PR②の判断・直接発行＋PR③の失効。4KiB・既存のIP別政策）。POST /api/ui/invitations は登録しない
assert iv_endpoint_code.count('ProfileEditEndpoints.Session')==3 and iv_endpoint_code.count('JsonPostBoundary.ReadAsync')==3 and 'TryEnter("invitation-request:"' in iv_endpoint_code and 'InvitationRequestUserPermitLimit' in iv_endpoint_code and 'InvitationRequestUserPermitLimit { get; set; } = 5' in create_endpoints and iv_endpoint_code.count('"no-store"')==3 and iv_endpoint_code.count('QueryString.HasValue')==3 and 'IsAdmin' not in iv_endpoint_code and iv_code.count('IsAdmin')==1  # 共通のPOST境界＋ユーザー別5回/分（依頼の送信は通常セッション全員。管理者の確認は判断・直接発行のサービス側。依頼サービスの IsAdmin は通知の宛先の選択（WP25 PR①）の1か所だけ）＋no-store＋クエリ400
assert iv_endpoint_code.index('AuthorizeAsync')<iv_endpoint_code.index('InvitationRequestRules.Parse')<iv_endpoint_code.index('SubmitAsync')  # セッション確認→入力検査→保存
assert 'u.Enabled' in iv_code and 'u.EmailConfirmed' in iv_code and 'u.SecurityStamp == s.Stamp' in iv_code and 'RevokedAuthSessions' in iv_code and 'ClaimTypes' not in iv_code and 'IsInRole' not in iv_code  # セッションはDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in iv_code and 'RollbackAsync' in iv_code and 'KeyPrefix = "ivq:"' in iv_code and all(c in iv_code for c in ('"operationId"','"pendingExists"','StatusPending = "Pending"'))  # BEGIN IMMEDIATE・全体Rollback・冪等キー・固定コード
assert iv_code.index('SessionCoreAsync(s, ct)')<iv_code.index('previous.Count > 0')<iv_code.index('"pendingExists"')<iv_code.index('db.InvitationRequests.Add(')<iv_code.index('new Audit {')  # 順序：操作者→冪等→確認待ち→作成→監査
assert iv_code.count('db.InvitationRequests.Add(')==1 and iv_code.count('new Audit {')==1 and 'ExecuteUpdate' not in iv_code and 'ExecuteDelete' not in iv_code and '.Remove(' not in iv_code and 'db.Invitations' not in iv_code and 'db.Messages' not in iv_code and 'UserManager' not in iv_code  # 依頼1行＋監査1行だけ。招待は書かない・Messagesは直接触らず通知は InboxNotifications 経由（WP25 PR①の肯定assertで固定）
assert 'EntityId = id' in iv_code and 'AuditAction = "InvitationRequested"' in iv_code and all(w not in iv_code.split('new Audit {',1)[1].split('}',1)[0] for w in ('Reason','input','Count','Days')) and 'ConcurrencyStamp' not in iv_code  # Auditsへ理由を書かない（種別と依頼IDだけ）
for source in (iv_code, iv_endpoint_code):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値を書かない
    assert 'HttpClient' not in source and 'IHttpClientFactory' not in source and 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source  # 外部通信・生SQLを持たない
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source  # 時刻はTimeProviderだけ
assert 'clock.GetUtcNow()' in iv_code and 'TimeProvider clock' in iv_code and 'migrationBuilder' not in iv_service+iv_endpoints  # TimeProviderのみ・migrationなし
for source_file in web.rglob('*.cs'):
    if any(part in ('bin','obj') for part in source_file.parts) or source_file.name in ('InvitationRequestService.cs','InvitationIssueService.cs'): continue
    text=source_file.read_text()
    assert not __import__('re').search(r'InvitationRequests\s*\.\s*(Add|AddAsync|Update|Remove|ExecuteUpdate|ExecuteDelete)|new\s+InvitationRequest\b',text), source_file  # 招待依頼を書く経路は送信サービス（作成）と判断サービス（判断の更新）だけ
    assert not __import__('re').search(r'(?<![A-Za-z])Invitations\s*\.\s*(Add|AddAsync|Update|Remove|ExecuteUpdate|ExecuteDelete)|new\s+Invitation\s*(\{|\()',text), source_file  # 招待を書く経路は発行・判断サービスだけ（後続の失効サービスを追加するときに許可を広げる）
    assert 'InvitationRequestService' not in text or source_file.name in ('EventCreationEndpoints.cs','InvitationWriteEndpoints.cs'), source_file  # サービスの利用箇所は登録とエンドポイントだけ
    assert 'InvitationIssueService' not in text or source_file.name in ('EventCreationEndpoints.cs','InvitationWriteEndpoints.cs','InvitationLinkService.cs'), source_file  # 同上（発行・判断。リンク表示は保護目的の定数 ProtectorPurpose の参照だけ）
assert (root/'tests/Sem.EventAdmin.Checks/InvitationRequestChecks.cs').exists() and 'InvitationRequestChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and '## 招待依頼の送信API（WP23 PR①）' in (root/'docs/ui/INVITATION-ADMINISTRATION-CONNECTION.ja.md').read_text() and '## 招待依頼の送信API（WP23 PR①）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# 招待依頼の判断と直接発行API（WP23 PR②。サーバーのみ・UI未接続）。全体管理者だけ（DBで毎回確認）・BEGIN IMMEDIATE・冪等（ivd:／ivi:）・Pending条件付きUPDATE・
# Invitationsを作る経路はこのサービスだけ・トークンは乱数＋AuthenticationSession.Hash＋Data Protection（応答・DTO・監査・ログへ出さない）・Auditsへコメント／目的を書かない・ログ／通信／生SQLなし・TimeProviderのみ。
ii_service=(web/'Runtime/InvitationIssueService.cs').read_text()
ii_code=''.join(l for l in ii_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'AddScoped<InvitationIssueService>' in create_endpoints and 'InvitationIssueService' not in program and 'MapSemInvitationWrites' not in program  # 明示認証モードの登録だけ（demo・Program.csには現れない）
assert 'u.IsAdmin' in ii_code and 'u.Enabled' in ii_code and 'u.EmailConfirmed' in ii_code and 'u.SecurityStamp == s.Stamp' in ii_code and 'RevokedAuthSessions' in ii_code and 'ClaimTypes' not in ii_code and 'IsInRole' not in ii_code  # 全体管理者・セッションはDBで毎回確認（claim・ロールを信用しない）
assert 'BeginTransaction(deferred: false)' in ii_code and ii_code.count('RollbackAsync')>=3 and 'DecisionPrefix = "ivd:"' in ii_code and 'DirectPrefix = "ivi:"' in ii_code and all(c in ii_code for c in ('"operationId"','"requestDecided"','"requestInvalid"','"requesterInactive"','"notFound"')) and 'SqliteConstraintUnique = 2067' in ii_code  # BEGIN IMMEDIATE・全体Rollback・冪等キー・固定コード・一意索引違反は409
decide=ii_code.split('async Task<InvitationIssueResult> DecideCoreAsync',1)[1].split('async Task<InvitationIssueResult?> ViewAsync',1)[0]
assert decide.index('AuthorizeCoreAsync(s, ct)')<decide.index('previous.Count > 0')<decide.index('"notFound"')<decide.index('"requestDecided"')<decide.index('"requestInvalid"')<decide.index('"requesterInactive"')<decide.index('ExecuteUpdateAsync')<decide.index('db.Invitations.Add(')<decide.index('new Audit {')  # 順序：権限→冪等→存在→判断済み→範囲→依頼者→Pending条件付きUPDATE→招待→監査
assert 'r.Status == pending' in decide and 'changed != 1' in decide and decide.count('ExecuteUpdateAsync')==1 and 'ExecuteDelete' not in ii_code and '.Remove(' not in ii_code and 'db.Users.Add' not in ii_code and 'db.Messages' not in ii_code and 'UserManager' not in ii_code and 'RevokedAuthSessions.Add' not in ii_code and 'SetProperty(x => x.SecurityStamp' not in ii_code  # 判断はPending条件付きUPDATE＋行数確認。利用者・セッションは書かない・Messagesは直接触らず通知は InboxNotifications 経由（WP25 PR①の肯定assertで固定）
assert ii_code.count('db.Invitations.Add(')==2 and ii_code.count('new Audit {')==2 and 'RequestId = requestId' in ii_code and 'RequestId = null' in ii_code and 'IssuanceSource = SourceRequest' in ii_code and 'IssuanceSource = SourceDirect' in ii_code and 'OwnerId = request.UserId, IssuerId = s.UserId' in ii_code and 'OwnerId = s.UserId, IssuerId = s.UserId' in ii_code and 'Days * 86400L' in ii_code and 'input.Days * 86400L' in ii_code  # 招待は許可（所有者＝依頼者）と直接発行（所有者＝操作者）の2か所だけ。期限＝作成＋日数×86400秒
assert 'RandomNumberGenerator.GetBytes(32)' in ii_code and 'WebEncoders.Base64UrlEncode' in ii_code and 'AuthenticationSession.Hash(token)' in ii_code and 'ProtectorPurpose = "SEM.Invitation.Link.v1"' in ii_code and 'protection.CreateProtector(ProtectorPurpose).Protect(token)' in ii_code  # トークン：32バイト乱数・JoinServiceと同形式のTokenHash・目的別Data Protection
import re as _ire
audits=[b.split('}',1)[0] for b in ii_code.split('new Audit {')[1:]]
assert len(audits)==2 and all(w not in a for a in audits for w in ('Comment','Purpose','Token','Reason','input.Purpose','input.Comment'))  # Auditsは種別とIDだけ（コメント・目的・トークンを書かない）
assert 'ApprovedAction = "InvitationRequestApproved"' in ii_code and 'RejectedAction = "InvitationRequestRejected"' in ii_code and 'DirectAction = "InvitationDirectIssued"' in ii_code
views=[l for l in ii_service.splitlines() if l.startswith('public sealed record')]
assert views and all('Token' not in l and 'Protected' not in l and 'Hash' not in l for l in views)  # 結果・DTOの型にトークン・ハッシュ・保護値の項目がない
assert 'Token' not in iv_endpoint_code and 'Protected' not in iv_endpoint_code  # エンドポイントはトークンに触れない（応答は固定の射影）
reader=(web/'Runtime/InvitationAdministrationReader.cs').read_text()+(web/'Runtime/InvitationReader.cs').read_text()
assert 'TokenHash' not in reader and 'ProtectedToken' not in reader  # 既存の一覧Readerもトークン列を取得しない
# 招待申請・招待リンクの閲覧：同順位は rowid 降順（後に書いた行が先。Idはランダムでページ境界の重複・欠落になるため使わない）。生SQLは各Readerの2本（申請・リンク）だけで、補間文字列のパラメーター化のみ（LIKE・連結なし）。
for _inv in ('Runtime/InvitationReader.cs','Runtime/InvitationAdministrationReader.cs'):
    _src=(web/_inv).read_text()
    assert _src.count('SqlQuery<')==2 and _src.count('ORDER BY r."Created" DESC, r.rowid DESC')==2 and _src.count('LIMIT {take} OFFSET {skip}')==2 and 'OrderByDescending' not in _src and 'ThenByDescending' not in _src, _inv  # 並びはCreated降順→rowid降順・Skip/Takeは生SQLのLIMIT/OFFSETパラメーター
    assert '$"""' in _src and ' LIKE ' not in _src and 'EF.Functions.Like' not in _src and 'FromSql' not in _src and 'ExecuteSql' not in _src and 'string.Format' not in _src and 'TokenHash' not in _src and 'ProtectedToken' not in _src, _inv  # 補間文字列のパラメーター化だけ・LIKEなし・秘密列を取らない
ie=iv_endpoint_code.split('static async Task Issue(',1)[1]
assert ie.index('ProfileEditEndpoints.Session')<ie.index('TryEnter(limiterKey')<ie.index('service.AuthorizeAsync')<ie.index('service.DecideAsync(session, InvitationIssueRules.ParseDecision(')<ie.index('service.IssueDirectAsync(session, InvitationIssueRules.ParseDirect(')  # セッション→流量→権限→入力検査（引数）→書込み
assert 'InvitationDecisionUserPermitLimit { get; set; } = 30' in create_endpoints and 'InvitationDirectUserPermitLimit { get; set; } = 10' in create_endpoints and '"invitation-decision:"' in iv_endpoint_code and '"invitation-direct:"' in iv_endpoint_code  # ユーザー別 判断30・直接発行10回/分
for source in (ii_code,):
    assert 'ILogger' not in source and 'LogInformation' not in source and 'LogWarning' not in source and 'LogError' not in source and 'Console.' not in source  # ログへ入力値・トークンを書かない
    assert 'HttpClient' not in source and 'IHttpClientFactory' not in source and 'FromSql' not in source and 'SqlQuery' not in source and 'ExecuteSql' not in source  # 外部通信・生SQLを持たない
    assert 'DateTime.Now' not in source and 'DateTime.UtcNow' not in source and 'DateTimeOffset.Now' not in source and 'DateTimeOffset.UtcNow' not in source  # 時刻はTimeProviderだけ
assert 'clock.GetUtcNow()' in ii_code and 'TimeProvider clock' in ii_code and 'migrationBuilder' not in ii_service  # TimeProviderのみ・migrationなし
assert (root/'tests/Sem.EventAdmin.Checks/InvitationIssueChecks.cs').exists() and 'InvitationIssueChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and '## 招待依頼の判断と直接発行API（WP23 PR②）' in (root/'docs/ui/INVITATION-ADMINISTRATION-CONNECTION.ja.md').read_text() and '## 招待依頼の判断と直接発行API（WP23 PR②）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
assert (root/'tests/Sem.EventAdmin.Checks/InvitationRequestChecks.cs').exists() and 'InvitationRequestChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and '## 招待依頼の送信API（WP23 PR①）' in (root/'docs/ui/INVITATION-ADMINISTRATION-CONNECTION.ja.md').read_text() and '## 招待依頼の送信API（WP23 PR①）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# 招待の緊急失効API（WP23 PR③。サーバーのみ・UI未接続）。全体管理者だけ（DBで毎回確認）・BEGIN IMMEDIATE・冪等（ivr:）・未失効条件付きUPDATE・TokenHashは残す・
# 書くのは Invitations の該当1行と Audits の1行だけ（利用者・SecurityStamp・パスキー・セッション失効・確認チケット・プロフィールは書かない）・トークンも理由もログ／監査へ出さない・TimeProviderのみ。
rv_service=(web/'Runtime/InvitationRevokeService.cs').read_text()
rv_code=''.join(l for l in rv_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'AddScoped<InvitationRevokeService>' in create_endpoints and 'InvitationRevokeService' not in program  # 明示認証モードの登録だけ（demo・Program.csには現れない）
assert 'u.IsAdmin' in rv_code and 'u.Enabled' in rv_code and 'u.EmailConfirmed' in rv_code and 'u.SecurityStamp == s.Stamp' in rv_code and 'RevokedAuthSessions' in rv_code and 'ClaimTypes' not in rv_code and 'IsInRole' not in rv_code  # 全体管理者・セッションはDBで毎回確認
assert 'BeginTransaction(deferred: false)' in rv_code and rv_code.count('RollbackAsync')>=3 and 'KeyPrefix = "ivr:"' in rv_code and all(c in rv_code for c in ('"operationId"','"alreadyRevoked"','"notFound"')) and 'SqliteConstraintUnique = 2067' in rv_code  # BEGIN IMMEDIATE・全体Rollback・冪等キー・固定コード
rv_core=rv_code.split('async Task<InvitationRevokeResult> CoreAsync',1)[1]
assert rv_core.index('AuthorizeCoreAsync(s, ct)')<rv_core.index('previous.Count > 0')<rv_core.index('ExecuteUpdateAsync')<rv_core.index('changed != 1')<rv_core.index('"alreadyRevoked"')<rv_core.index('"notFound"')<rv_core.index('new Audit {')  # 順序：権限→冪等→未失効条件付きUPDATE→行数確認→監査
assert 'i.Id == id && !i.Disabled && i.RevokedAt == null' in rv_core and rv_core.count('ExecuteUpdateAsync')==1 and 'SetProperty(i => i.ProtectedToken, "")' in rv_core and 'TokenHash' not in rv_core  # 未失効条件付きUPDATE1本。保護済みトークンだけ消し、TokenHashは触らない
assert all(w not in rv_code for w in ('db.Users.Add','db.UserPasskeys','db.EmailTickets','db.UserProfiles','db.Messages','db.RevokedAuthSessions.Add','ExecuteDelete','.Remove(','db.Invitations.Add(','UserManager','SecurityStamp, ','SetProperty(x =>'))  # 失効サービスは利用者・パスキー・確認チケット・プロフィール・通知・セッション失効記録を書かない
assert rv_code.count('db.Users.')==1 and rv_code.count('db.Users.AsNoTracking()')==1 and rv_code.count('db.RevokedAuthSessions.')==1 and rv_code.count('new Audit {')==1 and 'AuditAction = "InvitationEmergencyRevoked"' in rv_code  # Usersは操作者の再確認の読取りだけ・監査は1か所
rv_audit=rv_code.split('new Audit {',1)[1].split('}',1)[0]
assert all(w not in rv_audit for w in ('Reason','Token','input.'))  # Auditsは種別とIDだけ（理由・トークンを書かない）
assert all('Token' not in l and 'Protected' not in l and 'Hash' not in l for l in rv_service.splitlines() if l.startswith('public sealed record'))  # 結果・DTOの型にトークン項目がない
# Invitationsへの書込みは、発行（判断・直接発行）と失効のサービスだけ（登録の人数消費はJoinServiceのUPDATEだけ）。他のsrcは書かない。
import re as _rre
for _f in sorted((root/'src').rglob('*.cs')):
    if '/Migrations/' in str(_f) or _f.name.endswith('.Designer.cs') or _f.name in ('InvitationIssueService.cs','InvitationRevokeService.cs','JoinService.cs'): continue
    _t=_f.read_text()
    assert not _rre.search(r'Invitations\s*\.\s*(Add|AddRange|Remove|RemoveRange|Update)\(',_t) and not _rre.search(r'Invitations\b[^;]{0,200}Execute(Update|Delete)Async',_t) and 'UPDATE Invitations' not in _t and 'DELETE FROM Invitations' not in _t, str(_f)  # Invitationsを書く経路を増やさない
rv_ep=iv_endpoint_code.split('static async Task Revoke(',1)[1].split('static Task Error(',1)[0]
assert rv_ep.index('QueryString.HasValue')<rv_ep.index('JsonPostBoundary.ReadAsync')<rv_ep.index('ProfileEditEndpoints.Session')<rv_ep.index('"invitation-revoke:"')<rv_ep.index('service.AuthorizeAsync')<rv_ep.index('service.RevokeAsync(')<rv_ep.index('InvitationRevokeRules.Parse(')  # クエリ→境界→セッション→流量→権限→書込み呼出し（引数で入力検査）
assert 'InvitationRevokeUserPermitLimit { get; set; } = 30' in create_endpoints and '/api/ui/administration/invitations/{id}/revoke' in iv_endpoint_code  # ユーザー別 失効30回/分・経路
assert 'Token' not in rv_ep and 'Protected' not in rv_ep and 'Reason' not in rv_ep and 'reason' not in rv_ep  # エンドポイントの失効処理はトークン・理由に触れない（応答は {id,state,revokedAt}）
assert 'ILogger' not in rv_code and 'LogInformation' not in rv_code and 'LogWarning' not in rv_code and 'LogError' not in rv_code and 'Console.' not in rv_code  # ログへ入力値・トークンを書かない
assert 'HttpClient' not in rv_code and 'IHttpClientFactory' not in rv_code and 'FromSql' not in rv_code and 'SqlQuery' not in rv_code and 'ExecuteSql' not in rv_code  # 外部通信・生SQLを持たない
assert 'DateTime.Now' not in rv_code and 'DateTime.UtcNow' not in rv_code and 'DateTimeOffset.Now' not in rv_code and 'DateTimeOffset.UtcNow' not in rv_code  # 時刻はTimeProviderだけ
assert 'clock.GetUtcNow()' in rv_code and 'TimeProvider clock' in rv_code and 'migrationBuilder' not in rv_service  # TimeProviderのみ・migrationなし
assert (root/'tests/Sem.EventAdmin.Checks/InvitationRevokeChecks.cs').exists() and 'InvitationRevokeChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and '## 招待の緊急失効API（WP23 PR③）' in (root/'docs/ui/INVITATION-ADMINISTRATION-CONNECTION.ja.md').read_text() and '## 招待の緊急失効API（WP23 PR③）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# WP25 PR①：招待の受信箱通知（サーバーのみ・UI未接続・migrationなし・外部送信なし）。Messagesへ行を追加するのは InboxNotifications.cs だけ。業務確定と同じBEGIN IMMEDIATE Tx内で固定文言を書く。
import re as _re
inbox_src=(web/'Runtime/InboxNotifications.cs').read_text()
inbox_code=''.join(l for l in inbox_src.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'internal static class InboxNotifications' in inbox_code and 'db.Messages.Add(new Message' in inbox_code and inbox_code.count('SaveChangesAsync')==1 and '"ntf:"' in inbox_code and 'SHA256.HashData' in inbox_code and '[..60]' in inbox_code and 'RecipientMax = 200' in inbox_code and 'InvalidOperationException' in inbox_code  # Id＝ntf:＋SHA256先頭60桁（64字以内・決定的）・宛先200件超は例外（呼び出し側が巻き戻す）
assert all(w not in inbox_code for w in ('ILogger','Console.','DateTime','TimeProvider','HttpClient','ExecuteUpdate','ExecuteDelete','.Remove(','BeginTransaction','Database.'))  # ログ・出力・時刻の自前取得・通信・独自Txなし（時刻は呼び出し側のTimeProvider由来、Txは呼び出し側）
for _f in sorted((web/'Runtime').rglob('*.cs')):
    if _f.name=='InboxNotifications.cs': continue
    _t=''.join(l for l in _f.read_text().splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
    assert not _re.search(r'Messages\.(Add|AddRange|AddAsync|Remove|RemoveRange)\(',_t) and not _re.search(r'new Message\s*\{',_t), _f.name+'：Runtimeで Messages へ行を追加・削除するのは InboxNotifications.cs だけ'
    if _f.name not in ('MessageReadEditService.cs','MessageDeleteService.cs'): assert not _re.search(r'Messages[^;]*Execute(Update|Delete)',_t), _f.name+'：Messagesの更新は既読保存（MessageReadEditService）と本人による削除（MessageDeleteService）だけ'
assert 'InboxNotifications.AddAsync(db, NotificationKind, id, admins, NotificationTitle, NotificationBody, now, ct)' in iv_code and iv_code.count('InboxNotifications.AddAsync')==1 and 'u.IsAdmin && u.Enabled && u.EmailConfirmed && u.Id != s.UserId' in iv_code  # 有効・メール確認済みの全体管理者（依頼者本人を除く）へ
assert iv_code.index('previous.Count > 0')<iv_code.index('"pendingExists"')<iv_code.index('db.InvitationRequests.Add(')<iv_code.index('new Audit {')<iv_code.index('SaveChangesAsync')<iv_code.index('InboxNotifications.AddAsync')<iv_code.index('return new(EventAdminStatus.Ok, ViewOf(id, StatusPending')  # 依頼＋監査の保存の後・コミット前（同じTx内）。冪等再送・pendingExistsでは通知まで進まない
assert 'InboxNotifications.AddAsync(db, DecisionNotificationKind, requestId, requester,' in ii_code and ii_code.count('InboxNotifications.AddAsync')==1 and decide.index('changed != 1')<decide.index('InboxNotifications.AddAsync')<decide.index('return new(EventAdminStatus.Ok, new DecidedRequestView') and 'u.Id == request.UserId && u.Enabled && u.EmailConfirmed' in decide  # Pending条件付きUPDATEが1行のときだけ・同じTx内で依頼者へ1件（無効・未確認の依頼者は対象外にするだけで判断は成功）
assert 'InboxNotifications' not in rv_code  # 緊急失効は通知しない（変更なし）
for _src,_names in ((iv_code,('NotificationTitle','NotificationBody')),(ii_code,('ApprovedNotificationTitle','ApprovedNotificationBody','RejectedNotificationTitle','RejectedNotificationBody'))):
    for _n in _names:
        _m=_re.search(r'public const string '+_n+r' = "([^"{}]*)";',_src)
        assert _m, _n+'：通知の文言は補間なしの固定文言（const）'
assert '#/invitations' in ii_code and 'ILogger' not in iv_code+ii_code and 'Console.' not in iv_code+ii_code  # 判断通知は #/invitations を案内。ログ・出力なし
_rq=(root/'tests/Sem.EventAdmin.Checks/InvitationRequestChecks.cs').read_text(); _is=(root/'tests/Sem.EventAdmin.Checks/InvitationIssueChecks.cs').read_text()
assert 'InvitationRequestService.NotificationBody' in _rq and '"AdminNotificationDeliveries,Audits,InvitationRequests,Messages"' in _rq and '"Messages", "i_fail_message"' in _rq and 'InvitationIssueService.RejectedNotificationBody' in _is and '"ApprovalRecords,Audits,InvitationRequests,Invitations,Messages"' in _is and '"Messages", "i_fail_msg"' in _is and '/api/ui/messages/unread' in _rq  # 検査：宛先・不変・巻き戻し・MessageReader
assert '## 受信箱通知（WP25 PR①）' in (root/'docs/ui/INVITATION-ADMINISTRATION-CONNECTION.ja.md').read_text()
# 招待リンクの表示API（WP23 PR④。サーバーのみ・UI未接続）。読取専用：Invitations・Audits等を書かない。権限はDBで毎回確認・有効のときだけ復号・TokenHash一致のときだけ返す・
# トークンをログ／監査／例外へ出さない・ILogger／Console不使用・TimeProviderのみ・no-store・Program.cs不変（MapSemInvitationWrites経由で登録）。
lk_service=(web/'Runtime/InvitationLinkService.cs').read_text()
lk_code=''.join(l for l in lk_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
lk_endpoints=(web/'Runtime/InvitationLinkEndpoints.cs').read_text()
lk_ep=''.join(l for l in lk_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'AddScoped<InvitationLinkService>' in create_endpoints and 'app.MapSemInvitationLinks();' in create_endpoints and 'InvitationLink' not in program  # 明示認証モードの登録だけ（demo・Program.csには現れない）
assert 'u.IsAdmin' in lk_code and 'u.Enabled' in lk_code and 'u.EmailConfirmed' in lk_code and 'u.SecurityStamp == s.Stamp' in lk_code and 'RevokedAuthSessions' in lk_code and 'ClaimTypes' not in lk_code and 'IsInRole' not in lk_code  # 権限・セッションはDBで毎回確認
assert 'BeginTransaction(deferred: true)' in lk_code and 'BeginTransaction(deferred: false)' not in lk_code and 'SaveChanges' not in lk_code and 'ExecuteUpdate' not in lk_code and 'ExecuteDelete' not in lk_code  # 読取スナップショットだけ（書込みなし）
assert all(w not in lk_code for w in ('db.Invitations.Add','db.Audits','db.Users.Add','.Remove(','.Update(','new Audit','FromSql','SqlQuery','ExecuteSql','HttpClient','IHttpClientFactory'))  # Invitationsも監査も書かない・外部通信・生SQLなし
assert lk_code.count('db.Invitations.')==1 and 'db.Invitations.AsNoTracking()' in lk_code and '(admin || i.OwnerId == actor)' in lk_code  # 本人APIは所有者だけ（SQLの段階で限定）
assert 'if (admin && !user.IsAdmin)' in lk_code and lk_code.index('RevokedAuthSessions')<lk_code.index('!user.IsAdmin')<lk_code.index('TryParseExact')<lk_code.index('db.Invitations.')<lk_code.index('!usable')<lk_code.index('Unprotect(protection')  # 順序：権限→ID検査→行→状態→復号
assert '!row.Disabled && row.RevokedAt is null && row.Expires > now && row.Uses < row.Limit && row.ProtectedToken.Length > 0' in lk_code and 'clock.GetUtcNow()' in lk_code and 'TimeProvider clock' in lk_code  # 有効の条件・TimeProvider
assert 'InvitationIssueService.ProtectorPurpose' in lk_code and 'AuthenticationSession.Hash(token), hash' in lk_code and 'CryptographicException' in lk_code  # 同じ目的で復号し、ハッシュ一致のときだけ返す
assert 'ILogger' not in lk_code and 'Console.' not in lk_code and 'LogInformation' not in lk_code and 'LogWarning' not in lk_code and 'LogError' not in lk_code and 'ILogger' not in lk_ep and 'Console.' not in lk_ep and 'Log' not in lk_ep.replace('Login','')  # ログへ出さない
assert 'DateTime.Now' not in lk_code and 'DateTime.UtcNow' not in lk_code and 'DateTimeOffset.Now' not in lk_code and 'DateTimeOffset.UtcNow' not in lk_code and 'migrationBuilder' not in lk_service  # 時刻はTimeProviderだけ
assert 'catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventAdminStatus.Failed); }' in lk_code and 'e.Message' not in lk_code and 'ToString()' not in lk_code  # 例外の本文を返さない
assert lk_ep.count('r.Token')==1 and 'new { token = r.Token }' in lk_ep and 'CacheControl = "no-store"' in lk_ep and lk_ep.index('QueryString.HasValue')<lk_ep.index('ProfileEditEndpoints.Session')<lk_ep.index('TryEnter')<lk_ep.index('service.ReadAsync(')  # 応答にトークンを出すのは1か所・no-store・クエリ→セッション→流量→権限（DB）
assert lk_ep.count('RequireRateLimiting(EventDetailEndpoints.ReadPolicy)')==2 and '/api/ui/invitations/{id}/link' in lk_ep and '/api/ui/administration/invitations/{id}/link' in lk_ep and 'MapPost' not in lk_ep  # 経路2本・既存の読取政策（IP）・GETだけ
assert 'InvitationLinkUserPermitLimit { get; set; } = 30' in create_endpoints  # ユーザー別 30回/分（暫定値）
assert (root/'tests/Sem.EventAdmin.Checks/InvitationLinkChecks.cs').exists() and 'InvitationLinkChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and '## 招待リンクの表示API（WP23 PR④）' in (root/'docs/ui/INVITATION-ADMINISTRATION-CONNECTION.ja.md').read_text() and '## 招待リンクの表示API（WP23 PR④）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# WP23 PR⑤：本人の招待画面の依頼送信・リンク表示UI（ProductUI/invitation-view.js・authentication.js）。UIだけの変更（Runtime・Storage・Program.cs・wwwrootは変更しない）。送信先は依頼POST1本とリンクGET1本だけ・管理者API（判断・直接発行・失効・台帳リンク）は呼ばない・端末保存／console／URL／DOM属性へ秘密を出さない・二重送信防止・結果不明は同じ操作番号で再送。
iv_ui=(web/'ProductUI/invitation-view.js').read_text()
iv_code=''.join(l for l in iv_ui.splitlines(True) if not l.strip().startswith('//'))
assert iv_code.count("'/api/ui/invitations/requests'")==1 and iv_code.count("method:'POST'")==1 and "'/api/ui/invitations/'+encodeURIComponent(linkId)+'/link'" in iv_code and iv_code.count('fetch(')==4  # 通信は 補足JSON・CSRF・依頼POST・リンクGET の4か所だけ（依頼POSTは1か所・method:'POST' は1つ）
assert '/administration/' not in iv_code and "method:'PUT'" not in iv_code and "method:'DELETE'" not in iv_code and "method:'PATCH'" not in iv_code  # 管理者API（判断・直接発行・失効・台帳リンク）は呼ばない（PR⑥）
assert 'localStorage' not in iv_code and 'sessionStorage' not in iv_code and 'console.' not in iv_code and 'indexedDB' not in iv_code and 'document.cookie' not in iv_code and 'history.' not in iv_code  # 端末保存・console・Cookie・履歴へ出さない
assert "location.origin+'/#/register?invite='+encodeURIComponent(token)" in iv_code and 'input.value=shown.url' in iv_code and "setAttribute('value'" not in iv_code and "createElement('a')" not in iv_code and 'href=' not in iv_code.split('async function showLink',1)[1]  # URLはクライアントで組み立て、入力欄の value プロパティだけ（DOM属性・アンカー・クエリへ出さない）
assert "cache:'no-store',credentials:'same-origin'" in iv_code.split('async function showLink',1)[1].split('function draw',1)[0] and 'TOKEN.test(j.token)' in iv_code and "keys(j,'token')" in iv_code  # リンクGETはno-store・応答はトークン1項目だけで形式を再検査してから表示
assert 'if(!cur||cur.busy||cur.blocked' in iv_code and iv_code.index('cur.busy=true')<iv_code.index('await postRequest(text)') and 'cur.unknown=true;cur.body=text;' in iv_code and 'if(!cur.unknown){' in iv_code  # 二重送信防止（最初のawaitより前にbusy）・結果不明は同じ操作番号・同じ本文で再送（入力は固定）
assert "okShape(r.json,cur.sent)" in iv_code and "j.status==='Pending'&&j.count===b.count&&j.days===b.days" in iv_code  # 成功表示は、送った人数・日数と一致する200だけ（形式違いの200は結果不明）
assert "r.json?.code==='pendingExists'" in iv_code and 'cur.blocked=true' in iv_code and "r.status===429" in iv_code and "r.status===403" in iv_code and 'sub.blocked' in iv_code  # 409 pendingExists／429／403の固定文言。確認待ちがある間はクライアントでも送らない
assert "window.addEventListener('hashchange',()=>{if(location.hash!=='#/invitations/manage')closeLink();})" in iv_code and "window.addEventListener('pagehide',closeLink)" in iv_code and 'shown.actor!==v.actorId' in iv_code  # 画面を離れる・利用者が変わる・pagehideでリンクの表示を破棄
assert 'SemInvitationView.submit({close:()=>dialog.close()' in adapter and "!dialog.dataset.administrativeOrigin" in adapter and "closest('.roster-table button,.profile-qr,.invitation-link-panel')" in adapter and 'SemInvitationView.editor(data)' in adapter  # アダプタ：送信の接続・管理者の編集は対象外・リンク表示中は自動再取得で消さない
iv_render=iv_code.split('function render',1)[1].split('function editor',1)[0].replace('他の依頼の判断・直接発行・全体台帳・緊急失効の接続は後続です','')
iv_editor=iv_code.split('function editor',1)[1].split('let sub=null',1)[0]
assert '未接続' not in iv_render and '未接続' not in iv_editor  # 本人側に「未接続」案内は残さない（通知はWP25 PR①で受信箱へ接続済み）
assert iv_render.count('管理者へ通知します（受信箱のほか、各管理者の通知設定に応じてPush・メールでも届きます。既読・到達は確認しません）')==1 and iv_editor.count('管理者へ通知します（受信箱のほか、各管理者の通知設定に応じてPush・メールでも届きます。既読・到達は確認しません）')==1  # WP25 PR②：受信箱だけを述べ、Push・メール・既読・到達は保証しない
assert (root/'scripts/invitation-write-browser.cjs').exists() and 'invitation-write-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_INVITATION_WRITE: '1'" in workflow and '## 本人の招待画面の依頼送信・リンク表示UI（WP23 PR⑤）' in (root/'docs/ui/INVITATION-ADMINISTRATION-CONNECTION.ja.md').read_text() and '本人の招待画面の依頼送信・リンク表示UI（WP23 PR⑤）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# WP23 PR⑥：管理者の招待管理UI（ProductUI/invitation-administration-view.js・authentication.js）。UIだけの変更（Runtime・Storage・Program.cs・wwwrootは変更しない）。送信先は判断・直接発行・失効のPOST3本だけ・リンクGETは管理者APIの1本・端末保存／console／URL／DOM属性へ秘密を出さない・二重送信防止・結果不明は同じ操作番号で再送・成功は形式検査済みの200だけ・自動再取得の間隔と回数は変えない。
import re as _ia
ia_ui=(web/'ProductUI/invitation-administration-view.js').read_text()
ia_code=''.join(l for l in ia_ui.splitlines(True) if not l.strip().startswith('//'))
assert ia_code.count('fetch(')==3 and ia_code.count("method:'POST'")==1 and all(f"method:'{m}'" not in ia_code for m in ('PUT','DELETE','PATCH'))  # 通信は CSRF・確定POST・リンクGET の3か所だけ（POSTは1か所）
assert set(_ia.findall(r"'(/api/[^']*)'",ia_code))=={'/api/auth/csrf','/api/ui/administration/invitations'} and "const API='/api/ui/administration/invitations'" in ia_code  # 通信先の根は CSRF と 管理者の招待API だけ（本人側のAPI・他のAPIを呼ばない）
assert ia_code.count("url:API+'/direct'")==1 and '/decision' not in ia_code and ia_code.count("url:API+'/'+encodeURIComponent(cur.id)+'/revoke'")==1 and ia_code.count("API+'/'+encodeURIComponent(linkId)+'/link'")==1  # 確定の送信先は直接発行・失効の2本、リンクGETは1本（それぞれ1か所）。依頼の判断は承認待ちボックスだけ（この画面には置かない）
for secret in ('localStorage','sessionStorage','console.','indexedDB','document.cookie','history.'):
    assert secret not in ia_code, secret  # 端末保存・console・Cookie・履歴へ出さない（模擬認証・localStorageの失効保管庫を使わない）
link_code=ia_code.split('async function showLink',1)[1].split("window.addEventListener('hashchange'",1)[0]
assert "location.origin+'/#/register?invite='+encodeURIComponent(token)" in link_code and 'input.value=shown.url' in link_code and "setAttribute('value'" not in link_code and "createElement('a')" not in link_code and 'href=' not in link_code  # URLはクライアントで組み立て、入力欄の value プロパティだけ（DOM属性・アンカー・クエリへ出さない）
assert "cache:'no-store',credentials:'same-origin'" in link_code and 'TOKEN.test(j.token)' in link_code and "keys(j,'token')" in link_code and 'if(!card.isConnected)return' in link_code  # リンクGETはno-store・応答はトークン1項目だけで形式を再検査・遅れた応答は描き直された画面へ出さない
assert "window.addEventListener('hashchange',()=>{if(!shown||location.hash!==shown.route)closeLink();})" in ia_code and "window.addEventListener('pagehide',closeLink)" in ia_code and 'shown.actor!==v.actorId' in ia_code and 'shown.route!==location.hash' in ia_code  # 画面を離れる・利用者が変わる・pagehideでリンクの表示を破棄
assert 'data-invitation-show' in ia_code and ia_code.count('showLink(b,v.actorId')==1  # リンクの取得は「リンクを表示」ボタンのクリックだけ（描画・自動再取得では呼ばない）
submit_code=ia_code.split('async function submit(env)',1)[1].split('function closeEditor',1)[0]
assert 'if(!cur||cur.busy||!root||!button)return' in submit_code and submit_code.index('cur.busy=true')<submit_code.index('await post(')  # 二重送信防止（最初のawaitより前にbusy）
assert 'cur.unknown=true;cur.body=text;' in submit_code and 'if(!cur.unknown){' in submit_code and 'cur.operationId=uuid()' in submit_code and submit_code.index('cur.operationId=uuid()')<submit_code.index('await post(')  # 結果不明は同じ操作番号・同じ本文で再送（入力は固定）。操作番号は検査を通った新しい送信ごとに作る
assert 'const good=r.status===200&&okShape(cur,r.json)' in submit_code and "keys(j,'id,revokedAt,state')" in ia_code and "keys(i,'createdAt,expiresAt,id,limit,uses')" in ia_code and "i.limit===cur.expect.count&&i.uses===0" in ia_code  # 成功表示は、形式検査済み（送った人数・判断・対象と一致）の200だけ（形式違いの200は結果不明）
for needle in ("r.status===400","r.status===403","r.status===404","r.status===429","code==='requestDecided'","code==='alreadyRevoked'","code==='requestInvalid'","code==='requesterInactive'","if(r.status===401){closeLink();env.unauthorized();return;}"):
    assert needle in submit_code, needle  # 各エラーの固定文言（409 requestDecided／alreadyRevokedは最新を再取得して案内・401はログインへ）
assert submit_code.count("env.saved(")==3 and "refreshWith=t=>{flash=t;env.close();env.saved('refresh');}" in submit_code  # 一覧の再取得は成功・409／404のあとの各1回だけ（送信中に閉じたときの再取得を含めて3か所）
for gone in ('入力の確認のみです','リンク未接続','登録用リンクの表示は未接続','確定・保存・通知は未接続','確定保存は未接続','発行・保存・通知は未接続','記録の参照と未送信入力だけで','ここではリンクを発行・失効しません'):
    assert gone not in ia_code, gone  # 管理者側の古い「未接続」案内を残さない
assert '登録済みのユーザーには影響しません' in ia_code and '未接続' not in ia_code.replace('プロフィールの編集などはまだ接続していません','') and ia_code.count('依頼者の受信箱へ結果を通知します（Push・メールは送らず、既読・到達は確認しません）')==0 and ia_code.count('直接発行では通知を作成しません')==3 and '依頼は管理者向け通知でも知らせます' in ia_code and '「承認待ちボックス」で承認して行います' in ia_code  # 緊急失効は新規登録だけを止める旨と、通知（WP25 PR②）は受信箱だけを述べPush・メール・既読・到達を保証しない
assert 'SemInvitationAdministration.submit({close:()=>dialog.close(),unauthorized:guardedExpiry()' in adapter and adapter.count('window.SemInvitationAdministration.closeEditor()')==2 and 'window.SemInvitationAdministration.sendable()' in adapter and 'open:openAdministrativeInvitation,load:n=>{administrationPage=n;refresh();},unauthorized:guardedExpiry()' in adapter  # アダプタ：確定の接続・取消／閉鎖での入力破棄・確定ボタンの有効化・リンク表示の401
assert adapter.count('setInterval(()=>autoTick(false),7500)')==1 and 'Date.now()-autoAt<5000' in adapter and adapter.count("closest('.roster-table button,.profile-qr,.invitation-link-panel')")==1  # 自動再取得の間隔（7.5秒・最短5秒）と回数は変えず、リンク表示中は消さない
assert 'SemInvitationAdministration' not in (web/'ProductUI/invitation-view.js').read_text() and '/administration/' not in iv_code  # 本人側のJSは管理者APIを呼ばない
assert (root/'scripts/invitation-admin-write-browser.cjs').exists() and 'invitation-admin-write-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_INVITATION_ADMIN_WRITE: '1'" in workflow and '## 管理者の招待管理UI（WP23 PR⑥）' in (root/'docs/ui/INVITATION-ADMINISTRATION-CONNECTION.ja.md').read_text() and '管理者の招待管理UI（WP23 PR⑥）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# WP22 PR②：全体管理者の権限の変更UI（admin-users-view.js）。UI境界：送信先は権限の保存（POST /api/ui/admin/users/roles）だけ・端末保存なし・二重送信防止・成功表示の条件・削除／特権移譲の入口なし。DTO・サーバー・Storage・wwwrootは変えない。
import re as _re
# 権限の保存はユーザー一覧ページ（T29 PR-5〜7。PR-8でサービス管理の編集モード側の権限の下書き・保存を撤去）の1か所だけ。
role_ui=''.join(l for l in (admin_view.split(' // ---- 全体管理者の権限（WP22 PR②） ----',1)[1].split(' // ---- テーマ（WP22 PR⑥） ----',1)[0]+' async function doRole'+admin_view.split(' async function doRole',1)[1].split('\n }\n',1)[0]).splitlines(True) if not l.strip().startswith('//'))
assert 'site.roles' not in admin_view and 'rApply' not in admin_view and 'openRole' not in admin_view and 'reloadRoles' not in admin_view and 'roleSubmit' not in admin_view  # T29 PR-8：サービス管理の編集モードの権限の下書きは残さない
post_urls=_re.findall(r"postJson\('([^']+)'",admin_view)
assert sorted(post_urls)==['/api/ui/admin/users/roles','/api/ui/part-presets','/api/ui/profile-questions','/api/ui/site-settings','/api/ui/themes'] and admin_view.count("'/api/ui/admin/push-service'")==1 and admin_view.count("'/api/ui/admin/users/roles'")==1 and admin_view.count("'/api/ui/site-settings'")==1 and admin_view.count("'/api/ui/themes'")==1  # 保存の送信先は5つの確定要求だけ（権限・サイト設定・テーマの送信先は各1か所。サービス全体のPush配信の状態はGETの1か所だけで、保存しない）
assert admin_view.count("method:'POST'")==5 and "method:'DELETE'" not in admin_view and "method:'PUT'" not in admin_view and "method:'PATCH'" not in admin_view  # 書込みは確定要求・復旧API・サービス全体の復旧（SemServiceRestoreView）・承認待ちボックスの削除／復旧の判断（SemApprovalsView）のPOSTだけ
for other in (web/'ProductUI').glob('*.js'):
    assert other.name=='admin-users-view.js' or '/api/ui/admin/users/roles' not in other.read_text(), other  # 権限の保存は専用ビューだけ
assert _re.findall(r"label:'([^']+)',st:",admin_view)==['サイト設定','プリセット','プロフィールの追加設問']  # 保存順：サイト設定→プリセット→プロフィールの追加設問（サイト設定が最初。権限はユーザー一覧ページだけ）
commit_src=admin_view.split('async function commit(){',1)[1].split('// 他の画面・操作で版が進んだとき',1)[0]
assert 'if(!s?.editing||s.busy||' in commit_src and commit_src.index('s.busy=true')<commit_src.index('await p.post(')  # 二重送信防止：送信中は再入せず、最初のawaitより前にbusyにする
assert "r.status===200&&keys(v,'users')" in role_ui and 'v.users[0].id===f.row.id&&v.users[0].isAdmin===want' in role_ui and 'v.users.length===1' in role_ui  # 成功表示は、200で送った変更と同じ利用者・値の応答だけ（形式違いの200は結果不明）
assert 'expectedIsAdmin:f.row.isAdmin,isAdmin:want' in role_ui and 'acct-roles-edit' not in admin_view and 'uuid()' in admin_view  # 変更した行だけを送り、期待値は読み込み時の値。operationIdはクライアントで生成
assert 'localStorage' not in role_ui and 'sessionStorage' not in role_ui and 'console.' not in role_ui and not _re.search(r'\.email\b|\bemail:',role_ui)  # 端末保存・console・メールを使わない（DTOは真偽だけ）
assert 'privileged' in role_ui and 'emailConfirmed' in role_ui and 'recoveryActive' in role_ui and 'selfBox?.checked' in role_ui and 'admin-role-self-confirm' in admin_view  # 付与資格（特権・停止・メール未確認・復旧中）と自己降格の確認はクライアントでも持つ
assert "keys(u,'canRecover,displayName,emailConfirmed,enabled,eventAdmin,id,isAdmin,lastLoginAt,privileged,recovery,registeredAt,self')" in admin_view  # 読み取り投影のDTOは変えない
for forbidden in ('アカウントを削除','delete-account','account-delete','特権の移譲','transfer'):
    assert forbidden not in admin_view, forbidden  # アカウント削除・特権移譲の入口を作らない
assert '提供しません' in admin_view and '「承認待ちボックス」で承認して行います' in (web/'ProductUI/invitation-administration-view.js').read_text()  # 未接続文言：権限は接続済み・削除は提供しない
assert '.invitation-admin-ledger button' in admin_view and 'button:not(.account-name)' not in admin_view and "'/api/ui/admin/users/roles'" not in program  # 編集中も復旧・ページ送りは無効のまま。Program.csには出ない
assert (root/'scripts/service-settings-browser.cjs').exists() and 'service-settings-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_SERVICE_SETTINGS: '1'" in workflow and '## 権限の変更UI（WP22 PR②）' in (root/'docs/ui/ADMIN-USERS-CONNECTION.ja.md').read_text() and '## 全体管理者の権限変更UI（WP22 PR②）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# WP22 PR④：サイト設定（サイト名・説明）のUI（admin-users-view.js・authentication.js）。UI境界：送信先は site-settings の保存と読取だけ・端末保存なし・二重送信防止・成功表示の条件・下書きプレビューは送信しない。Runtime・Storage・wwwrootは変えない。
site_ui=''.join(l for l in admin_view.split(' // ---- サイト設定（WP22 PR④） ----',1)[1].split(' // ---- サービス全体のPush配信の状態（読取専用。GET /api/ui/admin/push-service。切り替えは無く、VAPID設定の有無で決まる） ----',1)[0].splitlines(True) if not l.strip().startswith('//'))
auth_src=(web/'ProductUI/authentication.js').read_text()
assert "'/api/ui/site-settings/editor'" in site_ui and "'/api/ui/site-settings'" not in site_ui and "method:'POST'" not in site_ui and site_ui.count('fetch(')==1  # 区画のコードの通信は編集用GETの1か所だけ（保存は共通の postJson 経由で、parts() の1か所）
assert 'previewNow' in site_ui and 'postJson' not in site_ui and 'previewFn' in site_ui  # 下書きプレビューはヘッダーの描き直しだけ（通信なし）
assert 'localStorage' not in site_ui and 'sessionStorage' not in site_ui and 'console.' not in site_ui and 'indexedDB' not in site_ui  # 端末保存・consoleを使わない
assert "r.status===200&&keys(v,'dailyDigestHourJst,dailyDigestMinuteJst,deliveryRetentionDays,description,name,version')&&Number.isSafeInteger(v.dailyDigestHourJst)&&v.dailyDigestHourJst>=0&&v.dailyDigestHourJst<=23&&Number.isSafeInteger(v.dailyDigestMinuteJst)&&v.dailyDigestMinuteJst>=0&&v.dailyDigestMinuteJst<=59&&(sent.dailyDigestHourJst===undefined||(v.dailyDigestHourJst===sent.dailyDigestHourJst&&v.dailyDigestMinuteJst===sent.dailyDigestMinuteJst))&&Number.isSafeInteger(v.deliveryRetentionDays)&&v.deliveryRetentionDays>=-1&&v.deliveryRetentionDays<=DAYS_MAX&&(sent.deliveryRetentionDays===undefined||v.deliveryRetentionDays===sent.deliveryRetentionDays)&&v.name===sent.name&&v.description===sent.description" in site_ui and 'v.version>=sent.expectedVersion+1' in site_ui  # 成功表示は、200で送った名前・説明・（送ったなら）保持日数と同じ値・版が進んだ応答だけ（形式違いの200は結果不明）
# 送信記録の保持日数の欄（固定mockの骨格の後ろへ1つの塊として足す。変更したときだけ送る。減らす保存は画面内の確認文。confirm()は使わない）
assert "!keys(v,'dailyDigestHourJst,dailyDigestMinuteJst,deliveryRetentionDays,description,name,version')||!Number.isSafeInteger(v.dailyDigestHourJst)||v.dailyDigestHourJst<0||v.dailyDigestHourJst>23||!Number.isSafeInteger(v.dailyDigestMinuteJst)||v.dailyDigestMinuteJst<0||v.dailyDigestMinuteJst>59||!Number.isSafeInteger(v.deliveryRetentionDays)||v.deliveryRetentionDays<-1||v.deliveryRetentionDays>DAYS_MAX||" in site_ui  # 編集用GETの応答検査：キー・型・範囲のどれかが違えば失敗（演算子の優先順位で素通りしない）
assert "...ssWire(s.ss.draft),...ssDaysWire()" in admin_view and "const ssDaysWire=()=>ssDaysDirty()?{deliveryRetentionDays:ssDays(site.ss.draft)}:{};" in site_ui and "const ssWire=d=>({name:d.name.trim(),description:d.description.trim()});" in site_ui  # 保持日数は変更したときだけ本文へ足す（名前・説明だけの保存は項目なし＝サーバーは現在値を保つ）
assert "const DAYS_MAX=2147483647" in site_ui and "/^-?\\d{1,12}$/" in site_ui and "n>=-1&&n<=DAYS_MAX?n:null" in site_ui and "r.deliveryRetentionDays=SF.deliveryRetentionDays" in site_ui  # 整数以外・-2以下・int上限超は送らずその場でエラー
assert "保持日数を減らすと、期限を過ぎた送信記録が消えます。元に戻せません。" in site_ui and "ssRank=n=>n===-1?Infinity:n" in site_ui and "ssRank(n)<ssRank(t.base.deliveryRetentionDays)" in site_ui  # 減らす（-1＝無制限から有限値も含む）保存の確認文
assert "if(ssNeedsConfirm()&&!s.ss.confirmed){s.ss.confirming=true;" in admin_view and "confirm(" not in site_ui and "window.confirm" not in site_ui  # 確認は画面内（ブラウザー標準のconfirmは使わない）。保存前に出す
assert 'id="site-retention"' in site_ui and 'id="site-retention-days"' in site_ui and 'type="number" step="1" min="-1"' in site_ui and 'id="site-retention-confirm"' in site_ui and 'role="alertdialog"' in site_ui  # 欄・確認文のDOM（#site-retention は固定mockの骨格に含めない）
assert '-1＝無制限、0＝残さない（送信期限が過ぎた記録を1時間ごとの削除で消します。業務メールは最大24時間残ります）。既定は90日です。強制送信の理由・重複防止の記録は消えません。' in site_ui  # 説明文
assert 'expectedVersion:s.ss.base.version' in admin_view and 'ssWire(s.ss.draft)' in admin_view and 'uuid()' in admin_view  # 期待版は編集用GETの版。送るのは trim 後の名前・説明。operationIdはクライアントで生成
assert 'SITE_TOAST' in site_ui and 'サービス名は必須です（60文字以内）。表示説明は80文字以内です。' in site_ui and 'ssCheck' in admin_view  # 必須・字数はUIで先に止める（mockのtoast文言）
assert 'siteVersion' in site_ui and 'site-reload' in site_ui and 'reloadSite' in site_ui  # 409 siteVersion は下書きを保ち、最新を読み込む
assert ".insertAdjacentHTML('afterend',site.ss.failed?siteFailedPanel():sitePanel())" in admin_view  # 区画は見出しの直後
assert "'/api/ui/site'" in auth_src and 'siteInfo' in auth_src and 'previewSite' in auth_src and 'person&&sitePreview' in auth_src and 'person&&siteInfo' in auth_src  # ブランドの説明は /api/ui/site のメモリキャッシュ（認証後だけ）。ログイン前は既定のまま
assert 'siteInfo=null;sitePreview=null;' in auth_src.split('function login(){',1)[1][:80] and 'previewFn?.(null,null)' in admin_view.split('function reset(){',1)[1][:80] and 'previewFn?.(null,null)' in admin_view.split('function discard(){',1)[1][:80]  # ログイン画面・離脱・pagehideで下書きのプレビューとキャッシュを捨てる
for other in (web/'ProductUI').glob('*.js'):
    assert other.name=='admin-users-view.js' or '/api/ui/site-settings' not in other.read_text(), other  # サイト設定のAPIは専用ビューだけ
    assert other.name=='authentication.js' or "'/api/ui/site'" not in other.read_text(), other  # 公開用の読取はアダプタだけ
assert "SEM_FOCUSED_SERVICE_SETTINGS: '1'" in workflow and 'siteSection' in (root/'scripts/service-settings-browser.cjs').read_text() and '## サイト設定UI（WP22 PR④）' in (root/'docs/ui/ADMIN-USERS-CONNECTION.ja.md').read_text() and 'サイト設定UI（WP22 PR④）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# WP22 PR⑥：テーマ（サイトの既定テーマ・テーマ定義）のUI（admin-users-view.js・appearance-view.js）。UI境界：送信先は themes の保存と編集用読取（と本人の編集用読取）だけ・端末保存なし・二重送信防止・成功表示の条件・プレビューは送信しない・編集モードに入るときだけ読む。Runtime・Storage・Program.cs・wwwrootは変えない。
theme_ui=''.join(l for l in admin_view.split(' // ---- テーマ（WP22 PR⑥） ----',1)[1].split(' // ---- 復旧API ----',1)[0].splitlines(True) if not l.strip().startswith('//'))
appearance_src=(web/'ProductUI/appearance-view.js').read_text()
assert "'/api/ui/themes/editor'" in theme_ui and "'/api/ui/appearance/editor'" in theme_ui and theme_ui.replace("'/api/ui/themes/editor'",'').count("'/api/ui/themes'")==1 and "method:'POST'" not in theme_ui and theme_ui.count('fetch(')==2 and theme_ui.count('postJson(')==1  # 区画のコードの通信は編集用GET（テーマ・本人）の2か所だけ（保存は共通の postJson 経由で、themeCommit() の1か所）
assert 'themePreview' in theme_ui and 'A.preview(' in theme_ui and 'A.restore()' in theme_ui  # 下書きプレビューは SemAppearanceView の重ね描きだけ（通信なし）
assert 'localStorage' not in theme_ui and 'sessionStorage' not in theme_ui and 'console.' not in theme_ui and 'indexedDB' not in theme_ui  # 端末保存・consoleを使わない
assert 'readThemes(' in admin_view.split(' async function themeLoad(){',1)[1].split(' function themeCancel(){',1)[0] and 'readThemes(' not in admin_view.split(' async function enter(scope,auto){',1)[1].split(' // 編集モードを終える。',1)[0] and 'readThemes(' not in auth_src and 'readPersonal(' not in auth_src and 'themes/editor' not in auth_src  # 編集用GETは編集モードに入るときだけ（画面表示・自動再取得の読取に足さない）
assert 'tValid(v,true)' in theme_ui and 'v.created.length!==fresh.length' in theme_ui and 'x.version!==u.expectedVersion+1' in theme_ui and 'sent.deleted.some(x=>byId.has(x.id))' in theme_ui  # 成功表示は、200で送った内容が保存後の状態に現れている応答だけ（形式違いの200は結果不明）
assert "'new-'+(++n)" in theme_ui and 'expectedVersion:x.id?x.version:0' in theme_ui and 'expectedVersion:t.base.site.version' in theme_ui and 'uuid()' in theme_ui  # 新規はkey・既存は読込時の版・サイト既定は読込時の版。operationIdはクライアントで生成
assert 'THEME_INUSE' in theme_ui and '使用中のテーマは削除できません。先に設定を変更してください。' in theme_ui and 'themeInUseRestore' in theme_ui and 'THEME_RELOAD' in theme_ui and 'reloadThemes' in theme_ui  # 使用中の削除はmockの文言。409 themeInUse は下書きへ戻す。themeVersion／siteVersion は最新を読み込む
assert 'テーマ名を指定してください' in theme_ui and '色を選択してください' in theme_ui and 'THEME_CUSTOM_MAX=40' in theme_ui and 'THEME_NAME_MAX=30' in theme_ui and 'themeListError' in admin_view  # 空・長さ・色・件数はUIで先に止める（mockの文言）
assert ".insertAdjacentHTML('afterend',themePanel())" in admin_view and "'#admin-profile-questions'" in admin_view  # 区画は追加設問の直後（サイトの既定テーマ→テーマ定義の順）
assert 'function preview(' in appearance_src and 'function restore(' in appearance_src and 'preview,restore' in appearance_src and 'fetch(' not in appearance_src.split('function preview(',1)[1].split('const copy=',1)[0] and 'previewing=null;' in appearance_src.split('function reset(){',1)[1][:40] and 'previewing=null;' in appearance_src.split('function apply(',1)[1][:120]  # 重ね描きはメモリだけ（apply・reset で必ず外れる。通信しない）
assert 'SemAppearanceView?.restore()' in admin_view.split('function reset(){',1)[1][:200] and 'SemAppearanceView?.restore()' in admin_view.split('function discard(){',1)[1][:200] and 'SemAppearanceView?.restore()' in admin_view.split(' function themeCancel(){',1)[1].split(' async function themeCommit(){',1)[0]  # 取消・離脱・ログアウト・401・pagehide で確定値へ戻す
for other in (web/'ProductUI').glob('*.js'):
    assert other.name=='admin-users-view.js' or "'/api/ui/themes" not in other.read_text(), other  # テーマのAPIは専用ビューだけ
assert "SEM_FOCUSED_THEME_SETTINGS: '1'" in workflow and (root/'scripts/theme-settings-browser.cjs').exists() and 'theme-settings-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text() and '## テーマ設定UI（WP22 PR⑥）' in (root/'docs/ui/ADMIN-USERS-CONNECTION.ja.md').read_text() and 'テーマ設定UI（WP22 PR⑥）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# Push購読の登録API（WP24 PR①。サーバーのみ・UI未接続）。config（GET）・status／登録（POST）の3本・実認証モード（MapSemEventCreation経由）だけ・Program.cs不変・通常セッション・BEGIN IMMEDIATE・
# PushDevicesを書く経路（Sem.Web内）はこのサービスだけ・鍵は目的別Data Protectionで暗号化して固定時間比較・endpointは許可ホストの完全一致・監査へendpoint／鍵／SessionHashを書かない・
# ログ／Console／通信／生SQLなし・TimeProviderのみ・migrationなし。
ps_rules=(web/'Runtime/PushDeviceRules.cs').read_text()
ps_service=(web/'Runtime/PushDeviceService.cs').read_text()
ps_endpoints=(web/'Runtime/PushEndpoints.cs').read_text()
def _push_code(text): return ''.join(l for l in text.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
ps_rules_code,ps_code,ps_ep=_push_code(ps_rules),_push_code(ps_service),_push_code(ps_endpoints)
assert 'MapSemPush' in create_endpoints and 'AddScoped<PushDeviceService>' in create_endpoints and all(w not in program for w in ('MapSemPush','PushDeviceService','PushEndpoints'))  # 明示認証モードの登録（MapSemEventList→MapSemEventCreation）だけに載り、demoと製品Program.csには現れない
assert ps_ep.count('MapGet(')==2 and 'MapGet(WorkerPath' in ps_ep and ps_ep.count('MapPost(')==4 and '"/api/ui/push/config"' in ps_ep and '"/api/ui/push/current/status"' in ps_ep and '"/api/ui/push/current"' in ps_ep and '"/api/ui/push/current/unregister"' in ps_ep and '"/api/ui/push/current/release"' in ps_ep and ps_ep.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==5  # API5本（PR④でService Worker配信のMapGet1本を追加。認証不要の静的ファイルでレート制限政策の対象外）だけ・IP別の既存政策（PR②で解除・releaseを追加）
assert 'SEM_PUSH_VAPID_PUBLIC_KEY' in ps_ep and 'PushDeviceRules.ValidPublicKey(configuration[PublicKeySetting])' in ps_ep and 'IsValidP256Point' in ps_rules_code and 'ECCurve.NamedCurves.nistP256' in ps_rules_code and 'ImportParameters' in ps_rules_code  # 公開鍵は設定から読み、nistP256の有効点だけ返す
assert ps_ep.count('"no-store"')==2 and ps_ep.count('QueryString.HasValue')==2 and ps_ep.count('ProfileEditEndpoints.Session')==2 and ps_ep.count('JsonPostBoundary.ReadAsync')==1 and 'BodyLimit = 4 * 1024' in ps_ep  # no-store・クエリ400・共通のセッション・境界（4KiB）。POSTは共通の流れ1本
assert 'PushRegisterUserPermitLimit { get; set; } = 10' in create_endpoints and 'PushStatusUserPermitLimit { get; set; } = 30' in create_endpoints and 'TryEnter("push-"' in ps_ep  # ユーザー別 登録10・状態30回/分
_post=ps_ep.split('static async Task Post<T>(',1)[1].split('static Task Status(',1)[0]
assert _post.index('QueryString.HasValue')<_post.index('JsonPostBoundary.ReadAsync')<_post.index('ProfileEditEndpoints.Session')<_post.index('UserAllowed(')<_post.index('parse(document.RootElement)')<_post.index('await run(')  # クエリ→境界→セッション→流量→入力検査→処理
assert 'ProtectorPurpose = "Sem.Push.Subscription.v1"' in ps_code and 'protection.CreateProtector(ProtectorPurpose)' in ps_code and ps_code.count('.Protect(')==2 and ps_code.count('.Unprotect(')==4 and 'FixedTimeEquals' in ps_code and 'Same(p, input.P256dh) & Same(a, input.Auth)' in ps_code  # 鍵は目的別Data Protectionで暗号化・復号して固定時間比較（両方を評価）
assert 'BeginTransaction(deferred: false)' in ps_code and ps_code.count('RollbackAsync')>=3 and 'SqliteConstraintUnique = 2067' in ps_code and 'SessionCoreAsync(s, ct)' in ps_code and 'DeviceLimit = 20' in ps_code  # BEGIN IMMEDIATE・全体Rollback・一意索引違反は409・セッション再確認・上限20
_core=ps_code.split('async Task<PushRegisterResult> RegisterCoreAsync',1)[1]
assert _core.index('SessionCoreAsync(s, ct)')<_core.index('Compare(existing.P256dh')<_core.index('"binding"')<_core.index('Unchanged')<_core.index('RemoveRange(sameSession)')<_core.index('DeviceLimit')<_core.index('"limit"')<_core.index('db.PushDevices.Add(')<_core.index('new Audit {')  # 順序：セッション→鍵照合（不一致=binding・同一=変更なし）→同セッションの別行削除→上限→挿入→監査
assert ps_code.count('db.PushDevices.Add(')==1 and ps_code.count('new Audit {')==6 and ps_code.count('db.PushDevices.Remove(')==5 and ps_code.count('db.PushDevices.RemoveRange(')==3 and 'ExecuteUpdate' not in ps_code and 'ExecuteDelete' not in ps_code and 'db.Users.Add' not in ps_code and 'UserManager' not in ps_code and 'db.Messages' not in ps_code and 'PartStartPreferences' not in ps_code  # 端末行の挿入・削除と監査（登録・解除・release・T40 PR-1の個別解除／一括解除）だけ
_audit=ps_code.split('new Audit {',1)[1].split('});',1)[0]
assert all(w not in _audit for w in ('Endpoint','P256dh','Auth','input','SessionHash','Stamp')) and 'ActorId = s.UserId' in _audit and 'EntityId = id' in _audit and 'AuditRegistered = "PushDeviceRegistered"' in ps_code and 'AuditRebound = "PushDeviceRebound"' in ps_code  # 監査はActorIdと端末Idだけ（endpoint・鍵・SessionHashを書かない）
for _a in ps_code.split('new Audit {')[1:]:
    _b=_a.split('});',1)[0]
    assert all(w not in _b for w in ('Endpoint','P256dh','Auth','input','SessionHash','Stamp','endpoint')) and 'ActorId = s.UserId' in _b and 'EntityId' in _b  # 3種の監査とも ActorId と端末Idだけ
assert 'AuditUnregistered = "PushDeviceUnregistered"' in ps_code and 'AuditReleased = "PushDeviceReleased"' in ps_code and 'PushUnregisterUserPermitLimit { get; set; } = 30' in create_endpoints and 'PushReleaseUserPermitLimit { get; set; } = 30' in create_endpoints  # PR②：解除・release 各30回/分・監査種別
_un=ps_code.split('public Task<EventAdminStatus> UnregisterAsync',1)[1].split('public Task<EventAdminStatus> ReleaseAsync',1)[0]
assert 'd.Endpoint == endpoint && d.UserId == s.UserId && d.SecurityStamp == s.Stamp && d.SessionHash == s.SessionHash' in _un  # 解除はEndpoint・UserId・SecurityStamp・SessionHashの全一致だけ
_rl=ps_code.split('public Task<EventAdminStatus> ReleaseAsync',1)[1].split('async Task<EventAdminStatus> RemoveAsync',1)[0]
assert 'Compare(row.P256dh, row.Auth, input) != KeyState.Match' in _rl and 'UserId' not in _rl.split('db.PushDevices.Remove(')[0]  # releaseは両鍵の復号・固定時間比較が一致した行だけ（所有者・セッションは条件にしない）
_rm=ps_code.split('async Task<EventAdminStatus> RemoveAsync',1)[1]
assert 'BeginTransaction(deferred: false)' in _rm and _rm.index('SessionCoreAsync(s, ct)')<_rm.index('await core()') and _rm.count('RollbackAsync')>=3  # 削除系もBEGIN IMMEDIATE・セッション再確認・巻き戻し
_ls=login_endpoints_code if 'login_endpoints_code' in globals() else (root/'src/Sem.Authentication/ApplicationLoginEndpoints.cs').read_text()
assert 'db.PushDevices.RemoveRange(await db.PushDevices.Where(d => d.UserId == id && d.SessionHash == hash)' in _ls  # 既存ログアウトは現セッションの端末行だけを削除（PR②で検査固定）
assert all(f'"{_x}"' in ps_rules_code for _x in ('fcm.googleapis.com','updates.push.services.mozilla.com','web.push.apple.com')) and 'AllowedHosts.Contains(uri.Host, StringComparer.Ordinal)' in ps_rules_code and 'uri.AbsoluteUri != text' in ps_rules_code and 'UriHostNameType.Dns' in ps_rules_code and 'EndpointMax = 2048' in ps_rules_code and 'Port == 443' in ps_rules_code and '*' not in ''.join(l for l in ps_rules_code.splitlines() if 'AllowedHosts =' in l)  # endpoint：許可ホスト3つの完全一致・AbsoluteUri完全一致・https・443・DNS名のみ（ワイルドカード・IP・localhostを許さない）
for _name,_src in (('rules',ps_rules_code),('service',ps_code),('endpoints',ps_ep)):
    assert 'ILogger' not in _src and 'LogInformation' not in _src and 'LogWarning' not in _src and 'LogError' not in _src and 'Console.' not in _src, _name  # ログへ入力値・鍵を書かない
    assert 'HttpClient' not in _src and 'IHttpClientFactory' not in _src and 'WebRequest' not in _src and 'Socket' not in _src and 'FromSql' not in _src and 'SqlQuery' not in _src and 'ExecuteSql' not in _src, _name  # 外部通信（endpointへの接続）・生SQLを持たない
    assert 'DateTime.Now' not in _src and 'DateTime.UtcNow' not in _src and 'DateTimeOffset.Now' not in _src and 'DateTimeOffset.UtcNow' not in _src, _name  # 時刻はTimeProviderだけ
assert 'clock.GetUtcNow()' in ps_code and 'TimeProvider clock' in ps_code and 'migrationBuilder' not in ps_service+ps_endpoints+ps_rules  # TimeProviderのみ・migrationなし
for _f in sorted(web.rglob('*.cs')):
    if any(part in ('bin','obj') for part in _f.parts) or _f.name=='PushDeviceService.cs': continue
    _t=_f.read_text()
    assert not _rre.search(r'PushDevices\s*\.\s*(Add|AddAsync|AddRange|Update|Remove|RemoveRange|ExecuteUpdate|ExecuteDelete)|new\s+PushDevice\b|(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM)\s+"?PushDevices',_t), _f  # Sem.Webで端末行を書く経路は登録サービスだけ（ログアウト・認証復旧の削除はSem.Authentication側の既存経路）
    assert 'PushDeviceService' not in _t or _f.name in ('EventCreationEndpoints.cs','PushEndpoints.cs','PushDeviceEndpoints.cs','PushDeviceTestService.cs','NotificationWorker.Content.cs'), _f  # サービスの利用箇所（ワーカーは静的な OpenProtected だけ。T71 PR③b）は登録とエンドポイント（T40 PR-1の端末管理を含む）だけ
assert (root/'tests/Sem.Push.Checks/PushChecks.cs').exists() and all(f'PushChecks.{n}()' in (root/'tests/Sem.Push.Checks/Program.cs').read_text() for n in ('RunAsync','RunConcurrencyAsync','RunRollbackAsync','RunLimitsAsync','RunRemovalAsync','RunRemovalConcurrencyAsync','RunRemovalRollbackAsync','RunRemovalLimitsAsync')) and ci_runs('Sem.Push.Checks') and '## Push購読の登録API（WP24 PR①）' in (root/'docs/ui/PUSH-DEVICE-CONNECTION.ja.md').read_text() and '## Push購読の登録API（WP24 PR①）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and '## Push購読の解除とrelease（WP24 PR②）' in (root/'docs/ui/PUSH-DEVICE-CONNECTION.ja.md').read_text() and '## Push購読の解除とrelease（WP24 PR②）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and (root/'tests/Sem.Push.Checks/PushChecks.Removal.cs').exists()  # 検査・CI・文書が追随している
assert (root/'tests/Sem.Push.Checks/PushChecks.cs').exists() and all(f'PushChecks.{n}()' in (root/'tests/Sem.Push.Checks/Program.cs').read_text() for n in ('RunAsync','RunConcurrencyAsync','RunRollbackAsync','RunLimitsAsync')) and ci_runs('Sem.Push.Checks') and '## Push購読の登録API（WP24 PR①）' in (root/'docs/ui/PUSH-DEVICE-CONNECTION.ja.md').read_text() and '## Push購読の登録API（WP24 PR①）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・CI・文書が追随している
# 本人の購読端末の管理API（T40 PR-1。サーバーのみ・UI未接続・migrationなし）。一覧（GET）・個別解除・ほかの端末の一括解除（POST）の3本を別ファイル PushDeviceEndpoints.cs に置く（PushEndpoints.cs の固定構成を変えない）。
# 対象は常に UserId == s.UserId の行だけ・応答へ endpoint／鍵／SessionHash を出さない・監査は ActorId と端末Idだけ・ログ／Console／通信／生SQL／自前の時刻なし。
pd_ep=_push_code((web/'Runtime/PushDeviceEndpoints.cs').read_text())
assert 'MapSemPushDevices' in create_endpoints and 'MapSemPushDevices' not in program and 'PushDeviceEndpoints' not in program  # 明示認証モードの登録（MapSemEventCreation経由）だけ。demoと製品Program.csには現れない
assert pd_ep.count('MapGet(')==1 and pd_ep.count('MapPost(')==2 and '"/api/ui/push/devices"' in pd_ep and '"/api/ui/push/devices/remove"' in pd_ep and '"/api/ui/push/devices/remove-others"' in pd_ep and pd_ep.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==3  # API3本・IP別の既存政策
assert pd_ep.count('"no-store"')==1 and pd_ep.count('QueryString.HasValue')==1 and pd_ep.count('ProfileEditEndpoints.Session')==1 and pd_ep.count('PushEndpoints.Post(')==2 and 'JsonPostBoundary' not in pd_ep  # GETの境界・セッション。POSTは既存の共通の流れ（クエリ→境界→セッション→流量→入力検査→処理）だけを通る
assert pd_ep.index('QueryString.HasValue')<pd_ep.index('ProfileEditEndpoints.Session')<pd_ep.index('UserAllowed(')<pd_ep.index('service.ListAsync(')  # GET：クエリ→セッション→流量→読取
assert all(f'{_k} {{ get; set; }} = 30' in create_endpoints for _k in ('PushDeviceListUserPermitLimit','PushDeviceRemoveUserPermitLimit','PushDeviceRemoveOthersUserPermitLimit')) and '"devices"' in pd_ep and '"device-remove"' in pd_ep and '"device-remove-others"' in pd_ep  # ユーザー別 各30回/分・互いに別の枠
assert 'Guid.TryParseExact(id, "D"' in pd_ep and 'guid.ToString() != id' in pd_ep and 'EnumerateObject().Any()' in pd_ep and 'includeCurrent' not in pd_ep+ps_code  # 入力は端末Id（正規形のGuid）と空の本文だけ。現在の端末を含める選択肢は持たない（確定回答 Q65＝A）
assert 'new { id = d.Id, current = d.Current, service = d.Service, registeredAt = d.RegisteredAt, active = d.Active }' in pd_ep and not _rre.search(r'\b(P256dh|SessionHash|SecurityStamp)\b|\.Endpoint\b|\.Auth\b|\bendpoint\b|\bStamp\b',pd_ep)  # 応答の項目は5つだけ。endpoint・鍵・SessionHash・SecurityStampを持たない
_pd_list=ps_code.split('public async Task<PushDeviceListResult> ListAsync',1)[1].split('public Task<EventAdminStatus> RemoveByIdAsync',1)[0]
assert 'BeginTransaction(deferred: true)' in _pd_list and _pd_list.index('SessionCoreAsync(s, ct)')<_pd_list.index('db.PushDevices.AsNoTracking().Where(d => d.UserId == s.UserId)') and 'P256dh' not in _pd_list and 'Unprotect' not in _pd_list and 'SaveChanges' not in _pd_list and 'a.ActorId == s.UserId' in _pd_list and 'AuditRegistered' in _pd_list and 'AuditRebound' in _pd_list and '"fcm.googleapis.com" => "fcm"' in ps_code  # 一覧は読取専用・セッション再確認・本人の行だけ・鍵を読まない・登録時刻は本人の監査から・serviceはホストの3値
_pd_rm=ps_code.split('public Task<EventAdminStatus> RemoveByIdAsync',1)[1].split('public async Task<PushRemoveOthersResult> RemoveOthersAsync',1)[0]
assert 'd.Id == id && d.UserId == s.UserId' in _pd_rm and 'AuditRemoved' in _pd_rm and 'RemoveAsync(s,' in _pd_rm  # 個別解除はIdとUserIdの一致だけ（他人の行は消えない）・BEGIN IMMEDIATE＋セッション再確認の共通経路
_pd_ot=ps_code.split('public async Task<PushRemoveOthersResult> RemoveOthersAsync',1)[1]
assert 'd.UserId == s.UserId && (d.SessionHash == null || d.SessionHash != s.SessionHash)' in _pd_ot and 'AuditRemoved' in _pd_ot and 'RemoveAsync(s,' in _pd_ot and 'rows.Count * 2' in _pd_ot  # 一括解除は本人の行のうち現セッション以外だけ（現在の端末は残る）・行ごとに監査
assert 'AuditRemoved = "PushDeviceRemoved"' in ps_code and all('Detail' not in _b.split('});',1)[0] for _b in ps_code.split('new Audit {')[1:])  # 監査の種別・Detailは書かない
for _name,_src in (('device-endpoints',pd_ep),):
    assert 'ILogger' not in _src and 'LogInformation' not in _src and 'LogWarning' not in _src and 'LogError' not in _src and 'Console.' not in _src, _name  # ログへ入力値・鍵を書かない
    assert 'HttpClient' not in _src and 'IHttpClientFactory' not in _src and 'IPushSender' not in _src and 'WebRequest' not in _src and 'Socket' not in _src and 'FromSql' not in _src and 'SqlQuery' not in _src and 'ExecuteSql' not in _src, _name  # 外部通信（Pushの送信を含む）・生SQLを持たない
    assert 'DateTime.Now' not in _src and 'DateTime.UtcNow' not in _src and 'DateTimeOffset.Now' not in _src and 'DateTimeOffset.UtcNow' not in _src and 'migrationBuilder' not in _src, _name  # 時刻はTimeProviderだけ・migrationなし
assert (root/'tests/Sem.Push.Checks/PushChecks.Devices.cs').exists() and all(f'PushChecks.{n}()' in (root/'tests/Sem.Push.Checks/Program.cs').read_text() for n in ('RunDevicesAsync','RunDevicesConcurrencyAsync','RunDevicesRollbackAsync','RunDevicesLimitsAsync')) and '## 本人の購読端末の管理API（T40 PR-1）' in (root/'docs/ui/PUSH-DEVICE-CONNECTION.ja.md').read_text()  # 検査・文書が追随している
# 端末別のテスト送信API（T40 PR-2・T71 PR-T3a。サーバーのみ・UI未接続・migrationなし）。新しいAPI1本を別ファイル PushDeviceTestEndpoints.cs、送信の手順を PushDeviceTestService.cs に置く。
# 鍵の復号は PushDeviceService.OpenKeys（本人の行だけ・失敗は null）の1か所・送信器は既存の IPushSender だけ・本文はサーバーの固定文（PushMessageContent.Test）だけ・送信後に鍵と平文の配列を消す・
# 再試行しない（呼び出しは1回）・想定外の例外は Transient として扱い値を出さない・配信表に触れない・ログ／Console／通信／生SQL／自前の時刻なし。
pt_ep=_push_code((web/'Runtime/PushDeviceTestEndpoints.cs').read_text())
pt_sv=_push_code((web/'Runtime/PushDeviceTestService.cs').read_text())
pt_msg=_push_code((web/'Runtime/PushMessageContent.cs').read_text())
pt_keys=_push_code((web/'Runtime/PushSubscriptionKeys.cs').read_text())
assert 'MapSemPushDeviceTest' in create_endpoints and 'AddScoped<PushDeviceTestService>' in create_endpoints and 'AddSingleton<PushTestLimiter>' in create_endpoints and all(w not in program for w in ('MapSemPushDeviceTest','PushDeviceTestService','PushDeviceTestEndpoints','PushTestLimiter'))  # 明示認証モードの登録だけ（demoと製品Program.csには現れない）
assert pt_ep.count('MapPost(')==1 and pt_ep.count('MapGet(')==0 and '"/api/ui/push/devices/test"' in pt_ep and pt_ep.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==1 and pt_ep.count('PushEndpoints.Post(')==1 and 'JsonPostBoundary' not in pt_ep and '"device-test"' in pt_ep and 'PushDeviceTestUserPermitLimit' in pt_ep  # 既存の共通の流れ（クエリ→境界→セッション→流量→入力検査→処理）を通る1本・IP別は既存政策
assert 'PushDeviceTestUserPermitLimit { get; set; } = 30' in create_endpoints and 'PushDeviceTestHourlyLimit { get; set; } = 10' in create_endpoints and 'PushDeviceTestHourlyWindow { get; set; } = TimeSpan.FromHours(1)' in create_endpoints and 'PushDeviceTestCooldown { get; set; } = TimeSpan.FromMinutes(1)' in create_endpoints  # 暫定値：分あたり30・本人1時間10回・同じ端末1分に1回
assert 'Guid.TryParseExact(id, "D"' in pt_ep and 'guid.ToString() != id' in pt_ep and "text.Length == 32" in pt_ep and "ch is >= '0' and <= '9' or >= 'a' and <= 'f'" in pt_ep and 'props.Length != 2' in pt_ep  # 入力は operationId（32桁の小文字16進）と端末Id（正規形のGuid）だけ
assert not _rre.search(r'\b(P256dh|SessionHash|SecurityStamp|Plaintext|Unprotect)\b|\.Endpoint\b|\.Auth\b|\bendpoint\b|IPushSender|PushContent|PushSubscriptionKeys',pt_ep) and 'result = r.Result' in pt_ep  # 応答は固定語の結果だけ（endpoint・鍵・平文を持たない・送信器に触れない）
assert pt_sv.count('sender.SendAsync(')==1 and pt_sv.count('new PushTarget(')==1 and pt_sv.count('new PushContent(')==1 and 'PushMessageContent.Test(service)' in pt_sv and 'var service = await ServiceName.ForMessagesAsync(db' in pt_sv and '60, "normal"' in pt_sv and pt_sv.count('PushMessageContent.')==1  # 送信器の呼び出しは1回（再試行しない）・TTL 60・本文はサーバーの固定文だけ
_pt_prep=pt_sv.split('async Task<(PushTestResult?, string?, PushSubscriptionKeys?)> PrepareAsync',1)[1]
assert _pt_prep.index('devices.SessionCoreAsync(s, ct)')<_pt_prep.index('a.Id == key')<_pt_prep.index('d.Id == deviceId && d.UserId == s.UserId')<_pt_prep.index('"inactive"')<_pt_prep.index('limiter.Cooldown.TryEnter(')<_pt_prep.index('limiter.Hourly.TryEnter(')<_pt_prep.index('devices.OpenKeys(s.UserId, row)')<_pt_prep.index('db.Audits.Add(new Audit')  # セッション→冪等→本人の端末→active→流量→鍵の復号→監査（いずれも Tx 内）
_pt_send=pt_sv.split('async Task<PushTestResult> SendAsync',1)[1].split('async Task<(PushTestResult?',1)[0]
assert _pt_send.index('PrepareAsync(')<_pt_send.index('CommitAsync(')<_pt_send.index('sender.SendAsync(')<_pt_send.index('RemoveGoneAsync(')<_pt_send.index('ExecuteUpdateAsync(')  # Tx の準備とコミット→送信（Tx外）→Gone の削除→結果の記録
assert pt_sv.count('BeginTransaction(deferred: false)')==1 and 'CancellationToken.None' in pt_sv and 'RemoveGoneAsync(' in pt_sv and 'outcome == PushSendOutcome.Gone' in pt_sv and 'catch (Exception) { outcome = PushSendOutcome.Transient; }' in pt_sv  # BEGIN IMMEDIATE・結果の記録は中断されない・Gone は本人の行だけ削除・想定外の例外はTransient
assert pt_sv.count('CryptographicOperations.ZeroMemory(plaintext)')==1 and pt_sv.count('keys!.Clear()')==1 and pt_sv.index('finally { CryptographicOperations.ZeroMemory(plaintext); keys!.Clear(); }')>pt_sv.index('sender.SendAsync(') and 'catch { keys?.Clear(); throw; }' in pt_sv  # 送信後（例外でも）に平文と鍵の配列を消す・保存失敗の経路でも鍵を消す
assert 'ExecuteDelete' not in pt_sv and 'PushDevices.Remove' not in pt_sv and 'PushDevices.Add' not in pt_sv and 'db.Messages' not in pt_sv and 'Deliveries' not in pt_sv and 'PushDeliver' not in pt_sv.replace('Sem.Web.Runtime.PushDelivery','') and 'ExecuteUpdateAsync(u => u.SetProperty(a => a.Detail, DetailPrefix + result)' in pt_sv  # 端末行は書かない（Gone の削除は登録サービス）・配信表に触れない・書くのは自分の監査の Detail だけ
_pt_audit=pt_sv.split('new Audit {',1)[1].split('});',1)[0]
assert pt_sv.count('new Audit {')==1 and all(w not in _pt_audit for w in ('Endpoint','P256dh','Auth','keys.','SessionHash','Stamp','plaintext')) and 'Detail = DetailPrefix +' in _pt_audit and 'static string Key(string userId, string operationId) => "pst:" + Convert.ToHexStringLower(SHA256.HashData(' in pt_sv  # 監査は ActorId・端末Id・結果の固定語だけ・冪等の鍵は利用者Idと operationId のSHA256
assert pt_sv.count('.Unprotect(')==0 and pt_sv.count('IDataProtect')==0 and 'ProtectorPurpose' not in pt_sv  # 復号は登録サービスだけ
_ok=ps_code.split('internal PushSubscriptionKeys? OpenKeys',1)[1].split('public Task<EventAdminStatus> RemoveGoneAsync',1)[0]
_ok_head,_ok_body=_ok.split('internal static PushSubscriptionKeys? OpenProtected',1)
assert 'row.UserId != userId' in _ok_head and 'OpenProtected(protection, row.P256dh, row.Auth)' in _ok_head and '.Unprotect(' not in _ok_head  # OpenKeys は本人の行の確認と委譲だけ（T71 PR③b）
_ok=_ok_body
assert _ok.count('.Unprotect(')==2 and 'IsValidP256Point(p)' in _ok and 'a.Length == PushDeviceRules.AuthLength' in _ok and 'catch (CryptographicException)' in _ok and 'ZeroMemory' in _ok and 'Remove' not in _ok and 'SaveChanges' not in _ok  # 本人の行だけ・長さと点を検査・失敗は null（鍵の中身を出さない・行は消さない）
_rg=ps_code.split('public Task<EventAdminStatus> RemoveGoneAsync',1)[1]
assert 'd.Id == deviceId && d.UserId == s.UserId && d.Endpoint == endpoint' in _rg and 'AuditGone' in _rg and 'RemoveAsync(s,' in _rg and 'AuditGone = "PushDeviceGone"' in ps_code  # Gone の削除はIdとendpointの一致（ワーカーと同じ）＋本人・監査 PushDeviceGone
assert 'PushSubscriptionKeys(redacted)' in pt_keys and 'internal PushSubscriptionKeys(' in pt_keys and 'ZeroMemory' in pt_keys and all(w not in pt_keys for w in ('ILogger','Console.','static byte[]'))  # 値を出さない・作れるのは同じアセンブリだけ・消せる
_keys_users=sorted(p.relative_to(root).as_posix() for p in (root/'src').rglob('*.cs') if '/Migrations/' not in p.as_posix() and '/obj/' not in p.as_posix() and '/bin/' not in p.as_posix() and 'PushSubscriptionKeys' in p.read_text())
assert _keys_users==['src/Sem.Web/Runtime/Delivery/NotificationWorker.Content.cs','src/Sem.Web/Runtime/PushDeviceService.cs','src/Sem.Web/Runtime/PushDeviceTestService.cs','src/Sem.Web/Runtime/PushSubscriptionKeys.cs']  # 鍵の型を使うのは登録サービス・テスト送信・型自身と、ワーカーの本文の組み立て（NotificationWorker.Content.cs。T71 PR③b）だけ
assert '"test"' in pt_msg and 'Test(string service = ServiceName.Default)' in pt_msg and 'TitleMax = 40' in pt_msg and 'title.EnumerateRunes().Count() is < 1 or > TitleMax' in pt_msg and 'body.Length is < 1 or > 120' in pt_msg and all(w not in pt_msg for w in ('public static byte[] Build','HttpClient','ILogger','DateTime','UserId','Email','Endpoint'))  # 本文は固定文だけ（任意の文字列を受ける公開の入口なし）・件名1〜40字・本文1〜120字
for _name,_src in (('device-test-endpoints',pt_ep),('device-test-service',pt_sv),('push-message',pt_msg)):
    assert 'ILogger' not in _src and 'LogInformation' not in _src and 'LogWarning' not in _src and 'LogError' not in _src and 'Console.' not in _src and 'Debug.Write' not in _src, _name  # ログへ入力値・鍵を書かない
    assert 'HttpClient' not in _src and 'IHttpClientFactory' not in _src and 'WebRequest' not in _src and 'Socket' not in _src and 'FromSql' not in _src and 'SqlQuery' not in _src and 'ExecuteSql' not in _src, _name  # 外部通信（送信は IPushSender 経由だけ）・生SQLを持たない
    assert 'DateTime.Now' not in _src and 'DateTime.UtcNow' not in _src and 'DateTimeOffset.Now' not in _src and 'DateTimeOffset.UtcNow' not in _src and 'migrationBuilder' not in _src, _name  # 時刻はTimeProviderだけ・migrationなし
assert (root/'tests/Sem.Push.Checks/PushChecks.DeviceTest.cs').exists() and all(f'PushChecks.{n}()' in (root/'tests/Sem.Push.Checks/Program.cs').read_text() for n in ('RunDeviceTestAsync','RunDeviceTestLimitsAsync'))  # 検査の接続

# 本人の開始通知（パートごとON/OFF）の保存API（WP24 PR③。サーバーのみ・UI未接続）。PartStartPreferencesを書く経路はこのサービスだけ・通知の読取と同じ可視判定（共通の静的メソッド）・
# 通常セッション・BEGIN IMMEDIATE・監査／ログ／外部通信なし・TimeProviderのみ・Program.cs／migration／wwwroot不変。
sn_service=(web/'Runtime/StartNotificationService.cs').read_text()
sn_endpoints=(web/'Runtime/StartNotificationEndpoints.cs').read_text()
sn_reader=(web/'Runtime/NotificationReader.cs').read_text()
sn_code=_re.sub(r'///.*','',sn_service); sn_ep=_re.sub(r'///.*','',sn_endpoints)
assert 'MapSemStartNotifications' in create_endpoints and 'AddScoped<StartNotificationService>' in create_endpoints and all(w not in program for w in ('MapSemStartNotifications','StartNotificationService','StartNotificationEndpoints'))  # 明示認証モードの登録だけ（Program.cs不変）
assert 'PushStartSaveUserPermitLimit { get; set; } = 60' in create_endpoints and 'RequireRateLimiting(EventCreationEndpoints.Policy)' in sn_ep and 'push-start:' in sn_ep and '"/api/ui/events/{id}/notifications/starts/{rowId}"' in sn_ep  # ユーザー別60回/分・IP別は既存政策
_p=sn_ep[sn_ep.index('static async Task Save('):]
assert _p.index('QueryString.HasValue')<_p.index('JsonPostBoundary.ReadAsync')<_p.index('ProfileEditEndpoints.Session')<_p.index('UserAllowed(')<_p.index('TryParse(')<_p.index('StatusCodes.Status404NotFound')<_p.index('service.SaveAsync')  # クエリ→境界→セッション→流量→入力検査→ID検査→保存
assert 'BodyLimit = 1024' in sn_ep and 'JsonValueKind.True or JsonValueKind.False' in sn_ep and 'properties.Length != 1' in sn_ep and 'CacheControl = "no-store"' in sn_ep  # 小さい本文上限・bool以外と過不足は拒否・no-store
assert 'NotificationReader.IsVisible(' in sn_code and 'NotificationReader.LoadTimetableAsync(' in sn_code and 'public static bool IsVisible(' in sn_reader and 'public static async Task<CalculatedTimetable?> LoadTimetableAsync(' in sn_reader and sn_reader.count('IsVisible(e,actor,admin,now)')==1 and 'LoadTimetableAsync(db,e,ct)' in sn_reader  # 可視判定・時刻表は通知の読取と共通
assert sn_code.count('BeginTransaction(deferred: false)')==2 and 'RevokedAuthSessions' in sn_code and 'SecurityStamp == s.Stamp' in sn_code and sn_code.index('RevokedAuthSessions')<sn_code.index('IsVisible(')<sn_code.index('LoadTimetableAsync(')<sn_code.index('Version = 1')<sn_code.index('p.Version == old')  # BEGIN IMMEDIATE・セッション再確認→可視→時刻表→挿入／条件付き更新
assert 'UserId == s.UserId' in sn_code and sn_code.count('.Add(new PartStartPreference')==1 and sn_code.count('ExecuteUpdateAsync')==1 and 'ExecuteDelete' not in sn_code and 'Remove' not in sn_code and 'db.Audits' not in sn_code and 'new Audit' not in sn_code and 'db.PushDevices' not in sn_code and 'PushDeviceService' not in sn_code  # 本人の行だけを挿入・更新（削除・監査・Push端末は触らない）
assert 'if (!enabled) return new(StartPreferenceStatus.Ok, false, 0)' in sn_code and 'ArmedAt = unix' in sn_code and '(long?)null' in sn_code and 'Attempts = 3' in sn_code  # 行なし&OFFは書かない・ON時にArmed設定・OFFでnull・競合は上限つきで読み直す
for _name,_src in (('service',sn_code),('endpoints',sn_ep)):
    assert 'ILogger' not in _src and 'LogInformation' not in _src and 'LogWarning' not in _src and 'LogError' not in _src and 'Console.' not in _src, _name  # ログへ書かない
    assert 'HttpClient' not in _src and 'WebRequest' not in _src and 'Socket' not in _src and 'FromSql' not in _src and 'SqlQuery' not in _src and 'ExecuteSql' not in _src, _name  # 外部通信・生SQLなし
    assert 'DateTime.Now' not in _src and 'DateTime.UtcNow' not in _src and 'DateTimeOffset.Now' not in _src and 'DateTimeOffset.UtcNow' not in _src and 'migrationBuilder' not in _src, _name  # 時刻はTimeProviderだけ
assert 'clock.GetUtcNow()' in sn_code and 'TimeProvider clock' in sn_code
for _f in sorted(web.rglob('*.cs')):
    if any(part in ('bin','obj') for part in _f.parts): continue
    _t=_f.read_text()
    if _f.name!='StartNotificationService.cs': assert not _rre.search(r'PartStartPreference\w*\s*>?\s*\(?\)?\s*\.\s*(Add|AddAsync|AddRange|Update|Remove|RemoveRange|ExecuteUpdate|ExecuteDelete)|new\s+PartStartPreference\b|(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM)\s+"?PartStartPreferences',_t), _f  # Sem.WebでPartStartPreferencesを書く経路はこのサービスだけ
    assert 'StartNotificationService' not in _t or _f.name in ('EventCreationEndpoints.cs','StartNotificationEndpoints.cs','StartNotificationService.cs'), _f
assert (root/'tests/Sem.Push.Checks/StartNotificationChecks.cs').exists() and all(f'StartNotificationChecks.{n}()' in (root/'tests/Sem.Push.Checks/Program.cs').read_text() for n in ('RunAsync','RunBoundaryAsync','RunConcurrencyAsync','RunRollbackAsync','RunLimitsAsync')) and '## 本人の開始通知の保存API（WP24 PR③）' in (root/'docs/ui/PUSH-DEVICE-CONNECTION.ja.md').read_text() and '## 本人の開始通知の保存API（WP24 PR③）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 検査・文書が追随している
# Push許可UI・service worker・ログイン／ログアウト連携（WP24 PR④）。許可要求・SW登録・購読の生成は「有効にする」を押した処理（notification-view.js の enable）だけ。
# ページ読込・ログイン・画面遷移・7.5秒の再取得・イベント選択からは呼ばない。Service Workerは /push-worker から最小の内容だけを配る（Program.cs不変）。テストボタン・実Push送信・Web Storage・consoleなし。
_pw=(web/'ProductUI/push-worker.js').read_text()
_nv=(web/'ProductUI/notification-view.js').read_text()
_pe=(web/'Runtime/PushEndpoints.cs').read_text()
_pe_code=_re.sub(r'///.*','',_pe)
_ui_dir=web/'ProductUI'
# 配信：認証不要・固定の静的ファイル・拡張子なしの経路（.js遮断を通る）。Program.cs・csproj・wwwroot・migrationは変更しない
assert 'public const string WorkerPath = "/push-worker";' in _pe and 'public const string WorkerScope = "/sem-push/";' in _pe and 'app.MapGet(WorkerPath' in _pe_code
_wk=_pe_code[_pe_code.index('app.MapGet(WorkerPath'):_pe_code.index('app.MapGet("/api/ui/push/config"')]
assert 'text/javascript; charset=utf-8' in _wk and '"no-cache"' in _wk and '"nosniff"' in _wk and 'Service-Worker-Allowed' in _wk and 'WorkerScope' in _wk and 'RequireAuthorization' not in _wk and 'Session(' not in _wk and 'IConfiguration' not in _wk  # 配信は認証不要・秘密を含まない固定ファイル
assert 'push-worker' not in program and 'WorkerPath' not in program  # Program.cs不変（.js遮断は拡張子なしの経路で通す）
assert 'ProductUI/**' in (web/'Sem.Web.csproj').read_text()  # 製品UIのコピー規則に含まれる（個別の変更なし）
# Service Worker：push と notificationclick だけ。固定文言が既定。T71 PR②で本文は event.data.json() の1か所だけ（try内）で読み、形と長さを検査して表示する。キャッシュ／fetch／通信／保存／ログなし
assert _pw.count('addEventListener(')==2 and "addEventListener('push'" in _pw and "addEventListener('notificationclick'" in _pw and '新しい通知があります' in _pw and "ADMIN_REF.test(ref) ? '/' + ref : '')" in _pw and "'/#/admin/approvals' +" in _pw
_pw_code=_re.sub(r'//.*','',_pw)
for _bad in ('fetch','caches','importScripts','localStorage','sessionStorage','indexedDB','console.','XMLHttpRequest','WebSocket','skipWaiting','postMessage','sync','payload','event.data.text','event.data.arrayBuffer','event.data.blob','.data.url','openWindow(m','openWindow(e'):
    assert _bad not in _pw_code, _bad  # キャッシュ・fetch横取り・通信・保存・ログを持たない。本文は json() 以外で読まない・本文のURLを開かない（T71で event.data の全面禁止を json() 1か所へ変更）
assert _pw_code.count('event.data')==1 and _pw_code.count('event.data.json()')==1 and _pw_code.index('try {')<_pw_code.index('event.data.json()')<_pw_code.index('catch')  # 本文の読み取りは event.data.json() の1か所だけ・try内（失敗は固定文へ戻る）
assert all(w in _pw_code for w in ('MAX_TITLE = 40','MAX_BODY = 120','message.v !== 1',"'sem-push-test'","'sem-push'","ADMIN_TAG = 'sem-push-admin'",'ADMIN_REF = /^(deletion|recovery|invitation|selfRelease|partException)','|| FALLBACK')) and _pw_code.count('showNotification(')==1 and _pw_code.count('openWindow(dest)')==1 and _pw_code.count('openWindow(')==1 and not any(w in _pw_code for w in ('icon:','actions:','requireInteraction','data:','image:'))  # 形・長さの検査・テスト用の別tag・既定の固定文・通知は必ず1つ・クリックは固定の2つ（/ と、管理者向けの通知だけ /#/admin/approvals）
assert (root/'scripts/push-worker-checks.cjs').exists()  # 判定の検査（Nodeのvm。ブラウザー不要）
# 許可要求・SW登録・購読の生成の呼び出しはクリック処理（enable）の中だけ。他のProductUIには出ない
_enable=_nv[_nv.index(' async function enable('):_nv.index(' async function disable(')]
_rest=_nv.replace(_enable,'')
for _call in ('Notification.requestPermission(','serviceWorker.register(','pushManager.subscribe('):
    assert _enable.count(_call)>=1, _call
    assert _call not in _rest, _call  # enable の外（読込・読取・ログイン後・ログアウト・失効）には無い
assert _enable.count('Notification.requestPermission(')==1 and _enable.count('serviceWorker.register(')==1  # 許可要求とSW登録は1回
assert _nv.count('onclick=enable')==1 and _nv.count('enable(')==1 and "'#enable-push'" in _nv  # enable は #enable-push の onclick だけが呼ぶ
assert _enable.index('Notification.requestPermission(')<_enable.index('serviceWorker.register(')<_enable.index('pushManager.subscribe(')<_enable.index("'/api/ui/push/current',body")  # 許可→SW登録→購読→登録API
for _f in sorted(_ui_dir.glob('*.js')):
    if _f.name in ('notification-view.js','push-worker.js'): continue
    _t=_f.read_text()
    for _w in ('requestPermission','pushManager','serviceWorker','PushManager','showNotification'):
        assert _w not in _t, (_f.name,_w)  # 他のビュー・アダプターは許可要求・購読・SW登録を持たない（NotificationViewの公開関数だけを呼ぶ）
assert 'Notification.permission' in _nv  # 許可状態の読取は Notification.permission の参照
# アダプター（authentication.js）：ログアウトはサーバーのログアウトの前にunsubscribe・ログイン成功後にrelease・失効で購読を残さない・自動再取得は呼ばない
assert adapter.index('window.SemNotificationView.signOut()')<adapter.index("post('logout',{},controller.signal)")  # unsubscribe（2秒で打切り）→サーバーのログアウト
assert adapter.count('window.SemNotificationView.afterLogin()')==1 and adapter.index('person=current;form.reset();window.SemNotificationView.afterLogin()')>0  # ログイン成功の直後だけ（許可は求めない）
assert adapter.count('window.SemNotificationView.sessionLost()')==1 and 'function login(){window.SemNotificationView.sessionLost();' in adapter  # 401（セッション失効）でログインへ戻るときブラウザー側の購読を残さない
assert "window.SemNotificationView.leave()" in adapter and 'unauthorized:guardedExpiry()' in adapter.split('window.SemNotificationView.render(',1)[1][:200]
_tick=adapter[adapter.index('function autoTick('):adapter.index('setInterval(()=>autoTick(false)')]
assert 'SemNotificationView' not in _tick and 'push' not in _tick.lower()  # 7.5秒の自動再取得（autoTick）はPush系を呼ばない
assert 'requestPermission' not in adapter and 'pushManager' not in adapter and 'subscribe' not in adapter
# notification-view.js：読取（画面に入った時と操作直後だけ）・送信先はPush APIだけ・購読の値を画面・保存・ログへ出さない
assert all(s in _nv for s in ("'/api/ui/push/config'","'/api/ui/push/current/status'","'/api/ui/push/current'","'/api/ui/push/current/unregister'","'/api/ui/push/current/release'","'/sem-push/'","'/push-worker'","userVisibleOnly:true"))
assert set(_re.findall(r"'/api/ui/push/[a-z/-]+'",_nv))=={"'/api/ui/push/config'","'/api/ui/push/current/status'","'/api/ui/push/current'","'/api/ui/push/current/unregister'","'/api/ui/push/current/release'","'/api/ui/push/devices'","'/api/ui/push/devices/remove'","'/api/ui/push/devices/test'"} and 'applicationServerKey:cfg.key' in _nv  # 送信先はPush APIだけ
assert 'getRegistration(SCOPE)' in _nv and _nv.count('getRegistration(')==1 and _nv.replace(_enable,'').count('getSubscription(')==1  # 読取は localRead（scope限定）経由。enable の中の確認・再試行以外に購読の取得は無い
for _bad in ('localStorage','sessionStorage','indexedDB','document.cookie','console.','window.name','location.hash','location.search','alert(','prompt(','confirm('):
    assert _bad not in _re.sub(r'(?m)^\s*//.*$','',_nv), _bad
assert _nv.count('.endpoint')==3 and 'innerHTML' not in _nv[_nv.index('// ---- この端末のPush購読'):_nv.index(' function permission(){')]  # endpoint・鍵は通信の本文だけ。購読まわりのDOM書込みはtextContentだけ
assert "m.textContent=note" in _nv and "textContent=!d.supported?'非対応'" in _nv.replace("\n","")
assert 'test-push' not in _nv and 'deny-push' not in _nv and 'mock-push' not in _nv and 'new Notification(' not in _nv and 'showNotification' not in _nv  # mockの #test-push 等の模擬・ローカル通知を置かない（T40 PR-4：端末別テストはサーバーが送る製品の操作で、mockのボタンとは別）
# 通知を受け取る端末（T40 PR-4）。読取は loadDevices の1か所（GET）・書込みは removeOne／runTest の各1か所（api() 経由）。DOMは textContent と createElement だけ・端末Idは属性へ出さない・confirm() なし・自動再取得やPush推奨の案内からは呼ばない。
_dv=_nv[_nv.index(' // ---- 通知を受け取る端末（T40 PR-4）'):_nv.index(' // ---- 本人のイベント別開始通知（WP24 PR⑤）')]
_dvc=_re.sub(r'(?m)^\s*//.*$','',_dv)
assert _nv.count("fetch('/api/ui/push/devices'")==1 and _dvc.count('fetch(')==1 and _dvc.count("api('/api/ui/push/devices/remove',{id:x.id})")==1 and _dvc.count("api('/api/ui/push/devices/test',{operationId:t.op,id:x.id})")==1 and _dvc.count('api(')==2  # 通信は各1か所
assert 'innerHTML' not in _dv and 'dataset' not in _dv and 'outerHTML' not in _dv and set(_re.findall(r"setAttribute\('([^']+)'",_dv))=={'data-push-device','data-current','role','data-push-test-message'} and 'setAttribute(attr,' in _dv  # DOM書込みは textContent／createElement だけ・属性は固定名の印だけ（端末Id・endpointを属性へ出さない）
assert all(w in _dv for w in ("keys(x,'active,current,id,registeredAt,service')","DEV_ID.test(x.id)","解除する","やめる","結果を確認","d.confirm={kind:'one',id:x.id}")) and 'confirm(' not in _dv.replace('d.confirm','')  # 厳密な形の検査・確認は画面内（解除する／やめる）
assert _dv.count('newOp()')==1 and 'resume?prev.op:newOp()' in _dv and 'prev.pending===true' in _dv and "if(r.json.result==='sending'){t.pending=true;reload=false;}" in _dv and "else{t.msg=TEST_MSG.unknown;t.pending=true;reload=false;}" in _dv and 'if(!resume){await refreshWorker();' in _dv  # 押すたびに新しい operationId・通信断と sending だけ同じ operationId・Service Workerの更新確認は新しく押したときだけ（Q71＝B）
assert _dv.count('.update()')==1 and _dv.count('getRegistration(')==0 and 'localRead()' in _dv and 'Promise.race([reg.update(),sleep(3000)])' in _dv and _nv.replace(_enable,'').count('.update()')==1  # Q71＝B：registration.update() は1か所だけ・失敗しても送信は止めない
assert all(w in _dv for w in ('TEST_MSG.cooldown','TEST_MSG.throttled','TEST_MSG.inactive','TEST_MSG.device','TEST_MSG.operation','TEST_MSG.badRequest','この端末に「テスト通知です」と表示されるか確認','表示・到達は保証されません','この端末の登録は無効になったため、一覧から削除しました')) and not any(w in _dv for w in ('必ず届','届きました','送信しました。','成功しました'))  # 固定語・到達を保証しない
assert 'readState(true)' in _dv and "gone&&x.current" in _dv and 'st.ctx?.unauthorized()' in _dv  # gone で一覧と状態表示を読み直す・401はログインへ
assert 'loadDevices()' in _nv[_nv.index(' function bindPush('):_nv.index(' // ---- 本人の通知オプトアウト')] and _nv.count('loadDevices()')>=4 and 'loadDevices' not in adapter and 'paintDevices' not in adapter  # 区画を開いた時（bindPush の !st.shown）と操作の直後だけ。アダプターの自動再取得・案内は呼ばない
# 開始通知のチェックボックス（PR⑤）：送信先は /notifications/starts/ だけを saveStart の中の1か所から（本文は {enabled} だけ）。保存中は無効化・失敗/競合/429/404は元へ戻す・401はログインへ。サーバー列（PartStartPreference）・Armed・Versionの送信はクライアントに持たない。
_ss=_nv[_nv.index(' async function saveStart('):_nv.index(' // ---- 管理者のイベント別ルール（WP25 PR⑦）')]
_sr=_nv[_nv.index(' async function saveRule('):_nv.index(' // ---- イベントごとの「何分前」')]
_sl=_nv[_nv.index(' async function saveLead('):_nv.index(' // 管理者のイベント別ルール（開催通知・曲準備通知のオン・オフと何分前）の表示。')]
_er=_nv[_nv.index(' async function loadEventRules('):_nv.index(' function render(v,ctx){')]
_ev=(web/'ProductUI'/'event-view.js').read_text()
assert "+'/notifications',{cache:'no-store',credentials:'same-origin'}" in _er and _er.count('fetch(')==1 and "method:'POST'" not in _er and "className='panel'" in _er and "id='event-notification-rules'" in _er and 'saveRule(' in _er and 'saveLead(' in _er and 'v.selected.canManage' in _er  # イベント管理タブの「通知のルール」：読取は既存の通知GETだけ・独立した枠（section.panel）・保存は通知管理と同じ saveRule／saveLead・管理者以外には出さない
assert 'function nrMount(' in _ev and _ev.count('nrMount(v,options,editingOverview);')==1 and "mountEventRules({esc:options.esc,unauthorized:options.unauthorized},v.id,host)" in _ev and 'v.canManage' in _ev[_ev.index('function nrMount('):_ev.index('function nrMount(')+300]  # 呼び出しは管理者のイベント管理タブだけ（編集モード中は出さない）
assert '開始通知' in _nv and 'PartStartPreference' not in _nv and 'Armed' not in _nv and '<input type="checkbox" disabled' not in _nv  # 無効固定のcheckboxを残さない
_nc=_re.sub(r'(?m)^\s*//.*$','',_nv)
assert _nc.count("'/api/ui/events/'+")==5 and _nc.count("/notifications/starts/")==1 and "/notifications/starts/'+encodeURIComponent(partId),{enabled:want}" in _ss  # 保存APIの呼び出しは saveStart の1か所・本文は {enabled} だけ
_sb=_nv[_nv.index(' async function saveBulk('):_nv.index(' async function saveStart(')]
assert "/notifications/starts',{mode}" in _sb and _nc.count("/notifications/starts'")==1 and 'fetch(' not in _sb and 'innerHTML' not in _sb and "mode==='Individual'" in _sb and 'ctx.unauthorized()' in _sb  # 一括（T66）：呼び出しは saveBulk の1か所・本文は {mode} だけ・個別は送らない・401はログインへ・通信は api() 経由
assert 'st.saving.has(key)' in _ss and 'input.disabled=true' in _ss and 'part.enabled=before' in _ss and 'ctx.unauthorized()' in _ss and 'START_MSG.throttled' in _ss and 'START_MSG.conflict' in _ss  # 連打防止・巻き戻し・401・429・競合
assert 'saveStart(' in _nv.replace(_ss,'') and _nv.count('onchange=e=>{const i=e.target')==1 and 'fetch(' not in _ss and 'innerHTML' not in _ss  # 呼び出しは選択区画のchange委譲だけ・通信は api() 経由・DOM書込みはtextContentだけ
# 管理ルールのON/OFF（WP25 PR⑦）：保存API呼び出しは saveRule の1か所だけ（本文は {enabled,expectedVersion}）。保存中は無効化・失敗/競合/429/404/形式不正は元へ戻す・401はログインへ。新しいGETは作らず、成功応答でその行だけ更新する。新規JSなし・Program.cs・wwwroot不変。
assert _nc.count("/notifications/rules/")==2 and "/notifications/rules/'+RULE_ROUTE[kind],{enabled:before.enabled,expectedVersion:before.version,leadMinutes:n}" in _sl and _sl.count('api(')==1 and 'fetch(' not in _sl and 'innerHTML' not in _sl and "st.saving.has('rule/'+key)" in _sl and 'ctx.unauthorized()' in _sl and 'n<1||n>1440' in _sl and 'n===null' in _sl and\
  "/notifications/rules/'+RULE_ROUTE[kind],{enabled:want,expectedVersion:before.version}" in _sr and _sr.count('api(')==1 and 'fetch(' not in _sr and 'innerHTML' not in _sr  # 保存API呼び出しは1か所・expectedVersion は表示中の版
assert "RULE_ROUTE={OpeningReminder:'opening',SongPreparation:'preparation'}" in _nv and "st.saving.has('rule/'+key)" in _sr and 'input.disabled=true' in _sr and 'Object.assign(rule,before)' in _sr and 'ctx.unauthorized()' in _sr and all(m in _sr for m in ('RULE_MSG.throttled','RULE_MSG.notFound','RULE_MSG.conflict','RULE_MSG.unknown','RULE_MSG.shape','RULE_MSG.failed'))  # 連打防止・巻き戻し・401・429・404・409・通信不能・形式不正
assert "keys(r.json,'enabled,version')" in _sr and 'r.json.enabled===want' in _sr and 'r.json.version<=before.version+1' in _sr  # 成功応答の厳密検査（形・要求との一致・版は0または+1）
_rm=_nv[_nv.index(' const RULE_MSG={'):_nv.index(' const setRuleMsg=')]
assert '過去の予定は送りません' in _rm and 'ONにした時点以降の予定だけが対象' in _rm and '条件を満たす端末へ、配信可能な場合にPush通知を送ります（到達は保証されません）' in _rm and 'ONにした後の実開始から、通知を送ります（過去の開始は送りません）' in _nv and '実開始の記録から5分以内' in _nv and '保存は送信を意味せず、到達は保証されません' in _nv and not any(w in _nv for w in ('必ず届','送信済み','配信しました','届きました','順次接続','全体設定がON','Push配信はまだ接続していません'))  # 遡及しない旨・保存と配信の区別・到達を断定しない
assert 'value.canManage?' in _nv and 'edit-notification-rules' not in _nv and '管理者の定義・編集・保存は未接続' not in _nv and 'Push配信はまだ接続していません' not in _nv  # 管理者だけに出す・旧「未接続」の無効ボタンと古い文言を残さない
assert 'Push通知は送りません' not in view and 'Push通知・メールは送りません' not in view and '予約通知の自動送信は未接続' not in view and 'ルールに基づく予約・配信は順次接続中' not in view and '予約に基づき、端末の登録とサーバーの送信設定がある場合だけPush通知が送られます（到達は保証されません）' in view  # event-view の古い文言を残さない
assert (root/'docs/ui/PUSH-RULE-CONNECTION.ja.md').read_text().count('## UI接続（WP25 PR⑦）')==1 and 'SEM_FOCUSED_NOTIFICATIONS' in (root/'scripts/product-authentication-browser.cjs').read_text() and 'rules/opening' in (root/'scripts/notification-browser.cjs').read_text()  # 文書・集中検査が追随している
# 検査・文書が追随している
_pj=(root/'docs/ui/PUSH-DEVICE-CONNECTION.ja.md').read_text(); _mp=(root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text(); _nr=(root/'docs/ui/NOTIFICATION-READ-CONNECTION.ja.md').read_text()
assert (root/'scripts/push-browser.cjs').exists() and "SEM_FOCUSED_PUSH" in (root/'scripts/product-authentication-browser.cjs').read_text() and "SEM_FOCUSED_PUSH: '1'" in workflow and 'SEM_PUSH_VAPID_PUBLIC_KEY' not in workflow  # 集中検査・CIの専用step（固定のVAPID鍵をCIへ持たない）
assert 'PushChecks.RunWorkerAsync()' in (root/'tests/Sem.Push.Checks/Program.cs').read_text() and (root/'tests/Sem.Push.Checks/PushChecks.Worker.cs').exists()
assert '## Push許可UI・service worker・ログイン／ログアウト連携（WP24 PR④）' in _pj and '## Push許可UI・service worker・ログイン／ログアウト連携（WP24 PR④）' in _mp and 'WP24 PR④' in _nr
_vk=_re.findall(r'B[A-Za-z0-9_-]{86}',''.join(p.read_text() for p in (root/'scripts').glob('push-browser.cjs'))+(root/'scripts/product-authentication-browser.cjs').read_text())
assert not _vk  # VAPID公開鍵（base64url 87字・先頭B）の固定値をリポジトリへ入れない
# WP25 PR④：管理者の任意通知UI（ProductUI/event-view.js の nx* 部）。UIだけの変更（Runtime・Storage・Program.cs・migration・wwwroot・新規JSなし）。保存API呼び出しは送信の1か所、宛先人数のプレビューも1か所。
nx_ui=view.split('// ---- 管理者の任意通知（WP25 PR④）',1)[1].split('// ---- 日次バックアップの管理（PR6）',1)[0]
assert nx_ui.count("'notifications/manual'")==1 and nx_ui.count("'notifications/manual/preview'")==1 and nx_ui.count('overviewSend(')==2 and nx_ui.count('fetch(')==2 and nx_ui.count("fetch('/api/ui/admin/push-service',{cache:'no-store',credentials:'same-origin'})")==1 and nx_ui.count("c.options.isAdmin")==1 and nx_ui.count("method:")==0 and "/notifications/manual'" in nx_ui  # POSTは送信1か所＋プレビュー1か所（共通のPOST部品経由）。履歴の読取りは fetch 1か所（GET）
for forbidden in ('localStorage','sessionStorage','console.','document.cookie','window.history','history.push','history.replace','location.href','innerText','innerHTML','insertAdjacentHTML','outerHTML','document.write','eval(','new Function',"createElement('a')",'（模擬）','デモ','dataset.title','dataset.body','dataset.request','.href=','setInterval','setTimeout','/api/ui/messages','/api/ui/push'):
    assert forbidden not in nx_ui, forbidden  # 端末ストレージ・console・URL・DOM属性へ件名・本文を出さない／HTMLを実行しない（textContentだけ）／定期再取得に入れない／模擬を出さない
assert "{title:m.title,body:m.body,requestId:id,pushMode:m.mode,mail:m.mail,forceReason:m.reason}" in nx_ui and "{title:m.title,body:m.body,requestId:id,pushMode:m.mode,mail:m.mail}" in nx_ui and 'crypto.randomUUID()' in nx_ui and "!c.req||c.req.title!==m.title||c.req.body!==m.body||c.req.mode!==m.mode||c.req.mail!==m.mail||c.req.reason!==m.reason" in nx_ui and "c.req=null;c.title='';c.body='';c.reason='';c.mode='on';c.forceMenu=false;c.mail=true;" in nx_ui  # requestId はGUID。同じ内容の再送だけ再利用し、成功したら捨てて入力を空にする
assert "if(c.items===null&&!c.loading)nxLoad();" in nx_ui and "if(!c.loading&&c.items===null)nxLoad();" in nx_ui and "JSON.stringify(m.audience?{audience:m.audience}:{}),'notifications/manual/preview'" in nx_ui and 'nxHist(JSON.parse(t))' in nx_ui and "ckKeys(b,'notifications,truncated')" in nx_ui and "ckKeys(b,'id,mail,pushAdmitted,pushMode,recipientCount,sentAt')" in nx_ui and "ckKeys(b,'recipientCount,recipientMax')" in nx_ui  # 履歴の読取はタブを最初に開いたとき（と失敗の再読込）だけ。形式違いの応答は失敗扱い
assert "if(nxm!==m||nx!==c||m.busy)return;" in nx_ui and "const m=nxm;if(!m||m.busy)return;" in nx_ui and "m.busy=true;nxFill(m);" in nx_ui and 'submit.disabled=off;cancel.disabled=m.busy;' in nx_ui and '!!nxm?.busy' in view and 'nxHold()' in view  # 送信中は無効化・連打防止・閉じない
assert "r.status===401){c.options.unauthorized?.();return;}" in nx_ui and "r.status===404){m.dead=true;" in nx_ui and "code==='recipientLimit'" in nx_ui and "code==='requestId'" in nx_ui and "code==='noRecipients'" in nx_ui and 'r.status===429' in nx_ui and 'SC_FAIL[r.status]' in nx_ui and 'm.unknown=true;' in nx_ui  # 401は再ログイン・404は権限消失・409（上限／requestId）・400（宛先なし）・429・結果不明は日本語で案内
assert 'Push通知は下の指定に従い、受信者が端末を登録し、サイト全体のPush配信が有効な場合に限り送られます' in nx_ui and 'オプトアウトしておらず、サイト全体のPush配信が有効な場合に限り、別途送られることがあります' in nx_ui and 'メールは送りません' in nx_ui and '既読や到達は保証しません' in nx_ui and '送信していません' in nx_ui and 'Push通知・メールは送りません' not in nx_ui and 'Push通知・メールは送っていません' not in nx_ui and not any(w in nx_ui for w in ('必ず届','既読になります','配信しました','Push送信','メールを送信しました'))  # WP25 PR⑦：受信箱へ届ける。Pushは条件付きで別途送られ得る（旧「Push通知は送りません」を残さない）。メール・既読・到達を断定しない
# 通知ごとのPush指定・強制送信（MANUAL-PUSH-MODE-CONNECTION）：UIの選択（オフ／オン／強制）・強制のときだけ理由（必須・200字）と注意文・全体スイッチOFFの表示（全体管理者だけ・既存のGET）・履歴の pushMode／pushAdmitted。新規JS・Program.cs・wwwroot は変更しない。
assert "NX_FORCE_NOTICE='利用者がオプトアウトしていても送ります。実行理由は記録されます。'" in nx_ui and nx_ui.count('NX_FORCE_NOTICE')>=3 and "NX_MODES=['off','on','force']" in nx_ui and "id:'manual-notify-push-'+value" in nx_ui and "id:'manual-notify-force'" in nx_ui and "if(n)n.textContent=nxLen(c.reason.trim())" in nx_ui  # 注意文は強制を選んだときだけの領域に置く
assert "if(mode==='force'){" in nx_ui and "nxLen(reason)>200" in nx_ui and "強制送信の理由を入力してください。" in nx_ui and "mode:'on',reason:''" in nx_ui  # 強制は理由必須（200字）。既定の指定は on
assert "ckKeys(x,'body,confirm,confirmedCount,id,mail,pushAdmitted,pushMode,recipientCount,sentAt,title')" in nx_ui and "typeof x.pushAdmitted!=='boolean'" in nx_ui and "x.pushMode==='off'&&x.pushAdmitted" in nx_ui and "code==='forceLimit'" in nx_ui and "'data-manual-notify-push'" in nx_ui  # 履歴の厳密検査（off は受付済みにならない）・強制の流量制限の案内
assert "fetch('/api/ui/admin/push-service'" in nx_ui and "ckKeys(b,'enabled')" in nx_ui and "c.switchOn=r.data.enabled" in nx_ui and "c.switchOn===false" in nx_ui and "isAdmin:person.isAdmin===true" in adapter  # 全体スイッチの読取は全体管理者だけ・1回だけ・形式違いや権限なしでは何も出さない
assert "if(!v.canManage){nxReset();return;}" in nx_ui and "c.editing||!d||d.open||nxm||mnModal||scModal||cnModal||rqModal||peModal||overviewSave.busy" in nx_ui and 'nxReset();commentEditor=null' in view and "window.SemEventView.closeManualNotify(true)" in adapter and "dialog.dataset.manualNotify" in adapter and "window.SemEventView.manualNotifySubmit()" in adapter  # 非管理者にはタブも呼出しも出さない・編集mode中と他のモーダルの間は開かない・利用者変更／画面離脱で破棄。入口はauthentication.jsから呼ぶ
assert "'-messages-tab'" in nx_ui and "'data-ops-tab':'messages'" in nx_ui and "'data-ops-pane':'messages'" in nx_ui and '[data-ops-tab="messages"]' in view.split('function pgBuild(c){',1)[1][:1800]  # mockと同じ data-ops-tab="messages"。当日進行のタブは通知タブの手前（mockの順）に入る
assert 'ManualNotification' not in (web/'Program.cs').read_text() and not (web/'ProductUI/manual-notification-view.js').exists()  # 新規JSファイルなし・Program.csは変更なし
assert '## UI接続（WP25 PR④）' in (root/'docs/ui/MANUAL-NOTIFICATION-CONNECTION.ja.md').read_text() and '## 管理者の任意通知UI（WP25 PR④）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and 'SEM_FOCUSED_MANUAL_NOTIFY' in (root/'scripts/product-authentication-browser.cjs').read_text()  # 文書・集中検査が追随している
# 日次バックアップの管理画面（BACKUP-SCREEN-CONNECTION。バックアップPR6）：イベント詳細の運営タブ「バックアップ」。UIだけの変更（Runtime・Storage・Program.cs・migration・wwwroot・新規JSは変更しない）。
bk_ui=view.split('// ---- 日次バックアップの管理（PR6）',1)[1].split('// ---- 代理登録（PR⑥',1)[0]
assert "'data-ops-tab':'backup'" in bk_ui and "'data-ops-pane':'backup'" in bk_ui and "class:'panel operations-pane'" in bk_ui and "'-backup-tab'" in bk_ui and "'-backup-panel'" in bk_ui and 'opsKeys(app)' in bk_ui and 'opsDeactivate(c.options.app,c.tab)' in bk_ui and 'if(bk&&bk.tab!==keep)bk.active=false;' in view  # mockの運営タブ規約のまま・選択は他のタブと1つに保つ
assert bk_ui.count("fetch('/api/auth/csrf'")==1 and bk_ui.count('fetch(path,init)')==1 and bk_ui.count("'/api/ui/admin/backup-runs'")==3 and bk_ui.count("'/api/ui/admin/backup-schedule'")==0 and bk_ui.count("'/api/ui/admin/backups'")==0 and 'localStorage' not in bk_ui and 'sessionStorage' not in bk_ui and 'console.' not in bk_ui and 'innerHTML' not in bk_ui  # 接続先はこの2経路だけ（POSTは共通の1か所）。端末保存・console・HTML挿入なし
assert "if(!v.canManage){bkReset();return;}" in bk_ui and "r.body.state==='disabled'" in bk_ui and "if(r.status===403||r.status===404){bkGone(c);return;}" in bk_ui and 'bkLoadSchedule' not in bk_ui and 'bkLoadList' not in bk_ui and "bkMount(v,options,editingOverview,cks);" in view and 'commentEditor=null;bkReset();' in view and 'bkHold()' in view  # 非管理者はタブもAPIも無い・未構成／403／404はタブなし・時刻は全体管理者だけが開いたとき1回だけ読む・利用者変更で破棄
assert "ckKeys(b,'at,bytes,name,result,seconds,state')" in bk_ui and "b.state==='completed'&&b.result==='ok'" in bk_ui and 'bkFailedOk' in bk_ui and "ckKeys(b,'code,error,retryAfterSeconds')" in bk_ui and 'if(!c.runOp)c.runOp=crypto.randomUUID();' in bk_ui  # 応答の厳密検査（失敗・形式違いを成功にしない）・結果不明の再試行は同じ操作番号
assert 'DELETE' not in bk_ui and "method:'DELETE'" not in bk_ui and "'復元" not in bk_ui and "'削除" not in bk_ui and "'停止" not in bk_ui and "'リストア" not in bk_ui  # 削除・復元・停止の操作を置かない（文言の注意書き以外）
assert 'backup-view' not in (web/'Program.cs').read_text() and not (web/'ProductUI/backup-view.js').exists()  # 新規JSファイルなし・Program.csは変更なし
assert '# 日次バックアップの管理画面の接続' in (root/'docs/ui/BACKUP-SCREEN-CONNECTION.ja.md').read_text() and 'BACKUP-SCREEN-CONNECTION' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and 'SEM_FOCUSED_BACKUP_SCREEN' in (root/'scripts/product-authentication-browser.cjs').read_text() and (root/'scripts/backup-screen-browser.cjs').exists()  # 文書・集中検査が追随している
# 代理登録UIの第1段（PR⑥：検索と現状の読取）。T28 PR28-4で運営タブは廃止し、状態と関数だけが残る。新規JSなし・Program.cs変更なし・wwwroot不変。
px_ui=view.split('// ---- 代理登録（PR⑥',1)[1].split('// ---- 代理で操作（タイムテーブル。T28',1)[0]  # T28の新しい区切りより前までが代理登録の状態と関数（pm_ui は別ブロックとして下で検査する）
# PR⑦（代理登録・登録の削除）の書込み部は別ブロック。PR⑥の読取部（px_ui）には書込みを混ぜない。
px_w=px_ui.split('// ---- 代理登録・登録の削除（代理登録の設計書 6.3 PR⑦）',1)[1]
px_ui=px_ui.split('// ---- 代理登録・登録の削除（代理登録の設計書 6.3 PR⑦）',1)[0]
# PR⑧（代理の回答更新）の下書き・差分・競合の部分は更に別ブロック。PR⑦の書込み部（px_w）とは分けて検査する。
px_a=px_w.split('// ---- 代理の回答更新（代理登録の設計書 6.3 PR⑧',1)[1]
px_w=px_w.split('// ---- 代理の回答更新（代理登録の設計書 6.3 PR⑧',1)[0]
_px_all=view.split('// ---- 代理登録（PR⑥',1)[1].split('// ---- 管理者の受付取消（WP19 PR⑩）',1)[0]
assert all(w not in _px_all for w in ("'data-ops-tab':'proxy'","'data-ops-pane':'proxy'",'-proxy-tab','-proxy-panel','function pxBuild(','function pxShow(','px.tab','px.pane','c.pane','c.tab','data-proxy-release','data-proxy-user')) and 'px.tab' not in view and 'if(px&&px.tab!==keep)px.active=false;' not in view and 'PX_INTRO' not in view  # T28 PR28-4：運営タブ「代理登録」（タブ・パネル・専用の描画）は無い。状態（px）と関数は代理で操作が使う
assert "if(!v.canManage){pxReset();return;}" in px_ui and "pxMount(v,options,editingOverview,cks);" in view and 'commentEditor=null;bkReset();pxReset();' in view and 'pxHold()' in view and 'pxSnap()' in view  # 非管理者はタブもAPIも無い・利用者変更で破棄・入力中／送信中は再描画で消さない
assert "'/proxy/subjects/search'" in px_ui and "'/proxy/subject'" in px_ui and px_ui.count('pxPost(c,')==2 and 'fetch(' not in px_ui and 'localStorage' not in px_ui and 'sessionStorage' not in px_ui and 'console.' not in px_ui and 'innerHTML' not in px_ui and 'insertAdjacentHTML' not in px_ui and 'document.write' not in px_ui  # 接続先はこの2経路だけ（POST・CSRFは共通の1か所）。端末保存・console・HTML挿入なし
assert "ckKeys(b,'candidates')" in px_ui and "ckKeys(c,'displayName,participation,userId')" in px_ui and "ckKeys(b,'displayName,maxPicks,ownPhaseSongs,phaseId,questions,selfState,slots,userId')" in px_ui and 'b.userId===id' in px_ui and "ckKeys(q,'id,required,text,type,updatedAt,value')" in px_ui and 'gen!==c.sGen' in px_ui and 'gen!==c.rGen' in px_ui  # 応答の厳密検査（別の対象者・形式違いを採用しない）・古い応答は世代番号で捨てる
assert "if(r.status===404){pxGone(c);return;}" in px_ui and "if(r.status===401){pxUnauth(c);return;}" in px_ui and 'method:' not in px_ui and 'DELETE' not in px_ui and 'proxy/registrations' not in px_ui and 'proxy/answers' not in px_ui  # 404でタブを閉じる・401は再ログイン・読取部に書込み系（登録・回答更新・削除）を混ぜない
# PR⑦＋PR⑧：書込みは登録（/proxy/registrations）・既存の解除（/releases）・回答の更新（/proxy/answers）の3経路だけ（同じ確認ダイアログ・同じ pxPost の1か所）。通知を省く項目を送らない。端末保存・console・HTML挿入なし。
assert "'/proxy/registrations'" in px_w and "'/releases'" in px_w and "'/proxy/answers'" in px_w and px_w.count('proxy/answers')==1 and px_w.count('pxPost(c,')==1 and 'notify:' not in px_w and 'skipMail' not in px_w and 'fetch(' not in px_w and 'localStorage' not in px_w and 'sessionStorage' not in px_w and 'console.' not in px_w and 'innerHTML' not in px_w and 'insertAdjacentHTML' not in px_w and 'document.write' not in px_w and 'method:' not in px_w
assert "if(!m.op||m.sig!==sig){m.op=createUuid();m.sig=sig;}" in px_w and 'rlReason(m.reason)' in px_w and "ckKeys(b,'maxPicks,operationId,ownPhaseSongs,registered,results,spectatorConverted,subjectId')" in px_w and "ckKeys(b,'operationId,released,removed,results')" in px_w and "m.unknown=true;m.locked=true;" in px_w and "const m=pxModal;if(!m||m.busy)return;" in px_w  # 結果不明は同じ操作番号・同じ内容でだけ再送・理由の検査は解除と共通・応答は厳密検査・送信中の二重送信なし
assert "dialog.dataset.proxyEdit){window.SemEventView.proxySubmit();return;}" in adapter and 'window.SemEventView.closeProxy(true);' in adapter and "proxySubmit:pxModSubmit,closeProxy:pxModClose" in view and 'pxModClose(true);if(px){clearTimeout(px.deb);px.sCtl' in view  # 確認ダイアログの送信・破棄・利用者変更での閉鎖が配線されている
# PR⑧：回答の更新（下書き→確認の差分→理由→送信）。下書きはメモリだけ・変更した設問だけに expectedAt を付ける・answerChanged は最新を取得し直して差分を再確認させる（黙って上書きしない）・自由記述は確認画面にだけ。
assert px_a.count('pxPost(c,')==1 and "pxPost(c,'/proxy/subject'" in px_a and all(w not in px_a for w in ('fetch(','localStorage','sessionStorage','console.','innerHTML','insertAdjacentHTML','document.write','method:','notify:','skipMail','proxy/registrations','/releases'))
assert "ckKeys(b,'changed,operationId,status,subjectId')" in px_a and "b.status==='updated'" in px_a and 'b.changed<=n' in px_a and "answers:Object.fromEntries(sent.map(x=>[x.q.id,{value:x.after,expectedAt:x.q.updatedAt}]))" in px_w  # 応答は厳密検査・変更した設問だけを expectedAt（現状読取の updatedAt）つきで送る
assert "if(st===409&&code==='answerChanged'&&ans){pxAnsConflict(m,b);return;}" in px_w and "m.conflict=conflict;" in px_a and 'data-conflict' in px_a and "PX_ANS.conflict" in px_a  # 競合は最新の取得し直し→差分の再確認
assert "if(k===n){toast(" in px_a and 'k===0?' in px_a and "document.querySelector('#dialog-body')?.replaceChildren();" in px_w and 'pxAnsDirty(c)' in view and 'c.pending=id;' in view and "'破棄して切り替える'" in view and "'このまま続ける'" in view  # 全件変更のときだけtoast・changed=0は変更なし・確認画面の自由記述を閉じたらDOMから消す・下書きがあれば切替・再取得は破棄の確認
assert 'ans:null,pending:null' in view and 'c.ans=null;c.pending=null;c.candidates=[]' in view  # 下書きの状態はメモリ（対象者の切替・タブ破棄で捨てる）
assert '# 代理登録UIの第3段（回答の更新）の接続' in (root/'docs/ui/PROXY-UI-ANSWERS-CONNECTION.ja.md').read_text() and 'PROXY-UI-ANSWERS-CONNECTION' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and 'SEM_FOCUSED_PROXY_UI' not in (root/'scripts/product-authentication-browser.cjs').read_text() and not any((root/'scripts'/n).exists() for n in ('proxy-ui-browser.cjs','proxy-ui-register-browser.cjs','proxy-ui-answers-browser.cjs'))  # 文書は残し、旧タブの3つの集中検査は廃止済み（観点は proxy-timetable-browser.cjs が引き継ぐ）
assert '# 代理登録UIの第2段（パートの代理登録・登録の削除）の接続' in (root/'docs/ui/PROXY-UI-REGISTER-CONNECTION.ja.md').read_text() and 'PROXY-UI-REGISTER-CONNECTION' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 文書が追随している
assert '# 代理登録UIの第1段（検索と現状の表示）の接続' in (root/'docs/ui/PROXY-UI-SEARCH-CONNECTION.ja.md').read_text() and 'PROXY-UI-SEARCH-CONNECTION' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 文書が追随している（集中検査は廃止済み。上の第3段の行で確認）
# T28 PR28-1〜3：タイムテーブルの「代理で操作」モード（PROXY-TIMETABLE-CONNECTION）。独立した区切り（代理登録タブの区画・受付取消の区画のどちらにも含めない）。新しい通信先は作らず、代理登録タブと同じ状態・関数（px／pxSelect／pxSearch／pxRegOpen／pxRelOpen／pxAnsStart／pxAnsOpen）を使う。UIだけの変更（Runtime・Storage・Program.cs・migration・wwwroot・新規JSは変更しない）。
pm_ui=view.split('// ---- 代理で操作（タイムテーブル。T28',1)[1].split('// ---- 管理者の受付取消（WP19 PR⑩）',1)[0]
assert all(w not in pm_ui for w in ('fetch(','pxPost(','bkFetch(','overviewSend(','localStorage','sessionStorage','console.','innerHTML','insertAdjacentHTML','document.write','method:','notify:','skipMail','proxy/','/releases','createUuid','XMLHttpRequest','sendBeacon','location.hash','history.')) and 'dangerouslySet' not in pm_ui  # 送信はしない（通信は px の関数だけ）・端末保存・console・HTML挿入なし・通知を省く項目なし
assert "id:'proxy-mode'" in pm_ui and "id:'proxy-bar'" in pm_ui and "if(!v.canManage||editing||!px||px.hidden){pm.on=false;" in pm_ui and "if(wasOn)render(v,options);return;}" in pm_ui and 'pm.on=false;pm.picked.clear();pm.notice=\'\';if(pm.v&&pm.options)render(pm.v,pm.options);' in pm_ui and "if(!pm||pm.key!==key)pm={key,on:false,picked:new Set()" in pm_ui and "pmMount(v,options,editingOverview,cks);" in view and 'pmEnd();}' in view and 'pm=null;}' in view  # 管理者・編集モード外・代理登録が有効なときだけ入口を作る・既定OFF・権限喪失（404）・編集モード・利用者変更で終了
assert "if(!hint){pm.on=false;return;}" in pm_ui and 'pmCells();' in pm_ui and 'pmCells();}\n function enBind' in view and "if(pmOn())return{disabled:true,reason:'代理で操作中は自分の登録はできません',mode:flow};" in view and 'pmOn()' in view.split('function enPanel(',1)[1].split('function enPaint(',1)[0] and "pxRegOpen([...pm.picked])" in pm_ui and "b.onclick=()=>pxRelOpen(s.id)" in pm_ui and "b.onclick=()=>pxSelect(s.userId)" in pm_ui and 'if(s.isOwn){b.disabled=true;' in pm_ui  # モード中は本人の登録を無効にする・代理の選択は本人の選択（en.selected）と別の集合・自分自身は対象にできない・他人の枠は対象の切替・対象者の枠は削除
assert "pxAnsStart();" in pm_ui and "review.onclick=()=>pxAnsOpen()" in pm_ui and "pxSelect(id,true)" in pm_ui and "c.pending!==null" in pm_ui and "'破棄して切り替える'" in pm_ui and "'このまま続ける'" in pm_ui  # 回答の更新は代理登録タブと同じ下書き・確認ダイアログ・切替時の破棄確認
assert '# 代理で操作（タイムテーブル）の接続' in (root/'docs/ui/PROXY-TIMETABLE-CONNECTION.ja.md').read_text() and 'PROXY-TIMETABLE-CONNECTION' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and 'SEM_FOCUSED_PROXY_TIMETABLE' in (root/'scripts/product-authentication-browser.cjs').read_text() and (root/'scripts/proxy-timetable-browser.cjs').exists()  # 文書・集中検査が追随している
# WP25 PR③：管理者の任意通知（サーバーのみ・UI未接続・migrationなし・受信箱のみ・Pushなし）。受信箱へはInboxNotifications経由だけ。権限はDBで毎回確認しTx内で再確認、監査は種別とイベントIDだけ。
mn_service=(web/'Runtime/ManualNotificationService.cs').read_text()
mn_code=''.join(l for l in mn_service.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
mn_endpoints=(web/'Runtime/ManualNotificationEndpoints.cs').read_text()
mn_hist=mn_code.split('SqlQuery<HistoryRaw>',1)[1].split('ToListAsync',1)[0]
assert mn_code.count('SqlQuery<')==1 and mn_code.count('ORDER BY o."AcceptedAt" DESC, o.rowid DESC')==1 and 'LIMIT {take}' in mn_hist and 'WHERE o."EventId" = {eventId}' in mn_hist and 'SqlQuery<HistoryRaw>($"""' in mn_code and 'ThenByDescending(o => o.Id)' not in mn_code and ' LIKE ' not in mn_code and 'FromSql' not in mn_code and 'ExecuteSql' not in mn_code and 'string.Format' not in mn_code and all(w not in mn_hist for w in ('ForceReason','RequestHash','PreviewFingerprint','ActorId'))  # 履歴の並びはAcceptedAt降順→rowid降順（後に書いた行が先）。生SQLは履歴の1本だけで補間文字列のパラメーター化のみ・LIKEなし・要求ハッシュ／強制理由／操作者を選ばない
mn_ep=''.join(l for l in mn_endpoints.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
assert 'AddScoped<ManualNotificationService>' in create_endpoints and 'app.MapSemManualNotifications();' in create_endpoints and 'ManualNotification' not in program  # 明示認証モードの登録だけ（demo・Program.csには現れない）
assert 'u.Enabled' in mn_code and 'u.EmailConfirmed' in mn_code and 'u.SecurityStamp == s.Stamp' in mn_code and 'RevokedAuthSessions' in mn_code and 'u.IsAdmin' in mn_code and 'e.Admins.Any(a => a.UserId == s.UserId)' in mn_code and 'ClaimTypes' not in mn_code and 'IsInRole' not in mn_code  # 権限・セッションはDBで毎回確認（全体管理者または担当管理者）
assert mn_code.count('BeginTransaction(deferred: false)')==1 and mn_code.count('BeginTransaction(deferred: true)')==1 and mn_code.count('AuthorizeCoreAsync(s, eventId, ct)')==2  # 書込みはBEGIN IMMEDIATE・読取はスナップショット。送信Tx内で権限を再確認
send_core=mn_code[mn_code.index('async Task<ManualNotificationResult> SendCoreAsync'):]
assert send_core.index('AuthorizeCoreAsync')<send_core.index('previous.Count > 0')<send_core.index('RecipientsAsync(s, eventId, input.Audience, ct)')<send_core.index('db.Audits.Add(')<send_core.index('InboxNotifications.AddAsync(')<send_core.index('new ManualNotificationRecipient {')<send_core.index('return new(ManualNotificationStatus.Ok, recipients.Length')  # 権限再確認 → 冪等 → 宛先 → 操作＋監査 → 受信箱 → 宛先行（同じTx内）
assert mn_code.count('InboxNotifications.AddAsync(')==1 and 'InboxNotifications.ManualRecipientMax' in mn_code and 'Messages' not in mn_code and 'new Message ' not in mn_code and 'new Message{' not in mn_code  # 受信箱へはInboxNotifications経由だけ（Messagesへ直接書かない）
assert 'ManualRecipientMax = 1000' in inbox_code and 'maxRecipients' in inbox_code and 'RecipientMax = 200' in inbox_code and 'maxRecipients is < 1 or > ManualRecipientMax' in inbox_code  # 任意通知だけ最大1000人（既定200は変更なし・絶対上限1000）
assert all(w not in mn_code+mn_ep for w in ('ILogger','Console.','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','HttpClient','ManualNotificationPush','PushState =','PushDevice','WebPush','ExecuteUpdate','ExecuteDelete','SendEmail','ISemEmailSender'))  # ログ・出力・自前の時刻・通信・Push・メールを使わない
assert 'clock.GetUtcNow()' in mn_code and 'TimeProvider clock' in mn_code and 'migrationBuilder' not in mn_service  # TimeProviderのみ・migrationなし
_at=mn_code.index('new Audit {')
assert mn_code.count('new Audit {')==1 and 'Action = SentAction, EntityId = eventId' in mn_code and 'SentAction = "ManualNotificationSent"' in mn_code and 'Title' not in mn_code[_at:_at+200] and 'Body' not in mn_code[_at:_at+200]  # 監査は種別・操作者・イベントIDだけ（件名・本文を書かない）
assert 'KeyPrefix = "mnt:"' in mn_code and 'OperationPrefix = "mno:"' in mn_code and 'Code: "requestId"' in mn_code and 'Code: "recipientLimit"' in mn_code and 'ManualNotificationStatus.NoRecipients' in mn_code  # 冪等（requestId）・上限・0人
assert 'TitleMax = 80, BodyMax = 2000' in mn_code and 'SiteSettingsEditRules.Clean' in mn_code and 'EnumerateRunes().Count()' in mn_code  # 件名80・本文2000（DBのCHECKと同じ）・制御文字・サロゲート拒否
assert mn_ep.count('ProfileEditEndpoints.Session')==3 and mn_ep.count('JsonPostBoundary.ReadAsync')==1 and mn_ep.count('"no-store"')==3 and mn_ep.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==4 and 'ILogger' not in mn_ep  # 共通の入力境界・セッション・no-store・IP別制限
assert mn_ep.index('UserAllowed(c, session, limiterKey')<mn_ep.index('service.AuthorizeAsync(session, id')<mn_ep.index('ManualNotificationRules.ParseSend')<mn_ep.index('service.SendAsync(')  # 流量 → 権限 → 入力 → 書込み
for _n in ('ManualNotificationUserPermitLimit { get; set; } = 5;','ManualNotificationPreviewUserPermitLimit { get; set; } = 30;','ManualNotificationHistoryUserPermitLimit { get; set; } = 30;'):
    assert _n in create_endpoints
assert 'ManualNotificationService.SentAction' in (web/'Runtime/EventAuditReader.cs').read_text()  # イベント監査ログに種別名を出す
_mc=(root/'tests/Sem.EventAdmin.Checks/ManualNotificationChecks.cs').read_text()
assert 'ManualNotificationChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and 'recipientLimit' in _mc and 'noRecipients' in _mc and 'm_fail_msg' in _mc and 'ManualNotificationPushAdmission' in _mc and '/api/ui/messages/' in _mc and 'Task.WhenAll' in _mc and 'new ManualNotificationInput(' in _mc  # 検査：上限・0人・Tx失敗・Push不使用・MessageReader・並列・Tx内の権限再確認
assert '# 管理者の任意通知の接続' in (root/'docs/ui/MANUAL-NOTIFICATION-CONNECTION.ja.md').read_text() and '## 管理者の任意通知API（WP25 PR③）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 文書が追随している
# WP25 PR⑤：Push送信基盤と任意通知のPush配信（サーバーのみ・Program.cs／UI／wwwroot／migrationは変更なし）。外部送信は IPushSender の背後（HttpPushSender）だけ。秘密・endpointをログ・監査・例外へ出さない。
def _strip(path):
    return ''.join(l for l in path.read_text().splitlines(True) if not l.strip().startswith('//'))
_dl=web/'Runtime/Delivery'
_names=('IPushSender.cs','PushVapid.cs','HttpPushSender.cs','ManualPushPlanner.cs','NotificationWorker.cs','NotificationWorker.Content.cs','NotificationWorker.Scheduled.cs','NotificationWorker.Start.cs','PushDeliveryServiceCollectionExtensions.cs')
_c={n:_strip(_dl/n) for n in _names}
_all=''.join(_c.values())
# 周期の失敗・回復の固定語1行（NoteCycle。例外・SQL・宛先・値は出さない）だけは標準エラーへの出力を許す。それ以外の Console. は従来どおり禁止。
_notice_lines=('Console.Error.WriteLine(suppressedFailures > 0 ? FailureNotice + " repeated=" + (suppressedFailures + 1) : FailureNotice);','Console.Error.WriteLine(RecoveredNotice);')
assert all(_c['NotificationWorker.cs'].count(l)==1 for l in _notice_lines) and 'const string FailureNotice = "SEM_NOTIFICATION_WORKER_FAILED", RecoveredNotice = "SEM_NOTIFICATION_WORKER_RECOVERED"' in _c['NotificationWorker.cs'].replace('public ','')
for _l in _notice_lines: _all=_all.replace(_l,'')
assert all(w not in _all for w in ('ILogger','ILoggerFactory','Console.','Debug.Write','Trace.Write','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','Task.Delay','Environment.GetEnvironmentVariable','TimeProvider.System','migrationBuilder'))  # ログ・出力なし／時刻はTimeProviderだけ／設定はIConfiguration経由
assert 'TimeProvider clock' in _c['NotificationWorker.cs'] and 'clock.GetUtcNow()' in _c['NotificationWorker.cs'] and 'new PeriodicTimer(TimeSpan.FromSeconds(Period), clock)' in _c['NotificationWorker.cs'] and 'TimeProvider clock' in _c['HttpPushSender.cs'] and 'clock.GetUtcNow()' in _c['HttpPushSender.cs']
_http=_c['HttpPushSender.cs']
assert all(w in _http for w in ('AllowAutoRedirect = false','UseProxy = false','UseCookies = false','ConnectTimeout','Timeout = timeout','ConnectCallback = ConnectAsync','HttpCompletionOption.ResponseHeadersRead','new ByteArrayContent([])','PushPayloadEncryption.Encrypt(payload.Plaintext, payload.P256dh, payload.Auth)','PushPayloadEncryption.IsSupported','"aes128gcm"','"application/octet-stream"','"vapid t="','"TTL"','"Urgency"','CreateJwt(uri.GetLeftPart(UriPartial.Authority)'))  # 不追従・タイムアウト・本文なしの経路（空本文）・本文ありは暗号化ファイル経由・VAPID形式
assert all(w not in _http for w in ('ReadAsString','ReadAsByteArray','ReadAsStream','.Content.Read','ServerCertificateCustomValidationCallback','DangerousAccept','IPAddress.Loopback','Aes','HKDF','ECDiffieHellman','RandomNumberGenerator','"Topic"','Crypto-Key','"Encryption"'))  # 応答本文は読まない・証明書検証を外さない・暗号の実装は PushPayloadEncryption.cs だけ（送信器は呼ぶだけ）・Topic／旧方式のヘッダーを付けない
assert _http.index('policy.AllowsEndpoint(target.Endpoint)')<_http.index('PushPayloadEncryption.Encrypt(')<_http.index('http.SendAsync(') and 'CryptographicOperations.ZeroMemory(encrypted)' in _http and 'PushSendOutcome.NotConfigured' in _http[_http.index('PushPayloadEncryption.IsSupported'):_http.index('PushPayloadEncryption.Encrypt(')]  # 規則の確認→暗号化→送信の順・暗号化できない環境は NotConfigured・暗号文は使い終えたら消す
assert _http.index('policy.AllowsEndpoint(target.Endpoint)')<_http.index('http.SendAsync(') and 'policy.AllowsAddress(a)' in _http and 'PushAddressBlockedException' in _http  # 送信直前にendpointを再検証・接続先アドレスも検査（SSRF）
assert 'PushDeviceRules.IsAllowedEndpoint(endpoint)' in _http and 'public static bool IsAllowedEndpoint(string text) => Endpoint(text);' in (web/'Runtime/PushDeviceRules.cs').read_text()  # 登録時と同じ許可規則
assert 'PushContent(redacted)' in _c['IPushSender.cs'] and 'Invalid push content.' in _c['IPushSender.cs']  # 本文・鍵の型も値を出さない
assert 'PushTarget(redacted)' in _c['IPushSender.cs'] and 'PushVapidSettings(redacted)' in _c['PushVapid.cs'] and 'FixedTimeEquals' in _c['PushVapid.cs'] and 'DSASignatureFormat.IeeeP1363FixedFieldConcatenation' in _c['PushVapid.cs'] and 'ES256' in _c['PushVapid.cs'] and 'JwtLifetimeSeconds = 3600' in _c['PushVapid.cs']  # 値を出さない・ES256・exp≤12時間
_srcs=[p for p in (root/'src').rglob('*.cs') if '/Migrations/' not in p.as_posix() and '/obj/' not in p.as_posix() and '/bin/' not in p.as_posix() and p.name!='OperationHistoryCatalog.cs']  # 操作履歴の表示名の表（Action文字列を引くだけで、監査を書く・読む経路ではない）は、Action文字列の書き手の走査から除く
_content_users=[p.relative_to(root).as_posix() for p in _srcs if 'new PushContent(' in p.read_text()]
assert sorted(_content_users)==['src/Sem.Web/Runtime/Delivery/NotificationWorker.Content.cs','src/Sem.Web/Runtime/PushDeviceTestService.cs']  # 本文（PushContent）を作る呼び出し元は端末別テスト送信と、ワーカーの本文の組み立て（T71 PR③b）だけ
_enc=_strip(_dl/'PushPayloadEncryption.cs')  # T71 PR①：Push本文の暗号化（純粋関数。送信・ログ・時計・設定・保存を持たない）
assert all(w in _enc for w in ('ECDiffieHellman','DeriveRawSecretAgreement','HKDF.Extract','HKDF.Expand','AesGcm','RandomNumberGenerator.Fill','"WebPush: info\\0"u8','"Content-Encoding: aes128gcm\\0"u8','"Content-Encoding: nonce\\0"u8','HeaderLength = SaltLength + 4 + 1 + KeyIdLength','RecordSize = 4096','TagLength = 16','0x02','MaxAppPlaintextLength = 1024','payload-too-large','CryptographicOperations.ZeroMemory'))
assert all(w not in _enc for w in ('ILogger','Console.','Debug.Write','Trace.Write','DateTime','TimeProvider','Task.Delay','HttpClient','HttpRequestMessage','SocketsHttpHandler','DbContext','IConfiguration','Environment.','File.','PushVapid','migrationBuilder','static byte[] _','ToString()'))  # 通信・時計・設定・保存・ログなし／鍵を静的に保持しない
assert 'new ArgumentException("' in _enc and '+ e' not in _enc and 'Message' not in _enc  # 例外は固定語だけ（値を連結しない）
_det=[p.relative_to(root).as_posix() for p in _srcs if 'EncryptDeterministic' in p.read_text()]
assert _det==['src/Sem.Web/Runtime/Delivery/PushPayloadEncryption.cs']  # 決定的な版は暗号化のファイル自身だけ（本番の呼び出しなし。検査はtests内）
_use=[p.relative_to(root).as_posix() for p in _srcs if 'PushPayloadEncryption.' in p.read_text() and p.name!='PushPayloadEncryption.cs']
assert sorted(_use)==['src/Sem.Web/Runtime/Delivery/HttpPushSender.cs','src/Sem.Web/Runtime/Delivery/IPushSender.cs','src/Sem.Web/Runtime/Delivery/NotificationWorker.Content.cs']  # T71 PR②：呼び出しは送信器（暗号化の実行）と PushContent（定数の参照）だけ。PushTarget に Content を載せて送る呼び出し元（ワーカー・端末サービス）はPR③
_http_users=[p.relative_to(root).as_posix() for p in _srcs if any(w in p.read_text() for w in ('HttpClient','SocketsHttpHandler','HttpRequestMessage','WebRequest','TcpClient'))]
assert sorted(_http_users)==['src/Sem.Web/Runtime/Delivery/HttpPushSender.cs','src/Sem.Web/Runtime/EventTimetableSheetFetcher.cs']  # 外部送信は HttpPushSender と公開Spreadsheetの取得口（T42）だけ（Runtimeの他の場所からHTTP送信しない）
_impls=[p.relative_to(root).as_posix() for p in _srcs if ': IPushEndpointPolicy' in p.read_text()]
assert _impls==['src/Sem.Web/Runtime/Delivery/HttpPushSender.cs'] and ': IPushSender' in _c['HttpPushSender.cs'] and 'LoopbackTestPolicy' not in _all and 'IPushEndpointPolicy' not in _c['PushDeliveryServiceCollectionExtensions.cs']  # 本番のendpoint規則は ProductionPushEndpointPolicy だけ。検査用のloopback許可は tests 内だけで、本番のDI登録から到達できない
_di=_c['PushDeliveryServiceCollectionExtensions.cs']
assert 'new HttpPushSender(settings, sp.GetRequiredService<TimeProvider>())' in _di and 'new DisabledPushSender()' in _di and _di.count('AddHostedService(')==1 and 'PushVapidSettings.Load(name => configuration[name])' in _di
assert 'services.AddSemPushDelivery();' in (web/'Runtime/EventDetailEndpoints.cs').read_text() and all(w not in program for w in ('PushDelivery','NotificationWorker','IPushSender','Delivery'))  # 登録は AddSemEventReads の中だけ（Program.cs・demoは変更なし）
_w=_c['NotificationWorker.cs']
assert all(w in _w for w in ('Period = 30','ClaimMax = 50','SendConcurrency = 20','MaxAttempts = 5','LeaseSeconds = 120','BackoffSeconds = [60, 300, 900, 3600]','MaxDegreeOfParallelism = SendConcurrency'))
assert _w.count('d.Claim == claim')==2 and _w.count('d.State == Claimed && d.Claim == claim')==2 and 'ExecuteUpdateAsync' in _w and 'BeginTransaction(deferred: false)' in _w  # claimが一致する行だけを確定。Goneは同じTx（BEGIN IMMEDIATE）
assert all(w in _w for w in ('NotificationReader.IsVisible(','u.EmailConfirmed','user.SecurityStamp','RevokedAuthSessions','ManualPushPlanner.Fingerprint(','admission is null','unix >= row.ExpiresAt'))  # 送信直前の再確認
_a=_w[_w.index('new Audit {'):_w.index('new Audit {')+260]
assert 'Endpoint' not in _a and 'Auth' not in _a.replace('AuditGone','') and 'ExecuteDeleteAsync' in _w  # Goneの監査は端末Idだけ
_p=_c['ManualPushPlanner.cs']
assert 'AdmissionSeconds = 600' in _p and '!pushAvailable) return;' in _p and 'Endpoint =' not in _p and 'P256dh' not in _p and '.Auth' not in _p  # 無効（VAPID未設定）なら何も作らない・端末の秘密を複製しない
_svc=(web/'Runtime/ManualNotificationService.cs').read_text()
assert _svc.count('await ManualPushPlanner.AdmitAsync(db, operationId, recipients, input.PushMode, PushAvailability.IsConfigured(pushSender), now, ct);')==1 and _svc.index('new ManualNotificationRecipient {')<_svc.index('ManualPushPlanner.AdmitAsync(')<_svc.index('return new(ManualNotificationStatus.Ok, recipients.Length')  # 受付は送信Txの中・宛先の記録の後（ロールバックされれば何も残らない）
# 通知ごとのPush指定・強制送信（MANUAL-PUSH-MODE-CONNECTION）：サーバー側の不変条件。migrationは追加しない（PushMode／ForceReason は #293 で追加済みの列）。
_svc_code=''.join(l for l in _svc.splitlines(True) if not l.strip().startswith('//') and not l.strip().startswith('///'))
_sc=_svc_code[_svc_code.index('async Task<ManualNotificationResult> SendCoreAsync'):]
assert 'ForceLimit = 3, ForceWindowSeconds = 24 * 60 * 60' in _svc_code and _svc_code.count('ManualNotificationStatus.ForceLimited')==1  # 流量制限（1管理者あたり24時間に3回。暫定値）は1か所の定数
assert _sc.index('AuthorizeCoreAsync')<_sc.index('previous.Count > 0')<_sc.index('ModeForced')<_sc.index('ForceLimit')<_sc.index('RecipientsAsync(s, eventId, input.Audience, ct)')<_sc.index('db.Audits.Add(')  # 権限再確認 → 冪等（再送は上限に数えない）→ 強制の理由・流量 → 宛先 → 操作＋監査
assert "PushMode = input.PushMode, ForceReason = input.PushMode == ManualNotificationRules.ModeForced ? input.ForceReason : null" in _svc_code and _svc_code.count('new Audit {')==1 and 'ForceReason' not in _svc_code[_svc_code.index('new Audit {'):_svc_code.index('new Audit {')+260]  # 理由は操作行だけに保存し、監査へは入れない
assert 'ManualNotificationRules.ModeOn => ' not in _svc_code and ': new object[] { eventId, i.Title, i.Body }' in _svc_code and '"off" }' in _svc_code and '"force", i.ForceReason' in _svc_code  # 冪等のcanonical key：on は旧3要素のまま（互換）、off／force は4要素目を足す
assert '_ => i.Mail ? new object[] { eventId, i.Title, i.Body, "on", "mail" } : new object[] { eventId, i.Title, i.Body }' in _svc_code and '"off", "mail" }' in _svc_code and '"force", i.ForceReason ?? "", "mail" }' in _svc_code  # T58 PR-3：mail が false（省略）は従来と同一の正規形、true のときだけ末尾に "mail"
assert 'n != "mail"' in _svc_code and 'throw new ManualNotificationInputException("mail")' in _svc_code and 'JsonValueKind.True or JsonValueKind.False' in _svc_code  # mail は省略可・真偽だけ（それ以外は400 mail）
assert _svc.count('ManualMailPlanner.AdmitAsync(db, operationId, recipients, input.Mail, now, ct)')==1 and _svc.index('ManualPushPlanner.AdmitAsync(')<_svc.index('ManualMailPlanner.AdmitAsync(')<_svc.index('return new(ManualNotificationStatus.Ok, recipients.Length')  # T58 PR-3：メールの受付は送信Txの中・Pushの受付の後（応答の形は変えない）
assert 'pushAdmitted = x.PushAdmitted, mail = x.Mail' in mn_ep and 'pushAdmitted = r.Sent.PushAdmitted, mail = r.Sent.Mail' in mn_ep and mn_ep.replace('Email','').replace('email','').replace('ISemEmailSender','').count('mail')==2 and 'ManualMailPlanner.AdmittedAsync(db, ids, ct)' in _svc and _svc.count('ManualMailPlanner.AdmittedAsync(')==3  # T58 PR-4：応答・履歴に mail（メールを受け付けたか。Admission の有無だけ。宛先・件数は返さない）
assert 'ForceReason' not in mn_ep and 'forceReason' not in mn_ep and 'forceLimit' in mn_ep and 'pushAdmitted = x.PushAdmitted' in mn_ep and 'pushAdmitted = r.Sent.PushAdmitted' in mn_ep  # エンドポイントは理由を返さない（応答は pushMode／pushAdmitted だけ）
assert 'ForceReasonMax = 200' in _svc_code and '"forceReason"' in _svc_code and '"pushMode"' in _svc_code and 'ModeWire' in _svc_code  # 入力検査：理由1〜200字・固定コード
_w2=(web/'Runtime/Delivery/NotificationWorker.cs').read_text()
assert _w2.index('"Deactivated"')<_w2.index('"ModeOff"')<_w2.index('"User"')<_w2.index('ActorMayForceAsync')<_w2.index('ManualPushPlanner.OptedOut')<_w2.index('"NoDevice"')  # 配信優先：全体スイッチ → Push指定Off → 利用者 → オプトアウト（強制を除く）→ 端末
assert 'ActorMayForceAsync(db, operation.ActorId, recipient.EventId, ct)' in _w2 and 'u.Enabled && u.EmailConfirmed' in _p and 'u.IsAdmin || db.SessionEvents.Any(e => e.Id == eventId && e.Admins.Any(a => a.UserId == actorId))' in _p  # 送信時に強制した人の権限（有効・メール確認済み・全体管理者または担当）を再確認する
assert 'if (pushMode == ManualNotificationRules.ModeOff || !pushAvailable) return;' in _p and 'forced || !db.Set<UserNotificationPreference>()' in _p and 'forced ? new HashSet<string>' in _p  # Off は受付を作らない・強制は受付時のオプトアウトを無視（端末の絞り込みは変えない）
assert (root/'tests/Sem.EventAdmin.Checks/ManualPushModeChecks.cs').exists() and 'ManualPushModeChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and 'ManualPushModeAsync' in (root/'tests/Sem.Notification.Checks/WorkerChecks.cs').read_text() and 'forceLimit' in (root/'tests/Sem.EventAdmin.Checks/ManualPushModeChecks.cs').read_text()  # 検査が追随している
assert '# 通知ごとのPush指定と強制送信の接続' in (root/'docs/ui/MANUAL-PUSH-MODE-CONNECTION.ja.md').read_text() and 'MANUAL-PUSH-MODE-CONNECTION' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and 'SEM_FOCUSED_MANUAL_NOTIFY' in (root/'docs/ui/MANUAL-PUSH-MODE-CONNECTION.ja.md').read_text()  # 文書が追随している
for _f in ('tests/Sem.Notification.Checks/HttpSenderChecks.cs','tests/Sem.Notification.Checks/WorkerChecks.cs','tests/Sem.Notification.Checks/Harness.cs'):
    assert (root/_f).exists()
_t=(root/'tests/Sem.Notification.Checks/WorkerChecks.cs').read_text()+(root/'tests/Sem.Notification.Checks/HttpSenderChecks.cs').read_text()
assert all(w in _t for w in ('Task.WhenAll','RetryLimit','Deactivated','NotVisible','Stamp','Session','DeviceChanged','PushSendOutcome.Gone','PushSendOutcome.NotConfigured','無効の間に送られた通知','AllowAutoRedirect' if False else 'リダイレクトは追従せず','ES256','DNS rebinding','CREATE TRIGGER'))  # 検査の網羅
assert 'HostedService' in (root/'tests/Sem.Notification.Checks/Program.cs').read_text() and 'AddHostedService' not in (root/'tests/Sem.Notification.Checks/Harness.cs').read_text() and 'ILogger' not in _t  # 検査のHarnessはHostedServiceを登録せず RunOnceAsync を直接呼ぶ
assert '# Push配信の接続' in (root/'docs/ui/PUSH-DELIVERY-CONNECTION.ja.md').read_text() and '## Push配信（WP25 PR⑤）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 文書が追随している
assert ci_runs('Sem.Notification.Checks')
# WP25 PR⑥：管理ルール（開催通知・準備通知）の保存API（サーバーのみ・UI／wwwroot／Program.cs／migrationは変更なし）。EventPushRulesを書く経路はこのサービスだけ。
def _code(path):
    return ''.join(l for l in path.read_text().splitlines(True) if not l.strip().startswith('//'))
_pr_svc=_code(web/'Runtime/EventPushRuleService.cs')
_pr_ep=_code(web/'Runtime/EventPushRuleEndpoints.cs')
assert 'AddScoped<EventPushRuleService>' in create_endpoints and 'app.MapSemEventPushRules();' in create_endpoints and 'EventPushRule' not in program  # 明示認証モードの登録だけ（demo・Program.csには現れない）
assert all(w not in _pr_svc+_pr_ep for w in ('ILogger','Console.','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','HttpClient','Task.Delay','migrationBuilder','new Message ','PushState','PushDevice'))  # ログ・出力・自前の時刻・通信・受信箱／Pushへの書込みなし
assert 'clock.GetUtcNow()' in _pr_svc and 'TimeProvider clock' in _pr_svc  # 時刻はTimeProviderだけ
assert 'u.Enabled' in _pr_svc and 'u.EmailConfirmed' in _pr_svc and 'u.SecurityStamp == s.Stamp' in _pr_svc and 'RevokedAuthSessions' in _pr_svc and 'u.IsAdmin' in _pr_svc and 'e.Admins.Any(a => a.UserId == s.UserId)' in _pr_svc and 'ClaimTypes' not in _pr_svc and 'IsInRole' not in _pr_svc  # 権限・セッションはDBで毎回確認（全体管理者または担当管理者）
assert _pr_svc.count('BeginTransaction(deferred: false)')==1 and _pr_svc.count('BeginTransaction(deferred: true)')==1 and _pr_svc.count('AuthorizeCoreAsync(s, eventId, ct)')==2  # 書込みはBEGIN IMMEDIATE・権限確認はスナップショット。保存Tx内で権限を再確認
_pr_core=_pr_svc[_pr_svc.index('async Task<EventPushRuleResult> CoreAsync'):]
assert _pr_core.index('AuthorizeCoreAsync')<_pr_core.index('db.Set<EventPushRule>().AsNoTracking()')<_pr_core.index('db.Set<EventPushRule>().Add(')<_pr_core.index('ExecuteUpdateAsync(')  # 権限再確認 → 現在行の読取 → 挿入／条件付きUPDATE（同じTx内）
assert 'r.Version == old' in _pr_core and 'SetProperty(r => r.Version, old + 1)' in _pr_core and 'updated == 0' in _pr_core and 'updated != 1' in _pr_core and 'SaveChangesAsync(ct) != 2' in _pr_core and 'SaveChangesAsync(ct) != 1' in _pr_core  # 版による条件付きUPDATE＋行数確認
assert 'ArmedAt, enabled ? unix : (long?)null' in _pr_core and 'ArmedProgressVersion, armed' in _pr_core and 'ArmedAt = unix' in _pr_core and 'ProgressVersionAsync' in _pr_core and 'OpeningReminder' in _pr_svc and 'SongPreparation' in _pr_svc  # ONでArmed設定・OFFでnull
assert 'KeyPrefix = "evr:"' in _pr_svc and 'Action = action, EntityId = eventId' in _pr_core and _pr_core.count('new Audit {')==2 and 'EnabledAction = "EventPushRuleEnabled"' in _pr_svc and 'DisabledAction = "EventPushRuleDisabled"' in _pr_svc  # 冪等キー・監査は種別とイベントIDだけ
assert 'EventPushRuleService.EnabledAction' in (web/'Runtime/EventAuditReader.cs').read_text() and 'EventPushRuleService.DisabledAction' in (web/'Runtime/EventAuditReader.cs').read_text()  # イベント監査ログに種別名を出す
assert 'Route = "/api/ui/events/{id}/notifications/rules/{kind}"' in _pr_ep and _pr_ep.count('MapPost(')==1 and 'MapGet(' not in _pr_ep and _pr_ep.count('JsonPostBoundary.ReadAsync')==1 and _pr_ep.count('ProfileEditEndpoints.Session')==1 and _pr_ep.count('"no-store"')==1 and _pr_ep.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==1 and 'BodyLimit = 1024' in _pr_ep  # POST1本・共通の入力境界・セッション・no-store・IP別制限
assert _pr_ep.index('UserAllowed(c, session)')<_pr_ep.index('service.AuthorizeAsync(session, id')<_pr_ep.index('TryParse(document.RootElement')<_pr_ep.index('service.SaveAsync(')  # 流量 → 権限 → 入力 → 保存
assert 'PushRuleSaveUserPermitLimit { get; set; } = 30;' in create_endpoints and '"push-rule:"' in _pr_ep  # 暫定30回/分（ユーザー別）
assert 'public sealed record NotificationRule(string Kind,bool Configured,bool Enabled,long Version,int? LeadMinutes);' in (web/'Runtime/NotificationReader.cs').read_text()  # 読取は既存GETへversionと何分前（leadMinutes）を加えただけ（新規GETなし）
import re as _re
# 同じ文の中で EventPushRule へ書く（Add／ExecuteUpdate／ExecuteDelete／Remove）か、EventPushRule を新規に作るファイル。読むだけ（WP25 PR⑧のスケジューラ）は含めない。
_pr_writers=[p.relative_to(root).as_posix() for p in _srcs if _re.search(r'Set<EventPushRule>\(\)[^;]*?\.(Add|AddRange|ExecuteUpdate\w*|ExecuteDelete\w*|Remove|RemoveRange)\(', p.read_text()) or 'new EventPushRule' in p.read_text() or 'db.EventPushRules' in p.read_text()]
assert _pr_writers==['src/Sem.Web/Runtime/EventPushRuleService.cs']  # EventPushRulesを書く経路はこのサービスだけ
_prc=(root/'tests/Sem.EventAdmin.Checks/EventPushRuleChecks.cs').read_text()
assert 'EventPushRuleChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and all(w in _prc for w in ('Task.WhenAll','CREATE TRIGGER','RoleChecks.Changed','Audits,EventPushRules','EventPushRuleService>()','ArmedProgressVersion','PushRuleSaveUserPermitLimit'))  # 検査：並列・Tx失敗・変わる表・Tx内の権限再確認・Armed・流量
assert '# 管理ルールの接続' in (root/'docs/ui/PUSH-RULE-CONNECTION.ja.md').read_text() and '## 管理ルールの保存API（WP25 PR⑥）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 文書が追随している
# WP25 PR⑧：開催通知・準備通知の予約の照合と配信（サーバーのみ・Program.cs／UI／wwwroot／migrationは変更なし）。外部送信は IPushSender の背後だけ。ログ・Consoleなし・時刻はTimeProviderだけ。
_s8=_strip(_dl/'NotificationScheduler.cs'); _w8=_strip(_dl/'NotificationWorker.Scheduled.cs'); _all8=_s8+_w8
assert all(w not in _all8 for w in ('ILogger','ILoggerFactory','Console.','Debug.Write','Trace.Write','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','Task.Delay','Environment.GetEnvironmentVariable','TimeProvider.System','migrationBuilder','HttpClient','HttpRequestMessage','HttpPushSender','new DisabledPushSender','ManualNotificationPushActivation'))  # ログ・出力なし／時刻はTimeProviderだけ／HTTPを直接使わない／任意通知の全体設定（Activation）に依らない
assert 'TimeProvider clock' in _s8 and 'clock.GetUtcNow()' in _s8 and 'sender.SendAsync(new PushTarget(verdict.Endpoint!, ttl, "normal", content), ct)' in _w8 and _w8.count('sender.SendAsync(')==1  # 送信は IPushSender の背後（注入された送信器）の1か所だけ
assert 'await NotificationScheduler.RunAsync(scopes, clock, ct);' in _c['NotificationWorker.cs'] and 'RunScheduledAsync(ct)' in _c['NotificationWorker.cs'] and 'partial class NotificationWorker' in _c['NotificationWorker.cs']  # 周期（RunOnceAsync）の中で照合→送信
assert 'BeginTransaction(deferred: false)' in _s8 and 'Set<EventPushRule>().AsNoTracking()' in _s8  # 照合はイベントごとのBEGIN IMMEDIATE。ルールは読むだけ（書く経路は EventPushRuleService のみ＝PR⑥の検査）
assert all(w in _s8 for w in ('OpeningLeadSeconds = 120 * 60','PreparationLeadSeconds = 10 * 60','due >= opening.ArmedAt','version > prep.ArmedProgressVersion','actual >= armedAt','"PreviousStart"','"PrepStart"','TargetStarted','PartRemoved','Hex("epd|"'))  # 120分前・10分前・有効化前を遡及しない・実開始が起点
assert _w8.count('d.Claim == claim')==2 and _w8.count('d.Status == Sending && d.Claim == claim')==2 and 'BeginTransaction(deferred: false)' in _w8 and 'ExecuteUpdateAsync' in _w8  # claimが一致する行だけを確定。Goneは同じTx
assert all(w in _w8 for w in ('NotificationReader.IsVisible(','u.EmailConfirmed','device.SecurityStamp != user.SecurityStamp','RevokedAuthSessions','ManualPushPlanner.Fingerprint(','rule.Version != row.RuleVersion','NotificationScheduler.Fingerprint(reservation) != row.SourceFingerprint','NotificationScheduler.RecipientsAsync(','now.ToUnixTimeSeconds() >= row.Expires','ScheduledKinds.Contains(d.Kind)'))  # 送信直前の再確認
_a8=_w8[_w8.index('new Audit {'):_w8.index('new Audit {')+260]
assert 'Endpoint' not in _a8 and 'Auth' not in _a8.replace('AuditGone','') and 'ExecuteDeleteAsync' in _w8  # Goneの監査は端末Idだけ
assert all(w not in program for w in ('NotificationScheduler','Scheduled','Reservation'))  # Program.cs は変更なし
_t8=(root/'tests/Sem.Notification.Checks/SchedulerChecks.cs').read_text()
assert 'SchedulerChecks.RunAsync()' in (root/'tests/Sem.Notification.Checks/Program.cs').read_text() and 'ILogger' not in _t8 and 'AddHostedService' not in _t8
assert all(w in _t8 for w in ('Task.WhenAll','遡及','TargetStarted','PartRemoved','RetryWindow','"User"','"Stamp"','"Session"','"NotVisible"','"Recipient"','"NoDevice"','"DeviceChanged"','Expired','DisabledPushSender','PushSendOutcome.Gone','同じ入力から同じ予約','4つのワーカーが同時に'))  # 検査の網羅
assert '## 予約と開催・準備通知（WP25 PR⑧）' in (root/'docs/ui/PUSH-DELIVERY-CONNECTION.ja.md').read_text() and '## 予約と開催・準備通知（WP25 PR⑧）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 文書が追随している
assert '配信は次のPR⑧で接続する' not in (root/'docs/ui/PUSH-RULE-CONNECTION.ja.md').read_text() and '## 予約と配信（PR⑧）' in (root/'docs/ui/PUSH-RULE-CONNECTION.ja.md').read_text()
# WP25 PR⑨：本人の開始通知（PartStart）のPush配信（サーバーのみ・Program.cs／UI／wwwroot／migrationは変更なし）。PR⑧の claim／lease／再確認／確定を再利用し、外部送信は IPushSender の背後だけ。
_s9=_strip(_dl/'StartNotificationScheduler.cs'); _v9=_strip(_dl/'NotificationWorker.Start.cs'); _all9=_s9+_v9
assert all(w not in _all9 for w in ('ILogger','ILoggerFactory','Console.','Debug.Write','Trace.Write','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','Task.Delay','Environment.GetEnvironmentVariable','TimeProvider.System','migrationBuilder','HttpClient','HttpRequestMessage','HttpPushSender','new DisabledPushSender','sender.SendAsync','ManualNotificationPushActivation','NotificationReservation'))  # ログ・出力なし／時刻はTimeProviderだけ／送信はPR⑤⑧の経路（ここでは送らない）／予約表・任意通知の全体設定に依らない
assert 'TimeProvider clock' in _s9 and 'clock.GetUtcNow()' in _s9 and 'await StartNotificationScheduler.RunAsync(scopes, clock, ct);' in _c['NotificationWorker.cs'] and _c['NotificationWorker.cs'].index('NotificationScheduler.RunAsync(scopes')<_c['NotificationWorker.cs'].index('StartNotificationScheduler.RunAsync(scopes')<_c['NotificationWorker.cs'].index('RunScheduledAsync(ct)')  # 周期（RunOnceAsync）の中で 照合→開始通知の展開→送信
assert 'StartNotificationScheduler.Kind' in _w8 and 'ScheduledKinds.Contains(d.Kind)' in _w8 and 'VerifyStartAsync(db, row, now, ct)' in _w8 and _w8.count('sender.SendAsync(')==1 and 'PartStart' in _s9  # 送信・claim・確定は PR⑧ の1か所を共有（Kind に PartStart を加えただけ）
assert 'BeginTransaction(deferred: false)' in _s9 and 'Set<PartStartPreference>().AsNoTracking()' in _s9 and 'Set<PartStartPreference>().Where' not in _s9 and 'ExecuteDeleteAsync' not in _s9  # 照合はイベントごとのBEGIN IMMEDIATE。設定は読むだけ（書く経路は StartNotificationService のみ）
assert all(w in _s9 for w in ('WindowSeconds = 300','v > (p.ArmedProgressVersion ?? 0)','starts[p.PartId] >= p.ArmedAt','p.Enabled','Point == "Start"','Hex(','NotificationScheduler.DeliveryId(','Status, "Cancelled"','visible.Contains(d.UserId)','NotificationReader.IsVisible(','u.EmailConfirmed','u.SecurityStamp == d.SecurityStamp','RevokedAuthSessions','now < w.ActualAt + WindowSeconds'))  # ON後の実開始だけ（遡及しない）・実開始が起点・短い期限・取消・本人の有効な端末だけ
assert all(w in _v9 for w in ('pref is not { Enabled: true }','pref.Version != row.RuleVersion','version <= (pref.ArmedProgressVersion ?? 0)','actual < pref.ArmedAt','StartNotificationScheduler.Fingerprint(','NotificationReader.IsVisible(','u.EmailConfirmed','device.SecurityStamp != user.SecurityStamp','RevokedAuthSessions','ManualPushPlanner.Fingerprint(','device.UserId != row.UserId','LoadTimetableAsync'))  # 送信直前の再確認
assert 'UserId == row.UserId' in _v9 and 'p.UserId == row.UserId' in _v9  # 再確認で読む設定は本人の行だけ
_pw=[p.relative_to(root).as_posix() for p in _srcs if _re.search(r'Set<PartStartPreference>\(\)[^;]*?\.(Add|AddRange|ExecuteUpdate\w*|ExecuteDelete\w*|Remove|RemoveRange)\(', p.read_text()) or 'new PartStartPreference' in p.read_text()]
assert _pw==['src/Sem.Web/Runtime/StartNotificationService.cs']  # PartStartPreferencesを書く経路は保存サービスだけ（配信は読むだけ）
assert all(w not in program for w in ('StartNotificationScheduler','PartStart'))  # Program.cs は変更なし
_t9=(root/'tests/Sem.Notification.Checks/StartDeliveryChecks.cs').read_text()
assert 'StartDeliveryChecks.RunAsync()' in (root/'tests/Sem.Notification.Checks/Program.cs').read_text() and 'ILogger' not in _t9 and 'AddHostedService' not in _t9 and 'OrderBy(x => x.Id)' in _t9
assert all(w in _t9 for w in ('Task.WhenAll','遡及','"Preference"','"User"','"Stamp"','"Session"','"NotVisible"','"NoDevice"','"DeviceChanged"','"Part"','Expired','DisabledPushSender','PushSendOutcome.Gone','RetryWindow','同じ入力から同じ配信','4つのワーカーが同時に','他人','StartNotificationService'))  # 検査の網羅
assert '## 本人の開始通知の配信（PR⑨）' in (root/'docs/ui/PUSH-DELIVERY-CONNECTION.ja.md').read_text() and '## 本人の開始通知の配信（WP25 PR⑨）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and '配信（PR⑨）' in (root/'docs/ui/PUSH-DEVICE-CONNECTION.ja.md').read_text()  # 文書が追随している
# WP25 PR⑩：登録・解除メール（本人への連絡）のoutboxと送信（サーバーのみ・Program.cs／UI／wwwroot／migrationは変更なし）。積む経路は BusinessMailOutbox だけ（登録・解除の確定と同じトランザクション）、送信は ISemEmailSender の背後だけ。
_o10=_strip(web/'Runtime/BusinessMail.cs'); _m10=_strip(_dl/'NotificationWorker.Mail.cs'); _en10=_strip(web/'Runtime/EventEntryService.cs'); _rl10=_strip(web/'Runtime/EventReleaseService.cs')
assert all(w not in _o10+_m10 for w in ('ILogger','ILoggerFactory','Console.','Debug.Write','Trace.Write','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','Task.Delay','Environment.GetEnvironmentVariable','TimeProvider.System','migrationBuilder','HttpClient','SmtpClient','MailKit','new SmtpEmailSender','FromSql','SqlQuery','ExecuteSql','db.Audits','Audits.Add','new Audit'))  # ログ・出力なし／時刻はTimeProviderだけ／SMTPの実体（SmtpEmailSender）へは触れない／監査行を増やさない
assert 'TimeProvider clock' in _c['NotificationWorker.cs'] and 'ISemEmailSender? mail = null' in _c['NotificationWorker.cs'] and 'await RunMailAsync(ct)' in _c['NotificationWorker.cs'] and _c['NotificationWorker.cs'].index('RunScheduledAsync(ct)')<_c['NotificationWorker.cs'].index('RunMailAsync(ct)')  # 既存の周期（RunOnceAsync）の末尾で送る（新しいタイマーなし）
assert _m10.count('.SendAsync(')==1 and 'mail ?? new DisabledEmailSender()' in _m10 and 'EmailSendOutcome.NotConfigured' in _m10 and 'Pending, "NotConfigured"' in _m10 and 'attemptsDelta' in _m10 and '-1, ct' in _m10  # 送信は1か所・未設定は成功にせず Pending のまま試行を消費しない
assert all(w in _m10 for w in ('d.Status == Sending && d.Claim == claim','Attempts < MaxAttempts','MailWindowSeconds = 24 * 3600','"RetryLimit"','"RetryWindow"','"Permanent"','"Transient"','"EmailChanged"','"Operation"','u.EmailConfirmed','u.Enabled','BusinessMailOutbox.Open(','StringComparison.OrdinalIgnoreCase','BackoffSeconds[','MailTemplateStore.LoadAsync(db,','BusinessMailComposer.Compose(row.Id, row.Kind, payload, template, common)','OperationCanceledException'))  # claim一致だけ確定・試行上限・期限・バックオフ・送信直前の再確認（利用者・メール変更・操作）
assert 'SemMessageId.For(MessagePurpose, notificationId)' in _o10 and 'Protect(JsonSerializer.Serialize(payload))' in _o10 and 'ProtectorPurpose = "SEM.BusinessMail.v1"' in _o10 and 'u.Enabled && u.EmailConfirmed' in _o10 and 'BeginTransaction' not in _o10 and 'SaveChanges' not in _o10 and 'ExecuteUpdate' not in _o10  # Message-IDは通知Idから一定・payloadはData Protection・宛先は有効かつメール確認済みの本人・保存は呼び出し側のTx
assert _en10.count('BusinessMailOutbox.AddAsync(')==2 and 'BusinessMailOutbox.Register' in _en10 and 'BusinessMailOutbox.Answers, key, subject, "", now, ct, proxyBy: actorName' in _en10 and _rl10.count('BusinessMailOutbox.AddAsync(')==1 and 'BusinessMailOutbox.Release' in _rl10 and 'kind == "Release"' in _rl10 and 'IDataProtectionProvider protection' in _en10+_rl10  # 登録・解除の確定経路と、代理の回答更新（代理登録の設計書 PR④・Kind=Answers・変更者名つき）だけ（観覧・本人の回答・コメントは積まない）
_ans10=_en10[_en10.index('static string AnswersHash('):_en10.index('static string CommentHash(')]
assert _ans10.count('BusinessMailOutbox.AddAsync(')==1 and _ans10.index('if (proxy)')<_ans10.index('if (answersChanged > 0)')<_ans10.index('BusinessMailOutbox.AddAsync(')<_ans10.index('if (!queued) throw new Abort')<_ans10.index('db.SaveChangesAsync(ct) != expected')  # 回答の通知は代理で値が変わったときだけ・積めなければ中止・同じ SaveChanges
assert _en10.index('BusinessMailOutbox.AddAsync(')<_en10.index('db.SaveChangesAsync(ct) != expected') and _rl10.index('BusinessMailOutbox.AddAsync(')<_rl10.index('db.SaveChangesAsync(ct) != expectedWrites')  # 同じ SaveChanges（同じコミット）に載る
_bw=[p.relative_to(root).as_posix() for p in _srcs if _re.search(r'BusinessNotifications\s*\.\s*(Add|AddRange|Remove|RemoveRange|ExecuteUpdate\w*|ExecuteDelete\w*)\(|Set<BusinessNotification>\(\)[^;]*?\.(Add|ExecuteUpdate\w*|ExecuteDelete\w*)\(|new BusinessNotification\b', p.read_text())]
assert _bw==['src/Sem.Web/Runtime/BusinessMail.cs'], _bw  # BusinessNotifications へ行を足す経路は outbox だけ。サービス・エンドポイントは直接書かない
_bu=sorted(p.relative_to(root).as_posix() for p in _srcs if 'BusinessNotification' in _strip(p))
assert _bu==['src/Sem.Hosting/AccountErasure.cs','src/Sem.Hosting/BackupRestorer.cs','src/Sem.Hosting/EventSnapshotCatalog.cs','src/Sem.Storage/Data/ApplicationDbContext.cs','src/Sem.Storage/Models/Core/BusinessNotifications.cs','src/Sem.Web/Runtime/BusinessMail.cs','src/Sem.Web/Runtime/BusinessMailAggregation.cs','src/Sem.Web/Runtime/Delivery/NotificationWorker.Mail.cs','src/Sem.Web/Runtime/DeliveryFailureService.cs'], _bu  # 参照するのは モデル・outbox・送信ワーカーと、復元（PR7）が作業コピー上で未送信を Cancelled にする1文と、アカウント削除の消去（AccountErasure。削除と復元後の再消去で共有）が本人の行を消す1文だけ（状態の更新は送信ワーカーの claim一致の条件付きUPDATEだけ。復元は稼働中のDBを書かない。送信失敗の画面（DeliveryFailureService）は件数と時刻・種類・固定語の理由を読むだけで書かない）
assert _m10.count('ExecuteUpdateAsync')==4 and _m10.count('Mails(db)')>=4  # 送信ワーカーの更新は整理2・claim1・確定1の条件付きUPDATE
assert _strip(web/'Runtime/BusinessMail.cs').count('new BusinessNotification')==1 and 'ExecuteDeleteAsync' not in _m10 and 'Remove(' not in _m10  # 追加は1か所・送信側は削除しない
assert all(w not in program for w in ('BusinessMail','BusinessNotification','RunMailAsync')) and 'AddSemMail()' in program  # Program.cs は変更なし（送信器は既存の AddSemMail。T31 段2で引数なし）
_t10=(root/'tests/Sem.Notification.Checks/BusinessMailChecks.cs').read_text(); _e10=(root/'tests/Sem.EventEntry.Checks/BusinessMailChecks.cs').read_text()
assert 'BusinessMailChecks.RunAsync()' in (root/'tests/Sem.Notification.Checks/Program.cs').read_text() and 'BusinessMailChecks.RunAsync()' in (root/'tests/Sem.EventEntry.Checks/Program.cs').read_text() and 'ILogger' not in _t10+_e10 and 'AddHostedService' not in _t10 and 'ISemEmailSender' in _t10 and 'FakeSmtpServer' in _t10  # 偽の送信器・loopbackの偽SMTPだけ
assert all(w in _t10 for w in ('NotConfigured','"Expired"','"RetryLimit"','"Permanent"','"EmailChanged"','"Operation"','"Payload"','Task.WhenAll','Message-ID','MimeMessage.Load','rcpt550','rcpt451','LeaseUntil','他のワーカー','DisabledEmailSender')) and all(w in _e10 for w in ('Task.WhenAll','fail_bm_notice','fail_bm_audit','fail_bm_rel','SpectatorChecks.Spec','平文','CreateProtector("SEM.Other.v1")','RemoveSpectator'))  # 検査の主な観点
assert all(w not in _t10+_e10 for w in ('smtp.','brevo','Brevo','smtp-relay','api-key','xsmtpsib'))  # 実SMTP・実資格情報を検査へ書かない
assert '.Select(x => x.Id).Order()' in _e10 or 'OrderBy(x => x.Id)' in _e10  # 比較は実行ごとに変わるIDの順序に依存させない（Idで並べてから比べる）
_d10=(root/'docs/ui/BUSINESS-MAIL-CONNECTION.ja.md').read_text()
assert all(w in _d10 for w in ('#/admin/mail','SEM.BusinessMail.v1','NotConfigured','Message-ID','EmailChanged','RetryLimit','Brevo','ユーザー作業','観覧')) and '## 登録・解除メールのoutboxと送信（WP25 PR⑩）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and '登録・解除メール（PR⑩）' in (root/'docs/ui/PUSH-DELIVERY-CONNECTION.ja.md').read_text()  # 文書が追随している
# WP25 PR⑪：管理者向け日次ダイジェスト（サーバーのみ・Program.cs／UI／wwwroot／migrationは変更なし）。作る経路は DailyDigestPlanner だけ（BEGIN IMMEDIATE・1日1通）、状態の更新は送信ワーカーだけ、送信は ISemEmailSender の背後だけ。
_p11=_strip(web/'Runtime/DailyDigest.cs'); _w11=_strip(_dl/'NotificationWorker.Digest.cs')
assert all(w not in _p11+_w11 for w in ('ILogger','ILoggerFactory','Console.','Debug.Write','Trace.Write','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','Task.Delay','Environment.GetEnvironmentVariable','TimeProvider.System','migrationBuilder','HttpClient','SmtpClient','MailKit','new SmtpEmailSender','FromSql','SqlQuery','ExecuteSql','db.Audits','Audits.Add','new Audit'))  # ログ・出力なし／時刻はTimeProviderだけ／SMTPの実体へは触れない／監査行を増やさない
assert all(w in _p11 for w in ('SendHourJst = 8','TimeSpan.FromHours(9)','BeginTransaction(deferred: false)','DailyDigestRuns.AsNoTracking().AnyAsync(r => r.Day == day','u.Enabled && u.EmailConfirmed','"Register" || o.Kind == "Release"','SemMessageId.For(MessagePurpose, mailId)','MessagePurpose = "sem-daily-digest"','DueOf(day, hour, minute)','AddHours(48)','OrderBy(u => u.Id','BusinessMailOutbox.Clean'))  # 08:00 JST以降・1トランザクション・既存Runなら作らない・有効かつ確認済みの管理者・成功した登録／解除だけ・Message-IDは送信行のIdから一定
assert _p11.count('new DailyDigestMail')==1 and _p11.count('new DailyDigestRun')==1 and 'Remove(' not in _p11 and 'ExecuteDelete' not in _p11+_w11 and 'ProtectedPayload' not in _p11+_w11  # 追加は1か所ずつ・削除しない・保存列に件名・本文を持たない
assert all(w in _w11 for w in ('d.Status == Sending && d.Claim == claim','Attempts < MaxAttempts','DailyDigestPlanner.DeadlineOf(row.Day)','"RetryLimit"','"RetryWindow"','"Permanent"','"Transient"','"NotConfigured"','"Role"','"Empty"','"User"','u.EmailConfirmed','u.Enabled','OperationCanceledException','BackoffSeconds['))  # claim一致だけ確定・試行上限・期限・バックオフ・送信直前の再確認（利用者・権限・件数）
assert _w11.count('.SendAsync(')==1 and 'mail ?? new DisabledEmailSender()' in _w11 and 'Pending, "NotConfigured"' in _w11 and '-1, ct' in _w11 and _w11.count('ExecuteUpdateAsync')==4  # 送信は1か所・未設定は成功にせず試行を消費しない・更新は整理2・claim1・確定1の条件付きUPDATE
assert 'RunDigestAsync(ct)' in _c['NotificationWorker.cs'] and _c['NotificationWorker.cs'].index('RunMailAsync(ct)')<_c['NotificationWorker.cs'].index('RunDigestAsync(ct)') and 'new PeriodicTimer' in _c['NotificationWorker.cs'] and 'PeriodicTimer' not in _p11+_w11  # 既存の周期の末尾で作成・送信（新しいタイマーなし）
_dw=[p.relative_to(root).as_posix() for p in _srcs if _re.search(r'DailyDigest(Runs|Mails)\s*\.\s*(Add|AddRange|Remove|RemoveRange|ExecuteUpdate\w*|ExecuteDelete\w*)\(|new DailyDigest(Run|Mail)\b|Set<DailyDigest\w+>\(\)[^;]*?\.(Add|ExecuteUpdate\w*|ExecuteDelete\w*)\(', p.read_text())]
assert _dw==['src/Sem.Web/Runtime/DailyDigest.cs'], _dw  # 行を足す経路は作成（DailyDigestPlanner）だけ。状態の更新は Digests(db)（送信ワーカー）の条件付きUPDATEだけ
_du=sorted(p.relative_to(root).as_posix() for p in _srcs if 'DailyDigest' in _strip(p) and '/Migrations/' not in p.as_posix())
assert _du==['src/Sem.Hosting/AccountErasure.cs','src/Sem.Hosting/BackupRestorer.cs','src/Sem.Hosting/EventSnapshotCatalog.cs','src/Sem.Hosting/ServiceSettingsRestorer.cs','src/Sem.Storage/Data/ApplicationDbContext.cs','src/Sem.Storage/Models/Core/CoreModels.cs','src/Sem.Storage/Models/Core/DailyDigestService.cs','src/Sem.Storage/Models/Core/PartStartPreferences.cs','src/Sem.Web/Runtime/DailyDigest.cs','src/Sem.Web/Runtime/Delivery/NotificationWorker.Digest.cs','src/Sem.Web/Runtime/DeliveryFailureService.cs','src/Sem.Web/Runtime/EventAuditReader.cs','src/Sem.Web/Runtime/NoticeDeliveryPlanner.cs','src/Sem.Web/Runtime/NotificationKindService.cs','src/Sem.Web/Runtime/NotificationPreferenceEndpoints.cs','src/Sem.Web/Runtime/NotificationPreferenceService.cs','src/Sem.Web/Runtime/NotificationReader.cs','src/Sem.Web/Runtime/SiteSettingsEditEndpoints.cs','src/Sem.Web/Runtime/SiteSettingsEditService.cs'], _du  # 参照するのは モデル・作成・送信ワーカーと、本人のオプトアウト項目（DailyDigestOptedOut）の読取・保存と、種類ごとの設定（日次ダイジェスト。QNT41）の読取・書き写しと、復元（PR7）が作業コピー上で未送信を Cancelled にする1文と、送信時刻（ServiceSettings.DailyDigestHourJst。T50）の列・保存・監査ラベルと、サービス設定の復元（ServiceSettingsRestorer）が同じ列を戻す1箇所だけ
assert all(w not in program for w in ('DailyDigest','RunDigestAsync')) and 'AddSemMail()' in program  # Program.cs は変更なし（送信器は既存の AddSemMail。T31 段2で引数なし）
_t11=(root/'tests/Sem.Notification.Checks/DailyDigestChecks.cs').read_text()
assert 'DailyDigestChecks.RunAsync()' in (root/'tests/Sem.Notification.Checks/Program.cs').read_text() and 'ILogger' not in _t11 and 'AddHostedService' not in _t11 and 'FakeMailSender' in _t11 and 'IncludeDigest' in _t11  # 偽の送信器だけ（実SMTPへは接続しない）
assert all(w in _t11 for w in ('Task.WhenAll','遡及','At0759','NotConfigured','"Expired"','"RetryLimit"','"RetryWindow"','"Permanent"','"Role"','"Empty"','"User"','Spectate','Message-ID','DisabledEmailSender','Sentinel','DbUpdateException','.Order()'))  # 08:00前・並列・遡及なし・成功分だけ・権限外を含めない・0件は送らない・再確認・SMTP未設定・再試行・個人情報・一意制約
assert all(w not in _t11 for w in ('smtp.','brevo','Brevo','smtp-relay','api-key','xsmtpsib'))  # 実SMTP・実資格情報を検査へ書かない
_d11=(root/'docs/ui/DAILY-DIGEST-CONNECTION.ja.md').read_text()
assert all(w in _d11 for w in ('#/admin/mail','NotConfigured','Message-ID','RetryLimit','Brevo','ユーザー作業','オプトアウト','08:00','DailyDigestMails','仮判断')) and '## 管理者向け日次ダイジェスト（WP25 PR⑪）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and '日次ダイジェスト（PR⑪）' in (root/'docs/ui/BUSINESS-MAIL-CONNECTION.ja.md').read_text()  # 文書が追随している
# サービス全体のPush配信（VAPIDの有無で決まる。切り替えのスイッチは廃止）。旧・WP25 PR⑩の全体スイッチAPI（ManualPushActivation*）は無い。表（Activations・Operations）は残すが、どこからも書かない。
_ps_svc=_code(web/'Runtime/PushServiceStatusService.cs')
_ps_ep=_code(web/'Runtime/PushServiceStatusEndpoints.cs')
assert not (web/'Runtime/ManualPushActivationService.cs').exists() and not (web/'Runtime/ManualPushActivationEndpoints.cs').exists() and 'ManualPushActivation' not in create_endpoints and 'AddScoped<PushServiceStatusService>' in create_endpoints and 'app.MapSemPushServiceStatus();' in create_endpoints and 'PushService' not in program  # 明示認証モードの登録だけ（demo・Program.csには現れない）
assert all(w not in _ps_svc+_ps_ep for w in ('ILogger','Console.','DateTime.Now','DateTime.UtcNow','HttpClient','Task.Delay','migrationBuilder','PushDevice','Environment.GetEnvironmentVariable','IConfiguration','MapPost','MapPut','MapDelete','SaveChanges','Add(','ExecuteUpdate','ExecuteDelete'))  # 読むだけ（書かない・設定値を読まない）
assert 'u.Enabled' in _ps_svc and 'u.EmailConfirmed' in _ps_svc and 'u.SecurityStamp == s.Stamp' in _ps_svc and 'RevokedAuthSessions' in _ps_svc and 'u.IsAdmin' in _ps_svc and 'ClaimTypes' not in _ps_svc and 'IsInRole' not in _ps_svc  # 権限・セッションは毎回DBで確認
assert 'Route = "/api/ui/admin/push-service"' in _ps_ep and _ps_ep.count('MapGet(')==1 and 'MapPost' not in _ps_ep and _ps_ep.count('"no-store"')==1 and 'StatusCodes.Status404NotFound' in _ps_ep and 'StatusCodes.Status401Unauthorized' in _ps_ep and 'RequireRateLimiting(EventDetailEndpoints.ReadPolicy)' in _ps_ep  # 読取だけ・no-store・非管理者は404
assert 'PushAvailability.IsConfigured(c.RequestServices.GetService<IPushSender>())' in _ps_ep and 'enabled =' in _ps_ep and 'sender.' not in _ps_ep  # enabled は送信器の有無の真偽だけ（鍵・設定値を読まない）
_pa=(web/'Runtime/Delivery/IPushSender.cs').read_text()
assert 'sender is not null and not DisabledPushSender' in _pa and 'PushAvailability.IsConfigured(pushSender)' in (web/'Runtime/ManualNotificationService.cs').read_text() and 'IPushSender? pushSender = null' in (web/'Runtime/ManualNotificationService.cs').read_text()  # 任意通知のPush受付はVAPIDの有無だけで決める
_ma_writers=[p.relative_to(root).as_posix() for p in _srcs if _re.search(r'Set<ManualNotificationPushActivation(Operation)?>\(\)[^;]*?\.(Add|AddRange|ExecuteUpdate\w*|ExecuteDelete\w*|Remove|RemoveRange)\(', p.read_text()) or 'new ManualNotificationPushActivat' in p.read_text()]
assert _ma_writers==['src/Sem.Storage/Models/Core/ManualNotificationPushPolicy.cs'] or _ma_writers==[], _ma_writers  # 旧・全体スイッチの表を書く経路は製品に無い（表の定義だけ残る）
assert 'ManualNotificationPushActivation' not in (web/'Runtime/Delivery/ManualPushPlanner.cs').read_text() and 'ManualNotificationPushActivation' not in (web/'Runtime/Delivery/NotificationWorker.cs').read_text()  # 受付・送信直前の再確認は旧・全体スイッチを見ない
assert 'PushServiceStatusChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and 'SwitchApiAsync' in (root/'tests/Sem.Notification.Checks/WorkerChecks.cs').read_text() and 'PushAvailable' in (root/'tests/Sem.Notification.Checks/Harness.cs').read_text()  # 検査が追随している
assert '# サービス全体のPush配信（VAPIDの有無）' in (root/'docs/ui/MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md').read_text()  # 文書が追随している
# 日次バックアップPR3：実行時刻設定API（サーバーのみ・UI／wwwroot／Program.csは変更なし。新しい表はmigration AddBackupSchedule）。BackupSchedules を書く経路はこのサービスだけ。
_bs_svc=_code(web/'Runtime/BackupScheduleService.cs')
_bs_ep=_code(web/'Runtime/BackupScheduleEndpoints.cs')
assert 'AddScoped<BackupScheduleService>' in create_endpoints and 'app.MapSemBackupSchedule();' in create_endpoints and 'BackupSchedule' not in program  # 明示認証モードの登録だけ（demo・Program.csには現れない）
assert all(w not in _bs_svc+_bs_ep for w in ('ILogger','Console.','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','HttpClient','Task.Delay','migrationBuilder','TimeZoneInfo','Environment.GetEnvironmentVariable','IConfiguration','System.IO','File.'))  # ログ・出力・自前の時刻・コンテナTZ・環境変数・ファイルなし
assert 'clock.GetUtcNow()' in _bs_svc and 'TimeProvider clock' in _bs_svc and 'DefaultMinutes = 3 * 60 + 30' in _bs_svc  # 時刻はTimeProviderだけ・既定は03:30（JSTの分で持つ）
assert 'u.Enabled' in _bs_svc and 'u.EmailConfirmed' in _bs_svc and 'u.SecurityStamp == s.Stamp' in _bs_svc and 'RevokedAuthSessions' in _bs_svc and 'u.IsAdmin' in _bs_svc and 'ClaimTypes' not in _bs_svc and 'IsInRole' not in _bs_svc  # 権限・セッションはDBで毎回確認（全体管理者だけ）
assert _bs_svc.count('BeginTransaction(deferred: false)')==1 and _bs_svc.count('BeginTransaction(deferred: true)')==1 and _bs_svc.count('AdminCoreAsync(s, ct)')==1 and _bs_svc.count('AdminCoreAsync(s, c)')==2  # 書込みはBEGIN IMMEDIATE・権限確認はスナップショット。変更Tx内で権限を再確認
_bs_core=_bs_svc[_bs_svc.index('async Task<BackupScheduleResult> SaveCoreAsync'):]
assert _bs_core.index('AdminCoreAsync')<_bs_core.index('previous.Contains(key)')<_bs_core.index('currentVersion != input.ExpectedVersion')<_bs_core.index('BackupSchedules.Add(')<_bs_core.index('ExecuteUpdateAsync(')<_bs_core.index('new Audit')  # 権限再確認 → 冪等照合 → 版照合 → INSERT／条件付きUPDATE → 監査（同じTx内）
assert 'x.Version == expected' in _bs_core and 'changed != 1' in _bs_core and 'Version = 1' in _bs_core and 'var next = expected + 1' in _bs_core and 'Code: "version"' in _bs_core and 'Code: "operationId"' in _bs_core  # 版の条件付き更新・行数確認・行なしは版1・競合は固定コード
assert _bs_core.count('new Audit')==1 and 'AuditAction = "BackupScheduleChanged"' in _bs_svc and 'AuditEntity = "backup"' in _bs_svc and 'KeyPrefix = "bks:"' in _bs_svc and 'Detail = BackupScheduleRules.Format(currentMinutes) + "→" + BackupScheduleRules.Format(minutes) + "（JST）"' in _bs_core  # 監査は種別・backup・時刻の前後だけ（利用者ID・操作番号・メールを含めない）
assert 'timeOfDayMinutesJst' in _bs_svc and 'TryGetInt32(out var minutes) || minutes is < 0 or > MaxMinutes' in _bs_svc and 'MaxMinutes = 24 * 60 - 1' in _bs_svc and 'ValueKind != JsonValueKind.Number' in _bs_svc  # 0〜1439の整数だけ（文字列・真偽値・null・小数・指数は不可）
assert 'Route = "/api/ui/admin/backup-schedule"' in _bs_ep and _bs_ep.count('MapPost(')==1 and _bs_ep.count('MapGet(')==1 and all(x not in _bs_ep for x in ('MapPut','MapDelete','MapPatch')) and _bs_ep.count('RequireRateLimiting(EventDetailEndpoints.ReadPolicy)')==1 and _bs_ep.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==1 and 'BodyLimit = 1024' in _bs_ep  # GET1本（読取制限）＋POST1本（1KiB・既存のIP別政策）
assert _bs_ep.count('ProfileEditEndpoints.Session')==2 and _bs_ep.count('JsonPostBoundary.ReadAsync')==1 and _bs_ep.count('"no-store"')==2 and _bs_ep.count('QueryString.HasValue')==2 and 'StatusCodes.Status403Forbidden' in _bs_ep and 'StatusCodes.Status404NotFound' not in _bs_ep and 'BackupScheduleUserPermitLimit { get; set; } = 30;' in create_endpoints  # 通常セッション＋共通のPOST境界＋ユーザー別30回/分＋no-store＋クエリ400＋非管理者は403
assert _bs_ep.index('UserAllowed(c, session, "save")')<_bs_ep.index('service.AuthorizeAsync')<_bs_ep.index('BackupScheduleRules.Parse')<_bs_ep.index('service.SaveAsync')  # 流量 → 権限 → 入力検査 → 変更（非管理者へ入力検査の結果を返さない）
assert 'UpdatedBy' not in _bs_ep and 'userId' not in _bs_ep.lower().replace('s.userid','')  # 応答へ変更者を出さない
_bs_writers=[p.relative_to(root).as_posix() for p in _srcs if _re.search(r'BackupSchedules\.(Add|AddRange|Where\([^;]*?\)\s*\.ExecuteUpdate\w*|ExecuteDelete\w*|Remove|RemoveRange)\(', p.read_text()) or 'new BackupSchedule' in p.read_text() or _re.search(r'Set<BackupSchedule>\(\)[^;]*?\.(Add|AddRange|ExecuteUpdate\w*|ExecuteDelete\w*|Remove|RemoveRange)\(', p.read_text())]
assert _bs_writers==['src/Sem.Web/Runtime/BackupScheduleService.cs'], _bs_writers  # BackupSchedules を書く経路はこのサービスだけ
_bsc=(root/'tests/Sem.EventAdmin.Checks/BackupScheduleChecks.cs').read_text()
assert 'BackupScheduleChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and all(w in _bsc for w in ('Task.WhenAll','CREATE TRIGGER','RoleChecks.Changed','BackupScheduleUserPermitLimit','"version"','"operationId"','"timeOfDayMinutesJst"','1440','Sentinel','403','BackupScheduleChanged','（JST）'))  # 検査：並列・Tx失敗・変わる表・流量・権限・409・範囲外・監査・秘密値なし
assert '# 日次バックアップの実行時刻設定の接続' in (root/'docs/ui/BACKUP-SCHEDULE-CONNECTION.ja.md').read_text() and '## 日次バックアップの実行時刻設定（サーバー。バックアップPR3）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and 'AddBackupSchedule' in (root/'docs/storage/FOUNDATION.ja.md').read_text()  # 文書が追随している
# 日次バックアップPR5：手動バックアップAPI（サーバーのみ・UI／wwwroot／Program.csは変更なし。migrationなし）。実行部（IBackupManualExecutor）は未登録＝disabled。BackupManualRun の監査を書く経路はこのサービスだけ。
_bm_svc=_code(web/'Runtime/BackupManualService.cs')
_bm_ep=_code(web/'Runtime/BackupManualEndpoints.cs')
assert 'AddScoped<BackupManualStore>' in create_endpoints and 'AddSingleton<BackupManualCoordinator>' in create_endpoints and 'app.MapSemBackupManual();' in create_endpoints and 'BackupManual' not in program and 'IBackupManualExecutor' not in program and 'BackupRunner' not in program  # 明示認証モードの登録だけ（demo・Program.csには現れない。実行部の登録はPR4）
assert all(w not in _bm_svc+_bm_ep for w in ('ILogger','Console.','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','HttpClient','migrationBuilder','TimeZoneInfo','Environment.GetEnvironmentVariable','IConfiguration','System.IO','File.','Directory.','e.Message','ex.Message'))  # ログ・自前の時刻・環境変数・ファイル・例外本文なし（保存先の実体はBackupRunnerだけが触る）
assert 'Task.Delay' not in _bm_svc and 'Task.Run' not in _bm_svc and 'clock.GetUtcNow()' in _bm_svc and 'TimeProvider clock' in _bm_svc and 'TimeSpan.FromMinutes(10)' in _bm_svc  # 時刻はTimeProviderだけ・クールダウン10分
assert 'runner.RunAsync(BackupKind.Manual, ct)' in _bm_svc and 'BackupKind.Auto' not in _bm_svc and 'new BackupRunner' not in _bm_svc  # 手動の名前形式で既存のBackupRunnerを呼ぶだけ（作成・検証・backup.lockはBackupRunner）
assert 'u.Enabled' in _bm_svc and 'u.EmailConfirmed' in _bm_svc and 'u.SecurityStamp == s.Stamp' in _bm_svc and 'RevokedAuthSessions' in _bm_svc and 'u.IsAdmin' in _bm_svc and 'db.EventAdmins.AsNoTracking().AnyAsync(a => a.UserId == s.UserId' in _bm_svc and 'ClaimTypes' not in _bm_svc and 'IsInRole' not in _bm_svc  # 権限・セッションはDBで毎回確認（全体管理者または担当管理者）
assert 'AuditAction = "BackupManualRun"' in _bm_svc and 'AuditEntity = "backup"' in _bm_svc and 'KeyPrefix = "bkm:"' in _bm_svc and _bm_svc.count('new Audit')==1 and 'Detail = result' in _bm_svc and 'EntityId = AuditEntity' in _bm_svc  # 監査は種別・backup・結果の固定語だけ（操作番号・利用者・名前・パスを含めない）
assert 'ResultWords = ["ok", "unavailable", "space", "copy", "verify", "mark", "cancelled", "failed"]' in _bm_svc and 'ResultWords.Contains(stage)' in _bm_svc and 'var ok = outcome.Succeeded && outcome.Stage == "ok"' in _bm_svc and 'BackupNames.Manual.IsMatch(n)' in _bm_svc  # 応答・監査の結果は固定語に丸める。成功は実行器が検証済みと返したときだけ。名前は手動の名前形式だけ
assert _bm_svc.index('FindAsync(actor, input.OperationId')<_bm_svc.index('Remaining(Latest(previous')<_bm_svc.index('lastAccepted = clock.GetUtcNow()')<_bm_svc.index('_ = ExecuteAsync(mine, previous)') and 'lock (gate) lastAccepted = previous;' in _bm_svc and 'finally { Finish(run, response); }' in _bm_svc  # 実行中の判定 → 記録済みの再送 → クールダウン → 実行。busyはクールダウンを消費しない。受付の枠は必ず解放
assert 'lifetime.ApplicationStopping' in _bm_svc and 'RequestAborted' not in _bm_svc  # 実行は要求の切断で止めず、アプリの停止だけで止まる
assert 'Route = "/api/ui/admin/backup-runs"' in _bm_ep and _bm_ep.count('MapPost(')==1 and _bm_ep.count('MapGet(')==1 and all(x not in _bm_ep for x in ('MapPut','MapDelete','MapPatch','MapMethods')) and 'Delete' not in _bm_svc.replace('DeleteBehavior','') and 'File.Delete' not in _bm_ep  # 削除APIを足さない and _bm_ep.count('RequireRateLimiting(EventDetailEndpoints.ReadPolicy)')==1 and _bm_ep.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==1 and 'BodyLimit = 512' in _bm_ep  # GET1本（読取制限）＋POST1本（512B・既存のIP別政策）
assert _bm_ep.count('ProfileEditEndpoints.Session')==2 and _bm_ep.count('JsonPostBoundary.ReadAsync')==1 and _bm_ep.count('"no-store"')==2 and _bm_ep.count('QueryString.HasValue')==2 and 'StatusCodes.Status403Forbidden' in _bm_ep and 'StatusCodes.Status404NotFound' not in _bm_ep and 'BackupManualUserPermitLimit { get; set; } = 30;' in create_endpoints and 'BackupManualWait { get; set; } = TimeSpan.FromSeconds(5);' in create_endpoints  # 通常セッション＋共通のPOST境界＋ユーザー別30回/分＋no-store＋クエリ400＋非管理者は403
_bm_run=_bm_ep[_bm_ep.index('static async Task Run('):]
assert _bm_run.index('UserAllowed(c, session, "run")')<_bm_run.index('store.AuthorizeAsync')<_bm_run.index('BackupManualRules.Parse')<_bm_run.index('coordinator.RequestAsync')  # 流量 → 権限 → 入力検査 → 実行（非管理者へ入力検査の結果を返さない）
assert 'case BackupManualKind.Completed when r.Run is { Result: "ok" } run:' in _bm_ep and 'state = "failed"' in _bm_ep and 'StatusCodes.Status202Accepted' in _bm_ep and 'StatusCodes.Status409Conflict' in _bm_ep and 'StatusCodes.Status429TooManyRequests' in _bm_ep and 'StatusCodes.Status503ServiceUnavailable' in _bm_ep and 'code = "busy"' in _bm_ep and 'code = "cooldown"' in _bm_ep and 'code = "disabled"' in _bm_ep  # 成功（200）はokだけ。失敗は成功として返さない。固定語のbusy／cooldown／disabled
assert 'UpdatedBy' not in _bm_ep and 'ActorId' not in _bm_ep and 'userId' not in _bm_ep.lower().replace('session.userid','')  # 応答へ操作者を出さない
_bm_writers=[p.relative_to(root).as_posix() for p in _srcs if '"BackupManualRun"' in p.read_text() and p.parts[-3:-1]!=('tests','Sem.EventAdmin.Checks')]
assert _bm_writers==['src/Sem.Web/Runtime/BackupManualService.cs'], _bm_writers  # BackupManualRun の監査を書く／読む経路はこのサービスだけ
_bmc=(root/'tests/Sem.EventAdmin.Checks/BackupManualChecks.cs').read_text()
assert 'BackupManualChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and all(w in _bmc for w in ('Task.WhenAll','RoleChecks.Changed','BackupManualUserPermitLimit','"cooldown"','"busy"','"disabled"','Sentinel','403','BackupManualRun','new BackupRunner(','backup.lock','verified.json','"unavailable"','FakeBackupExecutor'))  # 検査：並列・クールダウン・busy・未構成・失敗注入・監査・権限・実BackupRunner・秘密値なし
assert '# 手動バックアップAPIの接続' in (root/'docs/ui/BACKUP-MANUAL-CONNECTION.ja.md').read_text() and '## 手動バックアップAPI（サーバー。バックアップPR5）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and 'BACKUP-MANUAL-CONNECTION.ja.md' in (root/'docs/runtime/DAILY-BACKUP-DESIGN.ja.md').read_text()  # 文書が追随している
# 保管一覧の読取API（GET /api/ui/admin/backups）：サーバーのみ・GETだけ・専用の読取窓・名前とパスを返さない・保存先を変更しない。
_bl_svc=_code(web/'Runtime/BackupListService.cs'); _bl_ep=_code(web/'Runtime/BackupListEndpoints.cs')
assert 'Route = "/api/ui/admin/backups"' in _bl_ep and _bl_ep.count('MapGet(')==1 and all(x not in _bl_ep for x in ('MapPost','MapPut','MapDelete','MapPatch','MapMethods')) and _bl_ep.count('RequireRateLimiting(EventCreationEndpoints.BackupStatePolicy)')==1 and 'ReadPolicy' not in _bl_ep and '"no-store"' in _bl_ep  # GET1本・専用の読取窓（sem-event-read を消費しない）・no-store
assert 'AddScoped<BackupListService>' in create_endpoints and 'app.MapSemBackupList();' in create_endpoints and 'BackupList' not in program  # 実認証モードの登録だけ（demo・Program.csに無い）
assert all(w not in _bl_svc for w in ('File.Delete','Directory.Delete','File.Write','File.Move','File.Copy','Directory.CreateDirectory','File.Create','.Delete(','e.Message','ex.Message','Console.','ILogger')) and 'ScanLimit = 5000, ItemLimit = 100' in _bl_svc and _bl_svc.count('LinkTarget is not null')>=4  # 読取のみ・件数上限・リンクを辿らない
assert 'name =' not in _bl_ep and 'name:' not in _bl_ep and 'Path' not in _bl_ep and 'record BackupListItem(string Kind, long At, bool Verified, long? Bytes)' in _bl_svc  # 応答の1件は種類・時刻・検証済み・サイズだけ（名前・パスを持たない）
_blc=(root/'tests/Sem.EventAdmin.Checks/BackupListChecks.cs').read_text()
assert 'BackupListChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and all(w in _blc for w in ('RoleChecks.Changed','Sentinel','sem-event-read','"disabled"','"unavailable"','CreateSymbolicLink','ScanLimit','StatusLimitBytes','nextAuto','pre-restore','BackupManualUserPermitLimit'))  # 検査：権限・未構成・リンク・上限・専用窓・秘密値なし
assert '# 保管一覧の読取APIの接続' in (root/'docs/ui/BACKUP-LIST-CONNECTION.ja.md').read_text() and 'BACKUP-LIST-CONNECTION' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and 'BACKUP-LIST-CONNECTION' in (root/'docs/ui/BACKUP-SCREEN-CONNECTION.ja.md').read_text()  # 文書が追随している
# 日次バックアップPR4：自動実行ワーカー（BackupWorker）と登録。SEM_BACKUP_DIRECTORY が明示された実認証モードだけ（Program.csは ProductSettings.Load の直後に BackupSettings.Load、登録は実認証ブロックの中の AddSemBackup だけ）。migrationなし・wwwroot不変。
_bw=_code(web/'Runtime/BackupWorker.cs')
assert 'BackupSettings.Load(Environment.GetEnvironmentVariable, product)' in program and program.index('ProductSettings.Load(')<program.index('BackupSettings.Load(')<program.index('var app = builder.Build();') and program.count('AddSemBackup(product, backup)')==1 and program.index('if (product is not null) {')<program.index('AddSemBackup(')<program.index('var app = builder.Build();') and 'BackupRunner' not in program and 'BackupWorker' not in program and 'IBackupManualExecutor' not in program  # Program.cs：登録は実認証ブロックの中だけ（demo・未設定では何も登録しない）
assert 'if (backup is null || !OperatingSystem.IsLinux()) return services;' in _bw and 'AddSingleton<IBackupManualExecutor>' in _bw and 'new BackupRunnerExecutor(' in _bw and 'new BackupRunnerAutoExecutor(' in _bw and _bw.count('new BackupRunner(')==1 and 'new BackupWorker(' in _bw  # 同じ BackupRunner から手動・自動の実行部とワーカーを登録
assert 'new PeriodicTimer(period, clock)' in _bw and 'DefaultPeriod = TimeSpan.FromSeconds(60)' in _bw and 'DefaultStartupDelay = TimeSpan.FromMinutes(5)' in _bw and all(w not in _bw for w in ('DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','Task.Delay','Thread.Sleep','TimeZoneInfo','ILogger','e.Message','ex.Message','Environment.GetEnvironmentVariable','IConfiguration','HttpClient'))  # 60秒周期・起動5分・時刻は注入したTimeProviderだけ・自前の時刻・sleep・ログ・例外本文・環境変数なし
assert 'runner.RunAsync(BackupKind.Auto, ct)' in _bw and 'BackupKind.Manual' not in _bw and 'BackupSchedules.AsNoTracking()' in _bw and 'BackupScheduleRules.DefaultMinutes' in _bw and all(w not in _bw for w in ('BackupSchedules.Add','ExecuteUpdate','SaveChanges','new Audit'))  # 自動は既存の BackupRunner を自動種別で呼ぶだけ・時刻設定は読むだけ（書かない・監査に書かない）
assert 'catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)' in _bw and 'SEM_BACKUP_FAILED kind=auto stage=failed' in _bw and 'outcome.Stage == "busy"' in _bw and 'outcome.Stage == "failed-attempts-limit"' in _bw  # 停止はキャンセルで終わる・例外は固定語1行だけ・busyは失敗に数えない・残骸上限は翌日まで待つ
_bw_run=(root/'src/Sem.Hosting/BackupRunner.cs').read_text()
assert 'remnantLimit' in _bw_run and 'CountRemnants(root) >= remnantLimit' in _bw_run and _bw_run.index('CountRemnants(root) >= remnantLimit')<_bw_run.index('var keys = SnapshotParts.ListKeyFiles')  # failed-attempts-limit：残骸が上限なら作成を始めない
_bwc=(root/'tests/Sem.EventAdmin.Checks/BackupWorkerChecks.cs').read_text()
assert 'BackupWorkerChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and all(w in _bwc for w in ('ManualTimeProvider','FakeAutoExecutor','AddSemBackup','failed-attempts-limit','BackupWorkerResult.Busy','BackupWorkerResult.StartupWait','Rewind','Sentinel','SEM_BACKUP_FAILED kind=auto stage=failed','/api/ui/admin/backup-runs','new BackupRunnerAutoExecutor(','backup.lock'))  # 検査：手動の時計・時刻到達・取りこぼし・busy・失敗の連続・取消・登録条件・手動API・実BackupRunner
assert 'BackupSchedules を読む' in (root/'docs/runtime/DAILY-BACKUP-PR4.ja.md').read_text() and 'DAILY-BACKUP-PR4.ja.md' in (root/'docs/runtime/DAILY-BACKUP-DESIGN.ja.md').read_text()  # 文書が追随している
assert 'DefaultManualRetentionDays = 180' in (root/'src/Sem.Hosting/BackupRetention.cs').read_text() and 'KeepManual' not in (root/'src/Sem.Hosting/BackupRunner.cs').read_text() and '180日' in (root/'docs/runtime/DAILY-BACKUP-MANUAL-RETENTION.ja.md').read_text() and 'DAILY-BACKUP-MANUAL-RETENTION.ja.md' in (root/'docs/runtime/DAILY-BACKUP-DESIGN.ja.md').read_text()  # 手動の保持は180日（件数上限なし）で文書が追随している
# 日次バックアップPR7：復元 第1段階（--host-operator restore-backup --list/--check/--confirm）。Sem.Hostingだけ・Program.cs/wwwroot/migration不変・Web UI復元（第2段階）なし。
_rs=(root/'src/Sem.Hosting/BackupRestorer.cs').read_text()
_rc=(root/'src/Sem.Hosting/HostOperator.RestoreBackup.cs').read_text()
assert 'RestoreBackupCommand' in hostop and 'RestoreBackupAsync' in hostop and hostop.index('ProductSettings.Load') < hostop.index('RestoreBackupAsync') < hostop.index('MailMaybeConfiguredAsync(product, ct)')  # 振り分けは設定の読込・demo拒否の後、メール設定の要求より前
assert 'BackupRestorer' not in program and 'restore-backup' not in program and 'RestoreBackup' not in program  # Program.csは--host-operatorの分岐だけ（復元の配線を持たない）
for _src in (root/'src').rglob('*.cs'):
    _t=_src.read_text(); _p=str(_src)
    assert ('BackupRestorer' not in _t and 'RestoreBackupHooks' not in _t) or '/Sem.Hosting/' in _p or _src.name=='ServiceRestoreService.cs', _src  # 復元の実処理はSem.Hostingの中だけ。Webは予約の入口（ServiceRestoreService：検証・再認証・予約まで）だけが呼び、復元の適用は次回起動（RestoreStartup）
assert all(w in _rs for w in ('StorageLease.Acquire(data)','BackupRunner.TryLock(root)','CreatePreRestoreAsync','overwrite: false','ProductStorage.OpenAsync(product','SecurityStamp=','ConcurrencyStamp=','BackupRestored','HostEmergencyRecovery.ActorId','storage-not-ready','staging-present','pre-restore-limit','rollback','RejectLinks'))  # 稼働中の拒否・復元前の退避・上書きなしの配置・起動時検証・SecurityStamp更新・監査・巻き戻し・リンク拒否
assert _rs.index('CreatePreRestoreAsync(root')<_rs.index('Adjust(stagedDb')<_rs.index('File.Move(from, to, overwrite: false)')  # 退避→作業コピーの調整→入れ替えの順（先に今のDB・鍵へ触れない）
assert all(w not in _rs+_rc for w in ('Console.','ReadWriteCreate','SqliteStorageInitializer','Database.Migrate','EnsureCreated','CreateNewKey','HttpContext','Request.Host','File.Delete(db','File.Delete(product','Directory.Delete(root','Directory.Delete(source'))  # 出力は運用者コマンド側だけ・DBやmigrationを作らない・例外本文を出さない・今のDBや保存先を直接消さない
assert '.Message' not in _rc and _rs.count('.Message')==1 and 'e.Message == "SEM_PRODUCT_INVALID_KEY_RING"' in _rs  # 例外本文は出力へ出さない（鍵リング不備の固定語との比較だけ）
assert all(w in _rc for w in ('SEM_HOST_OPERATOR_REJECTED','SEM_HOST_OPERATOR_FAILED','SEM_HOST_OPERATOR_PARTIAL','SEM_RESTORE_BACKUP_ITEM','SEM_HOST_OPERATOR_NOTICE','backup-not-configured','"--list"','"--check"','"--confirm"'))  # 固定語・確認引数
_bkr=(root/'src/Sem.Hosting/BackupRunner.cs').read_text()
assert 'internal async Task<BackupOutcome> CreatePreRestoreAsync' in _bkr and 'PreRestoreLimit = 3' in _bkr and 'lastRestore' in _bkr and 'BackupRetention.Apply(root, progress.Name!' in _bkr and 'pre-restore' not in (root/'src/Sem.Hosting/BackupRetention.cs').read_text().replace('pre-restore-*','').replace('pre-restore-','')  # 退避は共通の作成部品・保持は触れない・lastRestoreを残す
# migration自動適用 PR②：適用コア（MigrationApplier）。Sem.Hostingだけ・起動経路（Program.cs）・Webへは未接続（CLIはPR④）。原DBは作業コピーで適用してから上書きなしで入れ替える。
_ma=(root/'src/Sem.Hosting/MigrationApplier.cs').read_text()
assert all(w in _ma for w in ('StorageLease.Acquire(Data)','BackupRunner.TryLock(','CreatePreMigrateAsync(','overwrite: false','ProductStorage.OpenAsync(product','SqliteStorageInitializer.InitializeAsync','MigrationApplied','RejectLinks','migration-status.json','SEM_MIGRATION_APPLIED','SEM_MIGRATION_HELD','SEM_MIGRATION_FAILED','SEM_MIGRATION_REFUSED','"backup-not-configured"','"interrupted"','"downgrade"','"unknown-history"'))  # 排他・適用前バックアップ・上書きなしの入替・起動時検証・監査・状態ファイル・固定語・QMIG10・中断・拒否
assert _ma.index('CreatePreMigrateAsync(')<_ma.index('MigrateCopyAsync(staged')<_ma.index('File.Move(from, to, overwrite: false)')<_ma.index('File.Move(staged, Db, overwrite: false)')  # バックアップ→作業コピーで適用→退避→配置の順（先に原DBへ触れない）
assert all(w not in _ma for w in ('ReadWriteCreate','EnsureCreated','CreateNewKey','HttpContext','Request.Host','.Message','Database.Migrate','File.Delete(Db','Directory.Delete(Data'))  # DB・鍵を新規に作らない・HTTPではない・例外本文を出さない・原DBを消さない
for _src in (root/'src').rglob('*.cs'):
    _t=_src.read_text(); _p=str(_src)
    assert ('MigrationApplier' not in _t and 'SimulatedCrashException' not in _t and 'ApplyMigrationsHooks' not in _t) or '/Sem.Hosting/' in _p, _src  # 適用コアはSem.Hostingの中だけ（起動統合③は Sem.Hosting の MigrationStartup 経由。Web⑤は Sem.Hosting の MigrationWeb 経由）
assert 'MigrationApplier' not in program and 'apply-migrations' not in program and 'ApplyMigrations' not in program and 'MigrationApplier' not in hostop  # Program.csは適用コアを直接使わない（起動統合は MigrationStartup・MaintenanceHost、CLIの配線は HostOperator.ApplyMigrations.cs）
# migration自動適用 PR③：起動統合。明示モードだけ、判定→メンテナンスホスト（503）→台帳で auto の場合だけ自動適用→同じプロセスで通常起動。保留・失敗・拒否は生存。
_ms=(root/'src/Sem.Hosting/MigrationStartup.cs').read_text()
assert all(w in _ms for w in ('AssessAsync(','RunAsync(MigrationTrigger.Auto','"migration-applying"','"migration-held"','"migration-failed"','"migration-refused"','StorageLease.Acquire(','"symlink" or "database-missing"')) and all(w not in _ms for w in ('MigrationTrigger.Web','MigrationTrigger.Cli','.Message','Console.'))  # 自動の経路だけ・/health/ready の固定語（設計3.3）・配置の誤りは従来どおり拒否・例外本文を出さない
_mh=(web/'Runtime/MaintenanceHost.cs').read_text()
assert all(w in _mh for w in ('startup.PlanAsync()','startup.ApplyAsync()','TryHoldLease()','WaitForShutdownAsync()','ClearProviders()','StatusCodes.Status503ServiceUnavailable','new { reason = "maintenance" }','RetryAfter','"SEM_PRODUCT_STARTUP_REJECTED"',"default-src 'none'",'メンテナンス中です'))  # 判定・適用・lease保持で生存・ログ抑止・503・固定語・CSP・汎用の固定文（QMIG9）
assert all(w not in _mh for w in ('AddSemNativeAuthentication','UseSemNativeAuthentication','MapSemNativeAuthentication','AddAuthentication','AddDbContext','ApplicationDbContext','UseStaticFiles','MigrationApplier','MigrationTrigger','.Message','<script'))  # 既存の認証パイプライン・DB・静的配信・適用コアを読み込まない別の最小ホスト（設計5.2）。管理者向け保留画面・実行APIは PR⑤ の MaintenanceAdmin
# migration自動適用 PR⑤：保留時のWeb。メンテナンスホストの中だけで、W2（同じ鍵でログインCookieを検証し、利用者・失効を読み取り専用SQLで確認）の特権管理者・全体管理者に保留画面と実行API。
_mad=(web/'Runtime/MaintenanceAdmin.cs').read_text(); _mw=(root/'src/Sem.Hosting/MigrationWeb.cs').read_text(); _mvj=(web/'ProductUI/migration-view.js').read_text(); _mvh=(web/'ProductUI/migration-view.html').read_text()
assert all(w in _mad for w in ('DisableAutomaticKeyGeneration','AuthenticationPipeline.ProtectionApplicationName','SqliteOpenMode.ReadOnly','\\"RevokedAuthSessions\\"','\\"SecurityStamp\\"','\\"IsAdmin\\"','\\"Bootstrap\\"','IAntiforgery','X-CSRF-TOKEN','Headers.Origin','Status404NotFound','Status403Forbidden','Status202Accepted','"attempts"','"stale"','"confirm"','"busy"','ConfirmWord','NormalizationForm.FormKC','UseForwardedHeaders',"default-src 'none'","script-src 'self'"))  # 鍵を作らない・同じ鍵・読み取り専用・失効・CSRF・Origin・存在を示さない404・202・409の固定語・確認語（QMIG7：再認証なし）
assert all(w not in _mad for w in ('AddSemNativeAuthentication','UseSemNativeAuthentication','AddDbContext','ApplicationDbContext','MigrationApplier','MigrationTrigger','UseStaticFiles','ReadWriteCreate','.Message','Console.','CreateNewKey'))  # 既存の認証パイプライン・EFのDB・適用コアを直接使わない（適用は MigrationWeb 経由）・例外本文を出さない
assert 'RunAsync(MigrationTrigger.Web' in _mw and 'AttemptLimit = 2' in _mw and 'HumanCanOverride(' in _mw and all('MigrationTrigger.Web' not in f.read_text() or f.name in ('MigrationWeb.cs','MigrationApplier.cs') for f in (root/'src').rglob('*.cs'))  # Webの経路はMigrationWebだけ・失敗後の再実行2回（QMIG8）・人が越えられる保留だけ
# 初回設定のWeb化 PR⑤：画面は初期化待ちホストの中だけ。通常ホストは配らない・外部へ通信しない・textContentだけ・端末ストレージなし・live region と alert・明暗。
_fsh=(web/'Runtime/FirstSetupHost.cs').read_text(); _fsj=(web/'ProductUI/first-setup-view.js').read_text(); _fsv=(web/'ProductUI/first-setup.html').read_text()
assert 'first-setup' not in program.replace('FirstSetupHost','').replace('firstSetup','')  # 通常ホストは初期設定の画面を配らない（初期化待ちホストの中だけ）
assert all(w in _fsh for w in ('ScriptRoute','ScreenContentSecurityPolicy',"script-src 'self'","connect-src 'self'",'first-setup-view.js','first-setup.html','SameOrigin(c.Request, settings.PublicOrigin) && File.Exists(file)'))  # 公開OriginのHTTPSだけ画面とscript・CSP
assert all(w not in _fsj for w in ('innerHTML','outerHTML','insertAdjacentHTML','document.write','eval(','new Function','localStorage','sessionStorage','http://','https://','console.')) and 'textContent' in _fsj and "'/api/first-setup/code'" in _fsj and "'/api/first-setup/storage'" in _fsj and "'/api/first-setup/admin'" in _fsj and "'/api/first-setup/mail'" in _fsj and "'/api/first-setup/mail/verify'" in _fsj and 'history.replaceState' in _fsj and 'mode=terminal' not in _fsj and 'token=' not in _fsj and 'X-CSRF-TOKEN' in _fsj  # 文字として表示・端末ストレージなし・外部通信なし・console出力なし・CSRFトークン付きのPOST
assert 'role="status"' in _fsv and 'role="alert"' in _fsv and '<script src="/assets/first-setup-view.js"></script>' in _fsv and 'prefers-color-scheme:dark' in _fsv and 'autocomplete="one-time-code"' in _fsv and 'http' not in _fsv.replace('http-equiv','')  # live region・同一オリジンのscriptだけ・明暗
# 初回設定のメール先行 PR②（FIRST-SETUP-MAIL-FIRST-DESIGN 4章）：③の保存・確認の経路と、④の一括有効化。
assert all(w in _fsh for w in ('"/api/first-setup/mail"','"/api/first-setup/mail/verify"','MailBodyLimit = 8 * 1024','MailSettingsRules.ParseFirstSetup','gate.SessionEnded'))
_fsm=(web/'Runtime/FirstSetupMail.cs').read_text(); _fss=(root/'src/Sem.Hosting/FirstSetupStartup.cs').read_text()
import re as _rh
_re_mail_hooks=_rh.compile(r'SetupMailProbeHooks\??[^\n,]*?\)')  # 型名の後から引数列の終わりまで
assert all(w in _fsm for w in ('SEM_SETUP_MAIL result=','SEM_SETUP_MAIL_VERIFIED','CreateMailProtector()','FixedTimeEquals'))
assert all(w not in _fsm for w in ('.Message','Console.','ILogger','PrivilegedSetup'))  # 固定語だけ・例外本文を出さない・作成操作を持たない
assert 'DisableAutomaticKeyGeneration()' in _fss and 'ConfiguredEmailSender.ProtectionPurpose' in _fss  # 製品の鍵で保護し、鍵は作らない
assert 'PreviousRevisionId = null' in setup_operator and 'MailSettingsService.ActivatedAction' in setup_operator
assert 'MailSettingsState' not in _fss and 'public bool MailStepRequired() => !MailStepSkippedForChecks;' in _fss and 'internal bool MailStepSkippedForChecks' in _fss  # ③は常に通る（環境変数 SEM_MAIL_* もDBの状態も見ない。T31 段1）。飛ばせるのは検査の差し込み口だけ
assert 'FirstSetupMailChecks.RunAsync' in (root/'tests/Sem.Hosting.Checks/Program.cs').read_text()
# 製品は差し込み口を作らず渡さない。型名は宣言・受け渡しの3ファイルだけに現れ、そこでは引数の型として（省略時 null）だけ。型名を書かない作り方（target-typed new・位置引数）は呼び出しの形で止める。
_hook_files={root/'src/Sem.Authentication/Mail/SetupMailProbe.cs',web/'Runtime/FirstSetupHost.cs',web/'Runtime/FirstSetupMail.cs'}
for _src in (root/'src').rglob('*.cs'):
    if '/obj/' in str(_src) or '/bin/' in str(_src): continue
    _t=_src.read_text()
    assert 'SetupMailProbeHooks' not in _t or _src in _hook_files, _src
    assert 'SetupMailProbe.SendAsync(' not in _t or _src==web/'Runtime/FirstSetupMail.cs', _src
    assert 'new FirstSetupMail(' not in _t or _src==web/'Runtime/FirstSetupHost.cs', _src
assert _re_mail_hooks.findall(_fsh)==['SetupMailProbeHooks? mailProbe = null)'] and _re_mail_hooks.findall(_fsm)==['SetupMailProbeHooks? probe = null)']
assert _fsh.count('mailProbe')==3 and 'new FirstSetupMail(startup, error, mailProbe);' in _fsh and '<param name="mailProbe">' in _fsh  # 引数・説明・受け渡しだけ
assert len(_rh.findall(r'\bprobe\b', _fsm))==2 and 'SetupMailProbe.SendAsync(input, mail, probe, ct)' in _fsm
_calls=[_l.strip() for _l in program.splitlines() if 'FirstSetupHost.RunStartupAsync(' in _l]
assert len(_calls)==2 and program.count('FirstSetupHost.RunStartupAsync(')==2 and all(_rh.search(r'FirstSetupHost\.RunStartupAsync\(args, firstSetup, \(\) => firstSetup\.Plan(Before|After)MigrationAsync\(\), p => RuntimeBuildInfo\.Current\.Payload\(p\), Console\.Error\)\) return', _l) for _l in _calls)  # 検査用の引数（stop・routes・mailProbe）を渡さない
assert all(w in (root/'scripts/first-setup-browser.cjs').read_text() for w in ('SEM_FOCUSED_FIRST_SETUP','SEM_SETUP_CODE','busy-elsewhere','試行回数が多すぎます','SEM_SETUP_DONE','mail-verify=','SEM_SETUP_MAIL_VERIFIED','mail-required','--first-setup-mail-host'))  # 検査：コード（誤り・試行制限）→作成→③メール設定と受信確認→④管理者→通常起動
# 更新の流れの見直し PR②：起動ログの一回限りコードで保留画面のAPIへ入る経路。DBを読まないセッション・固定の識別子・中断と台帳の不一致はCLIだけ・SEM_SETUP_WEB=disabled で出さない。
_madcode=(web/'Runtime/MaintenanceAdmin.Code.cs').read_text(); _madc=_mad+_madcode
assert all(w in _madc+_mw for w in ('CheckCode(','"SEM_MAINTENANCE_CODE"','"maintenance-code"','"cli-only"','Sem.Maintenance.CodeSession'))
_checkcode=_madcode[_madcode.index('(Access, Admin?) CheckCode(HttpContext c)'):]
assert 'Sqlite' not in _checkcode and 'ProductStorage' not in _checkcode and 'Database' not in _checkcode and 'ByCode: true' in _checkcode  # コードのセッションの確認はDBを読まない
assert all(w not in _madc for w in ('AddSemNativeAuthentication','UseSemNativeAuthentication','AddDbContext','ApplicationDbContext','MigrationApplier','MigrationTrigger','UseStaticFiles','ReadWriteCreate','.Message','Console.','CreateNewKey'))
assert 'await WebCode();' in (root/'tests/Sem.Hosting.Checks/MigrationApplierChecks.cs').read_text() and 'MaintenanceAdmin.Code.cs' in (root/'tests/Sem.Hosting.Checks/Sem.Hosting.Checks.csproj').read_text()
assert 'SEM_MAINTENANCE_CODE' in (root/'scripts/migration-startup-browser.cjs').read_text() and 'maintenanceCode: !setupWebDisabled' in program
assert 'migration-view' not in program and 'MaintenanceAdmin' not in program  # 通常ホストは保留画面を配らない（メンテナンスホストの中だけ）
assert all(w not in _mvj for w in ('innerHTML','outerHTML','insertAdjacentHTML','document.write','eval(','new Function','localStorage','sessionStorage','http://','https://')) and 'textContent' in _mvj and 'aria-current' in _mvj and "'/api/maintenance/migrations/runs'" in _mvj  # 文字として表示・端末ストレージなし・外部通信なし・進捗の支援技術向け表示
assert 'role="status"' in _mvh and 'role="alert"' in _mvh and '<script src="/assets/migration-view.js"></script>' in _mvh and 'prefers-color-scheme:dark' in _mvh and 'http' not in _mvh.replace('http-equiv','')  # live region・同一オリジンのスクリプトだけ・明暗
# 更新の流れの見直し PR③：保留中のコードの入力欄。通常ホストは配らない・textContentだけ・端末ストレージと外部通信とconsoleなし・サインイン前の画面に状態を書かない。
_mcj=(web/'ProductUI/maintenance-view.js').read_text(); _mch=(web/'ProductUI/maintenance.html').read_text()
assert 'maintenance-view' not in program and all(w in _madc for w in ('TryCodeScreenAsync','CodeScriptRoute','maintenance.html','maintenance-view.js'))
assert all(w not in _mcj for w in ('innerHTML','outerHTML','insertAdjacentHTML','document.write','eval(','new Function','localStorage','sessionStorage','http://','https://','console.')) and 'textContent' in _mcj and "'/api/maintenance/code'" in _mcj
assert 'role="status"' in _mch and 'role="alert"' in _mch and 'autocomplete="one-time-code"' in _mch and '<script src="/assets/maintenance-view.js"></script>' in _mch and 'prefers-color-scheme:dark' in _mch and 'migration' not in _mch.lower() and 'http' not in _mch.replace('http-equiv','')
assert 'await WebExecution();' in (root/'tests/Sem.Hosting.Checks/MigrationApplierChecks.cs').read_text() and all(w in (root/'scripts/migration-web-browser.cjs').read_text() for w in ("SEM_FOCUSED_MIGRATION_WEB",'fail-verify','hold-backup','（段階：検証）','dblclick','fixture-normal',"'--migration-web-host'"))  # 検査：APIの境界（合成DB）・ブラウザーで保留→実行→進捗→失敗の注入→固定語→再実行→成功
assert 'product is not null && !await MaintenanceHost.RunStartupAsync(args, new MigrationStartup(product, backup)' in program and program.index('MaintenanceHost.RunStartupAsync(') < program.index('await ProductStorage.OpenAsync(product)') < program.index('WebApplication.CreateBuilder(args)')  # demoは通らない・通常の起動時検証と通常ホストの前
assert 'MaintenanceHost.cs' in (root/'tests/Sem.Hosting.Checks/Sem.Hosting.Checks.csproj').read_text() and 'await StartupIntegration();' in (root/'tests/Sem.Hosting.Checks/MigrationApplierChecks.cs').read_text() and all(w in (root/'scripts/migration-startup-browser.cjs').read_text() for w in ('#mc-code','migration-held','migration-refused','migration-applying','SEM_PRODUCT_STARTUP_REJECTED',"SEM_APPLICATION_MODE:'demo'",'fixture-normal'))  # 検査：判定（合成DB）・実製品ホストの保留／拒否／DBなし／demo・合成ホストの自動適用→同じプロセスで通常へ
# migration自動適用 PR④：CLI（--host-operator apply-migrations --check|--confirm）。処理は適用コア。--check は読み取り専用の判定だけ、--confirm は人の判断（Cli）で適用。
_am=(root/'src/Sem.Hosting/HostOperator.ApplyMigrations.cs').read_text()
assert 'ApplyMigrationsCommand = "apply-migrations"' in hostop and 'ApplyMigrationsAsync' in hostop and hostop.index('ProductSettings.Load') < hostop.index('ApplyMigrationsAsync') < hostop.index('MailMaybeConfiguredAsync(product, ct)')  # 振り分けは設定の読込・demo拒否の後、メール設定の要求より前
assert all(w in _am for w in ('applier.AssessAsync(','applier.RunAsync(MigrationTrigger.Cli','MigrationApplier.HumanCanOverride(','BackupSettings.Load(env, product)','root-not-allowed','SEM_HOST_OPERATOR_REJECTED','SEM_HOST_OPERATOR_FAILED','SEM_HOST_OPERATOR_PARTIAL','SEM_APPLY_MIGRATIONS_PENDING','"--check"','"--confirm"','result=busy reason=busy'))  # 判定・適用・人が越えられる保留・root拒否・固定語・確認引数・busy
assert 'RunAsync' not in _am[_am.index('static async Task<int> CheckMigrationsAsync'):_am.index('static async Task<int> ConfirmMigrationsAsync')]  # --check は適用（RunAsync）を呼ばない
assert all(w not in _am for w in ('Console.','.Message','ReadWriteCreate','SqliteStorageInitializer','EnsureCreated','HttpContext','File.Delete','Directory.Delete','MigrationTrigger.Auto','MigrationTrigger.Web'))  # 出力は渡された書き手だけ・例外本文を出さない・DBを作らない・HTTPではない・何も消さない・経路は cli だけ
assert 'await CliCommand();' in (root/'tests/Sem.Hosting.Checks/MigrationApplierChecks.cs').read_text() and all(w in (root/'tests/Sem.Hosting.Checks/ApplyMigrationsCliChecks.cs').read_text() for w in ('result=busy reason=busy','root-not-allowed','unknown-history','downgrade','backup-not-configured','previous-failed','up-to-date','Untouched','SEM_APPLY_MIGRATIONS_PENDING','Sentinel'))  # 検査：busy・--check は何も書かない・成功・既存行保持・冪等・拒否・保留・失敗・出力
_brt=(root/'src/Sem.Hosting/BackupRetention.cs').read_text()
_brt_daily=_brt[_brt.index('public static RetentionResult Apply(string root'):_brt.index('public static RetentionResult ApplyPreMigrate(')]
_brt_pre=_brt[_brt.index('public static RetentionResult ApplyPreMigrate('):_brt.index('private static int Delete(')]
assert 'CreatePreMigrateAsync' in _bkr and 'PreMigrateKeep = 3' in _bkr and 'ApplyPreMigrate(' not in _bkr and 'PreMigrate.IsMatch(name)' in _bkr  # pre-migrate-* は復元できる名前・作成だけでは整理しない
_ma_pre=(root/'src/Sem.Hosting/MigrationApplier.cs').read_text()
assert _ma_pre.count('BackupRetention.ApplyPreMigrate(') == 1 and _ma_pre.count('PrunePreMigrate(preName!)') == 1 and _ma_pre.index('committed = true;') < _ma_pre.index('PrunePreMigrate(preName!)') < _ma_pre.index('catch (SimulatedCrashException) {\n            throw; // プロセス')  # 適用に成功した後にだけ新しい3件を残して整理する
assert 'PreMigrate' not in _brt_daily and _brt_pre.count('BackupNames.PreMigrate') == _brt.count('BackupNames.PreMigrate') > 0  # 日次の保持は pre-migrate-* に触れず、整理は ApplyPreMigrate だけ
assert 'await MigrationApplierChecks.RunAsync();' in (root/'tests/Sem.Hosting.Checks/Program.cs').read_text() and all(w in (root/'tests/Sem.Hosting.Checks/MigrationApplierChecks.cs').read_text() for w in ('SimulatedCrashException','previous-failed','interrupted','downgrade','unknown-history','integrity-failed','schema-mismatch','backup-not-configured','too-large','PreMigrateKeep','up-to-date','NoLeak'))  # 検査：成功・冪等・失敗注入・クラッシュ注入・拒否・保留・出力
_rk=(root/'tests/Sem.Hosting.Checks/BackupRestoreChecks.cs').read_text()
assert 'await RestoreAsync();' in (root/'tests/Sem.Hosting.Checks/BackupRunnerChecks.cs').read_text() and all(w in _rk for w in ('storage-not-ready','migration-mismatch','checksum-mismatch','not-verified','link-detected','integrity-failed','key-ring-invalid','rollback=complete','rollback=incomplete','RestoreStage','RestDrill','BackupRestored','pre-restore-limit','root-not-allowed','SecurityStamp'))  # 検査：一覧・検査・確認・稼働中の拒否・失敗注入と巻き戻し・drill・出力
assert '実機' in (root/'docs/runtime/DAILY-BACKUP-PR7.ja.md').read_text() and 'DAILY-BACKUP-PR7.ja.md' in (root/'docs/runtime/DAILY-BACKUP-DESIGN.ja.md').read_text()  # 文書が追随している（未実施の区別を含む）
assert '実機で人が確認すべき項目' in (root/'docs/runtime/DAILY-BACKUP-DEPLOY.ja.md').read_text() and '【未確認】' in (root/'docs/runtime/DAILY-BACKUP-DEPLOY.ja.md').read_text() and 'DAILY-BACKUP-DEPLOY.ja.md' in (root/'docs/runtime/DAILY-BACKUP-DESIGN.ja.md').read_text()  # PR8 配置文書が追随している（未実施・未確認の区別を含む）
# 通知オプトアウト（本人の任意通知Push・日次ダイジェストの受け取り設定。migrationなし・新規JSなし・wwwroot不変）。UserNotificationPreferences を書く経路は保存サービスだけ（配信は読むだけ）。
_np_svc=_code(web/'Runtime/NotificationPreferenceService.cs')
_np_ep=_code(web/'Runtime/NotificationPreferenceEndpoints.cs')
_np_rd=_code(web/'Runtime/NotificationReader.cs')
assert 'AddScoped<NotificationPreferenceService>' in create_endpoints and 'app.MapSemNotificationPreferences();' in create_endpoints and 'NotificationPreference' not in program  # 明示認証モードの登録だけ（demo・Program.csには現れない）
assert all(w not in _np_svc+_np_ep for w in ('ILogger','Console.','DateTime.Now','DateTime.UtcNow','DateTimeOffset.Now','DateTimeOffset.UtcNow','HttpClient','Task.Delay','migrationBuilder','new Message ','PushDevice','Environment.GetEnvironmentVariable','IConfiguration'))  # ログ・出力・自前の時刻・通信・設定の参照なし
assert 'clock.GetUtcNow()' in _np_svc and 'TimeProvider clock' in _np_svc and 'u.Enabled' in _np_svc and 'u.EmailConfirmed' in _np_svc and 'u.SecurityStamp == s.Stamp' in _np_svc and 'RevokedAuthSessions' in _np_svc and 'ClaimTypes' not in _np_svc and 'IsInRole' not in _np_svc  # 時刻はTimeProviderだけ・通常セッションをDBで毎回確認
assert _np_svc.count('BeginTransaction(deferred: false)')==1 and 'p.Version == expected' in _np_svc and 'rows != 1' in _np_svc and 'Version = next' in _np_svc and 'currentVersion != input.ExpectedVersion' in _np_svc and 'Code: "version"' in _np_svc  # BEGIN IMMEDIATE・版の条件付きUPDATE・行数確認・409 version
assert _np_svc.count('new Audit {')==1 and 'ChangedAction = "NotificationPreferencesChanged"' in _np_svc and 'AuditEntity = "self"' in _np_svc and 'Action = ChangedAction, EntityId = AuditEntity' in _np_svc  # 監査は種別と self だけ（設定値・個人情報なし）
assert 'Route = "/api/ui/notification-preferences"' in _np_ep and _np_ep.count('MapPost(')==1 and all(x not in _np_ep for x in ('MapGet','MapPut','MapDelete','MapPatch')) and _np_ep.count('RequireRateLimiting(EventCreationEndpoints.Policy)')==1 and 'BodyLimit = 1024' in _np_ep and _np_ep.count('ProfileEditEndpoints.Session')==1 and _np_ep.count('JsonPostBoundary.ReadAsync')==1 and _np_ep.count('"no-store"')==1 and _np_ep.count('QueryString.HasValue')==1 and 'NotificationPreferenceUserPermitLimit { get; set; } = 30;' in create_endpoints  # POST1本（1KiB・IP別政策）・通常セッション・共通のPOST境界・ユーザー別30回/分・no-store・クエリ400
assert _np_ep.index('UserAllowed(c, session)')<_np_ep.index('NotificationPreferenceRules.Parse')<_np_ep.index('service.SaveAsync')  # 流量 → 入力検査 → 保存
# T58 PR-2：本人の任意通知メールの受け取り（manualMail。Q41=A）。受ける項目の集合＝必須3＋任意 manualMail（bool のみ）・省略は据え置き・既定 false。他用途（配信・ワーカー）には使わない。
assert 'static readonly string[] Fields = ["expectedVersion", "manualPushOptedOut", "dailyDigestOptedOut"];' in _np_svc and 'const string MailField = "manualMail";' in _np_svc and 'expectedCount = Fields.Length + (hasMail ? 1 : 0)' in _np_svc  # 必須3項目＋任意の manualMail だけ（それ以外の余分な項目は400）
assert "m.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new NotificationPreferenceInputException(MailField)" in _np_svc and 'bool? ManualMailOptedIn = null' in _np_svc  # 型は bool だけ（null・数値・文字列は400）・省略は null
assert 'input.ManualMailOptedIn ?? current?.ManualMailOptedIn ?? false' in _np_svc and '.SetProperty(p => p.ManualMailOptedIn, mail)' in _np_svc and 'ManualMailOptedIn = mail' in _np_svc  # 省略は据え置き・行なしは false・同じ版・同じ条件付きUPDATEで保存
assert 'manualMail = r.View.ManualMailOptedIn' in _np_ep and 'pref?.ManualMailOptedIn??false' in _np_rd  # 応答・読取に出す（既定 false）
assert _np_svc.count('new Audit {')==1 and 'Detail' not in _np_svc  # 監査の形は変えない（設定値を含めない）
assert not [p.relative_to(root).as_posix() for p in _srcs if 'ManualMailOptedIn' in p.read_text() and 'Migrations' not in p.parts and p.name not in ('PartStartPreferences.cs','ApplicationDbContext.cs','NotificationPreferenceService.cs','NotificationReader.cs','NotificationPreferenceEndpoints.cs','ManualMailPlanner.cs','NotificationWorker.ManualMail.cs')]  # ManualMailOptedIn を読むのは本人の設定の読取・保存・応答と、T58 PR-3 の受付・送信直前の再確認だけ
assert 'ManualPush' in _np_rd and 'DailyDigestPreference? DailyDigest' in _np_rd and 'DigestEligibleAsync' in _np_rd and 'Set<UserNotificationPreference>().AsNoTracking().Where(p=>p.UserId==actor)' in _np_rd  # 読取は本人の行だけ・dailyDigest は受信対象だけ
_np_writers=[p.relative_to(root).as_posix() for p in _srcs if _re.search(r'Set<UserNotificationPreference>\(\)[^;]*?\.(Add|AddRange|ExecuteUpdate\w*|ExecuteDelete\w*|Remove|RemoveRange)\(', _strip(p)) or 'new UserNotificationPreference' in _strip(p)]
assert _np_writers==['src/Sem.Web/Runtime/NotificationPreferenceService.cs'], _np_writers  # 設定行を書く経路は保存サービスだけ
_npp=(web/'Runtime/Delivery/ManualPushPlanner.cs').read_text(); _npw=(web/'Runtime/Delivery/NotificationWorker.cs').read_text(); _npd=(web/'Runtime/Delivery/NotificationWorker.Digest.cs').read_text()
assert 'ManualPushOptedOut' in _npp and 'OptedOut = "OptedOut"' in _npp and 'skipped ? OptedOut' in _npp and 'ManualPushOptedOut' in _npw and 'ManualPushPlanner.OptedOut' in _npw and 'DailyDigestOptedOut' in _npd and '(Cancelled, "OptedOut", null)' in _npd  # 配信への反映：任意通知Pushは受付で端末を作らず送信直前にも止める（Suppressed）／日次ダイジェストはスキップ（Cancelled）として記録。受信箱は影響させない
_npc=(root/'tests/Sem.EventAdmin.Checks/NotificationPreferenceChecks.cs').read_text()
assert 'NotificationPreferenceChecks.RunAsync' in (root/'tests/Sem.EventAdmin.Checks/Program.cs').read_text() and all(w in _npc for w in ('Task.WhenAll','CREATE TRIGGER','RoleChecks.Changed','NotificationPreferenceUserPermitLimit','"version"','Sentinel','401','403','409','429'))  # 検査：並列・Tx失敗・変わる表・流量・権限・409・秘密値なし
_npj=(web/'ProductUI/notification-view.js').read_text(); _npjc=_re.sub(r'(?m)^\s*//.*$','',_npj)
_npa=_npjc[_npjc.index(' async function savePref('):_npjc.index(' function leave(')]
assert _npjc.count("/api/ui/notification-preferences")==1 and _npa.count('api(')==1 and 'fetch(' not in _npa and 'innerHTML' not in _npa and "{expectedVersion:d.base,manualPushOptedOut:d.push,dailyDigestOptedOut:d.digest,manualMail:d.mail}" in _npa and "j.manualMail===d.mail" in _npa and 'id="pref-manual-mail"' in _npj and all(m in _npa for m in ('ctx.unauthorized()','PREF_MSG.throttled','PREF_MSG.conflict','PREF_MSG.unknown','PREF_MSG.shape','PREF_MSG.failed')) and 'st.prefDraft=null' in _npa  # 保存API呼び出しは1か所・失敗では下書きを消さず・401はログインへ・成功は厳密検査の後だけ下書きを解く
assert "keys(v,'actorId,dailyDigest,events,manualMail,manualPush,selected,siteName')&&typeof v.manualMail==='boolean'" in _npj and 'prefValid(v)' in _npj and "keys(j,'dailyDigest,manualMail,manualPush')&&typeof j.manualMail==='boolean'" in _npa and 'j.manualPush.version===d.base+1' in _npa and 'v.dailyDigest?' in _npj  # 共有応答の厳密検査・日次ダイジェストは受信対象（null以外）だけ表示
assert '通知の受け取り設定（オプトアウト）' in (root/'scripts/notification-browser.cjs').read_text() and 'OptedOut' in (root/'tests/Sem.Notification.Checks/WorkerChecks.cs').read_text() and 'OptedOut' in (root/'tests/Sem.Notification.Checks/DailyDigestChecks.cs').read_text()  # 集中ブラウザー検査・配信除外の検査が追随
assert '# 通知オプトアウトの接続' in (root/'docs/ui/NOTIFICATION-OPTOUT-CONNECTION.ja.md').read_text() and '## 通知オプトアウト（利用者側）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()  # 文書が追随している
# 送信記録の保持日数による削除（NotificationWorker.Retention.cs。サーバーのみ・migration／UI／wwwroot不変）。
_rt=_code(web/'Runtime/Delivery/NotificationWorker.Retention.cs')
assert 'RunRetentionAsync(ct)' in (web/'Runtime/Delivery/NotificationWorker.cs').read_text() and 'RetentionIntervalSeconds = 3600, RetentionBatch = 500, DefaultRetentionDays = 90' in _rt  # RunOnceの最後・1時間・500件・既定90
assert 'ILogger' not in _rt and 'Console' not in _rt and 'DateTime.UtcNow' not in _rt and 'DateTimeOffset.UtcNow' not in _rt and 'clock.GetUtcNow()' in _rt and 'if (days < 0) return;' in _rt  # TimeProviderだけ・ログなし・-1は何もしない
assert _rt.count('ExecuteDeleteAsync')==10 and _rt.count('.Take(RetentionBatch)')==10 and 'ExecuteUpdate' not in _rt and 'SaveChanges' not in _rt  # 削除は10表（観覧・取り消し申請の受付メールの送信待ち RegistrationMailItems を追加。受信箱の通知の配信記録 NoticeDeliveries を追加。T58 PR-3で任意通知のメールを追加。T64-2で開催・準備・開始のメール、T57 PR⑤でロールバック後の知らせのメール、管理者向け通知を追加）・各500件・行ごと削除（列を空にしない）
assert all(w in _rt for w in ('EventDoneStates = ["Accepted", "Cancelled", "Failed"]','ManualDoneStates = ["Accepted", "Expired", "Suppressed", "Failed"]','MailDoneStates = ["Sent", "Cancelled", "Failed"]','d.Expires <= cutoff','d.ExpiresAt <= cutoff','d.Due <= mailLimit','cutoff - MailWindowSeconds','DigestDayLimit(cutoff)'))  # 完了状態かつ期限超過だけ
assert not any(t in _rt for t in ('DailyDigestRuns','ManualNotificationOperation','ManualNotificationRecipient','PushAdmission','ManualNotificationMailAdmission','PushPreparation','PushActivation','db.Audits','RegistrationOperations','NotificationReservation','NotificationScheduleState'))  # 消してはいけない表に触れない
assert 'RetentionChecks.RunAsync' in (root/'tests/Sem.Notification.Checks/Program.cs').read_text() and all(w in (root/'tests/Sem.Notification.Checks/RetentionChecks.cs').read_text() for w in ('foreign_key_check','1200','NoRecreateScheduledAsync','NoRecreateStartAsync','NoRecreateDigestAsync','SetDays(e, -1)','SetDays(e, null)'))  # 検査が追随している
assert '# 送信記録の保持日数による削除' in (root/'docs/ui/NOTIFICATION-RETENTION-CONNECTION.ja.md').read_text() and '## 送信記録の保持日数による削除' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text() and '削除ジョブは実装済み' in (root/'docs/storage/FOUNDATION.ja.md').read_text()  # 文書が追随している
# メールなしログイン（サーバー・PR①）：ユーザー非依存のoptions、既存loginの再利用、区画の分離、ログ・時刻の規律。
_el_ep=(root/'src/Sem.Authentication/ApplicationLoginEndpoints.cs').read_text()
_el_store=(root/'src/Sem.Authentication/LoginAttemptStore.cs').read_text()
_el_pipe=(root/'src/Sem.Authentication/AuthenticationPipeline.cs').read_text()
_el_opts=(root/'src/Sem.Authentication/DiscoverableLoginOptions.cs').read_text()
_el_branch=_el_ep.split('if (isDiscoverable)',1)[1].split('if (isLogout)',1)[0]  # passkey-optionsの処理だけ
assert 'MakePasskeyRequestOptionsAsync(null)' in _el_branch and 'FindByEmail' not in _el_branch and 'FindById' not in _el_branch and 'users.' not in _el_branch  # ユーザーを検索しない
assert 'EnumerateObject().Any()' in _el_branch and 'ReadSingleStringProperty' not in _el_branch  # 本文は空のオブジェクトだけ・入力を読まない
assert 'IssueDiscoverable(' in _el_branch and 'DateTime' not in _el_branch and 'Console.' not in _el_ep  # 時刻はTimeProvider（台帳）だけ
assert 'fixedAction == DiscoverableAction' in _el_ep and 'fixedAction ?? context.Request.RouteValues' in _el_ep  # 専用ルートだけから到達（{action}経由では来ない）
assert _el_ep.count('PasskeySignInAsync')==1 and 'MakePasskeyRequestOptionsAsync(eligible ? owner :' in _el_ep and 'FindByEmailAsync(email)' in _el_ep  # 送信は既存のlogin・メール指定は不変
# メール指定のlogin-options：宛先の有無・状態で拒否（400）せず、共通の形の応答にする（擬似の許可資格情報。検証・照合は足さない）
_el_opt=_el_ep.split('if (isOptions)',1)[1].split('var attemptsForLogin',1)[0]
_el_decoy=(root/'src/Sem.Authentication/LoginDecoy.cs').read_text()
assert 'throw new ValidationException' not in _el_opt and 'FindByEmailAsync(email)' in _el_opt and 'attempts.Issue(' in _el_opt and 'WithDecoyCredentials(' in _el_opt  # 宛先で拒否しない・全宛先が試行台帳（メール指定の区画）を使う
assert 'Diagnose("options-issued", "completed")' in _el_opt and _el_opt.count('Diagnose(')==1 and 'email' not in _el_opt.split('Diagnose(',1)[1]  # 診断は固定語だけ（宛先・状態で変えない）
assert 'IKeyManager' in _el_decoy and 'HMACSHA256' in _el_decoy and 'Random' not in _el_decoy and 'Console.' not in _el_decoy and 'ILogger' not in _el_decoy and 'AddSingleton<LoginDecoy>' in _el_pipe  # 既存のデータ保護鍵リング由来・乱数ではなく決定的・ログに出さない
assert 'DiscoverableLoginPolicy' in _el_pipe and '"/api/auth/" + ApplicationLoginEndpoints.DiscoverableAction' in _el_pipe and 'RequireRateLimiting(DiscoverableLoginPolicy)' in _el_pipe and _el_pipe.count('RequireRateLimiting(LoginPolicy)')==2  # 流量の区画を分ける・既存の2経路は不変
assert 'AddOptions<DiscoverableLoginOptions>' in _el_pipe and 'IpPermitLimit' in _el_opts
assert 'DiscoverableCapacity' in _el_store and 'DiscoverablePerIpCapacity' in _el_store and 'const int Capacity = 4096' in _el_store and not _rre.search(r'DateTime(Offset)?\.(Utc)?Now',_el_store) and 'clock.GetUtcNow()' in _el_store  # 区画・容量・IP別・時刻はclockだけ
for _w in ('ILogger','LogInformation(','Console.'):
    assert _el_store.count(_w)==0, _w  # 台帳は何も記録しない
assert 'EmaillessLoginChecks.RunAsync' in (root/'tests/Sem.Authentication.Checks/Program.cs').read_text()
_el_check=(root/'tests/Sem.Authentication.Checks/EmaillessLogin.cs').read_text()
assert all(w in _el_check for w in ('UserHandle.Omit','UserHandle.Empty','UserHandle.Of(','SecurityStamp','DiscoverablePerIpCapacity','DiscoverableCapacity','後勝ち','従来：')), 'メールなしログイン検査の網羅'
assert 'EMAILLESS-LOGIN-SERVER.ja.md' in (root/'docs/auth/NATIVE-FOUNDATION.ja.md').read_text() and '## メールなしログイン（サーバー）' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()
# メールなしログインPR②（conditional UI）：製品UIのJSだけ。DOM・wwwroot・端末保存の目印を足さない。
_el_ui=(web/'ProductUI/authentication.js').read_text()
_el_ui_body=_el_ui.split('async function startConditional(){',1)[1].split('// 過去ログインの目印',1)[0]
assert _el_ui.count("post('passkey-options',{}")==2 and "mediation:'conditional'" in _el_ui_body and 'isConditionalMediationAvailable' in _el_ui_body  # 空本文のoptions・conditional・対応判定
assert _el_ui.count("post('login',")==1 and _el_ui.count('await finishLogin(credential,controller,token,form)')==3 and _el_ui.count("post('login-options',")==1  # 署名は既存loginへ送る・メール指定の経路は変えない
assert 'stopConditional();' in _el_ui.split('function cancel(){',1)[1][:40] and 'pending=controller;stopConditional();' in _el_ui  # 画面遷移・従来経路の開始で中断
assert 'document.hidden' in _el_ui_body and 'conditionalLife' in _el_ui_body and 'new AbortController()' in _el_ui_body  # 非表示・期限で取り直し・1要求
assert 'localStorage' not in _el_ui_body and 'sessionStorage' not in _el_ui_body and 'console.' not in _el_ui_body and 'createElement' not in _el_ui_body and 'innerHTML' not in _el_ui_body  # 目印を端末へ残さない・DOMを足さない（失敗は固定文言）
assert _el_ui.count('type="email" required maxlength="254" autocomplete="username webauthn"')==1  # メール欄の属性は不変
assert (root/'docs/ui/EMAILLESS-LOGIN-CONNECTION.ja.md').exists() and 'EMAILLESS-LOGIN-CONNECTION.ja.md' in (root/'docs/ui/IMPLEMENTATION-MAP.ja.md').read_text()
_el_br=(root/'scripts/product-authentication-browser.cjs').read_text()
assert all(w in _el_br for w in ("mediation:o.mediation","'/api/auth/passkey-options'","__realConditional","従来経路の開始で待機中のconditionalを中断","conditionalの取消は静かに扱う","静かに扱い画面を壊さない","端末保存を増やさない")), 'conditional UIのブラウザー検査の網羅'


# メールなしログインPR③：過去ログインの目印（ヒント）と自動確認。目印は固定の真偽だけ。認証・権限の根拠にしない。
_el_hint=_el_ui.split('const hintKey=',1)[1].split('// 署名の送信（従来のボタンとconditional UIで共通）',1)[0]
assert _el_hint.count("localStorage.")==3 and 'sessionStorage' not in _el_hint and 'email' not in _el_hint.replace('form.elements.email.focus()','') and 'console.' not in _el_hint and 'createElement' not in _el_hint and 'innerHTML' not in _el_hint  # 目印の読み書きは3関数だけ・個人情報を扱わない
assert _el_ui.count('hintSet()')==2 and 'hintSet();autoUsed=false;' in _el_ui and _el_ui.count('hintClear()')==3 and 'if(token!==generation)return;hintClear();person=null;authEpoch++;cancel();' in _el_ui  # 保存はセッション確認後の1か所・削除はログアウト成功と自動確認の不成功
assert "post('passkey-options',{}" in _el_hint and 'mediation' not in _el_hint and 'pending=controller;stopConditional();' in _el_hint and 'autoUsed=true' in _el_hint and 'if(!busy&&stage!==\'options\')hintClear();' in _el_hint  # 自動確認は通常のget（mediationなし）・1表示1回・通信／429では目印を消さない
assert 'else if($(\'#login-notice\'))startConditional();else startLogin();' in _el_ui and "!supported()||autoUsed||!hintGet()" in _el_ui  # 通知表示中・非対応・目印なしでは自動しない
assert all(w in _el_br for w in ("目印なしではパスキー確認を自動で始めず","目印ありの再訪で空本文optionsと通常のget","自動確認の取消（タイムアウト含む）","自動確認のサーバー拒否は固定文言","同じ表示で自動確認を繰り返さない","optionsが429なら固定文言","ログアウトで目印を消し","localStorageが使えない環境","端末保存は固定の目印1件だけ","__keepHint")), '自動確認のブラウザー検査の網羅'

import re as _re_mail
# メール設定のWeb UI化 ②（docs/runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md 10章②）：送信器の動的化。読み先は「DBの有効設定→環境変数 SEM_MAIL_*→NotConfigured」。
# 送信器はDBの表を読むだけ（行を書く経路は③のAPI）。秘密は保護済みのバイト列を送信のたびに復号するだけで、ログ・出力・例外へ出さない。
_mail=root/'src/Sem.Authentication/Mail'
_cfg=(_mail/'ConfiguredEmailSender.cs').read_text(); _smtp=(_mail/'SmtpEmailSender.cs').read_text(); _mdi=(_mail/'MailServiceCollectionExtensions.cs').read_text()
_hmail=(root/'src/Sem.Hosting/HostOperator.Mail.cs').read_text()
assert 'ProtectionPurpose = "SEM.MailSettings.v1"' in _cfg and 'EnvironmentRetiredNotice = "SEM_MAIL_ENV_RETIRED"' in _cfg and 'EnvironmentIgnoredNotice' not in _cfg and _cfg.count('AsNoTracking()') >= 4  # 目的・固定語・読取のみ
assert 'r.VerifiedAt is null || r.State == "Draft"' in _cfg and 'ValidDisplayName' in _cfg and 'ValidAddress' in _cfg and 'UnicodeCategory.LineSeparator' in _cfg  # 未検証の改訂は使わない・差出人名とアドレスの再検査（ヘッダー注入）
assert 'current.Epoch == state.Epoch' in _cfg and 'cached = new(state.Epoch' in _cfg  # Epoch・改訂IDが変われば読み直す
for w in ('SaveChanges','ExecuteUpdate','ExecuteDelete','.Add(','.Remove(','.Protect(','ILogger','Console.','Debug.Write','Trace.Write','Environment.GetEnvironmentVariable','HttpClient','Sem.Hosting','ServerCertificateValidationCallback'):
    assert w not in _cfg, w  # DBへ書かない・平文を保護し直さない・ログ／出力なし・環境変数を直接読まない
assert 'new MailboxAddress(target.FromDisplayName, target.FromAddress)' in _smtp and 'settings.From' not in _smtp and 'PasswordFile' not in _smtp and 'protector.Unprotect(' in _smtp and 'CryptographicOperations.ZeroMemory' in _smtp  # 差出人名は MimeKit で符号化・環境変数の差出人は現行どおり・復号した平文は消す
for w in ('.Protect(','ILogger','Console.','ServerCertificateValidationCallback','CheckCertificateRevocation = false','"From: "','From.Add(new MailboxAddress(settings'):
    assert w not in _smtp, w  # 証明書検証を緩めない・ヘッダーを文字列連結で作らない
assert 'new ConfiguredEmailSender(sp)' in _mdi and 'TryAddSingleton<ISemEmailSender, SmtpEmailSender>' not in _mdi  # DIは常に動的な送信器（DBの有効設定が無ければ NotConfigured。環境変数は読まない）
for _svc in ('AccountPasskeyService','EmailChangeService','JoinService','PasskeyRecoveryService'):
    assert 'public bool MailAvailable => SemMail.IsAvailable(mail);' in (root/f'src/Sem.Authentication/{_svc}.cs').read_text(), _svc  # 「メールを使えるか」は設定の有無（DB／環境変数）で判定
assert 'if (!SemMail.IsAvailable(mail)) return;' in (root/'src/Sem.Authentication/PasskeyRecoveryCompletionService.cs').read_text()
assert 'new SmtpEmailSender' not in hostop and 'new SmtpEmailSender' not in emergency_command and 'OperatorMailAsync' in hostop and 'OperatorMailAsync' in emergency_command  # 運用者コマンドもDB優先の同じ送信器
assert 'else if (!await MailMaybeConfiguredAsync(product, ct))' in hostop and 'if (!await MailMaybeConfiguredAsync(product, ct))' in emergency_command and 'product.Mail' not in hostop and 'product.Mail' not in emergency_command  # 設定が無ければ従来どおり保全を作る前に mail-not-configured（環境変数 SEM_MAIL_* は読まない。T31 段1）
assert 'SqliteOpenMode.ReadOnly' in _hmail and 'DisableAutomaticKeyGeneration' in _hmail and 'ConfiguredEmailSender.EnvironmentRetiredNotice' in _hmail and 'ProtectionApplicationName' in _hmail  # 事前確認は読み取り専用・鍵は作らない・製品と同じ鍵リング
for w in ('ReadWriteCreate','Migrate','EnsureCreated','CreateNewKey','SaveChanges','ExecuteUpdate','output.Write'):
    assert w not in _hmail, w
assert program.count('EnvironmentRetiredNotice') == 1 and 'AddSemMail()' in program and 'AddSemMail(product.Mail)' not in program and 'EnvironmentNoticeAsync' not in program  # 起動時の固定語は1行（値は出さない）。環境変数 SEM_MAIL_* は読まない（T31 段1・Q45=A）
for source in (root/'src').rglob('*.cs'):
    text=source.read_text(); path=str(source)
    if '/Sem.Storage/' in path: continue
    # 改訂・状態の表に触れるのは送信器（読むだけ）・運用者コマンドの事前確認（読むだけ）・③の設定API（MailSettingsService。書込みはここだけ）。
    # FirstSetupStartup は「有効設定の有無」を数える読み取り専用SQLだけ（初回設定の③を飛ばせるかの判定）。
    # ServiceSettingsBackup は設定の自動バックアップ（読み取り専用SQL・パスワードは値を書かず固定語 [omitted]。検査は ServiceSettingsBackupChecks）。
    assert not _re_mail.search(r'\bMailSettingsRevisions?\b', text) or path.endswith(('/Sem.Authentication/Mail/ConfiguredEmailSender.cs','/Sem.Authentication/MailSettingsService.cs','/Sem.Hosting/PrivilegedSetupOperator.cs','/Sem.Hosting/EventSnapshotCatalog.cs','/Sem.Hosting/ServiceSettingsBackup.cs')), source
    assert not _re_mail.search(r'\bMailSettingsStates?\b', text) or path.endswith(('/Sem.Hosting/EventSnapshotCatalog.cs','/Sem.Authentication/Mail/ConfiguredEmailSender.cs','/Sem.Hosting/HostOperator.Mail.cs','/Sem.Authentication/MailSettingsService.cs','/Sem.Hosting/PrivilegedSetupOperator.cs','/Sem.Hosting/FirstSetupStartup.cs','/Sem.Hosting/ServiceSettingsBackup.cs')), source
    assert 'not DisabledEmailSender' not in text and 'null or DisabledEmailSender)' not in text, source  # 型ではなく SemMail.IsAvailable で判定する

# メール設定のWeb UI化 ③（10章③）：設定API。実認証モード（MapSemNativeAuthentication）だけ・全体管理者以外は404・候補保存／切替／巻き戻しは再認証（UV）・
# BEGIN IMMEDIATE・expectedEpoch・冪等はAudits.Id・パスワードはData Protection（SEM.MailSettings.v1）で保護したBLOBだけ・監査とログへ値を書かない・SSRF対策。
_ms_svc=(root/'src/Sem.Authentication/MailSettingsService.cs').read_text(); _ms_ep=(root/'src/Sem.Authentication/MailSettingsEndpoints.cs').read_text()
_ms_probe=(_mail/'MailSettingsProbe.cs').read_text()
assert '"/api/admin/mail-settings/{action}"' in _ms_ep and 'RequireRateLimiting(AdminMailSettingsPolicy)' in pipeline and '"sem-admin-mail-settings"' in pipeline and 'AddScoped<MailSettingsService>' in pipeline
assert pipeline.index('MailSettingsEndpoints.Route') > pipeline.index('MapSemNativeAuthentication') and 'MailSettings' not in program.replace('ConfiguredEmailSender','')  # 製品Program.csは固有の配線を持たない（demoでは登録されない）
assert 'MailProbeOverride' not in pipeline and 'internal sealed class MailProbeOverride' in _ms_probe  # 検査用の差し込み口は internal・製品は登録しない
for source in (root/'src').rglob('*.cs'):
    if '/obj/' in str(source) or '/bin/' in str(source): continue
    # 製品コードは差し込み口を作らない（testsだけ）。例外：初回設定の公開の窓口 SetupMailProbe は、tests が渡した SetupMailProbeHooks を写すだけ（下で製品が渡さないことを確かめる）。
    assert 'new MailProbeOverride' not in source.read_text() or source.name == 'SetupMailProbe.cs', source
    assert 'new SetupMailProbeHooks' not in source.read_text(), source
assert 'var hooks = test is null ? null : new MailProbeOverride' in (root/'src/Sem.Authentication/Mail/SetupMailProbe.cs').read_text()
assert 'MailSettingsStatus.Forbidden => (StatusCodes.Status404NotFound' in _ms_ep and 'LimitedSession.PresentAsync' in _ms_ep and 'Status403Forbidden' in _ms_ep  # 非管理者は404・限定セッションは403
assert _ms_ep.index('SessionAsync(context, Diagnose, service)') < _ms_ep.index('MailSettingsRules.ParseSubmit(root, InSetup(context))') and 'JsonPostBoundary.ReadAsync(context, settings, antiforgery, bodyLimit, Diagnose)' in _ms_ep  # 権限を入力検査より先に・CSRF／Origin／本文上限の共通境界
assert 'CacheControl = "no-store"' in _ms_ep and 'password' not in _ms_ep.split('static object RevisionBody',1)[1].split('};',1)[0].replace('passwordSet','')  # no-store・応答にパスワードを含めない（有無だけ）
assert _ms_svc.count('BeginTransaction(deferred: false)') == 1 and 'x.Epoch == expected' in _ms_svc and '"expectedEpoch"' in _ms_svc  # 書込みはIMMEDIATE・Epochの条件付き更新
assert 'ConsumeReauthAsync(s, MailSettingsPurpose.Submit' in _ms_svc and 'ConsumeReauthAsync(s, MailSettingsPurpose.Approve' in _ms_svc and 'ConsumeReauthAsync(s, purpose' not in _ms_svc and 'verified.UserVerified' in _ms_svc and 'PasskeySignInAsync' not in _ms_svc  # 候補保存・切替・巻き戻しは再認証（UV・本人一致）。セッションは発行しない
assert 'ConsumeReauthAsync' not in _ms_svc.split('public async Task<MailSettingsOutcome<MailSettingsSubmitView>> ResendAsync(',1)[1].split('async Task<MailSettingsOutcome<MailSettingsSubmitView>> CheckAndSendAsync(',1)[0]  # 再送（resend）は再認証を要求しない（保存時に済み・宛先は本人だけ。設計2.8）
assert 'protection.CreateProtector(ConfiguredEmailSender.ProtectionPurpose)' in _ms_svc and 'protector.Protect(plain)' in _ms_svc and 'CryptographicOperations.ZeroMemory' in _ms_svc  # パスワードは目的 SEM.MailSettings.v1 で保護したBLOBだけ
assert 'IdempotencyPrefix = "msa:"' in _ms_svc and 'Id = key, ActorId = s.UserId' in _ms_svc  # 冪等キーはAudits.Id（migrationなし）
for _m in _ms_svc.split('new Audit {')[1:]:
    _a=_m.split('});',1)[0].replace('ChangedFields(active, input)','')
    assert not any(w in _a for w in ('Host','Username','Password','FromAddress','FromDisplayName','Email','email','oken')), _a  # 監査へ値を書かない（項目名と結果コードだけ）
assert 'ILogger' not in _ms_svc and 'Console.' not in _ms_svc and 'ILogger' not in _ms_probe and 'Console.' not in _ms_probe  # サービス・送信本体はログを出さない
assert 'IPAddress.TryParse(host, out _)) throw new MailAddressBlockedException()' in _ms_probe and 'addresses.Any(a => !Allows(a, allowLoopback))' in _ms_probe and 'ConnectAsync(socket, target.Host' in _ms_probe  # IPリテラル拒否・全アドレス検査・検査したIPへ接続（SNIはホスト名）
assert 'ServerCertificateValidationCallback' not in _ms_probe and 'CheckCertificateRevocation' not in _ms_probe  # 証明書検証を緩めない
assert 'connect: MailEndpointGuard.ConnectAsync' in _cfg  # 有効設定での送信（製品の経路）も接続先を検査する
assert 'MailboxAddress(target.FromDisplayName, target.FromAddress)' in _ms_probe and 'message.To.Add(MailboxAddress.Parse(mail.Recipient))' in _ms_probe  # 差出人は MimeKit で符号化
assert 'Select(u => u.Email).SingleOrDefaultAsync(ct)' in _ms_svc and '"operationId", "revisionId")' in _ms_ep  # テスト送信の宛先は入力から受けない（操作者本人のアドレスをDBから取る）
assert ci_runs('Sem.MailSettings.Checks')

# T61 PR-1（docs/runtime/MAIL-SETTINGS-REWORK-DESIGN.ja.md 2.8・12章）：新しい流れ（submit＝保存→接続確認→確認メール／resend／approve＝承認と有効化／pending）。旧操作は PR-3 で撤去した（下の PR-3 の節）。
_ms_opt=(root/'src/Sem.Authentication/MailSettingsOptions.cs').read_text(); _audit_text=(web/'Runtime/AuditDetailText.cs').read_text()
assert 'ApproveTicketPrefix = "msp:"' in _ms_svc and 'ApprovePurpose = "mail-settings-approve:"' in _ms_svc and 'SetupReason = "初期設定"' in _ms_svc  # 新しい接頭辞・用途（旧リンクは承認に使えない）・初期設定の理由は固定文
assert 'ApprovalLifetime { get; set; } = TimeSpan.FromMinutes(30)' in _ms_opt
_ms_helper=lambda name,end: _ms_svc.split(name,1)[1].split(end,1)[0]
# 12章1点目：パスワード空欄の引き継ぎは host・port・暗号化方式・username がすべて同じときだけ（新旧どちらの保存経路にも）
_inherit=_ms_helper('static byte[]? InheritPassword(','    /// <summary>古い候補')
assert all(w in _inherit for w in ('active.Host != input.Host','active.Port != input.Port','active.Security != (input.Security == MailSecurity.SslOnConnect ? 1 : 0)','input.Username, StringComparison.Ordinal')) and _ms_svc.count('InheritPassword(active, input, protectedPassword)') == 1
assert 'password = active.ProtectedPassword.ToArray();' not in _ms_svc  # 旧の無条件の複製を戻さない
# 12章3点目（PR-3 後）：保存（submit）は旧の msv: 行（既存行の掃除）と msp: の両方を消す。承認は Draft かつ最新の候補を同じトランザクション内で確かめる
assert 't.Id.StartsWith(LegacyVerifyTicketPrefix) || t.Id.StartsWith(ApproveTicketPrefix)' in _ms_svc and _ms_svc.count('SupersedeCandidatesAsync(state, ct)') == 1
_approve=_ms_helper('public async Task<MailSettingsOutcome<MailSettingsView>> ApproveAsync(','async Task<MailSettingsOutcome<MailSettingsView>> ReplayApproveAsync')
assert _approve.count('WriteAsync<') == 1 and 'ConsumeReauthAsync(s, MailSettingsPurpose.Approve' in _approve  # 承認は再認証＋1トランザクション
assert all(w in _approve for w in ('t.UserId == s.UserId && !t.Used && t.Expires > now','SetProperty(t => t.Used, true)','r.State != "Draft"','r.CreatedBy != s.UserId','IsLatestDraftAsync(state, r.Id, ct)','"expectedEpoch"','Action = ApprovedAction'))  # 本人・期限・一回限り・Draft・最新・Epoch・理由の監査
assert _approve.index('(state?.Epoch ?? 0) != input.ExpectedEpoch') < _approve.index('SetProperty(t => t.Used, true)') < _approve.index('IsLatestDraftAsync(state, r.Id, ct)') < _approve.index('SetProperty(x => x.State, "Verified")') < _approve.index('Action = ApprovedAction')
assert '"；理由=" + MailSettingsRules.AuditReason(reason)' in _approve and 'MailSettingsRules.Reason(' not in _approve  # 理由は監査にだけ記録（検査済みの文字列）
# 12章2点目：resend と要約は保存した本人だけ
assert 'r.State == "Draft" && r.CreatedBy == s.UserId' in _ms_helper('public async Task<MailSettingsOutcome<MailSettingsSubmitView>> ResendAsync(','async Task<MailSettingsOutcome<MailSettingsSubmitView>> CheckAndSendAsync')
_pending=_ms_helper('public async Task<MailSettingsPendingView?> ReadPendingAsync(','    // ---- IMMEDIATE')
assert _pending.index('candidate.CreatedBy != s.UserId') < _pending.index('candidate.Host') and 'new("other", null, null, null)' in _pending and 'Username' not in _pending and 'Password' not in _pending
# 12章4点目：接続確認（メールなし・MailEndpointGuard）→トークンは同じ要求の別トランザクションで Draft・最新・本人を再確認して作る→送信→結果を msa: の監査行へ
_cas=_ms_helper('async Task<MailSettingsOutcome<MailSettingsSubmitView>> CheckAndSendAsync(','/// <summary>冪等用の監査行')
assert _cas.index('MailProbe.CheckAsync(') < _cas.index('IsLatestDraftAsync(state, current.Id, ct)') < _cas.index('new EmailTicket { Id = ApproveTicketPrefix') < _cas.index('MailProbe.SendAsync(') and 'r.CreatedBy == s.UserId' in _cas and 'SetOutcomeAsync(key, "check"' in _cas and 'SetOutcomeAsync(key, "send"' in _cas
_chk=_ms_probe.split('public static Task<MailProbeResult> CheckAsync(',1)[1].split('public static Task<MailProbeResult> SendAsync(',1)[0]
assert 'SendAsync(' not in _chk and 'MimeMessage' not in _chk and 'RunAsync(' in _chk and 'MailEndpointGuard.ConnectAsync(target.Host, port' in _ms_probe  # 接続確認はメールを送らず、同じ接続口（SSRF対策）を通る
_ms_submit=_ms_helper('public async Task<MailSettingsOutcome<MailSettingsSubmitView>> SubmitAsync(','public async Task<MailSettingsOutcome<MailSettingsSubmitView>> ResendAsync(')
assert _ms_submit.index('ConsumeReauthAsync(s, MailSettingsPurpose.Submit') < _ms_submit.index('WriteAsync<') < _ms_submit.index('CheckAndSendAsync(') and 'Action = SubmittedAction' in _ms_submit
# 5点目：初期設定の限定セッションの新しい操作（再認証なし・理由は固定文）と SetupActions
assert all(f'"{a}"' in _ms_ep.split('static readonly string[] SetupActions',1)[1].split(';',1)[0] for a in ('state','pending','submit','resend','approve')) and 'ParseSubmit(root, InSetup(context))' in _ms_ep and 'ParseApprove(root, InSetup(context))' in _ms_ep
assert 'Exactly(root, "operationId", "revisionId", "token", "expectedEpoch")' in _ms_ep and 'MailSettingsService.SetupReason' in _ms_ep
# エンドポイント：流量制限は再認証の消費・保存より前。pending の応答にパスワード・ユーザー名を含めない。承認はPOST（共通境界）
assert _ms_ep.index('SendAllowed(context, session)', _ms_ep.index('case "submit"')) < _ms_ep.index('service.SubmitAsync(') and _ms_ep.index('"approve|"') < _ms_ep.index('service.ApproveAsync(')
_pb=_ms_ep.split('static object PendingBody(',1)[1].split('static object RevisionBody',1)[0]
assert 'password' not in _pb.lower() and 'username' not in _pb.lower()
assert '"submit" => MailSettingsPurpose.Submit' in _ms_ep and '"approve" => MailSettingsPurpose.Approve' in _ms_ep and '== UnicodeCategory.Format)) throw new MailSettingsInputException("fromDisplayName")' in _ms_ep  # 再認証の用途・差出人名の書式文字（Cf）の拒否
# 理由の整形：AuditDetailText（Sem.Web の internal。Sem.Authentication から参照できない）と同じ除外カテゴリの式を写し、両方の一致を固定する。長さは500字（Q48=A）
_cat=_re_mail.compile(r'cat is (UnicodeCategory\.\w+(?: or UnicodeCategory\.\w+)*)')
_cat_rules=_re_mail.search(r'cat is (UnicodeCategory\.\w+(?: or UnicodeCategory\.\w+)*)', _ms_ep); _cat_audit=_cat.search(_audit_text)
assert _cat_rules and _cat_audit and _cat_rules.group(1) == _cat_audit.group(1) and 'ReasonMax = 500' in _ms_ep and 'ReasonMax = 100' in _audit_text

# T61 PR-3（docs/runtime/MAIL-SETTINGS-REWORK-DESIGN.ja.md PR-3・2.8・12章）：旧操作（draft／test-send／verify／activate／rollback）の撤去。新しい操作だけが残り、旧の API・サービス・用途・調整値は無い。
_ms_view=(web/'ProductUI/mail-settings-view.js').read_text()
_ms_actions=lambda name: _re_mail.findall(r'"([a-z-]+)"', _ms_ep.split(name,1)[1].split(';',1)[0])
assert _ms_actions('static readonly string[] Actions =')==['state','pending','reauth-options','submit','resend','approve','cancel'], _ms_actions('static readonly string[] Actions =')  # 受ける操作はこの7つだけ（それ以外は404）
assert _ms_actions('static readonly string[] SetupActions =')==['state','pending','submit','resend','approve']  # 初期設定の限定セッションに許す操作（再認証の発行なし）
for _w in ('"draft"','"test-send"','"verify"','"activate"','"rollback"','ParseDraft','ParseVerify','ParseActivate','ParseRollback','ParseTest','SaveDraftAsync','TestSendAsync','VerifyAsync(','ActivateAsync','RollbackAsync(session','MailSettingsPurpose.Draft','MailSettingsPurpose.Activate','MailSettingsPurpose.Rollback'):
    assert _w not in _ms_ep, _w  # エンドポイントに旧操作の名前・入力解析・呼び出しが無い
for _w in ('SaveDraftAsync','TestSendAsync','VerifyAsync(AccountPasskeySession','ActivateAsync','RollbackAsync(AccountPasskeySession','SwitchAsync','ReplaySwitchAsync','ReplayTest','ReplayDraft','IsNewFlowAsync','ProbeAsync','MailSettingsTestView','MailSettingsVerifyInput','MailSettingsSwitchInput','MailSettingsCandidateView',
           'VerifyPurpose','VerifyHash(','VerificationLifetime','ActivationWindow','DraftAction','TestSentAction','VerifiedAction','RolledBackAction','MailSettingsPurpose.Draft','MailSettingsPurpose.Activate','MailSettingsPurpose.Rollback','verification-expired','VerifyBody('):
    assert _w not in _ms_svc and _w not in _ms_opt, _w  # サービス・調整値に旧操作の部品が無い
assert 'enum MailSettingsPurpose { Submit, Approve }' in _ms_svc and '"submit" => MailSettingsPurpose.Submit' in _ms_ep and '"approve" => MailSettingsPurpose.Approve' in _ms_ep and '"draft" =>' not in _ms_ep  # 再認証の用途は submit・approve だけ（旧の用途の challenge は発行しない＝理由なしの入れ替えに使えない）
assert _re_mail.findall(r'public (?:async )?Task<[^\n]*?> (\w+)\(', _ms_svc)==['AuthorizeAsync','ReadAsync','ReauthOptionsAsync','SubmitAsync','ResendAsync','ApproveAsync','CancelAsync','ReadPendingAsync']  # 公開の操作は新しい流れ（保存・再送・承認・pending）と状態・再認証の発行だけ
# 旧の検証トークン（msv:）：発行も消費もしない。既存の行が残っていても承認は msp: だけを見るので無視され、新しい保存（submit）で掃除する。
assert _ms_svc.count('LegacyVerifyTicketPrefix')==2 and 'LegacyVerifyTicketPrefix = "msv:"' in _ms_svc and 'new EmailTicket { Id = LegacyVerifyTicketPrefix' not in _ms_svc and 't.Id.StartsWith(LegacyVerifyTicketPrefix) || t.Id.StartsWith(ApproveTicketPrefix)' in _ms_svc
assert 't.Id == ApproveTicketPrefix + input.RevisionId' in _approve and 'LegacyVerifyTicketPrefix' not in _approve and 'Hash(ApprovePurpose' in _ms_svc  # 承認は msp: の行・用途 mail-settings-approve: のハッシュだけ
# 状態APIは candidate・previous・changedBy を返さない（Q49：要約は保存した本人にだけ。pending で返す）。画面の受け取り検査も同じ項目に揃える。
_state_body=_ms_ep.split('static object StateBody(',1)[1].split('static object SubmitBody',1)[0]
assert all(w not in _state_body for w in ('candidate','Candidate','previous','Previous','changedBy','ChangedBy')) and 'active = v.Active is null' in _state_body and 'operatorAddress' in _state_body
assert 'MailSettingsRevisionView? Active, DateTimeOffset? ChangedAt, string OperatorAddress)' in _ms_svc and 'Previous' not in _ms_svc.split('public sealed record MailSettingsView(',1)[1].split(';',1)[0]
assert "keys(v, 'status,epoch,active,changedAt,operatorAddress')" in _ms_view and 'isCandidate' not in _ms_view and 'v.previous' not in _ms_view and 'v.candidate' not in _ms_view and 'v.changedBy' not in _ms_view
# 監査の理由の区切り語：「；理由=」「；変更項目=」などを理由に入れると表示を偽装できるので、サーバーも画面も受け付けない。
assert 'AuditSeparators' not in _ms_ep and "Normalize(System.Text.NormalizationForm.FormKC).Contains(';')" in _ms_ep.split('internal static string Reason(',1)[1].split('internal static string AuditReason',1)[0] and 'Hidden(pair)' in _ms_ep and 'Hidden(new System.Text.Rune(c))' in _ms_ep and "REASON_SEMI = s => s.normalize('NFKC').includes(';')" in _ms_view and 'REASON_SEMI(reason)' in _ms_view and all(w in _ms_view.split('const REASON_BAD',1)[1].split('\n',1)[0] for w in ('\\p{Me}','\\u034F','\\uFE00-\\uFE0F','\\u{E0100}-\\u{E01EF}'))  # 理由は「；」を作れる文字（NFKC で ; になるもの）を全面拒否・見えない結合文字を除外（サーバーと画面）
_hid=lambda s: _re_mail.search(r'r\.Value == 0x34F \|\| r\.Value is >= 0xFE00 and <= 0xFE0F \|\| r\.Value is >= 0xE0100 and <= 0xE01EF \|\| (?:System\.Text\.)?Rune\.GetUnicodeCategory\(r\) == UnicodeCategory\.EnclosingMark', s)
assert _hid(_ms_ep) and _hid(_audit_text) and 'Hidden(r)' in _audit_text  # 見えない結合文字の式は AuditDetailText と一致
assert 'default: // 到達しない' in _ms_ep and 'case "approve":' in _ms_ep and 'default: // approve' not in _ms_ep  # 承認は case で明示・default は404
_ms_checks=(root/'tests/Sem.MailSettings.Checks/Program.cs').read_text()
assert 'AllRemoved' in _ms_checks and '"mail-settings-verify:"' in _ms_checks and 'msv:' in _ms_checks and '8d.' in _ms_checks and '初期設定のログ・監査・DBに、トークン・確認リンク・パスワードが出ない' in _ms_checks  # 検査：旧操作は404・msv: の既存行が残っても承認は拒否される・初期設定のログにトークンが出ない

# メール送信設定の管理画面（#/admin/mail。MAIL-SETTINGS-WEB-DESIGN 10章④）。専用ビュー（mail-settings-view.js）は /api/admin/mail-settings/* だけを呼び、実認証モードだけに配る（demoには配らない）。
_ms_view=(web/'ProductUI/mail-settings-view.js').read_text()
assert '/assets/mail-settings-view.js' in program and '"mail-settings-view.js"' in program and 'mail-settings' not in program.split('if (product is not null)')[0]  # demoでは配らない
assert "const API = '/api/admin/mail-settings/'" in _ms_view and all(f"'{a}'" in _ms_view for a in ('state','pending','reauth-options','submit','resend','approve'))
# 新しい流れ（T61 PR-2）：旧操作（draft／test-send／verify／activate／rollback）は画面から呼ばない。呼ぶのは call('…') と send(…, '…') の引数だけで、コメントの語は対象外
_ms_calls=set(_re_mail.findall(r"(?:call|send)\((?:'[a-z-]+', )?'([a-z-]+)'", _ms_view))
assert _ms_calls=={'state','pending','reauth-options','submit','resend','approve','cancel'}, _ms_calls
assert not any(w in _ms_view for w in ("'test-send'","'verify', 'verify'","'activate'","'rollback'","reauthenticate('activate'","reauthenticate('rollback'","reauthenticate('draft'","send('draft'"))
_ms_plain=_ms_view.replace('localStorage／sessionStorage','')
assert 'localStorage' not in _ms_plain and 'sessionStorage' not in _ms_plain and 'console.' not in _ms_plain and 'innerHTML' not in _ms_view  # 秘密値を保存領域・console・innerHTMLへ出さない（動的な文字列は textContent だけ）
assert 'history.replaceState' in _ms_view and "'#/admin/mail'" in _ms_view and "approveLink = revision && token && GUID.test(revision) && TOKEN.test(token)" in _ms_view and "call('approve'" not in _ms_view and "'approve', 'approve'" in _ms_view.split('function approve()')[1]  # 承認リンクのトークンはURLから消し、承認はボタン操作（approve()）でだけ
assert "type: 'password'" in _ms_view and "autocomplete: 'new-password'" in _ms_view and 'password.value' not in _ms_view.replace("root.querySelector('#mail-password').value","")  # パスワードは入力欄だけ・保存済みの値を表示しない
assert 'expectedEpoch' in _ms_view and 'operationId' in _ms_view and 'randomUUID' in _ms_view and 'parseRequestOptionsFromJSON' in _ms_view and "reauthenticate('submit'" in _ms_view and "reauthenticate('approve'" in _ms_view  # 再認証（用途 submit／approve）・expectedEpoch・operationId
assert "reauthenticate('resend'" not in _ms_view and 'reauthenticate(' not in _ms_view.split('function resendMail(')[1].split('\n }\n',1)[0]  # 再送は再認証なし
# 保存（submit）は接続確認と確認メールをサーバーが続けて行う。画面は submit を1回だけ送り、続けて旧 test-send 等は呼ばない。承認は理由→再認証→approve の順
assert 'function saveAndSubmit()' in _ms_view and 'function approve()' in _ms_view and 'function resendMail(' in _ms_view and 'function finishSubmit(' in _ms_view and 'function finishApprove(' in _ms_view
def _ms_order(name, *steps):
    body = _ms_view.split(f'function {name}(', 1)[1].split('\n }\n', 1)[0]
    at = [body.index(step) for step in steps]
    assert at == sorted(at), (name, steps)
_ms_order('saveAndSubmit', "reauthenticate('submit'", "send('submit', 'submit'")
_ms_order('approve', "approveKind() !== 'ready'", "reason", "reauthenticate('approve'", "send('approve', 'approve'")
_ms_approve=_ms_view.split('function approve()',1)[1].split('\n }\n',1)[0]
assert 'REASON_MAX' in _ms_view and 'REASON_BAD' in _ms_view and '承認の理由を入力してください' in _ms_approve and 'if (!setupMode)' in _ms_approve  # 理由は必須（1〜500字）・初期設定は固定語なので送らない
assert "ctxRef.activated?.()" in _ms_view.split('function finishApprove(')[1]  # 初期設定は承認（有効化）で次の段階へ
# T60：現在の設定値・履歴・巻き戻し・切替・テスト送信の区画は無い。状態は有無と最終確認日時だけ。秘密でない値だけを入力欄の初期値へ入れ、パスワード・ユーザー名は入れない
assert all(f"'{i}'" in _ms_view for i in ('mail-summary','mail-form','mail-pending','mail-approve','mail-status')) and not any(f"'{i}'" in _ms_view for i in ('mail-current','mail-candidate','mail-switch','mail-rollback','mail-activate','mail-verify','mail-test-send'))
assert 'summary(' not in _ms_view.replace('summaryList(','') and 'S.previous' not in _ms_view and 'S.candidate' not in _ms_view and 'S.changedBy' not in _ms_view and 'S.active.' not in _ms_view.replace('const r = S.active;','') and 'passwordSet' not in _ms_view.split('function paintSummary')[1]
_ms_prefill=_ms_view.split('function prefill()',1)[1].split('\n }\n',1)[0]
assert 'S.active' in _ms_prefill and 'r.host' in _ms_prefill and 'r.fromAddress' in _ms_prefill and 'r.username' not in _ms_prefill and 'password' not in _ms_prefill.lower().replace('mail-password','')  # Q47=C：入力欄の初期値は秘密でない値だけ。ユーザー名（応答は伏せ字）・パスワードは入れない
# パスワード引き継ぎの規則（設計 12.1）：4項目（ホスト・ポート・暗号化方式・ユーザー名）のどれかが違えば空パスワードは引き継がれない。説明文と 400 password の表示に反映（旧規則の説明文『ユーザー名を入れてパスワードを空にすると…引き継ぎます』は無い）
assert 'ホスト名・ポート・暗号化方式・ユーザー名のどれかを変えるときは、パスワードも必ず入力してください' in _ms_view and 'この4つがすべて現在の設定と同じで' in _ms_view and 'PASSWORD_RULE' in _ms_view and 'password: PASSWORD_RULE' in _ms_view
assert 'ユーザー名を入れてパスワードを空にすると' not in _ms_view
# pending の要約はパスワード・ユーザー名の項目を持たない形だけを受ける（isSummary）。承認画面にだけ要約を出す
assert "keys(s, 'host,port,security,fromAddress,fromDisplayName')" in _ms_view and 'P.summary' in _ms_view.split('function paintApprove()')[1]
assert 'SemMailSettingsView' in adapter and 'SemMailSettingsView.active()' in adapter and 'SemMailSettingsView.reset()' in adapter  # 画面の入口・フォーカス復帰での再読込の抑止・離脱での破棄
assert 'SEM_MAIL_SETTINGS_FIXTURE' in fixture_host and 'MailProbeOverride' in fixture_host+(root/'tests/Sem.Authentication.Fixture/MailSettingsFixture.cs').read_text() and 'InternalsVisibleTo Include="Sem.Authentication.Fixture"' in auth_project  # テスト送信の差し込み口は検査projectだけが登録（製品は登録しない。上の検査で確認済み）
# 10章⑥ 環境変数の警告：起動時の固定語は送信器の1か所（IGNORED＝DB有効、IN_USE＝環境変数のみ）、画面は状態APIの既存項目だけで判定し値を出さない
assert 'EnvironmentInUseNotice' not in _cfg and 'EnvironmentNoticeAsync' not in _cfg and 'EnvironmentRetiredNotice = "SEM_MAIL_ENV_RETIRED"' in _cfg and 'Console.Error.WriteLine(ConfiguredEmailSender.EnvironmentRetiredNotice)' in program
assert "mail-env-warning" not in _ms_view and 'environmentConfigured' not in _ms_view and 'environmentConfigured' not in _ms_ep and "'env'" not in _ms_view  # T31 段2：環境変数の案内・警告・状態は無い（環境変数は読まないので、有無を画面に出さない）
assert '/fixture/mail-settings/environment' not in fixture_host and 'EnvironmentSettings' not in (root/'tests/Sem.Authentication.Fixture/MailSettingsFixture.cs').read_text()  # 環境変数の模擬は廃止（T31 段2）
assert 'SEM_FOCUSED_MAIL_SETTINGS: ' in workflow and './mail-settings-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text()
# 10章⑤ 初期設定への組込み（QMAIL1 案A）：メール未設定の間だけ、運用者の端末へ確認リンクを1回表示し、その限定セッションで初回のメール送信設定だけを許す。
assert '"--link-to-terminal"' in hostop and 'Rejected("mail-configured")' in hostop and 'Console.IsOutputRedirected' in hostop and 'hooks?.Terminal' in hostop  # 設定済みなら無効・標準出力が端末でなければ従来の拒否
_term=hostop.split('if (toTerminal)')[1].split('else if')[0]
assert _term.index('MailMaybeConfiguredAsync') < _term.index('IsOutputRedirected') and 'ProductStorage.OpenAsync' not in _term  # 判定はストレージを開く前（保全も作らない）
_shown=hostop.split('mail=terminal')[1].split('return 0;')[0]
assert 'error.' not in _shown and 'SendAsync' not in _shown and _shown.count('issued.Token') == 1  # リンクは標準出力へ1回だけ・送信しない・標準エラーへ出さない
assert 'TerminalLinkActive' in setup_operator and 'TerminalTokenLifetime' in setup_operator and 'TerminalTicketPrefix' in setup_operator and 'TerminalGrantPrefix' in setup_operator  # 2回目の表示の拒否・短寿命・端末表示の行はIdの接頭辞（migrationなし）
assert 'TerminalTokenLifetime { get; set; } = TimeSpan.FromMinutes(15)' in (root/'src/Sem.Authentication/PrivilegedSetupOptions.cs').read_text()
assert 'SetupActions' in _ms_ep and '"reauth-options"' not in _ms_ep.split('SetupActions')[1].split(';')[0]  # 許すのは初回設定（状態・pending・保存・再送・承認）だけ。再認証の発行は含めない（厳密な一覧は PR-3 の節）
assert 'AuthorizeSetupAsync' in _ms_ep and 'setup-session-out-of-scope' in _ms_ep and 'SetupAllowedAsync' in _ms_svc and 'ActiveRevisionId != null' in _ms_svc  # 例外はDB有効設定・環境変数が無い間だけ
assert 'r.CreatedBy != s.UserId' in _approve and 'SetProperty(x => x.VerifiedBy, s.UserId)' in _approve  # 最終切替（承認）は初期設定中のアカウント自身が保存した候補だけ・承認者を VerifiedBy に書く（完了条件）
assert 'Stage: PasskeyStage' in setup_service and 'MailStage' in setup_endpoints  # メール送信設定が有効になるまで最初のキー登録・完了をしない
assert "'mail-pending'" in setup_view and 'SemMailSettingsView.render' in setup_view and 'setup: true' in setup_view and "mode') === 'terminal'" in setup_view  # 初期設定の画面に同じメール設定ビューを埋め込む
assert 'setupMode' in _ms_view and "if (setupMode) return null;" in _ms_view and "'#/account/setup'" in _ms_view  # 初期設定の段階は再認証なし・確認リンクは初期設定の画面へ
assert '/fixture/setup-issue-terminal' in fixture_host and 'setupMail' in fixture_host  # 端末表示の模擬は検査専用projectだけ

print('認証配置: 明示モードだけ接続、demoと実認証を分離、登録fixtureはtests内のみ。')

# メール文面の編集画面（T30 第4段。#/admin/mail-templates）。専用ビュー（mail-template-view.js）は /api/ui/admin/mail-templates の編集API（MailTemplateEditEndpoints）だけを呼び、実認証モードだけに配る（demoには配らない）。
_mt_view=(web/'ProductUI/mail-template-view.js').read_text()
_mt_ep=(web/'Runtime/MailTemplateEditEndpoints.cs').read_text()
assert '/assets/mail-template-view.js' in program and '"mail-template-view.js"' in program and 'mail-template' not in program.split('if (product is not null)')[0]  # demoでは配らない（許可リストへ追加。固定mockは変更しない）
assert "const API = '/api/ui/admin/mail-templates'" in _mt_view and 'Prefix = "/api/ui/admin/mail-templates"' in _mt_ep  # 画面が呼ぶ接頭辞はAPIの接頭辞と同じ
# 呼ぶAPIの集合：一覧・取得・保存・既定へ戻す・共通項目の保存／戻すだけ（プレビュー・テスト送信・旧メール設定のAPIは呼ばない）
for _frag in ("path: API + '/common'", "path: API + '/common/reset'", "API + '/' + encodeURIComponent(D.kindId) + '/reset'", "API + '/' + encodeURIComponent(kindId)", "call(API, undefined"):
 assert _frag in _mt_view, _frag
assert '/preview' not in _mt_view and 'test-send' not in _mt_view and '/api/admin/mail-settings' not in _mt_view and 'PUT' not in _mt_view and "method: 'DELETE'" not in _mt_view  # プレビューAPIは無い（設計3.5は別PR）。書込みはPOSTだけ
assert 'operationId: newOperation(), expectedVersion: version, subject: subject, body: body.replace' in _mt_view and "'/reauth-options'" in _mt_view and 'operationId: newOperation(), expectedVersion: version }' in _mt_view and 'expectedVersion: version, signature }' in _mt_view and 'serviceName:' not in _mt_view  # 送る本文はAPIの契約どおりの項目だけ
# 画面の構造：一覧→種類の選択→件名・本文・プレースホルダ・共通項目、保存・既定へ戻すは確認を挟む、競合は上書きしない、結果不明は同じ操作番号で再送
for _id in ('mt-list-user', 'mt-list-admin', 'mt-editor', 'mt-subject', 'mt-body', 'mt-placeholders', 'mt-trailer', 'mt-url-note', 'mt-field-error', 'mt-save', 'mt-reset', 'mt-confirm', 'mt-confirm-ok', 'mt-confirm-cancel', 'mt-conflict', 'mt-reload-latest', 'mt-retry', 'mt-common-signature', 'mt-common-save', 'mt-common-reset', 'mt-status'):
 assert f"'{_id}'" in _mt_view, _id
assert 'ask(' in _mt_view.split('function startSave()')[1].split('function startReset()')[0] and 'ask(' in _mt_view.split('function startReset()')[1].split('function startCommonSave()')[0] and 'ask(' in _mt_view.split('function startCommonSave()')[1].split('function startCommonReset()')[0] and 'ask(' in _mt_view.split('function startCommonReset()')[1].split('function retry()')[0]  # 保存・既定へ戻す（共通項目も）は確認を挟む
assert _mt_view.count('newOperation()') == 4 and 'uncertain = op' in _mt_view and 'submit(uncertain)' in _mt_view  # 操作番号は確認後の操作ごとに1回だけ作り、結果不明の再送は同じ本文
assert "code === 'version'" in _mt_view and "'url-not-allowed'" in _mt_view and 'URL_WHY' in _mt_view and 'aria-describedby' in _mt_view and "'aria-invalid'" in _mt_view  # 409 version は上書きしない・URL拒否の理由を入力欄の近くへ
assert 'localStorage' not in _mt_view.replace('localStorage／sessionStorage', '') and 'sessionStorage' not in _mt_view.replace('localStorage／sessionStorage', '') and 'innerHTML' not in _mt_view and 'console.' not in _mt_view and 'location.hash =' not in _mt_view  # 端末保存・innerHTML・console出力を使わない
assert 'password' not in _mt_view.lower() and 'setItem' not in _mt_view and 'navigator.credentials.get(' in _mt_view  # 秘密値を保存せず、再認証はパスキー（credentials.get）だけ
assert 'SemMailTemplateView' in adapter and 'SemMailTemplateView.active()' in adapter and 'SemMailTemplateView.reset()' in adapter and "mail-templates" in adapter and "'#/admin/notifications'" in adapter and 'SemMailTemplateView.render' in adapter  # 入口・フォーカス復帰での再読込の抑止・離脱での破棄・全体管理者のメニュー
assert 'isAdmin' in _mt_view and 'FORBIDDEN' in _mt_view  # 全体管理者でなければフォームを出さない
assert "SEM_FOCUSED_MAIL_TEMPLATES: '1'" in workflow and './mail-template-browser.cjs' in (root/'scripts/product-authentication-browser.cjs').read_text() and (root/'scripts/mail-template-browser.cjs').exists()  # 専用stepとブラウザー検査
print('メール文面の編集画面: 編集APIだけを呼ぶ・確認を挟む・競合は上書きしない・URL拒否の理由を表示・秘密値なし。')

# 全体管理者の全体の監査履歴（T63）：読取専用API・全体管理者だけ・画面は textContent だけで組み立てる。
_ga = (web/'Runtime/GlobalAuditReader.cs').read_text()
assert '"/api/ui/admin/audit"' in _ga and 'MapSemGlobalAudit' in (web/'Runtime/EventOverviewReader.cs').read_text()
assert 'return user.IsAdmin ? EventAdminAssignStatus.Ok : EventAdminAssignStatus.NotFound' in _ga and 'Max = 200' in _ga and 'MapGet(' in _ga and 'MapPost' not in _ga
assert 'window.SemGlobalAuditView' in admin_view and "'#/admin/history'" in admin_view and 'innerHTML' not in admin_view.split('window.SemGlobalAuditView')[1]
_auth_js = (web/'ProductUI/authentication.js').read_text()
assert "'#/admin/history'" in _auth_js and 'SemGlobalAuditView.render' in _auth_js
_ah = (web/'Runtime/ApprovalHistoryReader.cs').read_text()
assert _ah.count('MapGet(') == 2 and 'MapPost' not in _ah and 'AuthorizeAsync' in _ah and 'ApprovalRecords' in _ah and 'Email' not in _ah.replace('メール', '') and 'Detail' not in _ah.split('class ApprovalHistoryEndpoints')[1].split('MapSemApprovalHistory')[0]
assert "'/api/ui/admin/audit/{id}'".replace("'", '"') in _ga and _ga.count('MapGet(') == 2 and 'AuditState.Parse' in _ga and 'BeforeState' in _ga
assert 'ApprovalRecordWriter.Add' in (web/'Runtime/AccountDeletionService.cs').read_text() and 'ApprovalRecordWriter.Add' in (web/'Runtime/AccountRecoveryService.cs').read_text() and 'ApprovalRecordWriter.Add' in (web/'Runtime/InvitationIssueService.cs').read_text() and 'ApprovalRecordWriter.Add' in (web/'Runtime/EventEntryService.SelfRelease.cs').read_text()  # 4種の判断が承認履歴を同じコミットで残す
assert 'ApprovalRecords' in (root/'src/Sem.Hosting/AccountErasure.cs').read_text() and 'Forbidden' in (web/'Runtime/AuditState.cs').read_text()  # 申請者の削除で理由を消す・状態データは秘密の項目名を拒否する
print('全体の監査履歴: 読取専用API・全体管理者のみ・表示はtextContentだけ。操作履歴の詳細・承認履歴は読取だけ。')

# 対象に束縛するパスキー再認証（T57 PR③a）：Sem.Authentication に閉じ、標準Identityの境界（IPasskeyReauthentication）を使う。保存は EmailTickets（接頭辞 arq:）でmigrationなし。
_bound = (root/'src/Sem.Authentication/BoundActionReauthentication.cs').read_text()
assert 'IPasskeyReauthentication' in _bound and 'PasskeySignInAsync' not in _bound.replace('<c>PasskeySignInAsync</c>', '') and 'verified.UserVerified' in _bound and 'verified.UserId == s.UserId' in _bound  # 暗号検証は標準Identity・UV必須・本人一致
assert 'BeginTransaction(deferred: false)' in _bound and 'ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true)' in _bound and '!t.Used && t.Expires > now' in _bound  # 発行はIMMEDIATE・消費は条件付きUPDATE（一度だけ）
assert 'TicketPrefix = "arq:"' in _bound and 'JsonSerializer.Serialize(new[] { purpose, sessionHash, binding, challenge })' in _bound and 'EventRollbackPurpose = "event-rollback"' in _bound  # 束縛ハッシュ（JSON配列）・用途は固定語だけ
assert 'ILogger' not in _bound and 'Console.' not in _bound and 'db.Audits' not in _bound  # 秘密値を出さない・監査は書かない
assert 'AddScoped<BoundActionReauthentication>' in pipeline and 'AddOptions<BoundActionReauthenticationOptions>' in pipeline
for source in (root/'src').rglob('*.cs'):
    text = source.read_text()
    assert 'BoundActionReauthentication' not in text or '/Sem.Authentication/' in str(source) or str(source).endswith(('/Sem.Web/Runtime/EventSnapshotService.cs', '/Sem.Web/Runtime/MailTemplateEditService.cs', '/Sem.Web/Runtime/MailTemplateEditEndpoints.cs', '/Sem.Web/Runtime/ServiceRestoreService.cs')), source  # 呼ぶのは EventSnapshotService・サービス全体の復旧（ServiceRestoreService）と、リンクつき認証メールの文面の保存（MailTemplateEditService・Endpoints）だけ
    assert '"arq:"' not in text or str(source).endswith('/Sem.Authentication/BoundActionReauthentication.cs'), source  # arq: の行を書くのはこのクラスだけ
print('束縛つき再認証: Sem.Authenticationに閉じ・標準Identity・UV必須・条件付きUPDATEで一度だけ・ハッシュだけ保存。')
# T71 PR③b：既存の通知の本文。復号は登録サービスの1か所（ワーカーに Unprotect・用途名・IDataProtector を置かない）・本文は固定の種類別文だけ・失敗は本文なしで送る・送信後に配列を消す・使い回さない。
_wc=_strip(web/'Runtime/Delivery/NotificationWorker.Content.cs'); _w0=_strip(web/'Runtime/Delivery/NotificationWorker.cs'); _w1=_strip(web/'Runtime/Delivery/NotificationWorker.Scheduled.cs')
assert all(w not in (_wc+_w0+_w1+_strip(web/'Runtime/Delivery/NotificationWorker.Start.cs')) for w in ('.Unprotect(','ProtectorPurpose','IDataProtector ','CreateProtector'))
assert 'PushDeviceService.OpenProtected(' in _wc and 'PushMessageContent.ForKind(' in _wc and 'catch (Exception)' in _wc and 'PushPayloadEncryption.IsSupported' in _wc and 'SealedKeys(redacted)' in _wc and 'ZeroMemory(content.Plaintext)' in _wc and 'static PushContent? BuildContent' in _wc
assert _w0.count('BuildContent(')==1 and _w1.count('BuildContent(')==1 and _w0.count('finally { Wipe(content); }')==1 and _w1.count('finally { Wipe(content); }')==1 and _w0.count('sender.SendAsync(')==1 and _w1.count('sender.SendAsync(')==1  # 送信1回ごとに本文を作り、必ず消す
print('既存の通知の本文: 復号は登録サービスだけ・固定の種類別文・失敗は本文なし・送信後に消去。')
# 一般配布向けの導入例（docs/runtime/DISTRIBUTION-SETUP.ja.md）：例のcomposeが使うSEM_*は実在する名前だけで、秘密値・特定ホストを含まない。
_dist=root/'deploy/examples'
_known=set(re.findall(r'SEM_[A-Z_]+',''.join(f.read_text() for f in (root/'src').rglob('*.cs'))))
for _name in ('compose.direct-tls.yaml','compose.trusted-proxy.yaml'):
    _t=(_dist/_name).read_text()
    assert all(v in _known for v in re.findall(r'\b(SEM_[A-Z_]+):',_t)),_name
    assert 'SEM_MAIL_' not in re.sub(r'#.*','',_t) and not re.search(r'(?i)(password|secret|token)\s*:',_t),_name
    assert not re.search(r'(?i)dxp|nas|npm|raub\.jp(?!/sem)',re.sub(r'ghcr\.io/jp-raub/sem','',_t)),_name
    assert 'SEM_APPLICATION_MODE: authenticated' in _t and '@sha256:<digest>' in _t,_name
_direct=(_dist/'compose.direct-tls.yaml').read_text(); _proxy=(_dist/'compose.trusted-proxy.yaml').read_text()
assert 'Kestrel__Certificates__Default__KeyPath' in _direct and not re.search(r'^\s*SEM_AUTH_TRUSTED_PROXIES:',_direct,re.M)
assert re.search(r'^\s*SEM_AUTH_TRUSTED_PROXIES: 172\.30\.0\.0/24',_proxy,re.M) and 'subnet: 172.30.0.0/24' in _proxy and not re.search(r'^\s*ports:',_proxy,re.M)
assert all(re.search(r'^\s*SEM_BACKUP_DIRECTORY: /backup$',t,re.M) and 'sem-backup:/backup' in t for t in (_direct,_proxy))
assert (root/'docs/runtime/DISTRIBUTION-SETUP.ja.md').exists()
print('配布向けの導入例: 実在する環境変数だけ・秘密値と特定ホストなし・直接TLSは信頼プロキシなし・プロキシ版は非公開ポート。')
# 項目ごとの横幅の統一：製品の画面は描画範囲いっぱいに広げ、スマホ幅でも枠のnavを隠さない（固定mockの nav{display:none} を製品側で上書き）。
assert 'main#app .preview-page.my-account,main#app #mail-settings.preview-page,main#app #mail-templates.preview-page,main#app .preview-page:has(#admin-accounts-slot){max-width:none}' in adapter and 'main#app #mail-settings .form-grid{grid-template-columns:minmax(0,1fr)}' in adapter and 'main#app nav.panel{display:block;width:auto}' in adapter
assert 'max-width:320px' not in (web/'ProductUI/event-view.js').read_text()
assert 'SEM_FOCUSED_WIDTH' in (root/'scripts/product-authentication-browser.cjs').read_text() and (root/'scripts/width-browser.cjs').exists()
print('横幅の統一: 枠・入力欄は描画範囲いっぱい・スマホ幅でもサービス管理の項目が見える。')

# 操作履歴の名前付け：Audits へ生SQLで書く行は、操作の名前を文字列リテラルで直書きせず、定数（AuditAction）かパラメーターで渡す。
# 直書きは、操作履歴の名前の対応表を検査する反射の検査（GlobalAuditChecks）が拾えず、「その他の操作」と表示される原因になった（MigrationApplied・BackupRestored）。
for _p in (root/'src').rglob('*.cs'):
    if 'Migrations' in _p.parts: continue
    for _m in re.finditer(r'INSERT\s+INTO\s+(?:main\.)?"?Audits"?\s*\([^)]*\)\s*VALUES\s*\(([^)]*)\)',_p.read_text(encoding='utf-8')):
        assert not re.search(r"'[A-Z][A-Za-z]+'",_m.group(1)),(_p.name,'Auditsへ生SQLで書く操作の名前を直書きしない（定数AuditActionをパラメーターで渡す）')
print('操作履歴の名前付け: Auditsへ生SQLで書く操作の名前は定数で渡し、名前の対応表の検査から漏れない。')

# ---- 入れ子の<form>と、保存されない追加（V32・V34で自動検査をすり抜けた2種類の不具合の再発防止）----
# (1) ダイアログの本文（#dialog-body）は外側の <form id="modal-form"> の中にある。本文のHTMLへ<form>を書くと構文解析で捨てられ、
#     送信ボタンが外側のフォームを送信して画面が閉じるだけになる（要確認通知の回答欄、770）。製品のJSに書く <form> は、
#     ダイアログの外（ページ・タブ・自前の<dialog>）に置くものだけを、次の一覧に固定する。増やすときは、ダイアログ本文に入らないことを確かめてから足す。
_forms=set()
for _p in sorted((web/'ProductUI').glob('*.js')):
    for _m in re.finditer(r"<form\b[^>]*?(?:id=\"([\w-]+)\"|method=\"(dialog)\")",_p.read_text(encoding='utf-8')):
        _forms.add((_p.name,_m.group(1) or 'method=dialog'))
    for _m in re.finditer(r"el\('form',\s*\{\s*id:\s*'([\w-]+)'",_p.read_text(encoding='utf-8')):
        _forms.add((_p.name,_m.group(1)))
    for _m in re.finditer(r"el\('form',\{id:'([\w-]+)'",_p.read_text(encoding='utf-8')):
        _forms.add((_p.name,_m.group(1)))
    for _m in re.finditer(r"createElement\('form'\)",_p.read_text(encoding='utf-8')):
        _forms.add((_p.name,'createElement'))
_known_forms={('admin-users-view.js','delivery-filter'),('appearance-view.js','method=dialog'),('authentication.js','login-form'),('event-view.js','method=dialog'),('event-view.js','audit-period'),('event-view.js','pm-search-form'),('registration-view.js','register-form'),('account-view.js','deletion-form'),('account-view.js','recovery-form'),('mail-settings-view.js','mail-form'),('mail-template-view.js','mt-form'),('mail-template-view.js','mt-common-form')}
assert _forms<=_known_forms, sorted(_forms-_known_forms)
_msg=(web/'ProductUI/authentication.js').read_text(encoding='utf-8')
assert '<form id="message-answers"' not in _msg and '<div id="message-answers"' in _msg
print('入れ子のform: 製品のJSの<form>は、ダイアログ本文の外に置くものだけ（要確認通知の回答欄は<div>）。')

# (2) 「送信待ち・受信箱などを db へ追加するだけの補助」を呼んだら、同じ操作の中で SaveChangesAsync（または自前で保存する InboxNotifications／
#     NoticeDeliveryPlanner）が最後に来ること。最後の追加のあとに保存が無いと、メールの送信待ちが捨てられる（観覧・取り消し申請の受付メール、771）。
_add_helpers=re.compile(r'RegistrationMailItems\.AddAsync\(|BusinessMailOutbox\.AddAsync\(|EventChangeNotices\.RecordAsync\(|ApprovalRecordWriter\.Add\(|CheckinItemService\.CopyPresetAsync\(|NoticeQuestionService\.SnapshotAsync\(|RegistrationNotices\.AddSimpleAsync\(|\bdb\.\w+\.(?:Add|AddRange)\(')
_save=re.compile(r'SaveChanges|InboxNotifications\.AddAsync\(|NoticeDeliveryPlanner\.AdmitAsync\(')
_method=re.compile(r'^\s{4,8}(?:public|internal|private|protected)\s[^;={]*?\b(\w+)\s*(?:<[^>]*>)?\s*\(([^)]*)\)\s*(?:where[^{]*)?\n?\s*\{',re.M)
# 追加だけで保存しない補助そのもの（呼び出し側が保存する）
_helpers_own={'CopyPresetAsync','SnapshotAsync','Add','RecordAsync','AddAsync','AddSimpleAsync'}
for _p in sorted((root/'src').rglob('*.cs')):
    if {'Migrations','bin','obj'}&set(_p.parts): continue
    _t=_p.read_text(encoding='utf-8')
    for _m in _method.finditer(_t):
        _i=_m.end();_d=1;_j=_i
        while _d and _j<len(_t):
            _c=_t[_j];_d+=(_c=='{')-(_c=='}');_j+=1
        _b=_t[_i:_j]
        _a=[x.start() for x in _add_helpers.finditer(_b)];_s=[x.start() for x in _save.finditer(_b)]
        if _a and (not _s or max(_a)>max(_s)):
            assert _m.group(1) in _helpers_own,(_p.name,_m.group(1),'追加のあとに保存が無い（SaveChangesAsync を足す）')
print('保存されない追加: 送信待ち・受信箱などの追加のあとに、必ず保存が来る（追加だけの補助は呼び出し側で保存）。')

# (3) 文字だけを受け取る部品（event-view.js の rqEl／その別名 el、admin-users-view.js 冒頭側の el）へ、要素・配列・展開（...）・4つ目以降の引数を渡さない。
#     3つ目は textContent へ入るので要素は「[object HTMLSpanElement]」になるか捨てられ、4つ目以降は黙って無視される（送信履歴の「回答を見る」ボタンが出ない不具合、773）。
def _split_args(s,i):
    args=[];d=0;cur=i;k=i;q=None
    while k<len(s):
        c=s[k]
        if q:
            if c=='\\': k+=2;continue
            if c==q: q=None
            elif q=='`' and c=='$' and s[k+1:k+2]=='{':
                dd=1;k+=2
                while dd and k<len(s):
                    dd+=(s[k]=='{')-(s[k]=='}');k+=1
                continue
        else:
            if c in '\'"`': q=c
            elif c in '([{': d+=1
            elif c in ')]}':
                if d==0: args.append(s[cur:k]);return args
                d-=1
            elif c==',' and d==0: args.append(s[cur:k]);cur=k+1
        k+=1
    return args
def _text_only_misuse(path,names,lo=0,hi=10**9):
    s=(web/'ProductUI'/path).read_text(encoding='utf-8');bad=[]
    for m in re.finditer(r'(?<![\w.$])(%s)\('%'|'.join(names),s):
        line=s[:m.start()].count('\n')+1
        if not lo<=line<=hi: continue
        a=_split_args(s,m.end())
        if len(a)>3 or (len(a)==3 and re.match(r'\s*(el|rqEl|document\.createElement)\(|\s*\[',a[2]) or (len(a)>=3 and a[2].strip().startswith('...'))): bad.append(line)
    return bad
assert not _text_only_misuse('event-view.js',['el','rqEl']),_text_only_misuse('event-view.js',['el','rqEl'])
_au=(web/'ProductUI/admin-users-view.js').read_text(encoding='utf-8').split('\n')
_end=next(i for i,l in enumerate(_au) if i>1338 and l.startswith(' const el=(tag,props={},...kids)'))+1
assert not _text_only_misuse('admin-users-view.js',['el'],1338,_end),_text_only_misuse('admin-users-view.js',['el'],1338,_end)
print('文字だけの部品: rqEl・文字専用のelへ要素・4つ目以降の引数を渡していない。')
