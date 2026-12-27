#!/usr/bin/env python3
"""Synthetic controller/API/backup tests. Never connect to NAS, registry or Docker."""
import copy
import io
import json
import os
import subprocess
import shutil
import sys
from pathlib import Path
import tarfile
import tempfile
import datetime
import time
import urllib.error
import unittest
from unittest.mock import patch

from updater import (Updater, Docker, GitHub, CDException, candidate, atomic_json, read_json,
                     locked, secure_path, IMAGE, REPOSITORY, CANDIDATE_KEYS,
                     MIGRATION_HELD, MIGRATION_FAILED, MIGRATION_WAIT_SECONDS, SETUP_HELD, ready_status)
import updater as updater_module


def good():
    return dict(deployment_mode='auto', schema=1, repository=REPOSITORY, commit='a'*40, image=IMAGE+'@sha256:'+'b'*64,
                platform='linux/amd64', integration_run=11, integration_attempt=1,
                publication_run=22, publication_attempt=1)


class Source:
    def __init__(self):
        self.c = good()
        self.current = self.c['commit']
        self.reads = 0

    def latest(self, deployed=None):
        self.reads += 1
        self.deployed_arg = deployed
        return self.c

    def descends(self, commit):
        return commit in getattr(self, 'ancestors', ())

    def current_main(self):
        return self.current


class Engine:
    def __init__(self):
        self.calls = []
        self.fail = None
        self.healthy_result = True
        self.migrating = False
        self.ready = False

    def candidate_ready(self, commit, image):
        self.call('candidate_ready')
        return self.ready

    def call(self, name):
        self.calls.append(name)
        if self.fail == name:
            raise CDException('Synthetic failure')

    def container(self):
        self.call('container')
        return {'Id': 'c'*64}

    def is_current(self, c):return True

    def pull(self, c):
        self.call('pull')
        return {}

    def preflight(self, old, image, root):
        self.call('preflight')
        return {}

    def stop(self, old): self.call('stop')
    def backup(self, old, root, effective): self.call('backup')
    def restart_old(self, old): self.call('restart_old')
    def activate(self, c):
        self.call('activate')
        return {}
    def healthy(self, current, progress=None):
        self.call('healthy')
        if self.migrating and progress: progress()
        return self.healthy_result
    def stop_failed(self): self.call('stop_failed')


