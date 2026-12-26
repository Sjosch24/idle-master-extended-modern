/* ============================================================
   Idle Master Extended — Web UI logic
   Talks to the C# backend via WebView2 web messages (JSON strings)
   ============================================================ */
"use strict";

/* ---------- Bridge ---------- */
const bridge = {
  send(action, extra) {
    const msg = Object.assign({ type: "action", action: action }, extra || {});
    try {
      window.chrome.webview.postMessage(JSON.stringify(msg));
    } catch (e) {
      console.error("bridge.send failed", e);
    }
  }
};

window.addEventListener("error", (e) => {
  bridge.send("jsError", { text: `${e.message} (${e.filename || "?"}:${e.lineno || 0})` });
});
window.addEventListener("unhandledrejection", (e) => {
  const reason = e.reason && e.reason.message ? e.reason.message : String(e.reason);
  bridge.send("jsError", { text: `Unhandled rejection: ${reason}` });
});

/* ---------- State ---------- */
const state = {
  signedIn: false,
  steamRunning: false,
  idling: false,
  loading: true,   // the host pushes the real state moments after start
  username: "",
  showUsername: true,
  games: [],
  cardsRemaining: 0,
  idlingCount: 0,
  session: { minutes: 0, cards: 0 }
};

const selection = new Set();      // appIds selected by the user
const favorites = new Set();      // appIds (as strings) marked as favorite
const badgeCardCache = new Map(); // appId -> fetched card set (game bubbles)
let bubbleGame = null;            // game object behind the open bubble
const cards = new Map();          // appId -> DOM element
let firstRender = true;
let view = "games";          // "games" | "favorites"
let gotFirstState = false;   // first host "state" message arrived
let idleNowLabel = "";       // header pill label without its live clock

/* ---------- DOM refs ---------- */
const $ = (id) => document.getElementById(id);
const els = {
  grid: $("grid"),
  skeleton: $("skeleton"),
  empty: $("empty"),
  signinOverlay: $("signin-overlay"),
  steamStatus: $("steam-status"),
  userPill: $("user-pill"),
  idleNow: $("idle-now"),
  idleNowText: $("idle-now-text"),
  btnTheme: $("btn-theme"),
  btnSignin: $("btn-signin"),
  btnSignout: $("btn-signout"),
  inpSessionid: $("inp-sessionid"),
  inpSteamLoginSecure: $("inp-steamloginsecure"),
  inpSteamParental: $("inp-steamparental"),
  btnLoginSubmit: $("btn-login-submit"),
  btnSteamLogin: $("btn-steam-login"),
  btnPasteToggle: $("btn-paste-toggle"),
  pasteSection: $("paste-section"),
  btnAuthToggle: $("btn-auth-toggle"),
  authSection: $("set-auth-body"),
  signinError: $("signin-error"),
  lnkLoginHelp: $("lnk-login-help"),
  btnSelectAll: $("btn-select-all"),
  btnSelectNone: $("btn-select-none"),
  btnRefresh: $("btn-refresh"),
  btnStart: $("btn-start"),
  btnStop: $("btn-stop"),
  btnSkip: $("btn-skip"),
  btnEmptyRefresh: $("btn-empty-refresh"),
  tabGames: $("tab-games"),
  tabFavorites: $("tab-favorites"),
  tabGamesCount: $("tab-games-count"),
  tabFavoritesCount: $("tab-favorites-count"),
  selectionInfo: $("selection-info"),
  statGames: $("stat-games"),
  statDrops: $("stat-drops"),
  statIdling: $("stat-idling"),
  statSession: $("stat-session"),
  toasts: $("toasts"),
  btnSettings: $("btn-settings"),
  settingsOverlay: $("settings-overlay"),
  btnSettingsClose: $("btn-settings-close"),
  btnSettingsCancel: $("btn-settings-cancel"),
  btnSettingsAccept: $("btn-settings-accept"),
  setMinTray: $("set-mintray"),
  setIgnoreClient: $("set-ignoreclient"),
  setShowUsername: $("set-showusername"),
  setNoSleep: $("set-nosleep"),
  setShutdown: $("set-shutdown"),
  setIdleOnlyPlayed: $("set-idleonlyplayed"),
  setLanguage: $("set-language"),
  setSid: $("set-sid"),
  setSls: $("set-sls"),
  setSp: $("set-sp"),
  setAuthError: $("set-auth-error"),
  btnAuthUpdate: $("btn-auth-update"),
  lnkAppData: $("lnk-appdata"),
  lnkWiki: $("lnk-wiki"),
  shutdownOverlay: $("shutdown-overlay"),
  btnShutdownAbort: $("btn-shutdown-abort")
};

/* ---------- Theme ---------- */
function applyTheme(theme) {
  document.documentElement.dataset.theme = theme;
  try { localStorage.setItem("ime-theme", theme); } catch (e) { /* ignore */ }
  bridge.send("theme", { theme: theme });
}

(function initTheme() {
  let saved = null;
  try { saved = localStorage.getItem("ime-theme"); } catch (e) { /* ignore */ }
  if (saved !== "dark" && saved !== "light") {
    saved = window.matchMedia && window.matchMedia("(prefers-color-scheme: light)").matches ? "light" : "dark";
  }
  applyTheme(saved);
})();

els.btnTheme.addEventListener("click", () => {
  const next = document.documentElement.dataset.theme === "dark" ? "light" : "dark";
  applyTheme(next);
});

/* ---------- Accent color ---------- */
const ACCENTS = ["red", "green", "blue", "white", "pink", "purple"];
let savedAccent = "blue";    // last value confirmed by the host
let previewAccent = "blue";  // value currently painted (swatch clicks)

function applyAccent(key) {
  if (ACCENTS.indexOf(key) === -1) key = "blue";
  previewAccent = key;
  document.documentElement.dataset.accent = key;
  try { localStorage.setItem("ime-accent", key); } catch (e) { /* ignore */ }
  document.querySelectorAll(".accent-swatch").forEach((b) => {
    b.classList.toggle("selected", b.dataset.accent === key);
  });
}

(function initAccent() {
  let saved = null;
  try { saved = localStorage.getItem("ime-accent"); } catch (e) { /* ignore */ }
  applyAccent(saved);
})();

