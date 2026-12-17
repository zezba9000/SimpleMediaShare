# VLC-Video-Share
Simple HTTP server designed around sharing Video or Audio to VLC compatible devices
* Simply copy URLs and paste them into VLC streams and it just works.
* Or download files to other devices.
* To host, pass in the folders you want to share: `VLCVideoShare <path-to-folder> <path-to-folder> ...`
* Browse to `http://localhost:8085/` on the server. Select a folder and use **Copy link** to open a network stream in VLC. Turn off **Use remote IP links** to use the address in your browser instead.

## Other options
* Password protection: ```--Pass=abc123```
* Enable the separate admin page: `--admin-pass=<password>` or `--admin-pass <password>`. Without it, `/admin` is disabled.
* Open NAT/UPnP on router for quick share: ```--OpenNAT``` (NOTE: manual port forwarding can be faster on routers)
* Use a custom port: ```--Port=1234``` (default is 8085)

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

### Generate missing images
1. Install [FFmpeg and FFprobe](https://ffmpeg.org/download.html) on the server's `PATH` or put both executables beside `VLCVideoShare`. The server needs write access to the media folders. Neither tool is needed to display existing images.
2. For movie and TV artwork, set the server environment variable `TMDB_READ_TOKEN` to your [TMDB API Read Access Token](https://www.themoviedb.org/settings/api) before starting the server. Searches send titles, years and folder names to TMDB, not video files. Leave the token unset for local-only generation.
3. Start the server, for example in PowerShell:

   ```powershell
   $env:TMDB_READ_TOKEN = '<your TMDB read access token>'
   .\VLCVideoShare.exe 'D:\Movies' 'D:\Shows' --Pass='<share password>' --admin-pass='<separate admin password>'
   ```

4. Open `http://localhost:8085/admin`, sign in and click **Generate missing thumbnails**. The scan runs one item at a time across all shares, including subfolders, and never replaces existing JPGs. You can leave the page and return to see progress.

The server reads embedded title and date tags and checks filenames (including `S01E01` episodes). If TMDB is unavailable or has no matching artwork, FFmpeg extracts a frame halfway through the video. **Include folder covers** also looks up folder names as movies or shows, falling back to artwork from a video or subfolder. To regenerate a specific cover, remove its JPG and rescan.

Use a trusted network or HTTPS reverse proxy: plain HTTP is unencrypted, and VLC stream URLs include the share password. The admin password is separate and is never added to stream URLs. The admin session expires after eight hours or on another admin sign-in.

This product uses the [TMDB](https://www.themoviedb.org/) API but is not endorsed or certified by TMDB.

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

## Building (NOTE: you can swap '\*-x64' with '\*-arm64' or '\*-arm')
* Windows (needs .NET installed): ```dotnet publish -r win-x64 -c Release```
* Windows (doesn't need .NET installed): ```dotnet publish -r win-x64 --self-contained -c Release```
* Windows (AOT doesn't need .NET installed): ```dotnet publish -r win-x64 -c Release /p:PublishAot=true```
</br></br>
* macOS (needs .NET installed): ```dotnet publish -r osx-x64 -c Release```
* macOS (doesn't need .NET installed): ```dotnet publish -r osx-x64 --self-contained -c Release```
* macOS (AOT doesn't need .NET installed): ```dotnet publish -r osx-x64 -c Release /p:PublishAot=true```
</br></br>
* Linux (needs .NET installed): ```dotnet publish -r linux-x64 -c Release```
* Linux (doesn't need .NET installed): ```dotnet publish -r linux-x64 --self-contained -c Release```
* Linux (AOT doesn't need .NET installed): ```dotnet publish -r linux-x64 -c Release /p:PublishAot=true```