using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskSweep.Core;
using DiskSweep.Core.Cleanup;
using DiskSweep.Core.IO;
using DiskSweep.Core.SystemInfo;

namespace DiskSweep.App.ViewModels;

public sealed partial class QuarantineEntryViewModel : ObservableObject
{
    public QuarantineEntryViewModel(QuarantineBatch batch, QuarantineEntry entry)
    {
        Batch = batch;
        Entry = entry;
        CanAct = QuarantineRestorer.IsInQuarantine(batch, entry);
    }

    public QuarantineBatch Batch { get; }
    public QuarantineEntry Entry { get; }

    [ObservableProperty] private bool _isSelected;

    public bool CanAct { get; }
    public string Name => Path.GetFileName(Entry.OriginalPath);
    public string Folder => Path.GetDirectoryName(Entry.OriginalPath) ?? Entry.OriginalPath;
    public long SizeSort => Entry.SizeBytes;
    public string SizeText => PathUtil.FormatBytes(Entry.SizeBytes);
    public DateTime WhenSort => Entry.QuarantinedUtc;
    public string WhenText => Entry.QuarantinedUtc.ToLocalTime().ToString("g");
    public string StateText => !CanAct ? "Missing or unverifiable" : Entry.State switch
    {
        QuarantineState.Quarantined => "In quarantine",
        QuarantineState.Pending => "In quarantine (move was interrupted)",
        _ => Entry.State.ToString(),
    };
}

/// <summary>The Restore view: everything DiskSweep has put in quarantine, on every drive.</summary>
public sealed partial class QuarantineViewModel : ObservableObject
{
    public BulkObservableCollection<QuarantineEntryViewModel> Entries { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenFolderCommand))]
    private QuarantineEntryViewModel? _selectedEntry;

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isBusy;

    public bool IsEmpty => Entries.Count == 0;

    public QuarantineViewModel() => Load();

    private void Load()
    {
        var roots = DriveCatalog.GetDrives().Select(d => AppPaths.QuarantineRootFor(d.RootPath));
        Entries.ReplaceAll(QuarantineStore.LoadAll(roots).SelectMany(batch => batch.Entries
            .Where(e => e.State is QuarantineState.Quarantined or QuarantineState.Pending)
            .Select(e => new QuarantineEntryViewModel(batch, e))));
        OnPropertyChanged(nameof(IsEmpty));
        StatusText = Entries.Count == 0
            ? "Nothing is in quarantine."
            : $"{Entries.Count:N0} item(s), {PathUtil.FormatBytes(Entries.Sum(e => e.SizeSort))}.";
    }

    [RelayCommand]
    private Task RestoreSelectedAsync() =>
        RunOnSelectedAsync("Restored", "Restoring", new QuarantineRestorer(App.Log).Restore, confirm: null);

    [RelayCommand]
    private Task RecycleSelectedAsync() =>
        RunOnSelectedAsync("Moved to the Recycle Bin", "Moving to the Recycle Bin", new QuarantineRestorer(App.Log).SendToRecycleBin,
            confirm: n => $"Move {n} item(s) from quarantine to the Recycle Bin?\n\nItems the Recycle Bin can't take stay in quarantine.");

    private async Task RunOnSelectedAsync(string doneVerb, string activity,
        Func<QuarantineBatch, QuarantineEntry, string?> action, Func<int, string>? confirm)
    {
        if (IsBusy) return;
        var chosen = Entries.Where(e => e.IsSelected && e.CanAct).ToList();
        if (chosen.Count == 0)
        {
            StatusText = "Tick the items first.";
            return;
        }
        if (confirm is not null &&
            MessageBox.Show(confirm(chosen.Count), "DiskSweep", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        IsBusy = true;
        StatusText = $"{activity} ({chosen.Count:N0} items)…";
        try
        {
            var errors = await Task.Run(() =>
            {
                var failures = new List<string>();
                foreach (var vm in chosen)
                {
                    if (action(vm.Batch, vm.Entry) is not { } error) continue;
                    failures.Add($"{vm.Name}: {error}");
                    App.Log.Warn($"{vm.Entry.OriginalPath}: {error}");
                }
                return failures;
            });
            Load();
            StatusText = $"{doneVerb} {chosen.Count - errors.Count:N0} item(s).";
            if (errors.Count > 0)
                StatusText += $" {errors.Count:N0} failed.\n" + string.Join("\n", errors.Take(8)) +
                    (errors.Count > 8 ? $"\n…and {errors.Count - 8} more (see the log)." : "");
        }
        finally { IsBusy = false; }
    }

    private bool CanOpenFolder() => SelectedEntry?.CanAct == true;

    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    private void OpenFolder()
    {
        if (SelectedEntry is null) return;
        string stored = SelectedEntry.Batch.PathOf(SelectedEntry.Entry);
        if (stored.Length > 0 && QuarantineRestorer.IsInQuarantine(SelectedEntry.Batch, SelectedEntry.Entry))
            Explorer.Select(stored);
        else StatusText = "The stored item is missing or can't be verified.";
    }
}