document.querySelectorAll(".accent-swatch").forEach((btn) =>
  btn.addEventListener("click", () => applyAccent(btn.dataset.accent)));

/* ---------- View modes (4 card sizes + list layout) ----------
   Pure presentation: one view-* class on the grid (and the skeleton)
   drives every layout change in styles.css; the choice persists in
   localStorage exactly like the theme and the accent color. */
const VIEW_MODES = ["sm", "md", "lg", "xl", "list"];

function applyViewMode(mode) {
  if (VIEW_MODES.indexOf(mode) === -1) mode = "md";
  [els.grid, els.skeleton].forEach(function (g) {
    VIEW_MODES.forEach(function (m) { g.classList.remove("view-" + m); });
    g.classList.add("view-" + mode);
  });
  document.querySelectorAll(".view-mode-btn").forEach(function (b) {
    const on = b.dataset.view === mode;
    b.classList.toggle("active", on);
    b.setAttribute("aria-pressed", on ? "true" : "false");
  });
  try { localStorage.setItem("ime-view", mode); } catch (e) { /* ignore */ }
}

(function initViewMode() {
  let saved = null;
  try { saved = localStorage.getItem("ime-view"); } catch (e) { /* ignore */ }
  applyViewMode(saved);
})();

document.querySelectorAll(".view-mode-btn").forEach((btn) =>
  btn.addEventListener("click", () => applyViewMode(btn.dataset.view)));

/* ---------- Toasts ---------- */
function showToast(level, text) {
  // A burst of toasts (e.g. many games finishing at once) must not stack
  // past the viewport.
  while (els.toasts.childElementCount > 6) els.toasts.firstElementChild.remove();
  const el = document.createElement("div");
  el.className = "toast " + (level || "info");
  el.textContent = text;
  els.toasts.appendChild(el);
  setTimeout(() => {
    el.classList.add("out");
    setTimeout(() => el.remove(), 320);
  }, 4200);
}

/* The backend sends translation keys (+ optional params) with an English
   fallback text; keys this build does not know simply show the fallback. */
function onToast(msg) {
  let text = msg.text || "";
  if (msg.key && IME_I18N.has(msg.key)) text = IME_I18N.t(msg.key, msg.prm);
  showToast(msg.level || "info", text);
}

/* ---------- Card building ---------- */
const SVG_CLOCK = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 3"/></svg>';
const SVG_CARDS = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="7" width="13" height="14" rx="2"/><path d="M8 3h10a2 2 0 0 1 2 2v10"/></svg>';
const SVG_CHECK = '<svg viewBox="0 0 24 24"><path d="M4.5 12.5l5 5 10-10"/></svg>';
// Tight viewBox (star path + 1u stroke padding) so the icon renders at its
// full size instead of leaving the usual 24-unit padding around the glyph.
const SVG_STAR = '<svg viewBox="2.6 2.6 18.8 18.8"><path d="M12 3.6l2.6 5.3 5.8.85-4.2 4.1 1 5.75L12 16.9l-5.2 2.7 1-5.75-4.2-4.1 5.8-.85z"/></svg>';

function initials(name) {
  const words = String(name || "?").trim().split(/\s+/).slice(0, 2);
  return words.map((w) => w.charAt(0).toUpperCase()).join("") || "?";
}

/* Steam CDN image variants, best first. Some apps (e.g. unreleased or
   special ones) have no header.jpg, so we fall back to other artwork
   before giving up and showing the initials block. */
function imageCandidates(appId) {
  const base = `https://cdn.akamai.steamstatic.com/steam/apps/${appId}/`;
  return [
    base + "header.jpg",
    base + "capsule_231x87.jpg",
    base + "library_600x900.jpg",
    base + "library_hero.jpg",
  ];
}

function buildCard(game) {
  const el = document.createElement("article");
  el.className = "card";
  el.dataset.appId = String(game.appId);

  const media = document.createElement("div");
  media.className = "card-media";

  const fallback = document.createElement("div");
  fallback.className = "img-fallback";
  fallback.textContent = initials(game.name);

  const img = document.createElement("img");
  img.loading = "lazy";
  img.alt = game.name;
  // The fallback sits above the img (positioned vs static), so hide it
  // as soon as real artwork arrives; walk the CDN variants on error and
  // only keep the initials block when nothing exists.
  const candidates = imageCandidates(game.appId);
  let candidate = 0;
  img.addEventListener("load", () => { fallback.style.display = "none"; });
  img.addEventListener("error", () => {
    candidate += 1;
    if (candidate < candidates.length) img.src = candidates[candidate];
    else img.style.display = "none";
  });
  img.src = candidates[0];

  const check = document.createElement("div");
  check.className = "check";
  check.innerHTML = SVG_CHECK;
  check.title = IME_I18N.t("card.selectForIdling");

  // Favorites star
  const star = document.createElement("div");
  star.className = "card-star";
  star.innerHTML = SVG_STAR;

  const idleBadge = document.createElement("div");
  idleBadge.className = "idle-badge";
  idleBadge.innerHTML = '<span class="dot dot-green"></span>' + IME_I18N.t("card.idle") + '<span class="idle-time"></span>';
  idleBadge.title = IME_I18N.t("card.idleTip");

  // "Updating" ring: bottom-right corner of the card in the size views
  // (absolute over the card), inline right before the playtime chip in
  // the list view — shown by the .grid.refreshing class while a library
  // re-scan runs. Lives in the chips row so the list layout can flow it
  // inline; in the size views it is positioned against the card.
  const ring = document.createElement("div");
  ring.className = "refresh-ring";

  media.appendChild(fallback);
  media.appendChild(img);
  media.appendChild(check);
  media.appendChild(star);
  media.appendChild(idleBadge);

  const body = document.createElement("div");
  body.className = "card-body";

  const title = document.createElement("h3");
  title.className = "card-title";
  title.textContent = game.name;

  const chips = document.createElement("div");
  chips.className = "chips";
  chips.innerHTML =
    `<span class="chip chip-hours">${SVG_CLOCK}<span class="chip-text"></span></span>` +
    `<span class="chip chip-remaining">${SVG_CARDS}<span class="chip-text"></span></span>`;
  // First inline element of the chips row: right before the playtime
  // chip in the list view, out of flow (absolute) in the size views.
  chips.insertBefore(ring, chips.firstElementChild);

  body.appendChild(title);
  body.appendChild(chips);

  el.appendChild(media);
  el.appendChild(body);

  // A fast double click on the checkbox used to flicker select → deselect →
  // select (a visible highlight flash over the artwork); the second click
  // inside the window is swallowed so one gesture = one toggle.
  let lastCheckToggle = 0;

  el.addEventListener("click", (e) => {
    // Only the checkbox zone toggles selection, only the star zone toggles
    // favorites — pressing anywhere else opens the info bubble.
    if (e.target.closest && e.target.closest(".check")) {
      const now = Date.now();
      if (now - lastCheckToggle < 400) return;
      lastCheckToggle = now;
      const id = game.appId;
      if (selection.has(id)) selection.delete(id);
      else selection.add(id);
      updateCard(el, state.games.find((g) => g.appId === id) || game);
      updateToolbar();
      return;
    }
    if (e.target.closest && e.target.closest(".card-star")) {
      toggleFavorite(game);
      return;
    }
    openInfoBubble(el, state.games.find((g) => g.appId === game.appId) || game);
  });

  return el;
}

