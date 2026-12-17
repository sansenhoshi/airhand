// Exercise the shipped xterm bundle with a local WebView bridge; never contact a host or read the clipboard.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {mkdtemp, readFile, rm} from 'node:fs/promises';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import {once} from 'node:events';

const assets = path.resolve(process.argv[2]);
const chromium = process.argv[3] ?? path.join(process.env.ProgramFiles, 'Google/Chrome/Application/chrome.exe');
const index = await readFile(path.join(assets, 'index.html'), 'utf8');

function bridgeFixture() {
  const messages = [];
  let receive;
  const send = data => receive({data});
  const check = (value, reason) => { if (!value) throw new Error(reason); };
  const pause = ms => new Promise(resolve => setTimeout(resolve, ms));
  window.chrome.webview = {
    addEventListener: (_, callback) => { receive = callback; },
    postMessage: message => {
      messages.push(message);
      if (message.kind === 'ready') setTimeout(run, 0);
    }
  };
  async function run() {
    try {
      const options = new URL(location.href).searchParams;
      const forced = options.has('contrast');
      const initialLanguage = options.get('language');
      function checkLanguage(language) {
        const chinese = language === 'zh-CN';
        check(document.documentElement.lang === language &&
          document.title === (chinese ? 'Airhand 终端' : 'Airhand Terminal') &&
          document.querySelector('#context').getAttribute('aria-label') === (chinese ? '终端操作' : 'Terminal actions') &&
          document.querySelector('#copy').textContent === (chinese ? '复制' : 'Copy') &&
          document.querySelector('#paste').textContent === (chinese ? '粘贴' : 'Paste') &&
          document.querySelector('.xterm-helper-textarea').getAttribute('aria-label') === (chinese ? '终端输入' : 'Terminal input'),
          'terminal language or accessibility labels were stale for ' + language);
      }
      checkLanguage(initialLanguage);
      check(matchMedia('(forced-colors: active)').matches === forced, 'unexpected browser contrast mode');
      send({kind:'enabled',value:true});
      send({kind:'write',data:'Sample plain output\r\n\x1b[31mColored output\x1b[0m',ticket:'write'});
      const printable = element => element?.textContent.replaceAll('\u00a0', ' ') ?? '';
      for (let i = 0; i < 50 && !printable(document.querySelector('.xterm-rows')).includes('Colored output'); i++) await pause(50);
      const rows = document.querySelector('.xterm-rows');
      check(printable(rows).includes('Sample plain output') && printable(rows).includes('Colored output'), 'xterm output did not render: ' + printable(rows).slice(0,100));
      const switchedLanguage = initialLanguage === 'zh-CN' ? 'en-US' : 'zh-CN';
      send({kind:'language',value:switchedLanguage});
      checkLanguage(switchedLanguage);
      check(rows === document.querySelector('.xterm-rows') && printable(rows).includes('Colored output'), 'changing the language cleared terminal output');
      const viewport = document.querySelector('.xterm-scrollable-element');
      const background = getComputedStyle(viewport).backgroundColor;
      const foreground = getComputedStyle(rows).color;
      const coloredLine = [...rows.children].find(line => printable(line).includes('Colored output'));
      const coloredCell = coloredLine?.querySelector('span');
      function luminance(rgb) {
        const channels = rgb.match(/[\d.]+/g).slice(0,3).map(value => {
          const c = Number(value) / 255; return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
        });
        return channels[0]*0.2126 + channels[1]*0.7152 + channels[2]*0.0722;
      }
      function contrast(fg, bg) {
        const a = luminance(fg), b = luminance(bg);
        return (Math.max(a,b) + .05) / (Math.min(a,b) + .05);
      }
      check(coloredCell && contrast(foreground, background) >= 4.5 && contrast(getComputedStyle(coloredCell).color, background) >= 4.5,
        'insufficient text contrast: ' + foreground + ' / ' + background + ' / ' + (coloredCell && getComputedStyle(coloredCell).color));
      if (!forced) check(background === 'rgb(11, 13, 20)' && foreground === 'rgb(227, 230, 239)', 'normal theme changed: ' + foreground + ' / ' + background);
      if (forced) check(background === getComputedStyle(document.body).backgroundColor, 'terminal viewport does not match system Canvas');
      const input = () => messages.filter(message => message.kind === 'input');
      document.dispatchEvent(new MouseEvent('contextmenu', {bubbles:true,cancelable:true,clientX:8,clientY:12}));
      check(messages.at(-1).kind === 'context' && !messages.at(-1).selection && input().length === 0, 'right-click sent data');
      send({kind:'showMenu'});
      check(!document.querySelector('#context').hidden && document.querySelector('#copy').disabled, 'right-click menu not shown');
      document.querySelector('#paste').click();
      check(messages.at(-1).kind === 'paste' && input().length === 0, 'menu paste bypassed native confirmation');
      const data = new DataTransfer(); data.setData('text/plain','one\ntwo');
      document.querySelector('.xterm-helper-textarea').dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData:data}));
      check(messages.at(-1).kind === 'pasteText' && messages.at(-1).text === 'one\ntwo' && input().length === 0, 'clipboard paste bypassed native confirmation');
      send({kind:'paste',text:'one\ntwo'});
      check(input().length === 1 && input()[0].data === 'one\rtwo', 'confirmed paste failed to send exactly once');
      document.body.dataset.verdict = 'pass';
    } catch (error) { document.body.dataset.verdict = error.message; }
    new Image().src = '/result?verdict=' + encodeURIComponent(document.body.dataset.verdict);
  }
}

