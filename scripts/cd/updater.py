#!/usr/bin/env python3
"""Host-side SEM-only pull CD. Standard library; no remote shell commands.

The root-owned local installation/configuration is the trust boundary. Docker access
is host-administrative access, not a per-container sandbox.
"""
import argparse
import contextlib
import datetime
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import selectors
import socket
import shutil
import ssl
import stat
import subprocess
import sys
import tarfile
import time
import urllib.error
import urllib.request
import urllib.parse

from release_gate import REPOSITORY, WORKFLOW, validate

IMAGE = 'ghcr.io/jp-raub/sem'
PUBLICATION_WORKFLOW = '.github/workflows/cd-image.yml'
CONFIG = Path('/etc/sem-cd/config.json')
SHA = re.compile(r'[0-9a-f]{40}')
# 1回の確認で検証する候補の上限（先頭から新しい順）。公開APIの回数制限（60回/時）を守るため。
MAX_CANDIDATES = 3
# 公開・統合の完了待ちのときの短い再確認（回数・間隔）。更新役がロックを持つのは最大でも約90秒。
WAIT_RETRIES = 3
# docker pull の時間上限。NASの回線では15分を超えた実績があるため30分にする（sem-cd.service の TimeoutStartSec は45分）。
PULL_TIMEOUT_SECONDS = 1800
WAIT_RETRY_SECONDS = 30
# GitHubへの確認の間隔（2026-12-27 りょうすけさんの方針）。定期は1時間に1回、通常の更新は通知（sem-cd-wake）がきっかけ。
# タイマーは5分おきに起動するが、GitHubを読むのは「1時間たった」「通知が届いた」「通知後の再確認の時刻になった」ときだけ。
# マイグレーション後の自動再開など、GitHubを使わない確認はタイマーごとに行う。
CHECK_INTERVAL_SECONDS = 3600
# 通知を受けたのに更新できなかった（回数制限・公開待ちなど）とき、次の定期（1時間後）を待たずに再確認する間隔と期間。
RECHECK_SECONDS = 300
RECHECK_WINDOW_SECONDS = 3600
WAKE_FILE = Path('/run/sem-cd-wake/notify')
# 匿名の上限（60回/時）に達する前に止める残り回数。
RATE_RESERVE = 3
RETRY_MIN_REMAINING = 30
DIGEST = re.compile(re.escape(IMAGE) + r'@sha256:[0-9a-f]{64}')
CANDIDATE_KEYS = {'deployment_mode', 'schema', 'repository', 'commit', 'image', 'platform', 'integration_run',
                  'integration_attempt', 'publication_run', 'publication_attempt'}


# 更新前バックアップ（backup_root 直下の <UTC>Z-<commit12>）は、更新が成功したあとに新しい10件だけを残す（2026-12-24 りょうすけさんの回答）。
BACKUP_NAME = re.compile(r'[0-9]{8}T[0-9]{6}Z-[0-9a-f]{12}')
KEEP_BACKUPS = 10
MIGRATION_HELD = 'migration-held'
MIGRATION_FAILED = 'migration-failed'  # 原DBは不変。保留と同じ人の作業待ち（コンテナは止めない）。
MIGRATION_WAIT_SECONDS = 30 * 60  # QMIG5
# 初回設定のWeb化（FIRST-SETUP-WEB-DESIGN 3.2・QSETUP8）：初期化待ち（setup-pending／setup-applying）は人の作業待ちで、migration-held と同じく失敗にしない。setup-failed は失敗。
SETUP_HELD = 'setup-pending'
SETUP_HELD_STATUSES = {'setup-pending', 'setup-applying'}
READY_STATUSES = {'migration-applying', 'migration-held', 'migration-failed', 'migration-refused',
                  'setup-pending', 'setup-applying', 'setup-failed'}


def ready_status(body):
    """Read only the fixed `status` word of a /health/ready 503 body; anything else is ignored."""
    try:
        value = json.loads(body.decode('utf-8')) if body else None
    except (ValueError, UnicodeDecodeError):
        return None
    status = value.get('status') if type(value) is dict else None
    return status if status in READY_STATUSES else None


class CDException(Exception):
    """Only fixed messages reach the journal; private CLI output never does."""


def now():
    return datetime.datetime.now(datetime.timezone.utc).isoformat()


# 更新の段階ごとの所要時間を status に残す（長い更新と、タイマー周期の取りこぼしを切り分けるため。値は固定語と秒数だけ）。
STAGE_PHASES = ('pulling', 'stopping', 'backup', 'activating', 'health', 'migrating')
RUN_END_PHASES = ('ready', 'failed-before-start', 'failed-after-start', 'migration-held', 'setup-pending', 'superseded', 'preflight-failed')


def elapsed_seconds(start, end):
    try:
        return max(0, round((datetime.datetime.fromisoformat(end) - datetime.datetime.fromisoformat(start)).total_seconds()))
    except (TypeError, ValueError):
        return None


def record_phase_change(state, new, stamp):
    previous, started = state.get('phase'), state.get('phase_started_at')
    if previous in STAGE_PHASES and started:
        seconds = elapsed_seconds(started, stamp)
        if seconds is not None:
            state['timings'] = (state.get('timings') or [])[-11:] + [{'phase': previous, 'seconds': seconds}]
    if new == 'pulling':
        state['timings'] = []
        state['run_started_at'] = stamp
    if new in RUN_END_PHASES and state.get('run_started_at'):
        total = elapsed_seconds(state['run_started_at'], stamp)
        state['last_update'] = {'commit': state.get('candidate_commit'), 'started_at': state['run_started_at'], 'seconds': total,
                                'result': new, 'stages': list(state.get('timings') or [])}
        state.pop('run_started_at', None)
    state['phase_started_at'] = stamp