function formatHours(h) {
  if (!h || h <= 0) return IME_I18N.t("card.noHours");
  const rounded = Math.round(h * 10) / 10;
  return IME_I18N.tPlural("card.hoursRecord", rounded);
}

/* Countdown as "mm:ss", like the original app's timer label. */
function formatClock(totalSeconds) {
  const s = Math.max(0, Math.round(totalSeconds || 0));
  const m = Math.floor(s / 60);
  return String(m).padStart(2, "0") + ":" + String(s % 60).padStart(2, "0");
}

/* Assign textContent only when it actually changed. The host pushes the
   full state ~1/s while idling; identical writes still dirty layout. */
function setText(el, s) {
  if (el.textContent !== s) el.textContent = s;
}

function updateCard(el, game) {
  const id = game.appId;
  // Dirty-checked update: the host pushes state ~1/s while idling and
  // between ticks usually only the countdown of idling games changes.
  const v = el._v || (el._v = {});

  if (v.name !== game.name) {
    v.name = game.name;
    el.querySelector(".card-title").textContent = game.name;
    el.querySelector(".img-fallback").textContent = initials(game.name);
  }

  const hours = formatHours(game.hours);
  if (v.hours !== hours) {
    v.hours = hours;
    el.querySelector(".chip-hours .chip-text").textContent = hours;
  }

  if (v.remaining !== game.remaining) {
    v.remaining = game.remaining;
    const remChip = el.querySelector(".chip-remaining");
    const remText = remChip.querySelector(".chip-text");
    remChip.classList.remove("chip-drops", "chip-nodrops");
    if (game.remaining > 0) {
      remChip.classList.add("chip-drops");
      remText.textContent = IME_I18N.tPlural("card.dropsLeft", game.remaining);
    } else {
      remChip.classList.add("chip-nodrops");
      remText.textContent = IME_I18N.t("card.noDrops");
    }
  }

  const sel = selection.has(id);
  if (v.selected !== sel) {
    v.selected = sel;
    el.classList.toggle("selected", sel);
  }

  const idling = !!game.idling;
  if (v.idling !== idling) {
    v.idling = idling;
    el.classList.toggle("idling", idling);
  }

  const fav = favorites.has(String(id));
  if (v.fav !== fav) {
    v.fav = fav;
    el.classList.toggle("is-favorite", fav);
    const star = el.querySelector(".card-star");
    if (star) star.classList.toggle("starred", fav);
  }

  // Star tooltip depends on both the favorite state and the language.
  const starTitle = fav ? IME_I18N.t("card.removeFav") : IME_I18N.t("card.addFav");
  if (v.starTitle !== starTitle) {
    v.starTitle = starTitle;
    const star = el.querySelector(".card-star");
    if (star) star.title = starTitle;
  }

  const idleTime = el.querySelector(".idle-badge .idle-time");
  if (idleTime) {
    const timeText = idling ? formatClock(game.idleTimeLeft) : "";
    if (v.time !== timeText) {
      v.time = timeText;
      idleTime.textContent = timeText;
    }
  }
}

/* ---------- Grid rendering (diff-based) ---------- */
function visibleGames() {
  // Games without drops left are hidden everywhere.
  const withDrops = (g) => g.remaining > 0;
  if (view === "favorites") {
    return state.games.filter((g) => withDrops(g) && favorites.has(String(g.appId)));
  }
  return state.games.filter((g) => withDrops(g));
}

function renderGames() {
  const games = visibleGames();
  const idSet = new Set(games.map((g) => g.appId));

  // Remove cards no longer present in this view (Set lookup keeps this
  // linear instead of re-scanning the game list per card).
  for (const [id, el] of Array.from(cards.entries())) {
    if (!idSet.has(id)) {
      cards.delete(id);
      // Close an info bubble anchored to the departing card so it never
      // floats over empty space with stale data.
      if (eventPop && eventPop.dataset.appId === String(id)) closeEventBubble();
      el.classList.add("card-exit");
      setTimeout(() => el.remove(), 240);
    }
  }

  games.forEach((game, index) => {
    let el = cards.get(game.appId);
    if (!el) {
      // Drop a ghost node of the same game that is still fading out, so
      // the card can never appear twice in the grid.
      els.grid.querySelectorAll('.card-exit[data-app-id="' + game.appId + '"]')
        .forEach((ghost) => ghost.remove());
      el = buildCard(game);
      cards.set(game.appId, el);
      if (firstRender) {
        el.classList.add("card-enter");
        el.style.animationDelay = Math.min(index * 28, 700) + "ms";
        el.addEventListener("animationend", () => {
          el.classList.remove("card-enter");
          el.style.animationDelay = "";
        }, { once: true });
      }
      els.grid.appendChild(el);
    }
    updateCard(el, game);
  });

  // Keep DOM order in sync with state order (cheap move when unchanged)
  let current = els.grid.firstElementChild;
  for (const game of games) {
    const el = cards.get(game.appId);
    if (current !== el) els.grid.insertBefore(el, current);
    else current = current.nextElementSibling;
  }

  firstRender = false;
}

