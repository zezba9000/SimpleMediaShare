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

async function thumbnailRequest(route, params, body) {
    const response = await fetch(`/admin/${route}?${new URLSearchParams(params)}`, {
        method: "POST", headers: { "X-SimpleMediaShare-Admin": "1" }, body
    });
    if (response.status === 401) {
        setAdminSession(false);
        return notify("Sign in to Admin again.");
    }
    if (response.status === 409) return notify("Thumbnails are being updated. Try again shortly.");
    if (response.status === 400 && body) return notify("Could not read that image. Choose a JPEG, PNG or WebP.");
    if (!response.ok) throw new Error();
    return response;
}

function confirmFolder(item, deleting, proceed) {
    const dialog = $("#folder-confirm");
    const option = $("#folder-option");
    const button = $("#folder-proceed");
    $("#folder-path").textContent = item.path;
    $("#folder-title").textContent = deleting ? "Delete folder thumbnails?" : "Regenerate folder thumbnails?";
    option.checked = false;
    option.nextElementSibling.textContent = deleting ? "Include video thumbnails and subfolder covers" : "Include folder covers (folder.jpg)";
    function describeAction() {
        button.disabled = deleting && !item.hasThumbnail && !option.checked;
        button.className = deleting ? "danger" : "primary";
        const warning = $("#folder-warning");
        if (!deleting) {
            button.textContent = "Regenerate";
            warning.textContent = "Replace video thumbnails in this folder and its subfolders, including custom JPGs.";
        } else if (option.checked) {
            button.textContent = "Delete all in folder";
            warning.textContent = "Permanently delete all video thumbnails and covers in this folder and its subfolders, including custom JPGs? This cannot be undone.";
        } else {
            button.textContent = "Delete cover";
            warning.textContent = item.hasThumbnail ? "Permanently delete only this folder’s cover? This cannot be undone."
                : "This folder has no cover. Select the option below to delete thumbnails inside it.";
        }
    }
    option.onchange = describeAction;
    describeAction();
    dialog.querySelector("form").onsubmit = event => {
        if (event.submitter === button) proceed(option.checked);
    };
    dialog.showModal();
}

async function followScan(response) {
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
    const result = scan.deleting ? `Deleted ${scan.deleted} thumbnails.` : `Updated ${scan.frames + scan.artwork + scan.folders} thumbnails.`;
    notify(scan.errors ? "Finished with errors. See Admin for details." : result);
    return scan;
}

function thumbnailActions(row, item, isFolder) {
    const controls = $("#thumbnail-actions").content.firstElementChild.cloneNode(true);
    row.firstElementChild.after(controls);
    function control(selector, title) {
        const element = controls.querySelector(selector);
        element.title = title;
        element.setAttribute("aria-label", `${title}: ${item.name}`);
        return element;
    }
    const regenerate = control(".regenerate", isFolder ? "Regenerate thumbnails in folder and subfolders" : "Regenerate thumbnail");
    const remove = control(".delete-thumbnail", isFolder ? "Delete thumbnails in folder and subfolders" : "Delete thumbnail");
    const upload = control(".upload-thumbnail", "Choose a new thumbnail");
    const save = control(".save-thumbnail", "Download thumbnail");
    save.href = `/admin/thumbnail/download?${new URLSearchParams({ path: item.path })}`;
    save.download = `${isFolder ? item.name : item.name.replace(/\.[^.]+$/, "")}.jpg`;
    save.onclick = () => confirm(`Download the current thumbnail for “${item.name}”?`);

    function refresh() {
        remove.hidden = !isFolder && !item.hasThumbnail;
        save.hidden = !item.hasThumbnail;
        preview(row, item);
    }
    async function update(action, include = false, file) {
        const deleting = action === "delete";
        const recursive = isFolder && (action === "regenerate" || (deleting && include));
        const route = recursive ? "thumbnails/folder" : "thumbnail";
        const suffix = action === "regenerate" ? "" : `/${action}`;
        controls.setAttribute("aria-busy", "true");
        for (const button of controls.querySelectorAll("button")) button.disabled = true;
        try {
            const response = await thumbnailRequest(route + suffix, { path: item.path, folders: include }, file);
            if (!response) return;
            if (recursive) {
                const scan = await followScan(response);
                if (!scan || !include) return;
                if (scan.errors) return load();
                item.hasThumbnail = !deleting && (item.hasThumbnail || scan.folders > 0);
            } else {
                item.hasThumbnail = !deleting;
                notify(deleting ? "Thumbnail deleted" : "Thumbnail saved");
            }
            item.revision = Date.now();
            refresh();
        } catch {
            notify("Could not update the thumbnail. Check Admin or the server log.");
        } finally {
            controls.removeAttribute("aria-busy");
            for (const button of controls.querySelectorAll("button")) button.disabled = false;
        }
    }
    regenerate.onclick = () => {
        if (isFolder) confirmFolder(item, false, include => update("regenerate", include));
        else if (confirm(`Regenerate the thumbnail for “${item.name}”? Any existing JPG will be replaced.`)) update("regenerate");
    };
    remove.onclick = () => {
        if (isFolder) confirmFolder(item, true, include => update("delete", include));
        else if (confirm(`Permanently delete the thumbnail JPG for “${item.name}”? This cannot be undone.`)) update("delete");
    };
    upload.onclick = () => {
        const picker = document.createElement("input");
        picker.type = "file";
        picker.accept = "image/jpeg,image/png,image/webp";
        picker.onchange = () => {
            const file = picker.files[0];
            if (!file) return;
            if (!file.size || file.size > 16 * 1024 * 1024) return notify("Choose an image up to 16 MB.");
            if (confirm(`Use “${file.name}” as the thumbnail for “${item.name}”? It will be saved as a 780 × 439 JPG, replacing any existing thumbnail.`))
                update("upload", false, file);
        };
        picker.click();
    };
    refresh();
}

function folderRow(item) {
    const row = $("#folder").content.firstElementChild.cloneNode(true);
    row.querySelector(".name").textContent = item.name;
    row.querySelector(".folder-link").href = folderUrl(item.path);
    thumbnailActions(row, item, true);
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
    if (item.video) thumbnailActions(row, item, false);
    else row.querySelector("use").setAttribute("href", "/icons.svg#file");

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
