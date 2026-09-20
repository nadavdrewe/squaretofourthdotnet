const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

const baseUrl = process.env.SAP_BASE_URL || 'https://squaresap.store';
const accessCode = process.env.SAP_ACCESS_CODE;
if (!/^[A-Za-z]{6}$/.test(accessCode || '')) throw new Error('Set SAP_ACCESS_CODE to an unused six-letter invitation code.');
const artifacts = path.resolve(__dirname, '..', '.artifacts', 'sap-dropdown-ui');
fs.mkdirSync(artifacts, { recursive: true });

function assert(condition, message) {
  if (!condition) throw new Error(message);
  console.log(`PASS ${message}`);
}

(async () => {
  const browser = await chromium.launch({
    headless: true,
    executablePath: 'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe'
  });
  try {
    const context = await browser.newContext({ viewport: { width: 1600, height: 1000 } });
    const page = await context.newPage();
    await page.goto(`${baseUrl}/sap/requirements`, { waitUntil: 'networkidle' });
    await page.getByLabel('Six-letter access code').fill(accessCode);
    await page.getByLabel('Company / brand').fill('DROPDOWN UI TEST');
    await page.getByLabel('Your name').fill('Automated UI verification');
    await page.getByLabel('Work email').fill('ui-test@example.invalid');
    await page.getByRole('button', { name: 'Create requirements workspace' }).click();
    await page.waitForLoadState('networkidle');
    await Promise.all([
      page.waitForURL(/\/sap\/requirements\/[^/]+\/0$/),
      page.getByRole('link', { name: /Begin SAP landscape/ }).click()
    ]);

    const auth = page.locator('[id="sap.authentication"]');
    assert(await auth.evaluate(element => element.tagName === 'SELECT'), 'SAP authentication is a dropdown');
    assert((await auth.locator('option').allTextContents()).includes('Other - please specify'), 'Dropdown labels the custom answer clearly');
    const authOther = page.locator('[data-question-id="sap.authenticationOther"]');
    assert(await authOther.isHidden(), 'Other detail starts hidden');
    await auth.selectOption('Other');
    assert(await authOther.isVisible() && await authOther.locator('input').isEnabled(), 'Choosing Other reveals an enabled free-text field');
    await authOther.locator('input').fill('Approved test method');
    await auth.selectOption('OAuth 2.0');
    assert(await authOther.isHidden() && await authOther.locator('input').isDisabled(), 'Choosing a standard option hides and disables stale Other detail');
    await auth.selectOption('Other');

    const desktop = await page.evaluate(() => ({
      viewport: document.documentElement.clientWidth,
      scroll: document.documentElement.scrollWidth,
      selects: document.querySelectorAll('select').length,
      visibleQuestions: [...document.querySelectorAll('.question')].filter(element => !element.hidden).length
    }));
    assert(desktop.scroll <= desktop.viewport + 1, 'Desktop form has no horizontal overflow');
    assert(desktop.selects >= 4, 'Landscape section exposes the expected decision dropdowns');
    await page.screenshot({ path: path.join(artifacts, 'desktop.png'), fullPage: true });

    const workspaceUrl = new URL(page.url());
    await page.goto(new URL(workspaceUrl.pathname.replace(/\/0$/, '/1'), baseUrl).toString(), { waitUntil: 'networkidle' });
    const model = page.locator('[id="posting.model"]');
    const retailProduct = page.locator('[data-question-id="posting.retailProduct"]');
    const retailOther = page.locator('[data-question-id="posting.retailProductOther"]');
    await model.selectOption('SAP retail POS pipeline');
    assert(await retailProduct.isVisible(), 'Retail posting choice reveals the licensed-product dropdown');
    await retailProduct.locator('select').selectOption('Other');
    assert(await retailOther.isVisible(), 'Nested Other choice reveals its free-text field');
    await model.selectOption('Receipt document chain');
    assert(await retailProduct.isHidden() && await retailOther.isHidden(), 'Nested fields hide when their parent decision no longer applies');

    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(new URL(workspaceUrl.pathname, baseUrl).toString(), { waitUntil: 'networkidle' });
    const mobile = await page.evaluate(() => ({
      viewport: document.documentElement.clientWidth,
      scroll: document.documentElement.scrollWidth
    }));
    assert(mobile.scroll <= mobile.viewport + 1, 'Mobile form has no horizontal overflow');
    await page.screenshot({ path: path.join(artifacts, 'mobile.png'), fullPage: true });
    console.log(`ARTIFACTS ${artifacts}`);
    await context.close();
  } finally {
    await browser.close();
  }
})().catch(error => {
  console.error(error.stack || error.message);
  process.exit(1);
});
