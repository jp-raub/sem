#!/usr/bin/env python3
"""migration分類台帳（src/Sem.Hosting/migration-classes.json）の検査部品。

設計：docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 2.4。実行時の挙動には関与しない（静的検査だけ）。
`python3 scripts/migration_class_lib.py <migration ID>` で、新しいmigrationの台帳項目の案
（kinds・rebuildTables・authSafe・sha256）を表示する（/sem-migration の「分類を宣言する」手順用）。
"""
import hashlib
import json
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
MIGRATIONS = ROOT / 'src/Sem.Storage/Data/Migrations'
LEDGER = ROOT / 'src/Sem.Hosting/migration-classes.json'

# 自動適用してよい操作の種類（設計 2.2・2.3）。これ以外が1つでもあれば manual でなければならない。
AUTO_KINDS = {'create-table', 'add-nullable-column', 'add-defaulted-column', 'create-index', 'add-check', 'check-widen-rebuild'}
# 表を作り直す（SQLiteのEFプロバイダーが再作成する）操作
REBUILD_OPS = ['AddCheckConstraint', 'DropCheckConstraint', 'AlterColumn', 'DropColumn', 'AddForeignKey', 'DropForeignKey',
               'AddPrimaryKey', 'DropPrimaryKey', 'AddUniqueConstraint', 'DropUniqueConstraint', 'RenameColumn']
# 操作 → 種類（AddColumnは別処理）
OP_KIND = {
    'CreateTable': 'create-table', 'CreateIndex': 'create-index', 'DropIndex': 'drop-index', 'DropTable': 'drop-table',
    'DropColumn': 'drop-column', 'RenameColumn': 'rename-column', 'RenameTable': 'rename-table', 'AlterColumn': 'alter-column',
    'AddForeignKey': 'foreign-key-change', 'DropForeignKey': 'foreign-key-change',
    'AddPrimaryKey': 'key-change', 'DropPrimaryKey': 'key-change', 'AddUniqueConstraint': 'key-change', 'DropUniqueConstraint': 'key-change',
    'InsertData': 'data-change', 'UpdateData': 'data-change', 'DeleteData': 'data-change',
}
AUTH_TABLE = re.compile(r'\b(?:table|name):\s*"(AspNet\w*)"')  # 変更対象としての認証表（principalTable＝参照だけは含めない）
OP_CALL = re.compile(r'migrationBuilder\s*\.\s*(\w+)\s*(?:<[^>]*>)?\s*\(')
IN_LIST = re.compile(r"IN\s*\(([^)]*)\)")


def split_up_down(text):
    parts = re.split(r'protected\s+override\s+void\s+Down\s*\(', text, maxsplit=1)
    up = parts[0]
    down = parts[1] if len(parts) > 1 else ''
    up = re.split(r'protected\s+override\s+void\s+Up\s*\(', up, maxsplit=1)[-1]
    return up, down


def strip_comments(text):
    text = re.sub(r'/\*.*?\*/', '', text, flags=re.S)
    return re.sub(r'//[^\n]*', '', text)


def call_blocks(code, op):
    """migrationBuilder.<op>(...) の引数部分を括弧の対応で切り出す（文字列内の括弧は無視）。"""
    out = []
    for m in OP_CALL.finditer(code):
        if m.group(1) != op:
            continue
        depth, i, in_str = 1, m.end(), False
        while i < len(code) and depth:
            c = code[i]
            if in_str:
                if c == '\\':
                    i += 1
                elif c == '"':
                    in_str = False
            elif c == '"':
                in_str = True
            elif c == '(':
                depth += 1
            elif c == ')':
                depth -= 1
            i += 1
        out.append(code[m.end():i - 1])
    return out


def arg(block, key):
    m = re.search(r'\b' + key + r':\s*"((?:[^"\\]|\\.)*)"', block)
    return m.group(1) if m else None


