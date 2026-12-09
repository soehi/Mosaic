# -*- coding: utf-8 -*-
"""生成 THIRD_PARTY_NOTICES.md。

数据来源：
- 各工程 packages.lock.json 的解析结果（NuGet 依赖与版本）；
- 本地 NuGet 包内 .nuspec 的 <license> / <licenseUrl>（许可证表达式）；
- mobile-android/gradle/libs.versions.toml（Android 依赖组与版本）。

发布流程（scripts/release_content_verify.py）在每次发布时调用本脚本重新生成，
因此依赖变更后不需要手工编辑文档。路径全部相对仓库根目录。
"""
import glob
import io
import json
import os
import re

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
NUGET = os.path.join(os.path.expanduser('~'), '.nuget', 'packages')
OUT = os.path.join(ROOT, 'THIRD_PARTY_NOTICES.md')

SKIP_DIRS = {'bin', 'obj', '.git', '.claude', 'artifacts', 'tmp', 'node_modules', '.graph'}
SELF_PREFIX = 'mosaic.'

# Android 依赖组的许可证几乎全是 Apache-2.0；JUnit 4 是 EPL-1.0。
ANDROID_LICENSE = {
    'junit': 'Eclipse Public License 1.0',
}
ANDROID_GROUP_NOTE = {
    'org.jetbrains.kotlinx': 'kotlinx-coroutines / kotlinx-serialization',
}

RUNTIME_ROWS = [
    ('.NET Runtime（Microsoft.NETCore.App）', '10.0.x', 'MIT',
     '自包含安装包内置；其第三方声明文本位于运行时包内 `THIRD-PARTY-NOTICES.TXT`'),
    ('Windows Desktop Runtime（Microsoft.WindowsDesktop.App，含 WPF）', '10.0.x', 'MIT',
     '自包含安装包内置；其第三方声明文本位于运行时包内 `THIRD-PARTY-NOTICES.TXT`'),
    ('SQLite（经 SQLitePCLRaw 打包为 e_sqlite3）', '3.53.4', 'Public Domain',
     '本地任务与设置数据库'),
    ('WiX Toolset（安装包构建，不随产物分发）', '4.0.6', 'Microsoft Reciprocal License (MS-RL)',
     '仅构建期使用'),
]


def rel(path):
    return os.path.relpath(path, ROOT).replace('\\', '/')


def lock_files():
    """自根目录向下遍历，遇到跳过目录就整枝剪掉，避免扫进 .claude / artifacts。"""
    found = []
    for current, dirs, files in os.walk(ROOT):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
        if 'packages.lock.json' in files:
            found.append(os.path.join(current, 'packages.lock.json'))
    return sorted(set(found))


def nuget_packages():
    packages = {}
    for path in lock_files():
        try:
            data = json.load(io.open(path, encoding='utf-8'))
        except Exception:
            continue
        for deps in (data.get('dependencies') or {}).values():
            for name, info in deps.items():
                if name.lower().startswith(SELF_PREFIX):
                    continue
                packages.setdefault(name, set()).add(str(info.get('resolved') or '?'))
    return packages


def package_license(name, version):
    folder = os.path.join(NUGET, name.lower(), version)
    if not os.path.isdir(folder):
        return ''
    for spec in glob.glob(os.path.join(folder, '*.nuspec')):
        text = io.open(spec, encoding='utf-8').read()
        match = re.search(r'<license[^>]*>([^<]*)</license>', text)
        if match:
            return match.group(1).strip()
        match = re.search(r'<licenseUrl>([^<]*)</licenseUrl>', text)
        if match:
            return match.group(1).strip()
    for candidate in ('LICENSE', 'LICENSE.txt', 'LICENSE.md', 'LICENSE.TXT'):
        if os.path.isfile(os.path.join(folder, candidate)):
            return 'see package LICENSE'
    return ''


def nuget_table():
    rows = []
    for name in sorted(nuget_packages(), key=str.lower):
        versions = sorted(nuget_packages()[name])
        license_name = package_license(name, versions[-1])
        rows.append('| `%s` | %s | %s |' % (name, ', '.join(versions), license_name or '见包内声明'))
    return rows


