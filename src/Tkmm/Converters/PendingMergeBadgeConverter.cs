using System.Globalization;
using Avalonia.Data.Converters;
using Tkmm.Core.Services;

namespace Tkmm.Converters;

public static class PendingMergeBadgeConverter
{
    public static readonly IMultiValueConverter IsPending = new IsPendingConverter();

    public static readonly IMultiValueConverter Tooltip = new PendingTooltipConverter();

    public static readonly IMultiValueConverter Opacity = new PendingOpacityConverter();

    public static readonly IMultiValueConverter IsOptionPending = new IsOptionPendingConverter();

    public static readonly IMultiValueConverter OptionTooltip = new OptionTooltipConverter();

    public static readonly IMultiValueConverter OptionOpacity = new OptionOpacityConverter();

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

    private sealed class PendingOpacityConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is Ulid id
                && PendingMergeTracker.Shared.TryGetStatus(id, out var status) && status is not null) {
                return status.IsChecked ? 1.0 : 0.42;
            }

            return 1.0;
        }
    }

    private sealed class IsOptionPendingConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            return values.Count > 0 && values[0] is Ulid id && PendingMergeTracker.Shared.IsOptionPending(id);
        }
    }

    private sealed class OptionTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is Ulid id
                && PendingMergeTracker.Shared.TryGetOptionStatus(id, out var status) && status is not null) {
                return status.TooltipText;
            }

            return null;
        }
    }

    private sealed class OptionOpacityConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is Ulid id
                && PendingMergeTracker.Shared.TryGetOptionStatus(id, out var status) && status is not null) {
                return status.IsChecked ? 1.0 : 0.42;
            }

            return 1.0;
        }
    }
}
