using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;
using AsaModDoctor.Core;

namespace AsaModDoctor.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter) => _execute();
}

public static class Palette
{
    public static readonly Brush Red = Make(0xD1, 0x34, 0x38);
    public static readonly Brush Amber = Make(0xC9, 0x8A, 0x00);
    public static readonly Brush Green = Make(0x2E, 0x9E, 0x44);
    public static readonly Brush Gray = Make(0x88, 0x88, 0x88);

    /// <summary>Row status colour: problems red, updates amber, everything else green.</summary>
    public static Brush ForStatus(Severity s) => s switch
    {
        Severity.Error => Red,
        Severity.Warning => Amber,
        _ => Green,
    };

    /// <summary>Message colour: info is neutral grey.</summary>
    public static Brush ForMessage(Severity s) => s switch
    {
        Severity.Error => Red,
        Severity.Warning => Amber,
        Severity.Info => Gray,
        _ => Green,
    };

    private static Brush Make(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>A line of text with a coloured dot (issues, changes).</summary>
public sealed record MessageView(string Text, Brush Brush);
