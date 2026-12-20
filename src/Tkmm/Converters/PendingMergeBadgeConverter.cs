using System.Globalization;
using Avalonia.Data.Converters;
using Tkmm.Core.Services;

namespace Tkmm.Converters;

public static class PendingMergeBadgeConverter
{
    public static readonly IMultiValueConverter IsPending = new IsPendingConverter();

    public static readonly IMultiValueConverter Tooltip = new PendingTooltipConverter();

    private sealed class IsPendingConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            return values.Count > 0 && values[0] is Ulid id && PendingMergeTracker.Shared.IsPending(id);
        }
    }

    private sealed class PendingTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is Ulid id
                && PendingMergeTracker.Shared.TryGetStatus(id, out var status) && status is not null) {
                return status.TooltipText;
            }

            return null;
        }
    }
}
