# ARK: Survival Ascended — mod-library integrity and recovery findings

Technical report for Studio Wildcard · 18 November 2026 · Updated 26 November 2026

## Summary

Testing of the Windows client identified gaps between the installation state recorded in `library.json`, the mod browser's presentation, and the content present on disk. The principal findings are:

- Removing required mod content did not necessarily change a recorded `Normal` installation or its installed indicator.
- Restoring complete files did not clear an `Invalid` installation in the tested restart flow.
- During a controlled client restart, a verified partial archive was deleted; its resume metadata survived, and the incomplete mod was shown as installed without resuming.
- Different records for the same installed distribution file retained conflicting publication and update information after that file was publicly available.
- Conflicting Windows platform matches made Turkey Trial's server-join file selection depend on response order.

The original tests documented observable behavior. The November 26 follow-up identifies client decisions that can produce those results and traces the Turkey Trial selection path. Dedicated-server testing also reproduced a fresh download that retained the previous archive's byte ranges in `library.json`.

## Test environment

Controlled tests used a Windows Steam client installation on 11–12 November 2026. Additional library inspection, live CurseForge metadata checks and an independent user's repair/restart test took place on 18 November. The November 11–18 test executables were not preserved. The follow-up examined a hash-verified copy of the live Steam Windows client, Steam build ID `26821536`. The static findings apply to that captured executable. A controlled November 26 run on that same client binary reports ARK `98.15` and CFCore `1.47.0`. Console behavior remains unverified.

The relevant layout was:

```text
<GameRoot>/ShooterGame/Binaries/Win64/ShooterGame/
  ModsUserData/83374/library.json
  ModsUserData/83374/local/user_info.json
  Mods/83374/<projectId>_<fileId>/
  Mods/83374/.temp/<archive>.zip.tmp
```

`installedMods[].pathOnDisk` is relative to `Mods`; its `83374/` segment must not be appended to a root that already includes that segment. Local installation IDs, CurseForge project IDs and distribution file IDs are distinct identifiers.

## 1. Missing content can remain recorded as a healthy installation

**Observed:** a required `.ucas` file was moved out of an installed mod. Its directory size fell from approximately 316 MB to 2.6 MB. After launching and closing ARK, the entry still had `status: Normal`, and the mod browser still showed it as installed. This test did not establish whether attempting to load the affected content would succeed or fail.

**Reproduction sequence:**

1. In an isolated installation, install a mod and record its file inventory, unpacked size and module fingerprints.
2. Close ARK and move a required data file outside the mod directory.
3. Launch ARK and inspect the mod browser; then close it and inspect the persisted entry.
4. Compare the resulting state with the missing file, actual size and fingerprint mismatch.

**Expected:** the client should distinguish an incomplete installation from a verified installation before it is presented as usable. A persisted `Normal` flag and an existing folder are insufficient evidence of complete contents.

**Engineering implication:** review which startup and pre-load paths perform size/module validation, rather than relying exclusively on directory existence. The observed result applies to this tested path; it does not establish that every ARK validation path omits content checks.

**November 26 client trace:** CFCore library setup ends with a record-validation pass that checks recorded identity and module presence. Its unpacked-size comparison is gated by `modFileSizeValidation`, which was `0` in the sampled Steam client logs. A present module directory can therefore pass this path while a required file inside it is missing. Review the existing gate as well as the paths that perform stronger checks. A size comparison alone cannot detect same-size damage.

## 2. Restored content can remain blocked by a stale Invalid state

**Observed:** removing a recorded mod folder caused the game to mark the entry `Invalid`. Returning the original intact folder and relaunching did not clear that state. Independent file verification subsequently matched the installed reference. After a verified external status reset, ARK retained the corrected state on its next launch without replacing the mod's contents.

**Reproduction sequence:**

1. Record a complete installed mod and close ARK.
2. Move its folder out, launch/close ARK, and confirm the transition to `Invalid`.
3. Restore the unchanged folder and verify its contents against the original reference.
4. Launch/close ARK again and inspect the entry's status.

**Expected:** when the original revision is present and verifies successfully, the client should offer or perform a controlled recovery of the installation state. A full replacement download should not be required solely because a previous missing-folder condition left a stale flag.

The intended revision still matters: recovering valid old contents and determining whether a newer public or server-required revision exists are separate decisions.

**November 26 client trace:** The setup record-validation pass skips `Invalid` and `Pending` entries. A separate fingerprint-success path can recover `Invalid` to `Normal` or `OutOfDate`, depending on the installed and latest-known file IDs. Review which startup and pre-load paths invoke that recovery for restored gameplay mods.

