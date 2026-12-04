using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using FlashProgrammer.App;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Documents;
using WpfHexaEditor;

internal static class HexEditorChecks
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static int checks;

    public static int Run(string root, string output, ChipCatalog catalog)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XElement dictionary = XDocument.Load(Path.Combine(root, "src/FlashProgrammer.App/App.xaml"))
            .Descendants(ns + "ResourceDictionary").First();
        dictionary.SetAttributeValue(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml");
        dictionary.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        app.Resources = (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
        var window = new MainWindow(hardwareEnabled: false) { ShowActivated = false };
        Set(window, "_catalog", catalog);
        Set(window, "_catalogWriteTimeUtc", File.GetLastWriteTimeUtc(Path.Combine(AppContext.BaseDirectory, "chips.json")));
        window.Loaded += async (_, _) =>
        {
            int exit = 0;
            try
            {
                ((DispatcherTimer)Get(window, "_catalogTimer")!).Stop();
                byte[] bytes = new byte[32768];
                Array.Fill(bytes, (byte)0xF0);
                byte[] pattern = [0xDE, 0xAD, 0xBE, 0xEF];
                foreach (int position in new[] { 16, 64, 255, 16384 }) pattern.CopyTo(bytes, position);
                new byte[] { 0xDE, 0xAD, 0x77, 0xEF }.CopyTo(bytes, 100);
                new byte[] { 0xA1, 0xA1, 0xA1 }.CopyTo(bytes, 120);
                string source = Path.Combine(output, "hex-editor.bin");
                File.WriteAllBytes(source, bytes);
                var tab = (DocumentTab)Call(window, "Attach", await BufferDocument.OpenAsync(source), false)!;
                await Idle(window);
                var scroll = (ScrollBar)tab.Editor.FindName("VerticalScrollBar");
                FrameworkElement overview = tab.View.Children.OfType<FrameworkElement>().Single(v => v != tab.Editor);
                Check(tab.Editor.ZoomScale == 1.5 && !tab.Editor.AllowAutoHighLightSelectionByte, "150% default and explicit selection highlighting");
                Check(overview.IsVisible && overview.ActualWidth == 96 && overview.ActualHeight == tab.Editor.ActualHeight &&
                    overview.TranslatePoint(new Point(), tab.View).X >= tab.Editor.ActualWidth, "overview occupies the editor's right side");

                DependencyObject cell = Cells(tab).First(c => Position(c) == 16);
                Call(tab.Editor, "Control_Click", cell, EventArgs.Empty);
                await Idle(window);
                Check(tab.Editor.SelectionLength == 1 && Cells(tab).All(c => !IsHighlighted(c)), "click does not highlight matching bytes");
                tab.Editor.SetPosition(16, 4);
                await Idle(window);
                Check(Highlighted(tab, 64) && Highlighted(tab, 255) && !Highlighted(tab, 100), "complete selected sequence and line-boundary matches");
                tab.Editor.SelectionStart = 19;
                tab.Editor.SelectionStop = 16;
                await Idle(window);
                Check(Highlighted(tab, 64), "reverse selection matches the same sequence");
                tab.Editor.SetPosition(120, 2);
                await Idle(window);
                Check(Highlighted(tab, 122), "overlapping matches");
                tab.Editor.SetPosition(16, 4);
                await Idle(window);
                scroll.Value = 16384 / tab.Editor.BytePerLine;
                await Idle(window);
                Check(Highlighted(tab, 16384), "scrolling refreshes visible matches");
                scroll.Value = 0;
                await Idle(window);
                tab.Editor.ModifyByte(0x55, 64);
                tab.MarkDirty();
                await Idle(window);
                Check(!Highlighted(tab, 64), "unsaved edits participate in matching");
                tab.Editor.Undo();
                tab.Editor.SetPosition(16, 4);
                await Idle(window);
                Check(Highlighted(tab, 64), "undo restores matching");
                tab.Editor.Redo();
                tab.Editor.SetPosition(16, 4);
                await Idle(window);
                Check(!Highlighted(tab, 64), "redo refreshes matching");

                tab.Editor.SetPosition(16, 4);
                await Idle(window);
                overview.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.MouseDownEvent });
                Check(overview.IsKeyboardFocused && overview.IsMouseCaptured, "overview mouse press starts dragging");
                Set(overview, "grabOffset", 0d);
                Call(overview, "ScrollTo", overview.ActualHeight);
                await Idle(window);
                Check(scroll.Value == scroll.Maximum && overview.IsMouseCaptured, "drag reaches the document end and retains capture");
                Check(Cells(tab).Any(c => Position(c) == bytes.Length - 1), "overview end navigation displays the last byte");
                Call(overview, "ScrollTo", -100d);
                await Idle(window);
                Check(scroll.Value == 0 && overview.IsMouseCaptured, "drag reaches the document start and retains capture");
                overview.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.MouseUpEvent });
                Check(!overview.IsMouseCaptured, "overview mouse release ends dragging");
                Check(tab.Editor.SelectionStart == 16 && tab.Editor.SelectionLength == 4, "overview navigation preserves selection");
                scroll.Value = scroll.Maximum / 2;
                await Idle(window);
                Rect viewport = (Rect)overview.GetType().GetProperty("Viewport", Private)!.GetValue(overview)!;
                Check(viewport.Top > 0 && viewport.Bottom < overview.ActualHeight, "viewport tracks ordinary editor scrolling");
                overview.Focus();
                overview.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.End)
                    { RoutedEvent = Keyboard.KeyDownEvent });
                Check(scroll.Value == scroll.Maximum && overview.IsKeyboardFocused, "keyboard navigation retains overview focus");
                overview.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = Mouse.MouseWheelEvent });
                Check(scroll.Value < scroll.Maximum, "overview mouse wheel scrolls the editor");
                scroll.Value = 0;
                await Idle(window);
                tab.ApplyTheme(false);
                await Idle(window);
                Capture(window, Path.Combine(output, "hex-editor-light.png"));
                tab.ApplyTheme(true);
                await Idle(window);
                Check(Get(overview, "image") is BitmapSource, "themed preview contains rendered hexadecimal data");
                Capture(window, Path.Combine(output, "hex-editor-dark.png"));

                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                await Idle(window);
                Check(overview.ActualWidth == 96 && overview.ActualHeight > 0 && tab.Editor.ActualWidth > 400,
                    "editor and preview fit minimum window dimensions");
                await (Task)Call(window, "CheckPaneResizingAsync", output)!;
                Check(true, "existing pane resizing checks");
                window.Width = 1440;
                window.Height = 940;

                var other = (DocumentTab)Call(window, "Attach", await BufferDocument.CreateAsync(1, 0xFF), false)!;
                await Idle(window);
                FrameworkElement tinyOverview = other.View.Children.OfType<FrameworkElement>().Single(v => v != other.Editor);
                Rect tinyViewport = (Rect)tinyOverview.GetType().GetProperty("Viewport", Private)!.GetValue(tinyOverview)!;
                Check(tinyViewport.Top == 0 && tinyViewport.Height == tinyOverview.ActualHeight, "single-byte document viewport covers the preview");
                Check(((BitmapSource)Get(tinyOverview, "image")!).PixelHeight == 4, "short document preview does not repeat rows");
                Call(tinyOverview, "NavigateTo", 100d);
                Check(((ScrollBar)other.Editor.FindName("VerticalScrollBar")).Value == 0, "short document navigation stays within the document");
                Find<TabControl>(window, "EditorTabs").SelectedItem = tab;
                await Idle(window);
                Check(tab.Editor.ZoomScale == 1.5 && overview.IsVisible, "document switch restores the preview");

                tab.Editor.SetPosition(16, 4);
                tab.Commit();
                string saved = Path.Combine(output, "hex-editor-saved.bin");
                await tab.Document.SaveAsync(saved);
                Check(File.ReadAllBytes(source).SequenceEqual(bytes), "source file is preserved");
                byte[] expected = (byte[])bytes.Clone();
                expected[64] = 0x55;
                Check(File.ReadAllBytes(saved).SequenceEqual(expected), "save retains only requested edits");
                byte[] longPattern = Enumerable.Range(0, 5000).Select(i => (byte)(i * 31 + i / 256)).ToArray();
                tab.Document.WorkingStream.Position = 1000;
                tab.Document.WorkingStream.Write(longPattern);
                tab.Document.WorkingStream.Position = 9000;
                tab.Document.WorkingStream.Write(longPattern);
                tab.Document.WorkingStream.Flush();
                tab.Editor.RefreshView();
                tab.Editor.SetPosition(1000, longPattern.Length);
                scroll.Value = 9000 / tab.Editor.BytePerLine;
                await Idle(window);
                Check(Highlighted(tab, 9000), "selection longer than one viewport matches in bounded chunks");
                tab.Editor.ModifyByte((byte)(longPattern[4500] ^ 0xFF), 13500);
                tab.MarkDirty();
                await Idle(window);
                Check(!Highlighted(tab, 9000), "long sequence requires an exact match beyond the prefix");
                tab.Editor.UnSelectAll();
                await Idle(window);
                Check(Cells(tab).All(c => !IsHighlighted(c)), "clearing selection clears matching highlights");

                var largeDocument = await BufferDocument.CreateAsync(1, 0);
                largeDocument.WorkingStream.SetLength(512L << 20);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var large = (DocumentTab)Call(window, "Attach", largeDocument, false)!;
                await Idle(window);
                var largeScroll = (ScrollBar)large.Editor.FindName("VerticalScrollBar");
                largeScroll.Value = largeScroll.Maximum;
                await Idle(window);
                Check(large.Editor.Length == 512L << 20 && watch.Elapsed < TimeSpan.FromSeconds(10), "512 MiB preview and navigation stay bounded");
                large.Editor.SetPosition(0, large.Document.Length);
                largeScroll.Value = largeScroll.Maximum / 2;
                await Idle(window);
                Check(large.Editor.SelectionLength == large.Document.Length, "whole-file selection preserves bounded preview navigation");
                long length = other.Document.Length;
                other.Document.WorkingStream.Position = length;
                other.Document.WorkingStream.Write(bytes);
                other.Editor.RefreshView(controlResize: true);
                other.RefreshTitle();
                Find<TabControl>(window, "EditorTabs").SelectedItem = other;
                await Idle(window);
                Check((long)Get(tinyOverview, "imageLength")! == length + bytes.Length, "growing document refreshes preview data");
                Call(tinyOverview, "NavigateTo", ((ScrollBar)other.Editor.FindName("VerticalScrollBar")).Maximum);
                await Idle(window);
                Check(Cells(other).Any(c => Position(c) == other.Document.Length - 1), "growing document navigation displays its new last byte");
                File.WriteAllText(Path.Combine(output, "hex-editor-test.txt"), $"PASS: {checks} checks\n");
            }
            catch (Exception error)
            {
                exit = 1;
                File.WriteAllText(Path.Combine(output, "hex-editor-test.txt"), error.ToString());
                Console.Error.WriteLine(error);
            }
            finally
            {
                Set(window, "_closeApproved", true);
                foreach (DocumentTab tab in window.Documents) { tab.Document.Discard(); tab.Dispose(); }
                window.Documents.Clear();
                app.Shutdown(exit);
            }
        };
        return app.Run(window);
    }

    private static IEnumerable<DependencyObject> Cells(DocumentTab tab) => Descendants<DependencyObject>(tab.Editor)
        .Where(c => c.GetType().Name == "HexByte" && Position(c) >= 0);
    private static long Position(object cell) => (long)cell.GetType().GetProperty("BytePositionInStream")!.GetValue(cell)!;
    private static bool IsHighlighted(object cell) => (bool)cell.GetType().GetProperty("IsHighLight")!.GetValue(cell)!;
    private static bool Highlighted(DocumentTab tab, long position) => Cells(tab).Any(c => Position(c) == position && IsHighlighted(c));
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T item) yield return item;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            foreach (T child in Descendants<T>(VisualTreeHelper.GetChild(parent, index))) yield return child;
    }
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        checks++;
    }
    private static T Find<T>(MainWindow window, string name) => (T)window.FindName(name);
    private static Task Idle(Window window) => window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
    private static object? Get(object target, string name) => target.GetType().GetField(name, Private)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, Private)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] values)
    {
        try { return target.GetType().GetMethod(name, Private)!.Invoke(target, values); }
        catch (TargetInvocationException error) { throw error.InnerException!; }
    }
    private static void Capture(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (DrawingContext drawing = visual.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(element), null, new Rect(element.RenderSize));
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
