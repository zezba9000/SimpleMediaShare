const $ = selector => document.querySelector(selector);
const error = $(".error");

function post(action, body) {
    return fetch(`/admin/${action}`, { method: "POST", headers: { "X-SimpleMediaShare-Admin": "1" }, body });
}

async function signIn(event) {
    event.preventDefault();
    try {
        const response = await post("login", $("#password").value);
        if (response.ok) location.replace("/admin");
        else error.textContent = "Incorrect admin password.";
    } catch {
        error.textContent = "Could not reach the server.";
    }
}

async function refresh(start = false) {
    const button = $("#start");
    const folders = $("#folders");
    const regenerate = $("#regenerate");
    folders.disabled = regenerate.disabled = button.disabled = true;
    try {
        const options = new URLSearchParams({ folders: folders.checked, regenerate: regenerate.checked });
        const response = start ? await post(`thumbnails?${options}`) : await fetch("/admin/thumbnails");
        if (response.status === 401) return location.replace("/admin");
        if (!response.ok && response.status !== 409) throw new Error();
        const scan = await response.json();
        $("#source").textContent = scan.tmdbEnabled
            ? "Search TMDB using embedded titles first, then video filenames. If neither finds artwork, use the middle frame. Folders use a TMDB name match or a cover from inside."
            : "TMDB is off. Videos use the middle frame and folders use a cover from inside. Set TMDB_READ_TOKEN on the server to enable artwork searches.";
        $("#status").textContent = scan.running ? `Scanning… ${scan.current || ""}` : scan.finished ? "Scan complete" : "";
        $("dl").hidden = !scan.running && !scan.finished;
        $("#artwork").textContent = scan.artwork;
        $("#frames").textContent = scan.frames;
        $("#covers").textContent = scan.folders;
        $("#existing").textContent = scan.existing;
        $("#errors").textContent = scan.errors;
        error.textContent = [scan.warning, scan.lastError].filter(Boolean).join(" ");
        if (response.status === 409 && !scan.running) error.textContent = "A thumbnail is being generated. Try again shortly.";
        folders.disabled = regenerate.disabled = button.disabled = scan.running;
        if (scan.running) setTimeout(refresh, 1000);
    } catch {
        error.textContent = "Could not read scan progress. Reload to reconnect.";
    }
}

window.addEventListener("pageshow", event => {
    if (event.persisted) location.reload();
});

if ($("#login")) {
    $("#login").addEventListener("submit", signIn);
} else {
    $("#logout").addEventListener("click", async () => {
        try {
            await post("logout");
            location.replace("/admin");
        } catch {
            error.textContent = "Could not sign out. Try again.";
        }
    });
    $("#regenerate").addEventListener("change", event => {
        $("#start").textContent = event.target.checked ? "Regenerate all thumbnails" : "Generate missing thumbnails";
    });
    $("#start").addEventListener("click", () => refresh(true));
    refresh();
}