def android_groups():
    toml = os.path.join(ROOT, 'mobile-android', 'gradle', 'libs.versions.toml')
    if not os.path.isfile(toml):
        return []
    versions = {}
    groups = {}
    section = ''
    for raw in io.open(toml, encoding='utf-8'):
        line = raw.strip()
        if line.startswith('['):
            section = line
            continue
        if not line or line.startswith('#'):
            continue
        if section == '[versions]':
            match = re.match(r'^([\w.\-]+)\s*=\s*"([^"]+)"', line)
            if match:
                versions[match.group(1)] = match.group(2)
        elif section == '[libraries]':
            match = re.match(r'^([\w.\-]+)\s*=\s*\{\s*module\s*=\s*"([^"]+)"(.*)\}', line)
            if not match:
                continue
            module = match.group(2)
            attrs = match.group(3)
            group = module.split(':')[0]
            literal = re.search(r'version\s*=\s*"([^"]+)"', attrs)
            ref = re.search(r'version\.ref\s*=\s*"([^"]+)"', attrs)
            version = literal.group(1) if literal else versions.get(ref.group(1) if ref else '')
            if not version:
                # 无 version.ref 的条目由 Compose BOM 统一版本；其余回退到组名。
                version = versions.get('composeBom') if group.startswith('androidx.compose') else ''
            entry = groups.setdefault(group, {'versions': set(), 'modules': set()})
            entry['versions'].add(version or '由 BOM 统一')
            entry['modules'].add(module.split(':')[1])
    rows = []
    for group in sorted(groups):
        entry = groups[group]
        license_name = ANDROID_LICENSE.get(group, 'Apache-2.0')
        modules = sorted(entry['modules'])
        label = '%s:**（%d 个模块）' % (group, len(modules)) if len(modules) > 1 else '%s:%s' % (group, modules[0])
        rows.append('| `%s` | %s | %s |' % (label, ', '.join(sorted(entry['versions'])), license_name))
    return rows


def build():
    lines = []
    lines.append('# 第三方组件与许可证声明')
    lines.append('')
    lines.append('Mosaic 依据 [Apache License 2.0](LICENSE) 发布。本文档列出随产品分发、或用于构建与测试的第三方组件及其许可证。')
    lines.append('')
    lines.append('> 本文件由 `scripts/update_third_party_notices.py` 生成。发布流程会在每次发布时重新生成；'
                 '依赖变更后重跑该脚本即可，不要手工编辑本文件。')
    lines.append('')
    lines.append('## 随产品分发的运行时组件')
    lines.append('')
    lines.append('| 组件 | 版本 | 许可证 | 说明 |')
    lines.append('| --- | --- | --- | --- |')
    for name, version, license_name, note in RUNTIME_ROWS:
        lines.append('| %s | %s | %s | %s |' % (name, version, license_name, note))
    lines.append('')
    lines.append('- 随安装包分发的 .NET 运行时包含微软自己的第三方声明，完整文本在运行时包内的 '
                 '`THIRD-PARTY-NOTICES.TXT`。')
    lines.append('- SQLite 为 Public Domain（https://sqlite.org/copyright.html）。')
    lines.append('- WiX Toolset 仅用于构建安装包，不随 Mosaic 产物分发。')
    lines.append('')
    lines.append('## 桌面端与服务端 NuGet 依赖')
    lines.append('')
    lines.append('下表来自各工程 `packages.lock.json` 的解析结果，许可证取自包内 `.nuspec`。'
                 '测试工程依赖一并列出，便于完整审计。')
    lines.append('')
    lines.append('| 包 | 版本 | 许可证 |')
    lines.append('| --- | --- | --- |')
    lines.extend(nuget_table())
    lines.append('')
    lines.append('## Android 依赖')
    lines.append('')
    lines.append('下表来自 `mobile-android/gradle/libs.versions.toml`。')
    lines.append('')
    lines.append('| 组件组 | 版本 | 许可证 |')
    lines.append('| --- | --- | --- |')
    android_rows = android_groups()
    if android_rows:
        lines.extend(android_rows)
    else:
        lines.append('| — | — | — |')
    lines.append('')
    lines.append('Android 构建工具（Android Gradle Plugin 9.5.2、Kotlin 2.2.10、KSP 2.2.10-2.0.2）均为 Apache-2.0，'
                 '只在构建期使用，不随应用分发。')
    lines.append('')
    lines.append('## 许可证文本')
    lines.append('')
    lines.append('| 许可证 | 文本位置 |')
    lines.append('| --- | --- |')
    lines.append('| Apache License 2.0 | [LICENSE](LICENSE) |')
    lines.append('| MIT | 各组件包内 `LICENSE` / `licenseUrl`（多数为 https://licenses.nuget.org/MIT） |')
    lines.append('| EPL 1.0 | JUnit 4 包内 `LICENSE-junit.txt` |')
    lines.append('| MS-RL | WiX Toolset 安装目录内的许可证文件 |')
    lines.append('')
    text = '\n'.join(lines) + '\n'
    io.open(OUT, 'w', encoding='utf-8', newline='\n').write(text)
    return OUT


if __name__ == '__main__':
    path = build()
    print('Wrote %s' % rel(path))