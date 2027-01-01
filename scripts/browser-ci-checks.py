#!/usr/bin/env python3
"""ブラウザーCIの局所的な契約検査（YAML一般の妥当性検査ではない）。"""
from pathlib import Path
import re
import unittest

WORKFLOW = Path(__file__).resolve().parents[1] / '.github/workflows/main-integration.yml'

class BrowserCiChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.workflow = WORKFLOW.read_text()
        # ブラウザー検査は所要時間のため並列4ジョブに分割している。契約は4ジョブの合算（と各ジョブ）に対して保つ。
        # 割当の方針：イベント系（event-admin・今後のtimetable・設問・担当管理者など）とプロフィール保存系は
        # acceptance-browser-events へ、認証・アカウント系の集中検査は acceptance-browser-focused へ置く。
        after = cls.workflow.split('  acceptance-browser:\n', 1)[1]
        # 当日進行系（PROGRESS_*）は focused の所要（実測15分31秒）を抑えるため acceptance-browser-progress へ置く。
        cls.job_main, rest = after.split('  acceptance-browser-focused:\n', 1)
        cls.job_focused, rest = rest.split('  acceptance-browser-progress:\n', 1)
        cls.job_progress, cls.job_events = rest.split('  acceptance-browser-events:\n', 1)
        cls.jobs = (cls.job_main, cls.job_focused, cls.job_progress, cls.job_events)
        cls.browser_jobs = cls.job_main + cls.job_focused + cls.job_progress + cls.job_events
        cls.job = cls.job_main + cls.job_focused + cls.job_progress + cls.job_events

    def test_integration_split_covers_all_checks(self):
        # 統合検査は所要時間のため並列2ジョブに分割している。検査は2ジョブのどちらかで必ず1回だけ実行し、条件は同じ判定を保つ。
        head = self.workflow.split('  acceptance-browser:\n', 1)[0]
        main, dotnet = head.split('  integration-checks-dotnet:\n', 1)
        # migration自動化で Hosting 検査が増え、main側は約11分で12分に届いたため20分（PR③）。
        # dotnet側は成功でも約14〜17分になり、16分を超えて取消されたため25分（#399）。
        # main側も遅いrunnerで13〜20分に達し、20分で打ち切られたため30分（統合PR）。
        for job, limit in ((main, 30), (dotnet, 25)):
            self.assertIn(f'    timeout-minutes: {limit}\n', job)
            self.assertNotIn('needs:', job)
            self.assertNotIn('continue-on-error', job)
            self.assertIn('id: scope\n', job)
            self.assertIn('python3 scripts/test-scope.py', job)
            self.assertIn('fetch-depth: 2', job)
            self.assertNotIn('download-artifact', job)
        self.assertNotIn('upload-artifact', head)
        runs = re.findall(r'dotnet run --project (tests/Sem\.[A-Za-z.]+\.Checks) -c Release', head)
        # scripts/run-dotnet-checks.sh（ビルド1回→並列）へ渡した検査名も、従来の `dotnet run` と同じく1回ずつ数える。
        for block in re.findall(r'scripts/run-dotnet-checks\.sh \d+ \\\n((?:\s+Sem\.[A-Za-z.]+\.Checks(?:@\w+)?(?: \\)?\n)+)', head):
            runs += ['tests/' + n for n in re.findall(r'Sem\.[A-Za-z.]+\.Checks(?:@\w+)?', block)]
        # EventAdmin は独立した3区画（core・admin・notify）に分けて並列に流す（手順3）。3区画が揃っていること。
        self.assertEqual(sorted(r for r in runs if 'EventAdmin' in r), ['tests/Sem.EventAdmin.Checks@admin', 'tests/Sem.EventAdmin.Checks@core', 'tests/Sem.EventAdmin.Checks@notify'])
        # 重い検査の区画分割（手順3・追加）。区画が欠けると検査が黙って減るため、一覧を固定する。
        for project, parts in {'Hosting': ['backup', 'core', 'migration'], 'EventEntry': ['a', 'b'], 'Push': ['a', 'b']}.items():
            self.assertEqual(sorted(r for r in runs if '.%s.' % project in r), sorted('tests/Sem.%s.Checks@%s' % (project, x) for x in parts))
        self.assertEqual(len(runs), len(set(runs)))
        self.assertEqual(len(runs), 39)  # アカウント削除 Sem.AccountDeletion.Checks を追加。 認可の既定拒否検査 Sem.Authorization.Checks を追加。 WP25 PR⑤：Sem.Notification.Checks を integration-checks の専用stepへ追加。メール設定③：Sem.MailSettings.Checks（約20秒）を integration-checks の保存基盤の集中検証へ追加
        for job in (main, dotnet):
            for stage in job.split('      - name: ')[1:]:
                for marker in ('dotnet run --project', 'scripts/run-dotnet-checks.sh'):
                  if marker in stage:
                    self.assertIn('if [[ "${{ steps.scope.outputs.storage }}" == "true" ]]; then', stage)
                    before, after = stage.split('if [[ "${{ steps.scope.outputs.storage }}" == "true" ]]; then', 1)
                    self.assertNotIn(marker, before)
                    self.assertIn('\n          fi\n', after)
                    # fi の後ろ（常時実行の領域）に検査を置かない。
                    self.assertNotIn(marker, after.split('\n          fi\n', 1)[1])

    def test_notification_checks_have_own_timeboxed_step(self):
        # WP25 PR⑤：Push送信・任意通知のPush配信の検査は integration-checks の専用stepで実行し、3分の上限を持つ。保存基盤の判定（storage）に従い、常時実行の領域へは置かない。
        main = self.workflow.split('  integration-checks-dotnet:\n', 1)[0]
        stages = [x for x in main.split('      - name: ')[1:] if 'Sem.Notification.Checks' in x]
        self.assertEqual(len(stages), 1)
        self.assertIn('        timeout-minutes: 5\n', stages[0])  # WP25 PR⑪：日次ダイジェストの検査を足してローカル約70秒になったため、2分→3分  # 実測155〜165秒で3分に届いたため5分（CIの遅い環境で落ちた）。検査の中身は変えない
        self.assertEqual(stages[0].count('scripts/run-dotnet-checks.sh 2 Sem.Notification.Checks@a Sem.Notification.Checks@b'), 1)  # 2区画を別プロセスで並列に実行する
        self.assertIn('if [[ "${{ steps.scope.outputs.storage }}" == "true" ]]; then', stages[0])
        self.assertEqual(self.workflow.count('Sem.Notification.Checks'), 2)

    def test_pinned_matching_browser(self):
        images = set()
        for job in self.jobs:
            image = re.search(r'image: mcr\.microsoft\.com/playwright:v([\d.]+)-noble@sha256:[0-9a-f]{64}', job)
            self.assertIsNotNone(image)
            images.add(image.group(0))
            self.assertIn('playwright@' + image.group(1), job)
            self.assertIn("PLAYWRIGHT_BROWSERS_PATH: /ms-playwright", job)
            self.assertIn('chromium.executablePath()', job)
        self.assertEqual(len(images), 1)

    def test_no_runtime_os_install(self):
        for forbidden in ('--with-deps', 'apt-get', 'playwright install '):
            self.assertNotIn(forbidden, self.job)
        self.assertIn("PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD: '1'", self.job)

    def test_required_checks_preserved(self):
        self.assertIn('  integration-checks:\n', self.workflow)
        self.assertIn('  integration-checks-dotnet:\n', self.workflow)
        # 実測6分38秒（#169）に対し、後続の画面接続の検査step追加で8分を超える見込みのため12分。上限は維持する。
        for job in self.jobs:
            # 集中検査ジョブは step の合計が12分に届いたため20分（step個別のtimeoutは維持）。
            # 当日進行系は別ジョブ（progress）へ分けたため12分。
            # events もサイト設定UI（WP22 PR④）の読取増で step 合計が12分に届くため20分。
            # focused は直近12runの実測が最大19.4分で20分では負荷時に取り消されたため30分、#399で29分11秒に達したため40分。
            limit = 72 if job is self.job_focused else 62 if job is self.job_progress else 52 if job is self.job_events else 44  # 各ジョブに、日本時間の0時またぎの待ち（最大約30分）の32分を足している  # progress：手順5で focused の6 stepを受け持ち約19分のため30分
            self.assertIn(f'    timeout-minutes: {limit}\n', job)
            self.assertNotIn('needs:', job)
        self.assertEqual(self.job.count('run: node scripts/runtime-browser.cjs'), 1)
        self.assertEqual(self.job.count('run: node scripts/ui-inventory-browser.cjs'), 1)
        self.assertNotIn('continue-on-error', self.job)

    def test_bounded_separate_stages(self):
        stages = [x for x in self.job_main.split('      - name: ')[1:7] if not x.startswith('日本時間の0時またぎ')][:5]   # 0時またぎの待ち（32分）は別枠
        self.assertEqual(self.job_main.count('jst-midnight.cjs'), 1)
        self.assertEqual(len(stages), 5)
        for stage in stages:
            if 'dotnet publish' in stage:
                # ビルドは scripts/ci-build-diag.sh（自前の上限270秒＋負荷の記録）経由。step上限(5分)はその上限より長くする。
                self.assertRegex(stage, r'\n        timeout-minutes: 5\n')
                self.assertIn('run: scripts/ci-build-diag.sh dotnet publish ', stage)
            else:
                self.assertRegex(stage, r'\n        timeout-minutes: [12]\n')
        self.assertIn('--fetch-retries=1 --fetch-timeout=30000', self.job)
        self.assertIn('--connect-timeout 1 --max-time 2', self.job)
        self.assertIn('exit 1', self.job_main)
        # 並列ジョブも同じ準備stepを持つ（共有artifactは使わない）。
        for job in (self.job_focused, self.job_progress, self.job_events):
            self.assertIn('--fetch-retries=1 --fetch-timeout=30000', job)
            self.assertIn('id: auth-scope\n', job)
            self.assertIn('python3 scripts/test-scope.py', job)
            self.assertIn('fetch-depth: 2', job)
            self.assertIn('dotnet publish src/Sem.Web -c Release -o /tmp/sem', job)
        self.assertNotIn('download-artifact', self.job)

    def test_build_steps_record_why_when_slow(self):
        # 2026-12-22 main 2345c7a：同じコミットのビルドが他ジョブで32〜43秒のところ、1ジョブだけ2分で打ち切られ、原因の記録が残らなかった。
        # 打ち切りの前に自分で止めて負荷を残すラッパー経由にし、step上限はラッパーの上限より長くする。
        script = (WORKFLOW.parents[2] / 'scripts' / 'ci-build-diag.sh').read_text(encoding='utf-8')
        self.assertIn('CI_BUILD_LIMIT_SECONDS:-270', script)
        self.assertIn('/proc/loadavg', script)
        for job in self.jobs:
            for stage in job.split('      - name: ')[1:]:
                if 'dotnet publish src/Sem.Web' in stage or 'dotnet publish tests/Sem.Authentication.Fixture' in stage:
                    self.assertIn('run: scripts/ci-build-diag.sh dotnet publish ', stage)
                    self.assertRegex(stage, r'\n        timeout-minutes: 5\n')

    def test_split_jobs_cover_all_focused_stages(self):
        # 集中検査は4ジョブのどれかで必ず1回だけ実行する。ジョブ分割で検査を落とさない。
        for key in ('JOIN', 'ACCOUNT_PASSKEY', 'ACCOUNT_EMAIL', 'RECOVERY', 'SETUP', 'ADMIN_USERS', 'PROFILE_SAVE', 'EVENT_ADMIN', 'EVENT_TIMETABLE', 'EVENT_IMPORT', 'EVENT_QUESTIONS', 'EVENT_ENTRY', 'WAITLIST', 'FAULT_RECOVERY', 'PROXY_TIMETABLE', 'EVENT_RELEASE', 'EVENT_ANSWER_COMMENT', 'EVENT_COMMENT_DELETE', 'EVENT_REFRESH', 'RECEPTION_QR', 'RECEPTION_ADMIN', 'RECEPTION_SCAN', 'RECEPTION_MANUAL', 'RECEPTION_CANCEL', 'CHECKIN_ITEMS', 'EVENT_NOTIFICATIONS', 'MANUAL_NOTIFY', 'MY_ACCOUNT', 'BACKUP_SCREEN', 'EVENT_ROLLBACK', 'PROGRESS_PARTICIPANT', 'PROGRESS_ADMIN', 'PROGRESS_RECORD', 'PROGRESS_ESTIMATE', 'PROGRESS_SHORTENING', 'SERVICE_SETTINGS', 'THEME_SETTINGS', 'INVITATION_WRITE', 'PUSH', 'MAIL_SETTINGS', 'MAIL_TEMPLATES', 'ADMIN_NOTIFICATIONS'):
            self.assertEqual(self.job.count("SEM_FOCUSED_%s: '1'" % key), 1, key)
        self.assertEqual(self.job.count('run: node scripts/product-authentication-browser.cjs'), 48)
        self.assertIn('run: node scripts/authentication-native-browser.cjs', self.job_main)
        # 各集中stepはstep個別のtimeoutを持つ（ジョブ全体の上限だけに頼らない）。
        for job in self.jobs:
            for stage in job.split('      - name: ')[1:]:
                if 'node scripts/' in stage or 'dotnet publish' in stage:
                    self.assertRegex(stage, r'\n        timeout-minutes: \d+\n')
        for job in (self.job_focused, self.job_progress, self.job_events):
            self.assertIn('dotnet publish tests/Sem.Authentication.Fixture', job)
        for key in ('PROFILE_SAVE', 'EVENT_ADMIN', 'EVENT_TIMETABLE', 'EVENT_IMPORT', 'EVENT_QUESTIONS', 'EVENT_ENTRY', 'THEME_SETTINGS', 'INVITATION_WRITE'):
            self.assertIn("SEM_FOCUSED_%s: '1'" % key, self.job_events, key)
            self.assertNotIn("SEM_FOCUSED_%s: '1'" % key, self.job_focused, key)
        # 登録の解除UI（EVENT_RELEASE）は events の所要（実測約10分43秒／上限12分）を抑えるため focused に置く。
        self.assertIn("SEM_FOCUSED_EVENT_RELEASE: '1'", self.job_progress)  # 手順5：focused から progress へ移した
        self.assertNotIn("SEM_FOCUSED_EVENT_RELEASE: '1'", self.job_events + self.job_focused)
        # 設問回答だけの更新UI（EVENT_ANSWER_COMMENT。WP17 PR②。PR④のコメント投稿も同じ検査へ追記した。PR⑥のコメント削除は別step）も events の所要を増やさないよう focused に置く。
        self.assertIn("SEM_FOCUSED_EVENT_ANSWER_COMMENT: '1'", self.job_focused)  # 手順5：progress が最長（21分）になったため focused へ戻した
        self.assertNotIn("SEM_FOCUSED_EVENT_ANSWER_COMMENT: '1'", self.job_events + self.job_progress)
        # 管理者によるコメント削除UI（EVENT_COMMENT_DELETE。WP17 PR⑥）は、回答更新・コメント投稿の step が読取の流量待ちで3分の上限に近いため別stepに分け、同じく focused に置く。
        self.assertIn("SEM_FOCUSED_EVENT_COMMENT_DELETE: '1'", self.job_focused)
        self.assertNotIn("SEM_FOCUSED_EVENT_COMMENT_DELETE: '1'", self.job_events)
        # 本人による登録の取り消しUI（SELF_RELEASE）も events の所要を増やさないよう focused に置く（専用step・3分）。
        self.assertIn("SEM_FOCUSED_SELF_RELEASE: '1'", self.job_focused)
        self.assertNotIn("SEM_FOCUSED_SELF_RELEASE: '1'", self.job_events)
        # イベント詳細の自動再取得UI（EVENT_REFRESH。WP18）も events の所要（約9.5分／上限12分）を増やさないよう focused に置く。
        self.assertIn("SEM_FOCUSED_EVENT_REFRESH: '1'", self.job_progress)  # 手順5：focused から progress へ移した
        self.assertNotIn("SEM_FOCUSED_EVENT_REFRESH: '1'", self.job_events + self.job_focused)
        # 本人の受付QR UI（RECEPTION_QR。WP19 PR⑥）も events の所要を増やさないよう focused に置く。
        self.assertIn("SEM_FOCUSED_RECEPTION_QR: '1'", self.job_progress)  # 手順5：focused から progress へ移した
        self.assertNotIn("SEM_FOCUSED_RECEPTION_QR: '1'", self.job_events + self.job_focused)
        # 管理者のチェックインタブUI（RECEPTION_ADMIN。WP19 PR⑦）も events の所要を増やさないよう focused に置く。
        self.assertIn("SEM_FOCUSED_RECEPTION_ADMIN: '1'", self.job_focused)
        self.assertNotIn("SEM_FOCUSED_RECEPTION_ADMIN: '1'", self.job_events)
        # 管理者のQR読取り→受付完了UI（RECEPTION_SCAN。WP19 PR⑧）も events の所要を増やさないよう focused に置く。
        self.assertIn("SEM_FOCUSED_RECEPTION_SCAN: '1'", self.job_focused)
        self.assertNotIn("SEM_FOCUSED_RECEPTION_SCAN: '1'", self.job_events)
        # 管理者の手動受付UI（RECEPTION_MANUAL。WP19 PR⑨）も events の所要を増やさないよう focused に置く。
        self.assertIn("SEM_FOCUSED_RECEPTION_MANUAL: '1'", self.job_focused)
        self.assertNotIn("SEM_FOCUSED_RECEPTION_MANUAL: '1'", self.job_events)
        # 管理者の受付取消UI（RECEPTION_CANCEL。WP19 PR⑩）も events の所要を増やさないよう focused に置く。
        self.assertIn("SEM_FOCUSED_RECEPTION_CANCEL: '1'", self.job_focused)
        self.assertNotIn("SEM_FOCUSED_RECEPTION_CANCEL: '1'", self.job_events)
        # 管理者の任意通知UI（MANUAL_NOTIFY。WP25 PR④）も events の所要を増やさないよう focused に置く。
        self.assertIn("SEM_FOCUSED_MANUAL_NOTIFY: '1'", self.job_focused)
        self.assertNotIn("SEM_FOCUSED_MANUAL_NOTIFY: '1'", self.job_events + self.job_progress)
        # 当日進行の参加者表示UI（PROGRESS_PARTICIPANT。WP20 PR⑥）も focused の所要を抑えるため acceptance-browser-progress に置く。
        self.assertIn("SEM_FOCUSED_PROGRESS_PARTICIPANT: '1'", self.job_progress)
        self.assertNotIn("SEM_FOCUSED_PROGRESS_PARTICIPANT: '1'", self.job_focused + self.job_events)
        # 当日進行の管理者表示UI（PROGRESS_ADMIN。WP20 PR⑦）も focused の所要を抑えるため acceptance-browser-progress に置く。
        self.assertIn("SEM_FOCUSED_PROGRESS_ADMIN: '1'", self.job_progress)
        self.assertNotIn("SEM_FOCUSED_PROGRESS_ADMIN: '1'", self.job_focused + self.job_events)
        # 当日進行の記録UI（PROGRESS_RECORD。WP20 PR⑧）も focused の所要を抑えるため acceptance-browser-progress に置く。
        self.assertIn("SEM_FOCUSED_PROGRESS_RECORD: '1'", self.job_progress)
        self.assertNotIn("SEM_FOCUSED_PROGRESS_RECORD: '1'", self.job_focused + self.job_events)
        # 当日進行の当日見積UI（PROGRESS_ESTIMATE。WP20 PR⑨）も focused の所要を抑えるため acceptance-browser-progress に置く。
        self.assertIn("SEM_FOCUSED_PROGRESS_ESTIMATE: '1'", self.job_progress)
        self.assertNotIn("SEM_FOCUSED_PROGRESS_ESTIMATE: '1'", self.job_focused + self.job_events)
        # 当日進行の短縮案の承認UI（PROGRESS_SHORTENING。WP20 PR⑩）も focused の所要を抑えるため acceptance-browser-progress に置く。
        self.assertIn("SEM_FOCUSED_PROGRESS_SHORTENING: '1'", self.job_progress)
        self.assertNotIn("SEM_FOCUSED_PROGRESS_SHORTENING: '1'", self.job_focused + self.job_events)

    def test_focused_reception_qr_stage_bounded(self):
        # 本人の受付QR UI（WP19 PR⑥）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。実測は約20〜30秒（目標90秒以内）。
        stage = self.browser_jobs.split("      - name: 本人の「自分のチェックインQR」UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_RECEPTION_QR: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.browser_jobs.count('SEM_FOCUSED_RECEPTION_QR'), 1)  # 配置はジョブ間で動かせる（手順5）。全ジョブで1回だけを確認

    def test_focused_reception_scan_stage_bounded(self):
        # 管理者のQR読取り→受付対応の確認→受付完了UI（WP19 PR⑧）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。実測は約10〜30秒（目標90秒以内）。読取り（ユーザー別60回/分・無効読取20回/10分）と受付完了（ユーザー別30回/分）は検査の操作数が十分に下回る。
        stage = self.job_focused.split("      - name: 管理者のQR読取り→受付対応の確認→受付完了UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_RECEPTION_SCAN: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_RECEPTION_SCAN'), 1)
        self.assertNotIn('SEM_FOCUSED_RECEPTION_SCAN', self.job_main + self.job_progress + self.job_events)

    def test_focused_anonymous_surface_and_session_stages_bounded(self):
        # 未ログインの公開面と、セッション切れ・失敗・二重押しの参加登録も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。実測は10秒未満。
        for name in ('SEM_FOCUSED_ANON_SURFACE', 'SEM_FOCUSED_UX_SESSION', 'SEM_FOCUSED_FAULT_RECOVERY'):
            self.assertEqual(self.job_focused.count(name), 1)
            self.assertNotIn(name, self.job_main + self.job_progress + self.job_events)
            stage = self.job_focused.split(name, 1)[0].rsplit('      - name: ', 1)[1]
            self.assertRegex(self.job_focused.split(name, 1)[1].split('      - name: ', 1)[0], r'run: node scripts/product-authentication-browser.cjs')
            self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
            self.assertRegex(stage, r'\n        timeout-minutes: 3\n')

    def test_focused_reception_manual_stage_bounded(self):
        # 管理者の手動受付UI（WP19 PR⑨）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。実測は約10〜30秒（目標90秒以内）。受付完了（ユーザー別30回/分）は検査の操作数が十分に下回る。
        stage = self.job_focused.split("      - name: 管理者の手動受付UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_RECEPTION_MANUAL: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_RECEPTION_MANUAL'), 1)
        self.assertNotIn('SEM_FOCUSED_RECEPTION_MANUAL', self.job_main + self.job_progress + self.job_events)

    def test_focused_reception_cancel_stage_bounded(self):
        # 管理者の受付取消UI（WP19 PR⑩）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。実測は約10〜30秒（目標90秒以内）。取消（ユーザー別30回/分）・受付完了は検査の操作数が十分に下回る。
        stage = self.job_focused.split("      - name: 管理者の受付取消UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_RECEPTION_CANCEL: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_RECEPTION_CANCEL'), 1)
        # イベントの「あなたへの通知」タブ（T65 PR-4）も focused の専用stepで1回だけ実行する。
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_EVENT_NOTIFICATIONS'), 1)
        self.assertNotIn('SEM_FOCUSED_EVENT_NOTIFICATIONS', self.job_main + self.job_progress + self.job_events)
        self.assertNotIn('SEM_FOCUSED_RECEPTION_CANCEL', self.job_main + self.job_progress + self.job_events)

    def test_focused_manual_notify_stage_bounded(self):
        # 管理者の任意通知UI（WP25 PR④）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。実測は約15秒（目標90秒以内）。送信（ユーザー別5回/分）・プレビュー（ユーザー別30回/分）は、実サーバーへ届く操作数を送信4回・プレビュー5回程度に抑え、残りは応答の注入で確かめる。
        stage = self.job_focused.split("      - name: 管理者の任意通知UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_MANUAL_NOTIFY: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_MANUAL_NOTIFY'), 1)
        self.assertNotIn('SEM_FOCUSED_MANUAL_NOTIFY', self.job_main + self.job_progress + self.job_events)

    def test_focused_mail_settings_stage_bounded(self):
        # メール送信設定の管理画面（MAIL-SETTINGS-WEB-DESIGN 10章④）は acceptance-browser-focused の専用stepで実行し、個別の上限（3分。ローカル実測は約1分）を持つ。
        # 合成認証ホスト（偽SMTP・合成の名前解決表）と仮想認証器を使い、実SMTP・実メールには接続しない。ジョブ全体の上限（30分）は変えない。
        stage = self.job_focused.split("      - name: メール送信設定の管理画面（#/admin/mail", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_MAIL_SETTINGS: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn('SEM_AUTH_FIXTURE_DLL: /tmp/sem-auth-fixture/Sem.Authentication.Fixture.dll', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_MAIL_SETTINGS'), 1)
        self.assertNotIn('SEM_FOCUSED_MAIL_SETTINGS', self.job_main + self.job_progress + self.job_events)
        self.assertIn('    timeout-minutes: 72\n', self.job_focused)

    def test_focused_mail_templates_stage_bounded(self):
        # メール文面の編集画面（T30 第4段）は acceptance-browser-focused の専用stepで実行し、個別の上限（4分）を持つ。実製品ホスト・合成DB・仮想認証器だけを使い、メールは送らない。ジョブ全体の上限（40分）は変えない。
        stage = self.job_focused.split("      - name: メール文面の編集画面（#/admin/mail-templates", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_MAIL_TEMPLATES: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 4\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn('SEM_AUTH_FIXTURE_DLL: /tmp/sem-auth-fixture/Sem.Authentication.Fixture.dll', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_MAIL_TEMPLATES'), 1)
        self.assertNotIn('SEM_FOCUSED_MAIL_TEMPLATES', self.job_main + self.job_progress + self.job_events)
        self.assertIn('    timeout-minutes: 72\n', self.job_focused)

    def test_focused_admin_notifications_stage_bounded(self):
        # 管理者向け通知の設定画面は acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。実製品ホスト・合成DB・仮想認証器。メール・Pushは送らない。
        stage = self.job_focused.split("      - name: 管理者向け通知の設定画面（#/admin/admin-notifications", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_ADMIN_NOTIFICATIONS: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_ADMIN_NOTIFICATIONS'), 1)
        self.assertNotIn('SEM_FOCUSED_ADMIN_NOTIFICATIONS', self.job_main + self.job_progress + self.job_events)

    def test_migration_startup_stage_bounded(self):
        # migration起動統合（自動適用の設計 PR③）は acceptance-browser-focused の専用stepで実行し、個別の上限（3分。ローカル実測は約35秒）を持つ。合成ホストは tests の Sem.Hosting.Checks を発行して使う。
        stage = self.job_focused.split('      - name: migration起動統合（', 1)[1].split('      - name: ', 1)[0]
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/migration-startup-browser.cjs', stage)
        self.assertIn('SEM_HOSTING_CHECKS_DLL: /tmp/sem-hosting-checks/Sem.Hosting.Checks.dll', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertIn('dotnet publish tests/Sem.Hosting.Checks -c Release -o /tmp/sem-hosting-checks', self.job_focused)
        self.assertEqual(self.job.count('run: node scripts/migration-startup-browser.cjs'), 1)

    def test_migration_web_stage_bounded(self):
        # 保留時のWeb（自動適用の設計 PR⑤）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。起動統合と同じ合成ホストの発行物を使い、その後に置く。
        stage = self.job_focused.split('      - name: 保留時のWeb（', 1)[1].split('      - name: ', 1)[0]
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn("SEM_FOCUSED_MIGRATION_WEB: '1'", stage)
        self.assertIn('run: node scripts/migration-web-browser.cjs', stage)
        self.assertIn('SEM_HOSTING_CHECKS_DLL: /tmp/sem-hosting-checks/Sem.Hosting.Checks.dll', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertLess(self.job_focused.index('dotnet publish tests/Sem.Hosting.Checks'), self.job_focused.index('run: node scripts/migration-web-browser.cjs'))
        self.assertEqual(self.job.count('SEM_FOCUSED_MIGRATION_WEB'), 1)

    def test_first_setup_screen_stage_bounded(self):
        # 初回設定の画面（FIRST-SETUP-WEB-DESIGN PR⑤）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。実製品ホストを合成の空の一時配置で起動し、③以降は検査プロジェクトの合成ホスト（偽SMTP）で起動する。
        stage = self.job_focused.split('      - name: 初回設定の画面（', 1)[1].split('      - name: ', 1)[0]
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn("SEM_FOCUSED_FIRST_SETUP: '1'", stage)
        self.assertIn('SEM_PRODUCT_DLL: /tmp/sem/Sem.Web.dll', stage)
        self.assertIn('run: node scripts/first-setup-browser.cjs', stage)
        self.assertIn('SEM_HOSTING_CHECKS_DLL: /tmp/sem-hosting-checks/Sem.Hosting.Checks.dll', stage)
        self.assertLess(self.job_focused.index('dotnet publish tests/Sem.Hosting.Checks'), self.job_focused.index('run: node scripts/first-setup-browser.cjs'))
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job.count('SEM_FOCUSED_FIRST_SETUP'), 1)
        self.assertEqual(self.job.count('run: node scripts/first-setup-browser.cjs'), 1)

    def test_focused_backup_screen_stage_bounded(self):
        # 日次バックアップの管理画面（PR6）も acceptance-browser-focused の専用stepで実行し、個別の上限（4分。実測は約85秒で、読取の流量待ちを含む）を持つ。時刻設定は実サーバー・合成DBへ保存し、手動実行は応答の注入で確かめる（実バックアップは作らない）。
        stage = self.browser_jobs.split("      - name: 日次バックアップの管理画面", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_BACKUP_SCREEN: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 4\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.browser_jobs.count('SEM_FOCUSED_BACKUP_SCREEN'), 1)  # 配置はジョブ間で動かせる（手順5）。全ジョブで1回だけを確認

    def test_focused_event_rollback_stage_bounded(self):
        # イベント単位ロールバックの画面（T57 PR④）も acceptance-browser-focused の専用stepで実行し、個別の上限（4分）を持つ。応答は注入し、実ロールバック・実メール・実Pushは行わない。
        stage = self.browser_jobs.split("      - name: イベントのロールバック画面", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_ROLLBACK: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 4\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.browser_jobs.count('SEM_FOCUSED_EVENT_ROLLBACK'), 1)  # 配置はジョブ間で動かせる（手順5）。全ジョブで1回だけを確認

    def test_focused_proxy_timetable_stage_bounded(self):
        # タイムテーブルの「代理で操作」モード（T28 PR28-1〜3）も acceptance-browser-focused の専用stepで実行し、個別の上限（5分）を持つ。他のjob・既存の代理登録UIのstepへは混ぜない。
        stage = self.job_focused.split("      - name: 代理で操作（イベント詳細のタイムテーブル", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_PROXY_TIMETABLE: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 5\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_PROXY_TIMETABLE'), 1)
        self.assertNotIn('SEM_FOCUSED_PROXY_TIMETABLE', self.job_main + self.job_progress + self.job_events)

    def test_focused_progress_participant_stage_bounded(self):
        # 当日進行の参加者表示UI（WP20 PR⑥）も acceptance-browser-progress の専用stepで実行し、個別の上限（3分）を持つ。実測は約60秒（目標90秒以内。実時間の待ちは非表示・編集中・管理者の間隔の観測だけ）。進行のGET（ユーザー別60回/分・IP別600回/分）は検査の操作数が十分に下回る。
        stage = self.job_progress.split("      - name: 当日進行の参加者表示UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_PROGRESS_PARTICIPANT: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_progress.count('SEM_FOCUSED_PROGRESS_PARTICIPANT'), 1)
        self.assertNotIn('SEM_FOCUSED_PROGRESS_PARTICIPANT', self.job_main + self.job_focused + self.job_events)

    def test_focused_progress_admin_stage_bounded(self):
        # 当日進行の管理者表示UI（WP20 PR⑦）も acceptance-browser-progress の専用stepで実行し、個別の上限（3分）を持つ。実測は約30秒（目標90秒以内。実時間の待ちは短い）。画面からの書込み（POST等）は一度も出さない読取専用の検査。
        stage = self.job_progress.split("      - name: 当日進行の管理者表示UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_PROGRESS_ADMIN: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_progress.count('SEM_FOCUSED_PROGRESS_ADMIN'), 1)
        self.assertNotIn('SEM_FOCUSED_PROGRESS_ADMIN', self.job_main + self.job_focused + self.job_events)

    def test_focused_progress_record_stage_bounded(self):
        # 当日進行の記録UI（WP20 PR⑧）も acceptance-browser-progress の専用stepで実行し、個別の上限（3分）を持つ。実測は目標90秒以内。記録API（ユーザー別30回/分・IP別240回/分）は検査が数えて超えない。
        stage = self.job_progress.split("      - name: 当日進行の記録UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_PROGRESS_RECORD: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_progress.count('SEM_FOCUSED_PROGRESS_RECORD'), 1)
        self.assertNotIn('SEM_FOCUSED_PROGRESS_RECORD', self.job_main + self.job_focused + self.job_events)

    def test_focused_progress_estimate_stage_bounded(self):
        # 当日進行の当日見積UI（WP20 PR⑨）も acceptance-browser-progress の専用stepで実行し、個別の上限（3分）を持つ。実測は約60秒。見積API（ユーザー別30回/分・IP別240回/分）は検査が実サーバーへ届いた分を数えて超えない。
        stage = self.job_progress.split("      - name: 当日進行の当日見積UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_PROGRESS_ESTIMATE: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_progress.count('SEM_FOCUSED_PROGRESS_ESTIMATE'), 1)
        self.assertNotIn('SEM_FOCUSED_PROGRESS_ESTIMATE', self.job_main + self.job_focused + self.job_events)

    def test_focused_progress_shortening_stage_bounded(self):
        # 当日進行の短縮案の承認UI（WP20 PR⑩）も acceptance-browser-progress の専用stepで実行し、個別の上限（3分）を持つ。承認API（ユーザー別10回/分・IP別120回/分）は検査が実サーバーへ届いた分を数えて超えない。
        stage = self.job_progress.split("      - name: 当日進行の短縮案の承認UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_PROGRESS_SHORTENING: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_progress.count('SEM_FOCUSED_PROGRESS_SHORTENING'), 1)
        self.assertNotIn('SEM_FOCUSED_PROGRESS_SHORTENING', self.job_main + self.job_focused + self.job_events)

    def test_focused_push_stage_bounded(self):
        # Push許可UI（WP24 PR④）は acceptance-browser-progress の専用stepで実行し、個別の上限（3分）を持つ。実測は約50秒（ローカル。設定の再起動3回・自動再取得の実時間8.6秒・unsubscribe打切りの実時間2秒を含む）。
        # 実Pushサービス（FCM等）へは接続しない（ブラウザーのPush APIは差し替えで数え、外部通信0を検査する）。VAPID公開鍵は実行ごとに検査側で合成して環境変数で渡し、固定鍵を持たない。
        stage = self.job_progress.split("      - name: Push許可UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_PUSH: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 6\n')  # T40 PR-4：端末管理（13b）は意図した窓待ち（約1分＋入室ごと）を含むため3分→6分
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertNotIn('SEM_PUSH_VAPID_PUBLIC_KEY', self.job)
        self.assertEqual(self.job_progress.count('SEM_FOCUSED_PUSH'), 1)
        self.assertNotIn('SEM_FOCUSED_PUSH', self.job_main + self.job_focused + self.job_events)

    def test_focused_reception_admin_stage_bounded(self):
        # 管理者のチェックインタブUI（WP19 PR⑦。読取専用）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。実測は約25〜40秒（目標90秒以内）。受付一覧のGET（IP別120回/分・ユーザー別60回/分）と読取（IP別180回/分）は検査が数えて超えない。
        stage = self.job_focused.split("      - name: 管理者の「チェックイン」タブUI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_RECEPTION_ADMIN: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_RECEPTION_ADMIN'), 1)
        self.assertNotIn('SEM_FOCUSED_RECEPTION_ADMIN', self.job_main + self.job_progress + self.job_events)

    def test_focused_event_refresh_stage_bounded(self):
        # イベント詳細の自動再取得UI（WP18）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。間隔・非表示の観測は実時間を使うため、実測約80秒。
        stage = self.browser_jobs.split("      - name: イベント詳細の自動再取得UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_REFRESH: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.browser_jobs.count('SEM_FOCUSED_EVENT_REFRESH'), 1)  # 配置はジョブ間で動かせる（手順5）。全ジョブで1回だけを確認

    def test_focused_profile_save_stage_bounded(self):
        # プロフィール保存UI（WP06 PR③）は製品APIの流量制限（ユーザー別）を避ける待ちを含むため、個別の上限を持つ専用stepで実行する。
        stage = self.job_events.split("      - name: プロフィールの文面保存", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_PROFILE_SAVE: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: [1-5]\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)

    def test_focused_event_admin_stage_bounded(self):
        # イベント作成UI（WP09 PR①）は専用stepで実行し、個別の上限（5分）を持つ。サービス管理のプリセット（WP11 PR②）・プロフィールの追加設問（WP13 PR④）の検査も同じstepに統合する（実測約2.5分）。イベント系はacceptance-browser-eventsへ置く。
        stage = self.job_events.split("      - name: イベント作成UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_ADMIN: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: [3-7]\n')  # WP22 PR④でサイト設定の取得GETが画面の開き直しごとに1回増え、読取の流量待ちを含め実測約4.5分（従来約3.5分）のため上限を7分にした
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        for name in ('acceptance-browser', 'acceptance-browser-focused', 'acceptance-browser-progress', 'acceptance-browser-events'):
            self.assertEqual(self.workflow.count('  %s:\n' % name), 1, name)

    def test_focused_event_timetable_stage_bounded(self):
        # タイムテーブル編集UI（WP12 PR③）はジョブを増やさず、acceptance-browser-events の専用stepで実行し、個別の上限（3分）を持つ。
        stage = self.job_events.split("      - name: タイムテーブル編集UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_TIMETABLE: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_events.count('SEM_FOCUSED_EVENT_TIMETABLE'), 1)
        self.assertNotIn('SEM_FOCUSED_EVENT_TIMETABLE', self.job_main + self.job_focused + self.job_progress)

    def test_focused_event_import_stage_bounded(self):
        # タイムテーブル取込UI（WP21 PR③）もジョブを増やさず、acceptance-browser-events の専用stepで実行し、個別の上限（3分）を持つ。
        stage = self.job_events.split("      - name: タイムテーブル取込UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_IMPORT: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_events.count('SEM_FOCUSED_EVENT_IMPORT'), 1)
        self.assertNotIn('SEM_FOCUSED_EVENT_IMPORT', self.job_main + self.job_focused + self.job_progress)

    def test_focused_event_questions_stage_bounded(self):
        # イベント設問UI（WP13 PR②）もジョブを増やさず、acceptance-browser-events の専用stepで実行し、個別の上限（3分）を持つ。
        stage = self.job_events.split("      - name: イベント設問UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_QUESTIONS: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_events.count('SEM_FOCUSED_EVENT_QUESTIONS'), 1)
        self.assertNotIn('SEM_FOCUSED_EVENT_QUESTIONS', self.job_main + self.job_focused + self.job_progress)

    def test_focused_event_entry_stage_bounded(self):
        # 演奏登録UI（WP15 PR③b）もジョブを増やさず、acceptance-browser-events の専用stepで実行し、個別の上限（3分）を持つ。
        stage = self.job_events.split("      - name: 演奏登録UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_ENTRY: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 5\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_events.count('SEM_FOCUSED_EVENT_ENTRY'), 1)
        self.assertNotIn('SEM_FOCUSED_EVENT_ENTRY', self.job_main + self.job_focused + self.job_progress)

    def test_focused_event_release_stage_bounded(self):
        # 登録の解除UI（WP16 PR④）はジョブを増やさず、events の所要を抑えるため acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。
        stage = self.browser_jobs.split("      - name: 登録の解除UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_RELEASE: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.browser_jobs.count('SEM_FOCUSED_EVENT_RELEASE'), 1)  # 配置はジョブ間で動かせる（手順5）。全ジョブで1回だけを確認

    def test_focused_service_settings_stage_bounded(self):
        # サービス管理のサービス設定UI（SERVICE_SETTINGS。WP22 PR②の権限の変更。サイト設定（PR④）まで。テーマ（PR⑥）は別scriptで events ジョブ）は、acceptance-browser-focused の専用stepで1回だけ実行し、個別の上限（6分。権限の変更とサイト名・説明の2節で実測約3.5分）を持つ。events には置かない。
        self.assertIn("SEM_FOCUSED_SERVICE_SETTINGS: '1'", self.job_focused)
        self.assertNotIn('SEM_FOCUSED_SERVICE_SETTINGS', self.job_main + self.job_progress + self.job_events)
        stage = self.job_focused.split("      - name: サービス管理のサービス設定UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_SERVICE_SETTINGS: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 10\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_SERVICE_SETTINGS'), 1)
        self.assertEqual(stage.count('SEM_FOCUSED_'), 1)

    def test_focused_theme_settings_stage_bounded(self):
        # テーマ設定UI（THEME_SETTINGS。WP22 PR⑥）は、サービス設定の検査（SERVICE_SETTINGS）とは別scriptにして、acceptance-browser-events の専用stepで1回だけ実行し、個別の上限（5分。ローカル実測は起動を含めて約2.6分）を持つ。focused には置かない。
        self.assertIn("SEM_FOCUSED_THEME_SETTINGS: '1'", self.job_events)
        self.assertNotIn('SEM_FOCUSED_THEME_SETTINGS', self.job_main + self.job_focused + self.job_progress)
        stage = self.job_events.split("      - name: テーマ設定UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_THEME_SETTINGS: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 5\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_events.count('SEM_FOCUSED_THEME_SETTINGS'), 1)
        self.assertEqual(stage.count('SEM_FOCUSED_'), 1)

    def test_focused_width_stage_bounded(self):
        # 画面の横幅の統一（WIDTH）は、全接続回帰の読取制限に触れないよう、acceptance-browser-events の専用stepで1回だけ実行する。
        self.assertEqual(self.job_events.count('SEM_FOCUSED_WIDTH'), 1)
        self.assertNotIn('SEM_FOCUSED_WIDTH', self.job_main + self.job_focused + self.job_progress)
        stage = self.job_events.split("      - name: 画面の横幅の統一", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_WIDTH: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(stage.count('SEM_FOCUSED_'), 1)

    def test_focused_invitation_write_stage_bounded(self):
        # 本人の招待画面の依頼送信・リンク表示UI（INVITATION_WRITE。WP23 PR⑤）は、acceptance-browser-events の専用stepで1回だけ実行し、個別の上限（2分。ローカル実測は起動を含めて約25秒）を持つ。focused には置かない。
        self.assertIn("SEM_FOCUSED_INVITATION_WRITE: '1'", self.job_events)
        self.assertNotIn('SEM_FOCUSED_INVITATION_WRITE', self.job_main + self.job_focused + self.job_progress)
        stage = self.job_events.split("      - name: 本人の招待画面の依頼送信・リンク表示UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_INVITATION_WRITE: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 2\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_events.count('SEM_FOCUSED_INVITATION_WRITE'), 1)
        self.assertEqual(stage.count('SEM_FOCUSED_'), 1)

    def test_focused_invitation_admin_write_stage_bounded(self):
        # 管理者の招待管理UI（INVITATION_ADMIN_WRITE。WP23 PR⑥）は、本人側（INVITATION_WRITE）とは別scriptにして、acceptance-browser-events の専用stepで1回だけ実行し、個別の上限（3分。ローカル実測は起動を含めて約40秒）を持つ。focused には置かない。
        self.assertIn("SEM_FOCUSED_INVITATION_ADMIN_WRITE: '1'", self.job_events)
        self.assertNotIn('SEM_FOCUSED_INVITATION_ADMIN_WRITE', self.job_main + self.job_focused + self.job_progress)
        stage = self.job_events.split("      - name: 管理者の招待管理UI（", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_INVITATION_ADMIN_WRITE: '1'", stage)
        self.assertNotIn('SEM_FOCUSED_INVITATION_WRITE', stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_events.count('SEM_FOCUSED_INVITATION_ADMIN_WRITE'), 1)
        self.assertEqual(stage.count('SEM_FOCUSED_'), 1)

    def test_focused_event_answer_comment_stage_bounded(self):
        # 設問回答だけの更新UI（WP17 PR②）もジョブを増やさず、acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。
        stage = self.browser_jobs.split("      - name: 設問回答だけの更新UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_ANSWER_COMMENT: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.browser_jobs.count('SEM_FOCUSED_EVENT_ANSWER_COMMENT'), 1)  # 配置はジョブ間で動かせる（手順5）。全ジョブで1回だけを確認

    def test_focused_event_comment_delete_stage_bounded(self):
        # 管理者によるコメント削除UI（WP17 PR⑥）も acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。回答更新・コメント投稿のstepとは別（読取の流量待ちを分ける）。
        stage = self.job_focused.split("      - name: 管理者によるコメント削除UI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_EVENT_COMMENT_DELETE: '1'", stage)
        self.assertNotIn('SEM_FOCUSED_EVENT_ANSWER_COMMENT', stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_EVENT_COMMENT_DELETE'), 1)
        self.assertNotIn('SEM_FOCUSED_EVENT_COMMENT_DELETE', self.job_main + self.job_progress + self.job_events)

    def test_focused_self_release_stage_bounded(self):
        # 本人による登録の取り消しUIも acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。
        stage = self.job_focused.split("      - name: 本人による登録の取り消しUI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_SELF_RELEASE: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 5\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_SELF_RELEASE'), 1)
        self.assertNotIn('SEM_FOCUSED_SELF_RELEASE', self.job_main + self.job_progress + self.job_events)

    def test_focused_waitlist_stage_bounded(self):
        # 観覧のキャンセル待ちUIも acceptance-browser-focused の専用stepで実行し、個別の上限（3分）を持つ。
        stage = self.job_focused.split("      - name: 観覧のキャンセル待ちUI", 1)[1].split('      - name: ', 1)[0]
        self.assertIn("SEM_FOCUSED_WAITLIST: '1'", stage)
        self.assertRegex(stage, r'\n        timeout-minutes: 3\n')
        self.assertIn('run: node scripts/product-authentication-browser.cjs', stage)
        self.assertIn("steps.auth-scope.outputs.storage != 'false'", stage)
        self.assertEqual(self.job_focused.count('SEM_FOCUSED_WAITLIST'), 1)
        self.assertNotIn('SEM_FOCUSED_WAITLIST', self.job_main + self.job_progress + self.job_events)

    def test_progress_job_mirrors_focused_preparation(self):
        # 進行系ジョブは focused と同一の準備手順・固定版を持ち、並列（needsなし）・timeout 12分・step個別timeoutを保つ。
        def prep(job):
            return job.split('      - name: パスキー追加・削除UI', 1)[0] if 'パスキー追加・削除UI' in job else job.split('      - name: 当日進行の参加者表示UI', 1)[0]
        def body(job):
            return job.split('    steps:\n', 1)[1]
        def head(job):
            h = job.split('    steps:\n', 1)[0].split('    container:\n', 1)[1]
            return re.sub(r"      # 後ろの区画[^\n]*\n      # 該当step[^\n]*\n      SEM_BROWSER_BACKGROUND: '[^']*'\n", '', h)  # 背景レーンの指定だけはジョブごとに違う
        self.assertEqual(head(self.job_progress), head(self.job_focused))
        def first_section_prep(job):  # 最初の集中検査step（SEM_FOCUSED_ を持つ最初のstep）の手前まで＝共通の準備手順
            b = body(job)
            return b[:b.rfind('      - name: ', 0, b.index('SEM_FOCUSED_'))]
        focused_prep = first_section_prep(self.job_focused)
        progress_prep = first_section_prep(self.job_progress)
        self.assertEqual(progress_prep, focused_prep)
        self.assertIn('    timeout-minutes: 62\n', self.job_progress)
        self.assertNotIn('needs:', self.job_progress)
        self.assertNotIn('continue-on-error', self.job_progress)
        self.assertEqual(self.job_progress.count('run: node scripts/product-authentication-browser.cjs'), 11)
        # 進行系ジョブの検査stepは当日進行の5つと、Push許可UI（WP24 PR④。所要約50秒で、focused・events の上限に余裕が無いためここへ置く）だけ（順序は 参加者表示→管理者表示→記録→当日見積→短縮案の承認→Push許可UI）。
        keys = re.findall(r"SEM_FOCUSED_(\w+): '1'", self.job_progress)
        self.assertEqual(sorted(keys), sorted(['PROGRESS_PARTICIPANT', 'PROGRESS_ADMIN', 'PROGRESS_RECORD', 'PROGRESS_ESTIMATE', 'PROGRESS_SHORTENING', 'PUSH', 'EVENT_RELEASE', 'EVENT_REFRESH', 'RECEPTION_QR', 'BACKUP_SCREEN', 'EVENT_ROLLBACK']))  # 手順5：focusedから6 stepを移した
        self.assertNotIn('PROGRESS', self.job_focused + self.job_events + self.job_main)

    def test_background_lanes_are_consistent(self):
        # ジョブ内の背景レーン（scripts/browser-lane.cjs）。区画を黙って落とさず、前景の検査が終わった後ろに待ちstepを置く。
        script = (Path(__file__).resolve().parent / 'product-authentication-browser.cjs').read_text()
        self.assertIn("require('./browser-lane.cjs').handle()", script)
        for job in (self.job_focused, self.job_progress, self.job_events):
            spec = re.search(r"SEM_BROWSER_BACKGROUND: '([A-Z_;,]+)'", job)
            self.assertIsNotNone(spec)
            lanes = [lane.split(',') for lane in spec.group(1).split(';')]
            self.assertLessEqual(len(lanes), 2)  # 背景レーンは2本まで（前景と合わせて3並列。4 vCPU）
            background = [k for lane in lanes for k in lane]
            self.assertEqual(len(background), len(set(background)))
            keys = re.findall(r"SEM_FOCUSED_(\w+): '1'", job)
            product_keys = [k for k in keys if k not in ('SETUP', 'MIGRATION_STARTUP', 'MIGRATION_WEB', 'FIRST_SETUP')]
            for k in background:
                self.assertEqual(keys.count(k), 1, k)
            # 背景の区画のstepはジョブの後ろに固めて置く（待ちstepが背景の完了前に始まって上限に触れないように）。
            positions = [i for i, k in enumerate(keys) if k in background]
            self.assertEqual(positions, list(range(len(keys) - len(background), len(keys))), '背景の区画は最後に置く')
            self.assertGreaterEqual(len(keys) - len(background), 1)
            # レーンを引き継ぐ検査stepは product-authentication-browser.cjs のもの（port移動量に対応するスクリプト）だけ。
            self.assertTrue(all(k in product_keys for k in background))

    def test_browser_ports_are_offsettable(self):
        # 検査を同じジョブで並列に流すため、固定portは必ず port移動量（PO＝SEM_BROWSER_PORT_OFFSET）を足して使う。足し忘れは並列時の衝突になる。
        for f in sorted((Path(__file__).resolve().parent).glob('*.cjs')):
            if f.name in ('appearance-editor-browser.cjs',):  # 色コード（#18312E）など、portでない数字
                continue
            for n, line in enumerate(f.read_text().split('\n'), 1):
                code = re.sub(r'(^|\s)//.*$', '', line)
                for m in re.finditer(r'(?<![\d.#A-Za-z])(1[89]\d{3})(?!\d)', code):
                    self.assertTrue(code[m.end():m.end() + 4] == '+PO)', '%s:%d %s にport移動量がない' % (f.name, n, m.group(1)))

    def test_cleanup_diagnostics_no_secret(self):
        self.assertIn('if: always()', self.job_main)
        self.assertIn('kill "$(cat /tmp/sem-browser-host.pid)"', self.job)
        self.assertIn('if: failure()', self.job)
        self.assertIn('name: acceptance-browser-host-log\n', self.job_main)
        self.assertIn('path: /tmp/sem-browser-host.log', self.job)
        self.assertIn('retention-days: 3', self.job)
        self.assertNotIn('secrets.', self.job)
        self.assertNotIn('SEM_PUBLIC_ORIGIN', self.job)

if __name__ == '__main__':
    unittest.main()
