#!/usr/bin/env python3
"""Read-only public runtime observation AFTER publication has completed.

No deploy credential/SSH/Docker. A match proves responding builds, not every replica,
image digest, business acceptance, or whether a local updater has been paused.
"""
import json
import ipaddress
import os
from pathlib import Path
import re
import secrets
import time
import urllib.error
import urllib.request
import urllib.parse

from updater import CDException, GitHub, NoRedirect, REPOSITORY, candidate

KEYS = {'schema', 'application', 'channel', 'commit', 'buildId', 'publicationRun', 'publicationAttempt', 'probe'}

class ObservationError(Exception):
    """Fixed diagnostics only, never remote response bodies or headers."""


class HumanWait(ObservationError):
    """公開版は候補どおり起動しているが、人の作業（migration適用・初回設定）待ちで ready ではない。固定語のみ。"""
    def __init__(self, status):
        super().__init__(status)
        self.status = status
# updater.py の人の作業待ちと同じ範囲。migration-refused／setup-failed は失敗のまま。
HUMAN_WAIT_STATUSES = {'migration-held', 'migration-failed', 'migration-applying', 'setup-pending', 'setup-applying'}
class DeferredObservation(ObservationError):
    """まだ観測できないだけの状態（失敗ではない）。固定語のみ。次の公開周期が観測する。"""


# 完了していない実行の状態。これらは「まだ結果が無い」だけで失敗ではない。
UNFINISHED = {'queued', 'in_progress', 'waiting', 'requested', 'pending'}
DEFERRED_TEXT = {
    'INTEGRATION_PENDING': '現在のmainの統合検証が未完了です。',
    'INTEGRATION_NOT_SUCCESSFUL': '現在のmainの統合検証が成功していません（CI側が通知します）。',
    'PUBLICATION_PENDING': '現在のmainの公開処理が未完了です。',
}


def _runs_for(github, workflow, sha, event):
    # head_sha は起動元ではなく「現在のmain HEAD」。応答本文は読み取るだけで出力しない。
    data = github.get(f'/repos/{REPOSITORY}/actions/workflows/{workflow}/runs'
                      f'?head_sha={sha}&event={event}&per_page=20')
    runs = data['workflow_runs']
    if not isinstance(runs, list):
        raise ValueError()
    return [r for r in runs if isinstance(r, dict) and r.get('head_sha') == sha and r.get('event') == event]


def deferral_reason(github):
    """候補が無いとき、現在のmain HEADが「まだ観測できない」状態なら固定語を返す。

    本物の欠落（実行が一つも見つからない等）は None。API失敗は例外のまま伝える。
    """
    sha = github.current_main()
    if not isinstance(sha, str) or not re.fullmatch(r'[0-9a-f]{40}', sha):
        raise ValueError()
    integration = _runs_for(github, 'main-integration.yml', sha, 'push')
    if not integration:
        return None
    if any(r.get('status') in UNFINISHED for r in integration):
        return 'INTEGRATION_PENDING'
    if not any(r.get('status') == 'completed' and r.get('conclusion') == 'success' for r in integration):
        return 'INTEGRATION_NOT_SUCCESSFUL'
    publication = _runs_for(github, 'cd-image.yml', sha, 'workflow_run')
    if any(r.get('status') in UNFINISHED for r in publication):
        return 'PUBLICATION_PENDING'
    return None


# 公開版（候補）が現在のmain先頭より古いときの理由。固定語のみ。判定（成功・失敗）は変えず、警告として見せるだけ。
STALE_TEXT = {
    'INTEGRATION_PENDING': 'mainの先頭の統合検証がまだ終わっていません。',
    'INTEGRATION_NOT_SUCCESSFUL': 'mainの先頭の統合検証が成功していません（失敗または取り消し）。',
    'PUBLICATION_PENDING': 'mainの先頭の公開処理がまだ終わっていません。',
    'HEAD_NOT_PUBLISHED': 'mainの先頭は公開されていません（先頭が進んだ場合などで公開処理が見送られました）。',
}


