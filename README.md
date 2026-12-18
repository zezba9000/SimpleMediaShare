# SimpleMediaShare
An HTTP server for streaming video and audio to VLC and other compatible players, or downloading files to other devices.

* To host, pass in the folders you want to share: `SimpleMediaShare <path-to-folder> <path-to-folder> ...`
* Browse to `http://localhost:8085/` on the server. **Play** opens VLC on mobile. On desktop, it downloads a single-item `.m3u8` playlist. Associate `.m3u8` files with VLC and open the playlist if your browser doesn't open it automatically.
* **Copy link** copies the same stream URL. Turn off **Use remote IP links** to use the address in your browser instead.

## Other options
* Show the **Download** button: `--allow-downloads`. It is hidden by default. This only controls the button; anyone with a stream URL can still save the media.
* Password protection: `--pass <password>`
* Enable the separate admin page: `--admin-pass <password>`. Without it, `/admin` is disabled.
* Share a TV collection with `-shows:<folder-path>` or a movie collection with `-movies:<folder-path>`. Repeat either option for multiple collections. Quote the whole argument for paths with spaces, e.g. `"-shows:E:\TV Shows"`.
* Open NAT/UPnP on router for quick share: `--open-nat` (NOTE: manual port forwarding can be faster on routers)
* Use a custom port: `--port 1234` (default is 8085)

## Thumbnails
Place a JPEG next to a video with the same base name, or put `folder.jpg` **inside** a folder (including a shared root). Refresh the library to see changes. These files are used as artwork instead of separate downloads. Missing or unreadable artwork falls back to an icon.

```text
Shows/
  folder.jpg
  Alpine Trails/
    folder.jpg
    Alpine Trails S01E01.mkv
    Alpine Trails S01E01.jpg
```

