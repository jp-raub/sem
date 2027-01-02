#!/usr/bin/env python3
"""保全モデルの由来と、明示モードでのみ接続する段階境界を検証する。"""
import hashlib
import json
import pathlib
import re
import subprocess
import sys

root = pathlib.Path(__file__).resolve().parents[1]
storage = root / 'src/Sem.Storage'
v = json.loads((storage / 'model-provenance.json').read_text())
assert v['commit'] == '812b2784212e9015ecbbce31280e48cb0bc65e84'
expected = {'model-provenance.json', 'Sem.Storage.csproj'}
models = []
for entry in v['entries']:
    path = entry['output']
    assert pathlib.PurePosixPath(path).parts[0] == 'Models'
    assert hashlib.sha256((storage / path).read_bytes()).hexdigest() == entry['outputSha256'], path
    expected.add(path)
    models += entry['models']
assert len(models) == len(set(models)) == 110
for entry in v['unchangedFiles']:
    assert entry['path'] == entry['source']
    assert hashlib.sha256((storage / entry['path']).read_bytes()).hexdigest() == entry['sha256'], entry['path']
    expected.add(entry['path'])
assert len(v["unchangedFiles"]) == 179
actual = {str(p.relative_to(storage)) for p in storage.rglob('*') if p.is_file() and not {'bin', 'obj'}.intersection(p.relative_to(storage).parts)}
assert expected == actual, (expected - actual, actual - expected)
ids = sorted(re.findall(r'\[Migration\("([^"]+)"\)\]', '\n'.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*.cs'))))
assert ids == v['migrationIds'] and len(ids) == 87
# 並びの位置ではなく名前で引く（複数のPRが同時にmigrationを足しても、検査の添字がずれて衝突しない）。
def mid(name):
    found = [i for i in ids if i.endswith('_' + name)]
    assert len(found) == 1, name
    return found[0]
assert ids[0] == '20261012082319_ExternalTestBaseline'
# 通知設定拡張：差分記録・新表・新列・CHECK・既定値（既存行は90／On／NULL）
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddNotificationPreferences')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] in ids
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddNotificationPreferences.cs'))
for needle in ['"UserNotificationPreferences"', 'defaultValue: 90', 'defaultValue: "On"', 'name: "ForceReason"', 'maxLength: 200',
               'CK_ServiceSettings_DeliveryRetentionDays', '>= -1', "IN ('Off','On','Forced')",
               'CK_ManualNotificationOperation_ForceReason', 'CK_UserNotificationPreference_Version', 'CK_UserNotificationPreference_Flags',
               'ReferentialAction.Restrict']:
    assert needle in mig, needle
assert 'AspNetUserPasskeys' not in mig and 'DropTable(\n                name: "AspNet' not in mig
# 監査の変更内容列（N04の第1段階）：列追加のみ（既存行はNULL）。書込みは後続PRで1サービスずつ
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddAuditDetail')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] in ids and mid('AddAuditDetail') == change[0]['migration']  # 後続のmigrationが11件（AddBackupSchedule・AddProxyAnswersNotificationKind・AddEventSelfReleaseSetting・AddMailSettings・AddDailyDigestHour・AddNotificationSettings・AddNotificationMailDelivery・AddEventRollbackOperations・AddEventRollbackMails・AddMailTemplates・AddManualNotificationMail）
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddAuditDetail.cs'))
for needle in ['name: "Detail"', 'table: "Audits"', 'maxLength: 1000', 'nullable: true', 'CK_Audit_Detail', 'IS NULL OR length(\\"Detail\\") BETWEEN 1 AND 1000']:
    assert needle in mig, needle
assert 'DropTable' not in mig.split('protected override void Down')[0] and 'AspNetUserPasskeys' not in mig and 'defaultValue' not in mig and 'UpdateData' not in mig and 'Sql(' not in mig
# バックアップ時刻設定の表（設計書4章・PR3）：表の追加のみ（既存の表・列・行は変更しない。行は作らない）
assert mid('AddBackupSchedule').endswith('_AddBackupSchedule')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddBackupSchedule')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddBackupSchedule')
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddBackupSchedule.cs'))
up = mig.split('protected override void Down')[0]
for needle in ['name: "BackupSchedules"', 'CK_BackupSchedule_Id', 'CK_BackupSchedule_Time', 'BETWEEN 0 AND 1439', 'CK_BackupSchedule_Version', 'ReferentialAction.Restrict', 'principalTable: "AspNetUsers"']:
    assert needle in up, needle
assert up.count('CreateTable') == 1 and 'AddColumn' not in up and 'DropTable' not in up and 'AlterColumn' not in up and 'InsertData' not in up and 'UpdateData' not in up and 'Sql(' not in up and 'AspNetUserPasskeys' not in up
# 代理の回答更新の通知種別（代理登録の設計書 PR④）：BusinessNotifications.Kind のCHECKに Answers を足すだけ。プロバイダー共通の Drop／AddCheckConstraint で書き、SQLite固有の生SQLを足さない。
assert mid('AddProxyAnswersNotificationKind').endswith('_AddProxyAnswersNotificationKind')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddProxyAnswersNotificationKind')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddProxyAnswersNotificationKind') and change[0]['changedModelFiles'] == ['Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddProxyAnswersNotificationKind.cs'))
up, down = mig.split('protected override void Down')
for needle in ['DropCheckConstraint(', 'AddCheckConstraint(', 'name: "CK_BusinessNotifications_Kind"', 'table: "BusinessNotifications"', "IN ('Register','Release','Answers')"]:
    assert needle in up, needle
assert up.count('CheckConstraint(') == 2 and "IN ('Register','Release')\"" not in up and "IN ('Register','Release')\"" in down
for banned in ['CreateTable', 'DropTable', 'AddColumn', 'DropColumn', 'AlterColumn', 'RenameColumn', 'CreateIndex', 'DropIndex', 'InsertData', 'UpdateData', 'DeleteData', 'Sql(', 'PRAGMA', 'AspNetUserPasskeys']:
    assert banned not in up, banned
ctx = (storage / 'Data/ApplicationDbContext.cs').read_text()
assert ctx.count('CK_BusinessNotifications_Kind') == 1 and "t.HasCheckConstraint(\"CK_BusinessNotifications_Kind\",\"\\\"Kind\\\" IN ('Register','Release','Answers')\");" in ctx
assert "\"Kind\\\" IN ('Register','Spectate','Answers','Release','RemoveSpectator')" in ctx  # 操作記録側の Kind は不変（Answers は既にある）
# 本人による登録の取り消しのイベントごとの許可設定（オーナー決定・PR #355）：SessionEvents へ bool 列を足すだけ（既定0＝許可しない。既存行も0）。
# ALTER TABLE ADD COLUMN だけで表の作り直し（CHECK追加・列変更）をしない。製品側は列の値だけを読み書きする。
assert mid('AddEventSelfReleaseSetting').endswith('_AddEventSelfReleaseSetting')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddEventSelfReleaseSetting')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddEventSelfReleaseSetting') and change[0]['changedModelFiles'] == ['Models/Core/CoreModels.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddEventSelfReleaseSetting.cs'))
up, down = mig.split('protected override void Down')
for needle in ['AddColumn<bool>(', 'name: "SelfReleaseAllowed"', 'table: "SessionEvents"', 'type: "INTEGER"', 'nullable: false', 'defaultValue: false']:
    assert needle in up, needle
assert up.count('AddColumn') == 1 and 'DropColumn(' in down and 'name: "SelfReleaseAllowed"' in down
for banned in ['CreateTable', 'DropTable', 'DropColumn', 'AlterColumn', 'RenameColumn', 'CreateIndex', 'DropIndex', 'CheckConstraint', 'InsertData', 'UpdateData', 'DeleteData', 'Sql(', 'PRAGMA', 'AspNetUserPasskeys', 'defaultValue: true']:
    assert banned not in up, banned
