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
# 許可一覧：ここに無い操作は unlisted-op として manual にする
KNOWN_OPS = set(OP_KIND) | {'AddColumn', 'Sql', 'AddCheckConstraint', 'DropCheckConstraint'}
# これ以前の ID は manual 固定（自動適用の方針を変える前の既存分）
FROZEN_MANUAL_LAST = '20261209172009_AddMailSettings'
AUTH_TABLE = re.compile(r'\b(?:table|name)\s*:\s*"(AspNet\w*)"', re.I)  # 変更対象としての認証表（principalTable＝参照だけは含めない）
OP_CALL = re.compile(r'\bmigrationBuilder\s*\.\s*(\w+)\s*(?:<[^()]*>)?\s*\(')  # 型引数は入れ子も可（丸括弧を含むものは認識しない）
BUILDER = re.compile(r'\bmigrationBuilder\b')
# コメントと文字列／文字リテラル（raw・逐語・補間を含む）を左から順に切り分ける
LEXEME = re.compile(r"""(?P<comment>//[^\n]*|/\*.*?\*/)|(?P<string>\$*(?P<raw>"{3,}).*?(?P=raw)|(?:\$@|@\$|@)"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])+')""", re.S)
UP_SIGNATURE = re.compile(r'protected\s+override\s+void\s+Up\s*\(')
DOWN_SIGNATURE = re.compile(r'protected\s+override\s+void\s+Down\s*\(')
# 引数まで確かめる許可の操作 → 変更先の表名を渡す引数（素の文字列リテラルでなければ、認証表かを判定できない）
TARGET_ARG = {'CreateTable': 'name', 'AddColumn': 'table', 'CreateIndex': 'table', 'AddCheckConstraint': 'table', 'DropCheckConstraint': 'table'}
# CHECK の SQL：文字列リテラルはそのまま、値がリテラルだけの IN (...) は一覧として取り出す
SQL_VALUE = r"(?:'(?:[^']|'')*'|-?\d+)"
SQL_IN_LIST = re.compile(r"(?P<literal>'(?:[^']|'')*')|\bIN\s*\(\s*(?P<values>" + SQL_VALUE + r"(?:\s*,\s*" + SQL_VALUE + r")*)\s*\)", re.I)
SQL_TOKEN = re.compile(r"""\x00|'(?:[^']|'')*'|"[^"]*"|\w+|[^\s\w]""")


def strip_comments(text):
    """コメントだけを除く（文字列の中の // や /* はコメントにしない）。"""
    return LEXEME.sub(lambda m: ' ' if m.group('comment') else m.group(0), text)


def mask_strings(code):
    """コメントを除いたコードの文字列／文字リテラルの中身を、長さを変えずに伏せる（構造の判定用）。"""
    return LEXEME.sub(lambda m: '"' + '_' * (len(m.group(0)) - 2) + '"' if m.group('string') else m.group(0), code)


def split_up_down(text):
    """Up() と Down() の本体（引数宣言から）を切り出す。Up が見つからなければ空（manual になる）。"""
    code = strip_comments(text)
    masked = mask_strings(code)
    u, d = UP_SIGNATURE.search(masked), DOWN_SIGNATURE.search(masked)
    if not u:
        return '', ''
    up = code[u.end():d.start() if d and d.start() > u.end() else len(code)]
    down = code[d.end():u.start() if d.start() < u.start() else len(code)] if d else ''
    return up, down


def call_blocks(code, op):
    """migrationBuilder.<op>(...) の引数部分を括弧の対応で切り出す（文字列内の括弧は無視）。"""
    masked = mask_strings(code)
    out = []
    for m in OP_CALL.finditer(masked):
        if m.group(1) != op:
            continue
        depth, i = 1, m.end()
        while i < len(masked) and depth:
            depth += {'(': 1, ')': -1}.get(masked[i], 0)
            i += 1
        out.append(code[m.end():i - 1])
    return out


