# 功能实施状态

本表区分软件行为、离线验证和限定范围的实机证据。目标是下列精确工作流，不是所有芯片型号。

依据：`../../CH347EVT/docs/CH347上位机开发文档.md` §10–14；官方 `CH347Demo/CH347Demo.rc` 及 `FlashDebug.cpp`、`EepromDebug.cpp`、`JtagDebug.cpp`、`SpiIicDebug.cpp`、`GpioDebug.cpp`。

| 工作流 | 实现文件 / 行为 | 具体缺项 | 验证 |
|---|---|---|---|
| 模式分离 | App/MainWindow.Debug.cs；非编程器隐藏芯片区、文件/编辑菜单及编程工具栏并使用全宽主区；返回恢复252px芯片列；设备/模式/取消保留 | 无已知缺项 | 实际 WPF 四模式/返回/刷新、快捷键门控 |
| 文件 / HEX | MainWindow.xaml.cs、DocumentTab.cs；完整文件打开/保存、连续 Intel HEX、编辑/撤销/搜索 | 本轮无新增缺项 | 实际 128/512 MiB WPF 编辑保存与 HEX 回归 |
| NOR 识别/读/校验/查空 | Devices.cs、NorReports.cs；9F 原始 ID 写日志后打开候选芯片搜索框，选择后应用型号；全片读取/查空、按文件长度校验；读取、校验、查空直接执行 | 其他芯片尚未实测 | NorReadChecks / NorChecks / NorOperationChecks：03/13、范围、冻结参考、差异、取消/失败；Q32 实机 EF4016、完整 4MiB 备份、整片测试镜像回读和最终全FF通过 |
| NOR 写/擦/自动/保护 | Debug.cs、NorOperations.cs、NorStatusEditorWindow.cs；从地址零操作，写入和校验按文件长度；写入下拉菜单多选解锁/擦除/查空/写入/校验/只读，由写入按钮顺序执行；擦除/写入前统一确认，其余步骤直接执行；写保护主按钮读取→清除 profile 的 BP/CMP→写回验证；菜单读/写 SREG；Q32/GD25Q80C 两寄存器、Q64 三寄存器编辑器，成功读取后启用写入 | GD/Q64 SREG 写入及其他芯片尚未实测；精确支持范围见 [NOR-OPERATIONS.md](NOR-OPERATIONS.md) | Core NorProgram/AdvancedChecks；UI auto/status 保留无关位、拒绝确认零事务；Q32 实机 BP保护拒写/生产解除后写入、跨页/扇区、20/52/D8擦除、完整4MiB自动擦写及独立回读通过 |
| NAND 主区 | Nand.cs、NandOperations.cs；精确 EFAA21 识别、范围读/verify/blank；factory BBT 获取/保存/加载；绑定目标标签及 adapter 的精确块写擦计划 | 无本主区工作流已知缺项 | SpiNandRead/ProgramChecks；UI 1024 块 BBT、失配、完整页、拒绝计划 |
| NAND A0 / OOB / 固定逻辑读写 | NandDiagnostics.cs、NandLogicalOperations.cs、NandRaw.cs；A0 expected-value 明确保护；2112-byte 设备可见页+OOB 读写、原始 B0 恢复；20 槽 LUT；绑定 BBT 固定逻辑读/整块擦写 | 不修改 LUT、不跳过坏块、不声称绕过 hardware LUT；raw 写限完整设备块和已映射设备页范围 | NandOperationChecks：增量页、raw 失败/取消恢复、独立字段、A0 TB 保留、LUT、固定逻辑写/同图读回/擦除、raw 精确范围/OOB 保留/拒绝确认 |
| I2C EEPROM | Eeprom.cs；手动精确型号/引脚/范围；读写、独立 verify/blank、确认 FF 清空 | 无本工作流已知缺项 | I2cEepromChecks / EepromChecks；4096/bank 分块、ACK poll、失败/取消 |
| SPI EEPROM / Microwire | SerialEeprom.cs、SerialStatus.cs；25LC256 / 93LC46B 专用读写/verify/blank/FF；SPI 非易失 BP/expected-SR 保留校验；MW 四 GPIO/x16 高字节在前，写入前确认 | 无本精确型号工作流已知缺项 | SerialEepromChecks：Core 页/word/状态恢复；UI 4093-byte/逐 word 预览、失败取消、BP 保留 WPEN |
| SPI 调试 | Debug.cs、Peripherals.cs；四事务、Mode/clock/CS/位序、fill、极性、μs 延时及 TX/RX/时间；CH347 FullDuplex 总帧上限4093字节，NOR 03/13 每帧净数据上限4089/4088字节；Read/CommandRead/Write 仍为4096字节 | 8-bit 已实现；16-bit word 线序/奇数规则未获可验证协议，未公开 | Capability/PeripheralChecks、DeviceChecks；backend ABI/export/settings、4093边界及多帧/短尾回归；实机4093帧读取通过 |
| I2C 调试 | Debug.cs、Peripherals.cs；7-bit scan/register、宽度/BE/LE、RepeatedStart/StopStart、实际 ACK/NACK 计数 | 无已知缺项 | Device/PeripheralChecks；UI prefix/endian/NACK 无数据 |
| GPIO | Debug.cs、Peripherals.cs；所选位方向/电平、独立输入状态、package pin、两路中断边沿/raw8/host 时间/session/丢弃计数 | raw8 未解释冲突 bit；不伪解码 | PeripheralChecks；掩码保留、Cancel Dispose；离页 Dispose 检查 |
| JTAG | Jtag.cs；实际 DLL 支持 clock0..5、TAP/reset/TRST、链 ID/BYPASS、IR/DR bit/byte/endstate、Idle | 无本调试工作流已知缺项 | JtagChecks + 实际 WPF fake 的 9-bit/endstate/clock/capability |
| 实时读取 / 会话 | ReadPreview.cs；NOR/I2C/SPI EEPROM/MW/NAND/diagnostic 只增量显示已收字节、读取中只读；成功保留新文档；取消保留只读的已收前缀并标为不完整，尚未收到字节则保留原 tab；读取失败恢复原 tab；ExecuteAsync 状态/取消/session 约束 | 无本流程已知缺项 | UI NOR/EEPROM/NAND/SPI EEPROM/MW 的取消保留/失败恢复、EEPROM 4096、NAND 首页前缀可见；Q32真实WPF保留65536字节取消前缀及原文档、随后重读完整4MiB通过 |
| CH347F 适配器会话 | 实机 Open/信息查询/Close；5次同 session，disposed 后 session=null/error=null；Q32 扩展测试结束后 disconnect/dispose | 其他芯片协议操作尚未实测 | `artifacts/adapter-connect-20261203-025926/hardware-session.jsonl` 与下列 Q32 实机记录 |

