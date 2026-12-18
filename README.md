# FlashProgrammer

Windows x64 / .NET 10 WPF programmer application, developed in the `CH347Tools` folder from [`CH347上位机开发文档.md`](../CH347EVT/docs/CH347上位机开发文档.md). The current application provides file editing, a device-independent chip catalog, interchangeable programmer adapters, explicit CH347 SPI NOR identification/read/verification/blank checks, live HEX reads, NOR and I2C EEPROM programming/verification, explicit NAND main-area/fixed-logical plans with bound bad-block maps, SPI EEPROM and x16 Microwire operations, and SPI/I2C/GPIO/JTAG debugging. Reviewed profiles are distinguished from hardware-tested profiles; limited CH347F/Q32 hardware results are recorded in [implementation status](docs/implementation-status.md).

## Clone and datasheets

Clone only `main` to omit the datasheet archive:

```powershell
git clone --single-branch --branch main '<repository-url>' CH347Tools
Set-Location CH347Tools
```

Datasheets and review records are maintained on the `datasheets` branch. A clone without `--single-branch` also downloads that branch. For catalog review, fetch it and create a worktree at the existing document paths:

```powershell
git fetch origin datasheets:datasheets
git worktree add datasheets datasheets
```

Commit catalog and tool changes on `main`. Commit document and review-record changes from the `datasheets/` worktree with `git -C datasheets add ...` and `git -C datasheets commit`. Building and running the application do not require the datasheet worktree.

## Build and offline checks

Requires Windows x64 and the .NET 10 SDK (pinned in `global.json`). Running the built application requires the .NET 10 Windows Desktop runtime. Boards, drivers and vendor DLLs are not needed for offline file editing or default checks.

From this directory:

```powershell
dotnet restore FlashProgrammer.sln
dotnet build FlashProgrammer.sln -c Release --no-restore
dotnet run --project tests/FlashProgrammer.SelfTest -c Release --no-build
```

Default checks use no hardware: strict catalog validation, document safety, Intel HEX, address/search boundaries, native ABI/export-gate/PE inspection, fake-adapter manager behavior, NOR read/verify/blank-scan bounds and evidence recovery, and real child-process lease exclusion/release. NOR checks include Windows byte-range-lock failures during checkpoints, cancellation cleanup and either sidecar's post-promotion finalization, plus protected handle-based promotion with competing writer/deleter exclusion, destination conflicts, Unicode and long paths. Native module guards verify that vendor DLLs were not loaded.

## Run

```powershell
dotnet run --project src/FlashProgrammer.App -c Release
# File editing without automatic discovery or hardware access:
dotnet run --project src/FlashProgrammer.App -c Release -- --offline
```

Normal startup scans CH347 / CH341A backends and connects the first available, identified device with known capabilities. The device list refreshes in the background every five seconds; there is no refresh button. One connection button switches between connect and disconnect, including its icon, tooltip and accessible name; retained cleanup failures use the same button to retry disconnection. Manual disconnection pauses automatic connection so another instance can take the device; clicking the button again connects the selected device. Background refresh preserves the current session and edited chip parameters. Active sessions are displayed from the manager cache, not physically probed for unplugging; automatic unplug/reconnect recovery is not implemented.

Auto-connection establishes a device session only: no bus initialization, target commands, pin/power changes, WREN, unlock or erase/program. Synchronous vendor calls cannot be interrupted mid-call; cancellation prevents later calls, while cleanup runs to completion.

Multiple instances coordinate with OS-held exclusive file leases under `%LOCALAPPDATA%\FlashProgrammer\leases`: an index slot is leased before native open, and the returned device path is leased before publishing a connection. Handles remain held until close completes; a failed close is retained for cleanup/retry. A terminated process releases its OS handles; leftover lease files are harmless and are not deleted during release. Coordination covers cooperating instances under the same Windows user, not arbitrary third-party software or other users. Vendor indices are mutable; identity is rechecked after open. Public CH347 APIs expose the index's path only after opening, so third-party occupancy relies on driver/DLL exclusion. Failed opens are skipped; the application does not force another owner's device closed. A USB path is not a permanent physical identity across port/driver changes.

No WCH DLL or driver is bundled. Supply a trusted x64 vendor DLL in `runtimes/win-x64/native`, alongside the app, or in Windows System32. Main DLL paths are absolute and PE-validated. CH347 dependencies resolve only from its DLL directory/System32; CH341 dependencies resolve only from System32. Architecture/export checks do not establish an Authenticode signature or redistribution permission.

## Project structure

