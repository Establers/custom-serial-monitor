// thread/start can return before the plugin appears in the server list.
export async function waitForPluginServer(list, pluginId) {
  const timeoutMs = 30_000;
  const deadline = performance.now() + timeoutMs;
  let state = 'not registered';
  const timeout = (detail = '') =>
    new Error(`Codex MCP startup timed out after ${timeoutMs} ms (last status: ${state}${detail})`);

  while (performance.now() < deadline) {
    // Bound the RPC itself as well as the interval between polls.
    let timer, status;
    const expired = new Promise((_, reject) => {
      timer = setTimeout(() => reject(timeout(', waiting for mcpServerStatus/list response')),
        Math.ceil(deadline - performance.now()));
    });
    try {
      status = await Promise.race([list(), expired]);
    } finally {
      clearTimeout(timer);
    }
    if (performance.now() >= deadline) throw timeout();
    const server = status.data.find(s => s.name === 'serial-monitor' && (s.pluginId ?? null) === pluginId);
    state = server ? server.runtimeStatus : 'not registered';
    if (state === 'connected') return server;
    if (server && state !== 'starting') {
      throw new Error(`Codex MCP server status: ${state}` + (server.toolsError ? ` (${server.toolsError})` : ''));
    }
    const wait = Math.min(250, Math.ceil(deadline - performance.now()));
    if (wait > 0) await new Promise(resolve => setTimeout(resolve, wait));
  }
  throw timeout();
}
