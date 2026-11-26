(() => {
    const placeId = RobloxServers.placeIdFromPage(new URL(location.href));
    if (!placeId) return;

    // Roblox may replace the URL during page setup. Capture its launch marker before the page scripts.
    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", showPanel, { once: true });
    else showPanel();

    function showPanel() {
        const host = document.createElement("div");
        const shadow = host.attachShadow({ mode: "closed" });
        const sheet = new CSSStyleSheet();
        sheet.replaceSync(`
            :host { all: initial; position: fixed; right: 16px; bottom: 16px; z-index: 2147483647; }
            section {
                box-sizing: border-box; width: min(390px, calc(100vw - 32px)); padding: 18px;
                border: 1px solid #484e5c; border-radius: 12px; color-scheme: dark;
                color: #f3f5fa; background: #191c24; box-shadow: 0 6px 26px #0007;
                font: 14px/1.45 system-ui, sans-serif;
            }
            h2 { font-size: 15px; margin: 0 26px 8px 0; }
            p { margin: 0; }
            .actions { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 12px; }
            .actions:empty { display: none; }
            button, a {
                box-sizing: border-box; border: 1px solid #606b83; border-radius: 7px; padding: 7px 12px;
                color: inherit; background: #2a3244; font: inherit; cursor: pointer; text-decoration: none;
            }
            .primary { color: #132038; background: #a8c8ff; border-color: #a8c8ff; font-weight: 650; }
            .close { position: absolute; top: 10px; right: 10px; padding: 0 7px; border: 0; background: transparent; font-size: 18px; }
            button:hover, a:hover { filter: brightness(1.15); }
        `);
        shadow.adoptedStyleSheets = [sheet];

        const panel = document.createElement("section");
        panel.lang = "ru";
        panel.setAttribute("aria-label", "Ближайший сервер Roblox");
        const heading = document.createElement("h2");
        heading.textContent = "SV FIXER PC · Ближайший сервер";
        const close = document.createElement("button");
        close.type = "button";
        close.className = "close";
        close.setAttribute("aria-label", "Закрыть");
        close.textContent = "×";
        const status = document.createElement("p");
        status.setAttribute("role", "status");
        const actions = document.createElement("div");
        actions.className = "actions";
        panel.append(heading, close, status, actions);
        shadow.append(panel);
        document.documentElement.append(host);

        let active;
        close.addEventListener("click", () => {
            active?.abort();
            host.remove();
        });

        const messages = {
            empty: "В списке Roblox нет серверов со свободными местами.",
            partial: "Не нашли свободный сервер в проверенной части списка Roblox.",
            403: "Roblox не разрешил получить список серверов этой игры.",
            404: "Roblox не нашёл список серверов этой игры.",
            429: "Roblox ограничил запросы. Подожди минуту перед повтором.",
            unavailable: "Не удалось получить список серверов Roblox. Проверь подключение и повтори поиск."
        };

        function action(text, handler, primary = false) {
            const button = document.createElement("button");
            button.type = "button";
            button.textContent = text;
            if (primary) button.className = "primary";
            button.addEventListener("click", event => {
                if (event.isTrusted) handler();
            });
            actions.append(button);
        }

        async function search() {
            active?.abort();
            const request = new AbortController();
            active = request;
            status.textContent = "Ищем свободный сервер с наименьшей задержкой…";
            actions.replaceChildren();
            let result;
            try {
                result = await RobloxServers.findBest(placeId, fetch, AbortSignal.any([
                    request.signal, AbortSignal.timeout(15000)
                ]));
            } catch {
                result = { status: "unavailable" };
            }
            if (request.signal.aborted) return;
            active = null;
            if (result.status === "ready") {
                status.textContent = "Свободный сервер найден. Открой его в Roblox Player.";
                action("Открыть Roblox Player", () => {
                    status.textContent = "Подтверди запуск, если браузер спросит. Если Roblox Player не открылся, проверь, что он установлен.";
                    location.href = result.joinAddress;
                }, true);
            } else if (result.status === "login") {
                status.textContent = "Войди на roblox.com в тот же аккаунт, что в Roblox Player. Затем вернись на эту вкладку и нажми «Повторить поиск».";
                const login = document.createElement("a");
                login.href = "https://www.roblox.com/login";
                login.target = "_blank";
                login.rel = "noopener noreferrer";
                login.className = "primary";
                login.textContent = "Войти на roblox.com";
                actions.append(login);
            } else {
                status.textContent = messages[result.status];
            }
            action("Повторить поиск", search);
        }

        search();
    }
})();