| Project | Responsibility |
| --- | --- |
| `FlashProgrammer.App` | WPF interface, file workflows, discovery timer and capability-driven display |
| `FlashProgrammer.Core` | Document/Intel HEX processing, backend contracts, validated NOR read plans, chunked partial-file output and bounded range comparison |
| `FlashProgrammer.Chips` | Independent single-catalog model, strict validation and chip matching |
| `FlashProgrammer.Devices` | Programmer manager, cross-process leases, CH347 and CH341A adapters; references Core, not Chips |
| `FlashProgrammer.SelfTest` | Offline regressions and separately opt-in hardware lifecycle probe |

CH347T/F use reported interface information; unknown or contradictory data does not enable bus features. CH341A exposes SPI/I2C capability only when both revision `0x20` and a recognized parallel USB path are confirmed. Before native open, the CH341 adapter requires a path from `CH341GetDeviceName`, rejects serial and CH347 composite interfaces, and acquires its identity lease; it rechecks identity after opening. A DLL that cannot return the path before open leaves the device undiscovered: there is no open-first fallback. CH341CloseDevice returns VOID, so normal return is the only observable close completion status. CH341A board connection and capability behavior still need physical-board validation. NOR target operations are CH347-only and are never run during scan/connection.

The UI uses a top operation toolbar, left chip parameters, central HEX editor, and bottom log/device controls. Read, write, erase, verify and blank-check dispatch by the selected chip type and default to the whole chip from address zero. Write and verify require the complete image length. Pin settings, protection controls and NAND target/map settings remain in the chip panel. NAND supports main-area, main+OOB and fixed-good-block logical-area selection; destructive operations retain bound-map, target and confirmation checks.

The **读取芯片 ID** button detects SPI NOR/NAND and the additional interfaces enabled in **检测选项**. Successful detection selects the chip type automatically. A unique complete ID match selects the model; shared IDs offer candidates restricted to that type. Passive EEPROM detection can identify the interface while leaving model selection manual. Discovery and connection do not initialize target buses. The chip/editor and editor/log dividers can be dragged.

## Current scope

- Multi-document raw binary / contiguous Intel HEX editor with FileStream-backed working copies.
- Fixed-length edits, undo/redo, locate, chunked search, equal-length replace, selection fill, raw-file compare, and atomic same-directory save.
- Bounded streaming Intel HEX parser/exporter; unsupported layouts fail instead of silently padding or treating text as firmware bytes.
- One strict `chips.json` snapshot, independent of programmer adapters, with semantic validation and manual candidate matching.
- CH347 / CH341A x64 lifecycle and diagnostics; explicit CH347 NOR `9F` JEDEC-ID, chunked `03`/dedicated `13` memory reads, frozen-reference byte verification and `FF` blank checking.
- Qualified NOR page programming, exact aligned-range erase, automatic erase/program/verify and volatile protection controls; I2C EEPROM page programming with ACK polling/readback, independent verify/blank checking and FF clear.
- SPI NAND main-area read/verify/blank, bound factory bad-block maps, exact device-visible or fixed-good-block logical erase/program plans, explicit volatile A0 protection, twenty-entry LUT display and device-visible main+OOB page reads (optional temporary ECC disable with restoration).
- I2C EEPROM range reads/writes/verify/blank/FF clear; SPI 25LC256 equivalents plus explicit persistent BP protection; fixed-x16 93LC46B Microwire via four confirmed GPIO assignments. All data reads stream received chunks/words into a new read-only HEX preview.
- CH347 SPI four-way transactions with fill, polarity and microsecond delays; I2C scanning, register width/endian, repeated-START/STOP-START and ACK counts; GPIO masked I/O, package pins and raw interrupt events; JTAG clock/TAP/reset/chain/IR/DR/idle operations. Debug operations require an active supported interface and exports; raw writes use the supplied SPI transaction settings.

The application loads only `chips.json` beside its executable and checks its modification time every two seconds, including offline mode. A changed file is validated and reloaded between operations; an invalid update is logged and does not replace the last validated snapshot. There is no catalog tab or path picker. Chip selection and search include imported models and display manufacturer, model, ID, type, voltage in V, capacity and page size. Selecting a search result updates the type, model and chip parameters; catalog reload preserves the selection.

`chips` contains all 3,207 selectable models in one normalized array. Entries with a `profile` provide validated programming parameters; entries without one provide selection metadata and any explicitly declared read parameters. Hardware operations use the implemented protocol profiles. See [catalog maintenance](docs/CHIP-CATALOG-IMPORT.md).

The NOR/NAND command-role validator accepts the following bounded framing combinations. SPI EEPROM and Microwire use their separate exact protocols in [SERIAL-EEPROM.md](docs/SERIAL-EEPROM.md). The JSON schema describes structure; the application applies these stricter semantic limits.

