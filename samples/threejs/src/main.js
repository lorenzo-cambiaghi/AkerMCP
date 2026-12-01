// A small three.js game that knows nothing about AkerMCP: `aker-mcp three http://localhost:5173` drives it as it is.
// Left/Right move the player, Space jumps, and touching a coin scores it.
import * as THREE from 'three';

export const scene = new THREE.Scene();
scene.background = new THREE.Color('#10141c');

export const camera = new THREE.PerspectiveCamera(55, window.innerWidth / window.innerHeight, 0.1, 100);
camera.name = 'Camera';
camera.position.set(0, 4, 10);
camera.lookAt(0, 1, 0);

export const renderer = new THREE.WebGLRenderer({ antialias: true });
renderer.setPixelRatio(window.devicePixelRatio);
renderer.setSize(window.innerWidth, window.innerHeight);
document.body.appendChild(renderer.domElement);

const sun = new THREE.DirectionalLight('#ffffff', 2.5);
sun.name = 'Sun';
sun.position.set(4, 8, 5);
scene.add(sun);

const ambient = new THREE.AmbientLight('#8090b0', 0.6);
ambient.name = 'Ambient';
scene.add(ambient);

const ground = new THREE.Mesh(new THREE.BoxGeometry(14, 0.5, 4), new THREE.MeshStandardMaterial({ color: '#3a7d44' }));
ground.name = 'Ground';
ground.position.y = -0.25;
scene.add(ground);

const player = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshStandardMaterial({ color: '#f28c28' }));
player.name = 'Player';
player.position.set(-5, 0.5, 0);
scene.add(player);

const coins = new THREE.Group();
coins.name = 'Coins';
scene.add(coins);
for (const x of [-1, 2, 5]) {
  const coin = new THREE.Mesh(new THREE.CylinderGeometry(0.35, 0.35, 0.1, 24), new THREE.MeshStandardMaterial({ color: '#ffd23f', metalness: 0.6, roughness: 0.3 }));
  coin.name = 'Coin';
  coin.rotation.x = Math.PI / 2;
  coin.position.set(x, 1.6, 0);
  coins.add(coin);
}

const state = { score: 0, vy: 0, left: false, right: false };
const hud = document.getElementById('hud');
const GRAVITY = -25;
const JUMP = 10;
const SPEED = 5;

window.addEventListener('keydown', (e) => {
  if (e.code === 'ArrowLeft') state.left = true;
  if (e.code === 'ArrowRight') state.right = true;
  if (e.code === 'Space' && player.position.y <= 0.5 + 1e-3) state.vy = JUMP;
});
window.addEventListener('keyup', (e) => {
  if (e.code === 'ArrowLeft') state.left = false;
  if (e.code === 'ArrowRight') state.right = false;
});
window.addEventListener('resize', () => {
  camera.aspect = window.innerWidth / window.innerHeight;
  camera.updateProjectionMatrix();
  renderer.setSize(window.innerWidth, window.innerHeight);
});

const clock = new THREE.Clock();
renderer.setAnimationLoop(() => {
  const dt = Math.min(clock.getDelta(), 1 / 20);
  player.position.x = THREE.MathUtils.clamp(player.position.x + ((state.right ? 1 : 0) - (state.left ? 1 : 0)) * SPEED * dt, -6.5, 6.5);
  state.vy += GRAVITY * dt;
  player.position.y = Math.max(0.5, player.position.y + state.vy * dt);
  if (player.position.y === 0.5) state.vy = 0;

  for (const coin of [...coins.children]) {
    coin.rotation.z += 3 * dt;
    if (coin.position.distanceTo(player.position) < 0.9) {
      coins.remove(coin);
      state.score += 1;
      hud.textContent = `Score: ${state.score}`;
    }
  }
  renderer.render(scene, camera);
});
