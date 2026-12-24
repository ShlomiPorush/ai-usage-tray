import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { afterEach, beforeEach, test } from "node:test";
import { createRequire } from "node:module";
import { fileURLToPath } from "node:url";
import {
  cloudflarePurgeUrls,
  createRemoteViewServer,
  deriveReadId,
  HEALTH_WRITE_PROBE_INTERVAL_MS,
  purgeCloudflareCache,
  readAllowedEndpointHosts,
  readCloudflarePurgeConfig,
  SnapshotStore,
  validatePayload,
} from "./server.mjs";
import {
  DEFAULT_SIGNING_KEY,
  signRequest,
} from "../shared/request-signing.mjs";
import {
  base64UrlEncode,
  sendWebPush,
  validatePushSubscription,
} from "../shared/web-push.mjs";

const require = createRequire(import.meta.url);
const {
  applyAccountOrder,
  parseAccountOrder,
  resetExpiryInfo,
  resetExpiryNotice,
  describeNotificationError,
  hasEnabledAlertAccounts,
  resolveNotificationControl,
  resolvePercentMode,
  formatUsd,
  spendSummary,
  adoptableAlertRevision,
  alertPanelRows,
  alertResetChoice,
  isDefiniteRejection,
  nextAlertRevision,
  preferencesFromRows,
  resolveDeviceAlertControl,
  parseAlertThreshold,
} = require("../../web/app.js");

test("viewer offers a device alert for an API organization only when it has a budget", () => {
  const accounts = [
    { id: "openai-api:budget", provider: "openai-api", alert: { enabled: false, thresholdPercent: 90 } },
    { id: "openai-api:open", provider: "openai-api" },
    { id: "claude:old-app", provider: "claude" },
  ];
  assert.deepEqual(alertPanelRows(accounts, null, null).map((row) => row.id), ["openai-api:budget", "claude:old-app"]);
});

test("viewer words the monthly spend like the desktop app in both modes", () => {
  const cases = [
    [{ usedUsd: 42.1, budgetUsd: 100 }, "used", "$42.10 of $100.00 used this month"],
    [{ usedUsd: 42.1, budgetUsd: 100 }, "left", "$57.90 of $100.00 remaining this month"],
    [{ usedUsd: 130, budgetUsd: 100 }, "left", "$0.00 of $100.00 remaining this month"],
    [{ usedUsd: 0.28, budgetUsd: 0.29 }, "left", "$0.01 of $0.29 remaining this month"],
    [{ usedUsd: 1234.5 }, "used", "$1,234.50 used this month"],
    [{ usedUsd: 1234.5 }, "left", "$1,234.50 used this month"],
    [{ usedUsd: 0.00004905 }, "used", "<$0.01 used this month"],
    [{ usedUsd: 1.005 }, "used", "$1.01 used this month"],
  ];
  for (const [spend, mode, expected] of cases) assert.equal(spendSummary(spend, mode), expected);
  assert.equal(formatUsd(0), "$0.00");
});

test("viewer builds the device alert panel from the snapshot and the stored rules", () => {
  const accounts = [
    { id: "Claude:Work", name: "Claude Work", alert: { enabled: true, thresholdPercent: 80, resetEnabled: true } },
    { id: "codex:home", name: "", alert: { enabled: false, thresholdPercent: 70 } },
    { name: "no id" },
  ];
  // Not subscribed yet: every account on at 90%.
  assert.deepEqual(alertPanelRows(accounts, null, null), [
    { id: "claude:work", name: "Claude Work", enabled: true, thresholdPercent: 90 },
    { id: "codex:home", name: "codex:home", enabled: true, thresholdPercent: 90 },
  ]);
  // Desktop mode starts from the desktop's own settings.
  assert.deepEqual(alertPanelRows(accounts, null, "desktop").map((row) => [row.enabled, row.thresholdPercent]), [
    [true, 80],
    [false, 70],
  ]);
  assert.equal(alertResetChoice(accounts, null, "desktop"), true);
  // Device mode: stored rules, and an account the device never saw at 90%.
  const stored = { accounts: { "claude:work": { enabled: false, thresholdPercent: 85 } }, resetAlerts: false };
  assert.deepEqual(alertPanelRows(accounts, stored, "device").map((row) => [row.enabled, row.thresholdPercent]), [
    [false, 85],
    [true, 90],
  ]);
  assert.equal(alertResetChoice(accounts, stored, "device"), false);

  assert.equal(parseAlertThreshold("85"), 85);
  assert.equal(parseAlertThreshold(" 7 % "), 7);
  assert.equal(parseAlertThreshold("100"), 100);
  assert.equal(parseAlertThreshold("1"), 1);
  for (const bad of ["", " ", "0", "101", "85.5", "-5", "8 5", "abc", "1e2", "0x10"]) {
    assert.equal(parseAlertThreshold(bad), null, bad);
  }
  assert.deepEqual(
    JSON.parse(JSON.stringify(preferencesFromRows(alertPanelRows(accounts, stored, "device"), true))),
    {
      accounts: {
        "claude:work": { enabled: false, thresholdPercent: 85 },
        // codex:home is on at 90%, the default, so it needs no rule.
      },
      resetAlerts: true,
    },
  );
});

test("viewer orders alert saves and tells a refusal from an unknown outcome", () => {
  assert.equal(nextAlertRevision(0, 1000), 1000);
  // A clock that moved back still produces a newer revision.
  assert.equal(nextAlertRevision(5000, 1000), 5001);
  assert.equal(isDefiniteRejection(Object.assign(new Error("invalid_preferences"), { status: 422 })), true);
  assert.equal(isDefiniteRejection(Object.assign(new Error("too_many_subscriptions"), { status: 429 })), true);
  assert.equal(isDefiniteRejection(Object.assign(new Error("x"), { status: 503 })), false);
  assert.equal(isDefiniteRejection(new TypeError("Failed to fetch")), false);
  assert.equal(
    describeNotificationError(new Error("alerts_unconfirmed")),
    "Alerts are not confirmed yet. The page will try again.",
  );
});

