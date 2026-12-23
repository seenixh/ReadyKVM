using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using ReadyKvm.Core;
using ReadyKvm.Core.Settings;
using Microsoft.Win32;

namespace ReadyKvm.App.ViewModels;

public sealed class SharingViewModel : ObservableObject
{
    private readonly ReadyKvmHost _host;

    public SharingViewModel(ReadyKvmHost host)
    {
        _host = host;
        ChangeFolderCommand = new RelayCommand(ChangeFolder);
        OpenFolderCommand = new RelayCommand(() =>
        {
            Directory.CreateDirectory(ReceivedFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{ReceivedFolder}\"") { UseShellExecute = true });
        });
    }

    private AppSettings S => _host.Settings.Current;

    public bool ShareClipboard
    {
        get => S.ShareClipboard;
        set => _host.Settings.Update(s => s.ShareClipboard = value);
    }

    public bool ShareText
    {
        get => S.ShareClipboardText;
        set => _host.Settings.Update(s => s.ShareClipboardText = value);
    }

    public bool ShareImages
    {
        get => S.ShareClipboardImages;
        set => _host.Settings.Update(s => s.ShareClipboardImages = value);
    }

    public bool ShareFiles
    {
        get => S.ShareClipboardFiles;
        set => _host.Settings.Update(s => s.ShareClipboardFiles = value);
    }

    public bool KeepPrivateCopies
    {
        get => S.KeepPrivateCopies;
        set => _host.Settings.Update(s => s.KeepPrivateCopies = value);
    }

    public int MaxClipboardFilesMb
    {
        get => S.MaxClipboardFilesMb;
        set => _host.Settings.Update(s => s.MaxClipboardFilesMb = Math.Clamp(value, 1, 100_000));
    }

    public bool DragDropEnabled
    {
        get => S.DragDropEnabled;
        set => _host.Settings.Update(s => s.DragDropEnabled = value);
    }

    public int MaxDragDropMb
    {
        get => S.MaxDragDropMb;
        set => _host.Settings.Update(s => s.MaxDragDropMb = Math.Clamp(value, 1, 1_000_000));
    }

    public string ReceivedFolder => S.EffectiveReceivedFolder;

    public ICommand ChangeFolderCommand { get; }

    public ICommand OpenFolderCommand { get; }

    public void Refresh() => RaiseAll();

    private void ChangeFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose where files from other PCs are saved",
            InitialDirectory = Directory.Exists(ReceivedFolder) ? ReceivedFolder : null,
        };
        if (dialog.ShowDialog() == true)
        {
            _host.Settings.Update(s => s.ReceivedFilesFolder = dialog.FolderName);
        }
    }
}