/* ---------- Event badge bubble (display-only) ---------- */
let eventPop = null;

function escHtml(value) {
  return String(value == null ? "" : value).replace(/[&<>"']/g, (c) => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;", "'": "&#39;"
  }[c]));
}

function closeEventBubble() {
  if (!eventPop) return;
  eventPop.remove();
  eventPop = null;
  document.removeEventListener("mousedown", onBubbleOutside, true);
  document.removeEventListener("keydown", onBubbleKey, true);
}

function onBubbleOutside(e) {
  if (!eventPop) return;
  if (eventPop.contains(e.target)) return;
  const card = e.target.closest ? e.target.closest(".card") : null;
  if (card && card.contains(e.target)) return;
  closeEventBubble();
}

function onBubbleKey(e) {
  if (e.key === "Escape") {
    closeEventBubble();
    e.stopPropagation();
  }
}

function evCardSetHtml(cards) {
  const owned = cards.filter((c) => c.owned).length;
  return '<div class="ev-cards">' + cards.map((c) =>
      '<div class="ev-card ' + (c.owned ? "owned" : "unowned") + '" title="' +
        escHtml((c.title ? c.title + " — " : "") + IME_I18N.t(c.owned ? "bubble.collected" : "bubble.missing")) +
        '"><img src="' + escHtml(c.image) + '" alt="' + escHtml(c.title || "") + '" loading="lazy" /></div>'
    ).join("") + "</div>" +
    // The numbers are wrapped in <b> (pure digits, safe) so the translated
    // template can place them wherever the language needs them.
    '<div class="ev-summary">' + IME_I18N.t("bubble.ofCollected",
      { owned: "<b>" + owned + "</b>", total: "<b>" + cards.length + "</b>" }) + "</div>";
}

function gameRowsHtml(game) {
  const rows = [
    [IME_I18N.t("bubble.playtime"), formatHours(game.hours)],
    [IME_I18N.t("bubble.cardDrops"), game.remaining > 0
      ? IME_I18N.tPlural("card.dropsLeft", game.remaining)
      : IME_I18N.t("card.noDrops")],
    [IME_I18N.t("bubble.idling"), game.idling ? IME_I18N.t("bubble.runningNow") : IME_I18N.t("bubble.notIdling")],
    [IME_I18N.t("bubble.favorites"), favorites.has(String(game.appId))
      ? IME_I18N.t("bubble.favYes")
      : IME_I18N.t("bubble.favNo")]
  ];
  return '<div class="ev-rows">' + rows.map((r) =>
    '<div class="ev-row"><span>' + escHtml(r[0]) + "</span><b>" + escHtml(r[1]) + "</b></div>"
  ).join("") + "</div>";
}

function gameBodyHtml(game, list) {
  return list && list.length ? evCardSetHtml(list) : gameRowsHtml(game);
}

function openInfoBubble(anchor, game) {
  closeEventBubble();
  bubbleGame = game;

  let body;
  if (badgeCardCache.has(game.appId)) {
    // Collected + missing card set for this game.
    body = gameBodyHtml(game, badgeCardCache.get(game.appId));
  } else {
    body = '<div class="ev-progress">' + escHtml(IME_I18N.t("bubble.loading")) + "</div>";
    bridge.send("loadBadgeCards", { appId: game.appId });
  }

  const pop = document.createElement("div");
  pop.className = "event-pop";
  pop.dataset.appId = String(game.appId);
  pop.innerHTML =
    '<div class="ev-head">' +
      '<div class="ev-head-text">' +
        "<h3>" + escHtml(game.name) + "</h3>" +
      "</div>" +
      '<button class="ev-close" type="button" title="' + escHtml(IME_I18N.t("bubble.close")) + '" aria-label="' + escHtml(IME_I18N.t("bubble.close")) + '">&times;</button>' +
    "</div>" +
    '<div class="ev-body">' + body + "</div>";

  document.body.appendChild(pop);

  // Anchor next to the card, clamped to the viewport
  const r = anchor.getBoundingClientRect();
  const pw = pop.offsetWidth;
  const ph = pop.offsetHeight;
  let x = r.right + 12;
  if (x + pw > window.innerWidth - 8) x = r.left - pw - 12;
  if (x < 8) x = 8;
  let y = r.top;
  if (y + ph > window.innerHeight - 8) y = Math.max(8, window.innerHeight - ph - 8);
  pop.style.left = x + "px";
  pop.style.top = y + "px";

  pop.querySelector(".ev-close").addEventListener("click", closeEventBubble);
  eventPop = pop;
  // Defer so the opening click itself doesn't close it
  setTimeout(() => {
    document.addEventListener("mousedown", onBubbleOutside, true);
    document.addEventListener("keydown", onBubbleKey, true);
  }, 0);
}

/* ---------- On-demand badge card sets ---------- */
function onBadgeCards(msg) {
  const id = msg.appId;
  const list = Array.isArray(msg.cards) ? msg.cards : [];
  badgeCardCache.set(id, list);
  if (!eventPop || eventPop.dataset.appId !== String(id)) return;
  const bodyEl = eventPop.querySelector(".ev-body");
  if (!bodyEl) return;
  bodyEl.innerHTML = gameBodyHtml(bubbleGame, list);
}

/* ---------- Favorites ---------- */
function toggleFavorite(game) {
  const key = String(game.appId);
  const on = !favorites.has(key);
  if (on) favorites.add(key);
  else favorites.delete(key);
  bridge.send("toggleFavorite", { appId: game.appId, value: on });
  updateView(null);
}

/* ---------- Toolbar / stats ---------- */
function bumpStat(el) {
  el.classList.remove("pop");
  // force reflow so the animation restarts
  void el.offsetWidth;
  el.classList.add("pop");
}

function gameCount() {
  return visibleGames().length;
}

function updateStats(prev) {
  setStat(els.statGames, gameCount(), prev && prev.gamesLength, "stat.games");
  setStat(els.statDrops, state.cardsRemaining, prev && prev.cardsRemaining, "stat.dropsLeft");
  setStat(els.statIdling, state.idlingCount, prev && prev.idlingCount, "stat.idling");
  setText(els.statSession,
    IME_I18N.t("stat.sessionMin", { n: state.session.minutes }) + " · " +
    IME_I18N.tPlural("stat.sessionCards", state.session.cards));
}

