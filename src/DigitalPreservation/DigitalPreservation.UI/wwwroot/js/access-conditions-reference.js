// The "Try it" panel of the access conditions reference page (issue #536).
//
// accessConditionsExplorer is written by the page (AccessConditionsReference.ExplorerJson). Every
// outcome in it was worked out on the server by the same code that writes METS, so this script
// looks values up and never applies the matrix itself.

function explorerOutcome(explorer, restriction, statement) {
    return explorer.outcomes[restriction]?.[statement] ?? [];
}

// The mods:accessCondition elements a node with these two choices of its own carries after a save.
function explorerMetsLines(explorer, restriction, statement) {
    const lines = [];
    const add = (type, value) => lines.push(`<mods:accessCondition type="${type}">${value}</mods:accessCondition>`);
    if (restriction) add(explorer.restrictionType, restriction);
    if (statement) add(explorer.statementType, statement);
    const rights = statement ? explorer.statements[statement]?.rights : null;
    if (rights) add(explorer.rightsType, rights);
    for (const cell of explorerOutcome(explorer, restriction, statement)) {
        if (cell.value !== null) add(cell.type, cell.value);
    }
    return lines;
}

// The matrix cell for a pair of choices: the row is the restriction, the column the statement's category.
function explorerCellKeys(explorer, restriction, statement) {
    return {
        row: restriction || explorer.noneRow,
        column: statement ? explorer.statements[statement].column : explorer.noneColumn
    };
}

function showDerivedValue(element, cell) {
    const hasValue = cell != null && cell.value !== null;
    element.textContent = hasValue ? cell.label : 'None';
    element.classList.toggle('ac-none', !hasValue);
    element.style.setProperty('--step', hasValue ? cell.step : 0);
    element.style.setProperty('--last-step', hasValue ? Math.max(1, cell.steps - 1) : 1);
}

function showRights(statement) {
    const rights = document.getElementById('explorerRights');
    rights.replaceChildren();
    if (!statement?.rights) {
        rights.textContent = 'None';
        return;
    }
    const link = document.createElement('a');
    link.href = statement.rights;
    link.textContent = statement.rightsLabel ?? statement.rights;
    const uri = document.createElement('span');
    uri.className = 'font-monospace small d-block text-break';
    uri.textContent = statement.rights;
    rights.append(link, uri);
}

function showStatement(statement) {
    document.getElementById('explorerStatementDescription').textContent = statement?.description ?? '';
    document.getElementById('explorerCategory').textContent = statement?.category ? `Category: ${statement.category}` : '';
    showRights(statement);
    document.getElementById('explorerRequiredStatement').textContent = statement?.requiredStatement ?? 'None';
    if (statement?.requiredStatementLabel) {
        document.getElementById('explorerRequiredStatementLabel').textContent = statement.requiredStatementLabel;
    }
}

function showExplorer(explorer) {
    const restriction = document.getElementById('explorerRestriction').value;
    const statementKey = document.getElementById('explorerStatement').value;
    const outcome = explorerOutcome(explorer, restriction, statementKey);

    for (const element of document.querySelectorAll('.ac-derived-value')) {
        showDerivedValue(element, outcome.find(c => c.type === element.dataset.derivedType));
    }
    showStatement(statementKey ? explorer.statements[statementKey] : null);

    const lines = explorerMetsLines(explorer, restriction, statementKey);
    document.getElementById('explorerMets').textContent = lines.length > 0 ? lines.join('\n') : '(no access conditions)';

    const keys = explorerCellKeys(explorer, restriction, statementKey);
    for (const cell of document.querySelectorAll('.ac-matrix td')) {
        cell.classList.toggle('ac-current', cell.dataset.row === keys.row && cell.dataset.column === keys.column);
    }
}

if (typeof document !== 'undefined' && typeof accessConditionsExplorer !== 'undefined' && accessConditionsExplorer) {
    for (const id of ['explorerRestriction', 'explorerStatement']) {
        document.getElementById(id).addEventListener('change', () => showExplorer(accessConditionsExplorer));
    }
    document.getElementById('printAccessConditions')?.addEventListener('click', () => window.print());
    showExplorer(accessConditionsExplorer);
}

// For the Node tests (DigitalPreservation.UI.Tests/js); a browser ignores this.
if (typeof module !== 'undefined') {
    module.exports = { explorerOutcome, explorerMetsLines, explorerCellKeys };
}
