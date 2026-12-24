using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Tkmm.Core;
using Tkmm.Core.Services;
using TkSharp.Core.Models;

namespace Tkmm.Converters;

public static class ModWarningBadgeConverter
{
    private static readonly SolidColorBrush DarkHaloStroke = new(Color.Parse("#141c24"));
    private static readonly SolidColorBrush DarkExclamationBrush = new(Color.Parse("#161616"));

    public static readonly IMultiValueConverter ModHasWarning = new ModHasWarningConverter();
    public static readonly IMultiValueConverter ModTooltip = new ModTooltipConverter();
    public static readonly IMultiValueConverter ModOpacity = new ModOpacityConverter();

    public static readonly IMultiValueConverter OptionHasWarning = new OptionHasWarningConverter();
    public static readonly IMultiValueConverter OptionTooltip = new OptionTooltipConverter();
    public static readonly IMultiValueConverter OptionOpacity = new OptionOpacityConverter();
    public static readonly IMultiValueConverter OptionTriangleStroke = new OptionTriangleStrokeConverter();
    public static readonly IMultiValueConverter OptionExclamationFill = new OptionExclamationFillConverter();

    private sealed class ModHasWarningConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count > 0 && values[0] is TkProfileMod pm && ModWarningService.GetModWarning(pm).HasWarning;
    }

    private sealed class ModTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkProfileMod pm) {
                var status = ModWarningService.GetModWarning(pm);
                return status.HasWarning ? status.TooltipText : null;
            }

            return null;
        }
    }

    private sealed class ModOpacityConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkProfileMod pm) {
                var status = ModWarningService.GetModWarning(pm);
                if (!status.IsActive) {
                    return 0.42;
                }
                return status.HasEverMerged ? 0.48 : 1.0;
            }

            return 1.0;
        }
    }

    private sealed class OptionHasWarningConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                return ModWarningService.GetOptionWarning(pm, opt).ShowBadge;
            }

            return false;
        }
    }

    private sealed class OptionTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                var status = ModWarningService.GetOptionWarning(pm, opt);
                return status.ShowBadge ? status.TooltipText : null;
            }

            return null;
        }
    }

    private sealed class OptionOpacityConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                var status = ModWarningService.GetOptionWarning(pm, opt);
                if (!status.IsChecked) {
                    return 0.42;
                }
                return status.HasEverMerged ? 0.62 : 1.0;
            }

            return 1.0;
        }
    }

    private sealed class OptionTriangleStrokeConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                var status = ModWarningService.GetOptionWarning(pm, opt);
                return status.IsChecked ? DarkHaloStroke : Brushes.Transparent;
            }

            return Brushes.Transparent;
        }
    }

    private sealed class OptionExclamationFillConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                var status = ModWarningService.GetOptionWarning(pm, opt);
                return status.IsChecked ? Brushes.White : DarkExclamationBrush;
            }

            return DarkExclamationBrush;
        }
    }
}
