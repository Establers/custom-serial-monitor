// On Windows build SerialMonitor.Cli in Release first. On either host run
// node scripts/test_codex_plugin.mjs [path-to-codex.exe]
import assert from 'node:assert/strict';
import { execFile, execFileSync, spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { promisify } from 'node:util';
import {
  copyFileSync, cpSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, writeFileSync,
} from 'node:fs';
import { basename, dirname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { waitForPluginServer } from './codex_plugin_status.mjs';

const repo = realpathSync(new URL('../', import.meta.url));
const artifacts = join(repo, 'artifacts');
const cliBuild = join(repo, 'SerialMonitor.Cli/bin/Release/net11.0');
const linux = process.platform === 'linux';
const codex = process.argv[2] ? resolve(process.argv[2]) : (linux ? 'codex' : 'codex.exe');
const pluginId = 'serial-monitor@serial-monitor-tools';
mkdirSync(artifacts, { recursive: true });
assert.equal(realpathSync(artifacts), artifacts);
const scratch = mkdtempSync(join(artifacts, 'codex-plugin-'));
const home = join(scratch, 'home');
const cwd = join(scratch, 'workspace');
const marketplace = join(scratch, 'marketplace');
const tools = join(scratch, 'tools');

// Pass only the host runtime environment. Never inherit client credentials,
// the developer's plugin registrations, or a SERIAL_MONITOR_CLI override.
const env = {
  ...(linux ? { HOME: home } : {}),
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
  // Only the local prompt test overrides this unreachable URL.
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
  cpSync(join(repo, 'plugins'), join(marketplace, 'plugins'), {
    recursive: true,
    filter: path => !['serial-monitor.local.json', '.serial-monitor-skill.json'].includes(basename(path).toLowerCase()),
  });
  // Codex filters the MCP environment. Place tools beside CODEX_HOME so
  // the cached plugin finds this build before other local installations.
  if (linux) return;
  for (const file of readdirSync(cliBuild, { withFileTypes: true })) {
    if (file.isFile()) copyFileSync(join(cliBuild, file.name), join(tools, file.name));
  }
}

function run(executable, ...args) {
  return execFileSync(executable, args, { ...options, encoding: 'utf8' }).trim();
}

// The app server can list a tool even when Codex omits it from the model's
// request. Inspect that request on loopback. No real model or device is used.
async function checkAgentPrompt(expected, plugin, skillName) {
  let observed;
  const receiver = createServer(async (req, res) => {
    if (req.method !== 'POST' || req.url !== '/v1/responses') {
      res.writeHead(404).end();
      return;
    }
    try {
      const chunks = [];
      let size = 0;
      for await (const chunk of req) {
        if ((size += chunk.length) > 4 * 1024 * 1024) throw Error('Unexpectedly large test request');
        chunks.push(chunk);
      }
      observed = JSON.parse(Buffer.concat(chunks));
      // A single final answer ends the test without asking Codex to run a tool.
      const response = { id: 'resp_local', object: 'response', model: observed.model, output: [] };
      const item = { id: 'msg_local', type: 'message', role: 'assistant', status: 'completed',
        content: [{ type: 'output_text', text: 'Done.', annotations: [] }] };
      res.writeHead(200, { 'Content-Type': 'text/event-stream' });
      let seq = 0;
      function emit(type, payload) {
        res.write('event: ' + type + '\ndata: ' + JSON.stringify({ type, sequence_number: ++seq, ...payload }) + '\n\n');
      }
      emit('response.created', { response: { ...response, status: 'in_progress' } });
      emit('response.output_item.added', { output_index: 0, item: { ...item, status: 'in_progress', content: [] } });
      emit('response.output_text.delta', { item_id: item.id, output_index: 0, content_index: 0, delta: 'Done.' });
      emit('response.output_item.done', { output_index: 0, item });
      emit('response.completed', { response: { ...response, status: 'completed', output: [item] } });
      res.end();
    } catch {
      res.writeHead(400).end();
    }
  });
  await new Promise((resolve, reject) => receiver.once('error', reject).listen(0, '127.0.0.1', resolve));
  try {
    // The offline provider's fallback model exposes ordinary function schemas.
    const url = 'http://127.0.0.1:' + receiver.address().port + '/v1';
    const runClient = promisify(execFile)(codex, [
      'exec', '--skip-git-repo-check', '--ephemeral', '--sandbox', 'read-only', '--json',
      '-c', 'model_providers.offline.base_url="' + url + '"', '-m', 'serial-monitor-fixture',
      `Use $${plugin}:${skillName}. List supported features without device access.`,
    ], { ...options, env: { ...env, NO_PROXY: '127.0.0.1,localhost' } });
    runClient.child.stdin.end();
    const { stdout, stderr } = await runClient;
    assert.ok(observed, 'No request reached the local fixture');
    const namespace = observed.tools.find(t => t.name === 'mcp__serial_monitor');
    if (!expected.tools.length) {
      assert.ok(!observed.tools.some(t => t.name?.startsWith('mcp__serial_monitor')),
        'CLI mode must not register MCP tools');
    }
    const actual = namespace?.tools.map(t => t.name) ?? [];
    const missing = expected.tools.map(t => t.name).filter(name => !actual.includes(name));
    const skill = readFileSync(join(marketplace, 'plugins', plugin, 'skills', skillName, 'SKILL.md'), 'utf8');
    const normalize = text => text.replace(/\r\n/g, '\n').trim();
    const body = normalize(skill).replace(/^---\n[\s\S]*?\n---\n/, '').trim();
    assert.ok(body.length, 'Empty skill body');
    const complete = observed.input.some(message => Array.isArray(message.content) &&
      message.content.some(part => part.text && normalize(part.text).includes(body)));
    const truncated = /Skill .* was truncated/i.test(stdout + stderr);
    assert.deepEqual({ missing, complete, truncated }, { missing: [], complete: true, truncated: false });
    console.log('Codex exposed %d local tools and the complete %s skill to the model.', actual.length, skillName);
  } finally {
    receiver.close();
    receiver.closeAllConnections();
  }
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
    for (const skill of ['serial-monitor-control', 'serial-monitor-ssh']) {
      assert.ok(data[0].skills.some(s => s.enabled && s.pluginId === pluginId &&
        s.name === 'serial-monitor:' + skill), 'Codex did not load ' + skill);
    }
    const threadId = thread.id;
    const list = () => request('mcpServerStatus/list', { threadId, detail: 'toolsAndAuthOnly' });
    if (!expected.tools.length) {
      const { data } = await list();
      assert.ok(!data.some(s => s.pluginId === pluginId || s.name === 'serial-monitor'));
      return;
    }
    const server = await waitForPluginServer(list, null);
    assert.equal(server.serverInfo.version, expected.cliVersion);
    assert.deepEqual(Object.keys(server.tools).sort(), expected.tools.map(t => t.name).sort());

    async function call(tool, args = {}) {
      const result = await request('mcpServer/tool/call', { threadId, server: server.name, tool, arguments: args });
      assert.equal(result.isError, false, tool);
      assert.equal(result.structuredContent?.success, true, tool);
      return result.structuredContent.data;
    }
    assert.deepEqual(await call('serial_get_capabilities'), expected);
    const summary = await call('serial_get_capabilities', { summary: true });
    assert.deepEqual(summary.toolNames, expected.tools.map(t => t.name));
    const built = await call('serial_modbus_build', { unitId: 1, function: 3, address: 0, quantity: 1 });
    assert.equal(built.request.hex, '010300000001840A');
    const decoded = await call('serial_modbus_decode', { requestHex: built.request.hex, responseHex: '010302002A399B' });
    assert.deepEqual(decoded.response.values, [42]);
    // A lone GUI may belong to the developer or a concurrent pipe test.
    // Target a missing instance so this probe cannot add a status request there.
    const doctor = await call('serial_doctor', { instanceId: 'instance-' + basename(scratch) });
    assert.ok(doctor.warnings.includes('instance_not_found'));
    assert.equal(doctor.pluginVersion, doctor.skillVersion);
    assert.equal(doctor.resolution, 'adjacent');
    assert.equal(doctor.cliPath.toLowerCase(), join(tools, 'serialctl.exe').toLowerCase());
    assert.ok(Array.isArray((await call('serial_list_instances')).instances));
  } catch (error) {
    console.error(diagnostics);
    // A stalled RPC may not shut down on stdin EOF. Stop only this fixture's host.
    host.kill();
    throw error;
  } finally {
    host.stdin.end();
    const code = await closed;
    if (!host.killed) assert.equal(code, 0, 'Codex failed to shut down cleanly: ' + diagnostics);
  }
}

try {
  prepareFixture();
  const { pluginVersion } = JSON.parse(readFileSync(join(marketplace, 'plugins/serial-monitor/compatibility.json')));
  console.log(run(codex, '--version'));
  run(codex, 'plugin', 'marketplace', 'add', marketplace);
  run(codex, 'plugin', 'add', pluginId);
  const { installed } = JSON.parse(run(codex, 'plugin', 'list', '--marketplace', 'serial-monitor-tools', '--json'));
  const plugin = installed.find(p => p.pluginId === pluginId);
  assert.ok(plugin?.enabled && plugin.installed, 'Codex did not enable the local plugin');
  assert.equal(plugin.version, pluginVersion);
  const defaults = { tools: [] };
  await checkHost(defaults);
  await checkAgentPrompt(defaults, 'serial-monitor', linux ? 'serial-monitor-ssh' : 'serial-monitor-control');
  if (!linux) {
    const root = join(marketplace, 'plugins', 'serial-monitor');
    const description = JSON.parse(run(join(tools, 'serialctl.exe'), 'describe', '--json'));
    assert.equal(description.success, true);
    const cli = JSON.parse(run('powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
      '-File', join(root, 'scripts/Invoke-SerialCtl.ps1'), 'describe', '--json'));
    assert.deepEqual(cli, description);
    const config = JSON.parse(readFileSync(join(root, 'mcp.windows.json'), 'utf8')).mcpServers['serial-monitor'];
    run(codex, 'mcp', 'add', 'serial-monitor', '--', config.command,
      ...config.args.map(arg => arg.replace('${PLUGIN_ROOT}', root)));
    // Only this isolated optional-MCP test needs the server on its first turn.
    // Otherwise exec can send the request before a manual server has started.
    const configPath = join(home, 'config.toml');
    const section = '[mcp_servers.serial-monitor]';
    const settings = readFileSync(configPath, 'utf8');
    assert.ok(settings.includes(section));
    writeFileSync(configPath, settings.replace(section, section + '\nrequired = true\nstartup_timeout_sec = 45'));
    await checkHost(description.data);
    await checkAgentPrompt(description.data, 'serial-monitor', 'serial-monitor-control');
  }
  console.log('Verified %s on %s, CLI by default.', pluginId, process.platform);
} finally {
  assert.equal(dirname(realpathSync(scratch)), artifacts);
  rmSync(scratch, { recursive: true, maxRetries: 5 });
}