def atomic_json(path, value):
    path = Path(path)
    temporary = path.with_name(path.name + '.tmp')
    fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, 'w') as handle:
        json.dump(value, handle, indent=2, sort_keys=True)
        handle.write('\n')
        handle.flush()
        os.fsync(handle.fileno())
    os.replace(temporary, path)
    fd = os.open(path.parent, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def read_json(path, default):
    if not path.exists():
        return default
    try:
        return json.loads(path.read_text())
    except (ValueError, OSError):
        raise CDException('Local state is unreadable; inspect before retry') from None


def secure_path(path, directory=False):
    """Reject symlinks and non-root/writable ancestors on the privileged path."""
    path = Path(path)
    if not path.is_absolute():
        raise CDException('Expected absolute local path')
    for part in [path, *path.parents]:
        s = part.lstat()
        if stat.S_ISLNK(s.st_mode) or s.st_uid != 0 or s.st_mode & 0o022:
            raise CDException('Privileged path must be root-owned and not group/world writable')
    if directory and not path.is_dir():
        raise CDException('Expected directory')
    if not directory and not path.is_file():
        raise CDException('Expected regular file')
    return path


def candidate(raw):
    if type(raw) is not dict or set(raw) != CANDIDATE_KEYS:
        raise CDException('Invalid candidate keys')
    if (type(raw['schema']) is not int or raw['schema'] != 1 or raw['repository'] != REPOSITORY
        or raw.get('deployment_mode') not in {'auto', 'manual'}
        or raw['platform'] != 'linux/amd64' or type(raw['commit']) is not str
        or not SHA.fullmatch(raw['commit']) or type(raw['image']) is not str
        or not DIGEST.fullmatch(raw['image'])):
        raise CDException('Invalid candidate identity')
    for key in ('integration_run', 'integration_attempt', 'publication_run', 'publication_attempt'):
        if type(raw[key]) is not int or raw[key] < 1:
            raise CDException('Invalid candidate run identity')
    return raw


def reason(error):
    # Fixed vocabulary only: never echo response bodies, headers, URLs or exception text.
    if isinstance(error, urllib.error.HTTPError):
        return 'http ' + str(int(error.code))
    if isinstance(error, (TimeoutError, socket.timeout)):
        return 'timeout'
    if isinstance(error, urllib.error.URLError):
        inner = error.reason
        if isinstance(inner, (TimeoutError, socket.timeout)):
            return 'timeout'
        if isinstance(inner, socket.gaierror):
            return 'dns'
        if isinstance(inner, ssl.SSLError):
            return 'tls'
        if isinstance(inner, ConnectionError):
            return 'connection'
        return 'network'
    if isinstance(error, ValueError):
        return 'invalid-response'
    return 'network'


def api_label(path):
    # Only the fixed API resource kind (no query, no ids), e.g. 'releases'.
    tail = path.split('?', 1)[0].split('/')[4:]
    kind = tail[0] if tail else 'api'
    return kind if re.fullmatch(r'[a-z-]{1,20}', kind) else 'api'


class RateLimited(CDException):
    """GitHub APIの回数制限。until は制限が解ける時刻（epoch秒）。"""
    def __init__(self, message, until):
        super().__init__(message)
        self.until = until


def parse_time(value):
    try:
        return datetime.datetime.fromisoformat(value).timestamp()
    except (TypeError, ValueError):
        return None


def iso_from_epoch(value):
    return datetime.datetime.fromtimestamp(value, datetime.timezone.utc).isoformat(timespec='seconds')


def header_int(headers, name):
    try:
        return int(headers.get(name)) if headers is not None and headers.get(name) is not None else None
    except (TypeError, ValueError):
        return None


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise CDException('Unexpected HTTP redirect')


class GitHub:
    def __init__(self, token=None):
        self.token = token
        self.opener = urllib.request.build_opener(NoRedirect)
        self.wait_reason = None
        self.remaining = None   # 直近の応答の x-ratelimit-remaining
        self.reset = None       # 同 x-ratelimit-reset（epoch秒）
        self.memo = {}          # 1回の起動の中だけ。完了済みの実行と workflow 定義は変わらないので再読込しない。

    def note_limit(self, headers):
        remaining, reset = header_int(headers, 'x-ratelimit-remaining'), header_int(headers, 'x-ratelimit-reset')
        if remaining is not None:
            self.remaining = remaining
        if reset is not None:
            self.reset = reset

    def get(self, path):
        # Public repository / public GHCR require no long-lived GitHub credential.
        if not path.startswith('/repos/' + REPOSITORY + '/'):
            raise CDException('Unexpected API path')
        headers = {'Accept': 'application/vnd.github+json', 'User-Agent': 'sem-dxp-cd',
                   'X-GitHub-Api-Version': '2022-11-28'}
        if self.token:
            headers['Authorization'] = 'Bearer ' + self.token
        if path in self.memo:
            return self.memo[path]
        # 残りが尽きる前に止める（403を受けてから止まるより、解ける時刻まで待つほうが確実）。
        if self.remaining is not None and self.remaining <= RATE_RESERVE and self.reset and self.reset > time.time():
            raise RateLimited('GitHub request failed (rate-limit-reserve) ' + api_label(path) + '; application unchanged', self.reset)
        try:
            with self.opener.open(urllib.request.Request('https://api.github.com' + path,
                                                        headers=headers), timeout=30) as response:
                self.note_limit(response.headers)
                data = response.read(2 * 1024 * 1024 + 1)
                if len(data) > 2 * 1024 * 1024:
                    raise CDException('API response limit exceeded')
                value = json.loads(data)
                if re.search(r'/actions/workflows/[^/?]+$', path) or (
                        re.search(r'/actions/runs/[0-9]+$', path) and isinstance(value, dict) and value.get('status') == 'completed'):
                    self.memo[path] = value
                return value
        except urllib.error.HTTPError as error:
            self.note_limit(error.headers)
            retry_after = header_int(error.headers, 'retry-after')
            if error.code in (403, 429) and (self.remaining == 0 or retry_after is not None):
                until = time.time() + retry_after if retry_after is not None else (self.reset or time.time() + 3600)
                raise RateLimited('GitHub request failed (rate-limit) ' + api_label(path) + '; application unchanged', until) from None
            raise CDException('GitHub request failed (' + reason(error) + ') ' + api_label(path) + '; application unchanged') from None
        except (urllib.error.URLError, ValueError, OSError) as error:
            raise CDException('GitHub request failed (' + reason(error) + ') ' + api_label(path) + '; application unchanged') from None

    def download_candidate(self, url):
        # Release download redirects to GitHub's asset CDN. This request has NO token.
        if not re.fullmatch(r'https://github\.com/jp-raub/sem/releases/download/sem-cd-[a-z0-9-]+/candidate\.json', url):
            raise CDException('Invalid release asset URL')
        try:
            with urllib.request.urlopen(url, timeout=30) as response:
                final = urllib.parse.urlparse(response.geturl())
                if final.scheme != 'https' or final.hostname not in {'github.com', 'release-assets.githubusercontent.com', 'objects.githubusercontent.com'}:
                    raise CDException('Unexpected asset host')
                raw = response.read(8193)
                if len(raw) > 8192:
                    raise CDException('Candidate exceeds limit')
                return candidate(json.loads(raw))
        except (urllib.error.URLError, ValueError, OSError) as error:
            raise CDException('Candidate download failed (' + reason(error) + ')') from None

    def current_main(self):
        return self.get('/repos/' + REPOSITORY + '/git/ref/heads/main')['object']['sha']

    def verify(self, c, release, main_sha=None):
        base = '/repos/' + REPOSITORY
        tag = f'sem-cd-{c["commit"]}-{c["publication_run"]}-{c["publication_attempt"]}'
        if release.get('tag_name') != tag or release.get('draft') or not release.get('prerelease'):
            raise CDException('Candidate release identity mismatch')
        integration = self.get(f'{base}/actions/runs/{c["integration_run"]}')
        if (integration.get('head_sha') != c['commit'] or integration.get('run_attempt') != c['integration_attempt']):
            raise CDException('Integration identity mismatch')
        jobs = self.get(f'{base}/actions/runs/{c["integration_run"]}/attempts/{c["integration_attempt"]}/jobs?per_page=100')
        if jobs['total_count'] != len(jobs['jobs']):
            raise CDException('Truncated jobs')
        workflow = self.get(base + '/actions/workflows/main-integration.yml')
        try:
            # main_sha は「この候補が main の先頭か祖先か」を呼び出し側が確かめた後の自分自身のコミット。
            # 既定（None）は従来どおり「現在の main の先頭であること」を要求する。
            if not validate(integration, jobs['jobs'], workflow, main_sha or self.current_main()):
                return False
        except ValueError:
            raise CDException('Integration is not eligible') from None
        publication = self.get(f'{base}/actions/runs/{c["publication_run"]}')
        workflow = self.get(base + '/actions/workflows/cd-image.yml')
        # Bind the successful publisher run to the same source as the CI and tag.
        if (workflow.get('path') != PUBLICATION_WORKFLOW or publication.get('workflow_id') != workflow.get('id')
            or publication.get('event') != 'workflow_run' or publication.get('head_branch') != 'main'
            or publication.get('head_sha') != c['commit']
            or publication.get('repository', {}).get('full_name') != REPOSITORY
            or publication.get('head_repository', {}).get('full_name') != REPOSITORY
            or publication.get('run_attempt') != c['publication_attempt']
            or publication.get('status') != 'completed' or publication.get('conclusion') != 'success'):
            raise CDException('Publication is not successful')
        # The release tag must resolve to the verified source, not merely be named after it.
        ref = self.get(base + '/git/ref/tags/' + tag)['object']
        if ref.get('type') != 'commit' or ref.get('sha') != c['commit']:
            raise CDException('Candidate tag does not identify source commit')
        return True

    def compare(self, older, newer):
        """older...newer の関係（'ahead'＝newer が older の子孫、'identical'、'behind'、'diverged'）。"""
        if not SHA.fullmatch(older) or not SHA.fullmatch(newer):
            raise CDException('Invalid commit for comparison')
        return self.get(f'/repos/{REPOSITORY}/compare/{older}...{newer}?per_page=1').get('status')

    def descends(self, commit):
        """commit が今の main の先頭か祖先か（巻き戻し・別系統の版を反映しないための確認）。"""
        return self.compare(commit, self.current_main()) in {'ahead', 'identical'}

    def latest(self, deployed=None):
        """反映してよい最新の候補。mainの先頭を優先し、先頭がまだ整っていなければ、
        反映済み（deployed）より新しく、mainの祖先で、統合検証と公開が成功済みの最新の版を返す。
        mainが約20分より密に進んでも、先頭の候補を待ち続けて反映が飛ばないようにするため。"""
        base = '/repos/' + REPOSITORY
        # 最新30件（新しい順）。main の先頭もここから得る（追加の読取を増やさない）。
        order = [x.get('sha') for x in self.get(f'{base}/commits?sha=main&per_page=30') if isinstance(x, dict)]
        order = [x for x in order if isinstance(x, str) and SHA.fullmatch(x)]
        if not order:
            raise CDException('Cannot read main history')
        current = order[0]
        self.wait_reason = 'no candidate release for ' + current[:12]
        deployed_listed = deployed in order
        if deployed_listed:
            order = order[:order.index(deployed)]   # 反映済みと、それより古い版は対象にしない
        wanted = set(order)
        releases = {}
        # Ignore normal human releases; bound both pages and frequency. No mutable latest tag.
        for page in range(1, 4):
            page_items = self.get(f'{base}/releases?per_page=30&page={page}')
            for release in page_items:
                tag = release.get('tag_name', '')
                m = re.fullmatch(r'sem-cd-([0-9a-f]{40})-[0-9]+-[0-9]+', tag)
                if not m or release.get('draft') or m.group(1) not in wanted or m.group(1) in releases:
                    continue
                releases[m.group(1)] = release
            if len(page_items) < 30 or (deployed and any(r.get('tag_name', '').startswith('sem-cd-' + deployed + '-') for r in page_items)):
                break
        head_error = None
        evaluated = 0
        for sha in order:
            release = releases.get(sha)
            if release is None:
                continue
            if evaluated >= MAX_CANDIDATES:
                break
            evaluated += 1
            assets = [a for a in release.get('assets', []) if a.get('name') == 'candidate.json']
            if len(assets) != 1 or assets[0].get('size', 8193) > 8192:
                if sha == current:
                    head_error = head_error or CDException('Missing or invalid candidate asset')
                continue
            c = self.download_candidate(assets[0]['browser_download_url'])
            if c['commit'] != sha:
                if sha == current:
                    head_error = head_error or CDException('Candidate source mismatch')
                continue
            # Publication may still be completing after release asset upload. Wait
            # until the next timer tick, not an error or a deploy of a partial run.
            pub = self.get(f'{base}/actions/runs/{c["publication_run"]}')
            if pub.get('status') != 'completed':
                if sha == current:
                    self.wait_reason = 'publication still running for ' + current[:12]
                continue
            try:
                ok = self.verify(c, release, main_sha=sha)
            except CDException as error:
                if sha == current:
                    head_error = head_error or error
                continue
            if not ok:
                if sha == current:
                    self.wait_reason = 'integration of ' + current[:12] + ' not successful yet'
                continue
            # 候補は main の履歴（commits?sha=main）に載っている版だけなので、mainの祖先であることは確か。
            # 反映済みが最新30件に無いとき（長く止まっていた後など）だけ、比較で「反映済みより新しい」ことを確かめる。
            if deployed and not deployed_listed and self.compare(deployed, sha) != 'ahead':
                continue
            if sha != current:
                self.wait_reason = 'newest verified candidate is ' + sha[:12] + ' (main is ' + current[:12] + ' and not ready yet)'
            # 飛ばす版に「人の確認が必要な特別な更新（manual）」があれば、それを先に返して止める。
            for mid in order[order.index(sha) + 1:order.index(sha) + 11] if sha in order else []:
                mid_release = releases.get(mid)
                if mid_release is None:
                    continue
                mid_assets = [a for a in mid_release.get('assets', []) if a.get('name') == 'candidate.json']
                if len(mid_assets) != 1 or mid_assets[0].get('size', 8193) > 8192:
                    continue
                m = self.download_candidate(mid_assets[0]['browser_download_url'])
                if m['commit'] == mid and m.get('deployment_mode') == 'manual':
                    try:
                        if self.verify(m, mid_release, main_sha=mid):
                            return m
                    except CDException:
                        pass
            return c
        if head_error is not None:
            # 先頭の候補が不正・不成功で、他に反映できる版も無いときは、従来どおり見える形で失敗にする。
            raise head_error
        return None


def run(args, output=None, timeout=900):
    try:
        if output is None:
            result = subprocess.run(args, check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                    timeout=timeout)
            return result.stdout
        # Preserve binary archives on disk; do not buffer an image/data archive in memory.
        with open(output, 'xb') as handle:
            subprocess.run(args, check=True, stdout=handle, stderr=subprocess.PIPE, timeout=timeout)
        os.chmod(output, 0o600)
        return b''
    except subprocess.TimeoutExpired:
        # 取得（pull）などが時間切れになったことを、固定語の操作名つきで残す（出力・引数・イメージ名は出さない）。
        label = args[1] if len(args) > 1 and args[0] == 'docker' and re.fullmatch(r'[a-z-]{1,12}', str(args[1])) else 'command'
        raise CDException('Local container operation timed out (' + label + ')') from None
    except (subprocess.SubprocessError, OSError):
        raise CDException('Local container operation failed (private output withheld)') from None


def hash_file(path):
    result = hashlib.sha256()
    with open(path, 'rb') as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b''):
            result.update(chunk)
    return result.hexdigest()


