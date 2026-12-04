# Chip catalog maintenance

`chips.json` contains 3,206 selectable models in the `chips` array. Each model uses the application's field names: `key`, `manufacturer`, `model`, `bus`, `idMatch`, `geometry`, `voltageMv` and `clockHz`.

- Keep `key` unchanged when editing a model so selection survives reload.
- Models with a `profile` retain the complete geometry, timeouts and source references required for programming.
- Models without a `profile` supply selection metadata. Unknown numeric values are `0` and display as blank. Supported I2C EEPROM reads declare their address parameters in `i2cRead`.
- Maintain one entry per bus and model. Models sharing an ID remain separate entries.

## Import

The importer reads local CH341A/CH347, NeoProgrammer and flashrom packages, converts their fields, and writes normalized models directly into `chips`. Existing programming entries and model keys are retained. Duplicate models prefer complete programming entries, then supported I2C read parameters, then the first source record. Fuse, status and device-list records supply missing models.

Run from the repository root on Windows:

```powershell
python tools/chip-import/import_catalogs.py E:\CH341A编程器
```

Extraction requires Python `pefile`/`pywin32`, Java 11+, and these jars in `artifacts/chip-import`: Jackcess 4.0.5, Jackcess Encrypt 4.0.2, commons-lang3 3.14.0, commons-logging 1.3.0 and bcprov-jdk18on 1.77. The source packages are unchanged. See `THIRD-PARTY-NOTICES.md` for attribution and redistribution considerations.

## Checks

```powershell
python -m unittest discover -s tools/chip-import -p test_*.py
```

The JSON Schema and C# validator check the catalog structure. Catalog self-tests cover model selection, programming profiles, explicit I2C read parameters and invalid declarations.