def split_args(block):
    """呼び出しの引数を、最上位のカンマで (名前, 値) に分ける。位置引数の名前は None。"""
    masked = mask_strings(block)
    depth, start, out = 0, 0, []
    for i, c in enumerate(masked + ','):
        if c in '([{':
            depth += 1
        elif c in ')]}':
            depth -= 1
        elif c == ',' and depth == 0:
            m = re.match(r'\s*(\w+)\s*:(?!:)', masked[start:i])
            out.append((m.group(1), block[start + m.end():i].strip()) if m else (None, block[start:i].strip()))
            start = i + 1
    return out


def unreadable_args(op, block):
    """許可の操作の引数が、静的に読める形（全て名前付き・表名と unique がリテラル）でなければ True。"""
    pairs = split_args(block)
    named = dict(pairs)
    if None in named or not re.fullmatch(r'"\w+"', named.get(TARGET_ARG[op], '')):
        return True
    return named.get('unique', 'false') not in ('true', 'false')


def arg(block, key):
    m = re.search(r'\b' + key + r'\s*:\s*"((?:[^"\\]|\\.)*)"', block)
    return m.group(1) if m else None


def has_default(value):
    """既定値の指定が実質 NULL でないこと（null・default・SQL の NULL は既定値なしと扱う）。"""
    return value is not None and not re.search(r'\b(?:null|default)\b', mask_strings(value)) and value.strip('"() ').upper() != 'NULL'


def mentions_call(source, name):
    """C# のコード（コメントと文字列を除く）に name( が現れるか。"""
    return re.search(r'\b' + name + r'\s*\(', mask_strings(strip_comments(source))) is not None


def analyze_up(up_source, down_source=''):
    """Up() の操作を種類・再作成する表・認証表への接触・検出した禁止語にまとめる。"""
    up = strip_comments(up_source)
    masked = mask_strings(up)
    calls = {m.start(): m.group(1) for m in OP_CALL.finditer(masked)}
    ops = list(calls.values())
    kinds, banned = set(), set()
    # fail closed：引数宣言を除く migrationBuilder の出現は、全て認識できる呼び出しでなければならない（別名・受け渡し・参照は不可）
    declaration = re.match(r'\s*MigrationBuilder\s+migrationBuilder\s*\)', masked)
    if any(m.start() not in calls for m in BUILDER.finditer(masked, declaration.end() if declaration else 0)):
        kinds.add('unlisted-op')
        banned.add('migrationBuilder(呼び出し以外の使用)')
    # 補間文字列の中のコードは読めない
    if any('$' in (m.group('string') or '')[:2] for m in LEXEME.finditer(up)):
        kinds.add('unlisted-op')
        banned.add('補間文字列')
    # kinds は変えない（適用済みの位置引数の migration の宣言と一致させたまま、auto だけを止める）
    for op in TARGET_ARG:
        if any(unreadable_args(op, b) for b in call_blocks(up, op)):
            banned.add(op + '(静的に読めない引数)')
    for op in ops:
        if op in OP_KIND:
            kinds.add(OP_KIND[op])
        elif op not in KNOWN_OPS:
            kinds.add('unlisted-op')
            banned.add(op + '(未許可の操作)')
    if 'Sql' in ops:
        kinds.add('raw-sql')
        banned.add('Sql(')
    if re.search(r'PRAGMA', up, re.I):
        kinds.add('raw-sql')
        banned.add('PRAGMA')
    for block in call_blocks(up, 'AddColumn'):
        named = dict(split_args(block))
        if named.get('nullable') == 'true':
            kinds.add('add-nullable-column')
        elif has_default(named.get('defaultValue')) or has_default(named.get('defaultValueSql')):
            kinds.add('add-defaulted-column')
        else:
            kinds.add('add-required-column')
    created = {arg(b, 'name') for b in call_blocks(up, 'CreateTable')}
    # 既存の表への一意 index は実データで失敗しうる。kinds は create-index のまま、禁止側にだけ足す（既存の宣言と一致させる）
    for block in call_blocks(up, 'CreateIndex'):
        if dict(split_args(block)).get('unique') == 'true' and arg(block, 'table') not in created:
            banned.add('CreateIndex(unique・既存の表)')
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


