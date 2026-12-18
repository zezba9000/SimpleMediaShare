import "/session.js";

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

function showRepair(repair) {
    $("#repair-status").textContent = repair.running ? `Checking names… ${repair.current || ""}`
        : repair.finished ? "Filename check complete" : "";
    $("#repair-counts").hidden = !repair.running && !repair.finished;
    $("#renamed-files").textContent = repair.files;
    $("#renamed-folders").textContent = repair.folders;
    $("#repair-errors").textContent = repair.errors;
    $("#last-rename").hidden = !repair.lastRename;
    $("#last-rename").textContent = `Last rename: ${repair.lastRename}`;
    $("#repair-error").textContent = repair.lastError ? `${repair.lastError} See the server log for details.` : "";
}

async function refresh(action) {
    const folders = $("#folders");
    const regenerate = $("#regenerate");
    const deleting = action === "delete";
    const resizing = action === "resize";
    const repairing = action === "repair";
    if (repairing) {
        if (!confirm("Rename Windows-incompatible files and folders in all shares, including subfolders? This changes real names on disk and may break existing links and playlists. There is no automatic undo.")) return;
    } else if (resizing) {
        if (!confirm("Check all video thumbnails and folder.jpg covers across all shares? Images that don’t match will be stretched to 195 × 109 JPGs, including custom artwork. Matching JPGs are left alone.")) return;
    } else if (action) {
        const scope = folders.checked ? "video thumbnails and folder.jpg covers" : "video thumbnails";
        const message = deleting
            ? `Permanently delete ${scope} across all shares? This includes custom JPGs and cannot be undone.`
            : regenerate.checked
                ? `Regenerate ${scope} across all shares? Existing JPGs, including custom artwork, will be replaced.`
                : `Generate missing ${scope} across all shares? Existing JPGs will be kept.`;
        if (!confirm(folders.checked ? message : `${message}\n\nFolder covers (folder.jpg) will be left alone.`)) return;
    }
    const controls = document.querySelectorAll(".admin input, .scan-actions button");
    for (const control of controls) control.disabled = true;
    try {
        const options = new URLSearchParams({ folders: folders.checked });
        if (action === "generate" && regenerate.checked) options.set("regenerate", "true");
        const route = deleting || resizing ? `thumbnails/${action}` : "thumbnails";
        const responses = await Promise.all([
            action && !repairing ? post(`${route}?${options}`) : fetch("/admin/thumbnails"),
            repairing ? post("filenames?confirm=true") : fetch("/admin/filenames")
        ]);
        if (responses.some(response => response.status === 401)) return location.replace("/admin");
        if (responses.some(response => !response.ok && response.status !== 409)) throw new Error();
        const [scan, repair] = await Promise.all(responses.map(response => response.json()));
        showRepair(repair);
        $("#source").textContent = scan.tmdbEnabled
            ? "Search TMDB using embedded titles first, then video filenames. If neither finds artwork, use the middle frame. Folders use a TMDB name match or a cover from inside."
            : "TMDB is off. Videos use the middle frame and folders use a cover from inside. Set TMDB_READ_TOKEN on the server to enable artwork searches.";
        if (scan.hasShowShares) {
            $("#source").textContent += " Videos in -shows: shares always use the middle frame.";
        }
        if (scan.hasMovieShares) {
            $("#source").textContent += " Videos in -movies: shares use the normal lookup and fallback rules.";
        }
        if (scan.hasShowShares || scan.hasMovieShares) {
            $("#source").textContent += " Only folders directly under a marked root get covers.";
        }
        const verb = scan.resizing ? "Checking sizes" : scan.deleting ? "Deleting" : "Scanning";
        const finished = scan.resizing ? "Size check complete" : scan.deleting ? "Deletion complete" : "Scan complete";
        $("#status").textContent = scan.running ? `${verb}… ${scan.current || ""}` : scan.finished ? finished : "";
        $("dl").hidden = !scan.running && !scan.finished;
        for (const stat of document.querySelectorAll(".generated")) stat.hidden = scan.deleting || scan.resizing;
        $("#resized").parentElement.hidden = !scan.resizing;
        $("#resized").textContent = scan.resized;
        $("#existing").parentElement.hidden = scan.deleting;
        $("#existing").previousElementSibling.textContent = scan.resizing ? "Already correct" : "Skipped";
        $("#deleted").parentElement.hidden = !scan.deleting;
        $("#deleted").textContent = scan.deleted;
        $("#artwork").textContent = scan.artwork;
        $("#frames").textContent = scan.frames;
        $("#covers").textContent = scan.folders;
        $("#existing").textContent = scan.existing;
        $("#errors").textContent = scan.errors;
        error.textContent = [scan.warning, scan.lastError].filter(Boolean).join(" ");
        const running = scan.running || repair.running;
        if (responses.some(response => response.status === 409)) {
            const target = repairing ? $("#repair-error") : error;
            target.textContent = "Another operation is in progress. Try again when it finishes.";
        }
        for (const control of controls) control.disabled = running;
        if (running) setTimeout(refresh, 1000);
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
    $("#start").addEventListener("click", () => refresh("generate"));
    $("#resize").addEventListener("click", () => refresh("resize"));
    $("#delete").addEventListener("click", () => refresh("delete"));
    $("#repair").addEventListener("click", () => refresh("repair"));
    refresh();
}