def stream_size(args, timeout=900):
    """Count a Docker copy tar stream without storing or logging private bytes.

    The daemon reads the mount, independent of application UID/tools. This is a
    live size estimate ONLY; the actual verified backup is still taken stopped.
    Count tar overhead too, conservatively, with bounded memory and wall time.
    """
    process = None
    try:
        deadline = time.monotonic() + timeout
        process = subprocess.Popen(args, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                   stderr=subprocess.DEVNULL, bufsize=0)
        size = 0
        with selectors.DefaultSelector() as reader:
            reader.register(process.stdout, selectors.EVENT_READ)
            while True:
                remaining = deadline - time.monotonic()
                if remaining <= 0 or not reader.select(remaining):
                    raise subprocess.TimeoutExpired(args, timeout)
                chunk = os.read(process.stdout.fileno(), 64 * 1024)
                if not chunk:
                    break
                size += len(chunk)
        remaining = deadline - time.monotonic()
        if remaining <= 0 or process.wait(timeout=remaining) != 0 or not size:
            raise CDException('Container data size estimate failed (private output withheld)')
        return size
    except (subprocess.SubprocessError, OSError):
        raise CDException('Container data size estimate failed (private output withheld)') from None
    finally:
        if process is not None:
            if process.poll() is None:
                process.kill()
            process.wait()
            process.stdout.close()