def analyze_up(up_source, down_source=''):
    """Up() の操作を種類・再作成する表・認証表への接触・検出した禁止語にまとめる。"""
    up = strip_comments(up_source)
    ops = [m.group(1) for m in OP_CALL.finditer(up)]
    kinds, banned = set(), set()
    for op in ops:
        if op in OP_KIND:
            kinds.add(OP_KIND[op])
    if 'Sql' in ops:
        kinds.add('raw-sql')
        banned.add('Sql(')
    if re.search(r'PRAGMA', up, re.I):
        kinds.add('raw-sql')
        banned.add('PRAGMA')
    for block in call_blocks(up, 'AddColumn'):
        if re.search(r'nullable:\s*true', block):
            kinds.add('add-nullable-column')
        elif re.search(r'defaultValue(?:Sql)?:', block):
            kinds.add('add-defaulted-column')
        else:
            kinds.add('add-required-column')
    created = {arg(b, 'name') for b in call_blocks(up, 'CreateTable')}
    added_scope = created | {arg(b, 'table') for b in call_blocks(up, 'AddColumn')}
    drops = {(arg(b, 'name'), arg(b, 'table')): b for b in call_blocks(up, 'DropCheckConstraint')}
    adds = {(arg(b, 'name'), arg(b, 'table')): b for b in call_blocks(up, 'AddCheckConstraint')}
    if drops or adds:
        if drops and set(drops) == set(adds):
            if all(widened(adds[k], down_source, k) for k in adds):
                kinds.add('check-widen-rebuild')
            else:
                kinds.add('check-change')
        elif drops:
            kinds.add('check-change')
        if not drops and adds:
            if all(t in added_scope for (_, t) in adds):
                kinds.add('add-check')
            else:
                kinds.add('check-change')
    rebuild = set()
    for op in REBUILD_OPS:
        for block in call_blocks(up, op):
            t = arg(block, 'table')
            if t and t not in created:
                rebuild.add(t)
    # 禁止語（設計 2.3）：実際の呼び出しとして現れた操作名
    for op in ops:
        if op in ('DropTable', 'DropColumn', 'RenameColumn', 'RenameTable', 'InsertData', 'UpdateData', 'DeleteData', 'AlterColumn', 'DropIndex'):
            banned.add(op + '(')
    if 'add-required-column' in kinds:
        banned.add('AddColumn(NOT NULL・既定値なし)')
    if 'check-change' in kinds:
        banned.add('CheckConstraint(縮小・追加のみでない変更)')
    auth = sorted({m.group(1) for m in AUTH_TABLE.finditer(up)})
    return {'kinds': sorted(kinds), 'rebuildTables': sorted(rebuild), 'authSafe': not auth, 'authTables': auth, 'banned': sorted(banned)}


def widened(add_block, down_source, key):
    """新しい許可値（IN (...)）が旧（Down 側で復元される定義）の上位集合か。判定不能は False。"""
    new = IN_LIST.search(arg(add_block, 'sql') or '')
    old_sql = None
    for b in call_blocks(strip_comments(down_source), 'AddCheckConstraint'):
        if (arg(b, 'name'), arg(b, 'table')) == key:
            old_sql = arg(b, 'sql')
    old = IN_LIST.search(old_sql or '')
    if not new or not old:
        return False
    vals = lambda m: {v.strip() for v in m.group(1).split(',') if v.strip()}
    return vals(old) <= vals(new)


def migration_path(mid):
    return MIGRATIONS / (mid + '.cs')


def sha256(mid):
    return hashlib.sha256(migration_path(mid).read_bytes()).hexdigest()


def analyze_file(mid):
    up, down = split_up_down(migration_path(mid).read_text())
    return analyze_up(up, down)


