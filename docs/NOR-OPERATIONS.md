# Exact NOR programming and status registers

## Write-button workflow

The UI starts at address zero. Write/verify images may be any nonempty length
up to the selected capacity. Only file bytes are programmed and compared; the
remaining chip bytes are unchanged unless Erase is selected. Erase and blank
check cover the entire chip. The write-button dropdown contains
independent checkboxes: Unlock, Erase, Blank check, Write, Verify, Read-only.
Write and Verify are checked by default. Changing checkboxes does not access
the chip; pressing Write executes the selected stages in the order listed.

An Erase/Write flow shows one confirmation naming the selected stages, chip,
capacity and file length before any target command. Declining performs
no target I/O. Read, verify, blank check and BP/CMP unlock execute directly.
A failed or canceled stage stops subsequent stages. Read-only synchronizes
with the editor's read-only setting and prevents unlock/erase/write stages.
Per-page write readback and erase blank verification remain mandatory; the
Verify checkbox controls the separate full-image comparison.

The following core automatic-plan API remains available independently of the
UI's configurable workflow.

Automatic erase/program/verify uses the protocol-validated `NorProgramProfile`. The confirmed single-use plan contains an exact address,
length, erase operation and input SHA-256. It never rounds the range or erases
outside it. Core creates its own bounded-copy temporary image before hardware
access and checks the digest. A fresh exact configured JEDEC ID is mandatory.
Each selected erase unit is erased, blank verified, page programmed, then fully
compared, including all-FF pages. Error/cancellation evidence distinguishes the
possibly changed unit prefix from completely verified prior units.

Ordinary programmer operation buttons are enabled while idle without a prior
chip-ID read. Clicking validates the connected adapter, interface, manually
selected chip profile, document and range; an unmet prerequisite is logged
without a target operation. ID reads separately log the raw ID, selected
configuration's exact-ID match and automatic candidates. A manual shared-ID
configuration can match even when excluded from automatic candidates; this does
not identify a suffix. A successful ID read opens the chip search with all exact-ID
candidates, including manual shared-ID entries, with the ID prefilled in the search input. Only confirming a candidate
changes the selected model; cancel retains the previous selection.
NOR reads update HEX with received bytes. Cancellation keeps a read-only,
incomplete received prefix; a failed read restores the prior tab.

Status-register controls support the exact layouts below. The main write-protect
button reads SREG, clears only the profile's BP/CMP fields, writes and verifies.
Its menu contains Read SREG and Write SREG. Reads log each register as
`SR1=00000000 (00)`. Write SREG opens a model-specific window with hexadecimal
inputs and per-bit 0/1 radio buttons. Its write button starts disabled and is
enabled only after a successful read and valid edits. BUSY/WEL/SUS, reserved and
one-time bits remain read-only. Editor writes require confirmation;
the main BP/CMP unlock action uses the selected model without a confirmation;
The selected profile determines the supported register layout.

| Exact model | Registers and editable fields | Write scope |
|---|---|---|
| `W25Q32BV` / EF4016 | SR1: SRP0, SEC, TB, BP2–BP0; SR2: CMP, QE, SRP1 | Manual model selection; `06` then one `01 SR1 SR2` nonvolatile write, WIP polling and readback; SRP0+SRP1 permanent-lock combination rejected; LB bits read-only |
| GD25Q80C / C84014 | SR1: SRP0, BP4–BP0; SR2: CMP, QE, SRP1 | Manual model selection; `06` then one `01 SR1 SR2` nonvolatile write, WIP polling and readback; SRP1=1 rejected; LB bit read-only |
| `W25Q64JVSSIQ` / EF4017 | SR1: BP2–BP0; SR2: CMP; SR3: read-only | Volatile protection only, as described below |

The shared IDs do not establish other suffixes. These layouts do not provide
generic status-register writes for other NOR chips.

Q64 source: Winbond **W25Q64JV Revision C, 2016-06-03**, §7.1 status-register
descriptions and protection tables (printed pp.13–18), §8.2.2 volatile enable,
§8.2.4 register reads and §8.2.5 writes/Fig.9c (printed pp.23–26):
<https://media.digikey.com/pdf/Data%20Sheets/Winbond%20PDFs/W25Q64JV_Rev_C.pdf>.
The local flashrom `flashchips/winbond.c`, W25Q64JV-.Q entry, corroborates
BP[4:2], CMP=SR2.6 and WPS=SR3.2. Other suffixes are not substituted.

The following details apply to the Q64 volatile profile:

- Reads: `9F` exact ID, `05` SR1, `35` SR2, `15` SR3.
- Volatile write: `50`, then one CS transaction `01 SR1 SR2` as Fig.9c permits.
  This avoids an intermediate protection state from separate `31`/`01` writes.
  Standard `06` is never sent, so no nonvolatile status write is requested.
