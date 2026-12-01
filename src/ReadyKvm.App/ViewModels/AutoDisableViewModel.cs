using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ReadyKvm.Core;
using ReadyKvm.Core.AutoDisable;
using ReadyKvm.Core.Settings;
using Microsoft.Win32;

namespace ReadyKvm.App.ViewModels;

public sealed class AutoDisableViewModel : ObservableObject
{
    private readonly ReadyKvmHost _host;
    private bool _isPickerOpen;
    private bool _pickerLoading;
    private string _pickerFilter = string.Empty;

    public AutoDisableViewModel(ReadyKvmHost host)
    {
        _host = host;
        RunningAppsView = CollectionViewSource.GetDefaultView(RunningApps);
        RunningAppsView.Filter = o => o is RunningAppItem app
            && (string.IsNullOrWhiteSpace(PickerFilter)
                || app.DisplayName.Contains(PickerFilter, StringComparison.CurrentCultureIgnoreCase)
                || app.ExeName.Contains(PickerFilter, StringComparison.CurrentCultureIgnoreCase)
                || app.WindowTitle.Contains(PickerFilter, StringComparison.CurrentCultureIgnoreCase));

        OpenPickerCommand = new RelayCommand(async () => await OpenPickerAsync());
        ClosePickerCommand = new RelayCommand(() => IsPickerOpen = false);
        AddRunningCommand = new RelayCommand(p =>
        {
            if (p is RunningAppItem app)
            {
                AddRule(app.ExeName, app.DisplayName, app.ExecutablePath);
                IsPickerOpen = false;
            }
        });
        BrowseCommand = new RelayCommand(Browse);
        RemoveCommand = new RelayCommand(p =>
        {
            if (p is DisableRuleItem item)
            {
                _host.Settings.Update(s => s.DisableRules.RemoveAll(r => string.Equals(r.ExeName, item.ExeName, StringComparison.OrdinalIgnoreCase)));
                _host.Watcher.EvaluateNow();
            }
        });
    }

    public bool Enabled
    {
        get => _host.Settings.Current.AutoDisableEnabled;
        set
        {
            _host.Settings.Update(s => s.AutoDisableEnabled = value);
            _host.Watcher.EvaluateNow();
        }
    }

    public ObservableCollection<DisableRuleItem> Rules { get; } = new();

    public ObservableCollection<RunningAppItem> RunningApps { get; } = new();

    public ICollectionView RunningAppsView { get; }

    public bool HasRules => Rules.Count > 0;

    public bool NoRules => Rules.Count == 0;

    /// <summary>A listed app is running right now, so sharing is paused.</summary>
    public bool IsPausedNow => _host.Watcher.ActiveRule is not null;

    public string StatusTitle => _host.Watcher.ActiveRule is { } rule
        ? $"Sharing is paused because {rule} is running"
        : "No listed app is running";

    public string StatusDetail => _host.Watcher.ActiveRule is not null
        ? "Your other PCs skip this one until it closes. Mouse and keyboard work normally here."
        : "Sharing pauses automatically when one of the apps below starts, and resumes when it closes.";

    public bool IsPickerOpen
    {
        get => _isPickerOpen;
        set => Set(ref _isPickerOpen, value);
    }

    public bool PickerLoading
    {
        get => _pickerLoading;
        private set => Set(ref _pickerLoading, value);
    }

    public string PickerFilter
    {
        get => _pickerFilter;
        set
        {
            if (Set(ref _pickerFilter, value))
            {
                RunningAppsView.Refresh();
            }
        }
    }

    public ICommand OpenPickerCommand { get; }

    public ICommand ClosePickerCommand { get; }

    public ICommand AddRunningCommand { get; }

    public ICommand BrowseCommand { get; }

    public ICommand RemoveCommand { get; }

    public void Refresh()
    {
        var active = _host.Watcher.ActiveRule;
        var rules = _host.Settings.Current.DisableRules;
        if (Rules.Count != rules.Count || !Rules.Select(r => r.ExeName).SequenceEqual(rules.Select(r => r.ExeName)))
        {
            Rules.Clear();
            foreach (var rule in rules)
            {
                Rules.Add(new DisableRuleItem(_host, rule));
            }
        }

        foreach (var item in Rules)
        {
            item.Update(rules.First(r => r.ExeName == item.ExeName), active);
        }

        RaiseAll();
    }