test("viewer offers device alerts whatever the desktop settings are", () => {
  assert.equal(resolveDeviceAlertControl({ subscribed: false, permission: "default" }).label, "Enable alerts");
  assert.equal(resolveDeviceAlertControl({ subscribed: false, permission: "denied" }).state, "blocked");
  const on = resolveDeviceAlertControl({ subscribed: true, permission: "granted" });
  assert.equal(on.label, "Alert settings");
  assert.equal(on.testEnabled, true);
});

test("reset expiry uses calendar days and only warns about unexpired resets through day seven", () => {
  const now = new Date(2026, 8, 17, 12).getTime();
  const date = (days) => new Date(2026, 8, 17 + days, 12).toISOString();
  assert.equal(resetExpiryInfo(date(7), now).text, "7 days left");
  assert.equal(resetExpiryInfo(date(0), now).text, "Expired");
  assert.equal(resetExpiryInfo(new Date(now + 60000).toISOString(), now).text, "0 days left, expires today");
  assert.equal(resetExpiryInfo("invalid", now), null);
  assert.equal(resetExpiryInfo(null, now), null);
  assert.equal(resetExpiryNotice({ available: 5, credits: [-1, 0, 1, 7, 8].map(days => ({ expiresAt: date(days) })) }, now), "2 resets expire within 7 days.");
  assert.equal(resetExpiryNotice({ available: 2, expiresAt: date(7) }, now), "1 reset expires within 7 days.");
  assert.equal(resetExpiryNotice({ available: 2, credits: [] }, now), "");
  assert.equal(resetExpiryNotice({ available: 0, expiresAt: date(1) }, now), "");
});

const WRITE_ID = "0123456789abcdef0123456789abcdef";
const READ_ID = "3eb1bd439947eb762998e566ccc2e099";
const PAYLOAD = JSON.stringify({
  version: 2,
  generatedAt: "2026-08-27T12:00:00Z",
  displayMode: "remaining",
  accounts: [{ id: "codex:test", provider: "codex", windows: [] }],
});

const WEB_ROOT = join(dirname(fileURLToPath(import.meta.url)), "..", "..", "web");

let fixture;

// A subscription that looks like the one a browser hands to the viewer.
async function browserSubscription(endpoint) {
  const subscriberKeys = await crypto.subtle.generateKey(
    { name: "ECDH", namedCurve: "P-256" },
    true,
    ["deriveBits"],
  );
  return {
    endpoint,
    keys: {
      p256dh: base64UrlEncode(await crypto.subtle.exportKey("raw", subscriberKeys.publicKey)),
      auth: base64UrlEncode(crypto.getRandomValues(new Uint8Array(16))),
    },
  };
}

beforeEach(async () => {
  const directory = await mkdtemp(join(tmpdir(), "ai-usage-remote-view-"));
  let currentTime = Date.parse("2026-08-27T12:00:00Z");
  const webRoot = WEB_ROOT;
  const vapidKeys = await crypto.subtle.generateKey(
    { name: "ECDSA", namedCurve: "P-256" },
    true,
    ["sign", "verify"],
  );
  const vapidPrivate = await crypto.subtle.exportKey("jwk", vapidKeys.privateKey);
  const vapidConfiguration = {
    publicKey: base64UrlEncode(await crypto.subtle.exportKey("raw", vapidKeys.publicKey)),
    privateKey: vapidPrivate.d,
    subject: "mailto:test@example.com",
  };
  const pushCalls = [];
  const app = createRemoteViewServer({
    databasePath: join(directory, "usage.db"),
    webRoot,
    now: () => currentTime,
    ttlMs: 1000,
    cleanupIntervalMs: 0,
    runtimeVersion: "1.1.0-test",
    vapidConfiguration,
    pushSender: async (subscription, message) => {
      pushCalls.push({ subscription, message });
      return new Response(null, { status: 201 });
    },
  });
  await new Promise((resolveListen) => app.server.listen(0, "127.0.0.1", resolveListen));
  const address = app.server.address();
  fixture = {
    app,
    directory,
    baseUrl: `http://127.0.0.1:${address.port}`,
    pushCalls,
    vapidConfiguration,
    nowMs: () => currentTime,
    advance(milliseconds) {
      currentTime += milliseconds;
    },
  };
});

afterEach(async () => {
  await fixture.app.close();
  await rm(fixture.directory, { recursive: true, force: true });
});

test("derives the protocol v2 read id", () => {
  assert.equal(deriveReadId(WRITE_ID), READ_ID);
});

test("viewer defaults to the desktop percentage preference without a browser override", () => {
  assert.equal(resolvePercentMode(null, "remaining"), "left");
  assert.equal(resolvePercentMode(null, "used"), "used");
  assert.equal(resolvePercentMode("invalid", "remaining"), "left");
});

test("viewer keeps an explicit browser percentage override", () => {
  assert.equal(resolvePercentMode("used", "remaining"), "used");
  assert.equal(resolvePercentMode("left", "used"), "left");
});

test("viewer reads a saved account order and ignores unusable values", () => {
  assert.deepEqual(parseAccountOrder('["codex:b","claude:a"]'), ["codex:b", "claude:a"]);
  assert.deepEqual(parseAccountOrder('["a",3,"","a","b"]'), ["a", "b"]);
  assert.equal(parseAccountOrder(null), null);
  assert.equal(parseAccountOrder("not json"), null);
  assert.equal(parseAccountOrder('{"a":1}'), null);
  assert.equal(parseAccountOrder("[]"), null);
});

test("viewer applies a saved account order and appends accounts it has not seen", () => {
  const accounts = [{ id: "a" }, { id: "b" }, { id: "c" }, { name: "no id" }, { id: "d" }];
  const ordered = applyAccountOrder(accounts, ["c", "gone", "a"]);
  assert.deepEqual(ordered.map((account) => account.id ?? account.name), ["c", "a", "b", "no id", "d"]);
  assert.deepEqual(applyAccountOrder(accounts, null), accounts);
  assert.notEqual(applyAccountOrder(accounts, null), accounts);
  assert.deepEqual(applyAccountOrder([{ id: "__proto__" }, { id: "x" }], ["x", "__proto__"]).map((a) => a.id), ["x", "__proto__"]);
});

