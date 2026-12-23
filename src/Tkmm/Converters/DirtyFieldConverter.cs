using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Tkmm.Core;
using Tkmm.Core.Services;

namespace Tkmm.Converters;

/// <summary>
/// Control-level dirty-field highlights (amber) for unmerged stack changes and the Apply Changes button.
/// Automatically disarms back to clean styling if the stack is returned to the exact intact merged state.
/// </summary>
public static class DirtyFieldConverter
{
    private static readonly SolidColorBrush AmberButtonBg = new(Color.Parse("#d97706"));
    private static readonly SolidColorBrush AmberBorder = new(Color.Parse("#f5a623"));
    private static readonly SolidColorBrush AmberControlTint = new(Color.Parse("#26f5a623"));
    private static readonly SolidColorBrush AmberRowTint = new(Color.Parse("#1cf5a623"));
    private static readonly Thickness DirtyBorderThickness = new(1.5);

    public static readonly IValueConverter ApplyButtonText = new ApplyButtonTextConverter();
    public static readonly IValueConverter ApplyButtonTooltip = new ApplyButtonTooltipConverter();
    public static readonly IValueConverter ApplyButtonBackground = new ApplyButtonBackgroundConverter();
    public static readonly IValueConverter ApplyButtonForeground = new ApplyButtonForegroundConverter();

    public static readonly IMultiValueConverter ModCheckboxBorderBrush = new ModCheckboxBorderBrushConverter();
    public static readonly IMultiValueConverter ModCheckboxBackground = new ModCheckboxBackgroundConverter();
    public static readonly IMultiValueConverter ModCheckboxTooltip = new ModCheckboxTooltipConverter();

    public static readonly IMultiValueConverter ModOptionsBorderBrush = new ModOptionsBorderBrushConverter();
    public static readonly IMultiValueConverter ModOptionsBorderThickness = new ModOptionsBorderThicknessConverter();
    public static readonly IMultiValueConverter ModOptionsBackground = new ModOptionsBackgroundConverter();
    public static readonly IMultiValueConverter ModOptionsTooltip = new ModOptionsTooltipConverter();

    public static readonly IMultiValueConverter ModRowBackground = new ModRowBackgroundConverter();
    public static readonly IMultiValueConverter ModRowTooltip = new ModRowTooltipConverter();

    public static readonly IMultiValueConverter OptionToggleBorderBrush = new OptionToggleBorderBrushConverter();
    public static readonly IMultiValueConverter OptionToggleBackground = new OptionToggleBackgroundConverter();
    public static readonly IMultiValueConverter OptionToggleTooltip = new OptionToggleTooltipConverter();
    public static readonly IMultiValueConverter OptionRowBorderBrush = new OptionRowBorderBrushConverter();
    public static readonly IMultiValueConverter OptionRowBackground = new OptionRowBackgroundConverter();

    private sealed class ApplyButtonTextConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => PendingMergeTracker.Shared.IsStackDirty ? "Apply Changes" : Locale["Menu_ModMerge"];

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private sealed class ApplyButtonTooltipConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var state = PendingMergeTracker.Shared.CurrentDirtyState;
            return state.IsDirty && !string.IsNullOrEmpty(state.ButtonTooltip)
                ? state.ButtonTooltip
                : Locale["Tip_MergeMods"];
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private sealed class ApplyButtonBackgroundConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => PendingMergeTracker.Shared.IsStackDirty ? AmberButtonBg : AvaloniaProperty.UnsetValue;

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private sealed class ApplyButtonForegroundConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => PendingMergeTracker.Shared.IsStackDirty ? Brushes.White : AvaloniaProperty.UnsetValue;

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private static bool TryGetMod(IList<object?> values, out ModDirtyState? state)
    {
        state = null;
        return values.Count > 0 && values[0] is Ulid id && PendingMergeTracker.Shared.TryGetModDirty(id, out state) && state is not null;
    }

    private static bool TryGetOpt(IList<object?> values, out OptionDirtyState? state)
    {
        state = null;
        return values.Count > 0 && values[0] is Ulid id && PendingMergeTracker.Shared.TryGetOptionDirty(id, out state) && state is not null;
    }

    private sealed class ModCheckboxBorderBrushConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetMod(values, out var s) && s!.IsCheckboxDirty ? AmberBorder : Brushes.Transparent;
    }

    private sealed class ModCheckboxBackgroundConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetMod(values, out var s) && s!.IsCheckboxDirty ? AmberControlTint : Brushes.Transparent;
    }

    private sealed class ModCheckboxTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetMod(values, out var s) && s!.IsCheckboxDirty ? s.CheckboxTooltip : null;
    }

    private sealed class ModOptionsBorderBrushConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetMod(values, out var s) && s!.IsOptionsDirty ? AmberBorder : Brushes.Transparent;
    }

    private sealed class ModOptionsBorderThicknessConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetMod(values, out var s) && s!.IsOptionsDirty ? DirtyBorderThickness : AvaloniaProperty.UnsetValue;
    }

    private sealed class ModOptionsBackgroundConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetMod(values, out var s) && s!.IsOptionsDirty ? AmberControlTint : Brushes.Transparent;
    }

    private sealed class ModOptionsTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetMod(values, out var s) && s!.IsOptionsDirty ? s.OptionsTooltip : null;
    }

    private sealed class ModRowBackgroundConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetMod(values, out var s) && (s!.IsOrderDirty || s.IsContentDirty) ? AmberRowTint : Brushes.Transparent;
    }

    private sealed class ModRowTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetMod(values, out var s) && (s!.IsOrderDirty || s.IsContentDirty) ? s.RowTooltip : null;
    }

    private sealed class OptionToggleBorderBrushConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetOpt(values, out var s) && s!.IsToggleDirty ? AmberBorder : Brushes.Transparent;
    }

    private sealed class OptionToggleBackgroundConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetOpt(values, out var s) && s!.IsToggleDirty ? AmberControlTint : Brushes.Transparent;
    }

    private sealed class OptionToggleTooltipConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetOpt(values, out var s) && s!.IsToggleDirty ? s.ToggleTooltip : null;
    }

    private sealed class OptionRowBorderBrushConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetOpt(values, out var s) && s!.IsContentDirty ? AmberBorder : Brushes.Transparent;
    }

    private sealed class OptionRowBackgroundConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => TryGetOpt(values, out var s) && s!.IsContentDirty ? AmberRowTint : Brushes.Transparent;
    }
}
