#!/usr/bin/env node
/**
 * Verifies that everything that carries the version agrees, so a release can never ship with
 * mismatched metadata or empty release notes:
 *   - package.json, package-lock.json (root + packages[""]) and docs/_config.yml have the same version
 *   - CHANGELOG.md has a "## <version>" section with at least one entry
 *   - @types/vscode is not newer than engines.vscode (the Marketplace rejects installs otherwise)
 *   - the Visual Studio extension still takes its version from package.json (visualstudio/Directory.Build.props)
 *   - the pinned @vscode/vsce and ovsx versions agree across the workflows and scripts/release.js
 * Usage: node scripts/check-version.js [--quiet]      (also: npm run check:version)
 */
const fs = require('fs');
const path = require('path');

const root = path.resolve(__dirname, '..');
const read = (p) => fs.readFileSync(path.join(root, p), 'utf8');
const errors = [];

const pkg = JSON.parse(read('package.json'));
const version = pkg.version;
if (!/^\d+\.\d+\.\d+$/.test(version)) {
  errors.push(`package.json version "${version}" is not X.Y.Z`);
}

if (fs.existsSync(path.join(root, 'package-lock.json'))) {
  const lock = JSON.parse(read('package-lock.json'));
  if (lock.version !== version) {
    errors.push(`package-lock.json version is ${lock.version}, package.json is ${version}`);
  }
  const rootPkg = lock.packages && lock.packages[''];
  if (rootPkg && rootPkg.version !== version) {
    errors.push(`package-lock.json packages[""].version is ${rootPkg.version}, package.json is ${version}`);
  }
}

const cfg = read('docs/_config.yml');
const cfgVersion = (cfg.match(/^version:\s*(\S+)\s*$/m) || [])[1];
if (cfgVersion !== version) {
  errors.push(`docs/_config.yml version is ${cfgVersion || '(missing)'}, package.json is ${version}`);
}

const changelog = read('CHANGELOG.md');
const section = changelogSection(changelog, version);
if (section === null) {
  errors.push(`CHANGELOG.md has no "## ${version}" section (run "npm run release" to generate one from commits, or add it)`);
} else if (!/^\s*[-*] /m.test(section)) {
  errors.push(`CHANGELOG.md section "## ${version}" has no entries`);
}

const engine = ((pkg.engines && pkg.engines.vscode) || '').replace(/^[\^~>=]+/, '');
const types = ((pkg.devDependencies && pkg.devDependencies['@types/vscode']) || '').replace(/^[\^~>=]+/, '');
if (engine && types && compareMinor(types, engine) > 0) {
  errors.push(`@types/vscode ${types} is newer than engines.vscode ${engine}; VS Code older than ${types} would refuse to install the extension`);
}

// The Visual Studio extension carries no version of its own: visualstudio/Directory.Build.props reads package.json at
// build time. A project that set <Version> itself would ship a VSIX whose number drifts from every other one.
const vsProps = path.join(root, 'visualstudio', 'Directory.Build.props');
if (fs.existsSync(vsProps)) {
  const props = fs.readFileSync(vsProps, 'utf8');
  if (!/<LocalPilotPackageJson>[^<]*package\.json/.test(props) || !/<Version>\$\(LocalPilotVersion\)<\/Version>/.test(props)) {
    errors.push('visualstudio/Directory.Build.props no longer takes the version from package.json');
  }
  for (const file of listFiles(path.join(root, 'visualstudio'), /\.(csproj|props|targets)$/)) {
    const rel = path.relative(root, file);
    if (rel !== path.join('visualstudio', 'Directory.Build.props') && /<(Version|AssemblyVersion|FileVersion)>/.test(fs.readFileSync(file, 'utf8'))) {
      errors.push(`${rel} sets its own version; the Visual Studio extension's comes from package.json`);
    }
  }
}

// The publishing CLIs are pinned; every place that runs them must use the same version.
for (const [tool, re] of [['@vscode/vsce', /@vscode\/vsce@(\d+\.\d+\.\d+)/g], ['ovsx', /\bovsx@(\d+\.\d+\.\d+)/g]]) {
  const seen = new Map();
  for (const rel of ['.github/workflows/ci.yml', '.github/workflows/release.yml', '.github/workflows/publish.yml', 'scripts/release.js']) {
    const f = path.join(root, rel);
    for (const m of fs.existsSync(f) ? fs.readFileSync(f, 'utf8').matchAll(re) : []) {
      seen.set(m[1], [...(seen.get(m[1]) || []), rel]);
    }
  }
  if (seen.size > 1) {
    errors.push(`${tool} is pinned to different versions: ${[...seen].map(([v, files]) => `${v} (${[...new Set(files)].join(', ')})`).join('; ')}`);
  }
}

if (errors.length) {
  for (const e of errors) {
    console.error(`check-version: ${e}`);
  }
  process.exit(1);
}
if (!process.argv.includes('--quiet')) {
  console.log(`check-version: ${version} is consistent across package.json, package-lock.json, docs/_config.yml and CHANGELOG.md`);
}

function changelogSection(text, v) {
  const lines = text.split('\n');
  const start = lines.findIndex((l) => new RegExp(`^## \\[?v?${v.replace(/\./g, '\\.')}\\]?(\\s|$)`).test(l));
  if (start < 0) {
    return null;
  }
  let end = lines.findIndex((l, i) => i > start && /^## /.test(l));
  if (end < 0) {
    end = lines.length;
  }
  return lines.slice(start + 1, end).join('\n');
}

function listFiles(dir, re) {
  const found = [];
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    const p = path.join(dir, e.name);
    if (e.isDirectory() && !/^(bin|obj|cli|node_modules|TestResults|\.vs)$/.test(e.name)) {
      found.push(...listFiles(p, re));
    } else if (e.isFile() && re.test(e.name)) {
      found.push(p);
    }
  }
  return found;
}

function compareMinor(a, b) {
  const [a1, a2] = a.split('.').map(Number);
  const [b1, b2] = b.split('.').map(Number);
  return a1 !== b1 ? a1 - b1 : a2 - b2;
}