- §8.2.5 explicitly says **BUSY remains zero** for volatile register refresh.
  Completion is a conservative 1-ms wait (longer than tSHSL2), followed by full
  three-register readback. BUSY polling is not treated as write completion.
- WPS must be zero; SR2.SRL0/SUS7 and SR1.BUSY0/WEL1 must be clear. SR1 bit7
  is labelled reserved in this Rev C figure despite residual SRP wording;
  bit7=1 is conservatively rejected, never interpreted or changed. IQ/.Q's
  documented fixed QE bit must be one. Unknown/locked/suspended states stop.
- `All`: BP=111, CMP=0. `None`: BP=000, CMP=0. The Rev C tables explicitly
  make SEC and TB don't-care for these two rows; their original values remain.
  Every other bit, including QE, OTP LB bits, SRL, reserved bits and SR3 driver
  strength, is preserved and compared after the write. No OTP lock, individual
  block lock, SR3 write or guessed partial protection range is supported.

Volatile protection resets with device reset/power cycling. GD25Q80C and Q64
status-register writes remain untested on hardware. The Q32 BP-only hardware
test below does not qualify other editable fields.

NOR operations select the highest CH347 clock not exceeding the catalog `clockHz`;
the connected EF4016 test model uses 30 MHz, including program readback and blank checks.

CH347 NOR memory reads use `CH347SPI_WriteRead` frames containing an opcode,
big-endian address and FF read clocks; returned command/address bytes are discarded.
The installed DLL's full-duplex frame limit is 4093 bytes, also enforced for
generic FullDuplex. Read03 therefore carries at most 4089 payload bytes per frame,
and Read13 at most 4088. Generic Read, CommandRead and Write keep their existing
APIs and 4096-byte limits.

Basic Q32 hardware qualification passed using the user-selected manual model
`w25q32bv-manual`: EF4016, ready status 00, complete 4MiB backup, sector-0
erase/4096-byte blank check, 16-byte program with immediate and independent exact
readback, then sector-0 erase and a final 4096-byte all-FF check. The backup held
only the exact prior 16-byte test payload at address zero, with all remaining
bytes FF. The test issued no status-register writes and disconnected on completion.
Evidence is in
`artifacts/nor-qualification-w25q32bv-exact-preflight-20261204-014706/`
(`nor-qualification.jsonl`, `nor-frames.log`, command/runtime hashes and the full
backup). Backup SHA-256:
`5861CD2B62FE1D91B2322965FC6ED060524FF825C05E98C3C5237EB5778789D6`.
Extended Q32 hardware testing passed on 2026-12-04 with the same manually
selected model. Evidence:
`D:\codex-temp\nor-qualification-q32-full-20261204-031203\`.
The explicit `--nor-qualification-full` run exited 0 and disconnected/disposed.

- Saved original SR1/SR2=`00/00` and a complete all-FF 4MiB backup before writes.
- Production nonvolatile WRSR changed only BP/CMP: full protection read back
  `1C/00`. One actual 02 Page Program of 16 bytes at zero was ignored; the
  expected immediate verify mismatch was followed by an independent complete
  sector read, all FF. WRDI cleared any residual WEL; protection still matched.
- Production BP/CMP unlock read back `00/00`; the same 16-byte program then
  succeeded with independent exact readback.
- A 544-byte write at `0xFF8` crossed four pages and a sector boundary. All 8192
  independently read bytes matched the payload and surrounding FF. Erases using
  20/52/D8 (4/32/64KiB) passed blank verification.
- Production `NorAutoProgrammer` erased/programmed/verified all 4194304 bytes;
  independent full readback compared byte for byte. Input/readback SHA-256:
  `3A709BCEC9B4B41D4602F1B41B4FA5DBFB34AE71A153602345DB28FC21B22445`.
- Final D8 erase and independent full readback confirmed all 4MiB FF, SHA-256:
  `CD3517473707D59C3D915B52A3E16213CADCE80D9FFB2B4371958FB7ACB51A08`.
  Final SREG exactly matched original `00/00`; the final restore call needed no
  write. SRP, QE, OTP/LB and every unrelated bit remained unchanged.

Other chips and Q32 status fields other than BP/CMP remain untested on hardware.

The subsequent real WPF read-only check also exited 0, with no unexpected
dialogs: `D:\codex-temp\ui-hardware-read-20261204-032654\`.
Production Identify logged EF4016 as matching the current manual configuration
without selecting an automatic candidate. The SREG menu and editor read
`00/00`; HEX and all bit controls agreed, RO/OTP remained disabled and write
became enabled only after reading. The production Cancel button stopped a
4MiB read after the first visible 65536-byte chunk; that exact read-only partial
document and the original A5 document remained. A second production Read
completed all 4194304 bytes, all FF with the final hash above. The report,
application log, partial/full BINs and four inspected screenshots are retained.
This UI check made no write/erase/unlock calls and disposed the connection.
