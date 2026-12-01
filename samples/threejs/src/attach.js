// Mode A: the same game, with the plug attached from the app's own code. The bridge's address comes from
// `aker-mcp remote` (here ?aker=<url>, or VITE_AKER_MCP_URL in .env.local), and only in development.
// ?aker= is for this sample's end-to-end test: an app of your own takes the address from its .env.local, never from
// its URL, where a link could hand it a bridge of someone else's.
import * as THREE from 'three';
import { attach } from 'aker-mcp-three';
import { scene, renderer, camera } from './main.js';

const url = new URLSearchParams(location.search).get('aker') || import.meta.env.VITE_AKER_MCP_URL;
if (import.meta.env.DEV && url) attach({ scene, renderer, camera, THREE, url });
