using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace PassDpi.App.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>
/// Async command that is disabled while it runs. Avalonia has no global "requery", so the view model
/// calls <see cref="RequeryAll"/> whenever state that commands depend on changes.
/// </summary>
public sealed class RelayCommand : ICommand
{
    private static readonly List<WeakReference<RelayCommand>> All = new();

    private readonly Func<object?, Task> _run;
    private readonly Func<bool>? _can;
    private bool _busy;

    public RelayCommand(Func<Task> run, Func<bool>? can = null) : this(_ => run(), can) { }
    public RelayCommand(Action run, Func<bool>? can = null) : this(_ => { run(); return Task.CompletedTask; }, can) { }
    public RelayCommand(Func<object?, Task> run, Func<bool>? can = null)
    {
        _run = run;
        _can = can;
        lock (All) All.Add(new WeakReference<RelayCommand>(this));
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? p) => !_busy && (_can?.Invoke() ?? true);

    public void Requery() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);

    public static void RequeryAll()
    {
        List<RelayCommand> live = new();
        lock (All)
        {
            All.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (var w in All) if (w.TryGetTarget(out var c)) live.Add(c);
        }
        foreach (var c in live) c.Requery();
    }

    public async void Execute(object? p)
    {
        if (!CanExecute(p)) return;
        _busy = true;
        Requery();
        try { await _run(p); }
        finally { _busy = false; RequeryAll(); }
    }
}