class Docker:
    def __init__(self, config, state):
        self.config, self.state = config, state

    def compose(self, *args, override=False):
        c = self.config
        command = ['docker', 'compose', '--project-name', c['project'], '--project-directory', c['project_directory']]
        for file in c['compose_files']:
            command += ['-f', file]
        if c.get('env_file'):
            command += ['--env-file', c['env_file']]
        if override:
            command += ['-f', str(self.state / 'image.override.json')]
        return run(command + list(args))

    def container(self):
        ids = self.compose('ps', '-a', '-q', self.config['service']).decode().split()
        if len(ids) != 1 or not re.fullmatch('[a-f0-9]{12,64}', ids[0]):
            raise CDException('Expected exactly one existing SEM container')
        container = json.loads(run(['docker', 'inspect', ids[0]]))[0]
        self.check_container(container)
        return container

    def check_container(self, container):
        labels = container['Config'].get('Labels') or {}
        c = self.config
        if labels.get('com.docker.compose.project') != c['project'] or labels.get('com.docker.compose.service') != c['service']:
            raise CDException('Unexpected compose identity')
        mounts = [m for m in container['Mounts'] if m['Destination'] == '/data']
        if len(mounts) != 1:
            raise CDException('Expected exactly one /data mount')
        mount = mounts[0]
        actual = mount.get('Name') if mount['Type'] == 'volume' else mount['Source']
        if mount['Type'] != c['data_type'] or actual != c['data_source'] or not mount.get('RW'):
            raise CDException('Persistent data mount mismatch')

    def pull(self, c):
        run(['docker', 'pull', '--platform', 'linux/amd64', c['image']], timeout=PULL_TIMEOUT_SECONDS)
        image = json.loads(run(['docker', 'image', 'inspect', c['image']]))[0]
        self.check_image(image, c)
        return image

    @staticmethod
    def check_image(image, c):
        labels = image['Config'].get('Labels') or {}
        if (image.get('Os') != 'linux' or image.get('Architecture') != 'amd64'
            or image['Config'].get('User') != 'app' or labels.get('org.opencontainers.image.revision') != c['commit']
            or labels.get('org.opencontainers.image.source') != 'https://github.com/' + REPOSITORY
            or c['image'] not in image.get('RepoDigests', [])):
            raise CDException('Pulled image metadata mismatch')

    def is_current(self, c):
        current = self.container()
        if not current['State']['Running']:
            raise CDException('Recorded SEM is no longer running; inspect locally')
        image = json.loads(run(['docker', 'image', 'inspect', current['Image']]))[0]
        self.check_image(image, c)
        return True

    def preflight(self, old, image, backup_root):
        if not old['State']['Running']:
            raise CDException('Existing SEM is not running; inspect before update')
        # Application UID may not read every preserved file (e.g. legacy root-owned
        # private directories). Do not change its UID/capabilities/file permissions.
        size = stream_size(['docker', 'cp', old['Id'] + ':/data/.', '-'])
        old_image = json.loads(run(['docker', 'image', 'inspect', old['Image']]))[0]
        need = size * 2 + int(old_image['Size']) * 2 + 512 * 1024 * 1024
        if shutil.disk_usage(backup_root).free < need:
            raise CDException('Insufficient backup space; application unchanged')
        # Resolve merged configuration before stopping; never echo its secret contents.
        effective = json.loads(self.compose('config', '--format', 'json'))
        service = effective['services'][self.config['service']]
        if service.get('privileged') or service.get('volumes_from'):
            raise CDException('Unsupported privileged or inherited-volume service')
        data = [v for v in service.get('volumes', []) if v.get('target') == '/data']
        if len(data) != 1 or data[0].get('read_only'):
            raise CDException('Compose /data mount is missing or read-only')
        desired = data[0]
        kind = desired.get('type')
        source = desired.get('source')
        if kind == 'volume':
            source = effective.get('volumes', {}).get(source, {}).get('name')
        if kind != self.config['data_type'] or source != self.config['data_source']:
            raise CDException('Compose would change the persistent data mount')
        return effective

    def stop(self, old):
        run(['docker', 'stop', '--time', '60', old['Id']])
        actual = json.loads(run(['docker', 'inspect', old['Id']]))[0]
        if actual['State']['Running']:
            raise CDException('Container did not stop')

    def backup(self, old, directory, effective):
        run(['docker', 'image', 'save', old['Image']], directory / 'old-image.tar')
        run(['docker', 'cp', '-a', old['Id'] + ':/data/.', '-'], directory / 'data.tar')
        # Traverse all archive payloads to detect truncated files; preserve symlinks,
        # ownership and modes in the original tar. Do not extract private data here.
        with tarfile.open(directory / 'data.tar', 'r:') as archive:
            entries = 0
            for member in archive:
                if member.name.startswith('/') or '..' in Path(member.name).parts:
                    raise CDException('Unexpected backup archive path')
                entries += 1
                if member.isfile():
                    with archive.extractfile(member) as handle:
                        while handle.read(1024 * 1024):
                            pass
            if not entries:
                raise CDException('Empty data archive')
        atomic_json(directory / 'compose-resolved.private.json', effective)
        atomic_json(directory / 'container.private.json', old)
        for i, file in enumerate(self.config['compose_files'] + ([self.config['env_file']] if self.config.get('env_file') else [])):
            target = directory / ('local-config-' + str(i))
            shutil.copyfile(file, target)
            target.chmod(0o600)
        manifest = {p.name: hash_file(p) for p in sorted(directory.iterdir()) if p.is_file()}
        atomic_json(directory / 'SHA256SUMS.json', manifest)
        if any(hash_file(directory / name) != digest for name, digest in manifest.items()):
            raise CDException('Backup hash mismatch')

    def restart_old(self, old):
        run(['docker', 'start', old['Id']])

    def activate(self, c):
        atomic_json(self.state / 'image.override.json', {'services': {self.config['service']: {'image': c['image']}}})
        self.compose('up', '-d', '--no-build', '--no-deps', '--pull', 'never', '--force-recreate',
                     self.config['service'], override=True)
        current = self.container()
        image = json.loads(run(['docker', 'image', 'inspect', c['image']]))[0]
        if current['Image'] != image['Id']:
            raise CDException('Running image does not match candidate')
        return current

    @staticmethod
    def probe(address):
        """Return (ok, status). status is the fixed word of a /health/ready 503 body, else None."""
        for path in ('live', 'ready'):
            opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect)
            try:
                with opener.open('http://' + address + ':8080/health/' + path, timeout=3) as response:
                    code, body = response.status, None
            except urllib.error.HTTPError as error:
                code, body = error.code, error.read(4096)
                error.close()
            if code != 200:
                return False, (ready_status(body) if path == 'ready' and code == 503 else None)
        return True, None

    def healthy(self, current, progress=None):
        """True=ready, False=failed, MIGRATION_HELD／MIGRATION_FAILED／SETUP_HELD=held (a person decides; keep running).

        Only the fixed `status` word of /health/ready is read (MIGRATION-AUTOMATION-DESIGN 3.4).
        While `migration-applying` the wait is extended (QMIG5: 30 minutes from the first sighting).
        """
        # No dependency on host port/NPM. Read health from the existing bridge address.
        started = None
        attempts = 0
        while attempts < 60:
            attempts += 1
            inspected = json.loads(run(['docker', 'inspect', current['Id']]))[0]
            if not inspected['State']['Running']:
                return False
            # Application images contain no curl. Use host Python through the container
            # network's own routable IP; the health endpoints intentionally allow HTTP.
            addresses = [n.get('IPAddress') for n in inspected['NetworkSettings']['Networks'].values() if n.get('IPAddress')]
            if not addresses:
                return False
            good = 0
            status = None
            for _ in range(3):
                try:
                    ok, status = self.probe(addresses[0])
                    if not ok:
                        break
                    good += 1
                    time.sleep(2)
                except (urllib.error.URLError, OSError, CDException):
                    break
            if good == 3:
                return True
            if status == 'migration-held':
                return MIGRATION_HELD
            if status == 'migration-failed':
                return MIGRATION_FAILED
            if status in SETUP_HELD_STATUSES:
                return SETUP_HELD
            if status in ('migration-refused', 'setup-failed'):
                return False
            if status == 'migration-applying':
                now = time.monotonic()
                if started is None:
                    started = now
                    if progress:
                        progress()
                if now - started > MIGRATION_WAIT_SECONDS:
                    return False
                attempts = 0  # extended while migrating; the 30 minute cap above is absolute
            time.sleep(2)
        return False

    def candidate_ready(self, commit, image):
        """True only if the running SEM container is exactly the candidate image and answers ready. Read-only."""
        try:
            current = self.container()
            if not current['State']['Running']:
                return False
            inspected = json.loads(run(['docker', 'image', 'inspect', image]))[0]
            if inspected['Id'] != current['Image']:
                return False
            self.check_image(inspected, {'commit': commit, 'image': image})
            addresses = [n.get('IPAddress') for n in current['NetworkSettings']['Networks'].values() if n.get('IPAddress')]
            return bool(addresses) and self.probe(addresses[0]) == (True, None)
        except (CDException, OSError, urllib.error.URLError, ValueError, KeyError):
            return False

    def stop_failed(self):
        # Stop the candidate even when a restart policy would otherwise loop it.
        self.compose('stop', '--timeout', '30', self.config['service'], override=True)


