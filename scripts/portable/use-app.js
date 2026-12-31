// Uses the lab as a person does, from the first sign-in to a restart, and takes a picture of each step.
//   node use-app.js <AIMRAN.exe or the web edition's address> <folder for pictures>
// Ollama is a stand-in with a fixed script, so every run asks the lab for the same things.
// For the web edition, LAB_DATA names the lab's folder and LAB_SETUP the file with the setup code. Its engine needs AIMRAN_MANAGED=1,
// and the engines folder that it finds needs the ZIP's markers, .managed and .portable, and an engines.json that names a Python with pip and an R.
// LAB_WINDOW, such as 752x498, gives the web edition the Windows app's styles and a window of that size.
// Don't run it as an administrator on Windows, because WebView2 ignores WEBVIEW2_ variables then. Use.ps1 takes care of that.
const { spawn, execFileSync } = require('child_process');
const fs = require('fs'), http = require('http'), net = require('net'), path = require('path');
const { chromium } = require(process.env.PLAYWRIGHT ?? 'playwright-core');

const [target, pictures] = process.argv.slice(2);
const desktop = !target.startsWith('http');
const data = process.env.LAB_DATA ?? path.join(path.dirname(target), 'Data');
const setup = process.env.LAB_SETUP ?? path.join(process.env.APPDATA, 'AIMRAN Lab', 'Database', 'aimran-lab.db.setup');
const password = 'only for this test run';
const pause = time => new Promise(done => setTimeout(done, time));
const must = (right, problem) => { if (!right) throw new Error(problem); };
let app, browser, page, number = 0;
const failed = [];

// The lab
const ports = [8100, 8200, 8300, 8901];
async function busy() {
  const answers = await Promise.all(ports.map(listens));
  return ports.filter((_, i) => answers[i]);
}
async function free(seconds, problem) {
  for (let tries = 0, held; (held = await busy()).length; tries++) {
    if (tries >= seconds) throw new Error(`${problem} ${held}. ${execFileSync('powershell', ['-NoProfile', '-Command', `
      Get-NetTCPConnection -State Listen -LocalPort ${held} | ForEach-Object { $p = Get-CimInstance Win32_Process -Filter "ProcessId=$($_.OwningProcess)"
        "$($_.LocalPort) is $($p.Name) since $($p.CreationDate), started by process $($p.ParentProcessId)" }`]).toString().trim().replace(/\s*\n\s*/g, '; ')}`);
    await pause(1000);
  }
}

async function open() {
  if (desktop) {
    await free(40, 'Something already uses port');
    const system = process.env.SystemRoot;
    app = spawn(target, { cwd: path.dirname(target), stdio: 'ignore', env: { ...process.env, PATH: `${system}\\System32;${system}`,
      WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: '--remote-debugging-port=9222' } });
    for (let tries = 0; !page; tries++) {
      await pause(1000);
      browser ??= await chromium.connectOverCDP('http://127.0.0.1:9222').catch(error => { if (tries > 90) throw error; });
      page = browser?.contexts()[0]?.pages().find(p => p.url().startsWith('https://0.0.0.'));
      if (tries > 120) throw new Error(`The window shows no lab, but: ${browser.contexts().flatMap(c => c.pages()).map(p => p.url())}`);
    }
  } else {
    browser ??= await chromium.launch();
    const [width, height] = (process.env.LAB_WINDOW ?? '1280x800').split('x').map(Number);
    page = await browser.newPage({ viewport: { width, height }, permissions: ['clipboard-read', 'clipboard-write'] });
    if (process.env.LAB_WINDOW) {
      await page.route(/\/(theme|animations)\.[^/]*css/, route => route.abort());
      await page.route(/\/app\.[^/]*css/, route => route.fulfill({ path: path.join(__dirname, '../../AIMRAN Data Science Lab/wwwroot/app.css') }));
    }
    await page.goto(target);
  }
  page.setDefaultTimeout(desktop ? 20000 : 5000);
  page.on('pageerror', error => console.log('     page error:', error.message.slice(0, 300)));
  await page.waitForSelector('.ide-menu .account-link');
  for (const port of [8100].concat(desktop ? [8200, 8300] : []))
    for (let tries = 0; !await listens(port); tries++) { if (tries > 180) throw new Error(`Nothing answers on port ${port}.`); await pause(1000); }
  return page.evaluate(() => `${innerWidth} by ${innerHeight}`);
}

