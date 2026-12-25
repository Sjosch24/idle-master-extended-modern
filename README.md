# 🚀 Idle Master Extended Modern

A modernized, community-driven fork of **Idle Master Extended**.

It does what the original did — work out which of your [Steam](https://store.steampowered.com/) games still have [Trading Card](https://steamcommunity.com/tradingcards/) drops left, then idle each game so the cards drop — but rebuilt on a modern stack.

## ✨ What's new

- 🖥️ **WebView2 web interface** — the front-end is a modern HTML/JS/CSS app rendered inside an embedded WebView2 (Chromium) view, replacing the legacy WinForms UI.
- 🔐 **In-window Steam sign-in** — authenticate with Steam directly inside the app window; the cookie-based session is captured automatically for you (manual cookie pasting is kept as a fallback).
- 🔒 **Encrypted credential storage** — Steam sign-in cookies are encrypted at rest with Windows DPAPI (current-user scope) instead of being stored in plaintext; settings from earlier builds are migrated automatically on first start.
- 🌍 **25 languages** — full internationalization (i18n) with 25 bundled languages.
- 🃏 **Flexible view modes** — browse your games as cards in several sizes or as a compact list (segmented control; your choice is remembered locally).
- 🎨 **Themes & refreshed branding** — light/dark themes and a new identity for *Idle Master Extended Modern*.
- 🧩 **Original engine preserved** — the idling, badge and statistics logic mirrors the original Idle Master Extended, so behaviour stays compatible.

## 🙏 Credits & lineage

This project is a **derivative work**. All credit belongs to its authors:

- **[Idle Master Extended](https://github.com/jonas-med-ett-s/idle_master_extended)** by **[Jonas Nilson](https://github.com/jonas-med-ett-s)** — the direct base of this fork (the upstream project is now archived).
- **[Idle Master](https://github.com/jshackles/idle_master)** by **[jshackles](https://github.com/jshackles)** — Idle Master Extended is a fork of this project.
- **Stumpokapow** — the original Idle Master code this whole lineage derives from.

*Idle Master Extended Modern* layers a WebView2 web UI, in-window sign-in, i18n and new view modes on top of that base while keeping the original idling logic intact. It is built in C# with WebView2, Steamworks.NET and CSteamworks.

## 📄 License

Released under the **GNU General Public License v2.0**, inherited from the original project — see [LICENSE](./LICENSE).