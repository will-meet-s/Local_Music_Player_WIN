# 网页传歌的自动测试（MPC-750）

用真的浏览器打开网页，连接真的宿主进程（`tests/MusicShare.TestHost`）。用例名里的编号对应测试用例 v1.8。

```
dotnet build tests/MusicShare.TestHost -c Release
cd tests/browser
npm ci
npm test                                        # 全部，约 7 分钟
npm test -- --test-name-pattern=TC-750-200      # 只跑一条
```

| 环境变量 | 作用 |
|---|---|
| `WMP_BROWSER` | `chrome` 或 `msedge`，用本机安装的正式版。不设时用 Playwright 的 Chromium，先执行 `npx playwright-core install chromium` |
| `WMP_FULL` | 设为 1 时，030 按用例保持 5 分钟（平时 1 分钟）。正式执行时要设 |
| `WMP_TEST_TEMP` | 测试文件放在哪里，默认 `tests/browser/.tmp`。要有约 15 GB，不要放在内存盘上 |

- 夸克的网页行为靠改写浏览器标识得到，下载程序由 `lib/phone.js` 扮演，**不能代替真机**。
- 断网、限速、丢回应由 `lib/relay.js` 完成。它是浏览器的代理，网址和 `Host` 仍是软件显示的地址。
- 直接存入本地文件夹的用例还没有写，等功能做完。