test("viewer presents notification actions from the real subscription state", () => {
  assert.deepEqual(resolveNotificationControl({
    alertsConfigured: true,
    permission: "granted",
    pushReady: true,
    subscribed: false,
    supported: true,
  }), {
    disabled: false,
    label: "Enable alerts",
    state: "off",
    testEnabled: false,
    testVisible: false,
    title: "Enable browser alerts on this device.",
    visible: true,
  });

  assert.deepEqual(resolveNotificationControl({
    alertsConfigured: true,
    permission: "granted",
    pushReady: true,
    subscribed: true,
    supported: true,
  }), {
    disabled: false,
    label: "Disable alerts",
    state: "on",
    testEnabled: true,
    testVisible: true,
    title: "Browser alerts are on. Click to turn them off.",
    visible: true,
  });
});

test("viewer explains unavailable push configuration instead of offering a broken action", () => {
  assert.deepEqual(resolveNotificationControl({
    alertsConfigured: true,
    permission: "granted",
    pushReady: false,
    subscribed: false,
    supported: true,
  }), {
    disabled: true,
    label: "Alerts unavailable",
    state: "unavailable",
    testEnabled: false,
    testVisible: false,
    title: "Browser alerts are not configured on this server.",
    visible: true,
  });
  assert.equal(
    describeNotificationError(new Error("push_not_configured")),
    "Browser alerts are not configured on this server.",
  );
  assert.equal(
    describeNotificationError({
      message: "Registration failed - push service not available",
      name: "AbortError",
    }),
    "Browser push is unavailable. Check this browser's notification settings and try again.",
  );
});