文件名未写 Core 前缀时位于 `src/FlashProgrammer.App`。普通编程器操作按钮闲时启用，不要求预先识别芯片；点击后验证连接、接口、手动芯片配置、文档及范围，缺少前提时仅记录原因。SREG 编辑器的写入按钮仍须先成功读取。

当前 `chips.json` 含18料号、5种协议 profile。

## NOR 频率

普通读取、查空、校验、写入与回读按芯片 `clockHz` 向下取 CH347 支持频率；当前 EF4016 测试型号为 30 MHz。
2026-12-05：Release 0警告/0错误；完整离线与 WPF 自测 exit 0。记录：`artifacts/selftest-30mhz.txt`、
`artifacts/ui-30mhz-20261205-001056/ui-self-test.txt`。实机接口被旧 Debug 进程占用，本轮未执行目标读写。

## 当前界面

- 写入菜单的六个多选项仅配置流程，默认选中写入、校验。只读选项与编辑器同步，阻止流程中的解锁/擦除/写入。
- 流程中有擦除或写入时，开始前统一确认一次；取消确认不访问芯片。步骤失败或停止后不继续后续步骤。SREG 编辑器写入仍需确认。
- 芯片读取、检测、校验、查空、解锁、坏块图扫描及逻辑读取直接执行；坏块图目标绑定、出厂标记确认框和只读位保护保持有效。
- 日志是可选择、复制的纯文本。NOR 地址范围控件已移除；写入及校验按文件长度执行，文件不得超过芯片容量。
- 芯片区与编辑区、编辑区与日志区之间的分隔线可拖动；芯片查找显示 ID，读取 ID 后填入搜索框。
- 新增十个 Winbond/GigaDevice NOR 型号，复用既有协议；见 [NOR-CATALOG-EXPANSION.md](NOR-CATALOG-EXPANSION.md)。新增型号未实机验证。

