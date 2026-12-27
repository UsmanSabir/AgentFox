import adapter from '@sveltejs/adapter-static';
import { vitePreprocess } from '@sveltejs/vite-plugin-svelte';
import { sveltekit } from '@sveltejs/kit/vite';
import tailwindcss from '@tailwindcss/vite';
import { defineConfig, loadEnv } from 'vite';

export default defineConfig(({ mode }) => {
  // The Pages workflow sets BASE_PATH to the repository's path.
  const base = (loadEnv(mode, '.', 'BASE_PATH').BASE_PATH ?? '') as '' | `/${string}`;

  return {
    plugins: [
      tailwindcss(),
      sveltekit({
        preprocess: vitePreprocess(),
        adapter: adapter({ pages: 'build', assets: 'build', strict: true }),
        paths: { base }
      })
    ]
  };
});
