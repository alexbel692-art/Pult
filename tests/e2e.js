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
  ch.onMessage = (t, p) => { if (t !== REP) return; const j = JSON.parse(p); if (j.chunk) return chunk(j); const w = wait.get(j.id); wait.delete(j.id); j.ok ? w.res(j.data) : w.rej(new Error(j.error)); };
  ch.onClose = () => { for (const w of wait.values()) w.rej(new Error('закрыто')); };
  ch.req = (cmd, args = {}) => new Promise((res, rej) => { const id = ++n; wait.set(id, { res, rej }); ch.send(REQ, Buffer.from(JSON.stringify({ id, cmd, ...args }))); });
  ch.put = async (kind, name, buf, sum = sha(buf)) => {
    await ch.req('begin', { kind, name, size: buf.length });
    for (let i = 0; i < buf.length; i += 262144) { const p = new Promise(r => (chunk = r)); ch.send(CHUNK, buf.subarray(i, i + 262144)); const a = await p; assert(a.ok, a.error); }
    return ch.req('end', { sha256: sum });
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
