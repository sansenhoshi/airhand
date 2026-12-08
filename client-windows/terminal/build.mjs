import path from 'node:path';
import fs from 'node:fs';
import {fileURLToPath} from 'node:url';
import {build} from '../../client/node_modules/vite/dist/node/index.js';
const root=path.dirname(fileURLToPath(import.meta.url));
const outDir=path.resolve(process.argv[2]??'');
if(path.basename(outDir)!=='terminal'||outDir===root)throw new Error('Provide a separate terminal asset output directory');
await build({root,configFile:false,base:'./',build:{outDir,emptyOutDir:false,sourcemap:false,
  rollupOptions:{output:{entryFileNames:'terminal.js',chunkFileNames:'terminal-[name].js',assetFileNames:'terminal.[ext]'}}}});
const licenses=['xterm','addon-fit','addon-unicode11'].map(name=>`@xterm/${name}\n`+fs.readFileSync(path.resolve(root,`../../client/node_modules/@xterm/${name}/LICENSE`),'utf8'));
fs.writeFileSync(path.join(outDir,'THIRD_PARTY_NOTICES.txt'),licenses.join('\n\n'));
