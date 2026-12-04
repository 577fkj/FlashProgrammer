# Serial EEPROM protocols

## 25LC256-I/SN, SPI EEPROM

Source: Microchip **25AA256/25LC256, DS20001822H**, §§1–2, Tables2-1–2-3:
<https://ww1.microchip.com/downloads/aemDocuments/documents/MPD/ProductDocuments/DataSheets/25AA256-25LC256-256K-SPI-Bus-Serial-EEPROM-20001822H.pdf>.
AsProgrammer `software/spi95.pas` corroborates the two-byte command/address
frame, WREN/WRDI and status read/write. Exact LC capacity, page, voltage and
completion semantics come from the Microchip document, not a generic name.

The exact strategy provides 32KiB, 64-byte pages, two-byte big-endian word
addresses with fifteen effective bits, and Mode0/MSB-first SPI. `03` reads,
`02` writes, `06`/`04` enable/disable writes and `05` reads WIP/WEL/BP status.
Data writes check BP=0, WEL, bounded WIP completion and every page's readback.
EEPROM rewrite includes zero-to-one changes; FF clear is a page-writing flow.
The maximum datasheet write cycle is 5ms; the 100ms host timeout is an allowance.

The explicit protection operation is **persistent**: `06`, `01 SR`, then WIP
completion and full status readback. Only BP[3:2] changes (All=`11`, None=`00`).
WPEN[7] and all non-target bits are retained. The displayed original status must still match immediately before the command. Hardware WP
can prevent status modification; failure is reported instead of clearing WPEN
or retrying. No protection change is automatic.

## 93LC46B-I/SN, Microwire

Source: Microchip **93AA46A/B/C,93LC46A/B/C,93C46A/B/C, DS20001749K**,
Table1-3 and §§2.1–2.8:
<https://ww1.microchip.com/downloads/en/DeviceDoc/20001749K.pdf>.
AsProgrammer `software/microwire.pas` corroborates start/opcode/address,
EWEN/EWDS framing. The implemented B device is fixed **64×16**; it is not the
x8 A organization or a C device whose ORG wiring is unspecified.

Each command is nine bits: start1, opcode2, word-address6. READ is `10`; after
the last address rising edge a dummy zero is checked before sixteen MSB-first
data clocks. WRITE is `01` followed by sixteen bits. The falling CS edge starts
the LC self-timed erase/write; DO is polled with CS high and SK low. A start bit
then CS low clears ready/busy before a new instruction. EWEN=`1 00 11xxxx`;
EWDS=`1 00 00xxxx`. Completed writes are read back. Word bytes in files are
big-endian, and byte address/length must be even. Clear uses verified FF writes.
The datasheet maximum cycle is 6ms; the host timeout is 100ms.

CH347 exposes GPIO0..7 direction/level access (EVT `CH347DLL_EN.H`,
`CH347GPIO_Get/Set`). Four explicitly selected **distinct GPIO indices** drive
active-high CS, SK, DI and sample a separate DO input. Package pin numbers are
not GPIO indices. Shared DI/DO wiring is not accepted because the datasheet
documents dummy-zero contention. GPIO pin multiplexing and external wiring
must be established by the operator; this is slow GPIO signaling, not an
arbitrary-bit SPI-frame claim.

One `IProgrammerGpioTransaction` callback holds the connection/native bus lock
for the complete operation, including readiness polling, EWDS and pin cleanup.
No other SPI/I2C/JTAG/GPIO operation can insert clocks between its bits. Only
the four declared pins are configured; their initial directions/levels are
restored. Cancellation still performs bounded completion/EWDS cleanup and
restoration. Cleanup failures are retained alongside the original error.
The minimum software half-period rounds upward to a whole millisecond; actual
GPIO signaling is slower and is not presented as a measured target frequency.

Both profiles are manually selected; neither device exposes a JEDEC model ID.
Reads stream to the caller's destination and report progress. Programming owns
a stable bounded copy (at most32KiB or128bytes), verifies each written unit and
reports completed and possibly modified ranges on failure. Datasheet review
does not claim a target-chip hardware test.
