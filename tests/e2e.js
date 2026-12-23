'use strict';
// Проверка на настоящей Windows (GitHub Actions, от администратора): node tests/e2e.js <ShturvalAgent.exe>
// Ставит службу и разговаривает с ней тем же клиентом, что и сервер ИнфраПульта (tests/shturval.js — его копия).
const { execFileSync } = require('child_process');
const assert = require('assert');
const crypto = require('crypto');
const fs = require('fs');
const path = require('path');
const { connect, AuthError } = require('./shturval');

const REQ = 40, REP = 41, CHUNK = 42, PORT = 5651, PASS = 'e2e-Пароль-1';
const sleep = ms => new Promise(r => setTimeout(r, ms));
const sha = b => crypto.createHash('sha256').update(b).digest('hex');

async function open(password = PASS) {
  const ch = await connect('127.0.0.1', PORT, password);
  const wait = new Map(); let n = 0, chunk = null;
  ch.onMessage = (t, p) => { if (t !== REP) return; const j = JSON.parse(p); if (j.chunk) return chunk(j); if (j.event) return ch.onEvent?.(j); const w = wait.get(j.id); wait.delete(j.id); j.ok ? w.res(j.data) : w.rej(new Error(j.error)); };
  ch.onClose = () => { for (const w of wait.values()) w.rej(new Error('закрыто')); };
  ch.req = (cmd, args = {}) => new Promise((res, rej) => { const id = ++n; wait.set(id, { res, rej }); ch.send(REQ, Buffer.from(JSON.stringify({ id, cmd, ...args }))); });
  ch.put = async (kind, name, buf, sum = sha(buf), extra = {}) => {
    await ch.req('begin', { kind, name, size: buf.length });
    for (let i = 0; i < buf.length; i += 262144) { const p = new Promise(r => (chunk = r)); ch.send(CHUNK, buf.subarray(i, i + 262144)); const a = await p; assert(a.ok, a.error); }
    return ch.req('end', { sha256: sum, ...extra });
  };
  return ch;
}
async function retry(fn, sec) { for (let i = 0; ; i++) try { return await fn(); } catch (e) { if (i >= sec) throw e; await sleep(1000); } }

