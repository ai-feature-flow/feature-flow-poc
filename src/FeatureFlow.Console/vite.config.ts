import { readFileSync } from "node:fs";
import { defineConfig } from "vite";

// The console is served by FeatureFlow.Api at /console as hashed assets (LOG 453, 454). Its policy forbids inline
// script and data: URIs (LOG 455), so nothing is inlined and no module-preload polyfill is injected.
// `npm run dev` serves the sources and passes the API's routes, by the first segment of each path in its OpenAPI
// document, to FF_API (by default the local API's address).
const api = process.env.FF_API ?? "http://127.0.0.1:8480";
const { paths } = JSON.parse(readFileSync(new URL("../FeatureFlow.Api/openapi.json", import.meta.url), "utf8"));
const routes = new Set(Object.keys(paths).map(path => `/${path.split("/")[1]}`));

export default defineConfig({
  base: "/console/",
  build: {
    outDir: "dist",
    emptyOutDir: true,
    assetsDir: "assets",
    assetsInlineLimit: 0,
    modulePreload: { polyfill: false },
  },
  server: {
    proxy: Object.fromEntries([...routes].map(route => [route, api])),
  },
});
