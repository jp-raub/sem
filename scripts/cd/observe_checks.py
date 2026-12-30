#!/usr/bin/env python3
import copy
import io
import json
import os
import contextlib
import tempfile
from pathlib import Path
import unittest
from unittest.mock import patch
from email.message import Message
import urllib.error
import observe

TEST_ORIGIN = 'https://runtime.example.invalid'

C = dict(deployment_mode='auto', schema=1, repository='jp-raub/sem', commit='a'*40,
    image='ghcr.io/jp-raub/sem@sha256:'+'b'*64, platform='linux/amd64',
    integration_run=1, integration_attempt=1, publication_run=2, publication_attempt=3)

class Checks(unittest.TestCase):
    def good(self, path, nonce):
        return (dict(observe.expected_identity(C), probe=nonce) if path == '/api/version'
                else dict(status='mock-ui-ready', probe=nonce))
    def run_observation(self, fetch, budget=100):
        tick=[0]
        def wait(seconds): tick[0]+=seconds
        return observe.observe(C,fetch,clock=lambda:tick[0],wait=wait,budget=budget,interval=20)
    def test_three_matches_require_time_separation(self):
        calls=[]
        def fetch(p,n):calls.append((p,n));return self.good(p,n)
        self.assertEqual(self.run_observation(fetch)['state'],'runtime-match')
        self.assertEqual(len(calls),6)
        self.assertEqual(len({n for p,n in calls}),6)
    def test_mismatch_resets_consecutive_matches(self):
        calls=[0]
        def fetch(p,n):
            calls[0]+=1
            if calls[0]==3: raise observe.ObservationError('STALE')
            return self.good(p,n)
        self.assertEqual(self.run_observation(fetch,budget=80)['state'],'unconfirmed')
    def reject_mutation(self, change):
        def fetch(p,n):
            d=self.good(p,n)
            if p=='/api/version':change(d)
            return d
        self.assertEqual(self.run_observation(fetch)['state'],'unconfirmed')
    def test_same_sha_different_build(self):self.reject_mutation(lambda d:d.update(buildId='run-2-4',publicationAttempt='4'))
    def test_old_sha(self):self.reject_mutation(lambda d:d.update(commit='c'*40))
    def test_cache_nonce(self):self.reject_mutation(lambda d:d.update(probe='0'*32))
    def test_boolean_schema(self):self.reject_mutation(lambda d:d.update(schema=True))
    def test_extra_key(self):self.reject_mutation(lambda d:d.update(host='private'))
    def test_missing_key(self):self.reject_mutation(lambda d:d.pop('buildId'))
    def test_development_build(self):self.reject_mutation(lambda d:d.update(channel='development',commit=None,buildId=None))
    def test_non_string_run(self):self.reject_mutation(lambda d:d.update(publicationRun=2))
    def test_unready_or_cached_readiness(self):
        for ready in ({'status':'mock-ui-ready','probe':'old'}, {'status':'failed','probe':None}, {}):
            self.assertEqual(self.run_observation(lambda p,n:self.good(p,n) if p=='/api/version' else ready)['state'],'unconfirmed')
    def test_timeout_never_means_success(self):
        def fail(p,n):raise observe.ObservationError('HTTPS_OR_INVALID_RESPONSE')
        self.assertEqual(self.run_observation(fail),dict(state='unconfirmed',samples=0,reason='HTTPS_OR_INVALID_RESPONSE'))
    def event(self):
        return dict(workflow_run=dict(repository={'full_name':'jp-raub/sem'},head_repository={'full_name':'jp-raub/sem'},
            event='workflow_run',head_branch='main',status='completed',conclusion='success',id=2,run_attempt=3,head_sha='a'*40))
    def test_eligible_trigger(self):
        class GH:
            def latest(self):return copy.deepcopy(C)
        self.assertEqual(observe.eligible(GH(),self.event()),C)
        self.assertEqual(observe.eligible(GH(),None),C)
    def test_other_or_failed_trigger_not_accepted(self):
        class GH:
            def latest(self):return C
        for key,val in [('id',9),('run_attempt',4),('head_sha','c'*40),('conclusion','failure'),('event','pull_request')]:
            event=self.event();event['workflow_run'][key]=val
            with self.assertRaises(observe.ObservationError):observe.eligible(GH(),event)
    def test_invalid_trigger_is_not_a_superseded_candidate(self):
        class GH:
            def latest(self):
                self.fail('invalid event must fail before candidate request')
        for key, value in [('id', True), ('run_attempt', 0), ('head_sha', 'bad'),
                           ('head_repository', None), ('conclusion', 'failure')]:
            event = self.event()
            event['workflow_run'][key] = value
            with self.subTest(key=key), self.assertRaisesRegex(observe.ObservationError, '^INVALID_TRIGGER$'):
                observe.eligible(GH(), event)

    def test_stale_trigger_observes_current_candidate_without_weakening_final_check(self):
        with tempfile.TemporaryDirectory() as folder:
            before = os.getcwd()
            try:
                os.chdir(folder)
                event = self.event()
                event['workflow_run']['id'] = 9  # valid old run, not current publication
                Path('event.json').write_text(json.dumps(event))
                env = {'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_run',
                       'GITHUB_EVENT_PATH':str(Path(folder)/'event.json'), 'SEM_PUBLIC_ORIGIN':TEST_ORIGIN}
                with patch.dict(os.environ, env, clear=True), patch('observe.GitHub'), \
                     patch('observe.eligible', side_effect=[C, C]) as eligible, \
                     patch('observe.observe', return_value={'state':'runtime-match','samples':3,'reason':'FRESH_BUILD_AND_READY'}), \
                     contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(observe.main(), 0)
                    self.assertEqual(eligible.call_count, 2)
                    self.assertTrue(all(call.args[1] is None for call in eligible.call_args_list))
                self.assertEqual(json.loads(Path('verification/runtime-observation.json').read_text())['state'], 'runtime-match')
            finally:
                os.chdir(before)

    def test_stale_trigger_with_real_candidate_logic_and_three_fresh_samples(self):
        with tempfile.TemporaryDirectory() as folder:
            before = os.getcwd()
            try:
                os.chdir(folder)
                event = self.event()
                event['workflow_run']['id'] = 9
                Path('event.json').write_text(json.dumps(event))
                env = {'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_run',
                       'GITHUB_EVENT_PATH':str(Path(folder)/'event.json'), 'SEM_PUBLIC_ORIGIN':TEST_ORIGIN}
                tick = [0]
                real_observe = observe.observe
                def simulate(c, fetch):
                    return real_observe(c, fetch, clock=lambda:tick[0],
                                        wait=lambda seconds:tick.__setitem__(0,tick[0]+seconds), budget=100)
                with patch.dict(os.environ,env,clear=True), patch('observe.GitHub') as gh, \
                     patch('observe.fresh_json', side_effect=lambda path,nonce,origin:self.good(path,nonce)), \
                     patch('observe.observe', side_effect=simulate), contextlib.redirect_stdout(io.StringIO()):
                    gh.return_value.latest.return_value = C
                    self.assertEqual(observe.main(),0)
                    self.assertEqual(gh.return_value.latest.call_count,2)
                report = json.loads(Path('verification/runtime-observation.json').read_text())
                self.assertEqual((report['state'],report['samples']), ('runtime-match',3))
            finally:
                os.chdir(before)

    def test_final_current_candidate_change_is_unconfirmed(self):
        changed = dict(C, commit='c'*40)
        with tempfile.TemporaryDirectory() as folder:
            before = os.getcwd()
            try:
                os.chdir(folder)
                env = {'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch',
                       'SEM_PUBLIC_ORIGIN':TEST_ORIGIN}
                with patch.dict(os.environ, env, clear=True), patch('observe.GitHub'), \
                     patch('observe.eligible', side_effect=[C, changed]), \
                     patch('observe.observe', return_value={'state':'runtime-match','samples':3,'reason':'FRESH_BUILD_AND_READY'}), \
                     contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(observe.main(), 1)
                result = json.loads(Path('verification/runtime-observation.json').read_text())
                self.assertEqual(result['state'], 'unconfirmed')
                self.assertEqual(result['reason'], 'CANDIDATE_CHANGED_DURING_OBSERVATION')
            finally:
                os.chdir(before)

    def test_bad_trigger_cannot_observe_an_unrelated_event(self):
        with tempfile.TemporaryDirectory() as folder:
            before = os.getcwd()
            try:
                os.chdir(folder)
                event = self.event()
                event['workflow_run']['head_repository']['full_name'] = 'someone/else'
                Path('event.json').write_text(json.dumps(event))
                env = {'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_run',
                       'GITHUB_EVENT_PATH':str(Path(folder)/'event.json'), 'SEM_PUBLIC_ORIGIN':TEST_ORIGIN}
                with patch.dict(os.environ, env, clear=True), patch('observe.GitHub') as gh, \
                     patch('observe.observe') as runtime, contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(observe.main(), 1)
                    gh.assert_not_called()
                    runtime.assert_not_called()
                self.assertEqual(json.loads(Path('verification/runtime-observation.json').read_text())['reason'], 'INVALID_TRIGGER')
            finally:
                os.chdir(before)

    def fake_github(self, integration=None, publication=None, *, sha='d'*40, fail=False):
        """現在のmain HEADに対する実行一覧を返す合成GitHub。本文・URLは持たない。"""
        owner = self
        class GH:
            def latest(self):return None
            def current_main(self):return sha
            def get(self, path):
                if fail:raise observe.CDException('GitHub request failed (http 502) actions; application unchanged')
                owner.assertIn('head_sha='+sha,path)
                workflow = 'main-integration' if '/main-integration.yml/' in path else 'cd-image'
                runs = integration if workflow == 'main-integration' else publication
                return {'workflow_runs':[dict(r,head_sha=r.get('head_sha',sha)) for r in (runs or [])]}
        return GH()
    def test_stale_notice_names_fixed_reason_for_newer_head(self):
        # 観測した候補（commit=a…）がmainの先頭（d…）より古いとき、先頭の状態を固定語で返す。
        push=lambda status,conclusion=None:dict(event='push',status=status,conclusion=conclusion)
        pub=lambda status,conclusion=None:dict(event='workflow_run',status=status,conclusion=conclusion)
        cases=[('INTEGRATION_NOT_SUCCESSFUL',[push('completed','failure')],[]),
               ('INTEGRATION_PENDING',[push('in_progress')],[]),
               ('PUBLICATION_PENDING',[push('completed','success')],[pub('queued')]),
               ('HEAD_NOT_PUBLISHED',[push('completed','success')],[pub('completed','success')])]
        for reason,integration,publication in cases:
            with self.subTest(reason=reason):
                notice=observe.stale_notice(self.fake_github(integration,publication),C)
                self.assertEqual(notice,{'head':'d'*12,'reason':reason})
                self.assertIn(reason,observe.STALE_TEXT)
    def test_stale_notice_is_none_when_same_unknown_or_api_failure(self):
        self.assertIsNone(observe.stale_notice(self.fake_github(sha=C['commit']),C))
        self.assertIsNone(observe.stale_notice(self.fake_github(fail=True),C))
        class Odd:
            def current_main(self):return 'not-a-sha'
        self.assertIsNone(observe.stale_notice(Odd(),C))
    def test_main_warns_when_public_build_is_older_than_head_but_keeps_exit_zero(self):
        with tempfile.TemporaryDirectory() as folder:
            before=os.getcwd()
            try:
                os.chdir(folder)
                env={'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch',
                     'SEM_PUBLIC_ORIGIN':TEST_ORIGIN,'GITHUB_STEP_SUMMARY':str(Path(folder)/'summary.md')}
                gh=self.fake_github([dict(event='push',status='completed',conclusion='failure')])
                output=io.StringIO()
                with patch.dict(os.environ,env,clear=True), patch('observe.GitHub',return_value=gh), \
                     patch('observe.eligible',return_value=C), \
                     patch('observe.observe',return_value={'state':'runtime-match','samples':3,'reason':'FRESH_BUILD_AND_READY'}), \
                     contextlib.redirect_stdout(output):
                    self.assertEqual(observe.main(),0)  # 判定は変えない
                self.assertIn('::warning title=SEM 公開版がmainの先頭より古い::',output.getvalue())
                self.assertIn('統合検証が成功していません',output.getvalue())
                summary=Path(env['GITHUB_STEP_SUMMARY']).read_text()
                self.assertIn('d'*12,summary)
                report=json.loads(Path('verification/runtime-observation.json').read_text())
                self.assertEqual(report['state'],'runtime-match')
                self.assertEqual(report['stale'],{'head':'d'*12,'reason':'INTEGRATION_NOT_SUCCESSFUL'})
                for text in [output.getvalue(),summary,Path('verification/runtime-observation.json').read_text()]:
                    self.assertNotIn(TEST_ORIGIN,text)
            finally:os.chdir(before)
    def test_main_has_no_stale_warning_when_candidate_is_head(self):
        with tempfile.TemporaryDirectory() as folder:
            before=os.getcwd()
            try:
                os.chdir(folder)
                env={'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch','SEM_PUBLIC_ORIGIN':TEST_ORIGIN}
                output=io.StringIO()
                with patch.dict(os.environ,env,clear=True), patch('observe.GitHub',return_value=self.fake_github(sha=C['commit'])), \
                     patch('observe.eligible',return_value=C), \
                     patch('observe.observe',return_value={'state':'runtime-match','samples':3,'reason':'FRESH_BUILD_AND_READY'}), \
                     contextlib.redirect_stdout(output):
                    self.assertEqual(observe.main(),0)
                self.assertNotIn('より古い',output.getvalue())
                self.assertNotIn('stale',json.loads(Path('verification/runtime-observation.json').read_text()))
            finally:os.chdir(before)
    def test_no_eligible_candidate(self):
        # 実行がまったく無い＝本物の欠落。失敗のまま。
        with self.assertRaisesRegex(observe.ObservationError,'^NO_ELIGIBLE_CURRENT_CANDIDATE$') as ctx:
            observe.eligible(self.fake_github(),None)
        self.assertNotIsInstance(ctx.exception,observe.DeferredObservation)
    def test_integration_success_and_publication_finished_without_candidate_still_fails(self):
        gh=self.fake_github([dict(event='push',status='completed',conclusion='success')],
                            [dict(event='workflow_run',status='completed',conclusion='success')])
        with self.assertRaisesRegex(observe.ObservationError,'^NO_ELIGIBLE_CURRENT_CANDIDATE$'):
            observe.eligible(gh,None)
    def test_deferral_categories(self):
        push=lambda status,conclusion=None:dict(event='push',status=status,conclusion=conclusion)
        pub=lambda status,conclusion=None:dict(event='workflow_run',status=status,conclusion=conclusion)
        cases=[
            ('INTEGRATION_PENDING',[push('queued')],[]),
            ('INTEGRATION_PENDING',[push('in_progress')],[]),
            ('INTEGRATION_NOT_SUCCESSFUL',[push('completed','cancelled')],[]),
            ('INTEGRATION_NOT_SUCCESSFUL',[push('completed','failure')],[]),
            ('PUBLICATION_PENDING',[push('completed','success')],[pub('in_progress')]),
            ('PUBLICATION_PENDING',[push('completed','success')],[pub('completed','success'),pub('queued')]),
        ]
        for reason,integration,publication in cases:
            with self.subTest(reason=reason,integration=integration):
                gh=self.fake_github(integration,publication)
                with self.assertRaises(observe.DeferredObservation) as ctx:
                    observe.eligible(gh,None)
                self.assertEqual(str(ctx.exception),reason)
                self.assertEqual(observe.deferral_reason(gh),reason)
    def test_other_head_runs_are_not_counted(self):
        gh=self.fake_github([dict(event='push',status='in_progress',head_sha='e'*40)])
        with self.assertRaisesRegex(observe.ObservationError,'^NO_ELIGIBLE_CURRENT_CANDIDATE$'):observe.eligible(gh,None)
    def test_github_api_failure_is_not_deferred(self):
        with self.assertRaises(observe.CDException):observe.eligible(self.fake_github(fail=True),None)
    def run_main(self, gh, event_name='workflow_dispatch'):
        with tempfile.TemporaryDirectory() as folder:
            before=os.getcwd()
            try:
                os.chdir(folder)
                env={'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':event_name,
                     'SEM_PUBLIC_ORIGIN':TEST_ORIGIN,'GITHUB_STEP_SUMMARY':str(Path(folder)/'summary.md')}
                output=io.StringIO()
                with patch.dict(os.environ,env,clear=True), patch('observe.GitHub',return_value=gh), \
                     patch('observe.observe') as runtime, contextlib.redirect_stdout(output):
                    code=observe.main()
                    runtime.assert_not_called()
                artifact=Path('verification/runtime-observation.json').read_text()
                summary=Path(env['GITHUB_STEP_SUMMARY']).read_text()
                return code,json.loads(artifact),output.getvalue()+summary+artifact
            finally:os.chdir(before)
    def test_main_reports_deferred_with_exit_zero_and_no_secret(self):
        for reason,integration,publication in [
                ('INTEGRATION_PENDING',[dict(event='push',status='queued')],[]),
                ('INTEGRATION_NOT_SUCCESSFUL',[dict(event='push',status='completed',conclusion='cancelled')],[]),
                ('PUBLICATION_PENDING',[dict(event='push',status='completed',conclusion='success')],[dict(event='workflow_run',status='in_progress')])]:
            with self.subTest(reason=reason):
                code,report,text=self.run_main(self.fake_github(integration,publication))
                self.assertEqual(code,0)
                self.assertEqual((report['state'],report['reason']),('deferred',reason))
                self.assertIn('次の公開周期が観測します',text)
                self.assertNotIn(TEST_ORIGIN,text);self.assertNotIn('runtime.example.invalid',text)
    def test_main_real_absence_and_api_failure_still_fail(self):
        code,report,_=self.run_main(self.fake_github())
        self.assertEqual((code,report['state'],report['reason']),(1,'unconfirmed','NO_ELIGIBLE_CURRENT_CANDIDATE'))
        code,report,text=self.run_main(self.fake_github(fail=True))
        self.assertEqual((code,report['state'],report['reason']),(1,'unconfirmed','CANDIDATE_VERIFICATION_UNAVAILABLE'))
        self.assertEqual(report['verification_error'],'GITHUB_REQUEST_FAILED')
        self.assertNotIn('http 502',text)
    def test_human_wait_requires_candidate_version_and_three_same_words(self):
        for word in ('migration-held','migration-failed','migration-applying','setup-pending'):
            def fetch(p,n,word=word):
                if p=='/api/version':return self.good(p,n)
                raise observe.HumanWait(word)
            r=self.run_observation(fetch)
            self.assertEqual((r['state'],r['reason'],r['samples']),('human-wait',word,3))
        def old_build(p,n):
            if p=='/api/version':raise observe.ObservationError('RUNTIME_BUILD_MISMATCH')
            raise observe.HumanWait('migration-held')
        self.assertEqual(self.run_observation(old_build)['state'],'unconfirmed')
        seq=iter(['migration-held','migration-failed']*20)
        def mixed(p,n):
            if p=='/api/version':return self.good(p,n)
            raise observe.HumanWait(next(seq))
        self.assertEqual(self.run_observation(mixed)['state'],'unconfirmed')
    def test_ready_503_fixed_words_only(self):
        probe='a'*32
        def run(body,code=503):
            err=urllib.error.HTTPError(TEST_ORIGIN,code,'x',Message(),io.BytesIO(body))
            with patch('observe.urllib.request.build_opener') as make:
                make.return_value.open.side_effect=err
                return observe.fresh_json('/health/ready',probe,origin=TEST_ORIGIN)
        with self.assertRaises(observe.HumanWait) as cm:run(b'{"status":"migration-held"}')
        self.assertEqual(cm.exception.status,'migration-held')
        for body,code in [(b'{"status":"migration-refused"}',503),(b'{"status":"setup-failed"}',503),(b'{"status":"x","a":1}',503),(b'<html>',503),(b'{"status":"migration-held"}',500)]:
            with self.assertRaises(observe.ObservationError) as cm:run(body,code)
            self.assertNotIsInstance(cm.exception,observe.HumanWait)
    def test_main_human_wait_exits_zero_with_warning(self):
        tick=[0]
        with tempfile.TemporaryDirectory() as folder:
            before=os.getcwd()
            try:
                os.chdir(folder)
                env={'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch','SEM_PUBLIC_ORIGIN':TEST_ORIGIN}
                out=io.StringIO()
                with patch.dict(os.environ,env,clear=True), patch('observe.GitHub'), \
                     patch('observe.eligible',return_value=C), \
                     patch('observe.observe',return_value={'state':'human-wait','samples':3,'reason':'migration-held'}), \
                     contextlib.redirect_stdout(out):
                    self.assertEqual(observe.main(),0)
                self.assertIn('::warning',out.getvalue())
                self.assertEqual(json.loads(Path('verification/runtime-observation.json').read_text())['state'],'human-wait')
            finally:os.chdir(before)
    def test_final_stage_deferral_is_not_success(self):
        with tempfile.TemporaryDirectory() as folder:
            before=os.getcwd()
            try:
                os.chdir(folder)
                env={'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch','SEM_PUBLIC_ORIGIN':TEST_ORIGIN}
                with patch.dict(os.environ,env,clear=True), patch('observe.GitHub'), \
                     patch('observe.eligible',side_effect=[C,observe.DeferredObservation('INTEGRATION_PENDING')]), \
                     patch('observe.observe',return_value={'state':'runtime-match','samples':3,'reason':'FRESH_BUILD_AND_READY'}), \
                     contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(observe.main(),1)
                self.assertEqual(json.loads(Path('verification/runtime-observation.json').read_text())['reason'],'CANDIDATE_CHANGED_DURING_OBSERVATION')
            finally:os.chdir(before)
    def http(self, *, body=None, status=200, content_type='application/json', cache='no-store', final=None):
        probe='a'*32
        url=TEST_ORIGIN+'/api/version?probe='+probe
        class Response(io.BytesIO):
            def geturl(self):return final or url
        response=Response(body if body is not None else json.dumps(self.good('/api/version',probe)).encode())
        response.status=status;response.headers=Message();response.headers['Content-Type']=content_type
        response.headers['Cache-Control']=cache
        class Opener:
            def open(inner,req,timeout):
                self.assertEqual(req.full_url,url)
                self.assertNotIn('Authorization',req.headers)
                return response
        with patch('observe.urllib.request.build_opener',return_value=Opener()):
            return observe.fresh_json('/api/version',probe,origin=TEST_ORIGIN)
    def test_fresh_https_json(self):self.assertEqual(self.http()['commit'],'a'*40)
    def test_http_error_html_cache_redirect_and_large_rejected(self):
        for opts in [dict(status=503),dict(status=302),dict(content_type='text/html'),dict(cache='public'),
                     dict(final='https://evil.invalid'),dict(body=b'x'*8193),dict(body=b'<html>OK</html>'),dict(body=b'{"x":1,"x":2}')]:
            with self.assertRaises(observe.ObservationError):self.http(**opts)
    def test_tls_network_and_redirect_errors_rejected(self):
        for error in [urllib.error.URLError('synthetic TLS error'),observe.CDException('Unexpected HTTP redirect')]:
            with patch('observe.urllib.request.build_opener') as make:
                make.return_value.open.side_effect=error
                with self.assertRaises(observe.ObservationError):observe.fresh_json('/api/version','a'*32,origin=TEST_ORIGIN)
    def test_no_arbitrary_url_or_probe(self):
        for path,probe in [('https://evil.invalid','a'*32),('/api/version','bad')]:
            with self.assertRaises(observe.ObservationError):observe.fresh_json(path,probe)
    def test_origin_is_required_and_no_network_fallback(self):
        with patch.dict(os.environ, {}, clear=True), patch('observe.urllib.request.build_opener') as make:
            with self.assertRaisesRegex(observe.ObservationError, '^PUBLIC_ORIGIN_REQUIRED$'):
                observe.fresh_json('/api/version', 'a'*32)
            make.assert_not_called()
    def test_environment_origin_and_normalization(self):
        with patch.dict(os.environ, {'SEM_PUBLIC_ORIGIN':'https://RUNTIME.example.invalid:8443/'}):
            self.assertEqual(observe.configured_origin(),'https://runtime.example.invalid:8443')
        self.assertEqual(observe.configured_origin('https://[2001:db8::1]:8443'),'https://[2001:db8::1]:8443')
    def test_invalid_origins_are_rejected_without_value_disclosure(self):
        for value in ['http://runtime.example.invalid','https://name:password@runtime.example.invalid',
                      'https://runtime.example.invalid/path','https://runtime.example.invalid?token=hidden',
                      'https://runtime.example.invalid#hidden','https://runtime.example.invalid?',
                      'https://runtime.example.invalid:0','https://runtime.example.invalid:65536',
                      'https://runtime.example.invalid:','https://bad_host.invalid','https://-bad.invalid',
                      'https://runtime.example.invalid\n',' https://runtime.example.invalid','https://[broken']:
            with patch('observe.urllib.request.build_opener') as make:
                with self.assertRaisesRegex(observe.ObservationError, '^INVALID_PUBLIC_ORIGIN$'):
                    observe.fresh_json('/api/version','a'*32,origin=value)
                make.assert_not_called()
    def test_main_missing_origin_fails_before_candidate_network(self):
        with tempfile.TemporaryDirectory() as folder:
            before=os.getcwd()
            try:
                os.chdir(folder)
                with patch.dict(os.environ, {'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch'},clear=True), patch('observe.GitHub') as gh, contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(observe.main(),1)
                    gh.assert_not_called()
                    report=json.loads(Path('verification/runtime-observation.json').read_text())
                    self.assertEqual(report['reason'],'PUBLIC_ORIGIN_REQUIRED')
            finally:os.chdir(before)
    def test_summary_and_artifact_never_include_origin(self):
        with tempfile.TemporaryDirectory() as folder:
            before=os.getcwd()
            try:
                os.chdir(folder)
                env={'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch',
                     'SEM_PUBLIC_ORIGIN':TEST_ORIGIN,'GITHUB_STEP_SUMMARY':str(Path(folder)/'summary.md')}
                output=io.StringIO()
                with patch.dict(os.environ,env,clear=True), patch('observe.eligible',return_value=C), patch('observe.observe',return_value={'state':'runtime-match','samples':3,'reason':'FRESH_BUILD_AND_READY'}), contextlib.redirect_stdout(output):
                    self.assertEqual(observe.main(),0)
                for text in [output.getvalue(),Path(env['GITHUB_STEP_SUMMARY']).read_text(),Path('verification/runtime-observation.json').read_text()]:
                    self.assertNotIn(TEST_ORIGIN,text)
                    self.assertNotIn('runtime.example.invalid',text)
            finally:os.chdir(before)
    def test_candidate_failure_diagnostics_are_safe_and_fail_closed(self):
        # A matched runtime is not success until the final candidate check succeeds.
        cases = [
            (observe.CDException('GitHub request failed; application unchanged'), 'GITHUB_REQUEST_FAILED'),
            (observe.CDException('Candidate download failed'), 'CANDIDATE_DOWNLOAD_FAILED'),
            (observe.CDException('private-secret-url'), 'OTHER_CD_ERROR'),
            (KeyError('private-secret-url'), 'MISSING_REQUIRED_FIELD'),
            (ValueError('private-secret-url'), 'INVALID_DATA'),
            (OSError('private-secret-url'), 'SYSTEM_IO_ERROR'),
        ]
        for error, category in cases:
            with self.subTest(category=category), tempfile.TemporaryDirectory() as folder:
                before=os.getcwd()
                try:
                    os.chdir(folder)
                    env={'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch',
                         'SEM_PUBLIC_ORIGIN':TEST_ORIGIN,'GITHUB_STEP_SUMMARY':str(Path(folder)/'summary.md')}
                    output=io.StringIO()
                    with patch.dict(os.environ,env,clear=True), patch('observe.eligible',side_effect=[C,error]) as eligible, patch('observe.observe',return_value={'state':'runtime-match','samples':3,'reason':'FRESH_BUILD_AND_READY'}), contextlib.redirect_stdout(output):
                        self.assertEqual(observe.main(),1)
                        self.assertEqual(eligible.call_count,2)
                    artifact=Path('verification/runtime-observation.json').read_text()
                    report=json.loads(artifact)
                    self.assertEqual(report['state'],'unconfirmed')
                    self.assertEqual(report['samples'],3)
                    self.assertEqual(report['reason'],'CANDIDATE_VERIFICATION_UNAVAILABLE')
                    self.assertEqual(report['verification_stage'],'final_candidate')
                    self.assertEqual(report['verification_error'],category)
                    for text in (output.getvalue(),Path(env['GITHUB_STEP_SUMMARY']).read_text(),artifact):
                        self.assertNotIn('private-secret-url',text)
                        self.assertNotIn(TEST_ORIGIN,text)
                    self.assertIn('3回一致',output.getvalue())
                finally:os.chdir(before)
    def test_github_error_context_is_safely_classified(self):
        # Exercise the real updater wrapper; suppressed context must not leak URL or body.
        for code, category in [(401,'GITHUB_HTTP_401'),(403,'GITHUB_HTTP_403'),
                               (404,'GITHUB_HTTP_404'),(429,'GITHUB_HTTP_429'),
                               (502,'GITHUB_HTTP_5XX'),(418,'GITHUB_HTTP_OTHER_4XX')]:
            with self.subTest(code=code), patch('updater.urllib.request.build_opener') as opener:
                opener.return_value.open.side_effect=urllib.error.HTTPError('https://secret.invalid',code,'private-secret',{},None)
                try:
                    observe.GitHub().get('/repos/jp-raub/sem/test')
                    self.fail('expected CDException')
                except observe.CDException as error:
                    self.assertEqual(observe.verification_error(error),category)
        with patch('updater.urllib.request.build_opener') as opener:
            opener.return_value.open.side_effect=urllib.error.URLError('private-secret')
            try:
                observe.GitHub().get('/repos/jp-raub/sem/test')
                self.fail('expected CDException')
            except observe.CDException as error:
                self.assertEqual(observe.verification_error(error),'GITHUB_CONNECTION_ERROR')

    def test_initial_candidate_failure_has_correct_stage(self):
        with tempfile.TemporaryDirectory() as folder:
            before=os.getcwd()
            try:
                os.chdir(folder)
                env={'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch','SEM_PUBLIC_ORIGIN':TEST_ORIGIN}
                with patch.dict(os.environ,env,clear=True), patch('observe.eligible',side_effect=KeyError('private-secret-url')), patch('observe.observe') as runtime, contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(observe.main(),1)
                    runtime.assert_not_called()
                report=json.loads(Path('verification/runtime-observation.json').read_text())
                self.assertEqual(report['verification_stage'],'initial_candidate')
                self.assertEqual(report['verification_error'],'MISSING_REQUIRED_FIELD')
            finally:os.chdir(before)
    def test_success_still_requires_final_candidate_revalidation(self):
        with tempfile.TemporaryDirectory() as folder:
            before=os.getcwd()
            try:
                os.chdir(folder)
                env={'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_dispatch','SEM_PUBLIC_ORIGIN':TEST_ORIGIN}
                with patch.dict(os.environ,env,clear=True), patch('observe.eligible',side_effect=[C,C]) as eligible, patch('observe.observe',return_value={'state':'runtime-match','samples':3,'reason':'FRESH_BUILD_AND_READY'}), contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(observe.main(),0)
                    self.assertEqual(eligible.call_count,2)
            finally:os.chdir(before)

    def test_mock_boundary_and_footer_are_explicit(self):
        root=Path(__file__).resolve().parents[2]
        source=(root/'src/Sem.Web/Program.cs').read_text()
        self.assertIn('sem-runtime-footer',source)
        self.assertIn('UIデモ版',source)
        self.assertIn('mock-ui-ready',source)
        # PR128の「全モードでDB参照なし」は分離段階の制約。現在は既定demoと明示実認証を分ける。
        self.assertIn('product is null ? null : await ProductStorage.OpenAsync(product)',source)
        self.assertIn('if (product is not null)',source)
        self.assertIn('app.MapSemNativeAuthentication();',source)
        self.assertNotIn('SqliteStorageInitializer.InitializeAsync',source)
        settings=(root/'src/Sem.Hosting/ProductSettings.cs').read_text()
        self.assertIn('mode is null or "demo"',settings)
        self.assertIn('SEM_PRODUCT_MIXED_CONFIGURATION',settings)
        self.assertNotIn('SEM_APPLICATION_MODE=authenticated',(root/'deploy/Dockerfile').read_text())
    def test_workflows_keep_publication_independent_and_embed_build(self):
        root=Path(__file__).resolve().parents[2]
        publish=(root/'.github/workflows/cd-image.yml').read_text()
        observer=(root/'.github/workflows/cd-observe.yml').read_text()
        self.assertNotIn('observe.py',publish)
        self.assertIn('workflows: [CD / 検証済みイメージの公開]',observer)
        self.assertIn('SEM_PUBLIC_ORIGIN: ${{ secrets.SEM_PUBLIC_ORIGIN }}',observer)
        self.assertLess(observer.index('run: python3 scripts/cd/wake_candidate.py'), observer.index('run: python3 scripts/cd/wake_notify.py'))
        self.assertLess(observer.index('run: python3 scripts/cd/wake_notify.py'), observer.index('run: python3 scripts/cd/observe.py'))
        self.assertIn("if: github.event_name == 'workflow_run' && steps.candidate.outcome == 'success' && steps.candidate.outputs.decision == 'notify'",observer)
        self.assertIn('continue-on-error: true',observer)
        self.assertIn("if: ${{ always() && (steps.candidate.outcome == 'failure' || steps.notify.outcome == 'failure') }}",observer)
        self.assertIn('SEM_WAKE_URL: ${{ secrets.SEM_WAKE_URL }}',observer)
        self.assertIn('SEM_WAKE_KEY: ${{ secrets.SEM_WAKE_KEY }}',observer)
        self.assertFalse((root/'.github/workflows/cd-wake.yml').exists(), '通知の重複起動を防ぐ')
        self.assertIn('timeout-minutes: 20',observer)
        for name in ['SEM_COMMIT','SEM_PUBLICATION_RUN','SEM_PUBLICATION_ATTEMPT']:self.assertIn('--build-arg '+name+'=',publish)
        self.assertIn('check_image_build.py sem-cd:tested',publish)
        self.assertIn('docker_updater_checks.py',publish)
        self.assertIn('observe_checks.py',publish)
        self.assertIn('observe_checks.py',(root/'.github/workflows/main-integration.yml').read_text())

if __name__=='__main__':unittest.main()