function setStat(el, value, prevValue, pluralKey) {
  const b = el.querySelector("b");
  if (b) {
    if (String(value) !== b.textContent) {
      b.textContent = value;
      if (prevValue !== undefined) bumpStat(el);
    }
  } else {
    el.innerHTML = `<b>${value}</b>`;
  }
  // The word after the number ("games" / "drops left" …) is plural-aware.
  if (pluralKey) {
    const label = el.querySelector("span");
    if (label) setText(label, IME_I18N.tPlural(pluralKey, value));
  }
}

function updateToolbar() {
  const selectedWithDrops = state.games.filter(
    (g) => selection.has(g.appId) && g.remaining > 0
  ).length;

  els.selectionInfo.classList.toggle("has-selection", selection.size > 0);
  setText(els.selectionInfo, IME_I18N.tPlural("toolbar.selected", selection.size));

  const canStart = state.signedIn && !state.idling && selectedWithDrops > 0;
  if (els.btnStart.disabled !== !canStart) els.btnStart.disabled = !canStart;
  setText(els.btnStart,
    selectedWithDrops > 0
      ? IME_I18N.t("toolbar.startN", { n: selectedWithDrops })
      : IME_I18N.t("toolbar.start"));

  // Skip-game button, mirroring the original ShowInterruptiveButtons:
  // hidden in fast mode, as in the original. (A pause button was added
  // and then removed at user request — stop already covers that
  // function.)
  els.btnStop.classList.toggle("hidden", !state.idling);
  els.btnStart.classList.toggle("hidden", state.idling);
  els.btnSkip.classList.toggle("hidden", !(state.idling && !state.fastMode));
}

/* ---------- Overlays / global state ---------- */
function updateView(prev) {
  // Sign-in overlay (wait for the first host state so already-signed-in
  // users never see the login form flash on startup)
  const showSignin = !state.signedIn && gotFirstState;
  els.signinOverlay.classList.toggle("hidden", !showSignin);
  els.btnSignin.classList.toggle("hidden", state.signedIn);
  els.btnSignout.classList.toggle("hidden", !state.signedIn);

  // Steam status pill
  const dot = els.steamStatus.querySelector(".dot");
  const text = els.steamStatus.querySelector(".pill-text");
  const dotCls = "dot " + (state.steamRunning ? "dot-green" : "dot-red");
  if (dot.className !== dotCls) dot.className = dotCls;
  setText(text, state.steamRunning ? IME_I18N.t("status.running") : IME_I18N.t("status.notRunning"));
  const tip = state.steamRunning
    ? IME_I18N.t("status.tipRunning")
    : IME_I18N.t("status.tipNotRunning");
  if (els.steamStatus.title !== tip) els.steamStatus.title = tip;

  // User pill (hidden by the "Show Steam username" setting)
  if (state.signedIn && state.username && state.showUsername) {
    els.userPill.classList.remove("hidden");
    setText(els.userPill.querySelector(".pill-text"), state.username);
  } else {
    els.userPill.classList.add("hidden");
  }

  // Loading skeleton vs grid vs empty (per active view). The skeleton is
  // only for the very first load: a re-scan over an already populated
  // grid keeps the cards and their artwork on screen and marks every
  // card as updating instead of swapping the grid out.
  const hasCards = cards.size > 0;
  els.skeleton.classList.toggle("hidden", !state.loading || hasCards);
  if (state.loading && !hasCards && els.skeleton.childElementCount === 0) {
    // The skeleton grid is built lazily — the CSS is already in place.
    for (let i = 0; i < 12; i++) {
      const sk = document.createElement("div");
      sk.className = "skeleton-card";
      sk.innerHTML = '<div class="skeleton-media"></div>' +
        '<div class="skeleton-body"><div class="skeleton-line"></div>' +
        '<div class="skeleton-line short"></div></div>';
      els.skeleton.appendChild(sk);
    }
  }
  const visible = visibleGames();
  const showGrid = state.signedIn && visible.length > 0;
  els.grid.classList.toggle("hidden", !showGrid);
  els.grid.classList.toggle("refreshing", state.loading && visible.length > 0);
  const showEmpty = state.signedIn && !state.loading && visible.length === 0;
  els.empty.classList.toggle("hidden", !showEmpty);

  if (showEmpty) {
    const h2 = els.empty.querySelector("h2");
    const p = els.empty.querySelector("p");
    if (view === "favorites") {
      h2.textContent = IME_I18N.t("empty.favTitle");
      p.textContent = IME_I18N.t("empty.favText");
    } else {
      h2.textContent = IME_I18N.t("empty.title");
      p.textContent = IME_I18N.t("empty.text");
    }
  }

  updateTabs();
  if (showGrid) renderGames();

  updateStats(prev);
  updateIdleNow();
  updateToolbar();
}

/* ---------- "Idling now" header pill ---------- */
function updateIdleNow() {
  const idling = state.games.filter((g) => g.idling);
  els.idleNow.classList.toggle("hidden", idling.length === 0);
  if (idling.length === 0) return;

  const soonest = Math.min.apply(null, idling.map((g) =>
    typeof g.idleTimeLeft === "number" ? g.idleTimeLeft : 0));
  // idleNow.count / tipMany only ever render for n >= 2 (the single-game
  // case uses idleNow.name / tipOne), and every dictionary renders them
  // count-safe: two-form languages use their plural noun, the Slavic
  // languages omit the noun entirely — no plural selection needed.
  const label = idling.length === 1
    ? IME_I18N.t("idleNow.name", { name: idling[0].name })
    : IME_I18N.t("idleNow.count", { n: idling.length });
  const tip = idling.length === 1
    ? IME_I18N.t("idleNow.tipOne", { time: formatClock(soonest) })
    : IME_I18N.t("idleNow.tipMany", { n: idling.length, time: formatClock(soonest) });
  idleNowLabel = label;
  setText(els.idleNowText, label + " · " + formatClock(soonest));
  if (els.idleNow.title !== tip) els.idleNow.title = tip;
}

