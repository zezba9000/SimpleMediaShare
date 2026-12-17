import { setAdminSession } from "/session.js";

const $ = selector => document.querySelector(selector);
const page = new URL(location.href);
const folder = page.searchParams.get("path") || "$root$";
const remote = $("#remote");
const login = $("#login");
let password = page.searchParams.get("pass") ?? sessionStorage.getItem("sharePassword") ?? "";
let timer;

function url(params, origin = location.origin) {
    const result = new URL("/", origin);
    result.search = new URLSearchParams(params);
    return result.href;
}

function folderUrl(path) {
    return url({ path, "use-external": remote.checked });
}

function preview(row, item) {
    const container = row.querySelector(".preview");
    container.querySelector("img")?.remove();
    if (!item.hasThumbnail) return;
    const image = new Image();
    image.alt = "";
    image.loading = "lazy";
    image.addEventListener("error", () => image.remove());
    const params = { thumbnail: item.path, pass: password };
    if (item.revision) params.v = item.revision;
    image.src = url(params);
    container.append(image);
}

async function thumbnailRequest(route, params) {
    const response = await fetch(`/admin/${route}?${new URLSearchParams(params)}`, {
        method: "POST", headers: { "X-SimpleMediaShare-Admin": "1" }
    });
    if (response.status === 401) {
        setAdminSession(false);
        return notify("Sign in to Admin again.");
    }
    if (response.status === 409) return notify("Thumbnails are being updated. Try again shortly.");
    if (!response.ok) throw new Error();
    return response;
}

async function updateThumbnail(row, item, deleting) {
    if (deleting && !confirm(`Permanently delete the thumbnail JPG for “${item.name}”? This cannot be undone.`)) return;
    const regenerate = row.querySelector(".regenerate");
    const remove = row.querySelector(".delete-thumbnail");
    regenerate.disabled = remove.disabled = true;
    try {
        const route = deleting ? "thumbnail/delete" : "thumbnail";
        if (!await thumbnailRequest(route, { path: item.path })) return;
        item.hasThumbnail = !deleting;
        item.revision = Date.now();
        remove.hidden = deleting;
        preview(row, item);
        notify(deleting ? "Thumbnail deleted" : "Thumbnail regenerated");
    } catch {
        notify(deleting ? "Could not delete thumbnail." : "Could not regenerate thumbnail.");
    } finally {
        regenerate.disabled = remove.disabled = false;
    }
}

async function regenerateFolder(row, item, folders) {
    const button = row.querySelector(".regenerate");
    button.disabled = true;
    try {
        const response = await thumbnailRequest("thumbnails/folder", { path: item.path, folders });
        if (!response) return;
        let scan = await response.json();
        if (scan.running) notify("Updating thumbnails. See Admin for progress.");
        while (scan.running) {
            await new Promise(resolve => setTimeout(resolve, 1500));
            const progress = await fetch("/admin/thumbnails");
            if (progress.status === 401) {
                setAdminSession(false);
                return notify("Sign in to Admin again.");
            }
            if (!progress.ok) throw new Error();
            scan = await progress.json();
        }
        if (folders) {
            item.hasThumbnail = true;
            item.revision = Date.now();
            preview(row, item);
        }
        notify(scan.errors ? "Finished with errors. See Admin for details." : `Updated ${scan.frames + scan.artwork + scan.folders} thumbnails.`);
    } catch {
        notify("Could not update folder thumbnails. Check Admin for progress.");
    } finally {
        button.disabled = false;
    }
}

