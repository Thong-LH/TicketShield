import fs from 'node:fs';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const puppeteer = require('d:/FE_CapstoneProject/node_modules/puppeteer/lib/cjs/puppeteer/puppeteer.js');

// Ưu tiên Edge để tách biệt hoàn toàn fingerprint với Chrome người thật dùng demo
const BROWSER_CANDIDATES = [
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
  'C:/Program Files/Microsoft/Edge/Application/msedge.exe',
  'C:/Program Files/Google/Chrome/Application/chrome.exe',
  'C:/Program Files (x86)/Google/Chrome/Application/chrome.exe',
];

const executablePath = BROWSER_CANDIDATES.find((p) => fs.existsSync(p));

const args = process.argv.slice(2);
const getArg = (flag, fallback) => {
  const idx = args.indexOf(flag);
  return idx !== -1 && args[idx + 1] ? args[idx + 1] : fallback;
};

const TARGET_URL = getArg(
  '--url',
  'https://ticketshield.id.vn/storefront/event/atsh-2026/select-seat'
);
const HEADLESS = args.includes('--headless');
// --stealth: giấu cờ navigator.webdriver theo cách phổ biến của Stealth Plugin (đè thuộc tính trên navigator)
const STEALTH = args.includes('--stealth');
const ATTEMPTS = Math.max(1, Number(getArg('--attempts', '8')));
const KEEP_OPEN_MS = Number(getArg('--keep-ms', '8000'));

async function runRapidScalper() {
  const runId = Math.floor(Date.now() / 1000);
  const scalperEmail = `scalper_bot_${runId}@blackhat.io`;

  console.log('\n================================================================');
  console.log('  TICKETSHIELD - RAPID BROWSER SCALPER BOT (PURE UI)');
  console.log('================================================================');
  console.log(`Target   : ${TARGET_URL}`);
  console.log(`Browser  : ${executablePath}`);
  console.log(`Attempts : ${ATTEMPTS} rapid consecutive checkouts`);
  console.log(`Account  : ${scalperEmail}`);
  console.log(`Headless : ${HEADLESS}`);
  console.log(`Stealth  : ${STEALTH ? 'ON (navigator.webdriver -> false)' : 'OFF'}\n`);

  const browser = await puppeteer.launch({
    executablePath,
    headless: HEADLESS ? 'new' : false,
    defaultViewport: null,
    args: ['--start-maximized'],
  });

  try {
    const [page] = await browser.pages();
    let currentResult = null;

    if (STEALTH) {
      await page.evaluateOnNewDocument(() => {
        Object.defineProperty(navigator, 'webdriver', { get: () => false });
      });
    }

    page.on('response', async (res) => {
      if (res.url().includes('/api/organizer/orders/checkout') && res.request().method() === 'POST') {
        const body = await res.json().catch(() => null);
        currentResult = {
          status: res.status(),
          decision:
            body?.decision ||
            (res.status() === 429 ? 'Block' : res.status() === 403 ? 'Challenge' : 'Allow'),
          riskScore: body?.riskScore ?? null,
          retryAfter: body?.retryAfterSeconds ?? res.headers()['retry-after'] ?? null,
          code: body?.code ?? null,
        };
      }
    });

    for (let i = 1; i <= ATTEMPTS; i++) {
      currentResult = null;
      const t0 = Date.now();

      await page.goto(TARGET_URL, { waitUntil: 'domcontentloaded', timeout: 30000 });
      await page.waitForSelector('button[id^="increase-"]:not([disabled])', { timeout: 15000 });
      await page.evaluate(() => {
        document.querySelector('button[id^="increase-"]:not([disabled])')?.click();
      });

      await page.waitForSelector('#btn-proceed-checkout', { timeout: 10000 });
      await page.evaluate(() => {
        document.querySelector('#btn-proceed-checkout')?.click();
      });

      const nameSel = 'input[placeholder="Full name as printed on ID"]';
      const emailSel = 'input[placeholder="Official e-tickets will be delivered to this email"]';
      const phoneSel = 'input[placeholder="Mobile phone number (e.g., 0912345678)"]';

      await page.waitForSelector(nameSel, { timeout: 10000 });
      await page.type(nameSel, 'Scalper Bot', { delay: 0 });
      await page.type(emailSel, scalperEmail, { delay: 0 });
      await page.type(phoneSel, '0999888777', { delay: 0 });
      await page.evaluate(() => {
        const cb = document.querySelector('#buyer-terms-checkbox');
        if (cb && !cb.checked) cb.click();
      });

      await page.waitForSelector('#btn-confirm-checkout:not([disabled])', { timeout: 15000 });
      await page.evaluate(() => {
        document.querySelector('#btn-confirm-checkout')?.click();
      });

      const deadline = Date.now() + 15000;
      while (!currentResult && Date.now() < deadline) {
        await new Promise((r) => setTimeout(r, 80));
      }

      const elapsed = ((Date.now() - t0) / 1000).toFixed(2);
      if (!currentResult) {
        console.log(`  [Lượt ${i}/${ATTEMPTS}] (${elapsed}s) -> Timeout`);
        continue;
      }

      const extra =
        currentResult.status === 429
          ? `Retry-After: ${currentResult.retryAfter}s (${currentResult.code || 'Blocked'})`
          : currentResult.riskScore !== null
            ? `RiskScore: ${currentResult.riskScore}`
            : '';
      console.log(
        `  [Lượt ${i}/${ATTEMPTS}] (${elapsed}s) -> HTTP ${currentResult.status} [${currentResult.decision}] ${extra}`
      );

      if (currentResult.status === 429) {
        await page.evaluate(() => {
          document
            .querySelector('#btn-confirm-checkout')
            ?.scrollIntoView({ behavior: 'smooth', block: 'center' });
        });
        console.log('\n  => BOT ĐÃ BỊ CHẶN CỨNG HTTP 429 BLOCK NGAY TẠI GATEWAY!');
        break;
      }
    }

    if (!HEADLESS && KEEP_OPEN_MS > 0) {
      console.log(`\nGiữ trình duyệt ${KEEP_OPEN_MS / 1000}s để quan sát giao diện...`);
      await new Promise((r) => setTimeout(r, KEEP_OPEN_MS));
    }
  } finally {
    await browser.close();
  }
}

runRapidScalper().catch((err) => {
  console.error('Lỗi chạy bot:', err);
  process.exitCode = 1;
});