| Bus / role | Accepted command framing |
| --- | --- |
| NOR ID | `9F` with no address/dummy prefix; or `90 + 000000` with exactly two response bytes |
| NOR read / program | `03 / 02` for `3-byte`; `13 / 12` for `4-byte-opcodes`. Fast/dual/quad reads are not accepted by this contract. |
| NOR write-enable / status | `06 / 05` |
| NOR addressed erase | Size/opcode pairs: 4 KiB `20 / 21`, 32 KiB `52 / 5C`, 64 KiB `D8 / DC` (3-byte / dedicated 4-byte). Chip erase commands are not region erase substitutes. |
| NAND ID | `9F` with no prefix, one address byte `00`, or one dummy byte |
| NAND page-read / cache-read | `13`; cache `03` with zero/one dummy byte, or `0B` with one dummy byte |
| NAND program-load / execute / write-enable | `02 / 10 / 06` |
| NAND feature-read / feature-write / reset / block-erase / LUT-read | `0F / 1F / FF / D8 / A5` |

These are code-owned command meanings, not a second chip database. NOR constants are cross-checked against the local [Linux SPI NOR header](../_ref/scratch/protocol/ext/linux_nor/spi-nor.h); legacy ID framing is also shown by upstream flashrom's [`spi.h`](https://github.com/flashrom/flashrom/blob/main/include/spi.h) and [`spi25.c`](https://github.com/flashrom/flashrom/blob/main/spi25.c). NAND commands follow the development document's cache/LUT contract. Recognizing a command does not prove that a particular chip supports it, validate feature/register meanings, implement its data decoding, or authorize its execution. Executors must independently validate complete transactions and enforce device/electrical/operation checks. Other valid protocols require a reviewed extension, not renaming an opcode in configuration.

## NOR write-button workflow

The write dropdown uses six independent checkboxes: **解锁、擦除、查空、写入、校验、只读**.
Write/Verify are checked by default. Pressing Write runs the selected stages in
that order. All selected stages cover the whole chip. Erase/Write requires one confirmation before any
target command; read/verify/blank/unlock does not. Canceling or failing a stage
stops the remaining stages. Read-only prevents modifying workflow stages and
synchronizes with the editor. Write/verify require an image exactly matching the selected chip capacity.
The log is selectable plain text. Successful ID reads select the detected type and a uniquely matched model; shared IDs open the filtered candidate search.

## Whole-chip NOR read workflow

1. Connect a CH347 SPI interface, select **SPI NOR** and a catalog entry. Memory reads require the SPI initialization, read and explicit CS-cleanup DLL exports; CH347F additionally requires its 8-bit frame-setting export, selected before initialization. Idle programmer buttons remain enabled; clicking validates the required backend and configuration and logs missing prerequisites.
2. Choose **读取 NOR** to read the full selected chip capacity from address `0x0` into a new unsaved buffer. No address, length, confirmation or destination prompts are shown; normal Save chooses the destination later. The selected entry's exact `readOpcode`/`addressStrategy` pair determines `03` with three address bytes (at most 16 MiB) or dedicated `13` with four bytes (at most 4 GiB). The selected capacity and command address limits are validated; zero/overflow/cross-boundary requests fail. Read, blank check, verification, programming and program readback use the highest CH347 clock not exceeding the selected entry's `clockHz`. The connected EF4016 test model is configured for 30 MHz. Initial JEDEC identification remains at 468.75 kHz.
3. Before starting, check the chip model, selected capacity, CS1 wiring and required voltage. The operation freezes the device session, chip/catalog, range and read command. Voltage is a requirement, not a measurement or power setting. `03` assumes the chip is already in its three-byte address state. There is no automatic WREN, reset, unlock, bank register change, or entry/exit of an address mode.
4. The manager owns the entire read task, including output completion. Each at-most-64-KiB chunk uses fresh commands and big-endian addresses in full-duplex frames capped at 4093 bytes (4089 payload bytes for `03`, 4088 for `13`); CS remains active for each frame. Any returned-length mismatch fails. Cancel stops subsequent calls; synchronous vendor calls already in progress finish and CS cleanup is noncancellable. Failed CS cleanup quarantines the bus until disconnect. A retained lease after failed close also blocks both JEDEC-ID and memory reads until cleanup succeeds. Read availability checks use the same process-wide native-state gate and fail closed without blocking while it is busy.
5. Before bus access, the operation reserves `<destination>.partial`, `<destination>.partial.json` and `<destination>.read.json` using create-new handles. Existing destination/evidence paths are not overwritten. Both sidecars start with `Status=reading` and remain after success, cancellation or failure. Each durable output chunk checkpoints `.partial.json`: `ValidLength` counts flushed bytes and `LastSuccessfulAddress` is the inclusive final address, or null before the first completed chunk. A failed/cancelled operation retains the valid partial prefix; there is no automatic resume.
6. After all requested bytes succeed and are flushed, Windows renames the original open output handle to the chosen path without overwrite. The handle denies competing write/delete access throughout reading and promotion and remains held through successful evidence finalization; there is no close-before-rename gap. This output operation requires Windows and supports absolute Unicode/long paths. **Promotion is the commit point.** Both sidecars are finalized with `OutputPromoted=true` and `Status=success`. Later evidence-finalization failure reports an error but preserves the committed destination. Recovery updates only the original open sidecar handles; it does not reopen or delete evidence paths. If evidence writes also fail, records may be stale, inconsistent or incomplete: retain the destination (if present), partial output and both sidecars, and inspect `Status`, `ValidLength`, `OutputPromoted` and reported errors together. Sidecar updates are in-place, not crash-atomic; power-loss/crash recovery is not qualified.
7. Each completed durable chunk appends to a **new read-only HEX preview**, showing received bytes only. Success retains that unsaved document; cancellation retains the received prefix as the current read-only, incomplete document; failure restores the previous tab. Existing documents and edits are not overwritten. BIN offset zero maps to the requested chip address. The preview is an additional working copy; an editor/evidence failure does not delete an already committed backup.

