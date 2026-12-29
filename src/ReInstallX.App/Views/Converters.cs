using System.Globalization;
using System.Windows;
using System.Windows.Data;
using ReInstallX.App.ViewModels;
using ReInstallX.Core.Restore;

namespace ReInstallX.App.Views;

/// <summary>Visible for true, non-empty text and non-null objects.</summary>
public sealed class VisibleConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object? value, Type t, object? p, CultureInfo c) => (value switch { null => false, bool b => b, string s => s.Length > 0, _ => true }) != Invert ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class NotConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => value is not true;
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class LevelConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => Display.Brush(value switch { CheckLevel.Ok => "Good", CheckLevel.Warning => "Warn", _ => "Bad" });
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class LocalTimeConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => value is DateTime d ? Display.When(d) : "";
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}
