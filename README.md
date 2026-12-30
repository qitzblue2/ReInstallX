# ReInstallX

ReInstallX is a Windows desktop application for people who are about to reset or reinstall Windows. It scans the PC,
backs up the applications, development environments and data you choose to a USB drive, and brings them back afterwards
when you press **REINSTALL MY APPS**.

![The restore page, opened from the backup drive](docs/restore.png)

Windows 10 (version 1809 or later) and Windows 11, 64-bit. Works with standard and administrator accounts.

- [Install](#install)
- [Back up a PC](#back-up-a-pc)
- [Restore after a reset](#restore-after-a-reset)
- [What is restored, and what is not](#what-is-restored-and-what-is-not)
- [Passwords, keys and encryption](#passwords-keys-and-encryption)
- [Clean up a PC](#clean-up-a-pc)
- [Other features](#other-features)
- [Build from source](#build-from-source)
- [Add support for another application](#add-support-for-another-application)
- [How it works](#how-it-works)

## Install

Every build on GitHub produces two files. Open the **Actions** tab, choose the newest successful run and download the
**ReInstallX** artifact:

| File | Use |
|---|---|
| `ReInstallX-Setup.exe` | Installs ReInstallX for your account, with a Start menu entry. No administrator rights needed. |
| `ReInstallX.exe` | The same program as one portable file. Nothing else has to be installed, not even .NET. |

The files are not code-signed, so Windows SmartScreen may say "Windows protected your PC". Choose **More info**, then
**Run anyway**, if you trust the build you downloaded.

## Back up a PC

1. Connect a USB drive. NTFS or exFAT is best; FAT32 cannot hold files over 4 GB, and such files are listed as skipped.
2. Open **Scan PC** and press **Scan my PC**. Nothing is changed on the PC.
3. Open **Applications** and **Development Environments** and tick what you want back. For every item you can take
   everything, only its settings, or only its settings and data. The panel on the right shows exactly which folders are
   included and how the program will be reinstalled.
4. Open **Backup**, choose the drive, and press **Preview files** to see everything that will be copied or left out.
5. Press **Create Backup**. Every file is read back from the drive and checked before the backup counts as finished.

Close browsers and other programs you are backing up first. Files that are locked are reported, not silently dropped.

**Before you reset Windows**, open the backup once with **Restore** > **Check backup files**, read the list of skipped files,
and keep a second copy of anything you cannot replace.

If a backup is interrupted (the drive is unplugged, the PC restarts), run it again. Files already saved are reused, and an
unfinished backup is never offered for restoration.

## Restore after a reset

1. Connect the drive and start `ReInstallX_Backup\ReInstallX.exe` from it. If ReInstallX is already running, it announces
   "ReInstallX backup detected." when the drive is connected.
2. Read the compatibility check, then press **REINSTALL MY APPS**, or **Choose what to restore** to pick programs, single data
   groups or single files.
3. Windows asks for permission when a step needs administrator rights.

Restoration runs in this order: prerequisites and drivers, runtimes, development environments, shared dependencies,
applications, settings, your data, environment variables and PATH, and Windows preferences. A failed step does not stop
the others. You can retry or skip any step, and continue after a crash or restart. At the end you get a report of what
was restored, what failed and what needs you.

Programs that are already installed are left alone. Existing files that would be replaced are kept as a copy.

## What is restored, and what is not

Every item carries one of these labels:

| Label | Meaning |
|---|---|
| Fully portable backup | A program that needs no installation is copied completely |
| Reinstallable through an installer | A saved installer from the publisher is used |
| Package-manager reinstall | Installed again with winget, Microsoft Store, Chocolatey, Scoop, Steam or Epic |
| Data and settings backup only | Only settings or data are saved, not the program |
| Manual restoration required | You have to install the program; ReInstallX reminds you |
| Unsupported | Cannot be backed up in a useful way |

ReInstallX never copies an installed program folder and calls it a restored application. Only truly portable programs
are copied. These limits come from Windows or from the applications themselves:

| | What happens |
|---|---|
| Chrome, Edge and Brave passwords, cookies and logins | **Not saved.** Windows encrypts them for one installation, so a copy is useless elsewhere. Use the browser's sync or its password export before the reset. Bookmarks, history and preferences are saved. |
| Browser extensions in Chrome, Edge and Brave | Come back through the browser's sync |
| Steam and Epic games | You sign in and confirm; the launcher downloads the game |
| Docker images, containers and volumes | Not included. Use `docker save` and export the volumes you need |
| Unity editors, Unreal Engine | Reinstalled through Unity Hub or the Epic launcher, by you |
| Licences and Windows activation | Never copied. Sign in or enter your key again |
| Drivers | Saved separately and only installed for devices that are present in the PC |
| Exact old versions | Requested first. If a version can no longer be downloaded, ReInstallX asks before installing another one |
| Programs that no package manager knows | Reinstalled only if you saved an installer; otherwise manual |

An internet connection is needed for everything whose installer was not saved. To avoid that, tick **Save its installer too**.
Installers are downloaded only through winget from the publisher, checked against winget's hash and their signature, or
taken from files you already have. ReInstallX never searches third-party download sites.

## Passwords, keys and encryption

- Files that hold passwords, cookies, tokens or private keys are recognised by name and content and **left out by default**.
  The preview lists them. No automatic check catches everything, so read the preview if your folders hold secrets.
- To include SSH keys, Firefox logins or tokens, choose a password for the backup and switch on **Include passwords, SSH keys
  and tokens that can be moved**. This is not possible without encryption.
- With a password, the backup's files and its list of contents are encrypted with AES-256-GCM. The key is protected with
  PBKDF2-SHA512 (600,000 rounds). `backup_info.json` stays readable and shows the PC name, dates, and totals.
- **A forgotten password cannot be recovered.**
- Without a password, anyone who has the drive can read your files.

## Clean up a PC

**Cleanup** finds applications you have not used for a month (or 3, 6 or 12 months) and files that only take up space. It
shows everything first, and removes only what is ticked, after you confirm.

| | Ticked for you | What happens |
|---|---|---|
| Applications with a last use longer ago than the chosen time | Yes | Removed with their own uninstaller. Their settings usually stay. |
| Applications without a record of use, development tools, and programs with background parts | No | Listed as "Not certain" |
| Temporary files older than a week, crash reports, File Explorer previews, browser caches | Yes | Deleted. Windows and the browsers create them again. |
| File Explorer's recent files list, Recycle Bin | No | Deleted for good |
| Files lying in Downloads that have not changed in the chosen time | No | Moved to the Recycle Bin |

- The last use comes from Windows' own record of started programs, from Steam, and from changes to a program's settings. Windows
  does not record everything: a program that is only started by another one can look unused. **Read the list before you confirm.**
- Windows components, drivers, runtimes, Microsoft Edge, running programs, and programs that others need are never offered.
  Epic games, portable programs, and Chocolatey or Scoop packages are not offered either; remove those with their own tools.
- Uninstalling cannot be undone. Back an application up first if you may want it back.
- Documents, pictures and other personal folders are never touched.

## Other features

- **Incremental backups and versions.** Backing up to the same drive writes only new and changed files. Older versions stay
  available, five by default.
- **Backup History.** Compare a version with this PC, check its files, see what was left out, or delete it.
- **Scheduled backups.** Daily or weekly, set in **Settings**, while you are signed in and the drive is connected.
  Credentials are never part of a scheduled backup.
- **Move to another PC.** Start the program from the drive on the new PC. Paths are adapted to the new user name.
- **Exclusions.** Add patterns such as `*.iso` in **Settings**. Temporary files, page files, hibernation files and caches are
  always left out unless you explicitly select a cache.

ReInstallX keeps its last scan, settings and restoration records in `%LOCALAPPDATA%\ReInstallX`. It sends nothing about
you or your PC anywhere; the only network traffic comes from the package managers it starts.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet build -c Release
```

```powershell
dotnet test -c Release
```

```powershell
dotnet publish src/ReInstallX.App -c Release -p:PublishSingleFile=true -o publish
```

`publish\ReInstallX.exe` is the finished program. For the setup program, install [Inno Setup 6](https://jrsoftware.org/isinfo.php)
and compile `installer\ReInstallX.iss` after publishing.

When started with `dotnet run`, the program is not a single file and cannot place itself on the backup drive. Use a published
build for real backups.

The core library and its tests also run on Linux and macOS. Tests that install and remove real software, and change the Task
Scheduler, run only when the environment variable `RIX_E2E` is `1`. **Do not set it on a PC you use**; the build server does.

| Project | Contents |
|---|---|
| `src/ReInstallX.Core` | Scanning, backup format, encryption, restoration, application handlers. No Windows-only code. |
| `src/ReInstallX.Windows` | Registry, processes, signatures, drives, DPAPI, elevation, Task Scheduler |
| `src/ReInstallX.App` | The WPF user interface |
| `tests` | Core tests with a simulated PC, and tests against a real Windows |

## Add support for another application

Known applications are described by JSON files in `src/ReInstallX.Core/Handlers/Definitions`; `handler.schema.json` documents
every field. You do not have to rebuild: put your own file in `%LOCALAPPDATA%\ReInstallX\Handlers`
(**Settings** > **Open my rules folder**), restart ReInstallX and scan again. A file with
the `id` of a built-in handler replaces it.

```json
{
  "id": "example-editor",
  "name": "Example Editor",
  "category": "DevelopmentTools",
  "match": { "names": ["^Example Editor"], "wingetIds": ["Example.Editor"] },
  "winget": "Example.Editor",
  "processes": ["example"],
  "data": [
    {
      "id": "settings",
      "label": "Settings",
      "kind": "Settings",
      "roots": [{ "path": "%APPDATA%\\ExampleEditor", "exclude": ["/Cache/**"] }]
    }
  ],
  "registry": ["HKCU\\Software\\ExampleEditor"]
}
```

Data paths must start with a known folder such as `%APPDATA%`, and only `HKCU\Software` registry keys are accepted. Handlers
are never loaded from a backup.

## How it works

```
ReInstallX_Backup/
  ReInstallX.exe          starts the restoration on the new Windows
  backup_info.json        what this backup is, readable without a password
  manifest.json           newest list of contents (manifest.json.enc when encrypted)
  Versions/               the list of contents of every version
  Installers/  ApplicationData/  Development/  Environment/
  Configurations/  PackageManifests/  RegistryExports/  Recovery/  Logs/
```

- Files are stored in ordinary ZIP archives, so an unencrypted backup can be opened without ReInstallX. Every file has a
  SHA-256 checksum in the manifest, which is checked after the backup and again before a file is restored.
- Archives are written under a temporary name and renamed when complete. A version exists only once its manifest is written.
- The manifest contains no commands. Package names are validated and turned into fixed calls to the package manager, so a
  manipulated backup cannot run commands of its own. An installer saved in the backup is checked before it runs, and you are asked first if it is unsigned.
- Restored files cannot be written to Windows or startup folders. Registry values are written only to approved per-user
  keys; services and system-wide keys are never restored.
- The program runs without administrator rights. Steps that need them go through a separate helper that accepts a small, fixed set of operations.