This path has software/fake-adapter validation and physical CH347F/Q32 full-image readback evidence in [NOR operations](docs/NOR-OPERATIONS.md). Other models remain untested. Retain the backup and metadata and independently verify critical data.

## Read-only NOR verification and blank checking

- **校验当前文档** compares every current-file byte from file offset `0` against the corresponding chip bytes from address `0x0`; Intel HEX base addresses do not change this mapping. Verification covers the full selected capacity; a file with a different length is rejected before any transfer. No range, confirmation or result dialogs are shown; pass/fail, difference count and the first mismatch appear in the status bar and log. Editor-cache changes are committed to the working copy without saving the source file or clearing its unsaved state.
- The whole document is copied in at-most-64-KiB chunks to a create-new temporary snapshot, hashed with SHA-256 and kept open through comparison. Budget an additional document-sized file on the system temporary drive. Later editor changes do not alter this snapshot. The snapshot is removed when its owning handle closes; the comparison creates no replacement document.
- The programmer session, chip/catalog, reference hash and range are frozen for the operation and retained in its exportable report. The same `03`/three-byte or dedicated `13`/four-byte plan and whole-operation manager ownership used by memory reads apply. Check CS1 wiring and the selected chip voltage before starting. `03` requires an existing three-byte chip address state; the app does not change that state. Voltage is not measured or switched by this workflow.
- Verification scans the file-length range and counts **mismatching bytes**, not bit differences. It reports the first absolute chip address, corresponding document offset and expected/actual byte. A complete zero-difference scan is a pass.
- **查空** compares the entire selected chip capacity against `FF` from address `0x0`, without requiring a document or asking for a start/end address, length or scan mode. It runs without confirmation or result dialogs, scans the whole chip even after finding a non-FF byte, and reports the exact non-FF count and first mismatch.
- Reports retain at most 256 difference details while preserving the exact count for the compared bytes. Later details are explicitly marked as omitted in the log and report. Verification reports include the document-offset mapping; failed comparisons retain the completed prefix, last compared address and original cause. After an accepted operation is canceled, no result report remains available to export.
- **文件 → 导出最近 NOR 校验 / 查空报告…** writes a UTF-8 text report to a new file. Existing files are not overwritten.
- Cancellation or a transfer/reference-read error is not a successful check. There is no automatic retry/resume. Independent full-image comparison and blank checks passed on the connected CH347F/Q32; other physical targets remain untested.

## SPI NAND main-area reading

Select **SPI NAND** and a supported catalog entry, then set the device-visible main-area address and length in HEX and choose **读取主区**. The bounded service requires a same-catalog exact `EFAA21` configuration and a fresh matching ID; it checks BUSY, requires B0=`18` (buffer mode and on-die ECC enabled), and rejects uncorrectable or unsupported ECC results without changing features. Corrected pages are counted. An unavailable SPI interface or invalid range keeps the action disabled.

Completed chunks appear in a new read-only HEX preview. Complete success retains it; cancellation retains the received prefix as a read-only, incomplete document; failure restores the preceding document. Document offset zero corresponds to the selected device-visible address, recorded in the completion log; saving BIN does not embed that address. This is not a physical raw/OOB backup: the service neither assumes an empty remapping LUT nor skips bad blocks. Main-area modification requires a complete factory bad-block baseline asserted before first modification, bound adapter identity and target label, an exact good-block plan and explicit confirmation. Program plans freeze/hash the image, erase the exact blocks, program ordered full pages and verify readback; erase plans blank-check. The label is user-supplied, not a chip unique ID. Independent verify/blank checks are available. Physical target qualification remains outstanding.

