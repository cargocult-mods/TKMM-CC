using System.Globalization;
using Avalonia.Data.Converters;

namespace Tkmm.Converters;

public static class ModVersionFormatConverter
{
    public static readonly IValueConverter Suffix = new VersionSuffixConverter();

    public static readonly IMultiValueConverter Tooltip = new NameWithVersionTooltipConverter();

    internal static string? NormalizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) {
            return null;
        }

        var trimmed = version.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V')) {
            trimmed = trimmed[1..].Trim();
        }

        return trimmed.Length > 0 ? trimmed : null;
    }

    private sealed class VersionSuffixConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return NormalizeVersion(value as string) is { } ver ? $"[v{ver}]" : string.Empty;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private sealed class NameWithVersionTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            var name = values.Count > 0 ? values[0] as string ?? string.Empty : string.Empty;
            var version = values.Count > 1 ? NormalizeVersion(values[1] as string) : null;
            return version is not null ? $"{name} [v{version}]" : name;
        }
    }
}
