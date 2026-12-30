#!/usr/bin/env python3
"""Isolated two-server native-library smoke test.

Run: python3 docker/native-smoke.py [--reuse] [--keep]
Requires Docker, ffmpeg and a plugin build for the Docker host architecture. --keep retains the rig for inspection;
--reuse restarts that rig with the current plugin build and repeats the assertions.
All credentials and media are synthetic. The rig uses only .scratch/native-rig.
"""
import argparse
import http.client
import json
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
RIG = ROOT / '.scratch/native-rig'
BUILD = ROOT / 'src/Jellyfin.Plugin.P2PShare/bin/Release/net10.0'
PLUGIN = '7f3a1c62-9d84-4b21-8e57-2c6d0f9a4b13'
AUTH = 'MediaBrowser Client="native-smoke", Device="native-smoke", DeviceId="native-smoke", Version="1.0"'
PASSWORD = 'native-smoke-password'


def run(*args, capture=True):
    p = subprocess.run(args, text=True, capture_output=capture, check=True)
    return p.stdout.strip() if capture else ''


def docker(*args):
    return run('docker', *args)


def req(base, path, method='GET', data=None, token=None, headers=None, raw=False):
    h = {'Authorization': AUTH + (f', Token="{token}"' if token else '')}
    h.update(headers or {})
    if data is not None:
        data = json.dumps(data).encode()
        h['Content-Type'] = 'application/json'
    request = urllib.request.Request(base + path, data=data, method=method, headers=h)
    try:
        with urllib.request.urlopen(request, timeout=90) as response:
            body = response.read()
            if raw:
                return response.status, dict(response.headers), body
            return json.loads(body) if body else None
    except urllib.error.HTTPError as e:
        raise RuntimeError(f'{method} {base}{path}: HTTP {e.code}: {e.read()[:1000]!r}') from e


def wait_for(label, fn, timeout=180):
    end = time.monotonic() + timeout
    last = None
    while time.monotonic() < end:
        try:
            value = fn()
            if value:
                return value
        except (OSError, http.client.HTTPException, RuntimeError, ValueError, KeyError) as e:
            last = e
        time.sleep(2)
    raise RuntimeError(f'timed out waiting for {label}: {last}')


