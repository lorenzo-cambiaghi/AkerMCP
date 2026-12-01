// The frame loop and the page's console, against a window whose frames this test hands out one by one and a clock it
// moves by hand: play, freeze, step, cancel, the game's clock, overlapping scripts, mouse buttons. A file of its own:
// the plug sees a window only if there is one when it loads.
import { test } from 'node:test';
import assert from 'node:assert/strict';

let realNow = 1000;
const nativeQueue = [];
globalThis.performance.now = () => realNow;
const dispatched = [];
class FakeEvent { constructor(type, init) { this.type = type; Object.assign(this, init); } }
const target = { dispatchEvent: (e) => dispatched.push(e) };
globalThis.window = {
  requestAnimationFrame: (cb) => { nativeQueue.push(cb); return nativeQueue.length; },
  cancelAnimationFrame: () => {},
  addEventListener: () => {},
  reportError: (e) => { throw e; },
};
globalThis.document = { activeElement: target, body: target, elementFromPoint: () => target };
globalThis.MouseEvent = FakeEvent;
globalThis.PointerEvent = FakeEvent;
globalThis.KeyboardEvent = FakeEvent;

await import('../src/plug.js');
const P = globalThis.AkerMcpThree._internals;
P.installFrameHook();

/** The browser draws one frame, `ms` after the last. */
function frame(ms = 16) {
  realNow += ms;
  const queued = nativeQueue.splice(0);
  for (const cb of queued) cb(realNow);
}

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
  assert.deepEqual(downs.map((e) => [e.button, e.buttons]), [[2, 2], [1, 4]]);
  assert.equal(downs[0].pointerId, 1);
});
