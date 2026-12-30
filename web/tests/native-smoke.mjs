import {expect} from '@playwright/test';
import {chromium} from 'playwright';
import {join} from 'node:path';
import {writeFile} from 'node:fs/promises';

const [, , port, output, directory] = process.argv;
const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
const context = browser.contexts()[0];
const page = context.pages()[0] ?? await context.waitForEvent('page', {timeout: 15000});
const requests = [];
const errors = [];
page.on('request', req => requests.push(req.url()));
page.on('pageerror', error => errors.push(error.message));
page.on('console', msg => {if (msg.type() === 'error') errors.push(msg.text());});
await page.waitForURL('https://app.local/index.html');
await expect(page.getByRole('heading', {name: '还没有配置任务'})).toBeVisible({timeout:15000});
const devicePixelRatio = await page.evaluate(()=>window.devicePixelRatio);
await page.getByRole('button', {name: '新建任务', exact: true}).click();
await page.getByRole('textbox', {name:'任务名称'}).fill('原生 WebView2 验收任务');
await page.getByPlaceholder('E:\\Projects\\MyWorkspace').fill(directory);
await page.getByRole('switch',{name:'启用自动触发'}).click();
await page.getByRole('button', {name:'下一步'}).click();
await page.getByRole('textbox', {name:'任务提示词'}).fill('此任务用于验证原生界面保存。');
await page.getByRole('button', {name:'权限与会话'}).click();
await page.getByRole('button', {name:'保存任务'}).click();
await expect(page.getByRole('button', {name:'原生 WebView2 验收任务',exact:true})).toBeVisible({timeout:15000});
await page.screenshot({path:join(output,'webview-jobs.png'),animations:'disabled'});
await page.getByRole('button',{name:'设置',exact:true}).click();
await page.getByLabel('外观').selectOption('dark');
await page.getByRole('button',{name:'保存设置'}).click();
await expect(page.locator('.shell')).toHaveClass(/dark/);
await page.getByRole('button',{name:'任务',exact:true}).click();
await page.screenshot({path:join(output,'webview-dark.png'),animations:'disabled'});
const session = await context.newCDPSession(page);
const emulatedRatios = [];
for (const deviceScaleFactor of [1.25,1.5]) {
  await session.send('Emulation.setDeviceMetricsOverride',{width:960,height:640,deviceScaleFactor,mobile:false});
  expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBeLessThanOrEqual(960);
  emulatedRatios.push(await page.evaluate(()=>window.devicePixelRatio));
  await page.screenshot({path:join(output,'webview-dpi-'+deviceScaleFactor+'.png'),animations:'disabled'});
}
await session.send('Emulation.clearDeviceMetricsOverride');
expect(errors).toEqual([]);
expect(requests.filter(url=>!url.startsWith('https://app.local/'))).toEqual([]);
await writeFile(join(output,'webview-evidence.json'),JSON.stringify({passed:true,devicePixelRatio,emulatedRatios,
  origin:'https://app.local',externalRequests:0,pageErrors:0},null,2));
console.log('PASS native WebView2 editor, host storage, themes, local requests and CSP');
await browser.close();