async function close(...force) {
  if (!desktop) { await page.close(); page = undefined; return; }
  const ended = new Promise(done => app.once('exit', done));
  await browser.close(); // Only lets go of the window.
  execFileSync('taskkill', [...force, '/PID', `${app.pid}`]); // The same as the window's close button, or with /F as the Task Manager.
  browser = page = undefined;
  if (await Promise.race([ended.then(() => 'ended'), pause(40000)]) !== 'ended') throw new Error('The app still runs 40 seconds after its window was closed.');
  await free(10, 'The app has ended, but something still uses port');
}

// The whole screen, because a window that shows no page has no picture of its own.
const screen = file => execFileSync('powershell', ['-NoProfile', '-Command', `
  Add-Type -AssemblyName System.Windows.Forms, System.Drawing
  $area = [Windows.Forms.SystemInformation]::VirtualScreen
  $picture = New-Object Drawing.Bitmap $area.Width, $area.Height
  [Drawing.Graphics]::FromImage($picture).CopyFromScreen($area.Location, [Drawing.Point]::Empty, $area.Size)
  $picture.Save('${file}')`]);

const listens = port => new Promise(done => {
  const socket = net.connect(port, '127.0.0.1', () => { socket.destroy(); done(true); }).on('error', () => done(false));
});

// Words that nobody can read, because they have nearly the colour of what is behind them.
const unreadable = () => page.evaluate(() => {
  const parts = color => (color.match(/[\d.]+/g) ?? []).map(Number), light = rgb => rgb.slice(0, 3).map(v => (v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4).reduce((sum, v, i) => sum + v * [0.2126, 0.7152, 0.0722][i], 0);
  const behind = element => {
    for (; element; element = element.parentElement) {
      const { backgroundImage, backgroundColor } = getComputedStyle(element), color = parts(backgroundColor);
      if (backgroundImage !== 'none' || color.length === 4 && color[3] > 0 && color[3] < 1 || /color/.test(backgroundColor)) return null;
      if (color[3] !== 0) return color;
    }
    return [255, 255, 255];
  };
  return [...document.querySelectorAll('body *')].filter(element => {
    const words = [...element.childNodes].some(node => node.nodeType === 3 && /[\p{L}\p{N}]/u.test(node.textContent));
    if (!words || element.matches('option, script, style, :disabled *, :disabled') || !element.checkVisibility({ opacityProperty: true, visibilityProperty: true }) || !element.getClientRects().length) return false;
    const { color } = getComputedStyle(element), back = behind(element);
    if (!back || /color/.test(color) || parts(color)[3] < 1) return false;
    const [a, b] = [light(parts(color)), light(back)];
    return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05) < 1.5;
  }).map(element => element.textContent.trim().slice(0, 30));
});

// Where a person clicks
async function visit(tool) {
  await page.keyboard.press('Control+Shift+P');
  await page.locator('.ide-popup input').fill(tool);
  await page.locator('.ide-popup').getByRole('button', { name: tool }).or(page.locator('.ide-popup').getByRole('link', { name: tool })).first().click();
  await page.locator('.tool-bar strong', { hasText: tool }).waitFor();
  await page.locator('.ide-popup').waitFor({ state: 'hidden' });
}
const says = (where, what, time = 60000) => page.waitForFunction(([where, what]) => {
  const text = document.querySelector(where)?.innerText ?? '';
  return new RegExp(what).test(text) && text;
}, [where, what.source ?? what], { timeout: time }).then(async found => (await found.jsonValue()).replace(/\s+/g, ' ').trim());
const copied = () => desktop ? execFileSync('powershell', ['-NoProfile', '-Command', 'Get-Clipboard -Raw']).toString() : page.evaluate(() => navigator.clipboard.readText());