## NAND diagnostics and fixed logical operations

The NAND panel reads raw A0/B0/C0 and the twenty LUT entries. A0 protection changes require a displayed current value; only BP bits change and TB/lock/WP-E semantics are preserved. No automatic unprotect is performed.

**读取页 + OOB** emits 2112 bytes per selected device-visible page (2048 main + 64 spare). ECC-enabled reads retain ECC checks; Raw reads temporarily disable ECC, enable buffer mode, and restore/read back the original B0 even on failure/cancellation. A restoration failure is not a completed document. These addresses are device-visible, not a bypass of hardware remapping.

Fixed-good-block logical reads and whole-128-KiB-block erase/program operations use the complete target-bound factory map. The mapping is fixed before starting and requires an unused hardware LUT; a later failure does not choose different blocks. Destructive confirmation lists the logical range, exact mapped device ranges and frozen image hash. Program verifies the image through that mapping, and the same logical-read action reads it back. Failures retain separate possibly changed device ranges rather than reporting them as one continuous range.

Raw main+OOB restore is a separate device-page-order operation for complete device blocks, not a logical good-block image. The input length must equal selected pages × 2112 bytes; the confirmation lists device-page/block targets and input hash. It requires a bound factory map, good selected blocks and an empty hardware LUT, and does not skip bad blocks. The datasheet factory markers are main[0] and OOB[0]; OOB[1] is copied from the image. ECC is temporarily disabled and buffer mode enabled while restoring the saved B0 is verified. The restore writes and verifies every 2048+64 byte page. It is not a physical-die image and does not bypass device remapping.

## I2C EEPROM reading

Select **I2C EEPROM**, the exact catalog model, address pins and HEX range, then choose **读取**. The default length is the selected capacity. Reading requires a same-catalog validated EEPROM protocol and an active I2C interface, not write qualification or an input document. The service reads at most 4096 bytes per transaction without crossing address-bank boundaries; it does not scan/probe or identify a model from ACK. Completed chunks appear in a new read-only HEX preview, with document offset zero corresponding to the selected memory address. Success retains the unsaved document; cancellation retains the received prefix as a read-only, incomplete document; failure restores the previous tab. Independent range verify/blank checks and qualified, confirmed FF clear use the same address/pin settings. Physical target validation remains outstanding.

## SPI EEPROM and Microwire

**检测选项** in the top menu opens the detection settings window. I2C, Microwire and EEPROM passive detection plus AVR detection are enabled by default. Confirmed choices control cross-type detection. See [detection and CH347 analysis](docs/DETECTION-AND-CH347-ANALYSIS.md).

Select the exact **25LC256-I/SN** under **SPI EEPROM**, or **93LC46B-I/SN** under **Microwire**. Neither workflow claims JEDEC/ACK model identification. Range read/write, independent verify/blank and confirmed FF clear are available; profile qualification controls modifications.

SPI EEPROM reads at most 4093 bytes per transaction and writes bounded 64-byte pages with WREN/WEL/WIP/readback. **读取 SR** shows BP and WPEN. Explicit All/None BP protection changes are **persistent**, revalidate the displayed SR and preserve WPEN/other bits; active protection is never silently removed before programming.

Microwire uses four distinct GPIO indices for active-high CS, SK, DI and DO, validated on every action; modification confirmations include the selected pins. The exact x16 profile requires even byte addresses/lengths; files store each word high-byte first. Each complete received word appears in HEX before the next word. One exclusive GPIO transaction includes EWDS and selected-pin restoration. See [serial EEPROM protocol details](docs/SERIAL-EEPROM.md).

## Intel HEX format subset

