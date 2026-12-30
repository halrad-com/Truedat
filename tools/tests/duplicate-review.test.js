// Run with node --test tools/tests/duplicate-review.test.js. Exercise the actual
// embedded page, including event handlers and the downloaded playlist.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const program = fs.readFileSync(path.join(__dirname, '../../Truedat/Program.cs'), 'utf8');
const html = program.match(/const string DuplicatesHtmlTemplate = @"([\s\S]+?<\/html>)";/)[1].replace(/""/g, '"');
const script = html.match(/<script>([\s\S]*?)<\/script>/)[1];

function page(storage, provisional, layout) {
    const elements = new Map();
    function element() {
        return {
            children: [], listeners: {}, classList: { toggle() {} },
            set innerHTML(value) { this.children = []; this.markup = value; },
            addEventListener(event, fn) { this.listeners[event] = fn; },
            appendChild(child) { this.children.push(child); },
            click() {}, remove() {}
        };
    }
    function get(id) {
        if (!elements.has(id)) elements.set(id, element());
        return elements.get(id);
    }
    const document = { ...element(), body: element(), createElement: element, getElementById: get };
    function group(id, a, b, keeper, album) {
        const members = [a, b].map((p, i) => ({
            path: p, album, artist: album && 'Y', fileState: 'matched', bestInFolder: true, decisionText: p === keeper ? 'Recommended' : 'Other',
            provisionalRank: provisional ? i + 2 : undefined
        }));
        members.push({ path: 'A/missing' + id, fileState: 'missing', provisionalRank: provisional ? 1 : undefined });
        return { id, tier: 'exact', scope: 'cross-folder', keeper, members };
    }
    const groups = layout ? layout(group) : [
        group(1, 'A/01.mp3', 'B/01 longer.mp3', 'A/01.mp3'),
        group(2, 'A/02 longer.mp3', 'B/02.mp3', 'B/02.mp3')
    ];
    get('data').textContent = JSON.stringify({ moodsFile: 'catalog', provisionalRanking: provisional, groups });
    let download;
    const localStorage = { getItem: k => storage.get(k), setItem: (k, v) => storage.set(k, v) };
    vm.runInNewContext(script, { document, localStorage, Blob, URL: {
        createObjectURL(blob) { download = blob; return 'blob:playlist'; }
    } });
    return {
        click(id) { get(id).listeners.click(); },
        album() { return get('list').children[0].markup; },
        cards() { return get('list').children.map(c => c.markup); },
        chooseTrack(id, file) {
            document.listeners.change({ target: {
                matches: s => s === 'input[type=radio][data-g]', dataset: { g: String(id), p: file }
            } });
        },
        chooseFolder(folder, key = 'a|b') {
            document.listeners.change({ target: {
                matches: s => s === 'input.ckeep', dataset: { key, f: folder }
            } });
        },
        async playlist() {
            get('build').listeners.click();
            return (await download.text()).trim().split(/\r?\n/).slice(1).sort();
        }
    };
}