/* ---------- Per-second countdown deltas (while idling) ----------
   The host sends only {appId, secondsLeft} pairs every second instead of
   the full state — just the idling cards' clocks and the header pill's
   countdown change between full pushes. */
function onTimers(msg) {
  if (!Array.isArray(msg.t)) return;

  let soonest = null;
  for (const pair of msg.t) {
    if (!Array.isArray(pair) || pair.length < 2) continue;
    const id = pair[0];
    const left = Math.max(0, pair[1] || 0);
    if (soonest === null || left < soonest) soonest = left;

    const el = cards.get(id);
    if (!el || !el._v) continue;
    const timeText = formatClock(left);
    if (el._v.time !== timeText) {
      el._v.time = timeText;
      const t = el.querySelector(".idle-badge .idle-time");
      if (t) t.textContent = timeText;
    }
  }

  // Keep the header pill's clock in sync without a full re-render.
  if (soonest !== null && idleNowLabel) {
    setText(els.idleNowText, idleNowLabel + " · " + formatClock(soonest));
  }
}

/* ---------- View tabs ---------- */
function updateTabs() {
  const favCount = state.games.filter(
    (g) => g.remaining > 0 && favorites.has(String(g.appId))
  ).length;
  setText(els.tabGamesCount, String(gameCount()));
  setText(els.tabFavoritesCount, String(favCount));
  els.tabGames.classList.toggle("active", view === "games");
  els.tabGames.setAttribute("aria-selected", view === "games" ? "true" : "false");
  els.tabFavorites.classList.toggle("active", view === "favorites");
  els.tabFavorites.setAttribute("aria-selected", view === "favorites" ? "true" : "false");
}

function setView(next) {
  if (view === next) return;
  view = next;
  updateView(null);
}

/* ---------- Message handling ---------- */
function onState(msg) {
  gotFirstState = true;

  // Language sync: the host always sends the stored settings value with
  // the state. Applied only when it changed — the first state right after
  // startup therefore carries the initial translation. Skipped while the
  // settings dialog is open so a dropdown preview is not reverted by the
  // next state push (Accept persists the value; Cancel reverts it).
  if (!settingsOpen
      && msg.language !== undefined
      && msg.language !== IME_I18N.getAppliedSetting()) {
    IME_I18N.applySetting(msg.language);
  }

  const prev = {
    gamesLength: gameCount(),
    cardsRemaining: state.cardsRemaining,
    idlingCount: state.idlingCount
  };

  state.signedIn = !!msg.signedIn;
  state.steamRunning = !!msg.steamRunning;
  state.idling = !!msg.idling;
  state.fastMode = !!msg.fastMode;
  state.loading = !!msg.loading;
  state.username = msg.username || "";
  state.showUsername = msg.showUsername !== false;
  state.games = Array.isArray(msg.games) ? msg.games : [];
  favorites.clear();
  if (Array.isArray(msg.favorites)) msg.favorites.forEach((k) => favorites.add(String(k)));
  state.cardsRemaining = msg.cardsRemaining || 0;
  state.idlingCount = msg.idlingCount || 0;
  state.session = msg.session || { minutes: 0, cards: 0 };

  // Prune selection of games that disappeared or ran out of drops, so the
  // "N selected" counter never counts games the grid already hides.
  const withDrops = new Set();
  for (const g of state.games) if (g.remaining > 0) withDrops.add(g.appId);
  for (const id of Array.from(selection)) if (!withDrops.has(id)) selection.delete(id);

  updateView(prev);
}

if (window.chrome && window.chrome.webview) {
  window.chrome.webview.addEventListener("message", (ev) => {
    let msg;
    try {
      msg = JSON.parse(ev.data);
    } catch (e) {
      console.error("Bad message from host:", ev.data);
      return;
    }

    if (msg.type === "state") onState(msg);
    else if (msg.type === "timers") onTimers(msg);
    else if (msg.type === "toast") onToast(msg);
    else if (msg.type === "loginResult") onLoginResult(msg);
    else if (msg.type === "loginCancelled") onLoginCancelled();
    else if (msg.type === "badgeCards") onBadgeCards(msg);
    else if (msg.type === "settings") onSettings(msg);
    else if (msg.type === "shutdownArmed") els.shutdownOverlay.classList.remove("hidden");
  });
} else {
  // Opening the page outside the WebView2 host must not kill the script.
  console.warn("No WebView2 host bridge found.");
}

/* ---------- Buttons ---------- */
els.btnSelectAll.addEventListener("click", () => {
  visibleGames().forEach((g) => selection.add(g.appId));
  renderGames();
  updateToolbar();
});

els.tabGames.addEventListener("click", () => setView("games"));
els.tabFavorites.addEventListener("click", () => setView("favorites"));

els.btnSelectNone.addEventListener("click", () => {
  selection.clear();
  renderGames();
  updateToolbar();
});

els.btnStart.addEventListener("click", () => {
  bridge.send("startIdling", { appIds: Array.from(selection) });
});

els.btnStop.addEventListener("click", () => {
  bridge.send("stopIdling");
});

els.btnSkip.addEventListener("click", () => {
  bridge.send("skipGame");
});

function refresh() {
  // Card sets are re-fetched on demand; drop the stale cache.
  badgeCardCache.clear();
  els.btnRefresh.classList.add("spinning");
  setTimeout(() => els.btnRefresh.classList.remove("spinning"), 600);
  bridge.send("refresh");
}
els.btnRefresh.addEventListener("click", refresh);
els.btnEmptyRefresh.addEventListener("click", refresh);

els.btnSignin.addEventListener("click", () => els.inpSessionid.focus());
els.btnSignout.addEventListener("click", () => {
  // Hygiene: drop any manually typed cookie values before leaving the session.
  els.inpSessionid.value = "";
  els.inpSteamLoginSecure.value = "";
  els.inpSteamParental.value = "";
  els.signinError.classList.add("hidden");
  bridge.send("signOut");
});

/* ---------- Sign-in form (same flow as the original cookie dialog) ---------- */
document.querySelectorAll(".reveal-btn").forEach((btn) => {
  btn.addEventListener("click", () => {
    const input = document.getElementById(btn.dataset.target);
    if (!input) return;
    input.type = input.type === "password" ? "text" : "password";
  });
});

