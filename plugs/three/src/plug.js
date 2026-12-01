// AkerMCP plug for three.js: the engine side of `aker-mcp remote` (protocol: docs/remote.md in the AkerMCP repository).
//
// One file that works both as a classic script (`aker-mcp three` injects it into the page before the app runs) and as
// a side-effect module (src/index.js imports it for attach()). It defines globalThis.AkerMcpThree and nothing else.
// Development only: whoever holds the bridge's token can run any JavaScript in the page.
(function (global) {
  'use strict';

  const PROTOCOL = 1;
  const PLUG_VERSION = '0.1.0';
  const AsyncFunction = Object.getPrototypeOf(async function () { /* */ }).constructor;
  const hasWindow = typeof window !== 'undefined' && typeof document !== 'undefined';
  // Taken when the plug loads (before the app, with aker-mcp three): a WebSocket the app wraps later, for monitoring
  // or session replay, never sees the bridge's address and its token.
  const NativeWebSocket = global.WebSocket;

  // ---------------------------------------------------------------------------------------------------------------
  // Values: three.js objects to JSON and back.
  // ---------------------------------------------------------------------------------------------------------------

  const VALUE_FLAGS = ['isColor', 'isVector2', 'isVector3', 'isVector4', 'isEuler', 'isQuaternion'];

  function valueTypeOf(v) {
    if (v == null || typeof v !== 'object') return null;
    for (const flag of VALUE_FLAGS) if (v[flag] === true) return flag.slice(2);
    return null;
  }

  /** A three.js value as the JSON the AI reads: colours as "#rrggbb" (sRGB), vectors as {x,y,z}, objects as paths. */
  function toJson(ctx, v, depth, seen) {
    depth = depth || 0;
    if (v === undefined || v === null) return null;
    switch (typeof v) {
      case 'number': return Number.isFinite(v) ? v : String(v);
      case 'string': case 'boolean': return v;
      case 'bigint': return String(v);
      case 'function': return `[function ${v.name || 'anonymous'}]`;
      case 'symbol': return String(v);
    }
    if (v.isColor) return '#' + v.getHexString();
    if (v.isVector2) return { x: v.x, y: v.y };
    if (v.isVector3) return { x: v.x, y: v.y, z: v.z };
    if (v.isVector4 || v.isQuaternion) return { x: v.x, y: v.y, z: v.z, w: v.w };
    if (v.isEuler) return { x: v.x, y: v.y, z: v.z, order: v.order };
    if (v.isMatrix3 || v.isMatrix4) return Array.from(v.elements);
    if (v.isObject3D) return { path: ctx ? pathOf(ctx, v) : null, name: v.name || v.type, type: v.type };
    if (v.isMaterial || v.isTexture || v.isBufferGeometry) return { type: v.type || v.constructor.name, name: v.name || '', uuid: v.uuid };
    if (typeof v.then === 'function') return '[Promise]';
    if (v instanceof Error) return { error: `${v.name}: ${v.message}` };
    if (typeof DataView !== 'undefined' && v instanceof DataView) return `[DataView of ${v.byteLength} bytes]`;
    if (hasWindow && typeof Node !== 'undefined' && v instanceof Node) return { element: v.nodeName ? v.nodeName.toLowerCase() : 'node' };
    seen = seen || new Set();
    if (seen.has(v)) return '[circular]';
    if (depth >= 4) return Array.isArray(v) ? `[array of ${v.length}]` : '[object]';
    seen.add(v);
    try {
      if (Array.isArray(v) || ArrayBuffer.isView(v)) {
        const list = Array.from(v.length > 1000 ? v.slice(0, 1000) : v).map((x) => toJson(ctx, x, depth + 1, seen));
        if (v.length > 1000) list.push(`[${v.length - 1000} more]`);
        return list;
      }
      if (v instanceof Map) return Array.from(v.entries()).slice(0, 1000).map(([k, x]) => [toJson(ctx, k, depth + 1, seen), toJson(ctx, x, depth + 1, seen)]);
      if (v instanceof Set) return Array.from(v).slice(0, 1000).map((x) => toJson(ctx, x, depth + 1, seen));
      const out = {};
      let n = 0;
      for (const key of Object.keys(v)) {
        if (n++ >= 200) { out['…'] = `${Object.keys(v).length - 200} more keys`; break; }
        try { out[key] = toJson(ctx, v[key], depth + 1, seen); }
        catch (e) { out[key] = `[unreadable: ${e && e.message ? e.message : e}]`; }
      }
      return out;
    } finally {
      seen.delete(v);
    }
  }

  function typeNameOf(v) {
    if (v === null || v === undefined) return 'any';
    const vt = valueTypeOf(v);
    if (vt) return vt;
    if (typeof v === 'object') return v.type || (v.constructor && v.constructor.name) || 'object';
    return typeof v;
  }

  /** Writes a JSON value into parent[key], into the three.js value already there when there is one. */
  function assign(ctx, parent, key, value, label) {
    const current = parent[key];
    if (current && current.isColor) {
      if (typeof value === 'string' || typeof value === 'number') current.set(value);
      else if (value && typeof value === 'object' && ('r' in value || 'g' in value || 'b' in value)) {
        // A channel left out keeps its value (in sRGB, as read): {r:1} is not {r:1, g:NaN, b:NaN}.
        const now = {};
        current.getRGB(now, 'srgb');
        const channel = (c) => {
          if (!(c in value)) return now[c];
          const n = Number(value[c]);
          if (!Number.isFinite(n)) throw new Error(`${label}.${c} must be a number in 0..1`);
          return n;
        };
        current.setRGB(channel('r'), channel('g'), channel('b'), 'srgb');
      }
      else throw new Error(`${label} is a Color: give "#rrggbb", a CSS colour name, a number or {r,g,b} in 0..1`);
      return;
    }
    const vt = valueTypeOf(current);
    if (vt) {
      if (Array.isArray(value)) {
        // [x, y, z] (and an Euler's order as a string after them): every number a number, or nothing is written.
        const numbers = vt === 'Euler' && typeof value[value.length - 1] === 'string' ? value.slice(0, -1) : value;
        if (numbers.some((n) => typeof n !== 'number' || !Number.isFinite(n))) throw new Error(`${label}: ${JSON.stringify(value)} holds something that is not a number`);
        current.fromArray(value);
        return;
      }
      if (!value || typeof value !== 'object') throw new Error(`${label} is a ${vt}: give an object such as {"x":1,"y":2,"z":3}`);
      for (const axis of ['x', 'y', 'z', 'w']) {
        if (axis in value && axis in current) {
          const n = Number(value[axis]);
          if (!Number.isFinite(n)) throw new Error(`${label}.${axis} must be a number`);
          current[axis] = n;
        }
      }
      if (vt === 'Euler' && typeof value.order === 'string') current.order = value.order;
      return;
    }
    if (typeof current === 'number') {
      if (typeof value !== 'number') throw new Error(`${label} is a number, not ${JSON.stringify(value)}`);
      parent[key] = value;
      return;
    }
    if (typeof current === 'boolean') {
      if (typeof value !== 'boolean') throw new Error(`${label} is true or false, not ${JSON.stringify(value)}`);
      parent[key] = value;
      return;
    }
    if (typeof current === 'string') {
      if (typeof value !== 'string') throw new Error(`${label} is a string, not ${JSON.stringify(value)}`);
      parent[key] = value;
      return;
    }
    if (typeof current === 'function') throw new Error(`${label} is a method: call it with call_method`);
    if (current && (current.isObject3D || current.isMaterial || current.isTexture || current.isBufferGeometry))
      throw new Error(`${label} is a ${typeNameOf(current)}: change it with execute`);
    // A colour where there was none (scene.background = null): a new THREE.Color.
    if (current == null && typeof value === 'string' && /^(background|color)$/i.test(String(key)) && ctx && ctx.THREE) {
      parent[key] = new ctx.THREE.Color(value);
      return;
    }
    // Anything else (userData, a field the game reads): the JSON as it is.
    parent[key] = value === null ? null : JSON.parse(JSON.stringify(value));
  }

  // ---------------------------------------------------------------------------------------------------------------
  // Scene paths: "/Player/Gun", siblings that share a name as Name[i], unnamed objects by their type.
  // ---------------------------------------------------------------------------------------------------------------

  function baseSegment(obj) {
    return String(obj.name || obj.type || 'Object3D').replace(/\//g, '_');
  }

  /** The segment of each object in a list of siblings: Name, or Name[i] for every one that shares its name. */
  function segmentsOf(list) {
    const counts = new Map();
    for (const o of list) counts.set(baseSegment(o), (counts.get(baseSegment(o)) || 0) + 1);
    const seen = new Map();
    return list.map((o) => {
      const base = baseSegment(o);
      if (counts.get(base) === 1) return base;
      const i = seen.get(base) || 0;
      seen.set(base, i + 1);
      return `${base}[${i}]`;
    });
  }

  /** The scene's children, and the camera when it is not in the scene (it often is not). */
  function rootsOf(ctx) {
    const roots = ctx.scene.children.slice();
    if (ctx.camera && !isInScene(ctx, ctx.camera)) roots.push(ctx.camera);
    return roots;
  }

  function isInScene(ctx, obj) {
    for (let o = obj; o; o = o.parent) if (o === ctx.scene) return true;
    return false;
  }

  function pathOf(ctx, obj) {
    if (obj === ctx.scene) return '/';
    const parts = [];
    let o = obj;
    while (o && o !== ctx.scene) {
      const parent = o.parent && o.parent !== ctx.scene ? o.parent : null;
      const siblings = parent ? parent.children : rootsOf(ctx);
      const index = siblings.indexOf(o);
      if (index < 0) return '#' + obj.uuid; // not in this scene
      parts.unshift(segmentsOf(siblings)[index]);
      if (!parent) break;
      o = parent;
    }
    return '/' + parts.join('/');
  }

  function resolve(ctx, path) {
    if (typeof path !== 'string') return null;
    if (path === '/' || path === '') return ctx.scene;
    if (path[0] === '#') {
      const uuid = path.slice(1);
      let found = null;
      for (const root of [ctx.scene, ctx.camera]) {
        if (!root || found) continue;
        root.traverse((o) => { if (!found && o.uuid === uuid) found = o; });
      }
      return found;
    }
    let list = rootsOf(ctx);
    let current = null;
    for (const segment of path.split('/').filter((s) => s.length > 0)) {
      const segs = segmentsOf(list);
      let index = segs.indexOf(segment);
      if (index < 0) {
        // A bare name among several is the first; Name[i] is the i-th of that name.
        const m = /^(.*)\[(\d+)\]$/.exec(segment);
        const base = m ? m[1] : segment;
        const nth = m ? Number(m[2]) : 0;
        let k = -1;
        index = list.findIndex((o) => baseSegment(o) === base && ++k === nth);
      }
      if (index < 0) return null;
      current = list[index];
      list = current.children;
    }
    return current;
  }

  function nodeInfo(ctx, obj) {
    return { path: pathOf(ctx, obj), name: obj === ctx.scene ? (obj.name || 'Scene') : (obj.name || obj.type), type: obj.type };
  }

  function requireNode(ctx, path) {
    const obj = resolve(ctx, path);
    if (!obj) throw new Error(`No object at ${path}`);
    return obj;
  }

  /** "material[0].color.r" as ["material", 0, "color", "r"]. */
  function parseProperty(property) {
    if (typeof property !== 'string' || !/[^.\s[\]]/.test(property)) throw new Error('A property path is needed, e.g. "position.x"');
    const tokens = [];
    for (const part of property.split('.')) {
      const re = /([^[\]]+)|\[(\d+)\]/g;
      let m;
      while ((m = re.exec(part)) !== null) tokens.push(m[1] !== undefined ? m[1] : Number(m[2]));
    }
    return tokens;
  }

  function walk(obj, tokens, label) {
    let parent = obj;
    for (let i = 0; i < tokens.length - 1; i++) {
      parent = parent[tokens[i]];
      if (parent === undefined || parent === null) throw new Error(`${label}: nothing at ${tokens.slice(0, i + 1).join('.')}`);
    }
    return { parent, key: tokens[tokens.length - 1] };
  }

  // ---------------------------------------------------------------------------------------------------------------
  // The declared surface: what inspect shows, the names set_property and call_method take.
  // ---------------------------------------------------------------------------------------------------------------

  const SKIP_KEYS = new Set(['id', 'version', 'matrixAutoUpdate', 'matrixWorldAutoUpdate', 'matrixWorldNeedsUpdate', 'type', 'uuid']);
  // A material's render-state plumbing: real, rarely what the AI is after, and forty lines of inspect.
  const MATERIAL_NOISE = /^(blend|stencil|polygonOffset|depthFunc|alphaToCoverage|premultipliedAlpha|forceSinglePass|clipShadows|clipIntersection|shadowSide|wireframeLine|precision|allowOverride|alphaHash|dithering|clipping|lights|fog|vertexColors|normalMapType|combine|reflectivity|refractionRatio|lightMapIntensity|aoMapIntensity|bumpScale|displacement|envMapRotation)/;
  const READ_ONLY = new Set(['uuid']);
  const PROJECTION_KEYS = new Set(['fov', 'near', 'far', 'zoom', 'aspect', 'left', 'right', 'top', 'bottom', 'filmGauge', 'filmOffset', 'focus']);

  function surfaceOf(target, prefix, out) {
    for (const key of Object.keys(target)) {
      if (key[0] === '_' || /^is[A-Z]/.test(key) || SKIP_KEYS.has(key)) continue;
      if (target.isMaterial && MATERIAL_NOISE.test(key)) continue;
      const v = target[key];
      const vt = valueTypeOf(v);
      if (vt === 'Quaternion') continue; // rotation says it, in a form one can write
      if (vt || typeof v === 'number' || typeof v === 'boolean' || typeof v === 'string') {
        out.push({ name: prefix + key, type: vt || typeof v, canRead: true, canWrite: !READ_ONLY.has(key), value: v });
      }
    }
  }

  function propertiesOf(ctx, obj) {
    const out = [];
    surfaceOf(obj, '', out);
    if (obj.isScene) {
      if (!out.some((p) => p.name === 'background'))
        out.push({ name: 'background', type: 'Color', canRead: true, canWrite: true, value: obj.background && obj.background.isColor ? obj.background : null });
    }
    if (obj.material) {
      if (Array.isArray(obj.material)) obj.material.forEach((m, i) => surfaceOf(m, `material[${i}].`, out));
      else surfaceOf(obj.material, 'material.', out);
    }
    return out.map((p) => ({ ...p, value: toJson(ctx, p.value) }));
  }

  // Methods every Object3D has that are worth offering; the rest of three's API is for execute.
  const OBJECT3D_METHODS = [
    ['lookAt', ['x', 'y', 'z']], ['rotateX', ['angle']], ['rotateY', ['angle']], ['rotateZ', ['angle']],
    ['translateX', ['distance']], ['translateY', ['distance']], ['translateZ', ['distance']], ['removeFromParent', []],
  ];
  const CAMERA_METHODS = [['updateProjectionMatrix', []]];

  function parameterNames(fn) {
    const src = Function.prototype.toString.call(fn);
    const arrow = /^\s*(?:async\s+)?([A-Za-z_$][\w$]*)\s*=>/.exec(src);
    if (arrow) return [arrow[1]];
    const m = /^[^(]*\(([^)]*)\)/.exec(src);
    if (!m) return [];
    return m[1].split(',').map((s) => s.replace(/\/\*.*?\*\//g, '').split('=')[0].trim()).filter((s) => s.length > 0);
  }

  function isThreeClass(ctx, ctor) {
    if (!ctor || ctor === Object) return true;
    if (ctx.THREE) return Object.values(ctx.THREE).includes(ctor);
    return /^(Object3D|Mesh|Group|Scene|Line|LineSegments|LineLoop|Points|Sprite|Bone|SkinnedMesh|InstancedMesh|BatchedMesh|LOD|Camera|PerspectiveCamera|OrthographicCamera|ArrayCamera|CubeCamera|Light|.*Light|Audio|PositionalAudio|AudioListener|EventDispatcher)$/.test(ctor.name);
  }

  function methodsOf(ctx, obj) {
    const out = [];
    const seen = new Set();
    const add = (name, params, returnType) => {
      if (seen.has(name)) return;
      seen.add(name);
      out.push({ name, returnType: returnType || 'any', parameters: params.map((p) => ({ name: p, type: 'any' })) });
    };
    // The game's own: functions on the object, and on its classes up to the first one three.js defines.
    for (const key of Object.keys(obj)) if (typeof obj[key] === 'function' && key[0] !== '_') add(key, parameterNames(obj[key]));
    for (let proto = Object.getPrototypeOf(obj); proto && !isThreeClass(ctx, proto.constructor); proto = Object.getPrototypeOf(proto)) {
      for (const key of Object.getOwnPropertyNames(proto)) {
        if (key === 'constructor' || key[0] === '_') continue;
        const d = Object.getOwnPropertyDescriptor(proto, key);
        if (d && typeof d.value === 'function') add(key, parameterNames(d.value));
      }
    }
    if (obj.isObject3D) for (const [name, params] of OBJECT3D_METHODS) add(name, params, name === 'removeFromParent' ? 'void' : 'Object3D');
    if (obj.isCamera) for (const [name, params] of CAMERA_METHODS) add(name, params, 'void');
    return out;
  }

  function componentsOf(obj) {
    const out = [];
    if (obj.geometry) out.push({ name: 'geometry', type: obj.geometry.type || 'BufferGeometry', enabled: true });
    if (Array.isArray(obj.material)) obj.material.forEach((m, i) => out.push({ name: `material[${i}]`, type: m.type, enabled: m.visible !== false }));
    else if (obj.material) out.push({ name: 'material', type: obj.material.type, enabled: obj.material.visible !== false });
    return out;
  }

  /** {x,y,z} from JSON becomes a THREE.Vector3 for a method that wants one (lookAt, translateOnAxis). */
  function argumentFor(ctx, value) {
    if (value && typeof value === 'object' && !Array.isArray(value) && ctx.THREE) {
      const keys = Object.keys(value).sort().join(',');
      if (keys === 'x,y,z') return new ctx.THREE.Vector3(value.x, value.y, value.z);
      if (keys === 'x,y') return new ctx.THREE.Vector2(value.x, value.y);
    }
    return value;
  }

  // ---------------------------------------------------------------------------------------------------------------
  // execute and evaluate: JavaScript, with the scene at hand.
  // ---------------------------------------------------------------------------------------------------------------

  const SCOPE = ['scene', 'renderer', 'camera', 'THREE', 'canvas', 'find', 'findAll'];

  function helpers(ctx) {
    const find = (what) => {
      if (typeof what !== 'string') return null;
      if (what[0] === '/' || what[0] === '#') return resolve(ctx, what);
      if (ctx.camera && ctx.camera.name === what && !isInScene(ctx, ctx.camera)) return ctx.camera;
      return ctx.scene.getObjectByName(what) || null;
    };
    const findAll = (what) => {
      const out = [];
      const test = typeof what === 'function' ? what : (o) => o.type === what || o[`is${what}`] === true;
      for (const root of [ctx.scene, ctx.camera && !isInScene(ctx, ctx.camera) ? ctx.camera : null]) {
        if (root) root.traverse((o) => { if (test(o)) out.push(o); });
      }
      return out;
    };
    return [ctx.scene, ctx.renderer, ctx.camera, ctx.THREE, ctx.renderer ? ctx.renderer.domElement : null, find, findAll];
  }

  function compileAsync(code, names) {
    // A bare expression ("scene.children.length") returns its value; anything else runs as a function body.
    try { return new AsyncFunction(...names, `return (\n${code}\n);`); }
    catch (e) { if (isCspRefusal(e)) throw cspError(); /* else: not an expression */ }
    try { return new AsyncFunction(...names, code); }
    catch (e) { throw isCspRefusal(e) ? cspError() : e; }
  }

  function isCspRefusal(e) {
    return e && e.name === 'EvalError';
  }

  function cspError() {
    const e = new Error("this page's Content-Security-Policy forbids evaluating code ('unsafe-eval'): execute and the probes need it in development");
    e.name = 'EvalError';
    return e;
  }

  async function runExecute(ctx, code, timeoutMs) {
    const started = now();
    const lines = [];
    const log = (...args) => { lines.push(args.map((a) => (typeof a === 'string' ? a : safeStringify(toJson(ctx, a)))).join(' ')); };
    let fn;
    try { fn = compileAsync(String(code), [...SCOPE, 'log']); }
    catch (e) { return { success: false, error: `${e.name}: ${e.message}` }; }
    await ctx.threeReady;
    // console.log is wrapped once and for all; each script running adds its own collector while it runs. Wrapped and
    // put back per script, two overlapping scripts left the page's console.log writing into a dead one for good.
    installExecuteConsole();
    executeCollectors.add(log);
    let timer;
    try {
      const run = fn(...helpers(ctx), log);
      // A script that fails after its time is up has nobody to tell: not an "unhandled rejection" in the page's log.
      run.catch(() => {});
      const limit = new Promise((_, reject) => { timer = setTimeout(() => reject(new Error(`did not finish within ${Math.round(timeoutMs / 100) / 10} s; it may still be running`)), timeoutMs); });
      const value = await Promise.race([run, limit]);
      return { success: true, returnValue: toJson(ctx, value), output: lines.join('\n') || null, elapsedMs: now() - started };
    } catch (e) {
      return { success: false, error: e && e.name ? `${e.name}: ${e.message}` : String(e), output: lines.join('\n') || null, elapsedMs: now() - started };
    } finally {
      clearTimeout(timer);
      executeCollectors.delete(log);
    }
  }

  const executeCollectors = new Set();
  let executeConsoleInstalled = false;

  function installExecuteConsole() {
    if (executeConsoleInstalled || typeof console === 'undefined' || typeof console.log !== 'function') return;
    executeConsoleInstalled = true;
    const original = console.log;
    console.log = function (...args) {
      for (const collect of executeCollectors) {
        try { collect(...args); } catch (e) { /* never break the page's console */ }
      }
      return original.apply(this, args);
    };
  }

  /** Every expression in the same frame: synchronously, one after the other. */
  function runEvaluate(ctx, expressions) {
    const scope = helpers(ctx);
    return expressions.map((expr) => {
      try {
        let fn;
        try { fn = new Function(...SCOPE, `return (\n${expr}\n);`); }
        catch (e) { throw isCspRefusal(e) ? cspError() : e; }
        const value = fn(...scope);
        if (value && typeof value.then === 'function') return { error: 'the expression is asynchronous: a probe is read within one frame' };
        return { value: toJson(ctx, value) };
      } catch (e) {
        return { error: e && e.name ? `${e.name}: ${e.message}` : String(e) };
      }
    });
  }

  function safeStringify(v) {
    try { return JSON.stringify(v); } catch (e) { return String(v); }
  }

  /** Real time, in ms: the page's performance.now() may be the game's clock (gameNow), which stops while frozen. */
  function now() {
    if (frames.nativeNow) return frames.nativeNow();
    return typeof performance !== 'undefined' ? performance.now() : Date.now();
  }

  // ---------------------------------------------------------------------------------------------------------------
  // The frame loop: play, pause, step, and a capture taken at the end of a frame.
  // ---------------------------------------------------------------------------------------------------------------

  // Installed once per page, as early as possible: `aker-mcp three` does it before the app's first line. Every
  // requestAnimationFrame callback goes through here, so a frozen game is one whose callbacks are held back.
  const frames = {
    installed: false,
    playing: true,
    paused: false,
    stepBudget: 0,
    stepWaiters: [],
    stepTimer: null,
    frameCount: 0,
    fps: 0,
    lastTime: 0,
    playStart: 0,
    pending: new Map(),
    current: null, // the callbacks of the frame being run: a cancel reaches them too
    // Far from the browser's own ids, which the page may hold from before the plug: a cancel of one of those goes to
    // the browser.
    nextId: 1e9,
    nativeCancel: null,
    scheduled: false,
    nativeRaf: null,
    nativeNow: null,
    offset: 0,      // how far the game's clock is behind the real one: the time it spent frozen, in ms
    frozenAt: null, // the game's clock while frozen: it moves only by stepped frames
    afterFrame: [],
  };

  const STEP_MS = 1000 / 60;

  function frozen() { return !frames.playing || frames.paused; }

  /** The game's clock: the real one less the time spent frozen. Frozen, it stands still; a stepped frame moves it 1/60 s. */
  function gameNow() {
    return frames.frozenAt !== null ? frames.frozenAt : now() - frames.offset;
  }

  function installFrameHook() {
    if (frames.installed || !hasWindow || typeof window.requestAnimationFrame !== 'function') return;
    frames.installed = true;
    frames.nativeRaf = window.requestAnimationFrame.bind(window);
    frames.nativeCancel = typeof window.cancelAnimationFrame === 'function' ? window.cancelAnimationFrame.bind(window) : null;
    if (typeof performance !== 'undefined' && typeof performance.now === 'function') {
      frames.nativeNow = performance.now.bind(performance);
      // The clock three.js's Clock and most games read: while the game is frozen it stops, so a game that resumes, or
      // steps, sees the time of its own frames and not, in its first one, the whole time it spent frozen.
      try { performance.now = gameNow; } catch (e) { /* a page that sealed performance: its clock runs on */ }
    }
    frames.playStart = gameNow();
    window.requestAnimationFrame = function (callback) {
      const id = frames.nextId++;
      frames.pending.set(id, callback);
      schedule();
      return id;
    };
    window.cancelAnimationFrame = function (id) {
      if (id < 1e9) { if (frames.nativeCancel) frames.nativeCancel(id); return; }
      frames.pending.delete(id);
      if (frames.current) frames.current.delete(id);
    };
  }

  function schedule() {
    if (frames.scheduled || (frozen() && frames.stepBudget <= 0)) return;
    frames.scheduled = true;
    frames.nativeRaf(tick);
  }

  function tick(realTime) {
    frames.scheduled = false;
    if (frozen()) {
      if (frames.stepBudget <= 0) return;
      frames.stepBudget--;
      frames.frozenAt += STEP_MS;
    } else if (frames.lastTime > 0) {
      const dt = realTime - frames.lastTime;
      if (dt > 0) frames.fps = frames.fps === 0 ? 1000 / dt : frames.fps * 0.9 + (1000 / dt) * 0.1;
    }
    frames.lastTime = frozen() ? 0 : realTime;
    const time = gameNow();
    const batch = new Map(frames.pending);
    frames.pending.clear();
    frames.current = batch;
    frames.frameCount++;
    for (const [id, callback] of Array.from(batch.entries())) {
      if (!batch.has(id)) continue; // cancelled by a callback that ran before it in this frame
      batch.delete(id);
      try { callback(time); }
      catch (e) { if (typeof window.reportError === 'function') window.reportError(e); else setTimeout(() => { throw e; }); }
    }
    frames.current = null;
    for (const hook of frames.afterFrame.splice(0)) {
      try { hook(); } catch (e) { /* a capture that failed says so itself */ }
    }
    if (frozen() && frames.stepBudget <= 0) {
      finishStep();
      return;
    }
    if (frames.pending.size > 0 || frames.stepBudget > 0) schedule();
  }

  function playState() {
    return {
      supported: true,
      isPlaying: frames.playing,
      isPaused: frames.paused,
      time: Math.round(gameNow() - frames.playStart) / 1000,
      frameCount: frames.frameCount,
      fps: frozen() ? 0 : Math.round(frames.fps * 10) / 10,
    };
  }

  function setRunning(playing, paused) {
    const wasFrozen = frozen();
    const willFreeze = !playing || paused;
    if (!wasFrozen && willFreeze) frames.frozenAt = gameNow();
    if (playing && !frames.playing) frames.playStart = gameNow();
    frames.playing = playing;
    frames.paused = paused;
    if (wasFrozen && !willFreeze) {
      // The clock takes up where it stood: the time spent frozen is not the game's.
      if (frames.frozenAt !== null) frames.offset = now() - frames.frozenAt;
      frames.frozenAt = null;
      frames.lastTime = 0;
      // A step under way ends here: the game runs on, and its frames are no longer the step's.
      finishStep();
      schedule();
    }
  }

  function step(count) {
    return new Promise((resolve) => {
      if (!frozen()) { resolve(); return; }
      frames.stepBudget += Math.max(1, Math.min(600, Math.floor(count) || 1));
      frames.stepWaiters.push(resolve);
      // A page whose frames do not come (a tab the browser throttles) still gets its answer, generously per frame.
      clearTimeout(frames.stepTimer);
      frames.stepTimer = setTimeout(finishStep, 2000 + frames.stepBudget * 100);
      schedule();
    });
  }

  function finishStep() {
    clearTimeout(frames.stepTimer);
    frames.stepTimer = null;
    frames.stepBudget = 0;
    for (const done of frames.stepWaiters.splice(0)) done();
  }

  function captureCanvas(ctx) {
    return new Promise((resolve, reject) => {
      const canvas = ctx.renderer && ctx.renderer.domElement;
      if (!canvas || typeof canvas.toDataURL !== 'function') { reject(new Error('the renderer has no canvas to capture')); return; }
      let done = false;
      const rendersBefore = ctx.renderCount;
      const take = () => {
        if (done) return;
        done = true;
        try { resolve(canvas.toDataURL('image/png').split(',')[1]); } catch (e) { reject(e); }
      };
      // A frame in which the app drew nothing has an empty drawing buffer to read: wait for one that drew.
      const takeAfterDrawing = () => {
        if (done) return;
        if (ctx.renderCount === rendersBefore) { frames.afterFrame.push(takeAfterDrawing); return; }
        take();
      };
      const renderNow = () => {
        if (done) return;
        const scene = ctx.lastScene || ctx.scene;
        const camera = ctx.lastCamera || ctx.camera;
        if (!camera) { done = true; reject(new Error('no camera has rendered the scene yet')); return; }
        // To the screen: a render target the app left set would take the frame, and the canvas would read empty.
        const target = typeof ctx.renderer.getRenderTarget === 'function' ? ctx.renderer.getRenderTarget() : null;
        try {
          if (target) ctx.renderer.setRenderTarget(null);
          ctx.renderer.render(scene, camera);
        } catch (e) { done = true; reject(e); return; }
        finally { if (target) ctx.renderer.setRenderTarget(target); }
        take();
      };
      // At the end of the next frame, after everything the app draws in it; a frozen game, or one whose loop does not
      // go through window.requestAnimationFrame, is drawn once here and taken at once.
      if (frozen() || !frames.installed) { renderNow(); return; }
      frames.afterFrame.push(takeAfterDrawing);
      setTimeout(renderNow, 250);
    });
  }

  // ---------------------------------------------------------------------------------------------------------------
  // Input: DOM events, as the page's own listeners receive them (untrusted; `aker-mcp three` sends trusted ones).
  // ---------------------------------------------------------------------------------------------------------------

  const NAMED_KEYS = {
    Space: [' ', 'Space', 32], Enter: ['Enter', 'Enter', 13], Return: ['Enter', 'Enter', 13], Escape: ['Escape', 'Escape', 27],
    Esc: ['Escape', 'Escape', 27], Tab: ['Tab', 'Tab', 9], Backspace: ['Backspace', 'Backspace', 8], Delete: ['Delete', 'Delete', 46],
    Up: ['ArrowUp', 'ArrowUp', 38], Down: ['ArrowDown', 'ArrowDown', 40], Left: ['ArrowLeft', 'ArrowLeft', 37], Right: ['ArrowRight', 'ArrowRight', 39],
    ArrowUp: ['ArrowUp', 'ArrowUp', 38], ArrowDown: ['ArrowDown', 'ArrowDown', 40], ArrowLeft: ['ArrowLeft', 'ArrowLeft', 37], ArrowRight: ['ArrowRight', 'ArrowRight', 39],
    Shift: ['Shift', 'ShiftLeft', 16], Ctrl: ['Control', 'ControlLeft', 17], Control: ['Control', 'ControlLeft', 17], Alt: ['Alt', 'AltLeft', 18],
    Home: ['Home', 'Home', 36], End: ['End', 'End', 35], PageUp: ['PageUp', 'PageUp', 33], PageDown: ['PageDown', 'PageDown', 34],
    Minus: ['-', 'Minus', 189], Equals: ['=', 'Equal', 187], Comma: [',', 'Comma', 188], Period: ['.', 'Period', 190], Slash: ['/', 'Slash', 191],
  };

  /** A canonical key name ("Space", "Up", "W", "5", "F1") as [key, code, keyCode]. */
  function keyOf(name) {
    if (typeof name !== 'string' || name.length === 0) return null;
    if (NAMED_KEYS[name]) return NAMED_KEYS[name];
    if (/^[A-Za-z]$/.test(name)) return [name.toLowerCase(), `Key${name.toUpperCase()}`, name.toUpperCase().charCodeAt(0)];
    if (/^[0-9]$/.test(name)) return [name, `Digit${name}`, name.charCodeAt(0)];
    const f = /^F([1-9]|1[0-2])$/.exec(name);
    if (f) return [name, name, 111 + Number(f[1])];
    return null;
  }

  const input = { held: new Set(), buttons: 0, x: 0, y: 0 };

  function keyEvent(type, k) {
    const target = (hasWindow && (document.activeElement || document.body)) || null;
    if (!target) return;
    const e = new KeyboardEvent(type, { key: k[0], code: k[1], bubbles: true, cancelable: true, composed: true });
    // keyCode and which are read-only zero in a constructed event; older game code still reads them.
    Object.defineProperty(e, 'keyCode', { get: () => k[2] });
    Object.defineProperty(e, 'which', { get: () => k[2] });
    target.dispatchEvent(e);
  }

  function pointerEvents(ctx, kind, button) {
    const canvas = ctx.renderer && ctx.renderer.domElement;
    const target = (hasWindow && document.elementFromPoint(input.x, input.y)) || canvas || document.body;
    // button numbers the pressed one (left 0, middle 1, right 2); buttons is the held set as a mask (left 1, right 2,
    // middle 4): the two orders differ.
    const numbers = { left: 0, middle: 1, right: 2 };
    const masks = { left: 1, middle: 4, right: 2 };
    const name = numbers[button] !== undefined ? button : 'left';
    if (kind === 'down') input.buttons |= masks[name];
    if (kind === 'up') input.buttons &= ~masks[name];
    const init = {
      clientX: input.x, clientY: input.y, button: kind === 'move' ? -1 : numbers[name], buttons: input.buttons,
      pointerId: 1, pointerType: 'mouse', isPrimary: true, bubbles: true, cancelable: true, composed: true,
    };
    const send = (Ctor, type) => { if (typeof Ctor === 'function') target.dispatchEvent(new Ctor(type, init)); };
    if (kind === 'move') { send(global.PointerEvent, 'pointermove'); send(MouseEvent, 'mousemove'); }
    if (kind === 'down') { send(global.PointerEvent, 'pointerdown'); send(MouseEvent, 'mousedown'); }
    if (kind === 'up') {
      send(global.PointerEvent, 'pointerup');
      send(MouseEvent, 'mouseup');
      if (name === 'left') send(MouseEvent, 'click'); // the others are auxclick and contextmenu, not click
    }
  }

  async function sendInput(ctx, events) {
    let dispatched = 0;
    const releases = [];
    for (const ev of events || []) {
      const type = ev.type || 'key';
      const pressed = ev.pressed !== false;
      const hold = Number(ev.holdMs) || 0;
      if (type === 'key') {
        const k = keyOf(ev.key);
        if (!k) return { supported: true, success: false, dispatched, error: `unknown key '${ev.key}' (Space, Enter, Up, W, 5, F1...)` };
        if (pressed) {
          keyEvent('keydown', k);
          input.held.add(ev.key);
          if (hold > 0) releases.push(delay(hold).then(() => { keyEvent('keyup', k); input.held.delete(ev.key); }));
        } else {
          keyEvent('keyup', k);
          input.held.delete(ev.key);
        }
      } else if (type === 'mouse_move') {
        input.x = Number(ev.x) || 0;
        input.y = Number(ev.y) || 0;
        pointerEvents(ctx, 'move');
      } else if (type === 'mouse_button') {
        pointerEvents(ctx, pressed ? 'down' : 'up', ev.button);
        if (pressed && hold > 0) releases.push(delay(hold).then(() => pointerEvents(ctx, 'up', ev.button)));
      } else {
        return { supported: true, success: false, dispatched, error: `'${type}' events are not injectable here; send the keys the action is bound to` };
      }
      dispatched++;
    }
    await Promise.all(releases);
    return { supported: true, success: true, dispatched };
  }

  function releaseHeldKeys() {
    for (const name of Array.from(input.held)) {
      const k = keyOf(name);
      if (k) keyEvent('keyup', k);
    }
    input.held.clear();
  }

  function delay(ms) { return new Promise((r) => setTimeout(r, ms)); }

  // ---------------------------------------------------------------------------------------------------------------
  // Sprites and sounds the bridge wrote into the project (or handed over as bytes).
  // ---------------------------------------------------------------------------------------------------------------

  function publicUrl(file) {
    // Vite and most dev servers serve public/ at the root.
    if (typeof file !== 'string') return null;
    const f = file.replace(/\\/g, '/');
    return f.startsWith('public/') ? '/' + f.slice('public/'.length) : null;
  }

  async function importSprite(ctx, p) {
    await ctx.threeReady;
    const THREE = ctx.THREE;
    if (!THREE) throw new Error('THREE is not reachable from this page: three.js is bundled inside the app. Pass it to attach({ THREE }), or build from the classes of what is there, in execute: new (find("/Player").constructor)()');
    const image = new Image();
    image.src = 'data:image/png;base64,' + p.png;
    await image.decode();
    const texture = new THREE.Texture(image);
    texture.colorSpace = THREE.SRGBColorSpace;
    if (p.filter === 'point') { texture.magFilter = THREE.NearestFilter; texture.minFilter = THREE.NearestFilter; }
    texture.name = p.name;
    texture.needsUpdate = true;
    let nodePath = null;
    if (typeof p.scenePath === 'string') {
      const parent = requireNode(ctx, p.scenePath);
      const sprite = new THREE.Sprite(new THREE.SpriteMaterial({ map: texture, transparent: true }));
      sprite.name = p.name;
      const ppu = Number(p.pixelsPerUnit) > 0 ? Number(p.pixelsPerUnit) : 100;
      sprite.scale.set(image.width / ppu, image.height / ppu, 1);
      if (p.pivot) sprite.center.set(Number(p.pivot.x), Number(p.pivot.y));
      if (p.position) sprite.position.set(Number(p.position.x) || 0, Number(p.position.y) || 0, Number(p.position.z) || 0);
      parent.add(sprite);
      nodePath = pathOf(ctx, sprite);
    }
    const url = publicUrl(p.file);
    return {
      assetPath: p.file || `(in memory) ${p.name}`,
      nodePath,
      message: p.file
        ? `Written to ${p.file}${url ? `, served at ${url}: new THREE.TextureLoader().load('${url}')` : ''}.`
        : 'Not written to disk: the bridge has no project folder for this page. The texture lives in the page until it reloads.',
    };
  }

  function importSound(ctx, p) {
    if (!p.file) throw new Error('Not written: the bridge has no project folder for this page (attach with { project }, or aker-mcp three --project).');
    const url = publicUrl(p.file);
    return {
      assetPath: p.file,
      nodePath: null,
      message: `Written to ${p.file}${url ? `; play it with new Audio('${url}').play()` : ''}. Not placed in the scene: three.js audio needs an AudioListener on the camera, which execute can add.`,
    };
  }

  // ---------------------------------------------------------------------------------------------------------------
  // The bridge's requests.
  // ---------------------------------------------------------------------------------------------------------------

  function createHandlers(ctx) {
    const nodeAt = (p) => requireNode(ctx, p.path);
    return {
      'scene.roots': () => rootsOf(ctx).map((o) => nodeInfo(ctx, o)),
      'scene.node': (p) => { const o = resolve(ctx, p.path); return o ? nodeInfo(ctx, o) : null; },
      'scene.children': (p) => {
        const o = nodeAt(p);
        return (o === ctx.scene ? rootsOf(ctx) : o.children).map((c) => nodeInfo(ctx, c));
      },
      'scene.query': (p) => {
        const nameRe = typeof p.name === 'string' && p.name.length > 0
          ? new RegExp('^' + p.name.split('*').map((s) => s.replace(/[.+?^${}()|[\]\\]/g, '\\$&')).join('.*') + '$', 'i')
          : null;
        const max = Number(p.max) > 0 ? Number(p.max) : 100;
        const out = [];
        const visit = (o) => {
          if (out.length >= max) return;
          if (o !== ctx.scene) {
            if (!p.includeInactive && !visibleInTree(o)) return;
            const typeOk = !p.type || o.type === p.type || o[`is${p.type}`] === true;
            const nameOk = !nameRe || nameRe.test(o.name || o.type);
            const tag = o.userData && (o.userData.tag || o.userData.tags);
            const tagOk = !p.tag || tag === p.tag || (Array.isArray(tag) && tag.includes(p.tag));
            if (typeOk && nameOk && tagOk) out.push(nodeInfo(ctx, o));
          }
          for (const c of o === ctx.scene ? rootsOf(ctx) : o.children) visit(c);
        };
        visit(ctx.scene);
        return out;
      },
      'scene.create': async (p) => {
        await ctx.threeReady;
        const THREE = ctx.THREE;
        if (!THREE) throw new Error('THREE is not reachable from this page: three.js is bundled inside the app. Pass it to attach({ THREE }), or build from the classes of what is there, in execute: new (find("/Player").constructor)()');
        const type = p.type || 'Group';
        let obj;
        if (type === 'Mesh') obj = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshStandardMaterial({ color: '#cccccc' }));
        else if (typeof THREE[type] === 'function' && THREE[type].prototype && THREE[type].prototype.isObject3D) obj = new THREE[type]();
        else throw new Error(`'${type}' is not a three.js Object3D class (Group, Mesh, PointLight, DirectionalLight, PerspectiveCamera...)`);
        if (p.name) obj.name = p.name;
        const parent = p.parent ? requireNode(ctx, p.parent) : ctx.scene;
        parent.add(obj);
        return nodeInfo(ctx, obj);
      },
      'scene.delete': (p) => {
        const o = nodeAt(p);
        if (o === ctx.scene) throw new Error('The scene itself cannot be deleted');
        if (p.recursive === false && o.parent) for (const c of o.children.slice()) o.parent.add(c);
        o.removeFromParent();
        return true;
      },
      'scene.count': () => {
        let n = 0;
        ctx.scene.traverse(() => { n++; });
        if (ctx.camera && !isInScene(ctx, ctx.camera)) ctx.camera.traverse(() => { n++; });
        return n - 1; // the scene itself is not one of its nodes
      },
      'node.properties': (p) => propertiesOf(ctx, nodeAt(p)),
      'node.methods': (p) => methodsOf(ctx, nodeAt(p)),
      'node.components': (p) => componentsOf(nodeAt(p)),
      'node.get': (p) => {
        const o = nodeAt(p);
        const { parent, key } = walk(o, parseProperty(p.property), p.property);
        if (!(key in Object(parent))) throw new Error(`${p.path} has no property '${p.property}'`);
        return toJson(ctx, parent[key]);
      },
      'node.set': (p) => {
        const o = nodeAt(p);
        const { parent, key } = walk(o, parseProperty(p.property), p.property);
        assign(ctx, parent, key, p.value, p.property);
        if (parent.isMaterial) parent.needsUpdate = true;
        if (parent.isCamera && PROJECTION_KEYS.has(key) && typeof parent.updateProjectionMatrix === 'function') parent.updateProjectionMatrix();
        return null;
      },
      'node.call': async (p) => {
        const o = nodeAt(p);
        const { parent, key } = walk(o, parseProperty(p.method), p.method);
        if (typeof parent[key] !== 'function') throw new Error(`${p.path} has no method '${p.method}'`);
        await ctx.threeReady;
        const result = await parent[key](...(p.args || []).map((a) => argumentFor(ctx, a)));
        return toJson(ctx, result === parent ? undefined : result);
      },
      execute: (p) => runExecute(ctx, p.code, Number(p.timeoutMs) > 0 ? Number(p.timeoutMs) : 5000),
      evaluate: (p) => runEvaluate(ctx, Array.isArray(p.expressions) ? p.expressions.map(String) : []),
      capture: async () => ({ mime: 'image/png', data: await captureCanvas(ctx) }),
      'play.state': () => playState(),
      'play.enter': () => { setRunning(true, false); return playState(); },
      'play.exit': () => { releaseHeldKeys(); setRunning(false, false); return playState(); },
      'play.pause': (p) => { setRunning(frames.playing, p.paused !== false); return playState(); },
      'play.step': async (p) => { await step(Number(p.frames) || 1); return playState(); },
      'input.send': (p) => sendInput(ctx, p.events),
      'import.sprite': (p) => importSprite(ctx, p),
      'import.sound': (p) => importSound(ctx, p),
    };
  }

  function visibleInTree(o) {
    for (let x = o; x; x = x.parent) if (x.visible === false) return false;
    return true;
  }

  // ---------------------------------------------------------------------------------------------------------------
  // THREE itself: given, global, or the very module the page loaded (so instanceof still holds).
  // ---------------------------------------------------------------------------------------------------------------

  async function resolveThree(given) {
    if (given && given.REVISION) return given;
    if (global.THREE && global.THREE.REVISION) return global.THREE;
    if (typeof performance === 'undefined' || typeof performance.getEntriesByType !== 'function') return null;
    const urls = performance.getEntriesByType('resource').map((e) => e.name)
      .filter((u) => /\/\.vite\/deps\/three\.js(\?|$)|\/three(\.module)?(\.min)?\.js(\?|$)/.test(u));
    for (const url of urls) {
      try {
        const m = await import(/* @vite-ignore */ url);
        if (m && m.REVISION) return m;
      } catch (e) { /* the next one */ }
    }
    return null;
  }

  // ---------------------------------------------------------------------------------------------------------------
  // Logs: the page's console errors and warnings, uncaught errors, and Vite's error overlay, to get_console_logs.
  // ---------------------------------------------------------------------------------------------------------------

  const logs = { queue: [], sink: null, installed: false, windowStart: 0, sent: 0, dropped: 0 };

  function emitLog(level, message) {
    // A game logging every frame would flood the bridge: past 100 lines in a second, the rest are counted, and said.
    const t = Date.now();
    if (t - logs.windowStart >= 1000) {
      if (logs.dropped > 0) {
        const note = { level: 'warning', message: `[aker-mcp] ${logs.dropped} console lines left out in one second` };
        if (logs.sink) logs.sink(note); else logs.queue.push(note);
      }
      logs.windowStart = t;
      logs.sent = 0;
      logs.dropped = 0;
    }
    if (++logs.sent > 100) { logs.dropped++; return; }
    const line = { level, message: String(message).slice(0, 4000) };
    if (logs.sink) logs.sink(line);
    else {
      logs.queue.push(line);
      if (logs.queue.length > 200) logs.queue.shift();
    }
  }

  function installLogHooks() {
    if (logs.installed || typeof console === 'undefined') return;
    logs.installed = true;
    const wrap = (method, level) => {
      const original = console[method];
      if (typeof original !== 'function') return;
      console[method] = function (...args) {
        try { emitLog(level, args.map((a) => (typeof a === 'string' ? a : a instanceof Error ? `${a.name}: ${a.message}` : safeStringify(toJson(null, a)))).join(' ')); }
        catch (e) { /* never break the page's console */ }
        return original.apply(this, args);
      };
    };
    wrap('error', 'error');
    wrap('warn', 'warning');
    wrap('info', 'info');
    wrap('log', 'info');
    if (!hasWindow) return;
    window.addEventListener('error', (e) => emitLog('error', e.error ? `${e.error.name}: ${e.error.message}${e.error.stack ? '\n' + e.error.stack : ''}` : e.message));
    window.addEventListener('unhandledrejection', (e) => emitLog('error', `Unhandled rejection: ${e.reason && e.reason.message ? e.reason.message : String(e.reason)}`));
    // Vite shows a compile error as an overlay element and logs nothing the page can hear.
    const watch = () => {
      new MutationObserver((records) => {
        for (const r of records) for (const n of r.addedNodes) {
          if (n.nodeName === 'VITE-ERROR-OVERLAY') {
            const text = n.shadowRoot && n.shadowRoot.querySelector('.message');
            emitLog('error', `[vite] ${text ? text.textContent : 'error overlay shown'}`);
          }
        }
      }).observe(document.documentElement, { childList: true, subtree: true });
    };
    if (document.documentElement) watch(); else document.addEventListener('DOMContentLoaded', watch);
  }

  // ---------------------------------------------------------------------------------------------------------------
  // The connection: hello, then the bridge's requests; back again after the bridge restarts.
  // ---------------------------------------------------------------------------------------------------------------

  let current = null;

  function attach(options) {
    const o = options || {};
    if (!o.scene || !o.scene.isScene) throw new Error('AkerMcpThree.attach needs { scene, renderer, camera, url }');
    if (!o.url) throw new Error('AkerMcpThree.attach needs the bridge url that `aker-mcp remote` printed (ws://127.0.0.1:<port>/?token=...)');
    if (current) current.detach();

    installFrameHook();
    installLogHooks();

    const ctx = {
      scene: o.scene,
      renderer: o.renderer || null,
      camera: o.camera || null,
      THREE: o.THREE && o.THREE.REVISION ? o.THREE : null,
      lastScene: null,
      lastCamera: null,
      renderCount: 0,
    };
    ctx.threeReady = resolveThree(o.THREE).then((t) => { ctx.THREE = t; });
    hookRenderer(ctx);

    const handlers = createHandlers(ctx);
    const Socket = Object.prototype.hasOwnProperty.call(o, 'WebSocket') && o.WebSocket ? o.WebSocket : NativeWebSocket;
    let socket = null;
    let detached = false;
    let retry = 500;
    let refused = false;
    let hidden = false;

    const send = (message) => {
      if (socket && socket.readyState === 1) socket.send(JSON.stringify(message));
    };

    const hello = () => ({
      protocol: PROTOCOL,
      engine: 'three.js',
      version: `r${(ctx.THREE && ctx.THREE.REVISION) || global.__THREE__ || '?'}`,
      language: 'javascript',
      capabilities: ['execute', 'capture', 'play', 'input', 'sprite', 'sound'],
      project: o.project || null,
      assets: o.project ? (o.assets || 'public/aker') : null,
      window: o.window || (hasWindow && document.title) || null,
      pid: 0,
      plug: PLUG_VERSION,
    });

    const onMessage = async (ws, event) => {
      if (ws !== socket) return; // a socket that has been replaced answers nothing more
      let m;
      try { m = JSON.parse(typeof event.data === 'string' ? event.data : String(event.data)); } catch (e) { return; }
      if (!m || typeof m !== 'object') return;
      if (m.id === 'hello' && !m.method) {
        if (m.error) {
          refused = true;
          console.warn(`[aker-mcp] the bridge refused this plug: ${m.error && m.error.message ? m.error.message : JSON.stringify(m.error)}`);
          ws.close();
        } else {
          logs.sink = (line) => send({ jsonrpc: '2.0', method: 'log', params: line });
          for (const line of logs.queue.splice(0)) logs.sink(line);
        }
        return;
      }
      if (typeof m.method !== 'string' || m.id === undefined) return;
      const handler = handlers[m.method];
      if (!handler) { send({ jsonrpc: '2.0', id: m.id, error: { code: -32601, message: `three.js plug: no method ${m.method}` } }); return; }
      try {
        const result = await handler(m.params || {});
        send({ jsonrpc: '2.0', id: m.id, result: result === undefined ? null : result });
      } catch (e) {
        send({ jsonrpc: '2.0', id: m.id, error: { code: -32000, message: e && e.message ? e.message : String(e) } });
      }
    };

    const connect = async () => {
      if (detached || refused || hidden) return;
      await ctx.threeReady; // the hello says which revision
      if (detached || hidden) return;
      // One connection at a time: a page restored from the back/forward cache reconnects while the old socket's close
      // is still on its way, and that close used to schedule a second connect of its own.
      if (socket && (socket.readyState === 0 || socket.readyState === 1)) return;
      let ws;
      try { ws = new Socket(o.url); } catch (e) { setTimeout(connect, retry); return; }
      socket = ws;
      ws.onopen = () => {
        if (ws !== socket) return;
        retry = 500;
        send({ jsonrpc: '2.0', id: 'hello', method: 'hello', params: hello() });
      };
      ws.onmessage = (event) => onMessage(ws, event);
      ws.onclose = () => {
        if (ws !== socket) return; // an old socket's close: the new one's logs and retries are not its business
        logs.sink = null;
        if (!detached && !refused && !hidden) { setTimeout(connect, retry); retry = Math.min(retry * 2, 5000); }
      };
      ws.onerror = () => { /* onclose follows */ };
    };
    connect();

    // A page the browser keeps frozen in its back/forward cache after a navigation would stay connected and answer
    // nothing: it leaves on pagehide, and comes back if the browser restores it.
    const onHide = () => {
      hidden = true;
      if (socket) try { socket.close(1000, 'page hidden'); } catch (e) { /* gone */ }
    };
    const onShow = (event) => {
      if (!event.persisted || detached) return;
      hidden = false;
      retry = 500;
      connect();
    };
    if (hasWindow) {
      window.addEventListener('pagehide', onHide);
      window.addEventListener('pageshow', onShow);
    }

    current = {
      detach() {
        if (hasWindow) {
          window.removeEventListener('pagehide', onHide);
          window.removeEventListener('pageshow', onShow);
        }
        detached = true;
        logs.sink = null;
        if (socket) try { socket.close(); } catch (e) { /* gone */ }
        if (current === this) current = null;
      },
      get connected() { return !!socket && socket.readyState === 1; },
      get scene() { return ctx.scene; },
      get renderer() { return ctx.renderer; },
    };
    return current;
  }

  /**
   * The renderer reports to whichever plug context is attached now: hooked once, it used to report to the first one
   * for good, and a plug attached again saw no frame drawn. Only a frame drawn to the screen counts for a capture.
   */
  function hookRenderer(ctx) {
    const r = ctx.renderer;
    if (!r || typeof r.render !== 'function') return;
    Object.defineProperty(r, '__akerCtx', { value: ctx, writable: true, configurable: true });
    if (r.__akerHooked) return;
    const original = r.render;
    r.render = function (scene, camera) {
      const c = this.__akerCtx;
      if (c) {
        if (!(typeof this.getRenderTarget === 'function' && this.getRenderTarget())) c.renderCount++;
        if (scene && scene.isScene && (!c.lastScene || scene === c.scene)) c.lastScene = scene;
        if (camera && camera.isCamera && scene === c.scene) {
          c.lastCamera = camera;
          if (!c.camera) c.camera = camera;
        }
      }
      return original.apply(this, arguments);
    };
    Object.defineProperty(r, '__akerHooked', { value: true });
  }

  /**
   * For `aker-mcp three`: runs before the page's own scripts, and attaches once the app has created its renderer and
   * rendered a scene with a camera, which three.js announces on window.__THREE_DEVTOOLS__.
   */
  function autoAttach(config) {
    installFrameHook();
    installLogHooks();
    if (!hasWindow) return;
    const devtools = window.__THREE_DEVTOOLS__ || (window.__THREE_DEVTOOLS__ = new EventTarget());
    const seen = new Set();
    const attachTo = (renderer, scene, camera) => attach({ ...config, scene, renderer, camera });
    devtools.addEventListener('observe', (event) => {
      const d = event.detail;
      if (!d || !(d.isWebGLRenderer || d.isWebGPURenderer || (typeof d.render === 'function' && d.domElement))) return;
      if (seen.has(d)) return;
      seen.add(d);
      const original = d.render;
      const intoTargets = new Map(); // scene -> { count, camera }: what this renderer drew off the screen
      let since = -1;
      let calls = 0;
      let streak = { scene: null, count: 0 };
      // Kept for the page's whole life: the scene to attach to can change after the first one.
      d.render = function (scene, camera) {
        const result = original.apply(this, arguments);
        if (!(scene && scene.isScene && camera && camera.isCamera)) return result; // a pass's quad, not a scene
        const toScreen = !(typeof this.getRenderTarget === 'function' && this.getRenderTarget());
        if (current && current.renderer === this && current.scene === scene) { streak.count = 0; return result; }
        if (toScreen) {
          // Drawn to the screen: the game's scene. Once attached, another scene drawn to the screen 30 times while the
          // attached one is not drawn at all is the game moving on (a level after its menu, React StrictMode's second
          // renderer): the plug follows. A HUD drawn over the game every frame never gets there.
          if (!current) { attachTo(this, scene, camera); return result; }
          if (streak.scene !== scene) streak = { scene, count: 0 };
          if (++streak.count >= 30) { streak = { scene: null, count: 0 }; attachTo(this, scene, camera); }
          return result;
        }
        if (current) return result;
        // Only ever into targets (post-processing): after ten frames, the scene drawn in the most frames. The first one
        // drawn was the wrong guess, and so is the one drawn most times: PMREMGenerator draws its environment scene
        // several times over, all in the one frame before the game's first.
        const entry = intoTargets.get(scene) || { count: 0, frame: -1, camera };
        if (entry.frame !== frames.frameCount) { entry.count++; entry.frame = frames.frameCount; }
        entry.camera = camera;
        intoTargets.set(scene, entry);
        if (since < 0) since = frames.frameCount;
        if (frames.frameCount - since >= 10 || ++calls >= 300) {
          let best = null;
          for (const [s, e] of intoTargets) if (!best || e.count > best.e.count) best = { s, e };
          attachTo(this, best.s, best.e.camera);
        }
        return result;
      };
    });
  }

  global.AkerMcpThree = {
    attach,
    autoAttach,
    version: PLUG_VERSION,
    // For the plug's own tests, not an API.
    _internals: {
      toJson, assign, segmentsOf, pathOf, resolve, parseProperty, propertiesOf, methodsOf, createHandlers, runEvaluate, runExecute, keyOf,
      frames, installFrameHook, setRunning, step, gameNow, playState, sendInput,
      scriptsCollecting: () => executeCollectors.size,
      current: () => current,
    },
  };
})(typeof globalThis !== 'undefined' ? globalThis : window);
