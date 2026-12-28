// Unit tests of the links a document may hold (src/app/links.ts), run by `npm test` and so by `npm run build`.
import assert from "node:assert/strict";
import { test } from "node:test";
import { isWeb } from "../src/app/links.ts";

test("isWeb admits http, https and mailto only", () => {
  for (const url of ["http://a.b", "https://a.b/c?d#e", "mailto:a@b.c", "HTTPS://A.B"]) assert.equal(isWeb(url), true, url);
  for (const url of ["javascript:alert(1)", " javascript:alert(1)", "java\tscript:alert(1)", "data:text/html,x", "vbscript:x", "file:///etc/passwd", "docs/x.md", "#/runs", ""])
    assert.equal(isWeb(url), false, url);
});
