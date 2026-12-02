import { defineConfig } from '@vscode/test-cli';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';

// A fresh, empty workspace folder so the end-to-end tests have a real place to edit files.
const workspaceFolder = fs.mkdtempSync(path.join(os.tmpdir(), 'localpilot-test-ws-'));
// The Extension Host runs with its own throwaway home folder, so nothing a test does (MCP servers, keys and secrets,
// plugins, MCP trust, handoffs, evals, memory, skills, worktrees, telemetry…) can read or write the developer's
// real ~/.localpilot. VS Code itself is unaffected: the test runner passes --user-data-dir and --extensions-dir.
const realHome = os.homedir();
const isolateHome = !(process.platform === 'darwin' && process.env.CI);
const home = fs.mkdtempSync(path.join(os.tmpdir(), 'localpilot-test-home-'));
const lp = path.join(home, '.localpilot');
fs.mkdirSync(lp, { recursive: true });
// Every run gets its own VS Code user-data folder. With the shared default (.vscode-test/user-data), a second test run
// started while one is going (another worktree, another session) is handed to the running VS Code, which reuses its
// Extension Development Host window for the same extension path and reloads it: the first run's Extension Host exits
// with code 0 mid-suite ("window shutting down"), seen in the selfHealing suites.
// Only when this file is the config being run: a temporary config that imports it and passes its own
// `--user-data-dir` must not get two (Chromium and VS Code disagree on which one wins, and the window never opens).
const configArg = process.argv.find((a, i) => process.argv[i - 1] === '--config' || a.startsWith('--config='))?.replace(/^--config=/, '');
const imported = !!configArg && !/(^|[\\/])\.vscode-test\.mjs$/.test(configArg);
const userData = imported ? undefined : fs.mkdtempSync(path.join(os.tmpdir(), 'localpilot-test-ud-'));
if (userData) {
	process.on('exit', () => {
		try {
			fs.rmSync(userData, { recursive: true, force: true });
		} catch {
			// best effort
		}
	});
}

export default defineConfig({
	files: 'out/test/**/*.test.js',
	workspaceFolder,
	// macOS: VS Code keeps its encryption key ("Code Key") in the Keychain under HOME. The throwaway HOME has none, so
	// every run asked "Keychain Not Found … Reset To Defaults". Chromium's mock keychain keeps test instances off the
	// Keychain entirely: no dialog, nothing stored in the developer's real Keychain. Configs that set their own
	// launchArgs must keep these (`launchArgs: [...base.launchArgs, …]`).
	// Written with `=true`: VS Code's argument parser does not know the switch and would otherwise take the next argument
	// (the workspace folder) as its value, so tests ran without a workspace.
	launchArgs: [...(process.platform === 'darwin' ? ['--use-mock-keychain=true'] : []), ...(userData ? [`--user-data-dir=${userData}`] : [])],
	env: {
		// Except on macOS CI runners: there VS Code's own secret storage finds the login keychain through HOME, and a
		// throwaway HOME leaves it waiting for a keychain dialog nobody can answer (the whole run hung at start-up). The
		// runner's home is disposable anyway, and the LOCALPILOT_* overrides below still keep tests apart.
		...(isolateHome ? { HOME: home, USERPROFILE: home, LOCALPILOT_TEST_HOME: home } : {}),
		// Explicit overrides as well, for modules that have one. LOCALPILOT_DATA_DIR and LOCALPILOT_CONTINUITY_DIR stay
		// unset on purpose: the home folder already covers them, and without them each continuity test gets its own
		// throwaway folder and the extension does not import CLI chats (see src/ui/continuityData.ts).
		LOCALPILOT_MCP_SETTINGS_PATH: path.join(lp, 'mcp.json'),
		LOCALPILOT_SCHEDULES_HOME: lp,
		// telemetry.test.ts asserts this folder ends in "telemetry".
		LOCALPILOT_TELEMETRY_DIR: path.join(lp, 'telemetry'),
		LOCALPILOT_SKILL_CATALOG: path.join(lp, 'skill-catalog.json'),
		LOCALPILOT_WORKTREES_DIR: path.join(lp, 'worktrees'),
		// Never touch the OS keychain; the encrypted secret store uses this passphrase instead.
		LOCALPILOT_KEYCHAIN: 'none',
		LOCALPILOT_SECRETS_PASSPHRASE: 'test-passphrase',
		LOCALPILOT_SECRETS_DIR: path.join(lp, 'secrets'),
		// The continuity machine id (device binding) stays in the throwaway home too.
		LOCALPILOT_MACHINE_ID_FILE: path.join(lp, 'machine-id'),
		// Opt-in real-model tests (LOCALPILOT_E2E_MODEL) keep finding the models already downloaded under the real home.
		OLLAMA_MODELS: process.env.OLLAMA_MODELS || path.join(realHome, '.ollama', 'models'),
	},
	mocha: { timeout: 20_000 },
});