test("stores, reads, and deletes an unchanged JSON payload", async () => {
  const put = await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: PAYLOAD,
  });
  assert.equal(put.status, 204);
  assert.equal(put.headers.get("x-read-id"), READ_ID);

  const get = await fetch(`${fixture.baseUrl}/u/${READ_ID}`);
  assert.equal(get.status, 200);
  assert.equal(await get.text(), PAYLOAD);
  assert.equal(get.headers.get("cache-control"), "no-store");

  const secretGet = await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`);
  assert.equal(secretGet.status, 404);

  const remove = await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, { method: "DELETE" });
  assert.equal(remove.status, 204);
  assert.equal(remove.headers.get("x-read-id"), READ_ID);
  assert.equal((await fetch(`${fixture.baseUrl}/u/${READ_ID}`)).status, 404);
});

test("accepts the additive usage flag on a snapshot", async () => {
  const flagged = (usage) => ({
    version: 2,
    generatedAt: "2026-08-27T12:00:00Z",
    accounts: [],
    usage,
  });
  assert.equal(validatePayload(flagged({ shared: true, seq: 1761650000123, checkedAt: "2026-10-28T10:00:00Z" })), null);
  assert.equal(validatePayload(flagged({ shared: true, seq: null, checkedAt: null })), null);

  const body = JSON.stringify(flagged({ shared: true, seq: 1761650000123, checkedAt: "2026-10-28T10:00:00.0000000Z" }));
  const put = await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body,
  });
  assert.equal(put.status, 204);
  assert.equal(await (await fetch(`${fixture.baseUrl}/u/${READ_ID}`)).text(), body);
});

test("reports the deployed remote-view version", async () => {
  const response = await fetch(`${fixture.baseUrl}/version`);
  assert.equal(response.status, 200);
  assert.equal(response.headers.get("cache-control"), "no-store");
  assert.deepEqual(await response.json(), { version: "1.1.0-test" });
});

test("expires snapshots after their configured TTL", async () => {
  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: PAYLOAD,
  });
  fixture.advance(1001);

  assert.equal((await fetch(`${fixture.baseUrl}/u/${READ_ID}`)).status, 404);
  assert.equal(fixture.app.store.deleteExpired(Date.parse("2026-08-27T12:00:01.001Z")), 1);
});

test("persists snapshots when SQLite is reopened", () => {
  const databasePath = join(fixture.directory, "persistent.db");
  const expiresAt = Date.parse("2026-08-28T12:00:00Z");
  let store = new SnapshotStore(databasePath);
  store.put(READ_ID, PAYLOAD, expiresAt);
  store.close();

  store = new SnapshotStore(databasePath);
  assert.equal(store.get(READ_ID, expiresAt - 1), PAYLOAD);
  store.close();
});

test("matches worker validation and error responses", async () => {
  const unsupported = await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    body: PAYLOAD,
  });
  assert.equal(unsupported.status, 415);
  assert.deepEqual(await unsupported.json(), { error: "unsupported_media_type" });

  const invalidJson = await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: "{",
  });
  assert.equal(invalidJson.status, 400);
  assert.deepEqual(await invalidJson.json(), { error: "invalid_json" });

  const invalidPayload = await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ version: 2, accounts: "wrong" }),
  });
  assert.equal(invalidPayload.status, 422);
  assert.deepEqual(await invalidPayload.json(), {
    error: "invalid_payload",
    reason: "bad_accounts",
  });

  assert.equal((await fetch(`${fixture.baseUrl}/u/not-an-id`)).status, 400);
  assert.equal((await fetch(`${fixture.baseUrl}/missing`)).status, 404);

  const tooLarge = await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ version: 2, accounts: [], padding: "x".repeat(16 * 1024) }),
  });
  assert.equal(tooLarge.status, 413);
  assert.deepEqual(await tooLarge.json(), { error: "too_large" });
});

test("serves the viewer, same-origin config, demo, and health endpoint", async () => {
  const page = await fetch(`${fixture.baseUrl}/`);
  assert.equal(page.status, 200);
  assert.match(page.headers.get("cache-control"), /\bno-transform\b/);
  assert.match(page.headers.get("content-security-policy"), /script-src 'self' 'sha256-/);
  assert.equal(page.headers.get("x-frame-options"), "DENY");
  const pageHtml = await page.text();
  assert.match(pageHtml, /AI Usage/);
  assert.match(
    pageHtml,
    /<h1>AI usage<\/h1>\s*<span class="version-badge" id="remote-version" hidden><\/span>/,
  );
  assert.doesNotMatch(pageHtml, /class="site-footer"/);

  // Page assets must be served by this container, including any future fonts.
  for (const tag of pageHtml.matchAll(/<(?:script|link)\b[^>]*>/gi)) {
    const reference = tag[0].match(/(?:src|href)="([^"]+)"/i)?.[1];
    if (!reference) continue;
    const resource = new URL(reference, fixture.baseUrl);
    assert.equal(resource.origin, fixture.baseUrl);
    assert.equal((await fetch(resource)).status, 200);
  }
  const stylesheet = await (await fetch(`${fixture.baseUrl}/styles.css`)).text();
  assert.doesNotMatch(stylesheet, /@import\b/i);
  for (const match of stylesheet.matchAll(/url\(\s*["']?([^"')\s]+)/gi)) {
    assert.equal(new URL(match[1], fixture.baseUrl).origin, fixture.baseUrl);
  }

  const config = await fetch(`${fixture.baseUrl}/config.js`);
  assert.equal(await config.text(), 'window.REMOTE_VIEW_CONFIG = { apiBase: "" };\n');

  const serviceWorker = await fetch(`${fixture.baseUrl}/sw.js`);
  assert.equal(serviceWorker.headers.get("cache-control"), "no-store");

  const demo = await fetch(`${fixture.baseUrl}/u/demo`);
  assert.equal(demo.status, 200);
  const demoPayload = await demo.json();
  assert.equal(demoPayload.version, 2);
  assert.equal(demoPayload.displayMode, "used");
  assert.equal(demoPayload.usage.shared, true);
  assert.ok(Number.isSafeInteger(demoPayload.usage.seq));
  assert.equal(validatePayload(demoPayload), null);
  assert.ok(demoPayload.accounts.some((account) => account.provider === "antigravity"));
  assert.equal((await fetch(`${fixture.baseUrl}/u/demo`, { method: "DELETE" })).status, 405);

  const health = await fetch(`${fixture.baseUrl}/health`);
  assert.equal(health.status, 200);
  assert.deepEqual(await health.json(), { status: "ok" });
});

test("health reports degraded while the database cannot be written", async () => {
  const store = fixture.app.store;
  const canWrite = store.canWrite.bind(store);
  store.canWrite = () => false;
  try {
    const degraded = await fetch(`${fixture.baseUrl}/health`);
    assert.equal(degraded.status, 503);
    assert.deepEqual(await degraded.json(), { status: "degraded" });
  } finally {
    store.canWrite = canWrite;
  }

  // The probe result is reused for a few seconds, so recovery needs a new window.
  fixture.advance(HEALTH_WRITE_PROBE_INTERVAL_MS + 1);
  const recovered = await fetch(`${fixture.baseUrl}/health`);
  assert.equal(recovered.status, 200);
  assert.deepEqual(await recovered.json(), { status: "ok" });

  // A public endpoint must not turn a request flood into a transaction flood.
  let probes = 0;
  store.canWrite = (at) => {
    probes += 1;
    return canWrite(at);
  };
  try {
    assert.equal((await fetch(`${fixture.baseUrl}/health`)).status, 200);
    assert.equal(probes, 0, "expected the recent probe result to be reused");
    fixture.advance(HEALTH_WRITE_PROBE_INTERVAL_MS + 1);
    assert.equal((await fetch(`${fixture.baseUrl}/health`)).status, 200);
    assert.equal(probes, 1);
  } finally {
    store.canWrite = canWrite;
  }
});

test("periodic cleanup sweeps expired rows and compacts the database", async () => {
  const directory = await mkdtemp(join(tmpdir(), "ai-usage-cleanup-"));
  let currentTime = Date.parse("2026-08-27T12:00:00Z");
  const app = createRemoteViewServer({
    databasePath: join(directory, "usage.db"),
    webRoot: WEB_ROOT,
    now: () => currentTime,
    ttlMs: 1000,
    cleanupIntervalMs: 10,
  });
  const compactCalls = [];
  const compact = app.store.compact.bind(app.store);
  app.store.compact = () => {
    const result = compact();
    compactCalls.push(result);
    return result;
  };
  try {
    app.store.put(READ_ID, PAYLOAD, currentTime + 1000);
    currentTime += 5000;
    while (compactCalls.length === 0) {
      await new Promise((resolveWait) => setTimeout(resolveWait, 10));
    }
    assert.equal(app.store.get(READ_ID, currentTime), null);
    assert.equal(compactCalls[0].checkpointed, true);
    assert.equal(compactCalls[0].vacuumed, false);
  } finally {
    await app.close();
    await rm(directory, { recursive: true, force: true });
  }
});

test("viewer exposes browser alerts only when an account opted in", () => {
  assert.equal(hasEnabledAlertAccounts({ accounts: [] }), false);
  assert.equal(hasEnabledAlertAccounts({
    accounts: [{ alert: { enabled: false } }, { alert: { enabled: true, thresholdPercent: 80 } }],
  }), true);
});

test("registers browser subscriptions and pushes only new per-window crossings", async () => {
  const subscription = await browserSubscription("https://fcm.googleapis.com/fcm/send/subscription-1");
  const usage = (session, weekly) => JSON.stringify({
    version: 2,
    generatedAt: "2026-08-27T12:00:00Z",
    displayMode: "remaining",
    accounts: [{
      id: "claude:work",
      provider: "claude",
      name: "Claude Work",
      alert: { enabled: true, thresholdPercent: 80, resetEnabled: true },
      windows: [
        { label: "Session", usedPercent: session },
        { label: "Weekly", usedPercent: weekly },
      ],
    }],
  });

  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: usage(79, 82),
  });
  const vapid = await fetch(`${fixture.baseUrl}/push/vapid-public-key`);
  assert.equal(vapid.status, 200);
  assert.equal(typeof (await vapid.json()).publicKey, "string");

  const register = await fetch(`${fixture.baseUrl}/u/${READ_ID}/push-subscription`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(subscription),
  });
  assert.equal(register.status, 204);

  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: usage(81, 83),
  });
  assert.equal(fixture.pushCalls.length, 1);

  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: usage(0, 0),
  });
  assert.equal(fixture.pushCalls.length, 2);
  assert.equal(fixture.pushCalls[1].message.resets.length, 1);
  assert.equal(fixture.pushCalls[1].message.resets[0].windowKey, "weekly");
  assert.equal(fixture.pushCalls[0].message.displayMode, "remaining");
  assert.equal(fixture.pushCalls[0].message.alerts.length, 1);
  assert.equal(fixture.pushCalls[0].message.alerts[0].windowKey, "session");

  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: usage(0, 0),
  });
  assert.equal(fixture.pushCalls.length, 2);

  const unregister = await fetch(`${fixture.baseUrl}/u/${READ_ID}/push-subscription`, {
    method: "DELETE",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ endpoint: subscription.endpoint }),
  });
  assert.equal(unregister.status, 204);
  assert.deepEqual(fixture.app.store.listSubscriptions(READ_ID), []);
});

test("deleting a remote view also removes its browser subscriptions", async () => {
  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: PAYLOAD,
  });
  const subscription = await browserSubscription(
    "https://web.push.apple.com/subscription-delete",
  );
  await fetch(`${fixture.baseUrl}/u/${READ_ID}/push-subscription`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(subscription),
  });

  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, { method: "DELETE" });

  assert.deepEqual(fixture.app.store.listSubscriptions(READ_ID), []);
});

test("accepts the real browser push services and no other endpoint", async () => {
  const allowed = [
    "https://fcm.googleapis.com/fcm/send/cxyDU4KHb1Y:APA91bF",
    "https://updates.push.services.mozilla.com/wpush/v2/gAAAAABm9",
    "https://web.push.apple.com/QN6ZQmS6ZiQpV0bHm5cVPA",
    "https://sin.notify.windows.com/w/?token=BQYAAAB",
  ];
  for (const endpoint of allowed) {
    assert.equal(validatePushSubscription(await browserSubscription(endpoint)), true, endpoint);
  }

  const refused = [
    "https://169.254.169.254/x",
    "https://127.0.0.1/x",
    "https://[::1]/x",
    "https://nas.lan:8080/x",
    "https://evil.example/x",
    // An allowlisted host on another port would still reach a different service.
    "https://fcm.googleapis.com:8443/x",
    // Only subdomains of the wildcard entries, never a look-alike domain.
    "https://push.apple.com.evil.example/x",
    "https://evil-push.apple.com/x",
    "http://fcm.googleapis.com/x",
  ];
  for (const endpoint of refused) {
    assert.equal(validatePushSubscription(await browserSubscription(endpoint)), false, endpoint);
  }

  // Host matching ignores case and a trailing root dot.
  assert.equal(
    validatePushSubscription(await browserSubscription("https://FCM.GoogleAPIs.com./fcm/send/x")),
    true,
  );
});

test("refuses to register a subscription on an unlisted endpoint host", async () => {
  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: PAYLOAD,
  });

  const response = await fetch(`${fixture.baseUrl}/u/${READ_ID}/push-subscription`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(await browserSubscription("https://169.254.169.254/latest/meta-data")),
  });

  assert.equal(response.status, 422);
  assert.deepEqual(await response.json(), { error: "invalid_subscription" });
  assert.deepEqual(fixture.app.store.listSubscriptions(READ_ID), []);
});

test("drops a stored subscription whose endpoint host is no longer allowed", async () => {
  const usage = (session) => JSON.stringify({
    version: 2,
    generatedAt: "2026-08-27T12:00:00Z",
    accounts: [{
      id: "claude:work",
      provider: "claude",
      alert: { enabled: true, thresholdPercent: 80 },
      windows: [{ label: "Session", usedPercent: session }],
    }],
  });
  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: usage(79),
  });
  // Rows an older build accepted are not trusted at delivery time.
  fixture.app.store.putSubscription(
    READ_ID,
    await browserSubscription("https://169.254.169.254/latest/meta-data"),
  );

  await fetch(`${fixture.baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: usage(81),
  });

  assert.equal(fixture.pushCalls.length, 0);
  assert.deepEqual(fixture.app.store.listSubscriptions(READ_ID), []);
});

