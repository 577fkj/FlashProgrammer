using System.Windows;
using System.Windows.Controls;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private static MicrowirePins SelectedMicrowirePins() => new(0, 1, 2, 3);

    private void SerialEepromRange_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsInitialized) RefreshSerialEepromControls();
    }

    private void RefreshSerialEepromControls()
    {
        RefreshSerialStatusControls();
    }

    private async void SerialEepromAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string action }) return;
        await SerialEepromActionAsync(action);
    }

    private async Task<bool> SerialEepromActionAsync(string action)
    {
        string bus = BusList.SelectedItem as string == "Microwire" ? "Microwire" : "SPI EEPROM";
        if (!CanStartProgrammerOperation(bus, requireDocument: action is "Program" or "Verify")) return false;
        bool succeeded = false;
        ProgrammerConnection session = _programmers.Current!;
        ChipCatalog catalog = _catalog!;
        ChipEntry chip = (ChipEntry)ChipList.SelectedItem;
        bool microwire = bus == "Microwire";
        try
        {
            if (SelectedChipCapacityDiffers(chip)) throw new InvalidOperationException("芯片容量与当前配置不一致。");
            long address = 0, length = chip.CapacityBytes;
            if (action is "Program" or "Verify") RequireWholeChipDocument(length);
            MicrowirePins? pins = microwire ? SelectedMicrowirePins() : null;
            SpiEepromProfile? spiProfile = microwire ? null : SpiEepromProfile.FromCatalog(catalog, chip, _spiFrequency.Hertz);
            MicrowireProfile? mwProfile = microwire ? MicrowireProfile.FromCatalog(catalog, chip) : null;
            if (action is "Program" or "Fill" && !(microwire ? mwProfile!.CanWrite : spiProfile!.CanWrite))
                throw new InvalidOperationException(chip.WriteBlockedReason);
            DocumentTab? image = Current;
            bool completed = await ExecuteAsync("EEPROM 操作中…", async token =>
            {
                IProgrammerSpiDebugger? spi = microwire ? null : RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                IProgrammerGpioTransaction? gpio = microwire ? RequireActiveDebugger<IProgrammerGpioTransaction>(session.SessionId) : null;
                IProgress<long> progress = CreateNorProgress(length, chip.Model, token);
                FrozenNorReference? frozen = null;
                try
                {
                    if (action is "Program" or "Verify")
                    {
                        if (image is null || action == "Program" && image.Editor.ReadOnlyMode) throw new InvalidOperationException("当前文档不可用于此操作。");
                        frozen = await FreezeNorReferenceAsync(image, 0, length, token);
                    }
                    if (action is "Program" or "Fill" && ShowOperationMessage($"芯片：{chip.Model}\n编程器：{session.Device.DisplayName}\n范围：0x{address:X} +0x{length:X}\n镜像 SHA-256：{frozen?.Sha256 ?? "FF"}\n{(microwire ? $"GPIO：CS={pins!.ChipSelect} / SK={pins.Clock} / DI={pins.DataIn} / DO={pins.DataOut}；x16，高字节在前\n" : "")}\n确认{(action == "Program" ? "写入并校验" : "清空 FF 并校验")}？",
                            "确认 EEPROM 修改", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    BusyProgress.IsIndeterminate = false; BusyProgress.Maximum = length; BusyProgress.Value = 0;
                    long completed;
                    if (action == "Read")
                    {
                        await ReadIntoNewDocumentAsync(session.SessionId, length, destination => microwire
                            ? MicrowireProgrammer.ReadAsync(mwProfile!, pins!, address, length, destination, gpio!, progress, token)
                            : SpiEepromProgrammer.ReadAsync(spiProfile!, address, length, destination, spi!, progress, token), token);
                        completed = length;
                    }
                    else if (action == "Program") completed = microwire
                        ? await MicrowireProgrammer.ProgramAsync(mwProfile!, pins!, address, frozen!.Stream, 0, length, gpio!, progress, token)
                        : await SpiEepromProgrammer.ProgramAsync(spiProfile!, address, frozen!.Stream, 0, length, spi!, progress, token);
                    else if (action == "Verify") completed = microwire
                        ? await MicrowireProgrammer.VerifyAsync(mwProfile!, pins!, address, length, frozen!.Stream, 0, gpio!, progress, token)
                        : await SpiEepromProgrammer.VerifyAsync(spiProfile!, address, length, frozen!.Stream, 0, spi!, progress, token);
                    else if (action == "Blank") completed = microwire
                        ? await MicrowireProgrammer.BlankCheckAsync(mwProfile!, pins!, address, length, gpio!, progress, token)
                        : await SpiEepromProgrammer.BlankCheckAsync(spiProfile!, address, length, spi!, progress, token);
                    else completed = microwire
                        ? await MicrowireProgrammer.FillFFAsync(mwProfile!, pins!, address, length, gpio!, progress, token)
                        : await SpiEepromProgrammer.FillFFAsync(spiProfile!, address, length, spi!, progress, token);
                    if (microwire) _ = RequireActiveDebugger<IProgrammerGpioTransaction>(session.SessionId);
                    else _ = RequireActiveDebugger<IProgrammerSpiDebugger>(session.SessionId);
                    string label = action switch { "Read" => "读取", "Program" => "写入并校验", "Verify" => "校验", "Blank" => "查空", _ => "清空 FF 并校验" };
                    Log($"{chip.Model} {label}完成：地址 0x{address:X}，{completed:N0} 字节。");
                    succeeded = true;
                }
                finally { frozen?.Dispose(); BusyProgress.IsIndeterminate = true; BusyProgress.Value = 0; }
            });
            return completed && succeeded;
        }
        catch (Exception error) { Log("EEPROM 未执行：" + error.Message); ShowOperationMessage(error.Message, "EEPROM 未完成", MessageBoxButton.OK, MessageBoxImage.Warning); }
        return false;
    }
}