class ControllerChecks(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        (self.root/'backup').mkdir()
        self.source, self.engine = Source(), Engine()
        self.updater = Updater({'backup_root': str(self.root/'backup')}, self.root, self.source, self.engine)
        self.updater.interval = 0   # 既存の検査は、タイマーごとにGitHubを読む前提。間隔の検査は別に用意する。
        self.updater.wake_path = self.root / 'no-wake'
        atomic_json(self.updater.path, {'paused': False, 'blocked': False, 'phase': 'ready'})

    def tearDown(self): self.tmp.cleanup()

    def old_backups(self, count):
        names = ['202612%02dT000000Z-%011x%x' % (d, 0, d) for d in range(1, count + 1)]
        for name in names: (self.root/'backup'/name).mkdir()
        return names

    def test_old_update_backups_are_pruned_to_the_newest_ten_after_success(self):
        names = self.old_backups(14)
        other = ['auto-20261201-20261130T183000000-aaaa', 'pre-migrate-20261201T000000000-bbbb', 'event-auto-20261201-x', '20261201T000000Z-short', 'backup.lock']
        for n in other[:4]: (self.root/'backup'/n).mkdir()
        (self.root/'backup'/other[4]).write_text('')
        (self.root/'backup'/'20261202T000000Z-ffffffffffff').write_text('file, not a directory')
        (self.root/'elsewhere').mkdir()
        (self.root/'backup'/'20261203T000000Z-eeeeeeeeeeee').symlink_to(self.root/'elsewhere')
        self.updater.tick()
        state = self.updater.state()
        left = sorted(p.name for p in (self.root/'backup').iterdir() if p.name[:2] == '20' and p.is_dir() and not p.is_symlink() and len(p.name) == 29)
        self.assertEqual(len(left), 10)
        self.assertIn(Path(state['backup']).name, left)
        self.assertEqual(left[:-1], sorted(names)[-9:])
        for n in other[:4]: self.assertTrue((self.root/'backup'/n).is_dir(), n)
        self.assertTrue((self.root/'backup'/other[4]).is_file())
        self.assertTrue((self.root/'backup'/'20261202T000000Z-ffffffffffff').is_file())
        self.assertTrue((self.root/'backup'/'20261203T000000Z-eeeeeeeeeeee').is_symlink())
        self.assertTrue((self.root/'elsewhere').is_dir())

    def test_failed_update_never_prunes_backups(self):
        names = self.old_backups(14)
        self.engine.fail = 'activate'
        self.updater.tick()
        self.assertEqual(self.updater.state()['phase'], 'failed-after-start')
        for n in names: self.assertTrue((self.root/'backup'/n).is_dir(), n)

    def test_held_migration_does_not_prune_until_it_resumes(self):
        names = self.old_backups(14)
        self.engine.healthy_result = MIGRATION_HELD
        self.updater.tick()
        self.assertEqual(self.updater.state()['phase'], 'migration-held')
        for n in names: self.assertTrue((self.root/'backup'/n).is_dir(), n)
        self.engine.ready = True
        self.updater.tick()
        self.assertEqual(self.updater.state()['phase'], 'ready')
        left = [p for p in (self.root/'backup').iterdir() if len(p.name) == 29 and p.is_dir()]
        self.assertEqual(len(left), 10)

    def test_prune_failure_never_changes_the_update_result(self):
        self.old_backups(14)
        original = shutil.rmtree
        shutil.rmtree = lambda *a, **k: (_ for _ in ()).throw(OSError('synthetic'))
        try:
            self.updater.tick()
        finally:
            shutil.rmtree = original
        self.assertEqual(self.updater.state()['phase'], 'ready')

    def test_initial_default_paused(self):
        self.updater.path.unlink()
        self.updater.tick()
        self.assertEqual(self.source.reads, 0)
        self.assertEqual(self.engine.calls, [])

    def test_order_and_success(self):
        self.updater.tick()
        self.assertEqual(self.engine.calls, ['container','pull','preflight','stop','backup','activate','healthy'])
        state = self.updater.state()
        self.assertEqual(state['phase'], 'ready')
        self.assertFalse(state['blocked'])
        self.assertEqual(state['current_image'], good()['image'])
        self.assertTrue(Path(state['backup']).is_dir())

    def test_no_same_digest_replay(self):
        self.updater.tick()
        calls = self.engine.calls.copy()
        self.updater.tick()
        self.assertEqual(self.engine.calls, calls)

    def test_manual_policy_never_downloads_or_stops(self):
        self.source.c['deployment_mode']='manual'
        self.updater.tick()
        self.assertTrue(self.updater.state()['paused'])
        self.assertEqual(self.updater.state()['phase'],'manual-required')
        self.assertEqual(self.engine.calls,[])

    # ---- GitHubへの確認の間隔・通知・回数制限（2026-12-27） ----
    def test_hourly_gate_reads_github_once_per_interval_but_timer_still_runs(self):
        self.updater.interval = 3600
        self.source.current = 'f' * 40   # 反映済みでない → 毎回 latest を読むはず
        self.source.c = None
        self.updater.tick()
        self.assertEqual(self.source.reads, 1)
        for _ in range(5):
            self.updater.tick()          # 5分おきのタイマー相当
        self.assertEqual(self.source.reads, 1)
        state = self.updater.state()
        state['last_github_check'] = (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(seconds=3601)).isoformat()
        atomic_json(self.updater.path, state)
        self.updater.tick()
        self.assertEqual(self.source.reads, 2)

    def test_wake_triggers_an_immediate_check_once_and_rechecks_every_five_minutes_until_done(self):
        self.updater.interval = 3600
        self.source.c = None
        self.source.wait_reason = 'no candidate release for ' + 'a' * 12
        self.updater.tick()                                  # 初回
        self.assertEqual(self.source.reads, 1)
        self.updater.wake_path.write_text('wake\n')
        self.updater.tick()
        self.assertEqual(self.source.reads, 2)               # 通知は間隔に関係なくすぐ確認
        self.updater.tick()
        self.assertEqual(self.source.reads, 2)               # 同じ通知で重ねて読まない
        state = self.updater.state()
        self.assertTrue(state['github_recheck_until'])
        state['last_github_check'] = (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(seconds=301)).isoformat()
        atomic_json(self.updater.path, state)
        self.updater.tick()
        self.assertEqual(self.source.reads, 3)               # 更新できなかったので5分後に再確認
        self.source.c = good()
        state = self.updater.state()
        state['last_github_check'] = (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(seconds=301)).isoformat()
        atomic_json(self.updater.path, state)
        self.updater.tick()
        self.assertEqual(self.updater.state()['phase'], 'ready')
        self.assertIsNone(self.updater.state()['github_recheck_until'])   # 反映できたら再確認は終わる

    def test_rate_limit_waits_without_reading_and_resumes_after_reset(self):
        def limited(deployed=None):
            raise updater_module.RateLimited('GitHub request failed (rate-limit) git; application unchanged', time.time() + 1800)
        self.source.latest = limited
        self.source.current = 'f' * 40
        self.updater.tick()
        state = self.updater.state()
        self.assertEqual((state['phase'], state['blocked']), ('waiting', False))
        self.assertIn('rate limit', state['message'])
        self.assertTrue(state['rate_limit_until'])
        self.assertNotIn('last_failure', state)
        reads = []
        self.source.latest = lambda deployed=None: reads.append(1)
        self.updater.tick()
        self.assertEqual(reads, [])                          # 解けるまで読まない
        state = self.updater.state()
        state['rate_limit_until'] = (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(seconds=5)).isoformat()
        state['last_github_check'] = (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(seconds=400)).isoformat()
        atomic_json(self.updater.path, state)
        self.updater.tick()
        self.assertEqual(len(reads), 1)                      # 解けたら再確認の期間内に自動で再開

    def test_github_client_classifies_rate_limit_and_stops_before_exhaustion(self):
        import io, email.message
        def error(code, **headers):
            m = email.message.Message()
            for k, v in headers.items(): m[k.replace('_', '-')] = v
            return urllib.error.HTTPError('https://api.github.com/x', code, 'x', m, io.BytesIO(b'{}'))
        api = GitHub()
        reset = int(time.time()) + 600
        def raiser(request, timeout=0): raise error(403, x_ratelimit_remaining='0', x_ratelimit_reset=str(reset))
        api.opener = type('O', (), {'open': staticmethod(raiser)})()
        with self.assertRaises(updater_module.RateLimited) as caught:
            api.get('/repos/jp-raub/sem/git/ref/heads/main')
        self.assertEqual(caught.exception.until, reset)
        self.assertIn('rate-limit', str(caught.exception))
        # 回数制限ではない403は従来どおりの固定語。
        api = GitHub()
        def plain(request, timeout=0): raise error(403)
        api.opener = type('O', (), {'open': staticmethod(plain)})()
        with self.assertRaises(CDException) as caught:
            api.get('/repos/jp-raub/sem/git/ref/heads/main')
        self.assertNotIsInstance(caught.exception, updater_module.RateLimited)
        self.assertIn('http 403', str(caught.exception))
        # 残りが予備以下なら、呼ばずに待つ。
        api = GitHub(); api.remaining, api.reset = 2, reset
        api.opener = type('O', (), {'open': staticmethod(lambda *a, **k: self.fail('must not call'))})()
        with self.assertRaises(updater_module.RateLimited):
            api.get('/repos/jp-raub/sem/git/ref/heads/main')

    def test_status_shows_check_fields(self):
        self.assertTrue({'last_github_check', 'github_recheck_until', 'rate_limit_until'} <= updater_module.STATUS_FIELDS)

    def test_no_candidate(self):
        self.source.c = None
        self.updater.tick()
        self.assertEqual(self.engine.calls, [])

    def test_no_candidate_is_visible_waiting_not_failure(self):
        self.source.c = None
        self.source.wait_reason = 'no candidate release for ' + 'a'*12
        self.updater.tick()
        state = self.updater.state()
        self.assertEqual((state['phase'], state['blocked']), ('waiting', False))
        self.assertIn('no candidate release for aaaaaaaaaaaa', state['message'])
        stamp = state['updated_at']
        self.updater.tick()
        self.assertEqual(self.updater.state()['updated_at'], stamp)  # no rewrite while unchanged
        self.assertEqual(self.engine.calls, [])

    def test_no_update_after_acknowledged_failure_shows_up_to_date(self):
        c = good()
        atomic_json(self.updater.path, {'paused': False, 'blocked': False, 'phase': 'acknowledged',
                                        'message': 'Failure acknowledged while paused',
                                        'current_commit': c['commit'], 'current_image': c['image']})
        self.updater.tick()
        state = self.updater.state()
        self.assertEqual((state['phase'], state['blocked']), ('up-to-date', False))
        self.assertEqual(state['message'], 'Running current main ' + 'a'*12)
        self.assertEqual(self.source.reads, 0)  # still one cheap main lookup only
        stamp = state['updated_at']
        self.updater.tick()
        self.assertEqual(self.updater.state()['updated_at'], stamp)  # no rewrite while unchanged
        self.assertEqual(self.engine.calls, [])

    def test_same_image_after_preflight_failure_shows_up_to_date(self):
        c = good()
        atomic_json(self.updater.path, {'paused': False, 'blocked': False, 'phase': 'preflight-failed',
                                        'message': 'GitHub request failed (timeout) releases; application unchanged',
                                        'current_commit': 'f'*40, 'current_image': c['image']})
        self.updater.tick()
        state = self.updater.state()
        self.assertEqual(state['phase'], 'up-to-date')
        self.assertEqual(state['message'], 'Running current main ' + 'a'*12)
        self.assertEqual(self.engine.calls, [])

    def test_blocked_failure_is_not_overwritten(self):
        c = good()
        failed = {'paused': False, 'blocked': True, 'phase': 'failed-after-start',
                  'current_commit': c['commit'], 'current_image': c['image']}
        atomic_json(self.updater.path, failed)
        self.updater.tick()
        self.assertEqual(self.updater.state()['phase'], 'failed-after-start')

    def test_failure_reason_uses_fixed_vocabulary_only(self):
        import urllib.error, socket
        from updater import reason, api_label
        self.assertEqual(reason(urllib.error.HTTPError('https://x/secret', 403, 'body', {}, None)), 'http 403')
        self.assertEqual(reason(urllib.error.URLError(socket.gaierror(-2, 'secret-host'))), 'dns')
        self.assertEqual(reason(urllib.error.URLError(socket.timeout())), 'timeout')
        self.assertEqual(reason(ValueError('secret')), 'invalid-response')
        self.assertEqual(api_label('/repos/jp-raub/sem/releases?per_page=30&page=1'), 'releases')

    def test_pause_and_block_no_network_or_docker(self):
        for field in ['paused', 'blocked']:
            state = dict(paused=False, blocked=False, phase='failed-after-start')
            state[field] = True
            atomic_json(self.updater.path, state)
            self.updater.tick()
        self.assertEqual(self.source.reads, 0)
        self.assertEqual(self.engine.calls, [])

    def test_killed_process_phase_never_replays(self):
        for phase in ['stopping','backup','activating','health']:
            atomic_json(self.updater.path, dict(paused=False, blocked=False, phase=phase))
            self.updater.tick()
            self.assertTrue(self.updater.state()['blocked'])
        self.assertEqual(self.engine.calls, [])

    def test_superseded_after_download_not_stopped(self):
        self.source.current = 'f'*40
        self.updater.tick()
        self.assertNotIn('stop', self.engine.calls)
        self.assertEqual(self.updater.state()['phase'], 'superseded')

    def test_waiting_for_publication_rechecks_shortly_then_deploys(self):
        # 公開完了の直後にAPIの古い応答を読んでも、次のタイマー（約5分後）まで待たずに、短い再確認で反映する。
        sleeps = []
        self.updater.sleep = sleeps.append
        good_candidate = self.source.c
        results = iter([None, None, good_candidate])
        self.source.latest = lambda deployed=None: (setattr(self.source, 'wait_reason', 'publication still running for ' + 'a' * 12) or next(results))
        self.updater.tick()
        self.assertEqual(sleeps, [30, 30])
        self.assertEqual(self.updater.state()['phase'], 'ready')

    def test_waiting_recheck_is_bounded_and_only_for_publication_or_integration(self):
        sleeps = []
        self.updater.sleep = sleeps.append
        self.source.c = None
        self.source.wait_reason = 'publication still running for ' + 'a' * 12
        self.updater.tick()
        self.assertEqual(len(sleeps), 3)             # 最大3回（約90秒）
        self.assertEqual(self.updater.state()['phase'], 'waiting')
        sleeps.clear()
        self.source.wait_reason = 'no candidate release for ' + 'a' * 12
        self.updater.tick()
        self.assertEqual(sleeps, [])                  # 候補が無いだけなら待たない

    def test_pull_timeout_is_a_fixed_word_and_the_last_failure_survives_later_messages(self):
        import updater as mod
        # 取得の時間切れは「時間切れ（pull）」と残り、private な出力・引数は出ない。
        with patch.object(mod.subprocess, 'run', side_effect=mod.subprocess.TimeoutExpired(['docker', 'pull', 'ghcr.io/secret@sha256:x'], 1)):
            with self.assertRaises(CDException) as caught:
                mod.run(['docker', 'pull', 'ghcr.io/secret@sha256:x'])
        self.assertEqual(str(caught.exception), 'Local container operation timed out (pull)')
        self.assertEqual(mod.PULL_TIMEOUT_SECONDS, 1800)
        # 失敗の理由は、次の回の message（up-to-date など）で上書きされても last_failure に残る。
        self.engine.fail = 'preflight'
        self.updater.tick()
        failure = self.updater.state()['last_failure']
        self.assertEqual((failure['stage'], failure['message']), ('pulling', 'Synthetic failure'))
        self.engine.fail = None
        self.source.c = None
        self.source.wait_reason = 'no candidate release for ' + 'a' * 12
        self.updater.tick()
        state = self.updater.state()
        self.assertEqual(state['phase'], 'waiting')
        self.assertEqual(state['last_failure'], failure)
        self.assertIn('last_failure', mod.STATUS_FIELDS)

    def test_stage_timings_are_recorded_for_a_successful_update(self):
        import updater as mod
        ticks = iter(range(0, 10000, 7))   # 7秒ずつ進む偽の時計
        base = datetime.datetime(2026, 12, 22, 13, 0, 0, tzinfo=datetime.timezone.utc)
        with patch.object(mod, 'now', lambda: (base + datetime.timedelta(seconds=next(ticks))).isoformat()):
            self.updater.tick()
        state = self.updater.state()
        self.assertEqual(state['phase'], 'ready')
        phases = [t['phase'] for t in state['timings']]
        self.assertEqual(phases, ['pulling', 'stopping', 'backup', 'activating', 'health'])
        self.assertTrue(all(isinstance(t['seconds'], int) and t['seconds'] >= 0 for t in state['timings']))
        last = state['last_update']
        self.assertEqual((last['result'], last['commit'], [x['phase'] for x in last['stages']]), ('ready', self.source.c['commit'], phases))
        self.assertGreaterEqual(last['seconds'], sum(x['seconds'] for x in last['stages']))
        self.assertNotIn('run_started_at', state)

    def test_pulling_phase_is_not_blocking_and_a_failure_records_the_run(self):
        self.engine.fail = 'preflight'
        self.updater.tick()
        state = self.updater.state()
        self.assertFalse(state['blocked'])
        self.assertEqual(state['phase'], 'preflight-failed')
        self.assertEqual(state['last_update']['result'], 'preflight-failed')
        self.assertEqual([x['phase'] for x in state['last_update']['stages']], ['pulling'])

    def test_status_reports_in_progress_without_waiting_for_the_lock(self):
        import updater as mod
        with tempfile.TemporaryDirectory() as root:
            self.assertFalse(mod.update_in_progress(root))
            with mod.locked(root):
                self.assertTrue(mod.update_in_progress(root))
            self.assertFalse(mod.update_in_progress(root))
        self.assertTrue({'in_progress', 'phase_seconds', 'timings', 'last_update', 'phase_started_at'} <= mod.STATUS_FIELDS)
        self.assertFalse({'current_image_secret', 'backup', 'config'} & mod.STATUS_FIELDS)

    def test_non_head_candidate_deploys_when_still_descendant_of_main(self):
        self.source.current = 'f'*40            # mainはさらに進んでいる
        self.source.ancestors = {self.source.c['commit']}   # が、候補はmainの祖先
        self.updater.tick()
        self.assertIn('stop', self.engine.calls)
        self.assertEqual(self.updater.state()['phase'], 'ready')

    def test_latest_receives_the_deployed_commit(self):
        self.updater.tick()
        self.assertIsNone(self.source.deployed_arg)
        self.source.current = 'f'*40
        self.updater.tick()
        self.assertEqual(self.source.deployed_arg, self.source.c['commit'])

    def test_preflight_failure_never_stops(self):
        for fail in ['container','pull','preflight']:
            self.engine.calls=[]
            self.engine.fail=fail
            self.updater.tick()
            self.assertNotIn('stop', self.engine.calls)
            self.assertFalse(self.updater.state()['blocked'])

    def test_backup_failure_restarts_only_old_container_and_blocks(self):
        self.engine.fail='backup'
        self.updater.tick()
        self.assertIn('restart_old', self.engine.calls)
        self.assertNotIn('activate', self.engine.calls)
        self.assertTrue(self.updater.state()['blocked'])
        calls=self.engine.calls.copy()
        self.updater.tick()
        self.assertEqual(self.engine.calls,calls)

    def test_after_start_failure_no_old_image_restart(self):
        for failure in ['activate', 'health']:
            with self.subTest(failure=failure):
                self.setUp_new_state()
                if failure=='activate': self.engine.fail='activate'
                else: self.engine.healthy_result=False
                self.updater.tick()
                self.assertIn('stop_failed',self.engine.calls)
                self.assertNotIn('restart_old',self.engine.calls)
                self.assertEqual(self.updater.state()['phase'],'failed-after-start')
                self.assertTrue(self.updater.state()['blocked'])
                calls=self.engine.calls.copy()
                self.updater.tick()
                self.assertEqual(self.engine.calls,calls)

    def test_migration_held_is_not_failure_and_not_auto_resolved(self):
        self.setUp_new_state()
        self.engine.healthy_result = MIGRATION_HELD
        self.updater.tick()
        state = self.updater.state()
        self.assertEqual(state['phase'], 'migration-held')
        self.assertTrue(state['blocked'])
        self.assertNotIn('stop_failed', self.engine.calls)
        self.assertNotIn('restart_old', self.engine.calls)
        self.assertNotEqual(state['phase'], 'failed-after-start')
        calls = self.engine.calls.copy()
        self.updater.tick()  # まだ ready でない：blocked のまま、再配置もしない
        for name in ('pull', 'stop', 'activate'):
            self.assertEqual(self.engine.calls.count(name), calls.count(name), name)
        self.assertEqual(self.updater.state()['phase'], 'migration-held')
        self.assertTrue(self.updater.state()['blocked'])

    def test_setup_pending_is_not_failure_and_not_rolled_back(self):
        self.setUp_new_state()
        self.engine.healthy_result = SETUP_HELD
        self.updater.tick()
        state = self.updater.state()
        self.assertEqual(state['phase'], 'setup-pending')
        self.assertTrue(state['blocked'])
        self.assertNotIn('stop_failed', self.engine.calls)
        self.assertNotIn('restart_old', self.engine.calls)
        self.assertNotEqual(state['phase'], 'failed-after-start')
        calls = self.engine.calls.copy()
        self.updater.tick()  # 自動では解けず、再実行もされない
        self.assertEqual(self.engine.calls, calls)
        self.assertEqual(self.updater.state()['phase'], 'setup-pending')

    def test_migration_held_can_still_be_released_by_acknowledge(self):
        self.setUp_new_state()
        self.engine.healthy_result = MIGRATION_HELD
        self.updater.tick()
        self.updater.save(self.updater.state(), paused=True)
        self.updater.save(self.updater.state(), blocked=False, phase='acknowledged')
        self.assertFalse(self.updater.state()['blocked'])

    OLD_IMAGE = IMAGE + '@sha256:' + 'd'*64

    def held_state(self, **kw):
        # current_* は candidate と違う値にする（同じだと「candidate を書いた」ことを確かめられない）。
        c = good()
        s = dict(paused=False, blocked=True, phase='migration-held', candidate_commit=c['commit'], candidate_image=c['image'],
                 current_commit='e'*40, current_image=self.OLD_IMAGE)
        s.update(kw); atomic_json(self.updater.path, s); return c

    def test_resume_when_candidate_running_and_ready(self):
        c = self.held_state(); self.engine.ready = True
        self.updater.tick()
        s = self.updater.state()
        self.assertEqual((s['phase'], s['blocked'], s['current_commit'], s['current_image']), ('ready', False, c['commit'], c['image']))
        self.assertEqual(s['message'], 'Migration completed; update resumed automatically')
        self.assertEqual(self.engine.calls, ['candidate_ready'])  # 再開した tick では更新の確認へ進まない
        self.assertEqual(self.source.reads, 0)

    def test_resume_never_redeploys_on_following_ticks(self):
        self.held_state(); self.engine.ready = True
        self.updater.tick()
        self.updater.tick()
        self.updater.tick()
        self.assertEqual(self.engine.calls, ['candidate_ready'])
        self.assertEqual(self.source.reads, 0)
        self.assertEqual(self.updater.state()['phase'], 'up-to-date')

    def test_resume_tick_does_not_start_a_newer_update(self):
        self.held_state(); self.engine.ready = True; self.source.current = 'f'*40
        self.updater.tick()
        self.assertEqual(self.engine.calls, ['candidate_ready'])
        self.assertEqual((self.source.reads, self.updater.state()['phase']), (0, 'ready'))

    def test_resume_negatives_leave_state_untouched(self):
        for label, kw, ready in [('not ready', {}, False), ('paused', {'paused': True}, True),
                                 ('setup-pending', {'phase': 'setup-pending'}, True),
                                 ('failed-after-start', {'phase': 'failed-after-start'}, True),
                                 ('failed-before-start', {'phase': 'failed-before-start'}, True),
                                 ('interrupted', {'phase': 'interrupted'}, True), ('migrating', {'phase': 'migrating'}, True),
                                 ('no commit', {'candidate_commit': None}, True), ('bad commit', {'candidate_commit': 'main'}, True),
                                 ('no image', {'candidate_image': None}, True), ('bad digest', {'candidate_image': 'sem:latest'}, True)]:
            with self.subTest(label):
                self.held_state(**kw); self.engine.ready = ready; before = self.updater.path.read_bytes()
                self.updater.tick()
                self.assertEqual(self.updater.path.read_bytes(), before)
                self.assertEqual(self.source.reads, 0)

    def test_resume_requires_blocked(self):
        self.held_state(blocked=False); self.engine.ready = True; before = self.updater.path.read_bytes()
        self.assertIs(self.updater.resume_if_ready(self.updater.state()), False)
        self.assertEqual(self.updater.path.read_bytes(), before)
        self.assertEqual(self.engine.calls, [])

    def test_resume_docker_error_is_silent(self):
        self.held_state(); self.engine.fail = 'candidate_ready'; before = self.updater.path.read_bytes()
        self.updater.tick(); self.assertEqual(self.updater.path.read_bytes(), before)

    def test_resume_unexpected_error_is_silent(self):
        self.held_state(); before = self.updater.path.read_bytes()
        def broken(commit, image): raise RuntimeError('SMTP_PASSWORD=private')
        self.engine.candidate_ready = broken
        self.updater.tick(); self.assertEqual(self.updater.path.read_bytes(), before)

    def test_migration_failed_is_held_not_stopped(self):
        self.setUp_new_state(); self.engine.healthy_result = MIGRATION_FAILED
        self.updater.tick(); s = self.updater.state()
        self.assertEqual((s['phase'], s['blocked']), ('migration-held', True))
        self.assertEqual((s['candidate_commit'], s['candidate_image']), (good()['commit'], good()['image']))
        self.assertNotIn('stop_failed', self.engine.calls); self.assertNotIn('restart_old', self.engine.calls)
        self.assertIn('failed', s['message'])
        self.engine.ready = True; self.updater.tick()  # 再試行で適用できたら自動再開
        self.assertEqual((self.updater.state()['phase'], self.updater.state()['blocked']), ('ready', False))

    def test_migrating_phase_recorded_then_ready_on_success(self):
        self.setUp_new_state()
        self.engine.migrating = True
        phases = []
        original = self.updater.save
        def spy(state, **changes):
            if 'phase' in changes: phases.append(changes['phase'])
            return original(state, **changes)
        self.updater.save = spy
        self.updater.tick()
        self.assertIn('migrating', phases)
        self.assertLess(phases.index('migrating'), phases.index('ready'))
        self.assertEqual(self.updater.state()['phase'], 'ready')
        self.assertFalse(self.updater.state()['blocked'])

    def test_blocked_migrating_phase_is_not_replayed(self):
        atomic_json(self.updater.path, {'paused': False, 'blocked': True, 'phase': 'migrating'})
        self.updater.tick()
        self.assertEqual(self.updater.state()['phase'], 'migrating')  # blocked: nothing runs
        self.assertEqual(self.engine.calls, [])

    def setUp_new_state(self):
        for p in (self.root/'backup').iterdir(): p.rmdir()
        atomic_json(self.updater.path, {'paused':False,'blocked':False,'phase':'ready'})
        self.engine.calls=[]
        self.engine.fail=None
        self.engine.healthy_result=True

    def test_intent_durable_before_stop(self):
        original=self.engine.stop
        def stop(old):
            state=self.updater.state()
            self.assertTrue(state['blocked'])
            self.assertEqual(state['phase'],'stopping')
            original(old)
        self.engine.stop=stop
        self.updater.tick()

    def test_lock_prevents_concurrent_control(self):
        with locked(self.root):
            with self.assertRaises(CDException):
                with locked(self.root): pass

    def test_invalid_state_not_silently_reset(self):
        self.updater.path.write_text('not json')
        with self.assertRaises(CDException): self.updater.tick()

    def test_candidate_strict(self):
        self.assertEqual(candidate(good()),good())
        for key,value in [('schema',True),('commit','main'),('image','sem:latest'),('image',good()['image']+'\ncommand'),
                          ('platform','linux/arm64'),('repository','other/repo'),('publication_run',True),('integration_attempt',0)]:
            c=good();c[key]=value
            with self.subTest(key=key,value=value),self.assertRaises(CDException): candidate(c)
        for c in [{**good(),'command':'docker rm'}, {k:v for k,v in good().items() if k!='image'}]:
            with self.assertRaises(CDException):candidate(c)

    def test_digest_image_metadata(self):
        c=good()
        image=dict(Os='linux', Architecture='amd64',Config={'User':'app','Labels':{'org.opencontainers.image.revision':c['commit'],
                   'org.opencontainers.image.source':'https://github.com/'+REPOSITORY}},RepoDigests=[c['image']])
        Docker.check_image(image,c)
        for field,value in [('Architecture','arm64'),('RepoDigests',[])]:
            bad=copy.deepcopy(image);bad[field]=value
            with self.assertRaises(CDException):Docker.check_image(bad,c)
        for user in ['root','0','']:
            bad=copy.deepcopy(image);bad['Config']['User']=user
            with self.assertRaises(CDException):Docker.check_image(bad,c)

    def test_mount_binding(self):
        d=Docker({'project':'sem-external-test','service':'sem','data_type':'volume','data_source':'existing'}, self.root)
        current={'Config':{'Labels':{'com.docker.compose.project':'sem-external-test','com.docker.compose.service':'sem'}},
                 'Mounts':[{'Destination':'/data','Type':'volume','Name':'existing','RW':True}]}
        d.check_container(current)
        for field,value in [('Name','empty-new-volume'),('RW',False)]:
            bad=copy.deepcopy(current);bad['Mounts'][0][field]=value
            with self.assertRaises(CDException):d.check_container(bad)

    def test_private_output_not_written_on_error(self):
        self.engine.preflight=lambda *a: (_ for _ in ()).throw(RuntimeError('SMTP_PASSWORD=private'))
        self.updater.tick()
        self.assertNotIn('SMTP_PASSWORD',self.updater.path.read_text())


class PreflightChecks(unittest.TestCase):
    def test_capacity_and_proposed_mount_checked_before_stop(self):
        with tempfile.TemporaryDirectory() as root:
            root=Path(root)
            engine=Docker(dict(service='sem',data_type='volume',data_source='existing'),root)
            effective={'services':{'sem':{'volumes':[dict(target='/data',type='volume',source='data')]}},
                       'volumes':{'data':{'name':'existing'}}}
            engine.compose=lambda *a:json.dumps(effective).encode()
            old={'State':{'Running':True},'Id':'c','Image':'old'}
            def execute(args,output=None,timeout=900):
                return b'1 /data' if args[1]=='exec' else json.dumps([dict(Size=100)]).encode()
            with patch('updater.run',execute), patch('updater.stream_size', return_value=10240):
                with patch('updater.shutil.disk_usage',return_value=type('Usage',(),{'free':0})()):
                    with self.assertRaises(CDException):engine.preflight(old,{},root)
                with patch('updater.shutil.disk_usage',return_value=type('Usage',(),{'free':10**12})()):
                    engine.preflight(old,{},root)
                    effective['volumes']['data']['name']='different-empty-volume'
                    with self.assertRaises(CDException):engine.preflight(old,{},root)
                    effective['volumes']['data']['name']='existing'
                    effective['services']['sem']['volumes'][0]['read_only']=True
                    with self.assertRaises(CDException):engine.preflight(old,{},root)


class DataEstimateChecks(unittest.TestCase):
    def test_stream_counts_without_retaining_or_printing_payload(self):
        from updater import stream_size
        count = stream_size([sys.executable, '-c',
            'import sys; sys.stdout.buffer.write(b"synthetic-private" * 524288)'])
        self.assertEqual(count, len(b'synthetic-private') * 524288)

    def test_failed_or_empty_stream_rejected_without_private_output(self):
        from updater import stream_size
        for code in ['import sys; print("private"); sys.exit(1)',
                     'import sys; sys.stderr.write("private"); sys.exit(1)', 'pass']:
            with self.subTest(code=code), self.assertRaises(CDException) as caught:
                stream_size([sys.executable, '-c', code])
            self.assertNotIn('private', str(caught.exception).replace('private output withheld', ''))

    def test_timeout_rejected_even_after_stdout_closes(self):
        from updater import stream_size
        for code in ['import time; time.sleep(10)',
                     'import os,time; os.close(1); time.sleep(10)']:
            with self.subTest(code=code), self.assertRaises(CDException):
                stream_size([sys.executable, '-c', code], timeout=0.1)

    def test_preflight_does_not_exec_in_application_container(self):
        with tempfile.TemporaryDirectory() as root:
            engine = Docker(dict(service='sem', data_type='volume', data_source='existing'), Path(root))
            effective = {'services': {'sem': {'volumes': [dict(target='/data', type='volume', source='data')]}},
                         'volumes': {'data': {'name': 'existing'}}}
            engine.compose = lambda *a: json.dumps(effective).encode()
            def execute(args, output=None, timeout=900):
                self.assertEqual(args[:3], ['docker', 'image', 'inspect'])
                return json.dumps([dict(Size=100)]).encode()
            with patch('updater.stream_size', return_value=10240) as size, patch('updater.run', execute):
                engine.preflight({'State': {'Running': True}, 'Id': 'container', 'Image': 'old'}, {}, Path(root))
            size.assert_called_once_with(['docker', 'cp', 'container:/data/.', '-'])

    def test_missing_config_is_a_fixed_diagnostic(self):
        from updater import load_config
        with tempfile.TemporaryDirectory() as root, self.assertRaises(CDException) as caught:
            load_config(Path(root) / 'missing.json')
        self.assertIn('not configured', str(caught.exception))


class BackupChecks(unittest.TestCase):
    def test_backup_stream_ownership_keys_wal_and_manifest(self):
        with tempfile.TemporaryDirectory() as root:
            root=Path(root)
            source=root/'compose.json';source.write_text('{}')
            dest=root/'backup';dest.mkdir()
            cfg={'compose_files':[str(source)],'env_file':None}
            data=io.BytesIO()
            with tarfile.open(fileobj=data,mode='w') as archive:
                for name,body in [('sem.db',b'synthetic-db'),('sem.db-wal',b'wal'),('keys/key.xml',b'fake-key'),('images/avatar.png',b'png')]:
                    entry=tarfile.TarInfo(name);entry.uid=1654;entry.gid=1654;entry.mode=0o600;entry.size=len(body)
                    archive.addfile(entry,io.BytesIO(body))
            def execute(args,output=None,timeout=900):
                Path(output).write_bytes(data.getvalue() if args[1]=='cp' else b'synthetic-image')
            with patch('updater.run',execute):
                Docker(cfg,root).backup({'Id':'c'*64,'Image':'sha256:'+'d'*64},dest,{'services':{'sem':{'environment':{'SMTP_PASSWORD':'synthetic-only'}}}})
            manifest=read_json(dest/'SHA256SUMS.json',{})
            self.assertIn('data.tar',manifest)
            self.assertIn('old-image.tar',manifest)
            self.assertEqual(stat_mode(dest/'compose-resolved.private.json'),0o600)
            with tarfile.open(dest/'data.tar') as archive:
                self.assertEqual(set(archive.getnames()),{'sem.db','sem.db-wal','keys/key.xml','images/avatar.png'})
                self.assertTrue(all(m.uid==1654 and m.mode==0o600 for m in archive))

    def test_truncated_backup_rejected(self):
        with tempfile.TemporaryDirectory() as root:
            root=Path(root)
            def execute(args,output=None,timeout=900): Path(output).write_bytes(b'truncated')
            with patch('updater.run',execute),self.assertRaises(tarfile.ReadError):
                Docker({'compose_files':[],'env_file':None},root).backup({'Id':'c','Image':'sha256:'+'d'*64},root,{})



class LatestChecks(unittest.TestCase):
    """GitHub.latest：先頭の候補が整うまでの間も、反映済みより新しい検証済みの最新版を選ぶ（偽のAPI応答だけ）。"""
    JOBS=['integration-checks','integration-checks-dotnet','acceptance-browser','acceptance-browser-focused','acceptance-browser-progress','acceptance-browser-events']

    def build(self, shas, ok=(), pending=(), failed=(), manual=(), compare=None, deployed=None):
        """shas は新しい順。ok の版は統合・公開とも成功、pending は公開が実行中、failed は統合が失敗。"""
        base='/repos/'+REPOSITORY
        repo={'full_name':REPOSITORY}
        self.calls=[]
        r={base+'/actions/workflows/main-integration.yml':dict(id=8,path='.github/workflows/main-integration.yml'),
           base+'/actions/workflows/cd-image.yml':dict(id=9,path='.github/workflows/cd-image.yml'),
           base+'/commits?sha=main&per_page=30':[dict(sha=x) for x in shas]}
        releases=[];self.cands={}
        for i,sha in enumerate(shas):
            if sha not in set(ok)|set(pending)|set(failed)|set(manual): continue
            ir,pr=100+i,200+i
            tag=f'sem-cd-{sha}-{pr}-1'
            url=f'https://github.com/jp-raub/sem/releases/download/{tag}/candidate.json'
            releases.append(dict(tag_name=tag,draft=False,prerelease=True,assets=[dict(name='candidate.json',size=300,browser_download_url=url)]))
            c=dict(good(),commit=sha,integration_run=ir,publication_run=pr,image=IMAGE+'@sha256:'+format(i+1,'x')*64)
            if sha in manual: c['deployment_mode']='manual'
            self.cands[url]=c
            r[f'{base}/actions/runs/{pr}']=dict(repository=repo,head_repository=repo,event='workflow_run',head_branch='main',head_sha=sha,run_attempt=1,workflow_id=9,
                status='in_progress' if sha in pending else 'completed',conclusion=None if sha in pending else 'success')
            r[f'{base}/actions/runs/{ir}']=dict(repository=repo,head_repository=repo,event='push',head_branch='main',head_sha=sha,run_attempt=1,workflow_id=8,
                status='completed',conclusion='failure' if sha in failed else 'success')
            jobs=[dict(name=n,status='completed',conclusion='success') for n in self.JOBS]
            r[f'{base}/actions/runs/{ir}/attempts/1/jobs?per_page=100']=dict(total_count=6,jobs=jobs)
            r[f'{base}/git/ref/tags/{tag}']=dict(object=dict(type='commit',sha=sha))
        r[base+'/releases?per_page=30&page=1']=releases
        for (a,b),status in (compare or {}).items():
            r[f'{base}/compare/{a}...{b}?per_page=1']=dict(status=status)
        api=GitHub()
        def get(path):
            self.calls.append(path)
            return r[path]
        api.get=get
        api.download_candidate=lambda url:candidate(self.cands[url])
        return api

    A,B,C,D='a'*40,'b'*40,'c'*40,'d'*40

    def test_head_ready_is_chosen_without_compare(self):
        api=self.build([self.A,self.B,self.C],ok=[self.A,self.B])
        self.assertEqual(api.latest(self.C)['commit'],self.A)
        self.assertFalse([x for x in self.calls if '/compare/' in x or '/git/ref/heads' in x])

    def test_head_not_ready_uses_newest_verified_ancestor(self):
        api=self.build([self.A,self.B,self.C],ok=[self.B],pending=[self.A],compare={})
        self.assertEqual(api.latest(self.C)['commit'],self.B)
        self.assertIn('not ready yet',api.wait_reason)

    def test_deployed_and_older_are_never_candidates(self):
        api=self.build([self.A,self.B,self.C],ok=[self.C],pending=[self.A])
        self.assertIsNone(api.latest(self.C))   # C は反映済み。B は公開物なし。何も反映しない
        self.assertIn('publication still running for '+self.A[:12],api.wait_reason)

    def test_deployed_missing_from_recent_history_requires_ahead_comparison(self):
        # 反映済み（D）が最新30件に無いとき：比較で「新しい」と確かめられた版だけ。巻き戻し・別系統は反映しない。
        api=self.build([self.A,self.B],ok=[self.B],pending=[self.A],compare={(self.D,self.B):'ahead'})
        self.assertEqual(api.latest(self.D)['commit'],self.B)
        for status in ('behind','diverged','identical'):
            api=self.build([self.A,self.B],ok=[self.B],pending=[self.A],compare={(self.D,self.B):status})
            self.assertIsNone(api.latest(self.D),status)

    def test_failed_verification_is_skipped_not_deployed(self):
        api=self.build([self.A,self.B,self.C,self.D],ok=[self.C],pending=[self.A],failed=[self.B],compare={})
        self.assertEqual(api.latest(self.D)['commit'],self.C)

    def test_failed_head_with_no_other_candidate_is_visible_failure(self):
        api=self.build([self.A,self.B],failed=[self.A])
        with self.assertRaises(CDException):api.latest(self.B)

    def test_failed_head_still_deploys_older_verified(self):
        api=self.build([self.A,self.B,self.C],ok=[self.B],failed=[self.A],compare={})
        self.assertEqual(api.latest(self.C)['commit'],self.B)

    def test_manual_update_in_skipped_range_stops_the_jump(self):
        api=self.build([self.A,self.B,self.C],ok=[self.A,self.B],manual=[self.B],compare={})
        c=api.latest(self.C)
        self.assertEqual((c['commit'],c['deployment_mode']),(self.B,'manual'))   # Aへ飛ばず、Bの人の確認で止まる

    def test_api_request_budget_while_waiting(self):
        api=self.build([self.A,self.B,self.C],ok=[self.C],pending=[self.A])
        api.latest(self.C)
        self.assertLessEqual(len(self.calls),3)   # 公開APIの回数制限（60回/時、5分周期）に収める

    def test_first_install_without_deployed_picks_newest_verified(self):
        api=self.build([self.A,self.B],ok=[self.B],pending=[self.A],compare={})
        self.assertEqual(api.latest(None)['commit'],self.B)


def stat_mode(path):return path.stat().st_mode & 0o777


class ApiChecks(unittest.TestCase):
    def setUp(self):
        self.c=good()
        self.tag='sem-cd-'+self.c['commit']+'-22-1'
        self.release=dict(tag_name=self.tag,prerelease=True,draft=False)
        self.base='/repos/'+REPOSITORY
        repo={'full_name':REPOSITORY}
        self.integration=dict(repository=repo,head_repository=repo,event='push',head_branch='main',
            status='completed',conclusion='success',workflow_id=8,head_sha=self.c['commit'],run_attempt=1)
        self.publication=dict(repository=repo,head_repository=repo,event='workflow_run',head_branch='main',
            status='completed',conclusion='success',workflow_id=9,head_sha=self.c['commit'],run_attempt=1)
        self.responses={
          self.base+'/actions/runs/11':self.integration,
          self.base+'/actions/runs/22':self.publication,
          self.base+'/actions/runs/11/attempts/1/jobs?per_page=100':dict(total_count=6,jobs=[dict(name=n,status='completed',conclusion='success') for n in ['integration-checks','integration-checks-dotnet','acceptance-browser','acceptance-browser-focused','acceptance-browser-progress','acceptance-browser-events']]),
          self.base+'/actions/workflows/main-integration.yml':dict(id=8,path='.github/workflows/main-integration.yml'),
          self.base+'/actions/workflows/cd-image.yml':dict(id=9,path='.github/workflows/cd-image.yml'),
          self.base+'/git/ref/heads/main':dict(object=dict(sha=self.c['commit'])),
          self.base+'/git/ref/tags/'+self.tag:dict(object=dict(type='commit',sha=self.c['commit']))}
        self.api=GitHub();self.api.get=lambda path:self.responses[path]

    def test_api_eligibility(self):self.assertTrue(self.api.verify(self.c,self.release))

    def test_publish_identity_and_status(self):
        for field,value in [('conclusion','failure'),('conclusion','skipped'),('event','pull_request'),
             ('head_sha','f'*40),('run_attempt',2),('head_branch','feature'),('workflow_id',100),('status','in_progress')]:
            original=self.publication[field];self.publication[field]=value
            with self.subTest(field=field),self.assertRaises(CDException):self.api.verify(self.c,self.release)
            self.publication[field]=original

    def test_integration_identity(self):
        for field,value in [('head_sha','f'*40),('run_attempt',2)]:
            original=self.integration[field];self.integration[field]=value
            with self.assertRaises(CDException):self.api.verify(self.c,self.release)
            self.integration[field]=original

    def test_tag_not_name_only(self):
        ref=self.responses[self.base+'/git/ref/tags/'+self.tag]['object']
        for key,value in [('type','tag'),('sha','f'*40)]:
            old=ref[key];ref[key]=value
            with self.assertRaises(CDException):self.api.verify(self.c,self.release)
            ref[key]=old

    def test_release_invalid(self):
        for key,value in [('tag_name','sem-cd-other'),('draft',True),('prerelease',False)]:
            release={**self.release,key:value}
            with self.assertRaises(CDException):self.api.verify(self.c,release)

    def test_stale_main(self):
        self.responses[self.base+'/git/ref/heads/main']['object']['sha']='f'*40
        self.assertFalse(self.api.verify(self.c,self.release))

    def test_install_interpolation(self):
        from initialize import escape_dollars, runtime_environment
        value={'environment':{'SMTP_PASSWORD':'synthetic$literal${NOT_AN_ENV}'},'ports':['8080']}
        result=escape_dollars(value)
        self.assertEqual(result['environment']['SMTP_PASSWORD'],'synthetic$$literal$${NOT_AN_ENV}')
        self.assertEqual(value['environment']['SMTP_PASSWORD'],'synthetic$literal${NOT_AN_ENV}')
        self.assertEqual(runtime_environment(result['environment']),value['environment'])
        for literal in ('plain','$','$$','${NAME}','$NAME','x$$$y',None):
            self.assertEqual(runtime_environment(escape_dollars({'v':literal})),{'v':literal})


class SmokePortChecks(unittest.TestCase):
    def test_random_port_changes_on_restart(self):
        # Execute the real shell check against local command doubles, never Docker.
        with tempfile.TemporaryDirectory() as temporary:
            root=Path(temporary)
            scripts={
                'docker': r'''#!/usr/bin/env bash
set -eu
case "$1 $2" in
 'image inspect')
   if [[ "$*" == *'.Os'* ]]; then echo linux/amd64; else echo app; fi;;
 'port '*)
   if [ -f "$CD_SMOKE_STATE" ]; then echo 127.0.0.1:32002; else echo 127.0.0.1:32001; fi;;
 'restart '*) touch "$CD_SMOKE_STATE";;
esac
''',
                'curl': r'''#!/usr/bin/env bash
set -eu
expected=32001
if [ -f "$CD_SMOKE_STATE" ]; then expected=32002; fi
[[ "$*" == *"127.0.0.1:$expected/health/"* ]]
''',
                'sleep': '#!/bin/sh\nexit 0\n'}
            for name,content in scripts.items():
                (root/name).write_text(content);(root/name).chmod(0o700)
            result=subprocess.run(['bash',str(Path(__file__).with_name('image-smoke.sh')),'synthetic'],
                env={**os.environ,'PATH':str(root)+':'+os.environ['PATH'],
                     'CD_SMOKE_STATE':str(root/'restarted')},capture_output=True,text=True,timeout=10)
            self.assertEqual(result.returncode,0,result.stderr)
            self.assertIn('host port changed on restart; refreshed',result.stdout)


class ConfigSwitchChecks(unittest.TestCase):
    def test_changed_config_after_lock_fails_without_touching_state(self):
        import contextlib
        import updater
        old = {'state_directory': '/old', 'data_source': 'before'}
        new = {'state_directory': '/new', 'data_source': 'after'}
        with patch.object(sys, 'argv', ['sem-cd', 'pause']), \
             patch.object(updater.os, 'geteuid', return_value=0), \
             patch.object(updater, 'load_config', side_effect=[old, new]) as load, \
             patch.object(updater, 'locked', return_value=contextlib.nullcontext()) as lock, \
             patch.object(updater, 'Updater') as controller:
            with self.assertRaisesRegex(CDException, 'configuration changed'):
                updater.main()
            lock.assert_called_once_with('/old')
            self.assertEqual(load.call_count, 2)
            controller.assert_not_called()

    def test_unchanged_config_allows_control(self):
        import contextlib
        import updater
        config = {'state_directory': '/state', 'data_source': 'same'}
        state = {'paused': True, 'blocked': False, 'phase': 'configured'}
        with patch.object(sys, 'argv', ['sem-cd', 'pause']), \
             patch.object(updater.os, 'geteuid', return_value=0), \
             patch.object(updater, 'load_config', side_effect=[config, dict(config)]) as load, \
             patch.object(updater, 'locked', return_value=contextlib.nullcontext()), \
             patch.object(updater, 'Updater') as controller, \
             patch('builtins.print'):
            controller.return_value.state.return_value = state
            updater.main()
            self.assertEqual(load.call_count, 2)
            controller.return_value.save.assert_called_once_with(state, paused=True)


class HealthChecks(unittest.TestCase):
    """Docker.healthy with synthetic probes and a fake clock (no Docker, no network, no real sleep)."""
    INSPECT = json.dumps([{'State': {'Running': True}, 'NetworkSettings': {'Networks': {'n': {'IPAddress': '10.0.0.2'}}}}])

    def run_health(self, probes, step=60):
        """probes: callable(call_index, now)->(ok,status). Returns (result, progress_count, probe_count)."""
        clock = {'now': 0.0}
        calls = {'n': 0}
        def probe(address):
            calls['n'] += 1
            return probes(calls['n'], clock['now'])
        def sleep(seconds): clock['now'] += seconds * step / 2
        engine = Docker({'service': 'sem'}, Path('.'))
        progress = []
        with patch.object(updater_module, 'run', return_value=self.INSPECT), \
             patch.object(updater_module.time, 'sleep', sleep), \
             patch.object(updater_module.time, 'monotonic', lambda: clock['now']), \
             patch.object(Docker, 'probe', staticmethod(probe)):
            result = engine.healthy({'Id': 'c'*64}, lambda: progress.append(1))
        return result, len(progress), calls['n']

    def test_ready_status_reads_only_fixed_words(self):
        self.assertEqual(ready_status(b'{"status":"migration-held","secret":"x"}'), 'migration-held')
        self.assertEqual(ready_status(b'{"status":"migration-applying"}'), 'migration-applying')
        for bad in (b'', b'not json', b'[]', b'{"status":"anything"}', b'{"status":1}', b'\xff'):
            self.assertIsNone(ready_status(bad))

    def test_plain_ready_is_unchanged(self):
        self.assertIs(self.run_health(lambda n, t: (True, None))[0], True)

    def test_generic_unready_still_fails_after_original_budget(self):
        result, progress, count = self.run_health(lambda n, t: (False, None))
        self.assertIs(result, False)
        self.assertEqual(progress, 0)
        self.assertEqual(count, 60)

    def test_migrating_extends_wait_then_ready(self):
        # 200 probes of migration-applying (far beyond the old 60 attempts), then ready.
        result, progress, _ = self.run_health(lambda n, t: (False, 'migration-applying') if n <= 200 else (True, None), step=2)
        self.assertIs(result, True)
        self.assertEqual(progress, 1)

    def test_migrating_over_limit_fails(self):
        result, progress, _ = self.run_health(lambda n, t: (False, 'migration-applying'), step=2)
        self.assertIs(result, False)
        self.assertEqual(progress, 1)

    def test_migrating_limit_is_thirty_minutes(self):
        seen = []
        def probes(n, t):
            seen.append(t)
            return False, 'migration-applying'
        self.run_health(probes, step=2)
        self.assertGreater(max(seen) - min(seen), MIGRATION_WAIT_SECONDS)
        self.assertLessEqual(max(seen) - min(seen), MIGRATION_WAIT_SECONDS + 60)

    def test_held_is_returned_not_failed(self):
        result, _, count = self.run_health(lambda n, t: (False, 'migration-held'))
        self.assertEqual(result, MIGRATION_HELD)
        self.assertEqual(count, 1)

    def test_setup_pending_and_applying_are_held_not_failed(self):
        for word in ('setup-pending', 'setup-applying'):
            result, _, count = self.run_health(lambda n, t, w=word: (False, w))
            self.assertEqual(result, SETUP_HELD)
            self.assertEqual(count, 1)

    def test_setup_failed_is_failure(self):
        self.assertIs(self.run_health(lambda n, t: (False, 'setup-failed'))[0], False)

    def test_ready_status_reads_setup_words(self):
        for word in ('setup-pending', 'setup-applying', 'setup-failed'):
            self.assertEqual(ready_status(('{"status":"%s","x":"y"}' % word).encode()), word)

    def test_refused_is_failure(self):
        for word in ('migration-refused',):
            self.assertIs(self.run_health(lambda n, t, w=word: (False, w))[0], False)

    def test_migration_failed_is_returned_as_held_wait(self):
        result, _, count = self.run_health(lambda n, t: (False, 'migration-failed'))
        self.assertEqual(result, MIGRATION_FAILED)
        self.assertEqual(count, 1)

    def test_not_running_is_failure(self):
        with patch.object(updater_module, 'run', return_value=json.dumps([{'State': {'Running': False}}])):
            self.assertIs(Docker({'service': 'sem'}, Path('.')).healthy({'Id': 'c'*64}), False)


class CandidateReadyChecks(unittest.TestCase):
    """Docker.candidate_ready with a fake `docker`/`compose` (no Docker, no network)."""
    ID = 'sha256:' + '1'*64

    def setUp(self):
        c = good()
        self.commit, self.ref = c['commit'], c['image']
        self.container = {'Id': 'c'*64, 'Image': self.ID, 'State': {'Running': True},
                          'Config': {'Labels': {'com.docker.compose.project': 'sem-test', 'com.docker.compose.service': 'sem'}},
                          'Mounts': [{'Destination': '/data', 'Type': 'volume', 'Name': 'existing', 'RW': True}],
                          'NetworkSettings': {'Networks': {'n': {'IPAddress': '10.0.0.2'}}}}
        self.image = dict(Id=self.ID, Os='linux', Architecture='amd64', RepoDigests=[self.ref],
                          Config={'User': 'app', 'Labels': {'org.opencontainers.image.revision': self.commit,
                                  'org.opencontainers.image.source': 'https://github.com/' + REPOSITORY}})
        self.answer = (True, None)
        self.probed = []

    def ready(self):
        engine = Docker({'project': 'sem-test', 'service': 'sem', 'data_type': 'volume', 'data_source': 'existing'}, Path('.'))
        engine.compose = lambda *a, **kw: ('c'*64 + '\n').encode()
        def execute(args, output=None, timeout=900):
            if args == ['docker', 'inspect', 'c'*64]:
                return json.dumps([self.container]).encode()
            # candidate の参照を調べる（稼働中の image ID を調べ直すと、一致が常に成り立ってしまう）。
            self.assertEqual(args, ['docker', 'image', 'inspect', self.ref])
            return json.dumps([self.image]).encode()
        def probe(address):
            self.probed.append(address)
            if isinstance(self.answer, Exception):
                raise self.answer
            return self.answer
        with patch.object(updater_module, 'run', execute), patch.object(Docker, 'probe', staticmethod(probe)):
            return engine.candidate_ready(self.commit, self.ref)

    def test_candidate_ready_requires_running_same_image_and_200(self):
        self.assertIs(self.ready(), True)
        self.assertEqual(self.probed, ['10.0.0.2'])
        labels = 'org.opencontainers.image.revision'
        for name, change in [
                ('stopped', lambda: self.container['State'].update(Running=False)),
                ('other image', lambda: self.container.update(Image='sha256:' + '2'*64)),
                ('revision', lambda: self.image['Config']['Labels'].update({labels: 'f'*40})),
                ('digest', lambda: self.image.update(RepoDigests=[])),
                ('compose identity', lambda: self.container['Config']['Labels'].update({'com.docker.compose.project': 'other'})),
                ('data mount', lambda: self.container['Mounts'][0].update(Name='empty-new-volume')),
                ('no address', lambda: self.container['NetworkSettings'].update(Networks={})),
                ('held', lambda: setattr(self, 'answer', (False, 'migration-held'))),
                ('failed', lambda: setattr(self, 'answer', (False, 'migration-failed'))),
                ('unready', lambda: setattr(self, 'answer', (False, None)))]:
            with self.subTest(name):
                self.setUp(); change()
                self.assertIs(self.ready(), False)

    def test_resume_waits_while_applying_or_unreachable(self):
        import urllib.error
        for answer in [(False, 'migration-applying'), OSError('refused'), urllib.error.URLError('refused'),
                       CDException('Unexpected HTTP redirect')]:
            with self.subTest(answer=answer):
                self.answer = answer
                self.assertIs(self.ready(), False)


if __name__=='__main__': unittest.main()
