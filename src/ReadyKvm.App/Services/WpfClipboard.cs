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

/// <summary>
/// Clipboard access, with change notifications via AddClipboardFormatListener. It has a thread of its own: reading a big
/// picture, or waiting for another program that has the clipboard open, never holds up Ready KVM's windows or the
/// pointer.
/// </summary>
internal sealed class WpfClipboard : IClipboardPlatform, IDisposable
{
    /// <summary>
    /// Marks what Ready KVM itself puts on the clipboard. Windows reports that as a change like any other; without the
    /// mark, something that just arrived from another PC could be sent back to it.
    /// </summary>
    private const string ReceivedFormat = "ReadyKVM.Received";

    /// <summary>How password managers (and browsers, for passwords) mark a copy that other programs should leave alone.</summary>
    private static readonly string[] PrivateFormats = ["ExcludeClipboardContentFromMonitorProcessing", "Clipboard Viewer Ignore"];

    private readonly Dispatcher _dispatcher;
    private readonly Thread _thread;
    private HwndSource? _source;

    public WpfClipboard()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.UnhandledException += (_, args) =>
            {
                Log.Error("Clipboard error", args.Exception);
                args.Handled = true;
            };
            ready.SetResult(dispatcher);
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "Ready KVM clipboard",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    public event Action? Changed;

    /// <summary>Starts listening: creates a hidden message-only window that receives WM_CLIPBOARDUPDATE.</summary>
    public void Attach() => _dispatcher.Invoke(AttachCore);

    private void AttachCore()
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
        _dispatcher.BeginInvoke(() =>
        {
            if (_source is not null)
            {
                NativeMethods.RemoveClipboardFormatListener(_source.Handle);
                _source.Dispose();
                _source = null;
            }

            _dispatcher.InvokeShutdown();
        });
        _thread.Join(TimeSpan.FromSeconds(1));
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
        if (data is null || data.GetDataPresent(ReceivedFormat))
        {
            return null;
        }

        var isPrivate = PrivateFormats.Any(data.GetDataPresent);

        if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            return new ClipboardContent(null, null, null, null, files) { IsPrivate = isPrivate };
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
                png = ClipboardContent.ValidPng(stream.ToArray()); // (some programs offer an empty one)
            }

            if (png is null && Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                png = ms.ToArray();
            }
        }

        return new ClipboardContent(text, rtf, html, png, null) { IsPrivate = isPrivate };
    }

    private static void Write(ClipboardContent content)
    {
        var data = new DataObject();
        data.SetData(ReceivedFormat, new MemoryStream([1]));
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
