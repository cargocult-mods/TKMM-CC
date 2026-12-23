using System.Globalization;
using Avalonia.Data.Converters;
using Tkmm.Core.Services;

namespace Tkmm.Converters;

/// <summary>
/// Surfaces a mod or submodule's "New in this version" release-notes section on the cyan `i` badge.
/// Completely decoupled from merge state: visible whenever the installed version has release notes,
/// hidden when absent.
/// </summary>
public static class ModReleaseNotesBadgeConverter
{
    public static readonly IValueConverter HasNotes = new HasNotesConverter();

    public static readonly IValueConverter Tooltip = new NotesTooltipConverter();

    private sealed class HasNotesConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => ModReleaseNotesService.HasNewInThisVersion(value as string);

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private sealed class NotesTooltipConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var notes = ModReleaseNotesService.ExtractNewInThisVersion(value as string);
            return string.IsNullOrEmpty(notes) ? null : $"New in this version:\n{notes}";
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