当前回归记录：`D:\codex-temp\write-flow-final-20261204-194954\`。Release 构建0警告/0错误，NOR及完整离线 SelfTest、完整WPF自测均exit 0。包含新增十型号最高地址写入/回读和末块擦除测试，以及六个流程多选项、默认写入/校验、五步骤完整执行、统一确认及拒绝零事务、查空失败/中途取消不继续、只读保护和纯文本日志。菜单截图已检查。本轮流程测试使用模拟芯片，未重新执行实机擦写。

## 既有验证

- `dotnet build FlashProgrammer.sln -c Release --no-restore`：exit 0，0 错误 / 0 警告。
- `dotnet run --project tests/FlashProgrammer.SelfTest -c Release --no-build -- --nor` 及默认完整离线套件：均 exit 0。最新日志：`D:\codex-temp\ui-read-offline-20261204-032124\nor.txt`、`selftest.txt`；未加载厂商 DLL、未访问硬件。
- 最新完整 WPF UI 自测：exit 0；覆盖默认启用/点击验证、各协议读取取消保留/失败恢复、Q32/GD/Q64 SREG 控件与只读字段。
- 报告：`D:\codex-temp\ui-id-read-entry-20261204-031856\ui-self-test.txt`；新增共享 EF4016 手选配置 ID 匹配/不符断言，自动候选及型号选择行为不变。
- 同目录 `non-programmer-hidden-controls.png`、`programmer-live-hex-received-prefix.png`、`sreg-gd-bit-radios.png`、`sreg-w25-bit-radios.png` 已检查，SREG 默认窗口无裁切。
- Q32 基本 NOR 实机：使用手动选择的 `w25q32bv-manual`，JEDEC=`EF4016`、RDSR=`00`；完整 4MiB 备份成功，仅地址0–15为精确既有测试数据，其余全FF；扇区0擦除→16字节写入→即时及独立回读匹配→扇区0最终擦除并校验4096字节全FF，exit 0，已断开。EF4016 不单独证明芯片后缀。
- 基本实机记录：`artifacts/nor-qualification-w25q32bv-exact-preflight-20261204-014706/`，含 `nor-qualification.jsonl`、`nor-frames.log`、命令/runtime 哈希及完整备份。备份 SHA-256：`5861CD2B62FE1D91B2322965FC6ED060524FF825C05E98C3C5237EB5778789D6`。
- Q32 扩展实机（2026-12-04）：`D:\codex-temp\nor-qualification-q32-full-20261204-031203\`，显式 `--nor-qualification-full` 单次运行 exit 0。原 SR1/SR2=`00/00`；实际写入 BP=111/CMP=0 后完整回读 `1C/00`；一次真实 02 写入被保护忽略，4096字节独立回读全FF；生产解除流程读回 `00/00`，同16字节写入及独立回读成功。仅改变 BP/CMP，未改变 SRP、QE、OTP/LB 或其他位。
- 扩展数据测试：地址 `0xFF8` 起544字节跨四页及扇区，独立8192字节比较含周围FF；4/32/64KiB 的20/52/D8擦除通过。完整4MiB生产自动擦写校验及独立逐字节回读通过，SHA-256=`3A709BCEC9B4B41D4602F1B41B4FA5DBFB34AE71A153602345DB28FC21B22445`。
- 扩展最终状态：整片4MiB独立回读全FF，SHA-256=`CD3517473707D59C3D915B52A3E16213CADCE80D9FFB2B4371958FB7ACB51A08`；SREG回读与原值 `00/00` 完全一致，最终恢复调用无差异、未增加写周期；已 disconnect/dispose。目录保留原/保护/解除/最终SREG、完整备份、输入/回读、逐事务日志及运行文件哈希。GD/Q64 SREG和其他实体芯片未实测。
- Q32真实WPF只读验收：扩展测试断开后顺序运行 `--ui-hardware-read-test D:\codex-temp\ui-hardware-read-20261204-032654`，exit 0、意外弹窗0。真实EF4016日志显示“当前配置 ID 匹配；自动候选未匹配”，不改变手选型号；菜单/编辑器实际读取SR1/SR2=`00/00`，HEX及全部0/1位一致，WEL/BUSY/OTP禁用，未读禁止写、读后启用。
- 真实生产读取/停止：第一块65536字节已写入并显示HEX后，点击Cancel，当前tab保留精确只读不完整前缀及原A5文档；随后再次点击Read，完整4194304字节全部FF，与前缀一致，SHA-256同上述最终全FF。报告、应用日志、两份BIN及四张实机截图在该目录，截图已检查。入口没有调用任何修改芯片的操作，终态已dispose、无遗留编程器进程。
