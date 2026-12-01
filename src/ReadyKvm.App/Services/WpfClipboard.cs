using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ReadyKvm.Core.Clipboard;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.App.Services;

/// <summary>Clipboard access on the WPF UI thread, with change notifications via AddClipboardFormatListener.</summary>
internal sealed class WpfClipboard : IClipboardPlatform, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private HwndSource? _source;

    public WpfClipboard(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public event Action? Changed;

    /// <summary>Creates a hidden message-only window that receives WM_CLIPBOARDUPDATE. Call on the UI thread.</summary>
    public void Attach()
    {
        var parameters = new HwndSourceParameters("ReadyKvmClipboardListener")
        {
            ParentWindow = NativeMethods.HWND_MESSAGE,
            WindowStyle = 0,
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
        if (!NativeMethods.AddClipboardFormatListener(_source.Handle))
        {
            Log.Error($"Could not listen for clipboard changes (error {Marshal.GetLastWin32Error()})");
        }
    }

    public void Dispose()
    {
        if (_source is not null)
        {
            NativeMethods.RemoveClipboardFormatListener(_source.Handle);
            _source.Dispose();
        }
    }

    public Task<ClipboardContent?> ReadAsync() => _dispatcher.InvokeAsync(() => Retry(Read)).Task;

    public Task WriteAsync(ClipboardContent content) => _dispatcher.InvokeAsync(() => Retry(() =>
    {
        Write(content);
        return true;
    })).Task;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE)
        {
            Changed?.Invoke();
        }

        return IntPtr.Zero;
    }

    private static ClipboardContent? Read()
    {
        var data = Clipboard.GetDataObject();
        if (data is null)
        {
            return null;
        }

        if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            return new ClipboardContent(null, null, null, null, files);
        }

        var text = data.GetDataPresent(DataFormats.UnicodeText) ? data.GetData(DataFormats.UnicodeText) as string : null;
        var rtf = data.GetDataPresent(DataFormats.Rtf) ? data.GetData(DataFormats.Rtf) as string : null;
        var html = data.GetDataPresent(DataFormats.Html) ? data.GetData(DataFormats.Html) as string : null;

        // Images are shared only when there is no text (Office copies a picture of the cells alongside the text).
        byte[]? png = null;
        if (text is null)
        {
            if (data.GetDataPresent("PNG") && data.GetData("PNG") is MemoryStream stream)
            {
                png = stream.ToArray();
            }
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                png = ms.ToArray();
            }
        }

        return new ClipboardContent(text, rtf, html, png, null);
    }

    private static void Write(ClipboardContent content)
    {
        var data = new DataObject();
        if (content.HasFiles)
        {
            var list = new StringCollection();
            list.AddRange(content.Files!.ToArray());
            data.SetFileDropList(list);
        }

        if (content.Text is not null)
        {
            data.SetData(DataFormats.UnicodeText, content.Text);
        }

        if (content.Rtf is not null)
        {
            data.SetData(DataFormats.Rtf, content.Rtf);
        }

        if (content.Html is not null)
        {
            data.SetData(DataFormats.Html, content.Html);
        }

        if (content.Png is not null)
        {
            var decoder = BitmapDecoder.Create(new MemoryStream(content.Png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            data.SetImage(decoder.Frames[0]);
            data.SetData("PNG", new MemoryStream(content.Png));
        }

        Clipboard.SetDataObject(data, copy: true);
    }

    /// <summary>The clipboard is a shared resource that other apps briefly lock; retry a few times.</summary>
    private static T Retry<T>(Func<T> action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when ((ex is COMException or ExternalException) && attempt < 6)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }
}