function folderRow(item) {
    const row = $("#folder").content.firstElementChild.cloneNode(true);
    row.querySelector(".name").textContent = item.name;
    row.querySelector(".folder-link").href = folderUrl(item.path);
    const button = row.querySelector(".regenerate");
    button.setAttribute("aria-label", `Regenerate thumbnails in ${item.name} and subfolders`);
    button.addEventListener("click", () => {
        const dialog = $("#folder-confirm");
        $("#folder-path").textContent = item.path;
        $("#folder-covers").checked = false;
        dialog.querySelector("form").onsubmit = event => {
            if (event.submitter?.value === "regenerate") regenerateFolder(row, item, $("#folder-covers").checked);
        };
        dialog.showModal();
    });
    preview(row, item);
    return row;
}

function formatSize(bytes) {
    const units = ["B", "KB", "MB", "GB", "TB"];
    let index = 0;
    while (bytes >= 1024 && index < units.length - 1) {
        bytes /= 1024;
        index++;
    }
    return `${bytes.toLocaleString(undefined, { maximumFractionDigits: 2 })} ${units[index]}`;
}

function notify(message) {
    const toast = $("#toast");
    toast.textContent = message;
    toast.hidden = false;
    clearTimeout(timer);
    timer = setTimeout(() => toast.hidden = true, 2400);
}

async function copyLink(field) {
    if (navigator.clipboard) {
        try {
            await navigator.clipboard.writeText(field.value);
            notify("Link copied");
        } catch {
            notify("Select the link and copy it manually");
        }
        return;
    }
    // LAN HTTP pages generally don't get the Clipboard API.
    field.focus({ preventScroll: true });
    field.select();
    notify(document.execCommand("copy") ? "Link copied" : "Link selected — copy it manually");
}

function configurePlay(play, item, stream) {
    play.setAttribute("aria-label", `Play ${item.name}`);
    if (/iPhone|iPad|iPod/i.test(navigator.userAgent) || (navigator.platform === "MacIntel" && navigator.maxTouchPoints > 1)) {
        play.href = `vlc://${stream}`;
    } else if (/Android/i.test(navigator.userAgent)) {
        const type = item.video ? "video" : "audio";
        play.href = `intent:${stream}#Intent;action=android.intent.action.VIEW;type=${type}/*;package=org.videolan.vlc;end`;
    } else {
        // Keep the filename on one line so it can't introduce another playlist entry.
        const name = item.name.replace(/[\r\n]+/g, " ");
        const playlist = `#EXTM3U\r\n#EXTINF:-1,${name}\r\n${stream}\r\n`;
        play.href = `data:application/vnd.apple.mpegurl;charset=utf-8,${encodeURIComponent(playlist)}`;
        play.download = `${name.replace(/\.[^.]+$/, "") || name}.m3u8`;
        play.title = "Open the .m3u8 playlist in VLC";
    }
}

function fileRow(item, origin, allowDownloads) {
    const row = $("#file").content.firstElementChild.cloneNode(true);
    const extension = item.name.includes(".") ? item.name.split(".").pop().toUpperCase() : "";
    row.querySelector(".name").textContent = item.name;
    row.querySelector(".details").textContent = [extension, formatSize(item.size)].filter(Boolean).join("  ·  ");
    if (item.video) {
        const regenerate = row.querySelector(".regenerate");
        const remove = row.querySelector(".delete-thumbnail");
        regenerate.setAttribute("aria-label", `Regenerate thumbnail for ${item.name}`);
        regenerate.addEventListener("click", () => updateThumbnail(row, item, false));
        remove.hidden = !item.hasThumbnail;
        remove.setAttribute("aria-label", `Delete thumbnail for ${item.name}`);
        remove.addEventListener("click", () => updateThumbnail(row, item, true));
    } else {
        row.querySelector(".thumbnail-actions").remove();
        row.querySelector("use").setAttribute("href", "/icons.svg#file");
    }
    preview(row, item);

    const stream = url({ download: item.path, pass: password }, origin);
    const field = row.querySelector("input");
    field.value = stream;
    field.setAttribute("aria-label", `Stream URL for ${item.name}`);
    // Select synchronously for keyboard focus and again after native pointer placement.
    field.addEventListener("focus", () => field.select());
    field.addEventListener("click", () => field.select());
    row.querySelector(".copy").addEventListener("click", () => copyLink(field));
    configurePlay(row.querySelector(".play"), item, stream);

    const download = row.querySelector(".download");
    if (allowDownloads) {
        download.href = stream;
        download.download = item.name;
        download.setAttribute("aria-label", `Download ${item.name}`);
    } else {
        download.remove();
    }
    return row;
}

