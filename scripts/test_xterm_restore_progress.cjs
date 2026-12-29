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
    const bar = overlay.getByRole('progressbar');
    const fill = bar.locator('span');
    await page.evaluate(() => window.serialMonitorShowRestoreOverlay('로그 화면 복원 중'));
    assert.equal(await overlay.innerText(), '');
    assert.equal(await overlay.locator('img, canvas').count(), 0);
    assert.equal(await bar.count(), 1);
    assert.equal(await spinner.count(), 1);
    assert.equal(await bar.getAttribute('aria-label'), '로그 화면 복원 중');
    assert.equal(await bar.getAttribute('aria-valuenow'), null);
    const start = await bar.boundingBox();
    const initialSpinner = await spinner.boundingBox();
    assert.ok(initialSpinner.width <= 24 && initialSpinner.width === initialSpinner.height);
    const sweep = await spinner.evaluate(async el => {
      const arc = el.querySelector('circle');
      const animations = arc.getAnimations();
      await Promise.all(animations.map(animation => animation.ready));
      const running = animations.every(animation => animation.playState === 'running');
      for (const animation of animations) animation.pause();
      const samples = [0, 0.5, 0.99].map(phase => {
        for (const animation of animations) {
          animation.currentTime = phase * animation.effect.getTiming().duration;
        }
        const style = getComputedStyle(arc);
        const matrix = new DOMMatrix(style.transform);
        const turn = Math.atan2(matrix.b, matrix.a) / (2 * Math.PI);
        const offset = parseFloat(style.strokeDashoffset) / arc.pathLength.baseVal;
        return { length: parseFloat(style.strokeDasharray) / arc.pathLength.baseVal, start: turn - offset };
      });
      for (const animation of animations) animation.play();
      return { running, samples };
    });
    const [short, long, closing] = sweep.samples;
    assert.ok(sweep.running && short.length < 0.2 && long.length > 0.75 && closing.length < 0.2,
      'The blue arc must grow to nearly a full circle and shrink again');
    assert.notEqual(short.start, long.start);
    assert.ok(Math.abs(closing.start - short.start - 1) < 0.03, 'The tail must return smoothly across the loop');
    const update = value => page.evaluate(n => window.serialMonitorUpdateRestoreProgress(n), value);
    const sliding = () => bar.evaluate(el => el.getAnimations({ subtree: true })
      .some(a => a.animationName === 'restore-slide' && a.playState === 'running'));
    await update(0);
    assert.ok(await sliding());
    for (const percent of [12, 42]) {
      const width = await fill.evaluate(async (el, value) => {
        window.serialMonitorUpdateRestoreProgress(value);
        const transition = el.getAnimations().find(a => a instanceof CSSTransition && a.transitionProperty === 'transform');
        if (!transition) throw Error('Expected a smooth fill transition');
        await transition.finished;
        const rail = el.parentElement.getBoundingClientRect();
        return (el.getBoundingClientRect().right - rail.left) / rail.width;
      }, percent);
      assert.equal(await sliding(), false);
      assert.equal(await bar.getAttribute('aria-valuenow'), String(percent));
      assert.ok(Math.abs(width - percent / 100) < 0.01);
    }
    assert.equal(await overlay.innerText(), '');
    assert.deepEqual(await bar.boundingBox(), start);
    assert.deepEqual(await spinner.boundingBox(), initialSpinner);
    const output = path.resolve(__dirname, '../artifacts/restore-progress-preview.png');
    fs.mkdirSync(path.dirname(output), { recursive: true });
    await overlay.screenshot({ path: output });
    for (const [width, height] of [[460, 320], [220, 60], [320, 50], [140, 36]]) {
      await page.setViewportSize({ width, height });
      const box = await bar.boundingBox();
      const arc = await spinner.boundingBox();
      assert.ok(box && box.height > 0 && box.height <= 4 && box.width > 0 && box.width <= Math.min(180, width - 32));
      assert.ok(Math.abs(box.x + box.width / 2 - width / 2) < 1);
      assert.ok(Math.abs(arc.x + arc.width / 2 - width / 2) < 1);
      assert.ok(arc.y >= 0 && arc.y + arc.height < box.y && box.y + box.height <= height);
      assert.ok(Math.abs(arc.y - (height - box.y - box.height)) < 1);
    }
    await page.emulateMedia({ reducedMotion: 'reduce', forcedColors: 'active' });
    await update(100);
    assert.equal(await bar.getAttribute('aria-valuenow'), '100');
    await page.evaluate(() => {
      window.serialMonitorHideRestoreOverlay();
      window.serialMonitorShowRestoreOverlay('Redrawing log view');
    });
    assert.equal(await bar.getAttribute('aria-label'), 'Redrawing log view');
    assert.equal(await bar.getAttribute('aria-valuenow'), null);
    assert.equal(await overlay.evaluate(el => el.getAnimations({ subtree: true }).length), 0);
    assert.ok(await spinner.isVisible() && await bar.isVisible());
    await update(75);
    await update(null);
    assert.equal(await bar.getAttribute('aria-valuenow'), null);
    await page.evaluate(() => window.serialMonitorHideRestoreOverlay());
    assert.equal(await overlay.isVisible(), false);
    assert.equal(await update(50), false);
    assert.deepEqual(errors, []);
    console.log(`Progress overlay tests passed. Preview: ${output}`);
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
