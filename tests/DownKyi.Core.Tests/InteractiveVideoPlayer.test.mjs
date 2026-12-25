import { strict as assert } from 'node:assert';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { createContext, runInContext } from 'node:vm';

const root = new URL('../../src/DownKyi.Core/BiliApi/Video/', import.meta.url);
const source = readFileSync(new URL('InteractiveVideoPlayer.cs', root), 'utf8');
const suffix = source.match(/private const string HtmlSuffix = """\r?\n([\s\S]*?)\r?\n\s*""";/u)?.[1];
assert.ok(suffix?.includes('function loadCurrent('), 'Expected embedded player script');
function script(name) {
    const file = readFileSync(new URL(name + '.cs', root), 'utf8');
    const body = file.match(/const string Script = """\r?\n([\s\S]*?)\r?\n\s*""";/u)?.[1];
    assert.ok(body, name);
    return body;
}
const javascript = [suffix, script('InteractivePanoramaPlayer'), script('InteractiveVideoExtrasPlayer')].join('\n');

function eventTarget() {
    const listeners = new Map();
    return {
        hidden: false, children: [], style: {}, textContent: '',
        addEventListener(key, fn, options) {
            const items = listeners.get(key) || [];
            items.push({fn, once: options?.once});
            listeners.set(key, items);
        },
        emit(key, event = {}) {
            const items = listeners.get(key) || [];
            listeners.set(key, items.filter(item => !item.once));
            for (const item of items) item.fn(event);
        },
        replaceChildren() { this.children = []; },
        append(child) { this.children.push(child); child.remove = () => { this.children = this.children.filter(x => x !== child); }; },
        scrolls: 0, scrollIntoView() { this.scrolls++; },
        classList: {add() {}}, setPointerCapture() {}, removeAttribute(name) { delete this[name]; },
        clientWidth: 640, clientHeight: 360, offsetWidth: 70, readyState: 0, paused: true,
        duration: 10, currentTime: 0, ended: false,
        load() { this.currentTime = 0; this.ended = false; },
        play() { this.paused = false; this.emit('play'); return Promise.resolve(); },
        pause() { this.paused = true; }
    };
}

const variable = { id: '$score', name: 'score', value: 0, shown: false, random: false };
const choice = { text: 'next', condition: ['>', ['v', '$score'], 0], target: 'B',
    isDefault: true, x: null, y: null, actions: [['$score', '+=', 1]] };
const story = { start: 'A', allowProgress: true, allowBacktracking: true,
    version: '1', panorama: false, variables: [variable], nodes: {
        A: { cid: '1', title: 'A', media: 'videos/1.mp4', type: 1, pause: true,
             duration: 5000, startTimeR: 0, choices: [choice] },
        B: { cid: '2', title: 'B', media: 'videos/2.mp4', type: -1, pause: false,
             duration: -1, startTimeR: 0, choices: [] }
    } };

function start(progress, model = story) {
    const elements = new Map();
    const get = id => {
        if (!elements.has(id)) elements.set(id, eventTarget());
        return elements.get(id);
    };
    const timers = new Map(), frames = new Map(), revoked = [], draws = [];
    const doc = Object.assign(eventTarget(), { getElementById: get, createElement: eventTarget, fullscreenEnabled: true,
        exits: 0, exitFullscreen() { this.exits++; this.fullscreenElement = null; return Promise.resolve(); } });
    get('player').requestFullscreen = () => { doc.fullscreenElement = get('player'); return Promise.resolve(); };
    const parameters = {};
    get('panorama').getContext = () => new Proxy({
        getShaderParameter: () => true, getProgramParameter: () => true, getError: () => 0, NO_ERROR: 0,
        getUniformLocation: (_, key) => key, uniform1f: (key, value) => { parameters[key] = value; },
        drawArrays: () => draws.push({...parameters})
    }, {get: (src, k) => src[k] ?? (() => ({}))});
    let now = 100, next = 0, saved = progress && JSON.stringify(progress), writes = 0;
    const ctx = createContext({
        document: doc,
        URL: {createObjectURL: f => 'blob:local/' + f.name + '/' + (++next), revokeObjectURL: s => revoked.push(s)},
        requestAnimationFrame: fn => { next++; frames.set(next, fn); return next; },
        cancelAnimationFrame: id => frames.delete(id),
        location: { href: 'file:///offline/story.html' }, window: eventTarget(),
        localStorage: { getItem: () => saved, setItem: (_, value) => { saved = value; writes++; } },
        setInterval: fn => { next++; timers.set(next, fn); return next; },
        clearInterval: handle => timers.delete(handle),
        performance: { now: () => now }, story: structuredClone(model)
    });
    const read = expression => runInContext(expression, ctx, {timeout: 2000});
    read(javascript);
    return {
        get, video: get('video'), window: ctx.window, read, doc, draws, revoked,
        frame() { const pending = [...frames.values()]; frames.clear(); for (const fn of pending) fn(); },
        supply(...names) { get('panoramaFiles').files = names.map(name => ({name})); get('panoramaFiles').emit('change'); },
        advance(ms) { now += ms; for (const fn of [...timers.values()]) fn(); },
        stored: () => JSON.parse(saved), writeCount: () => writes
    };
}

