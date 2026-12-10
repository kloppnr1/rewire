// PreToolUse check on Bash|PowerShell, run from pre-tool-guard.js: BLOCKS git commit
// when what is being committed holds data from real systems (metering point ids,
// CPR numbers, Xellent customer numbers). The scan is tools/realdata-guard/scan-real-data.js;
// the same scan runs in .githooks/pre-commit and in the GitHub workflow.
//
// Scans the staged content, or for `git commit -a` the working tree files that differ
// from HEAD. A scan error lets the commit through (CI still scans), like the other checks.

const { execFileSync } = require('child_process');
const fs = require('fs');
const path = require('path');
const { findRepoRoot } = require('./verify-before-commit.js');

const SCANNER = 'tools/realdata-guard/scan-real-data.js';

// Returns true when the commit must be blocked (caller exits 2).
function run(input) {
  const cmd = input?.tool_input?.command || '';
  if (!/\bgit\b.*\bcommit\b/.test(cmd)) return false;

  const repoRoot = findRepoRoot(cmd, input.cwd);
  if (!repoRoot || !fs.existsSync(path.join(repoRoot, SCANNER))) return false;

  const hasAllFlag = /(^|\s)(-a\b|--all\b|-[A-Za-z]*a[A-Za-z]*\b)/.test(cmd);
  const mode = hasAllFlag ? '--changed' : '--staged';
  try {
    execFileSync('node', [SCANNER, mode], { cwd: repoRoot, stdio: 'pipe', timeout: 60000 });
    return false;
  } catch (e) {
    const out = `${e.stdout || ''}${e.stderr || ''}`;
    if (e.status === 1) {
      console.error(out.trim());
      console.error('[REAL-DATA BLOCKED] The commit holds data from real systems. Replace it with made-up values.');
      return true;
    }
    console.error(`[REAL-DATA HOOK ERROR] ${out.trim() || e.message}`);
    return false;
  }
}

module.exports = { run };