core = (storage / 'Models/Core/CoreModels.cs').read_text()
assert core.count('public bool SelfReleaseAllowed { get; set; }') == 1 and 'SelfReleaseAllowed { get; set; } = true' not in core
assert 'SelfReleaseAllowed' not in (storage / 'Data/ApplicationDbContext.cs').read_text()  # 既定値は列の既定（0）とCLRの既定（false）だけ。HasDefaultValue は使わない
# メール設定のWeb UI化（MAIL-SETTINGS-WEB-DESIGN 3.2・10章①）：表 MailSettingsRevisions・MailSettingsState の追加のみ（既存の表・列・行は変更しない。行は作らない）。
# 秘密（SMTPパスワード）は保護済みのBLOB列だけで、平文の列を持たない。②（送信器の動的化）で読むのは ConfiguredEmailSender だけ（書かない）。
assert mid('AddMailSettings').endswith('_AddMailSettings')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddMailSettings')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddMailSettings') and change[0]['changedModelFiles'] == ['Models/Core/CoreModels.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddMailSettings.cs'))
up, down = mig.split('protected override void Down')
for needle in ['name: "MailSettingsRevisions"', 'name: "MailSettingsState"', 'ProtectedPassword = table.Column<byte[]>(type: "BLOB", nullable: true)',
               'CK_MailSettingsRevision_Password', "typeof(\\\"ProtectedPassword\\\") = 'blob'", "X'09F0C9F0'", 'CK_MailSettingsRevision_Credentials',
               'CK_MailSettingsRevision_Port', '\\"Port\\" IN (587,465,2525)', 'CK_MailSettingsRevision_Security', 'CK_MailSettingsRevision_State',
               "IN ('Draft','Verified','Superseded')", 'CK_MailSettingsRevision_Verified', 'CK_MailSettingsState_Id', 'CK_MailSettingsState_Epoch', 'CK_MailSettingsState_Revisions',
               'principalTable: "MailSettingsRevisions"', 'principalTable: "AspNetUsers"', 'ReferentialAction.Restrict']:
    assert needle in up, needle
assert up.count('CreateTable') == 2 and up.count('CreateIndex') == 5 and 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up
assert not re.search(r'\b(Password|Secret|Smtp\w*Key)\s*=\s*table\.Column<string>', up)  # 秘密の平文列が無い
for banned in ['DropTable', 'AddColumn', 'DropColumn', 'AlterColumn', 'RenameColumn', 'DropIndex', 'AddCheckConstraint', 'DropCheckConstraint', 'InsertData', 'UpdateData', 'DeleteData', 'Sql(', 'PRAGMA', 'AspNetUserPasskeys', 'name: "AspNet']:
    assert banned not in up, banned
assert down.count('DropTable(') == 2 and 'AspNet' not in down
core = (storage / 'Models/Core/CoreModels.cs').read_text()
assert core.count('public byte[]? ProtectedPassword { get; set; }') == 1 and 'public string? Password' not in core and 'public string Password' not in core
for path in ['src/Sem.Authentication/Mail/MailSecurity.cs', 'src/Sem.Authentication/Mail/MailServiceCollectionExtensions.cs', 'src/Sem.Authentication/Mail/SmtpEmailSender.cs']:
    assert 'MailSettingsRevision' not in (root / path).read_text() and 'MailSettingsState' not in (root / path).read_text(), path  # 環境変数の設定・SMTP送信・DIは表を直接読まない（②の接続は ConfiguredEmailSender.cs だけ）
_cfg = (root / 'src/Sem.Authentication/Mail/ConfiguredEmailSender.cs').read_text()
assert 'MailSettingsStates.AsNoTracking()' in _cfg and 'MailSettingsRevisions.AsNoTracking()' in _cfg and all(w not in _cfg for w in ['SaveChanges', 'ExecuteUpdate', 'ExecuteDelete', '.Add(', 'ExecuteSql'])  # 読取のみ
# 通知のメール／Push独立有効化と既定値（T64-1・docs/runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md）：表 UserEventNotificationDefaults・EventNotificationSettings の追加のみ（既存の表・列・行は変更しない。行は作らない）。
# 既定値（Push＝開催ON・準備ON・開始OFF／メール＝すべてOFF）は表のDEFAULTではなくコード（NotificationDefaults）の1か所だけに置く。削除はRestrictだけ（Cascade／SetNullなし）。
assert mid('AddNotificationSettings').endswith('_AddNotificationSettings')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddNotificationSettings')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddNotificationSettings') and change[0]['changedModelFiles'] == ['Models/Core/PartStartPreferences.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddNotificationSettings.cs'))
up, down = mig.split('protected override void Down')
for needle in ['name: "UserEventNotificationDefaults"', 'name: "EventNotificationSettings"', 'CK_UserEventNotificationDefault_Version', 'CK_UserEventNotificationDefault_Flags',
               'CK_EventNotificationSetting_Version', 'CK_EventNotificationSetting_Flags', 'CK_EventNotificationSetting_Copied', 'CopiedFromDefaultAt = table.Column<long>(type: "INTEGER", nullable: true)',
               'principalTable: "AspNetUsers"', 'principalTable: "SessionEvents"', 'ReferentialAction.Restrict', 'name: "IX_EventNotificationSettings_UserId"']:
    assert needle in up, needle
assert up.count('CreateTable') == 2 and up.count('CreateIndex') == 1 and 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up and 'defaultValue' not in up
for banned in ['DropTable', 'AddColumn', 'DropColumn', 'AlterColumn', 'RenameColumn', 'DropIndex', 'AddCheckConstraint', 'DropCheckConstraint', 'InsertData', 'UpdateData', 'DeleteData', 'Sql(', 'PRAGMA', 'AspNetUserPasskeys', 'name: "AspNet']:
    assert banned not in up, banned
assert down.count('DropTable(') == 2 and 'AspNet' not in down
_ctx = (storage / 'Data/ApplicationDbContext.cs').read_text()
assert 'HasDefaultValue' not in _ctx[_ctx.index('UserEventNotificationDefault>().HasKey'):_ctx.index('b.Entity<NotificationScheduleState>().HasKey')].replace('.HasMaxLength(8).HasDefaultValue("PerSong")', '')  # 既定値はコードの1か所（表のDEFAULTにしない）
_nd = (root / 'src/Sem.Web/Runtime/NotificationSettingsService.cs').read_text()
assert _nd.count('public static class NotificationDefaults') == 1 and 'PushOpening: true, PushPreparation: true, PushPartStart: false, MailOpening: false, MailPreparation: false, MailPartStart: false' in _nd  # 既定値の置き場は1か所
# 開催・準備・開始のメール配信（T64-2・docs/runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md）：表 EventMailDeliveries の追加のみ（既存の表・列・行は変更しない。行は作らない）。
# 宛先メール・本文は持たない（送信時点の確認済みアドレスへ送る）。重複送信は一意索引 EventId・EntryId・UserId で防ぐ。削除はRestrictだけ。
assert mid('AddNotificationMailDelivery').endswith('_AddNotificationMailDelivery')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddNotificationMailDelivery')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddNotificationMailDelivery') and change[0]['changedModelFiles'] == ['Models/Core/PartStartPreferences.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddNotificationMailDelivery.cs'))
up, down = mig.split('protected override void Down')
for needle in ['name: "EventMailDeliveries"', 'CK_EventMailDelivery_Status', 'CK_EventMailDelivery_Kind', 'CK_EventMailDelivery_Version', 'CK_EventMailDelivery_Claim', 'CK_EventMailDelivery_Sent',
               'principalTable: "AspNetUsers"', 'principalTable: "SessionEvents"', 'ReferentialAction.Restrict', 'name: "IX_EventMailDeliveries_EventId_EntryId_UserId"', 'unique: true', 'name: "IX_EventMailDeliveries_Status_Due"', 'name: "IX_EventMailDeliveries_UserId"']:
    assert needle in up, needle
assert up.count('CreateTable') == 1 and up.count('CreateIndex') == 3 and 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up and 'defaultValue' not in up
assert all(w not in up for w in ['Email', 'Body', 'Subject', 'Endpoint', 'Payload'])  # 宛先・本文・購読の情報を保存しない
for banned in ['DropTable', 'AddColumn', 'DropColumn', 'AlterColumn', 'RenameColumn', 'DropIndex', 'AddCheckConstraint', 'DropCheckConstraint', 'InsertData', 'UpdateData', 'DeleteData', 'Sql(', 'PRAGMA', 'AspNetUserPasskeys', 'name: "AspNet']:
    assert banned not in up, banned
