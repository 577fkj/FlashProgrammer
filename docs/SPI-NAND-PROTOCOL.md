# W25N01GV main-area operations

## Source decisions

- Winbond **W25N01GVxxIG/IT, Rev L, 2018-05-09**, sections 7.1–7.3,
  8.2.5–8.2.13 and 10.2:
  <https://cdn.sparkfun.com/assets/5/a/c/1/3/W25N01GVZEIGIT_datasheet.pdf>.
  The factory marker layout follows Winbond Rev R, 2023-07-03,
  `serial-memory/W25N01GVZEIG-RevR.pdf` on the `datasheets` branch
  (see [datasheet setup](../README.md#clone-and-datasheets)),
  PDF pp. 12, 34 and 64, which supersedes the Rev L description.
- §8.2.8: `A5 00` reads twenty four-byte links, each BE16 LBA then BE16 PBA.
  LBA bit 15 is enable, bit 14 invalid. Available links output `00 00 00 00`.
  This implementation accepts only eighty zero bytes, rejecting both active
  and formerly enabled/invalid links rather than interpreting remapping.
- §§7.1–7.4: destructive operations require BP[3:0], SRP and WP-E clear;
  TB is preserved, so both A0=`00` and `04` are unprotected. B0=`18` is required.
  The separate, explicitly confirmed volatile protection operation changes only
  BP[3:0] (`78` mask), preserving TB/SRP/WP-E. Power-up A0=`7C` becomes `04`
  for None and remains `7C` for All. It refuses SRP/WP-E or OTP/lock states,
  compares the displayed A0 with a fresh read and verifies readback.
  §8.2.4 uses `1F A0 value`; §8.2.5 requires WREN for array program/erase/BBM,
  not this volatile status write. Program/erase never unprotect implicitly.
- Rev R §§8.2.7, 10.2 specify main[0] and the first two OOB bytes of the
  first page. Figure 32 abbreviates the spare check to one byte. The factory
  map stores all three bytes and masked ECC status for all 1024 blocks. Any
  non-FF documented marker or nonclean ECC makes a block unavailable to
  destructive plans.
- §§8.2.10–8.2.13: `06`, check WEL, `D8 + 00 + page16`, BUSY/E_FAIL/WEL;
  `06`, check WEL, `02 + column0000 + main2048`, check WEL,
  `10 + 00 + page16`, BUSY/P_FAIL/WEL. No page is retried. Selected blocks
  are erased and main-area blank checked before pages are programmed once
  in ascending order. Every programmed page receives ECC-clean readback.
  The datasheet permits limited partial programming; this service does not.
- `_ref/SNANDer/src/spi_nand_flash.c`: W25N01GV geometry row, protocol
  load/execute, `spi_nand_erase_block`, and program completion checks corroborate
  framing/status roles. Its unbounded polling and raw main+OOB writes are not
  used. AsProgrammer's local `software/spi25.pas` is NOR-oriented and is not
  evidence for NAND LUT encoding or spare-area programming.
- `_ref/CH347ApplicationDevelopmentManual.txt`, §§3.3.8–3.3.9: SPI write and
  command/read chip-select control. The established debugger contract keeps
  each NAND command in its own CS transaction and limits it to 4096 bytes.
  A full main-page load is 2051 bytes; no native-interface extension is needed.

## Actual authorization and data model

Catalog parsing validates the optional `nand.programming` declaration. The Core
factory additionally requires the exact EFAA21 read profile, geometry, marker,
ECC, LUT and command layout.
Factory-map capture requires explicit confirmation that these are intact
factory markers **before the target's first modification**. Software cannot
prove that history or reconstruct it from an already used main byte zero.
The JSON map records its structured origin, confirmation, all marker samples,
catalog hash/key, device binding and physical target label. It is a saved
operator-asserted baseline, not a signed certificate or unique-chip-ID proof.
Changing the chip on the same adapter therefore requires a different target
label/map; the operator must establish which physical chip the label denotes.

Plans are single-use and explicitly either `EraseBlocks` or
`EraseAndProgramMain`. Whole 128-KiB ranges, an exact target/map binding and an
explicit confirmation are mandatory. Program plans include the SHA-256 of
the main-only image. Core copies and hashes that range into its own temporary
file before hardware access. Execution rechecks the binding, fresh ID, empty
LUT, configuration/protection, and selected blocks' OOB[0..1] factory-marker status.
It never infers a fresh factory map from programmed main bytes, skips bad
blocks or writes LUT entries. This main-only plan does not accept OOB input.

Read/verify/blank-check operate on device-visible main addresses. They are not
raw physical backups. Page dumps contain exactly 2048 main bytes followed by
64 OOB bytes per page, in device-visible order. Explicit raw mode temporarily
clears B0 ECC-E and sets buffer mode while preserving other bits, verifies the
temporary value, and restores the original B0 with an uncancelled bounded
cleanup and readback. Failure to restore is an error,
including after cancellation. ECC-enabled dumps reject uncorrectable status.
Neither mode bypasses an existing hardware LUT.

Raw restore is a distinct device-page-order operation, not the main-only plan
or a logical good-block image. It requires a complete target-bound version-3
factory map, good whole-device-block range, empty hardware LUT, exact `pageCount × 2112`
byte input and explicit confirmation. Each input page is 2048 main bytes plus
all 64 OOB bytes. Main[0] and OOB[0..1] must be erased on each block's first
page in both the input and the target. The service temporarily disables ECC and
enables buffer mode, erases and checks each complete block, programs and reads
back each full page, then restores and verifies the original B0. It does not
skip bad blocks, perform host-side good-block remapping or bypass device LUT
mapping. Older maps are rejected. A version-2 map lacks OOB[1] and cannot be
upgraded by assuming it was erased. Only capture a factory map while the
original factory markers are intact.

Read-only LUT inspection decodes twenty BE16 LBA/PBA records with enable and
invalid flags. It rejects malformed/duplicate active mappings; no `A1` LUT write
is exposed. Fixed logical reads require an entirely unused LUT and a complete,
bound saved factory map. The plan freezes ascending good-block segments before
reading. A newly detected OOB[0..1] marker, short read or ECC error stops the plan;
it never skips another block mid-read or silently changes logical addresses.

The corresponding whole-block logical program/erase plans reuse those same
fixed segments. A continuous main-only image is copied and SHA-256 checked in
full before the first erase. Each mapped device block then runs through the
existing physical erase/blank/program/verify service. Plans are single-use;
a new bad marker or an operation failure stops at that segment without moving
its data elsewhere. Failure/cancellation records the verified logical prefix
and the actual, possibly noncontiguous device ranges that may have changed.
The local SNANDer `spi_nand_write_internal`/`spi_nand_read_internal` bad-page
option establishes the continuous-image workflow; its runtime skip-on-program-
failure behavior is not used for this fixed-mapping implementation.

Exceptions distinguish a possibly modified contiguous
block prefix from the successfully verified main-byte prefix; cancellation
retains those ranges. Real hardware qualification has not been performed.
