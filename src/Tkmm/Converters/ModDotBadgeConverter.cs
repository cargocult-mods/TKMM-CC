using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Styling;
using Tkmm.Core;
using Tkmm.Core.Services;
using TkSharp.Core.Models;

namespace Tkmm.Converters;

public static class ModDotBadgeConverter
{
    private static readonly SolidColorBrush DarkDotBrush = new(Color.Parse("#58c4ff"));
    private static readonly SolidColorBrush LightDotBrush = new(Color.Parse("#0078d4"));
    private static readonly SolidColorBrush DarkOffDotBrush = new(Color.Parse("#6fb8de"));
    private static readonly SolidColorBrush LightOffDotBrush = new(Color.Parse("#0284c7"));

    public static readonly IMultiValueConverter ModHasDot = new ModHasDotConverter();
    public static readonly IMultiValueConverter ModDotFill = new ModDotFillConverter();
    public static readonly IMultiValueConverter ModDotOpacity = new ModDotOpacityConverter();
    public static readonly IMultiValueConverter ModDotTooltip = new ModDotTooltipConverter();
    public static readonly IMultiValueConverter ModCanMarkSeen = new ModCanMarkSeenConverter();
    public static readonly IMultiValueConverter ModCanMarkNew = new ModCanMarkNewConverter();
    public static readonly IMultiValueConverter ModCanRestoreWarning = new ModCanRestoreWarningConverter();
    public static readonly IMultiValueConverter ModHasAnyReviewMenuItem = new ModHasAnyReviewMenuItemConverter();

    public static readonly IMultiValueConverter OptionHasDot = new OptionHasDotConverter();
    public static readonly IMultiValueConverter OptionDotFill = new OptionDotFillConverter();
    public static readonly IMultiValueConverter OptionDotOpacity = new OptionDotOpacityConverter();
    public static readonly IMultiValueConverter OptionDotTooltip = new OptionDotTooltipConverter();
    public static readonly IMultiValueConverter OptionCanMarkSeen = new OptionCanMarkSeenConverter();
    public static readonly IMultiValueConverter OptionCanMarkNew = new OptionCanMarkNewConverter();
    public static readonly IMultiValueConverter OptionCanRestoreWarning = new OptionCanRestoreWarningConverter();

    private static bool IsLightTheme()
        => Application.Current?.ActualThemeVariant == ThemeVariant.Light;

    private sealed class ModHasDotConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count > 0 && values[0] is TkProfileMod pm && ModReviewStateStore.Shared.GetModDotStatus(pm).HasDot;
    }

    private sealed class ModDotFillConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => IsLightTheme() ? LightDotBrush : DarkDotBrush;
    }

    private sealed class ModDotOpacityConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count > 0 && values[0] is TkProfileMod pm && !pm.IsEnabled ? 0.45 : 1.0;
    }

    private sealed class ModDotTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkProfileMod pm) {
                var st = ModReviewStateStore.Shared.GetModDotStatus(pm);
                return st.HasDot ? st.TooltipText : null;
            }
            return null;
        }
    }

    private sealed class ModCanMarkSeenConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count > 0 && values[0] is TkProfileMod pm && ModReviewStateStore.Shared.GetModDotStatus(pm).HasDot;
    }

    private sealed class ModCanMarkNewConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count > 0 && values[0] is TkProfileMod pm && ModReviewStateStore.Shared.CanMarkModNew(pm);
    }

    private sealed class ModCanRestoreWarningConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count > 0 && values[0] is TkProfileMod pm && ModReviewStateStore.Shared.HasAnyProvenWarning(pm);
    }

    private sealed class ModHasAnyReviewMenuItemConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count > 0 && values[0] is TkProfileMod pm && ModReviewStateStore.Shared.HasAnyModReviewMenuItem(pm);
    }

    private sealed class OptionHasDotConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                return ModReviewStateStore.Shared.GetOptionDotStatus(pm, opt).HasDot;
            }
            return false;
        }
    }

    private sealed class OptionDotFillConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                var st = ModReviewStateStore.Shared.GetOptionDotStatus(pm, opt);
                if (st.IsChecked) {
                    return Brushes.White;
                }
            }
            return IsLightTheme() ? LightOffDotBrush : DarkOffDotBrush;
        }
    }

    private sealed class OptionDotOpacityConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                var st = ModReviewStateStore.Shared.GetOptionDotStatus(pm, opt);
                return st.IsChecked ? 1.0 : 0.48;
            }
            return 1.0;
        }
    }

    private sealed class OptionDotTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt) {
                var pm = TKMM.ModManager.CurrentProfile?.Selected;
                var st = ModReviewStateStore.Shared.GetOptionDotStatus(pm, opt);
                return st.HasDot ? st.TooltipText : null;
            }
            return null;
        }
    }

    private sealed class OptionCanMarkSeenConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt && TKMM.ModManager.CurrentProfile?.Selected is { } pm) {
                return !ModReviewStateStore.Shared.IsOptionPlayed(pm.Mod, opt);
            }
            return false;
        }
    }

    private sealed class OptionCanMarkNewConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt && TKMM.ModManager.CurrentProfile?.Selected is { } pm) {
                return ModReviewStateStore.Shared.IsOptionPlayed(pm.Mod, opt);
            }
            return false;
        }
    }

    private sealed class OptionCanRestoreWarningConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count > 0 && values[0] is TkModOption opt && TKMM.ModManager.CurrentProfile?.Selected is { } pm) {
                return ModReviewStateStore.Shared.HasProvenWarning(pm.Mod, opt);
            }
            return false;
        }
    }
}