assert down.count('DropTable(') == 1 and 'AspNet' not in down
assert '["EventMailDeliveries"] = Sent' in (root / 'src/Sem.Hosting/EventSnapshotCatalog.cs').read_text()  # 送信記録として戻さない表に分類する
assert "UPDATE EventMailDeliveries SET Status='Cancelled'" in (root / 'src/Sem.Hosting/BackupRestorer.cs').read_text()  # 復元後に未送信のメールを送らない
# イベント単位ロールバックの実行記録（T57 PR③b・docs/runtime/EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md 5章）：表 EventRollbackOperations・EventRollbackAffectedUsers の追加のみ（既存の表・列・行は変更しない。行は作らない）。
# このPRではどのコードも新表を読み書きしない（実行APIは③c）。削除はRestrictだけ。
assert mid('AddEventRollbackOperations').endswith('_AddEventRollbackOperations')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddEventRollbackOperations')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddEventRollbackOperations') and change[0]['changedModelFiles'] == ['Models/Core/CoreModels.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddEventRollbackOperations.cs'))
up, down = mig.split('protected override void Down')
for needle in ['name: "EventRollbackOperations"', 'name: "EventRollbackAffectedUsers"', 'CK_EventRollbackOperations_Id', 'CK_EventRollbackOperations_Hashes', 'CK_EventRollbackOperations_Snapshot', 'CK_EventRollbackOperations_Times',
               'CK_EventRollbackOperations_Reason', 'CK_EventRollbackOperations_Affected', 'CK_EventRollbackOperations_Notification', 'CK_EventRollbackOperations_Result', 'CK_EventRollbackAffectedUsers_Change',
               'CK_EventRollbackAffectedUsers_Status', 'CK_EventRollbackAffectedUsers_Hash', 'CK_EventRollbackAffectedUsers_Notice', "'auto','manual','prerb'", 'defaultValue: "Unconnected"', 'defaultValue: "Pending"',
               'principalTable: "AspNetUsers"', 'principalTable: "SessionEvents"', 'principalTable: "EventRollbackOperations"', 'ReferentialAction.Restrict',
               'name: "IX_EventRollbackOperations_EventId_AcceptedAt"', 'name: "IX_EventRollbackOperations_ActorId"', 'name: "IX_EventRollbackAffectedUsers_UserId"']:
    assert needle in up, needle
assert up.count('CreateTable') == 2 and up.count('CreateIndex') == 3 and 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up
for banned in ['DropTable', 'AddColumn', 'DropColumn', 'AlterColumn', 'RenameColumn', 'DropIndex', 'AddCheckConstraint', 'DropCheckConstraint', 'InsertData', 'UpdateData', 'DeleteData', 'Sql(', 'PRAGMA', 'AspNetUserPasskeys', 'name: "AspNet']:
    assert banned not in up, banned
assert down.count('DropTable(') == 2 and 'AspNet' not in down
_cat = (root / 'src/Sem.Hosting/EventSnapshotCatalog.cs').read_text()
assert '["EventRollbackOperations"] =' in _cat and '["EventRollbackAffectedUsers"] =' in _cat  # 戻さない表（操作記録）に分類する
# 新表を扱うコード（③c）：読むのは冪等の事前照合の EventSnapshotService.cs だけ（EFのAsNoTrackingの読取。Add／Remove／Update しない）。書くのは EventRollbackRunner.cs の生SQL（1トランザクション）だけ。
_allowed_readers = {'CoreModels.cs', 'ApplicationDbContext.cs', 'EventSnapshotService.cs'}
for _t in ('EventRollbackOperation', 'EventRollbackAffectedUser'):
    assert not [f for f in (root / 'src').rglob('*.cs') if 'Migrations' not in f.parts and f.name not in _allowed_readers and ('.' + _t) in f.read_text()], _t
_svc = (root / 'src/Sem.Web/Runtime/EventSnapshotService.cs').read_text()
assert 'db.EventRollbackOperations.AsNoTracking()' in _svc and not re.search(r'EventRollback(Operations|AffectedUsers)\.(Add|Remove|Update|AddRange|RemoveRange|Attach)', _svc) and 'EventRollbackAffectedUsers' not in _svc
_run = (root / 'src/Sem.Hosting/EventRollbackRunner.cs').read_text()
assert 'INSERT INTO main.\\"EventRollbackOperations\\"' in _run and 'INSERT INTO main.\\"EventRollbackAffectedUsers\\"' in _run and 'tx.Commit()' in _run and 'BeginTransaction(deferred: false)' in _run
# ロールバック後の参加登録変更の知らせのメール配信（T57 PR⑤・docs/runtime/EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md 8章）：表 EventRollbackMails の追加のみ（既存の表・列・行は変更しない。行は作らない）。
# 宛先メール・件名・本文・理由・操作者は持たない（送信時点の確認済みアドレスへ送る）。重複送信は一意索引 OperationId・UserId で防ぐ。削除はRestrictだけ。区分は manual（Q29=A）。
assert mid('AddEventRollbackMails').endswith('_AddEventRollbackMails')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddEventRollbackMails')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddEventRollbackMails') and change[0]['changedModelFiles'] == ['Models/Core/CoreModels.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddEventRollbackMails.cs'))
up, down = mig.split('protected override void Down')
for needle in ['name: "EventRollbackMails"', 'CK_EventRollbackMails_Id', 'CK_EventRollbackMails_Status', 'CK_EventRollbackMails_Attempts', 'CK_EventRollbackMails_Times', 'CK_EventRollbackMails_Claim', 'CK_EventRollbackMails_Sent',
               'principalTable: "AspNetUsers"', 'principalTable: "SessionEvents"', 'principalTable: "EventRollbackOperations"', 'ReferentialAction.Restrict', "IN ('Pending','Sending','Sent','Cancelled','Failed')",
               'name: "IX_EventRollbackMails_OperationId_UserId"', 'unique: true', 'name: "IX_EventRollbackMails_Status_Due"', 'name: "IX_EventRollbackMails_EventId"', 'name: "IX_EventRollbackMails_UserId"']:
    assert needle in up, needle
assert up.count('CreateTable') == 1 and up.count('CreateIndex') == 4 and 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up
for banned in ['DropTable', 'AddColumn', 'DropColumn', 'AlterColumn', 'RenameColumn', 'DropIndex', 'AddCheckConstraint', 'DropCheckConstraint', 'InsertData', 'UpdateData', 'DeleteData', 'Sql(', 'PRAGMA', 'AspNetUserPasskeys', 'name: "AspNet',
               'Email', 'Subject', 'Body', 'Reason', 'ActorId', 'Payload']:
    assert banned not in up, banned  # 宛先メール・件名・本文・理由・操作者・保護済みペイロードの列を持たない
assert down.count('DropTable(') == 1 and 'AspNet' not in down
assert '["EventRollbackMails"] = Sent' in _cat  # 送信記録として戻さない表に分類する
assert "UPDATE EventRollbackMails SET Status='Cancelled'" in (root / 'src/Sem.Hosting/BackupRestorer.cs').read_text()  # 復元後に未送信のメールを送らない
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddEventRollbackMails')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate')  # Q29=A：manual・autoCandidate なし
# メール文面テンプレートの保存表（T30 第3段 ③-1・docs/runtime/MAIL-TEMPLATE-STORAGE-DESIGN.ja.md 1章）：表の追加のみ。読み書きするコードは後続PR。
assert mid('AddMailTemplates').endswith('_AddMailTemplates')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddMailTemplates')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddMailTemplates') and change[0]['changedModelFiles'] == ['Models/Core/CoreModels.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddMailTemplates.cs'))
up, down = mig.split('protected override void Down')
for needle in ['name: "MailTemplates"', 'name: "MailTemplateSettings"', 'CK_MailTemplates_KindId', 'CK_MailTemplates_Content', 'CK_MailTemplates_Version', 'CK_MailTemplateSettings_Id',
               'CK_MailTemplateSettings_ServiceName', 'CK_MailTemplateSettings_Signature', 'CK_MailTemplateSettings_Version', 'defaultValue: "SEM"', 'defaultValue: ""',
               'principalTable: "AspNetUsers"', 'ReferentialAction.Restrict', 'name: "IX_MailTemplates_UpdatedBy"', 'name: "IX_MailTemplateSettings_UpdatedBy"']:
    assert needle in up, needle