def check_sql(block):
    """AddCheckConstraint の sql を、(IN の一覧を伏せた骨格, 一覧の値の集合の列) にする。1つの文字列リテラルでなければ None。"""
    literal = re.fullmatch(r'"((?:[^"\\]|\\.)*)"', dict(split_args(block)).get('sql', ''))
    if not literal:
        return None
    lists = []

    def blank(m):
        if m.group('literal'):
            return m.group(0)
        lists.append(set(re.findall(SQL_VALUE, m.group('values'))))
        return ' \x00 '

    return SQL_IN_LIST.sub(blank, re.sub(r'\\(.)', r'\1', literal.group(1))), lists


def only_positive(skeleton):
    """全ての IN が「列 IN (…)」の形で、AND・OR・括弧だけを通って条件になること（否定・比較・関数の中は不可。CASE・BETWEEN を含む条件も不可）。"""
    tokens = [None] + [t.upper() for t in SQL_TOKEN.findall(skeleton)] + [None]
    before, after = (None, '(', 'AND', 'OR'), (None, ')', 'AND', 'OR')
    # CASE の条件や BETWEEN の上限の AND は論理の AND ではないので、あれば拡大とみなさない
    if 'CASE' in tokens or 'BETWEEN' in tokens:
        return False
    opened = []
    for i, token in enumerate(tokens[1:-1], 1):
        if token == '(':
            opened.append((i, False))
        elif token == ')':
            if not opened:
                return False
            start, has_list = opened.pop()
            if has_list and (tokens[start - 1] not in before or tokens[i + 1] not in after):
                return False
        elif token == '\x00':
            if tokens[i - 1] in (None, 'NOT', ')') or tokens[i - 2] not in before or tokens[i + 1] not in after:
                return False
            opened = [(start, True) for start, _ in opened]
    return not opened


def widened(add_block, down_source, key):
    """新しい CHECK が、旧（Down 側で復元される定義）の IN の一覧を広げただけか。判定不能は False。"""
    old_block = None
    for b in call_blocks(strip_comments(down_source), 'AddCheckConstraint'):
        if (arg(b, 'name'), arg(b, 'table')) == key:
            old_block = b
    if None in key or old_block is None:
        return False
    new, old = check_sql(add_block), check_sql(old_block)
    if not new or not old or new[0] != old[0] or not new[1] or len(new[1]) != len(old[1]):
        return False
    return only_positive(new[0]) and all(o <= n for o, n in zip(old[1], new[1]))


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
    if entry.get('class') == 'auto' and classify(analysis) != 'auto':
        if analysis['banned']:
            errors.append(f"{mid}: auto なのに禁止操作 {analysis['banned']}")
        extra = set(analysis['kinds']) - AUTO_KINDS
        if extra:
            errors.append(f'{mid}: auto なのに許可外の種類 {sorted(extra)}')
        if not analysis['authSafe']:
            errors.append(f"{mid}: auto なのに認証表 {analysis['authTables']} を変更する")
        if not analysis['kinds']:
            errors.append(f'{mid}: auto なのに kinds が空')
    return errors


def classify(analysis):
    """静的検査の結果。auto は、許す種類だけ・禁止操作なし・認証表に触れない場合に限る。"""
    kinds = set(analysis['kinds'])
    return 'auto' if kinds and kinds <= AUTO_KINDS and not analysis['banned'] and analysis['authSafe'] else 'manual'


def check_policy_with(entries, analyses):
    """区分の方針の検査（解析結果を引数で受ける版）。問題の一覧を返す（空なら合格）。"""
    errors = []
    for e in entries:
        mid = e['id']
        if mid <= FROZEN_MANUAL_LAST:
            if e.get('class') != 'manual':
                errors.append(f'{mid}: 既存分（〜AddMailSettings）は manual のまま')
            continue
        if e.get('class') == 'auto' and classify(analyses[mid]) != 'auto':
            errors.append(f'{mid}: class が検査結果（manual）と不一致')
        if 'autoCandidate' in e:
            errors.append(f'{mid}: autoCandidate は既存分の記録だけ')
    return errors


