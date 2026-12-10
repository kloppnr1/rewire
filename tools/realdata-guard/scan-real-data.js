#!/usr/bin/env node
// Keeps data from real systems out of this public repository.
//
// Scans text files for five kinds of real identifiers:
//   metering-point  18-digit GSRN starting 57 with a VALID GS1 mod-10 check digit. Every real id
//                   has one; made-up ids carry a wrong check digit so they can never be real.
//   cpr             DDMMYY[-]NNNN with a valid day and month, not in FAKE_CPR
//   customer-number a 5-7 digit number right after a customer/account field name or flag,
//                   outside the made-up range 800001-800099
//   cvr             8 digits right after a CVR/VAT field name, unless made up (see isFakeCvr)
//   contract-number 8 digits right after a contract key or word, outside 10000000-10000999
//
// Usage:
//   node tools/realdata-guard/scan-real-data.js            tracked files (git ls-files)
//   node tools/realdata-guard/scan-real-data.js --staged   staged content (pre-commit)
//   node tools/realdata-guard/scan-real-data.js --changed  working tree files that differ from HEAD
//   node tools/realdata-guard/scan-real-data.js --all      tracked + untracked files that are not ignored
//   node tools/realdata-guard/scan-real-data.js <file>...  the given files
//
// Output masks every value (first 4 digits + ***). Exit 1 on any hit, 2 on a scan error.
// Justified exceptions go in .realdata-allow at the repo root: "<path> <value>  # why".

'use strict';

const { execFileSync } = require('child_process');
const fs = require('fs');
const path = require('path');

// Fictitious CPR values the tests and docs use. None belongs to a real person.
const FAKE_CPR = new Set([
  '1111110000', // the placeholder SeedPseudonymiser writes and the CLIs print
  '1111111111',
  '0101000000',
  '0202000000',
  '0101011111',
  '0101011234',
  '0101019999',
  '0202022222',
  '0101701234',
  '0101801234',
  '0101800001', // template customers 800001/800002 (SeedData, TemplatePrivateCustomerTests)
  '0101800004',
  '0101800005',
  '0101800006',
]);

// Made-up customer numbers are 800001-800099. No Xellent account lies in that range, production
// padding only adds leading 9s, and Settl owner customers start at 900000, so none can be real.
// 800001 and 800002 are the template customers.
const isFakeCustomer = (v) => /^8000\d\d$/.test(v) && v !== '800000';

// CVR mod-11 check (weights 2,7,6,5,4,3,2,1). Classic CVR numbers pass it.
function cvrMod11Ok(v) {
  const w = [2, 7, 6, 5, 4, 3, 2, 1];
  let sum = 0;
  for (let i = 0; i < 8; i++) sum += Number(v[i]) * w[i];
  return sum % 11 === 0;
}

// Made-up CVR numbers are 10000001-10000199 with a FAILING mod-11 check, plus a few obvious
// placeholders. Not every real CVR passes mod-11, so only this range plus the check counts as fake.
const FAKE_CVR = new Set(['11111111', '12345678', '87654321', '99887766']);
const isFakeCvr = (v) => FAKE_CVR.has(v) || (/^10000(?:0\d\d|1\d\d)$/.test(v) && v !== '10000000' && !cvrMod11Ok(v));

const ALLOW_FILE = '.realdata-allow';

// Files that hold the rules or exceptions themselves.
const SELF_FILES = new Set([ALLOW_FILE]);

const BINARY_EXT = /\.(png|jpe?g|gif|ico|bmp|pdf|zip|7z|gz|xlsx|xls|docx|doc|pptx|dll|exe|pdb|nupkg|snk|db|sqlite|woff2?|ttf)$/i;

// Digit boundary only, so "<id>_PT15M" and "MP<id>" are caught too.
const MP_RE = /(?<!\d)57\d{16}(?!\d)/g;
// Not inside a longer digit/hex run, a GUID, a decimal or a version/path segment.
const CPR_RE = /(?<![0-9A-Za-z_.\-:/])(\d{2})(\d{2})(\d{2})-?(\d{4})(?![0-9A-Za-z_\-])/g;

