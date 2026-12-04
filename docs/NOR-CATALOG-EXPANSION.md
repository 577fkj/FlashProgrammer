# Additional SPI NOR profiles

The existing `nor-111-3byte` executor is reused. IDs/capacities were compared with the local SNANDer `chips_data` table; each exact datasheet was read for voltage, page size, commands and addressing. GD C-family suffixes use the manufacturer datasheets rather than inferring the suffix from ID.

All additions use 2.7–3.6V (selected 3.3V), 256-byte pages, 03 read, 02 program, 06 WREN, 05 status (WIP0/WEL1), and D8 64KiB erase. Clock 1MHz and program/erase timeouts 100/8000ms are host policy. No power setting or automatic status-register write is performed. The selected model must be confirmed in the ID search. The geometry and commands follow the source datasheets.

| Model | JEDEC | Bytes | Datasheet |
| --- | --- | ---: | --- |
| W25X10 | EF3011 | 131072 | [W25X10-80.pdf](https://media.digikey.com/pdf/Data%20Sheets/Winbond%20PDFs/W25X10%2C20%2C40%2C80.pdf) |
| W25X20 | EF3012 | 262144 | [W25X10-80.pdf](https://media.digikey.com/pdf/Data%20Sheets/Winbond%20PDFs/W25X10%2C20%2C40%2C80.pdf) |
| W25X40 | EF3013 | 524288 | [W25X10-80.pdf](https://media.digikey.com/pdf/Data%20Sheets/Winbond%20PDFs/W25X10%2C20%2C40%2C80.pdf) |
| W25X80 | EF3014 | 1048576 | [W25X10-80.pdf](https://media.digikey.com/pdf/Data%20Sheets/Winbond%20PDFs/W25X10%2C20%2C40%2C80.pdf) |
| GD25Q20C | C84012 | 262144 | [DS-00276-GD25Q20C-Rev1.9.pdf](https://www.gigadevice.com.cn/Public/Uploads/uploadfile/files/20220714/DS-00276-GD25Q20C-Rev1.9.pdf) |
| GD25Q40C | C84013 | 524288 | [DS-00222-GD25Q40C-Rev2.2.pdf](https://www.gigadevice.com.cn/Public/Uploads/uploadfile/files/20220714/DS-00222-GD25Q40C-Rev2.2.pdf) |
| GD25Q16C | C84015 | 2097152 | [GD25Q16C.pdf](https://www.gigadevice.com.cn/Public/Uploads/uploadfile/files/20220714/DS-00086-GD25Q16C-Rev3.2.pdf) |
| GD25Q32C | C84016 | 4194304 | [DS-00088-GD25Q32C-Rev4.1.pdf](https://www.gigadevice.com.cn/Public/Uploads/uploadfile/files/20220714/DS-00088-GD25Q32C-Rev4.1.pdf) |
| GD25Q64C | C84017 | 8388608 | [DS-00111-GD25Q64C-Rev3.2.pdf](https://www.gigadevice.com.cn/Public/Uploads/uploadfile/files/20220714/DS-00111-GD25Q64C-Rev3.2.pdf) |
| W25Q128BV | EF4018 | 16777216 | [W25Q128BV.pdf](https://media.digikey.com/pdf/Data%20Sheets/Winbond%20PDFs/W25Q128BV.pdf) |

Read, full-chip erase/program/automatic verify and blank checks are supported. Status editing remains limited to explicitly implemented register layouts; no status layout is inferred from these IDs. SNANDer four-byte-mode/bank switching, multi-die and special programming algorithms are not substituted with three-byte operations.

## Reviewed document hashes

- `DS-00088-GD25Q32C-Rev4.1.pdf`: SHA-256 `CE541DB9D2D3EFC21D9FB5E958AE2DF481D5A9692FE42ABF8F3A46EC8D627C38`.
- `DS-00111-GD25Q64C-Rev3.2.pdf`: SHA-256 `5A1A318A367D3A2D1106054C7583551A12028B04FF1EACCD69CB2E8BD25AD18D`.
- `DS-00222-GD25Q40C-Rev2.2.pdf`: SHA-256 `FE52FD3C0F7822F4826A750B72D35E98C35A3A4C2046331372D8CA43A47ADAF1`.
- `DS-00276-GD25Q20C-Rev1.9.pdf`: SHA-256 `57F44ADE73989AF785D0153A623818142C6307B8678712B2C48BA45E535677F1`.
- `GD25Q16C.pdf`: SHA-256 `DE373B35FAD70775B52699EC67A99D1BD292B1865A08EA688C7832E0B4018205`.
- `W25Q128BV.pdf`: SHA-256 `3E5E2FA7724B2EE2C97C8A33D4A355BFA5B9D60195DD4ED69190C8134B15EF1B`.
- `W25X10-80.pdf`: SHA-256 `1975B80156C3E09BC155B855D07E810919CA423E2D49710421A3D414EDD959D3`.
