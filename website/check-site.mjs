#!/usr/bin/env node
/**
 * Zero-dependency checks for the Mosaic landing page.
 * Usage: node website/check-site.mjs
 */
import { existsSync, readFileSync, statSync } from "node:fs";
import { spawnSync } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.dirname(fileURLToPath(import.meta.url));
const results = [];
const cache = new Map();

function pass(name, detail = "") {
  results.push({ ok: true, name, detail });
}

function fail(name, detail = "") {
  results.push({ ok: false, name, detail });
}

function check(name, fn) {
  try {
    const detail = fn();
    pass(name, detail || "");
  } catch (error) {
    fail(name, error && error.message ? error.message : String(error));
  }
}

function assert(condition, message) {
  if (!condition) throw new Error(message);
}

function read(relativePath) {
  const absolute = path.join(root, relativePath);
  if (!cache.has(absolute)) cache.set(absolute, readFileSync(absolute, "utf8"));
  return cache.get(absolute);
}

function readOrNull(relativePath) {
  try {
    return read(relativePath);
  } catch (_) {
    return null;
  }
}

function readJsonOrNull(relativePath) {
  try {
    return JSON.parse(readFileSync(path.join(root, relativePath), "utf8"));
  } catch (_) {
    return null;
  }
}

function sizeLabel(bytes) {
  return bytes >= 1024
    ? `${(bytes / 1024).toFixed(1)} KiB`
    : `${bytes} B`;
}

function attrValues(source, name) {
  const pattern = new RegExp(
    String.raw`\b${name}\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'>]+))`,
    "gi"
  );
  const values = [];
  let match;
  while ((match = pattern.exec(source)) !== null) {
    values.push(match[1] ?? match[2] ?? match[3] ?? "");
  }
  return values;
}

function tags(source, name) {
  const pattern = new RegExp(String.raw`<${name}\b[^>]*>`, "gi");
  return source.match(pattern) || [];
}

function elementsWithAttr(source, name) {
  const pattern = new RegExp(String.raw`<[a-z][^>]*\b${name}\b[^>]*>`, "gi");
  return source.match(pattern) || [];
}

function metaContent(source, key, byName = false) {
  const metas = tags(source, "meta").filter((tag) =>
    (attrValues(tag, byName ? "name" : "property")[0] || "") === key
  );
  return attrValues(metas[0] || "", "content")[0] || "";
}

function textById(source, id) {
  const pattern = new RegExp(
    String.raw`<[a-z][^>]*\bid="${id}"[^>]*>([\s\S]*?)<\/[a-z]+>`,
    "i"
  );
  const match = source.match(pattern);
  return match ? visibleText(match[1]).trim() : "";
}

function textByAttr(source, name) {
  const pattern = new RegExp(
    String.raw`<[a-z][^>]*\b${name}\b[^>]*>([\s\S]*?)<\/[a-z]+>`,
    "i"
  );
  const match = source.match(pattern);
  return match ? visibleText(match[1]).trim() : "";
}

function contrastRatio(foreground, background) {
  const luminance = (hex) => {
    const channels = [1, 3, 5]
      .map((index) => parseInt(hex.slice(index, index + 2), 16) / 255)
      .map((value) =>
        value <= 0.03928
          ? value / 12.92
          : Math.pow((value + 0.055) / 1.055, 2.4)
      );
    return 0.2126 * channels[0] + 0.7152 * channels[1] + 0.0722 * channels[2];
  };
  const a = luminance(foreground);
  const b = luminance(background);
  return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
}

function anchorsWithContent(source) {
  const pattern = /<a\b[^>]*>[\s\S]*?<\/a>/gi;
  return source.match(pattern) || [];
}