class Updater:
    def __init__(self, config, state, source=None, docker=None, sleep=None):
        self.sleep = sleep or time.sleep
        self.config, self.root = config, Path(state)
        self.source = source or GitHub()
        self.docker = docker or Docker(config, self.root)
        self.path = self.root / 'status.json'
        self.interval = CHECK_INTERVAL_SECONDS
        self.wake_path = WAKE_FILE

    def wake_mtime(self):
        # 通知の受信側（sem-cd-wake）が /run/sem-cd-wake/notify を書き換えた時刻。読めなければ通知なし。
        try:
            return os.stat(self.wake_path).st_mtime_ns
        except OSError:
            return None

    def github_due(self, state):
        """(確認するか, 通知が理由か)。GitHubを読むのは、通知が届いたとき・前回から1時間たったとき・
        通知後に更新できなかった再確認の時刻になったときだけ。回数制限の間は読まない。"""
        t = time.time()
        until = parse_time(state.get('rate_limit_until'))
        if until is not None and t < until:
            return False, False
        wake = self.wake_mtime()
        woke = wake is not None and wake > (state.get('wake_seen') or 0)
        last = parse_time(state.get('last_github_check'))
        if woke or last is None or t - last >= self.interval:
            return True, woke
        recheck = parse_time(state.get('github_recheck_until'))
        if recheck is not None and t < recheck and t - last >= RECHECK_SECONDS:
            return True, False
        return False, False

    def clear_recheck(self, state):
        if state.get('github_recheck_until') or state.get('rate_limit_until'):
            self.save(state, touch=False, github_recheck_until=None, rate_limit_until=None)

    def state(self):
        value = read_json(self.path, {'paused': True, 'blocked': False, 'phase': 'not-configured'})
        if type(value) is not dict or type(value.get('paused')) is not bool or type(value.get('blocked')) is not bool:
            raise CDException('Invalid local status')
        return value

    def save(self, state, touch=True, **changes):
        stamp = now()
        new = changes.get('phase')
        if new is not None and new != state.get('phase'):
            record_phase_change(state, new, stamp)
        state.update(changes)
        if touch:
            state['updated_at'] = stamp
        atomic_json(self.path, state)

    def tick(self):
        state = self.state()
        if state['paused']:
            return
        if state['blocked']:
            # 再開した tick では更新の確認へ進まない。
            self.resume_if_ready(state)
            return
        # A process killed/power lost after intent-to-stop must never automatically
        # replay the deployment. Durable write precedes any destructive operation.
        if state.get('phase') in {'stopping', 'backup', 'activating', 'health', 'migrating'}:
            self.save(state, blocked=True, phase='interrupted', message='Interrupted update; inspect backup and runtime')
            return
        due, woke = self.github_due(state)
        if not due:
            until = parse_time(state.get('rate_limit_until'))
            if until is not None and time.time() < until:
                self.note_rate_limit(state, until)
            return
        changes = {'last_github_check': now(), 'wake_seen': self.wake_mtime() or state.get('wake_seen') or 0}
        if woke:
            changes['github_recheck_until'] = iso_from_epoch(time.time() + RECHECK_WINDOW_SECONDS)
        self.save(state, touch=False, **changes)   # 確認の記録だけでは updated_at を動かさない
        try:
            # One anonymous API request for an already deployed main. Revalidating all
            # run/release metadata every five minutes would exceed the public 60/h limit.
            if state.get('current_commit') == self.source.current_main() and state.get('current_image'):
                self.docker.is_current({'commit': state['current_commit'], 'image': state['current_image']})
                self.clear_recheck(state)
                self.note_current(state)
                return
            deployed = state.get('current_commit')
            c = self.source.latest(deployed)
            # 公開の完了や統合検証の成功を、GitHub APIの古い応答（公開APIは最大60秒キャッシュされる）で見逃したまま
            # 次のタイマー（約5分後）まで待たないよう、「公開・統合の完了待ち」のときだけ短く再確認する。
            for _ in range(WAIT_RETRIES):
                remaining = getattr(self.source, 'remaining', None)
                if remaining is not None and remaining < RETRY_MIN_REMAINING:
                    break   # 残りが少ないときは短い再確認をしない（次の再確認の時刻まで待つ）
                reason_text = str(getattr(self.source, 'wait_reason', None) or '')
                if c is not None or not reason_text.startswith(('publication still running', 'integration of')):
                    break
                self.sleep(WAIT_RETRY_SECONDS)
                c = self.source.latest(deployed)
            if c is None:
                self.note_waiting(state)
                return
            c = candidate(c)
            self.clear_recheck(state)
            if state.get('current_image') == c['image']:
                self.note_current(state, c['commit'])
                return
            if c['deployment_mode'] == 'manual':
                self.save(state, phase='manual-required', paused=True, candidate_commit=c['commit'],
                          candidate_image=c['image'], message='Special update requires local review; no app changes')
                return
            self.execute(c, state)
        except RateLimited as error:
            # 失敗ではなく待ち。解ける時刻まで GitHub を読まず、その後は再確認の期間内に自動で再開する。
            until = max(error.until, time.time() + 60)
            recheck = parse_time(state.get('github_recheck_until')) or 0
            self.save(state, rate_limit_until=iso_from_epoch(until),
                      github_recheck_until=iso_from_epoch(max(recheck, until + RECHECK_SECONDS * 2)))
            self.note_rate_limit(state, until)
        except Exception as error:
            # Never log subprocess output, HTTP response bodies or arbitrary exceptions.
            text = str(error) if isinstance(error, CDException) else 'Preflight failed (' + type(error).__name__ + '); private details withheld'
            # 次の回の message で上書きされても、直近の失敗の理由が残るようにする（固定語だけ。時刻・段階・文言）。
            self.save(state, phase='preflight-failed', message=text,
                      last_failure={'at': now(), 'stage': state.get('phase'), 'message': text[:200]})

    def resume_if_ready(self, state):
        """Clear `blocked` only for a migration wait whose candidate is now running and ready (QMIG6, narrowed).

        current_* must be written together: otherwise the next tick redeploys the same candidate.
        """
        commit, image = state.get('candidate_commit'), state.get('candidate_image')
        if not (state['blocked'] and state.get('phase') == 'migration-held'
                and type(commit) is str and SHA.fullmatch(commit)
                and type(image) is str and DIGEST.fullmatch(image)):
            return False
        try:
            if self.docker.candidate_ready(commit, image) is not True:
                return False
        except Exception:
            return False  # 読み取りだけ。次の tick で再判定する。
        self.save(state, phase='ready', blocked=False, current_commit=commit, current_image=image,
                  message='Migration completed; update resumed automatically')
        self.prune_backups(state)
        return True

    def prune_backups(self, state):
        """更新が成功し、稼働を確認できたあとにだけ、古い更新前バックアップを消す（新しい KEEP_BACKUPS 件を残す）。

        対象は backup_root 直下で名前が <UTC>Z-<commit12> の実ディレクトリだけ。日次バックアップ（auto-*・manual-*）・pre-migrate-*・
        ほかの名前・ファイル・シンボリックリンクには触れない。今回の更新のバックアップ（state['backup']）は必ず残す。
        失敗しても更新の結果へ影響させない（次の成功時にもう一度行う）。
        """
        try:
            root = Path(self.config['backup_root'])
            current = Path(state['backup']).name if type(state.get('backup')) is str else None
            names = []
            for entry in root.iterdir():
                if BACKUP_NAME.fullmatch(entry.name) and stat.S_ISDIR(entry.lstat().st_mode):
                    names.append(entry.name)
            for name in sorted(names, reverse=True)[KEEP_BACKUPS:]:
                if name != current:
                    shutil.rmtree(root / name)
        except Exception:
            pass

    def note_waiting(self, state):
        # Make 'no deployable candidate yet' visible (and distinct from failure) without
        # rewriting the state every five minutes.
        message = 'Waiting for a verified candidate for main: ' + (getattr(self.source, 'wait_reason', None) or 'not published yet')
        if state.get('phase') != 'waiting' or state.get('message') != message:
            self.save(state, phase='waiting', message=message)

    def note_rate_limit(self, state, until):
        message = 'Waiting for the GitHub API rate limit to reset (next check after ' + iso_from_epoch(until) + '); application unchanged'
        if state.get('phase') != 'waiting' or state.get('message') != message:
            self.save(state, phase='waiting', message=message)

    def note_current(self, state, commit=None):
        # 'Nothing to update' must not keep showing an old failure/acknowledged/preflight
        # message. Written only when it changes, like note_waiting.
        message = 'Running current main ' + (commit or state.get('current_commit') or '')[:12]
        if state.get('phase') != 'up-to-date' or state.get('message') != message:
            self.save(state, phase='up-to-date', message=message)

    def execute(self, c, state):
        # 取得（docker pull）から段階を記録する。まだ何も止めていないので、途中で止まっても自動で再試行できる（blockedにしない）。
        self.save(state, phase='pulling', candidate_commit=c['commit'], candidate_image=c['image'])
        old = self.docker.container()
        image = self.docker.pull(c)
        root = Path(self.config['backup_root'])
        effective = self.docker.preflight(old, image, root)
        # Download may take minutes. Do not stop an app for a superseded candidate.
        if self.source.current_main() != c['commit'] and not self.source.descends(c['commit']):
            self.save(state, phase='superseded', candidate_commit=c['commit'])
            return
        directory = root / (datetime.datetime.now(datetime.timezone.utc).strftime('%Y%m%dT%H%M%SZ') + '-' + c['commit'][:12])
        directory.mkdir(mode=0o700)
        self.save(state, phase='stopping', blocked=True, candidate_commit=c['commit'], candidate_image=c['image'], backup=str(directory))
        activated = False
        try:
            self.docker.stop(old)
            self.save(state, phase='backup')
            self.docker.backup(old, directory, effective)
            # No old-image-only rollback once Compose/new process might have run.
            self.save(state, phase='activating')
            activated = True
            current = self.docker.activate(c)
            self.save(state, phase='health')
            result = self.docker.healthy(current, lambda: self.save(
                state, phase='migrating', message='Database migration in progress; waiting (max 30 minutes)'))
            if result in (MIGRATION_HELD, MIGRATION_FAILED):
                # The new image stays running for the Web/CLI apply. No rollback; resume_if_ready unblocks once ready.
                message = ('Migration held; apply via the maintenance screen (log code) or apply-migrations; sem-cd resumes automatically when ready'
                           if result == MIGRATION_HELD else
                           'Migration failed without changing the database; retry via the maintenance screen or apply-migrations; sem-cd resumes automatically when ready')
                self.save(state, phase='migration-held', blocked=True, candidate_commit=c['commit'], candidate_image=c['image'],
                          message=message)
                return
            if result == SETUP_HELD:
                # 初回設定のWeb化：初期化待ちは失敗ではない。新イメージは止めず戻さず、自動では解かない（QSETUP8）。
                self.save(state, phase='setup-pending', blocked=True, candidate_commit=c['commit'], candidate_image=c['image'],
                          message='Initial setup pending; complete it in the browser or with init-storage, then acknowledge-failure')
                return
            if result is not True:
                raise CDException('New application health failed')
            self.save(state, phase='ready', blocked=False, current_commit=c['commit'], current_image=c['image'], message='Update and health checks succeeded')
            self.prune_backups(state)
        except Exception:
            if activated:
                try:
                    self.docker.stop_failed()
                except Exception:
                    pass
            else:
                try:
                    self.docker.restart_old(old)
                except Exception:
                    pass
            self.save(state, phase='failed-after-start' if activated else 'failed-before-start', blocked=True,
                      message='Update failed; inspect locally before recovery; no automatic downgrade',
                      last_failure={'at': now(), 'stage': state.get('phase'), 'message': 'Update failed (' + ('after start' if activated else 'before start') + ')'})


