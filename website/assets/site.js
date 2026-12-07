(() => {
  "use strict";

  const root = document.documentElement;
  root.classList.add("js");

  const nav = document.querySelector("[data-nav]");
  const navToggle = document.querySelector("[data-nav-toggle]");
  const menu = document.getElementById("site-menu");

  function navIsOpen() {
    return Boolean(nav && nav.classList.contains("nav-open"));
  }

  function setNav(open, returnFocus) {
    if (!nav || !navToggle) return;
    nav.classList.toggle("nav-open", open);
    navToggle.setAttribute("aria-expanded", String(open));
    const label = navToggle.querySelector(".sr-only");
    if (label) label.textContent = open ? "关闭导航" : "打开导航";
    if (!open && returnFocus) navToggle.focus();
  }

  if (nav && navToggle) {
    navToggle.addEventListener("click", () => setNav(!navIsOpen(), false));

    if (menu) {
      menu.querySelectorAll("a").forEach((link) => {
        link.addEventListener("click", () => setNav(false, false));
      });
    }

    document.addEventListener("click", (event) => {
      if (navIsOpen() && !nav.contains(event.target)) setNav(false, false);
    });

    document.addEventListener("keydown", (event) => {
      if (event.key === "Escape" && navIsOpen()) setNav(false, true);
    });

    const wideQuery = window.matchMedia("(min-width: 768px)");
    const onWideChange = (event) => {
      if (event.matches) setNav(false, false);
    };
    if (typeof wideQuery.addEventListener === "function") {
      wideQuery.addEventListener("change", onWideChange);
    }
  }

  const themeToggle = document.querySelector("[data-theme-toggle]");
  const darkQuery = window.matchMedia("(prefers-color-scheme: dark)");

  function readSavedTheme() {
    try {
      const value = window.localStorage.getItem("mosaic-theme");
      return value === "dark" || value === "light" ? value : null;
    } catch (_) {
      return null;
    }
  }

  function saveTheme(value) {
    try {
      window.localStorage.setItem("mosaic-theme", value);
    } catch (_) {
      /* Storage can be unavailable in private or file contexts. */
    }
  }

  const savedTheme = readSavedTheme();
  if (savedTheme) root.setAttribute("data-theme", savedTheme);

  function themeIsDark() {
    const explicit = root.getAttribute("data-theme");
    if (explicit === "dark") return true;
    if (explicit === "light") return false;
    return darkQuery.matches;
  }

  function syncThemeToggle() {
    if (!themeToggle) return;
    themeToggle.setAttribute("aria-pressed", String(themeIsDark()));
  }

  syncThemeToggle();

  if (themeToggle) {
    themeToggle.addEventListener("click", () => {
      const next = themeIsDark() ? "light" : "dark";
      root.setAttribute("data-theme", next);
      saveTheme(next);
      syncThemeToggle();
    });
  }

  const onSystemThemeChange = () => {
    if (!root.getAttribute("data-theme")) syncThemeToggle();
  };
  if (typeof darkQuery.addEventListener === "function") {
    darkQuery.addEventListener("change", onSystemThemeChange);
  }

  const copyStatus = document.querySelector("[data-copy-status]");
  let statusTimer = 0;

  function announce(message) {
    if (!copyStatus) return;
    copyStatus.textContent = message;
    window.clearTimeout(statusTimer);
    statusTimer = window.setTimeout(() => {
      copyStatus.textContent = "";
    }, 5000);
  }

  function selectNodeText(node) {
    if (!node) return false;
    try {
      const range = document.createRange();
      range.selectNodeContents(node);
      const selection = window.getSelection();
      if (!selection) return false;
      selection.removeAllRanges();
      selection.addRange(range);
      return true;
    } catch (_) {
      return false;
    }
  }

  function legacyCopy(text) {
    let area = null;
    try {
      area = document.createElement("textarea");
      area.value = text;
      area.setAttribute("readonly", "");
      area.style.position = "fixed";
      area.style.top = "-1000px";
      area.style.opacity = "0";
      document.body.appendChild(area);
      area.select();
      const ok = document.execCommand("copy");
      area.remove();
      return ok;
    } catch (_) {
      if (area && area.parentNode) area.remove();
      return false;
    }
  }

  document.querySelectorAll("[data-copy]").forEach((button) => {
    button.addEventListener("click", async () => {
      const target = document.getElementById(button.getAttribute("data-copy"));
      if (!target) {
        announce("没有找到要复制的校验值。");
        return;
      }

      const text = target.textContent.trim().replace(/\s+/g, "");
      const label = button.getAttribute("aria-label") ||
        "校验值";
      let copied = false;

      if (navigator.clipboard && window.isSecureContext) {
        try {
          await navigator.clipboard.writeText(text);
          copied = true;
        } catch (_) {
          copied = false;
        }
      }

      if (!copied) copied = legacyCopy(text);

      if (copied) {
        const originalText = button.textContent;
        button.textContent = "已复制";
        button.setAttribute("data-copied", "true");
        window.setTimeout(() => {
          button.textContent = originalText;
          button.removeAttribute("data-copied");
        }, 1800);
        announce("已复制：" + label.replace(/^复制/, "").trim() + "。");
      } else {
        selectNodeText(target);
        announce("浏览器未允许自动复制，已选中校验值，请按 Ctrl+C。");
      }
    });
  });

  const androidVersionNodes = document.querySelectorAll("[data-android-version]");
  const androidFileNode = document.querySelector("[data-android-file]");
  const androidShaNode = document.querySelector("[data-android-sha]");
  const androidCertNode = document.querySelector("[data-android-cert]");
  const androidSourceNode = document.querySelector("[data-android-source]");

  function setNodeText(node, value) {
    if (!node) return false;
    node.textContent = value;
    return true;
  }

  function setAndroidVersion(value) {
    let changed = false;
    androidVersionNodes.forEach((node) => {
      node.textContent = value;
      changed = true;
    });
    return changed;
  }

  function setAndroidSource(message) {
    if (androidSourceNode) androidSourceNode.textContent = message;
  }

  async function refreshAndroidRelease() {
    if (window.location.protocol === "file:") {
      setAndroidSource("本地文件预览：使用页面内置的 0.4.4 版本与校验值。");
      return;
    }

    const controller = new AbortController();
    const timeout = window.setTimeout(() => controller.abort(), 4500);

    try {
      const response = await fetch("/device/release.json", {
        cache: "no-store",
        headers: { Accept: "application/json" },
        signal: controller.signal
      });

      if (!response.ok) throw new Error("manifest unavailable");

      const data = await response.json();
      const manifestPackage = typeof data.package === "string" ? data.package : "";

      if (manifestPackage !== "app.mosaic.tasks") {
        setAndroidSource("同源清单包名不匹配，继续使用页面内置的 0.4.4 版本与校验值。");
        return;
      }

      const rawApk = typeof data.apk === "string" ? data.apk : "";
      const apkName = rawApk.split(/[\\/]/).pop() || "";
      const sha = typeof data.sha256 === "string" ? data.sha256.trim() : "";
      const cert = typeof data.certificateSha256 === "string"
        ? data.certificateSha256.trim()
        : "";

      let version = "";
      if (typeof data.version === "string" && /^\d+\.\d+\.\d+$/.test(data.version)) {
        version = data.version;
      } else {
        const match = apkName.match(/(\d+\.\d+\.\d+)-release\.apk$/i);
        if (match) version = match[1];
      }

      let applied = false;

      if (apkName && apkName.length <= 128 && /^[A-Za-z0-9._-]+\.apk$/.test(apkName)) {
        applied = setNodeText(androidFileNode, apkName) || applied;
      }

      if (/^[A-Fa-f0-9]{64}$/.test(sha)) {
        applied = setNodeText(androidShaNode, sha.toUpperCase()) || applied;
      }

      if (/^[A-Fa-f0-9]{64}$/.test(cert)) {
        applied = setNodeText(androidCertNode, cert.toUpperCase()) || applied;
      }

      if (version) applied = setAndroidVersion(version) || applied;

      if (applied) {
        setAndroidSource("已读取同源 /device/release.json，并刷新可用的版本、文件名与校验值；下载按钮始终指向服务端最新 APK。");
      } else {
        setAndroidSource("清单缺少可识别字段，继续使用页面内置的 0.4.4 版本与校验值。");
      }
    } catch (_) {
      setAndroidSource("当前显示页面内置的 0.4.4 版本与校验值；服务端清单可用时自动刷新。");
    } finally {
      window.clearTimeout(timeout);
    }
  }

  refreshAndroidRelease();
})();