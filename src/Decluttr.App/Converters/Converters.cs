using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace Decluttr.App.Converters;

/// <summary>true ↔ false.</summary>
public sealed partial class InvertBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => value is not true;
}

/// <summary>true → Collapsed, false → Visible.</summary>
public sealed partial class InvertVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is Visibility.Collapsed;
}

/// <summary>Non-null (and non-empty string) → true.</summary>
public sealed partial class NotNullConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is string s ? s.Length > 0 : value is not null;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

/// <summary>
/// Passes values through unchanged. Lets x:Bind two-way bind ComboBox.SelectedItem (object)
/// to a strongly typed view model property.
/// </summary>
public sealed partial class ObjectPassthroughConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => value;
}
