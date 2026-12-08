// Tests for wwwroot/js/access-conditions-reference.js, the "Try it" panel of the access conditions
// reference page (issue #536). The script applies no matrix rules: the page hands it every outcome
// (AccessConditionsReference.ExplorerJson, tested in C#). These pin what it does with them.
//
// Run from src/DigitalPreservation:  node --test DigitalPreservation.UI.Tests/js/*.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const root = fileURLToPath(new URL('../../', import.meta.url));
const script = readFileSync(root + 'DigitalPreservation.UI/wwwroot/js/access-conditions-reference.js', 'utf8');

// No document and no accessConditionsExplorer: the script defines its functions and wires nothing.
const context = { module: { exports: {} } };
vm.runInNewContext(script, context);
const { explorerOutcome, explorerMetsLines, explorerCellKeys } = context.module.exports;

const tier = (value, step) => ({ type: 'tier', value, label: value === null ? null : `Tier ${value}`, step, steps: 6 });

const explorer = {
    restrictionType: 'restriction on access',
    statementType: 'copyright statement',
    rightsType: 'use and reproduction',
    noneRow: '__none__',
    noneColumn: '__none__',
    statements: {
        'inc-low-risk-orphan-2039': { column: 'low-risk', rights: 'http://rightsstatements.org/vocab/InC-RUU/1.0/' },
        'no-rights': { column: 'high-risk', rights: null }
    },
    outcomes: {
        '': { '': [tier(null, -1)], 'inc-low-risk-orphan-2039': [tier('5', 5)], 'no-rights': [tier('5', 5)] },
        'PA1': { '': [tier('2', 2)], 'inc-low-risk-orphan-2039': [tier('1', 1)], 'no-rights': [tier('2', 2)] }
    }
};

test('both choices give the four elements a save writes, in the order METS carries them', () => {
    assert.deepEqual([...explorerMetsLines(explorer, 'PA1', 'inc-low-risk-orphan-2039')], [
        '<mods:accessCondition type="restriction on access">PA1</mods:accessCondition>',
        '<mods:accessCondition type="copyright statement">inc-low-risk-orphan-2039</mods:accessCondition>',
        '<mods:accessCondition type="use and reproduction">http://rightsstatements.org/vocab/InC-RUU/1.0/</mods:accessCondition>',
        '<mods:accessCondition type="tier">1</mods:accessCondition>'
    ]);
});

test('nothing chosen gives no elements: nothing is derived', () => {
    assert.deepEqual([...explorerMetsLines(explorer, '', '')], []);
});

test('a level with no statement writes the level and the derived value only', () => {
    assert.deepEqual([...explorerMetsLines(explorer, 'PA1', '')], [
        '<mods:accessCondition type="restriction on access">PA1</mods:accessCondition>',
        '<mods:accessCondition type="tier">2</mods:accessCondition>'
    ]);
});

test('a statement with no rights statement writes no use and reproduction element', () => {
    const lines = [...explorerMetsLines(explorer, 'PA1', 'no-rights')];
    assert.equal(lines.some(line => line.includes('use and reproduction')), false);
    assert.equal(lines.length, 3);
});

test('the matrix cell is the level row and the statement\'s category column', () => {
    assert.deepEqual({ ...explorerCellKeys(explorer, 'PA1', 'inc-low-risk-orphan-2039') }, { row: 'PA1', column: 'low-risk' });
    assert.deepEqual({ ...explorerCellKeys(explorer, '', '') }, { row: '__none__', column: '__none__' });
});

test('an outcome that is not in the table is empty, not an error', () => {
    assert.deepEqual([...explorerOutcome(explorer, 'PA9', 'nope')], []);
});
