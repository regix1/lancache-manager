import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import react from '@vitejs/plugin-react';
import { build } from 'vite';

const WEB_ROOT = new URL('../', import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1');

/** One script of the TSX text `entry` with the app components it imports, for a blank page that runs `reactScript()` first. */
export const browserBundle = async (entry) => {
  const dir = mkdtempSync(join(tmpdir(), 'lc-bundle-'));
  const entryFile = join(dir, 'entry.tsx');
  writeFileSync(entryFile, entry);
  try {
    const built = await build({
      configFile: false,
      logLevel: 'silent',
      resolve: {
        alias: {
          '@components': `${WEB_ROOT}src/components`,
          '@services': `${WEB_ROOT}src/services`,
          '@utils': `${WEB_ROOT}src/utils`,
          '@contexts': `${WEB_ROOT}src/contexts`,
          '@hooks': `${WEB_ROOT}src/hooks`,
          '@': `${WEB_ROOT}src`
        }
      },
      define: {
        'process.env.NODE_ENV': '"production"',
        __APP_VERSION__: '""',
        'import.meta.env': '{}'
      },
      plugins: [
        {
          name: 'empty-css',
          resolveId(id) {
            if (id.endsWith('.css')) return `\0css:${id}`;
          },
          load(id) {
            if (id.startsWith('\0css:')) return '';
          }
        },
        react({ jsxRuntime: 'classic' })
      ],
      build: {
        write: false,
        minify: false,
        lib: {
          entry: entryFile,
          name: 'Harness',
          formats: ['iife']
        },
        rollupOptions: {
          external: ['react', 'react-dom', 'react-dom/client'],
          output: {
            globals: {
              react: 'React',
              'react-dom': 'ReactDOM',
              'react-dom/client': 'ReactDOMClient'
            }
          }
        }
      }
    });
    const list = Array.isArray(built) ? built : [built];
    return list[0].output[0].code;
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
};