def stale_notice(github, candidate):
    """観測した候補がmainの先頭と違うとき、{'head': 先頭の先頭12桁, 'reason': 固定語} を返す。同じ・取得不能なら None。

    観測は「最新の公開済みの候補」と照合するため、先頭の検証が失敗していても一致して成功になる。
    その古さを見落とさないよう警告に出す。API失敗では観測の結果を変えない。
    """
    try:
        head = github.current_main()
        if not isinstance(head, str) or not re.fullmatch(r'[0-9a-f]{40}', head) or head == candidate.get('commit'):
            return None
        return {'head': head[:12], 'reason': deferral_reason(github) or 'HEAD_NOT_PUBLISHED'}
    except Exception:
        return None


def configured_origin(value=None):
    """運用者の設定だけを使う。入力値を例外・ログ・成果物へ含めない。"""
    if value is None:
        value = os.environ.get('SEM_PUBLIC_ORIGIN')
    if not value:
        raise ObservationError('PUBLIC_ORIGIN_REQUIRED')
    if not isinstance(value, str) or any(ch.isspace() or ord(ch) < 32 or ord(ch) == 127 for ch in value):
        raise ObservationError('INVALID_PUBLIC_ORIGIN')
    try:
        parts = urllib.parse.urlsplit(value)
        host = parts.hostname
        port = parts.port
        if (parts.scheme != 'https' or not host or parts.username is not None or
            parts.password is not None or parts.path not in ('', '/') or parts.query or parts.fragment or
            '?' in value or '#' in value or parts.netloc.endswith(':') or port == 0):
            raise ValueError()
        try:
            address = ipaddress.ip_address(host)
            host = '[' + str(address) + ']' if address.version == 6 else str(address)
        except ValueError:
            if len(host) > 253 or not all(re.fullmatch(r'[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?', label)
                                          for label in host.lower().split('.')):
                raise ValueError()
            host = host.lower()
        return 'https://' + host + (':' + str(port) if port is not None else '')
    except (ValueError, TypeError):
        raise ObservationError('INVALID_PUBLIC_ORIGIN') from None


def expected_identity(c):
    candidate(c)
    return dict(schema=1, application='SEM', channel='published', commit=c['commit'],
        buildId=f'run-{c["publication_run"]}-{c["publication_attempt"]}',
        publicationRun=str(c['publication_run']), publicationAttempt=str(c['publication_attempt']))


def fresh_json(path, probe, *, origin=None):
    # 固定パスだけ許可。接続先は運用者の環境設定で、応答・入力パスから変更しない。
    if path not in ('/api/version', '/health/ready') or not re.fullmatch('[0-9a-f]{32}', probe):
        raise ObservationError('INVALID_PROBE_REQUEST')
    url = configured_origin(origin) + path + '?probe=' + probe
    request = urllib.request.Request(url, headers={'Accept': 'application/json',
        'Cache-Control': 'no-cache, no-store', 'User-Agent': 'sem-runtime-observer'})
    try:
        with urllib.request.build_opener(NoRedirect).open(request, timeout=10) as response:
            if response.status != 200 or response.geturl() != url:
                raise ObservationError('HTTP_STATUS_OR_URL')
            if response.headers.get_content_type() != 'application/json':
                raise ObservationError('NOT_JSON')
            controls = {part.strip().lower() for part in response.headers.get('Cache-Control', '').split(',')}
            if 'no-store' not in controls:
                raise ObservationError('CACHE_POLICY')
            body = response.read(8193)
            if len(body) > 8192:
                raise ObservationError('RESPONSE_LIMIT')
            # Duplicate keys are ambiguous and must not silently become a valid identity.
            def pairs(items):
                result = {}
                for key, value in items:
                    if key in result:
                        raise ObservationError('DUPLICATE_JSON_KEY')
                    result[key] = value
                return result
            return json.loads(body, object_pairs_hook=pairs)
    except urllib.error.HTTPError as error:
        # メンテナンス・初回設定ホストの /health/ready は 503 {"status":"migration-*"}。固定語だけ読む。
        if path == '/health/ready' and error.code == 503:
            try:
                value = json.loads(error.read(8193)[:8192])
            except (ValueError, UnicodeError, OSError):
                value = None
            status = value.get('status') if type(value) is dict and set(value) == {'status'} else None
            if status in HUMAN_WAIT_STATUSES:
                raise HumanWait(status) from None
        raise ObservationError('HTTPS_OR_INVALID_RESPONSE') from None
    except (urllib.error.URLError, CDException, ValueError, UnicodeError, OSError):
        raise ObservationError('HTTPS_OR_INVALID_RESPONSE') from None