assert up.count('CreateTable') == 2 and up.count('CreateIndex') == 2 and 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up
for banned in ['DropTable', 'AddColumn', 'DropColumn', 'AlterColumn', 'RenameColumn', 'DropIndex', 'AddCheckConstraint', 'DropCheckConstraint', 'InsertData', 'UpdateData', 'DeleteData', 'Sql(', 'PRAGMA', 'AspNetUserPasskeys', 'name: "AspNet']:
    assert banned not in up, banned
assert down.count('DropTable(') == 2 and 'AspNet' not in down
assert '["MailTemplates"] = Site' in _cat and '["MailTemplateSettings"] = Site' in _cat  # イベント単位スナップショットの対象外（サイト全体の設定）
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddMailTemplates')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate')  # Q29=A：manual・autoCandidate なし
# 任意通知のメール送付の保存モデル（T58 PR-1・docs/runtime/MANUAL-NOTIFICATION-MAIL-DESIGN.ja.md 3章・4.2。Q41=A）：新表2つの追加と UserNotificationPreferences.ManualMailOptedIn（既定0）の追加。読み書きするコードは後続PR。
# CHECK の置き換えを伴うため UserNotificationPreferences は作り直しになる（台帳の rebuildTables）。既存のロールバック・メール文面の検査（前の2ブロック）は ids[-k] を1つずらして保つ。
assert mid('AddManualNotificationMail').endswith('_AddManualNotificationMail')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddManualNotificationMail')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddManualNotificationMail') and change[0]['changedModelFiles'] == ['Models/Core/ManualNotifications.cs', 'Models/Core/PartStartPreferences.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddManualNotificationMail.cs'))
up, down = mig.split('protected override void Down')
for needle in ['name: "ManualNotificationMailAdmissions"', 'name: "ManualNotificationMailDeliveries"', 'CK_ManualMailAdmission_Operation', 'CK_ManualMailAdmission_Mode', 'CK_ManualMailAdmission_Time', "IN ('On','Forced')",
               'CK_ManualMailDelivery_Status', 'CK_ManualMailDelivery_Attempts', 'CK_ManualMailDelivery_Times', 'CK_ManualMailDelivery_Claim', 'CK_ManualMailDelivery_Sent', "IN ('Pending','Sending','Sent','Cancelled','Failed')",
               'principalTable: "ManualNotificationOperations"', 'principalTable: "ManualNotificationRecipients"', 'ReferentialAction.Restrict', 'name: "IX_ManualNotificationMailDeliveries_Status_Due"',
               'name: "ManualMailOptedIn"', 'table: "UserNotificationPreferences"', 'defaultValue: false', 'CK_UserNotificationPreference_Flags', '\\"ManualMailOptedIn\\" IN (0,1)']:
    assert needle in up, needle
assert up.count('CreateTable') == 2 and up.count('CreateIndex') == 1 and up.count('AddColumn') == 1 and 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up
for banned in ['DropTable', 'DropColumn', 'AlterColumn', 'RenameColumn', 'DropIndex', 'InsertData', 'UpdateData', 'DeleteData', 'Sql(', 'PRAGMA', 'AspNetUserPasskeys', 'name: "AspNet',
               'Email', 'Subject', 'Body', 'Reason', 'ActorId', 'Payload']:
    assert banned not in up, banned  # 宛先メール・件名・本文・理由・操作者・保護済みペイロードの列を持たない（CHECK の置き換えは UserNotificationPreferences の1つだけ）
assert up.count('DropCheckConstraint') == 1 and up.count('AddCheckConstraint') == 1  # 置き換えるのは CK_UserNotificationPreference_Flags だけ
assert down.count('DropTable(') == 2 and 'AspNet' not in down
assert '["ManualNotificationMailAdmissions"] = Sent' in _cat and '["ManualNotificationMailDeliveries"] = Sent' in _cat  # 送信記録として戻さない表に分類する
assert "UPDATE ManualNotificationMailDeliveries SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending')" in (root / 'src/Sem.Hosting/BackupRestorer.cs').read_text()  # 復元後に古い任意通知のメールを送らない
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddManualNotificationMail')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate') and _ledger_new[0]['rebuildTables'] == ['UserNotificationPreferences']  # Q29=A：manual・autoCandidate なし。作り直しを明示
# 新表を扱うコード（T58 PR-3）：モデル・DbContext・復元の取消・スナップショット分類に加え、受付（ManualMailPlanner。送信Txの中）・送信ワーカー（ManualMail。状態の更新）・保持日数削除（Retention）だけ。サービス・エンドポイント・他のワーカーは直接触れない。
_manual_mail_files = {'ManualNotifications.cs', 'ApplicationDbContext.cs', 'BackupRestorer.cs', 'EventSnapshotCatalog.cs', 'ManualMailPlanner.cs', 'NotificationWorker.ManualMail.cs', 'NotificationWorker.Retention.cs', 'DeliveryFailureService.cs'}
assert not [f.name for f in (root / 'src').rglob('*.cs') if 'Migrations' not in f.parts and f.name not in _manual_mail_files and ('ManualNotificationMailAdmission' in f.read_text() or 'ManualNotificationMailDeliver' in f.read_text())], 'ManualNotificationMail'
assert not [f.name for f in (root / 'src').rglob('*.cs') if 'Migrations' not in f.parts and f.name not in {'PartStartPreferences.cs', 'ApplicationDbContext.cs', 'NotificationPreferenceService.cs', 'NotificationReader.cs', 'NotificationPreferenceEndpoints.cs', 'ManualMailPlanner.cs', 'NotificationWorker.ManualMail.cs'} and 'ManualMailOptedIn' in f.read_text()], 'ManualMailOptedIn'  # 本人の受け取り設定の読取（NotificationReader）・保存（NotificationPreferenceService）・応答（NotificationPreferenceEndpoints）と、T58 PR-3 の受付（ManualMailPlanner）・送信直前の再確認（NotificationWorker.ManualMail）だけ
_mm = {n: (root / 'src/Sem.Web/Runtime/Delivery' / n).read_text() for n in ['ManualMailPlanner.cs', 'NotificationWorker.ManualMail.cs', 'ManualNotificationMailComposer.cs', 'NotificationWorker.Retention.cs']}
_mm_code = {n: ''.join(l for l in t.splitlines(True) if not l.strip().startswith('//')) for n, t in _mm.items()}
for n in ['ManualMailPlanner.cs', 'NotificationWorker.ManualMail.cs', 'ManualNotificationMailComposer.cs']:  # ログ・時計の直読・宛先メールの保存・Pushの受付／ロールバックの強制の入口に触れない
    assert all(w not in _mm_code[n] for w in ('ILogger', 'Console.', 'DateTime.Now', 'DateTime.UtcNow', 'DateTimeOffset.Now', 'DateTimeOffset.UtcNow', 'AdmitRollbackAsync', 'ManualNotificationPushActivation', 'EventRollbackMail', 'BusinessNotification', 'ProtectedPayload', 'mrb:')), n
assert 'Email =' not in _mm_code['ManualMailPlanner.cs'] and 'Recipient =' not in _mm_code['ManualMailPlanner.cs'] and 'Subject =' not in _mm_code['ManualMailPlanner.cs'] and 'Body =' not in _mm_code['ManualMailPlanner.cs']  # 配信行へ宛先・件名・本文を複製しない
assert 'if (!mail) return;' in _mm_code['ManualMailPlanner.cs'] and 'db.Set<UserNotificationPreference>().Any(p => p.UserId == u.Id && p.ManualMailOptedIn)' in _mm_code['ManualMailPlanner.cs'] and 'forced' not in _mm_code['ManualMailPlanner.cs'] and 'Mode = ModeOn' in _mm_code['ManualMailPlanner.cs'] and 'WindowSeconds = 24 * 3600' in _mm_code['ManualMailPlanner.cs']  # 受付：mail なしは何もしない・受け取り有効な人（強制は設定を見ない）・期限24時間
assert '"mno:"' in _mm_code['NotificationWorker.ManualMail.cs'] and 'p.ManualMailOptedIn' in _mm_code['NotificationWorker.ManualMail.cs'] and 'ActorMayForceAsync' not in _mm_code['NotificationWorker.ManualMail.cs'] and 'NotificationReader.IsVisible' in _mm_code['NotificationWorker.ManualMail.cs'] and 'Claim == claim' in _mm_code['NotificationWorker.ManualMail.cs']  # 送信直前：mno: だけ・受け取りの再確認・強制は管理者の権限を再確認・表示権限・claim 一致の行だけ確定
assert 'PurgeManualMailAsync' in _mm_code['NotificationWorker.Retention.cs'] and 'ManualMails(db).Where(d => MailDoneStates.Contains(d.Status) && d.Expires <= cutoff)' in _mm_code['NotificationWorker.Retention.cs']  # 保持日数削除は完了状態かつ期限超過だけ
for n in ['ManualMailPlanner.cs', 'NotificationWorker.ManualMail.cs', 'ManualNotificationMailComposer.cs']:  # PR-3 ではメールに強制が無い：Forced を作る経路・強制の再確認・強制の注記を持たない（強制のメールと Q44=A の適用は T59）
    assert 'Forced' not in _mm_code[n] and 'forced' not in _mm_code[n] and 'ModeForced' not in _mm_code[n] and 'ForcedNotice' not in _mm_code[n] and 'ForceReason' not in _mm_code[n], n
