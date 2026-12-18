# Chip catalog maintenance

`chips.json` declares selectable models in the `chips` array. Each model uses the application's field names: `key`, `manufacturer`, `model`, `bus`, `idMatch`, `geometry`, `voltageMv` and `clockHz`.

- Keep `key` unchanged when editing a model so selection survives reload.
- Models with a `profile` retain the complete geometry, timeouts and source references required for programming.
- Models without a `profile` supply selection metadata. Unknown numeric values are `0` and display as blank. Supported I2C EEPROM reads declare their address parameters in `i2cRead`.
- Datasheet-reviewed selection models may declare `source` using the same references as programming models.
- Maintain one entry per bus and model. Models sharing an ID remain separate entries.

## Import

The importer reads local CH341A/CH347, NeoProgrammer and flashrom packages, converts their fields, and writes normalized models directly into `chips`. Existing programming entries, selection entries with a datasheet source, and model keys are retained. Duplicate models prefer these retained entries, then supported I2C read parameters, then the first source record. Register definitions marked `Datasheet` are retained; typed status editors generate their register definitions. Datasheet-sourced AVR options are retained when the model and signature match the import record. Fuse, status and device-list records supply missing models.

Run from the repository root on Windows:

```powershell
python tools/chip-import/import_catalogs.py E:\CH341A编程器
```

Extraction requires Python `pefile`/`pywin32`, Java 11+, and these jars in `artifacts/chip-import`: Jackcess 4.0.5, Jackcess Encrypt 4.0.2, commons-lang3 3.14.0, commons-logging 1.3.0 and bcprov-jdk18on 1.77. The source packages are unchanged. See `THIRD-PARTY-NOTICES.md` for attribution and redistribution considerations.

## Datasheet review

PDFs and review records are maintained on the `datasheets` branch. Create its `datasheets/` worktree using the [repository setup instructions](../README.md#clone-and-datasheets) before running the Python datasheet checks or reviewing documents. PDFs are grouped by manufacturer or memory family. Commit document and review-record changes from that worktree. Temporary text extractions and working notes remain in the ignored `artifacts/datasheet-audit/` directory. Reviewed fields are identification, capacity, write unit, voltage, addressing, declared commands and status-register layouts. Configured host clocks, timeouts and editing permissions retain their software-policy limits.

- `datasheets/review.json` records every current entry, its reviewed fields, remaining fields, documents and PDF page numbers. `pending` includes unresolved identities. `fields-reviewed` indicates a partial review. `reviewed` means the declared catalog fields have been checked for the stated model and organization, with no unresolved fields.
- For reviewed selection entries, `selectionSettings` records the catalog clock, supply and identifier filters separately from device ratings. Zero means unset. A selectable word width with no specified organization retains a zero write size and lists the write unit for each width. Review does not establish the package, wiring or supply of a physical part.
- For programming entries, `protocolFacts.maxClockHz` applies to the configured operation and supply. `maxTimeUs` records device timings in microseconds. Each erase type lists its opcode, size in bytes and maximum time in milliseconds. The transfer timeout belongs to the host adapter.
- AVR `features.avr.clockHz` lists host rates subject to the target clock. `eepromWriteDelayMs` sets the wait before byte verification and defaults to 10 ms. `deviceDefinition` names the Microchip device pack and XML member used to supplement the cited manual.
- `datasheets/document-review.json` lists every PDF, its page count and its use. A citation may document a mismatch. `sameTextAs` compares extracted text only, not diagrams or scanned pages. Supplementary documents, reference books and excluded search results do not establish catalog values.
- `originalEntryCount`, `catalogEntryCount` and `mergedEntries` account for the original 3,206 records and retained selections after duplicate identities are combined.
- Datasheet references also appear in each sourced entry's `source` array. A reference alone does not establish completed review.
- Manufacturer selection tables establish only the fields listed for the exact part. Files ending in `-web-table.pdf` are dated extracts of the linked tables, not manufacturer-issued device datasheets.
- Physical page sizes and operating voltage ranges remain in the review records. `geometry.pageBytes` may retain a documented conservative host write boundary. A `voltageMv.selected` of zero means no host voltage was selected, so `voltageMv.selectedValid` does not apply.
- Status definitions marked `datasheet-only` describe transactions outside the implemented executor, such as SQI-only status reads. They permit no execution or editing. Register permission masks preserve application restrictions even when hardware supports additional writes.

## Checks

```powershell
python -m unittest discover -s tools/chip-import -p test_*.py
dotnet run --project tests/FlashProgrammer.SelfTest/FlashProgrammer.SelfTest.csproj -c Release -- --catalog
```

The JSON Schema and C# validator check the catalog structure. Catalog self-tests cover model selection, programming profiles, explicit I2C read parameters and invalid declarations. Datasheet tests check corrected fields, review inventory, document paths and merged selections. The `--catalog` test path validates and constructs its catalog without generating a checksum.