test("PUSH_ENDPOINT_ALLOWED_HOSTS lets an operator name their own push host", async () => {
  const subscription = await browserSubscription("https://push.example.test/operator-endpoint");
  const register = (baseUrl) => fetch(`${baseUrl}/u/${READ_ID}/push-subscription`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(subscription),
  });
  const upload = (baseUrl) => fetch(`${baseUrl}/u/${WRITE_ID}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: PAYLOAD,
  });

  await upload(fixture.baseUrl);
  assert.equal((await register(fixture.baseUrl)).status, 422);

  const previous = process.env.PUSH_ENDPOINT_ALLOWED_HOSTS;
  process.env.PUSH_ENDPOINT_ALLOWED_HOSTS = "push.example.test, fcm.googleapis.com";
  const configured = createRemoteViewServer({
    databasePath: join(fixture.directory, "configured.db"),
    webRoot: WEB_ROOT,
    cleanupIntervalMs: 0,
    vapidConfiguration: fixture.vapidConfiguration,
    allowedEndpointHosts: readAllowedEndpointHosts(),
    pushSender: async () => new Response(null, { status: 201 }),
  });
  try {
    await new Promise((listening) => configured.server.listen(0, "127.0.0.1", listening));
    const baseUrl = `http://127.0.0.1:${configured.server.address().port}`;
    await upload(baseUrl);

    assert.equal((await register(baseUrl)).status, 204);
    assert.deepEqual(
      configured.store.listSubscriptions(READ_ID).map((entry) => entry.endpoint),
      [subscription.endpoint],
    );
    assert.equal(
      (await fetch(`${baseUrl}/u/${READ_ID}/push-subscription`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(await browserSubscription("https://evil.example/x")),
      })).status,
      422,
    );
  } finally {
    await configured.close();
    if (previous === undefined) delete process.env.PUSH_ENDPOINT_ALLOWED_HOSTS;
    else process.env.PUSH_ENDPOINT_ALLOWED_HOSTS = previous;
  }
});