def check_policy(entries):
    """区分の方針の検査。慎重を期して manual にするのは、いつでも可。"""
    return check_policy_with(entries, {e['id']: analyze_file(e['id']) for e in entries})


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

    # 許可一覧：知らない操作は manual（禁止を見つける方式では見落とす）
    for up in ['migrationBuilder.RenameIndex(name: "IX_A", table: "T", newName: "IX_B");',
               'migrationBuilder.AlterTable(name: "T").Annotation("x", 1);',
               'migrationBuilder.EnsureSchema(name: "s");']:
        a = analyze_up(up)
        assert 'unlisted-op' in a['kinds'] and a['banned'] and classify(a) == 'manual', (up, a)
    # 既存の表への一意 index は manual、同じ migration で作る表への一意 index と非一意 index は auto
    uq_existing = 'migrationBuilder.CreateIndex(name: "IX", table: "T", column: "X", unique: true);'
    a = analyze_up(uq_existing)
    assert a['kinds'] == ['create-index'] and a['banned'] and classify(a) == 'manual', a
    uq_created = ('migrationBuilder.CreateTable(name: "N", columns: table => new { }, constraints: table => { });'
                  'migrationBuilder.CreateIndex(name: "IX", table: "N", column: "X", unique: true);')
    assert classify(analyze_up(uq_created)) == 'auto'
    assert classify(analyze_up('migrationBuilder.CreateIndex(name: "IX", table: "T", column: "X");')) == 'auto'
    assert classify(analyze_up(ok_up)) == 'auto'
    assert classify(analyze_up(auth_up)) == 'manual'
    assert classify(analyze_up('')) == 'manual'  # kinds が空なら auto にしない
    # 方針：凍結済みは manual、以後の auto は classify が auto のときだけ（manual はいつでも可）、autoCandidate は凍結済みだけ
    frozen = {'id': FROZEN_MANUAL_LAST, 'class': 'auto'}
    assert any('manual' in e for e in check_policy_with([frozen], {FROZEN_MANUAL_LAST: analyze_up(ok_up)}))
    careful = {'id': '20991231000000_X', 'class': 'manual'}
    assert check_policy_with([careful], {careful['id']: analyze_up(ok_up)}) == []
    unsafe = {'id': '20991231000000_X', 'class': 'auto'}
    assert any('検査結果' in e for e in check_policy_with([unsafe], {unsafe['id']: analyze_up(auth_up)}))
    later_ok = {'id': '20991231000000_X', 'class': 'auto'}
    assert check_policy_with([later_ok], {later_ok['id']: analyze_up(ok_up)}) == []
    assert any('autoCandidate' in e for e in check_policy_with([dict(later_ok, autoCandidate=True)], {later_ok['id']: analyze_up(ok_up)}))

    # fail closed：migrationBuilder の使い方が認識できる呼び出しだけでなければ、許可の操作と併記しても manual
    hidden = {
        '入れ子の generic': 'migrationBuilder.AlterColumn<Nullable<int>>(name: "Y", table: "T");',
        '別名': 'var b = migrationBuilder; b.DropTable(name: "T");',
        'helper へ受け渡し': 'Helper(migrationBuilder);',
        '呼び出しでない参照': 'var p = migrationBuilder.ActiveProvider;',
        'メソッドの参照': 'Action<string> drop = migrationBuilder.DropSchema;',
        '補間文字列': 'var s = $"{Helper(migrationBuilder)}";',
        '文字列内の // の後': 'var u = "http://x"; migrationBuilder.DropTable(name: "T");',
        '文字列内の /* の後': 'var u = "/*"; migrationBuilder.DropTable(name: "T"); var v = "*/";',
        '位置引数': 'migrationBuilder.CreateIndex("IX", "AspNetUsers", "X");',
        '表名が定数': 'migrationBuilder.AddColumn<string>(name: "Y", table: Users, nullable: true);',
        '表名が逐語文字列': 'migrationBuilder.AddColumn<string>(name: "Y", table: @"AspNetUsers", nullable: true);',
        'unique がリテラルでない': 'migrationBuilder.CreateIndex(name: "IX", table: "T", column: "X", unique: (true));',
    }
    for label, extra in hidden.items():
        a = analyze_up(ok_up + '\n' + extra)
        assert a['banned'] and classify(a) == 'manual', (label, a)
    # 読めない引数は禁止側だけに足す（kinds は変えないので、適用済みの位置引数の宣言は一致したまま）
    a = analyze_up('migrationBuilder.CreateIndex("IX", "T", "X");')
    assert a['kinds'] == ['create-index'] and classify(a) == 'manual', a
    # 誤検出しない：Up の引数宣言・入れ子の generic の許可操作・文字列やコメント内の語
    for up in ['MigrationBuilder migrationBuilder)\n{ ' + ok_up + ' }',
               'migrationBuilder.AddColumn<Dictionary<string, List<int>>>(name: "X", table: "T", nullable: true);',
               ok_up.replace('type: "TEXT"', 'type: "TEXT", comment: "migrationBuilder) // $\\"x"'),
               '/* migrationBuilder */ ' + ok_up + ' // Helper(migrationBuilder)']:
        a = analyze_up(up)
        assert a['kinds'] == ['add-nullable-column'] and classify(a) == 'auto', (up, a)
    # Up/Down の切り出し：Down が先に書かれていても Up() の中身を解析する
    sig = 'protected override void {}(MigrationBuilder migrationBuilder) {{ {} }}\n'
    drop_t = 'migrationBuilder.DropTable(name: "T");'
    up, down = split_up_down('void H() { ' + ok_up + ' }\n' + sig.format('Down', ok_up) + sig.format('Up', drop_t))
    assert 'DropTable' in up and 'DropTable' not in down, (up, down)

    # CHECK の拡大は、IN の一覧を伏せた残りが同一で、全ての一覧が上位集合で、否定などを通らない場合だけ
    def chk_sql(sql):
        return 'migrationBuilder.AddCheckConstraint(name: "CK", table: "T", sql: ' + sql + ');'

    def widen_kinds(old, new, quote=True):
        q = json.dumps if quote else str
        return analyze_up(drop + chk_sql(q(new)), drop + chk_sql(q(old)))

    not_widening = {
        '2つ目の一覧の縮小': ("R IN (0,1) AND C IN ('seconds','minutes')", "R IN (0,1,2) AND C IN ('seconds')"),
        '条件の追加': ("K IN ('A','B')", "K IN ('A','B','C') AND N > 0"),
        'NOT IN': ("K NOT IN ('A','B')", "K NOT IN ('A','B','C')"),
        '小文字の not in': ("K not in ('A')", "K not in ('A','B')"),
        '列の入れ替え': ("K IN ('A','B')", "Other IN ('A','B')"),
        'NOT で囲む': ("NOT (K IN ('A'))", "NOT (K IN ('A','B'))"),
        'IN の結果を比較': ("(K IN ('A')) = 0", "(K IN ('A','B')) = 0"),
        '比較が先行': ("0 = (K IN ('A'))", "0 = (K IN ('A','B'))"),
        'CASE の中': ("CASE WHEN K IN ('A') THEN 0 ELSE 1 END", "CASE WHEN K IN ('A','B') THEN 0 ELSE 1 END"),
        '関数の引数': ("abs(K IN ('A'))", "abs(K IN ('A','B'))"),
        '文字列内の IN': ("K = 'IN (1)'", "K = 'IN (1,2)'"),
        'CASE の条件の途中': ("CASE WHEN X AND K IN (1) AND Y THEN 0 ELSE 1 END", "CASE WHEN X AND K IN (1,2) AND Y THEN 0 ELSE 1 END"),
        '小文字の case': ("case when X or (K IN (1)) or Y then 0 else 1 end", "case when X or (K IN (1,2)) or Y then 0 else 1 end"),
        'BETWEEN の上限': ("N BETWEEN 0 AND K IN (1)", "N BETWEEN 0 AND K IN (1,2)"),
        'NOT BETWEEN の上限': ("N NOT BETWEEN 0 AND K IN (1)", "N NOT BETWEEN 0 AND K IN (1,2)"),
        '副問合せ': ("K IN (SELECT A FROM U)", "K IN (SELECT A, B FROM U)"),
    }
    for label, (old, new) in not_widening.items():
        a = widen_kinds(old, new)
        assert a['kinds'] == ['check-change'] and classify(a) == 'manual', (label, a)
    named = 'migrationBuilder.{}CheckConstraint(name: {}, table: "T"{});'
    a = analyze_up(named.format('Drop', 'A', '') + named.format('Add', 'B', ', sql: "K IN (1,2)"'),
                   named.format('Add', 'A', ', sql: "K IN (1)"'))
    assert classify(a) == 'manual', ('制約名が定数', a)
    a = widen_kinds('"K IN (\'A\')"', '"K IN (\'A\',\'B\')" + " AND N > 0"', quote=False)
    assert a['kinds'] == ['check-change'], ('連結した sql', a)
    for old, new in [("\"S\" IN ('A') AND \"V\">0", "\"S\" IN ('A','B') AND \"V\">0"),
                     ("R IN (0,1) AND C IN ('s')", "R IN (0,1,2) AND C IN ('s','m')"),
                     ("S <> 'CASE BETWEEN' AND K IN (1)", "S <> 'CASE BETWEEN' AND K IN (1,2)"),
                     ("X IS NOT NULL AND (K IN ('A') OR (N IN (1) AND M > 0))", "X IS NOT NULL AND (K IN ('A','B') OR (N IN (1,2) AND M > 0))")]:
        a = widen_kinds(old, new)
        assert a['kinds'] == ['check-widen-rebuild'] and classify(a) == 'auto', (old, a)
    # 認証表は `table :` でも大文字小文字が違っても検出する
    for up in [auth_up.replace('table:', 'table :'), auth_up.replace('AspNetUsers', 'aspnetusers')]:
        a = analyze_up(up)
        assert not a['authSafe'] and classify(a) == 'manual', (up, a)
    a = analyze_up(uq_existing.replace('unique:', 'unique :'))
    assert 'CreateIndex(unique・既存の表)' in a['banned'] and classify(a) == 'manual', a
    # NOT NULL で実質の既定値が無い列は auto にしない（文字列の中の語は見ない）
    for extra in ['nullable: false, defaultValue: null', 'nullable : false, defaultValue : (string)null',
                  'nullable: false, defaultValue: default', 'nullable: false, defaultValueSql: "NULL"',
                  'nullable: false, comment: "nullable: true"', 'nullable: false, comment: "defaultValue: 0"']:
        a = analyze_up('migrationBuilder.AddColumn<string>(name: "X", table: "T", ' + extra + ');')
        assert a['kinds'] == ['add-required-column'] and classify(a) == 'manual', (extra, a)
    for extra in ['nullable : true', 'nullable: false, defaultValue: ""', 'nullable: false, defaultValueSql: "0"']:
        assert classify(analyze_up('migrationBuilder.AddColumn<string>(name: "X", table: "T", ' + extra + ');')) == 'auto', extra
    # 呼び出しの存在確認はコメントと文字列を数えない
    assert mentions_call('x.ApplyPreMigrate(a);', 'ApplyPreMigrate')
    for text in ['// ApplyPreMigrate(a)', '/* ApplyPreMigrate( */', 'var s = "ApplyPreMigrate(";', 'NoApplyPreMigrate(a);']:
        assert not mentions_call(text, 'ApplyPreMigrate'), text


if __name__ == '__main__':
    if len(sys.argv) == 2:
        mid = sys.argv[1]
        a = analyze_file(mid)
        print(json.dumps({'id': mid, 'class': classify(a),
                          'kinds': a['kinds'], 'rebuildTables': a['rebuildTables'], 'authSafe': a['authSafe'], 'sha256': sha256(mid)},
                         ensure_ascii=False, indent=2))
        print('# class は静的検査の結果。auto と書けるのはこれが auto のときだけ。禁止操作:', a['banned'] or 'なし', file=sys.stderr)
    else:
        selftest()
        print('migration分類の検査部品: セルフテスト合格')
