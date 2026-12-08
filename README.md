# Ajeeth's File Sync Utility

A small Windows desktop folder mirror built with WPF and .NET 8. No third-party packages are required.

## Run

Install the .NET 8 SDK on Windows, then open `FileSyncUtility.csproj` in Visual Studio or run `dotnet run` from this folder.

## Installer package

`installer/AjeethFileSyncUtility.iss` is the Inno Setup recipe for a per-user Windows installer. Publish the self-contained app for `win-x64` into `publish/win-x64`, then compile the script with Inno Setup 7. The setup installs under the current user's Local AppData, creates a Start menu shortcut, and offers an optional desktop shortcut. It does not require the end user's machine to have .NET installed.

Build the package from the repository root with:

```powershell
dotnet publish FileSyncUtility.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o publish\win-x64
& "$env:ProgramFiles\Inno Setup 7\ISCC.exe" installer\AjeethFileSyncUtility.iss
```

## Behavior

- Copies source files that are missing from the destination, preserving relative folders.
- Deletes destination files that are absent from the source. Existing same-path destination files are kept, even if their contents differ.
- Never writes to the source. Source and destination cannot be the same or overlap.
- Scans both trees fully before making changes; scan errors abort before the destination is changed.
- Does not traverse symbolic links or junctions. Source links stop the run before changes; destination links are handled as leaf entries and replaced or deleted without following them.
- Cancel stops between copy chunks and operations; completed destination changes remain in place.
- Activity and paths live only in the current app session. Select rows and press Ctrl+C to copy their paths. Closing the app clears the log.

This is an additions/removals mirror, not a two-way sync or a content comparison tool. Back up important destination data before the first run.