// A failed click comes with a long log. This leaves out what repeats and what only says that it goes on trying.
// Python names the error in its last line, so the end of a long text stays too.
const why = error => {
  const lines = [...new Set(error.message.replace(/\x1b\[\d+m/g, '').split('\n').map(line => line.trim()))]
    .filter(line => !/^(- )?((\d+ × )?waiting (for element|\d+ms)|attempting|retrying|scrolling|done scrolling)|^$/.test(line));
  return (lines.length > 12 ? [...lines.slice(0, 8), '…', ...lines.slice(-4)] : lines).join(' ');
};

async function step(name, act, { needed } = {}) {
  const began = Date.now();
  let result;
  try {
    result = await act();
    if (page && await page.locator('#blazor-error-ui').isVisible()) throw new Error('The lab says that an unhandled error has occurred.');
    let hidden = page ? await unreadable() : [];
    if (hidden.length) { await pause(500); hidden = await unreadable(); } // Colours may be on their way.
    if (hidden.length) throw new Error(`Nobody can read: ${[...new Set(hidden)].join(', ')}`);
  } catch (error) { failed.push(name); result = `FAILED. ${why(error)}`; }
  console.log(`${name} (${((Date.now() - began) / 1000).toFixed(1)} s): ${result ?? 'fine'}`);
  const picture = path.join(pictures, `${`${++number}`.padStart(2, '0')} ${name}.png`);
  await page?.screenshot({ path: picture }).catch(error => console.log('     no picture:', error.message.split('\n')[0]));
  if (desktop && (number === 1 || !page && failed.includes(name))) try { screen(picture.replace('.png', ' (screen).png')); } catch (error) { console.log('     no picture of the screen:', error.message.split('\n')[0]); }
  if (needed && failed.includes(name)) throw new Error(`The rest needs this step: ${name}.`);
}

// The stand-in for Ollama
const sales = 'visits,ads,city,sales\n' + Array.from({ length: 90 }, (_, i) => {
  const visits = 40 + (i * 37) % 160, ads = (i * 13) % 50;
  return [i % 17 ? visits : '', ads, ['Pune', ' pune ', 'Delhi', 'DELHI', 'Mumbai'][i % 5], visits * 3 + ads * 8 + (i * 7) % 20].join();
}).join('\n') + '\n';
const plan = [
  ['lab_status', {}], ['file_write', { path: 'shop/sales.csv', content: sales }], ['dataset_import', { path: 'shop/sales.csv', name: 'Sales' }],
  ['dataset_profile', { dataset: 'Sales' }], ['dataset_clean', { dataset: 'Sales' }],
  ['chart_create', { dataset: 'Sales', type: 'scatter', x: 'visits', y: 'sales', title: 'Sales by visits' }],
  ['code_run', { language: 'python', code: "import pandas as pd, matplotlib.pyplot as plt\nsales = pd.read_csv('shop/sales.csv')\nsales.plot.scatter('visits', 'sales')\nprint(len(sales), 6 * 7)" }],
  ['model_train', { dataset: 'Sales', target: 'sales', algorithm: 'random_forest', name: 'Sales model' }],
  ['model_evaluate', { model: 'Sales model', dataset: 'Sales' }]
];
const answers = {}, pictured = {};
const ollama = http.createServer(async (request, response) => {
  let body = '';
  for await (const part of request) body += part;
  const asked = body ? JSON.parse(body) : {};
  if (request.url === '/api/tags') return response.end(JSON.stringify({ models: [{ name: 'stand-in:latest' }] }));
  if (request.url === '/api/show') return response.end(JSON.stringify({ capabilities: ['tools', 'vision'], model_info: { 'test.context_length': 40960 } }));
  if (request.url !== '/api/chat') { response.statusCode = 404; return response.end('{}'); }
  const results = asked.messages.filter(m => m.role === 'tool');
  results.forEach((m, i) => { answers[plan[i][0]] = m.content; pictured[plan[i][0]] = m.images; });
  const next = plan[results.length];
  const message = next ? { tool_calls: [{ function: { name: next[0], arguments: next[1] } }] } : { content: 'The **sales** data is clean, charted and has a model.' };
  response.write(JSON.stringify({ message: { role: 'assistant', content: '', ...message }, done: false }) + '\n');
  response.end(JSON.stringify({ message: { role: 'assistant', content: '' }, done: true, done_reason: 'stop' }) + '\n');
});

// An outside tool, such as Codex
async function tool(setup, method, params) {
  must(setup, 'No tool is connected.');
  const [, address] = setup.match(/url = "([^"]+)"/), [, secret] = setup.match(/Authorization = "([^"]+)"/);
  const answer = await fetch(address, { method: 'POST', body: JSON.stringify({ jsonrpc: '2.0', id: 1, method, params }),
    headers: { Authorization: secret, 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream' } });
  const text = await answer.text();
  must(answer.ok, `The lab answered a tool with ${answer.status}. ${text.slice(0, 200)}`);
  return JSON.parse(text.split('\n').find(line => line.startsWith('data:')).slice(5)).result;
}
const use = async (setup, name, args = {}) => (await tool(setup, 'tools/call', { name, arguments: args })).content[0].text;

async function signIn(first) {
  await page.locator('.account-link').click();
  await page.locator('.account-links').getByText('Administrator').click();
  await page.getByText(first ? 'First administrator' : 'Account credentials').waitFor();
  await page.getByLabel('Username').fill('tester');
  if (first) { await page.getByLabel('Setup code').fill(fs.readFileSync(setup, 'utf8').trim()); await page.getByLabel('Confirm new password').fill(password); }
  await page.getByLabel('Password', { exact: true }).fill(password);
  await page.locator('.account-form button[type=submit]').click();
  await page.locator('.tool-bar strong', { hasText: 'Manage accounts' }).waitFor();
}

(async () => {
  fs.mkdirSync(pictures, { recursive: true });
  await new Promise(ready => ollama.listen(11434, '127.0.0.1', ready));
  let codex;

  await step('Open', open, { needed: true });
  await step('Create the administrator', () => signIn(true), { needed: true });

  const chat = page.locator('.chat');
  await step('Choose an AI', async () => {
    await page.locator('.ide-menu [data-cmd=assistant]').click();
    await chat.getByRole('button', { name: /^Ollama/ }).click();
    await chat.getByRole('button', { name: 'Start chat' }).click();
    await chat.locator('.start').waitFor();
  });
  await step('Ask the AI and see it ask back', async () => {
    await chat.locator('[data-draft]').fill('Make a sales table, clean it, chart it and train a model on it.');
    await page.keyboard.press('Enter');
    await chat.locator('.approval').waitFor({ timeout: 180000 });
    must(await chat.locator('.approval').count() === 1, 'It asks for more than the training.');
    const asked = (await chat.locator('.approval').innerText()).replace(/\s+/g, ' ');
    must(/read_csv/.test(asked), `The card doesn't show the code: ${asked}`);
    return asked;
  });
  await step('Approve the code', async () => {
    await chat.locator('.approval .approve').click();
    await chat.locator('.approval', { hasText: 'Train' }).waitFor({ timeout: 120000 });
    must(/90 42/.test(answers.code_run), `The AI was told: ${answers.code_run}`);
    return answers.code_run;
  });
  await step('Approve the training', async () => {
    await chat.locator('.approval .approve').click();
    await says('.chat .log', /has a model\./, 180000);
    const steps = await chat.locator('.step').evaluateAll(all => all.map(s => ({ name: s.querySelector('.name').innerText, bad: !!s.querySelector('.why'), text: s.innerText })));
    const bad = steps.filter(s => s.bad);
    must(steps.length === plan.length && !bad.length, `Steps that went wrong: ${bad.map(s => s.text).join(' / ')}`);
    must(await chat.locator('.step img').first().evaluate(image => image.naturalWidth > 100), 'The chart shows no picture.');
    must(Object.keys(pictured).filter(name => pictured[name]).join() === 'chart_create,code_run' && Buffer.from(pictured.chart_create[0], 'base64').toString('latin1', 1, 4) === 'PNG',
      'The AI did not get the two charts, and only those, as pictures.');
    must(/visits and sales: correlation 0\.\d\d over/.test(answers.chart_create), `The AI got no numbers with the chart: ${answers.chart_create}`);
    return steps.map(s => s.name).join(' / ');
  });
  await step('Undo the chart', async () => {
    must(fs.readdirSync(path.join(data, 'charts')).length === 1, 'The chart was not saved in the lab.');
    await chat.locator('.step', { hasText: 'Draw a chart' }).getByRole('button', { name: 'Undo' }).click();
    await says('.chat .log', /Undone/);
    must(fs.readdirSync(path.join(data, 'charts')).length === 0, 'The chart is still there.');
  });

  await step('Import by hand', async () => {
    await chat.getByRole('button', { name: 'Close AI chat' }).click();
    if (!desktop) fs.writeFileSync(path.join(data, 'orders.csv'), 'day,orders\n1,184\n2,210\n3,198\n4,243\n5,232\n6,260\n7,295\n8,267\n9,291\n10,316\n');
    await visit('Datasets');
    must(await page.locator('.dataset-card', { hasText: 'Sales' }).count() > 0, "The AI's dataset is not on the page.");
    await page.getByRole('button', { name: 'Import Dataset' }).first().click();
    await page.getByLabel('Name (optional)').fill('Orders');
    await page.getByLabel('File Path').fill(path.join(data, 'orders.csv'));
    await page.getByRole('button', { name: 'Import', exact: true }).click();
    return (await page.locator('.dataset-card', { hasText: 'Orders' }).first().innerText()).replace(/\s+/g, ' ');
  });
  await step('Clean by hand', async () => {
    await visit('Data cleaning');
    await page.locator('.dataset-selector select').selectOption({ label: await page.locator('.dataset-selector option', { hasText: 'Sales v1' }).innerText() });
    await page.locator('.tabs').waitFor();
    await page.getByRole('button', { name: 'Auto-Clean' }).click();
    await page.getByRole('button', { name: 'Start Auto-Clean' }).click();
    return says('.clean-message', /\w/);
  });
  await step('Chart by hand', async () => {
    await visit('Chart builder');
    const choose = page.locator('.config-panel select');
    await choose.first().selectOption({ label: 'Orders v1' });
    await page.locator('.chart-type-btn', { hasText: 'Line' }).click();
    await choose.nth(1).selectOption('day');
    await choose.nth(2).selectOption('orders');
    await page.getByRole('button', { name: /Generate Chart/ }).click();
    await page.locator('.chart-display img').waitFor();
  });
  await step('Train by hand', async () => {
    await visit('Experiments');
    await page.getByTitle('Train a model').first().click();
    await page.locator('.training-form select').nth(1).selectOption('ridge');
    await page.locator('.train').click();
    return says('.page-message', /\w/, 120000);
  });
  await step('Test the model by hand', async () => {
    await visit('Model lab');
    await page.getByTitle('Test Model').first().click();
    await page.locator('.modal-content select').selectOption({ index: 1 });
    await page.locator('.modal-actions .btn-primary').click();
    await says('.modal-content .results', /\d/);
    return says('.modal-content .page-message', /learned from/);
  });
  await step('Runtimes', async () => {
    await page.locator('.modal-actions').getByRole('button', { name: 'Close' }).click();
    await page.locator('.runtime-link').click();
    return says('.runtime-sheet', desktop ? /(Ready[^]*){4}/ : /(Ready[^]*){2}/);
  });
  await step('Marketplace', async () => {
    await visit('Marketplace');
    await page.locator('.marketplace').getByRole('button', { name: 'Python packages' }).click();
    await page.locator('.marketplace input').first().fill('humanize');
    await page.keyboard.press('Enter');
    await page.getByRole('button', { name: 'Review humanize' }).click({ timeout: 60000 });
    await page.locator('.marketplace').getByRole('button', { name: /^Install / }).click();
    return says('.marketplace .message', /^(?!Installing)\s*\w/, 180000).then(text => { must(/humanize .* is installed/.test(text), text); return text; });
  });
  const card = name => page.locator('.package-card').filter({ has: page.locator('.pkg-name', { hasText: new RegExp(`^${name}$`) }) });
  await step('Packages', async () => {
    await visit('Packages');
    await card('humanize').getByTitle('Uninstall').waitFor();
    must(await card('pandas').getByTitle('Uninstall').count() === 0, 'The bundled pandas can be removed.');
    return (await card('pandas').innerText()).replace(/\s+/g, ' ');
  });
  await step('Run scripts by hand', async () => {
    await page.locator('.tool-bar a').click();
    const run = async (language, code, printed) => {
      await page.locator('.ide-stage select:visible').first().selectOption(language);
      await page.locator('.ide-stage textarea:visible').first().fill(code);
      await page.locator('.ide-toolbar [data-cmd=run]').first().click();
      return says('.ide-bottom .output-body', printed, 60000).catch(async () => { throw new Error(await page.locator('.ide-bottom .output-body').innerText()); });
    };
    const python = await run('Python', 'import humanize\nprint(humanize.intcomma(1234567))', /1,234,567/);
    const r = await run('R', 'orders <- read.csv("orders.csv")\nplot(orders$day, orders$orders)\nmean(orders$orders)', /249\.6/);
    must(await page.locator('.ide-bottom img').evaluate(image => image.naturalWidth > 100), "R's plot shows no picture.");
    return `${python} / ${r}`;
  });
  await step('Remove a package', async () => {
    await visit('Packages');
    await card('humanize').getByTitle('Uninstall').click();
    await page.getByRole('alertdialog').getByRole('button', { name: 'Uninstall' }).click();
    await card('humanize').waitFor({ state: 'detached', timeout: 60000 });
  });
  await step('Plugins', async () => { await visit('Plugins'); return says('.limit', /Packages page/); });

  await step('Connect an outside tool', async () => {
    await visit('AI control');
    await page.locator('.ai-control select').selectOption('Codex');
    await page.getByRole('button', { name: 'Connect a tool' }).click();
    await page.getByRole('button', { name: 'Copy setup' }).click();
    await says('.page-message', /copied/i);
    codex = (await copied()).trim();
    must(/Authorization/.test(codex), `Copy gave: ${codex.slice(0, 80)}`);
    const { tools } = await tool(codex, 'tools/list', {});
    await says('.secret', /It has connected\./);
    return `${tools.length} tools. ${(await use(codex, 'dataset_list')).match(/"name":"[^"]+"/g).join(' ')}`;
  });
  await step('Refuse an outside tool', async () => {
    const answer = use(codex, 'model_train', { dataset: 'Orders', target: 'orders', algorithm: 'ridge' }).catch(error => error.message);
    const card = page.locator('.approval');
    await card.waitFor();
    const asked = (await card.innerText()).replace(/\s+/g, ' ');
    await card.getByRole('button', { name: 'Deny' }).click();
    return `${asked} -> ${await answer}`;
  });
  await step('Watch a tool work', async () => {
    await visit('Datasets');
    const card = page.locator('.dataset-card', { hasText: 'Bills' });
    must(await card.count() === 0, 'The dataset is there already.');
    await use(codex, 'file_write', { path: 'bills.csv', content: 'bill,day\n1,03/04/2025\n2,05/06/2025\n' });
    await use(codex, 'dataset_import', { path: 'bills.csv', name: 'Bills' });
    await card.waitFor(); // The page is open all the time.
  });
  await step('Say how dates are written', async () => {
    await visit('Data cleaning');
    await page.locator('.dataset-selector select').selectOption({ label: await page.locator('.dataset-selector option', { hasText: 'Bills v1' }).innerText() });
    await page.locator('.tabs').getByRole('button', { name: 'Cleaning Operations' }).click();
    await page.locator('.date-order select').selectOption({ label: '3 April (day first)' });
    await page.getByRole('button', { name: 'Normalize Dates' }).click();
    const told = await says('.clean-message', /Saved as/), { rows } = JSON.parse(await use(codex, 'dataset_preview', { dataset: 'Bills' }));
    must(/2025-04-03/.test(JSON.stringify(rows)), `${told} But the dates are ${JSON.stringify(rows)}`);
    return told;
  });
  await step('Delete, but only after asking', async () => {
    await visit('Datasets');
    const cards = page.locator('.dataset-card', { hasText: 'Sales v2' }), question = page.getByRole('alertdialog');
    await cards.first().getByTitle('Delete').click();
    const asked = (await question.innerText()).replace(/\s+/g, ' ');
    must(/also deletes 1 experiment .*Sales model v1/.test(asked), asked);
    await page.keyboard.press('Escape');
    must(await cards.count() === 1, 'Escape deleted it.');
    await page.locator('.dataset-card', { hasText: 'Bills v1' }).getByTitle('Delete').click();
    await question.getByRole('button', { name: 'Delete' }).click();
    await page.locator('.dataset-card', { hasText: 'Bills v1' }).waitFor({ state: 'detached' });
    return asked;
  });

  await step('Close', close);
  await step('Open again', open);
  await step('Sign in again and find the work', async () => {
    await signIn(false);
    await visit('Datasets');
    must(await page.locator('.dataset-card', { hasText: 'Orders' }).count() > 0, 'The imported dataset is gone.');
    return `The tool that was connected can use the lab again: ${/Orders/.test(await use(codex, 'dataset_list'))}`;
  });
  await step('End it by force', () => close('/F'));

  await browser?.close();
  ollama.close();
  ollama.closeAllConnections();
  console.log(failed.length ? `${failed.length} of ${number} steps failed: ${failed.join(', ')}` : `All ${number} steps worked.`);
  process.exitCode = failed.length ? 1 : 0;
})().catch(error => { console.error(error); app?.kill(); process.exit(1); });