    private void AddRule(string exe, string displayName, string? path)
    {
        var normalized = AppWatcher.NormalizeExe(exe);
        _host.Settings.Update(s =>
        {
            if (s.DisableRules.Any(r => AppWatcher.NormalizeExe(r.ExeName) == normalized))
            {
                return;
            }

            s.DisableRules.Add(new DisableRule
            {
                ExeName = normalized,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileNameWithoutExtension(normalized) : displayName,
                ExecutablePath = path,
            });
        });
        _host.Watcher.EvaluateNow();
    }

    private async Task OpenPickerAsync()
    {
        IsPickerOpen = true;
        PickerLoading = true;
        PickerFilter = string.Empty;
        RunningApps.Clear();
        var apps = await Task.Run(AppWatcher.ListRunningApps);
        var listed = _host.Settings.Current.DisableRules.Select(r => AppWatcher.NormalizeExe(r.ExeName)).ToHashSet();
        foreach (var app in apps.Where(a => !listed.Contains(a.ExeName)))
        {
            RunningApps.Add(new RunningAppItem(app));
        }

        PickerLoading = false;
    }

    private void Browse()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose an app or game",
            Filter = "Programs (*.exe)|*.exe",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string display;
        try
        {
            display = System.Diagnostics.FileVersionInfo.GetVersionInfo(dialog.FileName).FileDescription ?? string.Empty;
        }
        catch
        {
            display = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(display))
        {
            display = Path.GetFileNameWithoutExtension(dialog.FileName);
        }

        AddRule(Path.GetFileName(dialog.FileName), display, dialog.FileName);
    }
}

public sealed class DisableRuleItem : ObservableObject
{
    private readonly ReadyKvmHost _host;

    public DisableRuleItem(ReadyKvmHost host, DisableRule rule)
    {
        _host = host;
        ExeName = rule.ExeName;
        Icon = AppIconCache.Get(rule.ExecutablePath);
    }

    public string ExeName { get; }

    public string DisplayName { get; private set; } = string.Empty;

    public ImageSource? Icon { get; }

    public bool HasIcon => Icon is not null;

    public bool NoIcon => Icon is null;

    public bool IsActive { get; private set; }

    public bool Enabled
    {
        get => _host.Settings.Current.DisableRules.FirstOrDefault(r => r.ExeName == ExeName)?.Enabled ?? false;
        set
        {
            _host.Settings.Update(s => s.DisableRules.Where(r => r.ExeName == ExeName).ToList().ForEach(r => r.Enabled = value));
            _host.Watcher.EvaluateNow();
        }
    }

    /// <summary>0 = while running, 1 = while focused.</summary>
    public int TriggerIndex
    {
        get => (int)(_host.Settings.Current.DisableRules.FirstOrDefault(r => r.ExeName == ExeName)?.Trigger ?? DisableTrigger.WhileRunning);
        set
        {
            _host.Settings.Update(s => s.DisableRules.Where(r => r.ExeName == ExeName).ToList().ForEach(r => r.Trigger = (DisableTrigger)value));
            _host.Watcher.EvaluateNow();
        }
    }

    public void Update(DisableRule rule, string? activeRule)
    {
        DisplayName = string.IsNullOrWhiteSpace(rule.DisplayName) ? rule.ExeName : rule.DisplayName;
        IsActive = activeRule is not null && activeRule == DisplayName;
        RaiseAll();
    }
}

public sealed class RunningAppItem
{
    public RunningAppItem(RunningApp app)
    {
        ExeName = app.ExeName;
        DisplayName = app.DisplayName;
        WindowTitle = app.WindowTitle;
        ExecutablePath = app.ExecutablePath;
        Icon = AppIconCache.Get(app.ExecutablePath);
    }

    public string ExeName { get; }

    public string DisplayName { get; }

    public string WindowTitle { get; }

    public string? ExecutablePath { get; }

    public ImageSource? Icon { get; }
}