assert 'ManualMailPlanner.AdmitAsync(db, operationId, recipients, input.Mail, now, ct)' in (root / 'src/Sem.Web/Runtime/ManualNotificationService.cs').read_text()  # 強制かどうかを渡さない
assert 'Mail' not in ''.join(re.findall(r'ManualNotificationMail\w*', (root / 'src/Sem.Web/Runtime/ManualNotificationService.cs').read_text())) and 'ManualNotificationMail' not in (root / 'src/Sem.Web/Runtime/ManualNotificationEndpoints.cs').read_text()  # サービス・エンドポイントは配信表を直接触らない（Planner 経由）
# 新表（EventRollbackMails）を扱うコード：書くのは EventRollbackRunner.cs の生SQL（実行と同じトランザクションの SAVEPOINT の中）と、送信ワーカー（状態の更新・保持日数削除）だけ。ほかのコードは触れない。
_mail_writers = {'CoreModels.cs', 'ApplicationDbContext.cs', 'EventRollbackRunner.cs', 'NotificationWorker.RollbackMail.cs', 'NotificationWorker.Retention.cs', 'BackupRestorer.cs', 'EventSnapshotCatalog.cs', 'AccountRecoveryService.cs'}  # 復旧は付け替えの生SQLの表名だけ
assert not [f.name for f in (root / 'src').rglob('*.cs') if 'Migrations' not in f.parts and f.name not in _mail_writers and 'EventRollbackMail' in f.read_text() and not f.name.startswith('EventRollbackMailComposer') and f.name not in ('NotificationWorker.cs', 'DeliveryFailureService.cs')], 'EventRollbackMails'
assert 'INSERT INTO main.\\"EventRollbackMails\\"' in _run and 'SAVEPOINT rb_notice' in _run and 'ROLLBACK TO rb_notice' in _run
_nw = (root / 'src/Sem.Web/Runtime/Delivery/NotificationWorker.RollbackMail.cs').read_text()
assert all(w not in _nw for w in ['ManualPushOptedOut', 'UserNotificationPreference', 'EventNotificationSetting', 'ManualNotificationPushActivation'])  # 強制の知らせ：本人の設定・全体スイッチを見ない
_mc = (root / 'src/Sem.Web/Runtime/Delivery/EventRollbackMailComposer.cs').read_text()
assert 'OptOutNotice' in _mc and all(w not in _mc for w in ['Reason', 'ActorId', 'DisplayName', 'UserName'])  # 本文に理由・操作者名を入れない
# 強制Push（Q26=B）：全体スイッチ・Admission を見ないのは操作Idが mrb: の知らせだけ。任意通知の既存の受付（AdmitAsync）の規則は変えない。
_pl = (root / 'src/Sem.Web/Runtime/Delivery/ManualPushPlanner.cs').read_text()
assert 'AdmitRollbackAsync' in _pl and 'ManualNotificationPushActivation' not in _pl  # 旧・全体スイッチは読まない
# 強制Pushの判定は操作Idの接頭辞 mrb: だけ。AdmitRollbackAsync（internal）の呼び出し・mrb: の生成（OperationIdFor／OperationPrefix）・mrb: の直書きが現れてよい場所を、少数のファイルに縛る。
_src_cs = [(f.relative_to(root).as_posix(), f.read_text()) for f in (root / 'src').rglob('*.cs') if 'Migrations' not in f.parts]
_rb_allowed = {
    'AdmitRollbackAsync': {'src/Sem.Web/Runtime/Delivery/ManualPushPlanner.cs', 'src/Sem.Web/Runtime/EventRollbackNotice.cs'},  # 定義と、知らせを積む唯一の呼び出し
    'mrb:': {'src/Sem.Web/Runtime/EventRollbackNotice.cs', 'src/Sem.Web/Runtime/Delivery/ManualPushPlanner.cs', 'src/Sem.Web/Runtime/Delivery/NotificationWorker.cs', 'src/Sem.Web/Runtime/ManualNotificationService.cs'},  # 定義・コメント・履歴／回数からの除外・送信直前の判定
    'EventRollbackNotice.OperationIdFor': {'src/Sem.Web/Runtime/EventRollbackNotice.cs'},  # 知らせの操作Id（mrb:）を作れるのは知らせの作成だけ
    'OperationIdFor(': {'src/Sem.Web/Runtime/EventRollbackNotice.cs'},
}
for _word, _files in _rb_allowed.items():
    _found = {n for n, t in _src_cs if _word in t}
    assert _found <= _files, (_word, sorted(_found - _files))
_calls = [n for n, t in _src_cs if re.search(r'(?<!\bstatic async Task )\bAdmitRollbackAsync\(', t) and 'internal static async Task AdmitRollbackAsync(' not in t]
assert _calls == ['src/Sem.Web/Runtime/EventRollbackNotice.cs'], _calls  # 呼び出しは EventRollbackNotice.NotifyAsync だけ
assert (root / 'src/Sem.Web/Runtime/EventRollbackNotice.cs').read_text().count('AdmitRollbackAsync(db,') == 1
# 接頭辞（操作Id）の参照も、強制Pushの送信直前（NotificationWorker）・受付（ManualPushPlanner）・任意通知の履歴／回数からの除外（ManualNotificationService）だけ
assert {n for n, t in _src_cs if 'EventRollbackNotice.OperationPrefix' in t} == {'src/Sem.Web/Runtime/Delivery/NotificationWorker.cs', 'src/Sem.Web/Runtime/Delivery/ManualPushPlanner.cs', 'src/Sem.Web/Runtime/ManualNotificationService.cs'}
# migration分類台帳（自動適用の設計 2.4・PR①）：全件一致・hash一致・Up()の操作との整合・禁止操作の検出。実行時の挙動は変えない。
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import migration_class_lib as mcl
mcl.selftest()  # 禁止語を含む合成migrationで検査が失敗すること（負例）
ledger = json.loads(mcl.LEDGER.read_text())
errors = mcl.check_ledger(ids)
assert not errors, errors
sources = sorted(p.stem for p in (storage / 'Data/Migrations').glob('*.cs') if not p.name.endswith('.Designer.cs') and p.name != 'ApplicationDbContextModelSnapshot.cs')
assert sources == sorted(ids + ledger['unregisteredFiles']), set(sources) ^ set(ids + ledger['unregisteredFiles'])  # 台帳にも有効一覧にも無いmigrationファイルを許さない
policy_errors = mcl.check_policy(ledger['migrations'])  # 既存分は manual、以後の auto は検査が許す場合だけ（manual はいつでも可）
assert not policy_errors, policy_errors
frozen_ids = [i for i in ids if i <= mcl.FROZEN_MANUAL_LAST]
candidates = [e['id'] for e in ledger['migrations'] if e.get('autoCandidate') and e['id'] <= mcl.FROZEN_MANUAL_LAST]
assert candidates == frozen_ids[frozen_ids.index(next(i for i in frozen_ids if i.endswith('_AddNotificationPreferences'))):] and len(candidates) == 6  # 既存分の auto候補の記録（区分は変えない）
if any(e['class'] == 'auto' for e in ledger['migrations']):  # 適用前バックアップの保持が入るまで auto を登録させない
    assert mcl.mentions_call((root / 'src/Sem.Hosting/BackupRetention.cs').read_text(), 'ApplyPreMigrate'), 'auto の migration は適用前バックアップの保持の後に登録する'
