// 网页和电脑之间的转发程序。作为浏览器的代理使用（HTTP CONNECT），所以网址和 Host 仍是软件显示的地址。
// 内容是加密的，这里只看得到字节数：一个连接连续发出超过 64 KB 而对方没有回应，就是在上传文件
import http from 'node:http';
import net from 'node:net';
import { sleep } from './wait.js';
import { later } from './cleanup.js';

const uploadStart = 64 * 1024;

export async function startRelay(t) {
  const connections = new Set();
  const relay = {
    // 上传限速，字节/秒。其他请求不限
    uploadRate: null,
    // 直接存入的下载限速，字节/秒：一个连接连续收到超过 64 KB 时才限
    downloadRate: null,
    // 上传的内容马上全部收下，再按 uploadRate 转给电脑。浏览器会先报告发完
    uploadBuffered: false,
    // 不再转发任何数据，也不断开；新的连接接受了但没有回应
    frozen: false,
    offline: false,
    // 扣下上传请求的回应（电脑已经处理完了）。收到时执行一次，执行完再转发
    onUploadReply: null,
    // 上传时只转给电脑这么多字节，其余收下丢掉
    uploadForwardLimit: null,
    // 设为数组后记录双向的全部字节
    record: null,

    // 只断开现在的连接，马上可以重新连
    drop() {
      for (const c of connections) c.close();
    },
    // 断网：断开全部连接，新的连不上
    cut() {
      relay.offline = true;
      relay.drop();
    },
    // 恢复网络，回到正常转发。冻结过的旧连接已经丢了数据，一律断开
    restore() {
      Object.assign(relay, { onUploadReply: null, uploadForwardLimit: null, uploadRate: null, uploadBuffered: false,
        downloadRate: null });
      if (relay.frozen) relay.drop();
      relay.frozen = false;
      relay.offline = false;
    },
  };

  const server = http.createServer((request, response) => response.writeHead(400).end());
  server.on('connection', (socket) => {
    socket.on('error', () => {});
    if (relay.offline) socket.destroy();
  });
  server.on('connect', (request, client, head) => {
    const [host, port] = request.url.split(':');
    const target = net.connect({ host, port: Number(port), noDelay: true });
    const connection = {
      burst: 0,
      close() {
        client.destroy();
        target.destroy();
      },
    };
    connections.add(connection);
    for (const socket of [client, target]) {
      socket.on('error', () => connection.close());
      socket.on('close', () => {
        connections.delete(connection);
        connection.close();
      });
    }
    if (relay.frozen) return;
    target.once('connect', () => {
      if (relay.frozen) return;
      client.write('HTTP/1.1 200 Connection Established\r\n\r\n');
      if (head.length) client.unshift(head);
      up(client, target, connection);
      down(target, client, connection);
    });
  });

  async function write(socket, chunk) {
    if (!socket.destroyed && !socket.write(chunk)) {
      await new Promise((resolve) => {
        const done = () => {
          socket.off('drain', done).off('close', done);
          resolve();
        };
        socket.on('drain', done).on('close', done);
      });
    }
  }

  // 读一块转一块，不在这里积压（uploadBuffered 除外）
  async function up(client, target, connection) {
    let due = 0;
    // 收下了还没转出去的：块数，和最后一块
    let held = 0;
    let last = Promise.resolve();
    async function slowly(chunk) {
      if (relay.uploadRate) {
        // Windows 的定时器一次至少睡 15 毫秒左右，睡过头的补回来，最多补 200 毫秒
        due = Math.max(due, Date.now() - 200) + (chunk.length / relay.uploadRate) * 1000;
        const wait = due - Date.now();
        if (wait >= 2) await sleep(wait);
      }
      if (!relay.frozen) await write(target, chunk);
    }
    try {
      for await (const chunk of client) {
        connection.burst += chunk.length;
        relay.record?.push(chunk);
        if (relay.frozen) continue;
        const uploading = connection.burst > uploadStart;
        if (uploading && relay.uploadForwardLimit !== null && connection.burst > relay.uploadForwardLimit) continue;
        if (held > 0 || (uploading && relay.uploadBuffered)) {
          held++;
          last = last.then(async () => {
            // 浏览器取消时会断开，收下的就不再转了
            if (!target.destroyed) await slowly(chunk);
            held--;
          });
        } else if (uploading) {
          await slowly(chunk);
        } else {
          await write(target, chunk);
        }
      }
    } catch {
      // 连接断了
    }
    connection.close();
  }

  async function down(target, client, connection) {
    let due = 0;
    let received = 0;
    try {
      for await (const chunk of target) {
        // 发过新的请求，重新数
        received = connection.burst > 0 ? chunk.length : received + chunk.length;
        relay.record?.push(chunk);
        if (relay.frozen) continue;
        if (connection.burst > uploadStart && relay.onUploadReply) {
          const handle = relay.onUploadReply;
          relay.onUploadReply = null;
          await handle();
          if (relay.frozen || relay.offline) continue;
        }
        connection.burst = 0;
        if (relay.downloadRate && received > uploadStart) {
          due = Math.max(due, Date.now() - 200) + (chunk.length / relay.downloadRate) * 1000;
          const wait = due - Date.now();
          if (wait >= 2) await sleep(wait);
          if (relay.frozen) continue;
        }
        await write(client, chunk);
      }
    } catch {
      // 连接断了
    }
    connection.close();
  }

  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  later(t, () => {
    for (const c of connections) c.close();
    server.close();
    server.closeAllConnections();
  });
  relay.proxy = { server: `http://127.0.0.1:${server.address().port}`, bypass: '<-loopback>' };
  return relay;
}
