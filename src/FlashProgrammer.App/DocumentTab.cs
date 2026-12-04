using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using FlashProgrammer.Core.Documents;
using CommunityToolkit.Mvvm.ComponentModel;
using WpfHexaEditor;

namespace FlashProgrammer.App;

public sealed class DocumentTab : ObservableObject, IDisposable
{
    public BufferDocument Document { get; }
    public HexEditor Editor { get; }
    public Grid View { get; }
    private readonly HexOverview overview;
    private bool highlightPending;
    private int highlightVersion;
    private bool disposed;
    public bool IsReading { get; set; }
    public bool IsPartialRead { get; set; }
    public string Title => (IsReading ? $"读取中 · {Document.Length:N0} B · " : IsPartialRead ? $"读取未完成 · {Document.Length:N0} B · " : Document.IsDirty ? "● " : "") +
        (Document.SavedPath is null ? "未命名.bin" : Path.GetFileName(Document.SavedPath));
    public string PathLabel => $"{Document.SavedPath ?? "尚未保存的缓冲区"}\n文件偏移 0 对应 HEX 地址 0x{Document.BaseAddress:X8}；BIN 不包含此地址元数据。";

    public DocumentTab(BufferDocument document)
    {
        Document = document;
        Editor = new HexEditor
        {
            AllowExtend = false, AllowDeleteByte = false, CanInsertAnywhere = false,
            AllowFileDrop = false, AllowTextDrop = false, AllowContextMenu = false,
            // Do not permit a whole-firmware clipboard allocation or an unchecked paste.
            AllowBuildinCtrlc = false, AllowBuildinCtrlv = false,
            StatusBarVisibility = System.Windows.Visibility.Collapsed,
            ZoomScale = 1.5,
            AllowAutoHighLightSelectionByte = false,
            Stream = document.WorkingStream
        };
        overview = new HexOverview(Editor, document);
        View = new Grid();
        View.ColumnDefinitions.Add(new ColumnDefinition());
        View.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        View.Children.Add(Editor);
        Grid.SetColumn(overview, 1);
        View.Children.Add(overview);
        Editor.SelectionLengthChanged += (_, _) => QueueSelectionHighlights();
        Editor.VerticalScrollBarChanged += (_, _) => QueueSelectionHighlights();
        Editor.SizeChanged += (_, _) => QueueSelectionHighlights();
        Editor.BytesModified += (_, _) => MarkDirty();
        Editor.Undone += (_, _) => MarkDirty();
        Editor.Redone += (_, _) => MarkDirty();
        Editor.FillWithByteCompleted += (_, _) => MarkDirty();
    }

    public void MarkDirty()
    {
        Document.MarkDirty();
        RefreshTitle();
    }

    public void RefreshTitle()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(PathLabel));
        overview.Refresh();
        QueueSelectionHighlights();
    }

    private void QueueSelectionHighlights()
    {
        highlightVersion++;
        if (disposed || highlightPending) return;
        highlightPending = true;
        _ = Editor.Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
        {
            highlightPending = false;
            if (!disposed) await UpdateSelectionHighlightsAsync(highlightVersion);
        });
    }

    private async Task UpdateSelectionHighlightsAsync(int version)
    {
        Editor.UnHighLightAll();
        long length = Editor.SelectionLength;
        if (length <= 1 || Editor.ActualHeight <= 0) return;
        var scroll = (ScrollBar)Editor.FindName("VerticalScrollBar");
        long first = (long)scroll.Value * Editor.BytePerLine;
        int count = (int)Math.Min(Document.Length - first,
            (Math.Ceiling(Editor.ActualHeight / (Editor.LineHeight * Editor.ZoomScale)) + 1) * Editor.BytePerLine);
        if (count <= 0) return;
        long selection = Math.Min(Editor.SelectionStart, Editor.SelectionStop);
        if (selection <= first && selection + length >= first + count) return;
        int prefixLength = (int)Math.Min(length, 4096);
        byte[] prefix = Editor.GetCopyData(selection, selection + prefixLength - 1, true);
        long lastStart = Math.Min(Document.Length - length, first + count - 1);
        // Match only the visible area, using bounded reads for large selections.
        for (long start = Math.Max(0, first - length + 1); start <= lastStart;)
        {
            int candidates = (int)Math.Min(65536, lastStart - start + 1);
            byte[] data = Editor.GetCopyData(start, start + candidates + prefixLength - 2, true);
            for (int offset = 0; offset < candidates;)
            {
                int found = data.AsSpan(offset).IndexOf(prefix);
                if (found < 0) break;
                offset += found;
                long hit = start + offset++;
                if (hit == selection) continue;
                bool matches = true;
                for (long compared = prefixLength; compared < length;)
                {
                    int size = (int)Math.Min(65536, length - compared);
                    byte[] source = Editor.GetCopyData(selection + compared, selection + compared + size - 1, true);
                    byte[] target = Editor.GetCopyData(hit + compared, hit + compared + size - 1, true);
                    matches = source.AsSpan().SequenceEqual(target);
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (disposed || version != highlightVersion) return;
                    if (!matches) break;
                    compared += size;
                }
                if (!matches) continue;
                long highlightStart = Math.Max(first, hit);
                Editor.AddHighLight(highlightStart, Math.Min(first + count, hit + length) - highlightStart, false);
                if (hit + length >= first + count)
                {
                    Editor.AddHighLight(0, 0);
                    return;
                }
            }
            start += candidates;
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (disposed || version != highlightVersion) return;
        }
        Editor.AddHighLight(0, 0);
    }

    public void ApplyTheme(bool dark)
    {
        static SolidColorBrush Color(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        Editor.Background = Color(dark ? "#202020" : "#FFFFFF");
        Editor.Foreground = Color(dark ? "#F2F2F2" : "#171717");
        Editor.ForegroundSecondColor = Color(dark ? "#A8C7FA" : "#174EA6");
        Editor.ForegroundOffSetHeaderColor = Color(dark ? "#BDBDBD" : "#626262");
        Editor.ForegroundHighLightOffSetHeaderColor = Editor.Foreground;
        Editor.ForegroundContrast = Brushes.White;
        Editor.SelectionFirstColor = Color(dark ? "#315A86" : "#356BA5");
        Editor.SelectionSecondColor = Color(dark ? "#394B60" : "#CBDDF1");
        Editor.ByteModifiedColor = Color(dark ? "#665526" : "#FFE5A0");
        Editor.MouseOverColor = Color(dark ? "#394B60" : "#DCEBFA");
        Editor.HighLightColor = Color(dark ? "#485D73" : "#D5E6F7");
        overview.Refresh();
        // 2.2.0 caches header brushes; rebuild the visual cells as well as refreshing byte data.
        Editor.RefreshView(controlResize: true);
    }

    public void Commit()
    {
        if (Editor.IsModified) Editor.SubmitChanges();
        Document.WorkingStream.Flush(true);
    }

    public void Dispose()
    {
        disposed = true;
        overview.Dispose();
        Editor.CloseProvider();
        Editor.Dispose();
        Document.Dispose();
    }
}
