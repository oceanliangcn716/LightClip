# LightClip Windows v2 tray client

This directory is an isolated Windows GUI for the LAN v2 core. The older
`LightClip.Group` project remains unchanged. Publish this project as
`LightClip.exe`, then place the matching `LightClipCore.exe` beside it:

```powershell
dotnet publish .\windows\v2\LightClip.v2.csproj -c Release -r win-x64 `
  --self-contained true -p:Platform=x64 -o .\dist\lan4\LightClip-Windows-x64-1.0.1
dotnet publish .\windows\v2\LightClip.v2.csproj -c Release -r win-arm64 `
  --self-contained true -p:Platform=ARM64 -o .\dist\lan4\LightClip-Windows-arm64-1.0.1
```

The core executable is a sibling file, not a child process command-line
argument. The GUI starts it hidden, drains stdout/stderr, and exchanges
newline-delimited UTF-8 JSON. It sets `LIGHTCLIP_DATA` to the per-user
`%LOCALAPPDATA%\LightClip\v2` directory.

The GUI uses an STA hidden WinForms window and `AddClipboardFormatListener`.
It captures Unicode text, a lossless PNG (or converts a native DIB to PNG),
and `CF_HDROP` file/folder paths without enumerating directories. A native
sequence check is performed before and after every read/write. Remote writes
carry a process-local marker format; both the marker and the resulting native
sequence suppress clipboard echoes.

Text and image captures are staged below
`%LOCALAPPDATA%\LightClip\v2\staging` until the core emits the matching
`captured` event. Inbound extracted paths are read but never removed by the
GUI. A bounded startup sweep removes abandoned GUI staging directories.

The first run asks only for the exact shared password (1–128 UTF-8 bytes).
The GUI saves it using current-user DPAPI before starting the connection.
When login startup is enabled, the client checks its current-user Run
entry on launch and repairs missing or stale paths. Exiting the application
preserves the group. Leaving the group removes the saved credential and
startup entry. The password is kept out of logs and diagnostics.

From macOS, `./build-lan-windows.sh` cross-publishes both self-contained RIDs
with the .NET 10 SDK, bundles the matching core, and creates ZIP files and
per-user installers using Python 3 and NSIS 3. The installation directory
is separate from the user's previous LAN profile.
