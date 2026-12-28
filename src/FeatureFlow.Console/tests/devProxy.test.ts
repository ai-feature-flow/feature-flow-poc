// `npm run dev` passes every route of the API's OpenAPI document to the API, and serves the console itself.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { createServer as createApi } from "node:http";
import type { AddressInfo } from "node:net";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { createServer } from "vite";

test("the development server passes every API route to the API", async () => {
  const api = createApi((request, response) => response.end(`api ${request.url}`));
  await new Promise<void>(done => api.listen(0, "127.0.0.1", done));
  process.env.FF_API = `http://127.0.0.1:${(api.address() as AddressInfo).port}`;
  const vite = await createServer({ root: fileURLToPath(new URL("..", import.meta.url)), logLevel: "error", server: { host: "127.0.0.1", port: 0 } });
  try {
    await vite.listen();
    const dev = `http://127.0.0.1:${(vite.httpServer!.address() as AddressInfo).port}`;
    const get = async (path: string) => (await fetch(dev + path)).text();

    const { paths } = JSON.parse(readFileSync(new URL("../../FeatureFlow.Api/openapi.json", import.meta.url), "utf8"));
    const routes = Object.keys(paths).map(path => path.replace(/\{\w+\}/g, "x"));
    assert.ok(routes.includes("/repositories"));
    assert.deepEqual(await Promise.all(routes.map(get)), routes.map(route => `api ${route}`));
    assert.match(await get("/console/"), /<!doctype html>/i);
  } finally {
    await vite.close();
    api.closeAllConnections();
    api.close();
  }
});