function filterItems() {
    const query = $("#filter").value.trim().toLocaleLowerCase();
    let total = 0;
    for (const kind of ["folder", "file"]) {
        let count = 0;
        for (const row of $(`#${kind}s`).children) {
            row.hidden = !row.querySelector(".name").textContent.toLocaleLowerCase().includes(query);
            if (!row.hidden) count++;
        }
        $(`#${kind}-count`).textContent = count;
        $(`#${kind}-section`).hidden = !count;
        total += count;
    }
    $("#empty").hidden = total > 0;
    $("#empty").textContent = query ? "No matches in this folder." : "This folder is empty.";
}

function render(listing) {
    const { folders, files, breadcrumbs, externalAddress } = listing;
    $("#admin").hidden = !listing.adminEnabled;
    $("#logout").hidden = !password;
    const title = breadcrumbs.at(-1)?.name || "Library";
    $("#title").textContent = title;
    document.title = `${title} · Simple Media Share`;
    const address = new URL(location.origin);
    remote.disabled = !externalAddress || externalAddress === "0.0.0.0";
    remote.checked = !remote.disabled && page.searchParams.get("use-external") !== "false";
    if (!remote.disabled) address.hostname = externalAddress.includes(":") ? `[${externalAddress}]` : externalAddress;
    remote.parentElement.title = remote.disabled ? "Remote IP unavailable. Using this server address." : address.host;

    function updateLinks() {
        const trail = $("#breadcrumbs");
        trail.replaceChildren();
        if (breadcrumbs.length) {
            for (const parent of [{ name: "Library", path: "$root$" }, ...breadcrumbs.slice(0, -1)]) {
                const link = document.createElement("a");
                link.textContent = parent.name;
                link.href = folderUrl(parent.path);
                trail.append(link, " / ");
            }
        }
        $("#folders").replaceChildren(...folders.map(folderRow));
        const origin = remote.checked ? address.origin : location.origin;
        $("#files").replaceChildren(...files.map(item => fileRow(item, origin, listing.allowDownloads)));
        filterItems();
    }
    remote.onchange = () => {
        history.replaceState(null, "", folderUrl(folder));
        updateLinks();
    };
    updateLinks();
    $("#library").hidden = false;
}

async function load() {
    const notice = $("#notice");
    try {
        const response = await fetch(url({ files: folder, pass: password }));
        notice.hidden = true;
        if (response.status === 401) {
            login.hidden = false;
            login.querySelector(".error").textContent = password ? "Incorrect share password." : "";
            $("#password").focus();
            return;
        }
        if (!response.ok) throw new Error();
        if (password) sessionStorage.setItem("sharePassword", password);
        login.hidden = true;
        render(await response.json());
    } catch {
        notice.hidden = false;
        notice.textContent = "Could not open this folder. Return to the library or try again.";
    }
}

login.addEventListener("submit", event => {
    event.preventDefault();
    password = $("#password").value;
    load();
});
$("#logout").addEventListener("click", () => {
    sessionStorage.removeItem("sharePassword");
    location.replace("/");
});
window.addEventListener("pageshow", event => {
    if (!event.persisted) return;
    if (password !== (sessionStorage.getItem("sharePassword") ?? "")) location.reload();
    else if (!$("#admin").hidden) load();
});
$("#filter").addEventListener("input", filterItems);
if (page.searchParams.has("pass")) {
    page.searchParams.delete("pass");
    history.replaceState(null, "", page);
}
load();
