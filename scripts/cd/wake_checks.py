import http.client
import json
import os
from pathlib import Path
import tempfile
import threading
import time
import unittest
from unittest import mock

from wake_listener import WakeServer
from wake_protocol import MAX_AGE, make_message, verify

KEY = '12' * 32


class WakeChecks(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.base = Path(self.tmp.name)
        self.server = WakeServer(('127.0.0.1', 0), KEY, self.base, self.base)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.server.shutdown()
        self.thread.join()
        self.server.server_close()
        self.tmp.cleanup()

    def post(self, body, signature, path='/wake'):
        c = http.client.HTTPConnection(*self.server.server_address, timeout=3)
        c.request('POST', path, body, {'X-SEM-Signature': signature})
        status = c.getresponse().status
        c.close()
        return status

    def test_valid_and_replay(self):
        body, sig = make_message(KEY)
        self.assertEqual(self.post(body, sig), 202)
        self.assertEqual((self.base / 'notify').read_bytes(), b'wake\n')
        self.assertEqual(self.post(body, sig), 409)

    def test_replay_survives_restart(self):
        body, sig = make_message(KEY)
        self.assertEqual(self.post(body, sig), 202)
        other = WakeServer(('127.0.0.1', 0), KEY, self.base, self.base)
        self.addCleanup(other.server_close)
        self.assertFalse(other.accept_nonce(json.loads(body)['nonce']))

    def test_wrong_key_and_tamper(self):
        body, sig = make_message('34' * 32)
        self.assertEqual(self.post(body, sig), 403)
        body, sig = make_message(KEY)
        self.assertEqual(self.post(body + b' ', sig), 403)
        self.assertFalse((self.base / 'notify').exists())

    def test_expired_and_future(self):
        for when in (time.time() - MAX_AGE - 2, time.time() + MAX_AGE + 2):
            body, sig = make_message(KEY, now=when)
            self.assertEqual(self.post(body, sig), 403)

    def test_bad_path_and_signature(self):
        body, sig = make_message(KEY)
        self.assertEqual(self.post(body, sig, '/wake?x=1'), 404)
        self.assertEqual(self.post(body, 'x' * 64), 403)
        self.assertEqual(self.post(b'x' * 257, sig), 400)

    def test_duplicate_fields_are_rejected(self):
        import hmac, hashlib
        body = b'{"timestamp":0,"timestamp":0,"nonce":"' + b'1' * 32 + b'"}'
        sig = hmac.new(bytes.fromhex(KEY), body, hashlib.sha256).hexdigest()
        self.assertEqual(self.post(body, sig), 403)

    def test_corrupt_state_fails_closed(self):
        (self.base / 'seen.json').write_text('not json')
        body, sig = make_message(KEY)
        self.assertNotEqual(self.post(body, sig), 202)
        self.assertFalse((self.base / 'notify').exists())

    def test_no_credential_configuration_and_invalid_url(self):
        import wake_notify
        with mock.patch.dict(os.environ, {}, clear=True):
            self.assertEqual(wake_notify.main(), 0)
        for url in ('http://example.test/wake', 'https://x.example/wake?secret=1', 'https://u:p@x.example/wake'):
            with mock.patch.dict(os.environ, {'SEM_WAKE_URL': url, 'SEM_WAKE_KEY': KEY}, clear=True):
                self.assertEqual(wake_notify.main(), 1)

    def test_sender_uses_descriptive_user_agent_and_signed_message(self):
        import wake_notify
        response = mock.MagicMock()
        response.__enter__.return_value.status = 202
        opener = mock.MagicMock()
        opener.open.return_value = response
        with mock.patch.dict(os.environ, {'SEM_WAKE_URL': 'https://example.test/wake', 'SEM_WAKE_KEY': KEY}, clear=True), \
             mock.patch.object(wake_notify.urllib.request, 'build_opener', return_value=opener):
            self.assertEqual(wake_notify.main(), 0)
        request = opener.open.call_args.args[0]
        self.assertEqual(request.get_header('User-agent'), 'sem-cd-wake/1.0')
        self.assertEqual(request.get_method(), 'POST')
        self.assertTrue(verify(KEY, request.data, request.get_header('X-sem-signature')))
        self.assertEqual(opener.open.call_args.kwargs['timeout'], 10)

    def test_invalid_key(self):
        with self.assertRaises(ValueError):
            make_message('invalid')
        with self.assertRaises(ValueError):
            verify(KEY, b'{}', '')


class CandidateChecks(unittest.TestCase):
    def test_notification_requires_verified_current_publication(self):
        import wake_candidate
        with tempfile.TemporaryDirectory() as folder:
            event = Path(folder) / 'event.json'
            output = Path(folder) / 'output'
            event.write_text('{"workflow_run": {"id": 123}}')
            env = {'GITHUB_REPOSITORY': 'jp-raub/sem', 'GITHUB_EVENT_NAME': 'workflow_run',
                   'GITHUB_EVENT_PATH': str(event), 'GH_TOKEN': 'fixture-token', 'GITHUB_OUTPUT':str(output)}
            with mock.patch.dict(os.environ, env, clear=True), \
                 mock.patch.object(wake_candidate, 'GitHub') as gh, \
                 mock.patch.object(wake_candidate, 'eligible') as eligible:
                self.assertEqual(wake_candidate.main(), 0)
                eligible.assert_called_once_with(gh.return_value, {'workflow_run': {'id': 123}})
                self.assertEqual(output.read_text(), 'decision=notify\n')
                output.write_text('')
                eligible.side_effect = wake_candidate.ObservationError('TRIGGER_NOT_CURRENT_CANDIDATE')
                self.assertEqual(wake_candidate.main(), 0)
                self.assertEqual(output.read_text(), 'decision=not_current\n')
                output.write_text('')
                eligible.side_effect = wake_candidate.ObservationError('INVALID_TRIGGER')
                self.assertEqual(wake_candidate.main(), 1)
                self.assertEqual(output.read_text(), '')
                eligible.side_effect = wake_candidate.ObservationError('NO_ELIGIBLE_CURRENT_CANDIDATE')
                self.assertEqual(wake_candidate.main(), 1)
                self.assertEqual(output.read_text(), '')
                for reason in ('INTEGRATION_PENDING', 'INTEGRATION_NOT_SUCCESSFUL', 'PUBLICATION_PENDING'):
                    eligible.side_effect = wake_candidate.DeferredObservation(reason)
                    self.assertEqual(wake_candidate.main(), 0)
                    self.assertEqual(output.read_text(), 'decision=deferred\n')
                    output.write_text('')

    def test_real_validation_skips_old_event_but_rejects_invalid_and_api_errors(self):
        import wake_candidate
        current = {'publication_run': 2, 'publication_attempt': 3, 'commit': 'a'*40}
        event = {'workflow_run': {'repository': {'full_name':'jp-raub/sem'},
                 'head_repository': {'full_name':'jp-raub/sem'}, 'event':'workflow_run',
                 'head_branch':'main', 'status':'completed', 'conclusion':'success',
                 'id':9, 'run_attempt':3, 'head_sha':'b'*40}}
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder)/'event.json'
            output = Path(folder)/'output'
            path.write_text(json.dumps(event))
            env = {'GITHUB_REPOSITORY':'jp-raub/sem','GITHUB_EVENT_NAME':'workflow_run',
                   'GITHUB_EVENT_PATH':str(path),'GH_TOKEN':'fixture','GITHUB_OUTPUT':str(output)}
            with mock.patch.dict(os.environ,env,clear=True), mock.patch.object(wake_candidate,'GitHub') as gh:
                gh.return_value.latest.return_value = current
                self.assertEqual(wake_candidate.main(), 0)
                self.assertEqual(output.read_text(), 'decision=not_current\n')
                output.write_text('')
                event['workflow_run']['head_repository']['full_name'] = 'other/repo'
                path.write_text(json.dumps(event))
                self.assertEqual(wake_candidate.main(), 1)
                self.assertEqual(output.read_text(), '')
                event['workflow_run']['head_repository']['full_name'] = 'jp-raub/sem'
                path.write_text(json.dumps(event))
                gh.return_value.latest.side_effect = wake_candidate.CDException('synthetic secret')
                self.assertEqual(wake_candidate.main(), 1)
                self.assertEqual(output.read_text(), '')

    def test_wrong_context_invalid_event_and_api_failure_reject(self):
        import wake_candidate
        with mock.patch.dict(os.environ, {}, clear=True), mock.patch.object(wake_candidate, 'GitHub') as gh:
            self.assertEqual(wake_candidate.main(), 1)
            gh.assert_not_called()
        with tempfile.TemporaryDirectory() as folder:
            event = Path(folder) / 'event.json'
            event.write_text('not json')
            env = {'GITHUB_REPOSITORY': 'jp-raub/sem', 'GITHUB_EVENT_NAME': 'workflow_run',
                   'GITHUB_EVENT_PATH': str(event), 'GH_TOKEN': 'fixture-token'}
            with mock.patch.dict(os.environ, env, clear=True), mock.patch.object(wake_candidate, 'eligible') as eligible:
                self.assertEqual(wake_candidate.main(), 1)
                eligible.assert_not_called()
                event.write_text('{}')
                eligible.side_effect = wake_candidate.CDException('synthetic secret must not be printed')
                self.assertEqual(wake_candidate.main(), 1)


if __name__ == '__main__':
    unittest.main()
