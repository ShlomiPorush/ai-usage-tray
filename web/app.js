// AI Usage Tray - remote view.
// Reads ?id=<32 hex> from the URL, fetches {apiBase}/u/{id} and renders one card
// per account. Refetches every 60s; relative times re-render every 30s.
// Without an id it shows a landing page (see start()).
// ?id=demo is the one exception: a public sample payload built by the worker.

// The payload uses the product terms "used" and "remaining". The browser
// keeps its older "left" storage value so existing explicit overrides survive.
function resolvePercentMode(storedMode, remoteDisplayMode) {
  if (storedMode === "left" || storedMode === "used") return storedMode;
  return remoteDisplayMode === "remaining" ? "left" : "used";
}

function formatUsd(usd) {
  var value = Number(usd.toFixed(8));
  if (value > 0 && value < 0.01) return "<$0.01";
  var cents = Math.round(Number((value * 100).toFixed(6)));
  return "$" + (cents / 100).toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

function spendSummary(spend, percentMode) {
  if (typeof spend.budgetUsd !== "number") return formatUsd(spend.usedUsd) + " used this month";
  return percentMode === "left"
    ? formatUsd(Math.max(0, spend.budgetUsd - spend.usedUsd)) + " of " + formatUsd(spend.budgetUsd) + " remaining this month"
    : formatUsd(spend.usedUsd) + " of " + formatUsd(spend.budgetUsd) + " used this month";
}

function hasEnabledAlertAccounts(data) {
  return Array.isArray(data && data.accounts) && data.accounts.some(function (account) {
    return account && account.alert && account.alert.enabled === true;
  });
}

function resolveNotificationControl(options) {
  if (!options.supported || (!options.alertsConfigured && !options.subscribed)) {
    return {
      disabled: true,
      label: "",
      state: "hidden",
      testEnabled: false,
      testVisible: false,
      title: "",
      visible: false
    };
  }
  if (options.subscribed) {
    return {
      disabled: false,
      label: "Disable alerts",
      state: "on",
      testEnabled: options.permission === "granted",
      testVisible: true,
      title: options.alertsConfigured
        ? "Browser alerts are on. Click to turn them off."
        : "Browser alerts are subscribed but account alerts are paused. Click to turn them off.",
      visible: true
    };
  }
  if (options.permission === "denied") {
    return {
      disabled: true,
      label: "Alerts blocked",
      state: "blocked",
      testEnabled: false,
      testVisible: false,
      title: "Notifications are blocked in this browser's site settings.",
      visible: true
    };
  }
  if (!options.pushReady) {
    return {
      disabled: true,
      label: "Alerts unavailable",
      state: "unavailable",
      testEnabled: false,
      testVisible: false,
      title: "Browser alerts are not configured on this server.",
      visible: true
    };
  }
  return {
    disabled: false,
    label: "Enable alerts",
    state: "off",
    testEnabled: false,
    testVisible: false,
    title: "Enable browser alerts on this device.",
    visible: true
  };
}

// --- device alerts -------------------------------------------------------
// A relay that answers /push/vapid-public-key with devicePreferences: true
// keeps each browser's own alert rules: per account on/off and threshold, and
// one switch for weekly reset alerts. These helpers are pure so the tests can
// load them without a DOM.

var DEFAULT_ALERT_THRESHOLD = 90;
// The relay refuses more account entries than this.
var MAX_ALERT_ACCOUNTS = 32;

function validAlertThreshold(value) {
  return Number.isInteger(value) && value >= 1 && value <= 100 ? value : DEFAULT_ALERT_THRESHOLD;
}

// What the viewer typed as a threshold: a whole number from 1 to 100, an
// optional "%" after it, or null. The desktop app takes the same range.
function parseAlertThreshold(text) {
  var match = /^\s*(\d{1,3})\s*%?\s*$/.exec(String(text));
  if (!match) return null;
  var value = Number(match[1]);
  return value >= 1 && value <= 100 ? value : null;
}

// One row per account in the snapshot. Device mode reads the stored rule (an
// account the device has no rule for is on at 90%); desktop mode starts from
// the desktop's own settings, so saving keeps what the device received so far.
function alertPanelRows(accounts, preferences, mode) {
  var rules = preferences && preferences.accounts ? preferences.accounts : {};
  return (Array.isArray(accounts) ? accounts : [])
    .filter(function (account) {
      return account && typeof account.id === "string" && account.id &&
        !(account.provider === "openai-api" && !account.alert);
    })
    .slice(0, MAX_ALERT_ACCOUNTS)
    .map(function (account) {
      var key = account.id.toLowerCase();
      var rule = { enabled: true, thresholdPercent: DEFAULT_ALERT_THRESHOLD };
      if (mode === "device" && Object.prototype.hasOwnProperty.call(rules, key)) {
        rule = rules[key];
      } else if (mode === "desktop" && account.alert) {
        rule = { enabled: account.alert.enabled === true, thresholdPercent: account.alert.thresholdPercent };
      }
      return {
        id: key,
        name: typeof account.name === "string" && account.name ? account.name : account.id,
        enabled: rule.enabled === true,
        thresholdPercent: validAlertThreshold(rule.thresholdPercent)
      };
    });
}

function alertResetChoice(accounts, preferences, mode) {
  if (mode === "device" && preferences) return preferences.resetAlerts === true;
  if (mode === "desktop") {
    return (Array.isArray(accounts) ? accounts : []).some(function (account) {
      return account && account.alert && account.alert.enabled === true && account.alert.resetEnabled === true;
    });
  }
  return true;
}

// The rows shown, plus the stored rules of accounts the snapshot does not list
// right now (an account hidden on the desktop for a while keeps its rule).
// A null-prototype map, so an account id like "__proto__" stays a key.
//
// A rule equal to the default (on at 90%) is left out: the relay applies the
// default to any account without a rule, so leaving it out changes nothing and
// keeps the 32 entries for choices that differ from it.
function preferencesFromRows(rows, resetAlerts, stored) {
  var accounts = Object.create(null);
  var seen = Object.create(null);
  var count = 0;
  var dropped = false;
  var add = function (key, rule) {
    if (seen[key]) return;
    seen[key] = true;
    var normalized = { enabled: rule.enabled === true, thresholdPercent: validAlertThreshold(rule.thresholdPercent) };
    if (normalized.enabled && normalized.thresholdPercent === DEFAULT_ALERT_THRESHOLD) return;
    if (count >= MAX_ALERT_ACCOUNTS) {
      dropped = true;
      return;
    }
    accounts[key] = normalized;
    count += 1;
  };
  rows.forEach(function (row) { add(row.id, row); });
  var kept = stored && stored.accounts ? stored.accounts : null;
  if (kept) {
    Object.keys(kept).forEach(function (key) {
      var rule = kept[key];
      if (rule && typeof rule === "object") add(key, rule);
    });
  }
  // More custom rules than the relay keeps: saving would drop one of them
  // without a word, so the caller refuses instead.
  if (dropped) return null;
  return { accounts: accounts, resetAlerts: resetAlerts === true };
}

// The relay refuses a revision more than this ahead of its clock, so a stored
// one beyond it is not a clock this page should follow.
var ALERT_REVISION_FUTURE_MS = 86400000;

// Each save carries a revision the relay compares, so a late retry of an
// older choice can never overwrite a newer one.
function nextAlertRevision(last, now) {
  return Math.max(Math.floor(now), (Number(last) || 0) + 1);
}

// Whether to build the next revision on the relay's stored one.
function adoptableAlertRevision(revision, now) {
  return Number.isSafeInteger(revision) && revision > 0 && revision <= now + ALERT_REVISION_FUTURE_MS;
}

// The relay did answer and refused: nothing was stored. Anything else (no
// answer, a 5xx) leaves the outcome unknown.
function isDefiniteRejection(error) {
  var status = error && error.status;
  return typeof status === "number" && status >= 400 && status < 500 && status !== 408;
}

function resolveDeviceAlertControl(options) {
  if (options.subscribed) {
    return {
      disabled: false,
      label: "Alert settings",
      state: "on",
      testEnabled: options.permission === "granted",
      testVisible: true,
      title: "Browser alerts are on. Open alert settings to change them or turn them off.",
      visible: true
    };
  }
  if (options.permission === "denied") {
    return {
      disabled: true,
      label: "Alerts blocked",
      state: "blocked",
      testEnabled: false,
      testVisible: false,
      title: "Notifications are blocked in this browser's site settings.",
      visible: true
    };
  }
  return {
    disabled: false,
    label: "Enable alerts",
    state: "off",
    testEnabled: false,
    testVisible: false,
    title: "Choose which usage alerts this device gets.",
    visible: true
  };
}

var HOME_SCREEN_CONTROL = {
  disabled: false,
  label: "Enable alerts",
  state: "install",
  testEnabled: false,
  testVisible: false,
  title: "Alerts on iPhone need the page on the Home Screen. Click to see how.",
  visible: true
};

var HOME_SCREEN_HELP = "On iPhone, alerts work only from the Home Screen. Tap Share, then Add to Home Screen, " +
  "open the page from there and click Enable alerts.";

function describeNotificationError(error) {
  var code = error && error.message;
  if (code === "alerts_clock") {
    return "This change was not saved: a newer one is already stored for this device. " +
      "If this keeps happening, check this device's date and time.";
  }
  if (code === "clock_skew") {
    return "This device's date and time look wrong, so the alerts were not saved. Fix them, then try again.";
  }
  if (code === "alerts_too_many") {
    return "This device can keep custom alerts for up to 32 accounts. Set some back to on at 90%, then save again.";
  }
  if (code === "alerts_retired") {
    return "Alerts were turned off on this device before the change was saved.";
  }
  if (code === "alerts_unconfirmed") {
    return "Alerts are not confirmed yet. The page will try again.";
  }
  if (code === "too_many_subscriptions") {
    return "This shared view already has the most devices it can alert. Turn alerts off on another device first.";
  }
  if (code === "permission_denied") {
    return "Notifications were not allowed. Change this in the browser's site settings.";
  }
  if (code === "push_not_configured") {
    return "Browser alerts are not configured on this server.";
  }
  if (code === "service_worker_unavailable") {
    return "Browser notifications are unavailable on this device.";
  }
  if (code === "push_service_unavailable" || (error && error.name === "AbortError")) {
    return "Browser push is unavailable. Check this browser's notification settings and try again.";
  }
  if (code === "not_found") {
    return "This shared view expired. Refresh it from the desktop app before enabling alerts.";
  }
  if (code === "subscription_rejected" || code === "invalid_subscription") {
    return "This browser could not register alerts for the shared view. Try again.";
  }
  return "Browser alerts could not be changed. Try again.";
}

// Calendar days in the viewer's local time zone, independent of DST day length.
function resetExpiryInfo(value, now) {
  var date = value ? new Date(value) : null;
  if (!date || !isFinite(date.getTime())) return null;
  var current = new Date(now);
  var days = Math.round((Date.UTC(date.getFullYear(), date.getMonth(), date.getDate()) -
    Date.UTC(current.getFullYear(), current.getMonth(), current.getDate())) / 86400000);
  var expired = date.getTime() <= now;
  return { date: date, days: days, soon: !expired && days <= 7,
    text: expired ? "Expired" : days === 0 ? "0 days left, expires today" : days === 1 ? "1 day left" : days + " days left" };
}

function resetExpiryNotice(source, now) {
  if (!source || !(Number(source.available) > 0)) return "";
  var dates = Array.isArray(source.credits)
    ? source.credits.map(function (credit) { return credit && credit.expiresAt; }) : [source.expiresAt];
  var count = dates.filter(function (value) { var info = resetExpiryInfo(value, now); return info && info.soon; }).length;
  return count === 0 ? "" : count === 1 ? "1 reset expires within 7 days." : count + " resets expire within 7 days.";
}

// A browser's own account order for one shared view, stored as a JSON list of
// account ids. Anything unusable reads as "no saved order".
function parseAccountOrder(raw) {
  if (typeof raw !== "string" || !raw) return null;
  var parsed;
  try {
    parsed = JSON.parse(raw);
  } catch (error) {
    return null;
  }
  if (!Array.isArray(parsed)) return null;
  var ids = parsed.filter(function (value, index) {
    return typeof value === "string" && value && parsed.indexOf(value) === index;
  });
  return ids.length ? ids : null;
}

// Saved ids lead in their saved order. Accounts this browser has not ordered
// yet keep the default order after them, so a new account appears at the end.
function applyAccountOrder(accounts, savedIds) {
  var list = Array.isArray(accounts) ? accounts.slice() : [];
  if (!Array.isArray(savedIds) || savedIds.length === 0) return list;
  var rank = Object.create(null);
  savedIds.forEach(function (value, index) {
    if (typeof value === "string" && !(value in rank)) rank[value] = index;
  });
  var known = [];
  var unknown = [];
  list.forEach(function (account) {
    if (account && typeof account.id === "string" && account.id in rank) known.push(account);
    else unknown.push(account);
  });
  known.sort(function (a, b) { return rank[a.id] - rank[b.id]; });
  return known.concat(unknown);
}

if (typeof module !== "undefined" && module.exports) {
  module.exports = {
    applyAccountOrder: applyAccountOrder,
    parseAccountOrder: parseAccountOrder,
    resetExpiryInfo: resetExpiryInfo,
    resetExpiryNotice: resetExpiryNotice,
    describeNotificationError: describeNotificationError,
    alertPanelRows: alertPanelRows,
    alertResetChoice: alertResetChoice,
    isDefiniteRejection: isDefiniteRejection,
    adoptableAlertRevision: adoptableAlertRevision,
    nextAlertRevision: nextAlertRevision,
    preferencesFromRows: preferencesFromRows,
    resolveDeviceAlertControl: resolveDeviceAlertControl,
    parseAlertThreshold: parseAlertThreshold,
    resolvePercentMode: resolvePercentMode,
    formatUsd: formatUsd,
    spendSummary: spendSummary,
    hasEnabledAlertAccounts: hasEnabledAlertAccounts,
    resolveNotificationControl: resolveNotificationControl
  };
}

(function () {
  "use strict";

  // Node loads this file to test the pure preference resolver above.
  if (typeof window === "undefined" || typeof document === "undefined") return;

  var CONFIG = window.REMOTE_VIEW_CONFIG || {};
  var API_BASE = String(CONFIG.apiBase || "").replace(/\/+$/, "");

  var ID_PATTERN = /^[0-9a-f]{32}$/;
  // The one id that is not a 32-hex secret: a public sample served by the worker.
  var DEMO_ID = "demo";
  var REFRESH_MS = 60000;
  var TICK_MS = 30000;
  var STALE_MS = 30 * 60000;

  var THEME_KEY = "aiUsageTray.theme";
  var PERCENT_MODE_KEY = "aiUsageTray.percentMode";
  var LAST_ID_KEY = "aiUsageTray.lastId";
  // Followed by the read id: each shared view keeps its own order.
  var ACCOUNT_ORDER_KEY_PREFIX = "aiUsageTray.accountOrder.";
  // Pointer travel before a press on the handle becomes a drag.
  var DRAG_THRESHOLD_PX = 4;
  // Distance from the viewport edge where a drag scrolls the page.
  var DRAG_SCROLL_EDGE_PX = 56;

  var RELEASES_URL = "https://github.com/ShlomiPorush/ai-usage-tray/releases/latest";
  var REPO_URL = "https://github.com/ShlomiPorush/ai-usage-tray";

  var SVG_NS = "http://www.w3.org/2000/svg";
  var PROVIDER_ICONS = {
    // Google Antigravity: the desktop app's double arch, as filled bands.
    antigravity: {
      viewBox: "0 0 16 16",
      path: "M1.5 13.5C3 4 5.5 1.5 8 1.5S13 4 14.5 13.5H12.5C11 5 9.5 3.5 8 3.5S5 5 3.5 13.5ZM4.75 13.5C5.6 9 6.6 7.75 8 7.75S10.4 9 11.25 13.5H9.75C9.1 10 8.6 9.25 8 9.25S6.9 10 6.25 13.5Z"
    },
    claude: {
      viewBox: "0 0 100 100",
      path: "M25.71 63.22L41.44 54.39L41.7 53.62L41.44 53.2H40.67L38.04 53.04L29.05 52.79L21.26 52.47L13.71 52.06L11.81 51.66L10.03 49.31L10.21 48.14L11.81 47.07L14.1 47.27L19.16 47.61L26.75 48.14L32.25 48.46L40.41 49.31H41.7L41.88 48.79L41.44 48.46L41.1 48.14L33.24 42.82L24.74 37.19L20.29 33.95L17.88 32.31L16.67 30.77L16.14 27.41L18.33 25.01L21.26 25.21L22.01 25.41L24.99 27.7L31.34 32.62L39.64 38.73L40.85 39.74L41.34 39.4L41.4 39.15L40.85 38.24L36.34 30.09L31.52 21.79L29.38 18.35L28.81 16.28C28.61 15.43 28.47 14.73 28.47 13.85L30.96 10.48L32.33 10.03L35.65 10.48L37.05 11.69L39.11 16.41L42.45 23.83L47.63 33.93L49.15 36.93L49.96 39.7L50.26 40.55H50.79V40.06L51.21 34.38L52 27.39L52.77 18.41L53.04 15.88L54.29 12.84L56.78 11.2L58.72 12.14L60.32 14.42L60.1 15.9L59.15 22.07L57.29 31.75L56.07 38.22H56.78L57.59 37.41L60.87 33.06L66.37 26.18L68.8 23.45L71.63 20.43L73.46 19H76.9L79.43 22.76L78.29 26.65L74.75 31.14L71.82 34.94L67.61 40.61L64.98 45.14L65.22 45.51L65.85 45.45L75.36 43.42L80.5 42.49L86.63 41.44L89.4 42.73L89.71 44.05L88.61 46.74L82.06 48.36L74.37 49.9L62.91 52.61L62.77 52.71L62.93 52.91L68.09 53.4L70.3 53.52H75.7L85.76 54.27L88.39 56.01L89.97 58.14L89.71 59.75L85.66 61.82L80.19 60.52L67.45 57.49L63.07 56.4H62.47V56.76L66.11 60.32L72.79 66.35L81.15 74.12L81.57 76.05L80.5 77.56L79.36 77.4L72.02 71.88L69.19 69.39L62.77 63.98H62.35V64.55L63.82 66.72L71.63 78.45L72.04 82.06L71.47 83.23L69.45 83.94L67.22 83.53L62.65 77.12L57.93 69.89L54.13 63.42L53.66 63.68L51.42 87.87L50.36 89.1L47.94 90.03L45.91 88.49L44.84 86L45.91 81.09L47.21 74.67L48.26 69.57L49.21 63.24L49.78 61.13L49.74 60.99L49.27 61.05L44.5 67.61L37.23 77.42L31.48 83.57L30.11 84.12L27.72 82.89L27.94 80.68L29.28 78.72L37.23 68.6L42.03 62.32L45.12 58.7L45.1 58.18H44.92L23.79 71.9L20.03 72.38L18.41 70.87L18.61 68.38L19.38 67.57L25.73 63.2L25.71 63.22Z"
    },
    codex: {
      viewBox: "0 0 100 100",
      path: "M83.77 42.81C84.67 40.11 84.98 37.26 84.68 34.44C84.38 31.62 83.49 28.89 82.05 26.44C77.69 18.84 68.92 14.94 60.35 16.77C57.98 14.13 54.96 12.17 51.59 11.07C48.21 9.97 44.61 9.77 41.14 10.51C37.67 11.24 34.45 12.88 31.81 15.25C29.17 17.62 27.2 20.64 26.1 24.01C23.32 24.58 20.69 25.74 18.4 27.41C16.1 29.07 14.18 31.21 12.78 33.68C8.37 41.26 9.37 50.83 15.25 57.33C14.35 60.03 14.04 62.88 14.34 65.7C14.63 68.52 15.52 71.25 16.96 73.7C21.33 81.3 30.1 85.21 38.67 83.37C40.56 85.49 42.87 87.19 45.46 88.34C48.05 89.5 50.86 90.09 53.7 90.07C62.48 90.08 70.26 84.41 72.94 76.05C75.72 75.48 78.35 74.32 80.64 72.66C82.94 70.99 84.86 68.85 86.26 66.38C90.62 58.81 89.62 49.3 83.77 42.81ZM53.7 84.84C50.2 84.84 46.8 83.61 44.11 81.37L44.58 81.1L60.51 71.9C60.91 71.67 61.24 71.34 61.47 70.94C61.7 70.54 61.82 70.09 61.82 69.63V47.18L68.56 51.07C68.62 51.11 68.67 51.17 68.68 51.25V69.85C68.66 78.12 61.97 84.82 53.7 84.84ZM21.5 71.08C19.74 68.05 19.11 64.49 19.72 61.04L20.19 61.32L36.13 70.52C36.53 70.75 36.98 70.87 37.43 70.87C37.89 70.87 38.34 70.75 38.73 70.52L58.21 59.29V67.06C58.21 67.1 58.2 67.14 58.18 67.18C58.16 67.21 58.13 67.24 58.1 67.27L41.97 76.57C34.8 80.7 25.64 78.25 21.5 71.08ZM17.3 36.39C19.07 33.34 21.87 31.01 25.19 29.81V48.74C25.18 49.19 25.3 49.65 25.53 50.04C25.75 50.44 26.08 50.77 26.48 50.99L45.86 62.17L39.13 66.07C39.09 66.09 39.05 66.1 39.01 66.1C38.97 66.1 38.93 66.09 38.89 66.07L22.79 56.78C15.64 52.63 13.18 43.48 17.3 36.31V36.39ZM72.62 49.24L53.18 37.95L59.9 34.07C59.93 34.05 59.97 34.04 60.02 34.04C60.06 34.04 60.1 34.05 60.13 34.07L76.24 43.38C78.7 44.8 80.7 46.89 82.02 49.41C83.34 51.92 83.91 54.77 83.68 57.6C83.44 60.43 82.4 63.14 80.69 65.4C78.97 67.67 76.64 69.4 73.98 70.39V51.47C73.97 51.01 73.83 50.56 73.6 50.17C73.36 49.79 73.02 49.46 72.62 49.24ZM79.33 39.17L78.85 38.88L62.94 29.61C62.54 29.38 62.09 29.25 61.63 29.25C61.17 29.25 60.72 29.38 60.32 29.61L40.86 40.84V33.06C40.86 33.02 40.87 32.98 40.88 32.95C40.9 32.91 40.92 32.88 40.96 32.86L57.06 23.57C59.53 22.15 62.35 21.46 65.19 21.58C68.04 21.7 70.79 22.63 73.13 24.26C75.46 25.89 77.28 28.15 78.38 30.78C79.48 33.41 79.81 36.3 79.33 39.1V39.17ZM37.19 52.95L30.46 49.07C30.42 49.05 30.39 49.02 30.37 48.99C30.35 48.96 30.33 48.92 30.33 48.88V30.32C30.33 27.47 31.15 24.68 32.68 22.28C34.21 19.88 36.39 17.96 38.97 16.76C41.54 15.55 44.41 15.1 47.24 15.46C50.06 15.83 52.72 16.99 54.91 18.81L54.44 19.07L38.51 28.27C38.12 28.5 37.79 28.83 37.56 29.23C37.33 29.63 37.21 30.08 37.2 30.54L37.19 52.95ZM40.85 45.06L49.52 40.06L58.21 45.06V55.06L49.55 60.06L40.86 55.06L40.85 45.06Z"
    },
    copilot: {
      viewBox: "0 0 96 96",
      path: "M95.667 67.954C92.225 73.933 72.24 88.04 47.997 88.04 23.754 88.04 3.769 73.933.328 67.954c-.216-.375-.307-.796-.328-1.226V55.661c.019-.371.089-.736.226-1.081 1.489-3.738 5.386-9.166 10.417-10.623.667-1.712 1.655-4.215 2.576-6.062-.154-1.414-.208-2.872-.208-4.345 0-5.322 1.128-9.99 4.527-13.466 1.587-1.623 3.557-2.869 5.893-3.805 5.595-4.545 13.563-8.369 24.48-8.369s19.057 3.824 24.652 8.369c2.337.936 4.306 2.182 5.894 3.805 3.399 3.476 4.527 8.144 4.527 13.466 0 1.473-.054 2.931-.208 4.345.921 1.847 1.909 4.35 2.576 6.062 5.03 1.457 8.928 6.885 10.417 10.623.163.41.231.848.231 1.289v10.644c0 .504-.081 1.004-.333 1.441ZM48.686 43.993l-.3.001-1.077-.001c-.423.709-.894 1.39-1.418 2.035-3.078 3.787-7.672 5.964-14.026 5.964-6.897 0-11.952-1.435-15.123-5.032a7.886 7.886 0 0 1-.342-.419l-.39.419v26.326c5.737 3.118 18.05 8.713 31.987 8.713 13.938 0 26.251-5.595 31.988-8.713V46.96l-.39-.419s-.132.181-.342.419c-3.171 3.597-8.226 5.032-15.123 5.032-6.354 0-10.949-2.177-14.026-5.964a17.178 17.178 0 0 1-1.418-2.034h-.066l.066-.001Zm-3.94-11.733c.17-1.326.251-2.513.253-3.573v-.084c-.005-3.077-.678-5.079-1.752-6.308-1.365-1.562-4.184-2.758-10.127-2.115-6.021.652-9.386 2.146-11.294 4.098-1.847 1.889-2.818 4.715-2.818 9.272 0 4.842.698 7.703 2.232 9.443 1.459 1.655 4.332 3.001 10.625 3.001 4.837 0 7.603-1.573 9.371-3.749 1.899-2.336 2.967-5.759 3.51-9.985Zm6.503 0c.543 4.226 1.611 7.649 3.51 9.985 1.768 2.176 4.533 3.749 9.371 3.749 6.292 0 9.165-1.346 10.624-3.001 1.535-1.74 2.232-4.601 2.232-9.443 0-4.557-.97-7.383-2.817-9.272-1.908-1.952-5.274-3.446-11.294-4.098-5.943-.643-8.763.553-10.127 2.115-1.074 1.229-1.747 3.231-1.752 6.308v.084c.002 1.06.083 2.247.253 3.573Zm-2.563 11.734h.066l-.066-.001v.001Z"
    }
  };

  var content = document.getElementById("content");
  var demoBadge = document.getElementById("demo-badge");
  var updatedEl = document.getElementById("updated");
  var updatedAgeEl = document.getElementById("updated-age");
  var staleEl = document.getElementById("staleness");
  var connectionEl = document.getElementById("connection");
  var notificationEl = document.getElementById("notifications");
  var notificationButton = document.getElementById("notification-toggle");
  var notificationLabel = document.getElementById("notification-label");
  var notificationTestButton = document.getElementById("notification-test");
  var alertsPanelEl = document.getElementById("alerts-panel");
  var versionEl = document.getElementById("remote-version");
  // The Usage tab lives in usage.js. It reads the snapshot's usage flag and
  // owns its own panel, so the quota re-render below never touches it.
  var usageView = null;

  var id = null;
  var payload = null; // last payload we managed to render
  var loading = false;
  var lastFetchAt = 0;
  var serviceWorkerPromise = null;
  var pushSubscription = null;
  var notificationBusy = false;
  var associatedPushReadId = null;
  // Device alerts (a relay with devicePreferences). The relay's answer for
  // this subscription: mode "device" or "desktop", and its preferences.
  var relayConfigurationPromise = null;
  var deviceAlertsMode = false;
  var deviceAlertState = { mode: null, preferences: null, revision: 0 };
  var lastAlertRevision = 0;
  var alertRequestChain = Promise.resolve();
  var alertPanelOpen = false;
  // Unsaved edits in the open panel survive the once-a-minute refresh.
  var alertPanelDirty = false;
  // Set by wireSheetDrag: cancels a drag or a close still settling.
  var stopSheetDrag = function () {};
  var PENDING_ALERTS_KEY_PREFIX = "aiUsageTray.pendingAlerts.";
  var ALERT_REQUEST_TIMEOUT_MS = 15000;
  // The bell is the way back to these settings; on a phone it is an icon only.
  var ALERTS_ON_MESSAGE = "Browser alerts are on for this device. Use the bell button to change them.";
  // The unconfirmed choice, kept here too: localStorage can refuse a write.
  var pendingAlertsMemory = null;
  // Endpoints turned off on this page. Requests still queued for them, or a
  // sync that read the subscription before it was removed, must not register
  // them again.
  var retiredAlertEndpoints = {};
  var drag = null; // the card being dragged, while a drag is in progress
  var renderPending = false; // a render arrived during a drag
  var orderStatusEl = null;
  // This page's account order. It is read from storage once and stays in
  // memory, so blocked or full storage only loses it on the next visit.
  var savedOrder; // undefined until first read, then an id list or null

  // --- small helpers ---------------------------------------------------

  function el(tag, className, text) {
    var node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = text;
    return node;
  }

  function setText(node, text) {
    // Only touch the DOM when the text changes: these are live regions and we
    // do not want a screen reader to re-announce an unchanged notice.
    if (node.textContent !== text) node.textContent = text;
  }

  function show(node, text) {
    setText(node, text);
    node.hidden = false;
  }

  function hide(node) {
    node.hidden = true;
    setText(node, "");
  }

  function clear(node) {
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  function renderProviderIcon(provider) {
    var key = typeof provider === "string" ? provider.toLowerCase() : "";
    var icon = el("span", "provider-icon provider-icon-" + (key || "unknown"));
    icon.setAttribute("aria-hidden", "true");

    var definition = PROVIDER_ICONS[key];
    if (!definition) {
      icon.classList.add("is-monogram");
      icon.textContent = key === "zai" ? "Z" : key === "openai-api" ? "$" : (key.charAt(0).toUpperCase() || "?");
      return icon;
    }

    var svg = document.createElementNS(SVG_NS, "svg");
    svg.setAttribute("viewBox", definition.viewBox);
    svg.setAttribute("focusable", "false");
    var path = document.createElementNS(SVG_NS, "path");
    path.setAttribute("d", definition.path);
    svg.appendChild(path);
    icon.appendChild(svg);
    return icon;
  }

  // localStorage throws in some privacy modes; treat it as best-effort.
  function readStored(key) {
    try {
      return window.localStorage.getItem(key);
    } catch (error) {
      return null;
    }
  }

  function writeStored(key, value) {
    try {
      window.localStorage.setItem(key, value);
    } catch (error) { /* nothing we can do, and nothing depends on it */ }
  }

  function removeStored(key) {
    try {
      window.localStorage.removeItem(key);
    } catch (error) { /* best-effort, like writeStored */ }
  }

  function pushSupported() {
    return window.isSecureContext &&
      "Notification" in window &&
      "PushManager" in window &&
      "serviceWorker" in navigator;
  }

  function applicationServerKey(value) {
    var padding = "=".repeat((4 - value.length % 4) % 4);
    var binary = atob((value + padding).replace(/-/g, "+").replace(/_/g, "/"));
    return Uint8Array.from(binary, function (character) { return character.charCodeAt(0); });
  }

  function responseError(response, fallback) {
    return response.json().catch(function () { return null; }).then(function (body) {
      throw new Error(body && typeof body.error === "string" ? body.error : fallback);
    });
  }

  function fetchPushConfiguration() {
    return fetch(API_BASE + "/push/vapid-public-key", {
      cache: "no-store",
      headers: { Accept: "application/json" }
    }).then(function (response) {
      if (!response.ok) return responseError(response, "push_not_configured");
      return response.json();
    });
  }

  function applyNotificationControl(control) {
    if (!control.visible) {
      notificationButton.hidden = true;
      setNotificationTestButton(false, true);
      return;
    }
    setNotificationButton(control.state, control.label, control.title, control.disabled);
    setNotificationTestButton(control.testVisible, !control.testEnabled);
  }

  function setExpandableButtonWidth(button, label) {
    if (!button || !label) return;
    var labelWidth = label.scrollWidth;
    if (!labelWidth) return;
    button.style.setProperty("--expanded-label-width", labelWidth + "px");
    button.style.setProperty("--expanded-width", (labelWidth + 41) + "px");
  }

  function setNotificationButton(state, label, title, disabled) {
    if (!notificationButton) return;
    notificationButton.hidden = false;
    notificationButton.disabled = Boolean(disabled);
    notificationButton.setAttribute("data-state", state);
    notificationButton.setAttribute("aria-pressed", state === "on" ? "true" : "false");
    notificationButton.setAttribute("aria-label", title || label);
    notificationButton.removeAttribute("title");
    if (notificationLabel) {
      notificationLabel.textContent = label;
      setExpandableButtonWidth(notificationButton, notificationLabel);
    }
  }

  function setNotificationTestButton(visible, disabled) {
    if (!notificationTestButton) return;
    notificationTestButton.hidden = !visible;
    notificationTestButton.disabled = Boolean(disabled);
    notificationTestButton.setAttribute("aria-label", disabled
      ? "Enable browser alerts before testing a notification."
      : "Test notification");
    notificationTestButton.removeAttribute("title");
    if (visible) {
      setExpandableButtonWidth(
        notificationTestButton,
        notificationTestButton.querySelector("span")
      );
    }
  }

  // iOS in a browser tab: navigator.standalone is a boolean only on iOS, false
  // outside the Home Screen app, and Web Push exists only inside it.
  function homeScreenRequiredForPush() {
    return window.isSecureContext && navigator.standalone === false;
  }

  function relayPushConfiguration() {
    if (!relayConfigurationPromise) {
      relayConfigurationPromise = fetchPushConfiguration().catch(function (error) {
        relayConfigurationPromise = null;
        throw error;
      });
    }
    return relayConfigurationPromise;
  }

  function hideNotificationControl() {
    if (notificationButton) notificationButton.hidden = true;
    setNotificationTestButton(false, true);
    closeAlertPanel();
  }

  function syncNotificationControl() {
    if (!notificationButton || id === DEMO_ID || !payload) {
      hideNotificationControl();
      return Promise.resolve();
    }
    var pushReady = pushSupported();
    if (!pushReady && !homeScreenRequiredForPush()) {
      hideNotificationControl();
      return Promise.resolve();
    }
    return relayPushConfiguration().then(function (configuration) {
      deviceAlertsMode = Boolean(configuration && configuration.devicePreferences === true);
      if (!pushReady) {
        // Offer the Home Screen route only where it leads to alerts.
        if (deviceAlertsMode || hasEnabledAlertAccounts(payload)) applyNotificationControl(HOME_SCREEN_CONTROL);
        else hideNotificationControl();
        return undefined;
      }
      return deviceAlertsMode ? syncDeviceNotificationControl() : syncLegacyNotificationControl();
    }, function (error) {
      // Without the relay's answer the page cannot tell which protocol it
      // speaks, so it sends nothing and says alerts are unavailable.
      var control = resolveNotificationControl({
        alertsConfigured: hasEnabledAlertAccounts(payload),
        permission: pushReady ? Notification.permission : "default",
        pushReady: false,
        subscribed: Boolean(pushSubscription),
        supported: pushReady
      });
      control.title = describeNotificationError(error);
      applyNotificationControl(control);
      closeAlertPanel();
    });
  }

  // --- device alerts: requests ------------------------------------------

  function pendingAlertsKey() {
    return PENDING_ALERTS_KEY_PREFIX + id;
  }

  // A choice the relay has not confirmed yet, re-sent on the next sync:
  // { preferences, revision, initial }, initial while the relay may not know
  // the subscription at all (the first registration never got an answer).
  function readPendingAlerts() {
    if (pendingAlertsMemory) return pendingAlertsMemory;
    try {
      var value = JSON.parse(readStored(pendingAlertsKey()) || "null");
      if (value && typeof value.revision === "number" && value.preferences) {
        pendingAlertsMemory = value;
        return value;
      }
    } catch (error) { /* unreadable: nothing pending */ }
    return null;
  }

  function writePendingAlerts(pending) {
    pendingAlertsMemory = pending;
    writeStored(pendingAlertsKey(), JSON.stringify(pending));
  }

  function clearPendingAlerts() {
    pendingAlertsMemory = null;
    removeStored(pendingAlertsKey());
  }

  // Whether pending is still the newest unconfirmed choice. A request's
  // outcome decides about its own choice only, never a newer one queued
  // behind it.
  function isCurrentPending(pending) {
    var current = readPendingAlerts();
    return Boolean(pending && current && current.revision === pending.revision);
  }

  function isRetired(subscription) {
    return Boolean(subscription && retiredAlertEndpoints[subscription.endpoint]);
  }

  // Forgets a subscription on this page and in the browser, for one the relay
  // refused and so never stored.
  function retireSubscription(subscription) {
    retiredAlertEndpoints[subscription.endpoint] = true;
    if (pushSubscription === subscription) pushSubscription = null;
    associatedPushReadId = null;
    deviceAlertState = { mode: null, preferences: null, revision: 0 };
    return subscription.unsubscribe();
  }

  // Every request about this device's subscription goes through one queue,
  // so a retry can never overtake the save or the Turn off that follows it.
  // Each request gives up after ALERT_REQUEST_TIMEOUT_MS, so one that never
  // answers cannot hold the queue.
  function enqueueAlertRequest(run) {
    var request = alertRequestChain.then(run, run);
    alertRequestChain = request.catch(function () { /* the caller reports it */ });
    return request;
  }

  // Resolves with { ok, status, body } once the whole answer is read, body
  // parsed as JSON or null. The time limit covers the body as well, since a
  // stalled body would hold the queue as surely as a stalled request.
  function alertFetch(method, body) {
    var controller = typeof AbortController === "function" ? new AbortController() : null;
    var timer = controller ? setTimeout(function () { controller.abort(); }, ALERT_REQUEST_TIMEOUT_MS) : null;
    return fetch(API_BASE + "/u/" + id + "/push-subscription", {
      method: method,
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
      signal: controller ? controller.signal : undefined
    }).then(function (response) {
      return response.text().then(function (text) {
        var parsed = null;
        try {
          parsed = text ? JSON.parse(text) : null;
        } catch (error) { /* not JSON: treated as no body */ }
        return { ok: response.ok, status: response.status, body: parsed };
      });
    }).then(function (result) {
      clearTimeout(timer);
      return result;
    }, function (error) {
      clearTimeout(timer);
      throw error;
    });
  }

  // pending: { preferences, revision } or null (association). Resolves with
  // { state, stale } (stale: a newer choice was sent since), or null when the
  // subscription was turned off before the request's turn came.
  function sendDeviceRegistration(subscription, pending) {
    return enqueueAlertRequest(function () {
      if (isRetired(subscription)) return null;
      var body = { subscription: subscription.toJSON() };
      if (pending) {
        body.preferences = pending.preferences;
        body.revision = pending.revision;
      }
      return alertFetch("POST", body).then(function (response) {
        if (!response.ok) {
          var refusal = new Error(response.body && typeof response.body.error === "string"
            ? response.body.error
            : "subscription_rejected");
          refusal.status = response.status;
          // The refused revision came from a clock that runs ahead. Building
          // the next one on it would be refused again after the clock is
          // fixed, so start over from what the relay is known to hold.
          if (refusal.message === "clock_skew") {
            lastAlertRevision = adoptableAlertRevision(deviceAlertState.revision, Date.now())
              ? deviceAlertState.revision
              : 0;
          }
          throw refusal;
        }
        return Promise.resolve(response.body).then(function (state) {
          // Turned off while this request was on its way: the answer is moot.
          if (isRetired(subscription)) return null;
          associatedPushReadId = id;
          if (isCurrentPending(pending)) clearPendingAlerts();
          var stale = Boolean(pending && pending.revision < lastAlertRevision);
          // The next save must beat what the relay holds, even if this
          // device's clock moved back since it was stored.
          if (state && adoptableAlertRevision(state.revision, Date.now())) {
            lastAlertRevision = Math.max(lastAlertRevision, state.revision);
          }
          var relayState = {
            mode: state && state.mode === "device" ? "device" : "desktop",
            preferences: state ? state.preferences : null,
            revision: state && Number.isSafeInteger(state.revision) ? state.revision : 0
          };
          if (!stale) deviceAlertState = relayState;
          return { state: relayState, stale: stale };
        });
      });
    });
  }

  // A choice was confirmed only if the relay now holds that very revision.
  function confirmedChoice(result, pending) {
    return Boolean(result && !result.stale && result.state.revision === pending.revision);
  }

  function syncDeviceNotificationControl() {
    return (serviceWorkerPromise || Promise.reject(new Error("service_worker_unavailable")))
      .then(function (registration) {
        if (!registration) throw new Error("service_worker_unavailable");
        return registration.pushManager.getSubscription();
      })
      .then(function (subscription) {
        // Read before a Turn off on this page finished: it is on its way out.
        if (isRetired(subscription)) subscription = null;
        pushSubscription = subscription;
        if (!subscription) {
          deviceAlertState = { mode: null, preferences: null, revision: 0 };
          applyDeviceAlertControl();
          return undefined;
        }
        var pending = readPendingAlerts();
        if (pending) lastAlertRevision = Math.max(lastAlertRevision, pending.revision);
        var request = pending || associatedPushReadId !== id
          ? sendDeviceRegistration(subscription, pending)
          : Promise.resolve(null);
        return request.then(function (result) {
          // A retry of a pending choice landed: replace the "not confirmed
          // yet" notice, or say that a newer choice is the one stored.
          if (pending && result && !result.stale) {
            if (confirmedChoice(result, pending)) {
              show(notificationEl, pending.initial
                ? ALERTS_ON_MESSAGE
                : "Alert settings saved for this device.");
            } else {
              show(notificationEl, describeNotificationError(new Error("alerts_clock")));
            }
          }
          applyDeviceAlertControl();
        }, function (error) {
          var refused = isDefiniteRejection(error);
          var ownChoice = isCurrentPending(pending);
          var cleanup = Promise.resolve();
          if (refused && ownChoice) {
            // The relay answered no: re-sending the same choice cannot help.
            clearPendingAlerts();
            // A first registration it never stored leaves nothing to keep.
            if (pending.initial) cleanup = retireSubscription(subscription).catch(function () {});
          }
          return cleanup.then(function () {
            applyDeviceAlertControl();
            // A newer choice queued behind this one reports its own outcome.
            if (pending && !ownChoice) return;
            show(notificationEl, describeNotificationError(refused ? error : new Error("alerts_unconfirmed")));
          });
        });
      })
      .catch(function (error) {
        applyNotificationControl(resolveNotificationControl({
          alertsConfigured: true,
          permission: Notification.permission,
          pushReady: false,
          subscribed: Boolean(pushSubscription),
          supported: true
        }));
        show(notificationEl, describeNotificationError(error));
      });
  }

  function applyDeviceAlertControl() {
    applyNotificationControl(resolveDeviceAlertControl({
      permission: Notification.permission,
      subscribed: Boolean(pushSubscription)
    }));
    notificationButton.setAttribute("aria-expanded", alertPanelOpen ? "true" : "false");
    if (alertPanelOpen && !alertPanelDirty) renderAlertPanel();
  }

  function turnOnDeviceAlerts(preferences) {
    lastAlertRevision = nextAlertRevision(lastAlertRevision, Date.now());
    var pending = { preferences: preferences, revision: lastAlertRevision, initial: true };
    // requestPermission runs first, inside the click: Safari ignores it later.
    return Notification.requestPermission()
      .then(function (permission) {
        if (permission !== "granted") throw new Error("permission_denied");
        return Promise.all([serviceWorkerPromise, relayPushConfiguration()]);
      })
      .then(function (results) {
        var registration = results[0];
        if (!registration) throw new Error("service_worker_unavailable");
        return registration.pushManager.subscribe({
          userVisibleOnly: true,
          applicationServerKey: applicationServerKey(results[1].publicKey)
        }).then(function (subscription) {
          delete retiredAlertEndpoints[subscription.endpoint];
          pushSubscription = subscription;
          writePendingAlerts(pending);
          return sendDeviceRegistration(subscription, pending).then(function () {
            return registration.showNotification("Browser alerts are ready", {
              body: "This device will notify you when a chosen account crosses its threshold or has a weekly reset.",
              icon: "icon-192.png",
              badge: "icon-192.png",
              tag: "usage-alert-test",
              data: { url: window.location.href }
            });
          }, function (error) {
            if (!isDefiniteRejection(error)) throw new Error("alerts_unconfirmed");
            // Refused, so nothing is stored: do not leave a browser
            // subscription behind that the relay does not know.
            if (isCurrentPending(pending)) clearPendingAlerts();
            return retireSubscription(subscription).then(function () { throw error; });
          });
        });
      })
      .then(function () {
        show(notificationEl, ALERTS_ON_MESSAGE);
      });
  }

  function saveDeviceAlerts(preferences) {
    var subscription = pushSubscription;
    lastAlertRevision = nextAlertRevision(lastAlertRevision, Date.now());
    var earlier = readPendingAlerts();
    var pending = {
      preferences: preferences,
      revision: lastAlertRevision,
      // Still the first registration if that one was never confirmed.
      initial: Boolean(earlier && earlier.initial)
    };
    writePendingAlerts(pending);
    return sendDeviceRegistration(subscription, pending).then(function (result) {
      if (!result) throw new Error("alerts_retired");
      // A newer save follows and reports for itself.
      if (result.stale) return;
      if (!confirmedChoice(result, pending)) throw new Error("alerts_clock");
      show(notificationEl, "Alert settings saved for this device.");
    }, function (error) {
      if (!isDefiniteRejection(error)) throw new Error("alerts_unconfirmed");
      if (!isCurrentPending(pending)) throw error;
      clearPendingAlerts();
      if (!pending.initial) throw error;
      return retireSubscription(subscription).catch(function () {}).then(function () { throw error; });
    });
  }

  function turnOffDeviceAlerts() {
    clearPendingAlerts();
    var subscription = pushSubscription;
    if (!subscription) return Promise.resolve();
    // From here on, queued registrations for it are skipped.
    retiredAlertEndpoints[subscription.endpoint] = true;
    pushSubscription = null;
    associatedPushReadId = null;
    deviceAlertState = { mode: null, preferences: null, revision: 0 };
    // The relay is told after any registration still on its way, so none can
    // land after the DELETE. The browser stops right away, whatever the
    // network does; a row left behind goes on the next delivery's 410.
    enqueueAlertRequest(function () {
      return alertFetch("DELETE", { endpoint: subscription.endpoint }).catch(function () {});
    });
    return subscription.unsubscribe().then(function () {
      show(notificationEl, "Browser alerts are off on this device.");
    });
  }

  // --- device alerts: panel ---------------------------------------------

  // The panel is a modal <dialog>, so it floats over the page instead of
  // pushing the cards down. Esc, the close button and a tap on the backdrop
  // all end in resetAlertPanel.
  function resetAlertPanel() {
    alertPanelOpen = false;
    alertPanelDirty = false;
    stopSheetDrag();
    if (alertsPanelEl) alertsPanelEl.textContent = "";
    if (notificationButton) notificationButton.setAttribute("aria-expanded", "false");
  }

  function closeAlertPanel() {
    if (alertsPanelEl && alertsPanelEl.open) alertsPanelEl.close();
    resetAlertPanel();
  }

  function openAlertPanel() {
    if (!alertsPanelEl) return;
    // A drag or a close still settling from the last time is over.
    stopSheetDrag();
    alertPanelOpen = true;
    alertPanelDirty = false;
    renderAlertPanel();
    if (!alertsPanelEl.open) alertsPanelEl.showModal();
    notificationButton.setAttribute("aria-expanded", "true");
    var first = alertsPanelEl.querySelector(".alerts-accounts input, .alerts-actions button");
    if (first) first.focus();
  }

  function wireAlertPanel() {
    if (!alertsPanelEl) return;
    // index.html keeps the older <section hidden> placeholder, so a page and
    // a script from different cached versions still work together: this
    // script swaps it for a <dialog>, an older one shows the section.
    if (alertsPanelEl.tagName !== "DIALOG") {
      var dialog = document.createElement("dialog");
      dialog.className = "alerts-panel";
      dialog.id = "alerts-panel";
      dialog.setAttribute("aria-labelledby", "alerts-title");
      alertsPanelEl.replaceWith(dialog);
      alertsPanelEl = dialog;
    }
    alertsPanelEl.addEventListener("close", function () {
      // close fires a task after close(): a panel reopened meanwhile stays.
      if (alertsPanelEl.open) return;
      if (alertPanelOpen) resetAlertPanel();
      if (notificationButton && !notificationButton.hidden &&
        (document.activeElement === document.body || !document.activeElement)) {
        notificationButton.focus();
      }
    });
    // A tap on the backdrop closes the panel. It must start there as well:
    // a press inside that ends outside (a drag, a text selection) is a click
    // on the dialog too.
    var outside = function (event) {
      if (event.target !== alertsPanelEl) return false;
      var box = alertsPanelEl.getBoundingClientRect();
      return event.clientX < box.left || event.clientX > box.right ||
        event.clientY < box.top || event.clientY > box.bottom;
    };
    var pressedOutside = false;
    alertsPanelEl.addEventListener("pointerdown", function (event) {
      pressedOutside = outside(event);
    });
    alertsPanelEl.addEventListener("click", function (event) {
      var close = pressedOutside && outside(event);
      pressedOutside = false;
      if (close) closeAlertPanel();
    });
    // Once the viewer starts using the panel, the minute refresh leaves it
    // alone: rebuilding it would drop focus or close an open list.
    var touched = function (event) {
      if (event.target !== alertsPanelEl) alertPanelDirty = true;
    };
    alertsPanelEl.addEventListener("pointerdown", touched);
    alertsPanelEl.addEventListener("keydown", touched);
    wireSheetDrag();
  }

  // On a phone the panel is a bottom sheet, and it closes like the sheets in
  // the other apps: a pull down on its head, or on its content scrolled to
  // the top, closes it past a quarter of its height (at most 120 px); a
  // shorter pull springs back. A second finger cancels the pull.
  function wireSheetDrag() {
    var sheet = window.matchMedia ? window.matchMedia("(max-width: 719px)") : null;
    var calm = window.matchMedia ? window.matchMedia("(prefers-reduced-motion: reduce)") : null;
    var motion = function () { return calm && calm.matches ? "none" : "transform .2s ease"; };
    var startY = null;
    var pulled = 0;
    var ignore = false;
    var closeTimer = null;
    var active = function () { return Boolean(sheet && sheet.matches && alertsPanelEl.open); };
    var springBack = function () {
      startY = null;
      pulled = 0;
      alertsPanelEl.classList.remove("is-held");
      alertsPanelEl.style.transition = motion();
      alertsPanelEl.style.transform = "";
    };
    // Ends a pull and a close still on its way, so neither reaches a panel
    // opened again. resetAlertPanel and openAlertPanel call it.
    stopSheetDrag = function () {
      startY = null;
      pulled = 0;
      ignore = false;
      clearTimeout(closeTimer);
      closeTimer = null;
      alertsPanelEl.classList.remove("is-held");
      alertsPanelEl.style.transition = "";
      alertsPanelEl.style.transform = "";
    };
    // Widened past the sheet layout mid-pull or mid-close: the centred
    // dialog stays put and open.
    if (sheet && typeof sheet.addEventListener === "function") {
      sheet.addEventListener("change", function () {
        if (!sheet.matches && (startY !== null || closeTimer)) stopSheetDrag();
      });
    }
    alertsPanelEl.addEventListener("touchstart", function (event) {
      if (event.touches.length > 1) {
        ignore = true;
        springBack();
        return;
      }
      if (ignore) return;
      startY = null;
      if (!active() || closeTimer) return;
      var target = event.target;
      var head = Boolean(target.closest && target.closest(".alerts-grab, .alerts-header"));
      if (!head) {
        // From the content only at its top: otherwise the pull scrolls it.
        for (var el = target; el; el = el === alertsPanelEl ? null : el.parentElement) {
          if (el.scrollTop > 0) return;
        }
      }
      startY = event.touches[0].clientY;
      pulled = 0;
      alertsPanelEl.style.transition = "none";
      alertsPanelEl.classList.toggle("is-held", head);
    }, { passive: true });
    alertsPanelEl.addEventListener("touchmove", function (event) {
      if (ignore || startY === null) return;
      pulled = Math.max(0, event.touches[0].clientY - startY);
      alertsPanelEl.style.transform = pulled ? "translateY(" + pulled + "px)" : "";
    }, { passive: true });
    var end = function (event) {
      if (ignore) {
        if (!event.touches || event.touches.length === 0) ignore = false;
        return;
      }
      if (startY === null) {
        alertsPanelEl.classList.remove("is-held");
        return;
      }
      // Only a lifted finger closes: a cancelled touch (the system took it)
      // springs back, so unsaved edits stay.
      if (event.type !== "touchend" || pulled <= Math.min(120, alertsPanelEl.offsetHeight / 4)) {
        springBack();
        return;
      }
      startY = null;
      pulled = 0;
      alertsPanelEl.classList.remove("is-held");
      if (calm && calm.matches) {
        closeAlertPanel();
        return;
      }
      alertsPanelEl.style.transition = motion();
      alertsPanelEl.style.transform = "translateY(100%)";
      closeTimer = setTimeout(function () {
        closeTimer = null;
        closeAlertPanel();
      }, 200);
    };
    alertsPanelEl.addEventListener("touchend", end);
    alertsPanelEl.addEventListener("touchcancel", end);
  }

  function panelElement(tag, className, text) {
    var element = document.createElement(tag);
    if (className) element.className = className;
    if (text !== undefined) element.textContent = text;
    return element;
  }

  function renderAlertPanel() {
    if (!alertsPanelEl) return;
    var subscribed = Boolean(pushSubscription);
    var mode = subscribed ? deviceAlertState.mode : null;
    var shownPreferences = deviceAlertState.preferences;
    // A choice the relay has not confirmed yet is what this device asked
    // for, so the panel shows it rather than the defaults or an older state.
    var pending = subscribed ? readPendingAlerts() : null;
    if (pending) {
      mode = "device";
      shownPreferences = pending.preferences;
    }
    var accounts = payload && Array.isArray(payload.accounts) ? payload.accounts : [];
    var rows = alertPanelRows(accounts, shownPreferences, mode);

    // Keeps focus on the same control when the refresh rebuilds the panel.
    var focusedKey = alertsPanelEl.contains(document.activeElement)
      ? document.activeElement.getAttribute("data-focus")
      : null;
    alertsPanelEl.textContent = "";

    var grab = panelElement("div", "alerts-grab");
    grab.setAttribute("aria-hidden", "true");
    alertsPanelEl.appendChild(grab);
    var header = panelElement("div", "alerts-header");
    var title = panelElement("h2", "alerts-title", "Alerts on this device");
    title.id = "alerts-title";
    var closeButton = panelElement("button", "alerts-close");
    closeButton.type = "button";
    closeButton.setAttribute("aria-label", "Close");
    closeButton.setAttribute("data-focus", "close");
    closeButton.appendChild(panelElement("span", "", "×")).setAttribute("aria-hidden", "true");
    closeButton.addEventListener("click", function () { closeAlertPanel(); });
    header.appendChild(title);
    header.appendChild(closeButton);
    alertsPanelEl.appendChild(header);
    alertsPanelEl.appendChild(panelElement("p", "alerts-note", mode === "desktop"
      ? "This device follows the desktop app's alert settings. Save to choose them here instead."
      : subscribed
        ? "Alerts are on for this device. Change any account below and save, or turn alerts off."
        : "Choose which accounts alert this device, and at what usage."));

    var list = panelElement("div", "alerts-accounts");
    rows.forEach(function (row, index) {
      var line = panelElement("div", "alerts-account");
      var toggle = panelElement("label", "alerts-account-toggle");
      var checkbox = document.createElement("input");
      checkbox.type = "checkbox";
      checkbox.checked = row.enabled;
      checkbox.setAttribute("data-account-index", String(index));
      checkbox.setAttribute("data-focus", "enabled:" + row.id);
      toggle.appendChild(checkbox);
      toggle.appendChild(panelElement("span", "alerts-account-name", row.name));

      // Free entry, like the desktop app: "Alert at [90] %".
      var threshold = panelElement("label", "alerts-threshold-field");
      threshold.appendChild(panelElement("span", "alerts-threshold-word", "Alert at"));
      var input = document.createElement("input");
      input.type = "text";
      input.className = "alerts-threshold";
      input.inputMode = "numeric";
      input.maxLength = 3;
      input.autocomplete = "off";
      input.value = String(row.thresholdPercent);
      // Starts with the visible words, so voice control finds it by them.
      input.setAttribute("aria-label", "Alert at % used for " + row.name);
      input.setAttribute("data-focus", "threshold:" + row.id);
      input.disabled = !row.enabled;
      threshold.appendChild(input);
      threshold.appendChild(panelElement("span", "alerts-threshold-unit", "% used"));
      row.input = input;
      checkbox.addEventListener("change", function () {
        row.enabled = checkbox.checked;
        input.disabled = !checkbox.checked;
        input.removeAttribute("aria-invalid");
        alertPanelDirty = true;
      });
      input.addEventListener("input", function () {
        input.removeAttribute("aria-invalid");
        // The last valid number is kept, so turning the account off after
        // typing one keeps it.
        var typed = parseAlertThreshold(input.value);
        if (typed !== null) row.thresholdPercent = typed;
        alertPanelDirty = true;
      });
      input.addEventListener("keydown", function (event) {
        if (event.key === "Enter") primary.click();
      });
      line.appendChild(toggle);
      line.appendChild(threshold);
      list.appendChild(line);
    });
    if (rows.length === 0) list.appendChild(panelElement("p", "alerts-note", "No accounts are shared yet."));
    alertsPanelEl.appendChild(list);

    var resetLabel = panelElement("label", "alerts-reset");
    var resetBox = document.createElement("input");
    resetBox.type = "checkbox";
    resetBox.setAttribute("data-focus", "reset");
    resetBox.checked = alertResetChoice(accounts, shownPreferences, mode);
    resetBox.addEventListener("change", function () { alertPanelDirty = true; });
    resetLabel.appendChild(resetBox);
    resetLabel.appendChild(panelElement("span", "", "Also notify when weekly usage resets to 0%"));
    alertsPanelEl.appendChild(resetLabel);

    // A refusal that keeps the panel open is said here: the page notice
    // sits behind the modal backdrop.
    var errorLine = panelElement("p", "alerts-error");
    errorLine.setAttribute("role", "alert");
    errorLine.hidden = true;
    alertsPanelEl.appendChild(errorLine);

    var actions = panelElement("div", "alerts-actions");
    var primary = panelElement("button", "button button-primary", subscribed ? "Save" : "Turn on");
    primary.type = "button";
    primary.setAttribute("data-focus", "primary");
    var secondary = panelElement("button", "button button-secondary", subscribed ? "Turn off" : "Cancel");
    secondary.type = "button";
    secondary.setAttribute("data-focus", "secondary");
    actions.appendChild(primary);
    actions.appendChild(secondary);
    alertsPanelEl.appendChild(actions);

    var busy = function (value) {
      primary.disabled = value;
      secondary.disabled = value;
      notificationBusy = value;
    };
    var finish = function (action, closeAfter) {
      return action.then(function () {
        if (closeAfter) closeAlertPanel();
      }, function (error) {
        closeAlertPanel();
        show(notificationEl, describeNotificationError(error));
      }).then(function () {
        busy(false);
        return syncNotificationControl();
      });
    };

    primary.addEventListener("click", function () {
      if (notificationBusy) return;
      // Every account that alerts needs a valid number; an account turned
      // off keeps its last valid one.
      for (var r = 0; r < rows.length; r += 1) {
        if (!rows[r].enabled) continue;
        var typed = parseAlertThreshold(rows[r].input.value);
        if (typed === null) {
          rows[r].input.setAttribute("aria-invalid", "true");
          errorLine.textContent = "Enter a whole number from 1 to 100 for " + rows[r].name + ".";
          errorLine.hidden = false;
          rows[r].input.focus();
          return;
        }
        rows[r].thresholdPercent = typed;
      }
      errorLine.hidden = true;
      busy(true);
      var preferences = preferencesFromRows(
        rows,
        resetBox.checked,
        mode === "device" ? shownPreferences : null
      );
      if (preferences === null) {
        busy(false);
        errorLine.textContent = describeNotificationError(new Error("alerts_too_many"));
        errorLine.hidden = false;
        return;
      }
      // No promise step before turnOnDeviceAlerts: it asks for permission.
      finish(subscribed ? saveDeviceAlerts(preferences) : turnOnDeviceAlerts(preferences), true);
    });
    secondary.addEventListener("click", function () {
      if (notificationBusy) return;
      if (!subscribed) {
        closeAlertPanel();
        return;
      }
      busy(true);
      finish(turnOffDeviceAlerts(), true);
    });

    // Matched by account id, not position: a refresh can reorder accounts.
    if (focusedKey) {
      var keyed = alertsPanelEl.querySelectorAll("[data-focus]");
      for (var k = 0; k < keyed.length; k += 1) {
        if (keyed[k].getAttribute("data-focus") === focusedKey) {
          keyed[k].focus();
          break;
        }
      }
    }
  }

  function syncLegacyNotificationControl() {
    if (!notificationButton || id === DEMO_ID || !pushSupported() || !payload) {
      if (notificationButton) notificationButton.hidden = true;
      setNotificationTestButton(false, true);
      return Promise.resolve();
    }

    var alertsConfigured = hasEnabledAlertAccounts(payload);
    setNotificationTestButton(false, true);
    return (serviceWorkerPromise || Promise.reject(new Error("service_worker_unavailable")))
      .then(function (registration) {
        if (!registration) throw new Error("service_worker_unavailable");
        return registration.pushManager.getSubscription();
      })
      .then(function (subscription) {
        pushSubscription = subscription;
        if (subscription) {
          var association = associatedPushReadId === id
            ? Promise.resolve()
            : fetch(API_BASE + "/u/" + id + "/push-subscription", {
              method: "POST",
              headers: { "Content-Type": "application/json" },
              body: JSON.stringify(subscription.toJSON())
            }).then(function (response) {
              if (!response.ok) return responseError(response, "subscription_rejected");
              associatedPushReadId = id;
            });
          return association.then(function () {
            applyNotificationControl(resolveNotificationControl({
              alertsConfigured: alertsConfigured,
              permission: Notification.permission,
              pushReady: true,
              subscribed: true,
              supported: true
            }));
          });
        } else if (!alertsConfigured) {
          notificationButton.hidden = true;
        } else {
          return fetchPushConfiguration().then(function () {
            applyNotificationControl(resolveNotificationControl({
              alertsConfigured: alertsConfigured,
              permission: Notification.permission,
              pushReady: true,
              subscribed: false,
              supported: true
            }));
          });
        }
      })
      .catch(function (error) {
        var message = describeNotificationError(error);
        var control = resolveNotificationControl({
          alertsConfigured: hasEnabledAlertAccounts(payload),
          permission: Notification.permission,
          pushReady: false,
          subscribed: Boolean(pushSubscription),
          supported: true
        });
        if (control.state === "unavailable") control.title = message;
        applyNotificationControl(control);
        show(notificationEl, message);
      });
  }

  function unregisterBrowserAlerts() {
    if (!pushSubscription) return Promise.resolve();
    var subscription = pushSubscription;
    return fetch(API_BASE + "/u/" + id + "/push-subscription", {
      method: "DELETE",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ endpoint: subscription.endpoint })
    })
      .catch(function () { /* unsubscribe locally even if server cleanup fails */ })
      .then(function () { return subscription.unsubscribe(); })
      .then(function () {
        pushSubscription = null;
        associatedPushReadId = null;
        show(notificationEl, "Browser alerts are off on this device.");
      });
  }

  function registerBrowserAlerts() {
    if (!hasEnabledAlertAccounts(payload)) return Promise.resolve();
    return Notification.requestPermission()
      .then(function (permission) {
        if (permission !== "granted") throw new Error("permission_denied");
        return Promise.all([
          serviceWorkerPromise,
          fetchPushConfiguration()
        ]);
      })
      .then(function (results) {
        var registration = results[0];
        var configuration = results[1];
        if (!registration) throw new Error("service_worker_unavailable");
        return registration.pushManager.subscribe({
          userVisibleOnly: true,
          applicationServerKey: applicationServerKey(configuration.publicKey)
        }).then(function (subscription) {
          return fetch(API_BASE + "/u/" + id + "/push-subscription", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify(subscription.toJSON())
          }).then(function (response) {
            if (!response.ok) {
              return subscription.unsubscribe().then(function () {
                return responseError(response, "subscription_rejected");
              });
            }
            pushSubscription = subscription;
            associatedPushReadId = id;
            return registration.showNotification("Browser alerts are ready", {
              body: "This device will notify you when a selected quota crosses its threshold or has a weekly reset.",
              icon: "icon-192.png",
              badge: "icon-192.png",
              tag: "usage-alert-test",
              data: { url: window.location.href }
            });
          });
        });
      })
      .then(function () {
        show(notificationEl, "Browser alerts are on for this device.");
      });
  }

  function setupNotifications() {
    if (!notificationButton || (!pushSupported() && !homeScreenRequiredForPush())) return;
    wireAlertPanel();
    notificationButton.addEventListener("click", function () {
      var state = notificationButton.getAttribute("data-state");
      if (state === "install") {
        show(notificationEl, HOME_SCREEN_HELP);
        return;
      }
      if (deviceAlertsMode) {
        if (notificationBusy) return;
        // The dialog itself, not alertPanelOpen: Esc closes it a moment
        // before its close event updates the flag.
        if (alertsPanelEl && alertsPanelEl.open) closeAlertPanel();
        else openAlertPanel();
        return;
      }
      if (notificationBusy) return;
      notificationBusy = true;
      notificationButton.disabled = true;
      var action = pushSubscription ? unregisterBrowserAlerts() : registerBrowserAlerts();
      action.catch(function (error) {
        show(notificationEl, describeNotificationError(error));
      }).then(function () {
        notificationBusy = false;
        return syncNotificationControl();
      });
    });
    if (notificationTestButton) {
      notificationTestButton.addEventListener("click", function () {
        if (Notification.permission !== "granted") {
          show(notificationEl, "Enable browser alerts first, then test the notification.");
          return;
        }
        notificationTestButton.disabled = true;
        (serviceWorkerPromise || Promise.reject(new Error("service_worker_unavailable")))
          .then(function (registration) {
            if (!registration) throw new Error("service_worker_unavailable");
            return registration.showNotification("AI Usage Tray test notification", {
              body: "Test successful. Weekly usage reset alerts will appear here.",
              icon: "icon-192.png",
              badge: "icon-192.png",
              tag: "usage-alert-test",
              data: { url: window.location.href }
            });
          })
          .then(function () {
            show(notificationEl, "Test notification sent to this device.");
          })
          .catch(function () {
            show(notificationEl, "The test notification could not be shown. Try enabling alerts again.");
          })
          .then(function () {
            notificationTestButton.disabled = false;
          });
      });
    }
  }

  // --- theme -----------------------------------------------------------
  // Auto (system) -> Light -> Dark -> Auto. Only the two forced modes set
  // data-theme on <html>; Auto removes it and lets the media query decide.

  var THEME_MODES = ["auto", "light", "dark"];
  var THEME_LABELS = { auto: "System", light: "Light", dark: "Dark" };
  var PAGE_COLORS = { light: "#EDE8E0", dark: "#1A2233" };

  var themeButton = document.getElementById("theme-toggle");
  var themeMode = "auto";

  // The two <meta name="theme-color"> tags carry the Auto defaults. For a forced
  // mode both are pinned to the same colour and their media queries dropped, so
  // the browser chrome follows the page instead of the system.
  function syncThemeColor(mode) {
    var metas = document.querySelectorAll('meta[name="theme-color"][data-scheme]');
    for (var i = 0; i < metas.length; i++) {
      var meta = metas[i];
      var scheme = meta.getAttribute("data-scheme");
      if (mode === "light" || mode === "dark") {
        meta.setAttribute("content", PAGE_COLORS[mode]);
        meta.removeAttribute("media");
      } else {
        meta.setAttribute("content", PAGE_COLORS[scheme]);
        meta.setAttribute("media", "(prefers-color-scheme: " + scheme + ")");
      }
    }
  }

  function applyTheme(mode) {
    themeMode = THEME_MODES.indexOf(mode) === -1 ? "auto" : mode;

    if (themeMode === "auto") {
      document.documentElement.removeAttribute("data-theme");
    } else {
      document.documentElement.setAttribute("data-theme", themeMode);
    }
    syncThemeColor(themeMode);

    if (themeButton) {
      var label = "Theme: " + THEME_LABELS[themeMode];
      themeButton.setAttribute("data-mode", themeMode);
      themeButton.setAttribute("aria-label", label);
      themeButton.setAttribute("title", label + " (click to change)");
    }
  }

  function setupTheme() {
    applyTheme(readStored(THEME_KEY) || "auto");
    if (!themeButton) return;

    themeButton.hidden = false;
    themeButton.addEventListener("click", function () {
      var next = THEME_MODES[(THEME_MODES.indexOf(themeMode) + 1) % THEME_MODES.length];
      applyTheme(next);
      writeStored(THEME_KEY, next);
    });
  }

  // --- percentage display ---------------------------------------------
  // Number and fill show either usage or capacity left. The band still comes
  // from canonical usage, so green always means capacity is available and red
  // always means the quota is near exhaustion.

  var percentToggle = document.getElementById("percent-toggle");
  var percentButtons = percentToggle
    ? percentToggle.querySelectorAll("[data-percent-mode]")
    : [];
  var percentMode = "used";
  var hasPercentModeOverride = false;

  function applyPercentMode(mode, renderPayload) {
    percentMode = mode === "left" ? "left" : "used";

    for (var i = 0; i < percentButtons.length; i++) {
      var button = percentButtons[i];
      button.setAttribute(
        "aria-pressed",
        button.getAttribute("data-percent-mode") === percentMode ? "true" : "false"
      );
    }

    if (payload && renderPayload !== false) render();
  }

  function setupPercentToggle() {
    var storedMode = readStored(PERCENT_MODE_KEY);
    hasPercentModeOverride = storedMode === "left" || storedMode === "used";
    applyPercentMode(resolvePercentMode(storedMode, null), false);
    if (!percentToggle) return;

    percentToggle.hidden = false;
    for (var i = 0; i < percentButtons.length; i++) {
      percentButtons[i].addEventListener("click", function () {
        var next = this.getAttribute("data-percent-mode");
        var other = null;
        for (var j = 0; j < percentButtons.length; j++) {
          if (percentButtons[j] !== this) other = percentButtons[j];
        }
        // On a phone only the active option is shown, so tapping it flips
        // the mode and focus moves to the option that takes its place.
        var flip = next === percentMode && other && !other.getClientRects().length;
        if (flip) next = other.getAttribute("data-percent-mode");
        var hadFocus = document.activeElement === this;
        hasPercentModeOverride = true;
        applyPercentMode(next);
        writeStored(PERCENT_MODE_KEY, percentMode);
        if (flip && hadFocus) other.focus();
      });
    }
  }

  // "1d 12h" / "4h 21m" / "12m"
  function formatDuration(ms) {
    var minutes = Math.floor(ms / 60000);
    if (minutes < 1) return "under a minute";
    var days = Math.floor(minutes / 1440);
    var hours = Math.floor((minutes % 1440) / 60);
    if (days > 0) return days + "d " + hours + "h";
    if (hours > 0) return hours + "h " + (minutes % 60) + "m";
    return minutes + "m";
  }

  function formatWhen(date) {
    var sameDay = date.toDateString() === new Date().toDateString();
    if (sameDay) {
      return date.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
    }
    return date.toLocaleString([], {
      month: "short", day: "numeric", hour: "2-digit", minute: "2-digit"
    });
  }

  function parseDate(value) {
    if (typeof value !== "string" || !value) return null;
    var date = new Date(value);
    return isNaN(date.getTime()) ? null : date;
  }

  // "expires in 28 days". Deliberately not a formatted date: the browser's own
  // locale turned that into Hebrew on an otherwise English page. A day count
  // reads the same everywhere.
  //
  // Counted in calendar days, not in 24h blocks, so "today" means today
  // whatever the hour, and a daylight-saving shift cannot move the number.
  // Returns null once the expiry day itself is behind us; the caller then drops
  // the clause and keeps the rest of the chip.
  function formatDaysUntil(date, now) {
    var days = Math.round((startOfDay(date) - startOfDay(new Date(now))) / 86400000);
    if (days < 0) return null;
    if (days === 0) return "expires today";
    if (days === 1) return "expires in 1 day";
    return "expires in " + days + " days";
  }

  function startOfDay(date) {
    return new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
  }

  // used -> band. The number alone decides: green 0-49, yellow 50-74,
  // orange 75-89, red 90-100. The same rule runs on every surface of the
  // product, so one percentage can never wear two colours.
  //
  // Provider-reported severity is still carried in the payload (the schema is
  // untouched) but deliberately has no say here: a provider that called 71%
  // "normal" used to paint it green while the widget painted it yellow.
  function classify(used) {
    if (used >= 90) return "red";
    if (used >= 75) return "orange";
    if (used >= 50) return "yellow";
    return "green";
  }

  var STATE_RANK = { green: 1, yellow: 2, orange: 3, red: 4 };

  function clampPercent(value) {
    var number = typeof value === "number" ? value : Number(value);
    if (!isFinite(number)) return 0;
    return Math.min(100, Math.max(0, number));
  }

  // --- rendering -------------------------------------------------------

  function renderMessage(heading, paragraphs) {
    // The cards are about to go. Ending the drag now releases its listeners;
    // the list would not see the pointer again once it leaves the page.
    if (drag) finishDrag(false);
    clear(content);
    var box = el("section", "message");
    box.appendChild(el("h2", null, heading));
    paragraphs.forEach(function (part) {
      var p = el("p");
      if (typeof part === "string") {
        p.textContent = part;
      } else {
        p.appendChild(document.createTextNode(part.before || ""));
        p.appendChild(el("span", "example", part.example));
        p.appendChild(document.createTextNode(part.after || ""));
      }
      box.appendChild(p);
    });
    content.appendChild(box);
  }

  function link(className, href, text) {
    var node = el("a", className, text);
    node.href = href;
    node.rel = "noopener";
    return node;
  }

  // Shown when the link carries no id: explain what the page is and where the
  // link comes from, nothing more.
  function renderLanding() {
    clear(content);

    var box = el("section", "landing");
    box.appendChild(el("h2", null, "AI Usage Tray"));
    box.appendChild(el("p", null,
      "This page shows live AI subscription usage (Claude, Codex, Z.AI, " +
      "Copilot and Antigravity) shared from the AI Usage Tray app for Windows. To get your own " +
      "link, install the app, enable Settings → Remote view and press Copy link."));

    var actions = el("div", "landing-actions");
    actions.appendChild(link("button button-primary", RELEASES_URL, "Download for Windows"));
    actions.appendChild(link("button button-secondary", REPO_URL, "GitHub"));
    box.appendChild(actions);

    content.appendChild(box);
  }

  function windowsOf(account) {
    return Array.isArray(account.windows) ? account.windows : [];
  }

  // The account dot follows its worst window, by band.
  function worstState(account) {
    var rows = windowsOf(account);
    var worst = null;
    rows.forEach(function (row) {
      if (!row || typeof row !== "object") return;
      var state = classify(clampPercent(row.usedPercent));
      if (worst === null || STATE_RANK[state] > STATE_RANK[worst]) worst = state;
    });
    return worst;
  }

  function orderAccounts(data) {
    var accounts = Array.isArray(data.accounts) ? data.accounts.slice() : [];
    var primaryIndex = -1;
    if (typeof data.primary === "string" && data.primary) {
      for (var i = 0; i < accounts.length; i++) {
        if (accounts[i] && accounts[i].id === data.primary) {
          primaryIndex = i;
          break;
        }
      }
    }
    if (primaryIndex > 0) {
      accounts.unshift(accounts.splice(primaryIndex, 1)[0]);
    }
    return accounts;
  }

  // Number and fill follow the selected view. The band stays tied to canonical
  // usage so its warning meaning remains stable in both modes.
  function renderMeterRow(accountName, source, now) {
    var used = clampPercent(source.usedPercent);
    var left = 100 - used;
    var state = classify(used);
    var label = typeof source.label === "string" && source.label ? source.label : "Usage";
    var scope = typeof source.scope === "string" && source.scope ? source.scope : null;
    var displayed = percentMode === "left" ? left : used;
    var shown = Math.round(displayed);
    var displayLabel = percentMode === "left" ? "remaining" : "used";

    var row = el("div", "meter-row is-" + state);

    var top = el("div", "meter-top");
    var labelBox = el("div", "meter-label-row");
    labelBox.appendChild(el("span", "meter-label", label));
    // A model-scoped window: the chip is what separates "Weekly" for the whole
    // account from "Weekly" for one model.
    if (scope) labelBox.appendChild(el("span", "scope-chip", scope));
    top.appendChild(labelBox);
    top.appendChild(el("span", "meter-value", shown + "%"));
    row.appendChild(top);

    var track = el("div", "meter-track");
    track.setAttribute("role", "meter");
    track.setAttribute("aria-valuemin", "0");
    track.setAttribute("aria-valuemax", "100");
    track.setAttribute("aria-valuenow", String(shown));
    track.setAttribute("aria-valuetext", shown + "% " + displayLabel);
    track.setAttribute("aria-label", accountName + ": " + (scope ? scope + " " + label : label));

    var fill = el("div", "meter-fill");
    fill.style.width = displayed + "%";
    track.appendChild(fill);
    row.appendChild(track);

    var resetsAt = parseDate(source.resetsAt);
    if (resetsAt) {
      var delta = resetsAt.getTime() - now;
      row.appendChild(el(
        "div",
        "meter-reset",
        delta > 0 ? "Resets in " + formatDuration(delta) : "Resetting now"
      ));
    }

    return row;
  }

  // Codex and Claude hand out redeemable "usage limit reset" credits. They
  // belong to the account rather than to any one window, so they sit under the
  // header as a quiet line of their own. Absent from the payload when there is none.
  function renderResetCredits(source, now, account) {
    if (!source || typeof source !== "object") return null;

    var available = Math.floor(Number(source.available));
    if (!isFinite(available) || available < 1) return null;

    var text = available === 1
      ? "1 reset available"
      : available + " resets available";

    var expiresAt = parseDate(source.expiresAt);
    if (expiresAt) {
      var expiry = formatDaysUntil(expiresAt, now);
      if (expiry) text += ", " + expiry;
    }

    var box = el("div", "resets");
    var button = el("button", "reset-chip", text);
    button.type = "button";
    button.dataset.resetAccount = account.id;
    button.setAttribute("aria-haspopup", "dialog");
    button.setAttribute("aria-label", "View resets for " + (account.name || "Account"));
    button.addEventListener("click", function () { openResetDetails(account); });
    box.appendChild(button);
    var notice = resetExpiryNotice(source, now);
    if (notice) box.appendChild(el("p", "reset-notice", notice));
    return box;
  }

  // --- account order -----------------------------------------------------

  function accountIds(accounts) {
    return accounts
      .filter(function (account) { return account && typeof account.id === "string" && account.id; })
      .map(function (account) { return account.id; });
  }

  function sameIds(a, b) {
    return a.length === b.length && a.every(function (value, index) { return value === b[index]; });
  }

  function orderKey() {
    return ACCOUNT_ORDER_KEY_PREFIX + id;
  }

  function currentOrder() {
    if (savedOrder === undefined) savedOrder = parseAccountOrder(readStored(orderKey()));
    return savedOrder;
  }

  function clearOrder() {
    savedOrder = null;
    removeStored(orderKey());
  }

  function cardIds() {
    return Array.from(content.querySelectorAll(".card[data-account-id]")).map(function (card) {
      return card.dataset.accountId;
    });
  }

  // An order equal to the default is not saved, so "Reset order" stays hidden
  // and the primary account keeps leading for accounts added later.
  function saveOrder(ids) {
    if (payload && sameIds(ids, accountIds(orderAccounts(payload)))) {
      clearOrder();
      return;
    }
    savedOrder = ids;
    writeStored(orderKey(), JSON.stringify(ids));
  }

  function announceOrder(text) {
    if (!orderStatusEl) {
      orderStatusEl = el("p", "sr-only");
      orderStatusEl.setAttribute("role", "status");
      document.body.appendChild(orderStatusEl);
    }
    // Clear first so the same sentence twice is still announced twice.
    orderStatusEl.textContent = "";
    window.setTimeout(function () { orderStatusEl.textContent = text; }, 50);
  }

  function nameOfCard(accountId) {
    var account = payload && (payload.accounts || []).find(function (item) { return item && item.id === accountId; });
    return account && typeof account.name === "string" && account.name ? account.name : "Account";
  }

  function focusHandle(accountId) {
    var handle = Array.from(content.querySelectorAll("[data-order-handle]")).find(function (button) {
      return button.dataset.orderHandle === accountId;
    });
    if (handle) handle.focus();
  }

  function onHandleKey(event) {
    var accountId = event.currentTarget.dataset.orderHandle;
    var ids = cardIds();
    var from = ids.indexOf(accountId);
    if (from < 0) return;
    var to;
    if (event.key === "ArrowUp" || event.key === "ArrowLeft") to = from - 1;
    else if (event.key === "ArrowDown" || event.key === "ArrowRight") to = from + 1;
    else if (event.key === "Home") to = 0;
    else if (event.key === "End") to = ids.length - 1;
    else return;
    event.preventDefault();
    to = Math.max(0, Math.min(ids.length - 1, to));
    if (to === from) return;
    ids.splice(to, 0, ids.splice(from, 1)[0]);
    saveOrder(ids);
    render();
    announceOrder("Moved " + nameOfCard(accountId) + " to position " + (to + 1) + " of " + ids.length + ".");
  }

  function renderOrderHandle(account, name) {
    var button = el("button", "order-handle");
    button.type = "button";
    button.dataset.orderHandle = account.id;
    button.title = "Drag to reorder";
    button.setAttribute("aria-label", "Reorder " + name + ". Use the arrow keys to move it.");
    var svg = document.createElementNS(SVG_NS, "svg");
    svg.setAttribute("viewBox", "0 0 16 16");
    svg.setAttribute("aria-hidden", "true");
    svg.setAttribute("focusable", "false");
    [[5.5, 3], [10.5, 3], [5.5, 8], [10.5, 8], [5.5, 13], [10.5, 13]].forEach(function (point) {
      var circle = document.createElementNS(SVG_NS, "circle");
      circle.setAttribute("cx", point[0]);
      circle.setAttribute("cy", point[1]);
      circle.setAttribute("r", "1.5");
      svg.appendChild(circle);
    });
    button.appendChild(svg);
    button.addEventListener("pointerdown", startDrag);
    button.addEventListener("keydown", onHandleKey);
    return button;
  }

  // Pointer Events cover mouse, pen and touch alike. The handle has
  // touch-action: none, so a touch on it drags while the rest of the card
  // still scrolls the page.
  function startDrag(event) {
    if (drag || !event.isPrimary || event.button !== 0) return;
    var handle = event.currentTarget;
    var card = handle.closest(".card");
    var list = card && card.parentNode;
    if (!card || !list) return;
    event.preventDefault();
    // Capture on the list, not the handle: moving the card through the list
    // detaches the handle for a moment, and that would release the capture.
    try { list.setPointerCapture(event.pointerId); } catch (error) { /* drag still works without capture on most pointers */ }
    var rect = card.getBoundingClientRect();
    drag = {
      pointerId: event.pointerId,
      card: card,
      list: list,
      startX: event.clientX,
      startY: event.clientY,
      x: event.clientX,
      y: event.clientY,
      offsetX: event.clientX - rect.left,
      offsetY: event.clientY - rect.top,
      startIds: cardIds(),
      moved: false,
      scrollSpeed: 0,
      scrollFrame: 0
    };
    list.addEventListener("pointermove", onDragMove);
    list.addEventListener("pointerup", onDragEnd);
    list.addEventListener("pointercancel", onDragCancel);
    list.addEventListener("lostpointercapture", onDragCancel);
    document.addEventListener("keydown", onDragKey, true);
  }

  function onDragMove(event) {
    if (!drag || event.pointerId !== drag.pointerId) return;
    drag.x = event.clientX;
    drag.y = event.clientY;
    if (!drag.moved) {
      if (Math.hypot(drag.x - drag.startX, drag.y - drag.startY) < DRAG_THRESHOLD_PX) return;
      drag.moved = true;
      drag.card.classList.add("is-dragging");
      document.body.classList.add("is-sorting");
    }
    followPointer();
    updateDragScroll();
  }

  // Move the card in the list to where the pointer is, then draw it under the
  // pointer. Its natural slot is left empty, which shows where it will land.
  function followPointer() {
    var card = drag.card;
    var under = document.elementFromPoint(drag.x, drag.y);
    var target = under && under.closest(".card");
    if (target && target !== card && target.parentNode === drag.list) {
      var bounds = target.getBoundingClientRect();
      var after = drag.y > bounds.top + bounds.height / 2;
      var reference = after ? target.nextSibling : target;
      if (reference !== card && card.nextSibling !== reference) drag.list.insertBefore(card, reference);
    }
    card.style.transform = "";
    var natural = card.getBoundingClientRect();
    card.style.transform = "translate(" + (drag.x - drag.offsetX - natural.left) + "px, " +
      (drag.y - drag.offsetY - natural.top) + "px)";
  }

  // Near the top or bottom edge the page scrolls, faster the closer it gets.
  function updateDragScroll() {
    var edge = DRAG_SCROLL_EDGE_PX;
    var height = window.innerHeight;
    var speed = 0;
    if (drag.y < edge) speed = -Math.ceil((edge - drag.y) / 3);
    else if (drag.y > height - edge) speed = Math.ceil((drag.y - (height - edge)) / 3);
    drag.scrollSpeed = speed;
    if (speed && !drag.scrollFrame) drag.scrollFrame = window.requestAnimationFrame(scrollStep);
  }

  function scrollStep() {
    if (!drag) return;
    drag.scrollFrame = 0;
    if (!drag.scrollSpeed) return;
    var before = window.scrollY;
    window.scrollBy(0, drag.scrollSpeed);
    if (window.scrollY === before) return;
    followPointer();
    drag.scrollFrame = window.requestAnimationFrame(scrollStep);
  }

  function onDragKey(event) {
    if (event.key !== "Escape") return;
    event.preventDefault();
    event.stopPropagation();
    finishDrag(false);
  }

  function onDragEnd(event) {
    if (drag && event.pointerId === drag.pointerId) finishDrag(true);
  }

  function onDragCancel(event) {
    if (drag && event.pointerId === drag.pointerId) finishDrag(false);
  }

  function finishDrag(commit) {
    var state = drag;
    drag = null;
    var list = state.list;
    list.removeEventListener("pointermove", onDragMove);
    list.removeEventListener("pointerup", onDragEnd);
    list.removeEventListener("pointercancel", onDragCancel);
    list.removeEventListener("lostpointercapture", onDragCancel);
    document.removeEventListener("keydown", onDragKey, true);
    if (state.scrollFrame) window.cancelAnimationFrame(state.scrollFrame);
    try { list.releasePointerCapture(state.pointerId); } catch (error) { /* already released */ }
    state.card.classList.remove("is-dragging");
    state.card.style.transform = "";
    document.body.classList.remove("is-sorting");

    var ids = cardIds();
    var changed = commit && state.moved && state.card.isConnected && !sameIds(ids, state.startIds);
    if (changed) {
      saveOrder(ids);
      var accountId = state.card.dataset.accountId;
      announceOrder("Moved " + nameOfCard(accountId) + " to position " + (ids.indexOf(accountId) + 1) + " of " + ids.length + ".");
    }
    // A cancelled drag re-renders from the saved order, which puts the card back.
    if (state.moved || renderPending) {
      renderPending = false;
      render();
    }
  }

  function renderOrderReset() {
    var row = el("div", "order-reset");
    var button = el("button", "order-reset-button", "Reset order");
    button.type = "button";
    button.addEventListener("click", function () {
      clearOrder();
      render();
      var first = content.querySelector("[data-order-handle]");
      if (first) first.focus();
      announceOrder("Restored the default account order.");
    });
    row.appendChild(button);
    return row;
  }

  function renderCard(account, isPrimary, now, reorderable) {
    var name = typeof account.name === "string" && account.name ? account.name : "Account";
    var card = el("article", "card");
    var canMove = reorderable && typeof account.id === "string" && account.id;
    if (canMove) card.dataset.accountId = account.id;

    var head = el("div", "card-head");
    var worst = worstState(account);
    var dotState = account.blocked ? "red" : (worst === null ? "none" : worst);
    var dot = el("span", "dot is-" + dotState);
    dot.setAttribute("aria-hidden", "true");
    head.appendChild(dot);
    head.appendChild(renderProviderIcon(account.provider));

    var heading = el("h2", "account-name", name);
    if (isPrimary) {
      var star = el("span", "star", "★");
      star.setAttribute("aria-hidden", "true");
      heading.appendChild(star);
      heading.appendChild(el("span", "sr-only", " (primary account)"));
    }
    head.appendChild(heading);

    if (typeof account.plan === "string" && account.plan) {
      head.appendChild(el("span", "chip", account.plan));
    }
    if (canMove) head.appendChild(renderOrderHandle(account, name));
    card.appendChild(head);

    // The provider is refusing requests right now. That is a different fact
    // from any single window reading 100%, so it gets its own line.
    if (account.blocked) {
      card.appendChild(el("p", "blocked-banner", "Limit reached - requests are being refused."));
    }

    var resets = renderResetCredits(account.resetCredits, now, account);
    if (resets) card.appendChild(resets);

    var spend = account.spend && typeof account.spend.usedUsd === "number" ? account.spend : null;
    if (spend) card.appendChild(el("p", "spend-line", spendSummary(spend, percentMode)));

    var rows = windowsOf(account);
    if (rows.length === 0 && spend) {
      card.appendChild(renderSpendBreakdown(account.id, spend));
      return card;
    }
    if (rows.length === 0) {
      card.appendChild(el("p", "card-empty", "No usage windows reported."));
      return card;
    }

    var meters = el("div", "meters");
    rows.forEach(function (source) {
      if (source && typeof source === "object") {
        meters.appendChild(renderMeterRow(name, source, now));
      }
    });
    card.appendChild(meters);
    if (spend) card.appendChild(renderSpendBreakdown(account.id, spend));
    return card;
  }

  var openBreakdowns = new Set();

  function renderSpendBreakdown(accountId, spend) {
    if (!Array.isArray(spend.byKey)) {
      return el("p", "spend-note", "The breakdown by API key is not available right now.");
    }
    var rows = spend.byKey.map(function (key) {
      return { name: key.name, project: key.project, usedUsd: key.usedUsd };
    });
    if (spend.moreKeys) rows.push({ name: spend.moreKeys.count + " more", usedUsd: spend.moreKeys.usedUsd });
    if (rows.length === 0) return document.createDocumentFragment();

    var details = el("details", "spend-breakdown");
    details.open = openBreakdowns.has(accountId);
    details.addEventListener("toggle", function () {
      if (details.open) openBreakdowns.add(accountId);
      else openBreakdowns.delete(accountId);
    });
    details.appendChild(el("summary", null, "Used by API key"));
    var list = el("ul", "spend-keys");
    rows.forEach(function (row) {
      var item = el("li", "spend-key");
      var label = el("div", "spend-key-label");
      label.appendChild(el("span", "spend-key-name", row.name));
      if (row.project) label.appendChild(el("span", "spend-key-project", row.project));
      item.appendChild(label);
      item.appendChild(el("span", "spend-key-amount", formatUsd(row.usedUsd)));
      list.appendChild(item);
    });
    details.appendChild(list);
    return details;
  }

  var resetDialog = null;
  var resetDialogBody = null;
  var resetAccountId = null;

  function fillResetDetails(account, now) {
    resetDialogBody.replaceChildren();
    resetDialogBody.appendChild(el("p", "reset-account", account.name || "Account"));
    var source = account.resetCredits || {};
    var credits = Array.isArray(source.credits) ? source.credits.filter(function (credit) { return credit && typeof credit === "object"; }) : null;
    var count = Math.max(0, Math.floor(Number(source.available) || 0));
    // A Claude grant can carry several uses (usesLeft), so the rows are
    // measured against the count by their uses, not by their number.
    var listedUses = (credits || []).reduce(function (sum, credit) {
      var uses = Math.floor(Number(credit.usesLeft));
      return sum + (isFinite(uses) && uses > 1 ? uses : 1);
    }, 0);
    var complete = credits && source.detailsComplete === true && listedUses === count;
    resetDialogBody.appendChild(el("p", "reset-summary", !count ? "No resets available in this account." : !credits
      ? count + " resets available. Details are unavailable. Refresh the desktop app to publish them."
      : complete ? "All " + count + " resets loaded." : credits.length + " of " + count + " resets loaded. Details are incomplete."));
    var notice = resetExpiryNotice(source, now);
    if (notice) resetDialogBody.appendChild(el("p", "reset-notice", notice));
    (credits || []).slice().sort(function (a, b) {
      return (parseDate(a.expiresAt) || Infinity) - (parseDate(b.expiresAt) || Infinity);
    }).forEach(function (credit) {
      var card = el("article", "reset-detail");
      var title = typeof credit.title === "string" && credit.title.trim() ? credit.title : "Usage limit reset";
      var uses = Math.floor(Number(credit.usesLeft));
      if (isFinite(uses) && uses > 1) title += " (" + uses + " uses left)";
      card.appendChild(el("h3", "", title));
      if (typeof credit.description === "string" && credit.description) card.appendChild(el("p", "", credit.description));
      var expiry = resetExpiryInfo(credit.expiresAt, now);
      card.appendChild(el("p", "reset-date", expiry ? "Expires " + expiry.date.toLocaleString() + " (" + expiry.text + ")" : "No expiration"));
      var granted = parseDate(credit.grantedAt);
      card.appendChild(el("p", "reset-date", granted ? "Granted " + granted.toLocaleString() : "Grant date unavailable"));
      if (credit.resetType !== "codexRateLimits" && credit.resetType !== "claudeRateLimits") card.appendChild(el("p", "reset-date", "This reset type cannot be used in the desktop app."));
      resetDialogBody.appendChild(card);
    });
    if (count) resetDialogBody.appendChild(el("p", "reset-summary", "To use a reset, open this account in the desktop app."));
  }

  function openResetDetails(account) {
    if (!resetDialog) {
      resetDialog = el("dialog", "reset-dialog");
      resetDialog.setAttribute("aria-labelledby", "reset-dialog-title");
      var header = el("div", "reset-dialog-header");
      var heading = el("h2", "", "Usage resets");
      heading.id = "reset-dialog-title";
      header.appendChild(heading);
      var close = el("button", "reset-close", "Close");
      close.type = "button";
      close.autofocus = true;
      close.addEventListener("click", function () { resetDialog.close(); });
      header.appendChild(close);
      resetDialog.appendChild(header);
      resetDialogBody = el("div", "reset-dialog-body");
      resetDialog.appendChild(resetDialogBody);
      resetDialog.addEventListener("click", function (event) {
        var bounds = resetDialog.getBoundingClientRect();
        if (event.target === resetDialog && (event.clientX < bounds.left || event.clientX > bounds.right || event.clientY < bounds.top || event.clientY > bounds.bottom)) resetDialog.close();
      });
      resetDialog.addEventListener("close", function () {
        var id = resetAccountId;
        resetAccountId = null;
        var trigger = Array.from(document.querySelectorAll("[data-reset-account]")).find(function (button) { return button.dataset.resetAccount === String(id); });
        if (trigger) trigger.focus();
      });
      document.body.appendChild(resetDialog);
    }
    resetAccountId = account.id;
    fillResetDetails(account, Date.now());
    resetDialog.showModal();
  }

  function render() {
    if (!payload) return;
    // Rebuilding the cards would pull the dragged one out from under the
    // pointer. The drag renders once it ends.
    if (drag) {
      renderPending = true;
      return;
    }

    var now = Date.now();
    if (resetDialog && resetDialog.open) {
      var openAccount = (payload.accounts || []).find(function (account) { return account.id === resetAccountId; });
      if (openAccount) fillResetDetails(openAccount, now);
      else resetDialog.close();
    }
    var generatedAt = parseDate(payload.generatedAt);

    if (generatedAt) {
      var age = now - generatedAt.getTime();
      if (age < 0) age = 0;
      // "Updated " is its own span so a phone can drop the word.
      setText(updatedAgeEl, age < 60000 ? "just now" : formatDuration(age) + " ago");
      updatedEl.hidden = false;

      if (age > STALE_MS) {
        show(staleEl, "The app hasn't reported since " + formatWhen(generatedAt) + ".");
      } else {
        hide(staleEl);
      }
    } else {
      updatedEl.hidden = true;
      hide(staleEl);
    }

    var defaultAccounts = orderAccounts(payload);
    var accounts = applyAccountOrder(defaultAccounts, currentOrder());
    if (accounts.length === 0) {
      renderMessage("No accounts yet", [
        "The app is connected but hasn't reported any accounts."
      ]);
      return;
    }

    var list = el("div", "cards");
    var reorderable = accountIds(accounts).length > 1;
    accounts.forEach(function (account) {
      if (!account || typeof account !== "object") return;
      var isPrimary = typeof payload.primary === "string" && account.id === payload.primary;
      list.appendChild(renderCard(account, isPrimary, now, reorderable));
    });

    var active = document.activeElement;
    var focusedHandle = active && content.contains(active) && active.dataset ? active.dataset.orderHandle : null;
    clear(content);
    content.appendChild(list);
    if (focusedHandle) focusHandle(focusedHandle);
    if (reorderable && !sameIds(accountIds(accounts), accountIds(defaultAccounts))) {
      content.appendChild(renderOrderReset());
    }
  }

  // --- data ------------------------------------------------------------

  function load() {
    if (loading || !id) return;
    loading = true;

    fetch(API_BASE + "/u/" + id, {
      cache: "no-store",
      headers: { Accept: "application/json" }
    })
      .then(function (response) {
        if (response.status === 404) {
          var missing = new Error("not_found");
          missing.code = 404;
          throw missing;
        }
        if (!response.ok) throw new Error("http_" + response.status);
        return response.json();
      })
      .then(function (data) {
        if (!data || typeof data !== "object") throw new Error("bad_payload");
        payload = data;
        if (!hasPercentModeOverride) {
          applyPercentMode(resolvePercentMode(null, data.displayMode), false);
        }
        lastFetchAt = Date.now();
        hide(connectionEl);
        render();
        if (usageView) usageView.onSnapshot(data.usage);
        syncNotificationControl();
      })
      .catch(function (error) {
        if (error && error.code === 404) {
          payload = null;
          if (usageView) usageView.clear();
          updatedEl.hidden = true;
          hide(staleEl);
          hide(connectionEl);
          renderMessage("No data", [
            "The link may have expired (data expires after about a week " +
            "without the app running) or remote view is disabled."
          ]);
          return;
        }

        // Network or server hiccup: keep whatever is on screen and say so quietly.
        if (payload) {
          show(connectionEl, "Couldn't refresh just now, retrying shortly.");
        } else {
          renderMessage("Can't reach the server", [
            "The usage data couldn't be loaded. This page keeps trying every minute.",
            "If it never loads, check that the remote view address in config.js is correct."
          ]);
        }
      })
      .then(function () {
        loading = false;
      });
  }

  // --- start -----------------------------------------------------------

  // Offline shell only; it needs a secure context and is never required.
  function registerServiceWorker() {
    if (!window.isSecureContext || !navigator.serviceWorker) return;
    serviceWorkerPromise = navigator.serviceWorker.register("sw.js")
      .then(function () { return navigator.serviceWorker.ready; })
      .catch(function () { return null; });
  }

  function loadVersion() {
    if (!versionEl) return;
    fetch(API_BASE + "/version", {
      cache: "no-store",
      headers: { Accept: "application/json" }
    })
      .then(function (response) {
        if (!response.ok) throw new Error("version_unavailable");
        return response.json();
      })
      .then(function (data) {
        if (!data || typeof data.version !== "string" || !data.version.trim()) return;
        var version = data.version.trim();
        versionEl.textContent = "v" + version;
        versionEl.setAttribute("aria-label", "Remote view version " + version);
        versionEl.hidden = false;
      })
      .catch(function () { /* The viewer remains usable when an older relay has no version route. */ });
  }

  // Asks the relay for this view's manifest, whose start_url carries the id,
  // so "Add to Home Screen" opens this view. A relay that does not know the
  // query (static hosting, the Worker) answers with the static manifest.
  function pointManifestAtView(readId) {
    var link = document.querySelector('link[rel="manifest"]');
    if (link) link.setAttribute("href", "manifest.webmanifest?id=" + encodeURIComponent(readId));
  }

  function resolveId() {
    var params = new URLSearchParams(window.location.search);
    var raw = (params.get("id") || "").trim();
    if (raw === DEMO_ID || ID_PATTERN.test(raw)) return raw;

    // An explicit but unusable ?id= means "show me the landing page". Only a
    // link with no id at all falls back to the last id this device saw: an app
    // installed before the per-view manifest, or from a relay that does not
    // serve one, opens without an id.
    if (params.has("id")) return null;

    var stored = (readStored(LAST_ID_KEY) || "").trim();
    return ID_PATTERN.test(stored) ? stored : null;
  }

  // The Usage tab, when usage.js is loaded and the page has its containers.
  // A relay without the usage route (the Cloudflare Worker) never sets the
  // snapshot's usage flag, so the tab simply never appears there.
  function setupUsage() {
    var panel = document.getElementById("usage-panel");
    var tabList = document.getElementById("view-tabs");
    var quotaTab = document.getElementById("tab-quotas");
    var usageTab = document.getElementById("tab-usage");
    if (!window.UsageView || !panel || !tabList || !quotaTab || !usageTab) return;
    usageView = window.UsageView.createController({
      apiBase: API_BASE,
      readId: id,
      panel: panel,
      quotaPanel: content,
      tabList: tabList,
      quotaTab: quotaTab,
      usageTab: usageTab,
      providerIcon: renderProviderIcon
    });
  }

  function start() {
    setupTheme();
    loadVersion();
    registerServiceWorker();
    setupNotifications();

    var resolved = resolveId();
    if (!resolved) {
      renderLanding();
      return;
    }

    // An empty apiBase is allowed: it means the worker is proxied on this origin.
    if (typeof CONFIG.apiBase !== "string" ||
        API_BASE.indexOf("REPLACE-WITH-YOUR-WORKER-URL") !== -1) {
      renderMessage("Not configured yet", [
        "This page hasn't been pointed at a remote view address.",
        { before: "Set ", example: "apiBase", after: " in config.js on the server." }
      ]);
      return;
    }

    setupPercentToggle();
    id = resolved;
    // The demo is never remembered: an installed app must not be left pointing
    // at the sample because someone once opened the demo link on this device.
    if (id === DEMO_ID) {
      if (demoBadge) demoBadge.hidden = false;
    } else {
      writeStored(LAST_ID_KEY, id);
      pointManifestAtView(id);
    }
    setupUsage();
    renderMessage("Loading…", ["Fetching the latest usage snapshot."]);
    load();

    window.setInterval(load, REFRESH_MS);
    window.setInterval(render, TICK_MS);

    document.addEventListener("visibilitychange", function () {
      if (document.visibilityState !== "visible") return;
      render();
      if (Date.now() - lastFetchAt >= REFRESH_MS) load();
    });
  }

  start();
})();