let finish;
const server = http.createServer(async (request, response) => {
  const pathname = new URL(request.url, 'http://localhost').pathname;
  if (pathname === '/result') {
    finish?.(new URL(request.url, 'http://localhost').searchParams.get('verdict'));
    response.writeHead(204).end(); return;
  }
  if (pathname === '/fixture.js') {
    response.setHeader('Content-Type', 'text/javascript; charset=utf-8'); response.end('(' + bridgeFixture.toString() + ')();'); return;
  }
  if (pathname === '/') {
    response.setHeader('Content-Type', 'text/html; charset=utf-8');
    response.end(index.replace('<head>', '<head><script src="./fixture.js"></script>')); return;
  }
  if (!/^\/terminal[^/]*\.(css|js)$/.test(pathname)) { response.writeHead(404).end(); return; }
  try {
    response.setHeader('Content-Type', pathname.endsWith('.js') ? 'text/javascript' : 'text/css');
    response.end(await readFile(path.join(assets, pathname.slice(1))));
  } catch { response.writeHead(404).end(); }
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
try {
  for (const contrast of [false, true]) {
    const profile = await mkdtemp(path.join(os.tmpdir(), 'airhand-terminal-fixture-'));
    let child, timer, launched;
    try {
      const flags = ['--headless', '--disable-gpu', '--disable-background-networking', '--no-first-run', '--disable-extensions',
        '--disable-renderer-backgrounding', '--disable-background-timer-throttling', '--user-data-dir=' + profile];
      if (contrast) flags.push('--force-high-contrast');
      const url = 'http://127.0.0.1:' + server.address().port + '/' + (contrast ? '?contrast&language=zh-CN' : '?language=en-US');
      const result = new Promise(resolve => { finish = resolve; });
      child = spawn(chromium, [...flags,url], {windowsHide:true,stdio:'ignore'}); launched = once(child, 'close');
      const timeout = new Promise(resolve => { timer = setTimeout(() => resolve('fixture timed out'), 15000); });
      const verdict = await Promise.race([result, launched.then(() => 'browser exited early'), timeout]);
      assert.equal(verdict, 'pass', (contrast ? 'contrast' : 'ordinary') + ': ' + verdict);
      console.log('PASS embedded terminal: ' + (contrast ? 'forced system colors' : 'normal colors') + ', rendered text, language switch, context menu and paste boundary');
    } finally {
      clearTimeout(timer); finish = undefined;
      if (child && child.exitCode === null) child.kill();
      await launched;
      await rm(profile, {recursive:true,force:true,maxRetries:5,retryDelay:150});
    }
  }
} finally { server.close(); }