function setLoginBusy(busy) {
  els.btnLoginSubmit.disabled = busy;
  els.btnLoginSubmit.textContent = busy ? IME_I18N.t("signin.validating") : IME_I18N.t("signin.validate");
}

function showLoginError(text) {
  els.signinError.textContent = text;
  els.signinError.classList.remove("hidden");
}

let loginOrigin = null;   // "signin" | "settings" — where login was started

/* loginResult carries either a translation key (+ params) or a raw
   dynamic message (e.g. an exception text); prefer the translation. */
function loginErrorText(msg) {
  if (msg.key && IME_I18N.has(msg.key)) return IME_I18N.t(msg.key, msg.prm);
  return msg.text || "";
}

function onLoginResult(msg) {
  // Route by where the validation was started, not by the dialog that
  // happens to be open — the user may have closed it while waiting.
  const origin = loginOrigin;
  loginOrigin = null;

  // The settings dialog's auth section reuses the same validation flow
  if (origin === "settings") {
    els.btnAuthUpdate.disabled = false;
    els.btnAuthUpdate.textContent = IME_I18N.t("settings.authUpdate");
    if (msg.ok) {
      bridge.send("getSettings");
      showToast("success", IME_I18N.t("settings.cookiesValidated"));
    } else {
      els.setSid.value = "";
      els.setSls.value = "";
      els.setSp.value = "";
      showSettingsAuthError(loginErrorText(msg) || IME_I18N.t("settings.validationFailed"));
    }
    return;
  }

  setLoginBusy(false);
  els.btnSteamLogin.disabled = false;
  if (msg.ok) {
    els.signinError.classList.add("hidden");
    els.inpSessionid.value = "";
    els.inpSteamLoginSecure.value = "";
    els.inpSteamParental.value = "";
  } else {
    showLoginError(loginErrorText(msg) || IME_I18N.t("settings.validationFailed"));
  }
}

els.btnLoginSubmit.addEventListener("click", () => {
  const sessionid = els.inpSessionid.value.trim();
  const steamLoginSecure = els.inpSteamLoginSecure.value.trim();
  const steamparental = els.inpSteamParental.value.trim();

  if (!sessionid || !steamLoginSecure) {
    showLoginError(IME_I18N.t("signin.required"));
    return;
  }

  els.signinError.classList.add("hidden");
  setLoginBusy(true);
  loginOrigin = "signin";
  bridge.send("login", { sessionid: sessionid, steamLoginSecure: steamLoginSecure, steamparental: steamparental });
});

function onLoginCancelled() {
  // The user closed the embedded Steam sign-in panel without signing in:
  // neutral state — nothing was validated or changed.
  loginOrigin = null;
  els.btnSteamLogin.disabled = false;
  setLoginBusy(false);
  showToast("info", IME_I18N.t("signin.closed"));
}

els.btnSteamLogin.addEventListener("click", () => {
  els.signinError.classList.add("hidden");
  els.btnSteamLogin.disabled = true;
  loginOrigin = "signin";
  bridge.send("openSteamLogin");
});

/* Collapsible "paste cookies manually" section — starts collapsed so the
   sign-in card stays small; the divider itself is the toggle. The height
   animation is pure CSS (grid-template-rows 0fr → 1fr); inert keeps the
   hidden fields out of the tab order while collapsed. */
function setPasteOpen(open) {
  els.pasteSection.classList.toggle("open", open);
  els.pasteSection.inert = !open;
  els.btnPasteToggle.classList.toggle("open", open);
  els.btnPasteToggle.setAttribute("aria-expanded", open ? "true" : "false");
}

els.btnPasteToggle.addEventListener("click", () => {
  setPasteOpen(!els.pasteSection.classList.contains("open"));
});

/* Collapsible cookie sign-in section in Settings — starts collapsed so the
   heading never surprises; the heading button is the toggle (same
   grid-rows + inert pattern as the paste accordion above). */
function setAuthOpen(open) {
  els.authSection.classList.toggle("open", open);
  els.authSection.inert = !open;
  els.btnAuthToggle.classList.toggle("open", open);
  els.btnAuthToggle.setAttribute("aria-expanded", open ? "true" : "false");
}

els.btnAuthToggle.addEventListener("click", () => {
  setAuthOpen(!els.authSection.classList.contains("open"));
});

els.lnkLoginHelp.addEventListener("click", (e) => {
  e.preventDefault();
  bridge.send("openExternal", { url: "https://github.com/Sjosch24/idle-master-extended-modern/wiki/Login-methods" });
});

/* ---------- Settings dialog (mirrors the original Archivo > Configuración) ---------- */
let settingsOpen = false;
let savedLanguageSetting = "";   // last language value confirmed by the host

function currentMode() {
  const checked = document.querySelector('input[name="set-mode"]:checked');
  return checked ? checked.value : "fast";
}

function showSettingsAuthError(text) {
  els.setAuthError.textContent = text;
  els.setAuthError.classList.remove("hidden");
}

function onSettings(msg) {
  els.setMinTray.checked = !!msg.minToTray;
  els.setIgnoreClient.checked = !!msg.ignoreclient;
  els.setShowUsername.checked = !!msg.showUsername;
  els.setNoSleep.checked = !!msg.noSleep;
  els.setShutdown.checked = !!msg.shutdownOnDone;
  els.setIdleOnlyPlayed.checked = !!msg.idleOnlyPlayed;

  // Same precedence as the original frmSettings_Load: fastMode is checked
  // first, so the factory defaults (fastMode and OneThenMany both true,
  // like the original) display "Fast mode". Accepting with it checked then
  // clears OneThenMany, exactly like the original's OK button.
  const mode = msg.fastMode ? "fast"
    : msg.oneThenMany ? "onethenmany"
    : msg.onlyOneGameIdle ? "one"
    : "manythenone";
  const modeInput = document.getElementById("set-mode-" + mode);
  if (modeInput) modeInput.checked = true;

  const sortId = msg.sort === "mostcards" ? "set-sort-most"
    : msg.sort === "leastcards" ? "set-sort-least"
    : "set-sort-default";
  const sortInput = document.getElementById(sortId);
  if (sortInput) sortInput.checked = true;

  els.setSid.value = msg.sessionid || "";
  els.setSls.value = msg.steamLoginSecure || "";
  els.setSp.value = msg.steamparental || "";
  els.setSid.type = "password";
  els.setSls.type = "password";
  els.setSp.type = "password";
  els.setAuthError.classList.add("hidden");

  savedAccent = ACCENTS.indexOf(msg.accent) !== -1 ? msg.accent : "blue";
  applyAccent(savedAccent);

  savedLanguageSetting = msg.language || "";
  if (els.setLanguage) els.setLanguage.value = savedLanguageSetting;
}

