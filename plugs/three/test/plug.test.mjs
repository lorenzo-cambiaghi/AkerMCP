// The plug's mechanisms against a real three.js scene, without a browser: paths, values, the declared surface, the
// bridge's requests, execute and evaluate, and the hello it sends. Run with `npm test`.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import * as THREE from 'three';
import '../src/plug.js';

const { attach, _internals: P } = globalThis.AkerMcpThree;

function world() {
  const scene = new THREE.Scene();
  const player = new THREE.Mesh(new THREE.BoxGeometry(), new THREE.MeshStandardMaterial({ color: '#ff8000' }));
  player.name = 'Player';
  player.jump = function (height) { this.position.y += height; return this.position.y; };
  const gun = new THREE.Group();
  gun.name = 'Gun';
  player.add(gun);
  scene.add(player);
  const coins = new THREE.Group();
  coins.name = 'Coins';
  for (let i = 0; i < 3; i++) { const c = new THREE.Mesh(); c.name = 'Coin'; c.position.x = i; coins.add(c); }
  scene.add(coins);
  const unnamed = new THREE.PointLight();
  scene.add(unnamed);
  const hidden = new THREE.Group();
  hidden.name = 'Hidden';
  hidden.visible = false;
  hidden.add(Object.assign(new THREE.Mesh(), { name: 'Inside' }));
  scene.add(hidden);
  const camera = new THREE.PerspectiveCamera();
  camera.name = 'Camera';
  const ctx = { scene, camera, renderer: null, THREE, threeReady: Promise.resolve(), lastScene: null, lastCamera: null, renderCount: 0 };
  return { ctx, scene, player, gun, coins, unnamed, camera, handlers: P.createHandlers(ctx) };
}

test('paths: names, siblings as Name[i], unnamed by type, the detached camera as a root, the scene as /', () => {
  const { ctx, player, gun, coins, unnamed, camera } = world();
  assert.equal(P.pathOf(ctx, gun), '/Player/Gun');
  assert.deepEqual(coins.children.map((c) => P.pathOf(ctx, c)), ['/Coins/Coin[0]', '/Coins/Coin[1]', '/Coins/Coin[2]']);
  assert.equal(P.pathOf(ctx, unnamed), '/PointLight');
  assert.equal(P.pathOf(ctx, camera), '/Camera');
  assert.equal(P.resolve(ctx, '/'), ctx.scene);
  assert.equal(P.resolve(ctx, '/Coins/Coin[2]'), coins.children[2]);
  assert.equal(P.resolve(ctx, '/Coins/Coin'), coins.children[0], 'a bare name among several is the first');
  assert.equal(P.resolve(ctx, '/Camera'), camera);
  assert.equal(P.resolve(ctx, '#' + player.uuid), player);
  assert.equal(P.resolve(ctx, '/Player/Nope'), null);
});

test('values: colours as sRGB hex, vectors as objects, objects as paths, cycles cut', () => {
  const { ctx, player } = world();
  assert.equal(P.toJson(ctx, player.material.color), '#ff8000');
  assert.deepEqual(P.toJson(ctx, new THREE.Vector3(1, 2, 3)), { x: 1, y: 2, z: 3 });
  assert.deepEqual(P.toJson(ctx, player), { path: '/Player', name: 'Player', type: 'Mesh' });
  const loop = { a: 1 };
  loop.self = loop;
  assert.deepEqual(P.toJson(ctx, loop), { a: 1, self: '[circular]' });
});

test('set_property: into the three.js value already there, refusing a value of the wrong kind', async () => {
  const { handlers, player } = world();
  await handlers['node.set']({ path: '/Player', property: 'position', value: { x: 5, y: 6, z: 7 } });
  assert.deepEqual(player.position.toArray(), [5, 6, 7]);
  await handlers['node.set']({ path: '/Player', property: 'position.y', value: 1.5 });
  assert.equal(player.position.y, 1.5);
  await handlers['node.set']({ path: '/Player', property: 'material.color', value: '#00ff00' });
  assert.equal(player.material.color.getHexString(), '00ff00');
  await handlers['node.set']({ path: '/Player', property: 'material.color', value: { r: 0, g: 0, b: 1 } });
  assert.equal(player.material.color.getHexString(), '0000ff');
  assert.throws(() => handlers['node.set']({ path: '/Player', property: 'visible', value: 'yes' }), /true or false/);
  assert.throws(() => handlers['node.set']({ path: '/Player', property: 'position', value: 3 }), /Vector3/);
  await handlers['node.set']({ path: '/Player', property: 'userData.speed', value: 4 });
  assert.equal(player.userData.speed, 4);
  assert.deepEqual(await handlers['node.get']({ path: '/Player', property: 'position' }), { x: 5, y: 1.5, z: 7 });
  assert.throws(() => handlers['node.get']({ path: '/Player', property: 'nothing' }), /no property/);
});

