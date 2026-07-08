/**
 * MCP Apps probe — validates that a stdio MCP server declares ui:// resources
 * ============================================================================
 *
 * PURPOSE
 *   Spawns a server via npx over stdio, performs the full MCP initialize
 *   handshake + tools/list (newline-delimited JSON-RPC per the MCP stdio
 *   transport spec), prints each tool's _meta so we can see the ui:// URI,
 *   then calls resources/read on the declared URI and confirms HTML comes back.
 *
 *   This proves end-to-end compatibility with Axon's McpAppsBridge BEFORE
 *   touching mcp.json.
 *
 * RUN
 *   node relay/debug/mcp-apps-probe.mjs [server-package] [--stdio-flag]
 *
 *   Examples:
 *     node relay/debug/mcp-apps-probe.mjs @modelcontextprotocol/server-map
 *     node relay/debug/mcp-apps-probe.mjs @modelcontextprotocol/server-system-monitor
 *
 *   If no package is given, defaults to @modelcontextprotocol/server-map.
 *
 * PROTOCOL
 *   MCP stdio transport: each message is a single UTF-8 line ending with \n.
 *   The server reads from stdin, writes to stdout. We read line-by-line.
 *   id 1 → initialize, id 2 → tools/list, id 3 → resources/read (per UI URI)
 *
 * EXIT CODE
 *   0 = at least one tool with a ui:// URI found AND resources/read returned HTML
 *   1 = server launched but no MCP Apps UI found / read failed
 *   2 = server failed to start or crashed during probe
 */

import { spawn }    from 'node:child_process';
import { createInterface } from 'node:readline';

const TARGET_PACKAGE = process.argv[2] || '@modelcontextprotocol/server-map';
const TIMEOUT_MS      = 90_000;  // npx download can be slow on first run

// ── Helpers ────────────────────────────────────────────────────────────────────

function log(msg)  { process.stderr.write('[probe] ' + msg + '\n'); }
function ok(msg)   { process.stdout.write('[OK]    ' + msg + '\n'); }
function fail(msg) { process.stdout.write('[FAIL]  ' + msg + '\n'); }
function info(msg) { process.stdout.write('[INFO]  ' + msg + '\n'); }

function sendRpc(proc, obj) {
  const line = JSON.stringify(obj) + '\n';
  proc.stdin.write(line);
}

// Reads lines from the process stdout until the predicate matches, returns the
// first matching parsed JSON object.  Rejects after TIMEOUT_MS.
function waitForRpcId(rl, id) {
  return new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error(`Timeout waiting for id=${id}`)), TIMEOUT_MS);
    const onLine = line => {
      if (!line.trim()) return;
      let msg;
      try { msg = JSON.parse(line); } catch { return; }
      if (msg.id === id) {
        clearTimeout(t);
        rl.off('line', onLine);
        resolve(msg);
      }
    };
    rl.on('line', onLine);
  });
}

// ── Main ───────────────────────────────────────────────────────────────────────

log(`Spawning via npx: npx -y ${TARGET_PACKAGE} --stdio`);

// On Windows, spawn needs shell:true for npx (it's a .cmd script).
const child = spawn('npx', ['-y', TARGET_PACKAGE, '--stdio'], {
  stdio: ['pipe', 'pipe', 'pipe'],
  shell: true,
});

let exitCode = 2;

// Capture stderr for diagnostics (don't print unless we need it)
let stderrBuf = '';
child.stderr.on('data', d => { stderrBuf += d.toString(); });

child.on('error', err => {
  fail(`Failed to spawn process: ${err.message}`);
  process.exit(2);
});

const rl = createInterface({ input: child.stdout });

// Give the process a moment to start before sending messages
await new Promise(r => setTimeout(r, 500));