assert mcl.LEDGER.relative_to(root).as_posix() == 'src/Sem.Hosting/migration-classes.json'
assert 'migration-classes' not in (root / 'src/Sem.Web/Program.cs').read_text()  # 起動経路は台帳を直接読まない（起動統合 PR③ も MigrationApplier の埋め込みの台帳だけを使う）
assert '<EmbeddedResource Include="migration-classes.json" LogicalName="Sem.Hosting.migration-classes.json" />' in (root / 'src/Sem.Hosting/Sem.Hosting.csproj').read_text()  # 実行時は埋め込みリソースとして MigrationApplier（PR②）が読む
assert 'MigrationLedger.LoadEmbedded()' in (root / 'src/Sem.Hosting/MigrationApplier.cs').read_text() and '"Sem.Hosting.migration-classes.json"' in (root / 'src/Sem.Hosting/MigrationApplier.cs').read_text()
# 独立した保存モデルは不変。製品参照は明示モードと起動保全の先でのみ使用する。
program=(root/'src/Sem.Web/Program.cs').read_text()
assert 'ProductSettings.Load(Environment.GetEnvironmentVariable)' in program
assert 'product is null ? null : await ProductStorage.OpenAsync(product)' in program
assert 'SqliteStorageInitializer.InitializeAsync' not in program
# 起動統合（PR③）：起動時に原DBへmigrationを当てるのは、台帳で未適用分が全て auto の場合の自動の経路（MigrationTrigger.Auto）だけ。
# Program.cs は判定と適用を MigrationStartup（Sem.Hosting）に任せ、適用コア・初期化器・Migrate を直接呼ばない。適用は作業コピー上（MigrationApplier）。
_startup = (root / 'src/Sem.Hosting/MigrationStartup.cs').read_text()
assert _startup.count('RunAsync(') == 1 and 'RunAsync(MigrationTrigger.Auto' in _startup and 'MigrationTrigger.Web' not in _startup and 'MigrationTrigger.Cli' not in _startup
assert all(w not in _startup for w in ('SqliteStorageInitializer', 'Migrate', 'EnsureCreated', 'ReadWriteCreate', 'LoadEmbedded'))
assert all(w not in program for w in ('MigrationApplier', 'MigrationTrigger', 'Migrate', 'EnsureCreated', 'LedgerOverride'))
assert program.index('MaintenanceHost.RunStartupAsync(') < program.index('product is null ? null : await ProductStorage.OpenAsync(product)')
# 初回設定のWeb化 PR①（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.1）：段階A（DBなし）は migration判定の前、段階B（管理者なし）は migration判定の後・ストレージを開く前。
# 判定は作成操作を持たない（初期化器は前提検査だけ）。PR③で、DB・鍵の作成は CLI と同じ初期化器の本実行1か所（CreateStorageAsync）だけを足し、
# 初期化待ちホストからは限定セッション必須の POST（FirstSetupStorage）経由でだけ呼ぶ。DBの直接作成・migration の直接適用は持たない。
_first = (root / 'src/Sem.Hosting/FirstSetupStartup.cs').read_text()
_first_host = (root / 'src/Sem.Web/Runtime/FirstSetupHost.cs').read_text()
assert program.index('firstSetup.PlanBeforeMigrationAsync()') < program.index('MaintenanceHost.RunStartupAsync(') < program.index('firstSetup.PlanAfterMigrationAsync()') < program.index('product is null ? null : await ProductStorage.OpenAsync(product)')
_first_storage = (root / 'src/Sem.Web/Runtime/FirstSetupStorage.cs').read_text()
assert 'checkOnly: true' in _first and 'checkOnly: false' in _first and _first.count('InitializeAsync(') == 2 and 'SqliteOpenMode.ReadOnly' in _first
assert _first.count('ProductStorageInitializer.InitializeAsync(product, InitHooks, checkOnly: false') == 1 and 'public async Task<StorageInitResult> CreateStorageAsync(' in _first
assert _first_storage.count('CreateStorageAsync(') == 1 and 'CreateStorageAsync' not in _first_host and 'InitializeAsync(' not in _first_storage + _first_host
assert all(w not in _first + _first_host + _first_storage for w in ('ReadWriteCreate', 'EnsureCreated', 'Migrate', 'SqliteStorageInitializer'))
# PR④（設計 3.2④⑤・3.4・5章）：特権アカウントの作成は CLI と同じ PrivilegedSetupOperator の1か所（CreateAdminAsync。製品と同じ OpenAsync で lease・検証・起動保全の後）だけ。
# 初期化待ちホスト（Sem.Web 側）は運用者の処理を直接持たず、限定セッション必須の POST（FirstSetupStorage）経由でだけ呼ぶ。作成後は同じプロセスで通常起動へ渡す（続きの段階Bの判定は HandedOff で関与しない）。
assert _first.count('new PrivilegedSetupOperator(') == 1 and _first.count('.IssueAsync(') == 2 and _first.index('ProductStorage.OpenAsync(product, ct)') < _first.index('new PrivilegedSetupOperator(')
assert 'public async Task<FirstSetupAdminResult> CreateAdminAsync(' in _first and '|| HandedOff) return' in _first
assert all(w not in _first_host + _first_storage for w in ('PrivilegedSetupOperator', 'IssueAsync', 'ProductStorage.OpenAsync'))
assert _first_storage.count('CreateAdminAsync(') == 1 and 'CreateAdminAsync' not in _first_host
assert _first_storage.index('async Task<Reply> ExecuteAdminAsync(') < _first_storage.index('startup.CreateAdminAsync(') < _first_storage.index('startup.TryHoldLease(FirstSetupStage.Admin)')
assert "await sessionPost(c, [\"operationId\", \"email\", \"displayName\", \"serviceName\"])" in _first_host and 'FirstSetupStartup.ValidAdminInput(' in _first_host
assert 'startup.HandedOff = true; error.WriteLine("SEM_SETUP_DONE");' in _first_host and 'await app.StopAsync();' in _first_host
# PR②（設計 4.1〜4.6）：POST はコードの照合と再発行（PR③で DB・鍵の作成、PR④で管理者の作成を足して4つ、メール先行 PR②で③の保存と確認を足して6つ）。コードは RandomNumberGenerator で生成し、照合は SHA-256＋定数時間比較だけ。
# 限定セッションの Cookie・CSRF は一時鍵（ディスクへ書かない）で保護し、製品の鍵（PersistKeysToFileSystem）を使わない。
_gate = (root / 'src/Sem.Web/Runtime/FirstSetupGate.cs').read_text()
assert _first_host.count('app.MapPost(') == 6 and 'app.MapPost(MailRoute' in _first_host and 'app.MapPost(MailVerifyRoute' in _first_host and 'app.MapPost(CodeRoute' in _first_host and 'app.MapPost(RenewRoute' in _first_host and 'app.MapPost(StorageRoute' in _first_host and 'app.MapPost(AdminRoute' in _first_host
# PR③（設計 3.3・4.4）：作成は限定セッション必須の境界（sessionPost）を通った後だけ。再試行は2回まで、lease は作成の間だけ手放す。
assert "await sessionPost(c, [\"operationId\"])" in _first_host and 'public const int RetryLimit = 2;' in _first_storage
assert _first_storage.index('held?.Dispose(); held = null;') < _first_storage.index('startup.CreateStorageAsync(') < _first_storage.index('startup.TryHoldLease(FirstSetupStage.Storage)')
assert 'UseEphemeralDataProtectionProvider()' in _first_host and 'PersistKeysToFileSystem' not in _first_host and 'TrustedProxyList.Apply(' in _first_host
assert 'RandomNumberGenerator.GetItems<char>(Alphabet, CodeLength)' in _gate and _gate.count('CryptographicOperations.FixedTimeEquals(') == 2 and 'SHA256.HashData(' in _gate
assert all(w not in _gate for w in ('SequenceEqual', 'string.Equals', 'new Random', 'Random.Shared', 'PrivilegedSetupOperator', 'Sqlite', 'File.'))
# 曲の開始通知の範囲の撤去（T66）：AddPartStartScope で足した列3つとCHECKを落とすだけ。区分は manual。作り直しは同表だけ。
assert mid('DropPartStartScope').endswith('_DropPartStartScope') and mid('AddPartStartScope').endswith('_AddPartStartScope')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_DropPartStartScope')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('DropPartStartScope') and change[0]['changedModelFiles'] == ['Models/Core/PartStartPreferences.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_DropPartStartScope.cs'))
up, down = mig.split('protected override void Down(', 1)
assert up.count('DropColumn(') == 3 and up.count('DropCheckConstraint(') == 1 and 'CreateTable(' not in up and 'DropTable(' not in up and 'AddColumn<' not in up and 'Sql(' not in up and 'AlterColumn' not in up
assert all('table: "EventNotificationSettings"' in b for b in up.split('migrationBuilder.')[1:])
assert down.count('AddColumn<') == 3 and down.count('AddCheckConstraint(') == 1
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_DropPartStartScope')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate') and _ledger_new[0]['rebuildTables'] == ['EventNotificationSettings']

