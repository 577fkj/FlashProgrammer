using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlashProgrammer.Core.Documents;
using WpfHexaEditor;
using WpfHexaEditor.Core;

namespace FlashProgrammer.App;

internal sealed class HexOverview : FrameworkElement, IDisposable
{
    private readonly HexEditor editor;
    private readonly BufferDocument document;
    private readonly ScrollBar scroll;
    private BitmapSource? image;
    private long imageLength = -1;
    private double grabOffset;
    private bool disposed;
    private bool navigating;

    public HexOverview(HexEditor editor, BufferDocument document)
    {
        this.editor = editor;
        this.document = document;
        scroll = (ScrollBar)editor.FindName("VerticalScrollBar");
        Width = 96;
        Margin = new Thickness(6, 0, 0, 0);
        ClipToBounds = true;
        Focusable = true;
        Cursor = Cursors.Hand;
        AutomationProperties.SetName(this, "文档全局预览");
        scroll.ValueChanged += (_, _) => InvalidateVisual();
        editor.SizeChanged += (_, _) => Refresh();
        editor.PreviewGotKeyboardFocus += (_, e) =>
        {
            if (IsMouseCaptured || navigating) e.Handled = true;
        };
        SizeChanged += (_, _) => Refresh();
    }

    public void Refresh()
    {
        if (disposed) return;
        // The control recalculates its scroll range through this setter after layout or stream growth.
        editor.ScrollLargeChange = editor.ScrollLargeChange;
        image = null;
        InvalidateVisual();
    }

    private Rect Viewport
    {
        get
        {
            double lines = Math.Max(1, Math.Ceiling((double)document.Length / editor.BytePerLine));
            var grid = (Grid)editor.FindName("BaseGrid");
            double visible = Math.Max(1, Math.Floor(grid.RowDefinitions[1].ActualHeight / (editor.LineHeight * editor.ZoomScale)));
            double height = Math.Min(ActualHeight, Math.Max(14, ActualHeight * visible / lines));
            double top = scroll.Maximum > 0 ? scroll.Value / scroll.Maximum * (ActualHeight - height) : 0;
            return new Rect(0, top, ActualWidth, height);
        }
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (disposed || ActualWidth <= 0 || ActualHeight <= 0) return;
        drawing.DrawRectangle(editor.Background, null, new Rect(RenderSize));
        if (document.Length == 0) return;
        if (image is null || imageLength != document.Length) BuildImage();
        double previewHeight = Math.Min(ActualHeight, Math.Ceiling((double)document.Length / editor.BytePerLine) * 4);
        drawing.DrawImage(image, new Rect(3, 0, Math.Max(0, ActualWidth - 6), previewHeight));
        var fill = editor.SelectionFirstColor.Clone();
        fill.Opacity = IsMouseOver || IsMouseCaptured ? 0.38 : 0.22;
        drawing.DrawRectangle(fill, new Pen(editor.ForegroundOffSetHeaderColor, 1), Viewport);
    }

    private void BuildImage()
    {
        int columns = editor.BytePerLine;
        byte[] bytes = new byte[columns];
        long lines = (document.Length + columns - 1) / columns;
        int rows = (int)Math.Min(lines, Math.Clamp((int)Math.Ceiling(ActualHeight / 4), 1, 512));
        var modified = editor.GetByteModifieds(ByteAction.Modified);
        var visual = new DrawingVisual();
        using (DrawingContext drawing = visual.RenderOpen())
        {
            for (int row = 0; row < rows; row++)
            {
                // shortcut: sample rows to bound preview work; aggregate blocks when every byte must affect the preview.
                long position = (rows == 1 ? 0 : (long)(row * (double)(lines - 1) / (rows - 1))) * columns;
                int read = RandomAccess.Read(document.WorkingStream.SafeFileHandle, bytes, position);
                for (int column = 0; column < read; column++)
                    if (modified.TryGetValue(position + column, out var edit) && edit.Byte is byte changed)
                        bytes[column] = changed;
                string text = string.Join(" ", bytes.Take(read).Select(value => value.ToString("X2")));
                var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface("Consolas"), 3, editor.ForegroundSecondColor, 1);
                drawing.DrawText(formatted, new Point(0, row * 4));
            }
        }
        var bitmap = new RenderTargetBitmap(90, rows * 4, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        image = bitmap;
        image.Freeze();
        imageLength = document.Length;
    }

    private void ScrollTo(double y)
    {
        double travel = ActualHeight - Viewport.Height;
        if (travel > 0)
            NavigateTo(Math.Round(Math.Clamp((y - grabOffset) / travel, 0, 1) * scroll.Maximum));
    }

    private void NavigateTo(double value)
    {
        if (Viewport.Height >= ActualHeight) return;
        navigating = true;
        try { scroll.Value = value; }
        finally { navigating = false; }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Point point = e.GetPosition(this);
        Rect viewport = Viewport;
        grabOffset = viewport.Contains(point) ? point.Y - viewport.Top : viewport.Height / 2;
        Focus();
        if (CaptureMouse()) ScrollTo(point.Y);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) ScrollTo(e.GetPosition(this).Y);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        NavigateTo(scroll.Value - e.Delta / 120d * 3);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.Up: NavigateTo(scroll.Value - 1); break;
            case Key.Down: NavigateTo(scroll.Value + 1); break;
            case Key.PageUp: NavigateTo(scroll.Value - scroll.LargeChange); break;
            case Key.PageDown: NavigateTo(scroll.Value + scroll.LargeChange); break;
            case Key.Home: NavigateTo(0); break;
            case Key.End: NavigateTo(scroll.Maximum); break;
            default: return;
        }
        e.Handled = true;
    }

    public void Dispose()
    {
        disposed = true;
        image = null;
    }
}