## 3. Interrupted installation state can outlive usable resume data

**Observed first-time installation:** ARK was closed during a roughly 7.25 GB map download. The resulting entry recorded:

| Field or observation | Value |
|---|---|
| `status` | `Pending` |
| `pathOnDisk` | Empty |
| Installed-file identity | No complete installed file |
| `downloadInfo.canResume` | `true` |
| Recorded downloaded ranges | Approximately 100 MB |
| Recorded temporary archive | Absent; `.temp` was empty |
| Installed mod folder | Absent |

The game still presented that first-time installation as installed. In a separate, later interrupted **update** case, two existing mods remained `Pending`, and the user reported that they no longer appeared in the in-game installed list.

**Reproduction sequence:** start an installation or update, close ARK before completion, then compare the persisted download record, actual partial archive, installed files and browser presentation on the next session. The update case should be tested separately from a first-time installation because a complete previous revision may still exist.

**Expected:** resume eligibility should depend on usable partial data for the correct target file, not merely on a recorded boolean or byte ranges. If that data is missing, the client should expose a restart or cleanup action even when the record is excluded from the ordinary installed list. Matching the previous revision's files must not complete a pending update by changing its status to `Normal`.

The historical interruption test did not establish when its partial archive disappeared. An early cleanup test removed an **empty** `.temp` directory. The controlled client test below supplies a before-and-after startup capture; it does not establish that every partial download is deleted on every launch.

### Controlled Windows client restart — 26 November 2026

**Environment:** ARK `98.15`, Steam Windows build `26821536`, CFCore `1.47.0`. The live executable's SHA-256 matched the binary used for the client trace. The test used Reverence Premium - Early Access, project `990449`, Windows file `9414823`, with a compressed target size of `6,570,308,948` bytes.

1. Interrupt the initial download after chunks 1 and 2 of 63 complete, with chunk 3 requested but not completed.
2. With ARK closed, verify that the saved contiguous range matches the partial archive's length. Preserve a copy and verify its hash.
3. Arm a read-only filesystem observer and launch ARK without removing or reinstalling the mod.
4. Inspect the installed list, close ARK normally, and compare the saved entry and filesystem with the checkpoint.

| Observation | Before restart | After normal shutdown |
|---|---|---|
| Partial archive | `209,715,200` bytes (200 MiB), hash-verified copy preserved | Absent |
| Staging directory `.temp` | Present | Absent |
| Saved inclusive range | `0–209715199` | Unchanged |
| `downloadInfo.canResume` | `true` | `true` |
| `downloadInfo.lastModified` | `2026.11.26-23.16.37` | Unchanged |
| `status` | `Pending` | `Pending` |
| Installed file ID | `0` | `0` |
| Recorded installed path | Empty | Empty |

The observer received deletion notifications for the archive and `.temp` at approximately **23:33:12 UTC**, then observed the archive as missing. It reported no watcher errors. The game's Installed Mods screen nevertheless displayed Reverence with an **Installed** badge. The new CFCore session log contained no Reverence install request and no completed download chunks. No `990449_*` installed folder existed after shutdown.

ARK updated the entry's `dateUpdated`, but its complete `downloadInfo` values survived unchanged. This confirms a stranded persisted resume record and misleading installed presentation after loss of a previously verified client checkpoint. The observer establishes the filesystem changes around startup; it does not identify the deleting process or the exact cleanup branch. The screenshots and underlying log contain account data and are retained privately rather than published unredacted.

**Acceptance checks:** retain a valid checkpoint and resume from the correct next range; if its archive has disappeared, reconcile the stale ranges and expose a restart/recovery state. An incomplete first installation should visibly remain Pending or recovery-needed rather than being represented solely as Installed.

**November 26 client trace** · For an unqueued `Pending` record with no installed file ID, the handler can return on `downloadInfo.canResume=true` without checking the temporary archive. A missing archive can therefore leave the installed-state decision relying on a stale flag.

