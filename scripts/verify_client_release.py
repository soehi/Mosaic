# -*- coding: utf-8 -*-
"""Validate deploy/client-release.json against the versions actually shipped.

Desktop must equal Directory.Build.props <Version>; Android must equal
mobile-android/app/build.gradle.kts versionName/versionCode. Standard library
only; files are read as UTF-8 (BOM tolerated) so Windows hosts behave the same.
Exits non-zero on any mismatch, malformed manifest or unparsable source."""
import io, json, os, re, sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MANIFEST = os.path.join(ROOT, 'deploy', 'client-release.json')
PROPS = os.path.join(ROOT, 'Directory.Build.props')
GRADLE = os.path.join(ROOT, 'mobile-android', 'app', 'build.gradle.kts')
VERSION_RE = re.compile(r'^\d+\.\d+\.\d+$')


def fail(message):
    sys.exit('verify_client_release: ' + message)


def read_text(path):
    if not os.path.isfile(path):
        fail('missing file: ' + os.path.relpath(path, ROOT))
    with io.open(path, encoding='utf-8-sig') as handle:
        return handle.read()


def load_manifest():
    if not os.path.isfile(MANIFEST):
        fail('missing file: ' + os.path.relpath(MANIFEST, ROOT))
    try:
        with io.open(MANIFEST, encoding='utf-8-sig') as handle:
            return json.load(handle)
    except ValueError as error:
        fail('deploy/client-release.json is not valid JSON: %s' % error)


def section(manifest, name):
    value = manifest.get(name) if isinstance(manifest, dict) else None
    if not isinstance(value, dict):
        fail('manifest section "%s" must be an object' % name)
    return value


def check_version(label, value):
    if not isinstance(value, str) or not VERSION_RE.match(value):
        fail('%s must match major.minor.patch, got %r' % (label, value))
    return value


manifest = load_manifest()

desktop = section(manifest, 'desktop')
android = section(manifest, 'android')
desktop_version = check_version('desktop.version', desktop.get('version'))
android_version = check_version('android.version', android.get('version'))

version_code = android.get('versionCode')
if isinstance(version_code, bool) or not isinstance(version_code, int) or version_code <= 0:
    fail('android.versionCode must be a positive integer, got %r' % (version_code,))

props_version = re.search(r'<Version>\s*([^<]+?)\s*</Version>', read_text(PROPS))
if not props_version:
    fail('Directory.Build.props has no <Version> property')
if props_version.group(1) != desktop_version:
    fail('desktop.version %s does not match Directory.Build.props <Version> %s'
         % (desktop_version, props_version.group(1)))

gradle_text = read_text(GRADLE)
gradle_name = re.search(r'(?m)^\s*versionName\s*=\s*"([^"]+)"\s*$', gradle_text)
gradle_code = re.search(r'(?m)^\s*versionCode\s*=\s*(\d+)\s*$', gradle_text)
if not gradle_name or not gradle_code:
    fail('cannot parse versionName/versionCode from mobile-android/app/build.gradle.kts')
if gradle_name.group(1) != android_version:
    fail('android.version %s does not match build.gradle.kts versionName %s'
         % (android_version, gradle_name.group(1)))
if int(gradle_code.group(1)) != version_code:
    fail('android.versionCode %d does not match build.gradle.kts versionCode %s'
         % (version_code, gradle_code.group(1)))

print('client release manifest matches desktop %s and android %s (%d)'
      % (desktop_version, android_version, version_code))