test("web push delivery refuses redirects, times out, and stays on allowed hosts", async () => {
  const requests = [];
  const fakeFetch = async (url, options) => {
    requests.push({ url, options });
    return new Response(null, { status: 201 });
  };

  const response = await sendWebPush(
    await browserSubscription("https://fcm.googleapis.com/fcm/send/redirect-policy"),
    { type: "usage-alerts" },
    fixture.vapidConfiguration,
    fakeFetch,
  );

  assert.equal(response.status, 201);
  assert.equal(requests[0].options.redirect, "error");
  assert.ok(requests[0].options.signal instanceof AbortSignal);

  await assert.rejects(
    sendWebPush(
      await browserSubscription("https://evil.example/x"),
      { type: "usage-alerts" },
      fixture.vapidConfiguration,
      fakeFetch,
    ),
    /invalid_subscription/,
  );
  await assert.doesNotReject(sendWebPush(
    await browserSubscription("https://push.example.test/operator-endpoint"),
    { type: "usage-alerts" },
    fixture.vapidConfiguration,
    fakeFetch,
    Date.now(),
    { allowedEndpointHosts: ["push.example.test"] },
  ));
  assert.equal(requests.length, 2);
});

// --- Write signing and per-IP rate limiting -------------------------------

const PUT_PATH = `/u/${WRITE_ID}`;

/** A PUT with the two signing headers, computed over the body actually sent. */
async function signedPut(
  baseUrl,
  { timestamp, body = PAYLOAD, key = DEFAULT_SIGNING_KEY, signature } = {},
) {
  return fetch(`${baseUrl}${PUT_PATH}`, {
    method: "PUT",
    headers: {
      "Content-Type": "application/json",
      "X-Costats-Timestamp": String(timestamp),
      "X-Costats-Signature": signature ?? await signRequest({
        key,
        timestamp,
        method: "PUT",
        path: PUT_PATH,
        body,
      }),
    },
    body,
  });
}

function unsignedPut(baseUrl, body = PAYLOAD) {
  return fetch(`${baseUrl}${PUT_PATH}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body,
  });
}

test("unsigned uploads keep working and are capped at the strict per-IP budget", async () => {
  // The existing client sends no headers at all. Ten a minute is far above the
  // one upload a minute the desktop app makes, so nothing else changes for it.
  for (let attempt = 1; attempt <= 10; attempt += 1) {
    const response = await unsignedPut(fixture.baseUrl);
    assert.equal(response.status, 204, `attempt ${attempt}`);
    assert.equal(response.headers.get("x-read-id"), READ_ID);
  }

  const refused = await unsignedPut(fixture.baseUrl);
  assert.equal(refused.status, 429);
  assert.equal(refused.headers.get("retry-after"), "60");
  assert.deepEqual(await refused.json(), { error: "rate_limited", retryAfterSeconds: 60 });

  // The refused write never reached storage.
  assert.equal(await (await fetch(`${fixture.baseUrl}/u/${READ_ID}`)).text(), PAYLOAD);

  fixture.advance(60_000);
  assert.equal((await unsignedPut(fixture.baseUrl)).status, 204);
});

test("a valid signature earns the generous budget, and a broken one does not", async () => {
  const seconds = () => Math.floor(fixture.nowMs() / 1000);

  for (let attempt = 1; attempt <= 10; attempt += 1) {
    assert.equal((await unsignedPut(fixture.baseUrl)).status, 204, `attempt ${attempt}`);
  }
  assert.equal((await unsignedPut(fixture.baseUrl)).status, 429);

  // Same address, same minute: the signature is what moves it to the high tier.
  const signed = await signedPut(fixture.baseUrl, { timestamp: seconds() });
  assert.equal(signed.status, 204);
  assert.equal(signed.headers.get("x-read-id"), READ_ID);

  // A signature made with another key is not a signature here.
  assert.equal(
    (await signedPut(fixture.baseUrl, { timestamp: seconds(), key: "someone-elses-key" })).status,
    429,
  );
  // Neither is a well-formed value that simply does not match.
  assert.equal(
    (await signedPut(fixture.baseUrl, { timestamp: seconds(), signature: "a".repeat(64) })).status,
    429,
  );
  // A signature replayed outside the five-minute window drops to the strict tier.
  assert.equal((await signedPut(fixture.baseUrl, { timestamp: seconds() - 301 })).status, 429);

  // So does a signature taken over a different body.
  const swappedBody = await fetch(`${fixture.baseUrl}${PUT_PATH}`, {
    method: "PUT",
    headers: {
      "Content-Type": "application/json",
      "X-Costats-Timestamp": String(seconds()),
      "X-Costats-Signature": await signRequest({
        timestamp: seconds(),
        method: "PUT",
        path: PUT_PATH,
        body: PAYLOAD,
      }),
    },
    body: PAYLOAD.replace('"remaining"', '"used"'),
  });
  assert.equal(swappedBody.status, 429);

  // Inside the window a correctly signed write still goes through.
  assert.equal((await signedPut(fixture.baseUrl, { timestamp: seconds() + 299 })).status, 204);
});

test("a signed flood is capped at its own budget", async () => {
  const currentTime = Date.parse("2026-08-27T12:00:00Z");
  const app = createRemoteViewServer({
    databasePath: join(fixture.directory, "signed-limit.db"),
    webRoot: WEB_ROOT,
    now: () => currentTime,
    cleanupIntervalMs: 0,
    signedWritesPerMinute: 2,
    unsignedWritesPerMinute: 1,
  });
  try {
    await new Promise((listening) => app.server.listen(0, "127.0.0.1", listening));
    const baseUrl = `http://127.0.0.1:${app.server.address().port}`;
    const timestamp = Math.floor(currentTime / 1000);

    assert.equal((await signedPut(baseUrl, { timestamp })).status, 204);
    assert.equal((await signedPut(baseUrl, { timestamp })).status, 204);

    const refused = await signedPut(baseUrl, { timestamp });
    assert.equal(refused.status, 429);
    assert.equal(refused.headers.get("retry-after"), "60");
    assert.equal((await refused.json()).error, "rate_limited");

    // One bucket per client, not one per tier.
    assert.equal(app.writeLimiter.size, 1);
  } finally {
    await app.close();
  }
});