- Opening `.hex` / `.ihex` (case-insensitive) validates Intel HEX instead of opening its text as firmware bytes. Other extensions retain raw-byte behavior; rename an Intel HEX input to one of the recognized extensions before opening it.
- Supported records: data `00`, EOF `01`, extended segment address `02`, and extended linear address `04`. Byte counts, ASCII hex syntax, checksum, control-record address/length, EOF and 32-bit address bounds are checked. A data record cannot cross a 64 KiB boundary. Records are limited to 255 data bytes; input is read in bounded chunks, not as one image-sized managed array.
- Data must be ordered and contiguous. Gaps, overlaps (including identical duplicates), out-of-order records, missing/duplicate EOF, records after EOF, empty images and unknown record types fail. Start-address records `03`/`05` are explicitly unsupported, never silently dropped. Sparse-image support needs a range model and a later explicit programming-plan policy; this importer does not fill holes or allocate leading padding.
- The first data address is retained as the document's base. Editor offsets, search and selection remain relative to the first byte; the status/tooltip show the corresponding absolute HEX address. For example, HEX data beginning at `0x08000000` appears at editor offset zero, not behind a 128 MiB prefix.
- Saving to `.hex` / `.ihex` emits normalized `04` address records, at most 32 data bytes per record, recalculated checksums and EOF. Original record layout/case/line endings are not preserved. The base plus data length must fit the 32-bit address space. Both BIN and HEX saves use the same temporary-file/flush/atomic-replacement path.
- Saving to any other extension emits raw bytes. BIN does **not** embed the HEX base; the UI warns when saving a nonzero-base document as raw bytes. The live document keeps its base, but reopening that BIN starts at zero. New/raw documents export HEX with base zero. Comparing files still compares raw bytes; it is not an address-aware Intel HEX comparison.
- Recovery `buffer.bin` is also raw. Keep `session.json` and its `hexBaseAddress` alongside a recovered copy. Reopening the raw recovery file does not restore that base automatically; use a separately verified conversion workflow before exporting it at a nonzero address. No file-format address grants hardware programming permission.

## Working copies, disk space and recovery

- Opening a file creates a full working copy under `%LOCALAPPDATA%\FlashProgrammer\work\<GUID>\buffer.bin`; editor changes do not directly alter the source. Saving to the source path replaces it only after the working bytes have been copied to a same-directory temporary file and flushed.
- Existing `%LOCALAPPDATA%\CH347Tools\work` recovery data is left in place. **File → Open legacy recovery directory** opens it without moving/deleting data. The new recovery menu opens the FlashProgrammer directory.
- Budget one full decoded/raw image per open document on the work drive, plus one full temporary output on the destination drive during save. HEX text output is larger than the binary image (roughly 2.4× with 32-byte records). The existing destination remains present until replacement. Free-space exhaustion and power-loss behavior still require acceptance testing.
- HEX edits initially live in the control's modification/undo cache. Save, search and compare commit that cache to the working file. There is no periodic autosave, persisted undo history or automatic recovery wizard.
- After an abnormal exit, use **File → Open recovery directory** (界面：**文件 → 打开恢复目录**) or open the work path above. Inspect each `session.json` for its original source path and creation time; it is context, not proof of completeness or the current save destination.
- Before reopening a recovery image, copy its `buffer.bin` to a separate safe location. Open that copy as raw binary, inspect its contents and use **Save As** to a new destination. Keep the recovered copy until its contents are verified. Only bytes already committed to the working file can be recovered; cached edits may be lost, and crash durability is not qualified.
- Normal close asks about unsaved changes. Choosing not to save explicitly discards that document's working copy; a recovery copy is not retained for that choice. Clean working copies are removed on disposal. Do not manually delete work directories while the application is running.

## Real WPF integration check

On Windows x64 with the .NET 10 Windows Desktop runtime, use a fresh empty result directory:

```powershell
dotnet src/FlashProgrammer.App/bin/Release/net10.0-windows/win-x64/FlashProgrammer.App.dll --ui-self-test artifacts/ui-check-run
```

This opt-in check opens the actual WPF window and HEX control, creates 128 MiB and 512 MiB sample files in that result directory, exercises last-byte editing, undo/redo, save and cross-chunk search, then captures light/dark screenshots. It also opens a small nonzero-base Intel HEX image across a 64 KiB address boundary, edits it in the real control, uses the normal save action, reopens the result and verifies its base and data. Injected fake programmers exercise capability filtering, release/retry, bounded NOR reads, and the production check buttons, including dialog-free whole-document verification and whole-chip blank checking with confirmation, cancellation and failure paths. Verification covers frozen editor-cache data, dirty-document preservation, exact mismatch counts, zero-based mapping independent of HEX base addresses, files smaller than the chip, oversized-file rejection and automatic four-byte reads across 16 MiB; blank checking covers complete-chip scans and cancellation. Reports are exported through the create-new writer, including the 256-detail cap, omission count, failure prefix and no-overwrite behavior. The native SaveFileDialog interaction is not automated. Synthetic catalog variants check low-clock rejection, 1.89 V display precision and a dedicated `13` read above 16 MiB. Non-BIN destinations fail before transfer. It checks that no vendor DLL is loaded and makes no hardware calls. Allow several GiB of free space for sources, saved outputs, working copies and temporary save files. The check leaves its result files in place; use a new directory for another run. Historical generated BIN files have been removed from development check directories to reclaim disk space; their reports, available screenshots and small HEX samples remain.

## Explicit hardware lifecycle check

Use only with an authorized, empty programmer board. This command is separate from the default offline suite and does load vendor DLLs and open devices:

