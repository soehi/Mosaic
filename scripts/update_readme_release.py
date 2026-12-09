# -*- coding: utf-8 -*-
"""发布时刷新 README.md。

由 scripts/release_content_verify.py 在每次发布时调用。做三件事：
1. 把「仓库版本 **X**：…」这段改成当前版本的发布要点；
2. 保证「**版本**」列表最上面有当前版本的发布说明链接；
3. 保证「许可与贡献」小节存在并指向 LICENSE / THIRD_PARTY_NOTICES / CONTRIBUTING。

不改动 README 的其他内容。路径相对仓库根目录。
"""
import io
import json
import os
import re

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
README = os.path.join(ROOT, 'README.md')
CONTENT = os.path.join(ROOT, 'build', 'release-content.json')
CATEGORIES = ['added', 'improved', 'fixed']

LICENSE_SECTION = """## 许可与贡献

- [Apache License 2.0](LICENSE)：本仓库的许可条款。
- [第三方组件与许可证声明](THIRD_PARTY_NOTICES.md)：随产品分发的运行时、桌面与服务端 NuGet 依赖、Android 依赖及其许可证。
- [贡献指南](CONTRIBUTING.md)：构建、测试、提交与发布流程。
"""


def read_version():
    props = io.open(os.path.join(ROOT, 'Directory.Build.props'), encoding='utf-8').read()
    match = re.search(r'<Version>([^<]+)</Version>', props)
    if not match:
        raise SystemExit('Directory.Build.props 缺少 <Version>')
    return match.group(1).split('+')[0]


def current_release(version):
    data = json.load(io.open(CONTENT, encoding='utf-8'))
    for release in data['releases']:
        if release['version'] == version:
            return release
    raise SystemExit('release-content.json 缺少版本 %s 的发布条目' % version)


def summary(release):
    items = []
    for category in CATEGORIES:
        items.extend(release.get(category) or [])
    if not items:
        return '本版为维护发布，产品行为与上一版一致。'
    # 条目自带句末标点；统一去掉再按分号拼接，避免出现「。；」或「。。」。
    cleaned = [item.strip().rstrip('。；;，,') for item in items]
    head = '；'.join(cleaned[:2])
    if len(cleaned) > 2:
        head += ' 等 %d 项变更' % len(cleaned)
    return head + '。'


def replace_version_line(text, version, release_summary):
    body = release_summary.rstrip('。')
    line = '仓库版本 **%s**：%s。应用内「更新简要」会列出这些变化。' % (version, body)
    pattern = re.compile(r'^仓库版本 \*\*.*?\*\*：.*$', re.M)
    if pattern.search(text):
        return pattern.sub(line, text, count=1)
    # 缺这一行时插在标题下第一段之前。
    return re.sub(r'(^# Mosaic\n\n)', r'\1' + line + '\n\n', text, count=1, flags=re.M)


def ensure_version_link(text, version):
    bullet = '- [%s 发布说明](docs/releases/v%s.md)' % (version, version)
    if bullet in text:
        return text
    marker = '**版本**\n\n'
    if marker in text:
        return text.replace(marker, marker + bullet + '\n', 1)
    # 无版本列表时在「历史变更记录」之前补一段。
    fallback = '- [历史变更记录](docs/releases/changelog.md)'
    if fallback in text:
        return text.replace(fallback, '**版本**\n\n' + bullet + '\n\n' + fallback, 1)
    return text


def ensure_license_section(text):
    if '## 许可与贡献' in text:
        return text
    return text.rstrip('\n') + '\n\n---\n\n' + LICENSE_SECTION


def update():
    version = read_version()
    release = current_release(version)
    text = io.open(README, encoding='utf-8').read()
    text = replace_version_line(text, version, summary(release))
    text = ensure_version_link(text, version)
    text = ensure_license_section(text)
    with io.open(README, 'w', encoding='utf-8', newline='\r\n') as handle:
        handle.write(text)
    return version


if __name__ == '__main__':
    print('README updated for %s' % update())