test("DELETE shares the write budget and accepts the same signature scheme", async () => {
  const currentTime = Date.parse("2026-08-27T12:00:00Z");
  const app = createRemoteViewServer({
    databasePath: join(fixture.directory, "delete-limit.db"),
    webRoot: WEB_ROOT,
    now: () => currentTime,
    cleanupIntervalMs: 0,
    signedWritesPerMinute: 2,
    unsignedWritesPerMinute: 1,
  });
  try {
    await new Promise((listening) => app.server.listen(0, "127.0.0.1", listening));
    const baseUrl = `http://127.0.0.1:${app.server.address().port}`;
    const timestamp = Math.floor(currentTime / 1000);
    const signature = await signRequest({
      timestamp,
      method: "DELETE",
      path: PUT_PATH,
      body: "",
    });
    const remove = (headers) => fetch(`${baseUrl}${PUT_PATH}`, { method: "DELETE", headers });

    // One unsigned delete still works, exactly as before.
    assert.equal((await remove()).status, 204);
    assert.equal((await remove()).status, 429);

    assert.equal((await remove({
      "X-Costats-Timestamp": String(timestamp),
      "X-Costats-Signature": signature,
    })).status, 204);
  } finally {
    await app.close();
  }
});

test("CORS advertises the signing headers and Retry-After", async () => {
  const preflight = await fetch(`${fixture.baseUrl}${PUT_PATH}`, { method: "OPTIONS" });
  assert.equal(preflight.status, 204);
  assert.match(preflight.headers.get("access-control-allow-headers"), /X-Costats-Timestamp/);
  assert.match(preflight.headers.get("access-control-allow-headers"), /X-Costats-Signature/);
  assert.match(preflight.headers.get("access-control-expose-headers"), /Retry-After/);
});

test("Cloudflare purge config is off by default and rejects half-set configuration", () => {
  assert.equal(readCloudflarePurgeConfig({}), null);
  assert.equal(readCloudflarePurgeConfig({ CLOUDFLARE_PURGE_ON_START: "0" }), null);
  assert.equal(readCloudflarePurgeConfig({ CLOUDFLARE_PURGE_ON_START: "off" }), null);

  const zone = "a".repeat(32);
  // Unknown mode, missing zone, malformed zone and missing token all stop startup.
  assert.throws(() => readCloudflarePurgeConfig({ CLOUDFLARE_PURGE_ON_START: "yes" }), /must be/);
  assert.throws(() => readCloudflarePurgeConfig({ CLOUDFLARE_PURGE_ON_START: "everything" }), /CLOUDFLARE_ZONE_ID/);
  assert.throws(() => readCloudflarePurgeConfig({
    CLOUDFLARE_PURGE_ON_START: "everything", CLOUDFLARE_ZONE_ID: "not-hex",
  }), /CLOUDFLARE_ZONE_ID/);
  assert.throws(() => readCloudflarePurgeConfig({
    CLOUDFLARE_PURGE_ON_START: "everything", CLOUDFLARE_ZONE_ID: zone,
  }), /CLOUDFLARE_API_TOKEN/);
  // files mode additionally needs the public origin, and only an origin.
  assert.throws(() => readCloudflarePurgeConfig({
    CLOUDFLARE_PURGE_ON_START: "files", CLOUDFLARE_ZONE_ID: zone, CLOUDFLARE_API_TOKEN: "t",
  }), /PUBLIC_BASE_URL/);
  assert.throws(() => readCloudflarePurgeConfig({
    CLOUDFLARE_PURGE_ON_START: "files", CLOUDFLARE_ZONE_ID: zone, CLOUDFLARE_API_TOKEN: "t",
    PUBLIC_BASE_URL: "https://ai.example.net/viewer",
  }), /origin/);

  const files = readCloudflarePurgeConfig({
    CLOUDFLARE_PURGE_ON_START: "FILES", CLOUDFLARE_ZONE_ID: zone, CLOUDFLARE_API_TOKEN: "token-1",
    PUBLIC_BASE_URL: "https://ai.example.net/",
  });
  assert.deepEqual(files, { mode: "files", zoneId: zone, apiToken: "token-1", baseUrl: "https://ai.example.net" });

  const everything = readCloudflarePurgeConfig({
    CLOUDFLARE_PURGE_ON_START: "everything", CLOUDFLARE_ZONE_ID: zone, CLOUDFLARE_API_TOKEN: "token-1",
  });
  assert.deepEqual(everything, { mode: "everything", zoneId: zone, apiToken: "token-1", baseUrl: null });
});

test("Cloudflare purge lists exactly the served shell addresses", () => {
  const urls = cloudflarePurgeUrls("https://ai.example.net");
  // Exactly the shell the relay serves: reader snapshots (/u/...) are
  // no-store and never purged, and the list stays far under Cloudflare's
  // 30-URLs-per-request limit.
  assert.deepEqual([...urls].sort(), [
    "https://ai.example.net/",
    "https://ai.example.net/app.js",
    "https://ai.example.net/config.js",
    "https://ai.example.net/icon-192.png",
    "https://ai.example.net/icon-512.png",
    "https://ai.example.net/index.html",
    "https://ai.example.net/manifest.webmanifest",
    "https://ai.example.net/styles.css",
    "https://ai.example.net/sw.js",
    "https://ai.example.net/usage.js",
  ]);
});

test("Cloudflare purge sends one authorized request per mode and never logs the token", async () => {
  const zone = "b".repeat(32);
  const calls = [];
  const lines = [];
  const log = { log: (line) => lines.push(line), error: (line) => lines.push(line) };
  const okFetch = async (url, options) => {
    calls.push({ url, options });
    return { ok: true, status: 200, json: async () => ({ success: true }) };
  };

  const filesConfig = {
    mode: "files", zoneId: zone, apiToken: "secret-token-value", baseUrl: "https://ai.example.net",
  };
  assert.equal(await purgeCloudflareCache(filesConfig, { fetchImpl: okFetch, log }), true);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].url, `https://api.cloudflare.com/client/v4/zones/${zone}/purge_cache`);
  assert.equal(calls[0].options.headers.Authorization, "Bearer secret-token-value");
  assert.deepEqual(JSON.parse(calls[0].options.body), { files: cloudflarePurgeUrls("https://ai.example.net") });

  assert.equal(await purgeCloudflareCache(
    { mode: "everything", zoneId: zone, apiToken: "secret-token-value", baseUrl: null },
    { fetchImpl: okFetch, log },
  ), true);
  assert.deepEqual(JSON.parse(calls[1].options.body), { purge_everything: true });

  assert.ok(lines.every((line) => !String(line).includes("secret-token-value")));
});

