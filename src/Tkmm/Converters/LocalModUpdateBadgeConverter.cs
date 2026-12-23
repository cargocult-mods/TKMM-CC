using System.Globalization;
using Avalonia.Data.Converters;
using Tkmm.Core.Services;

namespace Tkmm.Converters;

public static class LocalModUpdateBadgeConverter
{
    public static readonly IMultiValueConverter HasUpdate = new HasUpdateConverter();

    public static readonly IMultiValueConverter Tooltip = new UpdateTooltipConverter();

    private sealed class HasUpdateConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            return values.Count > 0 && values[0] is Ulid id && LocalModUpdateTracker.Shared.HasUpdate(id);
        }
    }

    private sealed class UpdateTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is Ulid id
                && LocalModUpdateTracker.Shared.TryGetUpdate(id, out var candidate) && candidate is not null) {
                if (!string.Equals(candidate.CurrentVersionLabel, candidate.NewVersionLabel, StringComparison.OrdinalIgnoreCase)) {
                    return $"Update: {candidate.CurrentVersionLabel} -> {candidate.NewVersionLabel}";
                }

                return $"Update: {candidate.CandidateFileName}";
            }

            return null;
        }
    }
}
