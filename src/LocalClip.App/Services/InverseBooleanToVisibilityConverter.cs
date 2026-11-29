using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace LocalClip.App.Services;

/// <summary>True collapses, false shows (the outline star when a clip is not a favorite).</summary>
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility visibility ? visibility != Visibility.Visible : Binding.DoNothing;
}
