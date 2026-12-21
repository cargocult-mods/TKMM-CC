using System.Globalization;
using Avalonia.Data.Converters;
using Tkmm.Core;
using Tkmm.Core.Services;
using TkSharp.Core.Models;

namespace Tkmm.Converters;

public static class ModWarningBadgeConverter
{
    public static readonly IMultiValueConverter ModHasWarning = new ModHasWarningConverter();
    public static readonly IMultiValueConverter ModTooltip = new ModTooltipConverter();
    public static readonly IMultiValueConverter ModOpacity = new ModOpacityConverter();

    public static readonly IMultiValueConverter OptionHasWarning = new OptionHasWarningConverter();
    public static readonly IMultiValueConverter OptionTooltip = new OptionTooltipConverter();
    public static readonly IMultiValueConverter OptionOpacity = new OptionOpacityConverter();

    private sealed class ModHasWarningConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            return values.Count > 0 && values[0] is TkProfileMod pm && ModWarningService.GetModWarning(pm).HasWarning;
        }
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
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkProfileMod pm) {
                var status = ModWarningService.GetModWarning(pm);
                return status.IsActive ? 1.0 : 0.42;
            }

            return 1.0;
        }
    }

    private sealed class OptionHasWarningConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                return ModWarningService.GetOptionWarning(pm, opt).HasWarning;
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
                return status.HasWarning ? status.TooltipText : null;
            }

            return null;
        }
    }

    private sealed class OptionOpacityConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                var status = ModWarningService.GetOptionWarning(pm, opt);
                return status.IsChecked ? 1.0 : 0.42;
            }

            return 1.0;
        }
    }
}
