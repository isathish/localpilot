#!/usr/bin/env node
// Copies the `localpilot` CLI's runtime files from the repo's build into the Visual Studio extension, then checks the
// copy runs on its own: `--version` and an Agent Client Protocol `initialize` + `session/new` from a temp folder, with a
// throwaway HOME. Run `node esbuild.js` (or `npm run package`) in the repo first.
//
//   node visualstudio/build/copy-cli.mjs [--out <dir>] [--no-verify]
//
// Layout (the same as the repo, which the CLI expects: skills are found at `<dist>/../skills`):
//   <out>/dist/cli.js, continuityWorker.js, sqljs/**, pdf/**, pdfjs/**, THIRD_PARTY_NOTICES.txt
//   <out>/skills/**
//   <out>/LICENSE
import { spawn, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '..', '..');
const args = process.argv.slice(2);
const outArg = args.indexOf('--out');
const out = path.resolve(outArg >= 0 ? args[outArg + 1] : path.join(repo, 'visualstudio', 'src', 'LocalPilot.VisualStudio', 'cli'));
const verify = !args.includes('--no-verify');

/** Exactly what the CLI reads at runtime (source maps and the VS Code-only webview assets stay out). */
const FILES = [
  'dist/cli.js',
  'dist/continuityWorker.js',
  'dist/THIRD_PARTY_NOTICES.txt',
  'dist/sqljs/**',
  'dist/pdf/**',
  'dist/pdfjs/**',
  'skills/**',
  'LICENSE',
];

function walk(dir) {
  const found = [];
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    const p = path.join(dir, e.name);
    if (e.isDirectory()) {
      found.push(...walk(p));
    } else if (e.isFile()) {
      found.push(p);
    }
  }
  return found;
}

function sources() {
  const list = [];
  for (const pattern of FILES) {
    const missing = () => new Error(`${pattern.replace('/**', '/')} is missing — run \`node esbuild.js\` in the repo first.`);
    if (pattern.endsWith('/**')) {
      const dir = path.join(repo, pattern.slice(0, -3));
      if (!fs.existsSync(dir)) {
        throw missing();
      }
      list.push(...walk(dir).filter((f) => !f.endsWith('.map')));
    } else {
      const f = path.join(repo, pattern);
      if (!fs.existsSync(f)) {
        throw missing();
      }
      list.push(f);
    }
  }
  return list;
}

const files = sources();
fs.rmSync(out, { recursive: true, force: true });
let bytes = 0;
for (const f of files) {
  const dest = path.join(out, path.relative(repo, f));
  fs.mkdirSync(path.dirname(dest), { recursive: true });
  fs.copyFileSync(f, dest);
  bytes += fs.statSync(f).size;
}
console.log(`Copied ${files.length} files (${(bytes / 1024 / 1024).toFixed(1)} MB) to ${out}`);

// The Marketplace / Extension Manager assets, under the exact names the VSIX manifest points at (License =
// "LICENSE.txt", Icon = "Images\\logo.png"). Real files next to the project, not MSBuild links: the VSIX packer does
// not keep a link's new name, and a manifest license missing from the archive fails the build (VSSDK1310).
if (outArg < 0) {
  const project = path.dirname(out);
  fs.copyFileSync(path.join(repo, 'LICENSE'), path.join(project, 'LICENSE.txt'));
  fs.mkdirSync(path.join(project, 'Images'), { recursive: true });
  fs.copyFileSync(path.join(repo, 'media', 'logo.png'), path.join(project, 'Images', 'logo.png'));
  console.log(`Wrote LICENSE.txt and Images/logo.png to ${project}`);
}

if (verify) {
  await verifyCopy(out);
}

