// Windows: build SerialMonitor.Cli in Release, then run
// node scripts/test_codex_plugin.mjs [path-to-codex.exe]
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import {
  copyFileSync, cpSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, writeFileSync,
} from 'node:fs';
import { basename, dirname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';

const repo = realpathSync(new URL('../', import.meta.url));
const artifacts = join(repo, 'artifacts');
const cliBuild = join(repo, 'SerialMonitor.Cli/bin/Release/net8.0');
const codex = process.argv[2] ? resolve(process.argv[2]) : 'codex.exe';
const pluginId = 'serial-monitor@serial-monitor-tools';
mkdirSync(artifacts, { recursive: true });
assert.equal(realpathSync(artifacts), artifacts);
const scratch = mkdtempSync(join(artifacts, 'codex-plugin-'));
const home = join(scratch, 'home');
const cwd = join(scratch, 'workspace');
const marketplace = join(scratch, 'marketplace');
const tools = join(scratch, 'tools');

// Pass only the Windows runtime environment. Never inherit client credentials,
// the developer's plugin registrations, or a SERIAL_MONITOR_CLI override.
const env = {
  CODEX_HOME: home,
  LOCALAPPDATA: join(scratch, 'local'),
  CODEX_SQLITE_HOME: join(scratch, 'sqlite'),
  // The host also tries to refresh its public catalog via Git and HTTP.
  GIT_ALLOW_PROTOCOL: 'file',
  HTTP_PROXY: 'http://127.0.0.1:1',
  HTTPS_PROXY: 'http://127.0.0.1:1',
};
for (const key of ['PATH', 'PATHEXT', 'SystemRoot', 'WINDIR', 'ComSpec', 'ProgramFiles',
  'ProgramData', 'USERPROFILE', 'APPDATA', 'TEMP', 'TMP', 'DOTNET_ROOT']) {
  if (process.env[key]) env[key] = process.env[key];
}
const options = { cwd, env, windowsHide: true, timeout: 60_000 };

function prepareFixture() {
  // Keep project configuration discovery inside this test directory.
  mkdirSync(join(cwd, '.git'), { recursive: true });
  for (const directory of [home, env.LOCALAPPDATA, env.CODEX_SQLITE_HOME, tools]) mkdirSync(directory);
  // Avoid the default provider's WebSocket warmup. We never submit a turn.
  writeFileSync(join(home, 'config.toml'), [
    'cli_auth_credentials_store = "file"',
    'model_provider = "offline"',
    '[model_providers.offline]',
    'name = "Offline test"',
    'base_url = "http://127.0.0.1:1/v1"',
    'wire_api = "responses"',
    '[analytics]',
    'enabled = false',
    '',
  ].join('\n'));
  const index = '.agents/plugins/marketplace.json';
  cpSync(join(repo, index), join(marketplace, index));
  cpSync(join(repo, 'plugins/serial-monitor'), join(marketplace, 'plugins/serial-monitor'), {
    recursive: true,
    filter: path => !['serial-monitor.local.json', '.serial-monitor-skill.json'].includes(basename(path).toLowerCase()),
  });
  // Codex filters the MCP environment. Place tools beside CODEX_HOME so
  // the cached plugin finds this build before other local installations.
  for (const file of readdirSync(cliBuild, { withFileTypes: true })) {
    if (file.isFile()) copyFileSync(join(cliBuild, file.name), join(tools, file.name));
  }
}

function run(executable, ...args) {
  return execFileSync(executable, args, { ...options, encoding: 'utf8' }).trim();
}

async function checkHost(expected) {
  const host = spawn(codex, ['app-server', '--listen', 'stdio://'], options);
  const closed = new Promise(resolve => host.once('close', resolve));
  const replies = createInterface({ input: host.stdout })[Symbol.asyncIterator]();
  let diagnostics = '';
  host.stderr.setEncoding('utf8').on('data', text => { diagnostics = (diagnostics + text).slice(-4000); });
  host.on('error', error => { diagnostics = error.message; });
  host.stdin.on('error', error => { diagnostics = error.message; });
  const send = message => host.stdin.write(JSON.stringify(message) + '\n');
  let id = 0;
  async function request(method, params) {
    send({ id: ++id, method, params });
    while (true) {
      const { value, done } = await replies.next();
      assert.ok(!done, 'Codex stopped while waiting for ' + method);
      const response = JSON.parse(value);
      if (response.id === undefined) continue; // asynchronous notifications
      assert.equal(response.id, id);
      if (response.error) throw new Error(method + ' failed: ' + JSON.stringify(response.error));
      return response.result;
    }
  }

  let code;
  try {
    const init = await request('initialize', {
      clientInfo: { name: 'serial_monitor_ci', version: '1.0' }, capabilities: { experimentalApi: true },
    });
    assert.equal(init.codexHome, home);
    send({ method: 'initialized' });
    const { thread } = await request('thread/start', {
      cwd, ephemeral: true, sandbox: 'read-only', approvalPolicy: 'never',
    });
    const { data } = await request('skills/list', { cwds: [cwd] });
    assert.ok(data[0].skills.some(s => s.enabled && s.pluginId === pluginId &&
      s.name === 'serial-monitor:serial-monitor-control'), 'Codex did not load the plugin skill');
    const threadId = thread.id;
    // Startup can still be in progress when thread/start returns.
    const deadline = Date.now() + 30_000;
    let server;
    do {
      if (server) await delay(250);
      const status = await request('mcpServerStatus/list', { threadId, detail: 'toolsAndAuthOnly' });
      server = status.data.find(s => s.name === 'serial-monitor' && s.pluginId === pluginId);
    } while (server?.runtimeStatus === 'starting' && Date.now() < deadline);
    assert.equal(server?.runtimeStatus, 'connected', 'Codex did not connect to the plugin MCP server');
    assert.equal(server.serverInfo.version, expected.cliVersion);
    assert.deepEqual(Object.keys(server.tools).sort(), expected.tools.map(t => t.name).sort());

    async function call(tool) {
      const result = await request('mcpServer/tool/call', { threadId, server: server.name, tool, arguments: {} });
      assert.equal(result.isError, false, tool);
      assert.equal(result.structuredContent?.success, true, tool);
      return result.structuredContent.data;
    }
    assert.deepEqual(await call('serial_get_capabilities'), expected);
    const doctor = await call('serial_doctor');
    assert.equal(doctor.pluginVersion, doctor.skillVersion);
    assert.equal(doctor.resolution, 'adjacent');
    assert.equal(doctor.cliPath.toLowerCase(), join(tools, 'serialctl.exe').toLowerCase());
    assert.ok(Array.isArray((await call('serial_list_instances')).instances));
  } catch (error) {
    console.error(diagnostics);
    throw error;
  } finally {
    host.stdin.end();
    code = await closed;
  }
  assert.equal(code, 0, 'Codex failed to shut down cleanly: ' + diagnostics);
}

try {
  prepareFixture();
  const description = JSON.parse(run(join(tools, 'serialctl.exe'), 'describe', '--json'));
  assert.equal(description.success, true);
  const { pluginVersion } = JSON.parse(readFileSync(join(marketplace, 'plugins/serial-monitor/compatibility.json')));
  console.log(run(codex, '--version'));
  run(codex, 'plugin', 'marketplace', 'add', marketplace);
  run(codex, 'plugin', 'add', pluginId);
  const { installed } = JSON.parse(run(codex, 'plugin', 'list', '--marketplace', 'serial-monitor-tools', '--json'));
  const plugin = installed.find(p => p.pluginId === pluginId);
  assert.ok(plugin?.enabled && plugin.installed, 'Codex did not enable the local plugin');
  assert.equal(plugin.version, pluginVersion);
  await checkHost(description.data);
  console.log('Codex loaded plugin %s and skill, CLI %s, %d tools. Capabilities and instance listing passed.',
    pluginVersion, description.data.cliVersion, description.data.tools.length);
} finally {
  assert.equal(dirname(realpathSync(scratch)), artifacts);
  rmSync(scratch, { recursive: true, maxRetries: 5 });
}