// Field names and flags that carry a Xellent account / customer number.
const CUSTOMER_KEY = String.raw`(?:accountnum(?:ber)?s?|account_?num(?:ber)?s?|custaccount|customer_?(?:number|no|num|nr)s?|customerid|kundenummer|kundenr|debitornr|representative(?:account(?:num)?)?|--accounts?|accounts?|customers?)`;
// key, then a few separators ( " ' : = == space ( [ { ), then a quoted or bare number.
const CUSTOMER_RE = new RegExp(String.raw`\b${CUSTOMER_KEY}\b["']?\s*(?:[:=]=?\s*|\s+)?(?:new\s*\w*\s*\[\s*\]\s*)?[\[{(]?\s*["']?(\d{5,7})(?![0-9A-Za-z_])`, 'gi');
// Further numbers in a list right after a customer key: "accounts": [ "<n>", "<n>" ]
const LIST_ITEM = String.raw`["']?\d{5,7}(?!\d)["']?`;
const CUSTOMER_LIST_RE = new RegExp(String.raw`\b${CUSTOMER_KEY}\b["']?\s*[:=]?\s*(?:new\s*\w*\s*\[\s*\]\s*)?[\[{(]\s*((?:${LIST_ITEM}\s*,\s*)+${LIST_ITEM})`, 'gi');
// A CVR field name, a few separators (quotes, colon, equals, spaces, "DK"), then 8 digits.
const CVR_RE = /\b(?:cvr\w*|vatidentificationnumber|vat_?number|companyregnum|companyregistration\w*)\b["']?\s*(?:[:=]=?\s*)?["']?\s*(?:DK)?(\d{8})(?!\d)/gi;
// A contract field name or word, a few separators, then an 8-digit Xellent contract number.
// Made-up contract numbers are 10000000-10000999.
const CONTRACT_RE = /\b(?:contract\w*|kontrakt\w*|mainref|refcontract\w*|exucontractnum)\b["'`\]]?\s*(?:[:=]=?\s*)?["'`]?\s*(\d{8})(?!\d)/gi;
const isFakeContract = (v) => /^10000\d{3}$/.test(v) || /^(\d)\1{7}$/.test(v) || v === '12345678' || v === '87654321';
// Test helpers that take accounts as plain string arguments: Row("<n>"), Cust("<n>"),
// Cluster("key", "<n>", "<n>"), Member("<n>"), ExcludedCompanyInvoice("<n>", ...). Every quoted
// 5-7 digit argument before the first named or non-string argument counts.
const CALL_RE = /\b(?:Row|Cust|Cluster|Member|ExcludedCompanyInvoice)\(\s*((?:"[^"\n]*"\s*,\s*)*"[^"\n]*")/g;
// A path segment that is a seed-data folder named after an account.
const SEED_DIR_RE = /(?:^|\/)SeedData\/(\d{5,7})\//i;

function mask(value) {
  return value.slice(0, 4) + '***';
}

// GS1 mod-10 check digit of the first 17 digits (weights 3,1,3,... from the right).
function gs1CheckDigit(first17) {
  let sum = 0;
  for (let i = 0; i < 17; i++) sum += Number(first17[i]) * ((16 - i) % 2 === 0 ? 3 : 1);
  return (10 - (sum % 10)) % 10;
}

function hasValidCheckDigit(id) {
  return gs1CheckDigit(id.slice(0, 17)) === Number(id[17]);
}

function validDate(dd, mm) {
  const d = Number(dd), m = Number(mm);
  return m >= 1 && m <= 12 && d >= 1 && d <= 31;
}

function scanText(text) {
  const hits = [];
  const lines = text.split(/\r?\n/);
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    const lineNo = i + 1;

    for (const m of line.matchAll(MP_RE)) {
      if (hasValidCheckDigit(m[0])) {
        hits.push({ line: lineNo, rule: 'metering-point', value: m[0] });
      }
    }

    for (const m of line.matchAll(CPR_RE)) {
      if (!validDate(m[1], m[2])) continue;
      const value = m[1] + m[2] + m[3] + m[4];
      if (!FAKE_CPR.has(value)) hits.push({ line: lineNo, rule: 'cpr', value });
    }

    for (const m of line.matchAll(CVR_RE)) {
      if (!isFakeCvr(m[1])) hits.push({ line: lineNo, rule: 'cvr', value: m[1] });
    }

    for (const m of line.matchAll(CONTRACT_RE)) {
      if (!isFakeContract(m[1])) hits.push({ line: lineNo, rule: 'contract-number', value: m[1] });
    }

    const seen = new Set();
    const addCustomer = (v) => {
      if (seen.has(v) || isFakeCustomer(v)) return;
      seen.add(v);
      hits.push({ line: lineNo, rule: 'customer-number', value: v });
    };
    for (const m of line.matchAll(CUSTOMER_RE)) addCustomer(m[1]);
    for (const m of line.matchAll(CALL_RE)) {
      for (const n of m[1].matchAll(/"(\d{5,7})"/g)) addCustomer(n[1]);
    }
    for (const m of line.matchAll(CUSTOMER_LIST_RE)) {
      for (const n of m[1].matchAll(/(?<!\d)\d{5,7}(?!\d)/g)) addCustomer(n[0]);
    }
  }
  return hits;
}

// File and folder names: a seed folder named after an account, or a metering point id.
function scanPath(relPath) {
  const p = relPath.replace(/\\/g, '/');
  const hits = [];
  const m = p.match(SEED_DIR_RE);
  if (m && !isFakeCustomer(m[1])) hits.push({ line: 0, rule: 'customer-number', value: m[1] });
  for (const id of p.matchAll(MP_RE)) {
    if (hasValidCheckDigit(id[0])) hits.push({ line: 0, rule: 'metering-point', value: id[0] });
  }
  return hits;
}

function isBinary(buf) {
  const n = Math.min(buf.length, 8000);
  for (let i = 0; i < n; i++) if (buf[i] === 0) return true;
  return false;
}

// "<path> <value>  # reason" per line; "*" as path means any file.
function loadAllow(root) {
  const allow = new Set();
  const file = path.join(root, ALLOW_FILE);
  if (!fs.existsSync(file)) return allow;
  for (const raw of fs.readFileSync(file, 'utf8').split(/\r?\n/)) {
    const line = raw.replace(/#.*$/, '').trim();
    if (!line) continue;
    const [p, v] = line.split(/\s+/);
    if (p && v) allow.add(`${p.replace(/\\/g, '/')}\t${v.replace(/-/g, '')}`);
  }
  return allow;
}

function git(root, args) {
  return execFileSync('git', args, { cwd: root, maxBuffer: 256 * 1024 * 1024 });
}

function listFiles(root, mode, explicit) {
  const split = (buf) => buf.toString('utf8').split('\0').filter(Boolean);
  switch (mode) {
    case 'staged': return split(git(root, ['diff', '--cached', '--name-only', '--diff-filter=ACMR', '-z']));
    case 'changed': return split(git(root, ['diff', 'HEAD', '--name-only', '--diff-filter=ACMR', '-z']));
    case 'all': return split(git(root, ['ls-files', '-z', '--cached', '--others', '--exclude-standard']));
    case 'files': return explicit;
    default: return split(git(root, ['ls-files', '-z']));
  }
}

function readContent(root, mode, rel) {
  if (mode === 'staged') return git(root, ['show', `:${rel}`]);
  const abs = path.resolve(root, rel);
  if (!fs.existsSync(abs) || !fs.statSync(abs).isFile()) return null; // deleted in the working tree
  return fs.readFileSync(abs);
}

function scanRepo(root, mode, explicit = []) {
  const allow = loadAllow(root);
  const results = [];
  let skippedBinary = 0;
  // A file can appear twice in --all (tracked and untracked never overlap, but be safe).
  const files = [...new Set(listFiles(root, mode, explicit).map(f => f.replace(/\\/g, '/')))];
  for (const rel of files) {
    if (SELF_FILES.has(rel)) continue;
    const buf = readContent(root, mode, rel);
    if (buf === null) continue;
    let hits = scanPath(rel);
    if (BINARY_EXT.test(rel) || isBinary(buf)) skippedBinary++;
    else hits = hits.concat(scanText(buf.toString('utf8')));
    for (const h of hits) {
      if (allow.has(`${rel}\t${h.value}`) || allow.has(`*\t${h.value}`)) continue;
      results.push({ file: rel, ...h });
    }
  }
  return { results, scanned: files.length, skippedBinary };
}

function main(argv) {
  let mode = 'tracked';
  const explicit = [];
  for (const a of argv) {
    if (a === '--staged') mode = 'staged';
    else if (a === '--changed') mode = 'changed';
    else if (a === '--all') mode = 'all';
    else if (a === '--tracked') mode = 'tracked';
    else if (a.startsWith('--')) { console.error(`unknown option ${a}`); return 2; }
    else { mode = 'files'; explicit.push(a); }
  }

  const root = git(process.cwd(), ['rev-parse', '--show-toplevel']).toString().trim();
  const { results, scanned, skippedBinary } = scanRepo(root, mode, explicit);

  for (const r of results) {
    console.log(`${r.file}:${r.line}: ${r.rule} ${mask(r.value)}`);
  }
  const counts = {};
  for (const r of results) counts[r.rule] = (counts[r.rule] || 0) + 1;
  const summary = Object.entries(counts).map(([k, v]) => `${k}=${v}`).join(' ') || 'none';
  console.error(`[realdata-scan] ${mode}: ${scanned} file(s), ${skippedBinary} binary skipped, hits: ${summary}`);
  if (results.length > 0) {
    console.error('[realdata-scan] Data from real systems must not be committed. Replace it with made-up values ' +
      '(metering points: 18 digits starting 57 with a WRONG GS1 check digit; customer numbers 800001-800099, templates 800001/800002; fictitious CPR; CVR 10000001-10000199 failing mod-11; contract numbers 10000000-10000999), ' +
      'or add a justified line to .realdata-allow.');
    return 1;
  }
  return 0;
}

module.exports = { scanText, scanPath, mask, scanRepo, gs1CheckDigit, hasValidCheckDigit, cvrMod11Ok };

if (require.main === module) {
  try {
    process.exitCode = main(process.argv.slice(2));
  } catch (e) {
    console.error(`[realdata-scan] error: ${e && e.message ? e.message : String(e)}`);
    process.exitCode = 2;
  }
}