test("Cloudflare purge retries transient failures but not rejected credentials", async () => {
  const zone = "c".repeat(32);
  const config = { mode: "everything", zoneId: zone, apiToken: "secret-token-value", baseUrl: null };
  const lines = [];
  const log = { log: (line) => lines.push(line), error: (line) => lines.push(line) };
  const noSleep = async () => {};

  // A 403 is a configuration problem: one call, no retries.
  let denied = 0;
  const deniedFetch = async () => {
    denied++;
    return {
      ok: false, status: 403,
      json: async () => ({ success: false, errors: [{ code: 9109, message: "Unauthorized to access requested resource" }] }),
    };
  };
  assert.equal(await purgeCloudflareCache(config, { fetchImpl: deniedFetch, log, sleep: noSleep }), false);
  assert.equal(denied, 1);
  assert.ok(lines.some((line) => String(line).includes("9109")));

  // Server errors and network failures retry up to the attempt budget.
  let flaky = 0;
  const flakyFetch = async () => {
    flaky++;
    if (flaky < 3) throw new Error("connect timeout");
    return { ok: true, status: 200, json: async () => ({ success: true }) };
  };
  assert.equal(await purgeCloudflareCache(config, { fetchImpl: flakyFetch, log, sleep: noSleep }), true);
  assert.equal(flaky, 3);

  let down = 0;
  const downFetch = async () => {
    down++;
    return { ok: false, status: 500, json: async () => ({ success: false, errors: [] }) };
  };
  assert.equal(await purgeCloudflareCache(config, { fetchImpl: downFetch, log, sleep: noSleep, attempts: 2 }), false);
  assert.equal(down, 2);
  assert.ok(lines.every((line) => !String(line).includes("secret-token-value")));
});

test("viewer keeps the rules of accounts the snapshot does not show right now", () => {
  const rows = [{ id: "claude:work", name: "Claude Work", enabled: true, thresholdPercent: 80 }];
  const stored = {
    accounts: JSON.parse('{"codex:hidden":{"enabled":false,"thresholdPercent":60},"claude:work":{"enabled":false,"thresholdPercent":50}}'),
    resetAlerts: true,
  };
  const merged = preferencesFromRows(rows, false, stored);
  assert.deepEqual(JSON.parse(JSON.stringify(merged)), {
    accounts: {
      "claude:work": { enabled: true, thresholdPercent: 80 },
      "codex:hidden": { enabled: false, thresholdPercent: 60 },
    },
    resetAlerts: false,
  });

  // An account id like __proto__ is a real key in the request body.
  const proto = preferencesFromRows([{ id: "__proto__", name: "x", enabled: false, thresholdPercent: 40 }], true, null);
  assert.equal(JSON.stringify(proto), '{"accounts":{"__proto__":{"enabled":false,"thresholdPercent":40}},"resetAlerts":true}');
});

test("viewer follows the relay's revision only when it is a plausible clock", () => {
  const now = Date.parse("2026-11-10T12:00:00Z");
  assert.equal(adoptableAlertRevision(now - 1000, now), true);
  assert.equal(adoptableAlertRevision(now + 2 * 86400000, now), false);
  assert.equal(adoptableAlertRevision(2 ** 50, now), false);
});

test("viewer leaves out rules equal to the default, so 32 entries hold real choices", () => {
  const stored = { accounts: {}, resetAlerts: true };
  for (let index = 0; index < 32; index += 1) {
    stored.accounts["acct-" + index] = { enabled: false, thresholdPercent: 90 };
  }
  // acct-0 is hidden on the desktop; a new account shows with the default.
  const rows = [];
  for (let index = 1; index < 32; index += 1) {
    rows.push({ id: "acct-" + index, name: "x", enabled: false, thresholdPercent: 90 });
  }
  rows.push({ id: "new", name: "New", enabled: true, thresholdPercent: 90 });
  const saved = preferencesFromRows(rows, true, stored);
  assert.equal(Object.keys(saved.accounts).length, 32);
  assert.deepEqual(saved.accounts["acct-0"], { enabled: false, thresholdPercent: 90 });
  assert.equal(Object.hasOwn(saved.accounts, "new"), false);
  // A 33rd custom rule cannot be kept: the save is refused, nothing dropped.
  rows[rows.length - 1] = { id: "new", name: "New", enabled: false, thresholdPercent: 90 };
  assert.equal(preferencesFromRows(rows, true, stored), null);
  // Setting a stored account back to the default drops its rule.
  const back = preferencesFromRows([{ id: "acct-5", name: "x", enabled: true, thresholdPercent: 90 }], true, stored);
  assert.equal(Object.hasOwn(back.accounts, "acct-5"), false);
});

test("a view's manifest opens that view from the Home Screen; anything else gets the static one", async () => {
  const staticManifest = JSON.parse(readFileSync(join(WEB_ROOT, "manifest.webmanifest"), "utf8"));
  const view = await fetch(`${fixture.baseUrl}/manifest.webmanifest?id=${READ_ID}`);
  assert.equal(view.status, 200);
  assert.equal(view.headers.get("content-type"), "application/manifest+json; charset=utf-8");
  assert.equal(view.headers.get("cache-control"), "no-store");
  assert.deepEqual(await view.json(), { ...staticManifest, id: "./", start_url: `./?id=${READ_ID}` });

  for (const query of [
    "",
    "?id=demo",
    `?id=${READ_ID.toUpperCase()}`,
    `?id=${READ_ID}0`,
    `?id=${READ_ID}&id=${READ_ID}`,
    "?id=%3Cscript%3E",
    "?other=1",
  ]) {
    const response = await fetch(`${fixture.baseUrl}/manifest.webmanifest${query}`);
    assert.equal(response.status, 200, query);
    assert.deepEqual(await response.json(), staticManifest, query);
    assert.notEqual(response.headers.get("cache-control"), "no-store", query);
  }
  // Percent-encoding of the same id is the same id.
  const encoded = await fetch(`${fixture.baseUrl}/manifest.webmanifest?%69d=${READ_ID}`);
  assert.equal((await encoded.json()).start_url, `./?id=${READ_ID}`);
});
