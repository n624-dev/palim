# Palim

[日本語](README.md)

A Windows tray app that copies your working folders to another folder, such as one synced by OneDrive, as you save, and safely restores files you have broken. Made for the moment you overwrite something by mistake.

![Home screen with everything up to date](docs/images/en/home.png)

## Features

**Copying**

- Your folders stay where they are. Files are copied one way to a folder you choose, a few seconds after you save.
- Deleting at the source keeps the copy.
- Choose what is copied by extension, folder name, file size and `.gitignore`.
- Add several folders, and copy one folder to more than one place.
- A file another program holds open is listed as pending while the others keep copying, and is copied once closed.

**Restoring**

- History lists earlier versions, compares them line by line and restores them.
- Snapshots save the source as it is at one time, so you can restore selected files later.
- Take over an existing destination from a new PC.

**Safety**

- If the copy was changed elsewhere, Palim stops and tells you instead of overwriting it.
- When many files change at once, copying stops and asks you first.
- Check the destination and saved versions for missing or altered files.

## Install

Download the file for your PC from [Releases](https://github.com/n624-dev/palim/releases/latest) and run it.

| PC | File |
|---|---|
| Most Windows PCs | `palim-<version>-x64-Setup.exe` |
| Windows on Arm (checked in CI, not on a physical PC of our own) | `palim-<version>-arm64-Setup.exe` |

- Windows 10 1809 or later. No administrator rights needed; runtimes are included.
- The installer is not signed. If Windows warns you, choose "More info", then "Run anyway". You can check the download against `SHA256SUMS.txt` in the same release.

## Usage

1. Choose "Add folder" and pick the source and the destination.
2. Check the number of files and choose "Start backup".

![Choosing which files to copy](docs/images/en/add.png)

Closing the window leaves Palim in the tray; right-click the tray icon to exit. Turn on start with Windows in Settings.

The mark on the tray icon shows the state: a green check for up to date, blue arrows while copying, yellow when paused and orange when something needs your attention.

### Destinations

Any ordinary folder works, except the top of a drive or a share. A folder on a network share works both as `\\server\share\folder` and through a mapped drive such as `Z:`.

Copying and restoring have been tested with OneDrive and a network share. Disconnecting a share and removing a drive are checked in CI with simulations such as virtual disks. Other sync folders such as Dropbox, and physical external drives, have not been tested.

### Files in use and warnings

A file that is merely in use is counted while Palim stays green and waits. If it cannot be copied for long, Palim asks for attention.

| Situation | Warns after |
|---|---|
| Another app is using the file | 24 hours (Settings: immediately, 1 hour, 8 hours, 3 days or never) |
| Access is denied | 15 minutes |
| A file and a folder of the same name collide, and the like | Immediately |

## Restoring files

Restoring stops automatic copying and keeps what you had before.

If some files cannot be read when you save a snapshot, Palim asks whether to save it without them.

**From the current copy**

1. Choose "Restore files".
2. Check the files, then "Review checked files" and "Save current and restore".
3. Choose "Finish restore".

![Choosing files to restore](docs/images/en/restore.png)

**To an earlier version**

- For versions saved on this PC, open History and pick the file.
- For versions kept by your sync service, choose "Restore files", restore the copied file with the service's version history ([OneDrive](https://support.microsoft.com/en-us/onedrive/restore-a-previous-version-of-a-file-stored-in-onedrive)), wait for the download, then select it.

## Command line and AI tools (MCP)

Use `palim-cli`, installed beside Palim. Run `palim-cli list` to find folder IDs.

| Command | What it does |
|---|---|
| `palim-cli status [ID]` | Show the state |
| `palim-cli pending ID` | Show pending files |
| `palim-cli history ID` | Show history |
| `palim-cli diff ID PreservedPath` | Compare a saved version with the current file |
| `palim-cli restore ID PreservedPath --yes` | Restore a saved version (leaves copying paused) |
| `palim-cli backup ID` | Copy now |
| `palim-cli pause ID` / `resume ID` | Pause, resume |
| `palim-cli verify ID` | Check integrity |

`PreservedPath` comes from the output of `history`. Add `--json` for JSON output.

`palim-cli mcp` runs an MCP server over stdio. Choose in Settings what AI tools may do, and only connect clients you trust.

The setting limits only what goes through MCP. An AI that can run commands can call `palim-cli` directly.

| Setting | Allowed |
|---|---|
| Read | State, history, saved text up to 256 KiB and diffs |
| Read and write | Also copy, pause, resume and verify |
| Read, write and execute | Also restore |

## Before you rely on it

- **A finished copy is not a finished upload.** Check the sync state in your sync service.
- **Making the copy online-only does not keep the space free.** Palim reads the copied files to detect changes made to them, so they are downloaded again.
- Not every save is guaranteed to become a cloud version; retention depends on your sync service's settings.
- Symbolic links and junctions are not supported.
- Palim preserves file contents, not permissions or the state of a whole folder.
- Versions saved on this PC are deleted after 90 days on new installations. Existing installations keep them until you change the setting.
- There is no warranty. Keep another copy of anything important.

## Data

Settings and saved versions are in `%LOCALAPPDATA%\Palim`. Uninstalling keeps them and the copies. Palim itself sends nothing over the network; your sync service does the upload.

## Development

See [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) (Japanese). The interface is Japanese on Japanese Windows and English otherwise.

## License

[MIT](LICENSE)
