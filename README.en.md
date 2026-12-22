# Palim

A Windows tray app that copies your working folders to another folder, such as one synced by OneDrive, as you save, and safely restores files you have broken.

[日本語](README.md)

![Home screen with everything up to date](docs/images/en/home.png)

## Features

- **Back up without moving your folders.** Files are copied one way into an ordinary folder you choose, a few seconds after you save. Choose a synced folder such as OneDrive to keep them in the cloud too.
- **Deleting at the source keeps the copy.** Deletions are not mirrored.
- **Choose what is copied:** everything, all but some extensions, or only some extensions. Folder names can be skipped (`.gnupg` and `.ssh` by default).
- **Restoring keeps what you had.** Automatic copying stops, and the current files are saved aside before the ones you pick are restored.
- **No silent overwrites.** If the copy was changed elsewhere, Palim stops and tells you.
- Multiple folders, tray residency, and optional start with Windows.
- **Go back to an older version.** Content that gets overwritten is also saved on this PC; History lists it, compares it line by line and restores it.
- **Snapshots.** Save the source as it is at one time and restore selected files later.
- **Integrity check and mass change detection.** Find missing or damaged copies. When many files change at once, copying stops and asks you first.
- **Exclusions:** presets, a file size limit and `.gitignore`.
- **More destinations and takeover.** Copy one source to several places, or take over an existing destination from a new PC.
- A file another program holds open is listed as pending while the others keep copying.
- The tray icon shows the state: up to date, copying, paused, or needs attention.

The interface is Japanese on Japanese Windows and English otherwise.

## Destinations

Any ordinary folder works, except the top of a drive or a share. A folder on a network share works both as `\\server\share\folder` and through a mapped drive such as `Z:`. Copying and restoring have been tested with OneDrive and with a network share (behaviour on disconnection has not); other sync folders and external drives have not. Whether you can go back to an older version depends on your sync service's version history.

## Install

Download `palim-<version>-x64-Setup.exe` (`arm64` for Arm PCs) from [Releases](https://github.com/n624-dev/palim/releases/latest) and run it.

- Windows 10 1809 or later. No administrator rights needed; runtimes are included.
- The installer is not signed. If Windows warns you, choose "More info", then "Run anyway". You can check the download against `SHA256SUMS.txt` in the same release.
- The arm64 build has not been tested on real hardware.

## Usage

1. Choose "Add folder" and pick the source and the destination.
2. Check the number of files and choose "Start backup".

![Choosing which files to copy](docs/images/en/add.png)

Closing the window leaves Palim in the tray; right-click the tray icon to exit. Turn on start with Windows in Settings (off by default).

## Restoring files

1. Choose "Restore files". Automatic copying stops.
2. For an older version, restore the copied file with your sync service's version history ([OneDrive](https://support.microsoft.com/en-us/onedrive/restore-a-previous-version-of-a-file-stored-in-onedrive)) and wait for the download.
3. Check the files, then "Review checked files" and "Save current and restore".
4. Choose "Finish restore".

![Choosing files to restore](docs/images/en/restore.png)

## Before you rely on it

- **A finished copy is not a finished upload.** Check the sync state in your sync service.
- Not every save is guaranteed to become a cloud version; retention depends on your sync service's settings.
- Symbolic links and junctions are not supported.
- Palim preserves file contents, not permissions or a point-in-time snapshot of a whole folder.
- Palim also saves previous versions on this PC. New installations automatically delete these local copies after 90 days. Existing installations keep them indefinitely unless you change the setting.
- There is no warranty. Keep another copy of anything important.

Settings and saved versions are in `%LOCALAPPDATA%\Palim`. Uninstalling keeps them and the copies. Palim itself sends nothing over the network; your sync service does the upload.

## Development

See [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) (Japanese).

## License

[MIT](LICENSE)

## CLI and MCP

Run `palim-cli list --json` beside Palim.exe to find folder IDs. Use `status` for all folders or pass an ID to `pending`, `history`, `backup`, `pause`, `resume` or `verify`. Copy a non-null `PreservedPath` from history for `diff ID "PreservedPath"` or `restore ID "PreservedPath" --yes`. Restore preserves the current file and leaves copying paused. With the app closed, `resume` runs once and remembers the next resident start. Both modes honor `PALIM_DATA`.

`palim-cli mcp` speaks MCP 2025-11-25 over stdio. ReadOnly allows status, history, preserved text up to 256 KiB and diffs against current files. Write adds backup, pause, resume and verify. Execute adds restore with `yes: true`. Only connect trusted clients.
