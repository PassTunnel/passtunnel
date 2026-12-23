using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace PassTunnel.App.State;

/// What a view shows. The classes in this folder know nothing of the views and of where the values come from.
public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// Most texts are worked out from several values, so a change says that everything may be different.
    protected void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    protected void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected void Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnSet(name);
    }

    protected virtual void OnSet(string name) => Changed();
}

public sealed class Command(Action run) : ICommand
{
    // Views hide or disable a button with a property of the state instead.
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => run();
}
