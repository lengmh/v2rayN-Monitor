// Opt-in benchmark. Run from the repository root after building the web and
// History.Parity Release targets. Never print session URLs or ledger contents.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { once } from 'node:events';
import { createInterface } from 'node:readline';
import { chromium } from '@playwright/test';

const rounds = Number(process.argv[2] ?? 20);
assert(Number.isSafeInteger(rounds) && rounds > 0);
const summary = process.argv[4] === '--summary';
const compareLaunch = process.argv[4] === '--compare-launch';
if (compareLaunch) assert(process.argv[3], 'Launch comparison requires the reader');
const browser = await chromium.launch({ executablePath: process.argv[5] || process.env.CHROMIUM_PATH || undefined });
const reader = process.argv[3];
const server = spawn('dotnet', ['tests/History.Parity/bin/Release/net10.0/History.Parity.dll', ...(reader ? [reader] : []), '--dashboard-profile'],
  { stdio: ['pipe', 'pipe', 'inherit'] });
const lines = createInterface({ input: server.stdout })[Symbol.asyncIterator]();
const expected = new Map();

async function command(action) {
  if (action) server.stdin.write(action + '\n');
  const { value, done } = await lines.next();
  assert(!done, 'Synthetic server closed');
  return value;
}

async function openDashboard(cold) {
  const url = await command('open');
  assert(url.startsWith('http://127.0.0.1:') && url.includes('/#'), 'Invalid test session');
  const page = await browser.newPage({ timezoneId: 'Asia/Shanghai', viewport: { width: 1440, height: 1100 }, reducedMotion: 'reduce' });
  await page.clock.setFixedTime(new Date('2025-12-31T05:00:00Z'));
  await page.addInitScript(skipPreparation => {
    window.requests = [];
    window.started = 0;
    const request = window.fetch.bind(window);
    window.fetch = async (...args) => {
      if (skipPreparation && typeof args[0] === 'string') args[0] = args[0].replace('&prepareFilter=1', '');
      const path = String(args[0]).split('?')[0], at = performance.now();
      const result = await request(...args);
      window.requests.push({ path, at, ms: performance.now() - at });
      return result;
    };
    let busy = false;
    new MutationObserver(changes => {
      if (!changes.some(change => change.target.id === 'refresh-note')) return;
      if (document.getElementById('refresh-note').getAttribute('aria-busy') === 'true') { busy = true; return; }
      if (!busy || document.querySelectorAll('#records tr').length !== 50) return;
      busy = false;
      requestAnimationFrame(() => requestAnimationFrame(() => { window.elapsed = performance.now() - window.started; }));
    }).observe(document, { attributes: true, attributeFilter: ['aria-busy'], subtree: true });
  }, cold);
  await page.goto(url, { waitUntil: 'domcontentloaded' });
  return page;
}

async function act(page, op) {
  if (op === 'resume') {
    await page.evaluate(() => {
      Object.defineProperty(document, 'hidden', { value: true, configurable: true });
      document.dispatchEvent(new Event('visibilitychange'));
    });
    await command('dirty');
  }
  await page.evaluate(action => {
    window.elapsed = null;
    window.requests = [];
    window.started = performance.now();
    if (action === 'resume') {
      Object.defineProperty(document, 'hidden', { value: false, configurable: true });
      document.dispatchEvent(new Event('visibilitychange'));
    } else if (action === 'select') {
      const select = document.getElementById('node-filter');
      select.value = 'scope:2';
      if (!select.value) throw Error('Synthetic scope missing');
      select.dispatchEvent(new Event('change'));
    } else document.getElementById(action === 'next' ? 'next-page' : 'refresh-note').click();
  }, op);
}

async function measure(useReader) {
  const result = { serverStart: Number(await command(useReader ? 'restart-rust' : 'restart')) };
  await command('clear');
  let page;
  try {
    for (const op of ['empty', 'reopen', 'refresh', 'resume', 'select', 'selectedRefresh', 'next']) {
      if (op === 'empty' || op === 'reopen') {
        await page?.close();
        page = await openDashboard(useReader === 'cold');
      } else await act(page, op);
      await page.waitForFunction(() => window.elapsed > 0, null, { timeout: 30000 });
      const { ms, started, text, requests } = await page.evaluate(() => ({
        ms: window.elapsed, started: window.started, requests: window.requests,
        text: ['page-label', 'records', 'chart', 'ranking', 'summary'].map(id => document.getElementById(id).innerText).join('|')
      }));
      const history = requests.filter(r => r.path === '/api/history');
      assert.equal(history.length, 1, op);
      if (op === 'select') {
        result.selectHttp = history[0].ms;
        result.selectAfterHeaders = ms - (history[0].at - started) - history[0].ms;
        assert(result.selectAfterHeaders >= 0, 'Selection finished before the history response');
      }
      if (op === 'empty') {
        for (const key of ['session', 'settings', 'status', 'nodes', 'history'])
          result[key] = requests.find(r => r.path === '/api/' + key).ms;
        result.beforeHistory = history[0].at;
        result.afterHeaders = ms - history[0].at - history[0].ms;
      }
      const hash = createHash('sha256').update(text).digest('hex');
      if (expected.has(op)) assert.equal(hash, expected.get(op), op);
      expected.set(op, hash);
      if (op === 'next') assert(text.startsWith('第 2 /'));
      result[op] = ms;
      await command('wait');
    }
    if (useReader) {
      assert.equal(await command('reads'), '3', 'Expected Rust on selection, filtered refresh and pagination');
      const { prepared, ...timing } = JSON.parse(await command('launch'));
      assert.equal(prepared, useReader !== 'cold', 'Unexpected reader preparation');
      Object.assign(result, timing);
    }
    return result;
  } finally { await page?.close(); }
}

try {
  await command();
  const modes = compareLaunch ? ['cold', true] : reader ? [false, true] : [false];
  const results = new Map(modes.map(mode => [mode, []]));
  for (let i = 0; i <= rounds; i++) {
    for (const mode of modes) {
      const sample = await measure(mode);
      if (i > 0) results.get(mode).push(sample);
    }
    modes.reverse();
  }
  for (const [mode, samples] of results) {
    const timings = Object.keys(samples[0]).map(operation => {
      const times = samples.map(row => row[operation]).sort((a, b) => a - b);
      assert(times.every(Number.isFinite), 'Missing timing for ' + operation);
      const quantile = fraction => times[Math.ceil(times.length * fraction) - 1].toFixed(1);
      return { operation, p50: quantile(0.50), p95: quantile(0.95) };
    });
    if (summary) {
      const data = timings.map(t => t.operation + ' ' + t.p50 + '/' + t.p95).join(', ');
      console.log('PASS: dashboard ' + (mode ? 'rust' : 'default') + ', ' + rounds + ' rounds, p50/p95 ms, ' + data);
    } else {
      const label = mode === 'cold' ? 'Rust on first filter' : mode ? 'Rust prepared' : 'default';
      console.log('Synthetic Chromium, ' + label + ', ' + rounds + ' rounds, milliseconds');
      console.table(timings);
    }
  }
} finally {
  if (server.exitCode === null && server.signalCode === null) {
    const exit = once(server, 'exit');
    server.stdin.end('quit\n');
    await exit;
  }
  await browser.close();
}
