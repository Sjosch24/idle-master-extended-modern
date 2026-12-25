/* ============================================================
   Idle Master Extended — i18n core
   Per-language dictionaries live in separate files (i18n-<code>.js)
   and are loaded on demand. The English dictionary (i18n-en.js)
   is always loaded first and acts as the fallback for any key a
   language has not translated yet.
   ============================================================ */
"use strict";

window.IME_I18N = (function () {
  const data = Object.create(null);   // code -> dictionary
  const loaded = Object.create(null); // code -> bool
  let current = "en";
  let appliedSetting = null;          // last value passed to applySetting
  const listeners = [];

  /* The languages stored in Settings.Default.language — the exact list
     (and order) the legacy WinForms settings dialog has always offered. */
  const LANGUAGES = [
    ["English", "en"],
    ["Chinese (Simplified, China)", "zh"],
    ["Chinese (Traditional, China)", "zh-TW"],
    ["Czech", "cs"],
    ["Dutch", "nl"],
    ["Finnish", "fi"],
    ["French", "fr"],
    ["German", "de"],
    ["Greek", "el"],
    ["Hungarian", "hu"],
    ["Italian", "it"],
    ["Japanese", "ja"],
    ["Korean", "ko"],
    ["Norwegian", "no"],
    ["Polish", "pl"],
    ["Portuguese", "pt"],
    ["Portuguese (Brazil)", "pt-BR"],
    ["Romanian", "ro"],
    ["Russian", "ru"],
    ["Spanish", "es"],
    ["Swedish", "sv"],
    ["Thai", "th"],
    ["Turkish", "tr"],
    ["Ukrainian", "uk"],
    ["Croatian", "hr"]
  ];

  /* Native names shown in the settings dropdown — every language is
     labelled in its own script, never translated. */
  const NATIVE_NAMES = {
    "en": "English",
    "zh": "\u4e2d\u6587 (\u7b80\u4f53)",
    "zh-TW": "\u4e2d\u6587 (\u7e41\u9ad4)",
    "cs": "\u010ce\u0161tina",
    "nl": "Nederlands",
    "fi": "Suomi",
    "fr": "Fran\u00e7ais",
    "de": "Deutsch",
    "el": "\u0395\u03bb\u03bb\u03b7\u03bd\u03b9\u03ba\u03ac",
    "hu": "Magyar",
    "it": "Italiano",
    "ja": "\u65e5\u672c\u8a9e",
    "ko": "\ud55c\uad6d\uc5b4",
    "no": "Norsk",
    "pl": "Polski",
    "pt": "Portugu\u00eas",
    "pt-BR": "Portugu\u00eas (Brasil)",
    "ro": "Rom\u00e2n\u0103",
    "ru": "\u0420\u0443\u0441\u0441\u043a\u0438\u0439",
    "es": "Espa\u00f1ol",
    "sv": "Svenska",
    "th": "\u0e44\u0e17\u0e22",
    "tr": "T\u00fcrk\u00e7e",
    "uk": "\u0423\u043a\u0440\u0430\u0457\u043d\u0441\u044c\u043a\u0430",
    "hr": "Hrvatski"
  };

  function register(code, dict) {
    data[code] = dict;
    loaded[code] = true;
  }

  function lookup(key, lang) {
    const dict = data[lang];
    return dict ? dict[key] : undefined;
  }

  function resolve(value, params) {
    if (!params) return value;
    return String(value).replace(/\{(\w+)\}/g, function (m, name) {
      return params[name] != null ? String(params[name]) : m;
    });
  }

  function t(key, params) {
    let s = lookup(key, current);
    if (s == null) s = lookup(key, "en");
    if (s == null) return key;
    return resolve(s, params);
  }

  function has(key) {
    return lookup(key, current) != null || lookup(key, "en") != null;
  }

  /* Plural forms. Most languages need only one/many; Russian,
     Ukrainian, Polish and Czech also have a "few" form. */
  function pluralForm(code, n) {
    n = Math.abs(Math.round(n || 0));
    if (code === "ru" || code === "uk") {
      const m10 = n % 10, m100 = n % 100;
      if (m10 === 1 && m100 !== 11) return "one";
      if (m10 >= 2 && m10 <= 4 && (m100 < 12 || m100 > 14)) return "few";
      return "many";
    }
    if (code === "pl") {
      if (n === 1) return "one";
      const m10 = n % 10, m100 = n % 100;
      if (m10 >= 2 && m10 <= 4 && !(m100 >= 12 && m100 <= 14)) return "few";
      return "many";
    }
    if (code === "cs") {
      if (n === 1) return "one";
      if (n >= 2 && n <= 4) return "few";
      return "many";
    }
    return n === 1 ? "one" : "many";
  }

  function tPlural(key, n, params) {
    const form = pluralForm(current, n);
    let s = lookup(key + "." + form, current);
    if (s == null) s = lookup(key + ".many", current);
    if (s == null) s = lookup(key, current);
    if (s == null) s = lookup(key + ".many", "en");
    if (s == null) s = lookup(key + ".one", "en");
    if (s == null) s = lookup(key, "en");
    if (s == null) return key;
    const p = Object.assign({ n: n }, params || {});
    return resolve(s, p);
  }

  function load(code) {
    if (code === "en" || loaded[code]) return Promise.resolve();
    return new Promise(function (resolveLoad) {
      const s = document.createElement("script");
      s.src = "i18n-" + code + ".js";
      s.onload = function () { resolveLoad(); };
      /* A missing/broken language file must never wedge the UI: fall
         back to whatever is available (English) and carry on. */
      s.onerror = function () { resolveLoad(); };
      document.head.appendChild(s);
    });
  }

  /* Maps a stored settings value ("Spanish", "" for system default)
     to a dictionary code, detecting from the OS/browser when unset. */
  function codeForSetting(value) {
    if (!value) return null;
    for (let i = 0; i < LANGUAGES.length; i++) {
      if (LANGUAGES[i][0] === value) return LANGUAGES[i][1];
    }
    return null;
  }

  function detectFromNavigator() {
    let nav = "en";
    try { nav = String(navigator.language || "en").toLowerCase(); } catch (e) { /* ignore */ }
    const known = LANGUAGES.map(function (l) { return l[1].toLowerCase(); });
    if (known.indexOf(nav) !== -1) return nav;      // exact: "pt-br", "zh-tw"
    const prefix = nav.split("-")[0];
    if (known.indexOf(prefix) !== -1) return prefix; // "es" from "es-ES", "zh" from "zh-CN"
    return "en";
  }

  function applyI18n() {
    document.querySelectorAll("[data-i18n]").forEach(function (el) {
      el.textContent = t(el.getAttribute("data-i18n"));
    });
    document.querySelectorAll("[data-i18n-title]").forEach(function (el) {
      el.title = t(el.getAttribute("data-i18n-title"));
    });
    document.querySelectorAll("[data-i18n-aria]").forEach(function (el) {
      el.setAttribute("aria-label", t(el.getAttribute("data-i18n-aria")));
    });
    document.querySelectorAll("[data-i18n-placeholder]").forEach(function (el) {
      el.placeholder = t(el.getAttribute("data-i18n-placeholder"));
    });
    document.documentElement.lang = current;
  }

  /* Applies a stored settings value (English name or "" for the system
     default). Resolves once the dictionary is loaded and the DOM has
     been re-translated; listeners then re-render dynamic content. */
  function applySetting(value) {
    appliedSetting = value || "";
    const code = codeForSetting(value) || detectFromNavigator();
    current = code;
    return load(code).then(function () {
      applyI18n();
      listeners.forEach(function (fn) {
        try { fn(code); } catch (e) { /* a listener must never break the rest */ }
      });
      return code;
    });
  }

  function onChange(fn) { listeners.push(fn); }

  return {
    register: register,
    t: t,
    tPlural: tPlural,
    has: has,
    load: load,
    applySetting: applySetting,
    applyI18n: applyI18n,
    onChange: onChange,
    codeForSetting: codeForSetting,
    detectFromNavigator: detectFromNavigator,
    languages: LANGUAGES,
    nativeName: function (code) { return NATIVE_NAMES[code] || code; },
    getAppliedSetting: function () { return appliedSetting; }
  };
})();
