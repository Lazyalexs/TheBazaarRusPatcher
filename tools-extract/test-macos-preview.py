"""Exercise the macOS preview against disposable synthetic caches only."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import zipfile

assert sys.platform == 'darwin', 'This integration test must run on macOS.'
binary = Path(sys.argv[1]).resolve(strict=True)
root = Path(__file__).resolve().parent.parent
patch = json.loads((root / 'Patch/translation-patch.json').read_text(encoding='utf-8'))['translations']
key = '39856059637695f4e47c8866777e5396'
english = 'When you sell this, make your leftmost item Tiny'
marker = 'a8166ff410a2ea23fc4638faffbb7a4c'
new_en = 'Reach 100 Rage to become Enraged, removing Slow and Freeze from your items'
new_ru = json.loads((root / 'Patch/gamedata-tooltips.json').read_text(encoding='utf-8'))['Rage']['Keyword']


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def run(args, env):
    p = subprocess.run([str(binary), *args], env=env, capture_output=True, text=True, encoding='utf-8', timeout=120)
    if p.returncode or 'ОШИБКА:' in p.stdout:
        raise AssertionError((p.returncode, p.stdout, p.stderr))
    return p.stdout


def make_cache(path):
    path.mkdir(parents=True)
    dbfile = path / 'GameData.db'
    db = sqlite3.connect(dbfile)
    try:
        db.execute('CREATE TABLE cards (Id TEXT PRIMARY KEY, Data BLOB)')
        db.execute('INSERT INTO cards VALUES (?, ?)', ('1', json.dumps({'Localization': {
            'Title': {'Key': key, 'Text': english}, 'Other': {'Key': marker, 'Text': 'marker'}}}).encode()))
        db.execute('CREATE TABLE tooltips (Id TEXT PRIMARY KEY, Data BLOB)')
        db.execute('INSERT INTO tooltips VALUES (?, ?)', ('1', json.dumps({'Rage': {'Tag': 'Rage', 'Keyword': new_en}}).encode()))
        db.commit()
    finally:
        db.close()
    with zipfile.ZipFile(path / 'GameData.db.zip', 'w', compression=zipfile.ZIP_DEFLATED) as z:
        z.write(dbfile, 'GameData.db')
        z.writestr('extra.txt', 'keep')
    (path / 'manifest.json').write_text('{"Entries":{"GameData":{"ETag":"server-etag"}}}', encoding='utf-8')
    (path / 'maintenance.json').write_text('{"status":{"locales":[{"id":"en-US","displayName":"English"}]}}', encoding='utf-8')
    (path / 'translations').mkdir()
    (path / 'translations/fr-FR.bytes').write_bytes(b'other language remains untouched')


def inspect_db(path):
    db = sqlite3.connect(path)
    try:
        card = json.loads(db.execute('SELECT Data FROM cards').fetchone()[0])
        tips = json.loads(db.execute('SELECT Data FROM tooltips').fetchone()[0])
        assert card['Localization']['Title']['Text'] == patch[key]
        assert tips['Rage']['Keyword'] == new_ru
        assert db.execute('PRAGMA quick_check').fetchone()[0] == 'ok'
    finally:
        db.close()


with tempfile.TemporaryDirectory(prefix='bazaar-mac-test-') as folder:
    work = Path(folder).resolve()
    fake_home = work / 'home'
    fake_home.mkdir()
    env = os.environ.copy()
    env['HOME'] = str(fake_home)
    env['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    cache = fake_home / 'Library/Application Support/Tempo Storm/The Bazaar/prod/cache'
    make_cache(cache)
    files = ['GameData.db', 'GameData.db.zip', 'manifest.json', 'maintenance.json', 'translations/fr-FR.bytes']
    before = {name: sha(cache / name) for name in files}
    result = run(['--paths'], env)
    assert str(cache) in result and 'найдено' in result, result
    ui = subprocess.run([str(binary)], input=f'6\n{cache}\n\n3\n\n0\n', env=env,
                        capture_output=True, text=True, encoding='utf-8', timeout=120)
    assert ui.returncode == 0 and 'Выбран кэш:' in ui.stdout and str(cache) in ui.stdout, ui.stdout
    run(['--check', '--cache-path', str(cache)], env)
    assert before == {name: sha(cache / name) for name in files}
    assert not (cache / 'translations/ru-RU.bytes').exists()
    run(['--install', '--yes', '--cache-path', str(cache)], env)
    inspect_db(cache / 'GameData.db')
    assert sha(cache / 'manifest.json') == before['manifest.json']
    assert sha(cache / 'translations/fr-FR.bytes') == before['translations/fr-FR.bytes']
    assert (cache / 'translations/ru-RU.bytes').exists()
    with zipfile.ZipFile(cache / 'GameData.db.zip') as z:
        assert z.testzip() is None and z.read('extra.txt') == b'keep'
        extracted = work / 'extracted.db'
        extracted.write_bytes(z.read('GameData.db'))
    inspect_db(extracted)
    run(['--restore', '--yes', '--cache-path', str(cache)], env)
    assert before == {name: sha(cache / name) for name in files}
    assert not (cache / 'translations/ru-RU.bytes').exists()
    print('PASS: auto-discovery, dry-run, install, ZIP, locale isolation and restore', flush=True)

    changed_cache = work / 'changed-cache'
    make_cache(changed_cache)
    run(['--install', '--yes', '--cache-path', str(changed_cache)], env)
    created = changed_cache / 'translations/ru-RU.bytes'
    with created.open('ab') as f:
        f.write(b'changed after installation')
    changed_hash = sha(created)
    result = run(['--restore', '--yes', '--cache-path', str(changed_cache)], env)
    assert created.exists() and sha(created) == changed_hash and 'сохранена' in result
    print('PASS: restore preserves a translation database modified after installation', flush=True)

    second = fake_home / 'Library/Application Support/com.TempoStorm.TheBazaar/prod/cache'
    make_cache(second)
    result = run(['--install', '--yes'], env)
    assert 'несколько игровых кэшей' in result and before['GameData.db'] == sha(cache / 'GameData.db')
    result = run(['--restore', '--yes'], env)
    assert 'несколько игровых кэшей' in result and before['GameData.db'] == sha(cache / 'GameData.db')
    print('PASS: ambiguous automatic discovery does not install', flush=True)

    broken = work / 'broken-cache'
    make_cache(broken)
    (broken / 'GameData.db.zip').write_bytes(b'invalid ZIP')
    initial = sha(broken / 'GameData.db')
    result = subprocess.run([str(binary), '--install', '--yes', '--cache-path', str(broken)], env=env,
                            capture_output=True, text=True, encoding='utf-8', timeout=120)
    assert 'ОШИБКА:' in result.stdout and sha(broken / 'GameData.db') == initial
    assert not (broken / 'translations/ru-RU.bytes').exists()
    print('PASS: corrupt archive is rejected before modifying the cache', flush=True)
