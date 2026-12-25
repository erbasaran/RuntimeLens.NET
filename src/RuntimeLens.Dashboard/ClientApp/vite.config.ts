import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';
import path from 'node:path';

// The dashboard is embedded into the assembly as one script and one style sheet with fixed names.
export default defineConfig({
  plugins: [react(), tailwindcss()],
  build: {
    outDir: path.resolve(import.meta.dirname, '../Assets'),
    emptyOutDir: false,
    cssCodeSplit: false,
    sourcemap: false,
    target: 'es2022',
    chunkSizeWarningLimit: 1500,
    rolldownOptions: {
      input: path.resolve(import.meta.dirname, 'src/main.tsx'),
      output: {
        format: 'iife',
        name: 'RuntimeLensDashboardApp',
        entryFileNames: 'app.js',
        assetFileNames: (asset) => (asset.names.some((name) => name.endsWith('.css')) ? 'styles.css' : '[name][extname]'),
        codeSplitting: false,
      },
    },
  },
});