def load_config(path):
    if not Path(path).exists():
        raise CDException('CD is not configured; complete initial installation before using this command')
    secure_path(path)
    c = read_json(path, {})
    required = {'project', 'service', 'project_directory', 'compose_files', 'env_file', 'data_type', 'data_source', 'backup_root', 'state_directory'}
    if set(c) != required or c['service'] != 'sem' or not re.fullmatch('[a-z0-9][a-z0-9_-]{0,62}', c['project']):
        raise CDException('Unsupported local configuration')
    if c['data_type'] not in {'volume', 'bind'} or not c['data_source']:
        raise CDException('Unsupported persistent data configuration')
    for path in c['compose_files'] + ([c['env_file']] if c['env_file'] else []):
        secure_path(path)
    for key in ('backup_root', 'state_directory'):
        secure_path(c[key], directory=True)
    if c['data_type'] == 'bind':
        if Path(c['backup_root']).resolve().is_relative_to(Path(c['data_source']).resolve()):
            raise CDException('Backup must not be inside application data')
    return c


STATUS_FIELDS = {'observed_running', 'observed_commit', 'paused', 'blocked', 'phase', 'updated_at', 'current_commit', 'current_image',
                 'candidate_commit', 'candidate_image', 'message', 'in_progress', 'phase_started_at', 'phase_seconds', 'timings', 'last_update', 'last_failure',
                 'last_github_check', 'github_recheck_until', 'rate_limit_until'}