def one_sample(c, fetch=fresh_json, nonce=secrets.token_hex):
    expected = expected_identity(c)
    probe = nonce(16)
    version = fetch('/api/version', probe)
    if type(version) is not dict or set(version) != KEYS or type(version.get('schema')) is not int:
        raise ObservationError('VERSION_SCHEMA')
    if version.get('probe') != probe:
        raise ObservationError('STALE_VERSION_RESPONSE')
    if any(type(version[k]) is not type(v) or version[k] != v for k, v in expected.items()):
        raise ObservationError('RUNTIME_BUILD_MISMATCH')
    probe = nonce(16) # Independent freshness evidence for readiness, too.
    ready = fetch('/health/ready', probe)  # 人の作業待ちは HumanWait（版は上で候補と一致済み）
    if type(ready) is not dict or set(ready) != {'status', 'probe'} or ready != dict(status='mock-ui-ready', probe=probe):
        raise ObservationError('NOT_FRESH_READY')


def observe(c, fetch=fresh_json, clock=time.monotonic, wait=time.sleep, budget=720, interval=20, nonce=secrets.token_hex):
    # Three consecutive fresh pairs, not just three matches with failures in between.
    expected_identity(c)
    deadline = clock() + budget
    consecutive = 0
    waiting = 0
    wait_status = None
    last = 'NO_RESPONSE'
    while clock() < deadline:
        try:
            one_sample(c, fetch, nonce)
            consecutive += 1
            waiting = 0
            last = 'FRESH_MATCH'
        except HumanWait as error:
            # 候補の版は一致し、実機が人の作業待ち。同じ固定語が3回続いたときだけ。
            waiting = waiting + 1 if wait_status == error.status else 1
            wait_status = error.status
            consecutive = 0
            last = error.status
        except ObservationError as error:
            last = str(error)
            consecutive = 0
            waiting = 0
        if consecutive == 3 and clock() < deadline:
            return {'state': 'runtime-match', 'samples': 3, 'reason': 'FRESH_BUILD_AND_READY'}
        if waiting == 3 and clock() < deadline:
            return {'state': 'human-wait', 'samples': 3, 'reason': wait_status}
        remaining = deadline - clock()
        if remaining > 0:
            wait(min(interval, remaining))
    return {'state': 'unconfirmed', 'samples': consecutive, 'reason': last}


def validate_trigger(event):
    """Validate the trusted event context independently of the candidate identity."""
    if not isinstance(event, dict) or not isinstance(event.get('workflow_run'), dict):
        raise ObservationError('INVALID_TRIGGER')
    run = event['workflow_run']
    repository = run.get('repository')
    head_repository = run.get('head_repository')
    if (not isinstance(repository, dict) or not isinstance(head_repository, dict)
        or repository.get('full_name') != 'jp-raub/sem'
        or head_repository.get('full_name') != 'jp-raub/sem'
        or run.get('event') != 'workflow_run' or run.get('head_branch') != 'main'
        or run.get('status') != 'completed' or run.get('conclusion') != 'success'
        or type(run.get('id')) is not int or run['id'] < 1
        or type(run.get('run_attempt')) is not int or run['run_attempt'] < 1
        or not isinstance(run.get('head_sha'), str)
        or not re.fullmatch(r'[0-9a-f]{40}', run['head_sha'])):
        raise ObservationError('INVALID_TRIGGER')
    return run


def eligible(github, event):
    # Wake still requires exact event identity; runtime observation may use the
    # current candidate independently after validating its event context.
    run = validate_trigger(event) if event is not None else None
    c = github.latest() # Same formal eligibility / current-main / release / run checks as updater.
    if c is None:
        reason = deferral_reason(github)
        if reason is not None:
            raise DeferredObservation(reason)
        raise ObservationError('NO_ELIGIBLE_CURRENT_CANDIDATE')
    if run is not None and (run['id'] != c['publication_run']
        or run['run_attempt'] != c['publication_attempt'] or run['head_sha'] != c['commit']):
        raise ObservationError('TRIGGER_NOT_CURRENT_CANDIDATE')
    return c


