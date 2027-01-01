import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";

export default defineConfig({
  base: "./",
  plugins: [react()],
  build: {
    // Keep the Inter copyright and OFL license with the bundled font.
    cssMinify: false,
    sourcemap: false,
  },
});
