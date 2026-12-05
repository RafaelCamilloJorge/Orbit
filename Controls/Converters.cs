using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Data;

namespace TokenGauge.Controls;

public static class Converters
{
    /// <summary>Visible only when every bound value is true (e.g. "something waits" and "the section is hovered").</summary>
    public static readonly IMultiValueConverter AllTrueToVisible = new AllTrue();

    /// <summary>Visible when the bound text equals one of the parameter's values ("list|console").</summary>
    public static readonly IValueConverter IsOneOf = new OneOf(false);
    /// <summary>Visible when the bound text equals none of the parameter's values.</summary>
    public static readonly IValueConverter IsNoneOf = new OneOf(true);

    sealed class OneOf(bool negate) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool hit = (parameter as string ?? "").Split('|').Contains(value as string ?? "");
            return hit != negate ? Visibility.Visible : Visibility.Collapsed;
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    sealed class AllTrue : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values.All(v => v is true) ? Visibility.Visible : Visibility.Collapsed;

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