# Only fixed categories may appear in reports; never print an exception or response.
def verification_error(error):
    if isinstance(error, CDException):
        # updater adds a fixed-vocabulary reason in parentheses; classify by the stable head.
        message = str(error)
        if message.startswith('GitHub request failed'):
            message = 'GitHub request failed; application unchanged'
        elif message.startswith('Candidate download failed'):
            message = 'Candidate download failed'
        # updater suppresses exception output but preserves its context for local classification.
        # HTTPError is a URLError subclass; inspect its status first, never its text or URL.
        prefix = {'GitHub request failed; application unchanged': 'GITHUB',
                  'Candidate download failed': 'CANDIDATE_DOWNLOAD'}.get(message)
        cause = error.__context__
        if prefix and isinstance(cause, urllib.error.HTTPError):
            if cause.code in (401, 403, 404, 429):
                return prefix + '_HTTP_' + str(cause.code)
            if isinstance(cause.code, int) and 500 <= cause.code <= 599:
                return prefix + '_HTTP_5XX'
            if isinstance(cause.code, int) and 400 <= cause.code <= 499:
                return prefix + '_HTTP_OTHER_4XX'
            return prefix + '_HTTP_OTHER'
        if prefix and isinstance(cause, urllib.error.URLError):
            return prefix + '_CONNECTION_ERROR'
        if prefix and isinstance(cause, ValueError):
            return prefix + '_INVALID_RESPONSE'
        return {
            'GitHub request failed; application unchanged': 'GITHUB_REQUEST_FAILED',
            'Candidate download failed': 'CANDIDATE_DOWNLOAD_FAILED',
            'API response limit exceeded': 'API_RESPONSE_LIMIT',
            'Truncated jobs': 'TRUNCATED_JOBS',
            'Invalid candidate keys': 'INVALID_CANDIDATE',
            'Invalid candidate identity': 'INVALID_CANDIDATE',
            'Invalid candidate run identity': 'INVALID_CANDIDATE',
            'Candidate release identity mismatch': 'RELEASE_IDENTITY_MISMATCH',
            'Integration identity mismatch': 'INTEGRATION_IDENTITY_MISMATCH',
            'Integration is not eligible': 'INTEGRATION_NOT_ELIGIBLE',
            'Publication is not successful': 'PUBLICATION_NOT_SUCCESSFUL',
            'Candidate tag does not identify source commit': 'CANDIDATE_TAG_MISMATCH',
            'Missing or invalid candidate asset': 'INVALID_CANDIDATE_ASSET',
            'Candidate source mismatch': 'CANDIDATE_SOURCE_MISMATCH',
            'Unexpected HTTP redirect': 'UNEXPECTED_REDIRECT',
            'Unexpected API path': 'UNEXPECTED_API_PATH',
            'Invalid release asset URL': 'INVALID_CANDIDATE_ASSET_URL',
            'Unexpected asset host': 'UNEXPECTED_ASSET_HOST',
            'Candidate exceeds limit': 'CANDIDATE_SIZE_LIMIT',
        }.get(message, 'OTHER_CD_ERROR')
    if isinstance(error, KeyError):
        return 'MISSING_REQUIRED_FIELD'
    if isinstance(error, (TypeError, ValueError)):
        return 'INVALID_DATA'
    return 'SYSTEM_IO_ERROR'


