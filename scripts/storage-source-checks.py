#!/usr/bin/env python3
"""保全モデルの由来と、明示モードでのみ接続する段階境界を検証する。"""
import hashlib
import json
import pathlib
import re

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
assert len(models) == len(set(models)) == 78
for entry in v['unchangedFiles']:
    assert entry['path'] == entry['source']
    assert hashlib.sha256((storage / entry['path']).read_bytes()).hexdigest() == entry['sha256'], entry['path']
    expected.add(entry['path'])
assert len(v['unchangedFiles']) == 95
actual = {str(p.relative_to(storage)) for p in storage.rglob('*') if p.is_file() and not {'bin', 'obj'}.intersection(p.relative_to(storage).parts)}
assert expected == actual, (expected - actual, actual - expected)
ids = sorted(re.findall(r'\[Migration\("([^"]+)"\)\]', '\n'.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*.cs'))))
assert ids == v['migrationIds'] and len(ids) == 45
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
assert len(change) == 1 and change[0]['appliedMigrationsUnchanged'] is True and change[0]['migration'] in ids and ids[-1] == change[0]['migration']
mig = ''.join(p.read_text() for p in (storage / 'Data/Migrations').glob('*_AddAuditDetail.cs'))
for needle in ['name: "Detail"', 'table: "Audits"', 'maxLength: 1000', 'nullable: true', 'CK_Audit_Detail', 'IS NULL OR length(\\"Detail\\") BETWEEN 1 AND 1000']:
    assert needle in mig, needle
assert 'DropTable' not in mig.split('protected override void Down')[0] and 'AspNetUserPasskeys' not in mig and 'defaultValue' not in mig and 'UpdateData' not in mig and 'Sql(' not in mig
# 独立した保存モデルは不変。製品参照は明示モードと起動保全の先でのみ使用する。
program=(root/'src/Sem.Web/Program.cs').read_text()
assert 'ProductSettings.Load(Environment.GetEnvironmentVariable)' in program
assert 'product is null ? null : await ProductStorage.OpenAsync(product)' in program
assert 'SqliteStorageInitializer.InitializeAsync' not in program
print('保存基盤: 78モデル・45有効migration・保存ファイル95件を保持。実接続は明示配置・起動保全の先だけ。')
