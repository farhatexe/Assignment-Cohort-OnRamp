// Live dashboard: every 3 seconds, re-render the server-side "_Live" partial and swap it in.
// Polling is simple and enough for a dashboard; the page keeps working if a poll fails.
(function () {
    const live = document.getElementById("live");
    if (!live) return;

    async function refresh() {
        try {
            const response = await fetch(live.dataset.src, { headers: { "X-Requested-With": "fetch" } });
            if (response.redirected && response.url.includes("/login")) {
                window.location.href = response.url; // session expired
                return;
            }
            if (response.ok) live.innerHTML = await response.text();
        } catch {
            // network hiccup: try again on the next tick
        }
    }

    setInterval(refresh, 3000);
})();
