// node --test tools/realdata-guard/scan-real-data.test.js
// Values that must be flagged are built at run time so this file itself passes the scan.
'use strict';

const test = require('node:test');
const assert = require('node:assert');
const { scanText, scanPath, mask, gs1CheckDigit, cvrMod11Ok } = require('./scan-real-data.js');

const rules = (text) => scanText(text).map(h => h.rule);
const body = (prefix) => prefix + '7'.repeat(17 - prefix.length);
// A metering point with a valid check digit looks real; one with a wrong check digit is made up.
const realLooking = (prefix) => body(prefix) + gs1CheckDigit(body(prefix));
const madeUp = (prefix) => body(prefix) + ((gs1CheckDigit(body(prefix)) + 1) % 10);
const mp = realLooking;

test('GS1 check digit matches the published GS1 example', () => {
  assert.strictEqual(gs1CheckDigit('10614141123456789'), 7);
});

test('metering point with a valid check digit is flagged', () => {
  assert.deepStrictEqual(rules(`"MeteringPointId": "${realLooking('5713131')}"`), ['metering-point']);
  assert.deepStrictEqual(rules(`${realLooking('5713131')}_PT15M`), ['metering-point']);
});

test('metering point with a wrong check digit passes', () => {
  assert.deepStrictEqual(rules(`"MeteringPointId": "${madeUp('5713131')}"`), []);
  assert.deepStrictEqual(rules(`id ${madeUp('5710000')}`), []);
});

test('metering point inside a longer digit run is ignored', () => {
  assert.deepStrictEqual(rules('1' + realLooking('5713131')), []);
  assert.deepStrictEqual(rules(realLooking('5713131') + '1'), []);
});

test('CPR with a valid date is flagged, with or without dash', () => {
  assert.deepStrictEqual(rules('cpr: "' + '150377' + '4321' + '"'), ['cpr']);
  assert.deepStrictEqual(rules('cpr: ' + '150377' + '-' + '4321'), ['cpr']);
});

test('fictitious CPR, invalid dates and other ten-digit runs pass', () => {
  assert.deepStrictEqual(rules('Cpr = "1111110000"'), []);
  assert.deepStrictEqual(rules('1234567890'), []); // month 34
  assert.deepStrictEqual(rules('9f0e1503774321ab'), []); // inside a hash
  assert.deepStrictEqual(rules('0.' + '15037' + '74321'), []); // decimal
  assert.deepStrictEqual(rules('12' + '15037' + '74321'), []); // longer digit run
});

test('customer number in a field or flag is flagged', () => {
  const n = '4' + '05013';
  assert.deepStrictEqual(rules(`AccountNum = "${n}"`), ['customer-number']);
  assert.deepStrictEqual(rules(`"customerNumber": "${n}"`), ['customer-number']);
  assert.deepStrictEqual(rules(`post --account ${n} --env featuretest`), ['customer-number']);
  assert.deepStrictEqual(rules(`"accounts": ["${n}", "${'4' + '46977'}"]`), ['customer-number', 'customer-number']);
  assert.deepStrictEqual(rules(`Account("${n}", "571313199000000040")`), ['customer-number']);
});

test('contract number next to a contract key is flagged unless made up', () => {
  const c = '1' + '0498956';
  assert.deepStrictEqual(rules(`contract: "${c}"`), ['contract-number']);
  assert.deepStrictEqual(rules(`"Contractnum": "${c}"`), ['contract-number']);
  assert.deepStrictEqual(rules(`kontrakt ${c} udløb`), ['contract-number']);
  assert.deepStrictEqual(rules('contract: "10000245", mainRef: "10000999"'), []);
  assert.deepStrictEqual(rules(`"Amount": ${c}`), []);
});

test('accounts passed to test helpers Row/Cust/Cluster/Member are flagged', () => {
  const n = '4' + '05013', m = '4' + '46977';
  assert.deepStrictEqual(rules(`Row("${n}", contract: "10000001")`), ['customer-number']);
  assert.deepStrictEqual(rules(`Cluster("Grp", "800001", "${n}", "${m}")`), ['customer-number', 'customer-number']);
  assert.deepStrictEqual(rules(`Cust("100", "${n}")`), ['customer-number']);
  assert.deepStrictEqual(rules(`new ExcludedCompanyInvoice("${n}", "2", "10000214", "meh")`), ['customer-number']);
  assert.deepStrictEqual(rules(`Cluster("Grp", "800001", "800002"); Row("Label", "x")`), []);
  // named arguments are not accounts
  assert.deepStrictEqual(rules(`Row("800001", contract: "${n}")`), []);
});

test('customer numbers just outside the made-up range are flagged', () => {
  for (const v of ['8000' + '00', '8001' + '00', '9000' + '01']) {
    assert.deepStrictEqual(rules(`CustomerNumber = "${v}"`), ['customer-number']);
  }
});

test('made-up customers and numbers without context pass', () => {
  assert.deepStrictEqual(rules('AccountNum = "800001"; CustomerNumber = "800099"'), []);
  assert.deepStrictEqual(rules('"Amount": ' + '4' + '05013'), []);
  assert.deepStrictEqual(rules('BankAccountNumber = "0001234567"'), []);
});

test('seed folder named after a real account is flagged', () => {
  assert.strictEqual(scanPath('tests/Fixtures/SeedData/' + '4' + '05013' + '/xellent.json').length, 1);
  assert.strictEqual(scanPath('tests/Fixtures/SeedData/800001/xellent.json').length, 0);
  assert.strictEqual(scanPath(`Goldens/${realLooking('5713131')}/hour.json`).length, 1);
  assert.strictEqual(scanPath(`Goldens/${madeUp('5713131')}/hour.json`).length, 0);
});

// First 8-digit number from start that passes (or fails) mod-11, built at run time.
const cvrFrom = (start, pass) => { for (let n = start; ; n++) { const v = String(n); if (cvrMod11Ok(v) === pass) return v; } };

test('CVR next to a CVR or VAT field is flagged unless made up', () => {
  const real = cvrFrom(30000000, true);
  assert.deepStrictEqual(scanText('cvr: "' + real + '"').map(h => h.rule), ['cvr']);
  assert.strictEqual(scanText('"VatIdentificationNumber": "' + real + '"').length, 1);
  assert.strictEqual(scanText('Companyregnum = DK' + real).length, 1);
  // a real-looking CVR in the made-up range still fails if it passes mod-11
  assert.strictEqual(scanText('cvr: "' + cvrFrom(10000001, true) + '"').length, 1);
  // outside the range, even a mod-11 failure is flagged
  assert.strictEqual(scanText('cvr: "' + cvrFrom(10000200, false) + '"').length, 1);
});

test('made-up CVR and numbers without CVR context pass', () => {
  assert.strictEqual(scanText('cvr: "' + cvrFrom(10000001, false) + '"').length, 0);
  assert.strictEqual(scanText('Cvr: "' + cvrFrom(10000150, false) + '"').length, 0);
  assert.strictEqual(scanText('cvr: "87654321"').length, 0);
  assert.strictEqual(scanText('invoice: "' + cvrFrom(30000000, true) + '"').length, 0);
});

test('mask keeps only the first four digits', () => {
  assert.strictEqual(mask(mp('5713131')), '5713***');
});