```powershell
dotnet run --project tests/FlashProgrammer.SelfTest -c Release --no-build -- --hardware-session artifacts/hardware-session-run 10
```

Use a fresh result directory and a duration of 5–120 seconds. The probe writes DLL diagnostics and `hardware-session.jsonl`, retries automatic connection while disconnected, and disposes the manager on exit. Creating `release.request` in that directory requests release and ends the loop. Exit code zero means the probe completed; inspect the report to distinguish a connected device from absent/occupied/unqualified devices. No target bus or serial-port API is used. The probe does not establish chip electrical or transfer qualification.

## Current integrated validation — 2026-12-03

- Release solution build and the default complete offline SelfTest: exit 0, zero build warnings/errors, all offline checks passed (213 catalog cases, native/manager, JTAG/peripherals, NOR/I2C/SPI EEPROM/Microwire/NAND and documents/Intel HEX).
- The subsequent mode-layout correction rebuilt only App (zero warnings/errors) and reran WPF checks: exit 0. [Final WPF report](artifacts/ui-final-layout-48d6cac8bbc3439b813e89a31d051180/ui-self-test.txt) includes all integrated fake operations, live received-prefix previews and mode width/visibility assertions.
- Evidence screenshots: [non-Programmer controls hidden and full-width SPI page](artifacts/ui-final-layout-48d6cac8bbc3439b813e89a31d051180/non-programmer-hidden-controls.png), [read-only live HEX showing 65,536 received bytes of 65,539](artifacts/ui-final-layout-48d6cac8bbc3439b813e89a31d051180/programmer-live-hex-received-prefix.png).
- CH347F adapter connection/information/close passed on the real device: five samples retained one session and disposal ended with `session=null`, `error=null`. [Session evidence](artifacts/adapter-connect-20261203-025926/hardware-session.jsonl), [DLL diagnostics](artifacts/adapter-connect-20261203-025926/ch347-diagnostics.txt). This check sent no target-bus commands.

Current results superseding this earlier integrated baseline are in [implementation status](docs/implementation-status.md): Release build, complete offline SelfTest and WPF fake checks passed; the connected CH347F/Q32 passed BP protection/unlock, cross-page/sector programming, full 4MiB automatic erase/program/verify, independent readback and final full-array FF checks. Original SREG `00/00` was retained. Supported algorithms cover the exact catalog parts across five protocol profiles, not all models.

## Earlier observed validation — 2026-12-02

These are development checks, not full milestone or chip-programming acceptance.

| Check | Observed result |
| --- | --- |
| Release solution build | 0 errors, 0 warnings |
| Catalog regression | 210 generated cases passed; strict JSON, geometry/matching/protocol parameters, opcode-role collisions and bounded opcode/framing allowlists |
| Native offline regression | CH347/CH341 ABI layouts, capability/path filtering, PE parsing, JEDEC/read/explicit-CS P/Invoke signatures and required-export gates passed, including CH347F's frame-width requirement; synthetic owned leases rejected ID/memory reads after failed close and hid read availability when close failed or the native gate was busy; pre-cancelled connect and non-cancellable disconnected cleanup passed; whole-suite module guard found no vendor DLL |
| Programmer manager | Fake adapters passed deterministic selection, snapshot/identity checks, scan-failure cleanup quarantine, post-open capability downgrade/fallback, NOR-ID/memory SPI capability gates, stale-session/identity-drift rejection, whole-read serialization, cancellation, failed-close retention and disposal retry |
| NOR output/recovery | `03`/dedicated `13` bounds, exact chunk lengths, durable checkpoints, cancellation, path conflicts and destination races passed; protected handle promotion excluded competing writers/deleters, preserved existing destinations and completed normal/Unicode/extended/long-path reads; deterministic Windows byte-range locks covered checkpoint/fallback errors, cancellation cleanup and either sidecar failing after promotion; committed output remained intact |
| WPF NOR read artifacts | Two-chunk success produced 65,539 exact bytes; second-chunk failure retained 65,536 exact bytes; dedicated `13` at `0x1000001` produced `01 02 03`. Both retained sidecars agreed on status, valid length and promotion state in all three cases |
| Cross-process leases | Actual child processes passed exclusion, graceful release and OS release after a killed test child; no hardware involved |
| Document regression | Atomic save/replacement failure, cancellation, source preservation, recovery retention, chunked search and comparison passed |
| Intel HEX regression | 65 assertions/rejections passed; checksums, 02/04 addressing, 32-bit boundary, malformed/unsupported records, contiguous roundtrips, source preservation, failed/cancelled atomic saves and BIN/HEX conversion |
| Long offsets | File search above 2 GiB passed; this does not establish a complete >2 GiB editor workflow |
| Actual WPF integration | 128/512 MiB edit/undo/redo/save/search, multi-document/read-only/light/dark and nonzero-base HEX save/reopen/caret/address passed; fake NOR ID/read, BIN-only destination validation and dedicated `13` above 16 MiB passed. Production verify/blank-check button paths passed for match, exact full-scan mismatch counts and first-address/file-offset mapping, whole-chip blank checks without range inputs, cancellation, and failure after a completed chunk with prefix/cause reporting. Bounded report export retained 256 details and exact totals; existing report destinations were not overwritten. SPI/I2C/JTAG/unknown/disconnected filtering and pending-cleanup release/retry controls passed. No vendor DLL loaded and no hardware calls made |
| GUI multi-instance on empty CH347F | Normal startup auto-connected A; B skipped the occupied device through another automatic scan; releasing A paused its auto-connect; the same B process auto-connected; closing B allowed new process C to connect; all three exited normally |
| Empty-board CH347 lifecycle | Repeated samples retained one session GUID, one CH347 row, and confirmed reported SPI/I2C/JTAG/GPIO flags; dispose cleared the session; CH341 rejected the CH347 composite path before open with no duplicate CH341 row |
| Invalid startup arguments | Five malformed/unsupported cases exited with code 2 before creating an online window |