# 最終ログイン（要件F01）：表 UserLastLogins の追加だけ（既存の表・列・行は変えない）。区分は manual。認証表（AspNetUsers）は変えない。
assert mid('AddUserLastLogin').endswith('_AddUserLastLogin')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddUserLastLogin')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddUserLastLogin') and change[0]['changedModelFiles'] == ['Models/Core/PartStartPreferences.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddUserLastLogin.cs'))
up, down = mig.split('protected override void Down(', 1)
assert up.count('CreateTable(') == 1 and 'name: "UserLastLogins"' in up and 'CK_UserLastLogin_At' in up and 'onDelete: ReferentialAction.Restrict' in up and 'principalTable: "AspNetUsers"' in up
assert all(w not in up for w in ('AddColumn<', 'DropColumn(', 'AlterColumn', 'DropTable(', 'Sql(', 'CreateIndex(', 'DropIndex(', 'RenameTable', 'RenameColumn'))
assert down.count('DropTable(') == 1 and 'name: "UserLastLogins"' in down
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddUserLastLogin')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate') and _ledger_new[0]['rebuildTables'] == [] and _ledger_new[0]['kinds'] == ['create-table']

# アカウント削除：表 AccountDeletionRequests・DeletedAccounts の追加だけ（既存の表・列・行は変えない）。区分は manual。認証表（AspNetUsers）は変えない。
assert mid('AddAccountDeletion').endswith('_AddAccountDeletion')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddAccountDeletion')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddAccountDeletion') and change[0]['changedModelFiles'] == ['Models/Runtime/Models.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddAccountDeletion.cs'))
up, down = mig.split('protected override void Down(', 1)
assert up.count('CreateTable(') == 2 and 'name: "AccountDeletionRequests"' in up and 'name: "DeletedAccounts"' in up and 'CK_AccountDeletionRequest_Decision' in up and 'CK_DeletedAccount_Recovery' in up and 'onDelete: ReferentialAction.Restrict' in up and 'principalTable: "AspNetUsers"' in up
assert 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up
assert all(w not in up for w in ('AddColumn<', 'DropColumn(', 'AlterColumn', 'DropTable(', 'Sql(', 'DropIndex(', 'RenameTable', 'RenameColumn'))
assert down.count('DropTable(') == 2 and 'name: "AccountDeletionRequests"' in down and 'name: "DeletedAccounts"' in down
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddAccountDeletion')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate') and _ledger_new[0]['rebuildTables'] == [] and _ledger_new[0]['kinds'] == ['create-index', 'create-table']

# イベントのプリセット区画：表 EventPresetSections の追加だけ（既存の表・列・行は変えない）。区分は manual。
assert mid('AddEventPresetSections').endswith('_AddEventPresetSections')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddEventPresetSections')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddEventPresetSections') and change[0]['changedModelFiles'] == ['Models/Core/PartDefinitions.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddEventPresetSections.cs'))
up, down = mig.split('protected override void Down(', 1)
assert up.count('CreateTable(') == 1 and 'name: "EventPresetSections"' in up and 'CK_EventPresetSections_Section' in up and 'CK_EventPresetSections_Body' in up and 'CK_EventPresetSections_Version' in up
assert all(w not in up for w in ('AddColumn<', 'DropColumn(', 'AlterColumn', 'DropTable(', 'Sql(', 'CreateIndex(', 'DropIndex(', 'RenameTable', 'RenameColumn', 'ForeignKey('))
assert down.count('DropTable(') == 1 and 'name: "EventPresetSections"' in down
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddEventPresetSections')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate') and _ledger_new[0]['rebuildTables'] == [] and _ledger_new[0]['kinds'] == ['create-table']

# アカウント復旧：表 AccountRecoveryRequests の追加だけ（既存の表・列・行は変えない）。区分は manual。認証表（AspNetUsers）は変えない。
assert mid('AddAccountRecovery').endswith('_AddAccountRecovery')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddAccountRecovery')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddAccountRecovery') and change[0]['changedModelFiles'] == ['Models/Runtime/Models.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddAccountRecovery.cs'))
up, down = mig.split('protected override void Down(', 1)
assert up.count('CreateTable(') == 1 and 'name: "AccountRecoveryRequests"' in up and 'CK_AccountRecoveryRequest_Decision' in up and 'onDelete: ReferentialAction.Restrict' in up and 'principalTable: "AspNetUsers"' in up
assert 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up
assert all(w not in up for w in ('AddColumn<', 'DropColumn(', 'AlterColumn', 'DropTable(', 'Sql(', 'DropIndex(', 'RenameTable', 'RenameColumn'))
assert down.count('DropTable(') == 1 and 'name: "AccountRecoveryRequests"' in down
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddAccountRecovery')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate') and _ledger_new[0]['rebuildTables'] == [] and _ledger_new[0]['kinds'] == ['create-index', 'create-table']

# 管理者向け通知の受け取り方法：表 AdminNotificationPreferences・AdminNotificationDeliveries の追加だけ（既存の表・列・行は変えない）。区分は manual。認証表（AspNetUsers）は変えない。
assert mid('AddAdminNotifications').endswith('_AddAdminNotifications')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddAdminNotifications')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddAdminNotifications') and change[0]['changedModelFiles'] == ['Models/Runtime/Models.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddAdminNotifications.cs'))
up, down = mig.split('protected override void Down(', 1)
assert up.count('CreateTable(') == 2 and 'name: "AdminNotificationPreferences"' in up and 'name: "AdminNotificationDeliveries"' in up and 'CK_AdminNotificationDelivery_Claim' in up and 'CK_AdminNotificationDelivery_Status' in up and 'onDelete: ReferentialAction.Restrict' in up and 'principalTable: "AspNetUsers"' in up
assert 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up
assert all(w not in up for w in ('AddColumn<', 'DropColumn(', 'AlterColumn', 'DropTable(', 'Sql(', 'DropIndex(', 'RenameTable', 'RenameColumn', 'AspNetUserPasskeys'))
assert down.count('DropTable(') == 2 and 'name: "AdminNotificationPreferences"' in down and 'name: "AdminNotificationDeliveries"' in down and 'AspNetUserPasskeys' not in down
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddAdminNotifications')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate') and _ledger_new[0]['rebuildTables'] == [] and _ledger_new[0]['kinds'] == ['create-index', 'create-table']

# 画面デザインの選択（個人・サイト既定）：既存の2表へ列 Style（NULL可・CHECK 0〜3）を足すだけ。既存行はNULL＝既定のA
assert mid('AddDesignStyle').endswith('_AddDesignStyle')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddDesignStyle')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddDesignStyle') and change[0]['changedModelFiles'] == ['Models/Core/ThemeSelectionPreference.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddDesignStyle.cs'))
up = mig.split('protected override void Down')[0]
for needle in ['name: "Style"', 'table: "UserThemePreferences"', 'table: "SiteThemePreferences"', 'nullable: true', 'CK_UserThemePreferences_Style', 'CK_SiteThemePreferences_Style', 'IN (0,1,2,3)']:
    assert needle in up, needle
