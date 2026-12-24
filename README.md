# AI Usage Tray <img src="src/costats.App/Resources/tray-icon.ico" width="20" height="20" alt="icon" />

A lightweight Windows tray app that shows, behind **one icon**, the live quota of several AI coding subscriptions:

- **Any number of Claude subscriptions** (5-hour and weekly windows), each via its own local OAuth profile
- **Any number of OpenAI / ChatGPT Codex accounts**, each with its own `CODEX_HOME`
- **Z.AI / GLM** coding plan (optional, API key)
- **OpenAI API** organizations: spend this month, by API key, against an optional budget (optional, Admin key)
- **GitHub Copilot** (optional, experimental, personal access token)
- **Google Antigravity** (optional, through the official `agy` CLI; see [docs/ANTIGRAVITY.md](docs/ANTIGRAVITY.md))

> **This is a fork of [fmdz387/costats](https://github.com/fmdz387/costats)** (MIT).
> It keeps costats' architecture and UI but changes what is monitored and how.
> See [What's different from upstream](#whats-different-from-upstream) and [Credits & license](#credits--license).

<p align="center">
  <img src="assets/dark-mode.png" alt="widget, dark mode" width="330" />
  <img src="assets/light-mode.png" alt="widget, light mode" width="330" />
</p>

<p align="center">
  <img src="assets/automation-schedule.png" alt="daily schedule for automatic five-hour window starts" width="380" />
</p>
<p align="center"><sub>Automatic five-hour window starts are opt-in and can be limited to a local-time schedule.</sub></p>

<p align="center">
  <img src="assets/usage-dashboard.png" alt="usage dashboard" width="680" />
</p>
<p align="center"><sub>Usage dashboard: cost and tokens over the last 30 days, per provider, model or day.</sub></p>

## Features
- Tray icon shows the worst window's percentage as a number; Settings can display either used or remaining quota, with matching numbers and bars across desktop surfaces and the default remote view.
- **Four usage levels everywhere**, derived from the canonical used percentage: green when capacity is available, yellow and orange as quota runs down, and red near exhaustion. The same state is preserved when remaining quota is displayed.
- Percentages are shown as quiet tinted pills, so a calm account stays calm and a hot one stands out.
- On Windows 11 the icon is placed on the taskbar instead of the hidden overflow the first time it appears. If you later move it back into the overflow, that choice is kept.
- Hovering the icon opens a popup next to it listing every account, one line each with a status dot.
- An optional always-on floating panel reuses those status rows and lets you choose which accounts stay visible.
- The widget (click the icon or `Ctrl+Alt+U`) opens on an overview of all accounts, sized to fit them; click a card for details.
- **Usage dashboard** (tray menu → **Usage stats**, or the chart button in the widget): token and cost analytics read from the local Claude Code, Codex and Antigravity logs, over the past 24 hours (hour by hour) or the last 7, 30 or 90 days. Cost is priced at the published OpenAI, Anthropic and Google Gemini API rates, so it answers "what would this have cost without a subscription". Filter by account, break the range down by model or by day (by hour for the past 24 hours), and see an account's cost in its detail view in the widget, with a link that opens the dashboard already filtered to it.
- **Codex resets**: view every available reset with its description, expiry date and days remaining inside the widget, choose a specific reset and confirm its use. An information notice appears when a reset expires within 7 days. Click the reset chip in the web viewer for the full details. Incomplete lists cannot be redeemed. Requires Codex 0.154.0 or newer for redemption.
- Model-scoped limits reported by Claude (e.g. the Fable weekly limit) shown per account.
- Plan chips for Claude (`Max 5x`, `Max 20x`, `Pro`...) and Codex (`Plus`, `Pro Lite`...).
- Optional primary account (star in Settings): drives the tray icon and is pinned to the top of the overview.
- **Scheduled five-hour window starts**: opt in per account, then limit automatic activation to local daily hours so an expired window can start before your workday. If the PC wakes during the schedule, the app catches up immediately.
- **Warm stone light theme and two dark styles** (neutral charcoal by default, or the original blue steel), following the Windows theme by default.
- Providers managed in Settings as a table with add/edit dialogs; changes apply without restarting.
- **Move to another computer**: Settings → General → **Export settings** writes your accounts and preferences to a JSON file; **Import settings** on the other computer applies them at once. API keys, tokens and the remote view link are not included, and account folders under your user profile are moved to the new profile automatically.
- Optional reset countdowns on the overview cards; daily / 30-day cost estimates where the provider supplies them.
- Optional remote view: see your usage from a phone via a private link: one checkbox, no setup (self-hosting possible). Once it is on, a globe button in the widget opens the link straight away.
- Self-update from this repository's releases (winget installs update through winget instead).

## Install / set up
**One-step PowerShell** (downloads the latest [release](https://github.com/ShlomiPorush/ai-usage-tray/releases/latest), installs per-user to `%LOCALAPPDATA%\AIUsageTray\app`, adds a Start Menu shortcut):
```powershell
iwr -useb https://raw.githubusercontent.com/ShlomiPorush/ai-usage-tray/main/scripts/install.ps1 | iex
```

**winget** (the package `AIUsageTray.AIUsageTray` is awaiting approval in the winget community repository; until `winget install` finds it, use the PowerShell installer above):
```powershell
winget install AIUsageTray.AIUsageTray
winget upgrade AIUsageTray.AIUsageTray
winget uninstall AIUsageTray.AIUsageTray
```
A winget install is updated by winget, not by the app's built-in updater. When a new version is out, the app tells you and shows the `winget upgrade` command. A new version can take a day or two to reach winget after it appears on the Releases page.

**Manual:** download `ai-usage-tray-win-x64-vX.Y.Z.zip` (or `arm64`) from [Releases](https://github.com/ShlomiPorush/ai-usage-tray/releases), verify the `.sha256`, extract and run `AIUsageTray.exe`. Builds are self-contained (no .NET runtime needed) and not code-signed, so SmartScreen may warn.

**From source:** see **Build** below.

Then follow **[docs/WINDOWS-SETUP.md](docs/WINDOWS-SETUP.md)** for the step-by-step account setup:

1. Out of the box the app monitors the standard `~/.claude` (Claude Code login) and `~/.codex` (Codex CLI login) profiles. If you use both tools, it shows data immediately.
2. To monitor more accounts, open Settings → Accounts → **+ Add account**, pick the provider and fill in the fields it asks for: a display name and profile folder (with a folder picker) for Claude/Codex, an API key or token for Z.AI/Copilot, and the check interval for Antigravity. Sign in to extra accounts with the official CLI inside their folder (`CLAUDE_CONFIG_DIR=<dir> claude` / `CODEX_HOME=<dir> codex login`).
3. Changes apply immediately, no restart needed. Each row has **Edit**, **✕** (remove) and a star to mark the primary account.

## Configuration
Settings, logs and caches are stored in `%LOCALAPPDATA%\AIUsageTray` (for example `settings.json` and `logs\`), next to the installed `app` folder. Versions up to 2.18 used `%LOCALAPPDATA%\costats`; the first start of a newer version moves that data over by itself, never overwriting anything already in the new folder, and removes the old folder once it is empty.

**Debug logging** (Settings > General, off by default) writes a detailed log of everything the app does to `%LOCALAPPDATA%\AIUsageTray\logs\debug\`, next to the normal log, to help find a problem. It takes effect immediately, turns itself off after 7 days, and the debug log is deleted when it turns off. It never contains tokens, API keys or the remote view link, and it is not part of a settings export.

The export file (`ai-usage-tray-settings.json`) carries the same settings minus everything tied to one machine or secret: the Z.AI keys and Copilot token, OpenAI API organizations, the remote view write id, onboarding state and the floating panel size. Importing keeps those values as they are on the target computer; if remote view is on and the target has no link yet, a new one is created. Account folders that do not exist after the move are still imported and listed, so you can sign in with **Relogin** or pick the right folder with **Edit**.

| Setting | Default | Meaning |
|---|---|---|
| `RefreshMinutes` | `5` | Background polling interval |
| `HotkeyEnabled` | `true` | Register the global widget shortcut |
| `Hotkey` | `Ctrl+Alt+U` | Toggle the widget |
| `AutomaticUpdateChecksEnabled` | `true` | Check GitHub for updates in the background |
| `DebugLoggingEnabled` / `DebugLoggingEnabledAt` | `false` / empty | Detailed log in `logs\debug`; turns itself off 7 days after `DebugLoggingEnabledAt` (UTC). Not exported. |
| `StartAtLogin` | `false` | Registers `AiUsageTray` in the Run key |
| `Accounts[]` | one Claude (`~/.claude`) + one Codex (`~/.codex`) | Any mix of accounts: `Id`, `Type` (`claude`/`codex`), `DisplayName`, `ConfigDir`. Editable in Settings (add/remove). Legacy `OpenAiAccounts`/`ClaudeConfigDir` settings are migrated automatically. |
| Z.AI keys | empty | Coding-plan / pay-as-you-go keys. Set them in Settings → Accounts; they are stored in Windows Credential Manager, never in `settings.json`. |
| `CopilotEnabled` | `false` | Enable the Copilot provider |
| `AntigravityEnabled` / `AntigravityMinIntervalMinutes` | `false` / `15` | Enable the Google Antigravity provider, and the minimum minutes (5 to 240) between two checks, each of which starts `agy` briefly |
| `Theme` | `system` | `system` / `light` / `dark` |
| `DarkPalette` | `neutral-charcoal` | Dark style used whenever the theme is dark: `neutral-charcoal` or `blue-steel` |
| `PrimaryAccountId` | empty | Provider id whose status drives the tray icon |
| `ShowOverviewResetTimes` | `false` | Reset countdowns on overview cards |
| `ShowRemainingPercentages` | `false` | Show remaining rather than used quota in desktop numbers and progress bars; colours preserve the same capacity warning state |
| `ShowFloatingStatusPanel` | `false` | Show the movable always-on status panel with the same row design as the tray tooltip |
| `FloatingPanelHiddenProviderIds[]` | empty | Provider ids hidden only from the floating panel; new accounts remain visible by default |
| `Accounts[].AutoStartFiveHourWindow` / `AutoStartZaiFiveHourWindow` | `false` | Opt-in activation of the next observed five-hour window through the matching official CLI/profile, chosen per Claude or Codex account. GLM requires its coding-plan key. |
| `SessionActivationScheduleEnabled` | `false` | Restrict automatic five-hour window starts to a daily local-time schedule. Expired windows wait outside it and catch up when the PC wakes during it. |
| `SessionActivationScheduleStartHour` / `SessionActivationScheduleEndHour` | `6` / `18` | Start-inclusive and end-exclusive local hours. Overnight schedules are supported; matching hours pause automatic starts until corrected. |
| `RemoteViewEnabled` + `RemoteViewUploadUrl` / `RemoteViewPageUrl` | `false` / empty | Remote view (see below) |

`appsettings.json` (`Costats:Update`) controls updater infrastructure and release verification. Automatic checks can be switched off in Settings; manual checks remain available.

Configure automatic starts under **Settings -> Automation**. Provider toggles and the schedule default to off, and screenshot or test modes never trigger a live activation.

## Usage dashboard
Quota tells you how much of the subscription is gone; the usage dashboard tells you what you actually spent it on. Open it from the tray menu (**Usage stats**) or the chart button in the widget.

It reads the Claude Code and Codex session logs already on the machine (`~/.claude/projects`, `~/.codex/sessions` and any extra profile folders you configured), and, while Antigravity is enabled, the per-call records in its conversation databases (details in [docs/ANTIGRAVITY.md](docs/ANTIGRAVITY.md)), counts input, cached, cache-write and output tokens per model, and prices them at the published API list rates. The headline number is an estimated API value, not your subscription bill, and is normally far more than a subscription costs. Nothing is uploaded and no provider API is called: this is a local read of local files, cached incrementally so repeat opens are fast. The only network request is a once-a-day download of the public [LiteLLM price list](https://github.com/BerriAI/litellm/blob/main/model_prices_and_context_window.json), so newly released models are priced without waiting for an app update; nothing about you or your usage is sent with it. Settings shows the current cache size and provides a clear-cache action; the next report after clearing performs a slower full scan.

**Usage history.** Claude Code deletes its transcripts after 30 days, so the app saves the token counts it reads into `%LOCALAPPDATA%\AIUsageTray\history` (token and request counts, model ids, account nicknames and times; never message content or paths). Reports keep showing usage after its logs are gone, for as long as **Keep usage history** in Settings allows, and **Delete history** there removes all of it. Claude requests are also saved one by one, by the message and request ids Claude Code logs, in `claude-requests.db` in the same folder. A Claude request logged after the first history sync of a version that saves requests this way is counted once and kept, whatever happens to its log file: copied or moved to another account's folder, an account's folder changed in Settings, an account removed or added again, or the log deleted. Requests that were in the logs at that first sync keep counting where they were saved, even when their logs move. Limits: usage saved before that first sync otherwise behaves as before, so a deleted log that is restored into another account's folder can still be counted twice; running an older version of the app afterwards can count Claude usage twice; usage counted twice in the past stays in the history; if `claude-requests.db` and its backup copy are both damaged, the requests saved in it are left out and new ones are not saved until the damaged files are deleted, while usage still in the logs keeps showing. Codex and Antigravity usage, and Claude log lines without a request id, are saved exactly as before. If **Delete history** cannot remove every file (another program holds one, say), the deleted usage is hidden at once and saving goes on; Settings asks you to try again, which removes what was left.

Pick a range (past 24 hours, 7, 30 or 90 days), filter by account, and read the per-provider split, the chart and a breakdown table you can switch between model and day, or model and hour for the past 24 hours. Prices come from that list, with a copy bundled in the app for when it cannot be reached. Models no price list covers are counted in tokens and called out instead of being silently treated as free. You can price them yourself, or correct any listed price, with `%LOCALAPPDATA%\costats\pricing.json`, a flat map of model id to USD per million tokens that always wins:

```json
{ "some-new-model": { "input": 0.2, "cachedInput": 0.02, "cacheWrite5m": 0.25, "output": 1.2 } }
```

## Remote view (phone / web)
Optional and off by default. Enable it in Settings → Remote view and press **Copy link**: that's the whole setup. After each refresh the app uploads a small snapshot (provider, account nickname, plan, usage percentages and reset times, and for OpenAI API organizations the spend with key and project names; never tokens or folder paths) to the built-in relay. A private write id authorises uploads, while the share link carries a one-way derived read id that cannot overwrite data. Anyone with the link can view the data. Entries expire server-side after 7 days without updates, so data from uninstalled apps cleans itself up. The built-in relay runs at [ai.yaaps.net](https://ai.yaaps.net), and the page can be installed as an app (PWA) straight from the browser.

Live demo: [https://ai.yaaps.net/?id=demo](https://ai.yaaps.net/?id=demo) (sample data, no account needed).

Self-hosting is optional: pull the published SQLite-backed container from GitHub Container Registry ([remote/server/README.md](remote/server/README.md), serves both page and API) or host the page separately ([web/README.md](web/README.md)), then override `RemoteViewUploadUrl` / `RemoteViewPageUrl` in `settings.json`. Both must be https (or http on localhost); an override that is not stops remote view entirely instead of falling back to the built-in relay, so a typo can never send your snapshot somewhere you did not choose. Clear the value to go back to the built-in relay. The previous Cloudflare Worker remains documented as a temporary rollback option.

## Data sources & privacy
- **OpenAI / Codex**: the official local `codex app-server` JSON-RPC method `account/rateLimits/read`, one short-lived process per account. The app never reads or copies account tokens; Codex owns authentication and refresh.
- **Claude**: Anthropic's OAuth usage endpoint using the isolated profile's token. This is not a documented public API and may change.
- **Z.AI**: `api.z.ai` usage endpoints with a Bearer token.
- **OpenAI API**: `api.openai.com` organization costs, projects and key names, read-only, with an organization Admin key.
- **Copilot**: unofficial GitHub endpoint; token stored in Windows Credential Manager.
- **Google Antigravity**: the official `agy` CLI, asked for its quota with `agy -p /usage` at most once per the interval you choose. No token is read and the `agy` settings are not changed. When remote view is on, Antigravity is published like the other accounts: quota only, never an email. Details in [docs/ANTIGRAVITY.md](docs/ANTIGRAVITY.md).
- **Optional window activation**: the app uses each provider's official CLI/profile only after you opt in. Codex starts through an isolated read-only prompt with web and shell tools disabled; Claude and GLM receive a minimal prompt. The schedule controls when these starts may happen.
- No telemetry. Besides the provider APIs above, the app connects only to GitHub for update checks and model prices, and to the remote view relay when you turn it on. Local credential files and the profile folders are git-ignored.

The full privacy statement is in [docs/PRIVACY.md](docs/PRIVACY.md).

## What's different from upstream
Compared with `fmdz387/costats` v1.4.6 (the fork point):

| Area | costats (upstream) | AI Usage Tray (this fork) |
|---|---|---|
| OpenAI / Codex | One account, reads `~/.codex/auth.json` + OAuth endpoint, log-based estimates | **Any number of accounts** via `codex app-server`, separate `CODEX_HOME`s, account selector, editable in Settings |
| Claude | Claude Code usage from local logs; multiple profiles only through the external `multicc` tool | **Any number of Claude subscriptions** through per-account OAuth profiles (`ClaudeSubscriptionSource`), including model-scoped limits |
| Z.AI / GLM | not available | New provider (`ZaiUsageSource`) |
| UI | Fixed tabs per provider, static tray icon | Overview-first widget, dynamic tray icon (colour + used %), hover popup with per-account status dots, warm stone light theme with neutral charcoal or blue steel dark styles, four-level usage colours, primary account, scheduled five-hour window starts |
| Usage analytics | Insights card CLI only | Built-in usage dashboard: tokens and API-rate cost from the local logs, per provider / account / model / day |
| Tests | none | `tests/costats.Core.Tests` (xunit) covering the new sources, parsers and tray composer |
| Settings | Fixed sections per provider | Providers table with add/edit dialogs; account changes apply live (`AccountSourceRegistry`) without a restart |
| Self-update | from `fmdz387/costats` | from this fork; updater/installer expect `AIUsageTray.exe` and `ai-usage-tray-win-*` assets |
| Branding | `costats.App.exe`, product "costats" | `AIUsageTray.exe`, product "AI Usage Tray", own version line |

## Build
Requires a .NET SDK that supports `net10.0-windows`. Version is centralised in `src/Directory.Build.props` (`VersionPrefix`).

```powershell
dotnet build .\costats.sln -c Release
dotnet test  .\costats.sln -c Release
.\scripts\publish.ps1          # portable single-file x64 + arm64 ZIPs with .sha256
```

## Insights Card CLI
`tools/insights-cli` is inherited unchanged from upstream (`npx costats ccinsights`, renders a Claude Code Insights card). See [tools/insights-cli/README.md](tools/insights-cli/README.md).

## Credits & license

- **Original project**: [costats](https://github.com/fmdz387/costats) by **fmdz**: base architecture, UI, updater, packaging and the insights CLI.
- **Multi-account foundation (v1.2.0)**: **[Yoav Yechiam](https://github.com/product-alliance)** / [Product Alliance](https://product-alliance.com): original multi-account OpenAI/Codex and Claude subscription monitor design that this fork extends.
- **Fork modifications** (multi-account Codex via app-server, Claude subscription source, Z.AI, dynamic tray icon, tests): **Shlomi Porush**.
- Licensed under the **MIT License**, see [LICENSE](LICENSE), which retains both upstream copyright notices.
- macOS/Linux alternative: [CodexBar](https://github.com/steipete/CodexBar).
