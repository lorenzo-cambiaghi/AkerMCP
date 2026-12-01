// The frame loop and the page's console, against a window whose frames this test hands out one by one and a clock it
// moves by hand: play, freeze, step, cancel, the game's clock, overlapping scripts, mouse buttons. A file of its own:
// the plug sees a window only if there is one when it loads.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import * as THREE from 'three';

let realNow = 1000;
const nativeQueue = new Map(); // the browser's own frame callbacks, by its own ids
let nativeId = 0;
const nativeCancelled = [];
globalThis.performance.now = () => realNow;
const dispatched = [];
class FakeEvent { constructor(type, init) { this.type = type; Object.assign(this, init); } }
const target = { dispatchEvent: (e) => dispatched.push(e) };
const win = new EventTarget();
Object.assign(win, {
  requestAnimationFrame: (cb) => { nativeQueue.set(++nativeId, cb); return nativeId; },
  cancelAnimationFrame: (id) => { nativeCancelled.push(id); nativeQueue.delete(id); },
  reportError: (e) => { throw e; },
});
globalThis.window = win;
globalThis.document = { activeElement: target, body: target, elementFromPoint: () => target, addEventListener: () => {}, documentElement: null };
globalThis.MouseEvent = FakeEvent;
globalThis.PointerEvent = FakeEvent;
globalThis.KeyboardEvent = FakeEvent;
// The plug takes the WebSocket there is when it loads: this one, which counts what is opened.
const sockets = [];
class FakeSocket {
  constructor(url) { this.url = url; this.readyState = 0; sockets.push(this); setTimeout(() => { if (this.readyState === 0) { this.readyState = 1; this.onopen && this.onopen(); } }, 0); }
  send(text) { (this.sent || (this.sent = [])).push(JSON.parse(text)); }
  close() { this.readyState = 3; }
}
globalThis.WebSocket = FakeSocket;

// A frame the page asked for before the plug was there: the browser's own id, which the plug must not swallow.
const earlyId = window.requestAnimationFrame(() => {});

await import('../src/plug.js');
const P = globalThis.AkerMcpThree._internals;
P.installFrameHook();

/** The browser draws one frame, `ms` after the last. */
function frame(ms = 16) {
  realNow += ms;
  const queued = Array.from(nativeQueue.values());
  nativeQueue.clear();
  for (const cb of queued) cb(realNow);
}

const tick = () => new Promise((r) => setTimeout(r, 5));

test('a callback cancelled by an earlier one in the same frame does not run', () => {
  let bRuns = 0;
  const ids = {};
  window.requestAnimationFrame(() => window.cancelAnimationFrame(ids.b)); // A, first in the frame, stops B
  ids.b = window.requestAnimationFrame(() => { bRuns++; });              // B, in the same frame after A
  frame();
  assert.equal(bRuns, 0);
});

test('frozen, the game\'s clock stands still; a stepped frame moves it by 1/60 s; resumed, it takes up where it stood', async () => {
  const times = [];
  const loop = (t) => { times.push(t); window.requestAnimationFrame(loop); };
  window.requestAnimationFrame(loop);
  frame(16);
  P.setRunning(false, false); // exit_play
  const frozenAt = P.gameNow();
  realNow += 5000; // five seconds frozen
  assert.equal(P.gameNow(), frozenAt);
  assert.equal(performance.now(), frozenAt, 'the page\'s own clock is the game\'s');
  const stepping = P.step(3);
  frame(16); frame(16); frame(16);
  await stepping;
  assert.ok(Math.abs(P.gameNow() - (frozenAt + 3 * 1000 / 60)) < 1e-6, `${P.gameNow() - frozenAt}`);
  const atResume = P.gameNow();
  P.setRunning(true, false);
  frame(16);
  const last = times[times.length - 1];
  assert.ok(last - atResume < 20, `the first frame after resuming is ${last - atResume} ms after the last stepped one`);
});