def main():
    report = dict(state='unconfirmed', samples=0, reason='NOT_STARTED')
    stage = 'setup'
    try:
        if os.environ.get('GITHUB_REPOSITORY') != 'jp-raub/sem':
            raise ObservationError('WRONG_REPOSITORY')
        event_name = os.environ.get('GITHUB_EVENT_NAME')
        if event_name not in {'workflow_run', 'workflow_dispatch'}:
            raise ObservationError('WRONG_EVENT')
        event = json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_text()) if event_name == 'workflow_run' else None
        if event is not None:
            validate_trigger(event)
        origin = configured_origin() # 設定なしで別の既定ホストへ送信しない。
        gh = GitHub(os.environ.get('GH_TOKEN'))
        stage = 'initial_candidate'
        try:
            c = eligible(gh, None)
        except DeferredObservation as error:
            report.update(state='deferred', reason=str(error))
            raise
        report.update(expected=expected_identity(c), image=c['image'])
        print('Image publication verified; waiting for public runtime (up to 12 minutes).')
        stage = 'runtime_observation'
        report.update(observe(c, fetch=lambda path, probe: fresh_json(path, probe, origin=origin)))
        stage = 'final_candidate'
        try:
            final = eligible(gh, None) if report['state'] in ('runtime-match', 'human-wait') else c
        except DeferredObservation:
            final = None
        if final != c:
            raise ObservationError('CANDIDATE_CHANGED_DURING_OBSERVATION')
        if report['state'] in ('runtime-match', 'human-wait'):
            stale = stale_notice(gh, c)
            if stale is not None:
                report['stale'] = stale
    except DeferredObservation:
        pass # 上で state=deferred を記録済み。失敗にしない。
    except ObservationError as error:
        report.update(state='unconfirmed', reason=str(error))
    except (CDException, KeyError, TypeError, ValueError, OSError) as error:
        report.update(state='unconfirmed', reason='CANDIDATE_VERIFICATION_UNAVAILABLE',
            verification_stage=stage, verification_error=verification_error(error))
    Path('verification').mkdir(exist_ok=True)
    Path('verification/runtime-observation.json').write_text(json.dumps(report, indent=2, sort_keys=True) + '\n')
    matched = report['state'] == 'runtime-match'
    deferred = report['state'] == 'deferred'
    human_wait = report['state'] == 'human-wait'
    text = ('公開URLで稼働ビルドとreadinessが3回連続で一致しました。' if matched else
        '公開URLでの反映は未確認です。一時停止・更新待ち・通信経路等を含み、配備破損とは断定しません。')
    if deferred:
        text = DEFERRED_TEXT[report['reason']] + '公開された配布候補がまだ無いため、今回は観測しません。次の公開周期が観測します。'
    if report.get('verification_stage') == 'final_candidate' and report['samples'] == 3:
        text = '公開URLの稼働ビルドとreadinessは3回一致しましたが、配布候補の最終再確認に失敗したため、配備の最終確認は未完了です。'
    if human_wait:
        text = ('公開版は今回の候補の版で起動していますが、人の作業待ち（' + report['reason'] + '）で ready ではありません。'
                'メンテナンス画面または apply-migrations で適用してください。適用後の公開周期で稼働確認が成功に変わります。')
        print('::warning title=SEM 人の作業待ち::' + text)
    stale = report.get('stale')
    if stale:
        notice = ('公開版はmainの先頭（' + stale['head'] + '）より古い版です。' + STALE_TEXT[stale['reason']]
                  + '先頭が公開されるまで、公開版は進みません。')
        print('::warning title=SEM 公開版がmainの先頭より古い::' + notice)
        text += '\n\n' + notice
    summary = '## SEM 公開URLの稼働確認\n\n' + text + '\n\n状態: `' + report['state'] + '` / 分類: `' + report['reason'] + '`\n\n'
    if 'verification_stage' in report:
        summary += '確認段階: `' + report['verification_stage'] + '` / エラー分類: `' + report['verification_error'] + '`\n\n'
    if 'expected' in report:
        summary += '対象コミット: `' + report['expected']['commit'] + '`\n\nビルドID: `' + report['expected']['buildId'] + '`\n\n'
    summary += '対象は設定済み環境の稼働版ページ（/about）です。接続先URLはログ・成果物へ記録しません。全レプリカ・業務受入・image digestの外部証明ではありません。\n'
    if os.environ.get('GITHUB_STEP_SUMMARY'):
        with open(os.environ['GITHUB_STEP_SUMMARY'], 'a') as handle:
            handle.write(summary)
    print(text + ' [' + report['reason'] + ']')
    if 'verification_stage' in report:
        print('Verification stage: ' + report['verification_stage'] + '; error category: ' + report['verification_error'])
    return 0 if (matched or deferred or human_wait) else 1

if __name__ == '__main__':
    raise SystemExit(main())
