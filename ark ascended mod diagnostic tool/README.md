# ASA Mod Doctor

A small Windows tool that diagnoses ARK: Survival Ascended client and server mod libraries. It checks local disks, reachable Windows network shares, and server files over FTP, explicit FTPS, or SFTP. Repairs are available for supported local client libraries.

In tested game paths, damaged or incomplete mods could still appear installed; other interrupted updates disappeared from the installed list while remaining Pending in the library. This tool reports the recorded state and what it can verify on disk separately.

Public engineering documents: [technical validation findings](https://github.com/bushome/arkascendedpcsinglemodrepairguide/blob/main/docs/ASA-Mod-Doctor-Technical-Findings.md) and [C++ startup-validation proposal](https://github.com/bushome/arkascendedpcsinglemodrepairguide/blob/main/docs/Startup-Validation-Proposal.md).

## What it shows

Each mod in the list gets a state:

| State | Meaning |
|---|---|
| 🟢 **Valid** | Entry is `Normal`, its folder exists, and its size matches the installed version exactly. |
| 🟠 **Update reported** | The game records `OutOfDate`. Check the intended version in the game. |
| 🟠 **Version differs** | Installed and latest-known file IDs differ. That alone does not establish which build is newer. |
| 🟠 **Metadata inconsistent** | File records inside the library disagree. Review the conflicting records before treating the entry as an ordinary update. |
| 🟢 **Development build** | A build you have explicitly marked for testing. Integrity checks still apply. |
| 🔴 **Invalid** | The game marked it Invalid, for example after its folder went missing. Restoring complete files did not clear this state in the tested restart flow. |
| 🔴 **Pending download** | An installation or update is `Pending`. Any recorded installed folder is inspected separately. |
| 🔴 **Problem** | Folder missing, size mismatch, wrong file version in the folder, incomplete install record, and so on. The details panel says which. |

Premium mods get **( Premium )** after their name. Mods pulled in by dynamic downloading (to show other players' cosmetics) are tagged **Dynamic download**.

Missing verification metadata, unavailable file access, and files that change during a check are reported separately from fingerprint mismatches. A warning is not automatically an update notice.

## Conflicting library metadata

The tool compares installed-file records with matching file IDs in the library's cached project records. It identifies conflicting publication/content metadata, ambiguous references, and a latest-known file that disagrees with the project main file already recorded as installed. It does not assume a higher numeric file ID is newer. Ordinary older-installed/newer-target records remain version notices.

Select **Review metadata…** on a complete `Normal` or `OutOfDate` entry to inspect cached findings or explicitly check its live public target. Cached records can suggest conditional changes, but even mutually agreeing records can be stale. A fresh public reference can establish a candidate for a stale OutOfDate flag or consistently stale publication fields. Ambiguous, incomplete, different-content, Pending/Invalid, unmanaged, or intentionally selected test-build cases cannot be normalized by this repair. Matching installed fingerprints alone cannot certify the latest public release.

The **Metadata inconsistencies** filter and footer count separate these entries from ordinary version notices. Fingerprint mismatches and other file problems retain priority. Preview opening rechecks library content, never loads user_info.json, and never applies changes. Server/network sources remain read-only.

For a recognized local Windows or Game Pass client library, a successful **Verify against live reference** enables **Apply metadata repair…** when the exact candidate agrees with the live target. Close ARK, review the proposed changes, and confirm Apply. The repair repeats reference verification while holding existing mod files against writes/deletion, checks the public target again before committing, and aborts on changing records, contents, target, or game startup. It saves and verifies an exact backup under `%LOCALAPPDATA%\AsaModDoctor\backups\metadata-…`, then replaces `library.json` and reloads the saved entry to validate it. Validation failure attempts restoration without overwriting a new external change. Backup folders include restore instructions. A crash/recovery copy may remain beside the library if a transaction is interrupted.

Only the listed stale publication/version fields are corrected: installed publication state, latest-known file record (including associated known metadata when the ID changes), publication of an agreeing same-ID cached project file, and an obsolete OutOfDate status. Raw project status/main-file cache is left intact when it is not needed for this correction. Installed identity, folder, preferences, unknown JSON fields, UTF-8 BOM presence and original trailing line ending are retained. `user_info.json` is neither read nor edited by this repair; mod contents are unchanged. Existing other repair actions retain their separate behavior. ASR's original three-field repair was retained across an actual tester ARK launch/shutdown; broader candidate variants have regression coverage and await further field trials.

### Check the live public target

Within **Review metadata…**, enter a **CurseForge Core API key**. The key stays in memory unless you click **Save key locally**. Saving is optional and does not require a network lookup. The saved key is kept in Windows Credential Manager for your Windows account on this PC and loads automatically the next time the app starts. **Forget saved key** removes that stored copy while keeping the current session usable. Typing or checking a different key does not overwrite a saved key; click Save to replace it.

Server/library dropdown entries are saved separately in `%LOCALAPPDATA%\AsaModDoctor\settings.json`. Keys do not go in that profile/history JSON or in the executable. No hosted intermediary is used. If local credential storage is unavailable, session-only entry still works. This uses application API access, independently of the game's player sign-in or premium ownership checks. No game sign-in token is read.

Choose the correct platform and click **Check public target**. The tool requests the platform's current project main-file record, then independently retrieves that exact file's metadata. The lookup validates project/game identity, archive platform, public Release state, installed size and module fingerprints. Ambiguous, missing, restricted/early-access, Beta/Alpha, or incomplete references stay unavailable. Windows, Windows GDK, Windows Server, and Linux Server are separate selections; the tool does not pick a target by the largest file ID. Unknown source platforms require an explicit selection.

If the target file ID matches the installed record and the entry is not marked as an intentional test build, **Verify against live reference** checks actual contents against the API fingerprints and size. It does not rely on the cached installed fingerprints. The API target and library are rechecked around verification. A changing target/library discards the result; a different target ID requires a real mod update rather than a metadata edit. Files outside the reference modules prevent a complete reference match.

Local/share checks read the existing files. FTP/FTPS/SFTP reference verification asks before downloading temporary copies from the configured server, supports cancellation, and cleans them afterward. The API lookup itself downloads metadata only. Changing the key/platform or starting a failed/canceled check invalidates prior live evidence in that dialog. Verification displays distinguish an observed public-reference match from a cached installed-record file check. A matching result alone does not apply corrections; only the explicit local Apply action writes metadata. Server/network/protocol repairs remain unavailable.

API reference: [REST authentication and file metadata](https://docs.curseforge.com/rest-api/), [platform request headers](https://docs.curseforge.com/docs/game-integration/unreal/game-info-and-platforms/).

## Development and test builds

The tool displays the publication status and release type stored in the library. These fields may be stale: `ReadyForReview` can remain in the library after a build becomes public, and `Release` alone does not establish public availability. Stored publication status does not automatically classify a build as development or suppress a version notice.

For a build you know you installed for testing, select **Mark intentional test build**. This changes version messaging for that source, project, and installed file only. It expires when the tool next observes a different installed file or the mod's removal. Use **Clear intentional test build** to remove it manually.

Marked test builds retain size and fingerprint checks. A differing latest-known file or a game-recorded `OutOfDate` remains visible in details, without recommending a change to an unverified development target. The tool does not use player sign-in or query the latest unpublished revision. The optional live lookup compares public Release targets and preserves intentional test-build settings. **Marked test builds** in the Show menu filters entries you have marked.

Reset is unavailable for marked test builds, entries whose stored publication status is `ReadyForReview`, and conflicting file records until the intended build/repair behavior has been validated. File verification and the existing removal workflow remain available.

## Checks

- **Quick check** (every load): status, folder present, folder name matches the installed file ID, module folders present, total size equal to `fileSizeOnDisk` to the byte. Network listings can take longer than local checks.
- **Check files** compares one mod with the installed record's module fingerprints. **Check all files** first refreshes the library, then checks the new rows. Ordinary checks do not query CurseForge or certify that the installed build is the newest public release. These noncryptographic fingerprints are an integrity comparison, not proof of authenticity. Check time depends on storage and library size.

File checks discard results when observed file metadata or library content changes during the scan. Read failures report an unavailable check. Linked folders/files that would make scan coverage uncertain are not followed.

## Repairs

The following two repairs are for **local client libraries**, require the game to be **closed**, and save a backup of `library.json` and any existing `user_info.json` first. Server libraries have a separate, limited stale-entry removal action described below.

- **Reset to Normal**: only for a mod marked Invalid whose folder checks out. The tool fingerprints the files first and only resets if they match. No download needed.
- **Remove mod…**: moves the mod's folder to the Recycle Bin, then removes its entry from `library.json` and `user_info.json`. This is the same end result as the in-game Uninstall. It also works for mods the game won't let you uninstall, such as premium cosmetics pulled in by dynamic downloading, and stuck `Pending` entries.

## History and orphans

- **Changes tab:** each time the tool opens, it compares the library and the mod folders with the last time and lists what the game changed in between (mods removed, re-added, status flips, folders deleted while still listed). Useful for "my mods keep uninstalling themselves" reports.
- **Unreferenced folders / temporary downloads tab:** folders in `Mods\83374` that no library entry uses, plus temporary downloads. Startup cleanup was observed for a project absent from the library; old-version folders and every partial download are not assumed to be deleted on the next launch. This tab does not delete anything.

## Server libraries and network shares

Use **Add server…** to select a server's `library.json` on a local disk, UNC share, or mapped network drive. Normal layouts need no additional setup. For a custom layout, optionally select the separate **Mods** directory or its **83374** subdirectory; both resolve to the same location. Existing saved entries that selected `83374` are corrected automatically. Sources and custom paths are saved for future launches.

Select a saved entry and click **Forget library** to remove it from the list. Server/mod files, backups, and diagnostic history are kept. Automatically detected client installations may appear again on startup.

**Browse…** also accepts reachable shares. A server executable beside the library's binaries, or installed WindowsServer/LinuxServer build metadata, identifies a server automatically. Add server provides an explicit choice for other layouts. Checks use each library entry's own installed size and fingerprints; server files are never compared against client file IDs.

Server sources omit client cosmetics instructions. **Remove stale entry…** is available for a selected, previously installed server entry whose recorded folder is missing, including on UNC shares and mapped drives. Stop the server and its manager (including automatic restart/update jobs), then confirm the removal. Mod Doctor verifies the mod root is reachable, rejects remaining folders for that project or a remaining recorded download, backs up the exact `library.json`, rechecks for changes, and atomically removes only the selected record. It preserves other entries, unknown JSON fields, mod files, `user_info.json`, and server settings. A share must support atomic replacement; failed validation keeps recovery copies. If the mod remains configured in the manager or server settings, it may be downloaded again.

For a local server library, the running-server guard matches executable paths to the binaries directory belonging to the selected library. Other server installations can stay running. The process check uses limited-information image queries, without reading server memory, and remains a best-effort check; the operator must still confirm the selected server and its manager are stopped.

This action does not reset missing files to Normal and does not handle Pending/incomplete entries or existing server mod folders. Other server repairs and all FTP/FTPS/SFTP writes remain unavailable. Network client libraries remain read-only. Reading a library does not establish whether its server process is stopped; remote shutdown confirmation is supplied by the operator.

## FTP, FTPS, and SFTP

Use **Connect…** to enter the host, port, account, and paths exposed by that account. The remote **Browse…** buttons navigate readable directories and select the library or Mods root. **Test connection** checks sign-in, library readability, and the mod-root listing separately. An account that exposes only Saved cannot diagnose the mod library; one with library access but restricted mod directories can show metadata with file checks marked unavailable.

- **FTP** uses passive data connections and sends credentials/data without encryption.
- **FTPS** means explicit TLS on the chosen port, normally 21. Both control and data connections require encryption; the tool never falls back to FTP. System-valid certificates are accepted. Other certificates need explicit fingerprint verification before their identity is pinned.
- **SFTP** uses SSH, normally on port 22. Passwords and encrypted private keys are supported. Verify the host-key fingerprint on first connection. An unexpected change to a saved identity is rejected; it is not silently replaced.

Profiles retain connection details, paths, and trusted fingerprints. Passwords, private-key paths, and passphrases stay in memory for the current app session; reconnect after restarting the app. **Forget saved server identity** clears a pin in the connection dialog so a replacement can be explicitly verified and saved on a successful connection.

Quick remote checks enumerate file names/sizes without downloading mod contents. **Check files** and **Check all files** estimate transfer volume and ask before downloading. Verification downloads one file at a time into temporary storage, applies the same installed-build fingerprint algorithm, then removes the local copy. Progress distinguishes downloading from hashing; cancellation removes the temporary file. Missing/inaccessible paths, partial reads, and changing metadata are not reported as fingerprint corruption. Symbolic links and unsupported path layouts are not followed.

Remote history is stored locally when library content and a complete mod-root listing are available. Remote paths retain their case, and histories are isolated by protocol, endpoint, account, and library/mod roots. **Copy remote path** copies the selected location rather than passing it to Windows Explorer. Remote connections provide diagnostics only: there are no upload/delete/rename operations in the protocol interface.

## Where it looks

- Steam (every Steam library folder): `…\ARK Survival Ascended\ShooterGame\Binaries\Win64\ShooterGame\ModsUserData\83374\library.json`
- Game Pass / Microsoft Store (every fixed drive): `…\XboxGames\ARK- Survival Ascended\Content\ShooterGame\Binaries\WinGDK\ShooterGame\ModsUserData\83374\library.json`
- Anything else: **Browse…** to the `library.json`.

The tool's own files go in `%LOCALAPPDATA%\AsaModDoctor\`:

- `backups\<date-time>\`: a copy of both library files from before each change, with `restore-to.txt` saying where they go back.
- `snapshots\`: library history for the Changes tab. It holds `library.json` and folder names only, never `user_info.json`.

`user_info.json` contains your CurseForge sign-in token. Diagnostic loads do not open it. It is read only when preparing a supported local-client repair, so its fields can be preserved. The token is never shown or sent anywhere. The copies in `backups\` contain it, so don't share that folder.

## Build

Needs the .NET 11 SDK. `global.json` selects stable SDK 11.0.101 or a newer servicing patch. NuGet restores the pinned FluentFTP and SSH.NET transport libraries and their dependencies; `packages.lock.json` records their resolved versions. Python is used only by optional transport test fixtures.

- Visual Studio: open `AsaModDoctor.slnx` and press F5.
- Command line: `dotnet build -c Release`

Publish a self-contained Windows x64 executable with the .NET 11 **Desktop** Runtime bundled. Users do not need to install .NET separately. In Visual Studio, use **Publish → win-x64-self-contained**, or run:

```
dotnet publish AsaModDoctor.csproj -c Release -p:PublishProfile=win-x64-self-contained
```

Output: `bin\Release\net11.0-windows\win-x64\publish\AsaModDoctor.exe`. Normal Build/F5 output is for development; distribute the published executable.

The single EXE extracts its bundled components to the user's temporary bundle cache on first launch. Full extraction is required for WPF's C++/CLI `DirectWriteForwarder.dll`; bundling only native libraries is insufficient. Validate the actual published EXE from a folder without loose DLLs before distributing a build.

Maintainers with the local test suite can run `./Tests/PublishSmoke.ps1 -Executable ./bin/Release/net11.0-windows/win-x64/publish/AsaModDoctor.exe` in PowerShell after publishing. That script is local tooling and is not included in this repository. It copies only the EXE into a fresh directory, uses an empty .NET lookup directory and fresh extraction cache, verifies that the main window opens and the WPF component is extracted, then closes its own test process. It launches the normal application, so saved source selections may be read as during an ordinary startup.

Distribute the accompanying `THIRD-PARTY-NOTICES.txt` with the executable.

## Limits

- PC only. Console players' mod storage can't be reached by any outside tool.
- It can't check whether you **own** a premium mod. That needs the game's own sign-in path. The premium flag comes from the library file itself.
- Automatic row/version notices reflect the game's stored library. Live public target lookup is explicit inside Review metadata and requires an API key; it does not rewrite those records.
- Private-build discovery, automatic mod installation and general engine-version compatibility assessment remain unavailable. Local reconciliation Apply requires explicit confirmation and fresh verification. Server stale-entry removal is limited to the missing-folder case described above; other server/network/protocol metadata repairs remain unavailable. An earlier live match is an observation at check time, not permanent repair authorization.
- General server/network repairs and CurseForge replacement downloads are not implemented. Remote file downloads in this version are temporary verification copies from the configured server.
- Protocol integration tests use controlled loopback fixtures. Cross-machine LAN, internet/NAT, and provider-specific directory access still need field validation. Implicit FTPS is not supported.

## Local maintainer checks

The local `Tests` directory contains the Windows regression runner, synthetic fixtures, disposable protocol servers and published-EXE startup checks. These development tools and their generated output are excluded from Git. The public `AsaModDoctor.slnx` opens the application project without requiring them.

With the local suite present, run:

```
dotnet run --project Tests/AsaModDoctor.RegressionTests.csproj -c Release
```

It covers development metadata, version notices, preference expiry, Pending entries, fingerprint mismatches, unavailable/changed scans, cancellation, and repair eligibility. It does not modify an installed game library.

Protocol integration tests and the disposable server setup are documented in the local `Tests/TransportFixtures/README.md`. Maintainers can use the ignored `AsaModDoctor.local.slnx` solution to open both the application and their local regression project in Visual Studio.

## How the module fingerprint works

Reverse-engineered and verified against 55 of 55 installed mods (and against a deliberately swapped-in old version):

1. Per file: MurmurHash2 (32-bit, seed 1) over the file's bytes with every tab, LF, CR and space byte (9, 10, 13, 32) removed. This is CurseForge's standard file fingerprint.
2. Per module: take the file fingerprints of every file under `Mods\83374\<projectId>_<fileId>\<module>\`, sort them ascending, join their decimal values with no separator, and MurmurHash2 (seed 1) that ASCII string.
3. Compare with `installedFile.modules[].fingerprint` in `library.json`.
