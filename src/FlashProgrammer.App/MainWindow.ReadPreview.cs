using System.Diagnostics;
using System.IO;
using FlashProgrammer.Core.Documents;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private sealed class ReadPreview(MainWindow window, BufferDocument document, long requested) : IDisposable
    {
        private readonly DocumentTab? previous = window.Current;
        private readonly Stopwatch redraw = Stopwatch.StartNew();
        private DocumentTab? tab;
        private bool complete;
        private bool preservePrefix;
        public long Received { get; private set; }

        public static async Task<ReadPreview> StartAsync(MainWindow window, long length, CancellationToken token)
        {
            BufferDocument document = await BufferDocument.CreateAsync(1, 0xFF, token);
            document.WorkingStream.SetLength(0);
            document.WorkingStream.Position = 0;
            return new ReadPreview(window, document, length);
        }

        public void Append(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > requested - Received) throw new IOException("读取返回超出请求范围。");
            // HEX and writes share a FileStream; run both on the UI thread and append at an explicit offset.
            document.WorkingStream.Position = Received;
            document.WorkingStream.Write(bytes);
            Received += bytes.Length;
            document.WorkingStream.Flush();
            tab ??= window.Attach(document, reading: true);
            if (redraw.ElapsedMilliseconds < 100 && Received != requested) return;
            tab.Editor.RefreshView(controlResize: true);
            tab.RefreshTitle();
            redraw.Restart();
        }

        public void Complete()
        {
            if (Received != requested || tab is null) throw new IOException("读取未返回完整范围。");
            document.WorkingStream.Flush(true);
            tab.IsReading = false;
            tab.Editor.ReadOnlyMode = window.ReadOnlyCheck.IsChecked == true;
            tab.Editor.RefreshView(controlResize: true);
            tab.RefreshTitle();
            complete = true;
        }

        public void PreserveReceivedPrefix()
        {
            if (Received == 0 || tab is null) return;
            document.WorkingStream.Flush(true);
            tab.IsReading = false;
            tab.IsPartialRead = true;
            tab.Editor.ReadOnlyMode = true;
            tab.Editor.RefreshView(controlResize: true);
            tab.RefreshTitle();
            preservePrefix = true;
        }

        public void Dispose()
        {
            if (complete || preservePrefix) return;
            if (tab is not null) window.Documents.Remove(tab);
            window.EditorTabs.SelectedItem = previous is not null && window.Documents.Contains(previous) ? previous : null;
            document.Discard();
            if (tab is null) document.Dispose(); else tab.Dispose();
        }
    }

    private sealed class PreviewWriteStream(MainWindow window, ReadPreview preview) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => preview.Received;
        public override long Position { get => Length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count)
            => window.Dispatcher.Invoke(() => preview.Append(buffer.AsSpan(offset, count)));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
            => new(window.Dispatcher.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                preview.Append(buffer.Span);
            }).Task);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
            => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