for (const provisional of [false, true]) {
    const expected = ['A/02 longer.mp3', 'B/01 longer.mp3'];
    test('first visit honors split recommendations, provisional=' + provisional, async () => {
        const view = page(new Map(), provisional);
        assert.deepEqual(await view.playlist(), expected);
        assert.doesNotMatch(view.album(), /class='ckeep'[^>]+checked/);
    });
    test('accept resets an explicit folder choice and survives reload, provisional=' + provisional, async () => {
        const storage = new Map();
        const view = page(storage, provisional);
        view.chooseFolder('a');
        assert.deepEqual(await view.playlist(), ['B/01 longer.mp3', 'B/02.mp3']);
        assert.match(view.album(), /class='ckeep'[^>]+data-f='a' checked/);
        view.chooseTrack(1, 'B/01 longer.mp3');
        assert.deepEqual(await view.playlist(), ['A/01.mp3', 'B/02.mp3']);
        assert.doesNotMatch(view.album(), /class='ckeep'[^>]+checked/);
        assert.deepEqual(await page(storage, provisional).playlist(), ['A/01.mp3', 'B/02.mp3']);
        view.click('accept');
        assert.deepEqual(await view.playlist(), expected);
        assert.doesNotMatch(view.album(), /class='ckeep'[^>]+checked/);
        view.click('mTrack');
        assert.deepEqual(await view.playlist(), expected);
        const reopened = page(storage, provisional);
        assert.deepEqual(await reopened.playlist(), expected);
        reopened.chooseFolder('b');
        assert.deepEqual(await reopened.playlist(), ['A/01.mp3', 'A/02 longer.mp3']);
    });
    test('a chosen folder stays chosen when a track has no copy there, provisional=' + provisional, async () => {
        const view = page(new Map(), provisional, group => [
            group(1, 'A/01.mp3', 'B/01.mp3', 'A/01.mp3', 'X'),
            group(2, 'B/02.mp3', 'C/02.mp3', 'C/02.mp3', 'X')
        ]);
        const key = 'alb:y/x';
        assert.match(view.album(), /Keeping individual tracks from multiple folders/);
        view.chooseFolder('a', key);
        assert.deepEqual(await view.playlist(), ['B/01.mp3', 'B/02.mp3']);
        assert.match(view.album(), /class='ckeep'[^>]+data-f='a' checked/);
        assert.match(view.album(), /1 track has no copy in this folder and keeps its recommended copy/);
        view.chooseFolder('b', key);
        assert.deepEqual(await view.playlist(), ['A/01.mp3', 'C/02.mp3']);
        assert.match(view.album(), /class='ckeep'[^>]+data-f='b' checked/);
        assert.doesNotMatch(view.album(), /no copy in this folder/);
    });
    test('a folder choice replaces the track choices an earlier folder choice made, provisional=' + provisional, async () => {
        const storage = new Map();
        const layout = group => [
            group(1, 'A/01.mp3', 'B/01.mp3', 'A/01.mp3', 'X'),
            group(2, 'B/02.mp3', 'C/02.mp3', 'C/02.mp3', 'X')
        ];
        const key = 'alb:y/x';
        const view = page(storage, provisional, layout);
        view.chooseFolder('b', key);
        assert.deepEqual(await view.playlist(), ['A/01.mp3', 'C/02.mp3']);
        view.chooseFolder('a', key);
        assert.deepEqual(await view.playlist(), ['B/01.mp3', 'B/02.mp3']);
        assert.match(view.album(), /class='ckeep'[^>]+data-f='a' checked/);
        assert.match(view.album(), /1 track has no copy in this folder and keeps its recommended copy/);
        const reopened = page(storage, provisional, layout);
        assert.deepEqual(await reopened.playlist(), ['B/01.mp3', 'B/02.mp3']);
        reopened.chooseTrack(2, 'B/02.mp3');
        assert.deepEqual(await reopened.playlist(), ['B/01.mp3', 'C/02.mp3']);
        assert.doesNotMatch(reopened.album(), /keeps its recommended copy/);
        assert.doesNotMatch(reopened.album(), /class='ckeep'[^>]+checked/);
        reopened.click('accept');
        assert.deepEqual(await reopened.playlist(), ['B/01.mp3', 'B/02.mp3']);
    });
}

test('albums whose names have no Latin letters each open their own track list', () => {
    const view = page(new Map(), false, group => [
        group(1, 'A/01.mp3', 'B/01.mp3', 'A/01.mp3', '\u65e5\u672c'),
        group(2, 'A/02.mp3', 'B/02.mp3', 'A/02.mp3', '\u65e5\u672c'),
        group(3, 'C/01.mp3', 'D/01.mp3', 'C/01.mp3', '\u4e2d\u56fd'),
        group(4, 'C/02.mp3', 'D/02.mp3', 'C/02.mp3', '\u4e2d\u56fd')
    ]);
    const cards = view.cards();
    assert.equal(cards.length, 2);
    const buttons = cards.map(m => m.match(/data-exp='([^']+)'/)[1]);
    assert.equal(new Set(buttons).size, 2, 'each album has its own button target: ' + buttons.join(', '));
    cards.forEach((m, i) => {
        assert.match(m, new RegExp("class='exp' id='" + buttons[i] + "'"));
        assert.match(m, new RegExp("name='f" + buttons[i] + "'"));
    });
});

const preview = fs.readFileSync(path.join(__dirname, '../../Truedat/PreviewWriter.cs'), 'utf8');
for (const [name, source] of [['duplicate review', script], ['preview', preview]]) {
    test('the ' + name + ' page links to a folder with # or ? in its name', () => {
        const folderUrl = vm.runInNewContext('(' + source.match(/^function folderUrl\(p\)\{.*\}$/m)[0].replace(/""/g, '"') + ')');
        const url = new URL(folderUrl('D:\\Music\\#1 Hits?\\100% café'));
        assert.equal(url.hash + url.search, '');
        assert.equal(decodeURIComponent(url.pathname), '/D:/Music/#1 Hits?/100% café');
    });
}