const prior = {timeline: [{id:'A', position:8, phase:'choices', remaining:800, values:{$score:1}}]};

test('a failed action leaves the original values and other choices usable', () => {
    const model = structuredClone(story);
    model.variables[0].value = 1;
    model.nodes.A.choices.push({...choice, isDefault:false, actions:[['$score','+=',42],['$score','/=',0]]});
    const p = start(null, model);
    p.video.emit('loadedmetadata');
    p.video.emit('ended');
    p.get('choices').children[1].emit('click');
    assert.equal(p.read('values.$score'), 1);
    assert.equal(p.get('choices').children.length, 2);
    p.advance(6000);
    assert.equal(p.read('current.title'), 'A');
    p.get('choices').children[0].emit('click');
    assert.equal(p.read('current.title'), 'B');
    assert.equal(p.read('values.$score'), 2);
});

for (const action of ['play', 'seeking']) {
    test(action + ' dismisses an old paused choice and stops its countdown', () => {
        const p = start(prior);
        p.get('resume').emit('click');
        p.video.emit('loadedmetadata');
        assert.equal(p.get('choices').children.length, 1);
        p.video.currentTime = 1;
        p.video.emit(action);
        p.advance(5000);
        assert.equal(p.read('current.title'), 'A');
        assert.equal(p.get('choices').children.length, 0);
        assert.equal(p.stored().timeline[0].phase, 'video');
    });
}

test('a failed play request for the previous node cannot overwrite a new message', async () => {
    const p = start(null);
    let reject;
    p.video.play = () => new Promise((_, fail) => { reject = fail; });
    p.get('restart').emit('click');
    p.video.emit('loadedmetadata');
    const old = reject;
    p.get('restart').emit('click');
    p.video.emit('error');
    const status = p.get('status').textContent;
    assert.ok(status);
    old(new Error('previous request was aborted'));
    await Promise.resolve();
    assert.equal(p.get('status').textContent, status);
});

test('an ended story remains ended after restoring the last available frame', () => {
    const p = start({timeline: [{id:'B', position:10, phase:'ended', values:{$score:2}}]});
    p.get('resume').emit('click');
    p.video.emit('loadedmetadata');
    p.window.emit('pagehide');
    assert.equal(p.stored().timeline[0].phase, 'ended');
    p.video.currentTime = 0;
    p.video.emit('play');
    p.window.emit('pagehide');
    assert.equal(p.stored().timeline[0].phase, 'video');
    assert.equal(p.get('status').textContent, '');
});

test('a restored paused choice renders subtitles after an asynchronous seek', () => {
    const model = structuredClone(story);
    model.sidecars = {'1':{subtitle:'1\n00:00:07,000 --> 00:00:09,000\nHello', danmaku:[]}};
    const p = start(prior, model);
    p.get('resume').emit('click');
    p.video.seeking = true;
    p.video.emit('loadedmetadata');
    assert.equal(p.get('subtitles').textContent, '');
    p.video.seeking = false;
    p.video.emit('seeked');
    assert.equal(p.get('choices').children.length, 1);
    assert.equal(p.get('subtitles').textContent, 'Hello');
});

test('a panorama drag belongs to one pointer and ends on loss of capture', () => {
    const p = start(null, {...story, panorama:true});
    p.supply('1.mp4', '2.mp4');
    const canvas = p.get('panorama');
    p.video.readyState = 2;
    p.frame();
    canvas.emit('pointerdown', {pointerId:1, clientX:10, clientY:10});
    canvas.emit('pointermove', {pointerId:2, clientX:50, clientY:50});
    p.frame();
    assert.equal(p.draws.length, 1);
    canvas.emit('pointermove', {pointerId:1, clientX:50, clientY:50});
    p.frame();
    assert.equal(p.draws.length, 2);
    canvas.emit('lostpointercapture', {pointerId:1});
    canvas.emit('pointermove', {pointerId:1, clientX:80, clientY:60});
    p.frame();
    assert.equal(p.draws.length, 2);
});

test('losing panorama rendering stops playback and prevents an invisible branch', () => {
    const p = start(prior, {...story, panorama:true});
    p.supply('1.mp4', '2.mp4');
    p.get('resume').emit('click');
    p.video.emit('loadedmetadata');
    p.get('panorama').emit('webglcontextlost', {preventDefault() {}});
    p.advance(1600);
    assert.equal(p.read('current.title'), 'A');
    assert.equal(p.get('panoramaFiles').disabled, true);
    assert.equal(p.video.paused, true);
    assert.equal(p.stored().timeline[0].phase, 'choices');
});
