// 几个测试文件同时跑。多数时间在等 60 秒之类的时限，不占 CPU；太多会让传输变慢、误判超时。
// 同时开着的宿主程序不能超过 10 个（软件只试 10 个固定端口）：4 个文件，其中 slow 同时跑 4 条、download 3 条。
// GitHub 的构建机慢，文件和用例都只同时跑 2 个。
// 时限对整个文件也有效：download.test.js 在构建机上要 7 分钟以上，超过了会整个中止，后面的用例就没有跑
import { spawnSync } from 'node:child_process';
import { readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const folder = fileURLToPath(new URL('.', import.meta.url));
const files = readdirSync(folder).filter((name) => name.endsWith('.test.js'));
const reporters = ['--test-reporter=spec', '--test-reporter-destination=stdout'];
if (process.env.GITHUB_ACTIONS) reporters.push('--test-reporter=./annotations.js', '--test-reporter-destination=stdout');

// load.test.js 读写磁盘多，单独跑
const stages = [files.filter((name) => name !== 'load.test.js'), ['load.test.js']];
let failed = false;
for (const stage of stages) {
  const { status } = spawnSync(process.execPath,
    ['--test', `--test-concurrency=${process.env.CI ? 2 : 4}`, '--test-timeout=1500000', ...reporters, ...process.argv.slice(2), ...stage],
    { cwd: folder, stdio: 'inherit' });
  if (status !== 0) failed = true;
}
process.exit(failed ? 1 : 0);
