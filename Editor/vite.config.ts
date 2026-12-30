import { svelte } from "@sveltejs/vite-plugin-svelte";
import { defineConfig } from "vitest/config";

// A classic script works from the packaged file URL in both desktop views.
export default defineConfig({
  plugins: [svelte()],
  build: {
    target: ["safari18", "chrome120"],
    outDir: "../build/editor",
    emptyOutDir: true,
    lib: {
      entry: "src/main.ts",
      name: "ReelbackEditor",
      formats: ["iife"],
      fileName: () => "editor.js",
      cssFileName: "editor",
    },
  },
});
