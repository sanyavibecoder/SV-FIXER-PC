const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const test = require("node:test");
const { runInNewContext } = require("node:vm");

const extension = join(__dirname, "../../desktop/RobloxExtension");
const manifest = JSON.parse(readFileSync(join(extension, "manifest.json"), "utf8"));
const source = readFileSync(join(extension, "servers.js"), "utf8");
const { findBest, placeIdFromPage } = runInNewContext(source + "\nRobloxServers", {
    AbortSignal, URL, URLSearchParams
});
const first = "bba9ff1b-23c3-4d1a-9a82-3d468f821430";
const second = "09cc8723-d6c6-437f-a1f2-4c29af84bafe";

test("the manifest only loads local scripts on marked Roblox game pages", () => {
    assert.equal(manifest.manifest_version, 3);
    for (const key of ["permissions", "host_permissions", "background", "externally_connectable"]) {
        assert.equal(manifest[key], undefined);
    }
    const [content] = manifest.content_scripts;
    assert.deepEqual(content.matches, ["https://www.roblox.com/games/*", "https://www.roblox.com/*/games/*"]);
    assert.deepEqual(content.include_globs, ["*sv-fixer=best-latency*"]);
    assert.equal(content.all_frames, undefined);
    assert.equal(content.run_at, "document_start");
    assert.deepEqual(content.js, ["servers.js", "content.js"]);
    for (const file of content.js) assert.ok(readFileSync(join(extension, file), "utf8"));
});

test("selects only marked game detail pages on the exact HTTPS origin", () => {
    for (const path of ["/games/123", "/games/123/Name", "/ru/games/123/Игра", "/pt-br/games/123/Name/"]) {
        assert.equal(placeIdFromPage(new URL("https://www.roblox.com" + path + "?sv-fixer=best-latency")), "123");
    }
    for (const address of [
        "https://www.roblox.com/games/123/Name",
        "https://www.roblox.com/games/start?sv-fixer=best-latency",
        "https://www.roblox.com/login?sv-fixer=best-latency",
        "https://www.roblox.com/login?returnUrl=/games/123/&sv-fixer=best-latency",
        "https://www.roblox.com/long-prefix/games/123?sv-fixer=best-latency",
        "https://www.roblox.com/games/0?sv-fixer=best-latency",
        "https://www.roblox.com.evil.example/games/123?sv-fixer=best-latency",
        "http://www.roblox.com/games/123?sv-fixer=best-latency"
    ]) assert.equal(placeIdFromPage(new URL(address)), null, address);

});

test("uses the credentialed BestLatency route and preserves Roblox's order", async () => {
    const stop = new AbortController().signal;
    const rows = [
        { id: first, playing: 10, maxPlayers: 10 },
        { id: "00000000-0000-0000-0000-000000000000", playing: 0, maxPlayers: 10 },
        { id: "wrong", playing: 0, maxPlayers: 10 },
        { id: first, playing: -1, maxPlayers: 10 },
        { server_id: first, playing: "2", max_players: "10", ping: 20 },
        { id: second, playing: 1, maxPlayers: 10, ping: 1 }
    ];
    const result = await findBest("123", async (url, options) => {
        assert.equal(url, "https://games.roblox.com/v2/games/123/servers/Public?cursor=&sortOrder=Desc&excludeFullGames=true&orderBy=BestLatency");
        assert.equal(options.credentials, "include");
        assert.equal(options.mode, "cors");
        assert.equal(options.redirect, "error");
        assert.equal(options.signal, stop);
        return { status: 200, json: async () => ({ data: rows }) };
    }, stop);
    assert.equal(result.status, "ready");
    assert.equal(result.joinAddress, `roblox://experiences/start?placeId=123&gameInstanceId=${first}`);
});

test("escapes cursors and distinguishes exhausted, repeated, and capped lists", async () => {
    const calls = [];
    const stop = new AbortController().signal;
    const paged = await findBest("123", async (url) => {
        calls.push(url);
        return calls.length === 1
            ? { status: 200, json: async () => ({ data: [], nextPageCursor: "next&orderBy=wrong" }) }
            : { status: 200, json: async () => ({ data: [{ id: second, playing: 1, maxPlayers: 2 }] }) };
    }, stop);
    assert.match(calls[1], /cursor=next%26orderBy%3Dwrong&sortOrder=Desc/);
    assert.match(paged.joinAddress, new RegExp(second + "$"));

    for (const [cursor, expected, limit] of [[() => null, "empty", 1], [() => "same", "partial", 2], [String, "partial", 3]]) {
        let attempts = 0;
        const result = await findBest("123", async () => ({
            status: 200,
            json: async () => ({ data: [], nextPageCursor: cursor(++attempts) })
        }), stop);
        assert.equal(result.status, expected);
        assert.equal(attempts, limit);
    }
});

test("maps authentication, rate limiting, and unavailable or malformed lists", async () => {
    const stop = new AbortController().signal;
    for (const [status, body, expected] of [
        [400, { errors: [{ code: 7 }] }, "login"],
        [400, { errors: [{ code: 10 }] }, "unavailable"],
        [401, null, "login"],
        [403, null, 403],
        [404, null, 404],
        [429, null, 429],
        [500, null, "unavailable"],
        [200, {}, "unavailable"]
    ]) {
        const result = await findBest("123", async () => ({ status, json: async () => body }), stop);
        assert.equal(result.status, expected);
        assert.equal(result.joinAddress, undefined);
    }
});
