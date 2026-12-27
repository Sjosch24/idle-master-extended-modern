# Idle Master Extended Modern

A fork of **Idle Master Extended**, rebuilt on a modern stack.

It does what the original did: figure out which of your [Steam](https://store.steampowered.com/) games still have [Trading Card](https://steamcommunity.com/tradingcards/) drops left, then idle each game until the cards drop.

## What's new

- **WebView2 web interface**: the legacy WinForms UI is replaced by an HTML/JS/CSS app rendered in an embedded WebView2 (Chromium) view.
- **Steam sign-in inside the app**: you can sign in to Steam directly in the app window; the cookie-based session is captured automatically. Manual cookie pasting still works as a fallback.
- **Encrypted credential storage**: Steam cookies are encrypted at rest with Windows DPAPI (current-user scope) instead of stored in plaintext. Settings from earlier builds are migrated on first start.
- **25 languages**: full i18n with 25 bundled languages.
- **Flexible view modes**: browse your games as cards in several sizes, or as a compact list. Your choice is remembered locally.
- **Themes and new branding**: light/dark themes and a fresh identity for *Idle Master Extended Modern*.
- **Original engine preserved**: idling, badge and statistics logic mirrors the original Idle Master Extended, so behaviour stays compatible.

## Credits

This project is a derivative work. All credit belongs to its authors:

- **[Idle Master Extended](https://github.com/jonas-med-ett-s/idle_master_extended)** by **[Jonas Nilson](https://github.com/jonas-med-ett-s)**: the direct base of this fork (the upstream project is now archived).
- **[Idle Master](https://github.com/jshackles/idle_master)** by **[jshackles](https://github.com/jshackles)**: Idle Master Extended is a fork of this project.
- **Stumpokapow**: the original Idle Master code this whole lineage derives from.

*Idle Master Extended Modern* adds the WebView2 UI, in-window sign-in, i18n and the new view modes on top of that base, while keeping the original idling logic intact. It's built in C# with WebView2, Steamworks.NET and CSteamworks.

## License

Released under the **GNU General Public License v2.0**, inherited from the original project. See [LICENSE](./LICENSE).