def check_entry(entry, analysis):
    """台帳の1項目と、Up() の解析結果の整合。問題の一覧を返す（空なら合格）。"""
    errors = []
    mid = entry.get('id')
    if entry.get('class') not in ('auto', 'manual'):
        errors.append(f'{mid}: class は auto／manual のどちらか')
    if sorted(entry.get('kinds', [])) != analysis['kinds']:
        errors.append(f"{mid}: kinds が Up() の操作と不一致（宣言 {sorted(entry.get('kinds', []))} / 検出 {analysis['kinds']}）")
    if sorted(entry.get('rebuildTables', [])) != analysis['rebuildTables']:
        errors.append(f"{mid}: rebuildTables が不一致（宣言 {sorted(entry.get('rebuildTables', []))} / 検出 {analysis['rebuildTables']}）")
    if entry.get('authSafe') is not analysis['authSafe']:
        errors.append(f"{mid}: authSafe が不一致（検出 {analysis['authSafe']}、認証表 {analysis['authTables']}）")
    if entry.get('class') == 'auto':
        if analysis['banned']:
            errors.append(f"{mid}: auto なのに禁止操作 {analysis['banned']}")
        extra = set(analysis['kinds']) - AUTO_KINDS
        if extra:
            errors.append(f'{mid}: auto なのに許可外の種類 {sorted(extra)}')
        if not analysis['authSafe']:
            errors.append(f"{mid}: auto なのに認証表 {analysis['authTables']} を変更する")
        if not entry.get('kinds'):
            errors.append(f'{mid}: auto なのに kinds が空')
    return errors


def check_ledger(known_ids):
    """台帳全体の検査。問題の一覧を返す。"""
    ledger = json.loads(LEDGER.read_text())
    errors = []
    entries = ledger['migrations']
    ids = [e['id'] for e in entries]
    if ids != sorted(set(ids)):
        errors.append('台帳のIDが重複または昇順でない')
    if ids != list(known_ids):
        errors.append(f'台帳と有効migrationが不一致（台帳のみ {sorted(set(ids) - set(known_ids))} / migrationのみ {sorted(set(known_ids) - set(ids))}）')
    for e in entries:
        if not migration_path(e['id']).is_file():
            errors.append(f"{e['id']}: migration ファイルが無い")
            continue
        if e.get('sha256') != sha256(e['id']):
            errors.append(f"{e['id']}: sha256 が不一致（適用済みmigrationを変更した、または台帳が古い）")
        errors += check_entry(e, analyze_file(e['id']))
    return errors