### Manage thumbnails
1. Give the server write access to the media folders. Builds include FFmpeg and FFprobe by default. Only the [Linux system-FFmpeg option](#building) requires installing both tools separately.
2. For movie and TV artwork, set the server environment variable `TMDB_READ_TOKEN` to your [TMDB API Read Access Token](https://www.themoviedb.org/settings/api) before starting the server. Searches send titles, years and folder names to TMDB, not video files. Leave the token unset for local-only generation.
3. Start the server, for example in PowerShell:

   ```powershell
   $env:TMDB_READ_TOKEN = '<your TMDB read access token>'
   .\SimpleMediaShare.exe '-movies:D:\Movies' '-shows:D:\Shows' --pass '<share password>' --admin-pass '<separate admin password>'
   ```

4. Open `http://localhost:8085/admin`, sign in and confirm **Generate missing thumbnails**. By default, the scan skips existing JPGs and leaves folder covers alone. It runs one item at a time across all shares, including subfolders. You can leave the page and return to see progress.

Both scan options are off by default:
* **Include folder covers** generates `folder.jpg` using a TMDB match for the folder name or artwork from a video or subfolder.
* **Regenerate all thumbnails** replaces existing video JPGs, including custom artwork. It replaces folder covers only if **Include folder covers** is also checked.

All generated or uploaded thumbnails are saved as **195 × 109 JPEGs**, stretching the image to fit. **Check & resize all thumbnails** checks existing video thumbnails and `folder.jpg` covers across all shares, including folders without videos. It only rewrites mismatches, never generates missing images, and reports resized, already correct, and error counts.

**Delete all thumbnails** permanently removes JPGs matching videos across all shares after confirmation. It also removes `folder.jpg` covers if **Include folder covers** is checked. Both replacement and deletion affect custom artwork, not just generated images.

While **Admin signed in** appears in the header, the library also offers these actions, each with confirmation:
* **Videos and folders:** Choose a JPEG, PNG or WebP image (up to 16 MiB) to replace the thumbnail, or download the existing JPG unchanged.
* **Video:** Regenerate or delete the thumbnail beside a video. The preview updates in place, and failed regeneration keeps the previous JPG.
* **Folder:** Regenerate video thumbnails in that folder and its subfolders, optionally including folder covers. Delete just the folder’s cover, or explicitly include all video thumbnails and subfolder covers inside it.

In ordinary shares with TMDB enabled, the server tries the embedded movie or show title first. If the tags are missing, generic, or don't yield artwork, it searches again using the cleaned filename (including `S01E01` episodes) without carrying over the embedded year. Identical searches run only once. FFmpeg captures the midpoint frame only when no TMDB artwork is available.

In a `-shows:` share, videos at every depth always use their own midpoint frame. With **Include folder covers** enabled, only folders directly under the marked root get a generated `folder.jpg`. The server searches TMDB for a TV series by folder name and falls back to an episode thumbnail. For `D:\Shows\Alpine Trails\Season 1\Episode.mkv`, only `Alpine Trails` gets a cover, not `Shows` or `Season 1`. Existing covers are not removed.

In a `-movies:` share, videos at every depth keep the normal TMDB and midpoint-frame lookup. With **Include folder covers** enabled, only folders directly under the marked root get a generated `folder.jpg`. The server searches TMDB for a movie using the folder name and year, falling back to a video thumbnail from inside. For `D:\Movies\Alpine Trails (2024)\Extras\Trailer.mkv`, only `Alpine Trails (2024)` gets a cover.

Use a trusted network or HTTPS reverse proxy: plain HTTP is unencrypted, and stream URLs and downloaded playlists include the share password. The admin password is separate and is never added to stream URLs. The admin session expires after eight hours or on another admin sign-in.

This product uses the [TMDB](https://www.themoviedb.org/) API but is not endorsed or certified by TMDB.

## Windows filename compatibility
In **Admin → Fix Windows filenames**, confirm to rename incompatible files and folders on disk inside all shares. The server replaces invalid characters (including `:` and control characters) with `_`, trims trailing dots and spaces, prefixes reserved device names such as `NUL` with `_`, and adds numbered suffixes to avoid case-insensitive conflicts. It skips hidden entries and links, and never renames configured share roots or their ancestors.

Back up important files first. Existing links and playlists may stop working after a rename. The Admin page shows counts and the last change or error; the server console logs each change and error. Refresh the library afterward.

For names written by Linux, running the server on Linux with the drive mounted is the most reliable option. Windows can sometimes rename an otherwise inaccessible entry using its short (8.3) name. If Windows cannot enumerate or open the entry, run the repair from Linux. An incompatible name alone does not indicate NTFS corruption, and this action does not run a disk repair.

## Firewall (Allow port on different OSes)
* Windows:
    * Add access rule: ```netsh http add urlacl url=http://+:8085/ user=Everyone```
    * List access rule: ```netsh http show urlacl```
    * Remove access rule: ```netsh http delete urlacl url=http://+:8080/```
    * Add firewall rule: ```netsh advfirewall firewall add rule name="Allow Port 8085" dir=in action=allow protocol=TCP localport=8085```
    * Show firewall rule: ```netsh advfirewall firewall show rule name="Allow Port 8085"```
    * Remove firewall rule: ```netsh advfirewall firewall delete rule name="Allow Port 8085"```
* macOS: ```(Nothing needed for port 8085)```
* Linux: ```(Nothing needed for port 8085)``` or ```sudo ufw allow 8085```

## Building
Install the .NET 11 SDK. From the repository root, publish a Release build for the current machine:

* Windows: `.\build.bat`
* macOS or Linux: `sh ./build.sh`
* Linux with system FFmpeg: `sh ./build.sh --system-ffmpeg` (install `ffmpeg` and `ffprobe` on the server's `PATH`).

The scripts forward additional `dotnet publish` options. Use `-r` to target another platform, or `--self-contained` to include the .NET runtime. For example, `sh ./build.sh -r osx-arm64 --self-contained`. Without `--self-contained`, install the .NET 11 runtime on the server.

Equivalent commands without the scripts:

```sh
dotnet publish SimpleMediaShare -c Release -r win-x64
dotnet publish SimpleMediaShare -c Release -r osx-arm64
dotnet publish SimpleMediaShare -c Release -r linux-x64
dotnet publish SimpleMediaShare -c Release -r linux-x64 -p:UseSystemFFmpeg=true
```

Use `x64` or `arm64` for each platform. Both `dotnet build` and `dotnet publish` automatically restore the target's [DevEnvy FFmpeg LGPLv2 binaries](https://www.nuget.org/packages/DevEnvy.FFmpeg.Binaries.LGPLv2.Runtime.win-x64/) into the NuGet cache. The Linux system option skips this download and packaging. No tools are downloaded at server startup.

Deploy the **entire publish directory** printed by the command, including `Http`, the native libraries and `FFmpeg-THIRD-PARTY-NOTICES.txt` when bundled. If transferring a Unix build from Windows or through a format that drops executable permissions, run `chmod +x SimpleMediaShare ffmpeg ffprobe` in the destination directory (only `SimpleMediaShare` for system FFmpeg).