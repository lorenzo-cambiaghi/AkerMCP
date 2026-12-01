import { defineConfig, searchForWorkspaceRoot } from 'vite';

export default defineConfig({
  // aker-mcp-three is linked from ../../plugs/three: let the dev server serve it.
  server: { fs: { allow: [searchForWorkspaceRoot(process.cwd()), '../../plugs/three'] } },
});
