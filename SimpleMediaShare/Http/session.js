const adminPage = location.pathname === "/admin" || location.pathname === "/admin/";

export function setAdminSession(active) {
    document.body.classList.toggle("admin-signed-in", active);
}

async function refreshSession() {
    try {
        const response = await fetch("/admin/session");
        const active = response.ok && await response.json();
        if (adminPage) {
            // The server chooses between the sign-in form and the admin controls.
            if (active !== document.body.classList.contains("admin-signed-in")) location.replace("/admin");
        } else {
            setAdminSession(active);
        }
    } catch {
        if (!adminPage) setAdminSession(false);
    }
}

if (!adminPage) refreshSession();
window.addEventListener("pageshow", event => {
    if (event.persisted) refreshSession();
});
document.addEventListener("visibilitychange", () => {
    if (!document.hidden) refreshSession();
});
setInterval(() => {
    if (!document.hidden && document.body.classList.contains("admin-signed-in")) refreshSession();
}, 60000);
