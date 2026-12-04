# CH347 速度分析

## 2026-12-10 传输优化

对 CH347 V1.40 的分析及本次实现见 [芯片检测与 CH347 传输分析](DETECTION-AND-CH347-ANALYSIS.md)。
相同设备和 SPI 设置复用初始化；其他总线操作、设备或设置变化及失败会使缓存失效。
NOR BUSY 轮询先进行三次连续状态读取，之后继续使用有超时限制的等待。
设备身份验证、CS 清理、WEL 检查及写入回读保持有效。专用离线测试通过，尚未进行本次改动的实物测速。

## 当前频率

普通 NOR 读取、查空、校验、写入及写入回读统一使用芯片配置的 `clockHz`，
向下选择 CH347 支持的频率。当前 EF4016 测试型号配置为 30 MHz；其他型号保留各自配置。
读取计划、恢复记录和校验报告记录实际频率。初始 JEDEC ID 读取仍为 468.75 kHz。

Release 构建、完整离线套件和 WPF 自测通过。本轮实机复测因旧 Debug 进程占用接口而未执行。

## 调整前的实测

2026-12-04，已连接 CH347、JEDEC ID `EF4016`，连续读取地址零起的 256 KiB。
每组结果均逐字节比较，并得到相同 SHA-256。未执行擦除、编程或状态寄存器写入。

| SPI 时钟 | WriteRead | Read |
|---|---:|---:|
| 468.75 kHz | 56.5 KiB/s | 56.5 KiB/s |
| 937.5 kHz | 112.0 KiB/s | 111.8 KiB/s |
| 15 MHz | 1369.5 KiB/s | 1316.2 KiB/s |
| 30 MHz | 2268.5 KiB/s | 2058.0 KiB/s |

调整前生产读取路径为 56.9 KiB/s。468.75 kHz 单线 SPI 的理论上限只有
57.2 KiB/s，实测已接近上限；因此主要瓶颈是低时钟，不是 C# 比较速度。
4 MiB 全片一次读取约需 72 秒。

测试区当前全为 FF；这些结果用于比较吞吐量，不能证明高频下任意数据图案的可靠性。
原始结果：`artifacts/nor-read-benchmark.txt`。
复现：`dotnet run --project tests/FlashProgrammer.SelfTest -c Release -- --nor-read-benchmark`。

## 读写开销

- `NorProgrammer.ProgramAsync` 先检查整个文件范围是否需要擦除，再逐页进行
  WREN、WEL 检查、Page Program、BUSY 等待和回读；默认流程还另做一次全文件校验。
  因此写入包含约三遍文件长度的读取，以及每页多次同步 DLL 调用。
- `Ch347Device.ExecuteSpiTransfer` 每次事务重新验证设备、设置数据位数、
  调用 `SPI_Init` 并释放 CS；256 字节页的频繁短事务会放大这些开销。
- `NorRangeCheck` 扫描完整范围并统计全部差异；已有数据的查空不会在首个非 FF 字节停止。
- `NorReadFile` 每 64 KiB 强制刷新输出和恢复记录；这只影响读取到文件，
  不影响独立查空和校验，因此不能解释所有操作都慢。

## 参考项目

### AsProgrammer dregmod

`software/ch347hw.pas` 的 `SPIInit(speed)` 使用选择的时钟，初始化不放在每个
`SPIRead` 中。`SPIRead` 使用 `CH347SPI_Read`。

`software/main.pas` 的 `VerifyFlash25` 对 CH347 按 2048 字节读取，
直接在内存比较，首个差异立即退出。查空复用同一校验流程。
它的块并不比当前实现大，主要优势是时钟和较少的事务设置；
已有数据时的快速失败也不能与完整扫描耗时直接比较。

### SNANDer

这份 `_ref/SNANDer` 使用 `ch341a_spi.c`，不是 CH347 DLL。
`spi_nor_flash.c::snor_read` 按扇区连续读；`main.c` 的校验路径先读入内存再比较，
不逐块写文件或保存恢复记录。没有在该版本中找到独立的查空命令。
不能把它的 USB 传输设置直接当作 CH347 的实现。

## 结论

当前测试型号采用 30 MHz，普通读写与校验使用同一配置频率。
写入回读、范围检查和 CS 清理保持有效。
