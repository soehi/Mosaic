# Mosaic 官网静态页

`website/` 是一套可独立托管的 Mosaic 落地页：Windows 任务工作台、Android 小组件、下载与校验信息、安装步骤和常见问题。页面没有构建步骤，也不依赖外部 CDN、远程字体或第三方脚本。

## 目录

- `index.html`：整页内容与语义结构。
- `assets/site.css`：品牌配色、响应式布局、深色主题与减弱动态适配。
- `assets/site.js`：导航折叠、主题切换、校验值复制与同源 Android 清单刷新。
- `assets/icon.svg`：站点图标与页内品牌标记。
- `assets/og.svg`：1200×630 社交预览图的可编辑源文件。
- `assets/og.png`：由 `og.svg` 同设计渲染的 `og:image` 位图，1200×630。
- `check-site.mjs`：零依赖校验脚本。

## 本地预览

在仓库根目录运行：

```bash
python -m http.server 4173 --directory website
```

然后打开 <http://localhost:4173/>。

也可以进入目录后运行 `python -m http.server 4173`。用 `file://` 直接打开时，页面会跳过同源清单请求，显示内置的 Android 版本与 SHA-256。

## 校验

```bash
node website/check-site.mjs
```

脚本会读取 HTML、CSS、JS、SVG 与 README，逐项核对文件、链接、版本号、响应式断点、深色主题、动态减弱、无障碍标记与 JS 语法。全程零依赖；失败时以非零状态退出。

## 独立托管

### Nginx

把 `website/` 的内容放到站点根目录，例如 `/srv/mosaic-website`：

```nginx
server {
    listen 80;
    server_name mosaic.example.com;
    root /srv/mosaic-website;
    index index.html;

    location / {
        try_files $uri $uri/ =404;
    }

    location /assets/ {
        add_header Cache-Control "public, max-age=604800";
    }
}
```

站点若与 Mosaic 服务端共用域名，可把同源清单转发给服务端，页面会用它刷新 Android 版本、文件名与 SHA-256：

```nginx
location = /device/release.json {
    proxy_pass http://127.0.0.1:8080;
    proxy_set_header Host $host;
}
```

### Caddy

```caddyfile
mosaic.example.com {
    root * /srv/mosaic-website
    file_server
}
```

与 Mosaic 服务端共用域名时，把 API 路径交给反代，其余仍由静态文件处理：

```caddyfile
mosaic.example.com {
    handle /device/* {
        reverse_proxy 127.0.0.1:8080
    }
    handle {
        root * /srv/mosaic-website
        file_server
    }
}
```

### 服务端 `/download` 子路径

若希望挂在现有 Mosaic 域名下的 `/download`，把 `website/` 内容放到服务器目录，并让 Nginx 以别名提供：

```nginx
location = /download {
    return 301 /download/;
}

location /download/ {
    alias /srv/mosaic-website/;
    index index.html;
}
```

页面内链接使用相对路径（`assets/site.css`、`assets/site.js`、`assets/icon.svg`），因此子路径托管无需改文件。社交预览使用绝对地址 `https://mosaic.bansonic.top/download/assets/og.png`，`og:url` 与 `canonical` 指向 `https://mosaic.bansonic.top/download`；若改挂到其他域名或路径，需要同步更新这三处绝对地址并重新生成预览位图。同源清单请求固定为根路径 `/device/release.json`，可在同一域名下继续由 Mosaic 服务端响应；若清单不存在、包名不匹配或请求失败，页面自动保留内置校验值，不会阻断下载。

Caddy 的等价写法：

```caddyfile
handle_path /download/* {
    root * /srv/mosaic-website
    file_server
}
```

## 版本与校验值的维护

页面内置桌面 `0.19.26` 与 Android `0.4.4` 的版本、文件名和 SHA-256，作为离线或服务端清单不可用时的回退值。新版本发布时：

1. 更新 `index.html` 中的桌面版本、MSI 文件名、大小、SHA-256 与 Release 链接。
2. 更新 Android 的静态版本、APK 文件名、大小、SHA-256、签名证书，以及页脚版本号。
3. 若服务端提供 `/device/release.json`，页面会按 `apk`、`sha256`、`certificateSha256` 自动覆盖 Android 的版本（从文件名解析）、文件名与校验值；桌面信息仍以页面静态值为准。
4. 运行 `node website/check-site.mjs`，确认版本与下载链接仍在。

同源清单的 `apk` 也可以包含路径；页面只取文件名显示，下载按钮始终指向服务端 `/device/mobile.apk`，因此服务端切换 APK 后无需重新发布页面。

## 设计说明

- 品牌色为奶油纸 `#fff8ee`、琥珀 `#ffca57` 与墨色 `#2b201c`；蓝色 `#5b8cff` 作为小面积辅助色，用于小组件、图标方块、焦点与 Android 端提示。
- 标题使用中文衬线回退栈，正文使用系统中文黑体；不加载任何远程字体。
- 桌面与手机界面均为 CSS/SVG 自绘示意，不使用截图或第三方样机素材。
- 首屏在 `1024px` 以上为双栏，`768–1023px` 收为单栏，`767px` 以下使用单列与折叠导航。
- 跟随系统深浅色，并提供可键盘操作的主题切换；所有交互目标不小于 44px。
- `prefers-reduced-motion` 下关闭入场动画与悬停位移；`forced-colors` 下保留系统边框与高亮。
- 下载区、手机配对页与 GitHub 仓库链接在首屏与页脚均可到达。

## 回滚

删除 `website/` 即可完整回滚本页。该目录之外没有构建配置、服务端路由、桌面端或 Android 端源码改动；静态页可独立发布或下线。

## 事实来源

页面内容取自已发布的 Mosaic 版本说明、README 与发布元数据：桌面 `0.19.26`、Android `0.4.4`，包括断流时的 30 秒状态标记补同步、本地 SQLite 存储、升级前备份、卸载保留数据、悬浮窗与速览行为，以及 Android 小组件默认 2 行 × 4 列。桌面安装包的 SHA-256 取自 GitHub Release 资产摘要；Android APK 与证书 SHA-256 取自 `deploy/release.json` 和对应版本说明。