test('the declared surface: transform and material properties, the game\'s methods and three\'s useful ones', async () => {
  const { handlers } = world();
  const props = await handlers['node.properties']({ path: '/Player' });
  const byName = Object.fromEntries(props.map((p) => [p.name, p]));
  assert.deepEqual(byName.position.value, { x: 0, y: 0, z: 0 });
  assert.equal(byName['material.color'].value, '#ff8000');
  assert.equal(byName['material.color'].type, 'Color');
  assert.ok(!props.some((p) => p.name.startsWith('material.stencil')), 'render-state plumbing is left out');
  const methods = (await handlers['node.methods']({ path: '/Player' })).map((m) => m.name);
  assert.ok(methods.includes('jump') && methods.includes('lookAt'), methods.join(', '));
  const comps = await handlers['node.components']({ path: '/Player' });
  assert.deepEqual(comps.map((c) => c.name), ['geometry', 'material']);
  assert.equal(await handlers['node.call']({ path: '/Player', method: 'jump', args: [2] }), 2);
});

test('query: by name pattern, by type, hidden objects only when asked', async () => {
  const { handlers } = world();
  const coins = await handlers['scene.query']({ name: 'Co*', type: 'Mesh' });
  assert.deepEqual(coins.map((n) => n.path), ['/Coins/Coin[0]', '/Coins/Coin[1]', '/Coins/Coin[2]']);
  assert.equal((await handlers['scene.query']({ name: 'Inside' })).length, 0);
  assert.equal((await handlers['scene.query']({ name: 'Inside', includeInactive: true })).length, 1);
  const lights = await handlers['scene.query']({ type: 'Light' });
  assert.deepEqual(lights.map((n) => n.path), ['/PointLight']);
});

test('evaluate: every expression on its own, a failing one is its own error', () => {
  const { ctx, player } = world();
  player.position.y = 3;
  const values = P.runEvaluate(ctx, ['find("/Player").position.y', 'nope()', 'find("Gun").parent.name', 'Promise.resolve(1)']);
  assert.deepEqual(values[0], { value: 3 });
  assert.match(values[1].error, /ReferenceError/);
  assert.deepEqual(values[2], { value: 'Player' });
  assert.match(values[3].error, /asynchronous/);
});

test('execute: a bare expression returns its value, a body runs, a throw is a failure, a hang is a timeout', async () => {
  const { ctx } = world();
  assert.equal((await P.runExecute(ctx, 'scene.children.length', 1000)).returnValue, 4);
  const body = await P.runExecute(ctx, 'const p = find("Player"); log("found", p.name); return p.position;', 1000);
  assert.deepEqual(body.returnValue, { x: 0, y: 0, z: 0 });
  assert.equal(body.output, 'found Player');
  const fail = await P.runExecute(ctx, 'throw new TypeError("boom")', 1000);
  assert.equal(fail.success, false);
  assert.equal(fail.error, 'TypeError: boom');
  const slow = await P.runExecute(ctx, 'await new Promise(() => {})', 100);
  assert.equal(slow.success, false);
  assert.match(slow.error, /did not finish/);
});

test('keys: canonical names as key, code and keyCode', () => {
  assert.deepEqual(P.keyOf('Space'), [' ', 'Space', 32]);
  assert.deepEqual(P.keyOf('Up'), ['ArrowUp', 'ArrowUp', 38]);
  assert.deepEqual(P.keyOf('W'), ['w', 'KeyW', 87]);
  assert.deepEqual(P.keyOf('5'), ['5', 'Digit5', 53]);
  assert.deepEqual(P.keyOf('F2'), ['F2', 'F2', 113]);
  assert.equal(P.keyOf('NoSuchKey'), null);
});

test('attach: the hello says engine, revision, language and capabilities; requests are answered, unknown ones refused', async () => {
  const { scene, camera } = world();
  const sent = [];
  let socket;
  class FakeSocket {
    constructor(url) { this.url = url; this.readyState = 0; socket = this; setTimeout(() => { this.readyState = 1; this.onopen(); }, 0); }
    send(text) { sent.push(JSON.parse(text)); }
    close() { this.readyState = 3; }
  }
  const handle = attach({ scene, camera, renderer: null, THREE, url: 'ws://127.0.0.1:1/?token=t', WebSocket: FakeSocket, project: '/games/app' });
  await new Promise((r) => setTimeout(r, 20));
  const hello = sent.find((m) => m.method === 'hello');
  assert.equal(hello.params.engine, 'three.js');
  assert.equal(hello.params.version, `r${THREE.REVISION}`);
  assert.equal(hello.params.language, 'javascript');
  assert.ok(hello.params.capabilities.includes('execute'));
  assert.equal(hello.params.assets, 'public/aker');
  socket.onmessage({ data: JSON.stringify({ jsonrpc: '2.0', id: 'hello', result: { protocol: 1 } }) });
  await socket.onmessage({ data: JSON.stringify({ jsonrpc: '2.0', id: 7, method: 'scene.node', params: { path: '/Player/Gun' } }) });
  await socket.onmessage({ data: JSON.stringify({ jsonrpc: '2.0', id: 8, method: 'no.such', params: {} }) });
  assert.deepEqual(sent.find((m) => m.id === 7).result, { path: '/Player/Gun', name: 'Gun', type: 'Group' });
  assert.equal(sent.find((m) => m.id === 8).error.code, -32601);
  handle.detach();
});
