// 仅当页面自身的 CSP 挡住了内容脚本访问本机服务时才会用到：
// 由后台 service worker 代取指令，再转发给内容脚本。
const BASE = 'http://127.0.0.1:17777';

function sleep(ms) { return new Promise(r => setTimeout(r, ms)); }

async function pollOnce(site) {
  try {
    const r = await fetch(BASE + '/next?site=' + encodeURIComponent(site || 'any') + '&t=' + Date.now(), { cache: 'no-store' });
    if (r.status === 200) {
      const j = await r.json();
      return { cmd: (j && j.cmd) || null, ok: true };
    }
    return { cmd: null, ok: true };      // 204 等：exe 在，只是暂时没有指令
  } catch (e) {
    return { cmd: null, ok: false };     // 连不上：exe 没开
  }
}

chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  if (!msg || msg.type !== 'poll') return;
  const site = msg.site || 'any';
  (async () => {
    // 一次回复窗口约 60 秒，维持 service worker 存活。
    // exe 在时 /next 本身就挂 25 秒；exe 不在时指数退避重试（500ms → 8s），
    // 不再像旧版那样 40 连发空转。
    const started = Date.now();
    let backoff = 500;
    let ok = true;
    while (Date.now() - started < 60000) {
      const res = await pollOnce(site);
      ok = res.ok;
      if (res.cmd) { reply({ cmd: res.cmd, on: true }); return; }
      if (res.ok) { backoff = 500; continue; }   // 长轮询返回空：接着轮
      await sleep(backoff);
      backoff = Math.min(8000, backoff * 2);
    }
    reply({ cmd: null, on: ok });                 // on = exe 是否在线，内容脚本据此决定要不要干预倍速
  })();
  return true;                              // 异步回复
});