def update_in_progress(root):
    """別の更新・操作がロックを持っているか（取得できればすぐ手放す）。"""
    fd = os.open(Path(root) / 'update.lock', os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            return True
        return False
    finally:
        os.close(fd)


@contextlib.contextmanager
def locked(root):
    fd = os.open(Path(root) / 'update.lock', os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise CDException('Another update/control operation is in progress') from None
        yield
    finally:
        os.close(fd)


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description='SEM pull CD (root-owned fixed configuration)')
    parser.add_argument('action', choices=['tick', 'status', 'pause', 'resume', 'acknowledge-failure'])
    parser.add_argument('--config', type=Path, default=CONFIG)
    args = parser.parse_args()
    if os.geteuid() != 0:
        raise CDException('Run using the installed root-owned command')
    config = load_config(args.config)
    if args.action == 'status' and update_in_progress(config['state_directory']):
        # 更新の最中でもstatusは待たずに、いまの段階（phase）と経過を返す。Dockerには問い合わせない（読み取りだけ）。
        updater = Updater(config, config['state_directory'])
        safe = updater.state()
        safe['in_progress'] = True
        started = safe.get('phase_started_at')
        if started:
            safe['phase_seconds'] = elapsed_seconds(started, now())
        print(json.dumps({k: v for k, v in safe.items() if k in STATUS_FIELDS}, indent=2))
        return
    with locked(config['state_directory']):
        # The config may have been switched after the first read, before the lock.
        # Never operate on stale configuration while holding the wrong state lock.
        if load_config(args.config) != config:
            raise CDException('Local configuration changed; retry command')
        updater = Updater(config, config['state_directory'])
        state = updater.state()
        if args.action == 'tick':
            updater.tick()
        elif args.action == 'pause':
            updater.save(state, paused=True)
        elif args.action == 'resume':
            updater.save(state, paused=False) # Does not clear a failed/interrupted update.
        elif args.action == 'acknowledge-failure':
            if not state['paused']:
                raise CDException('Pause and inspect/recover locally before acknowledging failure')
            updater.save(state, blocked=False, phase='acknowledged', message='Failure acknowledged while paused')
        # Fixed safe fields only. Never include local configuration, env or container inspect.
        safe = updater.state()
        if args.action == 'status':
            observed = updater.docker.container()
            revision = (observed['Config'].get('Labels') or {}).get('org.opencontainers.image.revision', '')
            safe['observed_running'] = bool(observed['State']['Running'])
            safe['observed_commit'] = revision if SHA.fullmatch(revision) else None
        print(json.dumps({k: v for k, v in safe.items() if k in STATUS_FIELDS}, indent=2))


if __name__ == '__main__':
    try:
        main()
    except CDException as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