try {
  // ── 1. initialize ────────────────────────────────────────────────────────────
  log('Sending initialize (id=1)...');
  sendRpc(child, {
    jsonrpc: '2.0',
    id: 1,
    method: 'initialize',
    params: {
      protocolVersion: '2024-11-05',
      capabilities: { tools: {}, resources: {} },
      clientInfo: { name: 'axon-mcp-apps-probe', version: '1.0' },
    },
  });

  const initResp = await waitForRpcId(rl, 1);
  if (initResp.error) throw new Error(`initialize error: ${JSON.stringify(initResp.error)}`);
  ok(`initialize OK — serverInfo: ${JSON.stringify(initResp.result?.serverInfo ?? {})}`);

  // Send initialized notification (required by spec)
  sendRpc(child, { jsonrpc: '2.0', method: 'notifications/initialized', params: {} });

  // ── 2. tools/list ────────────────────────────────────────────────────────────
  log('Sending tools/list (id=2)...');
  sendRpc(child, { jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} });

  const toolsResp = await waitForRpcId(rl, 2);
  if (toolsResp.error) throw new Error(`tools/list error: ${JSON.stringify(toolsResp.error)}`);

  const tools = toolsResp.result?.tools ?? [];
  info(`tools/list returned ${tools.length} tool(s)`);

  // Print all tools with their _meta
  const appTools = [];
  for (const t of tools) {
    const meta = t._meta ?? {};
    const uiUri = meta?.ui?.resourceUri ?? null;
    const vis   = meta?.ui?.visibility  ?? null;
    info(`  tool "${t.name}" — _meta: ${JSON.stringify(meta)}`);
    if (uiUri) {
      appTools.push({ name: t.name, resourceUri: uiUri });
      ok(`  -> UI tool found: "${t.name}" with resourceUri="${uiUri}"`);
    } else if (vis) {
      info(`  -> app-only tool "${t.name}" (visibility=${JSON.stringify(vis)}, no resourceUri)`);
    }
  }

  if (appTools.length === 0) {
    fail(`No tool with _meta.ui.resourceUri found in tools/list response.`);
    exitCode = 1;
    child.kill();
    process.exit(exitCode);
  }

  // ── 3. resources/read for the first UI resource URI ────────────────────────
  const firstApp = appTools[0];
  log(`Sending resources/read for "${firstApp.resourceUri}" (id=3)...`);
  sendRpc(child, {
    jsonrpc: '2.0',
    id: 3,
    method: 'resources/read',
    params: { uri: firstApp.resourceUri },
  });

  const readResp = await waitForRpcId(rl, 3);
  if (readResp.error) throw new Error(`resources/read error: ${JSON.stringify(readResp.error)}`);

  const contents = readResp.result?.contents ?? [];
  info(`resources/read returned ${contents.length} content item(s)`);

  let htmlFound = false;
  for (const c of contents) {
    const mimeType = c.mimeType ?? '';
    const text     = c.text ?? '';
    info(`  content: uri="${c.uri}" mimeType="${mimeType}" text length=${text.length}`);
    const isHtml = mimeType.toLowerCase().includes('text/html') ||
                   mimeType.toLowerCase().includes('mcp-app') ||
                   text.trimStart().startsWith('<!');
    if (isHtml && text.length > 0) {
      htmlFound = true;
      ok(`  HTML confirmed: ${text.length} chars, mimeType="${mimeType}"`);
      // Print the first 200 chars of HTML for visual confirmation
      info(`  HTML preview: ${text.substring(0, 200).replace(/\n/g, ' ').replace(/\s+/g, ' ')}`);
    }
  }

  if (!htmlFound) {
    fail(`resources/read returned content but no HTML detected (${contents.length} items).`);
    exitCode = 1;
  } else {
    ok(`\nPROBE PASSED: "${TARGET_PACKAGE}" is a valid MCP Apps server.`);
    ok(`  Tool "${firstApp.name}" -> ui:// URI: "${firstApp.resourceUri}"`);
    ok(`  resources/read returns valid HTML (${(contents[0]?.text ?? '').length} chars).`);
    info(`\nThis server is COMPATIBLE with Axon's McpAppsBridge (SEP-1865 / V4 host).`);
    exitCode = 0;
  }

} catch (err) {
  fail(`Probe failed: ${err.message}`);
  if (stderrBuf) {
    info('--- server stderr ---');
    info(stderrBuf.slice(-2000));
    info('--- end stderr ---');
  }
  exitCode = 2;
} finally {
  child.kill();
}

process.exit(exitCode);
