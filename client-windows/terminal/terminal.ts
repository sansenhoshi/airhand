// C09/D06: this asset hosts the terminal only. No network, config, credentials,
// desktop UI or remote code execution bridge is exposed to the page.
import { Terminal } from '../../client/node_modules/@xterm/xterm/lib/xterm.mjs';
import { FitAddon } from '../../client/node_modules/@xterm/addon-fit/lib/addon-fit.mjs';
import { Unicode11Addon } from '../../client/node_modules/@xterm/addon-unicode11/lib/addon-unicode11.mjs';
import '../../client/node_modules/@xterm/xterm/css/xterm.css';
import { chunks } from '../../client/src/lib/term-text';
import './terminal.css';

const bridge = (window as any).chrome.webview;
const post = (value: unknown) => bridge.postMessage(value);
let enabled = false;
const term = new Terminal({
  allowProposedApi: true, cursorBlink: true, fontSize: 14, lineHeight: 1.1,
  fontFamily: '"Cascadia Mono", "Cascadia Code", Consolas, "Microsoft YaHei UI", monospace',
  scrollback: 10000, rightClickSelectsWord: false,
  theme: {background:'#0b0d14',foreground:'#e3e6ef',cursor:'#aab8ff',cursorAccent:'#0b0d14',selectionBackground:'rgba(124,149,255,.35)',
    black:'#1b1e28',red:'#ff5d6c',green:'#35d49a',yellow:'#f5b84a',blue:'#7c95ff',magenta:'#c792ea',cyan:'#5ccfe6',white:'#d5d8e2',
    brightBlack:'#5c6370',brightRed:'#ff7a86',brightGreen:'#5ee3b0',brightYellow:'#ffcc6b',brightBlue:'#9aaeff',brightMagenta:'#dcb0f5',brightCyan:'#86e1f0',brightWhite:'#ffffff'}
});
const fit = new FitAddon(); term.loadAddon(fit); term.loadAddon(new Unicode11Addon()); term.unicode.activeVersion = '11';
term.open(document.getElementById('terminal')!);
const ordinaryTheme = term.options.theme;
const forcedColors = matchMedia('(forced-colors: active)');
function updateContrast() {
  if (!forcedColors.matches) {
    term.options.theme = ordinaryTheme;
    term.options.minimumContrastRatio = 1;
    return;
  }
  // xterm needs resolved RGB values; CSS color names alone are not a portable terminal palette.
  const sample = document.createElement('span');
  sample.style.cssText = 'position:absolute;visibility:hidden;forced-color-adjust:none';
  document.body.append(sample);
  function resolve(color: string) {
    sample.style.color = color;
    return getComputedStyle(sample).color;
  }
  const foreground = resolve('CanvasText'), background = resolve('Canvas');
  const selectionBackground = resolve('Highlight'), selectionForeground = resolve('HighlightText');
  sample.remove();
  term.options.theme = { foreground, background, cursor: foreground, cursorAccent: background,
    selectionBackground, selectionForeground, selectionInactiveBackground: selectionBackground };
  term.options.minimumContrastRatio = 7;
}
forcedColors.addEventListener('change', updateContrast);
updateContrast();
term.onData((data: string) => { if (enabled) for (const part of chunks(data, 64 * 1024)) post({kind:'input',data:part}); });
term.onResize(({cols,rows}: {cols:number;rows:number}) => post({kind:'resize',cols,rows}));
term.attachCustomKeyEventHandler((event: KeyboardEvent) => {
  if (!(event.ctrlKey || event.metaKey)) return true;
  const key = event.key.toLowerCase();
  if (key === 'c' && (term.hasSelection() || event.shiftKey)) {
    if (event.type === 'keydown' && term.hasSelection()) post({kind:'copy',text:term.getSelection()});
    return false;
  }
  if (key === 'v') { if (event.type === 'keydown') post({kind:'paste'}); return false; }
  return true;
});
const menu = document.getElementById('context')!;
const copyButton = document.getElementById('copy') as HTMLButtonElement;
const pasteButton = document.getElementById('paste') as HTMLButtonElement;
function applyLanguage(language: unknown) {
  const chinese = language === 'zh-CN';
  document.documentElement.lang = chinese ? 'zh-CN' : 'en-US';
  document.title = chinese ? 'Airhand 终端' : 'Airhand Terminal';
  menu.setAttribute('aria-label', chinese ? '终端操作' : 'Terminal actions');
  copyButton.textContent = chinese ? '复制' : 'Copy';
  pasteButton.textContent = chinese ? '粘贴' : 'Paste';
  const promptLabel = chinese ? '终端输入' : 'Terminal input';
  Terminal.strings.promptLabel = promptLabel;
  Terminal.strings.tooMuchOutput = chinese ? '输出过多，请逐行浏览。' : 'Too much output to announce. Navigate the rows to read it.';
  term.textarea?.setAttribute('aria-label', promptLabel);
}
applyLanguage(new URLSearchParams(location.search).get('language'));
let menuX = 0, menuY = 0, selectedText = '';
function closeMenu() { menu.hidden = true; term.focus(); }
copyButton.onclick = () => { closeMenu(); if (selectedText) post({kind:'copy',text:selectedText}); };
pasteButton.onclick = () => { closeMenu(); post({kind:'paste'}); };
menu.addEventListener('keydown', e => {
  if (e.key === 'Escape' || e.key === 'Tab') { e.preventDefault(); closeMenu(); }
  if (e.key === 'ArrowUp' || e.key === 'ArrowDown') {
    e.preventDefault();
    (document.activeElement === copyButton && !pasteButton.disabled ? pasteButton : copyButton.disabled ? pasteButton : copyButton).focus();
  }
});
document.addEventListener('pointerdown', e => { if (!menu.hidden && !menu.contains(e.target as Node)) menu.hidden = true; });
document.addEventListener('contextmenu', event => {
  event.preventDefault(); menuX = event.clientX; menuY = event.clientY; selectedText = term.getSelection();
  post({kind:'context',selection:!!selectedText});
});
// Catch browser/IME paste as well as keyboard shortcuts before xterm consumes it.
document.addEventListener('paste', e => {
  e.preventDefault(); e.stopImmediatePropagation();
  const text = e.clipboardData?.getData('text/plain');
  if (enabled && text) post({kind:'pasteText',text});
}, true);
new ResizeObserver(() => requestAnimationFrame(() => fit.fit())).observe(document.body);
bridge.addEventListener('message', ({data}: {data:any}) => {
  switch (data.kind) {
    case 'language': applyLanguage(data.value); break;
    case 'write': term.write(data.data, () => post({kind:'consumed',ticket:data.ticket})); break;
    case 'enabled': enabled = !!data.value; term.options.disableStdin = !enabled; break;
    case 'showMenu':
      copyButton.disabled = !selectedText; pasteButton.disabled = !enabled;
      menu.hidden = false;
      menu.style.left = Math.max(0, Math.min(menuX, innerWidth - menu.offsetWidth)) + 'px';
      menu.style.top = Math.max(0, Math.min(menuY, innerHeight - menu.offsetHeight)) + 'px';
      (copyButton.disabled ? pasteButton : copyButton).focus(); break;
    case 'paste': if (enabled) term.paste(data.text); break;
    case 'copied': term.clearSelection(); term.focus(); break;
    case 'font': term.options.fontSize = data.size; fit.fit(); term.focus(); break;
    case 'windows': term.options.windowsPty = data.value ? {backend:'conpty',buildNumber:22000} : {}; break;
    case 'reset': term.reset(); break;
    case 'focus': fit.fit(); term.focus(); break;
    case 'snapshot': post({kind:'snapshot',ticket:data.ticket,text:Array.from({length:term.buffer.active.length},(_,i)=>term.buffer.active.getLine(i)?.translateToString(true)??'').join('\n')}); break;
  }
});
fit.fit(); term.options.disableStdin = true; post({kind:'ready',cols:term.cols,rows:term.rows});
