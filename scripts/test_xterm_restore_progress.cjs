const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs');
const { pathToFileURL } = require('node:url');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 460, height: 320 }, reducedMotion: 'no-preference' });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.goto(pathToFileURL(path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    const overlay = page.locator('#restoreOverlay');
    const spinner = overlay.locator('.restore-spinner');
    const bar = page.locator('#restoreOverlayProgress');
    const detail = page.locator('#restoreOverlayDetail');
    await page.evaluate(() => window.serialMonitorShowRestoreOverlay('로그 화면 복원 중', '1,000,000줄'));
    assert.equal(await overlay.locator('img').count(), 0);
    assert.equal(await bar.isVisible(), false);
    const start = await spinner.boundingBox();
    assert.ok(start && start.width <= 24 && start.width === start.height);
    assert.ok(Math.abs(start.x + start.width / 2 - page.viewportSize().width / 2) < 0.5, 'Centered spinner');
    assert.equal(await spinner.evaluate(el => el.getAnimations({ subtree: true }).some(a => a.playState === 'running')), true);
    await page.evaluate(() => window.serialMonitorUpdateRestoreProgress(
      '1,000,000줄 · 42%\n경과\u00a000:05\u2003·\u2003남은 시간\u00a0~00:07', 42));
    assert.deepEqual(await spinner.boundingBox(), start, 'Time and progress must not shift the spinner');
    assert.equal(await bar.isVisible(), true);
    assert.equal(await bar.evaluate(el => el.value), 42);
    assert.match(await detail.innerText(), /42%\n경과\s00:05.*~00:07/);
    const output = path.resolve(__dirname, '../artifacts/restore-progress-preview.png');
    fs.mkdirSync(path.dirname(output), { recursive: true });
    await overlay.screenshot({ path: output });
    await page.emulateMedia({ reducedMotion: 'reduce', forcedColors: 'active' });
    assert.equal(await spinner.evaluate(el => el.getAnimations({ subtree: true }).length), 0);
    assert.equal(await spinner.isVisible(), true);
    await page.evaluate(() => {
      window.serialMonitorShowRestoreOverlay('Restoring log view', '1,000,000 lines');
      window.serialMonitorUpdateRestoreProgress(
        '1,000,000 lines · 42%\nElapsed\u00a001:05:15\u2003·\u2003Remaining\u00a0~01:27:00', 42);
    });
    for (const [width, height] of [[220, 160], [320, 90], [320, 60]]) {
      await page.setViewportSize({ width, height });
      assert.equal(await bar.isVisible(), height !== 60);
      for (const element of [spinner, overlay.getByRole('status'), detail, bar]) {
        if (element === bar && height === 60) continue;
        const box = await element.boundingBox();
        assert.ok(box && box.x >= 0 && box.y >= 0 && box.x + box.width <= width && box.y + box.height <= height,
          `${element} clipped in ${width}×${height}: ${JSON.stringify(box)}`);
      }
      assert.ok(await overlay.evaluate(el => el.scrollWidth <= el.clientWidth && el.scrollHeight <= el.clientHeight));
    }
    await page.evaluate(() => {
      window.serialMonitorHideRestoreOverlay();
      window.serialMonitorShowRestoreOverlay('로그 화면 복원 중', 'Preparing');
    });
    assert.equal(await bar.getAttribute('value'), null);
    assert.equal(await detail.innerText(), 'Preparing');
    await page.evaluate(() => window.serialMonitorUpdateRestoreProgress('계산 중', null));
    assert.equal(await bar.getAttribute('value'), null);
    await page.evaluate(() => window.serialMonitorUpdateRestoreProgress('완료', 100));
    assert.equal(await bar.evaluate(el => el.value), 100);
    await page.evaluate(() => window.serialMonitorHideRestoreOverlay());
    assert.equal(await overlay.isVisible(), false);
    assert.equal(await page.evaluate(() => window.serialMonitorUpdateRestoreProgress('late update', 50)), false);
    assert.deepEqual(errors, []);
    console.log(`Progress overlay tests passed. Preview: ${output}`);
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
