using System.IO;
using System.Text.Json;
using System.Windows;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private readonly string? _settingsPath;
    private WindowState _lastWindowState = WindowState.Normal;

    private void RestoreSettings()
    {
        if (_settingsPath is null) return;
        AppSettings settings;
        try { settings = AppSettings.Load(_settingsPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"配置读取失败：{error.Message}", updateStatus: false);
            return;
        }

        if (double.IsFinite(settings.WindowWidth) && settings.WindowWidth >= MinWidth)
            Width = Math.Min(settings.WindowWidth, Math.Max(MinWidth, SystemParameters.VirtualScreenWidth));
        if (double.IsFinite(settings.WindowHeight) && settings.WindowHeight >= MinHeight)
            Height = Math.Min(settings.WindowHeight, Math.Max(MinHeight, SystemParameters.VirtualScreenHeight));
        if (double.IsFinite(settings.ChipPaneWidth) && settings.ChipPaneWidth >= 220)
            _programmerPaneWidth = new GridLength(Math.Min(settings.ChipPaneWidth, Math.Max(220, Width - 440)));
        WorkArea.ColumnDefinitions[0].Width = _programmerPaneWidth;
        if (settings.LogPaneFraction is > 0 and < 1)
        {
            WorkAreaRow.Height = new GridLength(1 - settings.LogPaneFraction.Value, GridUnitType.Star);
            LogPaneRow.Height = new GridLength(settings.LogPaneFraction.Value, GridUnitType.Star);
        }
        if (settings.I2cHertz > 0) _i2cFrequency = _i2cFrequency with { Hertz = settings.I2cHertz };
        if (settings.SpiHertz > 0) _spiFrequency = _spiFrequency with { Hertz = settings.SpiHertz };
        if (settings.JtagClock >= 0 && settings.JtagClock < JtagClockList.Items.Count)
            JtagClockList.SelectedIndex = settings.JtagClock;
        if (settings.Theme == "Light") LightThemeOption.IsChecked = true;
        else if (settings.Theme == "Dark") DarkThemeOption.IsChecked = true;
        if (settings.IconTheme == "Default") DefaultIconsOption.IsChecked = true;
        if ((settings.Detection & ~(DetectionOptions.I2cPassive | DetectionOptions.I2cActive |
            DetectionOptions.MicrowirePassive | DetectionOptions.MicrowireActive | DetectionOptions.EepromPassive |
            DetectionOptions.EepromActive | DetectionOptions.Mcu | DetectionOptions.Avr | DetectionOptions.Kb90)) == 0)
            _detectionOptions = settings.Detection;
        NorFlowUnlockItem.IsChecked = settings.ProgramFlowUnlock;
        NorFlowEraseItem.IsChecked = settings.ProgramFlowErase;
        NorFlowBlankItem.IsChecked = settings.ProgramFlowBlank;
        NorFlowWriteItem.IsChecked = settings.ProgramFlowWrite;
        NorFlowVerifyItem.IsChecked = settings.ProgramFlowVerify;
        NorFlowProtectItem.IsChecked = settings.ProgramFlowProtect;
        if (settings.Maximized) WindowState = WindowState.Maximized;
    }

    private void SaveSettings()
    {
        if (_settingsPath is null || !IsLoaded) return;
        Rect bounds = RestoreBounds;
        var settings = new AppSettings
        {
            WindowWidth = bounds.Width,
            WindowHeight = bounds.Height,
            Maximized = _lastWindowState == WindowState.Maximized,
            ChipPaneWidth = WorkArea.ColumnDefinitions[0].ActualWidth > 0
                ? WorkArea.ColumnDefinitions[0].ActualWidth : _programmerPaneWidth.Value,
            LogPaneFraction = LogPaneRow.ActualHeight / (WorkAreaRow.ActualHeight + LogPaneRow.ActualHeight),
            I2cHertz = _i2cFrequency.Hertz,
            SpiHertz = _spiFrequency.Hertz,
            JtagClock = JtagClockList.SelectedIndex,
            Theme = DarkThemeOption.IsChecked == true ? "Dark" : LightThemeOption.IsChecked == true ? "Light" : "Auto",
            IconTheme = DefaultIconsOption.IsChecked == true ? "Default" : "Color",
            Detection = _detectionOptions,
            ProgramFlowUnlock = NorFlowUnlockItem.IsChecked,
            ProgramFlowErase = _nandFlowSelection?.Erase ?? NorFlowEraseItem.IsChecked,
            ProgramFlowBlank = _nandFlowSelection?.Blank ?? NorFlowBlankItem.IsChecked,
            ProgramFlowWrite = NorFlowWriteItem.IsChecked,
            ProgramFlowVerify = _nandFlowSelection?.Verify ?? NorFlowVerifyItem.IsChecked,
            ProgramFlowProtect = NorFlowProtectItem.IsChecked
        };
        try { settings.Save(_settingsPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowOperationMessage($"配置保存失败：{error.Message}", "保存配置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