(async () => {
  const exe = path.resolve(process.argv[2]);
  // след старого агента мониторинга — новая служба должна его увидеть и убрать
  execFileSync('schtasks', ['/Create', '/TN', 'InfraPultAgent', '/TR', 'cmd /c rem', '/SC', 'ONSTART', '/RU', 'SYSTEM', '/F']);
  execFileSync(exe, ['install', '--password', PASS, '--allow', '127.0.0.1'], { stdio: 'inherit' });

  let ch = await retry(open, 40);
  const info = await ch.req('info'); console.log('info', info);
  assert.strictEqual(info.sha256, sha(fs.readFileSync(exe))); assert.strictEqual(info.oldAgent, true);
  await ch.req('removeOldAgent'); assert.strictEqual((await ch.req('info')).oldAgent, false);

  await ch.req('report'); await sleep(1500);
  const r = await ch.req('report'); console.log('report', JSON.stringify(r, null, 1));
  assert(r.hostname && r.os && r.cpuName && r.ramTotalGB > 0 && r.volumes.length && r.ips.length);
  assert(r.cpu >= 0 && r.cpu <= 100 && r.ram > 0 && r.uptimeSec > 0);

  const inv = await ch.req('inventory'); console.log('inventory', JSON.stringify({ ...inv, software: inv.software.slice(0, 5) }, null, 1), inv.software.length);
  assert(inv.software.length > 3 && inv.cpus.length);

  await ch.req('power', { action: 'cancel' });
  await assert.rejects(ch.req('power', { action: 'format' }), /неизвестная/);
  await ch.req('power', { action: 'shutdown', delaySec: 3000, message: 'Проверка "кавычек" и кириллицы' });
  await ch.req('power', { action: 'cancel' });

  // готовые действия
  const svc = await ch.req('services'); assert(svc.some(s => s.name === 'Spooler') && svc.length > 50);
  console.log((await ch.req('restartService', { name: 'Themes' })).text);
  await assert.rejects(ch.req('restartService', { name: 'нет-такой' }), /нет такой/);
  await assert.rejects(ch.req('restartService', { name: 'ShturvalAgent' }), /сам себя/);
  // учёт печати: включаем журнал, печатаем в файл, ждём страницу; повторное чтение ничего не добавляет
  const p0 = await ch.req('prints', { since: 0 });
  require('child_process').execFileSync('powershell', ['-NoProfile', '-Command', `$ErrorActionPreference='Stop'; Add-PrinterDriver -Name 'Generic / Text Only'; Add-PrinterPort -Name 'C:\\e2e-print.prn'; Add-Printer -Name 'E2E' -DriverName 'Generic / Text Only' -PortName 'C:\\e2e-print.prn'; 'test' | Out-Printer -Name 'E2E'`], { stdio: 'inherit' });
  let p1; for (let i = 0; i < 30; i++) { p1 = await ch.req('prints', { since: p0.last }); if (p1.rows.length) break; await new Promise(r => setTimeout(r, 1000)); }
  console.log('печать:', JSON.stringify(p1));
  if (!(p1.rows[0]?.printer === 'E2E' && p1.rows[0].pages >= 1)) throw new Error('страницы не посчитаны');
  if ((await ch.req('prints', { since: p1.last })).rows.length) throw new Error('страницы посчитаны дважды');
  console.log((await ch.req('clearPrint')).text, '|', (await ch.req('cleanTemp')).text);

  // заявка «Нужна помощь»: ярлык есть, событие приходит сразу, снимок приложен
  assert(fs.existsSync(path.join(process.env.PUBLIC, 'Desktop', 'Нужна помощь.lnk')), 'ярлык');
  assert.strictEqual(await ch.req('help'), null);
  const event = new Promise(r => (ch.onEvent = r));
  execFileSync(path.join(process.env.ProgramFiles, 'Shturval Agent', 'ShturvalAgent.exe'), ['callhelp', '--text', 'Не печатает "принтер"'], { stdio: 'inherit', timeout: 60000 });
  assert.strictEqual((await event).event, 'help');
  const h = await ch.req('help'); console.log('help', { ...h, shot: h.shot.length });
  assert.strictEqual(h.text, 'Не печатает "принтер"'); assert(h.user);
  await ch.req('helpDone', { ticket: h.id }); assert.strictEqual(await ch.req('help'), null);

  // подготовка: проверка полей, программа, новое имя (вступит в силу после перезагрузки)
  await assert.rejects(ch.req('prepare', { name: 'плохое имя' }), /имя компьютера/);
  await assert.rejects(ch.req('prepare', { printers: ['принтер'] }), /принтер указывается/);
  await assert.rejects(ch.req('prepare', { domain: 'нет.домена.test', user: 'u', password: 'p' }), /ввод в домен/);
  const exeOk = fs.readFileSync(path.join(process.env.SystemRoot, 'System32', 'cmd.exe'));
  assert.strictEqual((await ch.put('program', 'cmd.exe', exeOk, sha(exeOk), { args: '/c exit 0' })).code, 0);
  assert.strictEqual((await ch.put('program', 'cmd.exe', exeOk, sha(exeOk), { args: '/c exit 3010' })).reboot, true);
  await assert.rejects(ch.put('program', 'cmd.exe', exeOk, sha(exeOk), { args: '/c exit 5' }), /код 5/);
  await assert.rejects(ch.put('program', 'a.bat', exeOk), /\.exe или \.msi/);
  const prep = await ch.req('prepare', { name: 'E2E-NEW' }); console.log(prep); assert(prep.reboot);

  const data = crypto.randomBytes(700000);
  const f1 = await ch.put('file', '..\\..\\Отчёт: 1.txt', data), f2 = await ch.put('file', '..\\..\\Отчёт: 1.txt', data);
  console.log(f1, f2);
  assert.strictEqual(f1.name, 'Отчёт_ 1.txt'); assert.strictEqual(f2.name, 'Отчёт_ 1 (2).txt');
  assert(fs.readFileSync(f1.path).equals(data));
  await assert.rejects(ch.put('file', 'bad.txt', data, '00'), /сумма/); assert(!fs.existsSync(path.join(path.dirname(f1.path), 'bad.txt')));
  ch.close();

  await assert.rejects(open('неверный-пароль'), AuthError);

  // обновление: тот же exe с лишним байтом в конце — другая контрольная сумма, но рабочий файл
  const next = Buffer.concat([fs.readFileSync(exe), Buffer.from([0])]);
  ch = await open(); await ch.put('update', 'ShturvalAgent.exe', next); ch.close();
  await retry(async () => { const c = await open(); const i = await c.req('info'); c.close(); assert.strictEqual(i.sha256, sha(next)); }, 90);
  console.log('обновление прошло');

  execFileSync(exe, ['uninstall'], { stdio: 'inherit' });
  process.exit(0);
})().catch(e => { console.error(e); process.exit(1); });