function visibleText(html) {
  return html
    .replace(/<script\b[\s\S]*?<\/script>/gi, " ")
    .replace(/<style\b[\s\S]*?<\/style>/gi, " ")
    .replace(/<[^>]+>/g, " ")
    .replace(/&(?:[a-z]+|#\d+);/gi, " ")
    .replace(/\s+/g, " ");
}

function isExternal(value) {
  return /^(?:https?:)?\/\//i.test(value.trim());
}

function includesAll(source, values, label) {
  const missing = values.filter((value) => !source.includes(value));
  assert(missing.length === 0, `${label}缺少：${missing.join("、")}`);
  return `${values.length} 项`;
}

const requiredFiles = [
  "index.html",
  "assets/site.css",
  "assets/site.js",
  "assets/icon.svg",
  "assets/og.svg",
  "assets/og.png",
  "README.md",
  "check-site.mjs"
];

for (const file of requiredFiles) {
  check(`文件存在且非空：${file}`, () => {
    const absolute = path.join(root, file);
    assert(existsSync(absolute), "文件不存在");
    const info = statSync(absolute);
    assert(info.isFile(), "不是普通文件");
    assert(info.size > 0, "文件为空");
    return sizeLabel(info.size);
  });
}

const html = readOrNull("index.html") ?? "";
const css = readOrNull("assets/site.css") ?? "";
const js = readOrNull("assets/site.js") ?? "";
const icon = readOrNull("assets/icon.svg") ?? "";
const og = readOrNull("assets/og.svg") ?? "";
const readme = readOrNull("README.md") ?? "";
const text = visibleText(html);

check("HTML 只引用本地 assets", () => {
  const sources = attrValues(html, "src");
  assert(sources.length > 0, "没有找到任何 src 引用");
  const remoteSources = sources.filter(isExternal);
  assert(remoteSources.length === 0, `发现远程 src：${remoteSources.join("、")}`);

  const scriptTags = tags(html, "script");
  for (const tag of scriptTags) {
    const src = attrValues(tag, "src")[0] || "";
    assert(src.startsWith("assets/"), `脚本不是本地 assets：${tag}`);
  }

  const stylesheetTags = tags(html, "link").filter((tag) =>
    /rel\s*=\s*["']stylesheet["']/i.test(tag)
  );
  assert(stylesheetTags.length === 1, "应只有一个本地样式表 link");
  const stylesheetHref = attrValues(stylesheetTags[0], "href")[0] || "";
  assert(stylesheetHref === "assets/site.css", "样式表路径不是 assets/site.css");

  const iconHref = attrValues(html, "href").find((href) =>
    href === "assets/icon.svg"
  );
  assert(iconHref, "缺少本地 favicon 引用");

  return `${sources.length} 个 src，全部本地`;
});

check("CSS 不加载远程资源", () => {
  assert(!/@import\b/i.test(css), "CSS 含有 @import");
  const remoteUrls = (css.match(/url\(\s*["']?(?:https?:)?\/\//gi) || []);
  assert(remoteUrls.length === 0, "CSS 含有远程 url()");
  assert(!/@font-face\b/i.test(css), "CSS 不应嵌入或远程加载字体");
  return "无 @import、无远程 url()、无 @font-face";
});

check("HTML 不依赖第三方脚本或样式", () => {
  const dependencyLinks = tags(html, "link").filter((tag) =>
    !/\brel="canonical"/.test(tag)
  );
  const tagsWithRemote = [...tags(html, "script"), ...dependencyLinks]
    .filter((tag) => /(?:src|href)\s*=\s*["'](?:https?:)?\/\//i.test(tag));
  assert(tagsWithRemote.length === 0, `发现远程脚本/样式标签：${tagsWithRemote.join("、")}`);
  assert(!/<iframe\b/i.test(html), "页面不应嵌入 iframe");
  return "脚本与样式全部本地；canonical 仅为元数据";
});

check("版本号同时出现在可见内容中", () => {
  assert(text.includes("0.19.26"), "可见文本缺少桌面版本 0.19.26");
  assert(text.includes("0.4.4"), "可见文本缺少 Android 版本 0.4.4");
  return "0.19.26 / 0.4.4";
});

check("下载、配对与仓库链接完整", () => {
  const expected = [
    "https://github.com/soehi/Mosaic/releases/latest",
    "https://mosaic.bansonic.top/device/mobile.apk",
    "https://mosaic.bansonic.top/device/mobile",
    "https://github.com/soehi/Mosaic"
  ];
  for (const url of expected) {
    const anchors = anchorsWithContent(html).filter((anchor) =>
      (attrValues(anchor, "href")[0] || "") === url
    );
    assert(anchors.length > 0, `缺少链接：${url}`);
    for (const anchor of anchors) {
      const label = visibleText(anchor).trim();
      assert(label.length > 0, `链接没有可读文本：${url}`);
    }
  }
  return `${expected.length} 个目标链接`;
});

check("校验值与安装包文件名已写入", () => {
  return includesAll(
    html,
    [
      "Mosaic-0.19.26-win-x64.msi",
      "mosaic-mobile-0.4.4-release.apk",
      "app.mosaic.tasks",
      "7DB5A1AB36B290EDC6921B4535F381984F2B9093BCB77F3E144616E65F366FB0",
      "07FE008AA4ED8DF40271684F5EA331804E11D81F899C8DDD37D6AC7429B05AED",
      "33486EFAAC7543EA5DF61F958DAA895FBF7489F6337ADC9B39BB9FA43B3DD601"
    ],
    "版本与校验信息"
  );
});

check("校验值格式与 deploy/release.json 一致", () => {
  const winSha = textById(html, "win-sha");
  const androidSha = textById(html, "android-sha");
  const androidCert = textById(html, "android-cert");
  const apkName = textByAttr(html, "data-android-file");

  assert(/^[0-9A-F]{64}$/.test(winSha), "Windows SHA-256 必须为 64 位大写十六进制");
  assert(/^[0-9A-F]{64}$/.test(androidSha), "Android SHA-256 必须为 64 位大写十六进制");
  assert(/^[0-9A-F]{64}$/.test(androidCert), "Android 证书 SHA-256 必须为 64 位大写十六进制");

  const deploy = readJsonOrNull("../deploy/release.json");
  assert(deploy && typeof deploy === "object", "无法读取 ../deploy/release.json");
  assert(deploy.package === "app.mosaic.tasks", "deploy/release.json 包名不是 app.mosaic.tasks");

  const deploySha = String(deploy.sha256 || "").toUpperCase();
  const deployCert = String(deploy.certificateSha256 || "").toUpperCase();
  assert(/^[0-9A-F]{64}$/.test(deploySha), "deploy/release.json sha256 格式错误");
  assert(/^[0-9A-F]{64}$/.test(deployCert), "deploy/release.json certificateSha256 格式错误");
  assert(deploySha === androidSha, "页面 Android SHA-256 与 deploy/release.json 不一致");
  assert(deployCert === androidCert, "页面 Android 证书 SHA-256 与 deploy/release.json 不一致");
  assert(
    String(deploy.apk || "").toLowerCase() === apkName.toLowerCase(),
    "页面 Android APK 文件名与 deploy/release.json 不一致"
  );

  return "3 个页面摘要 + deploy/release.json 交叉一致";
});

check("社交预览与 canonical 元数据", () => {
  const image = "https://mosaic.bansonic.top/download/assets/og.png";
  const url = "https://mosaic.bansonic.top/download";
  assert(metaContent(html, "og:image") === image, "og:image 不是约定 PNG 绝对地址");
  assert(metaContent(html, "og:image:type") === "image/png", "og:image:type 不是 image/png");
  assert(metaContent(html, "og:image:width") === "1200", "og:image:width 不是 1200");
  assert(metaContent(html, "og:image:height") === "630", "og:image:height 不是 630");
  assert(metaContent(html, "og:url") === url, "og:url 不是 /download 绝对地址");
  assert(metaContent(html, "og:site_name") === "Mosaic", "og:site_name 不是 Mosaic");
  assert(
    metaContent(html, "twitter:card", true) === "summary_large_image",
    "twitter:card 不是 summary_large_image"
  );

  const canonical = tags(html, "link").filter((tag) =>
    /\brel="canonical"/.test(tag)
  );
  assert(canonical.length === 1, "canonical 链接应恰好一个");
  assert((attrValues(canonical[0], "href")[0] || "") === url, "canonical 不是 /download 绝对地址");

  const themeMetas = tags(html, "meta").filter((tag) =>
    /\bname="theme-color"/.test(tag)
  );
  assert(
    themeMetas.some((tag) =>
      /media="\(prefers-color-scheme: dark\)"/.test(tag) &&
      /content="#171310"/.test(tag)
    ),
    "theme-color 缺少深色媒体查询"
  );

  return "og:image PNG、og:url、site_name、twitter card、canonical、深色 theme-color";
});

check("OG PNG 为 1200×630", () => {
  const pngPath = path.join(root, "assets/og.png");
  assert(existsSync(pngPath), "assets/og.png 不存在");
  let png;
  try {
    png = readFileSync(pngPath);
  } catch (_) {
    throw new Error("assets/og.png 无法读取");
  }
  const signature = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
  assert(png.length > 1000, "og.png 文件过小");
  assert(png.subarray(0, 8).equals(signature), "og.png 不是 PNG");
  const width = png.readUInt32BE(16);
  const height = png.readUInt32BE(20);
  assert(width === 1200 && height === 630, `og.png 尺寸为 ${width}×${height}`);
  return `${width}×${height}，${sizeLabel(png.length)}`;
});

check("Android 静态回退值可用于无 JS 场景", () => {
  const versionFallbacks = elementsWithAttr(html, "data-android-version");
  assert(versionFallbacks.length >= 1, "缺少 data-android-version 回退节点");
  const versionPattern = new RegExp(
    String.raw`<span[^>]*data-android-version[^>]*>\s*0\.4\.4\s*</span>`
  );
  assert(versionPattern.test(html), "data-android-version 回退值不是 0.4.4");
  assert(
    /data-android-file[^>]*>\s*mosaic-mobile-0\.4\.4-release\.apk\s*</.test(html),
    "Android 文件名回退值缺失"
  );
  assert(
    /data-android-sha[^>]*>\s*07FE008AA4ED8DF40271684F5EA331804E11D81F899C8DDD37D6AC7429B05AED\s*</.test(html),
    "Android SHA-256 回退值缺失"
  );
  return `${versionFallbacks.length} 个版本节点，无 JS 时仍完整`;
});

check("校验值复制按钮指向存在的目标", () => {
  const targets = attrValues(html, "data-copy");
  assert(targets.length >= 3, "复制按钮少于 3 个");
  const ids = new Set(attrValues(html, "id"));
  for (const target of targets) {
    assert(ids.has(target), `data-copy 指向不存在的 id：${target}`);
  }
  const copyButtons = tags(html, "button").filter((tag) =>
    /\bdata-copy=/.test(tag)
  );
  for (const button of copyButtons) {
    assert(/aria-label\s*=/.test(button), "复制按钮缺少 aria-label");
  }
  return `${targets.length} 个可复制目标`;
});

check("HTML 基础语义与文档元数据", () => {
  assert(/^<!doctype html>/i.test(html.trim()), "缺少 HTML5 doctype");
  assert(/<html\b[^>]*lang="zh-CN"/i.test(html), '缺少 lang="zh-CN"');
  assert(/<meta\b[^>]*charset="utf-8"/i.test(html), "缺少 UTF-8 charset");
  assert(/<meta\b[^>]*name="viewport"/i.test(html), "缺少 viewport");
  assert(/<title>[^<]+<\/title>/i.test(html), "缺少非空 title");
  assert(/<meta\b[^>]*name="description"[^>]*content="[^"]+"/i.test(html), "缺少 description");
  assert(/<meta\b[^>]*property="og:title"/i.test(html), "缺少 og:title");
  assert(/<meta\b[^>]*property="og:description"/i.test(html), "缺少 og:description");
  assert(/<meta\b[^>]*property="og:image"/i.test(html), "缺少 og:image");
  return "doctype、lang、viewport、标题、描述与 OG 标签";
});

check("主地标与标题层级", () => {
  assert(tags(html, "header").length >= 1, "缺少 header");
  assert(tags(html, "nav").length >= 1, "缺少 nav");
  assert(tags(html, "main").length === 1, "main 应恰好一个");
  assert(tags(html, "footer").length === 1, "footer 应恰好一个");
  assert(tags(html, "h1").length === 1, "h1 应恰好一个");
  assert(/<main\b[^>]*id="main"/i.test(html), 'main 缺少 id="main"');
  assert(/class="skip-link"[^>]*href="#main"/i.test(html), "缺少跳转正文的 skip link");
  return "header/nav/main/footer + 单个 h1 + skip link";
});

check("内部锚点均有目标", () => {
  const ids = new Set(attrValues(html, "id"));
  const internal = attrValues(html, "href").filter((href) =>
    href.startsWith("#")
  );
  const missing = internal.filter((anchorRef) => !ids.has(anchorRef.slice(1)));
  assert(missing.length === 0, `锚点无目标：${missing.join("、")}`);
  return `${internal.length} 个锚点`;
});

check("页面无重复 id", () => {
  const ids = attrValues(html, "id");
  const seen = new Set();
  const duplicates = [];
  for (const id of ids) {
    if (seen.has(id)) duplicates.push(id);
    seen.add(id);
  }
  assert(duplicates.length === 0, `重复 id：${[...new Set(duplicates)].join("、")}`);
  return `${ids.length} 个唯一 id`;
});

check("图片有 alt，交互状态有 ARIA", () => {
  const imgTags = tags(html, "img");
  for (const tag of imgTags) assert(/\balt\s*=/.test(tag), `图片缺少 alt：${tag}`);
  assert(/id="site-menu"/.test(html), "缺少 #site-menu");
  assert(/aria-controls="site-menu"/.test(html), "导航按钮缺少 aria-controls");
  assert(/aria-expanded="false"/.test(html), "导航按钮缺少 aria-expanded 初始值");
  assert(/data-nav-toggle/.test(html), "缺少导航折叠按钮");
  const themeButton = tags(html, "button").find((tag) =>
    /\bdata-theme-toggle\b/.test(tag)
  );
  assert(themeButton, "缺少主题切换按钮");
  assert(/aria-pressed="false"/.test(themeButton), "主题按钮缺少 aria-pressed");
  assert(/data-copy-status[^>]*aria-live="polite"/.test(html), "复制状态缺少 aria-live");
  assert(attrValues(html, "aria-label").length >= 2, "ARIA 标签不足");
  return `${imgTags.length} 个 img、导航/主题/复制状态齐备`;
});

check("原生 FAQ 披露控件", () => {
  const detailsCount = tags(html, "details").length;
  const summaryCount = tags(html, "summary").length;
  assert(detailsCount >= 6, `details 少于 6 个（当前 ${detailsCount}）`);
  assert(detailsCount === summaryCount, "details 与 summary 数量不一致");
  assert(tags(html, "section").length >= 7, "内容分区不足");
  return `${detailsCount} 组 details/summary，${tags(html, "section").length} 个 section`;
});

check("CSS 响应式断点覆盖 1024 / 768", () => {
  assert(css.includes("@media (min-width: 1024px)"), "缺少 1024px 双栏断点");
  assert(css.includes("@media (max-width: 1023px)"), "缺少 1023px 单栏断点");
  assert(css.includes("@media (max-width: 767px)"), "缺少 767px 手机断点");
  return "1024px 以上双栏，1023px 以下单栏，767px 以下折叠";
});

check("CSS 深色、减弱动态与焦点样式", () => {
  assert(css.includes("@media (prefers-color-scheme: dark)"), "缺少系统深色主题");
  assert(/\[data-theme="dark"\]/.test(css), "缺少手动深色主题作用域");
  assert(css.includes("@media (prefers-reduced-motion: reduce)"), "缺少减弱动态适配");
  assert(css.includes(":focus-visible"), "缺少 focus-visible");
  assert(css.includes("@media (forced-colors: active)"), "缺少高对比强制颜色适配");
  return "系统/手动深色、reduced motion、focus-visible、forced-colors";
});

check("CSS 触控目标不小于 44px", () => {
  const fortyFourHeights = (css.match(/min-height:\s*44px/g) || []).length;
  const fortyFourWidths = (css.match(/min-width:\s*44px/g) || []).length;
  const fixedSquares = (css.match(/width:\s*44px;\s*\n\s*height:\s*44px/g) || []).length;
  assert(fortyFourHeights > 0, "没有 min-height: 44px");
  assert(fortyFourWidths > 0 || fixedSquares > 0, "没有 44px 宽的交互目标");
  assert(/\.copy-button\s*\{[^}]*min-height:\s*44px/s.test(css), "复制按钮没有 44px 高度");
  return `${fortyFourHeights} 处高度、${fortyFourWidths + fixedSquares} 处宽度`;
});

check("CSS 使用本地系统字体栈", () => {
  assert(css.includes("--font-body:"), "缺少正文字体变量");
  assert(css.includes("--font-display:"), "缺少标题字体变量");
  assert(css.includes("Microsoft YaHei"), "正文字体栈缺少中文回退");
  assert(css.includes("SimSun"), "标题字体栈缺少中文衬线回退");
  return "系统中文黑体 + 衬线回退";
});

check("浅色完成态文本对比度 ≥ 4.5:1", () => {
  const match = css.match(
    /\.task\.is-done \.task-copy b\s*\{[^{}]*color:\s*(#[0-9a-f]{6})/i
  );
  assert(match, "缺少 .task.is-done .task-copy b 的颜色定义");
  const ratio = contrastRatio(match[1].toUpperCase(), "#fff8ee");
  assert(ratio >= 4.5, `完成态对比度 ${ratio.toFixed(2)}:1，低于 4.5:1`);
  return `${ratio.toFixed(2)}:1`;
});

check("JavaScript 语法可解析", () => {
  const result = spawnSync(process.execPath, ["--check", path.join(root, "assets/site.js")], {
    encoding: "utf8"
  });
  assert(
    result.status === 0,
    `node --check 失败：${(result.stderr || result.stdout || "").trim()}`
  );
  return `${process.execPath} --check 通过`;
});

check("JavaScript 无外部依赖与远程请求", () => {
  assert(!/^\s*(?:import|export)\b/m.test(js), "存在 ESM import/export 依赖");
  assert(!/\brequire\s*\(/.test(js), "存在 require() 依赖");
  assert(!/\beval\s*\(|new\s+Function\s*\(/.test(js), "存在动态执行");
  assert(!/fetch\s*\(\s*["'`]https?:/i.test(js), "存在远程 fetch");
  assert(js.includes('fetch("/device/release.json"'), "缺少同源清单请求");
  assert(js.includes('window.location.protocol === "file:"'), "缺少 file:// 保护");
  assert(js.includes('typeof data.package === "string"'), "缺少清单 package 字段读取");
  assert(js.includes('manifestPackage !== "app.mosaic.tasks"'), "清单未校验 package 必须为 app.mosaic.tasks");
  assert(js.includes("AbortController"), "缺少请求超时中止");
  assert(js.includes("navigator.clipboard"), "缺少 Clipboard API");
  assert(js.includes("execCommand"), "缺少复制降级路径");
  assert(js.includes("localStorage"), "缺少主题持久化");
  assert(!/\binnerHTML\b/.test(js), "清单数据不应写入 innerHTML");
  return "无依赖、同源请求、超时与复制回退";
});

check("SVG 图标与社交预览图", () => {
  for (const [name, source] of [["icon.svg", icon], ["og.svg", og]]) {
    assert(/^\s*<svg\b/i.test(source), `${name} 不是 SVG`);
    assert(/viewBox=/i.test(source), `${name} 缺少 viewBox`);
    assert(!/<script\b/i.test(source), `${name} 含脚本`);
    assert(!/<image\b/i.test(source), `${name} 引用了位图`);
    assert(!/(?:href|src)\s*=\s*["'](?:https?:)?\/\//i.test(source.replace(/xmlns="http:\/\/www\.w3\.org\/2000\/svg"/, "")), `${name} 含远程引用`);
  }
  assert(icon.includes('fill="#ffca57"'), "icon 未使用品牌琥珀色");
  assert(og.includes("1200") && og.includes("630"), "og 缺少 1200×630 画布");
  return "本地 SVG，1200×630 OG，无脚本与远程图片";
});

check("README 覆盖预览、托管、/download 与回滚", () => {
  includesAll(
    readme,
    [
      "python -m http.server 4173 --directory website",
      "node website/check-site.mjs",
      "独立托管",
      "Nginx",
      "Caddy",
      "/download",
      "/device/release.json",
      "回滚"
    ],
    "README "
  );
  return "预览、两种托管、/download、清单回退、回滚";
});

check("README 说明回滚不触碰其他模块", () => {
  assert(
    /删除\s*`website\/`|删除\s*website\//i.test(readme),
    "README 未说明删除 website/ 回滚"
  );
  assert(
    /没有构建配置、服务端路由、桌面端或 Android 端源码改动/.test(readme),
    "README 未声明零外部改动"
  );
  return "删除 website/ 即回滚，无构建依赖";
});

const passed = results.filter((result) => result.ok).length;
const failed = results.length - passed;
const width = Math.max(...results.map((result) => result.name.length));

for (const result of results) {
  const label = result.ok ? "PASS" : "FAIL";
  const suffix = result.detail ? `  ${result.detail}` : "";
  console.log(`${label}  ${result.name.padEnd(width)}${suffix}`);
}

if (failed > 0) {
  console.log(`\nsite-checks: ${passed} passed, ${failed} failed`);
  process.exitCode = 1;
} else {
  console.log(`\nsite-checks: ${passed} passed, ${failed} failed`);
}