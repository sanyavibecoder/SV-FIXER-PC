const RobloxServers = (() => {
    const origin = "https://www.roblox.com";
    const instancePattern = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
    const emptyInstance = "00000000-0000-0000-0000-000000000000";

    function placeIdFromPage(page) {
        if (page.origin !== origin || page.searchParams.get("sv-fixer") !== "best-latency") return null;
        const match = page.pathname.match(/^\/(?:[a-z]{2}(?:-[a-z]{2,4})?\/)?games\/([1-9]\d{0,18})(?:\/[^/]+)?\/?$/i);
        return match?.[1] ?? null;
    }

    function count(value) {
        if (typeof value === "string" && /^\d+$/.test(value)) value = Number(value);
        return Number.isInteger(value) && value >= 0 && value <= 2147483647 ? value : null;
    }

    async function findBest(placeId, request = fetch, signal = AbortSignal.timeout(15000)) {
        const url = new URL(`https://games.roblox.com/v2/games/${placeId}/servers/Public`);
        url.search = new URLSearchParams({
            cursor: "",
            sortOrder: "Desc",
            excludeFullGames: "true",
            orderBy: "BestLatency"
        });

        const visited = new Set();
        let cursor = "";
        for (let page = 0; page < 3 && !visited.has(cursor); page++) {
            visited.add(cursor);
            url.searchParams.set("cursor", cursor);
            const response = await request(url.href, {
                credentials: "include",
                mode: "cors",
                cache: "no-store",
                redirect: "error",
                signal
            });
            if (response.status === 401) return { status: "login" };
            if (response.status === 403 || response.status === 404 || response.status === 429)
                return { status: response.status };
            if (response.status === 400) {
                const body = await response.json();
                if (Array.isArray(body?.errors) && body.errors.some(error => count(error?.code) === 7))
                    return { status: "login" };
            }
            if (response.status !== 200) return { status: "unavailable" };
            const body = await response.json();
            if (!Array.isArray(body?.data)) return { status: "unavailable" };

            // Roblox owns the BestLatency ordering. Select the first valid, non-full instance.
            for (const server of body.data) {
                const playing = count(server?.playing);
                const capacity = count(server?.maxPlayers) ?? count(server?.max_players);
                const instance = server?.id ?? server?.server_id;
                if (playing === null || capacity === null || playing >= capacity ||
                    typeof instance !== "string" || !instancePattern.test(instance) || instance === emptyInstance) continue;
                return {
                    status: "ready",
                    joinAddress: `roblox://experiences/start?placeId=${placeId}&gameInstanceId=${instance}`
                };
            }

            cursor = body.nextPageCursor;
            if (typeof cursor !== "string" || cursor.length === 0) return { status: "empty" };
        }
        return { status: "partial" };
    }

    return { placeIdFromPage, findBest };
})();