// The frames of a long step come in real time: 400 of them take seven seconds at 60 fps, more on a slow page. A step
// that gave up after five seconds stopped short and answered as if it had finished.
test('a step of 400 frames runs 400 however long they take to come, and two steps add up', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  P.setRunning(false, false);
  window.requestAnimationFrame(function loop() { window.requestAnimationFrame(loop); });
  const before = P.frames.frameCount;
  let done = false;
  const steps = Promise.all([P.step(400), P.step(5)]).then(() => { done = true; });
  for (let i = 0; i < 200; i++) frame(16);
  t.mock.timers.tick(30_000); // thirty seconds of a slow page in the middle
  await Promise.resolve();
  assert.equal(done, false, 'not answered before its frames');
  for (let i = 0; i < 220; i++) frame(16);
  await steps;
  assert.equal(P.frames.frameCount - before, 405);
  P.setRunning(true, false);
});

// console.log is the page's, one for all: a line goes to every script running when it is written. What must not happen
// is a script's collector outliving it, as it did when each one wrapped console.log and put back what it found.
test('overlapping scripts: console.log reaches the scripts running at that moment, and none once they end', async () => {
  const ctx = { scene: { children: [], traverse() {}, getObjectByName() { return null; } }, camera: null, renderer: null, THREE: null, threeReady: Promise.resolve() };
  // A starts, B starts, A ends first, then B: the order in which putting back "what one found" left A's wrapper as the
  // page's console.log for good.
  let releaseA, releaseB;
  globalThis.__gateA = new Promise((r) => { releaseA = r; });
  globalThis.__gateB = new Promise((r) => { releaseB = r; });
  const a = P.runExecute(ctx, 'console.log("from a"); await globalThis.__gateA; return 1', 2000);
  const b = P.runExecute(ctx, 'console.log("from b"); await globalThis.__gateB; console.log("b again"); return 2', 2000);
  await new Promise((r) => setTimeout(r, 10));
  releaseA();
  const ra = await a;
  releaseB();
  const rb = await b;
  assert.equal(ra.output, 'from a\nfrom b');
  assert.equal(rb.output, 'from b\nb again');
  assert.equal(P.scriptsCollecting(), 0, 'no script collects once all have ended');
  const later = await P.runExecute(ctx, 'console.log("later"); 1', 2000);
  assert.equal(later.output, 'later');
});

test('mouse buttons: the pressed one by number, the held set as a mask', async () => {
  dispatched.length = 0;
  await P.sendInput({ renderer: null }, [{ type: 'mouse_button', button: 'right' }, { type: 'mouse_button', button: 'middle' }]);
  const downs = dispatched.filter((e) => e.type === 'pointerdown');
  assert.deepEqual(downs.map((e) => [e.button, e.buttons]), [[2, 2], [1, 6]], 'right, then middle with right still held');
  await P.sendInput({ renderer: null }, [{ type: 'mouse_button', button: 'right', pressed: false }, { type: 'mouse_button', button: 'middle', pressed: false }]);
  dispatched.length = 0;
  await P.sendInput({ renderer: null }, [{ type: 'mouse_button', button: 'left' }, { type: 'mouse_move', x: 10, y: 10 }, { type: 'mouse_button', button: 'left', pressed: false }, { type: 'mouse_button', button: 'right' }, { type: 'mouse_button', button: 'right', pressed: false }]);
  const moves = dispatched.filter((e) => e.type === 'pointermove');
  assert.equal(moves[0].buttons, 1, 'a drag carries the button it holds');
  assert.equal(dispatched.filter((e) => e.type === 'click').length, 1, 'a click from the left button only');
  assert.equal(downs[0].pointerId, 1);
});

test('a step under way when play resumes ends there, leaving nothing to run later', async () => {
  P.setRunning(false, false);
  window.requestAnimationFrame(function loop() { window.requestAnimationFrame(loop); });
  let ended = false;
  P.step(10).then(() => { ended = true; });
  frame(); frame();
  P.setRunning(true, false); // enter_play halfway
  assert.equal(P.frames.stepBudget, 0, 'no frames of the step left over');
  await tick();
  assert.equal(ended, true, 'answered at once, not when its timer runs out');
  P.setRunning(false, false); // exit_play again: nothing left of the step may run
  const before = P.frames.frameCount;
  frame(); frame(); frame();
  assert.equal(P.frames.frameCount, before);
  P.setRunning(true, false);
});

