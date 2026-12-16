using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CANDesk.App.ViewModels;

/// <summary>
/// Reference-counted busy state for modal loading overlays. Using a disposable scope guarantees
/// <see cref="IsBusy"/> is always cleared even when an async operation throws, and nested scopes
/// keep the overlay visible until the outermost operation finishes.
/// </summary>
public sealed partial class BusyOperationTracker : ObservableObject
{
    private readonly List<(Guid Id, string Title, string Detail)> _entries = [];

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _detail = string.Empty;

    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);

    partial void OnDetailChanged(string value) => OnPropertyChanged(nameof(HasDetail));

    public IDisposable Begin(string title, string detail = "")
    {
        var id = Guid.NewGuid();
        _entries.Add((id, title, detail));
        ApplyTop();
        return new Scope(this, id);
    }

    public void Update(string title, string? detail = null)
    {
        if (_entries.Count == 0)
        {
            return;
        }

        var last = _entries[^1];
        _entries[^1] = (last.Id, title, detail ?? last.Detail);
        ApplyTop();
    }

    private void End(Guid id)
    {
        var index = _entries.FindLastIndex(entry => entry.Id == id);
        if (index >= 0)
        {
            _entries.RemoveAt(index);
        }

        ApplyTop();
    }

    private void ApplyTop()
    {
        if (_entries.Count > 0)
        {
            var top = _entries[^1];
            Title = top.Title;
            Detail = top.Detail;
            IsBusy = true;
            return;
        }

        IsBusy = false;
        Title = string.Empty;
        Detail = string.Empty;
    }

    private sealed class Scope(BusyOperationTracker owner, Guid id) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.End(id);
            }
        }
    }
}

/// <summary>
/// <see cref="ObservableCollection{T}"/> with a single-notification <see cref="ReplaceAll"/> so
/// loading hundreds or thousands of DBC/XML messages does not trigger per-item WPF layout passes.
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();

        Items.Clear();
        if (Items is List<T> list)
        {
            list.AddRange(items);
        }
        else
        {
            foreach (var item in items)
            {
                Items.Add(item);
            }
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