def fixtures():
    movie = RIG / 'media/movies/Smoke Movie (2020)'
    season = RIG / 'media/shows/Smoke Show/Season 01'
    movie.mkdir(parents=True, exist_ok=True)
    season.mkdir(parents=True, exist_ok=True)
    video = movie / 'Smoke Movie (2020).mp4'
    if not video.exists():
        run('ffmpeg', '-hide_banner', '-loglevel', 'error', '-y', '-f', 'lavfi', '-i',
            'testsrc2=size=160x90:rate=5', '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=44100',
            '-t', '120', '-c:v', 'libx264', '-preset', 'ultrafast', '-pix_fmt', 'yuv420p',
            '-c:a', 'aac', '-movflags', '+faststart', str(video))
    for number in (1, 2):
        target = season / f'Smoke Show S01E{number:02d}.mp4'
        if not target.exists():
            shutil.copyfile(video, target)
        target.with_suffix('.nfo').write_text(f'<episodedetails><title>Smoke Episode {number}</title><season>1</season><episode>{number}</episode><plot>Episode {number} fixture plot.</plot></episodedetails>')
    video.with_suffix('.nfo').write_text('<movie><title>Smoke Movie</title><year>2020</year><plot>Smoke movie fixture plot.</plot></movie>')
    (season.parent / 'tvshow.nfo').write_text('<tvshow><title>Smoke Show</title><plot>Smoke show fixture plot.</plot></tvshow>')
    poster = movie / 'poster.jpg'
    if not poster.exists():
        run('ffmpeg', '-hide_banner', '-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'color=blue:size=160x240', '-frames:v', '1', str(poster))
    shutil.copyfile(poster, movie / 'backdrop.jpg')
    shutil.copyfile(poster, season.parent / 'poster.jpg')
    return video


def install():
    assert (BUILD / 'Jellyfin.Plugin.P2PShare.dll').exists(), 'Plugin build missing'
    for name in ('owner', 'receiver'):
        dest = RIG / name / 'config/plugins/P2PShare'
        if dest.exists():
            shutil.rmtree(dest)
        shutil.copytree(BUILD, dest)


def cleanup(state):
    for name in state['containers'].values():
        subprocess.run(['docker', 'rm', '-f', name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    subprocess.run(['docker', 'network', 'rm', state['network']], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    (RIG / 'state.json').unlink(missing_ok=True)


def startup(name, state):
    config = RIG / name / 'config'
    cache = RIG / name / 'cache'
    config.mkdir(parents=True, exist_ok=True)
    cache.mkdir(parents=True, exist_ok=True)
    args = ['run', '-d', '--name', state['containers'][name], '--network', state['network'],
            '--network-alias', name, '-p', '127.0.0.1::8096', '-v', f'{config}:/config',
            '-v', f'{cache}:/cache']
    if name == 'owner':
        args += ['-v', f'{RIG / "media"}:/media:ro']
    docker(*args, 'jellyfin/jellyfin:12.4')
    mapping = docker('port', state['containers'][name], '8096/tcp')
    port = mapping.rsplit(':', 1)[1]
    return f'http://127.0.0.1:{port}'


def setup(base):
    wait_for('Jellyfin startup', lambda: req(base, '/System/Info/Public'))
    wait_for('startup wizard', lambda: req(base, '/Startup/User'))
    req(base, '/Startup/User', 'POST', {'Name': 'smoke-admin', 'Password': PASSWORD})
    req(base, '/Startup/RemoteAccess', 'POST', {'EnableRemoteAccess': True, 'EnableAutomaticPortMapping': False})
    req(base, '/Startup/Complete', 'POST')
    result = req(base, '/Users/AuthenticateByName', 'POST', {'Username': 'smoke-admin', 'Pw': PASSWORD})
    return result['AccessToken'], result['User']['Id']


def library(base, token, name, kind, path):
    query = urllib.parse.urlencode({'name': name, 'collectionType': kind, 'refreshLibrary': 'true', 'paths': path})
    req(base, '/Library/VirtualFolders?' + query, 'POST', {'LibraryOptions': {'EnableRealtimeMonitor': False, 'PathInfos': [], 'EnableInternetProviders': False}}, token)


def items(base, token, user, **parameters):
    q = {'Recursive': 'true', 'Fields': 'Overview,MediaSources,ProviderIds,Path', **parameters}
    return req(base, f'/Users/{user}/Items?' + urllib.parse.urlencode(q), token=token)['Items']


def configure(state):
    owner, receiver = state['bases']['owner'], state['bases']['receiver']
    at, au = setup(owner)
    bt, bu = setup(receiver)
    state['auth'] = {'owner': [at, au], 'receiver': [bt, bu]}
    library(owner, at, 'Fixture Movies', 'movies', '/media/movies')
    library(owner, at, 'Fixture Shows', 'tvshows', '/media/shows')
    def scanned():
        found = items(owner, at, au, IncludeItemTypes='Movie,Episode')
        return found if len(found) == 3 else None
    wait_for('owner scan of movie and episodes', scanned, 240)
    folders = req(owner, '/Library/VirtualFolders', token=at)
    ids = [f['ItemId'] for f in folders if f['Name'] in ('Fixture Movies', 'Fixture Shows')]
    assert len(ids) == 2, folders
    peer = req(owner, '/Users/New', 'POST', {'Name': 'peer-smoke'}, at)['Id']
    req(owner, '/Users/Password?userId=' + peer, 'POST', {'CurrentPw': '', 'NewPw': PASSWORD}, at)
    policy = req(owner, '/Users/' + peer, token=at)['Policy']
    policy.update(IsAdministrator=False, EnableAllFolders=False, EnabledFolders=ids, EnableRemoteAccess=True,
                  EnableContentDownloading=False, EnableAllDevices=True)
    req(owner, '/Users/' + peer + '/Policy', 'POST', policy, at)
    owner_config = req(owner, f'/Plugins/{PLUGIN}/Configuration', token=at)
    owner_config['Share'].update(Enabled=True, LibraryIds=ids, ComputeHashEagerly=False)
    owner_config['Peers'] = []
    req(owner, f'/Plugins/{PLUGIN}/Configuration', 'POST', owner_config, at)
    receiver_config = req(receiver, f'/Plugins/{PLUGIN}/Configuration', token=bt)
    # Exercise a common reverse proxy layout with a non-root Jellyfin base URL.
    network = RIG / 'owner/config/config/network.xml'
    network.write_text(network.read_text().replace('<BaseUrl />', '<BaseUrl>/jellyfin</BaseUrl>'))
    receiver_config['EnableNativeLibraries'] = True
    receiver_config['Peers'] = [{'Name': 'Smoke Owner', 'BaseUrl': 'http://owner:8096/jellyfin/',
                                 'Username': 'peer-smoke', 'Password': PASSWORD,
                                 'Enabled': True, 'AutoImport': False, 'HideOwnedItems': True}]
    receiver_config['Share']['Enabled'] = False
    req(receiver, f'/Plugins/{PLUGIN}/Configuration', 'POST', receiver_config, bt)
    print('Owner scanned fixtures and receiver configured.', flush=True)


def restart(state):
    for name in ('owner', 'receiver'):
        docker('restart', state['containers'][name])
    for name in ('owner', 'receiver'):
        port = docker('port', state['containers'][name], '8096/tcp').rsplit(':', 1)[1]
        state['bases'][name] = f'http://127.0.0.1:{port}' + ('/jellyfin' if name == 'owner' else '')
    (RIG / 'state.json').write_text(json.dumps(state))
    for name in ('owner', 'receiver'):
        base = state['bases'][name]
        token = state['auth'][name][0]
        wait_for('restart and plugin readiness', lambda: req(base, f'/Plugins/{PLUGIN}/Configuration', token=token))


def exercise(state, video):
    owner, receiver = state['bases']['owner'], state['bases']['receiver']
    at, au = state['auth']['owner']
    bt, bu = state['auth']['receiver']
    cfg = req(receiver, f'/Plugins/{PLUGIN}/Configuration', token=bt)
    cfg['EnableNativeLibraries'] = True
    req(receiver, f'/Plugins/{PLUGIN}/Configuration', 'POST', cfg, bt)
    cfg = req(receiver, f'/Plugins/{PLUGIN}/Configuration', token=bt)
    assert cfg.get('EnableNativeLibraries') is True, 'EnableNativeLibraries not persisted: build may not support native libraries'
    cache_before = req(receiver, '/P2PShare/Status', token=bt)['CacheUsedBytes']
    fetch_before = req(receiver, '/P2PShare/Diagnostics/Fetches', token=bt)
    assert fetch_before['BytesFetched'] == 0, fetch_before
    sync = req(receiver, '/P2PShare/Sync', 'POST', token=bt)
    assert len(sync['Peers']) == 1 and sync['Peers'][0]['Success'], sync
    assert sync['Peers'][0]['ServerId'] == req(owner, '/System/Info/Public')['Id']
    print('One-way sync:', sync, flush=True)
    assert not req(owner, '/P2PShare/Peers/Status', token=at), 'owner should have no peers'
    def native():
        results = items(receiver, bt, bu, IncludeItemTypes='Movie,Series,Season,Episode')
        names = {x['Name'] for x in results}
        return results if {'Smoke Movie', 'Smoke Show', 'Smoke Episode 1', 'Smoke Episode 2'} <= names else None
    found = wait_for('native items', native, 180)
    folders = req(receiver, '/Library/VirtualFolders', token=bt)
    assert {'Shared Movies', 'Shared Shows'} <= {f['Name'] for f in folders}, folders
    by_name = {x['Name']: x for x in found}
    movie = by_name['Smoke Movie']
    assert 'fixture plot' in movie.get('Overview', '').lower(), movie
    for n in (1, 2):
        ep = by_name[f'Smoke Episode {n}']
        assert ep.get('SeriesId') == by_name['Smoke Show']['Id'] and ep.get('IndexNumber') == n, ep
        assert ep.get('SeasonId'), ep
    results = items(receiver, bt, bu, SearchTerm='Smoke Movie')
    assert any(x['Id'] == movie['Id'] for x in results), results
    status, _, artwork = wait_for('background poster fetch', lambda:
        req(receiver, f'/Items/{movie["Id"]}/Images/Primary', token=bt, raw=True))
    assert status == 200 and len(artwork) > 100
    status, _, backdrop = wait_for('secondary artwork after posters', lambda:
        req(receiver, f'/Items/{movie["Id"]}/Images/Backdrop/0', token=bt, raw=True))
    assert status == 200 and len(backdrop) > 100
    assert req(owner, '/P2PShare/Activity', token=at)['TotalBytes'] > 0
    coverage = req(receiver, '/P2PShare/Coverage', token=bt)
    assert coverage['Movies'] == 1 and coverage['Episodes'] == 2 and coverage['Images'] > 0, coverage
    before = {x['Name']: x['Id'] for x in found}
    sync2 = req(receiver, '/P2PShare/Sync', 'POST', token=bt)
    assert sync2['Peers'][0]['Success'], sync2
    assert 'Libraries up to date.' in sync2['Libraries'], sync2
    after = {x['Name']: x['Id'] for x in native()}
    assert before == after, (before, after)
    fetch_after = req(receiver, '/P2PShare/Diagnostics/Fetches', token=bt)
    assert fetch_before['BytesFetched'] == fetch_after['BytesFetched'], (fetch_before, fetch_after)
    cache_after = req(receiver, '/P2PShare/Status', token=bt)['CacheUsedBytes']
    assert cache_after == cache_before, (cache_before, cache_after)
    for method in ('GET', 'POST'):
        payload = {} if method == 'POST' else None
        info = req(receiver, f'/Items/{movie["Id"]}/PlaybackInfo?UserId={bu}', method, payload, bt)
        source = info['MediaSources'][0]
        assert source['Protocol'] == 'Http' and not source['IsRemote']
        # Jellyfin Web uses Path directly. A Docker-only address can pass every
        # /Videos test while leaving the browser waiting for an unreachable host.
        assert source['Path'].startswith(receiver + '/P2PShare/Stream/')
        assert source['Id'] == movie['Id'] and source['Container'] == 'mp4'
        assert source['RunTimeTicks'] == 1200000000 and source['Size'] == video.stat().st_size
        assert {track['Type'] for track in source['MediaStreams']} >= {'Video', 'Audio'}
    reference = video.read_bytes()
    direct = source['Path'][len(receiver):]
    status, _, first = req(receiver, direct, headers={'Range': 'bytes=0-1023'}, raw=True)
    assert status == 206 and first == reference[:1024]
    for start, end in ((0, 1023), (len(reference)//2, len(reference)//2+1023), (len(reference)-1024, len(reference)-1)):
        status, headers, body = req(receiver, f'/Videos/{movie["Id"]}/stream?static=true', token=bt,
                                    headers={'Range': f'bytes={start}-{end}'}, raw=True)
        assert status == 206 and body == reference[start:end+1], (status, headers, len(body))
    # Force HLS and fetch an actual transport-stream segment, then decode it with ffmpeg.
    profile = {'AllowVideoStreamCopy': False, 'EnableDirectPlay': False, 'EnableDirectStream': False, 'DeviceProfile': {
        'MaxStreamingBitrate': 1500000, 'DirectPlayProfiles': [],
        'TranscodingProfiles': [{'Container': 'ts', 'Type': 'Video', 'VideoCodec': 'h264',
                                 'AudioCodec': 'aac', 'Context': 'Streaming', 'Protocol': 'hls',
                                 'MaxAudioChannels': '2', 'MinSegments': 1, 'SegmentLength': 3}],
        'CodecProfiles': [], 'SubtitleProfiles': []}}
    info = req(receiver, f'/Items/{movie["Id"]}/PlaybackInfo?UserId={bu}', 'POST', profile, bt)
    source = info['MediaSources'][0]
    assert source.get('TranscodingSubProtocol') == 'hls' and source.get('TranscodingUrl'), source
    path = source['TranscodingUrl']
    assert 'allowvideostreamcopy=false' in path.lower(), 'expected an HLS video transcode'
    for _ in range(2):
        playlist = req(receiver, path, token=bt, raw=True)[2].decode()
        assert playlist.startswith('#EXTM3U'), playlist[:200]
        relative = next(line for line in playlist.splitlines() if line and not line.startswith('#'))
        path = urllib.parse.urljoin(path, relative)
    segment = req(receiver, path, token=bt, raw=True)[2]
    assert len(segment) > 188 and segment[0] == 0x47, 'HLS segment is not MPEG-TS'
    decoded = subprocess.run(['ffmpeg', '-v', 'error', '-i', 'pipe:0', '-f', 'null', '-'],
                             input=segment, capture_output=True)
    assert decoded.returncode == 0, decoded.stderr.decode(errors='replace')[-1000:]

    # Jellyfin normally only saves resume positions for videos longer than five minutes.
    # The fixture is two minutes, so lower the threshold in this isolated test server.
    settings = req(receiver, '/System/Configuration', token=bt)
    settings['MinResumeDurationSeconds'] = 60
    req(receiver, '/System/Configuration', 'POST', settings, bt)
    progress = {'ItemId': movie['Id'], 'MediaSourceId': movie['Id'], 'PlaySessionId': uuid.uuid4().hex,
                'CanSeek': True, 'PlayMethod': 'DirectPlay', 'PositionTicks': 300000000}
    for endpoint in ('/Sessions/Playing', '/Sessions/Playing/Progress', '/Sessions/Playing/Stopped'):
        req(receiver, endpoint, 'POST', progress, bt)
    req(receiver, '/P2PShare/Sync', 'POST', token=bt)
    resumed = req(receiver, f'/Users/{bu}/Items/{movie["Id"]}', token=bt)['UserData']
    assert resumed['PlaybackPositionTicks'] == progress['PositionTicks'], resumed
    owner_movie = next(x for x in items(owner, at, au, IncludeItemTypes='Movie') if x['Name'] == 'Smoke Movie')
    # Exercise sender-side policy with the actual paired user, including conditional sync.
    owner_cfg = req(owner, f'/Plugins/{PLUGIN}/Configuration', token=at)
    activity = req(owner, '/P2PShare/Activity', token=at)
    assert len(activity['Peers']) == 1 and activity['TotalBytes'] > 0, activity
    user = activity['Peers'][0]['UserId']
    paired = req(receiver, f'/Plugins/{PLUGIN}/Configuration', token=bt)['Peers'][0]['AccessToken']
    blob = '/P2PShare/Blob/' + owner_movie['Id']
    # A native peer artwork request consumes the same account's budget.
    before_image = req(owner, '/P2PShare/Activity', token=at)['TotalBytes']
    _, _, image = req(owner, f'/Items/{owner_movie["Id"]}/Images/Primary?maxWidth=300', token=paired, raw=True)
    assert req(owner, '/P2PShare/Activity', token=at)['TotalBytes'] >= before_image + len(image)
    owner_cfg['Share'].update(MaxSaveMbps=1, PeerLimits=[dict(UserId=user, MaxMbps=4, AllowSaves=False)])
    req(owner, f'/Plugins/{PLUGIN}/Configuration', 'POST', owner_cfg, at)
    info = req(owner, '/P2PShare/Info', token=paired)
    assert not info['AllowSaves'] and info['MaxUploadMbps'] == 4 and info['MaxSaveMbps'] == 1, info
    req(receiver, '/P2PShare/Sync', 'POST', token=bt)
    assert not req(receiver, f'/Plugins/{PLUGIN}/Configuration', token=bt)['Peers'][0]['OwnerAllowsSaves']
    try:
        req(owner, blob, token=paired, headers={'X-Mesh-Action': 'save', 'Range': 'bytes=0-31'}, raw=True)
        raise AssertionError('Denied save succeeded')
    except RuntimeError as err:
        assert 'HTTP 403' in str(err), err
    start = time.monotonic()
    code, h, body = req(owner, blob, token=paired, headers={'Range': 'bytes=0-499999'}, raw=True)
    elapsed = time.monotonic() - start
    assert code == 206 and body == reference[:500000] and 0.85 <= elapsed <= 4, (elapsed, len(body))
    print('500 kB at 4 Mbps took %.2f seconds.' % elapsed, flush=True)
    owner_cfg['Share'].update(MaxSaveMbps=0, PeerLimits=[])
    req(owner, f'/Plugins/{PLUGIN}/Configuration', 'POST', owner_cfg, at)
    req(receiver, '/P2PShare/Sync', 'POST', token=bt)
    assert req(receiver, f'/Plugins/{PLUGIN}/Configuration', token=bt)['Peers'][0]['OwnerAllowsSaves']
    detail = req(receiver, f'/Users/{bu}/Items/{movie["Id"]}', token=bt)
    assert detail['ExternalUrls'][0]['Url'].endswith('&itemId=' + movie['Id'].replace('-', '')), detail['ExternalUrls']
    assert not detail['CanDownload'] and not detail['CanDelete']
    owner_data = req(owner, f'/Users/{au}/Items/{owner_movie["Id"]}', token=at)['UserData']
    assert owner_data['PlaybackPositionTicks'] == 0, owner_data
    # Jellyfin skips an entirely empty library root. Check that removing the last
    # marker also clears the indexed items and that the libraries can be reused.
    cfg = req(receiver, f'/Plugins/{PLUGIN}/Configuration', token=bt)
    for enabled in (False, True):
        cfg['EnableNativeLibraries'] = enabled
        req(receiver, f'/Plugins/{PLUGIN}/Configuration', 'POST', cfg, bt)
        req(receiver, '/P2PShare/Sync', 'POST', token=bt)
        if enabled:
            wait_for('native items after re-enable', native)
        else:
            wait_for('removal of indexed entries', lambda: not items(receiver, bt, bu, IncludeItemTypes='Movie,Episode'))
    # Save one unwatched episode into a real TV library with automatic imports disabled.
    local = RIG / 'receiver/config/local-shows'
    local.mkdir(exist_ok=True)
    if not any(f['Name'] == 'Local Shows' for f in folders):
        library(receiver, bt, 'Local Shows', 'tvshows', '/config/local-shows')
    movies = RIG / 'receiver/config/local-movies'
    movies.mkdir(exist_ok=True)
    if not any(f['Name'] == 'Local Movies' for f in folders):
        library(receiver, bt, 'Local Movies', 'movies', '/config/local-movies')
    choices = req(receiver, '/P2PShare/Save/Search?query=smoke%20s01e02', token=bt)
    assert len(choices) == 1 and choices[0]['Library'] == 'Local Shows', choices
    save = '/P2PShare/Save/' + choices[0]['Id']
    ep_id = by_name['Smoke Episode 2']['Id']
    assert req(receiver, '/P2PShare/Save/Item/' + ep_id, token=bt) == choices
    owner_cfg['Share'].update(PeerLimits=[dict(UserId=user, MaxSaveMbps=1, MaxConcurrentUploads=1, AllowSaves=True)])
    req(owner, f'/Plugins/{PLUGIN}/Configuration', 'POST', owner_cfg, at)
    playlist = req(receiver, '/P2PShare/Save/Playlist', 'POST', token=bt)
    assert playlist['Enabled']
    req(receiver, f'/Playlists/{playlist["Id"]}/Items?ids={ep_id}&userId={bu}', 'POST', token=bt)
    queue = req(receiver, '/P2PShare/Save/Queue', token=bt)
    assert len(queue) == 1 and queue[0]['Id'] == choices[0]['Id'], queue
    req(receiver, '/P2PShare/Save/Playlist', 'DELETE', token=bt)
    def jobs():
        return req(receiver, '/P2PShare/Save/Queue', token=bt)
    wait_for('active save with progress', lambda: jobs()[0]['State'] == 'Saving' and jobs()[0]['Bytes'] > 0, 15)
    first_id = by_name['Smoke Episode 1']['Id']
    another = req(receiver, '/P2PShare/Save/Item/' + first_id, token=bt)[0]['Id']
    other = '/P2PShare/Save/' + another
    assert req(receiver, other, 'POST', token=bt)['State'] == 'Queued'
    assert req(receiver, other + '/Cancel', 'POST', token=bt)['State'] == 'Cancelled'
    assert req(receiver, other + '/Dismiss', 'POST', token=bt)['Removed']
    req(receiver, save + '/Cancel', 'POST', token=bt)
    wait_for('cancel active save', lambda: jobs()[0]['State'] == 'Cancelled', 20)
    assert not list(local.rglob('*.part')) and not list(local.rglob('*.mp4'))
    owner_cfg['Share'].update(PeerLimits=[])
    req(owner, f'/Plugins/{PLUGIN}/Configuration', 'POST', owner_cfg, at)
    req(receiver, save + '/Retry', 'POST', token=bt)
    def finished():
        job = req(receiver, '/P2PShare/Save/Status', token=bt)
        return job if job['State'] not in ('Saving', 'Queued') else None
    status = wait_for('permanent save', finished)
    assert status['Message'].startswith('Saved to Local Shows'), status
    saved = local / 'Smoke Show/Season 01/Smoke Show S01E02.mp4'
    assert saved.read_bytes() == video.read_bytes()
    assert [saved] == list(local.rglob('*.mp4'))
    assert 'Already' in req(receiver, save, 'POST', token=bt)['Message']
    wait_for('local episode indexing', lambda: any(x.get('Path', '').startswith('/config/local-shows/')
             for x in items(receiver, bt, bu, IncludeItemTypes='Episode')))
    assert req(receiver, save + '/Dismiss', 'POST', token=bt)['Removed']
    assert saved.exists() and not jobs()
    saved.unlink()
    req(receiver, '/Library/Refresh', 'POST', token=bt)
    print('PASS: owner rate and permission, image metering, title link, playlist save, queued and active cancellation, retry, duplicate prevention, local indexing, pairing, sync, native libraries, hierarchy, metadata, search, artwork, stable IDs, direct ranges, HLS transcode, local resume, removal and re-enable', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--reuse', action='store_true')
    parser.add_argument('--keep', action='store_true')
    args = parser.parse_args()
    RIG.mkdir(parents=True, exist_ok=True)
    video = fixtures()
    state_file = RIG / 'state.json'
    if args.reuse:
        state = json.loads(state_file.read_text())
        install()
        restart(state)
    else:
        if state_file.exists():
            raise RuntimeError('Rig already exists. Use --reuse or remove it with docker commands and delete its state.json.')
        # Never reuse server databases on a fresh run.
        for name in ('owner', 'receiver'):
            directory = RIG / name
            if directory.exists():
                shutil.rmtree(directory)
        install()
        suffix = uuid.uuid4().hex[:12]
        state = {'network': 'native-smoke-' + suffix,
                 'containers': {x: f'native-smoke-{suffix}-{x}' for x in ('owner', 'receiver')}, 'bases': {}}
        state_file.write_text(json.dumps(state))
        try:
            docker('network', 'create', state['network'])
            for name in ('owner', 'receiver'):
                state['bases'][name] = startup(name, state)
                state_file.write_text(json.dumps(state))
            configure(state)
            state_file.write_text(json.dumps(state))
            restart(state)
        except Exception:
            if not args.keep:
                cleanup(state)
            raise
    try:
        exercise(state, video)
    finally:
        if not args.keep:
            cleanup(state)


if __name__ == '__main__':
    try:
        main()
    except Exception as exc:
        print(f'FAIL: {exc}', file=sys.stderr)
        sys.exit(1)