The earlier baseline WPF report is [`artifacts/ui-check-32/ui-self-test.txt`](artifacts/ui-check-32/ui-self-test.txt). It confirms file-length verification on larger chips, whole-chip blank checking without range inputs, automatic catalog reload, background device refresh, the single connection/disconnection button, rendered voltage precision and cancellation cleanup. The whole-chip blank-check, chip-search and Chinese context-menu screenshots were inspected. The previous run-27 report and artifacts remain available; all 14 images from that run were inspected, including the real WPF match, mismatch and stopped-check results. The retained [verification mismatch report](artifacts/ui-check-27/nor-verify-mismatch-report-fake.txt), [stopped blank-check report](artifacts/ui-check-27/nor-blank-stopped-report-fake.txt), and [bounded full-scan report](artifacts/ui-check-27/nor-blank-capped-report-fake.txt) are available with the run artifacts. Independent checks confirmed exact successful and failed-read bytes, both retained sidecars, dedicated `13` output, frozen-reference hashes, mismatch address-to-file-offset mapping, bounded details and exact omitted totals. Run 27 opening/copying took 2,068 ms for 128 MiB and 2,632 ms for 512 MiB; reported managed memory was 14 MiB and 23 MiB. These are single-run samples, not benchmarks or total process-memory measurements. The checks drive actual controls programmatically and capture the WPF visual tree; they do not constitute full keyboard/mouse or accessibility acceptance. The earlier run-17 measurements and artifacts remain historical records.

The GUI ownership events are in [`artifacts/gui-hardware-check-03/gui-hardware-check.json`](artifacts/gui-hardware-check-03/gui-hardware-check.json); lifecycle/session records are in [`artifacts/hardware-session-final-01/hardware-session.jsonl`](artifacts/hardware-session-final-01/hardware-session.jsonl). Those empty-board checks predate the read-only NOR ID addition; that addition did not change the connection lifecycle. Subsequent physical Q32 testing returned EF4016; see [current evidence](docs/implementation-status.md). The earlier GUI driver used Windows UI Automation to operate the release button and inspect states. Desktop/PrintWindow capture produced white frames in that run; those historical hardware-run images are not visual evidence. Log-list UI Automation snapshots can omit virtualized/off-screen items; the event JSON and lifecycle report are the behavioral evidence. COM4, COM6 and COM13 were not accessed.

Still unverified: physical CH341A connection, other CH347 variants and third-party ownership behavior, native open/close failures and cancellation racing lease acquisition, physical unplug/replug, dense-edit stress, full >2 GiB editing, disk-full/crash recovery, high-DPI/accessibility coverage, and clean-machine deployment/installation. Physical target-operation evidence is limited to the connected CH347F/Q32; I2C EEPROM, other chips and SPI/I2C/GPIO debugging remain untested on hardware. NAND programming/erase uses explicit bound-map device-visible, fixed-logical, or raw main+OOB page plans. Device-visible page+OOB reads and writes do not bypass the hardware LUT.

## Third-party notices and current validation boundary

See [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md) and `licenses/` for the installed package licenses. CH347/CH341 vendor DLLs and drivers are not bundled; their redistribution permissions require separate verification. Native ABI checks, PE parsing, empty-board lifecycle checks and WPF UI tests do not replace testing a supported board/chip combination. Follow the hardware safety sections of the development document before target operations.

## CH347 throughput analysis

See [CH347-PERFORMANCE.md](docs/CH347-PERFORMANCE.md) for the read-only EF4016 measurements and reference-code comparison.
