# Privacy

Last updated: 2026-12-14

AI Usage Tray is a Windows app that shows the quota of your AI subscriptions. It has no telemetry, no analytics, and no accounts of its own. This page lists what the app keeps on your computer, where it connects, and what the optional remote view sends and stores.

## What stays on your computer

The app keeps its data in `%LOCALAPPDATA%\AIUsageTray`:

- `settings.json`: your settings, including the private write id of the remote view.
- `history\`: usage history built from the Claude Code, Codex, and Antigravity session logs on your computer: time, account, model, token counts, and estimated cost. The history holds no prompt text. History is kept for 730 days by default. You can change that or delete the history in **Settings**.
- `cache\` and other state files: the last quota readings, including the account email and plan that a provider returns.
- `logs\`: daily app logs. The app keeps the last 14.

The Copilot token, the Z.AI API keys, and the OpenAI Admin keys are stored in Windows Credential Manager. The app does not store Claude or Codex credentials. It uses the config folder that each account already has.

To remove everything, first remove Copilot, Z.AI, and OpenAI API in **Settings > Accounts**, which deletes their stored keys. Then uninstall the app and delete `%LOCALAPPDATA%\AIUsageTray`.

## Where the app connects

- **Your AI providers**: `api.anthropic.com` for Claude, `api.github.com` for Copilot, `api.z.ai` for Z.AI, and `api.openai.com` for OpenAI API organizations. Codex and Antigravity are read through their own command-line tools on your computer.
- **GitHub, for updates**: every 6 hours the app asks `api.github.com` for the latest release of this repository. When you install an update, it downloads the release files from GitHub. You can turn off **Check for updates automatically** in **Settings**.
- **GitHub, for model prices**: once a day the app downloads the public LiteLLM price list from `raw.githubusercontent.com` to estimate costs.
- **The remote view relay**, only when you turn on remote view.

## Remote view

Remote view is off by default. When you turn it on in **Settings**, the app sends a snapshot to the relay after each refresh, at most once a minute. The snapshot holds, for each account you selected under **Accounts shown**: the provider, the nickname you gave the account, the plan, the usage percentages and reset times, reset credits, and your alert settings. For an OpenAI API organization it also holds the spend of the month, the budget, and the names of API keys and projects with the spend of each. New accounts are selected automatically. It does not hold tokens, passwords, emails, or folder paths. The nickname is free text, so keep it free of personal details you do not want to share.

**Share usage on the remote view** is a second, separate setting, also off by default. When it is on, the app also sends a usage report: token counts, request counts, and estimated cost per day and per hour, by account nickname and model, with your time zone.

Anyone who has the share link can see the snapshot and, if you share it, the usage report. The link carries a read id that cannot change the data. Only your app holds the write id.

### The built-in relay

The built-in relay runs at `ai.yaaps.net`, on a server that the developer of AI Usage Tray operates. It stores:

- the latest snapshot and usage report for each link, for 7 days after the last upload;
- the push subscription of each browser that turns on alerts, until its link expires or the browser turns alerts off.

The relay uses your IP address only to limit request rates, in memory, and does not write it to disk. The relay does not log requests. The relay sits behind Cloudflare, which can process IP addresses and request data under its own [privacy policy](https://www.cloudflare.com/privacypolicy/).

To use your own relay instead, see [remote/server/README.md](../remote/server/README.md).

### The remote view page

The page loads nothing from other sites and sets no cookies. It saves your theme, display choices, account order, and the last link you opened in the browser's local storage.

Alerts are optional. When you turn them on, your browser's push service (Google, Apple, Mozilla, or Microsoft) delivers them. An alert holds the account nickname, the usage window, and the percentage, and it is encrypted on its way through the push service.

### Delete shared data

- Turn off remote view in **Settings**. The app deletes the snapshot, the usage report, and the alert subscriptions from the relay. If the relay cannot be reached, the data expires after 7 days.
- Turn off **Share usage on the remote view** to delete only the usage report. The app retries until the relay confirms.
- Create a new link to delete the data behind the old link.

## Contact

Ask questions or report a privacy problem in [GitHub issues](https://github.com/ShlomiPorush/ai-usage-tray/issues).