assert up.count('AddColumn') == 2 and 'CreateTable' not in up and 'DropTable' not in up and 'defaultValue' not in up and 'UpdateData' not in up and 'Sql(' not in up and 'AspNetUserPasskeys' not in mig
# 本人の登録取り消しの申請：新しい1表 SelfReleaseRequests の追加だけ（IDは AddDesignStyle より後。マージ順＝IDの順を保つ）
assert mid('AddSelfReleaseRequests').endswith('_AddSelfReleaseRequests')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddSelfReleaseRequests')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddSelfReleaseRequests') and change[0]['changedModelFiles'] == ['Models/Runtime/Models.cs', 'Data/ApplicationDbContext.cs']
# migrationの並び＝マージ順（IDの順）：公開版のDBの適用履歴は「イメージが知る一覧の先頭一致」でしか受け入れられない（MigrationApplier）。
# 直前のコミット（PRの検査では統合先の先頭、mainでは1つ前。fetch-depth 2）にあるmigrationは、一覧の先頭にそのまま残り、
# 新しいmigrationはその後ろにIDの順で足す。先に出た版より前のIDで足すと、適用済みのDBが次の版で unknown-history になり更新が止まる（614→616で実際に起きた）。
# 例外：公開版へ一度も適用されなかった AddSelfReleaseRequests の旧ID（20261228234856）を、後ろへ付け替えた1回だけ。
_RENAMED_BEFORE_APPLIED = {'20261228234856_AddSelfReleaseRequests'}
try:
    _base = subprocess.run(['git', 'show', 'HEAD^1:src/Sem.Storage/model-provenance.json'], cwd=root, capture_output=True, text=True, check=True).stdout
    _base_ids = [i for i in json.loads(_base)['migrationIds'] if i not in _RENAMED_BEFORE_APPLIED]
except (subprocess.CalledProcessError, FileNotFoundError, ValueError, KeyError):
    _base_ids = None
if _base_ids is None:
    print('migrationの並び: 直前のコミットを読めないため未検査（fetch-depth 2 が前提）。')
else:
    assert ids[:len(_base_ids)] == _base_ids, ('既存のmigrationより前のIDで新しいmigrationを足している（先頭一致が崩れる）。新しい側のIDを最後のIDより後ろへ付け替える', sorted(set(_base_ids) ^ set(ids[:len(_base_ids)])))
# 観覧のキャンセル待ち：表 EventSpectatorWaits の追加と、SessionEvents への列 WaitlistEnabled（既定0）・WaitlistDeadline（NULL可）の追加だけ。区分は manual。認証表（AspNetUsers）は変えない。
assert mid('AddEventWaitlist').endswith('_AddEventWaitlist')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddEventWaitlist')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddEventWaitlist') and change[0]['changedModelFiles'] == ['Models/Core/CoreModels.cs', 'Models/Core/ParticipationModels.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddEventWaitlist.cs'))
up, down = mig.split('protected override void Down(', 1)
assert up.count('CreateTable(') == 1 and 'name: "EventSpectatorWaits"' in up and up.count('AddColumn<') == 2 and 'name: "WaitlistEnabled"' in up and 'name: "WaitlistDeadline"' in up and 'principalTable: "AspNetUsers"' in up and 'principalTable: "SessionEvents"' in up
assert 'ReferentialAction.Cascade' not in up and 'ReferentialAction.SetNull' not in up
assert all(w not in up for w in ('DropColumn(', 'AlterColumn', 'DropTable(', 'Sql(', 'DropIndex(', 'RenameTable', 'RenameColumn', 'AspNetUserPasskeys'))
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddEventWaitlist')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and not _ledger_new[0].get('autoCandidate') and _ledger_new[0]['rebuildTables'] == [] and _ledger_new[0]['kinds'] == ['add-defaulted-column', 'add-nullable-column', 'create-index', 'create-table']
# 画面CSSの上書き：個人・サイトの2表へ列（本文・有効フラグ）とCHECKを足すだけ（IDは AddEventWaitlist など先にマージされたものより後）
assert ids == sorted(ids)
assert mid('AddCustomCss').endswith('_AddCustomCss')
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddCustomCss')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddCustomCss') and change[0]['changedModelFiles'] == ['Models/Core/ThemeSelectionPreference.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddCustomCss.cs'))
up = mig.split('protected override void Down')[0]
for needle in ['name: "CustomCss"', 'name: "CustomCssEnabled"', 'table: "UserThemePreferences"', 'table: "SiteThemePreferences"', 'CK_UserThemePreferences_CustomCss', 'CK_SiteThemePreferences_CustomCss', '16384']:
    assert needle in up, needle
assert up.count('AddColumn') == 4 and 'CreateTable' not in up and 'DropTable' not in up and 'UpdateData' not in up and 'Sql(' not in up and 'AspNetUserPasskeys' not in mig
# チェックイン項目：表 EventCheckinItems・CheckinItemPresets・EventCheckinConfirmations の追加だけ（既存の表・列・行は変えない）。区分は manual。認証表は変えない。
assert ids == sorted(ids)
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddCheckinItems')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddCheckinItems') and change[0]['changedModelFiles'] == ['Models/Core/EventQuestions.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddCheckinItems.cs'))
up = mig.split('protected override void Down')[0]
for needle in ['name: "EventCheckinItems"', 'name: "CheckinItemPresets"', 'name: "EventCheckinConfirmations"', 'CK_EventCheckinItems_Text', 'CK_CheckinItemPresets_Text', 'CK_EventCheckinConfirmations_Hash', 'ReferentialAction.Restrict']:
    assert needle in up, needle
assert up.count('CreateTable') == 3 and 'AddColumn' not in up and 'DropTable' not in up and 'AlterColumn' not in up and 'UpdateData' not in up and 'InsertData' not in up and 'Sql(' not in up and 'AspNetUserPasskeys' not in mig
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddCheckinItems')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and _ledger_new[0]['rebuildTables'] == [] and _ledger_new[0]['kinds'] == ['create-index', 'create-table']
# 兼務の例外の申請（QRQ19）：新しい1表 PartExceptionRequests と、判断の記録 ApprovalRecords の Kind のCHECKの拡大だけ
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddCombinedPartRequests')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddCombinedPartRequests') and change[0]['changedModelFiles'] == ['Models/Runtime/Models.cs', 'Data/ApplicationDbContext.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddCombinedPartRequests.cs'))
up = mig.split('protected override void Down')[0]
assert up.count('CreateTable(') == 1 and 'name: "PartExceptionRequests"' in up and up.count('DropCheckConstraint(') == up.count('AddCheckConstraint(') == 1 and "'SelfRelease','PartException')" in up and up.count('ReferentialAction.Restrict') == 2
assert not any(x in up for x in ['DropTable(', 'AlterColumn', 'AddColumn', 'UpdateData', 'InsertData', 'Sql(', 'Cascade', 'AspNetUserPasskeys'])
# 募集終了後の表示（QTT12=B）：表 SessionEvents へ列 ViewAfterRecruitment（INTEGER NOT NULL・既定0）を足すだけ
change = [c for c in v['postBaselineChanges'] if c['migration'].endswith('_AddEventViewAfterRecruitment')]
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] == mid('AddEventViewAfterRecruitment') and change[0]['changedModelFiles'] == ['Models/Core/CoreModels.cs']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddEventViewAfterRecruitment.cs'))
up = mig.split('protected override void Down')[0]
assert up.count('AddColumn<bool>(') == 1 and 'name: "ViewAfterRecruitment"' in up and 'table: "SessionEvents"' in up and 'defaultValue: false' in up and 'nullable: false' in up
assert not any(x in up for x in ['CreateTable(', 'DropTable(', 'AlterColumn', 'UpdateData', 'InsertData', 'Sql(', 'AspNetUserPasskeys', 'DropColumn'])
_ledger_new = [e for e in json.loads((root / 'src/Sem.Hosting/migration-classes.json').read_text())['migrations'] if e['id'].endswith('_AddEventViewAfterRecruitment')]
assert len(_ledger_new) == 1 and _ledger_new[0]['class'] == 'manual' and _ledger_new[0]['rebuildTables'] == [] and _ledger_new[0]['kinds'] == ['add-defaulted-column']
print('保存基盤: 110モデル・87有効migration・保存ファイル179件を保持。migration分類台帳87件（既存87件manual・以後の auto は検査が許す場合だけ・auto候補6件）一致。実接続は明示配置・起動保全の先だけ。')