/** Runs the copied CLI from a temp folder, so nothing in the repo can stand in for a missing file. */
async function verifyCopy(dir) {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'lp-vs-cli-'));
  try {
    const copy = path.join(tmp, 'cli');
    fs.cpSync(dir, copy, { recursive: true });
    const home = path.join(tmp, 'home');
    const ws = path.join(tmp, 'ws');
    fs.mkdirSync(home);
    fs.mkdirSync(ws);
    const env = { ...process.env, HOME: home, USERPROFILE: home, APPDATA: path.join(home, 'AppData', 'Roaming'), XDG_CONFIG_HOME: path.join(home, '.config'), LOCALPILOT_KEYCHAIN: 'none', NO_COLOR: '1' };
    for (const k of Object.keys(env)) {
      if (/API_KEY|_TOKEN$|^LOCALPILOT_(DATA_DIR|SECRETS_DIR|PDFJS_DIR|CONTINUITY_WORKER|SQLJS_WASM)$/.test(k)) {
        delete env[k];
      }
    }
    const cli = path.join(copy, 'dist', 'cli.js');
    const v = spawnSync(process.execPath, [cli, '--version'], { cwd: ws, env, encoding: 'utf8', timeout: 60_000 });
    const want = JSON.parse(fs.readFileSync(path.join(repo, 'package.json'), 'utf8')).version;
    if (v.status !== 0 || !v.stdout.includes(want)) {
      throw new Error(`copied CLI --version failed (exit ${v.status}): ${v.stdout}${v.stderr}`);
    }
    console.log(`  ✔ --version: ${v.stdout.trim()}`);
    const replies = await acpHandshake(cli, ws, env);
    const init = replies.get(1);
    if (init?.result?.protocolVersion !== 1 || init.result.agentInfo?.name !== 'localpilot') {
      throw new Error(`copied CLI --acp initialize failed: ${JSON.stringify(init)}`);
    }
    console.log(`  ✔ --acp initialize: ${init.result.agentInfo.title} ${init.result.agentInfo.version}`);
    const session = replies.get(2);
    if (typeof session?.result?.sessionId !== 'string') {
      throw new Error(`copied CLI --acp session/new failed: ${JSON.stringify(session)}`);
    }
    console.log(`  ✔ --acp session/new: modes ${session.result.modes.availableModes.map((m) => m.id).join(', ')}`);
    for (const f of ['dist/sqljs/sql-wasm.wasm', 'dist/continuityWorker.js', 'dist/pdf/extract-child.js', 'dist/pdfjs/pdf.mjs', 'skills']) {
      if (!fs.existsSync(path.join(copy, f))) {
        throw new Error(`${f} missing from the copy`);
      }
    }
    console.log(`  ✔ runtime assets present (sql.js, continuity worker, PDF extractor, pdf.js, ${fs.readdirSync(path.join(copy, 'skills')).length} skills)`);
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
  }
}

/** `initialize` then `session/new` over stdio; resolves the replies by id. */
function acpHandshake(cli, cwd, env) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [cli, '--acp', '--no-mcp'], { cwd, env, stdio: ['pipe', 'pipe', 'pipe'] });
    const replies = new Map();
    let buf = '';
    let err = '';
    const timer = setTimeout(() => {
      child.kill();
      reject(new Error(`copied CLI --acp timed out. stderr: ${err.slice(-2000)}`));
    }, 60_000);
    const send = (msg) => child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', ...msg })}\n`);
    child.stderr.on('data', (d) => (err += d));
    child.on('error', reject);
    child.stdout.on('data', (d) => {
      buf += d;
      let i;
      while ((i = buf.indexOf('\n')) >= 0) {
        const line = buf.slice(0, i).trim();
        buf = buf.slice(i + 1);
        if (!line) {
          continue;
        }
        const msg = JSON.parse(line);
        if (msg.id === undefined || msg.method !== undefined) {
          continue;
        }
        replies.set(msg.id, msg);
        if (msg.id === 1) {
          send({ id: 2, method: 'session/new', params: { cwd, mcpServers: [] } });
        } else if (msg.id === 2) {
          clearTimeout(timer);
          const kill = setTimeout(() => child.kill(), 10_000);
          child.on('exit', () => {
            clearTimeout(kill);
            resolve(replies);
          });
          child.stdin.end();
        }
      }
    });
    send({ id: 1, method: 'initialize', params: { protocolVersion: 1, clientCapabilities: { fs: { readTextFile: true, writeTextFile: true } } } });
  });
}
