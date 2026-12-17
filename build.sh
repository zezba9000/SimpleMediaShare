#!/bin/sh
set -eu

# Publish for this Mac or Linux host, or pass dotnet publish options such as -r linux-arm64.
if [ "${1:-}" = "--system-ffmpeg" ]; then
    shift
    set -- -p:UseSystemFFmpeg=true "$@"
fi

exec dotnet publish "$(dirname "$0")/VLCVideoShare/VLCVideoShare.csproj" -c Release "$@"