test('a frame the page asked for before the plug was there can still be cancelled', () => {
  window.cancelAnimationFrame(earlyId);
  assert.ok(nativeCancelled.includes(earlyId));
});

test('set_property refuses "." and a non-number, keeps an Euler\'s order and a colour\'s other channels', () => {
  const obj = new THREE.Mesh(new THREE.BoxGeometry(), new THREE.MeshStandardMaterial({ color: '#336699' }));
  assert.throws(() => P.parseProperty('.'), /property path is needed/);
  assert.throws(() => P.assign(null, obj, 'position', [1, 'two', 3], 'position'), /not a number/);
  P.assign(null, obj, 'rotation', [0.1, 0.2, 0.3, 'YXZ'], 'rotation');
  assert.equal(obj.rotation.order, 'YXZ');
  P.assign(null, obj.material, 'color', { r: 1 }, 'material.color');
  assert.equal(obj.material.color.getHexString(), 'ff6699');
});

/** A renderer that announces itself as three.js's do, and remembers where it draws. */
function fakeRenderer() {
  const r = {
    isWebGLRenderer: true,
    domElement: { toDataURL: () => 'data:image/png;base64,' },
    target: null,
    drawn: [],
    getRenderTarget() { return this.target; },
    setRenderTarget(t) { this.target = t; },
    render(scene) { this.drawn.push(scene); },
  };
  window.__THREE_DEVTOOLS__.dispatchEvent(new CustomEvent('observe', { detail: r }));
  return r;
}

test('autoAttach: the game drawn only through post-processing, not the environment PMREMGenerator drew first', async () => {
  globalThis.AkerMcpThree.autoAttach({ url: 'ws://127.0.0.1:1/?token=t', project: null });
  const r = fakeRenderer();
  const camera = new THREE.PerspectiveCamera();
  const environment = new THREE.Scene();
  const game = new THREE.Scene();
  r.target = {};
  for (let i = 0; i < 36; i++) r.render(environment, camera); // the six faces, then the blur passes
  window.requestAnimationFrame(function loop() {
    r.target = {};
    r.render(game, camera); // a RenderPass
    r.target = null;
    r.render(new THREE.Mesh(), camera); // the final full-screen pass: a mesh, not a scene
    window.requestAnimationFrame(loop);
  });
  for (let i = 0; i < 12; i++) frame();
  await tick();
  const handle = globalThis.AkerMcpThree._internals.current();
  assert.ok(handle, 'attached');
  assert.equal(handle.scene, game);
});

test('autoAttach follows the game to its next scene, and not to a HUD drawn over it', async () => {
  const handle = () => globalThis.AkerMcpThree._internals.current();
  const r = handle().renderer;
  const camera = new THREE.PerspectiveCamera();
  const game = handle().scene;
  const hud = new THREE.Scene();
  r.target = null;
  for (let i = 0; i < 40; i++) { r.render(game, camera); r.render(hud, camera); }
  assert.equal(handle().scene, game, 'a HUD over the game every frame');
  const level = new THREE.Scene();
  for (let i = 0; i < 30; i++) r.render(level, camera);
  await tick();
  assert.equal(handle().scene, level, 'the menu gone, the level drawn instead');
});

test('a page restored from the back/forward cache: one new connection, and the old close cannot open a third', async () => {
  const before = sockets.length;
  const old = sockets[sockets.length - 1];
  window.dispatchEvent(new Event('pagehide'));
  window.dispatchEvent(Object.assign(new Event('pageshow'), { persisted: true }));
  await tick();
  assert.equal(sockets.length, before + 1, 'reconnected once');
  const fresh = sockets[sockets.length - 1];
  fresh.onmessage({ data: JSON.stringify({ jsonrpc: '2.0', id: 'hello', result: { protocol: 1 } }) });
  old.onclose && old.onclose(); // the old socket's close arrives late
  console.error('written after the late close');
  await new Promise((r) => setTimeout(r, 700)); // past the first retry delay
  assert.equal(sockets.length, before + 1, 'and only once');
  assert.ok((fresh.sent || []).some((m) => m.method === 'log' && m.params.message.includes('after the late close')),
    'the page\'s console still reaches the bridge through the new connection');
});