/* Builds the language dropdown: "System default" (translated) plus the
   legacy list of languages, each labelled in its own native name. */
function buildLanguageOptions() {
  if (!els.setLanguage) return;
  const previous = els.setLanguage.value;
  els.setLanguage.innerHTML = "";

  const sys = document.createElement("option");
  sys.value = "";
  sys.textContent = IME_I18N.t("settings.languageSystem");
  els.setLanguage.appendChild(sys);

  IME_I18N.languages.forEach(function (lang) {
    const opt = document.createElement("option");
    opt.value = lang[0];                       // stored settings value
    opt.textContent = IME_I18N.nativeName(lang[1]); // native label
    els.setLanguage.appendChild(opt);
  });

  if (previous) els.setLanguage.value = previous;
}

buildLanguageOptions();

/* Changing the dropdown previews the language immediately; Accept
   persists it, Cancel/X reverts (see closeSettings). */
if (els.setLanguage) {
  els.setLanguage.addEventListener("change", () => {
    IME_I18N.applySetting(els.setLanguage.value);
  });
}

/* Re-render every piece of dynamic content when the language changes.
   Static DOM is already re-translated by applyI18n before this runs. */
IME_I18N.onChange(function () {
  // The dropdown's "System default" option label is translated.
  buildLanguageOptions();

  // Cards bake localized strings in at build time (tooltips, IDLE badge,
  // chips): drop the grid and let updateView rebuild it in the new language.
  els.grid.innerHTML = "";
  cards.clear();

  updateView(null);

  // Transient button labels — only while not busy.
  if (!els.btnLoginSubmit.disabled) els.btnLoginSubmit.textContent = IME_I18N.t("signin.validate");
  if (!els.btnAuthUpdate.disabled) els.btnAuthUpdate.textContent = IME_I18N.t("settings.authUpdate");

  // An open info bubble re-renders in place.
  if (eventPop && bubbleGame) {
    const bodyEl = eventPop.querySelector(".ev-body");
    if (bodyEl) bodyEl.innerHTML = gameBodyHtml(bubbleGame, badgeCardCache.get(bubbleGame.appId) || null);
  }
});

function openSettings() {
  settingsOpen = true;
  els.settingsOverlay.classList.remove("hidden");
  bridge.send("getSettings");
}

function closeSettings() {
  settingsOpen = false;
  els.settingsOverlay.classList.add("hidden");
  // Discard an unsaved swatch preview (Cancel / X path).
  applyAccent(savedAccent);
  // Discard an unsaved language preview the same way.
  if (els.setLanguage && els.setLanguage.value !== savedLanguageSetting) {
    els.setLanguage.value = savedLanguageSetting;
    IME_I18N.applySetting(savedLanguageSetting);
  }
}

els.btnSettings.addEventListener("click", openSettings);
els.btnSettingsClose.addEventListener("click", closeSettings);
els.btnSettingsCancel.addEventListener("click", closeSettings);

els.btnSettingsAccept.addEventListener("click", () => {
  savedAccent = previewAccent;
  savedLanguageSetting = els.setLanguage ? els.setLanguage.value : savedLanguageSetting;
  bridge.send("saveSettings", {
    sort: (document.querySelector('input[name="set-sort"]:checked') || {}).value || "default",
    mode: currentMode(),
    minToTray: els.setMinTray.checked,
    ignoreclient: els.setIgnoreClient.checked,
    showUsername: els.setShowUsername.checked,
    noSleep: els.setNoSleep.checked,
    shutdownOnDone: els.setShutdown.checked,
    idleOnlyPlayed: els.setIdleOnlyPlayed.checked,
    accent: previewAccent,
    language: savedLanguageSetting
  });
  closeSettings();
});

els.btnAuthUpdate.addEventListener("click", () => {
  const sessionid = els.setSid.value.trim();
  const steamLoginSecure = els.setSls.value.trim();
  const steamparental = els.setSp.value.trim();

  if (!sessionid || !steamLoginSecure) {
    showSettingsAuthError(IME_I18N.t("signin.required"));
    return;
  }

  els.setAuthError.classList.add("hidden");
  els.btnAuthUpdate.disabled = true;
  els.btnAuthUpdate.textContent = IME_I18N.t("signin.validating");
  loginOrigin = "settings";
  bridge.send("login", {
    sessionid: sessionid,
    steamLoginSecure: steamLoginSecure,
    steamparental: steamparental
  });
});

els.lnkAppData.addEventListener("click", (e) => {
  e.preventDefault();
  bridge.send("openAppData");
});

els.lnkWiki.addEventListener("click", (e) => {
  e.preventDefault();
  bridge.send("openExternal", { url: "https://github.com/Sjosch24/idle-master-extended-modern/wiki" });
});

els.btnShutdownAbort.addEventListener("click", () => {
  bridge.send("abortShutdown");
  els.shutdownOverlay.classList.add("hidden");
});

/* ---------- Keyboard shortcuts ---------- */
document.addEventListener("keydown", (e) => {
  const tag = (e.target && e.target.tagName ? e.target.tagName : "").toLowerCase();
  const typing = tag === "input" || tag === "textarea";

  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "a") {
    if (typing || settingsOpen) return;
    e.preventDefault();
    els.btnSelectAll.click();
  } else if (e.key === "Escape") {
    // Typing wins first: a stray Escape must never discard form drafts.
    if (typing) return;
    if (settingsOpen) {
      closeSettings();
      return;
    }
    els.btnSelectNone.click();
  }
});

/* ---------- Initial paint ---------- */
updateView(null);