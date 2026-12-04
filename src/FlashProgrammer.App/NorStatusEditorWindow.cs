using System.Windows;
using System.Windows.Controls;
using System.Globalization;
using System.Numerics;
using System.Windows.Automation;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Chips;

namespace FlashProgrammer.App;

/// <summary>Descriptor-driven status editor. Only profile-declared editable masks can be changed.</summary>
internal sealed class NorStatusEditorWindow : Window
{
    private readonly NorStatusProfile _profile;
    private readonly string _model;
    private readonly Func<bool, CancellationToken, Task<NorStatusSnapshot>> _read;
    private readonly Func<NorStatusSnapshot, NorStatusSnapshot, bool, CancellationToken, Task<NorStatusSnapshot>> _write;
    private readonly Action<string> _log;
    private readonly Func<string, bool> _confirm;
    private readonly Action<string> _warn;
    private readonly Button _readButton = new Wpf.Ui.Controls.Button() { Content = "读 SREG", MinWidth = 92, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _writeButton = new Wpf.Ui.Controls.Button() { Content = "写 SREG", MinWidth = 92, IsEnabled = false };
    private readonly Button _cancelButton = new Wpf.Ui.Controls.Button() { Content = "取消", MinWidth = 72, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Dictionary<int, TextBox> _registerHex = [];
    private readonly Dictionary<(int Register, byte Mask), (string Name, RadioButton Zero, RadioButton One)> _fieldBits = [];
    private NorStatusSnapshot? _expected;
    private CancellationTokenSource? _operation;
    private bool _updatingControls;

    internal Button WriteButtonForTest => _writeButton;
    internal Button ReadButtonForTest => _readButton;
    internal Task ReadForTestAsync() => ReadAsync();
    internal Task WriteForTestAsync() => WriteAsync();
    internal Button CancelButtonForTest => _cancelButton;
    internal void CancelForTest() => _cancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    internal bool ReadButtonForTestEnabled => _readButton.IsEnabled;
    internal TextBox RegisterHexForTest(int index) => _registerHex[index];
    internal IReadOnlyDictionary<int, TextBox> RegisterHexInputsForTest => _registerHex;
    internal bool HasDisabledFieldForTest(int register, string name) => _fieldBits
        .Any(pair => pair.Key.Register == register && pair.Value.Name == name &&
            !pair.Value.Zero.IsEnabled && !pair.Value.One.IsEnabled);
    internal IReadOnlyList<string> BitNamesForTest(int register) => _fieldBits
        .Where(pair => pair.Key.Register == register).Select(pair => pair.Value.Name).ToArray();
    internal (RadioButton Zero, RadioButton One) BitOptionsForTest(int register, byte mask)
        => (_fieldBits[(register, mask)].Zero, _fieldBits[(register, mask)].One);
    internal byte FieldValueForTest(int register, byte mask) => FieldValue(register, mask);
    private byte FieldValue(int register, byte mask) => _fieldBits
        .Where(pair => pair.Key.Register == register && (pair.Key.Mask & mask) != 0)
        .Aggregate((byte)0, (value, pair) => pair.Value.One.IsChecked == true ? (byte)(value | pair.Key.Mask) : value);
    internal string RegisterTextForTest(int index) => _registerHex[index].Text;
    internal bool ReadOnlyFieldsDisabledForTest => _profile.Registers.All(register => _fieldBits
        .Where(pair => pair.Key.Register == register.Index && ((register.ReadOnlyMask | register.OneTimeMask) & pair.Key.Mask) != 0)
        .All(pair => !pair.Value.Zero.IsEnabled && !pair.Value.One.IsEnabled));
    internal void SetFieldValueForTest(int register, byte mask, byte value)
    {
        foreach (var pair in _fieldBits.Where(pair => pair.Key.Register == register && (pair.Key.Mask & mask) != 0))
            ((value & pair.Key.Mask) != 0 ? pair.Value.One : pair.Value.Zero).IsChecked = true;
    }

    public NorStatusEditorWindow(NorStatusProfile profile, string model,
        Func<bool, CancellationToken, Task<NorStatusSnapshot>> read,
        Func<NorStatusSnapshot, NorStatusSnapshot, bool, CancellationToken, Task<NorStatusSnapshot>> write,
        Action<string> log, Func<string, bool> confirm, Action<string>? warn = null)
    {
        _profile = profile; _model = model; _read = read; _write = write; _log = log; _confirm = confirm; _warn = warn ?? (_ => { });
        Title = $"SREG · {model}"; Width = Math.Max(460, profile.Registers.Count * 260 + 32); Height = 500;
        MinWidth = Math.Max(460, profile.Registers.Count * 240 + 32); MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ResizeMode = ResizeMode.CanResize;
        SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        _readButton.Click += async (_, _) => await ReadAsync();
        _writeButton.Click += async (_, _) => await WriteAsync();
        _cancelButton.Click += (_, _) => { if (_operation is { } operation) operation.Cancel(); else Close(); };
        Closing += (_, _) => _operation?.Cancel();

        var root = new DockPanel { Margin = new Thickness(16) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(_cancelButton); actions.Children.Add(_readButton); actions.Children.Add(_writeButton); DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var registers = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, VerticalAlignment = VerticalAlignment.Top };
        foreach (NorStatusRegisterDescriptor descriptor in profile.Registers)
        {
            var panel = new StackPanel();
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var hex = new Wpf.Ui.Controls.TextBox { Width = 72, MinWidth = 0, MaxLength = 2, CharacterCasing = CharacterCasing.Upper,
                ToolTip = $"{descriptor.Name} HEX", Text = "00" };
            hex.TextChanged += (_, _) => RegisterHexChanged(descriptor);
            AutomationProperties.SetName(hex, $"{descriptor.Name} HEX");
            _registerHex[descriptor.Index] = hex;
            DockPanel.SetDock(hex, Dock.Right); header.Children.Add(hex);
            header.Children.Add(new TextBlock { Text = descriptor.Name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(header);
            for (int bit = 7; bit >= 0; bit--)
            {
                byte mask = (byte)(1 << bit);
                NorStatusFieldDescriptor? field = descriptor.Fields.FirstOrDefault(item => (item.Mask & mask) != 0);
                string name = field is null ? $"RO[{bit}]" : BitName(field, bit);
                bool editable = field?.Editable == true && (descriptor.EditableMask & mask) != 0;
                var options = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var choices = new StackPanel { Orientation = Orientation.Horizontal };
                string group = $"sreg-{Guid.NewGuid():N}";
                var zero = new RadioButton { Content = "0", GroupName = group, MinWidth = 0, Width = 38, Padding = new Thickness(0), IsEnabled = editable, IsChecked = true };
                var one = new RadioButton { Content = "1", GroupName = group, MinWidth = 0, Width = 38, Padding = new Thickness(0), IsEnabled = editable, Margin = new Thickness(6, 0, 0, 0) };
                AutomationProperties.SetName(zero, $"{descriptor.Name} {name} 0");
                AutomationProperties.SetName(one, $"{descriptor.Name} {name} 1");
                zero.Checked += (_, _) => FieldBitsChanged(descriptor.Index);
                one.Checked += (_, _) => FieldBitsChanged(descriptor.Index);
                _fieldBits[(descriptor.Index, mask)] = (name, zero, one);
                choices.Children.Add(zero); choices.Children.Add(one);
                DockPanel.SetDock(choices, Dock.Right); options.Children.Add(choices);
                options.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
                panel.Children.Add(options);
            }
            var groupPanel = new Border { Child = panel, Padding = new Thickness(12), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, registers.Children.Count < profile.Registers.Count - 1 ? 12 : 0, 12) };
            groupPanel.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
            registers.Children.Add(groupPanel);
        }
        scroll.Content = registers; root.Children.Add(scroll); Content = root;
    }

    private static string BitName(NorStatusFieldDescriptor field, int bit)
    {
        if ((field.Mask & (field.Mask - 1)) == 0) return field.Name;
        int open = field.Name.IndexOf('['), colon = field.Name.IndexOf(':'), close = field.Name.IndexOf(']');
        int first = int.Parse(field.Name.AsSpan(colon + 1, close - colon - 1), CultureInfo.InvariantCulture);
        int index = first + BitOperations.PopCount((uint)(field.Mask & ((1 << bit) - 1)));
        return field.Name[..open] + index.ToString(CultureInfo.InvariantCulture) + field.Name[(close + 1)..];
    }

    private void ApplyBits(int register, byte value)
    {
        foreach (var pair in _fieldBits.Where(pair => pair.Key.Register == register))
            ((value & pair.Key.Mask) != 0 ? pair.Value.One : pair.Value.Zero).IsChecked = true;
    }

    private async Task ReadAsync()
    {
        if (_operation is not null) return;
        _expected = null; _writeButton.IsEnabled = false; _readButton.IsEnabled = false;
        _operation = new CancellationTokenSource(); _cancelButton.IsEnabled = true;
        try
        {
            NorStatusSnapshot snapshot = await _read(true, _operation.Token);
            _operation.Token.ThrowIfCancellationRequested();
            _expected = snapshot; Apply(snapshot); RefreshWriteEnabled();
            _log($"NOR SREG {_model}：{FormatSnapshot(snapshot)}");
        }
        catch (OperationCanceledException) { _log($"NOR SREG {_model}：读取已取消。"); }
        catch (Exception error) { _log($"NOR SREG {_model}：读取失败：{error.Message}"); }
        finally { _operation.Dispose(); _operation = null; _readButton.IsEnabled = true; RefreshWriteEnabled(); }
    }

    private async Task WriteAsync()
    {
        if (_expected is not { } expected) return;
        if (_operation is not null) return;
        if (!TryBuildDesired(expected, out NorStatusSnapshot desired)) { _writeButton.IsEnabled = false; return; }
        string proposed = string.Join("\n", _profile.Registers.Select(register =>
        {
            byte value = Get(desired, register.Index);
            return $"{register.Name}={Convert.ToString(value, 2).PadLeft(8, '0')} ({value:X2})";
        }));
        if (_profile.IsForbiddenWrite(desired))
        {
            _warn($"芯片：{_model}\n拟写入：\n{proposed}\n此组合会锁定状态寄存器，包含永久锁定状态；已禁止写入。");
            _log($"NOR SREG {_model}：拒绝协议禁止的锁定组合。");
            return;
        }
        string writeKind = _profile.EditorProtocol.VolatileWrite ? "易失" : "非易失";
        if (!_confirm($"芯片：{_model}\n拟写入：\n{proposed}\n{writeKind} WRSR 写入；确认？")) return;
        _writeButton.IsEnabled = false; _readButton.IsEnabled = false; _operation = new CancellationTokenSource(); _cancelButton.IsEnabled = true;
        try
        {
            NorStatusSnapshot after = await _write(expected, desired, true, _operation.Token);
            _operation.Token.ThrowIfCancellationRequested();
            _expected = after; Apply(after); RefreshWriteEnabled();
            _log($"NOR SREG {_model}：写入并验证：{FormatSnapshot(after)}");
        }
        catch (OperationCanceledException) { _expected = null; _writeButton.IsEnabled = false; _log($"NOR SREG {_model}：写入已取消。"); }
        catch (Exception error) { _expected = null; _writeButton.IsEnabled = false; _log($"NOR SREG {_model}：写入失败；需重新读取：{error.Message}"); }
        finally { _operation.Dispose(); _operation = null; _readButton.IsEnabled = true; RefreshWriteEnabled(); }
    }

    private void Apply(NorStatusSnapshot snapshot)
    {
        _updatingControls = true;
        try
        {
        foreach (NorStatusRegisterDescriptor descriptor in _profile.Registers)
        {
            byte value = Get(snapshot, descriptor.Index);
            _registerHex[descriptor.Index].Text = value.ToString("X2");
            ApplyBits(descriptor.Index, value);
        }
        }
        finally { _updatingControls = false; }
    }

    private bool TryBuildDesired(NorStatusSnapshot expected, out NorStatusSnapshot desired)
    {
        byte sr1 = expected.Sr1, sr2 = expected.Sr2, sr3 = expected.Sr3;
        foreach (NorStatusRegisterDescriptor descriptor in _profile.Registers)
        {
            if (!TryGetRegisterValue(descriptor, expected, out byte value)) { desired = expected; return false; }
            if (descriptor.Index == 0) sr1 = value;
            else if (descriptor.Index == 1) sr2 = value;
            else if (descriptor.Index == 2) sr3 = value;
        }
        desired = new(sr1, sr2, sr3);
        return true;
    }

    private bool TryGetRegisterValue(NorStatusRegisterDescriptor descriptor, NorStatusSnapshot expected, out byte value)
    {
        value = 0;
        string text = _registerHex[descriptor.Index].Text;
        if (text.Length != 2 || !byte.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)) return false;
        byte original = Get(expected, descriptor.Index);
        byte immutableMask = (byte)~descriptor.EditableMask;
        return ((value ^ original) & immutableMask) == 0;
    }

    private void RegisterHexChanged(NorStatusRegisterDescriptor descriptor)
    {
        if (_updatingControls) return;
        _updatingControls = true;
        try
        {
            string text = _registerHex[descriptor.Index].Text;
            if (text.Length == 2 && byte.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte value))
                ApplyBits(descriptor.Index, value);
        }
        finally { _updatingControls = false; }
        RefreshWriteEnabled();
    }

    private void FieldBitsChanged(int registerIndex)
    {
        if (_updatingControls) return;
        byte value = FieldValue(registerIndex, 0xFF);
        _updatingControls = true;
        _registerHex[registerIndex].Text = value.ToString("X2");
        _updatingControls = false;
        RefreshWriteEnabled();
    }

    private void RefreshWriteEnabled()
    {
        _writeButton.IsEnabled = _operation is null && _expected is { } expected &&
            _profile.Registers.All(descriptor => TryGetRegisterValue(descriptor, expected, out _));
    }

    private string FormatSnapshot(NorStatusSnapshot snapshot) => string.Join(" ", _profile.Registers.Select(register =>
        $"{register.Name}={Convert.ToString(Get(snapshot, register.Index), 2).PadLeft(8, '0')} ({Get(snapshot, register.Index):X2})"));

    private static byte Get(NorStatusSnapshot snapshot, int index) => index switch { 0 => snapshot.Sr1, 1 => snapshot.Sr2, 2 => snapshot.Sr3, _ => 0 };
}
