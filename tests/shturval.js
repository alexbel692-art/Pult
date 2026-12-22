'use strict';
/**
 * Клиент протокола «Штурвала» (github.com/alexbel692-art/Pult) — то же, что делает консоль Shturval.exe.
 * Рукопожатие: агент шлёт SHTV1 + соль + nonce, мы доказываем знание пароля HMAC-ом от ключа PBKDF2,
 * агент отвечает своим HMAC. Дальше AES-256-GCM, ключи по направлениям через HKDF, nonce — счётчик.
 */
const net = require('net');
const crypto = require('crypto');

const MAGIC = Buffer.from('SHTV1');
const SALT = 16, NONCE = 16, MAC = 32, TAG = 16, ITER = 200000, MAX_MSG = 64 * 1024 * 1024;
const MSG = { Frame: 1, Notice: 2, FrameRequest: 10, MouseMove: 11, MouseButton: 12, MouseWheel: 13, Key: 14, CtrlAltDel: 15, TypeText: 16, Clipboard: 17 };

const hmac = (key, label, sn, cn) => crypto.createHmac('sha256', key).update(Buffer.concat([Buffer.from(label), sn, cn])).digest();
const hkdf = (key, salt, info) => Buffer.from(crypto.hkdfSync('sha256', key, salt, Buffer.from(info), 32));
const nonce = n => { const b = Buffer.alloc(12); b.writeBigUInt64LE(BigInt(n)); return b; };
// ключ из пароля считается долго (200 000 итераций) — запоминаем по соли агента
const keyCache = new Map();
function deriveKey(password, salt) {
  const id = crypto.createHash('sha256').update(password).update(salt).digest('hex');
  if (keyCache.has(id)) return Promise.resolve(keyCache.get(id));
  return new Promise((res, rej) => crypto.pbkdf2(Buffer.from(password, 'utf8'), salt, ITER, 32, 'sha256', (e, k) => {
    if (e) return rej(e);
    if (keyCache.size > 200) keyCache.clear();
    keyCache.set(id, k); res(k);
  }));
}

/** Читатель потока: ждёт ровно n байт. */
function reader(sock) {
  let buf = Buffer.alloc(0), wait = null, err = null;
  const kick = () => { if (wait && buf.length >= wait.n) { const w = wait; wait = null; const out = buf.subarray(0, w.n); buf = buf.subarray(w.n); w.res(out); } };
  sock.on('data', d => { buf = buf.length ? Buffer.concat([buf, d]) : d; kick(); });
  const fail = e => { err = e; if (wait) { const w = wait; wait = null; w.rej(e); } };
  sock.on('error', fail);
  sock.on('close', () => fail(new Error('соединение закрыто')));
  return n => new Promise((res, rej) => { if (err) return rej(err); wait = { n, res, rej }; kick(); });
}

class AuthError extends Error {}

/**
 * Подключиться к агенту. Возвращает { send(type, payload), close(), onMessage, onClose }.
 * onMessage(type, payload) вызывается на каждое сообщение агента.
 */
async function connect(host, port, password, { timeoutMs = 15000 } = {}) {
  const sock = net.connect({ host, port });
  sock.setNoDelay(true);
  const read = reader(sock);
  const timer = setTimeout(() => sock.destroy(new Error('Компьютер не отвечает')), timeoutMs);
  try {
    await new Promise((res, rej) => { sock.once('connect', res); sock.once('error', rej); });
    const hello = await read(MAGIC.length + SALT + NONCE);
    if (!hello.subarray(0, MAGIC.length).equals(MAGIC)) throw new Error('На этом порту не агент «Штурвал»');
    const salt = hello.subarray(MAGIC.length, MAGIC.length + SALT);
    const sn = hello.subarray(MAGIC.length + SALT);
    const key = await deriveKey(password, salt);
    const cn = crypto.randomBytes(NONCE);
    sock.write(Buffer.concat([cn, hmac(key, 'client', sn, cn)]));
    const status = await read(1);
    if (status[0] !== 1) throw new AuthError('Неверный пароль Штурвала');
    const proof = await read(MAC);
    if (!crypto.timingSafeEqual(proof, hmac(key, 'server', sn, cn))) throw new AuthError('Агент не подтвердил пароль — возможна подмена');
    clearTimeout(timer);

    const ks = Buffer.concat([sn, cn]);
    const sendKey = hkdf(key, ks, 'shturval c2s'), recvKey = hkdf(key, ks, 'shturval s2c');
    let sendN = 0, recvN = 0, closed = false;
    const ch = {
      onMessage: () => {}, onClose: () => {},
      send(type, payload = Buffer.alloc(0)) {
        if (closed) return;
        const plain = Buffer.concat([Buffer.from([type]), payload]);
        const c = crypto.createCipheriv('aes-256-gcm', sendKey, nonce(sendN++), { authTagLength: TAG });
        const body = Buffer.concat([c.update(plain), c.final(), c.getAuthTag()]);
        const len = Buffer.alloc(4); len.writeInt32LE(body.length);
        sock.write(Buffer.concat([len, body]));
      },
      close() { if (!closed) { closed = true; sock.destroy(); } },
    };
    (async () => {
      let why = null;
      try {
        for (;;) {
          const len = (await read(4)).readInt32LE(0);
          if (len < 1 + TAG || len > MAX_MSG) throw new Error('некорректный пакет');
          const body = await read(len);
          const d = crypto.createDecipheriv('aes-256-gcm', recvKey, nonce(recvN++), { authTagLength: TAG });
          d.setAuthTag(body.subarray(len - TAG));
          const plain = Buffer.concat([d.update(body.subarray(0, len - TAG)), d.final()]);
          ch.onMessage(plain[0], plain.subarray(1));
        }
      } catch (e) { why = e; }
      closed = true; sock.destroy();
      ch.onClose(why);
    })();
    return ch;
  } catch (e) {
    clearTimeout(timer); sock.destroy();
    throw e;
  }
}

module.exports = { connect, MSG, AuthError, deriveKey, _hmac: hmac, _hkdf: hkdf, _nonce: nonce, MAGIC };