def selftest():
    """禁止操作・不整合の検出が働くこと（合成のmigration文字列。実ファイル・実DBは使わない）。"""
    def entry(**kw):
        base = {'id': 'S', 'class': 'auto', 'kinds': ['add-nullable-column'], 'rebuildTables': [], 'authSafe': True}
        base.update(kw)
        return base

    def run(up, down='', **kw):
        a = analyze_up(up, down)
        return check_entry(entry(**kw), a), a

    ok_up = 'migrationBuilder.AddColumn<string>(name: "X", table: "T", type: "TEXT", nullable: true);'
    errs, _ = run(ok_up)
    assert errs == [], errs  # 正例
    negatives = {
        'DropColumn': ('migrationBuilder.DropColumn(name: "X", table: "T");', ['drop-column']),
        'DropTable': ('migrationBuilder.DropTable(name: "T");', ['drop-table']),
        'RenameColumn': ('migrationBuilder.RenameColumn(name: "X", table: "T", newName: "Y");', ['rename-column']),
        'RenameTable': ('migrationBuilder.RenameTable(name: "T", newName: "U");', ['rename-table']),
        'Sql': ('migrationBuilder.Sql("UPDATE T SET X = 1");', ['raw-sql']),
        'PRAGMA': ('migrationBuilder.Sql("PRAGMA foreign_keys=OFF");', ['raw-sql']),
        'InsertData': ('migrationBuilder.InsertData(table: "T", column: "X", value: 1);', ['data-change']),
        'UpdateData': ('migrationBuilder.UpdateData(table: "T", keyColumn: "X", keyValue: 1, column: "X", value: 2);', ['data-change']),
        'DeleteData': ('migrationBuilder.DeleteData(table: "T", keyColumn: "X", keyValue: 1);', ['data-change']),
        'AlterColumn': ('migrationBuilder.AlterColumn<string>(name: "X", table: "T", type: "TEXT", nullable: false);', ['alter-column']),
        'NOT NULL 既定値なしの列追加': ('migrationBuilder.AddColumn<int>(name: "X", table: "T", type: "INTEGER", nullable: false);', ['add-required-column']),
    }
    for label, (up, kinds) in negatives.items():
        errs, a = run(up, kinds=kinds)  # 種類は正しく宣言しても auto は禁止操作で失敗する
        assert any('禁止操作' in e or '許可外' in e for e in errs), (label, errs)
        assert a['banned'], label
    # 宣言の不一致（kinds・rebuildTables・authSafe）も失敗する
    errs, _ = run(ok_up, kinds=['create-table'])
    assert any('kinds' in e for e in errs), errs
    errs, _ = run(ok_up, rebuildTables=['T'])
    assert any('rebuildTables' in e for e in errs), errs
    auth_up = 'migrationBuilder.AddColumn<string>(name: "X", table: "AspNetUsers", type: "TEXT", nullable: true);'
    errs, _ = run(auth_up, authSafe=True)
    assert any('authSafe' in e for e in errs), errs
    errs, _ = run(auth_up, authSafe=False)
    assert any('認証表' in e for e in errs), errs  # auto は認証表を変更できない
    # FKの参照先としての認証表は変更ではない
    fk_up = ('migrationBuilder.CreateTable(name: "N", columns: table => new { }, constraints: table => '
             '{ table.ForeignKey(name: "FK", column: x => x.U, principalTable: "AspNetUsers", principalColumn: "Id"); });')
    errs, a = run(fk_up, kinds=['create-table'])
    assert errs == [] and a['authSafe'], errs
    # コメント内の禁止語は無視する（実際の呼び出しだけを見る）
    errs, _ = run('// migrationBuilder.DropColumn(name: "X", table: "T");\n' + ok_up)
    assert errs == [], errs
    # CHECK の拡大（旧の上位集合）は check-widen-rebuild、縮小・入替は check-change
    def chk(vals):
        return ('migrationBuilder.AddCheckConstraint(name: "CK", table: "T", sql: "\\"K\\" IN (' + vals + ')");')
    drop = 'migrationBuilder.DropCheckConstraint(name: "CK", table: "T");'
    errs, a = run(drop + chk("'A','B','C'"), down=drop + chk("'A','B'"), kinds=['check-widen-rebuild'], rebuildTables=['T'])
    assert errs == [], errs
    errs, a = run(drop + chk("'A'"), down=drop + chk("'A','B'"), kinds=['check-change'], rebuildTables=['T'])
    assert a['kinds'] == ['check-change'] and any('禁止操作' in e for e in errs), (a, errs)
    errs, a = run(drop + chk("'A','C'"), down=drop + chk("'A','B'"), kinds=['check-change'], rebuildTables=['T'])
    assert any('禁止操作' in e for e in errs), errs
    # manual は禁止操作を含んでよい（宣言との一致だけを見る）
    errs, _ = run(negatives['DropColumn'][0], **{'class': 'manual', 'kinds': ['drop-column'], 'rebuildTables': ['T']})
    assert errs == [], errs


if __name__ == '__main__':
    if len(sys.argv) == 2:
        mid = sys.argv[1]
        a = analyze_file(mid)
        print(json.dumps({'id': mid, 'class': 'auto' if not a['banned'] and set(a['kinds']) <= AUTO_KINDS and a['authSafe'] else 'manual',
                          'kinds': a['kinds'], 'rebuildTables': a['rebuildTables'], 'authSafe': a['authSafe'], 'sha256': sha256(mid)},
                         ensure_ascii=False, indent=2))
        print('# class は案。auto にするには承認が要る（既定は manual）。禁止操作:', a['banned'] or 'なし', file=sys.stderr)
    else:
        selftest()
        print('migration分類の検査部品: セルフテスト合格')