**Windows client startup cleanup** · Steam build `26821536` has the same cleanup path defect as the [dedicated server](#dedicated-server). Normal startup enables retention for recent `Pending` resumable downloads. The scan derives its candidate name by trimming the staging root’s character count from the path returned by the file enumerator, without checking that the prefix matches. An empty name can pass the protection filter and resolve to a recursive delete of `.temp` itself. The Windows client trace confirms this code path. The controlled Reverence capture above confirms archive and staging-directory deletion around client startup, but the enumerator's actual path and the deletion caller remain unobserved. Attribution of the historical PRIMATEPIX disappearance and the separate interrupted-update list behavior also remains open.

**Attribution limit** · The traced default Windows enumeration route preserves its supplied directory prefix and adds a separator only when one is missing. An offline replay with matching staging-root and saved-path forms retains the checkpoint. The extra separator used to demonstrate the empty-name branch was a synthetic input, not a captured enumerator result. This route therefore does not by itself explain the observed deletion. To attribute it, capture the original and adapted staging roots, enumerated path, protected-name set, selected cleanup name and final delete target, together with the deleting process/call stack.

For a client regression test, verify a matching partial archive and saved byte ranges before launch, then check that startup retains them through the resume decision. If the archive is missing, verify that the browser offers recovery for the affected `Pending` record.

## 4. Publication and update records can disagree for the same installed file

Inspection of **Arkitect Structures Remastered**, project `931874`, found the following fields within one installed-mod entry:

| Record | Recorded value |
|---|---|
| `installedFile.iD` | `9642577` |
| `installedFile.fileStatus` | `ReadyForReview` |
| `latestUpdatedFile.iD` | `9555651` |
| `details.mainFileId` | `9642577` |
| Matching file in `details.latestFiles` | File `9642577`, publication `Approved` |
| Entry `status` | `OutOfDate` |

The installed-file and matching cached project-file records agreed on the relevant content metadata; their publication state differed. A live Windows-platform query independently identified `9642577` as the public target, and the user's installed files matched that reference:

```text
Archive:        arkitect-structures-remastered-windows-168.zip
Unpacked size:  1,765,616,367 bytes
Module:         ArkitectStructures
Fingerprint:    4178414037
```

**Observed recovery:** with ARK closed, the installed publication status was corrected to `Approved`, the complete latest-known file record was updated to `9642577`, and the obsolete `OutOfDate` status was changed to `Normal`. After launching and closing ARK, those corrections remained. The recorded installation identity, folder, install date and size were unchanged. A fresh post-restart fingerprint check was not captured.

**Expected:** records describing the same distribution file should converge on its current publication state, and update status should agree with the intended verified revision. Publication state should not be treated as an immutable property captured only at installation time.

**Scope:** ARK's own mod browser already displayed this mod correctly. The inconsistent persisted fields caused misleading labels in earlier versions of the external diagnostic tool. This case demonstrates a record-consistency issue, not a failed game update or an incorrect in-game ASR update warning.

**November 26 client trace:** The metadata sync routine copies fresh project details, then skips the remaining reconciliation when the installed file ID equals the incoming project main file ID. This can preserve the stale installed publication state, latest-known file and `OutOfDate` flag seen above. The trace covers this sync path.

## 5. Conflicting platform matches can replace a current mod on server join

**Observed:** On November 25, 2026, the Steam Windows mod browser installed Turkey Trial (project `927083`) file `9417663`. Joining an affected Windows dedicated server triggered the following log, followed by successful installation of `9417662`:

```text
Mod: Turkey Trial (927083) requires upgrade/downgrade (9417663 -> 9417662)
```

The client library then recorded `9417662` as installed while the latest-known file and project main file remained `9417663`. The mod was `OutOfDate` again.

**API and client evidence:** An independent `match-platform` query for Windows returned the same two Turkey Trial rows, in the same order, for both WindowsServer file IDs tested. The captured client groups the response by mod ID and overwrites the earlier row when the same mod ID occurs again. The ordinary join path carries that selected file into its installed-versus-required comparison.

| Input to the selection rule | Selected Windows file |
|---|---|
| Pre-fix WindowsServer `9417668` or `9417669` → `[9417663, 9417662]` | `9417662` |
| Same pre-fix rows reversed in an offline replay → `[9417662, 9417663]` | `9417663` |
| Corrected WindowsServer `9417669` → `[9417663]` | `9417663` |

The pre-fix API query was a separate probe. The original join log establishes the replacement, while the offline replay exercises the extracted selection rule using saved data. After the backend corrected the mapping, a normal join to a Windows test server on `9417669` kept the Steam client on `9417663`. The old response was not replayed inside ARK.

**Expected:** Resolve the same authoritative file in either response order. If authoritative metadata cannot resolve conflicting file IDs, report the conflict and preserve the existing installation. A unique, supported server-required revision should still be honored when it differs from the public main file. [Server-join regression cases](Startup-Validation-Proposal.md#server-join-platform-match-regression)

## Dedicated server

### A fresh mod download can retain ranges from the previous partial archive

**Test environment** · Windows dedicated server 98.23, Steam build `26918547`, CFCore `1.47.0`. The November 26 test used Reverence Premium - Early Access (project `990449`, WindowsServer file `9414826`), a 1,817,119,905-byte archive downloaded in 18 chunks.

**Reproduction**

1. Start an isolated server with Reverence as a required mod and no installed copy. Shut it down after chunks 1 and 2 complete and chunk 3 is requested.
2. Confirm that `library.json` has a `Pending` record with `downloadInfo.canResume=true`, the target file ID and inclusive range `0–209715199`. The matching `.zip.tmp` should contain exactly 209,715,200 bytes.
3. Restart with the archive in place and shut down after the first chunk completes. Recreate the matching 200 MiB checkpoint and repeat with only the temporary archive moved out of staging while the server is stopped.

| Partial archive at restart | First chunk completed | Archive after shutdown | Saved inclusive range |
|---|---|---|---|
| Intact, 200 MiB | 1 of 18 | 104,857,600 bytes | `0–209715199` |
| Moved out of staging | 1 of 18 | 104,857,600 bytes | `0–209715199` |

Both runs logged `Starting download`, completed chunk 1 and requested chunk 2. The `Pending` record retained `canResume=true`, the same file ID and temp path, and a refreshed `lastModified`. Both recreated archives matched the first 100 MiB of the original partial byte for byte. The operator confirmed moving the archive for the second run. Independent inspection of that run began after the new archive had been created.

**Server trace** · In the captured Windows server build, the range scheduler uses an empty working range list when starting fresh. The `Starting` mode appears at `chunked_file_download_service_impl.cpp:345`. The download-start callback records that mode in the install context. That callback leaves the context's saved ranges in place.

After a successful chunk (`chunked_file_download_service_impl.cpp:638`), `IChunkCompletionPersistencyService` appends the new range to the install context's existing ranges without consulting the recorded mode. It sorts and combines the ranges, then sends the resulting `downloadInfo` through the installed-mod record update and serialization path. An offline replay of the traced two-range logic with `0–209715199` from the old archive and `0–104857599` from the new chunk produced the same `0–209715199` range observed in both captures.

**Resume eligibility** · The server checks that resumable downloads are enabled, the saved file ID matches the target, and the checkpoint contains a path, downloaded ranges and an expected archive size. It checks for the partial at the `.zip.tmp` path computed for the new transfer, compares the saved and computed paths, and compares the saved total size with the remote archive size. The test snapshots agree on the file ID, partial path and full archive size. The refreshed checkpoint also shows that resumable downloads remained enabled for the new transfer.

**Watched restart** · A third run began with a verified 200 MiB archive and matching saved range. A workstation observer on the server's network share received deletion notifications for the partial archive and its `.temp` directory during startup. The next filesystem sample showed the archive absent. The CFCore log then records `Starting download` and a request for chunk 1. The operator stopped before chunk 1 completed. The archive and staging directory were still absent, while the library retained the original 200 MiB range and `canResume=true`.

The host clock was about 355 ms behind the workstation when measured shortly after the run. With that adjustment, the observed deletions align with early startup, roughly 180 ms before the required-mod install request and before the two logged install cleanup messages. This makes startup staging cleanup the stage to investigate. The share capture identifies the paths removed and their timing. The exact deleting routine and the result of the server process's own file lookup remain unobserved.

**Startup cleanup trace** · Normal Windows server startup enables the retention rule for recent `Pending` downloads. The rule derives a protected name from the saved temporary path when `canResume` is set and the checkpoint is at most four days old. The Reverence checkpoint was about 70 seconds old at startup and its saved path yields the expected archive name.

The cleanup scan derives its names independently. It removes a fixed number of characters based on the staging root, then takes the first path component. It assumes that the enumerated path begins with the same root. If the remaining string begins with a separator, the scan can produce an empty name. The deletion stage joins that name to the staging root and can request recursive deletion of `.temp` itself. An offline replay retained the Reverence archive when the two names matched and reached the recursive deletion decision when the scan produced an empty name. The path returned by the live server’s enumerator was unavailable, so this establishes a cleanup defect that could explain the capture. Attribution of the watched deletion remains open.

**Expected** · Startup cleanup should derive retention and deletion names from the same normalized staging root. Reject empty or out-of-root candidates and prevent recursive deletion of the staging root while a resumable checkpoint is present. A verified 200 MiB checkpoint should resume at chunk 3. If the server must start fresh, it should clear the old ranges before recording progress for the new partial archive. After the first 100 MiB chunk, the saved inclusive range should be `0–104857599`. Test both restart cases and verify that every resumable range refers to bytes present in the current archive, including when the path and target file ID are reused.

## Diagnostic validation used

ASA Mod Doctor separates recorded installation state, physical integrity and current release metadata:

| Validation | Comparison and interpretation |
|---|---|
| Identity and paths | Check project/file relationships, recorded folder identity, canonical containment and unsafe linked paths. |
| Presence and size | Check the mod directory and referenced modules; compare actual unpacked bytes with `fileSizeOnDisk`. Distinguish missing from inaccessible data. |
| Installed-reference integrity | Compare actual module fingerprints with `installedFile.modules`. A match establishes agreement with that reference, not current public-release status. |
| Cached consistency | Compare same-file installed/project records and installed/latest-known/main-file relationships. Agreement between cached records does not establish freshness. |
| Live-reference integrity | Resolve the exact platform's public target; confirm its exact-file metadata; compare complete actual contents with its size and module fingerprints; recheck the target around verification. |
| Change detection | Compare library contents and file inventories before/after a scan. Discard results when an update changes the reference or content during inspection. |
| Interrupted-state inspection | Compare recorded status and progress with actual installed/temporary data. Temporary-archive absence in the interruption test was established by filesystem inspection. |

The fingerprint calculation was reconstructed and verified against 55 installed mods and deliberately altered content:

1. Exclude tab, LF, CR and space bytes (`09`, `0A`, `0D`, `20` hexadecimal) from each file's input.
2. Calculate 32-bit MurmurHash2 with seed `1` for each file.
3. Sort the unsigned file hashes numerically and concatenate their invariant decimal strings without separators.
4. Hash that ASCII string with the same seed-1 algorithm to obtain the module fingerprint.

These noncryptographic fingerprints do not prove byte identity or authenticity. Equal unpacked size alone is weaker still. Neither check determines premium ownership, developer/tester entitlement or Unreal compatibility. Public target checks must distinguish client and server packages; numeric file-ID order is not a branch-selection rule.

## Cosmetic behavior and additional reports

Complete dynamically downloaded cosmetic files were observed on disk without an ordinary installed-mod listing. Browser absence therefore does not establish physical uninstallation. Main-menu **Uninstall suppressed cosmetics** also removed an owned, explicitly installed cosmetic in the suppression test. These behaviors are relevant to inventory and recovery UX; they do not by themselves demonstrate random deletion.

Two additional reports remain unconfirmed:

- **Development skins reverting or disappearing:** a developer recalled unpublished revisions reverting to the public version and later appearing to uninstall. Before/after file IDs, folder inventories and the triggering action are needed to distinguish revision replacement, hidden dynamic content and actual removal. Public and unpublished revisions sharing a project ID is normal; that alone does not establish a synchronization defect.
- **Dedicated-server startup during CurseForge outages:** an operator reports that the server fails to start when the API cannot be reached. The exact game build, failure log and DNS/TLS/HTTP outcome are needed to identify the failing stage. This report includes no controlled outage reproduction or internal call trace.

## Requested engineering review

1. Verify complete required content before loading or presenting an installation as healthy, and re-evaluate recovered `Invalid` entries after successful validation.
2. Reconcile pending transactions with actual resume/staging data and provide recovery controls for stranded records that the installed-list UI does not expose.
3. Update related publication/version records consistently while preserving explicit public/development/server-required revision intent.
4. Preserve the previous complete installation until a replacement and its metadata are committed; avoid destructive cleanup while ownership of a folder or transaction is unresolved.
5. Make server-join platform matching independent of response order and retain the installed revision when the match is ambiguous.
6. Keep API unavailability separate from local corruption. Review whether an explicitly configured, locally verified, last-known-good server deployment can start without a fresh catalog query when all existing authorization and compatibility requirements remain satisfied.

The follow-up traces individual CFCore decisions in one Windows build. Review their integration in the current client, including which startup, menu and join paths invoke fingerprint validation. The dedicated-server API-outage path still needs a controlled reproduction.

References: [CurseForge library and validation API](https://docs.curseforge.com/docs/game-integration/unreal/installing-mods/), [Wildcard's unpublished-mod testing workflow](https://devkit.studiowildcard.com/getting-started/testing).

[C++ startup-validation proposal](Startup-Validation-Proposal.md) · [ASA Mod Doctor](https://github.com/bushome/arkascendedpcsinglemodrepairguide/releases/tag/Tool)

